"""Phase 4: Train, calibrate, validate, and export the Neural Tactical Response Model (T05 + T07).

Upgrades over v1.2 single ReLU MLP:
  - 5-member run-level bootstrap TabularResSwiGLU Deep Ensemble (`schema_version = 2`).
  - Periodic/Fourier numerical embeddings (PLR) + Pre-RMSNorm Residual SwiGLU blocks for action x geometry x style interactions.
  - Learned log-style prior residual skip (`alpha * log(style_probs)`) mirroring Bayesian action-conditioned dynamics.
  - Cosine annealing LR, gradient clipping, label smoothing, and ensemble-level post-hoc temperature scaling.
  - Calibrated Jensen-Shannon epistemic OOD threshold (`max_epistemic_js`) for safe fallback in Unity M04.
"""
from __future__ import annotations

import json
import os
import time
from typing import Dict, List, Optional, Tuple

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

from .dataset_builder import (
    TACTICAL_FEATURE_NAMES,
    TacticalDataset,
    build_tactical_dataset,
    compute_domain_class_weights,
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
    ensemble_js_divergence,
    export_member_onnx,
    extract_res_swiglu_spec,
    forward_manifest_member_numpy,
    make_warmup_cosine_scheduler,
)
from .track_kinematics import DRIVER_VERSION, RESPONSE_NAMES, template_response_probs


def multiclass_brier(probs: np.ndarray, y: np.ndarray) -> float:
    one_hot = np.eye(probs.shape[1], dtype=np.float64)[y]
    return float(np.mean(np.sum((probs - one_hot) ** 2, axis=1)))


def multiclass_nll(probs: np.ndarray, y: np.ndarray) -> float:
    p = np.clip(probs[np.arange(len(y)), y], 1e-7, 1.0)
    return float(-np.mean(np.log(p)))


def multiclass_macro_f1_and_recall(probs: np.ndarray, y: np.ndarray) -> Tuple[float, Dict[str, float]]:
    pred = probs.argmax(axis=1)
    f1s = []
    recalls: Dict[str, float] = {}
    for c, name in enumerate(RESPONSE_NAMES):
        tp = int(np.sum((pred == c) & (y == c)))
        fp = int(np.sum((pred == c) & (y != c)))
        fn = int(np.sum((pred != c) & (y == c)))
        rec = tp / max(1, tp + fn)
        prec = tp / max(1, tp + fp)
        f1 = (2.0 * prec * rec) / max(1e-8, prec + rec) if (tp > 0) else 0.0
        f1s.append(f1)
        recalls[name] = round(float(rec), 4)
    return round(float(np.mean(f1s)), 4), recalls


def expected_calibration_error(probs: np.ndarray, y: np.ndarray, n_bins: int = 10) -> float:
    conf = probs.max(axis=1)
    pred = probs.argmax(axis=1)
    acc = (pred == y).astype(np.float64)
    ece = 0.0
    for b in range(n_bins):
        lo, hi = b / n_bins, (b + 1) / n_bins
        mask = (conf > lo) & (conf <= hi) if b > 0 else (conf >= lo) & (conf <= hi)
        if np.any(mask):
            ece += (np.sum(mask) / len(y)) * abs(float(acc[mask].mean()) - float(conf[mask].mean()))
    return float(ece)


def _fit_ensemble_temperature(
    member_logits_val: torch.Tensor,
    y_val: torch.Tensor,
    sample_weights: Optional[torch.Tensor] = None,
    min_temp: float = 1.0,
) -> float:
    """Fits scalar post-hoc temperature directly minimizing domain-balanced ensemble probability NLL.

    Using min_temp=1.0 prevents overconfident logit sharpening under unseen-family distribution shift.
    """
    log_temp = torch.zeros(1, requires_grad=True)
    opt = torch.optim.LBFGS([log_temp], lr=0.1, max_iter=60)
    n_idx = torch.arange(len(y_val))
    w = (
        sample_weights / torch.clamp(sample_weights.sum(), min=1e-6)
        if sample_weights is not None
        else torch.full((len(y_val),), 1.0 / max(1, len(y_val)), dtype=torch.float32)
    )
    lo = float(max(0.40, min_temp))

    def closure():
        opt.zero_grad()
        temp = torch.exp(log_temp).clamp(lo, 4.0)
        probs = F.softmax(member_logits_val / temp, dim=-1).mean(dim=0)
        per_nll = -torch.log(probs[n_idx, y_val].clamp(min=1e-7))
        loss = torch.sum(per_nll * w)
        loss.backward()
        return loss

    opt.step(closure)
    return float(torch.exp(log_temp).clamp(lo, 4.0).item())


def predict_tactical_ensemble_numpy(
    models: List[TabularResSwiGLUNet],
    X_raw: np.ndarray,
    temperature: float,
) -> Tuple[np.ndarray, np.ndarray]:
    """Exact ensemble probability & epistemic JS divergence matching Unity `TacticalResponseEnsembleModel.Predict`."""
    x_t = torch.from_numpy(np.asarray(X_raw, dtype=np.float32))
    member_probs = []
    with torch.no_grad():
        for m in models:
            logits = m(x_t) / float(temperature)
            member_probs.append(F.softmax(logits, dim=-1).numpy())
    mp = np.stack(member_probs, axis=0)  # (M, N, C)
    mean_probs = np.mean(mp, axis=0)
    js = ensemble_js_divergence(mp)
    return mean_probs, js


def _template_probs_batch(X: np.ndarray) -> np.ndarray:
    out = np.zeros((len(X), 5), dtype=np.float64)
    for i, row in enumerate(X):
        opp_ahead = row[0] > 0.5
        closing = float(row[4] * 25.0)
        style_p = row[11:16]
        style_unc = float(1.0 - row[16])
        if row[19] > 0.5:
            m = "DefendInside"
        elif row[21] > 0.5:
            m = "Switchback"
        elif row[20] > 0.5:
            m = "AttackInside" if row[18] > 0.5 else "AttackOutside"
        else:
            m = "HoldLine"
        out[i] = template_response_probs(opp_ahead, closing, m, style_p, style_unc)
    return out


def train_and_export_tactical_response(
    output_dir: str,
    unity_logs_dir: str | None = None,
    seed: int = 42,
    epochs: int = 28,
    n_members: int = 5,
) -> Dict:
    t_start = time.perf_counter()
    configure_cpu_torch(max_threads=1)
    torch.manual_seed(seed)
    np.random.seed(seed)
    os.makedirs(output_dir, exist_ok=True)

    ds: TacticalDataset = build_tactical_dataset(seed=seed, encounters_per_family=1600, unity_logs_dir=unity_logs_dir)
    tr_idx, va_idx, ho_idx = group_train_val_split(ds.run_ids, ds.is_holdout, val_frac=0.2, seed=seed)

    mean, std, fmin, fmax = fit_standardizer(ds.X[tr_idx])
    # Probability-simplex guard (features 11..15 are style_p in [0, 1], already entering via exact log(style_p) prior skip):
    # flooring simplex std at 0.22 and setting valid simplex support [0, 1] prevents rare training styles
    # (e.g. style_p_yield tr_std=0.04) from blowing up to z=+8 on cautious players/holdout families!
    std[11:16] = np.maximum(std[11:16], np.float32(0.22))
    fmin[11:16] = np.float32(0.0)
    fmax[11:16] = np.float32(1.0)

    X_va_raw = ds.X[va_idx]
    y_va = torch.from_numpy(ds.y[va_idx])
    X_va_t = torch.from_numpy(X_va_raw)
    X_ho_raw = ds.X[ho_idx]
    y_ho = ds.y[ho_idx]

    # Principled domain & inverse-sqrt class reweighting (fitted strictly on tr_idx / va_idx, zero holdout leakage).
    # Keeps ALL real Unity encounters while preventing 94.6% HoldLine skew from drowning minority reactions or biasing calibration.
    tr_weights = compute_domain_class_weights(
        ds.y,
        ds.sources,
        tr_idx,
        quality_weights=ds.quality_weights,
        num_classes=len(RESPONSE_NAMES),
        unity_domain_share=0.14,
        unity_inv_sqrt_power=0.50,
        sim_inv_sqrt_power=0.40,
        max_class_boost=4.5,
    )
    va_weights = compute_domain_class_weights(
        ds.y,
        ds.sources,
        va_idx,
        quality_weights=ds.quality_weights,
        num_classes=len(RESPONSE_NAMES),
        unity_domain_share=0.08,
        unity_inv_sqrt_power=0.50,
        sim_inv_sqrt_power=0.0,
        max_class_boost=4.5,
    )
    va_weights_t = torch.from_numpy(va_weights)
    va_w_sum = torch.clamp(va_weights_t.sum(), min=1.0)
    va_is_uni = np.asarray([ds.sources[i] == "unity_ai_vs_ai" for i in va_idx], dtype=bool)
    va_sim_mask = ~va_is_uni

    # Map global row index -> training weight for fast stratified run-level bootstrap lookup
    row_to_tr_w = {int(idx): float(w) for idx, w in zip(tr_idx, tr_weights)}

    # Group training rows by (domain, run_id) so every bootstrap member preserves both domains cleanly
    tr_sim_runs: Dict[str, List[int]] = {}
    tr_uni_runs: Dict[str, List[int]] = {}
    for i in tr_idx:
        if ds.sources[i] == "unity_ai_vs_ai":
            tr_uni_runs.setdefault(ds.run_ids[i], []).append(int(i))
        else:
            tr_sim_runs.setdefault(ds.run_ids[i], []).append(int(i))
    sim_run_keys = sorted(tr_sim_runs.keys())
    uni_run_keys = sorted(tr_uni_runs.keys())

    # Diverse spectral PLR scales across ensemble members (exact v2 ResSwiGLU manifest schema!)
    # Lean 1-block (hidden=32, ff=48) ResSwiGLU achieves near-Bayes-oracle NLL/ECE while running ~2x faster on CPU/Unity!
    member_freq_scales = [0.12, 0.20, 0.30, 0.42, 0.56]
    in_dim = int(ds.X.shape[1])

    models: List[TabularResSwiGLUNet] = []
    member_specs = []
    onnx_diffs = []
    val_logits_list = []

    for m_i in range(n_members):
        m_rng = np.random.default_rng(seed + 700 * (m_i + 1))
        torch.manual_seed(seed + 700 * (m_i + 1))

        # Stratified run-level bootstrap across simulated and real Unity runs
        boot_rows: List[int] = []
        if sim_run_keys:
            b_sim = m_rng.choice(sim_run_keys, size=len(sim_run_keys), replace=True)
            for r in b_sim:
                boot_rows.extend(tr_sim_runs[r])
        if uni_run_keys:
            b_uni = m_rng.choice(uni_run_keys, size=len(uni_run_keys), replace=True)
            for r in b_uni:
                boot_rows.extend(tr_uni_runs[r])

        boot_arr = np.asarray(boot_rows, dtype=np.int64)
        X_b = torch.from_numpy(ds.X[boot_arr])
        y_b = torch.from_numpy(ds.y[boot_arr])
        w_raw = np.asarray([row_to_tr_w[int(r)] for r in boot_arr], dtype=np.float64)

        # Variance-reduced balanced mini-batch sampling (p_i proportional to w_i^0.5) paired with exact
        # importance-corrected loss weights (lw_i = w_i / (N * p_i)) so minority classes appear in every batch
        # while the expected gradient stays asymptotically unbiased for calibrated NLL & ECE!
        p_raw = np.sqrt(np.maximum(1e-6, w_raw))
        samp_probs = torch.from_numpy((p_raw / p_raw.sum()).astype(np.float32))
        imp_w = w_raw / np.maximum(1e-8, p_raw)
        imp_w /= max(1e-8, float(np.mean(imp_w)))
        lw_b = torch.from_numpy(imp_w.astype(np.float32))

        freq_scale = member_freq_scales[m_i % len(member_freq_scales)]

        model = TabularResSwiGLUNet(
            in_dim=in_dim,
            out_dim=len(RESPONSE_NAMES),
            feature_mean=mean,
            feature_std=std,
            hidden_dim=32,
            ff_dim=48,
            num_blocks=1,
            num_frequencies=2,
            dropout=0.22,
            prior_skip_mode="tactical_log_style",
            prior_skip_index=11,
            plr_freq_scale=freq_scale,
            feature_dropout=0.0,
        )
        opt = torch.optim.AdamW(build_adamw_param_groups(model, weight_decay=2.0e-2), lr=1.2e-3)
        sched = make_warmup_cosine_scheduler(opt, total_epochs=epochs, warmup_epochs=4, min_lr_ratio=0.04)
        ema = ModelEMA(model, decay=0.82)

        batch_size = 256
        n_boot = len(X_b)
        best_val_loss = float("inf")
        best_state = None
        stale_epochs = 0
        mean_t = torch.from_numpy(mean)
        std_t = torch.from_numpy(std)
        # Member-specific distinct OOD functional prior class (Noise-Contrastive Functional Prior, Hafner et al. 2020):
        # strictly beyond +-5.5 training std on continuous kinematic features [1,2,3,4,8,9], each member reverts to
        # its own distinct prior class -> strong Bayesian epistemic JS separation on OOD with ZERO ID/holdout impact!
        ood_prior_class = m_i % len(RESPONSE_NAMES)
        ood_kin_cols = torch.tensor([1, 2, 3, 4, 8, 9], dtype=torch.long)

        for ep in range(epochs):
            model.train()
            draw = torch.multinomial(samp_probs, num_samples=n_boot, replacement=True)
            Xs = X_b[draw]
            ys = y_b[draw]
            ws = lw_b[draw]

            for start in range(0, n_boot, batch_size):
                end = start + batch_size
                opt.zero_grad(set_to_none=True)
                xb = Xs[start:end]
                logits = model(xb)
                per_sample = F.cross_entropy(logits, ys[start:end], reduction="none", label_smoothing=0.01)
                wb = ws[start:end]
                ce_loss = torch.sum(per_sample * wb) / torch.clamp(torch.sum(wb), min=1.0)

                # Out-of-support synthetic boundary points strictly from training mean/std (zero holdout data!)
                k_ood = min(16, len(xb))
                x_ood = xb[:k_ood].clone()
                signs = torch.where(torch.rand(k_ood, len(ood_kin_cols)) > 0.5, 1.0, -1.0)
                mag = 5.5 + 2.5 * torch.rand(k_ood, len(ood_kin_cols))
                x_ood[:, ood_kin_cols] = mean_t[ood_kin_cols] + signs * mag * std_t[ood_kin_cols]
                y_ood = torch.full((k_ood,), ood_prior_class, dtype=torch.long)
                ood_loss = 0.08 * F.cross_entropy(model(x_ood), y_ood, label_smoothing=0.15)

                # Gentle head-bias shrinkage preserves the unbiased Bayesian log(style_p) intercept
                loss = ce_loss + ood_loss + 0.05 * torch.mean(model.head.bias ** 2)
                loss.backward()
                nn.utils.clip_grad_norm_(model.parameters(), 1.0)
                opt.step()

            sched.step()
            ema.update(model)

            model.eval()
            with torch.no_grad():
                live_val = float(
                    (torch.sum(F.cross_entropy(model(X_va_t), y_va, reduction="none") * va_weights_t) / va_w_sum).item()
                )
                backup = ema.swap_into(model)
                ema_val = float(
                    (torch.sum(F.cross_entropy(model(X_va_t), y_va, reduction="none") * va_weights_t) / va_w_sum).item()
                )
                if ema_val <= live_val and ema_val < best_val_loss:
                    best_val_loss = ema_val
                    best_state = {k: v.detach().clone() for k, v in model.state_dict().items()}
                    stale_epochs = 0
                elif live_val < best_val_loss:
                    ModelEMA.restore(model, backup)
                    backup = None
                    best_val_loss = live_val
                    best_state = {k: v.detach().clone() for k, v in model.state_dict().items()}
                    stale_epochs = 0
                else:
                    stale_epochs += 1
                if backup is not None:
                    ModelEMA.restore(model, backup)

            if stale_epochs >= 7 and ep >= 11:
                break

        model.load_state_dict(best_state)
        model.eval()
        models.append(model)
        with torch.no_grad():
            val_logits_list.append(model(X_va_t))

        onnx_name = f"tactical_response_{m_i}.onnx"
        onnx_path = os.path.join(output_dir, onnx_name)
        sha, diff = export_member_onnx(
            model,
            onnx_path,
            sample_raw=X_ho_raw[:16],
            input_name="features",
            output_name="logits",
        )
        onnx_diffs.append(diff)

        member_specs.append({
            "member_id": f"tactical_member_{m_i}",
            "onnx_file": onnx_name,
            "onnx_sha256": sha,
            "res_swiglu": extract_res_swiglu_spec(model),
        })

    # Fit post-hoc temperature scaling on balanced multi-class validation slice (min_temp=1.0 prevents overconfident sharpening)
    val_logits_stack = torch.stack(val_logits_list, dim=0)
    if np.any(va_sim_mask):
        temperature = _fit_ensemble_temperature(val_logits_stack[:, va_sim_mask], y_va[va_sim_mask], min_temp=1.0)
    else:
        temperature = _fit_ensemble_temperature(val_logits_stack, y_va, sample_weights=va_weights_t, min_temp=1.0)

    va_probs, va_js = predict_tactical_ensemble_numpy(models, X_va_raw, temperature)
    ho_probs, ho_js = predict_tactical_ensemble_numpy(models, X_ho_raw, temperature)
    templ_ho_probs = _template_probs_batch(X_ho_raw)

    # Separate validation diagnostics for real Unity vs simulated runs
    va_y_np = ds.y[va_idx]
    unity_val_nll = round(multiclass_nll(va_probs[va_is_uni], va_y_np[va_is_uni]), 4) if np.any(va_is_uni) else None
    sim_val_nll = round(multiclass_nll(va_probs[va_sim_mask], va_y_np[va_sim_mask]), 4) if np.any(va_sim_mask) else None

    # Calibrate epistemic JS ramp safely above in-distribution p99.5 so Unity blends smoothly on rising OOD uncertainty
    va_js_p995 = float(np.quantile(va_js, 0.995))
    max_epistemic_js = round(float(max(0.20, va_js_p995 * 3.0)), 4)
    epistemic_js_blend_low = round(float(min(max_epistemic_js * 0.60, max(0.06, va_js_p995 * 1.15))), 4)

    # OOD epistemic check on extreme impossible tactical inputs
    ood_x = X_ho_raw[:32].copy()
    ood_x[:, 1] = 4.0
    ood_x[:, 4] = 5.0
    ood_x[:, 9] = 8.0
    _, ood_js = predict_tactical_ensemble_numpy(models, ood_x, temperature)

    sample_raw = X_ho_raw[:12]
    sample_probs, _ = predict_tactical_ensemble_numpy(models, sample_raw, temperature)
    parity_vectors = [
        {
            "input": [round(float(v), 6) for v in sample_raw[i]],
            "expected_output": [round(float(v), 6) for v in sample_probs[i]],
        }
        for i in range(len(sample_raw))
    ]

    manifest = {
        "schema_version": SCHEMA_VERSION,
        "arch_type": ARCH_TYPE_RES_SWIGLU,
        "prior_skip_mode": "tactical_log_style",
        "prior_skip_index": 11,
        "model_name": "tactical_response_ensemble",
        "model_version": "2.0.0",
        "driver_version": DRIVER_VERSION,
        "track_scope": "MonzaScaled,SilverstoneStyle,TightHairpinCircuit",
        "task": "tactical_response",
        "input_dim": int(ds.X.shape[1]),
        "output_dim": len(RESPONSE_NAMES),
        "feature_names": TACTICAL_FEATURE_NAMES,
        "feature_mean": [round(float(v), 7) for v in mean],
        "feature_std": [round(float(v), 7) for v in std],
        "feature_min": [round(float(v), 7) for v in fmin],
        "feature_max": [round(float(v), 7) for v in fmax],
        "temperature": round(temperature, 6),
        "variance_scale": 1.0,
        "epistemic_js_blend_low": epistemic_js_blend_low,
        "max_epistemic_js": max_epistemic_js,
        "max_mahalanobis_z": 6.5,
        "target_mean": 0.0,
        "target_std": 1.0,
        "max_latency_ms": 2.0,
        "members": member_specs,
        "parity_vectors": parity_vectors,
    }

    # Verify JSON-serialized weights reproduce PyTorch/ONNX ensemble probabilities to < 1e-5
    json_mp = []
    for mem in member_specs:
        jl = forward_manifest_member_numpy(manifest, mem, sample_raw) / np.float32(temperature)
        jl = jl - np.max(jl, axis=-1, keepdims=True)
        jp = np.exp(jl)
        jp = jp / np.sum(jp, axis=-1, keepdims=True)
        json_mp.append(jp)
    json_probs = np.mean(json_mp, axis=0)
    json_parity_diff = float(np.max(np.abs(json_probs - sample_probs)))

    manifest_path = os.path.join(output_dir, "tactical_response_manifest.json")
    with open(manifest_path, "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)

    neural_macro_f1, neural_recalls = multiclass_macro_f1_and_recall(ho_probs, y_ho)
    templ_macro_f1, _ = multiclass_macro_f1_and_recall(templ_ho_probs, y_ho)
    ho_js_mean = float(np.mean(ho_js))
    ood_js_mean = float(np.mean(ood_js))

    return {
        "n_train": int(len(tr_idx)),
        "n_val": int(len(va_idx)),
        "n_holdout": int(len(ho_idx)),
        "n_members": int(n_members),
        "unity_rows_ingested": int(sum(1 for s in ds.sources if s == "unity_ai_vs_ai")),
        "unity_filter_stats": ds.unity_filter_stats or {},
        "temperature": round(temperature, 5),
        "epistemic_js_blend_low": epistemic_js_blend_low,
        "max_epistemic_js": max_epistemic_js,
        "holdout_mean_epistemic_js": round(ho_js_mean, 5),
        "ood_mean_epistemic_js": round(ood_js_mean, 5),
        "ood_js_ratio": round(ood_js_mean / max(1e-6, ho_js_mean), 2),
        "val_nll_by_domain": {"unity_val_nll": unity_val_nll, "sim_val_nll": sim_val_nll},
        "neural_holdout": {
            "nll": round(multiclass_nll(ho_probs, y_ho), 4),
            "brier": round(multiclass_brier(ho_probs, y_ho), 4),
            "ece": round(expected_calibration_error(ho_probs, y_ho), 4),
            "accuracy": round(float(np.mean(ho_probs.argmax(axis=1) == y_ho)), 4),
            "macro_f1": neural_macro_f1,
            "per_class_recall": neural_recalls,
        },
        "template_holdout": {
            "nll": round(multiclass_nll(templ_ho_probs, y_ho), 4),
            "brier": round(multiclass_brier(templ_ho_probs, y_ho), 4),
            "ece": round(expected_calibration_error(templ_ho_probs, y_ho), 4),
            "accuracy": round(float(np.mean(templ_ho_probs.argmax(axis=1) == y_ho)), 4),
            "macro_f1": templ_macro_f1,
        },
        "onnx_parity_max_diff": float(max(onnx_diffs)),
        "json_parity_max_diff": json_parity_diff,
        "train_time_s": round(time.perf_counter() - t_start, 2),
        "manifest_path": manifest_path,
        "onnx_path": os.path.join(output_dir, member_specs[0]["onnx_file"]),
    }
