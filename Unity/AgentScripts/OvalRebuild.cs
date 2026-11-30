using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
public static class OvalRebuild
{
    public static string Run()
    {
        EditorSceneManager.OpenScene("Assets/Scenes/OvalCircuitScene.unity");
        var t = Object.FindAnyObjectByType<F1Racing.Track.F1TrackGenerator>();
        t.subdivisionsPerSegment = 6;
        EditorUtility.SetDirty(t);
        bool ok = EditorApplication.ExecuteMenuItem("Tools/Track/Rebuild Track (track, scenery, pit)");
        return $"rebuilt={ok} len={t.Spline.TotalLength:F1} samples={t.Spline.Samples.Count}";
    }
}
