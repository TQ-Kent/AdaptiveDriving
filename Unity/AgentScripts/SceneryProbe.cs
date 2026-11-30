using System.Linq;
using UnityEngine;
public static class SceneryProbe
{
    // Scenery/pit renderers whose oriented ground footprint comes inside the barrier line of any part of the track.
    public static string Run()
    {
        var t = Object.FindAnyObjectByType<F1Racing.Track.F1TrackGenerator>();
        float barrier = t.trackWidth * 0.5f + t.barrierOffset;
        var roots = new Component[] { Object.FindAnyObjectByType<F1Racing.Track.CircuitSceneryPopulator>(), Object.FindAnyObjectByType<F1Racing.Track.PitComplexBuilder>() };
        var samples = t.Spline.Samples;
        var bad = new System.Collections.Generic.List<string>();
        int n = 0;
        foreach (var root in roots.Where(r => r != null))
            foreach (var r in root.GetComponentsInChildren<MeshRenderer>())
            {
                n++;
                if (r.bounds.min.y > 6f) continue; // overhead parts can span the track
                Bounds lb = r.localBounds;
                float worst = 1e9f, at = 0f;
                for (int u = 0; u <= 8; u++)
                    for (int v = 0; v <= 8; v++)
                    {
                        Vector3 lp = new Vector3(Mathf.Lerp(lb.min.x, lb.max.x, u / 8f), lb.center.y, Mathf.Lerp(lb.min.z, lb.max.z, v / 8f));
                        Vector3 w = r.transform.TransformPoint(lp);
                        for (int i = 0; i < samples.Count; i += 2)
                        {
                            float d = Vector2.Distance(new Vector2(w.x, w.z), new Vector2(samples[i].Position.x, samples[i].Position.z));
                            if (d < worst) { worst = d; at = samples[i].Distance; }
                        }
                    }
                bool pitLane = root is F1Racing.Track.PitComplexBuilder;
                if (worst < (pitLane ? barrier - 2f : barrier)) bad.Add($"{r.name} {worst:F1}m @{at:F0}");
            }
        return $"{n} renderers, {bad.Count} inside the barrier line: " + string.Join("; ", bad.Take(12));
    }
}
