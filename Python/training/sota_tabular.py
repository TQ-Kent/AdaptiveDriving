"""Shared SOTA Tabular Neural Architecture (`schema_version = 2`) for M01 Pace & Phase 4 Tactical models.

Combines proven tabular deep learning primitives (Gorishniy et al. NeurIPS 2021/2022; SwiGLU + Pre-RMSNorm ResNet;
Seitzer et al. ICLR 2022 beta-NLL; Deep Ensembles) with exact PyTorch <-> ONNX <-> Unity C# (zero-GC) parity:
  1. Standardized input clipping inside the model graph (single source of truth on raw features).
  2. Periodic / Fourier Numerical Embeddings (PLR): [z, sin(2*pi*C*z), cos(2*pi*C*z)].
  3. Pre-RMSNorm Residual SwiGLU blocks capturing multiplicative feature interactions without dying ReLUs.
  4. Domain-informed prior residual skips:
       - "pace_rolling_residual": predicts delta over rolling_clean_pace (eliminates 0-clean cold-start drift).
       - "tactical_log_style": predicts action-conditioned log-odds shifts over log(style_probs).
"""
from __future__ import annotations

import hashlib
import math
import os
from typing import Dict, List, Tuple

import numpy as np
import onnx
import onnxruntime as ort
import torch
import torch.nn as nn
import torch.nn.functional as F

SCHEMA_VERSION = 2
ARCH_TYPE_RES_SWIGLU = "res_swiglu"
RMS_NORM_EPS = 1e-5


def configure_cpu_torch(max_threads: int = 2) -> int:
    """Caps PyTorch intra-op threads on CPU to eliminate OpenMP barrier thrashing on tiny tabular models."""
    n_threads = max(1, min(int(max_threads), os.cpu_count() or 1))
    try:
        torch.set_num_threads(n_threads)
    except RuntimeError:
        pass
    return n_threads


def build_adamw_param_groups(model: nn.Module, weight_decay: float) -> List[Dict]:
    """Decoupled AdamW parameter groups: decay 2D linear weights only; exempt biases, RMSNorm, PLR freq, and priors."""
    decay, no_decay = [], []
    for name, param in model.named_parameters():
        if not param.requires_grad:
            continue
        if param.ndim < 2 or "norm" in name or "plr_freq" in name or "prior_weight" in name or name.endswith(".bias"):
            no_decay.append(param)
        else:
            decay.append(param)
    return [
        {"params": decay, "weight_decay": float(weight_decay)},
        {"params": no_decay, "weight_decay": 0.0},
    ]


def make_warmup_cosine_scheduler(
    optimizer: torch.optim.Optimizer,
    total_epochs: int,
    warmup_epochs: int = 5,
    min_lr_ratio: float = 0.04,
) -> torch.optim.lr_scheduler.LambdaLR:
    """Linear warmup followed by smooth cosine annealing down to min_lr_ratio * base_lr."""
    warm = max(1, min(int(warmup_epochs), max(1, total_epochs - 1)))
    denom = max(1, int(total_epochs) - warm)

    def lr_lambda(epoch: int) -> float:
        if epoch < warm:
            return 0.15 + 0.85 * ((epoch + 1) / warm)
        progress = min(1.0, (epoch - warm) / denom)
        cosine = 0.5 * (1.0 + math.cos(math.pi * progress))
        return float(min_lr_ratio + (1.0 - min_lr_ratio) * cosine)

    return torch.optim.lr_scheduler.LambdaLR(optimizer, lr_lambda=lr_lambda)


class AnchoredPriorRegularizer:
    """Pearce et al. (AISTATS 2020) Bayesian Anchored Ensembling regularizer.

    Pulls each ensemble member's parameters toward its own distinct random initialization anchor theta_{m,0}
    instead of zero. In-distribution likelihood dominates (low NLL/ECE/disagreement), while out-of-distribution
    directions revert toward distinct member priors -> genuine Bayesian epistemic OOD separation with ZERO
    runtime/schema overhead.
    """

    def __init__(
        self,
        model: nn.Module,
        strength: float = 1e-3,
        plr_strength: float = 2e-3,
        anchor_scale: float = 1.0,
        include_head: bool = False,
    ):
        self.strength = float(strength)
        self.plr_strength = float(plr_strength)
        self._pairs: List[Tuple[nn.Parameter, torch.Tensor, float]] = []
        for name, param in model.named_parameters():
            if not param.requires_grad:
                continue
            if "plr_freq" in name and self.plr_strength > 0.0:
                self._pairs.append((param, (param.detach() * float(anchor_scale)).clone(), self.plr_strength))
            elif param.ndim >= 2 and self.strength > 0.0:
                if (not include_head) and name.startswith("head."):
                    continue
                self._pairs.append((param, (param.detach() * float(anchor_scale)).clone(), self.strength))

    def penalty(self) -> torch.Tensor:
        if not self._pairs:
            return torch.zeros((), dtype=torch.float32)
        total = torch.zeros((), dtype=torch.float32)
        for param, anchor, coeff in self._pairs:
            diff = param - anchor
            total = total + (0.5 * coeff) * torch.mean(diff * diff)
        return total


class ModelEMA:
    """Exponential Moving Average of trainable parameters with step-adaptive warmup decay."""

    def __init__(self, model: nn.Module, decay: float = 0.985):
        self.base_decay = float(decay)
        self.updates = 0
        self.shadow: Dict[str, torch.Tensor] = {
            k: v.detach().clone() for k, v in model.named_parameters()
        }

    @torch.no_grad()
    def update(self, model: nn.Module) -> None:
        self.updates += 1
        d = min(self.base_decay, (1.0 + self.updates) / (10.0 + self.updates))
        one_minus_d = 1.0 - d
        for k, p in model.named_parameters():
            self.shadow[k].mul_(d).add_(p.detach(), alpha=one_minus_d)

    def state_dict_for(self, model: nn.Module) -> Dict[str, torch.Tensor]:
        out = {k: v.detach().clone() for k, v in model.state_dict().items()}
        for k, v in self.shadow.items():
            out[k] = v.clone()
        return out

    @torch.no_grad()
    def swap_into(self, model: nn.Module) -> Dict[str, torch.Tensor]:
        """Temporarily swaps EMA weights into model, returning backup of live weights."""
        backup = {k: p.detach().clone() for k, p in model.named_parameters()}
        for k, p in model.named_parameters():
            p.copy_(self.shadow[k])
        return backup

    @staticmethod
    @torch.no_grad()
    def restore(model: nn.Module, backup: Dict[str, torch.Tensor]) -> None:
        for k, p in model.named_parameters():
            p.copy_(backup[k])


class RMSNorm(nn.Module):
    def __init__(self, dim: int, eps: float = RMS_NORM_EPS):
        super().__init__()
        self.eps = eps
        self.weight = nn.Parameter(torch.ones(dim, dtype=torch.float32))

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        rms = torch.sqrt(torch.mean(x * x, dim=-1, keepdim=True) + self.eps)
        return (x / rms) * self.weight


class SwiGLUBlock(nn.Module):
    """Pre-RMSNorm Residual SwiGLU block: h <- h + W_out(SiLU(W_gate(Norm(h))) * W_val(Norm(h)))."""

    def __init__(self, hidden_dim: int, ff_dim: int, dropout: float = 0.08, residual_scale: float = 0.7):
        super().__init__()
        self.norm = RMSNorm(hidden_dim)
        self.w_gate = nn.Linear(hidden_dim, ff_dim)
        self.w_val = nn.Linear(hidden_dim, ff_dim)
        self.w_out = nn.Linear(ff_dim, hidden_dim)
        self.drop = nn.Dropout(dropout)
        with torch.no_grad():
            self.w_out.weight.mul_(residual_scale)
            self.w_out.bias.zero_()

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        h = self.norm(x)
        gated = F.silu(self.w_gate(h)) * self.w_val(h)
        return x + self.w_out(self.drop(gated))


class TabularResSwiGLUNet(nn.Module):
    """Unified SOTA tabular network accepting raw unstandardized features for zero-drift ONNX/C# parity."""

    def __init__(
        self,
        in_dim: int,
        out_dim: int,
        feature_mean: np.ndarray,
        feature_std: np.ndarray,
        hidden_dim: int = 48,
        ff_dim: int = 48,
        num_blocks: int = 2,
        num_frequencies: int = 2,
        dropout: float = 0.08,
        prior_skip_mode: str = "none",
        prior_skip_index: int = 0,
        target_mean: float = 0.0,
        target_std: float = 1.0,
        plr_freq_scale: float = 0.25,
        feature_dropout: float = 0.0,
    ):
        super().__init__()
        self.in_dim = int(in_dim)
        self.out_dim = int(out_dim)
        self.hidden_dim = int(hidden_dim)
        self.ff_dim = int(ff_dim)
        self.num_blocks = int(num_blocks)
        self.num_frequencies = int(num_frequencies)
        self.prior_skip_mode = prior_skip_mode
        self.prior_skip_index = int(prior_skip_index)
        self.feature_dropout = float(max(0.0, min(0.5, feature_dropout)))

        mean_t = torch.as_tensor(feature_mean, dtype=torch.float32).reshape(1, in_dim)
        std_t = torch.clamp(torch.as_tensor(feature_std, dtype=torch.float32).reshape(1, in_dim), min=1e-6)
        self.register_buffer("feature_mean", mean_t)
        self.register_buffer("feature_std", std_t)
        self.register_buffer("target_mean", torch.tensor(float(target_mean), dtype=torch.float32))
        self.register_buffer("target_std", torch.tensor(float(target_std), dtype=torch.float32))

        if self.num_frequencies > 0:
            self.plr_freq = nn.Parameter(
                torch.randn(in_dim, num_frequencies, dtype=torch.float32) * float(plr_freq_scale)
            )
            emb_dim = in_dim * (1 + 2 * num_frequencies)
        else:
            self.register_parameter("plr_freq", None)
            emb_dim = in_dim

        self.in_proj = nn.Linear(emb_dim, hidden_dim)
        res_scale = 1.0 / math.sqrt(max(1, 2 * num_blocks))
        self.blocks = nn.ModuleList([
            SwiGLUBlock(hidden_dim, ff_dim, dropout=dropout, residual_scale=res_scale)
            for _ in range(num_blocks)
        ])
        self.final_norm = RMSNorm(hidden_dim)
        self.head = nn.Linear(hidden_dim, out_dim)

        if prior_skip_mode == "tactical_log_style":
            self.prior_weight = nn.Parameter(torch.tensor(1.0, dtype=torch.float32))
            with torch.no_grad():
                self.head.weight.mul_(0.15)
                self.head.bias.zero_()
        elif prior_skip_mode == "pace_rolling_residual":
            self.register_parameter("prior_weight", None)
            with torch.no_grad():
                self.head.weight[0].mul_(0.10)
                self.head.bias[0].zero_()
                # Initialize log_var bias near clean-lap normalized variance (~0.025^2 -> ln(6.25e-4) ~= -7.4, start safe at -6.5)
                self.head.bias[1].fill_(-6.5)
        else:
            self.register_parameter("prior_weight", None)

    def forward(self, x_raw: torch.Tensor) -> torch.Tensor:
        z = torch.clamp((x_raw - self.feature_mean) / self.feature_std, -8.0, 8.0)
        if self.training and self.feature_dropout > 0.0:
            z = F.dropout(z, p=self.feature_dropout, training=True)

        if self.num_frequencies > 0 and self.plr_freq is not None:
            angles = (2.0 * math.pi) * z.unsqueeze(-1) * self.plr_freq.unsqueeze(0)
            flat_angles = angles.reshape(x_raw.shape[0], self.in_dim * self.num_frequencies)
            emb = torch.cat([z, torch.sin(flat_angles), torch.cos(flat_angles)], dim=-1)
        else:
            emb = z

        h = self.in_proj(emb)
        for blk in self.blocks:
            h = blk(h)
        out = self.head(self.final_norm(h))

        if self.prior_skip_mode == "pace_rolling_residual":
            base_pace = x_raw[:, self.prior_skip_index]
            # Bayesian cold-start gate: when 0 real clean observations exist (real_mask[0..4] all 0),
            # hold the unbiased shrinkage prior rather than drifting toward training-family average pace.
            evidence_gate = torch.clamp(torch.sum(x_raw[:, 5:10], dim=-1), 0.0, 1.0)
            mean_norm = base_pace + evidence_gate * (out[:, 0] * self.target_std + self.target_mean)
            log_var = out[:, 1]
            return torch.stack([mean_norm, log_var], dim=-1)

        if self.prior_skip_mode == "tactical_log_style" and self.prior_weight is not None:
            style_p = torch.clamp(
                x_raw[:, self.prior_skip_index : self.prior_skip_index + self.out_dim],
                min=1e-3,
                max=1.0,
            )
            return out + self.prior_weight * torch.log(style_p)

        return out


def _flat_round(t: torch.Tensor, digits: int = 7) -> list[float]:
    arr = t.detach().cpu().numpy().astype(np.float32).reshape(-1)
    return [round(float(v), digits) for v in arr]


def extract_res_swiglu_spec(model: TabularResSwiGLUNet) -> Dict:
    """Serializes exact flat row-major float32 weights for Unity JsonUtility (`ResSwiGLUSpec`)."""
    blocks_spec = []
    for blk in model.blocks:
        blocks_spec.append({
            "norm_weight": _flat_round(blk.norm.weight),
            "w_gate": _flat_round(blk.w_gate.weight),
            "b_gate": _flat_round(blk.w_gate.bias),
            "w_val": _flat_round(blk.w_val.weight),
            "b_val": _flat_round(blk.w_val.bias),
            "w_out": _flat_round(blk.w_out.weight),
            "b_out": _flat_round(blk.w_out.bias),
        })
    return {
        "num_frequencies": model.num_frequencies,
        "plr_freq": _flat_round(model.plr_freq) if model.plr_freq is not None else [],
        "hidden_dim": model.hidden_dim,
        "ff_dim": model.ff_dim,
        "in_weight": _flat_round(model.in_proj.weight),
        "in_bias": _flat_round(model.in_proj.bias),
        "blocks": blocks_spec,
        "final_norm_weight": _flat_round(model.final_norm.weight),
        "head_weight": _flat_round(model.head.weight),
        "head_bias": _flat_round(model.head.bias),
        "prior_skip_weight": round(float(model.prior_weight.detach().cpu().item()), 7)
        if model.prior_weight is not None
        else 1.0,
    }


def export_member_onnx(
    model: TabularResSwiGLUNet,
    onnx_path: str,
    sample_raw: np.ndarray,
    input_name: str = "features",
    output_name: str = "output",
) -> Tuple[str, float]:
    """Exports a single member to ONNX opset 17, validates graph, and verifies numerical parity against PyTorch."""
    model.eval()
    dummy = torch.zeros((1, model.in_dim), dtype=torch.float32)
    torch.onnx.export(
        model,
        dummy,
        onnx_path,
        input_names=[input_name],
        output_names=[output_name],
        dynamic_axes={input_name: {0: "batch"}, output_name: {0: "batch"}},
        opset_version=17,
        dynamo=False,
    )
    onnx.checker.check_model(onnx.load(onnx_path))

    so = ort.SessionOptions()
    so.intra_op_num_threads = 1
    so.inter_op_num_threads = 1
    so.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    sess = ort.InferenceSession(onnx_path, sess_options=so, providers=["CPUExecutionProvider"])
    sample_f32 = np.asarray(sample_raw, dtype=np.float32)
    ort_out = sess.run([output_name], {input_name: sample_f32})[0]
    with torch.no_grad():
        pt_out = model(torch.from_numpy(sample_f32)).numpy()
    max_diff = float(np.max(np.abs(ort_out - pt_out)))

    with open(onnx_path, "rb") as f:
        sha = hashlib.sha256(f.read()).hexdigest()
    return sha, max_diff


def forward_manifest_member_numpy(manifest: Dict, member_spec: Dict, raw_batch: np.ndarray) -> np.ndarray:
    """Exact pure-NumPy mirror of Unity C# `NeuralMlpNetwork.ForwardRaw` for T07 JSON parity verification."""
    x = np.asarray(raw_batch, dtype=np.float32)
    if x.ndim == 1:
        x = x[None, :]
    mean = np.asarray(manifest["feature_mean"], dtype=np.float32)
    std = np.maximum(np.float32(1e-6), np.asarray(manifest["feature_std"], dtype=np.float32))
    z = np.clip((x - mean) / std, np.float32(-8.0), np.float32(8.0))

    if manifest.get("arch_type") == ARCH_TYPE_RES_SWIGLU:
        spec = member_spec["res_swiglu"]
        in_dim = int(manifest["input_dim"])
        out_dim = int(manifest["output_dim"])
        h_dim = int(spec["hidden_dim"])
        ff_dim = int(spec["ff_dim"])
        n_freq = int(spec["num_frequencies"])

        if n_freq > 0:
            freq = np.asarray(spec["plr_freq"], dtype=np.float32).reshape(in_dim, n_freq)
            angles = (np.float32(2.0 * math.pi) * z[:, :, None] * freq[None, :, :]).reshape(len(x), in_dim * n_freq)
            emb = np.concatenate([z, np.sin(angles), np.cos(angles)], axis=-1)
        else:
            emb = z

        w_in = np.asarray(spec["in_weight"], dtype=np.float32).reshape(h_dim, -1)
        b_in = np.asarray(spec["in_bias"], dtype=np.float32)
        h = emb @ w_in.T + b_in

        for blk in spec["blocks"]:
            nw = np.asarray(blk["norm_weight"], dtype=np.float32)
            rms = np.sqrt(np.mean(h * h, axis=-1, keepdims=True) + np.float32(RMS_NORM_EPS))
            hn = (h / rms) * nw
            wg = np.asarray(blk["w_gate"], dtype=np.float32).reshape(ff_dim, h_dim)
            bg = np.asarray(blk["b_gate"], dtype=np.float32)
            wv = np.asarray(blk["w_val"], dtype=np.float32).reshape(ff_dim, h_dim)
            bv = np.asarray(blk["b_val"], dtype=np.float32)
            wo = np.asarray(blk["w_out"], dtype=np.float32).reshape(h_dim, ff_dim)
            bo = np.asarray(blk["b_out"], dtype=np.float32)
            g = hn @ wg.T + bg
            silu_g = g / (np.float32(1.0) + np.exp(-g))
            v = hn @ wv.T + bv
            h = h + (silu_g * v) @ wo.T + bo

        fnw = np.asarray(spec["final_norm_weight"], dtype=np.float32)
        rms = np.sqrt(np.mean(h * h, axis=-1, keepdims=True) + np.float32(RMS_NORM_EPS))
        hn = (h / rms) * fnw
        wh = np.asarray(spec["head_weight"], dtype=np.float32).reshape(out_dim, h_dim)
        bh = np.asarray(spec["head_bias"], dtype=np.float32)
        out = hn @ wh.T + bh

        skip_mode = manifest.get("prior_skip_mode", "none")
        skip_idx = int(manifest.get("prior_skip_index", 0))
        if skip_mode == "pace_rolling_residual":
            t_std = np.float32(manifest.get("target_std", 1.0))
            t_mean = np.float32(manifest.get("target_mean", 0.0))
            ev_gate = np.clip(np.sum(x[:, 5:10], axis=-1), np.float32(0.0), np.float32(1.0))
            out = out.copy()
            out[:, 0] = x[:, skip_idx] + ev_gate * (out[:, 0] * t_std + t_mean)
        elif skip_mode == "tactical_log_style":
            pw = np.float32(spec.get("prior_skip_weight", 1.0))
            style_p = np.clip(x[:, skip_idx : skip_idx + out_dim], np.float32(1e-3), np.float32(1.0))
            out = out + pw * np.log(style_p)
        return out.astype(np.float32)

    # Legacy v1 sequential dense MLP
    h = z
    for layer in member_spec["layers"]:
        w = np.asarray(layer["weights"], dtype=np.float32).reshape(layer["out_dim"], layer["in_dim"])
        b = np.asarray(layer["bias"], dtype=np.float32)
        h = h @ w.T + b
        act = layer["activation"].lower()
        if act == "relu":
            h = np.maximum(h, np.float32(0.0))
        elif act == "tanh":
            h = np.tanh(h)
    return h.astype(np.float32)


def ensemble_js_divergence(member_probs: np.ndarray) -> np.ndarray:
    """Epistemic uncertainty via Jensen-Shannon divergence across ensemble members: H(mean_p) - mean(H(p_m)).

    Args:
        member_probs: array of shape (M, N, C) or (M, C).
    """
    squeeze = member_probs.ndim == 2
    if squeeze:
        member_probs = member_probs[:, None, :]
    p_clip = np.clip(member_probs, 1e-7, 1.0)
    mean_p = np.clip(np.mean(p_clip, axis=0), 1e-7, 1.0)
    h_mean = -np.sum(mean_p * np.log(mean_p), axis=-1)
    h_members = -np.sum(p_clip * np.log(p_clip), axis=-1)
    js = np.maximum(0.0, h_mean - np.mean(h_members, axis=0))
    return float(js[0]) if squeeze else js
