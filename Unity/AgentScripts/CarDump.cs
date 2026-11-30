using System.Text;
using UnityEngine;
public static class CarDump
{
    public static string Run()
    {
        var sb = new StringBuilder();
        foreach (var car in Object.FindObjectsByType<F1Racing.Vehicle.F1CarController>(FindObjectsInactive.Include))
        {
            sb.Append("== ").Append(car.name).Append('\n');
            Dump(car.transform, 0, sb);
            if (sb.Length > 9000) break;
        }
        return sb.ToString();
    }
    static void Dump(Transform t, int d, StringBuilder sb)
    {
        sb.Append(new string(' ', d * 2)).Append(t.name);
        var mf = t.GetComponent<MeshFilter>(); var mr = t.GetComponent<MeshRenderer>();
        if (mf != null && mf.sharedMesh != null) sb.Append(" mesh=").Append(mf.sharedMesh.name);
        if (mr != null && mr.sharedMaterial != null) sb.Append(" mat=").Append(mr.sharedMaterial.name);
        foreach (var c in t.GetComponents<Collider>()) sb.Append(" [").Append(c.GetType().Name).Append(c.enabled ? "" : " off").Append(']');
        sb.Append(" lp=").Append(t.localPosition.ToString("F2")).Append(" ls=").Append(t.localScale.ToString("F2")).Append('\n');
        foreach (Transform c in t) Dump(c, d + 1, sb);
    }
}
