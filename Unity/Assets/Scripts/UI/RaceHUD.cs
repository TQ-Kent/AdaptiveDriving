using System.Collections.Generic;
using F1Racing.AI.Adaptation;
using F1Racing.AI.Driving;
using F1Racing.CameraSystem;
using F1Racing.Policy;
using F1Racing.Race;
using F1Racing.Track;
using F1Racing.Vehicle;
using UnityEngine;
using T = F1Racing.UI.RaceTheme;

namespace F1Racing.UI
{
    /// <summary>
    /// Race screens (OnGUI, RaceTheme look): main menu, weekend hub and reviews, start lights, timing tower, lap timer,
    /// practice/qualifying overlays, name tags, pause and results. Displays RaceManager / WeekendFlow state and sends
    /// them commands; owns no race state itself.
    /// </summary>
    public class RaceHUD : MonoBehaviour
    {
        private const float NameTagRangeM = 120f;
        private enum MenuTab { Home, QuickRace, Research }
        private static MenuTab _tab = MenuTab.Home; // static: the menu's own settings reload the scene

        private RaceManager _race;
        private bool _confirmReset; // race 14: the learning was deleted by a misclick, so reset needs a second click
        private bool _confirmDeleteSave;
        private float _chosenDifficulty = float.NaN; // pre-qualifying review: the player's pick (NaN = take the recommendation)
        private bool _busy, _paused;
        private F1ChaseCamera _chase;
        private Camera _cam;

        public static RaceHUD Create(RaceManager race)
        {
            var hud = race.gameObject.AddComponent<RaceHUD>();
            hud._race = race;
            foreach (F1ChaseCamera c in FindObjectsByType<F1ChaseCamera>())
                if (!c.isSecondaryCamera) hud._chase = c;
            hud._cam = hud._chase != null ? hud._chase.GetComponent<Camera>() : Camera.main;
            return hud;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => _tab = MenuTab.Home;

        private void Update()
        {
            bool running = _race != null && (_race.Phase == RacePhase.Countdown || _race.Phase == RacePhase.Racing);
            if (running && GameInput.Down(KeyCode.Escape)) SetPaused(!_paused);
            if (!running && _paused) SetPaused(false);
        }

        private void SetPaused(bool paused)
        {
            _paused = paused;
            Time.timeScale = paused ? 0f : 1f; // race clocks use scaled time, so lap times are unaffected
        }

        private void OnDestroy()
        {
            if (_paused) Time.timeScale = 1f;
        }

        private void OnGUI()
        {
            if (_race == null) return;
            T.Init();
            GUI.enabled = !_busy;
            if (WeekendFlow.SaveError != null) { DrawSaveError(); return; }
            switch (_race.Session)
            {
                case SessionMode.WeekendHub: DrawWeekendHub(); return;
                case SessionMode.Practice: DrawPractice(); DrawViewButton(); DrawPause(); return;
                case SessionMode.Qualifying: DrawQualifying(); DrawViewButton(); DrawPause(); return;
            }
            switch (_race.Phase)
            {
                case RacePhase.Menu: DrawMenu(); break;
                case RacePhase.Countdown: DrawLights(); DrawTower(); break;
                case RacePhase.Racing: DrawRace(); break;
                case RacePhase.Finished: DrawRace(); DrawResults(); break;
            }
            if (_race.Phase != RacePhase.Menu) { DrawViewButton(); DrawPause(); }
        }

        // ---------------- Main menu ----------------

        private void DrawMenu()
        {
            T.Veil(0.5f);
            float x = 70f, y = Mathf.Max(40f, Screen.height * 0.08f);
            GUI.Label(new Rect(x, y, 600f, 70f), "ADAPTIVE", T.H1);
            T.Label(new Rect(x + 300f, y, 200f, 70f), "F1", T.H1, T.Accent);
            T.Fill(new Rect(x, y + 72f, 360f, 4f), T.Accent);
            GUI.Label(new Rect(x, y + 82f, 500f, 24f), "Adapt the challenge, not the rules.", T.Small);
            if (GameModeManager.TrackMeshStale)
                T.Label(new Rect(x, y + 108f, 700f, 22f), "Track meshes are out of date: Tools > Track > Rebuild Track", T.Body, T.Yellow);

            float by = y + 150f, bw = 320f;
            // Circuit picker: each circuit is its own scene, so picking one loads it (the menu reopens there).
            GUI.Label(new Rect(x, by - 4f, bw, 20f), "CIRCUIT", T.Small);
            by += 18f;
            float cwid = (bw - 12f) / 3f;
            for (int i = 0; i < TrackLayouts.All.Length; i++)
            {
                TrackLayoutData t = TrackLayouts.All[i];
                if (GUI.Button(new Rect(x + i * (cwid + 6f), by, cwid, 34f), t.Name.ToUpper(), RaceSettings.Track == t.Layout ? T.ChipOn : T.Chip))
                    GameModeManager.SelectTrack(t.Layout);
            }
            by += 48f;
            if (GUI.Button(new Rect(x, by, bw, 58f), "NEW RACE WEEKEND", T.Primary) && WeekendFlow.NewWeekend()) Go();
            by += 68f;
            if (WeekendFlow.HasSave)
            {
                if (GUI.Button(new Rect(x, by, bw, 46f), "CONTINUE WEEKEND", T.Button) && WeekendFlow.Load()) Go();
                by += 56f;
            }
            if (GUI.Button(new Rect(x, by, bw, 46f), "QUICK RACE", _tab == MenuTab.QuickRace ? T.ChipOn : T.Button)) _tab = MenuTab.QuickRace;
            by += 56f;
            if (GUI.Button(new Rect(x, by, bw, 46f), "RESEARCH & SETTINGS", _tab == MenuTab.Research ? T.ChipOn : T.Button)) _tab = MenuTab.Research;

            float px = x + bw + 50f, pw = Mathf.Min(640f, Screen.width - px - 50f);
            Rect panel = new Rect(px, y + 150f, pw, Mathf.Min(560f, Screen.height - y - 210f));
            T.Panel(panel);
            Rect body = new Rect(panel.x + 24f, panel.y + 20f, panel.width - 48f, panel.height - 40f);
            switch (_tab)
            {
                case MenuTab.Home: DrawHomeCard(body); break;
                case MenuTab.QuickRace: DrawQuickRaceCard(body); break;
                case MenuTab.Research: DrawResearchCard(body); break;
            }

            GUI.Label(new Rect(x, Screen.height - 40f, Screen.width - 2f * x, 24f),
                "WASD drive · Shift DRS · Space handbrake · R reset · Esc pause · P first person · N map · click a name in the tower to watch that car"
                + (GameModeManager.FunMode ? " · M model · F front cam" : ""), T.Small);
        }

        private void DrawHomeCard(Rect b)
        {
            GUI.Label(new Rect(b.x, b.y, b.width, 34f), "RACE WEEKEND", T.H2);
            float y = b.y + 44f;
            string[] steps = { "FP1 · FP2 · FP3", "Pre-qualifying review", "Qualifying", "Race" };
            string[] notes =
            {
                "Optional free practice. Skip any of it; skipping never counts against you.",
                "See the evidence and the recommended challenge, or pick your own. Confirming locks it.",
                "Every car gets an out-lap and one flying lap. The lap times set the grid.",
                "Start where you qualified. The challenge stays locked: no catch-up, no hidden help.",
            };
            for (int i = 0; i < steps.Length; i++)
            {
                T.Fill(new Rect(b.x, y + 4f, 30f, 30f), T.Accent);
                GUI.Label(new Rect(b.x, y + 4f, 30f, 30f), (i + 1).ToString(), T.BodyCenter);
                GUI.Label(new Rect(b.x + 44f, y, b.width - 44f, 22f), steps[i], T.H3);
                GUI.Label(new Rect(b.x + 44f, y + 22f, b.width - 44f, 36f), notes[i], T.Small);
                y += 66f;
            }
            y += 6f;
            GUI.Label(new Rect(b.x, y, b.width, 40f),
                "Quick Race starts a single race straight away with the settings you choose. Research & Settings holds the AI and evaluation options.", T.Small);
            if (WeekendFlow.HasSave)
            {
                y += 52f;
                if (GUI.Button(new Rect(b.x, y, 360f, 30f), _confirmDeleteSave ? "Click again to delete the weekend save and profile" : "Delete weekend save / profile", T.Chip))
                {
                    if (!_confirmDeleteSave) _confirmDeleteSave = true;
                    else { _confirmDeleteSave = false; WeekendFlow.DeleteSave(); }
                }
            }
        }

        private void DrawQuickRaceCard(Rect b)
        {
            GUI.Label(new Rect(b.x, b.y, b.width, 34f), "QUICK RACE", T.H2);
            float y = b.y + 48f, cw = b.width;

            GUI.Label(new Rect(b.x, y, cw, 22f), "Race length", T.H3); y += 26f;
            int lapIdx = Mathf.Max(0, System.Array.IndexOf(RaceSettings.LapChoices, RaceSettings.Laps));
            int newLap = GUI.Toolbar(new Rect(b.x, y, cw * 0.6f, 34f), lapIdx, new[] { "3 Laps", "5 Laps", "8 Laps" }, T.Chip);
            if (newLap != lapIdx) RaceSettings.Laps = RaceSettings.LapChoices[newLap];
            y += 50f;

            GUI.Label(new Rect(b.x, y, cw, 22f), "Difficulty (locked for the whole race)", T.H3); y += 26f;
            int d = GUI.Toolbar(new Rect(b.x, y, cw, 36f), RaceSettings.DifficultyIndex, RaceSettings.DifficultyNames, T.Chip);
            if (d != RaceSettings.DifficultyIndex) { RaceSettings.DifficultyIndex = d; GameModeManager.ReloadScene(); } // the grid is built with it
            y += 52f;

            if (GameModeManager.AIOpponents)
            {
                GUI.Label(new Rect(b.x, y, cw, 22f), "AI opponents", T.H3);
                int o = RaceSettings.Opponents;
                float bw = 54f, ox = b.x + 170f;
                if (GUI.Button(new Rect(ox, y - 4f, bw, 32f), "-5", T.Chip)) o -= 5;
                if (GUI.Button(new Rect(ox + bw + 6f, y - 4f, bw, 32f), "-1", T.Chip)) o -= 1;
                GUI.Label(new Rect(ox + 2f * (bw + 6f), y - 4f, 60f, 32f), RaceSettings.Opponents.ToString(), T.BodyCenter);
                if (GUI.Button(new Rect(ox + 2f * (bw + 6f) + 66f, y - 4f, bw, 32f), "+1", T.Chip)) o += 1;
                if (GUI.Button(new Rect(ox + 3f * (bw + 6f) + 66f, y - 4f, bw, 32f), "+5", T.Chip)) o += 5;
                o = Mathf.Clamp(o, 1, RaceSettings.MaxOpponents);
                if (o != RaceSettings.Opponents) { RaceSettings.Opponents = o; GameModeManager.ReloadScene(); } // the grid is built with it
                y += 46f;
                float half = (cw - 10f) * 0.5f;
                if (GUI.Button(new Rect(b.x, y, half, 38f), "I DRIVE", RaceSettings.HumanPlayer ? T.ChipOn : T.Chip) && !RaceSettings.HumanPlayer)
                { RaceSettings.HumanPlayer = true; GameModeManager.ReloadScene(); }
                if (GUI.Button(new Rect(b.x + half + 10f, y, half, 38f), "WATCH AN AI RACE", !RaceSettings.HumanPlayer ? T.ChipOn : T.Chip) && RaceSettings.HumanPlayer)
                { RaceSettings.HumanPlayer = false; GameModeManager.ReloadScene(); }
                y += 52f;
            }
            else
            {
                GUI.Label(new Rect(b.x, y, cw, 22f), "Local 2 players: P1 WASD, P2 arrow keys.", T.Body);
                y += 40f;
            }

            if (GUI.Button(new Rect(b.x, Mathf.Max(y + 10f, b.yMax - 60f), cw, 60f), "START QUICK RACE", T.Primary)) { _confirmReset = false; _race.StartCountdown(); }
        }

        private void DrawResearchCard(Rect b)
        {
            GUI.Label(new Rect(b.x, b.y, b.width, 34f), "RESEARCH & SETTINGS", T.H2);
            float y = b.y + 48f, half = (b.width - 10f) * 0.5f;
            if (GUI.Button(new Rect(b.x, y, half, 34f), GameModeManager.FunMode ? "Fun mode: on" : "Fun mode: off", GameModeManager.FunMode ? T.ChipOn : T.Chip)) GameModeManager.SwitchMode();
            if (GUI.Button(new Rect(b.x + half + 10f, y, half, 34f), GameModeManager.AIOpponents ? "Opponents: AI" : "Opponents: 2 players", T.Chip)) GameModeManager.ToggleAIOpponents();
            y += 44f;
            if (GUI.Button(new Rect(b.x, y, half, 34f), RaceSettings.Ghost ? "Ghost cars: on" : "Ghost cars: off", RaceSettings.Ghost ? T.ChipOn : T.Chip))
                RaceSettings.Ghost = !RaceSettings.Ghost;
            if (GameModeManager.AIOpponents && GUI.Button(new Rect(b.x + half + 10f, y, half, 34f), RaceSettings.ShowRacingLine ? "AI racing line: on (L)" : "AI racing line: off (L)", RaceSettings.ShowRacingLine ? T.ChipOn : T.Chip))
                RaceSettings.ShowRacingLine = !RaceSettings.ShowRacingLine;
            y += 44f;
            if (GUI.Button(new Rect(b.x, y, half, 34f), RacePostFX.Enabled ? "Post-processing: on" : "Post-processing: off", RacePostFX.Enabled ? T.ChipOn : T.Chip))
            {
                RacePostFX.Enabled = !RacePostFX.Enabled;
                GameModeManager.ReloadScene();
            }
            if (GUI.Button(new Rect(b.x + half + 10f, y, half, 34f), EngineAudio.Enabled ? "Engine sound: on" : "Engine sound: off", EngineAudio.Enabled ? T.ChipOn : T.Chip))
                EngineAudio.Enabled = !EngineAudio.Enabled;
            y += 44f;
            if (GameModeManager.AIOpponents)
            {
                // v1.2: compare all D04 variants at the same difficulty and physics. The grid is built with it, so reload.
                string tacticLabel = RaceSettings.TacticalMode switch
                {
                    TacticalVariant.Scripted => "AI tactics: Scripted (rule baseline)",
                    TacticalVariant.NonInteractiveLookahead => "AI tactics: Lookahead (non-interactive)",
                    TacticalVariant.ActionConditionedTemplate => "AI tactics: World Model (template rules)",
                    TacticalVariant.ActionConditionedNeural => "AI tactics: World Model (neural MLP)",
                    TacticalVariant.Lattice => "AI tactics: Lattice (lanes across the track)",
                    _ => "AI tactics: " + RaceSettings.TacticalMode,
                };
                if (GUI.Button(new Rect(b.x, y, b.width, 34f), tacticLabel + "   >", T.Chip))
                {
                    RaceSettings.TacticalMode = (TacticalVariant)(((int)RaceSettings.TacticalMode + 1) % 5);
                    GameModeManager.ReloadScene();
                }
                y += 44f;
                bool competitive = RaceSettings.ChallengeMode == ChallengeMode.CompetitiveSeason;
                if (GUI.Button(new Rect(b.x, y, half, 34f), competitive ? "Mode: Competitive (locked)" : "Mode: Adaptive Training", competitive ? T.Chip : T.ChipOn))
                    RaceSettings.ChallengeMode = competitive ? ChallengeMode.AdaptiveTraining : ChallengeMode.CompetitiveSeason;
                if (GUI.Button(new Rect(b.x + half + 10f, y, half, 34f), RaceSettings.ShowTacticalDebug ? "Tactical debug: on (T)" : "Tactical debug: off (T)", RaceSettings.ShowTacticalDebug ? T.ChipOn : T.Chip))
                    RaceSettings.ShowTacticalDebug = !RaceSettings.ShowTacticalDebug;
                y += 44f;
                // The AI keeps the corner speed limits it learned on this track between races (TrackLearning).
                bool learned = System.IO.File.Exists(TrackLearning.FilePath);
                string label = !learned ? "AI track learning: none saved yet"
                    : _confirmReset ? "Click again to delete the AI track learning"
                    : "Reset AI track learning (AI keeps corner limits between races)";
                if (GUI.Button(new Rect(b.x, y, b.width, 32f), label, T.Chip) && learned)
                {
                    if (!_confirmReset) _confirmReset = true;
                    else
                    {
                        _confirmReset = false;
                        TrackLearning.Reset();
                        GameModeManager.ReloadScene(); // the grid loaded the old caps
                    }
                }
                y += 44f;
            }
            GUI.Label(new Rect(b.x, y, b.width, 60f),
                "These options apply to Quick Race. A race weekend always runs in competitive mode with the challenge you confirm before qualifying.", T.Small);
        }

        // ---------------- Start lights ----------------

        private void DrawLights()
        {
            const float d = 40f, gap = 22f;
            float w = 5 * d + 4 * gap + 48f, h = 2 * d + 46f;
            Rect r = new Rect((Screen.width - w) * 0.5f, 40f, w, h);
            T.Fill(r, new Color(0.02f, 0.02f, 0.025f, 0.95f));
            T.Fill(new Rect(r.x, r.y + h * 0.5f - 3f, w, 6f), new Color(0.12f, 0.12f, 0.14f, 1f));
            Color prev = GUI.color;
            for (int i = 0; i < 5; i++)
            {
                float cx = r.x + 24f + i * (d + gap);
                GUI.color = new Color(0.16f, 0.04f, 0.04f);
                GUI.DrawTexture(new Rect(cx, r.y + 14f, d, d), T.Disc);
                GUI.color = i < _race.LightsOn ? new Color(1f, 0.06f, 0.03f) : new Color(0.16f, 0.04f, 0.04f);
                GUI.DrawTexture(new Rect(cx, r.y + 18f + d, d, d), T.Disc);
            }
            GUI.color = prev;
        }

        // ---------------- Racing ----------------

        private void DrawRace()
        {
            DrawTower();
            DrawPlayerTiming();
            DrawRuleStatus();
            DrawNameTags();
            if (_race.Phase == RacePhase.Racing && _race.RaceTime < 2f)
            {
                Rect r = new Rect((Screen.width - 360f) * 0.5f, 120f, 360f, 64f);
                T.Fill(r, T.Accent);
                GUI.Label(r, "LIGHTS OUT", new GUIStyle(T.H2) { alignment = TextAnchor.MiddleCenter, fontSize = 34 });
            }
        }

        private void DrawTower()
        {
            var standings = _race.Standings;
            float rowH = standings.Count > 12 ? 19f : 24f; const float w = 262f;
            RaceEntry leader = standings[0];
            int lap = Mathf.Clamp(leader.Progress.Laps + 1, 1, RaceSettings.Laps);
            Rect r = new Rect(16f, 16f, w, 36f + rowH * standings.Count + 6f);
            T.Fill(r, T.Bg);
            T.HeaderTab(new Rect(r.x, r.y, w - 6f, 32f), _race.FlagOut ? "CHEQUERED FLAG" : $"LAP {lap} / {RaceSettings.Laps}");
            F1CarController watched = _chase != null ? _chase.ActiveTarget : null;

            Color prev = GUI.color;
            for (int i = 0; i < standings.Count; i++)
            {
                RaceEntry e = standings[i];
                float y = r.y + 38f + i * rowH;
                Rect row = new Rect(r.x + 4f, y, w - 8f, rowH - 1f);
                T.Fill(row, e == _race.Player ? new Color(T.Accent.r, T.Accent.g, T.Accent.b, 0.4f) : i % 2 == 0 ? T.Row : Color.clear);
                T.Fill(new Rect(row.x, row.y, 26f, row.height), T.BgLight);
                T.Label(new Rect(row.x, row.y, 26f, row.height), (i + 1).ToString(), T.BodyCenter, T.PositionColor(i + 1));
                GUI.color = CarLivery.ColorOf(e.Car);
                GUI.DrawTexture(new Rect(row.x + 30f, row.y + 3f, 4f, row.height - 6f), T.White);
                GUI.color = prev;
                GUI.Label(new Rect(row.x + 40f, row.y, 118f, row.height), e.TowerLabel, T.Body);
                string gap = _race.GapText(e) + (e.PenaltyS > 0f ? $" +{e.PenaltyS:F0}s" : "");
                T.Label(new Rect(row.x + 150f, row.y, row.width - 156f, row.height), gap, T.BodyRight, e == leader ? T.Text : T.Muted);
                if (e.Car == watched) T.Outline(row, Color.white);
                // Choosing the camera car; the View button then picks chase / far / cockpit POV.
                if (_chase != null && GUI.Button(row, GUIContent.none, T.Plain)) _chase.Follow(e.Car);
            }
        }

        /// <summary>Player's DRS state, flags and the latest steward note (track limits, jump start).</summary>
        private void DrawRuleStatus()
        {
            RaceEntry p = _race.Player;
            if (p == null || p.Finished) return;
            const float w = 440f;
            float x = (Screen.width - w) * 0.5f, y = 100f;

            bool drsOn = p.Car.IsDrsActive || p.Car.DrsAllowed;
            string drs = p.Car.IsDrsActive ? "DRS OPEN" : p.Car.DrsAllowed ? "DRS AVAILABLE · Shift" : p.DrsEligible ? "DRS: wait for the zone" : "DRS";
            Rect chip = new Rect(x + w * 0.5f - 110f, y, 220f, 24f);
            T.Fill(chip, drsOn ? T.Green : T.BgLight);
            T.Label(chip, drs + (p.Strikes > 0 ? $"   ·   limits {p.Strikes}" : ""), T.BodyCenter, drsOn ? Color.black : T.Muted);
            y += 30f;

            string flag = p.Strikes == RaceRules.BlackWhiteFlagStrike ? "BLACK AND WHITE FLAG" : p.BlueFlag ? "BLUE FLAG" : p.YellowAhead ? "YELLOW FLAG" : null;
            if (flag != null)
            {
                Color c = p.BlueFlag ? T.Blue : p.YellowAhead && flag == "YELLOW FLAG" ? T.Yellow : Color.white;
                Rect f = new Rect(x + 90f, y, w - 180f, 28f);
                T.Fill(f, c);
                T.Label(f, flag, T.BodyCenter, Color.black);
                y += 34f;
            }

            if (Time.time - p.MessageTime < 4f)
            {
                Rect m = new Rect(x, y, w, 30f);
                T.Panel(m);
                GUI.Label(m, p.Message, T.BodyCenter);
            }
        }

        private void DrawPlayerTiming()
        {
            RaceEntry p = _race.Player;
            if (p == null) return;
            int lap = Mathf.Clamp(p.Progress.Laps + 1, 1, RaceSettings.Laps);
            string head = p.Finished ? "FINISHED" : $"LAP {lap} / {RaceSettings.Laps}";
            float current = p.Finished ? float.NaN : _race.RaceTime - p.LapStartTime;
            float last = p.LapTimes.Count > 0 ? p.LapTimes[p.LapTimes.Count - 1] : float.NaN;
            DrawTimingBox($"P{_race.PositionOf(p)}", $"/ {_race.Standings.Count}", head, current, last, p.BestLap, _race.FastestLap == p);
        }

        /// <summary>Top-centre timing box: big position or session label on the left, lap clock on the right.</summary>
        private static void DrawTimingBox(string big, string bigSub, string head, float current, float last, float best, bool bestIsFastest)
        {
            const float w = 460f, h = 80f;
            Rect r = new Rect((Screen.width - w) * 0.5f, 12f, w, h);
            T.Fill(r, T.Bg);
            Rect pos = new Rect(r.x, r.y, 112f, h);
            T.Fill(pos, T.Accent);
            GUI.Label(new Rect(pos.x, pos.y + 6f, pos.width, 46f), big, new GUIStyle(T.H2) { alignment = TextAnchor.MiddleCenter, fontSize = big.Length > 4 ? 22 : 36 });
            T.Label(new Rect(pos.x, pos.y + 50f, pos.width, 22f), bigSub, T.SmallCenter, Color.white);
            GUI.Label(new Rect(r.x + 126f, r.y + 6f, w - 136f, 30f), head, T.H3);
            GUI.Label(new Rect(r.x + 126f, r.y + 34f, 160f, 22f), "LAP", T.Small);
            GUI.Label(new Rect(r.x + 126f, r.y + 50f, 160f, 26f), RaceStandings.FormatTime(current), T.H3);
            GUI.Label(new Rect(r.x + 236f, r.y + 34f, 110f, 22f), "LAST", T.Small);
            GUI.Label(new Rect(r.x + 236f, r.y + 50f, 110f, 26f), RaceStandings.FormatTime(last), T.Body);
            GUI.Label(new Rect(r.x + 346f, r.y + 34f, 110f, 22f), "BEST", T.Small);
            T.Label(new Rect(r.x + 346f, r.y + 50f, 110f, 26f), RaceStandings.FormatTime(best), T.Body, bestIsFastest ? T.Purple : T.Green);
        }

        private void DrawNameTags()
        {
            if (_cam == null) return;
            F1CarController followed = _chase != null ? _chase.ActiveTarget : null;
            foreach (RaceEntry e in _race.Standings)
            {
                if (e.Car == followed) continue;
                Vector3 s = _cam.WorldToScreenPoint(e.Car.transform.position + Vector3.up * 1.6f);
                if (s.z <= 0f || s.z > NameTagRangeM) continue;
                Rect r = new Rect(s.x - 46f, Screen.height - s.y - 10f, 92f, 18f);
                T.Fill(r, T.Bg);
                T.Fill(new Rect(r.x, r.y, 3f, r.height), CarLivery.ColorOf(e.Car));
                GUI.Label(r, $"P{_race.PositionOf(e)} {e.ShortCode}", T.Tag);
            }
        }

        private void DrawViewButton()
        {
            if (_chase == null) return;
            Rect r = new Rect(Screen.width - 286f, Screen.height - 196f, 270f, 34f);
            if (GUI.Button(r, "VIEW: " + F1ChaseCamera.ViewNames[_chase.ViewIndex].ToUpper(), T.Chip)) _chase.CycleView();
        }

        // ---------------- Pause ----------------

        private void DrawPause()
        {
            if (!_paused) return;
            T.Veil(0.6f);
            Rect r = new Rect((Screen.width - 420f) * 0.5f, (Screen.height - 300f) * 0.5f, 420f, 300f);
            T.Panel(r);
            GUI.Label(new Rect(r.x + 30f, r.y + 20f, r.width, 40f), "PAUSED", T.H2);
            float y = r.y + 80f, w = r.width - 60f;
            if (GUI.Button(new Rect(r.x + 30f, y, w, 50f), "RESUME", T.Primary)) SetPaused(false);
            y += 62f;
            switch (_race.Session)
            {
                case SessionMode.QuickRace:
                    if (GUI.Button(new Rect(r.x + 30f, y, w, 42f), "RESTART RACE", T.Button)) { SetPaused(false); RaceSettings.SkipMenu = true; GameModeManager.ReloadScene(); }
                    y += 52f;
                    if (GUI.Button(new Rect(r.x + 30f, y, w, 42f), "QUIT TO MENU", T.Button)) { SetPaused(false); GameModeManager.ReloadScene(); }
                    break;
                case SessionMode.Practice:
                    if (GUI.Button(new Rect(r.x + 30f, y, w, 42f), "END SESSION", T.Button)) { SetPaused(false); if (_race.EndPractice(false)) Go(); }
                    break;
                default:
                    GUI.Label(new Rect(r.x + 30f, y, w, 36f), "Leaving restarts this session from the weekend hub. The challenge stays locked.", T.Small);
                    y += 40f;
                    if (GUI.Button(new Rect(r.x + 30f, y, w, 42f), "QUIT TO WEEKEND HUB", T.Button)) { SetPaused(false); WeekendFlow.Mode = SessionMode.WeekendHub; Go(); }
                    break;
            }
        }

        // ---------------- Results ----------------

        private void DrawResults()
        {
            T.Veil(0.45f);
            var standings = _race.Standings;
            float rowH = standings.Count > 12 ? 21f : 28f; const float w = 780f;
            float h = 110f + rowH * standings.Count + 70f;
            Rect r = new Rect((Screen.width - w) * 0.5f, Mathf.Max(10f, (Screen.height - h) * 0.5f), w, h);
            T.Fill(r, T.Bg);
            T.HeaderTab(new Rect(r.x, r.y, 300f, 40f), "CLASSIFICATION");

            float y = r.y + 54f;
            void Head(float x, float cw, string s) => GUI.Label(new Rect(r.x + x, y, cw, rowH), s, T.Small);
            Head(20f, 46f, "POS"); Head(76f, 40f, "NO."); Head(124f, 190f, "DRIVER"); Head(316f, 140f, "TEAM");
            Head(460f, 130f, "TIME / GAP"); Head(596f, 120f, "BEST LAP"); Head(726f, 44f, "PTS");
            y += rowH;

            Color prev = GUI.color;
            for (int i = 0; i < standings.Count; i++)
            {
                RaceEntry e = standings[i];
                Rect row = new Rect(r.x + 12f, y, w - 24f, rowH - 1f);
                T.Fill(row, e == _race.Player ? new Color(T.Accent.r, T.Accent.g, T.Accent.b, 0.4f) : i % 2 == 0 ? T.Row : Color.clear);
                T.Fill(new Rect(row.x, row.y, 44f, row.height), T.BgLight);
                T.Label(new Rect(row.x, row.y, 44f, row.height), $"{i + 1}", T.BodyCenter, T.PositionColor(i + 1));
                GUI.color = CarLivery.ColorOf(e.Car);
                GUI.DrawTexture(new Rect(r.x + 62f, y + 4f, 4f, rowH - 9f), T.White);
                GUI.color = prev;
                GUI.Label(new Rect(r.x + 76f, y, 40f, rowH), e.DriverNumber > 0 ? $"{e.DriverNumber}" : "-", T.Small);
                GUI.Label(new Rect(r.x + 124f, y, 190f, rowH), e.Name + (e.Finished ? "" : " (running)"), T.Body);
                GUI.Label(new Rect(r.x + 316f, y, 140f, rowH), e.TeamName, T.Small);
                GUI.Label(new Rect(r.x + 460f, y, 130f, rowH), _race.ResultText(e) + (e.PenaltyS > 0f ? $" (+{e.PenaltyS:F0}s)" : ""), T.Body);
                Color best = e == _race.FastestLap ? T.Purple : float.IsNaN(e.BestLap) ? T.Muted : T.Text; // purple fastest, grey deleted only
                T.Label(new Rect(r.x + 596f, y, 120f, rowH), RaceManager.BestLapText(e), T.Body, best);
                GUI.Label(new Rect(r.x + 726f, y, 44f, rowH), e.Finished ? RaceRules.PointsFor(i + 1).ToString() : "-", T.Body);
                y += rowH;
            }

            y += 16f;
            float bw = (w - 60f) * 0.5f;
            if (_race.Session == SessionMode.WeekendRace)
            {
                if (GUI.Button(new Rect(r.x + 20f, y, w - 40f, 46f), "CONTINUE TO WEEKEND SUMMARY", T.Primary)) Go();
                return;
            }
            if (GUI.Button(new Rect(r.x + 20f, y, bw, 46f), "RESTART", T.Primary))
            {
                RaceSettings.SkipMenu = true;
                GameModeManager.ReloadScene();
            }
            if (GUI.Button(new Rect(r.x + 40f + bw, y, bw, 46f), "MENU", T.Button)) GameModeManager.ReloadScene();
        }

        // ---------------- Race weekend ----------------

        /// <summary>Reloads into the session WeekendFlow chose, unless the boundary save failed (then the retry panel shows).</summary>
        private void Go()
        {
            if (WeekendFlow.SaveError != null) return;
            _busy = true; // the scene reloads at the end of this frame: ignore any further click until then
            GameModeManager.ReloadScene();
        }

        private void DrawSaveError()
        {
            T.Veil(0.6f);
            Rect r = Centered(540f, 190f);
            T.Panel(r);
            GUI.Label(new Rect(r.x + 24f, r.y + 16f, r.width, 34f), "SAVE FAILED", T.H2);
            GUI.Label(new Rect(r.x + 24f, r.y + 58f, r.width - 48f, 44f), WeekendFlow.SaveError, T.Small);
            if (GUI.Button(new Rect(r.x + 24f, r.y + 116f, r.width - 48f, 50f), "RETRY SAVE", T.Primary) && WeekendFlow.RetrySave())
                GameModeManager.ReloadScene();
        }

        private static Rect Centered(float w, float h) => new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);

        private static string DifficultyLabel(float d)
        {
            int best = 0;
            for (int i = 1; i < RaceSettings.DifficultyValues.Length; i++)
                if (Mathf.Abs(RaceSettings.DifficultyValues[i] - d) < Mathf.Abs(RaceSettings.DifficultyValues[best] - d)) best = i;
            return $"{RaceSettings.DifficultyNames[best]} ({d:F2})";
        }

        private static string StatusText(SessionStatus s) => s switch
        {
            SessionStatus.NotStarted => "PENDING",
            SessionStatus.InProgress => "RUNNING",
            SessionStatus.Completed => "COMPLETED",
            SessionStatus.EndedEarly => "ENDED EARLY",
            SessionStatus.Skipped => "SKIPPED",
            _ => s.ToString(),
        };

        private static Color StatusColor(SessionStatus s) => s switch
        {
            SessionStatus.Completed => T.Green,
            SessionStatus.EndedEarly => T.Yellow,
            SessionStatus.InProgress => T.Accent,
            SessionStatus.Skipped => T.Muted,
            _ => T.BgLight,
        };

        private static string SourceText(EvidenceSourceKind k) => k switch
        {
            EvidenceSourceKind.CurrentTrackCleanPractice => "This weekend's clean practice laps",
            EvidenceSourceKind.PartialPracticeSectors => "Partial practice (shrunk toward prior)",
            EvidenceSourceKind.SameTrackHistory => "Your history on this circuit",
            EvidenceSourceKind.GlobalPriorTransfer => "Global profile (other circuits)",
            _ => "No evidence yet: cold-start default",
        };

        /// <summary>Weekend hub: session timeline plus the screen for the current stage (G07, G11, A03).</summary>
        private void DrawWeekendHub()
        {
            WeekendSessionController wk = WeekendFlow.Wk;
            if (wk == null) return; // left the weekend; the menu scene is loading
            T.Veil(0.5f);
            float w = Mathf.Min(980f, Screen.width - 120f), x = (Screen.width - w) * 0.5f, top = 36f;
            GUI.Label(new Rect(x, top, w, 60f), "RACE WEEKEND", T.H1);
            GUI.Label(new Rect(x + 2f, top + 60f, w, 22f), $"{TrackLayouts.ById(WeekendFlow.TrackId)?.Name ?? WeekendFlow.TrackId}  ·  weekend {wk.WeekendId}  ·  competitive season", T.Small);
            if (GUI.Button(new Rect(x + w - 220f, top + 10f, 220f, 34f), "SAVE & QUIT TO MENU", T.Button))
            {
                WeekendFlow.Leave();
                GameModeManager.ReloadScene();
            }

            // Timeline
            SessionType[] order = { SessionType.FP1, SessionType.FP2, SessionType.FP3, SessionType.Qualifying, SessionType.Race };
            float cw = (w - 4 * 10f) / 5f, y = top + 92f;
            for (int i = 0; i < order.Length; i++)
            {
                SessionRecord rec = wk.GetRecord(order[i]);
                Rect c = new Rect(x + i * (cw + 10f), y, cw, 70f);
                T.Fill(c, T.Bg);
                T.Fill(new Rect(c.x, c.y, c.width, 4f), StatusColor(rec.Status));
                GUI.Label(new Rect(c.x + 12f, c.y + 10f, c.width, 26f), order[i] == SessionType.Qualifying ? "QUALIFYING" : order[i] == SessionType.Race ? "RACE" : order[i].ToString(), T.H3);
                T.Label(new Rect(c.x + 12f, c.y + 34f, c.width, 18f), StatusText(rec.Status), T.Small, rec.Status == SessionStatus.NotStarted ? T.Muted : StatusColor(rec.Status));
                if (rec.CompletedLapCount > 0)
                    GUI.Label(new Rect(c.x + 12f, c.y + 50f, c.width, 18f), $"{rec.ValidLapCount}/{rec.CompletedLapCount} clean laps", T.Small);
            }
            y += 86f;
            Rect panel = new Rect(x, y, w, Mathf.Min(Screen.height - y - 30f, 600f));
            T.Panel(panel);
            Rect body = new Rect(panel.x + 28f, panel.y + 22f, panel.width - 56f, panel.height - 44f);

            switch (wk.Stage)
            {
                case WeekendStage.FP1Menu: case WeekendStage.FP2Menu: case WeekendStage.FP3Menu: DrawPracticeChoice(body, wk); break;
                case WeekendStage.PreQualifyingReview: DrawPreQualifyingReview(body, wk); break;
                case WeekendStage.QualifyingActive:
                    GUI.Label(new Rect(body.x, body.y, body.width, 34f), "QUALIFYING", T.H2);
                    GUI.Label(new Rect(body.x, body.y + 44f, body.width, 24f), $"Challenge locked: {DifficultyLabel(wk.Policy.AcceptedDifficulty)}", T.Body);
                    GUI.Label(new Rect(body.x, body.y + 70f, body.width, 40f), "Cars leave the grid 4 s apart. You get an out-lap and one flying lap; that lap sets your grid slot.", T.Small);
                    if (GUI.Button(new Rect(body.x, body.y + 124f, 360f, 56f), "START QUALIFYING", T.Primary)) { WeekendFlow.Mode = SessionMode.Qualifying; Go(); }
                    break;
                case WeekendStage.QualifyingReview: DrawQualifyingReview(body, wk); break;
                case WeekendStage.RaceActive:
                    GUI.Label(new Rect(body.x, body.y, body.width, 34f), "RACE", T.H2);
                    GUI.Label(new Rect(body.x, body.y + 44f, body.width, 40f), "The race was interrupted. It restarts from the qualifying grid with the same locked challenge.", T.Small);
                    if (GUI.Button(new Rect(body.x, body.y + 100f, 360f, 56f), "RESTART RACE", T.Primary)) { WeekendFlow.Mode = SessionMode.WeekendRace; Go(); }
                    break;
                case WeekendStage.WeekendComplete: DrawWeekendSummary(body); break;
            }
        }

        private void DrawPracticeChoice(Rect b, WeekendSessionController wk)
        {
            string fp = wk.Stage == WeekendStage.FP1Menu ? "FP1" : wk.Stage == WeekendStage.FP2Menu ? "FP2" : "FP3";
            GUI.Label(new Rect(b.x, b.y, b.width, 34f), $"FREE PRACTICE {fp[2]}", T.H2);
            GUI.Label(new Rect(b.x, b.y + 44f, b.width, 50f),
                $"Optional. Drive alone for up to {WeekendFlow.PracticeLengthS / 60f:F0} minutes and end it whenever you like. Clean laps help the game " +
                "recommend your challenge. Skipping is never held against you.", T.Small);
            float y = b.y + 110f, bw = 320f;
            if (GUI.Button(new Rect(b.x, y, bw, 58f), $"RUN {fp}", T.Primary) && WeekendFlow.RunPractice()) Go();
            if (GUI.Button(new Rect(b.x + bw + 14f, y + 6f, 200f, 46f), $"SKIP {fp}", T.Button) && WeekendFlow.SkipPractice()) Go();
            if (GUI.Button(new Rect(b.x + bw + 228f, y + 6f, 260f, 46f), "SKIP ALL PRACTICE", T.Button) && WeekendFlow.SkipRemainingPractice()) Go();
            y += 84f;
            int clean = 0, all = 0;
            foreach (LapSummary l in wk.QualityGate.Laps) { all++; if (l.Quality == ObservationQuality.Clean) clean++; }
            GUI.Label(new Rect(b.x, y, b.width, 24f), $"Practice evidence so far: {clean} clean of {all} completed laps", T.Body);
            GUI.Label(new Rect(b.x, y + 26f, b.width, 40f), "The first lap from a standing start, laps with track-limit strikes and laps in traffic are kept, but labelled and not used as clean pace.", T.Small);
        }

        private void DrawPreQualifyingReview(Rect b, WeekendSessionController wk)
        {
            CalibrationEvidence ev = wk.LastEvidence;
            var rec = wk.LastRecommendation;
            if (float.IsNaN(_chosenDifficulty)) _chosenDifficulty = rec.ProposedDifficulty;
            GUI.Label(new Rect(b.x, b.y, b.width, 34f), "PRE-QUALIFYING REVIEW", T.H2);
            float y = b.y + 46f;

            // Evidence card | recommendation card
            float half = (b.width - 20f) * 0.5f;
            Rect e = new Rect(b.x, y, half, 150f), rc = new Rect(b.x + half + 20f, y, half, 150f);
            T.Fill(e, T.BgLight); T.Fill(rc, T.BgLight);
            GUI.Label(new Rect(e.x + 14f, e.y + 8f, e.width, 20f), "EVIDENCE", T.Small);
            GUI.Label(new Rect(e.x + 14f, e.y + 28f, e.width - 28f, 24f), SourceText(ev.Source), T.H3);
            GUI.Label(new Rect(e.x + 14f, e.y + 54f, e.width - 28f, 20f), $"effective laps {ev.EffectiveSampleCount:F1}", T.Body);
            GUI.Label(new Rect(e.x + 14f, e.y + 78f, e.width - 28f, 66f), ev.Explanation, T.Small);
            GUI.Label(new Rect(rc.x + 14f, rc.y + 8f, rc.width, 20f), "RECOMMENDED CHALLENGE", T.Small);
            GUI.Label(new Rect(rc.x + 14f, rc.y + 28f, rc.width - 28f, 34f), DifficultyLabel(rec.ProposedDifficulty), T.H2);
            GUI.Label(new Rect(rc.x + 14f, rc.y + 66f, rc.width - 28f, 20f), $"uncertainty ± {rec.Uncertainty:F2}  ·  {rec.Source}", T.Body);
            if (ev.ColdStart)
                T.Label(new Rect(rc.x + 14f, rc.y + 92f, rc.width - 28f, 50f), "High uncertainty: this is a default, not a measurement of your skill.", T.Small, T.Yellow);
            y += 166f;

            GUI.Label(new Rect(b.x, y, b.width, 24f), $"Your challenge: {DifficultyLabel(_chosenDifficulty)}", T.H3); y += 30f;
            float bw = (b.width - 4 * 8f) / 5f;
            bool isRec = Mathf.Approximately(_chosenDifficulty, rec.ProposedDifficulty);
            if (GUI.Button(new Rect(b.x, y, bw, 38f), "RECOMMENDED", isRec ? T.ChipOn : T.Chip)) _chosenDifficulty = rec.ProposedDifficulty;
            for (int i = 0; i < RaceSettings.DifficultyValues.Length; i++)
            {
                bool on = !isRec && Mathf.Approximately(_chosenDifficulty, RaceSettings.DifficultyValues[i]);
                if (GUI.Button(new Rect(b.x + (i + 1) * (bw + 8f), y, bw, 38f), RaceSettings.DifficultyNames[i].ToUpper(), on ? T.ChipOn : T.Chip))
                    _chosenDifficulty = RaceSettings.DifficultyValues[i];
            }
            y += 52f;
            GUI.Label(new Rect(b.x, y, b.width, 22f), "Confirming locks this challenge for qualifying and the race. Qualifying cannot change it.", T.Small);
            y += 30f;
            if (GUI.Button(new Rect(b.x, y, 420f, 58f), "CONFIRM & START QUALIFYING", T.Primary) && WeekendFlow.ConfirmDifficulty(_chosenDifficulty)) Go();
        }

        private void DrawQualifyingReview(Rect b, WeekendSessionController wk)
        {
            QualifyingReviewResult q = wk.LastQualifyingReview;
            GUI.Label(new Rect(b.x, b.y, b.width, 34f), "QUALIFYING REVIEW", T.H2);
            float y = b.y + 42f;
            string residual = q.ObservationAccepted ? $"{q.PredictionResidualS:+0.00;-0.00} s vs prediction" : "no clean qualifying evidence";
            GUI.Label(new Rect(b.x, y, b.width, 22f),
                $"Race challenge (locked): {DifficultyLabel(wk.Policy.AcceptedDifficulty)}   ·   lock preserved: {(q.LockPreserved ? "yes" : "NO")}   ·   {residual}", T.Body);
            y += 24f;
            if (!string.IsNullOrEmpty(q.DiagnosticNote)) { GUI.Label(new Rect(b.x, y, b.width, 20f), q.DiagnosticNote, T.Small); y += 22f; }

            // Grid in two columns
            float rowH = 19f, colW = (b.width - 16f) * 0.5f;
            int perCol = Mathf.Max(1, Mathf.CeilToInt(WeekendFlow.Grid.Count / 2f));
            y += 6f;
            for (int i = 0; i < WeekendFlow.Grid.Count; i++)
            {
                QualifyingEntry g = WeekendFlow.Grid[i];
                float gx = b.x + (i / perCol) * (colW + 16f), gy = y + (i % perCol) * rowH;
                Rect row = new Rect(gx, gy, colW, rowH - 1f);
                T.Fill(row, g.IsPlayer ? new Color(T.Accent.r, T.Accent.g, T.Accent.b, 0.4f) : i % 2 == 0 ? T.Row : Color.clear);
                T.Label(new Rect(gx + 4f, gy, 36f, rowH), $"P{i + 1}", T.Body, T.PositionColor(i + 1));
                GUI.Label(new Rect(gx + 44f, gy, colW - 150f, rowH), g.Name, T.Body);
                string t = g.HasTime ? RaceStandings.FormatTime(g.LapS) + (g.Valid ? "" : "  del") : "no time";
                T.Label(new Rect(gx + colW - 110f, gy, 106f, rowH), t, T.BodyRight, g.HasTime && g.Valid ? T.Text : T.Muted);
            }
            y += perCol * rowH + 14f;

            int lapIdx = Mathf.Max(0, System.Array.IndexOf(RaceSettings.LapChoices, RaceSettings.Laps));
            int newLap = GUI.Toolbar(new Rect(b.x, y + 10f, 300f, 38f), lapIdx, new[] { "3 LAPS", "5 LAPS", "8 LAPS" }, T.Chip);
            if (newLap != lapIdx) RaceSettings.Laps = RaceSettings.LapChoices[newLap];
            if (GUI.Button(new Rect(b.x + 320f, y + 2f, 320f, 54f), "START RACE", T.Primary) && WeekendFlow.StartRace(RaceSettings.Laps)) Go();
        }

        private void DrawWeekendSummary(Rect b)
        {
            GUI.Label(new Rect(b.x, b.y, b.width, 34f), "WEEKEND COMPLETE", T.H2);
            float y = b.y + 48f;
            for (int i = 0; i < WeekendFlow.RaceResult.Count && i < 10; i++)
            {
                string n = WeekendFlow.RaceResult[i];
                int slot = WeekendFlow.GridSlotOf(n);
                bool me = slot >= 0 && WeekendFlow.Grid[slot].IsPlayer;
                Rect row = new Rect(b.x, y, Mathf.Min(560f, b.width), 26f);
                T.Fill(row, me ? new Color(T.Accent.r, T.Accent.g, T.Accent.b, 0.4f) : i % 2 == 0 ? T.Row : Color.clear);
                T.Label(new Rect(row.x + 8f, y, 44f, 26f), $"P{i + 1}", T.H3, T.PositionColor(i + 1));
                GUI.Label(new Rect(row.x + 60f, y, 300f, 26f), n, T.Body);
                GUI.Label(new Rect(row.xMax - 90f, y, 80f, 26f), $"{RaceRules.PointsFor(i + 1)} pts", T.BodyRight);
                y += 28f;
            }
            for (int i = 10; i < WeekendFlow.RaceResult.Count; i++)
            {
                int slot = WeekendFlow.GridSlotOf(WeekendFlow.RaceResult[i]);
                if (slot >= 0 && WeekendFlow.Grid[slot].IsPlayer) { GUI.Label(new Rect(b.x + 8f, y, 400f, 26f), $"You finished P{i + 1}", T.H3); y += 28f; }
            }
            y += 18f;
            if (GUI.Button(new Rect(b.x, y, 300f, 54f), "NEW WEEKEND", T.Primary) && WeekendFlow.NewWeekend()) Go();
            if (GUI.Button(new Rect(b.x + 314f, y + 4f, 240f, 46f), "MAIN MENU", T.Button)) { WeekendFlow.Leave(); GameModeManager.ReloadScene(); }
        }

        /// <summary>Practice HUD: session clock, lap list, end/skip.</summary>
        private void DrawPractice()
        {
            RaceEntry p = _race.Player;
            if (p == null) return;
            WeekendSessionController wk = WeekendFlow.Wk;
            string fp = wk.Stage == WeekendStage.FP1Active ? "FP1" : wk.Stage == WeekendStage.FP2Active ? "FP2" : "FP3";
            float left = _race.PracticeTimeLeft;
            float current = _race.Phase == RacePhase.Racing ? _race.RaceTime - p.LapStartTime : float.NaN;
            float last = p.LapTimes.Count > 0 ? p.LapTimes[p.LapTimes.Count - 1] : float.NaN;
            DrawTimingBox(fp, float.IsNaN(left) ? "" : $"{(int)(left / 60f)}:{left % 60f:00} left", $"FREE PRACTICE · LAP {p.LapTimes.Count + 1}", current, last, p.BestLap, false);
            DrawRuleStatus();

            int shown = Mathf.Min(p.LapTimes.Count, 14);
            Rect l = new Rect(16f, 16f, 262f, 40f + 22f * Mathf.Max(1, shown));
            T.Fill(l, T.Bg);
            T.HeaderTab(new Rect(l.x, l.y, l.width - 6f, 32f), "LAP TIMES");
            if (p.LapTimes.Count == 0) GUI.Label(new Rect(l.x + 12f, l.y + 38f, l.width, 20f), "no completed laps yet", T.Small);
            for (int i = p.LapTimes.Count - shown, row = 0; i < p.LapTimes.Count; i++, row++)
            {
                string tag = i == 0 ? "standing" : !p.LapValid[i] ? "deleted" : "";
                float yy = l.y + 38f + row * 22f;
                GUI.Label(new Rect(l.x + 12f, yy, 30f, 22f), (i + 1).ToString(), T.Small);
                bool best = p.LapValid[i] && Mathf.Approximately(p.LapTimes[i], p.BestLap);
                T.Label(new Rect(l.x + 44f, yy, 110f, 22f), RaceStandings.FormatTime(p.LapTimes[i]), T.Body, best ? T.Green : tag.Length > 0 ? T.Muted : T.Text);
                GUI.Label(new Rect(l.x + 160f, yy, 96f, 22f), tag, T.Small);
            }

            if (_race.Phase != RacePhase.Racing) return;
            Rect bar = new Rect(Screen.width - 286f, 16f, 270f, 94f);
            T.Panel(bar);
            if (GUI.Button(new Rect(bar.x + 10f, bar.y + 12f, 250f, 36f), "END SESSION", T.Primary) && _race.EndPractice(false)) Go();
            if (GUI.Button(new Rect(bar.x + 10f, bar.y + 54f, 250f, 30f), "SKIP REMAINING PRACTICE", T.Chip) && _race.SkipRemainingPractice()) Go();
        }

        /// <summary>Qualifying HUD: live classification by flying-lap time, the player's run state, then the result.</summary>
        private void DrawQualifying()
        {
            RaceEntry p = _race.Player;
            var cls = new List<RaceEntry>(_race.ReleaseOrder);
            float Lap2(RaceEntry e) => e.LapTimes.Count >= WeekendFlow.QualifyingLaps && e.LapValid[WeekendFlow.QualifyingLaps - 1] ? e.LapTimes[WeekendFlow.QualifyingLaps - 1] : float.PositiveInfinity;
            cls.Sort((a, c) => Lap2(a).CompareTo(Lap2(c)));

            float rowH = cls.Count > 12 ? 19f : 24f; const float w = 282f;
            Rect t = new Rect(16f, 16f, w, 40f + rowH * cls.Count);
            T.Fill(t, T.Bg);
            T.HeaderTab(new Rect(t.x, t.y, w - 6f, 32f), "QUALIFYING");
            for (int i = 0; i < cls.Count; i++)
            {
                RaceEntry e = cls[i];
                Rect row = new Rect(t.x + 4f, t.y + 38f + i * rowH, w - 8f, rowH - 1f);
                T.Fill(row, e == p ? new Color(T.Accent.r, T.Accent.g, T.Accent.b, 0.4f) : i % 2 == 0 ? T.Row : Color.clear);
                float lt = Lap2(e);
                bool timed = !float.IsInfinity(lt);
                string state = timed ? RaceStandings.FormatTime(lt)
                    : e.LapTimes.Count >= WeekendFlow.QualifyingLaps ? "deleted"
                    : _race.RaceTime < e.ReactionS ? "in garage" : e.Progress.Laps == 0 ? "out lap" : "flying lap";
                T.Fill(new Rect(row.x, row.y, 26f, row.height), T.BgLight);
                T.Label(new Rect(row.x, row.y, 26f, row.height), timed ? (i + 1).ToString() : "-", T.BodyCenter, timed ? T.PositionColor(i + 1) : T.Muted);
                GUI.Label(new Rect(row.x + 34f, row.y, 120f, row.height), e.TowerLabel, T.Body);
                T.Label(new Rect(row.x + 150f, row.y, row.width - 156f, row.height), state, T.BodyRight, timed ? (i == 0 ? T.Purple : T.Text) : T.Muted);
            }

            if (p != null)
            {
                string head = _race.RaceTime < p.ReactionS ? $"LEAVE THE GRID IN {Mathf.CeilToInt(p.ReactionS - _race.RaceTime)} s"
                    : p.Finished ? "RUN COMPLETE" : p.Progress.Laps == 0 ? "OUT LAP" : "FLYING LAP";
                float current = p.Finished || _race.RaceTime < p.ReactionS ? float.NaN : _race.RaceTime - p.LapStartTime;
                float last = p.LapTimes.Count > 0 ? p.LapTimes[p.LapTimes.Count - 1] : float.NaN;
                bool timed = !float.IsInfinity(Lap2(p));
                int pos = cls.IndexOf(p) + 1;
                DrawTimingBox("Q", timed ? $"P{pos}" : "no time yet", head, current, last, p.BestLap, timed && pos == 1);
                DrawRuleStatus();
            }

            if (_race.Phase == RacePhase.Finished)
            {
                Rect c = new Rect((Screen.width - 440f) * 0.5f, Screen.height - 150f, 440f, 60f);
                if (GUI.Button(c, "CONTINUE TO QUALIFYING REVIEW", T.Primary)) Go();
            }
        }
    }
}
