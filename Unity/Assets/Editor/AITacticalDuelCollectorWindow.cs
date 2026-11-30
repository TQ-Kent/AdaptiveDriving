using System.IO;
using F1Racing.AI;
using F1Racing.Race;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Editor tool &amp; 1-click menu for automated multi-race tactical duel collection (e.g. 100 laps = 20 x 5-lap races).
/// Menu: Tools > AI > Run Tactical Duel Collection (100 Laps)  or  Tools > AI > Tactical Duel Collector...
/// </summary>
public class AITacticalDuelCollectorWindow : EditorWindow
{
    private int _totalLaps = 100;
    private int _lapsPerRace = 5;
    private DuelCollectionMode _mode = DuelCollectionMode.TemplateOnly;
    private bool _rotateDifficulties = true;
    private int _fixedDifficultyIndex = 3;
    private float _timeScale = 3f;
    private bool _clearArchiveFirst = false;

    [MenuItem("Tools/AI/Run Tactical Duel Collection (100 Laps)")]
    public static void RunQuick100Laps()
    {
        StartCollection(
            totalLaps: 100,
            lapsPerRace: 5,
            mode: DuelCollectionMode.TemplateOnly,
            rotateDiff: true,
            fixedDiffIdx: 3,
            timeScale: 3f,
            clearArchiveFirst: false);
    }

    [MenuItem("Tools/AI/Tactical Duel Collector...")]
    public static void OpenWindow()
    {
        var win = GetWindow<AITacticalDuelCollectorWindow>("Tactical Duel Collector");
        win.minSize = new Vector2(360f, 310f);
        win.Show();
    }

    private static void StartCollection(
        int totalLaps,
        int lapsPerRace,
        DuelCollectionMode mode,
        bool rotateDiff,
        int fixedDiffIdx,
        float timeScale,
        bool clearArchiveFirst)
    {
        if (EditorApplication.isPlaying)
        {
            Debug.LogWarning("[DuelCollector] stop Play Mode first, then start duel collection.");
            return;
        }

        if (clearArchiveFirst)
        {
            string dir = TacticalDuelCollector.ArchiveDirPath;
            if (Directory.Exists(dir))
            {
                int deleted = 0;
                foreach (string f in Directory.GetFiles(dir, "*.csv"))
                {
                    File.Delete(f);
                    deleted++;
                }
                Debug.Log($"[DuelCollector] cleared {deleted} old archive CSV files in {dir}");
            }
        }

        SessionState.SetBool(TacticalDuelCollector.RequestKey, true);
        SessionState.SetInt(TacticalDuelCollector.TotalLapsKey, Mathf.Max(1, totalLaps));
        SessionState.SetInt(TacticalDuelCollector.LapsPerRaceKey, Mathf.Clamp(lapsPerRace, 1, Mathf.Max(1, totalLaps)));
        SessionState.SetInt(TacticalDuelCollector.ModeKey, (int)mode);
        SessionState.SetBool(TacticalDuelCollector.RotateDiffKey, rotateDiff);
        SessionState.SetInt(TacticalDuelCollector.FixedDiffIdxKey, fixedDiffIdx);
        SessionState.SetFloat(TacticalDuelCollector.TimeScaleKey, Mathf.Clamp(timeScale, 1f, 4f));
        EditorApplication.EnterPlaymode();
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField("Automated AI-vs-AI Tactical Duel Collector", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox(
            "Runs back-to-back 22-car AI-vs-AI races automatically and archives every duel into Unity/Logs/encounters_archive/.\n" +
            "Using 5-lap races keeps the pack tightly bunched for continuous DRS & corner battles across all 100 laps.",
            MessageType.Info);

        EditorGUILayout.Space(4f);
        using (new EditorGUI.DisabledScope(EditorApplication.isPlaying))
        {
            _totalLaps = Mathf.Max(1, EditorGUILayout.IntField("Total Target Laps", _totalLaps));
            _lapsPerRace = Mathf.Clamp(EditorGUILayout.IntField("Laps Per Race", _lapsPerRace), 1, _totalLaps);
            int races = TacticalDuelCollector.PlanRaceCount(_totalLaps, _lapsPerRace);
            EditorGUILayout.LabelField("Planned Schedule", $"{races} race(s) totaling {_totalLaps} laps");

            _mode = (DuelCollectionMode)EditorGUILayout.EnumPopup("Tactical Mode", _mode);
            _rotateDifficulties = EditorGUILayout.Toggle("Rotate Normal / Hard / Expert", _rotateDifficulties);
            if (!_rotateDifficulties)
                _fixedDifficultyIndex = EditorGUILayout.Popup("Difficulty", _fixedDifficultyIndex, RaceSettings.DifficultyNames);
            _timeScale = EditorGUILayout.Slider("Simulation Speed (x)", _timeScale, 1f, 4f);
            _clearArchiveFirst = EditorGUILayout.Toggle("Clear Old Archive First", _clearArchiveFirst);
        }

        EditorGUILayout.Space(8f);
        EditorGUILayout.LabelField("Current Archived Duels", $"{TacticalDuelCollector.CountArchivedEncounterRows()} rows");

        if (TacticalDuelCollector.IsRunning)
        {
            float prog = TacticalDuelCollector.TotalTargetLaps > 0
                ? (float)TacticalDuelCollector.LapsCompleted / TacticalDuelCollector.TotalTargetLaps
                : 0f;
            Rect r = EditorGUILayout.GetControlRect(false, 20f);
            EditorGUI.ProgressBar(r, prog,
                $"Race {TacticalDuelCollector.CurrentRaceNumber}/{TacticalDuelCollector.TotalPlannedRaces}  ({TacticalDuelCollector.LapsCompleted}/{TacticalDuelCollector.TotalTargetLaps} laps)");

            if (GUILayout.Button("Stop Collection", GUILayout.Height(28f)))
            {
                TacticalDuelCollector.RequestStop();
                EditorApplication.isPlaying = false;
            }
        }
        else
        {
            if (GUILayout.Button($"Start Collection ({_totalLaps} Laps)", GUILayout.Height(30f)))
            {
                StartCollection(_totalLaps, _lapsPerRace, _mode, _rotateDifficulties, _fixedDifficultyIndex, _timeScale, _clearArchiveFirst);
            }
        }
    }

    private void OnInspectorUpdate()
    {
        if (TacticalDuelCollector.IsRunning) Repaint();
    }
}
