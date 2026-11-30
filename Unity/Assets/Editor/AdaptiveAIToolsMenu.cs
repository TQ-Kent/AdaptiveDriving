using System.IO;
using F1Racing.AI.Models;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Unity Editor menu commands for Phase 4-6 model parity verification (T07) and AI artifact status.
/// Also callable headlessly via `unity run <project> -- -executeMethod AdaptiveAIToolsMenu.VerifyParityBatch`.
/// </summary>
public static class AdaptiveAIToolsMenu
{
    [MenuItem("Tools/AI/Verify Neural Model Parity (T07)")]
    public static void VerifyParityBatch()
    {
        ModelRegistry.Reload();
        string dir = ModelRegistry.ModelsDirectory;
        int checkedCount = 0;

        string tacPath = Path.Combine(dir, ModelRegistry.TacticalResponseFile);
        if (File.Exists(tacPath))
        {
            ModelManifest m = ModelRegistry.LoadManifest(tacPath);
            if (!ModelRegistry.VerifyParity(m, true, 1e-4f, out float err, out string summary))
                throw new System.Exception($"[T07 Parity] FAILED tactical response: {summary} (maxErr={err})");
            Debug.Log("[T07 Parity] PASSED: " + summary);
            checkedCount++;
        }

        string pacePath = Path.Combine(dir, ModelRegistry.PaceEnsembleFile);
        if (File.Exists(pacePath))
        {
            ModelManifest m = ModelRegistry.LoadManifest(pacePath);
            if (!ModelRegistry.VerifyParity(m, false, 1e-4f, out float err, out string summary))
                throw new System.Exception($"[T07 Parity] FAILED M01 pace ensemble: {summary} (maxErr={err})");
            Debug.Log("[T07 Parity] PASSED: " + summary);
            checkedCount++;
        }

        string m02Path = Path.Combine(dir, ModelRegistry.CalibratedPaceTableFile);
        if (File.Exists(m02Path))
        {
            CalibratedAIPaceModel m02 = CalibratedAIPaceModel.LoadFromFile(m02Path);
            var q0 = m02.Predict("MonzaScaled", 0f, false);
            var q1 = m02.Predict("MonzaScaled", 1f, false);
            if (!m02.HasCalibratedTables || !q0.Supported || !q1.Supported || q1.ExpectedLapTimeS >= q0.ExpectedLapTimeS)
                throw new System.Exception($"[T07 Parity] FAILED M02 table monotonic check: d=0 -> {q0.ExpectedLapTimeS:F2}s, d=1 -> {q1.ExpectedLapTimeS:F2}s");
            Debug.Log($"[T07 Parity] PASSED M02 ({m02.DriverVersion}): d=0 {q0.ExpectedLapTimeS:F2}s -> d=1 {q1.ExpectedLapTimeS:F2}s");
            checkedCount++;
        }

        if (checkedCount == 0)
            Debug.LogWarning($"[T07 Parity] No exported manifests found yet in {dir}. Run the Python training pipeline first.");
        else
            Debug.Log($"[T07 Parity] All {checkedCount} exported AI artifacts verified cleanly.");
    }
}
