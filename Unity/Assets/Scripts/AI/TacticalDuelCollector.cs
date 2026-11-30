using System;
using System.IO;
using F1Racing.AI.Driving;
using F1Racing.Race;
using F1Racing.UI;
using UnityEngine;

namespace F1Racing.AI
{
    public enum DuelCollectionMode
    {
        TemplateOnly = 0,
        NeuralOnly = 1,
        AlternateTemplateAndNeural = 2,
    }

    /// <summary>
    /// Automated multi-race tactical duel collector (e.g. 100 laps = 20 x 5-lap AI-vs-AI races).
    /// Running multiple 5-lap races keeps the 22-car grid tightly packed for continuous overtakes, DRS battles,
    /// and defences across all 100 laps instead of spreading out after lap 15. Every race archives cleanly into
    /// Unity/Logs/encounters_archive/ so partial progress is always preserved if stopped early.
    /// Launch via Tools > AI > Run Tactical Duel Collection (100 Laps) or Tools > AI > Tactical Duel Collector...
    /// </summary>
    public class TacticalDuelCollector : MonoBehaviour
    {
        public const string RequestKey = "F1Racing.AI.DuelCollectRequested";
        public const string TotalLapsKey = "F1Racing.AI.DuelCollectTotalLaps";
        public const string LapsPerRaceKey = "F1Racing.AI.DuelCollectLapsPerRace";
        public const string ModeKey = "F1Racing.AI.DuelCollectMode";
        public const string RotateDiffKey = "F1Racing.AI.DuelCollectRotateDiff";
        public const string FixedDiffIdxKey = "F1Racing.AI.DuelCollectFixedDiffIdx";
        public const string TimeScaleKey = "F1Racing.AI.DuelCollectTimeScale";

        private static readonly int[] RotatingDifficulties = { 1, 2, 3 }; // Normal (0.50), Hard (0.80), Expert (1.00)

        public static bool IsRunning { get; private set; }
        public static int TotalTargetLaps { get; private set; }
        public static int LapsPerRace { get; private set; }
        public static int LapsCompleted { get; private set; }
        public static int RacesCompleted { get; private set; }
        public static int TotalPlannedRaces { get; private set; }
        public static DuelCollectionMode CollectionMode { get; private set; }
        public static bool RotateDifficulties { get; private set; }
        public static int FixedDifficultyIndex { get; private set; }
        public static float TargetTimeScale { get; private set; } = 3f;
        public static float BatchStartRealtimeS { get; private set; }
        public static int ArchiveRowsAtStart { get; private set; }
        public static int CurrentRaceNumber => IsRunning ? RacesCompleted + 1 : 0;

        private RaceManager _race;
        private bool _reloadingNextRace;
        private bool _handledFinish;
        private float _raceStartSimTime;
        private float _maxRaceSimDurationS;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics()
        {
            IsRunning = false;
            TotalTargetLaps = 0;
            LapsPerRace = 5;
            LapsCompleted = 0;
            RacesCompleted = 0;
            TotalPlannedRaces = 0;
            BatchStartRealtimeS = 0f;
            ArchiveRowsAtStart = 0;
        }

        public static string ArchiveDirPath =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs", "encounters_archive"));

        public static int CountArchivedEncounterRows()
        {
            string dir = ArchiveDirPath;
            if (!Directory.Exists(dir)) return 0;
            int total = 0;
            try
            {
                foreach (string file in Directory.GetFiles(dir, "*.csv"))
                {
                    int lines = 0;
                    using (var sr = new StreamReader(file))
                        while (sr.ReadLine() != null) lines++;
                    if (lines > 1) total += lines - 1;
                }
            }
            catch (IOException) { }
            return total;
        }

        public static int PlanRaceCount(int totalLaps, int lapsPerRace)
        {
            int tl = Mathf.Max(1, totalLaps);
            int lpr = Mathf.Clamp(lapsPerRace, 1, tl);
            return (tl + lpr - 1) / lpr;
        }

        public static int LapsForRace(int totalLaps, int lapsCompleted, int lapsPerRace) =>
            Mathf.Clamp(totalLaps - lapsCompleted, 1, Mathf.Max(1, lapsPerRace));

        public static int PickDifficultyIndex(int raceIndex, bool rotate, int fixedIndex) =>
            rotate ? RotatingDifficulties[Mathf.Abs(raceIndex) % RotatingDifficulties.Length]
                   : Mathf.Clamp(fixedIndex, 0, RaceSettings.DifficultyValues.Length - 1);

        public static TacticalVariant PickVariant(int raceIndex, DuelCollectionMode mode) => mode switch
        {
            DuelCollectionMode.NeuralOnly => TacticalVariant.ActionConditionedNeural,
            DuelCollectionMode.AlternateTemplateAndNeural => (raceIndex % 2 == 0) ? TacticalVariant.ActionConditionedTemplate : TacticalVariant.ActionConditionedNeural,
            _ => TacticalVariant.ActionConditionedTemplate,
        };

        /// <summary>
        /// Called by GameModeManager before creating AIGrid/RaceManager on scene load.
        /// Consumes a fresh Editor request or continues an active multi-race batch.
        /// </summary>
        public static bool PrepareSceneLoad()
        {
            if (!IsRunning)
            {
                if (!ConsumeEditorRequest(out int totalLaps, out int lapsPerRace, out DuelCollectionMode mode,
                                          out bool rotateDiff, out int fixedDiffIdx, out float timeScale))
                    return false;

                IsRunning = true;
                TotalTargetLaps = Mathf.Max(1, totalLaps);
                LapsPerRace = Mathf.Clamp(lapsPerRace, 1, TotalTargetLaps);
                TotalPlannedRaces = PlanRaceCount(TotalTargetLaps, LapsPerRace);
                LapsCompleted = 0;
                RacesCompleted = 0;
                CollectionMode = mode;
                RotateDifficulties = rotateDiff;
                FixedDifficultyIndex = Mathf.Clamp(fixedDiffIdx, 0, RaceSettings.DifficultyValues.Length - 1);
                TargetTimeScale = Mathf.Clamp(timeScale, 1f, 4f);
                BatchStartRealtimeS = Time.realtimeSinceStartup;
                ArchiveRowsAtStart = CountArchivedEncounterRows();
                Debug.Log($"[DuelCollector] started: {TotalTargetLaps} laps ({TotalPlannedRaces} x {LapsPerRace}-lap races), mode={CollectionMode}, rotateDiff={RotateDifficulties}, speed={TargetTimeScale:F1}x");
            }

            int nextLaps = LapsForRace(TotalTargetLaps, LapsCompleted, LapsPerRace);
            RaceSettings.HumanPlayer = false;
            RaceSettings.Opponents = RaceSettings.MaxOpponents;
            RaceSettings.Ghost = false;
            RaceSettings.Laps = nextLaps;
            RaceSettings.DifficultyIndex = PickDifficultyIndex(RacesCompleted, RotateDifficulties, FixedDifficultyIndex);
            RaceSettings.TacticalMode = PickVariant(RacesCompleted, CollectionMode);
            RaceSettings.SkipMenu = true;
            return true;
        }

        public static TacticalDuelCollector Attach(RaceManager race)
        {
            var go = new GameObject("TacticalDuelCollector");
            var col = go.AddComponent<TacticalDuelCollector>();
            col.Bind(race);
            return col;
        }

        public static void RequestStop()
        {
            if (!IsRunning) return;
            IsRunning = false;
            Time.timeScale = 1f;
            Debug.Log($"[DuelCollector] stopped by user at {LapsCompleted}/{TotalTargetLaps} laps ({RacesCompleted} races). Archived encounters: {CountArchivedEncounterRows()}.");
        }

        private void Bind(RaceManager race)
        {
            _race = race;
            _raceStartSimTime = Time.time;
            // Generous timeout (100 s sim-time per lap + 60 s buffer) so a stuck car can never stall overnight collection.
            _maxRaceSimDurationS = RaceSettings.Laps * 100f + 60f;
            Time.timeScale = TargetTimeScale;
            Debug.Log($"[DuelCollector] Race {CurrentRaceNumber}/{TotalPlannedRaces} starting: {RaceSettings.Laps} laps, " +
                      $"diff={RaceSettings.DifficultyNames[RaceSettings.DifficultyIndex]} ({RaceSettings.Difficulty:F2}), mode={RaceSettings.TacticalMode}");
        }

        private void Update()
        {
            if (!IsRunning || _race == null || _handledFinish) return;
            if (!Mathf.Approximately(Time.timeScale, TargetTimeScale)) Time.timeScale = TargetTimeScale;

            bool timedOut = _race.Phase == RacePhase.Racing && (Time.time - _raceStartSimTime) > _maxRaceSimDurationS;
            if (_race.Phase != RacePhase.Finished && !timedOut) return;

            _handledFinish = true;
            if (timedOut) Debug.LogWarning($"[DuelCollector] Race {CurrentRaceNumber} timed out after {_maxRaceSimDurationS:F0}s sim time; advancing to next race.");

            LapsCompleted += RaceSettings.Laps;
            RacesCompleted++;
            int collectedNow = Mathf.Max(0, CountArchivedEncounterRows() - ArchiveRowsAtStart);
            float elapsedMin = (Time.realtimeSinceStartup - BatchStartRealtimeS) / 60f;

            if (LapsCompleted < TotalTargetLaps)
            {
                Debug.Log($"[DuelCollector] Race {RacesCompleted}/{TotalPlannedRaces} finished ({LapsCompleted}/{TotalTargetLaps} laps, +{collectedNow} encounters in {elapsedMin:F1} min). Loading next race...");
                _reloadingNextRace = true;
                GameModeManager.ReloadScene();
            }
            else
            {
                FinishBatch(collectedNow, elapsedMin);
            }
        }

        private void FinishBatch(int collectedNow, float elapsedMin)
        {
            IsRunning = false;
            Time.timeScale = 1f;
            int totalArchive = CountArchivedEncounterRows();
            Debug.Log($"[DuelCollector] COMPLETE! {LapsCompleted} laps across {RacesCompleted} races in {elapsedMin:F1} min. " +
                      $"New encounters: +{collectedNow} (total archived: {totalArchive}). Next: run `python -m training.release_gate`.");
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#endif
        }

        private void OnGUI()
        {
            if (!IsRunning) return;
            int liveLaps = LapsCompleted;
            if (_race != null && _race.Standings != null && _race.Standings.Count > 0)
                liveLaps += Mathf.Min(RaceSettings.Laps, _race.Standings[0].Progress.Laps);

            float elapsedS = Mathf.Max(1f, Time.realtimeSinceStartup - BatchStartRealtimeS);
            float etaMin = liveLaps > 0 ? (elapsedS / liveLaps) * Mathf.Max(0, TotalTargetLaps - liveLaps) / 60f : 0f;

            GUILayout.BeginArea(new Rect(Screen.width * 0.5f - 280f, 10f, 560f, 54f), GUI.skin.box);
            GUILayout.BeginHorizontal();
            GUILayout.Label(
                $"AUTO DUEL COLLECTOR  |  Race {CurrentRaceNumber}/{TotalPlannedRaces}  |  Laps {liveLaps}/{TotalTargetLaps}  |  " +
                $"{RaceSettings.TacticalMode}  |  {RaceSettings.DifficultyNames[RaceSettings.DifficultyIndex]}  |  {TargetTimeScale:F1}x" +
                (liveLaps > 0 ? $"  |  ETA ~{etaMin:F1}m" : ""),
                GUILayout.ExpandWidth(true));
            if (GUILayout.Button("Stop", GUILayout.Width(58f)))
            {
                RequestStop();
#if UNITY_EDITOR
                UnityEditor.EditorApplication.isPlaying = false;
#endif
            }
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        private void OnDestroy()
        {
            if (!_reloadingNextRace)
            {
                Time.timeScale = 1f;
                if (IsRunning)
                {
                    IsRunning = false;
                    Debug.Log($"[DuelCollector] ended at {LapsCompleted}/{TotalTargetLaps} laps ({RacesCompleted} races). Archived encounters: {CountArchivedEncounterRows()}.");
                }
            }
        }

        private static bool ConsumeEditorRequest(
            out int totalLaps,
            out int lapsPerRace,
            out DuelCollectionMode mode,
            out bool rotateDiff,
            out int fixedDiffIdx,
            out float timeScale)
        {
            totalLaps = 100;
            lapsPerRace = 5;
            mode = DuelCollectionMode.TemplateOnly;
            rotateDiff = true;
            fixedDiffIdx = 3;
            timeScale = 3f;
#if UNITY_EDITOR
            bool requested = UnityEditor.SessionState.GetBool(RequestKey, false);
            UnityEditor.SessionState.EraseBool(RequestKey);
            if (!requested) return false;
            totalLaps = UnityEditor.SessionState.GetInt(TotalLapsKey, 100);
            lapsPerRace = UnityEditor.SessionState.GetInt(LapsPerRaceKey, 5);
            mode = (DuelCollectionMode)UnityEditor.SessionState.GetInt(ModeKey, (int)DuelCollectionMode.TemplateOnly);
            rotateDiff = UnityEditor.SessionState.GetBool(RotateDiffKey, true);
            fixedDiffIdx = UnityEditor.SessionState.GetInt(FixedDiffIdxKey, 3);
            timeScale = UnityEditor.SessionState.GetFloat(TimeScaleKey, 3f);
            return true;
#else
            return false;
#endif
        }
    }
}
