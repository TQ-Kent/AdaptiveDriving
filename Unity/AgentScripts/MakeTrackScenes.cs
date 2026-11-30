using System.Collections.Generic;
using F1Racing.Track;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class MakeTrackScenes
{
    public static string Run()
    {
        const string monza = "Assets/Scenes/F1CircuitScene.unity";
        var log = new System.Text.StringBuilder();
        foreach (var (layout, theme, subdiv) in new[] { (TrackLayout.Hanoi, CircuitTheme.TwilightMarina, 6), (TrackLayout.Oval, CircuitTheme.Parkland, 12) })
        {
            string path = $"Assets/Scenes/{TrackLayouts.Get(layout).Scene}.unity";
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null && !AssetDatabase.CopyAsset(monza, path)) return "copy failed " + path;
            EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
            var track = Object.FindAnyObjectByType<F1TrackGenerator>();
            track.layout = layout;
            track.subdivisionsPerSegment = subdiv;
            EditorUtility.SetDirty(track);
            var scenery = Object.FindAnyObjectByType<CircuitSceneryPopulator>();
            if (scenery != null) { scenery.circuitTheme = theme; EditorUtility.SetDirty(scenery); }
            bool ran = EditorApplication.ExecuteMenuItem("Tools/Track/Rebuild Track (track, scenery, pit)");
            log.Append($"{layout}: rebuild={ran} len={track.Spline.TotalLength:F0} samples={track.Spline.Samples.Count}\n");
        }
        var scenes = new List<EditorBuildSettingsScene>(EditorBuildSettings.scenes);
        foreach (TrackLayoutData d in TrackLayouts.All)
        {
            string p = $"Assets/Scenes/{d.Scene}.unity";
            if (!scenes.Exists(s => s.path == p)) scenes.Add(new EditorBuildSettingsScene(p, true));
        }
        EditorBuildSettings.scenes = scenes.ToArray();
        foreach (var s in EditorBuildSettings.scenes) log.Append("build: ").Append(s.path).Append('\n');
        EditorSceneManager.OpenScene(monza, OpenSceneMode.Single);
        return log.ToString();
    }
}
