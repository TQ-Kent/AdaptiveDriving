using System;
using System.Collections.Generic;
using F1Racing.AI.Driving;
using UnityEngine;

namespace F1Racing.Policy
{
    public enum ChallengeMode
    {
        CompetitiveSeason = 0, // Default: locked from qualifying through race completion
        AdaptiveTraining = 1,  // Opt-in: bounded live adjustments at permitted player-lap boundaries
    }

    public enum SessionType { FP1, FP2, FP3, Qualifying, Race }

    public enum SessionStatus { NotStarted, InProgress, Completed, EndedEarly, Skipped }

    public enum GovernorOutcome { Approved, ClampedAndApproved, Held, Rejected, Queued }

    /// <summary>Exact reason codes specified in architecture v1.1/v1.2 B12.</summary>
    public static class FairnessReasonCodes
    {
        public const string Approved = "APPROVED";
        public const string ClampedToStepLimit = "CLAMPED_TO_STEP_LIMIT";
        public const string LockedCompetitiveSession = "LOCKED_COMPETITIVE_SESSION";
        public const string InsufficientCleanData = "INSUFFICIENT_CLEAN_DATA";
        public const string PracticeSkippedUsingPrior = "PRACTICE_SKIPPED_USING_PRIOR";
        public const string RecentIncident = "RECENT_INCIDENT";
        public const string CooldownActive = "COOLDOWN_ACTIVE";
        public const string ClosingRaceFreeze = "CLOSING_RACE_FREEZE";
        public const string OutsideCalibrationSupport = "OUTSIDE_CALIBRATION_SUPPORT";
        public const string PredictionUncertain = "PREDICTION_UNCERTAIN";
        public const string StalePolicyVersion = "STALE_POLICY_VERSION";
        public const string ExpiredProposal = "EXPIRED_PROPOSAL";
        public const string QualifyingReviewLockPreserved = "QUALIFYING_REVIEW_LOCK_PRESERVED";
        public const string NoSupportedCandidate = "NO_SUPPORTED_CANDIDATE";
        public const string InvalidValue = "INVALID_VALUE";
        public const string NotAtBoundary = "NOT_AT_APPLICATION_BOUNDARY";
    }

    /// <summary>Immutable snapshot of G12 ChallengePolicyService state consumed by planner, governor, and applier.</summary>
    [Serializable]
    public struct ChallengeContext
    {
        public ChallengeMode Mode;
        public SessionType Session;
        public string SessionId;
        public int PolicyVersion;
        public bool CompetitiveLockActive;
        public bool ConfirmationCompleted;
        public float AcceptedDifficulty;
        public int CompletedPlayerLaps;
        public int TotalSessionLaps;
        public int CleanLapsSinceLastIncident;
        public int LapsSinceLastDifficultyChange;
        public float MaxLiveStep;         // provisional default 0.02
        public int LiveCooldownLaps;      // provisional default 2
        public int FinalLapsFreezeCount;  // provisional default 2
        public int MinCleanLapsAfterIncident; // provisional default 1
    }

    /// <summary>A09 AdaptationProposal: non-authoritative candidate decision submitted to A10 FairnessGovernor.</summary>
    [Serializable]
    public struct AdaptationProposal
    {
        public string ProposalId;
        public string SessionId;
        public int PolicyVersion;
        public float CurrentDifficulty;
        public float ProposedDifficulty;
        public float EffectiveEvidenceCount;
        public float Uncertainty;
        public bool CalibrationSupported;
        public bool IsPreQualifyingConfirmation;
        public bool IsPlayerLapBoundary;
        public float ExpiryTimeS;
        public string Source; // "MPCChallengePlanner" | "ConservativeFallback" | "ManualPlayer"
        public string Reason;
    }

    /// <summary>A10 -> A11 authorized configuration write token.</summary>
    [Serializable]
    public struct ApprovedDifficultyConfig
    {
        public string ApprovalId;
        public string SessionId;
        public int PolicyVersion;
        public float ApprovedDifficulty;
        public float ExpiryTimeS;
        public GovernorOutcome Outcome;
        public string ReasonCode;
    }

    /// <summary>O05 DecisionAuditRecord: immutable audit trail for every proposal evaluated by FairnessGovernor.</summary>
    [Serializable]
    public struct DecisionAuditRecord
    {
        public float TimestampS;
        public string SessionId;
        public int PolicyVersion;
        public float OldDifficulty;
        public float ProposedDifficulty;
        public float ApprovedDifficulty;
        public float EvidenceCount;
        public float Uncertainty;
        public GovernorOutcome Outcome;
        public string ReasonCode;
        public string Source;
    }

    /// <summary>O05 DecisionAuditLog: records every accept/reject/clamp/hold/queue decision for fairness auditing.</summary>
    public sealed class DecisionAuditLog
    {
        private readonly List<DecisionAuditRecord> _records = new List<DecisionAuditRecord>();
        public IReadOnlyList<DecisionAuditRecord> Records => _records;

        public void Record(in DecisionAuditRecord rec) => _records.Add(rec);
        public void Clear() => _records.Clear();
    }

    /// <summary>
    /// G12 ChallengePolicyService: authoritative owner of challenge mode, competitive lock, policy version,
    /// incident hold, cooldown, and permitted change windows.
    /// </summary>
    public sealed class ChallengePolicyService
    {
        public ChallengeMode Mode { get; private set; } = ChallengeMode.CompetitiveSeason;
        public SessionType Session { get; private set; } = SessionType.FP1;
        public string SessionId { get; private set; } = "weekend1-fp1";
        public int PolicyVersion { get; private set; } = 1;
        public bool CompetitiveLockActive { get; private set; }
        public bool ConfirmationCompleted { get; private set; }
        public float AcceptedDifficulty { get; private set; } = 0.5f;

        public int CompletedPlayerLaps { get; private set; }
        public int TotalSessionLaps { get; private set; } = 5;
        public int CleanLapsSinceLastIncident { get; private set; } = 99;
        public int LapsSinceLastDifficultyChange { get; private set; } = 99;

        // Provisional v1.1/v1.2 defaults (spec A10).
        public float MaxLiveStep = 0.02f;
        public int LiveCooldownLaps = 2;
        public int FinalLapsFreezeCount = 2;
        public int MinCleanLapsAfterIncident = 1;

        public void ConfigureMode(ChallengeMode mode)
        {
            Mode = mode;
            PolicyVersion++;
        }

        public void BeginSession(SessionType session, string sessionId, int totalLaps = 5)
        {
            Session = session;
            SessionId = sessionId ?? session.ToString();
            TotalSessionLaps = Math.Max(1, totalLaps);
            CompletedPlayerLaps = 0;
            LapsSinceLastDifficultyChange = LiveCooldownLaps;
            CleanLapsSinceLastIncident = MinCleanLapsAfterIncident;
            PolicyVersion++;

            // Competitive lock stays active through Qualifying and Race once confirmed at PreQualifyingReview.
            if (session == SessionType.FP1 || session == SessionType.FP2 || session == SessionType.FP3)
            {
                CompetitiveLockActive = false;
                ConfirmationCompleted = false;
            }
        }

        /// <summary>PreQualifyingReview confirmation: locks main difficulty for Qualifying and Race.</summary>
        public void ConfirmAndLockPreQualifying(float chosenDifficulty)
        {
            AcceptedDifficulty = float.IsFinite(chosenDifficulty) ? Mathf.Clamp01(chosenDifficulty) : 0.5f;
            ConfirmationCompleted = true;
            CompetitiveLockActive = true;
            PolicyVersion++;
        }

        public void RecordPlayerLapCompleted(bool hadIncident)
        {
            CompletedPlayerLaps++;
            LapsSinceLastDifficultyChange++;
            if (hadIncident) CleanLapsSinceLastIncident = 0;
            else CleanLapsSinceLastIncident++;
        }

        internal void NotifyApprovedDifficultyApplied(float newDifficulty)
        {
            AcceptedDifficulty = Mathf.Clamp01(newDifficulty);
            LapsSinceLastDifficultyChange = 0;
        }

        public ChallengeContext Snapshot() => new ChallengeContext
        {
            Mode = Mode,
            Session = Session,
            SessionId = SessionId,
            PolicyVersion = PolicyVersion,
            CompetitiveLockActive = CompetitiveLockActive,
            ConfirmationCompleted = ConfirmationCompleted,
            AcceptedDifficulty = AcceptedDifficulty,
            CompletedPlayerLaps = CompletedPlayerLaps,
            TotalSessionLaps = TotalSessionLaps,
            CleanLapsSinceLastIncident = CleanLapsSinceLastIncident,
            LapsSinceLastDifficultyChange = LapsSinceLastDifficultyChange,
            MaxLiveStep = MaxLiveStep,
            LiveCooldownLaps = LiveCooldownLaps,
            FinalLapsFreezeCount = FinalLapsFreezeCount,
            MinCleanLapsAfterIncident = MinCleanLapsAfterIncident,
        };
    }

    /// <summary>
    /// A10 FairnessGovernor (architecture v1.1/v1.2 A10): independent authorization service in Racing.Policy.
    /// Rejects or holds any proposal that violates competitive locks, policy versions, expiry, incident holds,
    /// cooldowns, closing-race freezes, calibration support, or step limits. Logs every decision to O05.
    /// </summary>
    public sealed class FairnessGovernor
    {
        public const float MaxAllowedUncertaintyForLiveUpdate = 0.14f;
        private readonly DecisionAuditLog _audit;
        private int _approvalSeq;

        public DecisionAuditLog AuditLog => _audit;

        public FairnessGovernor(DecisionAuditLog audit = null)
        {
            _audit = audit ?? new DecisionAuditLog();
        }

        public ApprovedDifficultyConfig Evaluate(in AdaptationProposal p, in ChallengeContext ctx, float nowS)
        {
            // 1. Validate finite value and bounds.
            if (!float.IsFinite(p.ProposedDifficulty) || p.ProposedDifficulty < 0f || p.ProposedDifficulty > 1f)
                return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Rejected, FairnessReasonCodes.InvalidValue);

            // 2. Policy & session version check (rejects stale queued proposals after session/lock transitions!).
            if (p.PolicyVersion != ctx.PolicyVersion || !string.Equals(p.SessionId, ctx.SessionId, StringComparison.Ordinal))
                return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Rejected, FairnessReasonCodes.StalePolicyVersion);

            // 3. Expiry check.
            if (p.ExpiryTimeS > 0f && nowS > p.ExpiryTimeS)
                return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Rejected, FairnessReasonCodes.ExpiredProposal);

            // 4. Pre-qualifying explicit confirmation path (always allowed before lock is engaged).
            if (p.IsPreQualifyingConfirmation && !ctx.CompetitiveLockActive)
                return Emit(p, ctx, nowS, p.ProposedDifficulty, GovernorOutcome.Approved, FairnessReasonCodes.Approved);

            // 5. Mode & session permission check:
            //    - CompetitiveSeason locks Qualifying and Race completely (ZERO main-difficulty writes!).
            //    - AdaptiveTraining locks Qualifying and allows bounded live changes ONLY during Race.
            if (ctx.Session == SessionType.Qualifying)
                return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Held, FairnessReasonCodes.LockedCompetitiveSession);

            if (ctx.Session == SessionType.Race && ctx.Mode == ChallengeMode.CompetitiveSeason && ctx.CompetitiveLockActive)
                return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Held, FairnessReasonCodes.LockedCompetitiveSession);

            // 6. Live training race guards (only reached in AdaptiveTraining Race or practice adjustment).
            if (ctx.Session == SessionType.Race)
            {
                if (!p.IsPlayerLapBoundary)
                    return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Queued, FairnessReasonCodes.NotAtBoundary);

                int remaining = ctx.TotalSessionLaps - ctx.CompletedPlayerLaps;
                if (remaining <= ctx.FinalLapsFreezeCount)
                    return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Held, FairnessReasonCodes.ClosingRaceFreeze);

                if (ctx.CleanLapsSinceLastIncident < ctx.MinCleanLapsAfterIncident)
                    return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Held, FairnessReasonCodes.RecentIncident);

                if (ctx.LapsSinceLastDifficultyChange < ctx.LiveCooldownLaps)
                    return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Held, FairnessReasonCodes.CooldownActive);

                if (p.EffectiveEvidenceCount < 1f)
                    return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Held, FairnessReasonCodes.InsufficientCleanData);

                if (!p.CalibrationSupported)
                    return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Held, FairnessReasonCodes.OutsideCalibrationSupport);

                if (!float.IsFinite(p.Uncertainty) || p.Uncertainty > MaxAllowedUncertaintyForLiveUpdate)
                    return Emit(p, ctx, nowS, ctx.AcceptedDifficulty, GovernorOutcome.Held, FairnessReasonCodes.PredictionUncertain);

                // Clamp live step to approved MaxLiveStep (provisional 0.02).
                float delta = p.ProposedDifficulty - ctx.AcceptedDifficulty;
                if (Mathf.Abs(delta) > ctx.MaxLiveStep + 1e-6f)
                {
                    float clamped = Mathf.Clamp01(ctx.AcceptedDifficulty + Mathf.Sign(delta) * ctx.MaxLiveStep);
                    return Emit(p, ctx, nowS, clamped, GovernorOutcome.ClampedAndApproved, FairnessReasonCodes.ClampedToStepLimit);
                }
            }

            return Emit(p, ctx, nowS, p.ProposedDifficulty, GovernorOutcome.Approved, FairnessReasonCodes.Approved);
        }

        private ApprovedDifficultyConfig Emit(
            in AdaptationProposal p, in ChallengeContext ctx, float nowS,
            float approvedDiff, GovernorOutcome outcome, string reason)
        {
            string approvalId = (outcome == GovernorOutcome.Approved || outcome == GovernorOutcome.ClampedAndApproved)
                ? $"APR-{++_approvalSeq:D4}"
                : "";
            _audit.Record(new DecisionAuditRecord
            {
                TimestampS = nowS,
                SessionId = ctx.SessionId,
                PolicyVersion = ctx.PolicyVersion,
                OldDifficulty = ctx.AcceptedDifficulty,
                ProposedDifficulty = p.ProposedDifficulty,
                ApprovedDifficulty = approvedDiff,
                EvidenceCount = p.EffectiveEvidenceCount,
                Uncertainty = p.Uncertainty,
                Outcome = outcome,
                ReasonCode = reason,
                Source = p.Source ?? "",
            });
            return new ApprovedDifficultyConfig
            {
                ApprovalId = approvalId,
                SessionId = ctx.SessionId,
                PolicyVersion = ctx.PolicyVersion,
                ApprovedDifficulty = approvedDiff,
                ExpiryTimeS = p.ExpiryTimeS,
                Outcome = outcome,
                ReasonCode = reason,
            };
        }
    }

    /// <summary>
    /// A11 DifficultyConfigApplier: the ONLY authorized adaptation write path to AI drivers.
    /// Independently rechecks approval token, session ID, policy version, expiry, and competitive lock before writing!
    /// </summary>
    public sealed class DifficultyConfigApplier
    {
        private readonly ChallengePolicyService _policy;
        public int AppliedCount { get; private set; }
        public int RejectedCount { get; private set; }

        public DifficultyConfigApplier(ChallengePolicyService policy)
        {
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        }

        public bool TryApply(in ApprovedDifficultyConfig cfg, IReadOnlyList<AIDriver> drivers, float nowS, out string statusReason)
        {
            if (cfg.Outcome != GovernorOutcome.Approved && cfg.Outcome != GovernorOutcome.ClampedAndApproved)
            {
                RejectedCount++;
                statusReason = cfg.ReasonCode ?? "NOT_APPROVED";
                return false;
            }
            if (string.IsNullOrEmpty(cfg.ApprovalId))
            {
                RejectedCount++;
                statusReason = "MISSING_APPROVAL_ID";
                return false;
            }

            ChallengeContext live = _policy.Snapshot();
            if (cfg.PolicyVersion != live.PolicyVersion || !string.Equals(cfg.SessionId, live.SessionId, StringComparison.Ordinal))
            {
                RejectedCount++;
                statusReason = FairnessReasonCodes.StalePolicyVersion;
                return false;
            }
            if (cfg.ExpiryTimeS > 0f && nowS > cfg.ExpiryTimeS)
            {
                RejectedCount++;
                statusReason = FairnessReasonCodes.ExpiredProposal;
                return false;
            }
            // Independent lock recheck (belt-and-suspenders invariant from architecture A10/B12).
            if (live.Session == SessionType.Qualifying ||
                (live.Session == SessionType.Race && live.Mode == ChallengeMode.CompetitiveSeason && live.CompetitiveLockActive))
            {
                RejectedCount++;
                statusReason = FairnessReasonCodes.LockedCompetitiveSession;
                return false;
            }
            if (!float.IsFinite(cfg.ApprovedDifficulty) || cfg.ApprovedDifficulty < 0f || cfg.ApprovedDifficulty > 1f)
            {
                RejectedCount++;
                statusReason = FairnessReasonCodes.InvalidValue;
                return false;
            }

            if (drivers != null)
            {
                for (int i = 0; i < drivers.Count; i++)
                    if (drivers[i] != null) drivers[i].SetDifficulty(cfg.ApprovedDifficulty);
            }
            _policy.NotifyApprovedDifficultyApplied(cfg.ApprovedDifficulty);
            AppliedCount++;
            statusReason = FairnessReasonCodes.Approved;
            return true;
        }
    }
}
