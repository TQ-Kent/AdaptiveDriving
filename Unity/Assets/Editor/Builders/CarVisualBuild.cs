using System;
using System.Collections.Generic;
using F1Racing.Vehicle;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace F1Racing.EditorTools
{
    /// <summary>
    /// Tools > Car > Upgrade Car Visuals: swaps the primitive cubes/cylinders of every car in the open scene for shaped
    /// bodywork (lofted tub, nose and sidepods, profiled wings, rounded tyres). Only MeshFilter.sharedMesh changes:
    /// transforms, colliders, materials, names and the controller's references stay exactly as they were, so physics
    /// (inertia from the 5 chassis BoxColliders) and liveries/Fun mode are untouched. Each mesh is authored in its part's
    /// unit space (cube: -0.5..0.5, cylinder: radius 0.5, height -1..1) and the part's existing scale stretches it.
    /// </summary>
    public static class CarVisualBuild
    {
        private const string Folder = "Assets/Models/CarParts";

        [MenuItem("Tools/Car/Upgrade Car Visuals")]
        public static void Run()
        {
            Dictionary<string, Mesh> meshes = BuildMeshes();
            int swapped = 0;
            foreach (F1CarController car in UnityEngine.Object.FindObjectsByType<F1CarController>(FindObjectsInactive.Include))
                foreach (MeshFilter mf in car.GetComponentsInChildren<MeshFilter>(true))
                    if (meshes.TryGetValue(mf.name, out Mesh m) && mf.sharedMesh != m)
                    {
                        Undo.RecordObject(mf, "Upgrade car visuals");
                        mf.sharedMesh = m;
                        swapped++;
                    }
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
            EditorSceneManager.SaveOpenScenes();
            Debug.Log($"[CarVisualBuild] swapped {swapped} part meshes");
        }

        private static Dictionary<string, Mesh> BuildMeshes()
        {
            if (!AssetDatabase.IsValidFolder("Assets/Models")) AssetDatabase.CreateFolder("Assets", "Models");
            if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets/Models", "CarParts");

            // Loft sections: (z, centre y, half width, half height, superellipse exponent), all in unit-cube space.
            Mesh tub = Save("Monocoque", Loft(new[]
            {
                S(-0.50f, -0.05f, 0.36f, 0.40f, 3f), S(-0.30f, 0f, 0.48f, 0.48f, 4f), S(0.10f, 0f, 0.50f, 0.50f, 4f),
                S(0.30f, -0.03f, 0.45f, 0.46f, 3.5f), S(0.50f, -0.10f, 0.36f, 0.36f, 3f),
            }));
            Mesh nose = Save("Nosecone", Loft(new[]
            {
                S(-0.50f, 0.05f, 0.50f, 0.48f, 3f), S(-0.10f, 0f, 0.44f, 0.42f, 2.6f), S(0.30f, -0.12f, 0.34f, 0.30f, 2.4f),
                S(0.48f, -0.22f, 0.20f, 0.17f, 2.2f), S(0.50f, -0.24f, 0.05f, 0.05f, 2f),
            }));
            // Sidepod: full inlet at the front (+z), undercut and tapering to a low narrow exit ("coke bottle").
            Mesh pod = Save("Sidepod", Loft(new[]
            {
                S(-0.50f, -0.30f, 0.16f, 0.16f, 2.5f), S(-0.20f, -0.12f, 0.34f, 0.34f, 3f), S(0.20f, 0.02f, 0.48f, 0.46f, 3.5f),
                S(0.44f, 0.04f, 0.50f, 0.46f, 4f), S(0.50f, 0.04f, 0.46f, 0.40f, 4f),
            }));
            Mesh cover = Save("EngineCover", Loft(new[]
            {
                S(-0.50f, -0.40f, 0.10f, 0.08f, 2.4f), S(-0.20f, -0.22f, 0.30f, 0.26f, 2.6f), S(0.20f, 0.05f, 0.46f, 0.45f, 2.6f),
                S(0.42f, 0.08f, 0.48f, 0.42f, 2.8f), S(0.50f, 0.04f, 0.40f, 0.36f, 3f),
            }));
            Mesh wing = Save("Wing", Airfoil(0.06f));
            Mesh flap = Save("WingFlap", Airfoil(0.04f));
            Mesh tube = Save("HaloTube", Loft(new[] { S(-0.5f, 0f, 0.5f, 0.5f, 2f), S(0.5f, 0f, 0.5f, 0.5f, 2f) }, 16));
            Mesh tyre = Save("Tyre", Revolve(TyreProfile()));
            Mesh rim = Save("Rim", Revolve(new[]
            {
                new Vector2(0f, 0.62f), new Vector2(0.10f, 0.62f), new Vector2(0.36f, 0.78f), new Vector2(0.44f, 1f), new Vector2(0.5f, 1f),
                new Vector2(0.5f, -1f), new Vector2(0.44f, -1f), new Vector2(0.36f, -0.78f), new Vector2(0.10f, -0.62f), new Vector2(0f, -0.62f),
            }));
            AssetDatabase.SaveAssets();

            return new Dictionary<string, Mesh>
            {
                ["Monocoque"] = tub, ["Nosecone"] = nose, ["Sidepod_Left"] = pod, ["Sidepod_Right"] = pod, ["EngineCover"] = cover,
                ["FrontWing_Main"] = wing, ["RearWing_MainPlane"] = wing, ["DRS_UpperFlap"] = flap,
                ["Halo_Left"] = tube, ["Halo_Right"] = tube, ["Tire"] = tyre, ["Rim"] = rim,
            };
        }

        private static Mesh Save(string name, Mesh mesh)
        {
            string path = $"{Folder}/{name}.asset";
            mesh.name = name;
            Mesh existing = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (existing == null) { AssetDatabase.CreateAsset(mesh, path); return mesh; }
            EditorUtility.CopySerialized(mesh, existing); // keep the GUID so scene references survive a rebuild
            existing.name = name;
            return existing;
        }

        private struct Section { public float Z, Y, W, H, N; }
        private static Section S(float z, float y, float w, float h, float n) => new Section { Z = z, Y = y, W = w, H = h, N = n };

        /// <summary>Superellipse cross-sections swept along +z, smooth around and along, capped at both ends.</summary>
        private static Mesh Loft(Section[] sections, int around = 24)
        {
            var rings = new List<Vector3[]>();
            foreach (Section s in sections)
            {
                var ring = new Vector3[around];
                for (int i = 0; i < around; i++)
                {
                    float a = i * Mathf.PI * 2f / around, c = Mathf.Cos(a), sn = Mathf.Sin(a);
                    float e = 2f / s.N;
                    ring[i] = new Vector3(s.W * Mathf.Sign(c) * Mathf.Pow(Mathf.Abs(c), e), s.Y + s.H * Mathf.Sign(sn) * Mathf.Pow(Mathf.Abs(sn), e), s.Z);
                }
                rings.Add(ring);
            }
            return Sweep(rings, hardAlong: false, axis: 2);
        }

        /// <summary>A cambered airfoil (leading edge at +z) in the y-z plane, extruded across x from -0.5 to 0.5.</summary>
        private static Mesh Airfoil(float camber)
        {
            const int half = 14;
            var profile = new List<Vector2>(); // (z, y)
            for (int k = 0; k <= half; k++) Profile(k, 1f);       // upper surface, trailing -> leading
            for (int k = half - 1; k >= 1; k--) Profile(k, -1f);  // lower surface, leading -> trailing
            void Profile(int k, float side)
            {
                float x = 1f - Mathf.Cos(k / (float)half * Mathf.PI * 0.5f); // 0 at trailing edge, 1 at leading edge, dense near the nose
                float t = 1f - x; // chord position from the leading edge
                float thick = 5f * 0.18f * (0.2969f * Mathf.Sqrt(t) - 0.126f * t - 0.3516f * t * t + 0.2843f * t * t * t - 0.1036f * t * t * t * t);
                float camberY = camber * 4f * t * (1f - t);
                profile.Add(new Vector2(x - 0.5f, (camberY + side * thick) / (0.18f * 1.1f) * 0.5f));
            }
            var rings = new List<Vector3[]>();
            foreach (float xs in new[] { -0.5f, 0.5f })
            {
                var ring = new Vector3[profile.Count];
                for (int i = 0; i < profile.Count; i++) ring[i] = new Vector3(xs, profile[i].y, profile[i].x);
                rings.Add(ring);
            }
            return Sweep(rings, hardAlong: false, axis: 0);
        }

        /// <summary>Rounded tyre in cylinder space: tread at r=0.5, shoulders rounded, hole hidden by the rim.</summary>
        private static Vector2[] TyreProfile()
        {
            var p = new List<Vector2> { new Vector2(0.30f, 1f) };
            const float rr = 0.09f, ry = 0.40f; // corner radii (radial, axial) in unit space: about 6 cm in world
            for (int k = 0; k <= 6; k++) { float a = k / 6f * Mathf.PI * 0.5f; p.Add(new Vector2(0.5f - rr + rr * Mathf.Sin(a), 1f - ry + ry * Mathf.Cos(a))); }
            for (int k = 0; k <= 6; k++) { float a = k / 6f * Mathf.PI * 0.5f; p.Add(new Vector2(0.5f - rr + rr * Mathf.Cos(a), -1f + ry - ry * Mathf.Sin(a))); }
            p.Add(new Vector2(0.30f, -1f));
            return p.ToArray();
        }

        /// <summary>Profile (r, y) revolved about the y axis; flat bands along the profile keep the rim edges crisp.</summary>
        private static Mesh Revolve(Vector2[] profile, int around = 32)
        {
            var rings = new List<Vector3[]>();
            foreach (Vector2 p in profile)
            {
                var ring = new Vector3[around];
                for (int i = 0; i < around; i++)
                {
                    float a = i * Mathf.PI * 2f / around;
                    ring[i] = new Vector3(p.x * Mathf.Cos(a), p.y, p.x * Mathf.Sin(a));
                }
                rings.Add(ring);
            }
            return Sweep(rings, hardAlong: true, axis: 1, caps: false);
        }

        /// <summary>
        /// Joins consecutive rings into a closed surface. Every band is wound the same way, so one test decides the
        /// winding: summed over the side walls, normals must point away from the sweep axis.
        /// </summary>
        private static Mesh Sweep(List<Vector3[]> rings, bool hardAlong, int axis, bool caps = true)
        {
            var v = new List<Vector3>();
            var tris = new List<int>();
            int n = rings[0].Length;
            int[] RingAt(int r)
            {
                var idx = new int[n];
                for (int i = 0; i < n; i++) { idx[i] = v.Count; v.Add(rings[r][i]); }
                return idx;
            }
            int[] prev = RingAt(0);
            for (int r = 1; r < rings.Count; r++)
            {
                int[] a = prev, b = RingAt(r);
                var band = new List<int>();
                for (int i = 0; i < n; i++)
                {
                    int j = (i + 1) % n;
                    band.AddRange(new[] { a[i], b[i], b[j], a[i], b[j], a[j] });
                }
                tris.AddRange(band);
                prev = hardAlong && r < rings.Count - 1 ? RingAt(r) : b;
            }
            if (OutwardScore(tris, v, axis) < 0f)
                for (int t = 0; t < tris.Count; t += 3) (tris[t + 1], tris[t + 2]) = (tris[t + 2], tris[t + 1]);
            if (caps)
            {
                Cap(rings[0], -1f);
                Cap(rings[rings.Count - 1], 1f);
            }
            void Cap(Vector3[] ring, float outward)
            {
                Vector3 c = Vector3.zero;
                foreach (Vector3 p in ring) c += p;
                c /= ring.Length;
                int ci = v.Count;
                v.Add(c);
                int start = v.Count;
                v.AddRange(ring);
                Vector3 dir = axis == 0 ? Vector3.right : Vector3.forward;
                for (int i = 0; i < n; i++)
                {
                    int x = start + i, y = start + (i + 1) % n;
                    bool facesOut = Vector3.Dot(Vector3.Cross(v[x] - c, v[y] - c), dir * outward) > 0f;
                    tris.AddRange(facesOut ? new[] { ci, x, y } : new[] { ci, y, x });
                }
            }

            var mesh = new Mesh { name = "CarPart" };
            mesh.SetVertices(v);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>Sum of (face normal . offset from the sweep axis): positive when the side walls face outward.</summary>
        private static float OutwardScore(List<int> tris, List<Vector3> v, int axis)
        {
            Vector3 mean = Vector3.zero;
            foreach (Vector3 p in v) mean += p;
            mean /= v.Count;
            float score = 0f;
            for (int t = 0; t < tris.Count; t += 3)
            {
                Vector3 p0 = v[tris[t]], p1 = v[tris[t + 1]], p2 = v[tris[t + 2]];
                Vector3 centre = (p0 + p1 + p2) / 3f, onAxis = mean;
                onAxis[axis] = centre[axis];
                score += Vector3.Dot(Vector3.Cross(p1 - p0, p2 - p0), centre - onAxis);
            }
            return score;
        }
    }
}
