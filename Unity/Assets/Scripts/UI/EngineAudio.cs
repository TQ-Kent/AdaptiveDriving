using System.Collections.Generic;
using F1Racing.Vehicle;
using UnityEngine;

namespace F1Racing.UI
{
    /// <summary>
    /// Gives every car a 3D engine sound (the procedural synth in F1CarController) and keeps only the nearest few
    /// audible, so a 22-car field doesn't turn into noise. Sound only; never touches the car's physics.
    /// </summary>
    public class EngineAudio : MonoBehaviour
    {
        public const int MaxAudible = 6;
        public static bool Enabled { get; set; } = true;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Enabled = true;

        private readonly List<AudioSource> _sources = new List<AudioSource>();
        private float _nextSort;

        /// <summary>Called by GameModeManager after the grid is spawned, so the AI clones get a source too.</summary>
        public static void Attach()
        {
            var manager = new GameObject("EngineAudio").AddComponent<EngineAudio>();
            foreach (F1CarController car in FindObjectsByType<F1CarController>())
            {
                AudioSource src = car.engineAudioSource;
                if (src == null)
                {
                    src = car.gameObject.AddComponent<AudioSource>(); // same object: OnAudioFilterRead feeds it
                    src.spatialBlend = 1f;
                    src.rolloffMode = AudioRolloffMode.Logarithmic;
                    src.minDistance = 8f;
                    src.maxDistance = 400f;
                    src.dopplerLevel = 0.6f;
                    car.SetEngineAudio(src);
                }
                manager._sources.Add(src);
            }
        }

        private void Update()
        {
            if (Time.unscaledTime < _nextSort) return;
            _nextSort = Time.unscaledTime + 0.5f;
            AudioListener listener = FindAnyObjectByType<AudioListener>();
            Vector3 ear = listener != null ? listener.transform.position : Vector3.zero;
            _sources.RemoveAll(s => s == null);
            _sources.Sort((a, b) => (a.transform.position - ear).sqrMagnitude.CompareTo((b.transform.position - ear).sqrMagnitude));
            for (int i = 0; i < _sources.Count; i++) _sources[i].mute = !Enabled || i >= MaxAudible || Time.timeScale == 0f;
        }
    }
}
