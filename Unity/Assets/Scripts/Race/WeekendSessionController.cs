using System;
using System.Collections.Generic;
using F1Racing.AI.Adaptation;
using F1Racing.AI.Driving;
using F1Racing.AI.Models;
using F1Racing.Policy;
using UnityEngine;

namespace F1Racing.Race
{
    public enum WeekendStage
    {
        FP1Menu,
        FP1Active,
        FP2Menu,
        FP2Active,
        FP3Menu,
        FP3Active,
        PreQualifyingReview,
        QualifyingActive,
        QualifyingReview,
        RaceActive,
        WeekendComplete,
    }

    [Serializable]
    public struct SessionRecord
    {
        public string SessionId;
        public SessionType SessionType;
        public SessionStatus Status;
        public int CompletedLapCount;
        public int ValidLapCount;
        public int ValidSectorCount;
        public bool HasIncompleteLap;
        public string EndReason;
        public string TransitionToken;
    }

    /// <summary>
    /// G07 WeekendController + G08 PracticeTransitionHandler + G10 SessionFinalizer + G11 PreQualifyingReview
    /// (architecture v1.1/v1.2 A5-A9):
    /// - Practice sessions (FP1/FP2/FP3) are individually optional and skippable with idempotent transition tokens.
    /// - Ending an active practice early records EndedEarly and retains only actual completed valid laps/sectors (never fabricates full laps).
    /// - PreQualifyingReview ALWAYS runs (even when all practice is skipped) and establishes the competitive difficulty lock.
    /// - QualifyingReview updates single-lap evidence and residuals while strictly preserving the competitive lock.
    /// </summary>
    public sealed class WeekendSessionController
    {
        public string WeekendId { get; }
        public string TrackId { get; }
        public float TrackRefLapS { get; }
        public WeekendStage Stage { get; private set; } = WeekendStage.FP1Menu;

        public ChallengePolicyService Policy { get; }
        public FairnessGovernor Governor { get; }
        public DifficultyConfigApplier Applier { get; }
        public ObservationQualityGate QualityGate { get; }
        public PlayerProfileEstimator ProfileEstimator { get; }
        public QualifyingReviewService QualifyingReview { get; }
        public MPCChallengePlanner Planner { get; }

        public CalibrationEvidence LastEvidence { get; private set; }
        public AdaptationProposal LastRecommendation { get; private set; }
        public QualifyingReviewResult LastQualifyingReview { get; private set; }

        private readonly Dictionary<SessionType, SessionRecord> _records = new Dictionary<SessionType, SessionRecord>();
        private readonly HashSet<string> _appliedTokens = new HashSet<string>();

        public WeekendSessionController(
            string weekendId,
            string trackId,
            float trackRefLapS,
            ChallengeMode mode = ChallengeMode.CompetitiveSeason,
            PlayerProfileSnapshot existingProfile = null,
            PlayerPaceEnsembleModel paceModel = null,
            CalibratedAIPaceModel aiPaceModel = null)
        {
            WeekendId = weekendId ?? "W01";
            TrackId = trackId ?? "MonzaScaled";
            TrackRefLapS = trackRefLapS > 5f ? trackRefLapS : 43f;

            Policy = new ChallengePolicyService();
            Policy.ConfigureMode(mode);
            Governor = new FairnessGovernor();
            Applier = new DifficultyConfigApplier(Policy);
            QualityGate = new ObservationQualityGate();
            ProfileEstimator = new PlayerProfileEstimator(existingProfile);
            QualifyingReview = new QualifyingReviewService();
            Planner = new MPCChallengePlanner(paceModel, aiPaceModel ?? new CalibratedAIPaceModel(null));

            foreach (SessionType st in Enum.GetValues(typeof(SessionType)))
                _records[st] = new SessionRecord { SessionId = $"{WeekendId}-{st}", SessionType = st, Status = SessionStatus.NotStarted };
        }

        public SessionRecord GetRecord(SessionType type) => _records[type];

        public bool StartCurrentPractice(string transitionToken = null)
        {
            if (!ConsumeToken(transitionToken)) return false;
            SessionType? target = Stage switch
            {
                WeekendStage.FP1Menu => SessionType.FP1,
                WeekendStage.FP2Menu => SessionType.FP2,
                WeekendStage.FP3Menu => SessionType.FP3,
                _ => null,
            };
            if (target == null) return false;

            SessionType st = target.Value;
            Policy.BeginSession(st, $"{WeekendId}-{st}", 5);
            SessionRecord rec = _records[st];
            rec.Status = SessionStatus.InProgress;
            _records[st] = rec;
            Stage = st == SessionType.FP1 ? WeekendStage.FP1Active : st == SessionType.FP2 ? WeekendStage.FP2Active : WeekendStage.FP3Active;
            return true;
        }

        /// <summary>G08/G10: finalizes an active practice session (Completed or EndedEarly), preserving valid laps without fabricating incomplete ones.</summary>
        public bool FinalizeActivePractice(bool endedEarly, bool hadIncompleteLap, string endReason, string transitionToken = null)
        {
            if (!ConsumeToken(transitionToken)) return false;
            SessionType? active = ActivePractice();
            if (active == null) return false;

            CommitPracticeFinalization(active.Value, endedEarly ? SessionStatus.EndedEarly : SessionStatus.Completed, hadIncompleteLap, endReason);
            Stage = active.Value switch
            {
                SessionType.FP1 => WeekendStage.FP2Menu,
                SessionType.FP2 => WeekendStage.FP3Menu,
                _ => WeekendStage.PreQualifyingReview,
            };
            if (Stage == WeekendStage.PreQualifyingReview) PreparePreQualifyingReview(Time.time);
            return true;
        }

        /// <summary>G08: skips the current pending practice session (never creates fabricated observations; idempotent via token).</summary>
        public bool SkipCurrentPractice(string transitionToken = null)
        {
            if (!ConsumeToken(transitionToken)) return false;
            SessionType? pending = PendingPractice();
            if (pending == null) return false;

            MarkSkipped(pending.Value);
            Stage = pending.Value switch
            {
                SessionType.FP1 => WeekendStage.FP2Menu,
                SessionType.FP2 => WeekendStage.FP3Menu,
                _ => WeekendStage.PreQualifyingReview,
            };
            if (Stage == WeekendStage.PreQualifyingReview) PreparePreQualifyingReview(Time.time);
            return true;
        }

        /// <summary>G08: finalizes active FP if running, marks only later pending FP sessions Skipped, and opens PreQualifyingReview.</summary>
        public bool SkipRemainingPractice(bool hadIncompleteLap = false, string transitionToken = null)
        {
            if (!ConsumeToken(transitionToken)) return false;
            SessionType? active = ActivePractice();
            if (active != null)
            {
                CommitPracticeFinalization(active.Value, SessionStatus.EndedEarly, hadIncompleteLap, "skip_remaining");
                if (active.Value == SessionType.FP1) { MarkSkipped(SessionType.FP2); MarkSkipped(SessionType.FP3); }
                else if (active.Value == SessionType.FP2) { MarkSkipped(SessionType.FP3); }
            }
            else
            {
                SessionType? pending = PendingPractice();
                if (pending == null) return false; // cannot skip qualifying or race!
                if (pending.Value == SessionType.FP1) { MarkSkipped(SessionType.FP1); MarkSkipped(SessionType.FP2); MarkSkipped(SessionType.FP3); }
                else if (pending.Value == SessionType.FP2) { MarkSkipped(SessionType.FP2); MarkSkipped(SessionType.FP3); }
                else MarkSkipped(SessionType.FP3);
            }

            Stage = WeekendStage.PreQualifyingReview;
            PreparePreQualifyingReview(Time.time);
            return true;
        }

        public void PreparePreQualifyingReview(float nowS, PaceChallengeBand band = PaceChallengeBand.Matched)
        {
            LastEvidence = CalibrationEvidenceResolver.Resolve(TrackId, QualityGate, ProfileEstimator.Profile);
            LastRecommendation = Planner.ProposeBetweenSession(LastEvidence, ProfileEstimator.Profile, Policy.Snapshot(), TrackRefLapS, band, nowS);
        }

        /// <summary>G11 -> G12 -> A10 -> A11: confirms manual or recommended difficulty, locks competitive challenge, and starts Qualifying.</summary>
        public bool ConfirmDifficultyAndBeginQualifying(float chosenDifficulty, IReadOnlyList<AIDriver> drivers, float nowS)
        {
            if (Stage != WeekendStage.PreQualifyingReview) return false;
            var proposal = new AdaptationProposal
            {
                ProposalId = $"CONFIRM-{WeekendId}",
                SessionId = Policy.SessionId,
                PolicyVersion = Policy.PolicyVersion,
                CurrentDifficulty = Policy.AcceptedDifficulty,
                ProposedDifficulty = Mathf.Clamp01(chosenDifficulty),
                EffectiveEvidenceCount = LastEvidence.EffectiveSampleCount,
                Uncertainty = LastEvidence.Uncertainty,
                CalibrationSupported = true,
                IsPreQualifyingConfirmation = true,
                ExpiryTimeS = nowS + 60f,
                Source = "ManualPlayer",
                Reason = "PreQualifyingReview confirmation",
            };
            ApprovedDifficultyConfig approved = Governor.Evaluate(proposal, Policy.Snapshot(), nowS);
            if (!Applier.TryApply(approved, drivers, nowS, out _)) return false;

            Policy.ConfirmAndLockPreQualifying(approved.ApprovedDifficulty);
            Policy.BeginSession(SessionType.Qualifying, $"{WeekendId}-Qualifying", 1);
            SessionRecord rec = _records[SessionType.Qualifying];
            rec.Status = SessionStatus.InProgress;
            _records[SessionType.Qualifying] = rec;
            Stage = WeekendStage.QualifyingActive;
            return true;
        }

        /// <summary>A03 Qualifying review: evaluates qualifying lap, updates single-lap profile only, preserves competitive lock.</summary>
        public QualifyingReviewResult CompleteQualifying(in LapSummary qualiLap, float predictedQualiLapS)
        {
            if (Stage != WeekendStage.QualifyingActive)
                return new QualifyingReviewResult { LockPreserved = Policy.CompetitiveLockActive };

            if (qualiLap.Quality == ObservationQuality.Missing || qualiLap.Quality == ObservationQuality.Incomplete)
            {
                // No time set: nothing to review, the lap stays missing (never a fabricated time).
                LastQualifyingReview = new QualifyingReviewResult { LockPreserved = Policy.CompetitiveLockActive, DiagnosticNote = "No qualifying time set: profile unchanged." };
                SessionRecord none = _records[SessionType.Qualifying];
                none.Status = SessionStatus.Completed;
                none.EndReason = "no_time";
                _records[SessionType.Qualifying] = none;
                Stage = WeekendStage.QualifyingReview;
                return LastQualifyingReview;
            }

            QualityGate.TryAddLap(qualiLap);
            LastQualifyingReview = QualifyingReview.Review(qualiLap, predictedQualiLapS, ProfileEstimator, Policy.Snapshot());

            SessionRecord rec = _records[SessionType.Qualifying];
            rec.Status = SessionStatus.Completed;
            rec.CompletedLapCount = 1;
            rec.ValidLapCount = qualiLap.Quality == ObservationQuality.Clean ? 1 : 0;
            _records[SessionType.Qualifying] = rec;

            Stage = WeekendStage.QualifyingReview;
            return LastQualifyingReview;
        }

        public bool BeginRace(int raceLaps = 5)
        {
            if (Stage != WeekendStage.QualifyingReview) return false;
            Policy.BeginSession(SessionType.Race, $"{WeekendId}-Race", raceLaps);
            SessionRecord rec = _records[SessionType.Race];
            rec.Status = SessionStatus.InProgress;
            _records[SessionType.Race] = rec;
            Stage = WeekendStage.RaceActive;
            return true;
        }

        /// <summary>G09: the race is classified; the weekend ends (A6 "Results and profile persistence").</summary>
        public bool CompleteRace(string transitionToken = null)
        {
            if (Stage != WeekendStage.RaceActive || !ConsumeToken(transitionToken)) return false;
            SessionRecord rec = _records[SessionType.Race];
            rec.Status = SessionStatus.Completed;
            rec.EndReason = "chequered_flag";
            _records[SessionType.Race] = rec;
            Stage = WeekendStage.WeekendComplete;
            return true;
        }

        public IEnumerable<SessionRecord> Records => _records.Values;

        /// <summary>
        /// O03 reload at a session boundary (A6: an interrupted active session restarts). Re-ingests the saved accepted laps
        /// so the profile is rebuilt from real observations only, and re-establishes the competitive lock if it was set.
        /// </summary>
        public void Restore(WeekendStage stage, IEnumerable<SessionRecord> records, IEnumerable<LapSummary> laps,
                            bool locked, float acceptedDifficulty, QualifyingReviewResult qualiReview)
        {
            foreach (SessionRecord r in records) _records[r.SessionType] = r;
            foreach (LapSummary l in laps)
            {
                if (!QualityGate.TryAddLap(l)) continue;
                if (l.SourceSession != SessionType.Qualifying && l.SourceSession != SessionType.Race) ProfileEstimator.IngestLap(l);
            }
            if (locked) Policy.ConfirmAndLockPreQualifying(acceptedDifficulty);
            LastQualifyingReview = qualiReview;

            // An interrupted session restarts: practice goes back to its menu, the race back to the qualifying review.
            SessionType? restart = stage switch
            {
                WeekendStage.FP1Active => SessionType.FP1,
                WeekendStage.FP2Active => SessionType.FP2,
                WeekendStage.FP3Active => SessionType.FP3,
                WeekendStage.RaceActive => SessionType.Race,
                _ => null,
            };
            if (restart != null)
            {
                SessionRecord rec = _records[restart.Value];
                rec.Status = SessionStatus.NotStarted;
                _records[restart.Value] = rec;
            }
            Stage = stage switch
            {
                WeekendStage.FP1Active => WeekendStage.FP1Menu,
                WeekendStage.FP2Active => WeekendStage.FP2Menu,
                WeekendStage.FP3Active => WeekendStage.FP3Menu,
                WeekendStage.RaceActive => WeekendStage.QualifyingReview,
                _ => stage,
            };
            if (Stage == WeekendStage.PreQualifyingReview) PreparePreQualifyingReview(Time.time);
        }

        private void CommitPracticeFinalization(SessionType st, SessionStatus status, bool hadIncomplete, string reason)
        {
            int laps = 0, valid = 0, sectors = 0;
            foreach (LapSummary l in QualityGate.Laps)
            {
                if (l.SourceSession != st) continue;
                laps++;
                if (l.Quality == ObservationQuality.Clean) valid++;
                ProfileEstimator.IngestLap(l);
            }
            foreach (SectorSummary s in QualityGate.StandaloneSectors)
                if (s.SourceSession == st && s.Quality == ObservationQuality.Clean) sectors++;

            SessionRecord rec = _records[st];
            rec.Status = status;
            rec.CompletedLapCount = laps;
            rec.ValidLapCount = valid;
            rec.ValidSectorCount = sectors;
            rec.HasIncompleteLap = hadIncomplete;
            rec.EndReason = reason ?? status.ToString();
            _records[st] = rec;
        }

        private void MarkSkipped(SessionType st)
        {
            SessionRecord rec = _records[st];
            if (rec.Status == SessionStatus.NotStarted)
            {
                rec.Status = SessionStatus.Skipped;
                rec.EndReason = "skipped_by_player";
                _records[st] = rec;
            }
        }

        private bool ConsumeToken(string token) => string.IsNullOrEmpty(token) || _appliedTokens.Add(token);

        private SessionType? ActivePractice() => Stage switch
        {
            WeekendStage.FP1Active => SessionType.FP1,
            WeekendStage.FP2Active => SessionType.FP2,
            WeekendStage.FP3Active => SessionType.FP3,
            _ => null,
        };

        private SessionType? PendingPractice() => Stage switch
        {
            WeekendStage.FP1Menu => SessionType.FP1,
            WeekendStage.FP2Menu => SessionType.FP2,
            WeekendStage.FP3Menu => SessionType.FP3,
            _ => null,
        };
    }
}
