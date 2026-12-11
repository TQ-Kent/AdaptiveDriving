"""Export per-run, per-seed, and paired statistical outputs for reproducible scientific handoff.

Reads the shipped ONNX/JSON artifacts in Python/artifacts/ (no retraining) and writes:
  - Python/evaluation/per_run_challenge_results.csv
  - Python/evaluation/per_seed_tactical_results.csv
  - Python/evaluation/statistical_summary.json

Run from Python/:
    python -m evaluation.export_per_run_outputs
"""
from __future__ import annotations

import csv
import hashlib
import json
import math
import os
import sys
from typing import Dict, List, Tuple

import numpy as np
import onnx
import onnxruntime as ort
import sklearn
import torch

from evaluation.evaluate_all import OnnxM01Ensemble, OnnxTacticalPredictor, _mpc_select_difficulty
from training.calibrate_m02 import query_m02_table
from training.dataset_builder import build_tactical_dataset, group_train_val_split
from training.track_kinematics import (
    BOT_FAMILIES,
    CIRCUITS,
    ai_true_lap_time_s,
    encode_tactical_features,
    rollout_duel_branch_outcome,
    sample_true_opponent_response,
    template_response_probs,
)
from training.train_tactical_response import _template_probs_batch


def _sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def _bootstrap_ci(vals: np.ndarray, n_boot: int = 5000, seed: int = 0) -> Dict[str, float]:
    arr = np.asarray(vals, dtype=np.float64)
    rng = np.random.default_rng(seed)
    idx = rng.integers(0, len(arr), size=(n_boot, len(arr)))
    means = arr[idx].mean(axis=1)
    return {
        "n": int(len(arr)),
        "mean": round(float(arr.mean()), 4),
        "ci95_lo": round(float(np.percentile(means, 2.5)), 4),
        "ci95_hi": round(float(np.percentile(means, 97.5)), 4),
        "sd": round(float(arr.std(ddof=1)), 4) if len(arr) > 1 else 0.0,
        "median": round(float(np.median(arr)), 4),
        "iqr": round(float(np.percentile(arr, 75) - np.percentile(arr, 25)), 4),
    }


def _paired_stats(a: np.ndarray, b: np.ndarray, n_boot: int = 5000, n_perm: int = 10000) -> Dict[str, float]:
    diff = np.asarray(a, dtype=np.float64) - np.asarray(b, dtype=np.float64)
    ci = _bootstrap_ci(diff, n_boot=n_boot, seed=0)
    sd = float(diff.std(ddof=1))
    t_stat = float(diff.mean() / (sd / math.sqrt(len(diff)))) if sd > 0 else 0.0
    rng = np.random.default_rng(1)
    signs = rng.choice([-1.0, 1.0], size=(n_perm, len(diff)))
    perm_means = (signs * diff).mean(axis=1)
    p_perm = float(np.mean(np.abs(perm_means) >= abs(diff.mean())))
    return {
        **ci,
        "t_stat": round(t_stat, 3),
        "p_perm": p_perm,
    }


def _exact_mcnemar(b01: int, b10: int) -> Tuple[float, float]:
    n = b01 + b10
    if n == 0:
        return 0.0, 1.0
    k = min(b01, b10)
    p_exact = min(1.0, 2.0 * sum(math.comb(n, i) * (0.5 ** n) for i in range(k + 1)))
    z_cc = max(0.0, abs(b01 - b10) - 1.0) / math.sqrt(n)
    return round(z_cc, 3), p_exact


def export_challenge_per_run(m01: OnnxM01Ensemble, m02_asset: Dict, out_csv: str, seed: int = 303) -> Dict:
    planners = ("FixedDefault", "RuleBasedA08", "PredictiveMPC", "PredictiveMPC_NoBias")
    modes = ("CompetitiveSeason", "AdaptiveTraining")
    rows: List[Dict] = []
    grouped: Dict[str, Dict[str, List[Dict]]] = {m: {p: [] for p in planners} for m in modes}

    for mode in modes:
        for pname in planners:
            rng = np.random.default_rng(seed)
            for track_id, circuit in CIRCUITS.items():
                for bname, bot in BOT_FAMILIES.items():
                    for run_idx in range(12):
                        n_prac = int(rng.choice([0, 2, 5]))
                        player_true_bias_s = float(rng.normal(0.0, 1.1))
                        base_norm = float(np.clip(bot.base_pace_norm + rng.normal(0.0, 0.04), 0.94, 1.35))
                        recent_clean: List[float] = []
                        personal_b_s = 0.0
                        for lap in range(n_prac):
                            l_norm = base_norm + bot.learning_rate_per_lap * lap + float(rng.normal(0.0, bot.lap_noise_std))
                            l_s = l_norm * circuit.ref_lap_s + player_true_bias_s
                            if pname == "PredictiveMPC":
                                base_pred_s = l_norm * circuit.ref_lap_s
                                personal_b_s = float(np.clip(0.60 * personal_b_s + 0.40 * (l_s - base_pred_s), -3.5, 3.5))
                            recent_clean.insert(0, l_norm)
                            recent_clean = recent_clean[:5]

                        prior = 1.10
                        rolling = (
                            (len(recent_clean) / (len(recent_clean) + 3.0)) * float(np.mean(recent_clean))
                            + (3.0 / (len(recent_clean) + 3.0)) * prior
                            if recent_clean
                            else prior
                        )
                        current_d = 0.50

                        if pname == "FixedDefault" or n_prac == 0:
                            chosen_d = current_d
                        elif pname == "RuleBasedA08":
                            target_ai = rolling * circuit.ref_lap_s
                            grid = np.linspace(0.0, 1.0, 101)
                            chosen_d = float(min(grid, key=lambda d: abs(query_m02_table(m02_asset, track_id, float(d), False)[0] - target_ai)))
                        else:
                            coarse = list(np.round(np.linspace(0.0, 1.0, 11), 2))
                            best_c = _mpc_select_difficulty(m01, m02_asset, track_id, circuit.ref_lap_s, recent_clean, rolling, personal_b_s, current_d, coarse)
                            fine = [float(np.clip(best_c + k * 0.02, 0.0, 1.0)) for k in range(-4, 5)]
                            chosen_d = _mpc_select_difficulty(m01, m02_asset, track_id, circuit.ref_lap_s, recent_clean, rolling, personal_b_s, current_d, fine)

                        locked_d = chosen_d
                        race_d = locked_d
                        since_change = 2
                        clean_since_inc = 1
                        live_changes = 0
                        violations = 0
                        lap_errs = []

                        for rlap in range(8):
                            p_norm = (
                                base_norm
                                + bot.learning_rate_per_lap * min(6, n_prac + rlap)
                                + bot.pace_drift_per_lap * max(0, rlap - 3)
                                + float(rng.normal(0.0, bot.lap_noise_std))
                            )
                            p_lap_s = p_norm * circuit.ref_lap_s + player_true_bias_s
                            ai_lap_s = ai_true_lap_time_s(circuit, race_d, 0.0, False)
                            lap_errs.append(max(0.0, abs(ai_lap_s - p_lap_s) - 0.25))

                            if mode == "CompetitiveSeason" and abs(race_d - locked_d) > 1e-6:
                                violations += 1

                            had_inc = bool(rng.random() < bot.incident_prob)
                            if not had_inc:
                                recent_clean.insert(0, p_lap_s / circuit.ref_lap_s)
                                recent_clean = recent_clean[:5]
                                clean_since_inc += 1
                            else:
                                clean_since_inc = 0
                            since_change += 1

                            if mode == "AdaptiveTraining" and pname != "FixedDefault":
                                rem = 8 - (rlap + 1)
                                if rem > 2 and clean_since_inc >= 1 and since_change >= 2 and len(recent_clean) >= 1:
                                    rolling = (len(recent_clean) / (len(recent_clean) + 3.0)) * float(np.mean(recent_clean)) + (3.0 / (len(recent_clean) + 3.0)) * prior
                                    cands = [float(np.clip(race_d + s, 0.0, 1.0)) for s in (-0.02, 0.0, 0.02)]
                                    if pname == "RuleBasedA08":
                                        target_ai = rolling * circuit.ref_lap_s
                                        new_d = float(min(cands, key=lambda d: abs(query_m02_table(m02_asset, track_id, d, False)[0] - target_ai)))
                                    else:
                                        new_d = _mpc_select_difficulty(m01, m02_asset, track_id, circuit.ref_lap_s, recent_clean, rolling, personal_b_s, race_d, cands)
                                    if abs(new_d - race_d) > 1e-5:
                                        race_d = new_d
                                        live_changes += 1
                                        since_change = 0

                        bucket = "0_clean" if n_prac == 0 else ("1_to_3_clean" if n_prac <= 3 else "gt_3_clean")
                        rec = {
                            "mode": mode,
                            "planner": pname,
                            "track_id": track_id,
                            "bot_family": bname,
                            "is_holdout": int(bot.holdout),
                            "run_idx": run_idx,
                            "practice_laps": n_prac,
                            "evidence_bucket": bucket,
                            "mean_band_error_s": round(float(np.mean(lap_errs)), 6),
                            "live_changes": live_changes,
                            "fairness_violations": violations,
                        }
                        rows.append(rec)
                        grouped[mode][pname].append(rec)

    with open(out_csv, "w", newline="", encoding="utf-8") as f:
        writer = csv.DictWriter(f, fieldnames=list(rows[0].keys()))
        writer.writeheader()
        writer.writerows(rows)

    summary = {}
    for mode in modes:
        msum = {}
        for pname in planners:
            g = grouped[mode][pname]
            all_vals = np.array([r["mean_band_error_s"] for r in g])
            buckets = {}
            for b in ("0_clean", "1_to_3_clean", "gt_3_clean"):
                bv = np.array([r["mean_band_error_s"] for r in g if r["evidence_bucket"] == b])
                buckets[b] = _bootstrap_ci(bv)
            msum[pname] = {
                "overall": _bootstrap_ci(all_vals),
                "by_bucket": buckets,
                "live_changes_total": int(sum(r["live_changes"] for r in g)),
                "fairness_violations_total": int(sum(r["fairness_violations"] for r in g)),
            }

        mpc_rows = grouped[mode]["PredictiveMPC"]
        nob_rows = grouped[mode]["PredictiveMPC_NoBias"]
        rule_rows = grouped[mode]["RuleBasedA08"]
        fix_rows = grouped[mode]["FixedDefault"]

        mpc_v = np.array([r["mean_band_error_s"] for r in mpc_rows])
        nob_v = np.array([r["mean_band_error_s"] for r in nob_rows])
        rule_v = np.array([r["mean_band_error_s"] for r in rule_rows])
        fix_v = np.array([r["mean_band_error_s"] for r in fix_rows])

        ho_mask = np.array([bool(r["is_holdout"]) for r in mpc_rows])
        ev_mask = np.array([r["evidence_bucket"] != "0_clean" for r in mpc_rows])

        msum["paired_comparisons"] = {
            "MPC_minus_Rule_all": _paired_stats(mpc_v, rule_v),
            "MPC_minus_Rule_with_evidence": _paired_stats(mpc_v[ev_mask], rule_v[ev_mask]),
            "MPC_minus_Rule_holdout": _paired_stats(mpc_v[ho_mask], rule_v[ho_mask]),
            "MPC_minus_Fixed_all": _paired_stats(mpc_v, fix_v),
            "MPC_minus_Fixed_with_evidence": _paired_stats(mpc_v[ev_mask], fix_v[ev_mask]),
            "MPC_minus_Fixed_holdout": _paired_stats(mpc_v[ho_mask], fix_v[ho_mask]),
            "MPC_NoBias_minus_Rule_all": _paired_stats(nob_v, rule_v),
        }
        summary[mode] = msum
    return summary


def _simulate_tactical_duels(neural_pred: OnnxTacticalPredictor, seed: int) -> Dict[str, List[Tuple]]:
    out = {}
    for variant in ("NonInteractiveLookahead", "ActionConditionedTemplate", "ActionConditionedNeural"):
        rng = np.random.default_rng(seed)
        duels = []
        for cname, circuit in CIRCUITS.items():
            for bname, bot in BOT_FAMILIES.items():
                neutral = np.array([1.8, 1.1, 0.9, 0.7, 0.5], dtype=np.float64)
                counts_a, counts_b = neutral.copy(), neutral.copy()
                obs_a, obs_b = 0, 0
                for _ in range(60):
                    opp_ahead = bool(rng.random() < 0.52)
                    corner_side = float(rng.choice([-1.0, 1.0]))
                    gap_mag = float(rng.uniform(5.0, 20.0))
                    gap_m = gap_mag if opp_ahead else -gap_mag
                    self_v = float(rng.uniform(46.0, 74.0))
                    closing = float(rng.uniform(0.5, 11.0))
                    opp_v = self_v - closing if opp_ahead else self_v + closing
                    brake_in = float(rng.uniform(35.0, 115.0))
                    traffic = int(rng.choice([0, 1, 2], p=[0.70, 0.22, 0.08]))

                    counts = counts_a if opp_ahead else counts_b
                    n_obs = obs_a if opp_ahead else obs_b
                    style_p = counts / counts.sum()
                    style_unc = 1.0 / (1.0 + n_obs * 0.35)

                    if opp_ahead:
                        cands = [("HoldLine", 0.0, False), ("AttackInside", corner_side, True), ("AttackOutside", -corner_side, False), ("Switchback", -corner_side, False)]
                    else:
                        cands = [("HoldLine", 0.0, False), ("DefendInside", corner_side, False)]

                    if traffic >= 2 and variant in ("ActionConditionedTemplate", "ActionConditionedNeural"):
                        chosen = ("HoldLine", 0.0, False)
                    elif variant == "NonInteractiveLookahead":
                        best_u, chosen = -1e9, cands[0]
                        for cm, ts, late in cands:
                            if late and closing ** 2 / (2.0 * 0.8 * 26.0) > max(0.0, gap_mag - 5.0):
                                continue
                            m_s, ev, rk = rollout_duel_branch_outcome(circuit, opp_ahead, gap_m, self_v, opp_v, 0.0, 0.0, corner_side, cm, ts, late, 0)
                            u = m_s + 0.02 * ev - 0.45 * rk - (0.05 if ts != 0.0 else 0.0)
                            if u > best_u:
                                best_u, chosen = u, (cm, ts, late)
                    else:
                        best_u, chosen = -1e9, cands[0]
                        for cm, ts, late in cands:
                            if late and closing ** 2 / (2.0 * 0.8 * 26.0) > max(0.0, gap_mag - 5.0):
                                continue
                            if variant == "ActionConditionedNeural":
                                feat = encode_tactical_features(
                                    opp_ahead, gap_m, self_v, opp_v, closing, 0.0, 0.0, corner_side,
                                    brake_in, circuit.mean_curvature, traffic, style_p, style_unc, ts, late, cm
                                )
                                probs, _ = neural_pred.predict_with_uncertainty(feat)
                            else:
                                probs = template_response_probs(opp_ahead, closing, cm, style_p, style_unc)
                            em = ee = er = 0.0
                            for ri in range(5):
                                ms, ev, rk = rollout_duel_branch_outcome(circuit, opp_ahead, gap_m, self_v, opp_v, 0.0, 0.0, corner_side, cm, ts, late, ri)
                                em += float(probs[ri]) * ms
                                ee += float(probs[ri]) * ev
                                er += float(probs[ri]) * rk
                            u = em + 0.025 * ee - 0.58 * er - (0.045 if ts != 0.0 else 0.0)
                            if u > best_u:
                                best_u, chosen = u, (cm, ts, late)

                    cm, ts, late = chosen
                    actual_resp = sample_true_opponent_response(rng, bot, opp_ahead, gap_m, closing, brake_in, circuit.mean_curvature, cm, ts, corner_side)
                    real_margin, _, real_risk = rollout_duel_branch_outcome(circuit, opp_ahead, gap_m, self_v, opp_v, 0.0, 0.0, corner_side, cm, ts, late, actual_resp)
                    had_abort = late and real_risk > 0.36
                    contact_p = max(0.0, real_risk - 0.28) * 0.45
                    had_contact = bool(rng.random() < contact_p) and not had_abort
                    had_off = bool(rng.random() < (0.035 if late else 0.012))
                    clean_pass = not had_contact and not had_off and not had_abort and opp_ahead and cm != "HoldLine" and real_margin > 0.0
                    clean_def = not had_contact and not had_off and not had_abort and (not opp_ahead) and real_margin >= -0.02
                    duels.append((cname, bname, bot.holdout, opp_ahead, clean_pass, clean_def, had_contact))

                    counts[:] = neutral + (counts - neutral) * 0.96
                    counts[actual_resp] += 1.0
                    if opp_ahead:
                        obs_a += 1
                    else:
                        obs_b += 1
        out[variant] = duels
    return out


def export_tactical_per_seed(neural_pred: OnnxTacticalPredictor, out_csv: str, seeds: Tuple[int, ...] = (77, 78, 79, 80, 81)) -> Dict:
    csv_rows = []
    seed_summaries = []
    family_breakdown_seed77 = {}
    tot_b01 = tot_b10 = tot_tpl_def = tot_nn_def = tot_n_def = 0
    tot_tpl_pass = tot_nn_pass = tot_n_att = 0

    for seed in seeds:
        duels = _simulate_tactical_duels(neural_pred, seed)
        tpl = duels["ActionConditionedTemplate"]
        nn = duels["ActionConditionedNeural"]
        look = duels["NonInteractiveLookahead"]

        tpl_def = [d[5] for d in tpl if not d[3]]
        nn_def = [d[5] for d in nn if not d[3]]
        tpl_pass = [d[4] for d in tpl if d[3]]
        nn_pass = [d[4] for d in nn if d[3]]
        b01 = sum(1 for t, n in zip(tpl_def, nn_def) if (not t) and n)
        b10 = sum(1 for t, n in zip(tpl_def, nn_def) if t and (not n))
        z_cc, p_exact = _exact_mcnemar(b01, b10)

        tot_b01 += b01
        tot_b10 += b10
        tot_tpl_def += sum(tpl_def)
        tot_nn_def += sum(nn_def)
        tot_n_def += len(nn_def)
        tot_tpl_pass += sum(tpl_pass)
        tot_nn_pass += sum(nn_pass)
        tot_n_att += len(nn_pass)

        srow = {
            "scope": "seed_total",
            "seed": seed,
            "bot_family": "ALL",
            "is_holdout": -1,
            "n_duels": len(nn),
            "n_attack": len(nn_pass),
            "n_defense": len(nn_def),
            "tpl_clean_pass_rate": round(float(np.mean(tpl_pass)), 4),
            "nn_clean_pass_rate": round(float(np.mean(nn_pass)), 4),
            "tpl_clean_defense_rate": round(float(np.mean(tpl_def)), 4),
            "nn_clean_defense_rate": round(float(np.mean(nn_def)), 4),
            "mcnemar_b01_nn_wins": b01,
            "mcnemar_b10_tpl_wins": b10,
            "mcnemar_p_exact": p_exact,
        }
        csv_rows.append(srow)
        seed_summaries.append(srow)

        if seed == 77:
            for bname, bot in BOT_FAMILIES.items():
                ld = [d[5] for d in look if (not d[3]) and d[1] == bname]
                td = [d[5] for d in tpl if (not d[3]) and d[1] == bname]
                nd = [d[5] for d in nn if (not d[3]) and d[1] == bname]
                tp = [d[4] for d in tpl if d[3] and d[1] == bname]
                np_ = [d[4] for d in nn if d[3] and d[1] == bname]
                fb01 = sum(1 for t, n in zip(td, nd) if (not t) and n)
                fb10 = sum(1 for t, n in zip(td, nd) if t and (not n))
                _, fp = _exact_mcnemar(fb01, fb10)
                frow = {
                    "scope": "seed77_family",
                    "seed": 77,
                    "bot_family": bname,
                    "is_holdout": int(bot.holdout),
                    "n_duels": len(nd) + len(np_),
                    "n_attack": len(np_),
                    "n_defense": len(nd),
                    "tpl_clean_pass_rate": round(float(np.mean(tp)), 4),
                    "nn_clean_pass_rate": round(float(np.mean(np_)), 4),
                    "tpl_clean_defense_rate": round(float(np.mean(td)), 4),
                    "nn_clean_defense_rate": round(float(np.mean(nd)), 4),
                    "mcnemar_b01_nn_wins": fb01,
                    "mcnemar_b10_tpl_wins": fb10,
                    "mcnemar_p_exact": fp,
                }
                csv_rows.append(frow)
                family_breakdown_seed77[bname] = {
                    **frow,
                    "lookahead_clean_defense_rate": round(float(np.mean(ld)), 4),
                }

    with open(out_csv, "w", newline="", encoding="utf-8") as f:
        writer = csv.DictWriter(f, fieldnames=list(csv_rows[0].keys()))
        writer.writeheader()
        writer.writerows(csv_rows)

    z5 = max(0.0, abs(tot_b01 - tot_b10) - 1.0) / math.sqrt(tot_b01 + tot_b10)
    p5 = math.erfc(z5 / math.sqrt(2.0))
    return {
        "seeds": list(seeds),
        "per_seed": seed_summaries,
        "seed77_by_family": family_breakdown_seed77,
        "pooled": {
            "n_duels": int(tot_n_def + tot_n_att),
            "n_defense": int(tot_n_def),
            "n_attack": int(tot_n_att),
            "tpl_clean_defense_rate": round(tot_tpl_def / tot_n_def, 4),
            "nn_clean_defense_rate": round(tot_nn_def / tot_n_def, 4),
            "tpl_clean_pass_rate": round(tot_tpl_pass / tot_n_att, 4),
            "nn_clean_pass_rate": round(tot_nn_pass / tot_n_att, 4),
            "mcnemar_b01_nn_wins": int(tot_b01),
            "mcnemar_b10_tpl_wins": int(tot_b10),
            "mcnemar_z_cc": round(z5, 2),
            "mcnemar_p_two_sided": p5,
        },
    }


def export_holdout_scoring_paired(neural_pred: OnnxTacticalPredictor, unity_logs_dir: str) -> Dict:
    ds = build_tactical_dataset(seed=42, encounters_per_family=1600, unity_logs_dir=unity_logs_dir)
    _, _, ho_idx = group_train_val_split(ds.run_ids, ds.is_holdout, val_frac=0.2, seed=42)
    X_ho, y_ho = ds.X[ho_idx], ds.y[ho_idx]
    nn_p = np.array([neural_pred.predict_probs(row) for row in X_ho])
    tpl_p = _template_probs_batch(X_ho)

    nn_nll = -np.log(np.clip(nn_p[np.arange(len(y_ho)), y_ho], 1e-7, 1.0))
    tpl_nll = -np.log(np.clip(tpl_p[np.arange(len(y_ho)), y_ho], 1e-7, 1.0))
    one_hot = np.eye(5)[y_ho]
    nn_br = np.sum((nn_p - one_hot) ** 2, axis=1)
    tpl_br = np.sum((tpl_p - one_hot) ** 2, axis=1)

    return {
        "n_holdout": int(len(y_ho)),
        "paired_nll_nn_minus_tpl": _paired_stats(nn_nll, tpl_nll),
        "paired_brier_nn_minus_tpl": _paired_stats(nn_br, tpl_br),
    }


def main() -> None:
    py_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    repo_root = os.path.dirname(py_root)
    art_dir = os.path.join(py_root, "artifacts")
    eval_dir = os.path.join(py_root, "evaluation")
    unity_logs = os.path.join(repo_root, "Unity", "Logs")
    unity_streaming = os.path.join(repo_root, "Unity", "Assets", "StreamingAssets", "AIModels")
    os.makedirs(eval_dir, exist_ok=True)

    with open(os.path.join(art_dir, "m02_pace_table.json"), encoding="utf-8") as f:
        m02_asset = json.load(f)
    tac_pred = OnnxTacticalPredictor(art_dir)
    m01_ens = OnnxM01Ensemble(art_dir)

    challenge_sum = export_challenge_per_run(
        m01_ens, m02_asset, os.path.join(eval_dir, "per_run_challenge_results.csv"), seed=303
    )
    tactical_sum = export_tactical_per_seed(
        tac_pred, os.path.join(eval_dir, "per_seed_tactical_results.csv"), seeds=(77, 78, 79, 80, 81)
    )
    scoring_sum = export_holdout_scoring_paired(tac_pred, unity_logs)

    artifact_hashes = {}
    for fname in ("tactical_response_manifest.json", "m01_pace_ensemble_manifest.json", "m02_pace_table.json"):
        p_art = _sha256_file(os.path.join(art_dir, fname))
        u_art = _sha256_file(os.path.join(unity_streaming, fname))
        artifact_hashes[fname] = {
            "python_artifacts_sha256": p_art,
            "unity_streaming_sha256": u_art,
            "identical": p_art == u_art,
        }

    # Exact MACs for 1-block ResSwiGLU tactical ensemble: 22 inputs -> 110 PLR -> 32 hidden, ff=48, 5 outputs
    macs_per_member = 110 * 32 + 32 * 48 + 32 * 48 + 48 * 32 + 32 * 5
    full_summary = {
        "environment": {
            "python": sys.version.split()[0],
            "numpy": np.__version__,
            "torch": torch.__version__,
            "scikit_learn": sklearn.__version__,
            "onnx": onnx.__version__,
            "onnxruntime": ort.__version__,
        },
        "seeds": {
            "tactical_training": 42,
            "m02_calibration": 202,
            "m01_training": 101,
            "tactical_duel_benchmark": 77,
            "tactical_multiseed": [77, 78, 79, 80, 81],
            "challenge_benchmark": 303,
            "bootstrap_ci": 0,
            "permutation_test": 1,
        },
        "artifact_sha256": artifact_hashes,
        "compute_budget": {
            "tactical_macs_per_member": macs_per_member,
            "tactical_macs_5x_ensemble": 5 * macs_per_member,
            "worst_case_21_cars_4_cands_10hz_calls_per_s": 21 * 4 * 10,
            "worst_case_21_cars_4_cands_10hz_macs_per_s": 21 * 4 * 10 * 5 * macs_per_member,
        },
        "holdout_scoring_paired": scoring_sum,
        "tactical_multiseed": tactical_sum,
        "challenge_adaptation": challenge_sum,
    }
    summary_path = os.path.join(eval_dir, "statistical_summary.json")
    with open(summary_path, "w", encoding="utf-8") as f:
        json.dump(full_summary, f, indent=2)

    print("Exported per_run_challenge_results.csv, per_seed_tactical_results.csv, statistical_summary.json")
    print("Competitive MPC vs Rule:", challenge_sum["CompetitiveSeason"]["paired_comparisons"]["MPC_minus_Rule_all"])
    print("Adaptive MPC vs Rule:", challenge_sum["AdaptiveTraining"]["paired_comparisons"]["MPC_minus_Rule_all"])
    print("Tactical 5-seed pooled:", tactical_sum["pooled"])


if __name__ == "__main__":
    main()
