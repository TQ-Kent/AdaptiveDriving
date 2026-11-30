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
from typing import Dict, List, Tuple

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

from .dataset_builder import (
    TACTICAL_FEATURE_NAMES,
    TacticalDataset,
    build_tactical_dataset,
    fit_standardizer,
    group_train_val_split,
)
from .sota_tabular import (
    ARCH_TYPE_RES_SWIGLU,
    SCHEMA_VERSION,
    TabularResSwiGLUNet,
    ensemble_js_divergence,
    export_member_onnx,
    extract_res_swiglu_spec,
    forward_manifest_member_numpy,
)
from .track_kinematics import DRIVER_VERSION, RESPONSE_NAMES, template_response_probs


def multiclass_brier(probs: np.ndarray, y: np.ndarray) -> float:
    one_hot = np.eye(probs.shape[1], dtype=np.float64)[y]
    return float(np.mean(np.sum((probs - one_hot) ** 2, axis=1)))


def multiclass_nll(probs: np.ndarray, y: np.ndarray) -> float:
    p = np.clip(probs[np.arange(len(y)), y], 1e-7, 1.0)
    return float(-np.mean(np.log(p)))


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


def _fit_ensemble_temperature(member_logits_val: torch.Tensor, y_val: torch.Tensor) -> float:
    """Fits scalar post-hoc temperature directly minimizing exact ensemble probability NLL.

    Args:
        member_logits_val: tensor of shape (M, N_val, C).
    """
    log_temp = torch.zeros(1, requires_grad=True)
    opt = torch.optim.LBFGS([log_temp], lr=0.1, max_iter=60)
    n_idx = torch.arange(len(y_val))

    def closure():
        opt.zero_grad()
        temp = torch.exp(log_temp).clamp(0.25, 4.0)
        probs = F.softmax(member_logits_val / temp, dim=-1).mean(dim=0)
        loss = -torch.mean(torch.log(probs[n_idx, y_val].clamp(min=1e-7)))
        loss.backward()
        return loss

    opt.step(closure)
    return float(torch.exp(log_temp).clamp(0.25, 4.0).item())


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
    epochs: int = 55,
    n_members: int = 5,
) -> Dict:
    torch.manual_seed(seed)
    np.random.seed(seed)
    os.makedirs(output_dir, exist_ok=True)

    ds: TacticalDataset = build_tactical_dataset(seed=seed, encounters_per_family=1600, unity_logs_dir=unity_logs_dir)
    tr_idx, va_idx, ho_idx = group_train_val_split(ds.run_ids, ds.is_holdout, val_frac=0.2, seed=seed)

    mean, std, fmin, fmax = fit_standardizer(ds.X[tr_idx])
    X_va_raw = ds.X[va_idx]
    y_va = torch.from_numpy(ds.y[va_idx])
    X_va_t = torch.from_numpy(X_va_raw)
    X_ho_raw = ds.X[ho_idx]
    y_ho = ds.y[ho_idx]

    # Group training rows by run_id for proper run-level bootstrap sampling
    tr_run_to_rows: Dict[str, List[int]] = {}
    for i in tr_idx:
        tr_run_to_rows.setdefault(ds.run_ids[i], []).append(int(i))
    tr_run_keys = sorted(tr_run_to_rows.keys())

    # Upweight real Unity AI-vs-AI encounters (3x) in training & match validation signal cleanly
    src_weights = np.asarray([3.0 if s == "unity_ai_vs_ai" else 1.0 for s in ds.sources], dtype=np.float32)

    models: List[TabularResSwiGLUNet] = []
    member_specs = []
    onnx_diffs = []
    val_logits_list = []

    for m_i in range(n_members):
        m_rng = np.random.default_rng(seed + 700 * (m_i + 1))
        torch.manual_seed(seed + 700 * (m_i + 1))

        boot_runs = m_rng.choice(tr_run_keys, size=len(tr_run_keys), replace=True)
        boot_rows = [row for r in boot_runs for row in tr_run_to_rows[r]]
        X_b = torch.from_numpy(ds.X[boot_rows])
        y_b = torch.from_numpy(ds.y[boot_rows])
        w_b = torch.from_numpy(src_weights[boot_rows])

        model = TabularResSwiGLUNet(
            in_dim=ds.X.shape[1],
            out_dim=len(RESPONSE_NAMES),
            feature_mean=mean,
            feature_std=std,
            hidden_dim=48,
            ff_dim=48,
            num_blocks=2,
            num_frequencies=2,
            dropout=0.10,
            prior_skip_mode="tactical_log_style",
            prior_skip_index=11,
        )
        opt = torch.optim.AdamW(model.parameters(), lr=2.5e-3, weight_decay=2.5e-3)
        sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=epochs, eta_min=1.0e-4)
        batch_size = 256
        best_val_loss = float("inf")
        best_state = None

        for _ in range(epochs):
            model.train()
            perm = torch.randperm(len(X_b))
            for start in range(0, len(X_b), batch_size):
                idx = perm[start:start + batch_size]
                opt.zero_grad()
                per_sample = F.cross_entropy(model(X_b[idx]), y_b[idx], reduction="none", label_smoothing=0.015)
                loss = torch.sum(per_sample * w_b[idx]) / torch.clamp(torch.sum(w_b[idx]), min=1.0)
                loss.backward()
                nn.utils.clip_grad_norm_(model.parameters(), 1.0)
                opt.step()
            sched.step()

            model.eval()
            with torch.no_grad():
                val_loss = float(F.cross_entropy(model(X_va_t), y_va).item())
                if val_loss < best_val_loss:
                    best_val_loss = val_loss
                    best_state = {k: v.clone() for k, v in model.state_dict().items()}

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

    # Fit post-hoc temperature scaling directly on the 5-member ensemble
    val_logits_stack = torch.stack(val_logits_list, dim=0)
    temperature = _fit_ensemble_temperature(val_logits_stack, y_va)

    _, va_js = predict_tactical_ensemble_numpy(models, X_va_raw, temperature)
    ho_probs, ho_js = predict_tactical_ensemble_numpy(models, X_ho_raw, temperature)
    templ_ho_probs = _template_probs_batch(X_ho_raw)

    # Calibrate epistemic JS threshold safely above in-distribution p99 so genuine OOD triggers fallback
    max_epistemic_js = round(float(max(0.18, np.quantile(va_js, 0.995) * 3.0)), 4)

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

    return {
        "n_train": int(len(tr_idx)),
        "n_val": int(len(va_idx)),
        "n_holdout": int(len(ho_idx)),
        "n_members": int(n_members),
        "unity_rows_ingested": int(sum(1 for s in ds.sources if s == "unity_ai_vs_ai")),
        "temperature": round(temperature, 5),
        "max_epistemic_js": max_epistemic_js,
        "holdout_mean_epistemic_js": round(float(np.mean(ho_js)), 5),
        "ood_mean_epistemic_js": round(float(np.mean(ood_js)), 5),
        "neural_holdout": {
            "nll": round(multiclass_nll(ho_probs, y_ho), 4),
            "brier": round(multiclass_brier(ho_probs, y_ho), 4),
            "ece": round(expected_calibration_error(ho_probs, y_ho), 4),
            "accuracy": round(float(np.mean(ho_probs.argmax(axis=1) == y_ho)), 4),
        },
        "template_holdout": {
            "nll": round(multiclass_nll(templ_ho_probs, y_ho), 4),
            "brier": round(multiclass_brier(templ_ho_probs, y_ho), 4),
            "ece": round(expected_calibration_error(templ_ho_probs, y_ho), 4),
            "accuracy": round(float(np.mean(templ_ho_probs.argmax(axis=1) == y_ho)), 4),
        },
        "onnx_parity_max_diff": float(max(onnx_diffs)),
        "json_parity_max_diff": json_parity_diff,
        "manifest_path": manifest_path,
        "onnx_path": os.path.join(output_dir, member_specs[0]["onnx_file"]),
    }
