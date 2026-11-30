using UnityEngine;
public static class PitProbe
{
    // Shortest distance from any pit-complex renderer bound corner to the track centre line, excluding the main straight near the line.
    public static string Run()
    {
        var t = Object.FindAnyObjectByType<F1Racing.Track.F1TrackGenerator>();
        var pit = Object.FindAnyObjectByType<F1Racing.Track.PitComplexBuilder>();
        float start = F1Racing.Track.F1TrackGenerator.StartLineDistance, L = t.Spline.TotalLength, worst = 1e9f; string where = "";
        foreach (var r in pit.GetComponentsInChildren<Renderer>())
        {
            Bounds b = r.bounds;
            foreach (var s in t.Spline.Samples)
            {
                float arc = Mathf.Abs(s.Distance - start); arc = Mathf.Min(arc, L - arc);
                if (arc < 260f) continue; // the straight the pits face
                Vector3 p = b.ClosestPoint(new Vector3(s.Position.x, b.center.y, s.Position.z));
                float d = Vector2.Distance(new Vector2(p.x, p.z), new Vector2(s.Position.x, s.Position.z));
                if (d < worst) { worst = d; where = r.name + " @" + s.Distance.ToString("F0"); }
            }
        }
        return $"pit side right={pit.placeOnRightSideOfStraight} closest other track centre {worst:F1} m ({where}); barrier at {t.trackWidth * 0.5f + t.barrierOffset + t.barrierThickness:F1} m";
    }
}
