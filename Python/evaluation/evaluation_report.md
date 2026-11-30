# Adaptive Racing AI — Phase 2–6 Evaluation Report (T08)

> **Provenance Notice:** All quantitative results below are from **simulated multi-circuit & held-out bot-family benchmarks**. Opt-in human playtests are tracked separately and are not conflated with simulated metrics.

**Release Gate Status:** `APPROVED`

## 1. Phase 3–4 First Demo Check: Identical Hairpin vs Distinct Style Histories

| Model | LateBraker Profile Choice | SwitchbackProne Profile Choice | Forecast-Driven Decision Switch |
|---|---|---|---|
| ActionConditionedTemplate | `DefendInside` | `HoldLine` | `True` |
| ActionConditionedNeural | `DefendInside` | `HoldLine` | `True` |

## 2. Tactical Variant Comparison (Fixed Difficulty, Matched Physics & Safety, 3 Circuits × 6 Bot Families)

| Tactical Variant | Clean Pass Rate | Clean Defense Rate | Contact Rate | Off-Track | Aborts | Safety Overrides | Latency p50 / p99 (ms) |
|---|---|---|---|---|---|---|---|
| Scripted | 37.4% | 37.6% | 6.57% | 13 | 0 | 501 | 0.001 / 0.003 |
| NonInteractiveLookahead | 37.6% | 41.9% | 1.76% | 21 | 244 | 482 | 0.761 / 1.517 |
| ActionConditionedTemplate | 31.5% | 54.7% | 2.04% | 20 | 197 | 420 | 3.186 / 6.210 |
| ActionConditionedNeural | 32.1% | 60.2% | 1.76% | 21 | 216 | 402 | 3.781 / 7.506 |

## 3. Challenge Adaptation Comparison (Locked Tactical Driver `v1.2-acwm`, 3 Circuits × 6 Bot Families)

### Mode: `CompetitiveSeason`

| Planner | Mean Band Error (s) | Cold Start 0 Laps (s) | 1–3 Laps (s) | >3 Laps (s) | Live Changes | Fairness Violations |
|---|---|---|---|---|---|---|
| FixedDefault | 2.450 | 2.712 | 2.409 | 2.255 | 0 | 0 |
| RuleBasedA08 | 2.033 | 2.712 | 1.983 | 1.477 | 0 | 0 |
| PredictiveMPC | 1.553 | 2.712 | 1.060 | 0.962 | 0 | 0 |

### Mode: `AdaptiveTraining`

| Planner | Mean Band Error (s) | Cold Start 0 Laps (s) | 1–3 Laps (s) | >3 Laps (s) | Live Changes | Fairness Violations |
|---|---|---|---|---|---|---|
| FixedDefault | 2.450 | 2.712 | 2.409 | 2.255 | 0 | 0 |
| RuleBasedA08 | 1.877 | 2.530 | 1.798 | 1.369 | 520 | 0 |
| PredictiveMPC | 1.435 | 2.478 | 1.000 | 0.896 | 513 | 0 |

## 4. Human Playtest & Consent Protocol (Separated from Simulation)

- Completed opt-in human sessions: `0` (ready for local playtesting via Unity `RaceLog` + explicit `G05` consent).
- Required human metrics to collect separately: perceived fairness (1–5), perceived challenge match (1–5), enjoyment (1–5), racecraft believability (1–5), and cold-start experience with skipped practice.
