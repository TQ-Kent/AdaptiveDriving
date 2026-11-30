using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace F1Racing.UI
{
    /// <summary>
    /// Broadcast look for race scenes: one runtime global Volume (ACES tonemapping, mild bloom, colour, vignette) and
    /// post-processing switched on for every camera. Visual only; toggled from Research &amp; Settings.
    /// </summary>
    public static class RacePostFX
    {
        public static bool Enabled { get; set; } = true;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Enabled = true;

        /// <summary>Called by GameModeManager on every race-scene load.</summary>
        public static void Apply()
        {
            foreach (Camera cam in Object.FindObjectsByType<Camera>(FindObjectsInactive.Include))
            {
                var data = cam.GetUniversalAdditionalCameraData();
                if (data != null) data.renderPostProcessing = Enabled;
            }
            if (!Enabled) return;

            var profile = ScriptableObject.CreateInstance<VolumeProfile>();
            profile.hideFlags = HideFlags.DontSave;
            var tone = profile.Add<Tonemapping>();
            tone.mode.Override(TonemappingMode.ACES);
            var bloom = profile.Add<Bloom>();
            bloom.threshold.Override(1.1f);
            bloom.intensity.Override(0.35f);
            bloom.scatter.Override(0.6f);
            var color = profile.Add<ColorAdjustments>();
            color.postExposure.Override(0.25f); // ACES darkens mid-tones; lift them back
            color.contrast.Override(12f);
            color.saturation.Override(10f);
            var vignette = profile.Add<Vignette>();
            vignette.intensity.Override(0.22f);
            vignette.smoothness.Override(0.45f);

            var go = new GameObject("RacePostFX_Volume");
            var volume = go.AddComponent<Volume>();
            volume.isGlobal = true;
            volume.priority = 10f;
            volume.sharedProfile = profile;
        }
    }
}
