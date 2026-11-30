using System.Collections.Generic;
using UnityEngine;

namespace F1Racing.Track
{
    /// <summary>
    /// Runtime description of the circuit: its centre-line spline, start line and grid slots.
    /// The meshes under this object are baked in the editor (Inspector "Build Track" button).
    /// </summary>
    public class F1TrackGenerator : MonoBehaviour
    {
        [Header("Track Dimensions (used by the editor builder)")]
        public float trackWidth = 18f;
        [Tooltip("Run-off between the track edge (white line) and the barrier, in metres.")]
        public float barrierOffset = 14f;
        public float barrierHeight = 1.1f;
        public float barrierThickness = 0.6f;
        public float kerbWidth = 1.4f;
        public float kerbHeight = 0.08f;
        public float curvatureKerbThreshold = 0.0085f;
        public int subdivisionsPerSegment = 12;

        [Header("Physics Surface (used by the editor builder)")]
        public float asphaltDynamicFriction = 1.15f;
        public float asphaltStaticFriction = 1.25f;

        [Header("Circuit")]
        [Tooltip("Which circuit this scene is. Set once per scene, then Tools > Track > Rebuild Track.")]
        public TrackLayout layout = TrackLayout.Monza;

        public TrackLayoutData Data => TrackLayouts.Get(layout);

        private static F1TrackGenerator _active;

        /// <summary>The open scene's circuit (Monza when no track is loaded). Rules, timing and AI read it.</summary>
        public static TrackLayoutData Active
        {
            get
            {
                if (_active == null) _active = FindAnyObjectByType<F1TrackGenerator>(); // re-found after a scene change
                return _active != null ? _active.Data : TrackLayouts.Monza;
            }
        }

        /// <summary>Spline distance (m) of the start/finish line; the grid sits just behind it.</summary>
        // 170: a 23-car grid (6 m per slot) still ends on the main straight on every layout (checked by SeamSelfCheck).
        public static float StartLineDistance => Active.StartLineM;

        private CatmullRomSpline _spline;
        private List<Vector3> _waypoints;

        public CatmullRomSpline Spline => _spline ??= new CatmullRomSpline(new List<Vector3>(Data.Points), subdivisionsPerSegment);

        private void OnEnable() => _active = this;

        private void OnValidate() { _spline = null; _waypoints = null; } // layout changed in the Inspector

        public IReadOnlyList<Vector3> Waypoints
        {
            get
            {
                if (_waypoints != null) return _waypoints;
                _waypoints = new List<Vector3>(Spline.Samples.Count);
                foreach (var s in Spline.Samples) _waypoints.Add(s.Position);
                return _waypoints;
            }
        }

        /// <summary>Staggered grid position <paramref name="slotIndex"/> behind the start/finish line.</summary>
        public void GetStartingGridSlot(int slotIndex, out Vector3 position, out Quaternion rotation)
        {
            float rowBackOffset = 10f + slotIndex * 6f;
            float lateralOffset = (slotIndex % 2 == 0) ? -3.2f : 3.2f;

            var sample = Spline.GetSampleAtDistance(StartLineDistance - rowBackOffset);
            position = sample.Position + sample.Right * lateralOffset + Vector3.up * 0.65f;
            rotation = Quaternion.LookRotation(sample.Tangent, Vector3.up);
        }
    }
}
