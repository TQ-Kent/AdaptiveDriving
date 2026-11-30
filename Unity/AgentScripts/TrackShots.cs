using UnityEditor.SceneManagement;
using UnityEngine;

public static class TrackShots
{
    public static string Open(string scene) { EditorSceneManager.OpenScene($"Assets/Scenes/{scene}.unity"); return scene; }

    public static string SelfCheck()
    {
        try { SeamSelfCheck.Run(); return "all checks passed"; }
        catch (System.Exception e) { return e.Message; }
    }

    public static string TopDown(float height)
    {
        var t = Object.FindAnyObjectByType<F1Racing.Track.F1TrackGenerator>();
        Vector3 c = Vector3.zero;
        foreach (var s in t.Spline.Samples) c += s.Position;
        c /= t.Spline.Samples.Count;
        var go = GameObject.Find("ShotCam");
        if (go == null) go = new GameObject("ShotCam");
        go.hideFlags = HideFlags.DontSave;
        var cam = go.GetComponent<Camera>();
        if (cam == null) cam = go.AddComponent<Camera>();
        cam.fieldOfView = 50f;
        cam.farClipPlane = 5000f;
        go.transform.position = c + new Vector3(0f, height, -height * 0.35f);
        go.transform.LookAt(c);
        return c.ToString();
    }

    public static string Remove() { var g = GameObject.Find("ShotCam"); if (g) Object.DestroyImmediate(g); return "ok"; }
}
