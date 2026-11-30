using System.Collections.Generic;
using F1Racing.Track;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>
    /// D05 data: a smooth racing line, stored as a lateral offset from the centre line every <see cref="SpacingM"/>.
    /// Built once per track: it minimises the bending energy (sum of curvature^2 * ds) of the line inside the
    /// usable width, by trying smooth Gaussian bumps from wide to narrow (single-point moves only make kinks).
    /// Wider radius means the same grip gives a higher corner speed, which is how the player is faster than a
    /// centre-line driver. Same physics for everyone; this only changes where the AI aims.
    /// </summary>
    public sealed class RacingLine
    {
        public const float SpacingM = 5f;
        private static readonly int[] Scales = { 12, 6, 3, 1 };
        private const int PassesPerScale = 25;

        private readonly float[] _offset, _distance, _curvature;
        private readonly Vector2[] _centre, _right;
        private readonly float _length;
        private const int LaneSmoothPoints = 4; // +-4 points (+-20 m): the edge clamp leaves no curvature spike

        /// <summary>Spline distance of each line point.</summary>
        public IReadOnlyList<float> Distances => _distance;
        /// <summary>Signed curvature (1/m) of the line itself, same sign rule as the spline (positive turns right).</summary>
        public IReadOnlyList<float> Curvatures => _curvature;

        private RacingLine(float[] distance, float[] offset, float[] curvature, Vector2[] centre, Vector2[] right, float length)
        {
            _distance = distance;
            _offset = offset;
            _curvature = curvature;
            _centre = centre;
            _right = right;
            _length = length;
        }

        public static RacingLine Build(CatmullRomSpline spline, float maxOffsetM)
        {
            float length = spline.TotalLength;
            int m = Mathf.Max(8, Mathf.RoundToInt(length / SpacingM));
            var centre = new Vector2[m];
            var right = new Vector2[m];
            var distance = new float[m];
            for (int i = 0; i < m; i++)
            {
                distance[i] = i * length / m;
                var s = spline.GetSampleAtDistance(distance[i]);
                centre[i] = new Vector2(s.Position.x, s.Position.z);
                right[i] = new Vector2(s.Right.x, s.Right.z).normalized;
            }
            float[] offset = Optimize(centre, right, maxOffsetM);
            return new RacingLine(distance, offset, CurvaturesOf(Points(centre, right, offset)), centre, right, length);
        }

        /// <summary>
        /// D05 lane: the path <paramref name="laneOffsetM"/> beside the line (clamped to +-<paramref name="maxOffsetM"/>, smoothed),
        /// as curvature per line point. <paramref name="stretch"/> = lane length / centre-line length per point (inside of a
        /// corner &lt; 1), so a rollout can tell the inside is shorter. Lets the speed plan know a lane's real corner speed.
        /// </summary>
        public float[] LaneCurvatures(float laneOffsetM, float maxOffsetM, out float[] stretch) =>
            LaneCurvatures(_offset, laneOffsetM, maxOffsetM, out stretch);

        /// <summary>Same as <see cref="LaneCurvatures(float, float, out float[])"/> around a driver-specific base offset array.</summary>
        public float[] LaneCurvatures(float[] baseOffsets, float laneOffsetM, float maxOffsetM, out float[] stretch)
        {
            float[] src = baseOffsets != null && baseOffsets.Length == _offset.Length ? baseOffsets : _offset;
            int m = src.Length;
            var raw = new float[m];
            for (int i = 0; i < m; i++) raw[i] = Mathf.Clamp(src[i] + laneOffsetM, -maxOffsetM, maxOffsetM);
            var lane = new float[m];
            for (int i = 0; i < m; i++)
            {
                float sum = 0f;
                for (int j = -LaneSmoothPoints; j <= LaneSmoothPoints; j++) sum += raw[Wrap(i + j, m)];
                lane[i] = Mathf.Clamp(sum / (2 * LaneSmoothPoints + 1), -maxOffsetM, maxOffsetM);
            }
            Vector2[] p = Points(_centre, _right, lane);
            stretch = new float[m];
            for (int i = 0; i < m; i++)
            {
                int n = Wrap(i + 1, m);
                stretch[i] = (p[n] - p[i]).magnitude / Mathf.Max(0.01f, (_centre[n] - _centre[i]).magnitude);
            }
            return CurvaturesOf(p);
        }

        /// <summary>
        /// Builds a subtle, physically-valid driver-specific racing line shaped by <paramref name="id"/>
        /// (late-apex vs geometric/early-apex bias, corner kerb commitment, and straight-line preference) clamped inside
        /// +-<paramref name="maxOffsetM"/>, along with its exact signed curvatures for speed planning.
        /// </summary>
        public float[] BuildDriverOffsets(OpponentIdentity id, float maxOffsetM, out float[] curvatures)
        {
            float[] shaped = ShapeOffsets(_offset, _curvature, _length, id, maxOffsetM);
            curvatures = CurvaturesOf(Points(_centre, _right, shaped));
            return shaped;
        }

        /// <summary>
        /// Pure core (unit-testable): shapes canonical racing-line offsets for an individual driver's style while
        /// keeping every point smoothly bounded inside +-<paramref name="maxOffsetM"/> and preserving straight-line flatness.
        /// Perturbations are computed as a low-curvature delta added onto <paramref name="baseOffsets"/> so the canonical
        /// line's minimum-curvature corner-entry cancellation is never kinked.
        /// </summary>
        public static float[] ShapeOffsets(float[] baseOffsets, float[] baseCurvatures, float loopLength, OpponentIdentity id, float maxOffsetM)
        {
            int m = baseOffsets.Length;
            var shaped = new float[m];
            if (m == 0 || loopLength <= 0f) return shaped;
            maxOffsetM = Mathf.Max(0f, maxOffsetM);

            // 1. Build an ultra-smooth straight-vs-corner weight mask: 0 deep inside/around corners,
            //    ramping smoothly to 1 over ~60-75 m on straights so straight bias never creates a lateral snap!
            var straightWeight = new float[m];
            for (int i = 0; i < m; i++)
            {
                float localK = 0f;
                if (baseCurvatures != null && baseCurvatures.Length == m)
                {
                    for (int j = -8; j <= 8; j++)
                    {
                        float kAbs = Mathf.Abs(baseCurvatures[Wrap(i + j, m)]);
                        if (kAbs > localK) localK = kAbs;
                    }
                }
                straightWeight[i] = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.0012f, 0.0045f, localK));
            }
            var tmpBuf = new float[m];
            SmoothCircular(straightWeight, tmpBuf, 6);

            // 2. Late-apex vs geometric/early-apex phase shift (only active smoothly through corners, zero straight shift).
            float styleApex = Mathf.Clamp((id.lateBraking - 0.72f) * 2.2f + (0.58f - id.patience) * 0.9f, -1f, 1f);
            float phaseShiftM = styleApex * 2.4f;

            // 3. Corner width commitment: aggressive drivers use full width; smooth/patient drivers leave extra edge margin.
            float commitment = Mathf.Clamp01(0.55f * id.aggression + 0.45f * (1f - id.patience));
            float widthScale = Mathf.Lerp(0.93f, 1.00f, commitment);

            // 4. Deterministic subtle straight-line lane preference (+-0.55 m), fading smoothly to 0 before every corner.
            int hash = 17;
            if (!string.IsNullOrEmpty(id.driverName))
            {
                for (int c = 0; c < id.driverName.Length; c++) hash = unchecked(hash * 31 + id.driverName[c]);
            }
            hash = unchecked(hash * 31 + id.driverNumber);
            float hashNorm = (((hash & 0x7fffffff) % 2001) / 1000f) - 1f;
            float straightBiasM = hashNorm * 0.55f;

            // Build perturbation delta relative to canonical baseOffsets and smooth ONLY the delta (preserves optimal base curvatures!).
            var delta = new float[m];
            for (int i = 0; i < m; i++)
            {
                float d = i * loopLength / m;
                float f = Mathf.Repeat(d - phaseShiftM, loopLength) / loopLength * m;
                int idx = (int)f % m;
                float shifted = Mathf.Lerp(baseOffsets[idx], baseOffsets[(idx + 1) % m], f - (int)f);
                float sw = straightWeight[i];
                float cw = 1f - sw;
                delta[i] = (shifted - baseOffsets[i]) * cw
                         + baseOffsets[i] * (widthScale - 1f) * cw
                         + straightBiasM * sw;
            }
            int deltaPasses = id.patience > 0.72f ? 5 : 4;
            SmoothCircular(delta, tmpBuf, deltaPasses);

            for (int i = 0; i < m; i++)
                shaped[i] = Mathf.Clamp(baseOffsets[i] + delta[i], -maxOffsetM, maxOffsetM);
            return shaped;
        }

        private static void SmoothCircular(float[] values, float[] scratch, int passes)
        {
            int m = values.Length;
            if (m < 3 || passes <= 0) return;
            for (int pass = 0; pass < passes; pass++)
            {
                for (int i = 0; i < m; i++)
                    scratch[i] = 0.25f * values[Wrap(i - 1, m)] + 0.50f * values[i] + 0.25f * values[Wrap(i + 1, m)];
                for (int i = 0; i < m; i++)
                    values[i] = scratch[i];
            }
        }

        /// <summary>Lateral offset (m, + = toward Right) of the line at <paramref name="splineDistance"/>, linearly interpolated.</summary>
        public float OffsetAt(float splineDistance) => SampleOffset(_offset, splineDistance);

        /// <summary>Linearly interpolates a per-driver offset array at <paramref name="splineDistance"/> (zero allocations).</summary>
        public float SampleOffset(float[] offsets, float splineDistance)
        {
            float[] src = offsets != null && offsets.Length == _offset.Length ? offsets : _offset;
            float f = Mathf.Repeat(splineDistance, _length) / _length * src.Length;
            int i = (int)f % src.Length;
            return Mathf.Lerp(src[i], src[(i + 1) % src.Length], f - (int)f);
        }

        /// <summary>Pure core (checked in SeamSelfCheck): offsets within +-<paramref name="maxOffsetM"/> that lower the line's bending energy.</summary>
        public static float[] Optimize(Vector2[] centre, Vector2[] right, float maxOffsetM)
        {
            int m = centre.Length;
            var o = new float[m];
            foreach (int s in Scales)
            {
                int half = 2 * s;
                if (2 * half + 3 > m) continue; // window would wrap onto itself
                var bump = new float[2 * half + 1];
                for (int k = 0; k < bump.Length; k++) bump[k] = Mathf.Exp(-Mathf.Pow((k - half) / (float)s, 2f));
                var old = new float[bump.Length];
                var best = new float[bump.Length];
                float step = 0.5f;
                for (int pass = 0; pass < PassesPerScale; pass++)
                {
                    for (int i = 0; i < m; i++)
                    {
                        int lo = i - half - 1, hi = i + half + 1;
                        for (int k = 0; k < bump.Length; k++) old[k] = o[Wrap(i + k - half, m)];
                        float bestE = Energy(centre, right, o, lo, hi);
                        bool improved = false;
                        for (int sign = 1; sign >= -1; sign -= 2)
                        {
                            for (int k = 0; k < bump.Length; k++)
                                o[Wrap(i + k - half, m)] = Mathf.Clamp(old[k] + sign * step * bump[k], -maxOffsetM, maxOffsetM);
                            float e = Energy(centre, right, o, lo, hi);
                            if (e < bestE - 1e-9f)
                            {
                                bestE = e;
                                improved = true;
                                for (int k = 0; k < bump.Length; k++) best[k] = o[Wrap(i + k - half, m)];
                            }
                        }
                        float[] keep = improved ? best : old;
                        for (int k = 0; k < bump.Length; k++) o[Wrap(i + k - half, m)] = keep[k];
                    }
                    step = Mathf.Max(0.05f, step * 0.85f);
                }
            }
            return o;
        }

        public static Vector2[] Points(Vector2[] centre, Vector2[] right, float[] offset)
        {
            var p = new Vector2[centre.Length];
            for (int i = 0; i < p.Length; i++) p[i] = centre[i] + right[i] * offset[i];
            return p;
        }

        public static float[] CurvaturesOf(Vector2[] p)
        {
            int m = p.Length;
            var k = new float[m];
            for (int i = 0; i < m; i++) k[i] = Curvature(p[Wrap(i - 1, m)], p[i], p[Wrap(i + 1, m)], out _);
            return k;
        }

        private static float Energy(Vector2[] centre, Vector2[] right, float[] o, int lo, int hi)
        {
            int m = centre.Length;
            float e = 0f;
            for (int j = lo; j <= hi; j++)
            {
                int a = Wrap(j - 1, m), b = Wrap(j, m), c = Wrap(j + 1, m);
                float k = Curvature(centre[a] + right[a] * o[a], centre[b] + right[b] * o[b], centre[c] + right[c] * o[c], out float ds);
                e += k * k * ds;
            }
            return e;
        }

        /// <summary>Signed curvature at b, Vector2 = (x, z). Matches Vector3.SignedAngle about up: positive turns toward +Right.</summary>
        private static float Curvature(Vector2 a, Vector2 b, Vector2 c, out float ds)
        {
            Vector2 u = b - a, v = c - b;
            ds = Mathf.Max(0.01f, (u.magnitude + v.magnitude) * 0.5f);
            return Mathf.Atan2(u.y * v.x - u.x * v.y, Vector2.Dot(u, v)) / ds;
        }

        private static int Wrap(int i, int m) => ((i % m) + m) % m;
    }
}
