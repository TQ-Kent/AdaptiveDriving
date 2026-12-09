# Adaptive Racing Game

An F1-inspired racing game built in **Unity 6 (`6000.6.9f1`, URP)** and **C#**, with offline model training, calibration, and simulation benchmarks in **Python** and **PyTorch**.

> **Design principle:** *Adapt the challenge, not the rules.* Human and AI vehicles share the exact same physics and race rules; difficulty scales only how hard the AI pushes, and is locked before competitive racing begins.

## Key Features

- **3 Baked Circuits:** Monza-style circuit (`F1CircuitScene`), Hanoi-style street circuit (`HanoiCircuitScene`), and Oval (`OvalCircuitScene`).
- **Race Weekend Flow:** Optional FP1–FP3 practice sessions (individually skippable or endable early), Pre-Qualifying Review (evidence source, recommended difficulty ± uncertainty, or manual override), Solo Qualifying (run-up + flying lap), and Race from the earned grid under the locked challenge.
- **Quick Race & Research Modes:** Configurable 1–8 lap races, 1–22 AI opponents or local 2-player mode, ghost cars, AI-only spectate mode, and **5 selectable AI tactical modes**:
  - `Scripted` (rule baseline)
  - `NonInteractiveLookahead` (lookahead planner)
  - `ActionConditionedTemplate` (world model with template response)
  - `ActionConditionedNeural` (default — world model with 5× ResSwiGLU neural ensemble)
  - `Lattice` (multi-lane lattice planner)
- **In-Process AI Runtime & Fairness Policy:** Zero-GC C# inference (`NeuralMlpRuntime`), 3-step MPC challenge planner (`MPCChallengePlanner`), `FairnessGovernor`, and `DifficultyConfigApplier` running directly from exported JSON manifests in `Unity/Assets/StreamingAssets/AIModels/`.

## Repository Layout

- `Unity/` — Unity 6 project (`Assets/Scenes/`, `Assets/Scripts/`, `Assets/Editor/`, `Assets/StreamingAssets/AIModels/`)
- `Python/` — Offline training (`training/`), simulator benchmarks & race analysis (`evaluation/`), exported artifacts (`artifacts/`), M02 pace sweep CSV (`calibration/`), and tests (`tests/`)
- `docs/` — Architecture specifications, sequence/structure docs, diagrams, and final report

## Running the Game (Unity)

1. Open `Unity/` in **Unity `6000.6.9f1`**.
2. Open `Assets/Scenes/F1CircuitScene.unity` and press **Play**.
3. Useful Unity Editor tools under `Tools`:
   - `Tools > Run Seam Self-Check` — runs physics, rules, tactics, weekend policy, and runtime unit checks.
   - `Tools > AI > Verify Neural Model Parity (T07)` — verifies C# runtime parity against exported Python parity vectors and M02 monotonicity.
   - `Tools > Track > Rebuild Track (track, scenery, pit)` — regenerates baked track meshes, scenery, and pit complex.
   - `Tools > AI > Run Pace Sweep` / `Tools > AI > Tactical Duel Collector...` — offline calibration and duel-log collection tools.

## Controls

- `WASD` — Drive (P2 uses Arrow keys in 2-player mode)
- `Shift` — DRS
- `Space` — Handbrake
- `R` — Reset to track
- `V` — Camera view / split screen
- `P` — First-person cockpit view
- `N` — Toggle minimap
- `L` — Toggle AI racing line
- `T` — Toggle tactical debug overlay
- `Esc` — Pause menu

## Python Training & Tests

```bash
pip install -r Python/requirements.txt
python -m pytest Python/tests
```

- Retrain models & run release gate: `python -m training.release_gate` (from `Python/`)
- Run simulator benchmarks: `python -m evaluation.evaluate_all` (from `Python/`)

## Documentation

- [Final Report](docs/FINAL_REPORT.md)
- [Architecture Summary](docs/architecture_summary.md)
- [Architecture v1.2 Specification](docs/adaptive_racing_architecture_v1_2.md)
- [Implementation Sequence v1.2](docs/sequence_v1_2.md)
- [Unified System Structure](docs/unified_racing_game_ai_complete_structure.md)
