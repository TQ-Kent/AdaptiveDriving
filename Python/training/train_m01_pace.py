"""Phase 5: Train M01 PlayerPacePredictor (5-member SOTA TabularResSwiGLU bootstrap ensemble), validate 1-step & H=3
M01+M02+M03 rollouts, benchmark against the non-neural rolling clean-pace estimator (A02/A08), and export ONNX + Unity
ModelManifest (`schema_version = 2`, T05-T07).

Upgrades over v1.2 vanilla ReLU MLP:
  - Periodic/Fourier numerical embeddings (PLR) + Pre-RMSNorm Residual SwiGLU blocks.
  - Rolling-pace residual skip head (guarantees cold-start stability even at 0 clean observations).
  - Seitzer et al. (ICLR 2022) beta-NLL loss (beta=0.5) for balanced mean accuracy & variance quality.
  - Rollout-aware H=3 autoregressive training eliminating the predicted-mask ([0, 1, ...]) train/eval shift.
  - 5-member run-level bootstrap ensemble + split-conformal post-hoc variance calibration targeting ~90% coverage.
"""
from __future__ import annotations

import json
import math
import os
import time
from typing import Dict, List, Optional, Tuple

import numpy as np
import torch
import torch.nn as nn

from .calibrate_m02 import query_m02_table
from .dataset_builder import (
    PACE_FEATURE_NAMES,
    PaceDataset,
    build_pace_dataset,
    fit_standardizer,
    group_train_val_split,
)
from .sota_tabular import (
    ARCH_TYPE_RES_SWIGLU,
    SCHEMA_VERSION,
    ModelEMA,
    TabularResSwiGLUNet,
    build_adamw_param_groups,
    configure_cpu_torch,
    export_member_onnx,
    extract_res_swiglu_spec,
    forward_manifest_member_numpy,
    make_warmup_cosine_scheduler,
)
from .track_kinematics import DRIVER_VERSION


def beta_gaussian_nll_loss(
    mean_pred: torch.Tensor,
    log_var_raw: torch.Tensor,
    target_raw: torch.Tensor,
    beta: float = 0.5,
) -> torch.Tensor:
    """Seitzer et al. (ICLR 2022) beta-NLL: weights Gaussian NLL gradients by sg(var^beta)."""
    log_var = log_var_raw.clamp(-9.0, -1.0)
    var = torch.exp(log_var)
    nll = 0.5 * (log_var + (target_raw - mean_pred) ** 2 / var)
    return torch.mean(nll * (var.detach() ** beta))


def raw_gaussian_nll_loss(
    mean_pred: torch.Tensor,
    log_var_raw: torch.Tensor,
    target_raw: torch.Tensor,
) -> torch.Tensor:
    """Proper scoring rule (pure NLL) used for validation checkpoint selection."""
    log_var = log_var_raw.clamp(-9.0, -1.0)
    return torch.mean(0.5 * (log_var + (target_raw - mean_pred) ** 2 * torch.exp(-log_var)))


def _pack_rollout_tensors(sequences: List[Dict]) -> Tuple[torch.Tensor, torch.Tensor, torch.Tensor, torch.Tensor]:
    init_x = torch.from_numpy(np.asarray([s["init_features"] for s in sequences], dtype=np.float32))
    fut_y = torch.from_numpy(np.asarray([s["future_norms"] for s in sequences], dtype=np.float32))
    fut_tr = torch.from_numpy(np.asarray([[1.0 if f else 0.0 for f in s["future_traffic"]] for s in sequences], dtype=np.float32))
    fut_q = torch.from_numpy(np.asarray([[1.0 if f else 0.0 for f in s["future_quali"]] for s in sequences], dtype=np.float32))
    return init_x, fut_y, fut_tr, fut_q


def _rollout_step_loss(
    model: TabularResSwiGLUNet,
    init_x: torch.Tensor,
    fut_y: torch.Tensor,
    fut_tr: torch.Tensor,
    fut_q: torch.Tensor,
    use_beta: bool = True,
    beta: float = 0.5,
) -> torch.Tensor:
    """Autoregressive H=3 rollout loss mirroring Unity M03 (predicted slot gets real_mask=0.0)."""
    feat = init_x.clone()
    step_weights = (0.85, 1.05, 1.10)
    total_loss = torch.zeros((), dtype=torch.float32)
    for h in range(3):
        feat[:, 14] = fut_tr[:, h]
        feat[:, 15] = fut_q[:, h]
        out = model(feat)
        step_loss = (
            beta_gaussian_nll_loss(out[:, 0], out[:, 1], fut_y[:, h], beta=beta)
            if use_beta
            else raw_gaussian_nll_loss(out[:, 0], out[:, 1], fut_y[:, h])
        )
        total_loss = total_loss + step_weights[h] * step_loss
        if h < 2:
            next_feat = feat.clone()
            next_feat[:, 1:5] = feat[:, 0:4]
            next_feat[:, 0] = out[:, 0].detach().clamp(0.70, 1.60)
            next_feat[:, 6:10] = feat[:, 5:9]
            next_feat[:, 5] = 0.0  # predicted, NOT real observation
            feat = next_feat
    return total_loss / sum(step_weights)


def predict_ensemble_numpy(
    models: List[TabularResSwiGLUNet],
    X_raw: np.ndarray,
    variance_scale: float = 1.0,
) -> Tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Exact ensemble decoding matching Unity `PlayerPaceEnsembleModel.Predict` (T07 parity)."""
    x_t = torch.from_numpy(np.asarray(X_raw, dtype=np.float32))
    m_means, m_vars = [], []
    with torch.no_grad():
        for m in models:
            out = m(x_t).numpy()
            m_means.append(out[:, 0])
            m_vars.append(np.exp(np.clip(out[:, 1], -9.0, -1.0)))
    m_means_arr = np.stack(m_means, axis=0)
    m_vars_arr = np.stack(m_vars, axis=0)
    ens_mean = np.clip(m_means_arr.mean(axis=0), 0.70, 1.60)
    aleatoric = m_vars_arr.mean(axis=0)
    epistemic = m_means_arr.var(axis=0)
    total_std = np.sqrt(np.maximum(1e-6, (aleatoric + epistemic) * float(variance_scale)))
    disagree = np.sqrt(epistemic)
    return ens_mean, total_std, disagree


def _calibrate_variance_scale(
    models: List[TabularResSwiGLUNet],
    X_va_raw: np.ndarray,
    y_va_raw: np.ndarray,
    va_seqs: Optional[List[Dict]] = None,
    target_z: float = 1.6448536,
) -> float:
    """Split-conformal post-hoc variance scaling over both 1-step & H=3 rollout validation residuals."""
    va_mean, va_std_raw, _ = predict_ensemble_numpy(models, X_va_raw, variance_scale=1.0)
    scores_1 = np.abs(y_va_raw - va_mean) / np.maximum(1e-4, va_std_raw)
    n1 = len(scores_1)
    q_lvl_1 = min(0.99, math.ceil((n1 + 1) * 0.90) / max(1, n1))
    q_1 = float(np.quantile(scores_1, q_lvl_1))

    q_eff = q_1
    if va_seqs:
        feats = np.asarray([s["init_features"] for s in va_seqs], dtype=np.float32).copy()
        fut_norms = np.asarray([s["future_norms"] for s in va_seqs], dtype=np.float64)
        fut_tr = np.asarray([[1.0 if f else 0.0 for f in s["future_traffic"]] for s in va_seqs], dtype=np.float32)
        fut_q = np.asarray([[1.0 if f else 0.0 for f in s["future_quali"]] for s in va_seqs], dtype=np.float32)
        h3_scores = []
        for h in range(3):
            feats[:, 14] = fut_tr[:, h]
            feats[:, 15] = fut_q[:, h]
            pm, ps, _ = predict_ensemble_numpy(models, feats, variance_scale=1.0)
            h3_scores.append(np.abs(fut_norms[:, h] - pm) / np.maximum(1e-4, ps))
            feats[:, 1:5] = feats[:, 0:4]
            feats[:, 0] = pm.astype(np.float32)
            feats[:, 6:10] = feats[:, 5:9]
            feats[:, 5] = 0.0
        scores_h3 = np.concatenate(h3_scores)
        nh = len(scores_h3)
        q_lvl_h = min(0.99, math.ceil((nh + 1) * 0.90) / max(1, nh))
        q_h = float(np.quantile(scores_h3, q_lvl_h))
        q_eff = 0.55 * q_1 + 0.45 * q_h

    # Safety factor guards against unseen erratic player-family shift while targeting 0.90 coverage cleanly
    scale = ((q_eff / target_z) ** 2) * 1.28
    return float(np.clip(scale, 0.70, 4.0))


def evaluate_multistep_rollouts(
    models: List[TabularResSwiGLUNet],
    sequences: List[Dict],
    m02_asset: Dict,
    variance_scale: float = 1.0,
) -> Dict:
    """Stage B: Vectorized H=3 M01+M02+M03 rollout evaluation on held-out sequences vs rolling baseline."""
    hold_seqs = [s for s in sequences if s["is_holdout"]]
    n = len(hold_seqs)
    if n == 0:
        return {
            "n_holdout_sequences": 0,
            "m01_mae_s_by_step": [0.0, 0.0, 0.0],
            "rolling_baseline_mae_s_by_step": [0.0, 0.0, 0.0],
            "m01_3step_gap_mae_s": 0.0,
            "interval_90_coverage": 0.0,
        }

    feats = np.asarray([s["init_features"] for s in hold_seqs], dtype=np.float32).copy()
    ref_s = np.asarray([s["ref_lap_s"] for s in hold_seqs], dtype=np.float64)
    rolling_est = np.asarray([s["rolling_est"] for s in hold_seqs], dtype=np.float64)
    fut_norms = np.asarray([s["future_norms"] for s in hold_seqs], dtype=np.float64)
    fut_traffic = np.asarray([[1.0 if f else 0.0 for f in s["future_traffic"]] for s in hold_seqs], dtype=np.float32)
    fut_quali = np.asarray([[1.0 if f else 0.0 for f in s["future_quali"]] for s in hold_seqs], dtype=np.float32)
    ai_lap_s = np.asarray([query_m02_table(m02_asset, s["track_id"], 0.65, False)[0] for s in hold_seqs], dtype=np.float64)

    m01_mae_by_step = []
    roll_mae_by_step = []
    covered_90 = []
    pred_gap_s = np.zeros(n, dtype=np.float64)
    true_gap_s = np.zeros(n, dtype=np.float64)

    for h in range(3):
        feats[:, 14] = fut_traffic[:, h]
        feats[:, 15] = fut_quali[:, h]
        p_mean, p_std, _ = predict_ensemble_numpy(models, feats, variance_scale=variance_scale)
        true_h = fut_norms[:, h]

        m01_mae_by_step.append(round(float(np.mean(np.abs(p_mean - true_h) * ref_s)), 3))
        roll_mae_by_step.append(round(float(np.mean(np.abs(rolling_est - true_h) * ref_s)), 3))
        covered_90.append(np.abs(p_mean - true_h) <= 1.6448536 * p_std)

        # M03 Analytical gap progression: g_{t+1} = g_t + T_player - T_AI
        pred_gap_s += p_mean * ref_s - ai_lap_s
        true_gap_s += true_h * ref_s - ai_lap_s

        # Append prediction into window with real_mask=0 (NEVER increment real evidence count!)
        feats[:, 1:5] = feats[:, 0:4]
        feats[:, 0] = p_mean.astype(np.float32)
        feats[:, 6:10] = feats[:, 5:9]
        feats[:, 5] = 0.0

    return {
        "n_holdout_sequences": n,
        "m01_mae_s_by_step": m01_mae_by_step,
        "rolling_baseline_mae_s_by_step": roll_mae_by_step,
        "m01_3step_gap_mae_s": round(float(np.mean(np.abs(pred_gap_s - true_gap_s))), 3),
        "interval_90_coverage": round(float(np.mean(np.concatenate(covered_90))), 4),
    }


def train_and_export_m01_ensemble(
    output_dir: str,
    m02_table_path: str,
    seed: int = 101,
    epochs: int = 60,
    n_members: int = 5,
) -> Dict:
    t_start = time.perf_counter()
    configure_cpu_torch(max_threads=1)
    torch.manual_seed(seed)
    np.random.seed(seed)
    os.makedirs(output_dir, exist_ok=True)

    with open(m02_table_path, encoding="utf-8") as f:
        m02_asset = json.load(f)

    ds: PaceDataset = build_pace_dataset(seed=seed, runs_per_family=70)
    tr_idx, va_idx, ho_idx = group_train_val_split(ds.run_ids, ds.is_holdout, val_frac=0.2, seed=seed)

    mean, std, fmin, fmax = fit_standardizer(ds.X[tr_idx])
    # Residual target scaling around rolling_clean_pace (feature 10): zero-mean residual preserves cold-start prior!
    tr_res = ds.y[tr_idx] - ds.X[tr_idx, 10]
    t_mean = 0.0
    t_std = float(max(1e-3, tr_res.std()))

    X_va_raw = ds.X[va_idx]
    y_va_raw = ds.y[va_idx]
    X_va_t = torch.from_numpy(X_va_raw)
    y_va_t = torch.from_numpy(y_va_raw)

    # Group training indices & rollout sequences strictly by run_id (zero run leakage across train/val)
    tr_run_to_rows: Dict[str, List[int]] = {}
    for i in tr_idx:
        tr_run_to_rows.setdefault(ds.run_ids[i], []).append(int(i))
    tr_run_keys = sorted(tr_run_to_rows.keys())
    va_run_set = {ds.run_ids[i] for i in va_idx}

    tr_run_to_seqs: Dict[str, List[Dict]] = {}
    va_seqs: List[Dict] = []
    for seq in ds.train_rollout_sequences:
        rid = seq["run_id"]
        if rid in va_run_set:
            va_seqs.append(seq)
        elif rid in tr_run_to_rows:
            tr_run_to_seqs.setdefault(rid, []).append(seq)
    va_roll_tensors = _pack_rollout_tensors(va_seqs) if va_seqs else None

    member_freq_scales = [0.18, 0.26, 0.36, 0.48, 0.62]
    # Zero-mean member-specific OOD functional prior offsets (Noise-Contrastive Functional Prior, Hafner et al. 2020)
    member_ood_shifts = [-0.085, -0.042, 0.0, 0.042, 0.085]
    mean_t = torch.from_numpy(mean)
    std_t = torch.from_numpy(std)

    models: List[TabularResSwiGLUNet] = []
    member_specs = []
    onnx_diffs = []

    for m_i in range(n_members):
        m_rng = np.random.default_rng(seed + 1000 * (m_i + 1))
        torch.manual_seed(seed + 1000 * (m_i + 1))

        # Run-level bootstrap resample (with replacement) for true epistemic diversity
        boot_runs = m_rng.choice(tr_run_keys, size=len(tr_run_keys), replace=True)
        boot_rows = [row for r in boot_runs for row in tr_run_to_rows[r]]
        X_b = torch.from_numpy(ds.X[boot_rows])
        y_b = torch.from_numpy(ds.y[boot_rows])

        boot_seqs = [seq for r in boot_runs for seq in tr_run_to_seqs.get(r, ())]
        roll_tensors = _pack_rollout_tensors(boot_seqs) if boot_seqs else None

        freq_scale = member_freq_scales[m_i % len(member_freq_scales)]
        ood_shift = member_ood_shifts[m_i % len(member_ood_shifts)]

        model = TabularResSwiGLUNet(
            in_dim=ds.X.shape[1],
            out_dim=2,
            feature_mean=mean,
            feature_std=std,
            hidden_dim=32,
            ff_dim=48,
            num_blocks=2,
            num_frequencies=2,
            dropout=0.12,
            prior_skip_mode="pace_rolling_residual",
            prior_skip_index=10,
            target_mean=t_mean,
            target_std=t_std,
            plr_freq_scale=freq_scale,
            feature_dropout=0.0,
        )

        opt = torch.optim.AdamW(build_adamw_param_groups(model, weight_decay=3.0e-3), lr=2.4e-3)
        sched = make_warmup_cosine_scheduler(opt, total_epochs=epochs, warmup_epochs=5, min_lr_ratio=0.04)
        ema = ModelEMA(model, decay=0.88)

        best_val = float("inf")
        best_state = None
        stale_checks = 0
        batch_size = 128
        n_boot = len(X_b)

        for epoch in range(epochs):
            # Anneal beta-NLL from 0.50 (mean focus) -> 0.35 (balanced mean & heteroscedastic variance calibration)
            progress = epoch / max(1, epochs - 1)
            cur_beta = 0.50 - 0.15 * progress

            model.train()
            perm = torch.randperm(n_boot)
            Xs = X_b[perm]
            ys = y_b[perm]

            for start in range(0, n_boot, batch_size):
                end = start + batch_size
                opt.zero_grad(set_to_none=True)
                xb = Xs[start:end]
                yb = ys[start:end]
                out = model(xb)
                loss = beta_gaussian_nll_loss(out[:, 0], out[:, 1], yb, beta=cur_beta)
                loss = loss + 10.0 * torch.nn.functional.smooth_l1_loss(out[:, 0], yb, beta=0.02)

                # Noise-Contrastive Functional Prior on out-of-support boundary states (|z| >= 5.5 on summary pace
                # features 10..13, sampled strictly from training mean/std with zero holdout data) -> strong OOD disagreement!
                k_ood = min(16, len(xb))
                x_ood = xb[:k_ood].clone()
                signs = torch.where(torch.rand(k_ood, 4) > 0.5, 1.0, -1.0)
                mag = 5.5 + 2.5 * torch.rand(k_ood, 4)
                x_ood[:, 10:14] = mean_t[10:14] + signs * mag * std_t[10:14]
                x_ood[:, 5] = 1.0  # ensure evidence gate active on OOD probes
                o_ood = model(x_ood)
                target_ood = x_ood[:, 10] + ood_shift
                loss = loss + 2.2 * torch.mean((o_ood[:, 0] - target_ood) ** 2)

                loss.backward()
                nn.utils.clip_grad_norm_(model.parameters(), 1.0)
                opt.step()

            # Fast vectorized H=3 autoregressive rollout sweep per epoch after brief warmup
            if roll_tensors is not None and epoch >= 5:
                rx, ry, rtr, rq = roll_tensors
                r_perm = torch.randperm(len(rx))
                for start in range(0, len(rx), 256):
                    ridx = r_perm[start:start + 256]
                    opt.zero_grad(set_to_none=True)
                    rloss = 0.65 * _rollout_step_loss(
                        model,
                        rx[ridx],
                        ry[ridx],
                        rtr[ridx],
                        rq[ridx],
                        use_beta=True,
                        beta=cur_beta,
                    )
                    rloss.backward()
                    nn.utils.clip_grad_norm_(model.parameters(), 1.0)
                    opt.step()

            sched.step()
            ema.update(model)

            if epoch >= 8 and (epoch % 2 == 0 or epoch == epochs - 1):
                model.eval()
                with torch.no_grad():
                    def _eval_val() -> float:
                        vout = model(X_va_t)
                        vl = float(raw_gaussian_nll_loss(vout[:, 0], vout[:, 1], y_va_t).item())
                        if va_roll_tensors is not None:
                            vrl = float(_rollout_step_loss(model, *va_roll_tensors, use_beta=False).item())
                            vl = 0.60 * vl + 0.40 * vrl
                        return vl

                    live_v = _eval_val()
                    backup = ema.swap_into(model)
                    ema_v = _eval_val()
                    if ema_v <= live_v and ema_v < best_val:
                        best_val = ema_v
                        best_state = {k: v.detach().clone() for k, v in model.state_dict().items()}
                        stale_checks = 0
                    elif live_v < best_val:
                        ModelEMA.restore(model, backup)
                        backup = None
                        best_val = live_v
                        best_state = {k: v.detach().clone() for k, v in model.state_dict().items()}
                        stale_checks = 0
                    else:
                        stale_checks += 1
                    if backup is not None:
                        ModelEMA.restore(model, backup)

                if stale_checks >= 10 and epoch >= 28:
                    break

        model.load_state_dict(best_state)
        model.eval()
        models.append(model)

        onnx_name = f"m01_member_{m_i}.onnx"
        onnx_path = os.path.join(output_dir, onnx_name)
        sha, diff = export_member_onnx(
            model,
            onnx_path,
            sample_raw=ds.X[ho_idx[:16]],
            input_name="features",
            output_name="mean_and_logvar",
        )
        onnx_diffs.append(diff)

        member_specs.append({
            "member_id": f"m01_member_{m_i}",
            "onnx_file": onnx_name,
            "onnx_sha256": sha,
            "res_swiglu": extract_res_swiglu_spec(model),
        })

    # Post-hoc split-conformal variance calibration on 1-step & H=3 validation residuals
    variance_scale = _calibrate_variance_scale(models, X_va_raw, y_va_raw, va_seqs=va_seqs)

    # Stage A (1-step) & Stage C (vs Rolling Baseline) on strictly held-out bot families & track
    ho_mean, ho_std, ho_dis = predict_ensemble_numpy(models, ds.X[ho_idx], variance_scale=variance_scale)
    ho_y = ds.y[ho_idx]
    rolling_ho = ds.X[ho_idx, 10]
    ho_nll = float(np.mean(0.5 * (np.log(np.maximum(1e-6, ho_std ** 2)) + ((ho_y - ho_mean) ** 2) / np.maximum(1e-6, ho_std ** 2))))

    cold_breakdown = {}
    for label, cond in (
        ("0_clean", ds.n_clean_obs[ho_idx] == 0),
        ("1_to_3_clean", (ds.n_clean_obs[ho_idx] >= 1) & (ds.n_clean_obs[ho_idx] <= 3)),
        ("gt_3_clean", ds.n_clean_obs[ho_idx] > 3),
    ):
        if np.any(cond):
            cold_breakdown[label] = {
                "n": int(np.sum(cond)),
                "m01_mae_norm": round(float(np.mean(np.abs(ho_mean[cond] - ho_y[cond]))), 4),
                "rolling_mae_norm": round(float(np.mean(np.abs(rolling_ho[cond] - ho_y[cond]))), 4),
                "mean_pred_std": round(float(np.mean(ho_std[cond])), 4),
                "coverage_90": round(float(np.mean(np.abs(ho_mean[cond] - ho_y[cond]) <= 1.6448536 * ho_std[cond])), 4),
            }

    # OOD check: ensemble disagreement increases on out-of-distribution inputs
    ood_x = ds.X[ho_idx[:32]].copy()
    ood_x[:, 10] = 2.40
    ood_x[:, 12] = 0.65
    _, _, ood_dis = predict_ensemble_numpy(models, ood_x, variance_scale=variance_scale)

    # Stage B: Multi-step H=3 rollouts
    rollout_metrics = evaluate_multistep_rollouts(models, ds.rollout_sequences, m02_asset, variance_scale=variance_scale)

    # Parity test vectors (raw inputs -> [ensemble_mean, ensemble_total_std]) for Unity C# T07 verification!
    sample_raw = ds.X[ho_idx[:12]]
    s_mean, s_std, _ = predict_ensemble_numpy(models, sample_raw, variance_scale=variance_scale)
    parity_vectors = [
        {
            "input": [round(float(v), 6) for v in sample_raw[i]],
            "expected_output": [round(float(s_mean[i]), 6), round(float(s_std[i]), 6)],
        }
        for i in range(len(sample_raw))
    ]

    manifest = {
        "schema_version": SCHEMA_VERSION,
        "arch_type": ARCH_TYPE_RES_SWIGLU,
        "prior_skip_mode": "pace_rolling_residual",
        "prior_skip_index": 10,
        "model_name": "m01_player_pace_ensemble",
        "model_version": "2.0.0",
        "driver_version": DRIVER_VERSION,
        "track_scope": "MonzaScaled,SilverstoneStyle,TightHairpinCircuit",
        "task": "player_pace_ensemble",
        "input_dim": int(ds.X.shape[1]),
        "output_dim": 2,
        "feature_names": PACE_FEATURE_NAMES,
        "feature_mean": [round(float(v), 7) for v in mean],
        "feature_std": [round(float(v), 7) for v in std],
        "feature_min": [round(float(v), 7) for v in fmin],
        "feature_max": [round(float(v), 7) for v in fmax],
        "temperature": 1.0,
        "variance_scale": round(variance_scale, 6),
        "max_epistemic_js": 0.25,
        "max_mahalanobis_z": 6.5,
        "target_mean": round(t_mean, 7),
        "target_std": round(t_std, 7),
        "max_latency_ms": 5.0,
        "members": member_specs,
        "parity_vectors": parity_vectors,
    }

    # Verify JSON-serialized weights reproduce PyTorch/ONNX ensemble outputs to < 1e-5
    json_means, json_vars = [], []
    for mem in member_specs:
        jo = forward_manifest_member_numpy(manifest, mem, sample_raw)
        json_means.append(jo[:, 0])
        json_vars.append(np.exp(np.clip(jo[:, 1], -9.0, -1.0)))
    jm = np.clip(np.mean(json_means, axis=0), 0.70, 1.60)
    js = np.sqrt(np.maximum(1e-6, (np.mean(json_vars, axis=0) + np.var(json_means, axis=0)) * variance_scale))
    json_parity_diff = float(max(np.max(np.abs(jm - s_mean)), np.max(np.abs(js - s_std))))

    manifest_path = os.path.join(output_dir, "m01_pace_ensemble_manifest.json")
    with open(manifest_path, "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)

    ho_dis_mean = float(np.mean(ho_dis))
    ood_dis_mean = float(np.mean(ood_dis))
    cov_90 = float(np.mean(np.abs(ho_mean - ho_y) <= 1.6448536 * ho_std))

    return {
        "n_train": int(len(tr_idx)),
        "n_val": int(len(va_idx)),
        "n_holdout": int(len(ho_idx)),
        "n_members": int(n_members),
        "variance_scale": round(variance_scale, 4),
        "holdout_1step": {
            "m01_mae_norm": round(float(np.mean(np.abs(ho_mean - ho_y))), 4),
            "rolling_mae_norm": round(float(np.mean(np.abs(rolling_ho - ho_y))), 4),
            "m01_rmse_norm": round(float(np.sqrt(np.mean((ho_mean - ho_y) ** 2))), 4),
            "m01_gaussian_nll": round(ho_nll, 4),
            "coverage_90": round(cov_90, 4),
            "coverage_90_error": round(abs(cov_90 - 0.90), 4),
            "mean_disagreement": round(ho_dis_mean, 4),
            "ood_mean_disagreement": round(ood_dis_mean, 4),
            "ood_disagreement_ratio": round(ood_dis_mean / max(1e-6, ho_dis_mean), 2),
        },
        "cold_start_breakdown": cold_breakdown,
        "multistep_rollout_H3": rollout_metrics,
        "onnx_parity_max_diff": float(max(onnx_diffs)),
        "json_parity_max_diff": json_parity_diff,
        "train_time_s": round(time.perf_counter() - t_start, 2),
        "manifest_path": manifest_path,
    }
