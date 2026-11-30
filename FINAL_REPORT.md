# Final Report: Adaptive Racing Game

**Week 3: testing, optimization and presentation** · **As of:** 30 Nov 2026 · **Branch:** `polishing` (sections 1–3 measured on `main` @ `07d5bbd`) · **Engine:** Unity 6000.6.9f1 (URP), C#; Python and PyTorch for offline training

The final version runs full 22-car AI races with learned models, fairness locks and five selectable tactical modes. Week 3 experiments cut opening-lap crashes from 12/14/3 resets per race to 6/1/1. The `polishing` branch then made the race weekend playable (practice, pre-qualifying review, solo qualifying, race on the qualifying grid, session saves) and added two circuits, a restyled UI and visual polish. Consent, research export, a season and human playtests are still missing.

> Design principle: **adapt the challenge, not the rules.** Human and AI drive the same physics under the same rules. Difficulty changes only how hard the AI pushes, and it is locked before the race.

## 1. Experiments and performance testing

Two kinds of tests ran:

| Kind | Where | What it measures |
|---|---|---|
| Unity race batches | The game, in the editor | 3 races per configuration; 22 AI cars, Expert difficulty, 3 laps, same learning start file. Measures resets, impacts and clean passes after lap 1. |
| Python simulator benchmarks | `Python/evaluation/evaluate_all.py` | 3 simulated circuits × 6 player-bot families. Compares tactical drivers and adaptation planners. |

**Diagnostic experiments (Unity):**

- **Lap-1 crashes:** every first impact was at the first chicane entry, 330–340 m into the lap. A car stuck about 5 m off the racing line was 30–40 m/s slower on the tight inside. The follower's straight-ahead sensor saw it only 0.0–0.1 s before contact.
- **Is there anyone to pass?** About 115 of 231 driver pairs finished out of skill order. That is the same as a random order, so there were cars to pass.
- **Does defending cause crashes?** This tested a teammate's hypothesis. 19 defensive moves over 9 races were followed by a reset within 4 s only once, so defending was not the cause.
- **Why no passes on straights:** on the old physics the tow added about 1.7 m/s (2%) by the end of a 300 m straight. Followers gained only 0.00–0.06 s and never got alongside.

**Runtime performance:**

- **Decision time per tactical driver:** p50 / p99 per decision, measured in the Python simulator, ranges from 0.001 / 0.003 ms (Scripted) to 3.4 / 7.8 ms (neural). See section 2. The benchmark runs ONNX single-threaded, so part of the drop from the earlier 5.5 / 12.0 ms is the measurement setup, not the model.
- **Unity parity:** both ONNX ensembles match the Python models to a maximum error of 1.1e-6 (re-checked after the 30 Nov retrain; the PR #1 retrain reports 4.8e-7 for the tactical model and 9.5e-7 for M01).
- **Not measured:** in-game frame time and inference time in Unity.

## 2. Comparing algorithms and configurations

### AI configurations in Unity (old physics, before 30 Nov)

Each row adds one change to the row above. Values are per race, for 3 races.

| Configuration | Resets | Resets after lap 1 | Clean passes after lap 1 | Note |
|---|---|---|---|---|
| Baseline: lookahead tactics (771f934) | 12 / 14 / 3 | 0 / 0 / 0 | 0 / 0 / 0 | Safe but no racing |
| + 2× skill spread | 21 / 12 / 36 | 1 / 0 / 11 | 0 / 0 / 6 | More resets; dropped |
| + Lattice planner (7 lanes) | 7 / 32 / 28 | 0 / 7 / 10 | 0 / 17 / 20 | More passes; cars weaved at the chicane |
| + No swing-back within 3 s | 17 / 23 / 12 | 4 / 5 / 1 | 1 / 41 / 1 | Weaving reduced |
| + Path-conflict check | **6 / 1 / 1** | **0 / 0 / 0** | 0 / 0 / 0 | Safest; kept for every mode |
| + Tow modelled per lane | 2 / 3 / 42 | 0 / 0 / 8 | 0 / 0 / 69 | Race 3 was a lap-1 pile-up; its passes came from the wreck |
| + Rejoin line to brake | 39 / 4 / 15 | 23 / 0 / 0 | 91 / 0 / 0 | No benefit; dropped |
| 4 m follow gap on straights | — | — | — | Cancelled after 95 s: too many crashes |

**Smoke races on the final build (22 cars, Monza, 5 laps, 1 race each, after merging PR #1):**

| Tactical driver | Resets | Resets after lap 1 | Passes |
|---|---|---|---|
| World Model (neural), the default | 0 | 0 | 21 |
| Lattice | 4 (all at the first chicane) | 0 | 29 |

One race per mode is not enough to rank them.

### Tactical drivers (Python simulator, fixed difficulty; teammate's PR #1 run, 30 Nov)

| Driver | Clean pass rate | Clean defence rate | Contact rate | Latency p50 / p99 (ms) |
|---|---|---|---|---|
| Scripted | 37.4% | 37.6% | 6.57% | 0.001 / 0.003 |
| Non-interactive lookahead | 37.6% | 41.9% | 1.76% | 0.7 / 1.1 |
| World Model (template) | 31.5% | 54.7% | 2.04% | 2.6 / 5.2 |
| World Model (neural), retrained in PR #1 | 31.0% | 60.2% | 1.94% | 3.4 / 7.8 |

The world-model drivers defend best, at a small cost in passing. The neural driver's contact rate (1.94%) is slightly above the lookahead's (1.76%) and below the template's.

### Adaptation planners (Python simulator, 30 Nov run)

Band error is the gap between the AI's pace and the player's target pace band, in seconds per lap.

| Planner | Competitive: band error (s) | Adaptive training: band error (s) | Fairness violations |
|---|---|---|---|
| Fixed default | 2.450 | 2.450 | 0 |
| Rule-based | 1.968 | 1.810 | 0 |
| Predictive MPC | **1.550** | **1.423** | 0 |

The MPC planner matches player pace best in both modes with no fairness violations. In competitive mode it makes no live changes, as the lock requires.

## 3. Improvements to AI behaviour

| Change | Problem it fixed | Evidence |
|---|---|---|
| Path-conflict safety check (all modes) | Cars hit a slower car whose path crossed theirs out of sensor view | Lap-1 resets 12/14/3 → 6/1/1 |
| No swing-back rule (Lattice) | Cars swapped sides every second at the chicane | Weaving gone from encounter logs |
| Tow modelled per lane (Lattice) | Planner thought pulling out kept the tow, so cars left it 12–19 m back | 17 planner cases pass |
| Stronger, wider tow and DRS (shared physics) | Tow too weak to pass on short straights | Drag cut 0.25 → 0.42, DRS 0.10 → 0.46, band 1.0 s / 2.0 m → 1.2 s / 2.6 m |
| Neural tactical response model | Defences didn't react to the attacker's likely move | Clean defence rate 41.9% → 60.2% (simulator) |
| Duel collector and retrained response model (teammate, 30 Nov) | Response model needed more duel examples | Defence 59.6% → 60.2%, pass 32.6% → 31.0% after the PR #1 retrain (simulator); parity re-checked |
| Re-calibrated pace limits | Top difficulty overshot corners and got slower lap by lap | Fastest grip 1.70 → 1.52 |

## 4. Technical documentation

| Document | Contents |
|---|---|
| `adaptive_racing_architecture_v1_2.md` | Main specification: components, fairness rules, two predictive loops |
| `sequence_v1_2.md` | Phase order and exit gates |
| `unified_racing_game_ai_complete_structure.md` | Component catalogue, ownership, message contracts, acceptance checklist |
| `architecture_summary.md` | Short overview of the system |
| `CLAUDE.md` | Engineering rules and invariants for contributors |
| `PROGRESS_REPORT.md`, `MILESTONE2_REPORT.md` | Earlier milestones |
| `Python/evaluation/evaluation_report.md` | Simulator benchmark results |
| `FINAL_REPORT.md` | This report |

**How to run:**

- **Game:** open `Unity/` in Unity 6000.6.9f1 and play `F1CircuitScene`. The menu has Race Weekend, Quick Race (1–8 laps), a circuit picker (Monza, Hanoi, Oval) and a Settings / Research tab with the opponents, the AI tactics mode (cycles all five), the challenge mode, ghost cars and the human driver.
- **Checks:** `Tools > Run Seam Self-Check`, and `Tools > AI > Verify Neural Model Parity (T07)`.
- **Pace calibration:** `Tools > AI > Run Pace Sweep`.
- **Duel data collection:** `Tools > AI > Run Tactical Duel Collection (100 Laps)` (20 AI-only races of 5 laps).
- **Python:** `pip install -r Python/requirements.txt`, then the scripts in `Python/training` and `Python/evaluation`.
- **Logs:** `Unity/Logs/race_log.txt` and `ai_telemetry.csv`, after each race.

## 5. Project demonstration

A 10-minute demo using only features that work in the final build:

1. **Shared rules:** start a race with the human driver on and 5 AI opponents. Point out that the car spec line in the race log is identical for all cars.
2. **Fairness lock:** in competitive mode the difficulty is locked at the countdown, and the log shows zero difficulty writes during the race.
3. **Racecraft:** switch to an AI-only 22-car race. Press `L` for the racing line and `T` for the tactical debug view, which shows the candidate moves and forecasts.
4. **Comparing drivers:** cycle the tactics button between Scripted, World Model (neural) and Lattice. Show the same corner with each.
5. **Adaptation:** switch to Adaptive Training. At each lap boundary the log shows the planner's proposal, the governor's verdict and whether it was applied.
6. **Results:** show the tables in sections 2 and 3.

7. **Race weekend:** pick Race Weekend. Skip FP1 (it shows as Skipped, not as slow pace), drive a few laps in FP2 and end it early. The pre-qualifying review shows the evidence source, recommendation and uncertainty; confirm or pick a manual level, which locks it. Qualifying is one flying lap after a run-up and a 3-2-1 countdown, compared with preset AI times from the AI pace model at the locked level. The race then starts from that grid, and the qualifying review shows the lock was kept. Quit and Continue weekend resumes at the same stage.

Use the 1- or 2-lap race option to keep the demo short.

## 6. Results and limitations

**Results:**

- **Safety:** the path-conflict check removed resets after lap 1 in all three races and cut lap-1 resets to 6/1/1.
- **Tactics:** in simulation the neural world-model driver has the best defence rate (60.2%), with a contact rate of 1.94%.
- **Adaptation:** in simulation predictive MPC cuts pace-band error by 37% against the fixed default (2.45 → 1.55 s), with no fairness violations.
- **Models in Unity:** both learned ensembles run in Unity with Python–Unity parity verified.

### Limitations of the experiments

- **Few races:** 3 races per configuration detect only large effects. Single races swung from 3 to 36 resets with the same code.
- **Simulator vs game:** the tactical and adaptation comparisons come from the Python simulator, not Unity races.
- **Old physics:** all Unity batch numbers predate the 30 Nov physics change and need re-measuring.
- **Light contact isn't logged:** contacts that don't end in a reset aren't recorded.
- **Corrected mistake:** an early analysis measured a "straight" that actually contained a slow corner. Its conclusion, that the safety filter blocked passes, was wrong and has been replaced.
- **No human data:** there are 0 human playtest sessions, so nothing yet shows the challenge suits real players.

### What is lacking from the base architecture

The race weekend, saves and extra circuits were added on the `polishing` branch (rows marked *done*). The biggest remaining gaps are human data and the consent needed to collect it.

| Area | Architecture requires | Final state | Why it matters |
|---|---|---|---|
| Race weekend | FP1–FP3, pre-qualifying review, one qualifying run, qualifying review, race; practice skippable | *Done.* Hub with Run / Skip / Skip remaining / End session; idempotent transitions; solo qualifying (one flying lap) against preset AI times; race on the qualifying grid | — |
| Pre-qualifying review | Evidence, recommendation, uncertainty and a manual option before the lock | *Done.* Review screen with evidence source, recommendation ± uncertainty and four manual levels; confirming locks the difficulty | — |
| Saves and player profile | Session-boundary saves, profile store, reset and deletion | *Done for one weekend.* JSON save at each session boundary with retry on failure; profile rebuilt from saved laps; delete button. No profile carried across weekends | Each new weekend is a cold start |
| Consent and research export | Off by default, opt-in, pseudonymised | Not implemented | Human data can't be collected under the stated rules |
| Circuits | 3 baked circuits with reference calibration | *Done in Unity:* Monza, Hanoi-style street circuit, oval. Hanoi and the oval have no M02 table; M02 interpolates a Unity pace sweep there (5 levels x 3 clean laps) and reports them as unsupported, so the planner uses its fallback | Before the sweep, preset qualifying times there were 6–12 s too slow (generic curve) |
| Season | 19–22 weekends with standings | One weekend at a time; points per race only | No championship context |
| M02 calibration | Matches the shipped driver and physics | Monza table rebuilt 30 Nov; its clean-air rows rest on a Unity pace sweep of 5 difficulty levels with 3 clean laps each, the rest interpolated. The track reference lap (Monza 43.0 s) is only the normalisation constant for player pace; the planner's target lap times cancel it out, so it does not bias proposals | Thin Monza data; no table for the new circuits |
| Telemetry records | Run manifest, session and lap records, schema-checked | Record types exist; output is a text log, CSVs and the weekend save, with no manifest or schema checks | Runs can't be reproduced from the files alone |
| Assemblies | 12 assemblies and an explicit composition root | One assembly; services built inside `RaceManager` | The compiler can't enforce dependency rules |
| Unity evaluation and bots | Batch runners, scenario assertions, player bots in Unity | Batch and end-to-end scripts in `Unity/AgentScripts/` (need the Unity Pipeline CLI); bots only in the simulator | No player bots in Unity |
| Human evaluation | Opt-in playtests reported apart from simulation | 0 sessions | No evidence for human players |
| Python environment | Reproducible tests | `requirements.txt` now lists scikit-learn; `Python/tests` has no `__init__.py`, so run it with pytest, not `unittest discover` | — |

### Recommended future work

1. Consent screen and pseudonymised research export, then the first opt-in human playtest.
2. Build M02 tables for Hanoi and the oval from more pace sweeps, so the planner has model support there.
3. Collect more Monza clean-air samples for M02.
4. Re-measure AI racing per tactical mode with the new tow, in larger batches, and log all contacts.
5. A season of weekends with standings, and a player profile carried between weekends.
6. Split the code into the architecture's assemblies with a composition root.
