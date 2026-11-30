using System;
using F1Racing.AI.Models;
using F1Racing.Policy;
using UnityEngine;

namespace F1Racing.AI.Adaptation
{
    public enum PaceChallengeBand
    {
        Relaxed = 0,     // AI ~0.4 to 1.2s slower per lap than player
        Matched = 1,     // AI within -0.25 to +0.25s per lap of player
        Challenging = 2, // AI ~0.2 to 0.8s faster per lap than player
    }

    public struct PaceBandBounds
    {
        public float MinDeltaS; // T_AI - T_player lower bound (negative = AI faster)
        public float MaxDeltaS; // T_AI - T_player upper bound (positive = AI slower)

        public float Distance(float deltaS)
        {
            if (deltaS < MinDeltaS) return MinDeltaS - deltaS;
            if (deltaS > MaxDeltaS) return deltaS - MaxDeltaS;
            return 0f;
        }

        public static PaceBandBounds For(PaceChallengeBand band) => band switch
        {
            PaceChallengeBand.Relaxed => new PaceBandBounds { MinDeltaS = 0.40f, MaxDeltaS = 1.20f },
            PaceChallengeBand.Challenging => new PaceBandBounds { MinDeltaS = -0.80f, MaxDeltaS = -0.20f },
            _ => new PaceBandBounds { MinDeltaS = -0.25f, MaxDeltaS = 0.25f },
        };
    }

    /// <summary>A07 Support and UncertaintyGate: decides whether M01+M02+M03 forecasts are trustworthy enough for MPC.</summary>
    public static class SupportAndUncertaintyGate
    {
        public const float MaxEnsembleDisagreement = 0.06f;
        public const float MaxCombinedUncertaintyS = 3.5f;

        public static bool Evaluate(
            in CalibrationEvidence evidence,
            bool m01Supported,
            bool m02Supported,
            float ensembleDisagreement,
            float horizonUncertaintyS,
            out string rejectReason)
        {
            if (evidence.EffectiveSampleCount < 1f)
            {
                rejectReason = FairnessReasonCodes.InsufficientCleanData;
                return false;
            }
            if (!m02Supported)
            {
                rejectReason = FairnessReasonCodes.OutsideCalibrationSupport;
                return false;
            }
            if (!m01Supported || !float.IsFinite(ensembleDisagreement) || ensembleDisagreement > MaxEnsembleDisagreement)
            {
                rejectReason = FairnessReasonCodes.PredictionUncertain;
                return false;
            }
            if (!float.IsFinite(horizonUncertaintyS) || horizonUncertaintyS > MaxCombinedUncertaintyS)
            {
                rejectReason = FairnessReasonCodes.PredictionUncertain;
                return false;
            }
            rejectReason = null;
            return true;
        }
    }

    /// <summary>
    /// A08 ConservativeFallback (rule-based non-neural baseline):
    /// Maps clean estimated player pace against M02 AI pace curve (between sessions) or holds current setting when evidence is weak.
    /// Always runs without neural inference!
    /// </summary>
    public static class ConservativeFallbackPlanner
    {
        public static AdaptationProposal ProposeBetweenSession(
            in CalibrationEvidence evidence,
            in ChallengeContext ctx,
            CalibratedAIPaceModel aiModel,
            float trackRefLapS,
            PaceChallengeBand band,
            float nowS)
        {
            if (evidence.Source == EvidenceSourceKind.ManualOrDefaultColdStart || evidence.EffectiveSampleCount < 0.25f)
            {
                return new AdaptationProposal
                {
                    ProposalId = $"FB-{Mathf.RoundToInt(nowS * 100f)}",
                    SessionId = ctx.SessionId,
                    PolicyVersion = ctx.PolicyVersion,
                    CurrentDifficulty = ctx.AcceptedDifficulty,
                    ProposedDifficulty = ctx.AcceptedDifficulty,
                    EffectiveEvidenceCount = evidence.EffectiveSampleCount,
                    Uncertainty = evidence.Uncertainty,
                    CalibrationSupported = aiModel.HasCalibratedTables,
                    IsPreQualifyingConfirmation = true,
                    ExpiryTimeS = nowS + 60f,
                    Source = "ConservativeFallback",
                    Reason = FairnessReasonCodes.PracticeSkippedUsingPrior,
                };
            }

            PaceBandBounds b = PaceBandBounds.For(band);
            float midOffset = 0.5f * (b.MinDeltaS + b.MaxDeltaS);
            float targetAiLapS = evidence.EstimatedPaceNorm * trackRefLapS + midOffset;
            float ruleD = aiModel.DifficultyForTargetLapTime(evidence.TrackId, targetAiLapS, false, trackRefLapS);
            // Conservative shrinkage toward current accepted difficulty when uncertainty is high.
            float trust = Mathf.Clamp01(evidence.EffectiveSampleCount / (evidence.EffectiveSampleCount + 2f));
            float blended = Mathf.Clamp01(Mathf.Lerp(ctx.AcceptedDifficulty, ruleD, trust));

            return new AdaptationProposal
            {
                ProposalId = $"RULE-{Mathf.RoundToInt(nowS * 100f)}",
                SessionId = ctx.SessionId,
                PolicyVersion = ctx.PolicyVersion,
                CurrentDifficulty = ctx.AcceptedDifficulty,
                ProposedDifficulty = blended,
                EffectiveEvidenceCount = evidence.EffectiveSampleCount,
                Uncertainty = evidence.Uncertainty,
                CalibrationSupported = aiModel.HasCalibratedTables,
                IsPreQualifyingConfirmation = true,
                ExpiryTimeS = nowS + 60f,
                Source = "ConservativeFallback",
                Reason = $"rule_lookup(estPace={evidence.EstimatedPaceNorm:F3}, targetAi={targetAiLapS:F2}s)",
            };
        }
    }

    /// <summary>
    /// A04 + A05 + A06 MPCChallengePlanner (architecture B9 &amp; sequence Phase 5):
    /// Minimizes an epistemic-uncertainty-aware finite-horizon objective over H &lt;= 3 laps:
    ///   J = sum_{h=1}^H [ w_p * dist(T_AI,h - T_player,h, B_pace)^2
    ///                   + w_d * (1 + g_e * c_h^2) * (d_h - d_{h-1})^2
    ///                   + w_c * c_h^2 * |d_h - d_{h-1}|
    ///                   + w_u * U_h / T_ref ]
    /// where c_h in [0, 1] measures normalized M01 ensemble disagreement &amp; predictive uncertainty.
    /// Executes zero-allocation two-stage coarse-to-fine candidate search with precomputed M01 player rollouts
    /// and pre-resolved M02 tables, strictly respecting policy permissions, A07 support gates, and A08 fallback.
    /// </summary>
    public sealed class MPCChallengePlanner
    {
        public float PaceWeight = 1.0f;
        public float SmoothnessWeight = 12.0f;
        public float UncertaintyWeight = 0.15f;
        public float EpistemicConservatismGain = 3.5f;
        public float EpistemicStepCautionWeight = 12.0f;
        public int HorizonLaps = 3;

        public float LastObjectiveCost { get; private set; }
        public float LastPredictedUncertaintyS { get; private set; }
        public float LastPredictedDisagreement { get; private set; }

        private static readonly float[] LiveFineFractions = { -1.0f, -0.75f, -0.5f, -0.25f, 0.0f, 0.25f, 0.5f, 0.75f, 1.0f };
        private static readonly float[] TailStepMultipliers = { -1.0f, -0.5f, 0.0f, 0.5f, 1.0f };

        private readonly PlayerPaceEnsembleModel _playerModel;
        private readonly CalibratedAIPaceModel _aiModel;
        private readonly float[] _featureScratch = new float[PlayerPaceEnsembleModel.FeatureCount];
        private readonly float[] _candSeqScratch = new float[3];
        private readonly float[] _playerLapS = new float[3];
        private readonly float[] _playerVarS2 = new float[3];
        private readonly float[] _playerDisagree = new float[3];
        private readonly bool[] _playerSupported = new bool[3];
        private readonly float[] _rollPaceBuf = new float[5];
        private readonly float[] _rollRealBuf = new float[5];
        private readonly float[] _initRecentBuf = new float[5];
        private readonly float[] _initRealMaskBuf = new float[5];
        private readonly float[] _initPredMaskBuf = new float[5];

        public MPCChallengePlanner(PlayerPaceEnsembleModel playerModel, CalibratedAIPaceModel aiModel)
        {
            _playerModel = playerModel;
            _aiModel = aiModel ?? new CalibratedAIPaceModel(null);
        }

        /// <summary>
        /// Computes normalized epistemic caution in [0, 1] from M01 ensemble disagreement (std of member means)
        /// and cumulative horizon predictive uncertainty relative to <see cref="SupportAndUncertaintyGate"/> bounds.
        /// Near 0 when ensemble members agree tightly; smoothly rises toward 1 as epistemic uncertainty approaches the gate.
        /// </summary>
        public static float ComputeEpistemicCaution(float ensembleDisagreement, float horizonUncertaintyS)
        {
            float disagreeRatio = float.IsFinite(ensembleDisagreement)
                ? Mathf.Clamp01(ensembleDisagreement / SupportAndUncertaintyGate.MaxEnsembleDisagreement)
                : 1f;
            float uncRatio = float.IsFinite(horizonUncertaintyS)
                ? Mathf.Clamp01((horizonUncertaintyS - 1.2f) / Mathf.Max(0.5f, SupportAndUncertaintyGate.MaxCombinedUncertaintyS - 1.2f))
                : 1f;
            return Mathf.Max(disagreeRatio, 0.5f * uncRatio);
        }

        /// <summary>A04 ForecastContextBuilder: constructs explicit aligned model state from profile &amp; track context.</summary>
        public static AnalyticalTransitionModel.ForecastState BuildForecastState(
            string trackId,
            float trackRefLapS,
            PlayerProfileSnapshot profile,
            in CalibrationEvidence evidence,
            bool trafficActive,
            bool isQualifying,
            int remainingLaps,
            float cumulativeGapS = float.NaN)
        {
            var recent = new float[5];
            var realMask = new float[5];
            var predMask = new float[5];
            return PopulateForecastState(trackId, trackRefLapS, profile, evidence, trafficActive, isQualifying, remainingLaps, cumulativeGapS, recent, realMask, predMask);
        }

        private static AnalyticalTransitionModel.ForecastState PopulateForecastState(
            string trackId,
            float trackRefLapS,
            PlayerProfileSnapshot profile,
            in CalibrationEvidence evidence,
            bool trafficActive,
            bool isQualifying,
            int remainingLaps,
            float cumulativeGapS,
            float[] recent,
            float[] realMask,
            float[] predMask)
        {
            for (int i = 0; i < 5; i++)
            {
                recent[i] = 0f;
                realMask[i] = 0f;
                predMask[i] = 0f;
            }
            if (profile != null)
            {
                int count = Math.Min(5, profile.RecentCleanPaceNorm.Count);
                for (int i = 0; i < count; i++)
                {
                    recent[i] = profile.RecentCleanPaceNorm[i];
                    realMask[i] = 1f;
                }
            }
            return new AnalyticalTransitionModel.ForecastState
            {
                TrackId = trackId,
                TrackReferenceLapS = trackRefLapS,
                TrafficActive = trafficActive,
                IsQualifying = isQualifying,
                GapAligned = float.IsFinite(cumulativeGapS),
                CumulativeGapS = cumulativeGapS,
                RemainingLaps = Math.Max(1, remainingLaps),
                RealEvidenceCount = evidence.EffectiveSampleCount,
                TrackFamiliarity = profile != null ? profile.GetTrackCleanLaps(trackId) : 0f,
                PersonalCorrectionS = profile != null ? profile.GetTrackCorrectionS(trackId) : 0f,
                RollingCleanPaceNorm = evidence.EstimatedPaceNorm,
                PaceTrendNorm = profile != null ? profile.PaceTrendNorm : 0f,
                PaceVariationNorm = profile != null ? profile.CleanLapVariationNorm : 0.03f,
                RecentPaceNorm = recent,
                RecentRealMask = realMask,
                RecentPredictedMask = predMask,
                AccumulatedVarianceS2 = 0f,
            };
        }

        /// <summary>
        /// Between-session recommendation (PreQualifyingReview): zero-allocation two-stage coarse-to-fine optimization
        /// (Stage 1: 0.05 grid across [0, 1]; Stage 2: 0.005 fine refinement +-0.05 around coarse optimum).
        /// </summary>
        public AdaptationProposal ProposeBetweenSession(
            in CalibrationEvidence evidence,
            PlayerProfileSnapshot profile,
            in ChallengeContext ctx,
            float trackRefLapS,
            PaceChallengeBand band,
            float nowS)
        {
            if (_playerModel == null || !_playerModel.IsAvailable || !_aiModel.HasCalibratedTables || evidence.EffectiveSampleCount < 1f)
                return ConservativeFallbackPlanner.ProposeBetweenSession(evidence, ctx, _aiModel, trackRefLapS, band, nowS);

            PaceBandBounds bounds = PaceBandBounds.For(band);
            int horizon = Mathf.Clamp(HorizonLaps, 1, 3);
            var initState = PopulateForecastState(
                evidence.TrackId, trackRefLapS, profile, evidence,
                trafficActive: false, isQualifying: false, remainingLaps: horizon, cumulativeGapS: float.NaN,
                _initRecentBuf, _initRealMaskBuf, _initPredMaskBuf);

            TrackPaceTable aiTable = _aiModel.ResolveTable(initState.TrackId, initState.TrafficActive);
            PrecomputePlayerHorizon(initState, aiTable, horizon, out float refLapS);

            float bestD = ctx.AcceptedDifficulty;
            float bestCost = float.PositiveInfinity;
            float bestUnc = 1f;
            float bestDisagree = 1f;
            bool bestSupported = false;

            // Stage 1 (Coarse): current accepted difficulty + 21-point 0.05 grid [0.00 .. 1.00]
            EvaluateFixedCandidate(initState, aiTable, refLapS, horizon, ctx.AcceptedDifficulty, ctx.AcceptedDifficulty, bounds, ref bestD, ref bestCost, ref bestUnc, ref bestDisagree, ref bestSupported);
            for (int i = 0; i <= 20; i++)
                EvaluateFixedCandidate(initState, aiTable, refLapS, horizon, i * 0.05f, ctx.AcceptedDifficulty, bounds, ref bestD, ref bestCost, ref bestUnc, ref bestDisagree, ref bestSupported);

            // Stage 2 (Fine): +-0.05 in 0.005 steps around coarse optimum (4x sharper than legacy 0.02 grid)
            float center = bestD;
            for (int k = -10; k <= 10; k++)
            {
                if (k == 0) continue;
                float cand = Mathf.Clamp01(center + k * 0.005f);
                EvaluateFixedCandidate(initState, aiTable, refLapS, horizon, cand, ctx.AcceptedDifficulty, bounds, ref bestD, ref bestCost, ref bestUnc, ref bestDisagree, ref bestSupported);
            }

            LastObjectiveCost = bestCost;
            LastPredictedUncertaintyS = bestUnc;
            LastPredictedDisagreement = bestDisagree;

            if (!SupportAndUncertaintyGate.Evaluate(evidence, bestSupported, _aiModel.HasCalibratedTables, bestDisagree, bestUnc, out string gateReason))
            {
                AdaptationProposal fb = ConservativeFallbackPlanner.ProposeBetweenSession(evidence, ctx, _aiModel, trackRefLapS, band, nowS);
                fb.Reason = $"fallback({gateReason}) -> {fb.Reason}";
                return fb;
            }

            return new AdaptationProposal
            {
                ProposalId = $"MPC-PRE-{Mathf.RoundToInt(nowS * 100f)}",
                SessionId = ctx.SessionId,
                PolicyVersion = ctx.PolicyVersion,
                CurrentDifficulty = ctx.AcceptedDifficulty,
                ProposedDifficulty = bestD,
                EffectiveEvidenceCount = evidence.EffectiveSampleCount,
                Uncertainty = bestDisagree,
                CalibrationSupported = bestSupported,
                IsPreQualifyingConfirmation = true,
                ExpiryTimeS = nowS + 60f,
                Source = "MPCChallengePlanner",
                Reason = $"mpc_between_session(d={bestD:F3}, J={bestCost:F3}, unc={bestUnc:F2}s, dis={bestDisagree:F4})",
            };
        }

        /// <summary>
        /// Live adaptive-training race step (A05/A06): zero-allocation two-stage coarse-to-fine optimization over
        /// policy-feasible difficulty sequences over H &lt;= 3 decision points, strictly respecting competitive locks and
        /// MaxLiveStep bounds. Precomputes the H-step M01 player rollout once and pre-resolves the M02 pace table.
        /// </summary>
        public AdaptationProposal ProposeLiveStep(
            in CalibrationEvidence evidence,
            PlayerProfileSnapshot profile,
            in ChallengeContext ctx,
            float trackRefLapS,
            PaceChallengeBand band,
            bool trafficActive,
            float cumulativeGapS,
            float nowS)
        {
            // Competitive session or qualifying: immediately propose hold (never optimize locked sessions).
            if (ctx.Session == SessionType.Qualifying || (ctx.Session == SessionType.Race && ctx.Mode == ChallengeMode.CompetitiveSeason && ctx.CompetitiveLockActive))
            {
                return new AdaptationProposal
                {
                    ProposalId = $"HOLD-{Mathf.RoundToInt(nowS * 100f)}",
                    SessionId = ctx.SessionId,
                    PolicyVersion = ctx.PolicyVersion,
                    CurrentDifficulty = ctx.AcceptedDifficulty,
                    ProposedDifficulty = ctx.AcceptedDifficulty,
                    EffectiveEvidenceCount = evidence.EffectiveSampleCount,
                    Uncertainty = evidence.Uncertainty,
                    CalibrationSupported = _aiModel.HasCalibratedTables,
                    IsPlayerLapBoundary = true,
                    ExpiryTimeS = nowS + 10f,
                    Source = "MPCChallengePlanner",
                    Reason = FairnessReasonCodes.LockedCompetitiveSession,
                };
            }

            int horizon = Mathf.Clamp(Math.Min(HorizonLaps, Math.Max(1, ctx.TotalSessionLaps - ctx.CompletedPlayerLaps - ctx.FinalLapsFreezeCount)), 1, 3);
            var initState = PopulateForecastState(
                evidence.TrackId, trackRefLapS, profile, evidence,
                trafficActive, isQualifying: false, remainingLaps: horizon, cumulativeGapS,
                _initRecentBuf, _initRealMaskBuf, _initPredMaskBuf);
            PaceBandBounds bounds = PaceBandBounds.For(band);
            TrackPaceTable aiTable = _aiModel.ResolveTable(initState.TrackId, initState.TrafficActive);
            PrecomputePlayerHorizon(initState, aiTable, horizon, out float refLapS);

            float step = Mathf.Clamp(ctx.MaxLiveStep, 0.005f, 0.05f);
            float baseD = ctx.AcceptedDifficulty;
            float bestFirstD = baseD;
            float bestCost = float.PositiveInfinity;
            float bestUnc = 1f;
            float bestDisagree = 1f;
            bool bestSupported = false;

            // Stage 1 (Coarse): exhaustive 3^H search over {-step, 0, +step}
            int seqCount = horizon == 1 ? 3 : horizon == 2 ? 9 : 27;
            for (int code = 0; code < seqCount; code++)
            {
                int tmp = code;
                float dPrev = baseD;
                for (int h = 0; h < horizon; h++)
                {
                    int a = tmp % 3;
                    float delta = a == 0 ? -step : a == 2 ? step : 0f;
                    dPrev = Mathf.Clamp01(dPrev + delta);
                    _candSeqScratch[h] = dPrev;
                    tmp /= 3;
                }

                EvaluateSequenceCandidate(initState, aiTable, refLapS, baseD, horizon, bounds, ref bestFirstD, ref bestCost, ref bestUnc, ref bestDisagree, ref bestSupported);
            }

            // Stage 2 (Fine): refine first-step difficulty across 0.25*step sub-steps in [-step, +step]
            // paired with policy-feasible tail continuations so MPC never overshoots a narrow target band.
            for (int i0 = 0; i0 < LiveFineFractions.Length; i0++)
            {
                float d0 = Mathf.Clamp01(baseD + LiveFineFractions[i0] * step);
                _candSeqScratch[0] = d0;

                if (horizon == 1)
                {
                    EvaluateSequenceCandidate(initState, aiTable, refLapS, baseD, 1, bounds, ref bestFirstD, ref bestCost, ref bestUnc, ref bestDisagree, ref bestSupported);
                }
                else if (horizon == 2)
                {
                    for (int i1 = 0; i1 < TailStepMultipliers.Length; i1++)
                    {
                        _candSeqScratch[1] = Mathf.Clamp01(d0 + TailStepMultipliers[i1] * step);
                        EvaluateSequenceCandidate(initState, aiTable, refLapS, baseD, 2, bounds, ref bestFirstD, ref bestCost, ref bestUnc, ref bestDisagree, ref bestSupported);
                    }
                }
                else
                {
                    // Coarse and half-step tails from d0 (all strictly policy-feasible with |d_h - d_{h-1}| <= step).
                    for (int i1 = 0; i1 < TailStepMultipliers.Length; i1++)
                    {
                        float d1 = Mathf.Clamp01(d0 + TailStepMultipliers[i1] * step);
                        _candSeqScratch[1] = d1;
                        for (int a2 = -1; a2 <= 1; a2++)
                        {
                            _candSeqScratch[2] = Mathf.Clamp01(d1 + a2 * step);
                            EvaluateSequenceCandidate(initState, aiTable, refLapS, baseD, 3, bounds, ref bestFirstD, ref bestCost, ref bestUnc, ref bestDisagree, ref bestSupported);
                        }
                    }
                }
            }

            LastObjectiveCost = bestCost;
            LastPredictedUncertaintyS = bestUnc;
            LastPredictedDisagreement = bestDisagree;

            if (!SupportAndUncertaintyGate.Evaluate(evidence, bestSupported, _aiModel.HasCalibratedTables, bestDisagree, bestUnc, out string reject))
            {
                return new AdaptationProposal
                {
                    ProposalId = $"HOLD-GATE-{Mathf.RoundToInt(nowS * 100f)}",
                    SessionId = ctx.SessionId,
                    PolicyVersion = ctx.PolicyVersion,
                    CurrentDifficulty = ctx.AcceptedDifficulty,
                    ProposedDifficulty = ctx.AcceptedDifficulty,
                    EffectiveEvidenceCount = evidence.EffectiveSampleCount,
                    Uncertainty = bestDisagree,
                    CalibrationSupported = bestSupported,
                    IsPlayerLapBoundary = true,
                    ExpiryTimeS = nowS + 10f,
                    Source = "ConservativeFallback",
                    Reason = reject,
                };
            }

            return new AdaptationProposal
            {
                ProposalId = $"MPC-LIVE-{Mathf.RoundToInt(nowS * 100f)}",
                SessionId = ctx.SessionId,
                PolicyVersion = ctx.PolicyVersion,
                CurrentDifficulty = ctx.AcceptedDifficulty,
                ProposedDifficulty = bestFirstD,
                EffectiveEvidenceCount = evidence.EffectiveSampleCount,
                Uncertainty = bestDisagree,
                CalibrationSupported = bestSupported,
                IsPlayerLapBoundary = true,
                ExpiryTimeS = nowS + 10f,
                Source = "MPCChallengePlanner",
                Reason = $"mpc_live(d={bestFirstD:F3}, H={horizon}, J={bestCost:F3}, dis={bestDisagree:F4})",
            };
        }

        /// <summary>Runs M01 once across H steps (zero per-candidate neural recomputation &amp; zero per-step GC).</summary>
        private void PrecomputePlayerHorizon(in AnalyticalTransitionModel.ForecastState initState, TrackPaceTable aiTable, int horizon, out float refS)
        {
            CalibratedAIPaceModel.QueryResult refQ = _aiModel.PredictResolved(aiTable, 0.5f, initState.TrafficActive, initState.TrackReferenceLapS, initState.TrackId);
            refS = refQ.ReferenceLapTimeS > 5f ? refQ.ReferenceLapTimeS : Mathf.Max(5f, initState.TrackReferenceLapS);

            for (int i = 0; i < 5; i++)
            {
                _rollPaceBuf[i] = initState.RecentPaceNorm != null && i < initState.RecentPaceNorm.Length ? initState.RecentPaceNorm[i] : 0f;
                _rollRealBuf[i] = initState.RecentRealMask != null && i < initState.RecentRealMask.Length ? initState.RecentRealMask[i] : 0f;
            }

            for (int h = 0; h < horizon; h++)
            {
                for (int i = 0; i < 5; i++)
                {
                    _featureScratch[i] = _rollPaceBuf[i];
                    _featureScratch[5 + i] = _rollRealBuf[i];
                }
                _featureScratch[10] = initState.RollingCleanPaceNorm;
                _featureScratch[11] = Mathf.Clamp(initState.PaceTrendNorm, -0.25f, 0.25f);
                _featureScratch[12] = Mathf.Clamp(initState.PaceVariationNorm, 0f, 0.30f);
                _featureScratch[13] = Mathf.Clamp01(initState.TrackFamiliarity / 20f);
                _featureScratch[14] = initState.TrafficActive ? 1f : 0f;
                _featureScratch[15] = initState.IsQualifying ? 1f : 0f;

                float normMean, stdNorm, disagree;
                bool supported;
                if (_playerModel != null && _playerModel.IsAvailable)
                {
                    PlayerPaceEnsembleModel.Prediction p = _playerModel.Predict(_featureScratch);
                    if (p.Valid)
                    {
                        normMean = p.NormalizedPaceMean;
                        stdNorm = p.TotalStd;
                        disagree = p.EnsembleDisagreement;
                        supported = p.InSupport;
                    }
                    else
                    {
                        normMean = initState.RollingCleanPaceNorm;
                        stdNorm = Mathf.Max(0.04f, initState.PaceVariationNorm + 0.05f);
                        disagree = 0.25f;
                        supported = false;
                    }
                }
                else
                {
                    normMean = initState.RollingCleanPaceNorm;
                    stdNorm = Mathf.Max(0.03f, initState.PaceVariationNorm + 0.04f);
                    disagree = 0f;
                    supported = false;
                }

                float predLapS = normMean * refS + initState.PersonalCorrectionS;
                _playerLapS[h] = predLapS;
                float stdS = stdNorm * refS;
                _playerVarS2[h] = stdS * stdS;
                _playerDisagree[h] = disagree;
                _playerSupported[h] = supported;

                // Roll history window forward with real_mask[0] = 0 (NEVER increment real evidence count!)
                for (int i = 4; i >= 1; i--)
                {
                    _rollPaceBuf[i] = _rollPaceBuf[i - 1];
                    _rollRealBuf[i] = _rollRealBuf[i - 1];
                }
                _rollPaceBuf[0] = predLapS / refS;
                _rollRealBuf[0] = 0f;
            }
        }

        private void EvaluateFixedCandidate(
            in AnalyticalTransitionModel.ForecastState initState,
            TrackPaceTable aiTable,
            float refLapS,
            int horizon,
            float candidateD,
            float prevD,
            in PaceBandBounds bounds,
            ref float bestD,
            ref float bestCost,
            ref float bestUnc,
            ref float bestDisagree,
            ref bool bestSupported)
        {
            for (int h = 0; h < horizon; h++) _candSeqScratch[h] = candidateD;
            EvaluateSequenceCandidate(initState, aiTable, refLapS, prevD, horizon, bounds, ref bestD, ref bestCost, ref bestUnc, ref bestDisagree, ref bestSupported);
        }

        private void EvaluateSequenceCandidate(
            in AnalyticalTransitionModel.ForecastState initState,
            TrackPaceTable aiTable,
            float refLapS,
            float d0,
            int horizon,
            in PaceBandBounds bounds,
            ref float bestFirstD,
            ref float bestCost,
            ref float bestUnc,
            ref float bestDisagree,
            ref bool bestSupported)
        {
            float cost = RolloutSequenceCostPrecomputed(initState, aiTable, refLapS, d0, _candSeqScratch, horizon, bounds, out float maxUnc, out float maxDisagree, out bool allSup);
            if (cost < bestCost)
            {
                bestCost = cost;
                bestFirstD = _candSeqScratch[0];
                bestUnc = maxUnc;
                bestDisagree = maxDisagree;
                bestSupported = allSup;
            }
        }

        private float RolloutSequenceCostPrecomputed(
            in AnalyticalTransitionModel.ForecastState initState,
            TrackPaceTable aiTable,
            float refLapS,
            float d0,
            float[] seq,
            int horizon,
            in PaceBandBounds bounds,
            out float maxUncS,
            out float maxDisagree,
            out bool allSupported)
        {
            float totalJ = 0f;
            float prevD = d0;
            float accumVarS2 = initState.AccumulatedVarianceS2;
            float invRef = 1f / Mathf.Max(10f, refLapS);
            maxUncS = 0f;
            maxDisagree = 0f;
            allSupported = true;

            for (int h = 0; h < horizon; h++)
            {
                float d = seq[h];
                CalibratedAIPaceModel.QueryResult aiQ = _aiModel.PredictResolved(aiTable, d, initState.TrafficActive, refLapS, initState.TrackId);
                accumVarS2 += _playerVarS2[h] + aiQ.StdLapTimeS * aiQ.StdLapTimeS;
                float stepUncS = Mathf.Sqrt(accumVarS2);

                float paceDelta = aiQ.ExpectedLapTimeS - _playerLapS[h];
                float bandErr = bounds.Distance(paceDelta);
                float diffDelta = d - prevD;

                // Epistemic-uncertainty-aware conservatism: scales step penalties smoothly with M01 disagreement/std.
                float caution = ComputeEpistemicCaution(_playerDisagree[h], stepUncS);
                float cautionSq = caution * caution;
                float effSmoothness = SmoothnessWeight * (1f + EpistemicConservatismGain * cautionSq);
                float stepCaution = EpistemicStepCautionWeight * cautionSq * Mathf.Abs(diffDelta);

                totalJ += PaceWeight * bandErr * bandErr
                        + effSmoothness * diffDelta * diffDelta
                        + stepCaution
                        + UncertaintyWeight * (stepUncS * invRef);

                if (stepUncS > maxUncS) maxUncS = stepUncS;
                if (_playerDisagree[h] > maxDisagree) maxDisagree = _playerDisagree[h];
                allSupported &= _playerSupported[h] && aiQ.Supported;
                prevD = d;
            }
            return totalJ;
        }
    }
}
