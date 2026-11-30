using System;
using System.Collections.Generic;
using F1Racing.Policy;
using UnityEngine;

namespace F1Racing.AI.Adaptation
{
    public enum ObservationQuality
    {
        Clean = 0,
        TrafficLimited = 1,
        IncidentAffected = 2,
        Invalid = 3,
        Incomplete = 4,
        Missing = 5,
    }

    public enum EvidenceSourceKind
    {
        CurrentTrackCleanPractice = 0,
        PartialPracticeSectors = 1,
        SameTrackHistory = 2,
        GlobalPriorTransfer = 3,
        ManualOrDefaultColdStart = 4,
    }

    [Serializable]
    public struct SectorSummary
    {
        public string ObservationId;
        public string TrackId;
        public SessionType SourceSession;
        public int LapIndex;
        public int SectorIndex; // 0, 1, 2
        public float RawTimeS;
        public float ReferenceSectorTimeS;
        public ObservationQuality Quality;
        public float AgeWeekends;
    }

    [Serializable]
    public struct LapSummary
    {
        public string ObservationId;
        public string TrackId;
        public SessionType SourceSession;
        public int LapIndex;
        public float RawLapTimeS;
        public float ReferenceLapTimeS;
        public ObservationQuality Quality;
        public bool MixedDifficulty;
        public bool StandingStart;
        public bool HadTraffic;
        public bool HadIncident;
        public bool TrackLimitInvalid;
        public float AgeWeekends;
    }

    /// <summary>O04 PlayerProfileSnapshot: separates single-lap qualifying potential, sustained race pace, incidents, and personalization.</summary>
    [Serializable]
    public sealed class PlayerProfileSnapshot
    {
        public int Version;
        public float SingleLapPaceNorm = 1.08f;      // T_player / T_ref
        public float SingleLapUncertainty = 0.20f;
        public int SingleLapEvidenceCount;

        public float SustainablePaceNorm = 1.10f;    // T_player / T_ref
        public float SustainableUncertainty = 0.22f;
        public float EffectiveSampleCount;

        public float CleanLapVariationNorm = 0.03f;
        public float PaceTrendNorm;
        public float CollisionRate;
        public float OffTrackRate;
        public int TotalObservedLaps;

        // Per-track familiarity and runtime additive personalization b_{player, track} (Phase 6: T_human = T_base + b).
        public float GlobalCorrectionS;
        public readonly Dictionary<string, float> TrackCorrectionS = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> TrackCleanLaps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, float> TrackHistoricalPaceNorm = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        public readonly List<float> RecentCleanPaceNorm = new List<float>(8);

        public float GetTrackCorrectionS(string trackId)
        {
            if (string.IsNullOrEmpty(trackId) || !TrackCorrectionS.TryGetValue(trackId, out float b))
                return GlobalCorrectionS;
            return b;
        }

        public int GetTrackCleanLaps(string trackId) =>
            !string.IsNullOrEmpty(trackId) && TrackCleanLaps.TryGetValue(trackId, out int n) ? n : 0;
    }

    /// <summary>A01 output describing what evidence exists (handles all-practice-skipped cleanly).</summary>
    [Serializable]
    public struct CalibrationEvidence
    {
        public string TrackId;
        public EvidenceSourceKind Source;
        public float EstimatedPaceNorm;
        public float EffectiveSampleCount;
        public float Uncertainty;
        public bool ColdStart;
        public bool RequiresManualConfirmation;
        public string Explanation;
    }

    /// <summary>A03 QualifyingReviewResult: updates single-lap profile &amp; residuals, NEVER modifies competitive lock.</summary>
    [Serializable]
    public struct QualifyingReviewResult
    {
        public bool ObservationAccepted;
        public float SingleLapPaceNorm;
        public float PredictionResidualS;       // actual - predicted (negative = faster than predicted)
        public float UpdatedUncertainty;
        public bool PracticeQualifyingMismatch;
        public bool FutureReviewRecommended;
        public bool LockPreserved;
        public string DiagnosticNote;
    }

    /// <summary>
    /// O01 QualityGate &amp; ObservationAggregator: labels observations, deduplicates sectors once their completed lap arrives
    /// (zero string/closure GC), and never fabricates full lap times from incomplete or skipped sessions.
    /// </summary>
    public sealed class ObservationQualityGate
    {
        private readonly struct LapKey : IEquatable<LapKey>
        {
            public readonly string TrackId;
            public readonly SessionType Session;
            public readonly int LapIndex;

            public LapKey(string trackId, SessionType session, int lapIndex)
            {
                TrackId = trackId ?? "";
                Session = session;
                LapIndex = lapIndex;
            }

            public bool Equals(LapKey other) =>
                LapIndex == other.LapIndex
                && Session == other.Session
                && string.Equals(TrackId, other.TrackId, StringComparison.OrdinalIgnoreCase);

            public override bool Equals(object obj) => obj is LapKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = StringComparer.OrdinalIgnoreCase.GetHashCode(TrackId);
                    h = (h * 397) ^ (int)Session;
                    h = (h * 397) ^ LapIndex;
                    return h;
                }
            }
        }

        private readonly HashSet<string> _seenObservationIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<LapKey> _completedLapKeys = new HashSet<LapKey>();
        private readonly List<LapSummary> _laps = new List<LapSummary>();
        private readonly List<SectorSummary> _standaloneSectors = new List<SectorSummary>();

        public IReadOnlyList<LapSummary> Laps => _laps;
        public IReadOnlyList<SectorSummary> StandaloneSectors => _standaloneSectors;

        public static ObservationQuality ClassifyLap(bool valid, bool complete, bool incident, bool traffic, bool mixed, bool standingStart)
        {
            if (!complete) return ObservationQuality.Incomplete;
            if (!valid) return ObservationQuality.Invalid;
            if (incident) return ObservationQuality.IncidentAffected;
            if (traffic || mixed || standingStart) return ObservationQuality.TrafficLimited;
            return ObservationQuality.Clean;
        }

        /// <summary>Adds a sector observation; ignored if duplicate, incomplete/missing, or if its parent full lap already arrived.</summary>
        public bool TryAddSector(in SectorSummary sec)
        {
            if (string.IsNullOrEmpty(sec.ObservationId) || !_seenObservationIds.Add(sec.ObservationId)) return false;
            if (sec.Quality == ObservationQuality.Incomplete || sec.Quality == ObservationQuality.Missing) return false;
            var lapKey = new LapKey(sec.TrackId, sec.SourceSession, sec.LapIndex);
            if (_completedLapKeys.Contains(lapKey)) return false; // deduplicate against full lap!
            if (sec.RawTimeS <= 0f || sec.ReferenceSectorTimeS <= 0f || !float.IsFinite(sec.RawTimeS) || !float.IsFinite(sec.ReferenceSectorTimeS))
                return false;
            _standaloneSectors.Add(sec);
            return true;
        }

        /// <summary>Adds a lap observation and removes any earlier standalone sectors from that exact lap to avoid double-counting.</summary>
        public bool TryAddLap(in LapSummary lap)
        {
            if (string.IsNullOrEmpty(lap.ObservationId) || !_seenObservationIds.Add(lap.ObservationId)) return false;
            if (lap.Quality == ObservationQuality.Incomplete || lap.Quality == ObservationQuality.Missing) return false;
            if (lap.RawLapTimeS <= 0f || lap.ReferenceLapTimeS <= 0f || !float.IsFinite(lap.RawLapTimeS) || !float.IsFinite(lap.ReferenceLapTimeS))
                return false;

            var lapKey = new LapKey(lap.TrackId, lap.SourceSession, lap.LapIndex);
            _completedLapKeys.Add(lapKey);
            // Zero-GC reverse removal of standalone sectors belonging to this now-completed lap.
            for (int i = _standaloneSectors.Count - 1; i >= 0; i--)
            {
                SectorSummary s = _standaloneSectors[i];
                if (s.LapIndex == lap.LapIndex
                    && s.SourceSession == lap.SourceSession
                    && string.Equals(s.TrackId, lap.TrackId, StringComparison.OrdinalIgnoreCase))
                {
                    _standaloneSectors.RemoveAt(i);
                }
            }
            _laps.Add(lap);
            return true;
        }

        public void Clear()
        {
            _seenObservationIds.Clear();
            _completedLapKeys.Clear();
            _laps.Clear();
            _standaloneSectors.Clear();
        }
    }

    /// <summary>
    /// A02 PlayerProfileEstimator (architecture B5 &amp; Phase 6):
    /// Shrinkage estimator s_hat = (n_eff / (n_eff + k)) * s_recent + (k / (n_eff + k)) * s_prior.
    /// Separates incidents from clean pace, separates single-lap qualifying from sustained pace,
    /// and maintains bounded runtime additive personalization b_{player, track}.
    /// </summary>
    public sealed class PlayerProfileEstimator
    {
        public const float ShrinkageK = 3.0f;
        public const float PriorCleanPaceNorm = 1.10f;
        public const float MaxPersonalizationAbsS = 3.5f;

        private readonly PlayerProfileSnapshot _profile;
        private int _incidentCount, _offTrackCount;

        public PlayerProfileSnapshot Profile => _profile;

        public PlayerProfileEstimator(PlayerProfileSnapshot existing = null)
        {
            _profile = existing ?? new PlayerProfileSnapshot();
        }

        public void IngestLap(in LapSummary lap)
        {
            _profile.TotalObservedLaps++;
            if (lap.HadIncident) _incidentCount++;
            if (lap.TrackLimitInvalid) _offTrackCount++;
            _profile.CollisionRate = (float)_incidentCount / Mathf.Max(1, _profile.TotalObservedLaps);
            _profile.OffTrackRate = (float)_offTrackCount / Mathf.Max(1, _profile.TotalObservedLaps);

            // Never corrupt clean pace with incidents, invalid, incomplete, or non-finite laps!
            if (lap.Quality != ObservationQuality.Clean) return;
            if (!float.IsFinite(lap.RawLapTimeS) || !float.IsFinite(lap.ReferenceLapTimeS)
                || lap.RawLapTimeS <= 0f || lap.ReferenceLapTimeS <= 0f)
                return;

            float norm = Mathf.Clamp(lap.RawLapTimeS / Mathf.Max(5f, lap.ReferenceLapTimeS), 0.70f, 1.65f);
            _profile.RecentCleanPaceNorm.Insert(0, norm);
            if (_profile.RecentCleanPaceNorm.Count > 8) _profile.RecentCleanPaceNorm.RemoveAt(_profile.RecentCleanPaceNorm.Count - 1);

            _profile.EffectiveSampleCount += 1f;
            float recentMean = Mean(_profile.RecentCleanPaceNorm);
            float nEff = _profile.EffectiveSampleCount;
            _profile.SustainablePaceNorm = (nEff / (nEff + ShrinkageK)) * recentMean + (ShrinkageK / (nEff + ShrinkageK)) * PriorCleanPaceNorm;
            _profile.SustainableUncertainty = Mathf.Clamp(0.22f / Mathf.Sqrt(1f + nEff * 0.8f), 0.02f, 0.25f);
            _profile.CleanLapVariationNorm = Std(_profile.RecentCleanPaceNorm, recentMean);
            _profile.PaceTrendNorm = _profile.RecentCleanPaceNorm.Count >= 2
                ? _profile.RecentCleanPaceNorm[0] - _profile.RecentCleanPaceNorm[_profile.RecentCleanPaceNorm.Count - 1]
                : 0f;

            if (!string.IsNullOrEmpty(lap.TrackId))
            {
                int prevCount = _profile.GetTrackCleanLaps(lap.TrackId);
                _profile.TrackCleanLaps[lap.TrackId] = prevCount + 1;
                float prevTrackPace = _profile.TrackHistoricalPaceNorm.TryGetValue(lap.TrackId, out float tp) ? tp : norm;
                // Exact running mean across the first 8 laps, then gentle recency floor (0.12) so improving players adapt across weekends.
                float alpha = Mathf.Max(0.12f, 1f / (prevCount + 1f));
                _profile.TrackHistoricalPaceNorm[lap.TrackId] = Mathf.Lerp(prevTrackPace, norm, alpha);
            }
            _profile.Version++;
        }

        /// <summary>Phase 6 runtime additive personalization: updates b_{player, track} shrunk toward global b_{player}.</summary>
        public void UpdatePersonalizationCorrection(string trackId, float observedCleanLapS, float baseModelPredictedLapS)
        {
            if (!float.IsFinite(observedCleanLapS) || !float.IsFinite(baseModelPredictedLapS)) return;
            float residual = Mathf.Clamp(observedCleanLapS - baseModelPredictedLapS, -MaxPersonalizationAbsS, MaxPersonalizationAbsS);
            _profile.GlobalCorrectionS = Mathf.Clamp(Mathf.Lerp(_profile.GlobalCorrectionS, residual, 0.20f), -MaxPersonalizationAbsS, MaxPersonalizationAbsS);
            if (!string.IsNullOrEmpty(trackId))
            {
                float prev = _profile.TrackCorrectionS.TryGetValue(trackId, out float b) ? b : _profile.GlobalCorrectionS;
                int nTrack = Mathf.Max(1, _profile.GetTrackCleanLaps(trackId));
                float shrunk = (nTrack / (nTrack + 2f)) * Mathf.Lerp(prev, residual, 0.35f) + (2f / (nTrack + 2f)) * _profile.GlobalCorrectionS;
                _profile.TrackCorrectionS[trackId] = Mathf.Clamp(shrunk, -MaxPersonalizationAbsS, MaxPersonalizationAbsS);
            }
            _profile.Version++;
        }

        internal void ApplySingleLapQualifyingEvidence(float normLap, float weight = 0.5f)
        {
            if (!float.IsFinite(normLap) || normLap <= 0.1f) return;
            _profile.SingleLapEvidenceCount++;
            float n = _profile.SingleLapEvidenceCount;
            _profile.SingleLapPaceNorm = (n / (n + 2f)) * Mathf.Lerp(_profile.SingleLapPaceNorm, normLap, Mathf.Clamp01(weight))
                                       + (2f / (n + 2f)) * _profile.SustainablePaceNorm;
            _profile.SingleLapUncertainty = Mathf.Clamp(0.20f / Mathf.Sqrt(1f + n), 0.025f, 0.22f);
            _profile.Version++;
        }

        private static float Mean(List<float> xs)
        {
            if (xs.Count == 0) return PriorCleanPaceNorm;
            float s = 0f;
            for (int i = 0; i < xs.Count; i++) s += xs[i];
            return s / xs.Count;
        }

        private static float Std(List<float> xs, float mean)
        {
            if (xs.Count < 2) return 0.03f;
            float s = 0f;
            for (int i = 0; i < xs.Count; i++) { float d = xs[i] - mean; s += d * d; }
            return Mathf.Sqrt(s / (xs.Count - 1));
        }
    }

    /// <summary>
    /// A01 CalibrationEvidenceResolver (architecture B6): resolves available practice, partial sectors,
    /// same-track history, global prior, or cold-start fallback without ever requiring FP1/FP2/FP3.
    /// </summary>
    public static class CalibrationEvidenceResolver
    {
        public static CalibrationEvidence Resolve(string trackId, ObservationQualityGate sessionGate, PlayerProfileSnapshot profile)
        {
            // 1. Clean current-track practice laps (indexed loops avoid IReadOnlyList enumerator boxing).
            float cleanSum = 0f;
            int cleanCount = 0;
            if (sessionGate != null)
            {
                IReadOnlyList<LapSummary> laps = sessionGate.Laps;
                for (int i = 0; i < laps.Count; i++)
                {
                    LapSummary l = laps[i];
                    if (string.Equals(l.TrackId, trackId, StringComparison.OrdinalIgnoreCase)
                        && l.Quality == ObservationQuality.Clean
                        && float.IsFinite(l.RawLapTimeS) && l.RawLapTimeS > 0f
                        && (l.SourceSession == SessionType.FP1 || l.SourceSession == SessionType.FP2 || l.SourceSession == SessionType.FP3))
                    {
                        cleanSum += l.RawLapTimeS / Mathf.Max(5f, l.ReferenceLapTimeS);
                        cleanCount++;
                    }
                }
            }

            if (cleanCount >= 2)
            {
                float recent = cleanSum / cleanCount;
                float prior = profile != null ? profile.SustainablePaceNorm : PlayerProfileEstimator.PriorCleanPaceNorm;
                float est = (cleanCount / (cleanCount + PlayerProfileEstimator.ShrinkageK)) * recent
                          + (PlayerProfileEstimator.ShrinkageK / (cleanCount + PlayerProfileEstimator.ShrinkageK)) * prior;
                return new CalibrationEvidence
                {
                    TrackId = trackId,
                    Source = EvidenceSourceKind.CurrentTrackCleanPractice,
                    EstimatedPaceNorm = est,
                    EffectiveSampleCount = cleanCount,
                    Uncertainty = Mathf.Clamp(0.18f / Mathf.Sqrt(1f + cleanCount), 0.025f, 0.18f),
                    ColdStart = false,
                    RequiresManualConfirmation = true,
                    Explanation = $"Calibrated from {cleanCount} clean practice laps on {trackId}.",
                };
            }

            // 2. Partial practice (1 clean lap and/or clean standalone sectors, never fabricating full laps!)
            float sectorNormSum = 0f;
            int cleanSectors = 0;
            if (sessionGate != null)
            {
                IReadOnlyList<SectorSummary> sectors = sessionGate.StandaloneSectors;
                for (int i = 0; i < sectors.Count; i++)
                {
                    SectorSummary sec = sectors[i];
                    if (string.Equals(sec.TrackId, trackId, StringComparison.OrdinalIgnoreCase)
                        && sec.Quality == ObservationQuality.Clean
                        && float.IsFinite(sec.RawTimeS) && sec.RawTimeS > 0f)
                    {
                        sectorNormSum += sec.RawTimeS / Mathf.Max(1f, sec.ReferenceSectorTimeS);
                        cleanSectors++;
                    }
                }
            }
            if (cleanCount == 1 || cleanSectors > 0)
            {
                float nEff = cleanCount + cleanSectors * 0.25f; // sectors from same lap are NOT independent full laps
                float obs = (cleanSum + sectorNormSum * 0.25f) / Mathf.Max(0.25f, nEff);
                float prior = profile != null ? profile.SustainablePaceNorm : PlayerProfileEstimator.PriorCleanPaceNorm;
                float est = (nEff / (nEff + PlayerProfileEstimator.ShrinkageK)) * obs
                          + (PlayerProfileEstimator.ShrinkageK / (nEff + PlayerProfileEstimator.ShrinkageK)) * prior;
                return new CalibrationEvidence
                {
                    TrackId = trackId,
                    Source = EvidenceSourceKind.PartialPracticeSectors,
                    EstimatedPaceNorm = est,
                    EffectiveSampleCount = nEff,
                    Uncertainty = Mathf.Clamp(0.20f / Mathf.Sqrt(1f + nEff * 0.6f), 0.06f, 0.22f),
                    ColdStart = nEff < 1f,
                    RequiresManualConfirmation = true,
                    Explanation = $"Partial practice ({cleanCount} clean lap, {cleanSectors} clean sectors); shrunk toward prior.",
                };
            }

            // 3. No practice this weekend -> check same-track history
            if (profile != null && !string.IsNullOrEmpty(trackId) && profile.TrackHistoricalPaceNorm.TryGetValue(trackId, out float histPace))
            {
                int nHist = profile.GetTrackCleanLaps(trackId);
                return new CalibrationEvidence
                {
                    TrackId = trackId,
                    Source = EvidenceSourceKind.SameTrackHistory,
                    EstimatedPaceNorm = histPace,
                    EffectiveSampleCount = Mathf.Min(3f, nHist * 0.5f),
                    Uncertainty = Mathf.Clamp(0.16f / Mathf.Sqrt(1f + nHist * 0.3f), 0.05f, 0.18f),
                    ColdStart = false,
                    RequiresManualConfirmation = true,
                    Explanation = $"Practice was skipped. Using prior clean history on {trackId} ({nHist} laps).",
                };
            }

            // 4. Global history across other tracks
            if (profile != null && profile.EffectiveSampleCount >= 1f)
            {
                return new CalibrationEvidence
                {
                    TrackId = trackId,
                    Source = EvidenceSourceKind.GlobalPriorTransfer,
                    EstimatedPaceNorm = profile.SustainablePaceNorm,
                    EffectiveSampleCount = Mathf.Min(2f, profile.EffectiveSampleCount * 0.35f),
                    Uncertainty = Mathf.Max(0.14f, profile.SustainableUncertainty + 0.05f),
                    ColdStart = true,
                    RequiresManualConfirmation = true,
                    Explanation = "Practice was skipped on a new circuit. Using conservative global profile transfer.",
                };
            }

            // 5. Cold start: no practice and no history — completely valid state!
            return new CalibrationEvidence
            {
                TrackId = trackId,
                Source = EvidenceSourceKind.ManualOrDefaultColdStart,
                EstimatedPaceNorm = PlayerProfileEstimator.PriorCleanPaceNorm,
                EffectiveSampleCount = 0f,
                Uncertainty = 0.25f,
                ColdStart = true,
                RequiresManualConfirmation = true,
                Explanation = "Practice was skipped and no prior history exists. Using your selected/default difficulty; qualifying helps improve your profile without changing competitive race difficulty.",
            };
        }
    }

    /// <summary>
    /// A03 QualifyingReviewService (architecture A9/B7):
    /// Reviews validated qualifying observations against predicted pace, updates single-lap profile &amp; diagnostics,
    /// and strictly preserves the competitive difficulty lock (holds ZERO reference to DifficultyConfigApplier!).
    /// </summary>
    public sealed class QualifyingReviewService
    {
        public const float MismatchThresholdS = 1.5f;

        public QualifyingReviewResult Review(
            in LapSummary qualiLap,
            float predictedQualiLapS,
            PlayerProfileEstimator estimator,
            in ChallengeContext policySnapshot)
        {
            bool lockPreserved = policySnapshot.CompetitiveLockActive;

            // Invalid / incident / incomplete qualifying lap: apply session rules, NEVER lower difficulty!
            if (qualiLap.Quality == ObservationQuality.Invalid || qualiLap.Quality == ObservationQuality.IncidentAffected || qualiLap.Quality == ObservationQuality.Incomplete)
            {
                estimator.IngestLap(qualiLap); // records incident stats only, leaves clean pace untouched
                return new QualifyingReviewResult
                {
                    ObservationAccepted = false,
                    SingleLapPaceNorm = estimator.Profile.SingleLapPaceNorm,
                    PredictionResidualS = float.NaN,
                    UpdatedUncertainty = estimator.Profile.SingleLapUncertainty,
                    PracticeQualifyingMismatch = false,
                    FutureReviewRecommended = false,
                    LockPreserved = lockPreserved,
                    DiagnosticNote = $"Qualifying lap {qualiLap.Quality}: rules applied, clean pace and competitive lock unchanged.",
                };
            }

            // Traffic-limited lap: preserve label, avoid downgrading clean pace.
            if (qualiLap.Quality == ObservationQuality.TrafficLimited)
            {
                return new QualifyingReviewResult
                {
                    ObservationAccepted = false,
                    SingleLapPaceNorm = estimator.Profile.SingleLapPaceNorm,
                    PredictionResidualS = qualiLap.RawLapTimeS - predictedQualiLapS,
                    UpdatedUncertainty = estimator.Profile.SingleLapUncertainty,
                    PracticeQualifyingMismatch = false,
                    FutureReviewRecommended = false,
                    LockPreserved = lockPreserved,
                    DiagnosticNote = "Traffic-limited qualifying lap preserved as diagnostic only; lock unchanged.",
                };
            }

            // Clean valid qualifying lap: update single-lap potential only (not overwriting sustained race pace!).
            float norm = qualiLap.RawLapTimeS / Mathf.Max(5f, qualiLap.ReferenceLapTimeS);
            float residual = float.IsFinite(predictedQualiLapS) ? qualiLap.RawLapTimeS - predictedQualiLapS : 0f;
            bool mismatch = Mathf.Abs(residual) >= MismatchThresholdS;
            estimator.ApplySingleLapQualifyingEvidence(norm, estimator.Profile.EffectiveSampleCount <= 0.1f ? 0.35f : 0.45f);

            return new QualifyingReviewResult
            {
                ObservationAccepted = true,
                SingleLapPaceNorm = estimator.Profile.SingleLapPaceNorm,
                PredictionResidualS = residual,
                UpdatedUncertainty = estimator.Profile.SingleLapUncertainty,
                PracticeQualifyingMismatch = mismatch,
                FutureReviewRecommended = mismatch,
                LockPreserved = lockPreserved,
                DiagnosticNote = mismatch
                    ? $"Qualifying residual {residual:+0.00;-0.00}s flagged for future recommendations; competitive race lock preserved."
                    : $"Qualifying consistent with forecast ({residual:+0.00;-0.00}s); single-lap evidence updated, lock preserved.",
            };
        }
    }
}
