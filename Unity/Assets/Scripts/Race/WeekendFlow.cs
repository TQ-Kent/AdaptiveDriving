using System;
using System.Collections.Generic;
using System.IO;
using F1Racing.AI;
using F1Racing.AI.Adaptation;
using F1Racing.AI.Driving;
using F1Racing.AI.Models;
using F1Racing.Policy;
using F1Racing.Track;
using UnityEngine;

namespace F1Racing.Race
{
    /// <summary>What the next race-scene load runs. QuickRace is the original menu -> race path (research tooling uses it).</summary>
    public enum SessionMode { QuickRace, WeekendHub, Practice, Qualifying, WeekendRace }

    /// <summary>One car's qualifying outcome. No time is HasTime=false, never a zero or NaN time.</summary>
    [Serializable]
    public sealed class QualifyingEntry
    {
        public string Name;
        public bool IsPlayer;
        public bool HasTime;
        public bool Valid;
        public float LapS;
    }

    /// <summary>
    /// G07 weekend session state across scene loads (static, like RaceSettings). Wraps WeekendSessionController,
    /// which owns the stage machine, policy lock and evidence; this class adds the qualifying grid, the race result and
    /// O03 session-boundary saves. Every player action carries a transition token, so a double click advances once.
    /// </summary>
    public static class WeekendFlow
    {
        /// <summary>The weekend's circuit: the loaded weekend's, else the selected one (a new weekend starts there).</summary>
        public static string TrackId => Wk != null ? Wk.TrackId : TrackLayouts.Get(RaceSettings.Track).Id;
        public static float TrackRefLapS => Wk != null ? Wk.TrackRefLapS : TrackLayouts.Get(RaceSettings.Track).RefLapS;
        /// <summary>Practice ends on its own after this (status Completed); the player can end it earlier (EndedEarly). Provisional.</summary>
        public const float PracticeLengthS = 900f;
        /// <summary>Qualifying: the player runs alone, a run-up on the straight then one timed flying lap.</summary>
        public const int QualifyingLaps = 1;

        public static WeekendSessionController Wk { get; private set; }
        public static SessionMode Mode = SessionMode.QuickRace;
        public static readonly List<QualifyingEntry> Grid = new List<QualifyingEntry>();
        public static readonly List<string> RaceResult = new List<string>();
        /// <summary>Set when a save fails; the HUD offers Retry, which only writes the file again (no second transition).</summary>
        public static string SaveError { get; private set; }
        private static SessionMode _pendingMode;

        public static bool Active => Wk != null;
        /// <summary>
        /// Set when an action commits a transition, cleared when the next scene has loaded. While set, every other action
        /// is refused, so a repeated click (or retry) can never advance the weekend twice.
        /// </summary>
        public static bool TransitionPending { get; private set; }

        /// <summary>Called by the composition root once the session scene is built.</summary>
        public static void SceneLoaded()
        {
            if (SaveError == null) TransitionPending = false;
        }
        public static string SavePath => Path.Combine(Application.persistentDataPath, "weekend_save.json");
        public static bool HasSave => File.Exists(SavePath);

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            Wk = null;
            Mode = SessionMode.QuickRace;
            Grid.Clear();
            RaceResult.Clear();
            SaveError = null;
            TransitionPending = false;
        }

        /// <summary>A weekend at the selected circuit (Load selects the saved one first).</summary>
        private static WeekendSessionController NewController(string id) =>
            new WeekendSessionController(id, TrackLayouts.Get(RaceSettings.Track).Id, TrackLayouts.Get(RaceSettings.Track).RefLapS, ChallengeMode.CompetitiveSeason, null,
                                         ModelRegistry.PaceEnsemble, ModelRegistry.CalibratedAIPace);

        private static string Token(string action) => $"{Wk.WeekendId}:{action}:{Wk.Stage}";
        private static bool Ready => Wk != null && !TransitionPending;

        // ---------------- Player actions (each returns true when the weekend advanced) ----------------

        public static bool NewWeekend()
        {
            Wk = NewController($"W{DateTime.UtcNow:yyMMddHHmmss}");
            Grid.Clear();
            RaceResult.Clear();
            return Commit(SessionMode.WeekendHub);
        }

        public static bool RunPractice() => Ready && Wk.StartCurrentPractice(Token("run")) && Commit(SessionMode.Practice);
        public static bool SkipPractice() => Ready && Wk.SkipCurrentPractice(Token("skip")) && Commit(SessionMode.WeekendHub);
        public static bool SkipRemainingPractice(bool hadIncompleteLap = false) =>
            Ready && Wk.SkipRemainingPractice(hadIncompleteLap, Token("skipall")) && Commit(SessionMode.WeekendHub);

        /// <summary>Ends the active practice: Completed when the clock ran out, EndedEarly when the player stopped it.</summary>
        public static bool EndPractice(bool clockExpired, bool hadIncompleteLap) =>
            Ready && Wk.FinalizeActivePractice(!clockExpired, hadIncompleteLap, clockExpired ? "time_expired" : "ended_by_player", Token("end"))
            && Commit(SessionMode.WeekendHub);

        /// <summary>G11 -> governor -> applier -> lock. Drivers are spawned later at the locked value (see GameModeManager).</summary>
        public static bool ConfirmDifficulty(float difficulty) =>
            Ready && Wk.ConfirmDifficultyAndBeginQualifying(difficulty, null, Time.time) && Commit(SessionMode.Qualifying);

        /// <summary>Qualifying classified: store the grid and review the player's lap (single-lap evidence only; the lock stays).</summary>
        public static bool CompleteQualifying(List<QualifyingEntry> releaseOrder, in LapSummary playerLap)
        {
            if (!Ready || Wk.Stage != WeekendStage.QualifyingActive) return false;
            float predicted = Wk.ProfileEstimator.Profile.SingleLapPaceNorm * TrackRefLapS;
            Wk.CompleteQualifying(playerLap, predicted);
            Grid.Clear();
            Grid.AddRange(ClassifyGrid(releaseOrder));
            return Commit(SessionMode.WeekendHub);
        }

        public static bool StartRace(int laps) => Ready && Wk.BeginRace(laps) && Commit(SessionMode.WeekendRace);

        public static bool CompleteRace(IEnumerable<string> finishingOrder)
        {
            if (!Ready || !Wk.CompleteRace(Token("finish"))) return false;
            RaceResult.Clear();
            RaceResult.AddRange(finishingOrder);
            return Commit(SessionMode.WeekendHub);
        }

        /// <summary>Leave the weekend (the save stays, so it can be continued) and return to the quick-race menu.</summary>
        public static void Leave()
        {
            Wk = null;
            Mode = SessionMode.QuickRace;
            SaveError = null;
            TransitionPending = false;
        }

        /// <summary>Profile/save deletion (architecture: reset and deletion must exist).</summary>
        public static void DeleteSave()
        {
            Leave();
            try { if (HasSave) File.Delete(SavePath); }
            catch (Exception ex) { Debug.LogWarning($"[Weekend] could not delete save: {ex.Message}"); }
        }

        /// <summary>
        /// G14 qualifying classification. Documented grid fallback: cars with a valid timed lap first, fastest first;
        /// then every car without a valid time (invalid or no lap) in its release order. Ties keep release order.
        /// </summary>
        public static List<QualifyingEntry> ClassifyGrid(IReadOnlyList<QualifyingEntry> releaseOrder)
        {
            var timed = new List<(QualifyingEntry e, int i)>();
            var rest = new List<QualifyingEntry>();
            for (int i = 0; i < releaseOrder.Count; i++)
            {
                QualifyingEntry e = releaseOrder[i];
                if (e.HasTime && e.Valid && float.IsFinite(e.LapS) && e.LapS > 0f) timed.Add((e, i));
                else rest.Add(e);
            }
            timed.Sort((a, b) => a.e.LapS != b.e.LapS ? a.e.LapS.CompareTo(b.e.LapS) : a.i.CompareTo(b.i));
            var grid = new List<QualifyingEntry>(releaseOrder.Count);
            foreach (var t in timed) grid.Add(t.e);
            grid.AddRange(rest);
            return grid;
        }

        /// <summary>
        /// Qualifying AI times, preset before the player's run (A6 solo qualifying). Each driver's lap is the M02 clean-air
        /// expected lap at their effective difficulty (locked session difficulty + identity offset, as on track), plus a
        /// seeded spread of their lap std. Depends only on these arguments, never on the player's lap, so the grid is fair
        /// and a repeat of the same weekend gets the same times. Uncalibrated tracks use M02's labelled fallback curve.
        /// </summary>
        public static List<QualifyingEntry> PresetAiTimes(string weekendId, string trackId, float refLapS, float lockedDifficulty, int count)
        {
            OpponentIdentity[] field = PaceProfileMapper.RelativeToBest(AIGrid.Roster, count);
            var result = new List<QualifyingEntry>(field.Length);
            foreach (OpponentIdentity id in field)
            {
                CalibratedAIPaceModel.QueryResult q = ModelRegistry.CalibratedAIPace.Predict(trackId, PaceProfileMapper.Effective(lockedDifficulty, id), false, refLapS);
                var rng = new System.Random(StableHash($"{weekendId}|{trackId}|{id.driverName}"));
                float z = Mathf.Clamp((float)(rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 2f, -2f, 2f); // ~N(0,1), clipped
                result.Add(new QualifyingEntry { Name = id.driverName, HasTime = true, Valid = true, LapS = q.ExpectedLapTimeS + z * q.StdLapTimeS });
            }
            return result;
        }

        // FNV-1a: string.GetHashCode is not guaranteed stable across runtimes.
        private static int StableHash(string s)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char c in s) h = (h ^ c) * 16777619;
                return (int)h;
            }
        }

        public static int GridSlotOf(string name)
        {
            for (int i = 0; i < Grid.Count; i++) if (Grid[i].Name == name) return i;
            return -1;
        }

        // ---------------- O03 session-boundary save ----------------

        [Serializable]
        private sealed class SaveData
        {
            public int Version = 1;
            public string WeekendId;
            public string TrackId;
            public WeekendStage Stage;
            public SessionRecord[] Records;
            public LapSummary[] Laps;
            public bool Locked;
            public float AcceptedDifficulty;
            public QualifyingReviewResult QualifyingReview;
            public QualifyingEntry[] Grid;
            public string[] RaceResult;
        }

        /// <summary>Saves, then switches the next scene load to <paramref name="next"/>. On a failed save nothing moves on.</summary>
        private static bool Commit(SessionMode next)
        {
            _pendingMode = next;
            TransitionPending = true;
            if (!WriteSave()) return true; // the weekend advanced in memory; the HUD shows Retry before leaving this scene
            Mode = next;
            return true;
        }

        /// <summary>HUD "Retry save": writes the same state again; never advances the weekend a second time.</summary>
        public static bool RetrySave()
        {
            if (!WriteSave()) return false;
            Mode = _pendingMode;
            return true;
        }

        private static bool WriteSave()
        {
            try
            {
                var data = new SaveData
                {
                    WeekendId = Wk.WeekendId,
                    TrackId = Wk.TrackId,
                    Stage = Wk.Stage,
                    Records = new List<SessionRecord>(Wk.Records).ToArray(),
                    Laps = new List<LapSummary>(Wk.QualityGate.Laps).ToArray(),
                    Locked = Wk.Policy.CompetitiveLockActive,
                    AcceptedDifficulty = Wk.Policy.AcceptedDifficulty,
                    QualifyingReview = Wk.LastQualifyingReview,
                    Grid = Grid.ToArray(),
                    RaceResult = RaceResult.ToArray(),
                };
                string tmp = SavePath + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(data, true));
                if (File.Exists(SavePath)) File.Delete(SavePath);
                File.Move(tmp, SavePath);
                SaveError = null;
                return true;
            }
            catch (Exception ex)
            {
                SaveError = ex.Message;
                Debug.LogError($"[Weekend] save failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>Continue a saved weekend at its next session (an interrupted session restarts).</summary>
        public static bool Load()
        {
            try
            {
                var data = JsonUtility.FromJson<SaveData>(File.ReadAllText(SavePath));
                TrackLayoutData track = data != null ? TrackLayouts.ById(data.TrackId) : null;
                if (data == null || data.Version != 1 || track == null) return false;
                RaceSettings.Track = track.Layout; // the next scene load opens the weekend's circuit
                Wk = NewController(data.WeekendId);
                Wk.Restore(data.Stage, data.Records ?? new SessionRecord[0], data.Laps ?? new LapSummary[0],
                           data.Locked, data.AcceptedDifficulty, data.QualifyingReview);
                Grid.Clear();
                if (data.Grid != null) Grid.AddRange(data.Grid);
                RaceResult.Clear();
                if (data.RaceResult != null) RaceResult.AddRange(data.RaceResult);
                Mode = Wk.Stage == WeekendStage.QualifyingActive ? SessionMode.Qualifying : SessionMode.WeekendHub;
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Weekend] could not load save: {ex.Message}");
                return false;
            }
        }
    }
}
