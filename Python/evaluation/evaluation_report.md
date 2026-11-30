# Adaptive Racing AI — Phase 2–6 Evaluation Report (T08)

> **Provenance Notice:** All quantitative results below are from **simulated multi-circuit & held-out bot-family benchmarks**. Opt-in human playtests are tracked separately and are not conflated with simulated metrics.

**Release Gate Status:** `APPROVED` (12/12 gates passed)

## 1. Phase 3–4 First Demo Check: Identical Hairpin vs Distinct Style Histories

| Model | LateBraker Profile Choice | SwitchbackProne Profile Choice | Forecast-Driven Decision Switch |
|---|---|---|---|
| ActionConditionedTemplate | `DefendInside` | `HoldLine` | `True` |
| ActionConditionedNeural | `DefendInside` | `HoldLine` | `True` |

## 2. Tactical Variant Comparison (Fixed Difficulty, Matched Physics & Safety, 3 Circuits × 6 Bot Families)

| Tactical Variant | Clean Pass Rate | Clean Defense Rate | Contact Rate | Off-Track | Aborts | Safety Overrides | Latency p50 / p99 (ms) |
|---|---|---|---|---|---|---|---|
| Scripted | 37.4% | 37.6% | 6.57% | 13 | 0 | 501 | 0.001 / 0.001 |
| NonInteractiveLookahead | 37.6% | 41.9% | 1.76% | 21 | 244 | 482 | 0.657 / 1.089 |
| ActionConditionedTemplate | 31.5% | 54.7% | 2.04% | 20 | 197 | 420 | 2.585 / 5.167 |
| ActionConditionedNeural | 31.0% | 60.2% | 1.94% | 21 | 205 | 406 | 3.436 / 7.826 |

- Neural benchmark epistemic JS divergence: mean `0.02959`, p95 `0.06648` (calibrated OOD fallback threshold: `0.3657`).

## 3. Challenge Adaptation Comparison (Locked Tactical Driver `v1.2-acwm`, 3 Circuits × 6 Bot Families)

### Mode: `CompetitiveSeason`

| Planner | Mean Band Error (s) | Cold Start 0 Laps (s) | 1–3 Laps (s) | >3 Laps (s) | Live Changes | Fairness Violations |
|---|---|---|---|---|---|---|
| FixedDefault | 2.450 | 2.712 | 2.409 | 2.255 | 0 | 0 |
| RuleBasedA08 | 1.968 | 2.712 | 1.860 | 1.404 | 0 | 0 |
| PredictiveMPC | 1.550 | 2.712 | 1.108 | 0.912 | 0 | 0 |

### Mode: `AdaptiveTraining`

| Planner | Mean Band Error (s) | Cold Start 0 Laps (s) | 1–3 Laps (s) | >3 Laps (s) | Live Changes | Fairness Violations |
|---|---|---|---|---|---|---|
| FixedDefault | 2.450 | 2.712 | 2.409 | 2.255 | 0 | 0 |
| RuleBasedA08 | 1.810 | 2.509 | 1.672 | 1.313 | 516 | 0 |
| PredictiveMPC | 1.423 | 2.480 | 1.023 | 0.842 | 518 | 0 |

## 4. ML Calibration, Parity & Ensemble Epistemic Uncertainty (`v2.0.0` 5× ResSwiGLU)

### 4.1 Tactical Response Ensemble (22 → 5, `tactical_log_style` prior skip)

| Metric | Neural 5× ResSwiGLU | Template Baseline | Notes |
|---|---|---|---|
| Holdout NLL | `1.3819` | `1.4422` | Lower is better (proper scoring rule) |
| Holdout Brier Score | `0.7014` | `0.726` | Multi-class probability accuracy |
| Holdout ECE (10-bin) | `0.0385` | `0.0573` | Post-hoc temperature `T=1.0` |
| Accuracy / Macro-F1 | `0.435` / `0.3881` | `0.4163` / `0.3445` | Unseen holdout bot families |
| Epistemic JS (ID vs OOD) | `0.02822` vs `0.21163` (`7.5×`) | n/a | OOD fallback threshold `max_epistemic_js=0.3657` |
| Real Unity Encounters Ingested | `5874` | n/a | Domain & inverse-sqrt class reweighted |
| Parity & 5× CPU Latency | ONNX `4.77e-07` / JSON `8.94e-08` | n/a | p50 `0.2559 ms`, p99 `0.6854 ms` |

### 4.2 M01 Player Pace Ensemble (16 → 2, `pace_rolling_residual` prior skip) & M02 Calibration

| Metric | M01 5× ResSwiGLU | Rolling Baseline | Notes |
|---|---|---|---|
| 1-Step Holdout MAE (norm) | `0.0253` | `0.0339` | RMSE `0.0346`, Gaussian NLL `-2.9466` |
| H=3 Rollout MAE (step 1 / 2 / 3) | `[0.968, 1.288, 1.259]` s | `[1.372, 1.563, 1.515]` s | 3-step gap MAE `2.923 s` |
| Calibrated 90% Coverage (1-step / H=3) | `0.8908` / `0.9023` | n/a | Target `0.90`, conformal `variance_scale=1.395` |
| Epistemic Disagreement (ID vs OOD) | `0.0064` vs `0.0324` (`5.09×`) | n/a | Ensemble member mean std |
| Parity & 5× CPU Latency | ONNX `9.54e-07` / JSON `1.19e-07` | n/a | p50 `0.3321 ms`, p99 `0.9173 ms` |
| M02 Isotonic AI Pace Tables | `6` tables (`monotonic=True`) | n/a | Real Unity PaceSweep levels: `5` |

| Cold-Start Regime | N | M01 MAE (norm) | Rolling MAE (norm) | Mean Pred Std | 90% Coverage |
|---|---|---|---|---|---|
| `0_clean` | 191 | `0.0553` | `0.0553` | `0.0844` | `0.9738` |
| `1_to_3_clean` | 816 | `0.0239` | `0.0366` | `0.031` | `0.8946` |
| `gt_3_clean` | 1081 | `0.0211` | `0.0281` | `0.0248` | `0.8733` |

## 5. Human Playtest & Consent Protocol (Separated from Simulation)

- Completed opt-in human sessions: `0` (ready for local playtesting via Unity `RaceLog` + explicit `G05` consent).
- Required human metrics to collect separately: perceived fairness (1–5), perceived challenge match (1–5), enjoyment (1–5), racecraft believability (1–5), and cold-start experience with skipped practice.
