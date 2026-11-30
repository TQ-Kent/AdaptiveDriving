using UnityEditor;
using UnityEngine;
public static class HanoiPits
{
    public static string Run()
    {
        var pit = Object.FindAnyObjectByType<F1Racing.Track.PitComplexBuilder>();
        pit.placeOnRightSideOfStraight = true;
        EditorUtility.SetDirty(pit);
        return EditorApplication.ExecuteMenuItem("Tools/Track/Rebuild Track (track, scenery, pit)") ? "rebuilt" : "menu failed";
    }
}
