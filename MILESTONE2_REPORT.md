# Milestone 2: Functional Prototype Report

**Project:** Adaptive F1-inspired racing game · **Engine:** Unity 6 (6000.6.9f1, URP), C#; Python tools
**Branch / commit:** `ai_driving` @ `771f934` · **Date:** 26 Nov 2026

> Design principle: **adapt the challenge, not the rules.** The human and the AI drive the same car physics under the same race rules. Difficulty changes only how hard the AI pushes, it is locked before the race, and there is no hidden catch-up.

---

## Summary

| Milestone task | Status | In one line |
|---|---|---|
| Implement the core AI algorithm | ✅ Prototype done | Racing-line optimiser, physics speed plan, control loop, and the v1.2 lookahead tactical planner |
| Integrate the AI into the game | ✅ Done | AI drives through the same command interface as the player; 1–22 opponents; AI-only mode |
| Develop the main game mechanics | ✅ Race done · ⏳ weekend not started | Monza-style track, shared F1-style physics, simplified F1 rules, full race flow |
| Test different game scenarios | ✅ Ongoing | ~40 logged races, including 9 unattended 22-car races run by script |
| Identify and fix implementation problems | ✅ Ongoing | Each fix traced to a logged cause (examples in §5) |
| Optimise performance | ⚠️ Partly | Off-physics logging, low-rate tactics, cached plans; frame rate not yet measured |

**Bottom line:** a playable race with fair, shared physics and a transparent rule-based AI that drives, races and recovers on its own, with no learned model. Two weaknesses remain. Lap-1 crashes at the first chicane are frequent, and real overtaking after lap 1 is rare because the AI drivers lap within about 1 s of each other.

---

## 1. Core AI algorithm

The AI is a conventional, explainable driver; there is no end-to-end machine learning. It runs in layers, and **safety always has the final say**.

```mermaid
flowchart LR
    S[Sense: own position, speed,<br/>cars nearby] --> T[Tactical planner<br/>10 Hz]
    T --> P[Path follower<br/>pure pursuit]
    P --> V[Pace controller<br/>target speed]
    V --> G[Track-limit and<br/>understeer guard]
    G --> F[Safety filter<br/>final say]
    F --> C[Car command<br/>same as human input]
    R[Recovery] -.-> C
```

| Component | What it does |
|---|---|
| **Racing line** | An optimiser minimises bending energy (Σ curvature² × distance) within the track width, 2 m inside the white lines. A wider radius gives a faster corner on the same grip. |
| **Speed profile** | Corner speed from grip and downforce, `v = √(μg / (|k| − μ·c_aero/m))`, capped by the steering lock the car really has. A backward braking pass uses a *friction circle*: braking eases off as the car turns in. |
| **Path follower** | Pure pursuit with a look-ahead that grows with speed. |
| **Pace controller** | Turns speed error into throttle and brake, with a 0.3 s braking preview. |
| **Lookahead tactical planner** (v1.2 D04) | Forecasts both cars to the next corner exit for each option (hold the line, follow in the tow, attack inside or outside, switchback, pass on a straight, defend, back out). It rejects infeasible ones: no room, crossing the track, a late inside attack with no way to back out, or a fast S-bend. It commits to the best one only if the predicted gain beats a per-driver threshold. A committed move always has an abort path. The scripted baseline driver stays selectable for comparison. |
| **Safety filter** (D08) | Keeps a minimum time gap (0.3 s on lap 1, 0.15 s after). It lifts off below 1.5 s to contact and brakes below 0.75 s. It reduces contact but cannot guarantee none. |
| **Recovery** | Resets a car that is flipped, stuck, facing the wrong way or at the barrier, using the same reset as the player's key. |
| **Track learning** | A car that understeers, crashes or reaches the white line lowers its planned speed around that point, and recovers a little each clean lap. The medians across drivers are saved between races. This is driver skill, not a physics change. |

**Difficulty and driver identity**
- The menu difficulty maps to **pace settings only**: grip use, planned braking, throttle cap and steering-lock share.
- Each of the 22 drivers has a fixed identity: a skill offset, aggression, late-braking, defending and patience. The top driver sits at the chosen difficulty and the others slightly below it.
- All constants are **provisional defaults**, not validated optima.

---

## 2. Integration into the game

- The AI controls its car only through the **same normalised command as the player**: steer [−1, 1], throttle [0, 1], brake [0, 1], DRS. It cannot change engine power, grip, collisions or classification.
- At every race start, a self-check confirms that **all cars share one identical physics spec**, and the result is logged.
- **Field size and modes:**
  - 1–22 AI opponents.
  - Human driver on or off (an AI-only race to watch).
  - Ghost mode (no car-to-car contact).
  - Lookahead or scripted tactics.
- **Default setup** (changeable in the menu): 22 AI cars, Expert, collisions on, no human car.
- The new Input System is used through one small wrapper (`GameInput`).
- **Research tooling:** the Unity Pipeline package (editor-only) lets a script run unattended test races: enter Play mode, start the race, wait for the results, stop.

---

## 3. Main game mechanics

| Area | State |
|---|---|
| **Track** | Monza-style circuit of about 2.5 km: Rettifilo, Curva Grande, Roggia, Lesmo 1–2, Ascari, Parabolica. 18 m wide with run-off; one-click rebuild in the editor. |
| **Car physics** | 800 kg, 750 kW power-limited drive, drag and downforce, DRS (−10 % drag), slipstream (up to −25 % drag), ABS, traction control. One spec for every car. |
| **Race flow** | Menu, five-light start, 3 laps, results with points 25-18-15-12-10-8-6-4-2-1, fastest lap shown. |
| **Simplified F1 rules** | Jump start (+5 s); track limits (strike = lap deleted, black-and-white flag at 3, +5 s from 4); DRS from lap 2 within 1 s at the detection line; blue and yellow flags. Same rules for human and AI. |
| **HUD and cameras** | Timing tower, minimap, chase and first-person cameras, optional racing-line overlay. |
| **Logs** | `race_log.txt` (events, encounters, declined attacks, resets, results) and `ai_telemetry.csv` (4 samples/s per car). |

**Not started yet** (planned for later milestones):
- the season and weekend structure (FP1–FP3, pre-qualifying review, qualifying);
- the player profile and difficulty recommendation;
- learned pace prediction and the MPC challenge planner;
- offline training.

---

## 4. Testing different scenarios

**Automated checks**
- **Editor self-check** (`Tools > Run Seam Self-Check`): physics parity, rules, track geometry, grid placement, speed planning, track learning and the tactical planner's duel cases. **All pass** (run in Unity at `771f934`).
- **Standalone tactics harness:** 16 planner scenarios, including:
  - a faster car into a hairpin attacks;
  - no room means no attack;
  - a late attack with no way to back out is rejected;
  - a defender covers the inside once;
  - no new move mid-corner or in the lap-1 calm zone.

  **All pass.**
- **Compile:** runtime and editor code build with 0 errors.

**Scenario races** (from the logs)

| Scenario | Result |
|---|---|
| Human + 3 AI, normal play | Race starts, AI cars lap and attack, 0 console errors |
| Human + 22 AI | Ran; AI-vs-AI and AI-vs-human passes observed |
| 22 AI only, collisions on, Expert | 9 unattended races run by script (table below) |
| Ghost mode, scripted vs lookahead tactics | Selectable and run in earlier play-tests |

**Controlled batch** (22 AI cars; every race starts from the same saved learning file):

| Batch (3 races each) | Resets per race | Median best lap | Passes after lap 1 |
|---|---|---|---|
| Baseline (current commit) | 12, 14, 3 | 41.2–41.4 s | 1, 1, 1 |
| Trial: skill-scaled learned limits | 43, 14, 17 | 41.2–43.0 s | 29 (wrecks), 0, 0 |
| Trial: wider lap-1 gap | 7, 15, 12 | 41.3–41.4 s | 0, 0, 2 |

Neither trial beat the baseline, so both were reverted. Results vary a lot from race to race (3–14 resets with identical code), so more races per change are needed to see small effects.

---

## 5. Problems identified and fixed

Every change came from a cause found in the logs. Selected examples from this milestone:

| Problem seen | Cause found | Fix |
|---|---|---|
| Followers held 0.4–0.9 s behind and never in the tow | Safety filter cut throttle on any closing within 0.8 s | Lift and brake by time-to-contact; smaller gap after lap 1 |
| 14 of 16 resets at the lap-1 start | Pass attempts in the packed grid | No tactics in the first 200 m; then a lap-1 calm zone to 700 m |
| Laps 1–2 s slow; cars at 37 % throttle onto the main straight | Learning capped the Parabolica *exit* instead of the apex, and kept lowering it | An exit now trims the apex; exit test uses the corner's own limit |
| Pass attempts started mid-corner | An apex with no braking zone ahead read as a straight | Hold the lane inside a corner |
| 741 of 1,400 "no room" rejections had only the target car nearby | Lane blocking zones overlapped, so the target also blocked the next lane | Narrower blocking zone for the car being attacked |
| AI hit a slower car after backing out of an attack | The merge back onto the line checked distance only, not closing speed | Merge blocked by time to contact |
| A side-by-side merge started a 19-reset pile-up | A car alongside on the line did not block the merge | Cars alongside block the merge too |
| The editor dropped out of Play mode during scripted tests | A domain reload right after a recompile | The test script waits until the editor is idle |

**Changes tried and reverted** (made things worse in testing):
- a track-distance gap for the safety filter (pack accordion: 39 resets);
- learned limits relative to a shared reference (all cars 1.5–2 s slower);
- the two trials in the batch table above.

---

## 6. Performance

**Done**
- Tactics run at **10 Hz**; physics, path following, pace, safety filter and motor commands run on the fixed physics tick.
- **Log writes are buffered** and flushed from `Update`, never from the physics step.
- Racing line and steering caps are computed once and cached. Speed plans are rebuilt only when the learning changes.
- Learning is saved once per race, at the finish.

**Not measured yet**
- Frame rate and CPU time per car with 23 cars.
- A profiler pass. Possible hot spots are each car scanning the field at 10 Hz and the forward sphere cast every physics tick.

---

## 7. Known limitations and next steps

1. **Lap-1 first-chicane pile-ups:** 3–15 resets per race at about 400 m. Two rule-based fixes did not help. Next: study frame-by-frame telemetry of the first impact before trying another rule.
2. **Little overtaking after lap 1:** best laps differ by only about 1 s across all skill levels, and pace does not correlate with driver skill. Same-pace cars cannot pass. Next: a deliberate, labelled pace spread between drivers, which is a design decision.
3. **The forward safety sensor is blind around tight bends.** The track-distance alternative caused worse bunching.
4. **Python tests** (7 written earlier) were not re-run for this report: `pytest` is not installed in the current environment.
5. **Later milestones:** the weekend structure, pre-qualifying review and difficulty lock flow; the player profile; learned prediction and MPC behind the fairness governor; the offline training pipeline.

---

## Key files

| Area | Files |
|---|---|
| AI driver and controllers | `Unity/Assets/Scripts/AI/Driving/AIDriver.cs`, `DrivingControllers.cs`, `SpeedProfile.cs`, `RacingLine.cs` |
| Tactical planner (v1.2) | `Unity/Assets/Scripts/AI/Driving/TacticalPlanner.cs` |
| Difficulty and pace mapping | `Unity/Assets/Scripts/AI/Driving/PaceProfileMapper.cs` |
| Track learning | `Unity/Assets/Scripts/AI/Driving/TrackLearning.cs` |
| Race, rules and settings | `Unity/Assets/Scripts/Race/RaceManager.cs`, `RaceRules.cs`, `RaceLog.cs` |
| Grid and opponents | `Unity/Assets/Scripts/AI/AIGrid.cs` |
| Self-checks | `Unity/Assets/Editor/SeamSelfCheck.cs` |
