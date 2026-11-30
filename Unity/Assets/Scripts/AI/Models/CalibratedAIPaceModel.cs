using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace F1Racing.AI.Models
{
    [Serializable]
    public struct PaceTableEntry
    {
        public float difficulty;
        public float expected_lap_s;
        public float std_lap_s;
        public int sample_count;
    }

    [Serializable]
    public sealed class TrackPaceTable
    {
        public string track_id;
        public string driver_version;
        public string traffic_mode; // "clean_air" | "traffic"
        public float reference_lap_s;
        public float min_supported_difficulty;
        public float max_supported_difficulty = 1f;
        public PaceTableEntry[] entries;
    }

    [Serializable]
    public sealed class CalibratedPaceTableAsset
    {
        public int schema_version = 1;
        public string generated_utc;
        public string driver_version;
        public TrackPaceTable[] tables;
    }

    /// <summary>
    /// M02 CalibratedAIPaceModel (architecture v1.1/v1.2 B8 &amp; sequence Phase 5):
    /// Empirical monotonic lookup/interpolation table mapping (track_id, difficulty, skill_offset, traffic)
    /// to (expected_AI_lap_time_s, empirical_std_s, supported). Built offline from automated Unity sweeps
    /// locked to the selected tactical driver version. Zero-GC lookups with safe parametric fallback.
    /// </summary>
    public sealed class CalibratedAIPaceModel
    {
        public struct QueryResult
        {
            public float ExpectedLapTimeS;
            public float StdLapTimeS;
            public float ReferenceLapTimeS;
            public bool Supported;
            public string DriverVersion;
        }

        private readonly CalibratedPaceTableAsset _asset;
        private readonly Dictionary<string, TrackPaceTable> _cleanAirTables;
        private readonly Dictionary<string, TrackPaceTable> _trafficTables;

        public string DriverVersion => _asset != null ? _asset.driver_version : "fallback-uncalibrated";
        public bool HasCalibratedTables => _asset != null && _asset.tables != null && _asset.tables.Length > 0;

        public CalibratedAIPaceModel(CalibratedPaceTableAsset asset)
        {
            _asset = asset;
            if (asset != null && asset.tables != null && asset.tables.Length > 0)
            {
                _cleanAirTables = new Dictionary<string, TrackPaceTable>(asset.tables.Length, StringComparer.OrdinalIgnoreCase);
                _trafficTables = new Dictionary<string, TrackPaceTable>(asset.tables.Length, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < asset.tables.Length; i++)
                {
                    TrackPaceTable t = asset.tables[i];
                    if (t == null || string.IsNullOrEmpty(t.track_id) || string.IsNullOrEmpty(t.traffic_mode)) continue;
                    if (string.Equals(t.traffic_mode, "traffic", StringComparison.OrdinalIgnoreCase))
                        _trafficTables[t.track_id] = t;
                    else
                        _cleanAirTables[t.track_id] = t;
                }
            }
        }

        public static CalibratedAIPaceModel LoadFromFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return new CalibratedAIPaceModel(null);
                var asset = JsonUtility.FromJson<CalibratedPaceTableAsset>(File.ReadAllText(path));
                return new CalibratedAIPaceModel(asset);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[M02] failed to load pace table {path}: {ex.Message}");
                return new CalibratedAIPaceModel(null);
            }
        }

        /// <summary>Zero-GC table resolution (used internally by MPC to resolve once across an entire candidate search).</summary>
        internal TrackPaceTable ResolveTable(string trackId, bool traffic)
        {
            if (string.IsNullOrEmpty(trackId)) return null;
            if (traffic && _trafficTables != null && _trafficTables.TryGetValue(trackId, out TrackPaceTable tt))
                return tt;
            if (_cleanAirTables != null && _cleanAirTables.TryGetValue(trackId, out TrackPaceTable ct))
                return ct;
            return null;
        }

        /// <summary>
        /// Queries expected AI lap time (seconds) and empirical std for a given track, effective difficulty, and traffic regime.
        /// Zero per-call GC allocations.
        /// </summary>
        public QueryResult Predict(string trackId, float difficulty, bool traffic, float fallbackReferenceLapS = 43.0f) =>
            PredictResolved(ResolveTable(trackId, traffic), difficulty, traffic, fallbackReferenceLapS, trackId);

        /// <summary>Evaluates a pre-resolved <see cref="TrackPaceTable"/> with zero dictionary lookups and zero GC.</summary>
        internal QueryResult PredictResolved(TrackPaceTable table, float difficulty, bool traffic, float fallbackReferenceLapS = 43.0f, string trackId = null)
        {
            float d = float.IsFinite(difficulty) ? Mathf.Clamp01(difficulty) : 0.5f;

            if (table == null || table.entries == null || table.entries.Length < 2)
            {
                // Safe non-linear fallback curve when uncalibrated (explicitly marked Supported = false!).
                float refT = fallbackReferenceLapS > 5f ? fallbackReferenceLapS : 43.0f;
                // A measured sweep (evenly spaced levels) beats the generic curve, whose shape is far off on the newer circuits.
                float[] sweep = F1Racing.Track.TrackLayouts.ById(trackId)?.AiSweepLapS;
                float expected = (sweep != null && sweep.Length >= 2 ? SweepLap(sweep, d) : refT * (1.28f - 0.28f * Mathf.Pow(d, 0.85f)))
                               + (traffic ? 0.65f : 0f);
                return new QueryResult
                {
                    ExpectedLapTimeS = expected,
                    StdLapTimeS = traffic ? 0.9f : 0.45f,
                    ReferenceLapTimeS = refT,
                    Supported = false,
                    DriverVersion = DriverVersion,
                };
            }

            bool inBounds = d >= table.min_supported_difficulty - 1e-4f && d <= table.max_supported_difficulty + 1e-4f;
            PaceTableEntry[] e = table.entries;
            if (d <= e[0].difficulty)
            {
                return new QueryResult
                {
                    ExpectedLapTimeS = e[0].expected_lap_s,
                    StdLapTimeS = Mathf.Max(0.05f, e[0].std_lap_s),
                    ReferenceLapTimeS = table.reference_lap_s,
                    Supported = inBounds,
                    DriverVersion = table.driver_version,
                };
            }
            int last = e.Length - 1;
            if (d >= e[last].difficulty)
            {
                return new QueryResult
                {
                    ExpectedLapTimeS = e[last].expected_lap_s,
                    StdLapTimeS = Mathf.Max(0.05f, e[last].std_lap_s),
                    ReferenceLapTimeS = table.reference_lap_s,
                    Supported = inBounds,
                    DriverVersion = table.driver_version,
                };
            }

            // Binary search for segment containing d (O(log N), zero allocations).
            int lo = 0, hi = last;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (d >= e[mid].difficulty) lo = mid;
                else hi = mid;
            }
            float span = Mathf.Max(1e-5f, e[hi].difficulty - e[lo].difficulty);
            float t = (d - e[lo].difficulty) / span;
            return new QueryResult
            {
                ExpectedLapTimeS = Mathf.Lerp(e[lo].expected_lap_s, e[hi].expected_lap_s, t),
                StdLapTimeS = Mathf.Max(0.05f, Mathf.Lerp(e[lo].std_lap_s, e[hi].std_lap_s, t)),
                ReferenceLapTimeS = table.reference_lap_s,
                Supported = inBounds,
                DriverVersion = table.driver_version,
            };
        }

        private static float SweepLap(float[] lapS, float d)
        {
            float x = d * (lapS.Length - 1);
            int i = Mathf.Min((int)x, lapS.Length - 2);
            return Mathf.Lerp(lapS[i], lapS[i + 1], x - i);
        }

        /// <summary>Inverse of <see cref="SweepLap"/> (sweep laps fall as difficulty rises).</summary>
        private static float SweepDifficulty(float[] lapS, float targetLapS)
        {
            int n = lapS.Length - 1;
            if (targetLapS >= lapS[0]) return 0f;
            for (int i = 0; i < n; i++)
                if (targetLapS >= lapS[i + 1])
                    return (i + Mathf.InverseLerp(lapS[i], lapS[i + 1], targetLapS)) / n;
            return 1f;
        }

        /// <summary>
        /// Exact zero-GC inverse lookup (used by A08 ConservativeFallback rule baseline):
        /// analytically inverts the monotonic piecewise-linear pace table (or fallback curve) for <paramref name="targetLapS"/>.
        /// </summary>
        public float DifficultyForTargetLapTime(string trackId, float targetLapS, bool traffic, float fallbackReferenceLapS = 43.0f)
        {
            if (!float.IsFinite(targetLapS) || targetLapS <= 1f) return 0.5f;
            TrackPaceTable table = ResolveTable(trackId, traffic);

            if (table == null || table.entries == null || table.entries.Length < 2)
            {
                float refT = fallbackReferenceLapS > 5f ? fallbackReferenceLapS : 43.0f;
                float trafficOff = traffic ? 0.65f : 0f;
                float[] sweep = F1Racing.Track.TrackLayouts.ById(trackId)?.AiSweepLapS;
                if (sweep != null && sweep.Length >= 2) return SweepDifficulty(sweep, targetLapS - trafficOff);
                float frac = (1.28f - (targetLapS - trafficOff) / refT) / 0.28f;
                return Mathf.Pow(Mathf.Clamp01(frac), 1f / 0.85f);
            }

            PaceTableEntry[] e = table.entries;
            int last = e.Length - 1;
            if (targetLapS >= e[0].expected_lap_s) return Mathf.Clamp01(e[0].difficulty);
            if (targetLapS <= e[last].expected_lap_s) return Mathf.Clamp01(e[last].difficulty);

            for (int i = 0; i < last; i++)
            {
                float hiLap = e[i].expected_lap_s;
                float loLap = e[i + 1].expected_lap_s;
                if (targetLapS <= hiLap && targetLapS >= loLap)
                {
                    float span = hiLap - loLap;
                    if (span <= 1e-5f) return Mathf.Clamp01(0.5f * (e[i].difficulty + e[i + 1].difficulty));
                    float t = (hiLap - targetLapS) / span;
                    return Mathf.Clamp01(Mathf.Lerp(e[i].difficulty, e[i + 1].difficulty, t));
                }
            }

            // Fallback scan if an external table is non-monotonic.
            float bestD = 0.5f, bestErr = float.MaxValue;
            for (int i = 0; i <= 100; i++)
            {
                float d = i * 0.01f;
                float err = Mathf.Abs(PredictResolved(table, d, traffic, fallbackReferenceLapS).ExpectedLapTimeS - targetLapS);
                if (err < bestErr) { bestErr = err; bestD = d; }
            }
            return bestD;
        }
    }

    /// <summary>
    /// M03 AnalyticalTransitionModel (architecture v1.1/v1.2 B8):
    /// Advances race forecast state at matched timing boundaries using:
    ///   g_{t+1} = g_t + T_hat_player_{t+1} - T_hat_AI_{t+1}
    /// Appends predicted pace into the rolling history with a predicted-value mask, NEVER increments real evidence count,
    /// and propagates predictive variance across the horizon H.
    /// </summary>
    public static class AnalyticalTransitionModel
    {
        public struct ForecastState
        {
            public string TrackId;
            public float TrackReferenceLapS;
            public bool TrafficActive;
            public bool IsQualifying;
            public bool GapAligned;
            public float CumulativeGapS;      // g_t = player cumulative - AI cumulative (positive = player behind)
            public int RemainingLaps;
            public float RealEvidenceCount;   // n_eff (NEVER incremented during rollouts!)
            public float TrackFamiliarity;
            public float PersonalCorrectionS; // b_{player, track} additive correction (seconds)
            public float RollingCleanPaceNorm;
            public float PaceTrendNorm;
            public float PaceVariationNorm;
            public float[] RecentPaceNorm;    // length 5 (most recent at index 0)
            public float[] RecentRealMask;    // 1.0 = observed clean, 0.0 = missing or predicted
            public float[] RecentPredictedMask; // 1.0 = imagined rollout step, 0.0 = observed/missing
            public float AccumulatedVarianceS2;
        }

        public struct StepOutput
        {
            public float PredictedPlayerLapS;
            public float PredictedAiLapS;
            public float NextGapS;
            public float StepUncertaintyS;
            public float EnsembleDisagreement;
            public bool Supported;
            public ForecastState NextState;
        }

        /// <summary>Builds the exact 16-feature input vector for M01 PlayerPacePredictor (shared with Python T04/T07).</summary>
        public static void EncodeM01Features(in ForecastState st, float[] dst)
        {
            // 0..4: masked recent 5 normalized pace values (0 if missing)
            for (int i = 0; i < 5; i++)
                dst[i] = st.RecentPaceNorm != null && i < st.RecentPaceNorm.Length ? st.RecentPaceNorm[i] : 0f;
            // 5..9: observation real-validity masks (1 = real clean obs, 0 = missing or predicted)
            for (int i = 0; i < 5; i++)
                dst[5 + i] = st.RecentRealMask != null && i < st.RecentRealMask.Length ? st.RecentRealMask[i] : 0f;
            // 10..15: summary stats, track descriptors, familiarity, session & traffic context
            dst[10] = st.RollingCleanPaceNorm;
            dst[11] = Mathf.Clamp(st.PaceTrendNorm, -0.25f, 0.25f);
            dst[12] = Mathf.Clamp(st.PaceVariationNorm, 0f, 0.30f);
            dst[13] = Mathf.Clamp01(st.TrackFamiliarity / 20f);
            dst[14] = st.TrafficActive ? 1f : 0f;
            dst[15] = st.IsQualifying ? 1f : 0f;
        }

        /// <summary>
        /// Advances the forecast by one lap given candidate AI difficulty <paramref name="candidateDifficulty"/>.
        /// Pass optional scratch arrays (<paramref name="featureScratch"/> and rolling history buffers) for 0-GC rollouts.
        /// </summary>
        public static StepOutput Step(
            in ForecastState state,
            float candidateDifficulty,
            PlayerPaceEnsembleModel playerModel,
            CalibratedAIPaceModel aiModel,
            float[] featureScratch = null,
            float[] nextPaceScratch = null,
            float[] nextRealScratch = null,
            float[] nextPredScratch = null)
        {
            float[] feats = featureScratch ?? new float[PlayerPaceEnsembleModel.FeatureCount];
            EncodeM01Features(state, feats);

            // 1. Predict AI lap pace from calibrated M02 lookup/interpolation.
            CalibratedAIPaceModel.QueryResult aiQ = aiModel.Predict(state.TrackId, candidateDifficulty, state.TrafficActive, state.TrackReferenceLapS);
            float refS = aiQ.ReferenceLapTimeS > 5f ? aiQ.ReferenceLapTimeS : state.TrackReferenceLapS;

            // 2. Predict player clean lap pace from M01 ensemble (or fall back to rolling clean pace if unavailable).
            float playerNormMean;
            float playerStdNorm;
            float disagreement;
            bool playerSupported;
            if (playerModel != null && playerModel.IsAvailable)
            {
                PlayerPaceEnsembleModel.Prediction p = playerModel.Predict(feats);
                if (p.Valid)
                {
                    playerNormMean = p.NormalizedPaceMean;
                    playerStdNorm = p.TotalStd;
                    disagreement = p.EnsembleDisagreement;
                    playerSupported = p.InSupport;
                }
                else
                {
                    playerNormMean = state.RollingCleanPaceNorm;
                    playerStdNorm = Mathf.Max(0.04f, state.PaceVariationNorm + 0.05f);
                    disagreement = 0.25f;
                    playerSupported = false;
                }
            }
            else
            {
                playerNormMean = state.RollingCleanPaceNorm;
                playerStdNorm = Mathf.Max(0.03f, state.PaceVariationNorm + 0.04f);
                disagreement = 0f;
                playerSupported = false;
            }

            // Apply runtime additive personalization correction b_{player, track} (Phase 6: T_human = T_base + b).
            float predPlayerLapS = playerNormMean * refS + state.PersonalCorrectionS;
            float stdPlayerS = playerStdNorm * refS;
            float stepVarPlayerS2 = stdPlayerS * stdPlayerS;
            float stepVarAiS2 = aiQ.StdLapTimeS * aiQ.StdLapTimeS;
            float nextAccumVar = state.AccumulatedVarianceS2 + stepVarPlayerS2 + stepVarAiS2;

            // 3. Analytical gap progression: g_{t+1} = g_t + T_player - T_AI.
            float nextGap = state.GapAligned ? state.CumulativeGapS + (predPlayerLapS - aiQ.ExpectedLapTimeS) : float.NaN;

            // 4. Roll history window forward with predicted-value mask (real evidence count NEVER increases!).
            //    Copy backwards (4 -> 1) so caller may safely alias scratch buffers in-place.
            float[] nextPace = nextPaceScratch != null && nextPaceScratch.Length >= 5 ? nextPaceScratch : new float[5];
            float[] nextReal = nextRealScratch != null && nextRealScratch.Length >= 5 ? nextRealScratch : new float[5];
            float[] nextPred = nextPredScratch != null && nextPredScratch.Length >= 5 ? nextPredScratch : new float[5];
            for (int i = 4; i >= 1; i--)
            {
                nextPace[i] = state.RecentPaceNorm != null && i - 1 < state.RecentPaceNorm.Length ? state.RecentPaceNorm[i - 1] : 0f;
                nextReal[i] = state.RecentRealMask != null && i - 1 < state.RecentRealMask.Length ? state.RecentRealMask[i - 1] : 0f;
                nextPred[i] = state.RecentPredictedMask != null && i - 1 < state.RecentPredictedMask.Length ? state.RecentPredictedMask[i - 1] : 0f;
            }
            nextPace[0] = predPlayerLapS / Mathf.Max(5f, refS);
            nextReal[0] = 0f; // predicted, NOT a real observation!
            nextPred[0] = 1f;

            ForecastState next = state;
            next.CumulativeGapS = nextGap;
            next.RemainingLaps = Math.Max(0, state.RemainingLaps - 1);
            next.RecentPaceNorm = nextPace;
            next.RecentRealMask = nextReal;
            next.RecentPredictedMask = nextPred;
            next.AccumulatedVarianceS2 = nextAccumVar;

            return new StepOutput
            {
                PredictedPlayerLapS = predPlayerLapS,
                PredictedAiLapS = aiQ.ExpectedLapTimeS,
                NextGapS = nextGap,
                StepUncertaintyS = Mathf.Sqrt(nextAccumVar),
                EnsembleDisagreement = disagreement,
                Supported = playerSupported && aiQ.Supported,
                NextState = next,
            };
        }
    }
}
