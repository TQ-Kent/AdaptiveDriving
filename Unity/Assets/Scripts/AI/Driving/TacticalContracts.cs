using System;
using System.Collections.Generic;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>Selectable D04 tactical driver variants (architecture v1.2 §2 &amp; sequence Phase 2-4).</summary>
    public enum TacticalVariant
    {
        Scripted = 0,
        NonInteractiveLookahead = 1,
        ActionConditionedTemplate = 2,
        ActionConditionedNeural = 3,
        Lattice = 4, // 7 lanes across the track rolled out against predicted cars (LatticePlanner.cs)
    }

    /// <summary>Plausible opponent tactical responses rolled out by D04d (architecture v1.2 §2).</summary>
    public enum OpponentResponse
    {
        HoldLine = 0,
        DefendInside = 1,
        LateBrake = 2,
        Switchback = 3,
        YieldBackOut = 4,
    }

    /// <summary>
    /// D04a DuelContextBuilder output: timestamped track-relative snapshot of one relevant duel opponent.
    /// Uses strictly observable state only — never future or private player inputs.
    /// </summary>
    [Serializable]
    public struct DuelSnapshot
    {
        public float TimestampS;
        public string SelfId;
        public string OpponentId;
        public bool OpponentIsAhead;
        public int Lap;
        public float SplineM;
        public float LoopM;
        public float TrackHalfWidthM;
        public float Curvature;

        // Self observable state
        public float SelfSpeedMs;
        public float SelfLateralM;
        public float SelfSide;         // -1 left, 0 line, +1 right
        public float SelfBrakeDecelMs2;
        public float SelfDragScale;

        // Opponent observable state
        public bool HasOpponent;
        public float GapM;             // positive = opponent ahead, negative = opponent behind
        public float OpponentSpeedMs;
        public float OpponentLateralM;
        public float OpponentSide;     // -1 left, 0 line, +1 right
        public float ClosingSpeedMs;   // positive = closing toward opponent (when ahead) or opponent closing (when behind)
        public bool HasOverlap;        // longitudinal overlap within car length

        // Lane occupancy and track context
        public bool LeftFree, LineFree, RightFree;
        public bool LeftClear, LineClear, RightClear;
        public bool LineMergeFree;
        public bool SBend;
        public bool InCorner;
        public bool Calm;
        public int NearbyTrafficCount; // extra cars within duel range besides primary opponent

        // Next braking zone / corner geometry & F1 sporting rules state
        public float CornerSide;       // -1 left, +1 right, 0 straight
        public float BrakeInM;
        public float CornerExitM;
        public bool InBrakingZone;     // F1 rule: no lateral direction changes under braking
        public int DefensiveMovesOnStraight; // F1 rule: at most 1 defensive move per straight (no weaving)

        // Current tactical commitment
        public Maneuver CurrentCommitment;
        public float CommitmentRemainingS;

        public float AbsGapM => Mathf.Abs(GapM);
        public bool MultiCarTraffic => NearbyTrafficCount >= 2;
    }

    /// <summary>
    /// D04b PlayerStyleEstimator output: context-specific opponent tendencies from observed encounters.
    /// Starts from a neutral prior when new; never inferred from skipped practice or imagined rollouts.
    /// </summary>
    [Serializable]
    public struct OpponentStyleEstimate
    {
        public const int ResponseCount = 5;

        public string OpponentId;
        public int SupportCount;
        public float Uncertainty;       // 1.0 = neutral prior / no evidence, approaches 0 with observations
        public bool IsNeutralPrior;

        // Posterior probability distribution over OpponentResponse
        public float PHoldLine;
        public float PDefendInside;
        public float PLateBrake;
        public float PSwitchback;
        public float PYieldBackOut;

        public float ProbabilityOf(OpponentResponse r) => r switch
        {
            OpponentResponse.HoldLine => PHoldLine,
            OpponentResponse.DefendInside => PDefendInside,
            OpponentResponse.LateBrake => PLateBrake,
            OpponentResponse.Switchback => PSwitchback,
            OpponentResponse.YieldBackOut => PYieldBackOut,
            _ => 0f,
        };

        public static OpponentStyleEstimate Neutral(string opponentId = "")
        {
            return new OpponentStyleEstimate
            {
                OpponentId = opponentId ?? "",
                SupportCount = 0,
                Uncertainty = 1f,
                IsNeutralPrior = true,
                PHoldLine = 0.36f,
                PDefendInside = 0.22f,
                PLateBrake = 0.18f,
                PSwitchback = 0.14f,
                PYieldBackOut = 0.10f,
            };
        }

        public static OpponentStyleEstimate FromProfile(string opponentId, float hold, float defend, float lateBrake, float switchback, float yield, int support)
        {
            float sum = Mathf.Max(1e-5f, hold + defend + lateBrake + switchback + yield);
            return new OpponentStyleEstimate
            {
                OpponentId = opponentId ?? "",
                SupportCount = Math.Max(0, support),
                Uncertainty = 1f / (1f + Mathf.Max(0, support) * 0.25f),
                IsNeutralPrior = support <= 0,
                PHoldLine = hold / sum,
                PDefendInside = defend / sum,
                PLateBrake = lateBrake / sum,
                PSwitchback = switchback / sum,
                PYieldBackOut = yield / sum,
            };
        }
    }

    /// <summary>D04c structured maneuver candidate.</summary>
    [Serializable]
    public struct ManeuverCandidate
    {
        public Maneuver Maneuver;
        public float TargetSide;       // -1 left, 0 racing line, +1 right
        public bool LateBraking;
        public float PaceScale;        // <= 1.0 within approved difficulty config
        public float HorizonM;
    }

    /// <summary>Outcome forecast for one opponent-response branch conditioned on an AI candidate.</summary>
    public sealed class ResponseBranchForecast
    {
        public OpponentResponse Response;
        public float Weight;
        public float ExitMarginS;          // > 0 means self reaches horizon before opponent
        public float ExitSpeedAdvantageMs; // self exit speed minus opponent exit speed
        public float MinClearanceM;
        public float RiskScore;            // 0 = clean, higher = contact / boundary / tight overlap risk
        public bool TrackBoundaryViolation;
        public bool InsufficientRoom;
        public bool Valid;

        public void Reset(OpponentResponse response, float weight)
        {
            Response = response;
            Weight = weight;
            ExitMarginS = 0f;
            ExitSpeedAdvantageMs = 0f;
            MinClearanceM = float.PositiveInfinity;
            RiskScore = 0f;
            TrackBoundaryViolation = false;
            InsufficientRoom = false;
            Valid = true;
        }
    }

    /// <summary>D04d aggregated forecast across weighted opponent-response branches for one candidate.</summary>
    public sealed class CandidateForecast
    {
        public ManeuverCandidate Candidate;
        public bool Feasible;
        public bool Supported;
        public bool UsedNeuralResponse;
        public string RejectReason;
        public float ExpectedMarginS;
        public float ExpectedExitSpeedAdvantageMs;
        public float ExpectedRisk;
        public float MinClearanceAcrossBranchesM;
        public float UtilityScore;
        public float ResponseEntropy;
        public float EpistemicJs;
        public readonly List<ResponseBranchForecast> Branches = new List<ResponseBranchForecast>(5);

        public void Reset(in ManeuverCandidate candidate, bool supported)
        {
            Candidate = candidate;
            Feasible = true;
            Supported = supported;
            UsedNeuralResponse = false;
            RejectReason = null;
            ExpectedMarginS = 0f;
            ExpectedExitSpeedAdvantageMs = 0f;
            ExpectedRisk = 0f;
            MinClearanceAcrossBranchesM = float.PositiveInfinity;
            UtilityScore = 0f;
            ResponseEntropy = 0f;
            EpistemicJs = 0f;
            Branches.Clear();
        }
    }

    /// <summary>D04e final ranked tactical plan with expiry, abort conditions, diagnostics, and fallback flag.</summary>
    public sealed class ManeuverPlan
    {
        public TacticalVariant Variant;
        public Maneuver Maneuver;
        public float TargetSide;
        public bool LateBraking;
        public float PaceScale = 1f;
        public float ExpiryTimeS;
        public float HorizonM;
        public bool Started;
        public bool Ended;
        public bool UsedFallback;
        public bool UsedNeuralModel;
        public float ExpectedMarginS;
        public float RiskScore;
        public float EpistemicJs;
        public string AbortReason;
        public string Reason;
        public DuelSnapshot Snapshot;
        public OpponentStyleEstimate Style;
        public readonly List<CandidateForecast> Candidates = new List<CandidateForecast>(6);

        public void Reset(TacticalVariant variant, in DuelSnapshot snapshot, in OpponentStyleEstimate style, float targetSide, float expiryTimeS)
        {
            Variant = variant;
            Maneuver = Maneuver.HoldLine;
            TargetSide = targetSide;
            LateBraking = false;
            PaceScale = 1f;
            ExpiryTimeS = expiryTimeS;
            HorizonM = 0f;
            Started = false;
            Ended = false;
            UsedFallback = false;
            UsedNeuralModel = false;
            ExpectedMarginS = 0f;
            RiskScore = 0f;
            EpistemicJs = 0f;
            AbortReason = null;
            Reason = null;
            Snapshot = snapshot;
            Style = style;
            Candidates.Clear();
        }
    }

    /// <summary>
    /// Structured v1.2 encounter log record emitted on every completed tactical encounter.
    /// Used both for auditing/evaluation and as training data from AI-vs-AI races (Phase 4).
    /// </summary>
    [Serializable]
    public struct TacticalEncounterRecord
    {
        public string EncounterId;
        public float TimestampS;
        public string TrackId;
        public string DriverVersion;
        public string DriverId;
        public string OpponentId;
        public TacticalVariant Variant;
        public int Lap;
        public float SplineM;
        public float GapM;
        public float SelfSpeedMs;
        public float OpponentSpeedMs;
        public float ClosingSpeedMs;
        public float SelfSide;
        public float OpponentSide;
        public float CornerSide;
        public float BrakeInM;
        public float Curvature;
        public int TrafficCount;
        public bool OpponentIsAhead;

        // Style estimate at encounter start
        public int StyleSupport;
        public float StylePHold;
        public float StylePDefend;
        public float StylePLateBrake;
        public float StylePSwitchback;
        public float StylePYield;

        // Decision & forecast
        public Maneuver ProposedManeuver;
        public Maneuver ExecutedManeuver;
        public float TargetSide;
        public bool LateBraking;
        public float PredictedMarginS;
        public float PredictedRisk;
        public bool UsedNeuralResponse;
        public bool UsedFallback;
        public string RejectedSummary;

        // Observed actual outcome (learned from observed reality, never imagined branches)
        public OpponentResponse ObservedResponse;
        public float SafetyOverrideS;
        public bool HadContact;
        public bool HadOffTrack;
        public bool Aborted;
        public string AbortReason;
        public string Outcome; // "passed", "kept_ahead", "still_behind", "passed_by", "aborted", "reset"
    }
}
