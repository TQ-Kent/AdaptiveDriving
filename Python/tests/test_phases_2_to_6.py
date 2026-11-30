"""Comprehensive tests for Phases 2, 3, 4, 5, 6 (Tactical World Model, Style, Neural Response, M01-M03, Release Gate, Evaluation)."""
import csv
import json
import os
import sys
import tempfile
import unittest

import numpy as np
import onnxruntime as ort
import torch

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))

from ai_service import server  # noqa: E402
from training.calibrate_m02 import calibrate_m02_tables, query_m02_table  # noqa: E402
from training.dataset_builder import (  # noqa: E402
    _load_unity_encounters,
    build_tactical_dataset,
    compute_domain_class_weights,
    group_train_val_split,
)
from training.sota_tabular import (  # noqa: E402
    AnchoredPriorRegularizer,
    ModelEMA,
    TabularResSwiGLUNet,
    build_adamw_param_groups,
    forward_manifest_member_numpy,
    make_warmup_cosine_scheduler,
)
from training.track_kinematics import CIRCUITS, rollout_duel_branch_outcome, template_response_probs  # noqa: E402
from evaluation.evaluate_all import OnnxTacticalPredictor, evaluate_hairpin_style_demo  # noqa: E402


class Phase2To6Tests(unittest.TestCase):
    def test_t04_group_split_has_zero_run_leakage(self):
        ds = build_tactical_dataset(seed=1, encounters_per_family=200)
        tr, va, ho = group_train_val_split(ds.run_ids, ds.is_holdout, val_frac=0.2, seed=1)
        tr_runs = {ds.run_ids[i] for i in tr}
        va_runs = {ds.run_ids[i] for i in va}
        ho_runs = {ds.run_ids[i] for i in ho}
        self.assertTrue(tr_runs.isdisjoint(va_runs))
        self.assertTrue(tr_runs.isdisjoint(ho_runs))
        self.assertTrue(va_runs.isdisjoint(ho_runs))
        # Holdout families strictly isolated
        ho_fams = {ds.families[i] for i in ho}
        tr_fams = {ds.families[i] for i in tr}
        self.assertTrue(ho_fams.isdisjoint(tr_fams))

    def test_phase2_and_3_template_action_conditioned_flip(self):
        circuit = CIRCUITS["MonzaScaled"]
        late = [0.10, 0.08, 0.66, 0.10, 0.06]
        sw = [0.12, 0.06, 0.10, 0.64, 0.08]
        p_hold_late = template_response_probs(False, 3.0, "HoldLine", late, 0.15)
        p_def_late = template_response_probs(False, 3.0, "DefendInside", late, 0.15)
        # Action conditioning: DefendInside must suppress LateBrake inside lunge vs HoldLine!
        self.assertLess(p_def_late[2], p_hold_late[2])
        # Against switchback-prone rival, DefendInside raises Switchback probability!
        p_def_sw = template_response_probs(False, 3.0, "DefendInside", sw, 0.15)
        self.assertGreater(p_def_sw[3], p_def_late[3])

        # Verify kinematic rollouts return finite distinct margins
        m_hold, _, _ = rollout_duel_branch_outcome(circuit, False, -9.0, 60.0, 63.0, 0.0, 0.0, 1.0, "HoldLine", 0.0, False, 2)
        m_def, _, _ = rollout_duel_branch_outcome(circuit, False, -9.0, 60.0, 63.0, 0.0, 0.0, 1.0, "DefendInside", 1.0, False, 2)
        self.assertGreater(m_def, m_hold)

    def test_m02_calibration_monotonic(self):
        with tempfile.TemporaryDirectory() as tmp:
            rep = calibrate_m02_tables(tmp, seed=5)
            self.assertTrue(rep["monotonic_verified"])
            with open(rep["table_path"], encoding="utf-8") as f:
                asset = json.load(f)
            t0, _, _, s0 = query_m02_table(asset, "MonzaScaled", 0.0, False)
            t1, _, _, s1 = query_m02_table(asset, "MonzaScaled", 1.0, False)
            t1_tr, _, _, _ = query_m02_table(asset, "MonzaScaled", 1.0, True)
            self.assertTrue(s0 and s1)
            self.assertGreater(t0, t1)
            self.assertGreater(t1_tr, t1)

    def test_deployed_artifacts_and_server_integration(self):
        py_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        art_dir = os.path.join(py_root, "artifacts")
        if not os.path.exists(os.path.join(art_dir, "release_gate_report.json")):
            self.skipTest("Run training.release_gate first to populate artifacts/")
        with open(os.path.join(art_dir, "release_gate_report.json"), encoding="utf-8") as f:
            rep = json.load(f)
        self.assertTrue(rep["release_approved"])

        # Hairpin demo check on trained neural model!
        pred = OnnxTacticalPredictor(art_dir)
        demo = evaluate_hairpin_style_demo(pred)
        self.assertTrue(demo["ActionConditionedTemplate"]["decision_changed_from_forecasts"])
        self.assertTrue(demo["ActionConditionedNeural"]["decision_changed_from_forecasts"])

        # Server with fast clean laps (faster than d=0.50 ~42.6s on real Monza) recommends > 0.5, slow laps < 0.5
        server._RUNTIME_CACHE = None
        fast_req = {
            "schema": 1,
            "type": "recommend_difficulty",
            "current": 0.5,
            "track_id": "MonzaScaled",
            "laps": [
                {"lapTimeS": 41.2, "mixedDifficulty": False, "incident": False, "standingStart": False},
                {"lapTimeS": 41.0, "mixedDifficulty": False, "incident": False, "standingStart": False},
            ],
        }
        r_fast = json.loads(server.handle_line(json.dumps(fast_req).encode("utf-8")))
        self.assertTrue(r_fast["ok"] and r_fast["supported"])
        self.assertGreater(r_fast["difficulty"], 0.5)

        slow_req = {
            "schema": 1,
            "type": "recommend_difficulty",
            "current": 0.5,
            "track_id": "MonzaScaled",
            "laps": [
                {"lapTimeS": 46.8, "mixedDifficulty": False, "incident": False, "standingStart": False},
                {"lapTimeS": 46.5, "mixedDifficulty": False, "incident": False, "standingStart": False},
            ],
        }
        r_slow = json.loads(server.handle_line(json.dumps(slow_req).encode("utf-8")))
        self.assertTrue(r_slow["ok"] and r_slow["supported"])
        self.assertLess(r_slow["difficulty"], 0.5)

        # Server tactical prediction endpoint
        treq = {"schema": 1, "type": "predict_tactical_response", "features": [0.0] * 22}
        tr = json.loads(server.handle_line(json.dumps(treq).encode("utf-8")))
        self.assertTrue(tr["ok"] and len(tr["probabilities"]) == 5)
        self.assertAlmostEqual(sum(tr["probabilities"]), 1.0, places=4)
        self.assertIn("epistemic_js", tr)

    def test_v2_manifest_json_parity_matches_unity_runtime(self):
        py_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        art_dir = os.path.join(py_root, "artifacts")
        tac_path = os.path.join(art_dir, "tactical_response_manifest.json")
        m01_path = os.path.join(art_dir, "m01_pace_ensemble_manifest.json")
        if not (os.path.exists(tac_path) and os.path.exists(m01_path)):
            self.skipTest("Run training.release_gate first to populate artifacts/")

        with open(tac_path, encoding="utf-8") as f:
            tac_m = json.load(f)
        self.assertEqual(tac_m["schema_version"], 2)
        self.assertEqual(tac_m["arch_type"], "res_swiglu")
        self.assertGreaterEqual(len(tac_m["members"]), 5)
        temp = float(tac_m["temperature"])
        for vec in tac_m["parity_vectors"]:
            inp = np.asarray(vec["input"], dtype=np.float32)
            probs = []
            for mem in tac_m["members"]:
                logits = forward_manifest_member_numpy(tac_m, mem, inp)[0] / temp
                logits -= np.max(logits)
                p = np.exp(logits)
                probs.append(p / p.sum())
            ens_p = np.mean(probs, axis=0)
            self.assertLess(float(np.max(np.abs(ens_p - np.asarray(vec["expected_output"])))), 1e-5)

        with open(m01_path, encoding="utf-8") as f:
            m01_m = json.load(f)
        self.assertEqual(m01_m["schema_version"], 2)
        self.assertEqual(m01_m["arch_type"], "res_swiglu")
        self.assertGreaterEqual(len(m01_m["members"]), 5)
        var_scale = float(m01_m.get("variance_scale", 1.0))
        for vec in m01_m["parity_vectors"]:
            inp = np.asarray(vec["input"], dtype=np.float32)
            means, vars_ = [], []
            for mem in m01_m["members"]:
                out = forward_manifest_member_numpy(m01_m, mem, inp)[0]
                means.append(float(out[0]))
                vars_.append(float(np.exp(np.clip(out[1], -9.0, -1.0))))
            ens_mean = float(np.clip(np.mean(means), 0.70, 1.60))
            tot_std = float(np.sqrt(max(1e-6, (np.mean(vars_) + np.var(means)) * var_scale)))
            self.assertLess(abs(ens_mean - vec["expected_output"][0]), 1e-5)
            self.assertLess(abs(tot_std - vec["expected_output"][1]), 1e-5)

    def test_unity_ingestion_filtering_and_class_domain_balancing(self):
        cols = [
            "encounter_id", "t", "track_id", "driver_id", "opponent_id",
            "opponent_is_ahead", "gap_m", "self_speed_ms", "opp_speed_ms", "closing_ms",
            "self_side", "opp_side", "corner_side", "brake_in_m", "curvature", "traffic_count",
            "style_support", "style_p_hold", "style_p_defend", "style_p_late",
            "style_p_switchback", "style_p_yield", "proposed_maneuver", "executed_maneuver",
            "target_side", "late_braking", "observed_response", "had_off_track",
            "safety_override_s", "aborted", "abort_reason",
        ]

        def mk(eid, obs="HoldLine", **over):
            row = {
                "encounter_id": eid, "t": "10.0", "track_id": "MonzaScaled",
                "driver_id": "VER", "opponent_id": "NOR", "opponent_is_ahead": "1",
                "gap_m": "12.0", "self_speed_ms": "70.0", "opp_speed_ms": "66.0", "closing_ms": "4.0",
                "self_side": "0", "opp_side": "0", "corner_side": "1", "brake_in_m": "80.0",
                "curvature": "0.01", "traffic_count": "0", "style_support": "4",
                "style_p_hold": "0.40", "style_p_defend": "0.20", "style_p_late": "0.15",
                "style_p_switchback": "0.15", "style_p_yield": "0.10",
                "proposed_maneuver": "AttackInside", "executed_maneuver": "AttackInside",
                "target_side": "1", "late_braking": "0", "observed_response": obs,
                "had_off_track": "0", "safety_override_s": "0.0", "aborted": "0", "abort_reason": "",
            }
            row.update({k: str(v) for k, v in over.items()})
            return row

        rows = [
            mk("e1", obs="HoldLine"),
            mk("e1", obs="HoldLine"),  # exact duplicate -> deduplicated
            mk("e2", obs="DefendInside"),
            mk("e3", obs="Switchback"),
            mk("e4", obs="HoldLine", self_speed_ms="4.0"),  # stopped artifact -> filtered
            mk("e5", obs="HoldLine", gap_m="95.0"),  # impossible gap -> filtered
            mk("e6", obs="HoldLine", proposed_maneuver="PassStraight", gap_m="45.0", closing_ms="-3.0"),  # passive straight -> 0.35
            mk("e7", obs="HoldLine", had_off_track="1"),  # off-track -> 0.50
            mk("e8", obs="HoldLine", aborted="1", abort_reason="fast S-bend"),  # passive S-bend abort -> 0.65
        ]
        with tempfile.TemporaryDirectory() as tmp:
            csv_path = os.path.join(tmp, "tactical_encounters.csv")
            with open(csv_path, "w", newline="", encoding="utf-8") as f:
                w = csv.DictWriter(f, fieldnames=cols)
                w.writeheader()
                w.writerows(rows)

            xs, ys, _, _, _, srcs, quals, stats = _load_unity_encounters(tmp)
            self.assertEqual(stats["total_unique_rows"], 8)
            self.assertEqual(stats["filtered_low_speed"], 1)
            self.assertEqual(stats["filtered_invalid"], 1)
            self.assertEqual(stats["kept_rows"], 6)
            self.assertEqual(stats["attenuated_passive_straight"], 1)
            self.assertEqual(stats["attenuated_offtrack_or_override"], 1)
            self.assertEqual(stats["attenuated_passive_abort"], 1)
            self.assertEqual(len(xs), 6)
            self.assertTrue(all(s == "unity_ai_vs_ai" for s in srcs))
            self.assertAlmostEqual(quals[0], 1.0, places=5)
            self.assertAlmostEqual(quals[3], 0.35, places=5)
            self.assertAlmostEqual(quals[4], 0.50, places=5)
            self.assertAlmostEqual(quals[5], 0.65, places=5)

        # Class/domain balancing under 95% Unity HoldLine skew + balanced synthetic slice
        y_uni = np.array([0] * 190 + [1] * 4 + [2] * 3 + [3] * 2 + [4] * 1, dtype=np.int64)
        y_sim = np.tile(np.arange(5, dtype=np.int64), 100)
        y_all = np.concatenate([y_uni, y_sim])
        sources = ["unity_ai_vs_ai"] * len(y_uni) + ["sim_ai_vs_ai"] * len(y_sim)
        idx = np.arange(len(y_all), dtype=np.int64)

        weights = compute_domain_class_weights(
            y_all, sources, idx, unity_domain_share=0.25, unity_inv_sqrt_power=0.5, sim_inv_sqrt_power=0.0
        )
        self.assertEqual(len(weights), len(y_all))
        self.assertTrue(np.all(np.isfinite(weights)) and np.all(weights > 0.0))
        self.assertAlmostEqual(float(np.mean(weights)), 1.0, places=4)
        uni_share = float(np.sum(weights[:len(y_uni)]) / np.sum(weights))
        self.assertAlmostEqual(uni_share, 0.25, places=4)
        # Minority Unity responses must receive strictly higher weight than HoldLine (class 0)
        w_uni_hold = float(np.mean(weights[:190]))
        w_uni_minority = float(np.mean(weights[190:len(y_uni)]))
        self.assertGreater(w_uni_minority, w_uni_hold * 2.0)

    def test_deployed_onnx_parity_and_ood_epistemic_separation(self):
        py_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        art_dir = os.path.join(py_root, "artifacts")
        unity_dir = os.path.abspath(os.path.join(py_root, "..", "Unity", "Assets", "StreamingAssets", "AIModels"))
        tac_path = os.path.join(art_dir, "tactical_response_manifest.json")
        m01_path = os.path.join(art_dir, "m01_pace_ensemble_manifest.json")
        if not (os.path.exists(tac_path) and os.path.exists(m01_path)):
            self.skipTest("Run training.release_gate first to populate artifacts/")

        # Unity StreamingAssets manifests must match Python artifacts identically after release_gate
        for fname in ("tactical_response_manifest.json", "m01_pace_ensemble_manifest.json", "m02_pace_table.json"):
            with open(os.path.join(art_dir, fname), encoding="utf-8") as fa, open(
                os.path.join(unity_dir, fname), encoding="utf-8"
            ) as fu:
                self.assertEqual(json.load(fa), json.load(fu), f"{fname} mismatch between artifacts and Unity StreamingAssets")

        with open(tac_path, encoding="utf-8") as f:
            tac_m = json.load(f)
        self.assertGreater(float(tac_m["epistemic_js_blend_low"]), 0.0)
        self.assertLess(float(tac_m["epistemic_js_blend_low"]), float(tac_m["max_epistemic_js"]))

        so = ort.SessionOptions()
        so.intra_op_num_threads = 1
        so.inter_op_num_threads = 1
        temp = float(tac_m["temperature"])

        # ONNX Runtime vs JSON numpy forward parity < 1e-5 + OOD JS separation on deployed 5x tactical ensemble
        tac_sessions = [
            ort.InferenceSession(os.path.join(unity_dir, mem["onnx_file"]), sess_options=so, providers=["CPUExecutionProvider"])
            for mem in tac_m["members"]
        ]
        id_x = np.asarray([v["input"] for v in tac_m["parity_vectors"]], dtype=np.float32)
        expected = np.asarray([v["expected_output"] for v in tac_m["parity_vectors"]], dtype=np.float32)

        def eval_tac(batch):
            member_probs = []
            for sess in tac_sessions:
                logits = sess.run(["logits"], {"features": batch})[0] / np.float32(temp)
                logits -= np.max(logits, axis=-1, keepdims=True)
                p = np.exp(logits)
                member_probs.append(p / np.sum(p, axis=-1, keepdims=True))
            stack = np.stack(member_probs, axis=0)
            mean_p = np.mean(stack, axis=0)
            h_mean = -np.sum(mean_p * np.log(np.clip(mean_p, 1e-7, 1.0)), axis=-1)
            h_mem = -np.sum(stack * np.log(np.clip(stack, 1e-7, 1.0)), axis=-1)
            js = np.maximum(0.0, h_mean - np.mean(h_mem, axis=0))
            return mean_p, js

        id_p, id_js = eval_tac(id_x)
        self.assertLess(float(np.max(np.abs(id_p - expected))), 1e-5)

        ood_x = id_x.copy()
        ood_x[:, 1] = 4.0
        ood_x[:, 4] = 5.0
        ood_x[:, 9] = 8.0
        _, ood_js = eval_tac(ood_x)
        self.assertGreater(float(np.mean(ood_js)), float(np.mean(id_js)) * 2.5)

        # ONNX Runtime parity < 1e-5 + OOD disagreement separation on deployed 5x M01 pace ensemble
        with open(m01_path, encoding="utf-8") as f:
            m01_m = json.load(f)
        m01_sessions = [
            ort.InferenceSession(os.path.join(unity_dir, mem["onnx_file"]), sess_options=so, providers=["CPUExecutionProvider"])
            for mem in m01_m["members"]
        ]
        m01_id_x = np.asarray([v["input"] for v in m01_m["parity_vectors"]], dtype=np.float32)
        m01_exp = np.asarray([v["expected_output"] for v in m01_m["parity_vectors"]], dtype=np.float32)
        var_scale = float(m01_m.get("variance_scale", 1.0))

        def eval_m01(batch):
            means, vars_ = [], []
            for sess in m01_sessions:
                in_name = sess.get_inputs()[0].name
                out = sess.run(None, {in_name: batch})[0]
                means.append(out[:, 0])
                vars_.append(np.exp(np.clip(out[:, 1], -9.0, -1.0)))
            means_arr = np.stack(means, axis=0)
            vars_arr = np.stack(vars_, axis=0)
            ens_mean = np.clip(np.mean(means_arr, axis=0), 0.70, 1.60)
            dis = np.std(means_arr, axis=0)
            tot_std = np.sqrt(np.maximum(1e-6, (np.mean(vars_arr, axis=0) + np.var(means_arr, axis=0)) * var_scale))
            return ens_mean, tot_std, dis

        m_mean, m_std, id_dis = eval_m01(m01_id_x)
        self.assertLess(float(np.max(np.abs(m_mean - m01_exp[:, 0]))), 1e-5)
        self.assertLess(float(np.max(np.abs(m_std - m01_exp[:, 1]))), 1e-5)

        m01_ood_x = m01_id_x.copy()
        m01_ood_x[:, :5] = 2.5
        m01_ood_x[:, 10] = 2.5
        m01_ood_x[:, 11] = 0.8
        _, _, ood_dis = eval_m01(m01_ood_x)
        self.assertGreater(float(np.mean(ood_dis)), float(np.mean(id_dis)) * 2.0)

    def test_sota_tabular_ema_scheduler_and_anchored_prior(self):
        torch.manual_seed(7)
        model = TabularResSwiGLUNet(
            in_dim=8,
            out_dim=5,
            feature_mean=np.zeros(8, dtype=np.float32),
            feature_std=np.ones(8, dtype=np.float32),
            hidden_dim=16,
            ff_dim=24,
            num_blocks=1,
            num_frequencies=2,
            prior_skip_mode="none",
        )
        groups = build_adamw_param_groups(model, weight_decay=0.05)
        self.assertEqual(len(groups), 2)
        self.assertGreater(len(groups[0]["params"]), 0)
        self.assertGreater(len(groups[1]["params"]), 0)
        self.assertEqual(groups[0]["weight_decay"], 0.05)
        self.assertEqual(groups[1]["weight_decay"], 0.0)

        opt = torch.optim.AdamW(groups, lr=1e-3)
        sched = make_warmup_cosine_scheduler(opt, total_epochs=20, warmup_epochs=4, min_lr_ratio=0.05)
        lrs = []
        for _ in range(20):
            lrs.append(opt.param_groups[0]["lr"])
            opt.step()
            sched.step()
        self.assertLess(lrs[0], lrs[3])       # warms up
        self.assertGreater(lrs[3], lrs[-1])   # cosine decays

        anchor = AnchoredPriorRegularizer(model, strength=1e-2, plr_strength=1e-2)
        self.assertAlmostEqual(float(anchor.penalty().item()), 0.0, places=7)

        ema = ModelEMA(model, decay=0.9)
        orig_w = model.in_proj.weight.detach().clone()
        with torch.no_grad():
            model.in_proj.weight.add_(1.0)
        self.assertGreater(float(anchor.penalty().item()), 0.0)
        ema.update(model)
        backup = ema.swap_into(model)
        ema_w = model.in_proj.weight.detach().clone()
        # EMA weight sits strictly between original and shifted live weight
        self.assertGreater(float(torch.mean(ema_w - orig_w).item()), 0.0)
        self.assertLess(float(torch.mean(ema_w - orig_w).item()), 1.0)
        ModelEMA.restore(model, backup)
        self.assertTrue(torch.allclose(model.in_proj.weight, orig_w + 1.0))


if __name__ == "__main__":
    unittest.main()
