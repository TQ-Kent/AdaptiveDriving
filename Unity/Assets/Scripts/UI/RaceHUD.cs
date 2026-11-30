using F1Racing.AI.Adaptation;
using F1Racing.AI.Driving;
using F1Racing.CameraSystem;
using F1Racing.Policy;
using F1Racing.Race;
using F1Racing.Vehicle;
using UnityEngine;

namespace F1Racing.UI
{
    /// <summary>
    /// Race screens (OnGUI): start menu, start lights, position tower, lap timer, name tags, view button, results.
    /// Displays RaceManager state and sends it commands; owns no race state itself.
    /// </summary>
    public class RaceHUD : MonoBehaviour
    {
        private const float NameTagRangeM = 120f;

        private RaceManager _race;
        private bool _confirmReset; // race 14: the learning was deleted by a misclick, so reset needs a second click
        private bool _confirmDeleteSave;
        private float _chosenDifficulty = float.NaN; // pre-qualifying review: the player's pick (NaN = take the recommendation)
        private bool _busy;
        private F1ChaseCamera _chase;
        private Camera _cam;
        private Texture2D _panel, _rowHighlight, _disc, _white;
        private GUIStyle _title, _text, _small, _big, _button, _bigButton, _tag, _center;

        public static RaceHUD Create(RaceManager race)
        {
            var hud = race.gameObject.AddComponent<RaceHUD>();
            hud._race = race;
            foreach (F1ChaseCamera c in FindObjectsByType<F1ChaseCamera>())
                if (!c.isSecondaryCamera) hud._chase = c;
            hud._cam = hud._chase != null ? hud._chase.GetComponent<Camera>() : Camera.main;
            return hud;
        }

        private void InitStyles()
        {
            if (_title != null) return;
            _panel = Solid(new Color(0.04f, 0.05f, 0.08f, 0.82f));
            _rowHighlight = Solid(new Color(0.9f, 0.15f, 0.1f, 0.45f));
            _white = Solid(Color.white);
            _disc = Disc(64);

            _title = new GUIStyle(GUI.skin.label) { fontSize = 34, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
            _text = new GUIStyle(GUI.skin.label) { fontSize = 15, normal = { textColor = Color.white } };
            _small = new GUIStyle(_text) { fontSize = 12, normal = { textColor = new Color(0.8f, 0.82f, 0.88f) } };
            _center = new GUIStyle(_text) { alignment = TextAnchor.MiddleCenter };
            _big = new GUIStyle(_text) { fontSize = 26, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _button = new GUIStyle(GUI.skin.button) { fontSize = 15, fontStyle = FontStyle.Bold };
            _bigButton = new GUIStyle(_button) { fontSize = 22 };
            _tag = new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        }

        private void OnGUI()
        {
            if (_race == null) return;
            InitStyles();
            GUI.enabled = !_busy;
            if (WeekendFlow.SaveError != null) { DrawSaveError(); return; }
            switch (_race.Session)
            {
                case SessionMode.WeekendHub: DrawWeekendHub(); return;
                case SessionMode.Practice: DrawPractice(); DrawViewButton(); return;
                case SessionMode.Qualifying: DrawQualifying(); DrawViewButton(); return;
            }
            switch (_race.Phase)
            {
                case RacePhase.Menu: DrawMenu(); break;
                case RacePhase.Countdown: DrawLights(); break;
                case RacePhase.Racing: DrawRace(); break;
                case RacePhase.Finished: DrawRace(); DrawResults(); break;
            }
            if (_race.Phase != RacePhase.Menu) DrawViewButton();
        }

        // ---------------- Menu ----------------

        private void DrawMenu()
        {
            float w = 480f, h = GameModeManager.AIOpponents ? 820f : 506f;
            Rect r = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
            GUI.DrawTexture(r, _panel);
            float y = r.y + 18f, x = r.x + 30f, cw = w - 60f;

            GUI.Label(new Rect(r.x, y, w, 44f), "ADAPTIVE F1", _title); y += 46f;
            int lapIdx = System.Array.IndexOf(RaceSettings.LapChoices, RaceSettings.Laps);
            if (lapIdx < 0) lapIdx = 1;
            int newLapIdx = GUI.Toolbar(new Rect(x + cw * 0.2f, y, cw * 0.6f, 26f), lapIdx, new[] { "3 Laps", "5 Laps", "8 Laps" }, _button);
            if (newLapIdx != lapIdx) RaceSettings.Laps = RaceSettings.LapChoices[newLapIdx];
            y += 38f;
            if (GameModeManager.TrackMeshStale)
                GUI.Label(new Rect(r.x, r.y - 30f, w, 26f), "Track meshes are out of date: Tools > Track > Rebuild Monza Track", _center);

            GUI.Label(new Rect(x, y, cw, 22f), "Difficulty (your choice, locked for the whole race)", _text); y += 26f;
            int d = GUI.Toolbar(new Rect(x, y, cw, 34f), RaceSettings.DifficultyIndex, RaceSettings.DifficultyNames, _button);
            if (d != RaceSettings.DifficultyIndex) { RaceSettings.DifficultyIndex = d; GameModeManager.ReloadScene(); } // the grid is built with it
            y += 46f;

            if (GameModeManager.AIOpponents)
            {
                GUI.Label(new Rect(x, y, cw, 22f), $"AI opponents: {RaceSettings.Opponents}", _text); y += 26f;
                int o = RaceSettings.Opponents;
                float bw = (cw - 30f) / 4f;
                if (GUI.Button(new Rect(x, y, bw, 34f), "-5", _button)) o -= 5;
                if (GUI.Button(new Rect(x + bw + 10f, y, bw, 34f), "-1", _button)) o -= 1;
                if (GUI.Button(new Rect(x + 2f * (bw + 10f), y, bw, 34f), "+1", _button)) o += 1;
                if (GUI.Button(new Rect(x + 3f * (bw + 10f), y, bw, 34f), "+5", _button)) o += 5;
                o = Mathf.Clamp(o, 1, RaceSettings.MaxOpponents);
                if (o != RaceSettings.Opponents) { RaceSettings.Opponents = o; GameModeManager.ReloadScene(); } // the grid is built with it
                y += 46f;
                if (GUI.Button(new Rect(x, y, cw, 32f), RaceSettings.HumanPlayer ? "Human driver: on (you race)" : "Human driver: off (watch an AI-only race)", _button))
                {
                    RaceSettings.HumanPlayer = !RaceSettings.HumanPlayer;
                    GameModeManager.ReloadScene();
                }
                y += 46f;
            }

            float half = (cw - 10f) * 0.5f;
            if (GUI.Button(new Rect(x, y, half, 32f), GameModeManager.FunMode ? "Fun mode: on" : "Fun mode: off", _button)) GameModeManager.SwitchMode();
            if (GUI.Button(new Rect(x + half + 10f, y, half, 32f), GameModeManager.AIOpponents ? "Opponents: AI" : "Opponents: 2P", _button)) GameModeManager.ToggleAIOpponents();
            y += 46f;
            if (GUI.Button(new Rect(x, y, half, 32f), RaceSettings.Ghost ? "Ghost cars: on" : "Ghost cars: off", _button))
                RaceSettings.Ghost = !RaceSettings.Ghost;
            if (GameModeManager.AIOpponents && GUI.Button(new Rect(x + half + 10f, y, half, 32f), RaceSettings.ShowRacingLine ? "AI racing line: on (L)" : "AI racing line: off (L)", _button))
                RaceSettings.ShowRacingLine = !RaceSettings.ShowRacingLine;
            y += 46f;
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
                if (GUI.Button(new Rect(x, y, cw, 32f), tacticLabel, _button))
                {
                    RaceSettings.TacticalMode = (TacticalVariant)(((int)RaceSettings.TacticalMode + 1) % 5);
                    GameModeManager.ReloadScene();
                }
                y += 42f;
                if (GUI.Button(new Rect(x, y, half, 30f),
                        RaceSettings.ChallengeMode == ChallengeMode.CompetitiveSeason ? "Mode: Competitive (locked)" : "Mode: Adaptive Training", _button))
                {
                    RaceSettings.ChallengeMode = RaceSettings.ChallengeMode == ChallengeMode.CompetitiveSeason
                        ? ChallengeMode.AdaptiveTraining : ChallengeMode.CompetitiveSeason;
                }
                if (GUI.Button(new Rect(x + half + 10f, y, half, 30f),
                        RaceSettings.ShowTacticalDebug ? "Tactical debug: on (T)" : "Tactical debug: off (T)", _button))
                {
                    RaceSettings.ShowTacticalDebug = !RaceSettings.ShowTacticalDebug;
                }
                y += 42f;
                // The AI keeps the corner speed limits it learned on this track between races (TrackLearning).
                bool learned = System.IO.File.Exists(F1Racing.AI.Driving.TrackLearning.FilePath);
                string label = !learned ? "AI track learning: none saved yet"
                    : _confirmReset ? "Click again to delete the AI track learning"
                    : "Reset AI track learning (AI keeps corner limits between races)";
                if (GUI.Button(new Rect(x, y, cw, 28f), label, _button) && learned)
                {
                    if (!_confirmReset) _confirmReset = true;
                    else
                    {
                        _confirmReset = false;
                        F1Racing.AI.Driving.TrackLearning.Reset();
                        GameModeManager.ReloadScene(); // the grid loaded the old caps
                    }
                }
                y += 52f; // gap so a click aimed at START RACE can't land here
            }
            // Race weekend (FP1-FP3, review, qualifying, race). The quick race below is unchanged.
            if (GUI.Button(new Rect(x, y, WeekendFlow.HasSave ? half : cw, 40f), "NEW RACE WEEKEND", _button) && WeekendFlow.NewWeekend()) Go();
            if (WeekendFlow.HasSave && GUI.Button(new Rect(x + half + 10f, y, half, 40f), "CONTINUE WEEKEND", _button))
            {
                if (WeekendFlow.Load()) Go();
            }
            y += 48f;
            if (WeekendFlow.HasSave && GUI.Button(new Rect(x, y, cw, 26f), _confirmDeleteSave ? "Click again to delete the weekend save and profile" : "Delete weekend save / profile", _button))
            {
                if (!_confirmDeleteSave) _confirmDeleteSave = true;
                else { _confirmDeleteSave = false; WeekendFlow.DeleteSave(); }
            }
            y += 36f;
            Color prev = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.3f, 1f, 0.45f);
            if (GUI.Button(new Rect(x, y, cw, 50f), "QUICK RACE", _bigButton)) { _confirmReset = false; _race.StartCountdown(); }
            GUI.backgroundColor = prev;
            y += 60f;

            GUI.Label(new Rect(x, y, cw, 40f),
                "WASD drive · Shift DRS · Space handbrake · R reset\nClick a name in the tower to watch that car · P first person · N map" + (GameModeManager.FunMode ? " · M model · F front cam" : ""), _small);
        }

        // ---------------- Start lights ----------------

        private void DrawLights()
        {
            const float d = 54f, gap = 14f;
            float w = 5 * d + 4 * gap + 40f;
            Rect r = new Rect((Screen.width - w) * 0.5f, 60f, w, d + 40f);
            GUI.DrawTexture(r, _panel);
            Color prev = GUI.color;
            for (int i = 0; i < 5; i++)
            {
                GUI.color = i < _race.LightsOn ? new Color(1f, 0.08f, 0.05f) : new Color(0.18f, 0.05f, 0.05f);
                GUI.DrawTexture(new Rect(r.x + 20f + i * (d + gap), r.y + 20f, d, d), _disc);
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
                GUI.Label(new Rect(0f, 70f, Screen.width, 40f), "LIGHTS OUT!", _big);
        }

        private void DrawTower()
        {
            var standings = _race.Standings;
            float rowH = standings.Count > 12 ? 18f : 24f; const float w = 250f; // up to 23 cars fit a 720p screen
            RaceEntry leader = standings[0];
            int lap = Mathf.Clamp(leader.Progress.Laps + 1, 1, RaceSettings.Laps);
            Rect r = new Rect(16f, 122f, w, 30f + rowH * standings.Count);
            GUI.DrawTexture(r, _panel);
            GUI.Label(new Rect(r.x + 10f, r.y + 4f, w, 22f), _race.FlagOut ? "CHEQUERED FLAG" : $"LAP {lap} / {RaceSettings.Laps}", _text);
            if (_chase != null) GUI.Label(new Rect(r.x + 120f, r.y + 6f, w - 126f, 20f), "click a name: watch", _small);
            F1CarController watched = _chase != null ? _chase.ActiveTarget : null;

            Color prev = GUI.color;
            for (int i = 0; i < standings.Count; i++)
            {
                RaceEntry e = standings[i];
                float y = r.y + 28f + i * rowH;
                if (e == _race.Player) GUI.DrawTexture(new Rect(r.x + 2f, y, w - 4f, rowH - 2f), _rowHighlight);
                GUI.Label(new Rect(r.x + 8f, y + 1f, 26f, rowH), (i + 1).ToString(), _text);
                GUI.color = CarLivery.ColorOf(e.Car);
                GUI.DrawTexture(new Rect(r.x + 34f, y + 4f, 5f, rowH - 10f), _white);
                GUI.color = prev;
                GUI.Label(new Rect(r.x + 44f, y + 1f, 108f, rowH), e.TowerLabel, _text);
                GUI.Label(new Rect(r.x + 150f, y + 1f, 95f, rowH), _race.GapText(e) + (e.PenaltyS > 0f ? $" +{e.PenaltyS:F0}s" : ""), _text);
                Rect row = new Rect(r.x + 2f, y, w - 4f, rowH - 2f);
                if (e.Car == watched) Outline(row);
                // Choosing the camera car (replaces the old C key); the View button then picks chase / far / cockpit POV.
                if (_chase != null && GUI.Button(row, GUIContent.none, GUIStyle.none)) _chase.Follow(e.Car);
            }
        }

        private void Outline(Rect r)
        {
            GUI.DrawTexture(new Rect(r.x, r.y, r.width, 1f), _white);
            GUI.DrawTexture(new Rect(r.x, r.yMax - 1f, r.width, 1f), _white);
            GUI.DrawTexture(new Rect(r.x, r.y, 1f, r.height), _white);
            GUI.DrawTexture(new Rect(r.xMax - 1f, r.y, 1f, r.height), _white);
        }

        /// <summary>Player's DRS state, flags and the latest steward note (track limits, jump start).</summary>
        private void DrawRuleStatus()
        {
            RaceEntry p = _race.Player;
            if (p == null || p.Finished) return;
            const float w = 380f;
            float x = (Screen.width - w) * 0.5f, y = 96f;
            Color prev = GUI.color;

            string drs = p.Car.IsDrsActive ? "DRS OPEN" : p.Car.DrsAllowed ? "DRS AVAILABLE (Shift)" : p.DrsEligible ? "DRS: wait for the zone" : "DRS: not enabled";
            GUI.color = p.Car.IsDrsActive || p.Car.DrsAllowed ? new Color(0.3f, 1f, 0.4f) : new Color(0.75f, 0.75f, 0.75f);
            GUI.Label(new Rect(x, y, w, 22f), drs + (p.Strikes > 0 ? $"     Track limits {p.Strikes}" : ""), _center);
            y += 24f;

            string flag = p.Strikes == RaceRules.BlackWhiteFlagStrike ? "BLACK AND WHITE FLAG" : p.BlueFlag ? "BLUE FLAG" : p.YellowAhead ? "YELLOW FLAG" : null;
            if (flag != null)
            {
                GUI.color = p.BlueFlag ? new Color(0.3f, 0.6f, 1f) : p.YellowAhead && flag == "YELLOW FLAG" ? new Color(1f, 0.85f, 0.1f) : Color.white;
                GUI.DrawTexture(new Rect(x + 90f, y, w - 180f, 26f), _panel);
                GUI.Label(new Rect(x, y + 2f, w, 22f), flag, _center);
                y += 30f;
            }
            GUI.color = prev;

            if (Time.time - p.MessageTime < 4f)
            {
                GUI.DrawTexture(new Rect(x, y, w, 28f), _panel);
                GUI.Label(new Rect(x, y + 3f, w, 22f), p.Message, _center);
            }
        }

        private void DrawPlayerTiming()
        {
            RaceEntry p = _race.Player;
            if (p == null) return;
            float w = 380f;
            Rect r = new Rect((Screen.width - w) * 0.5f, 12f, w, 78f);
            GUI.DrawTexture(r, _panel);
            int lap = Mathf.Clamp(p.Progress.Laps + 1, 1, RaceSettings.Laps);
            string head = p.Finished
                ? $"FINISHED  P{_race.PositionOf(p)} / {_race.Standings.Count}"
                : $"P{_race.PositionOf(p)} / {_race.Standings.Count}     LAP {lap} / {RaceSettings.Laps}";
            GUI.Label(new Rect(r.x, r.y + 4f, w, 36f), head, _big);
            float current = p.Finished ? float.NaN : _race.RaceTime - p.LapStartTime;
            float last = p.LapTimes.Count > 0 ? p.LapTimes[p.LapTimes.Count - 1] : float.NaN;
            GUI.Label(new Rect(r.x, r.y + 44f, w, 26f),
                $"Lap {RaceStandings.FormatTime(current)}   Last {RaceStandings.FormatTime(last)}   Best {RaceStandings.FormatTime(p.BestLap)}", _center);
        }

        private void DrawNameTags()
        {
            if (_cam == null) return;
            F1CarController followed = _chase != null ? _chase.ActiveTarget : null;
            Color prev = GUI.contentColor;
            foreach (RaceEntry e in _race.Standings)
            {
                if (e.Car == followed) continue;
                Vector3 world = e.Car.transform.position + Vector3.up * 1.6f;
                Vector3 s = _cam.WorldToScreenPoint(world);
                if (s.z <= 0f || s.z > NameTagRangeM) continue;
                Rect r = new Rect(s.x - 60f, Screen.height - s.y - 12f, 120f, 22f);
                GUI.DrawTexture(new Rect(r.x + 20f, r.y + 2f, 80f, 18f), _panel);
                GUI.contentColor = CarLivery.ColorOf(e.Car);
                GUI.Label(r, $"P{_race.PositionOf(e)} {e.TowerLabel}", _tag);
            }
            GUI.contentColor = prev;
        }

        private void DrawViewButton()
        {
            if (_chase == null) return;
            Rect r = new Rect(Screen.width - 186f, Screen.height - 96f, 170f, 36f);
            if (GUI.Button(r, "View: " + F1ChaseCamera.ViewNames[_chase.ViewIndex], _button)) _chase.CycleView();
        }

        // ---------------- Results ----------------

        private void DrawResults()
        {
            var standings = _race.Standings;
            float rowH = standings.Count > 12 ? 20f : 28f; const float w = 720f;
            float h = 120f + rowH * standings.Count + 60f;
            Rect r = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
            GUI.DrawTexture(r, _panel);
            GUI.Label(new Rect(r.x, r.y + 12f, w, 44f), "RESULTS", _title);

            float y = r.y + 70f;
            GUI.Label(new Rect(r.x + 20f, y, 42f, rowH), "Pos", _small);
            GUI.Label(new Rect(r.x + 70f, y, 36f, rowH), "No.", _small);
            GUI.Label(new Rect(r.x + 110f, y, 175f, rowH), "Driver", _small);
            GUI.Label(new Rect(r.x + 288f, y, 130f, rowH), "Team", _small);
            GUI.Label(new Rect(r.x + 422f, y, 118f, rowH), "Time / gap", _small);
            GUI.Label(new Rect(r.x + 544f, y, 116f, rowH), "Best lap", _small);
            GUI.Label(new Rect(r.x + 664f, y, 44f, rowH), "Pts", _small);
            y += rowH;

            Color prev = GUI.color;
            for (int i = 0; i < standings.Count; i++)
            {
                RaceEntry e = standings[i];
                if (e == _race.Player) GUI.DrawTexture(new Rect(r.x + 12f, y, w - 24f, rowH - 2f), _rowHighlight);
                GUI.Label(new Rect(r.x + 20f, y + 2f, 42f, rowH), $"P{i + 1}", _text);
                GUI.color = CarLivery.ColorOf(e.Car);
                GUI.DrawTexture(new Rect(r.x + 60f, y + 5f, 5f, rowH - 12f), _white);
                GUI.color = prev;
                GUI.Label(new Rect(r.x + 70f, y + 2f, 36f, rowH), e.DriverNumber > 0 ? $"#{e.DriverNumber}" : "-", _small);
                GUI.Label(new Rect(r.x + 110f, y + 2f, 175f, rowH), e.Name + (e.Finished ? "" : " (run)"), _text);
                GUI.Label(new Rect(r.x + 288f, y + 2f, 130f, rowH), e.TeamName, _small);
                GUI.Label(new Rect(r.x + 422f, y + 2f, 118f, rowH), _race.ResultText(e) + (e.PenaltyS > 0f ? $" (+{e.PenaltyS:F0}s)" : ""), _text);
                if (e == _race.FastestLap) GUI.color = new Color(0.75f, 0.35f, 1f); // purple: fastest lap
                else if (float.IsNaN(e.BestLap)) GUI.color = new Color(0.6f, 0.6f, 0.6f); // grey: only deleted laps
                GUI.Label(new Rect(r.x + 544f, y + 2f, 116f, rowH), RaceManager.BestLapText(e), _text);
                GUI.color = prev;
                GUI.Label(new Rect(r.x + 664f, y + 2f, 44f, rowH), e.Finished ? RaceRules.PointsFor(i + 1).ToString() : "-", _text);
                y += rowH;
            }

            y += 14f;
            float bw = (w - 60f) * 0.5f;
            if (_race.Session == SessionMode.WeekendRace)
            {
                if (GUI.Button(new Rect(r.x + 20f, y, w - 40f, 42f), "CONTINUE TO WEEKEND SUMMARY", _bigButton)) Go();
                return;
            }
            if (GUI.Button(new Rect(r.x + 20f, y, bw, 42f), "RESTART", _bigButton))
            {
                RaceSettings.SkipMenu = true;
                GameModeManager.ReloadScene();
            }
            if (GUI.Button(new Rect(r.x + 40f + bw, y, bw, 42f), "MENU", _bigButton)) GameModeManager.ReloadScene();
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
            Rect r = Centered(520f, 170f);
            GUI.DrawTexture(r, _panel);
            GUI.Label(new Rect(r.x, r.y + 14f, r.width, 34f), "SAVE FAILED", _big);
            GUI.Label(new Rect(r.x + 20f, r.y + 54f, r.width - 40f, 44f), WeekendFlow.SaveError, _center);
            if (GUI.Button(new Rect(r.x + 20f, r.y + 108f, r.width - 40f, 44f), "RETRY SAVE", _bigButton) && WeekendFlow.RetrySave())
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
            SessionStatus.NotStarted => "Pending",
            SessionStatus.InProgress => "Running",
            SessionStatus.Completed => "Completed",
            SessionStatus.EndedEarly => "Ended early",
            SessionStatus.Skipped => "Skipped",
            _ => s.ToString(),
        };

        private static string SourceText(EvidenceSourceKind k) => k switch
        {
            EvidenceSourceKind.CurrentTrackCleanPractice => "This weekend's clean practice laps",
            EvidenceSourceKind.PartialPracticeSectors => "Partial practice (shrunk toward prior)",
            EvidenceSourceKind.SameTrackHistory => "Your history on this circuit",
            EvidenceSourceKind.GlobalPriorTransfer => "Global profile (other circuits)",
            _ => "No evidence: cold-start default",
        };

        /// <summary>Weekend hub: session cards plus the screen for the current stage (G07, G11, A03).</summary>
        private void DrawWeekendHub()
        {
            WeekendSessionController wk = WeekendFlow.Wk;
            Rect r = Centered(760f, 600f);
            GUI.DrawTexture(r, _panel);
            GUI.Label(new Rect(r.x, r.y + 12f, r.width, 40f), "RACE WEEKEND", _title);
            GUI.Label(new Rect(r.x, r.y + 52f, r.width, 20f), $"{WeekendFlow.TrackId} · weekend {wk.WeekendId}", _center);

            // Session cards
            SessionType[] order = { SessionType.FP1, SessionType.FP2, SessionType.FP3, SessionType.Qualifying, SessionType.Race };
            float cw = (r.width - 40f - 4 * 8f) / 5f, y = r.y + 82f;
            for (int i = 0; i < order.Length; i++)
            {
                SessionRecord rec = wk.GetRecord(order[i]);
                Rect c = new Rect(r.x + 20f + i * (cw + 8f), y, cw, 58f);
                GUI.DrawTexture(c, _panel);
                GUI.Label(new Rect(c.x, c.y + 6f, c.width, 24f), order[i] == SessionType.Qualifying ? "QUALI" : order[i].ToString().ToUpper(), _center);
                string extra = rec.CompletedLapCount > 0 ? $" · {rec.ValidLapCount}/{rec.CompletedLapCount} clean" : "";
                GUI.Label(new Rect(c.x, c.y + 32f, c.width, 20f), StatusText(rec.Status) + extra, _small);
            }
            y += 76f;
            Rect body = new Rect(r.x + 30f, y, r.width - 60f, r.yMax - y - 20f);

            switch (wk.Stage)
            {
                case WeekendStage.FP1Menu: case WeekendStage.FP2Menu: case WeekendStage.FP3Menu: DrawPracticeChoice(body, wk); break;
                case WeekendStage.PreQualifyingReview: DrawPreQualifyingReview(body, wk); break;
                case WeekendStage.QualifyingActive:
                    GUI.Label(new Rect(body.x, body.y, body.width, 24f), $"Difficulty locked: {DifficultyLabel(wk.Policy.AcceptedDifficulty)}", _text);
                    if (GUI.Button(new Rect(body.x, body.y + 40f, body.width, 48f), "START QUALIFYING", _bigButton)) { WeekendFlow.Mode = SessionMode.Qualifying; Go(); }
                    break;
                case WeekendStage.QualifyingReview: case WeekendStage.RaceActive: DrawQualifyingReview(body, wk); break;
                case WeekendStage.WeekendComplete: DrawWeekendSummary(body, wk); break;
            }
            if (GUI.Button(new Rect(r.xMax - 190f, r.y + 14f, 170f, 28f), "Save & quit to menu", _button))
            {
                WeekendFlow.Leave();
                GameModeManager.ReloadScene();
            }
        }

        private void DrawPracticeChoice(Rect b, WeekendSessionController wk)
        {
            string fp = wk.Stage == WeekendStage.FP1Menu ? "FP1" : wk.Stage == WeekendStage.FP2Menu ? "FP2" : "FP3";
            GUI.Label(new Rect(b.x, b.y, b.width, 60f),
                $"Free practice is optional. Drive alone for up to {WeekendFlow.PracticeLengthS / 60f:F0} minutes and end it whenever you like.\n" +
                "Clean laps help the game recommend your challenge. Skipping is never held against you.", _text);
            float y = b.y + 80f, half = (b.width - 10f) * 0.5f;
            if (GUI.Button(new Rect(b.x, y, b.width, 52f), $"RUN {fp}", _bigButton) && WeekendFlow.RunPractice()) Go();
            y += 64f;
            if (GUI.Button(new Rect(b.x, y, half, 40f), $"Skip {fp}", _button) && WeekendFlow.SkipPractice()) Go();
            if (GUI.Button(new Rect(b.x + half + 10f, y, half, 40f), "Skip remaining practice", _button) && WeekendFlow.SkipRemainingPractice()) Go();
            y += 56f;
            int clean = 0;
            foreach (LapSummary l in wk.QualityGate.Laps) if (l.Quality == ObservationQuality.Clean) clean++;
            GUI.Label(new Rect(b.x, y, b.width, 22f), $"Clean practice laps so far: {clean}", _small);
        }

        private void DrawPreQualifyingReview(Rect b, WeekendSessionController wk)
        {
            CalibrationEvidence ev = wk.LastEvidence;
            var rec = wk.LastRecommendation;
            if (float.IsNaN(_chosenDifficulty)) _chosenDifficulty = rec.ProposedDifficulty;
            GUI.Label(new Rect(b.x, b.y, b.width, 26f), "PRE-QUALIFYING REVIEW", _big);
            float y = b.y + 36f;
            GUI.Label(new Rect(b.x, y, b.width, 22f), $"Evidence: {SourceText(ev.Source)} · effective laps {ev.EffectiveSampleCount:F1}", _text); y += 24f;
            GUI.Label(new Rect(b.x, y, b.width, 44f), ev.Explanation, _small); y += 46f;
            GUI.Label(new Rect(b.x, y, b.width, 22f),
                $"Recommended challenge: {DifficultyLabel(rec.ProposedDifficulty)}  ± {rec.Uncertainty:F2}   ({rec.Source})", _text); y += 24f;
            if (ev.ColdStart)
                GUI.Label(new Rect(b.x, y, b.width, 22f), "Uncertainty is high: this is a default, not a measurement of your skill.", _small);
            y += 30f;

            GUI.Label(new Rect(b.x, y, b.width, 22f), $"Your choice: {DifficultyLabel(_chosenDifficulty)}", _text); y += 26f;
            float bw = (b.width - 4 * 8f) / 5f;
            if (GUI.Button(new Rect(b.x, y, bw, 34f), "Recommended", _button)) _chosenDifficulty = rec.ProposedDifficulty;
            for (int i = 0; i < RaceSettings.DifficultyValues.Length; i++)
                if (GUI.Button(new Rect(b.x + (i + 1) * (bw + 8f), y, bw, 34f), RaceSettings.DifficultyNames[i], _button))
                    _chosenDifficulty = RaceSettings.DifficultyValues[i];
            y += 50f;
            GUI.Label(new Rect(b.x, y, b.width, 22f), "Confirming locks this challenge for qualifying and the race. Qualifying cannot change it.", _small);
            y += 28f;
            Color prev = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.3f, 1f, 0.45f);
            if (GUI.Button(new Rect(b.x, y, b.width, 52f), "CONFIRM & START QUALIFYING", _bigButton) && WeekendFlow.ConfirmDifficulty(_chosenDifficulty)) Go();
            GUI.backgroundColor = prev;
        }

        private void DrawQualifyingReview(Rect b, WeekendSessionController wk)
        {
            QualifyingReviewResult q = wk.LastQualifyingReview;
            GUI.Label(new Rect(b.x, b.y, b.width, 26f), "QUALIFYING REVIEW", _big);
            float y = b.y + 34f;
            string residual = q.ObservationAccepted ? $"{q.PredictionResidualS:+0.00;-0.00} s vs prediction" : "no clean qualifying evidence";
            GUI.Label(new Rect(b.x, y, b.width, 22f), $"Race difficulty (locked): {DifficultyLabel(wk.Policy.AcceptedDifficulty)} · lock preserved: {(q.LockPreserved ? "yes" : "NO")} · {residual}", _small); y += 22f;
            if (!string.IsNullOrEmpty(q.DiagnosticNote)) { GUI.Label(new Rect(b.x, y, b.width, 22f), q.DiagnosticNote, _small); y += 22f; }

            // Grid in two columns.
            float rowH = 17f, colW = (b.width - 10f) * 0.5f;
            int perCol = Mathf.CeilToInt(WeekendFlow.Grid.Count / 2f);
            for (int i = 0; i < WeekendFlow.Grid.Count; i++)
            {
                QualifyingEntry g = WeekendFlow.Grid[i];
                float gx = b.x + (i / perCol) * (colW + 10f), gy = y + 4f + (i % perCol) * rowH;
                if (g.IsPlayer) GUI.DrawTexture(new Rect(gx, gy, colW, rowH - 1f), _rowHighlight);
                string t = g.HasTime ? RaceStandings.FormatTime(g.LapS) + (g.Valid ? "" : " del") : "no time";
                GUI.Label(new Rect(gx + 4f, gy, colW, rowH), $"P{i + 1,-3} {g.Name,-18} {t}", _small);
            }
            y += 8f + perCol * rowH;

            int lapIdx = Mathf.Max(0, System.Array.IndexOf(RaceSettings.LapChoices, RaceSettings.Laps));
            int newLap = GUI.Toolbar(new Rect(b.x, y, b.width * 0.5f, 30f), lapIdx, new[] { "3 Laps", "5 Laps", "8 Laps" }, _button);
            if (newLap != lapIdx) RaceSettings.Laps = RaceSettings.LapChoices[newLap];
            Color prev = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.3f, 1f, 0.45f);
            if (GUI.Button(new Rect(b.x + b.width * 0.5f + 10f, y - 6f, b.width * 0.5f - 10f, 42f), "START RACE", _bigButton) && WeekendFlow.StartRace(RaceSettings.Laps)) Go();
            GUI.backgroundColor = prev;
        }

        private void DrawWeekendSummary(Rect b, WeekendSessionController wk)
        {
            GUI.Label(new Rect(b.x, b.y, b.width, 26f), "WEEKEND COMPLETE", _big);
            float y = b.y + 40f;
            for (int i = 0; i < WeekendFlow.RaceResult.Count && i < 10; i++)
            {
                string n = WeekendFlow.RaceResult[i];
                bool me = WeekendFlow.GridSlotOf(n) >= 0 && WeekendFlow.Grid[WeekendFlow.GridSlotOf(n)].IsPlayer;
                if (me) GUI.DrawTexture(new Rect(b.x, y, b.width, 20f), _rowHighlight);
                GUI.Label(new Rect(b.x + 6f, y, b.width, 20f), $"P{i + 1}  {n}  ·  {RaceRules.PointsFor(i + 1)} pts", _text);
                y += 21f;
            }
            y += 16f;
            float half = (b.width - 10f) * 0.5f;
            if (GUI.Button(new Rect(b.x, y, half, 46f), "NEW WEEKEND", _bigButton) && WeekendFlow.NewWeekend()) Go();
            if (GUI.Button(new Rect(b.x + half + 10f, y, half, 46f), "MAIN MENU", _bigButton)) { WeekendFlow.Leave(); GameModeManager.ReloadScene(); }
        }

        /// <summary>Practice HUD: clock, lap times, end/skip. The player's lap timing panel is shared with the race.</summary>
        private void DrawPractice()
        {
            RaceEntry p = _race.Player;
            if (p == null) return;
            WeekendSessionController wk = WeekendFlow.Wk;
            string fp = wk.Stage == WeekendStage.FP1Active ? "FP1" : wk.Stage == WeekendStage.FP2Active ? "FP2" : "FP3";
            float left = _race.PracticeTimeLeft;
            Rect r = new Rect((Screen.width - 380f) * 0.5f, 12f, 380f, 78f);
            GUI.DrawTexture(r, _panel);
            GUI.Label(new Rect(r.x, r.y + 4f, r.width, 36f), float.IsNaN(left) ? fp : $"{fp}   {(int)(left / 60f)}:{left % 60f:00}", _big);
            float current = _race.Phase == RacePhase.Racing ? _race.RaceTime - p.LapStartTime : float.NaN;
            float last = p.LapTimes.Count > 0 ? p.LapTimes[p.LapTimes.Count - 1] : float.NaN;
            GUI.Label(new Rect(r.x, r.y + 44f, r.width, 26f),
                $"Lap {RaceStandings.FormatTime(current)}   Last {RaceStandings.FormatTime(last)}   Best {RaceStandings.FormatTime(p.BestLap)}", _center);
            DrawRuleStatus();

            // Lap list
            Rect l = new Rect(16f, 122f, 250f, 34f + 20f * Mathf.Min(p.LapTimes.Count, 12));
            GUI.DrawTexture(l, _panel);
            GUI.Label(new Rect(l.x + 10f, l.y + 6f, l.width, 22f), "LAPS", _text);
            for (int i = Mathf.Max(0, p.LapTimes.Count - 12), row = 0; i < p.LapTimes.Count; i++, row++)
            {
                string tag = i == 0 ? " (standing start)" : !p.LapValid[i] ? " (deleted)" : "";
                GUI.Label(new Rect(l.x + 10f, l.y + 30f + row * 20f, l.width, 20f), $"{i + 1,2}  {RaceStandings.FormatTime(p.LapTimes[i])}{tag}", _small);
            }

            if (_race.Phase != RacePhase.Racing) return;
            Rect bar = new Rect(Screen.width - 286f, 16f, 270f, 92f);
            GUI.DrawTexture(bar, _panel);
            if (GUI.Button(new Rect(bar.x + 10f, bar.y + 10f, 250f, 34f), "END SESSION", _button) && _race.EndPractice(false)) Go();
            if (GUI.Button(new Rect(bar.x + 10f, bar.y + 50f, 250f, 32f), "Skip remaining practice", _button) && _race.SkipRemainingPractice()) Go();
        }

        /// <summary>Qualifying HUD: live classification by flying-lap time, the player's run state, then the result.</summary>
        private void DrawQualifying()
        {
            RaceEntry p = _race.Player;
            var cls = new System.Collections.Generic.List<RaceEntry>(_race.ReleaseOrder);
            float Lap2(RaceEntry e) => e.LapTimes.Count >= WeekendFlow.QualifyingLaps && e.LapValid[WeekendFlow.QualifyingLaps - 1] ? e.LapTimes[WeekendFlow.QualifyingLaps - 1] : float.PositiveInfinity;
            cls.Sort((a, b) => Lap2(a).CompareTo(Lap2(b)));

            float rowH = cls.Count > 12 ? 18f : 24f;
            Rect t = new Rect(16f, 122f, 270f, 30f + rowH * cls.Count);
            GUI.DrawTexture(t, _panel);
            GUI.Label(new Rect(t.x + 10f, t.y + 4f, t.width, 22f), "QUALIFYING", _text);
            for (int i = 0; i < cls.Count; i++)
            {
                RaceEntry e = cls[i];
                float y = t.y + 28f + i * rowH;
                if (e == p) GUI.DrawTexture(new Rect(t.x + 2f, y, t.width - 4f, rowH - 2f), _rowHighlight);
                float lt = Lap2(e);
                string state = !float.IsInfinity(lt) ? RaceStandings.FormatTime(lt)
                    : e.LapTimes.Count >= WeekendFlow.QualifyingLaps ? "deleted"
                    : _race.RaceTime < e.ReactionS ? "garage" : e.Progress.Laps == 0 ? "out lap" : "flying";
                GUI.Label(new Rect(t.x + 8f, y + 1f, 30f, rowH), (i + 1).ToString(), _text);
                GUI.Label(new Rect(t.x + 40f, y + 1f, 120f, rowH), e.TowerLabel, _text);
                GUI.Label(new Rect(t.x + 165f, y + 1f, 100f, rowH), state, _text);
            }

            if (p != null)
            {
                Rect r = new Rect((Screen.width - 380f) * 0.5f, 12f, 380f, 78f);
                GUI.DrawTexture(r, _panel);
                string head = _race.RaceTime < p.ReactionS ? $"LEAVE THE GRID IN {p.ReactionS - _race.RaceTime:F0} s"
                    : p.Finished ? "RUN COMPLETE" : p.Progress.Laps == 0 ? "OUT LAP" : "FLYING LAP";
                GUI.Label(new Rect(r.x, r.y + 4f, r.width, 36f), head, _big);
                float current = p.Finished || _race.RaceTime < p.ReactionS ? float.NaN : _race.RaceTime - p.LapStartTime;
                GUI.Label(new Rect(r.x, r.y + 44f, r.width, 26f), $"Lap {RaceStandings.FormatTime(current)}   Best {RaceStandings.FormatTime(p.BestLap)}", _center);
                DrawRuleStatus();
            }

            if (_race.Phase == RacePhase.Finished)
            {
                Rect c = new Rect((Screen.width - 420f) * 0.5f, Screen.height - 150f, 420f, 60f);
                if (GUI.Button(c, "CONTINUE TO QUALIFYING REVIEW", _bigButton)) Go();
            }
        }

        // ---------------- Textures ----------------

        private static Texture2D Solid(Color c)
        {
            var t = new Texture2D(1, 1);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private static Texture2D Disc(int size)
        {
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false);
            float r = size * 0.5f;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dist = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(r, r));
                    t.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(r - dist)));
                }
            t.Apply();
            return t;
        }
    }
}
