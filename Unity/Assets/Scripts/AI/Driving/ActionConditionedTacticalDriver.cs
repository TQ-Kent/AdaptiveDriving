using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>
    /// D04c + D04e Action-Conditioned Tactical Planner (architecture v1.2 §2 &amp; sequence Phase 2-4).
    /// Generates structured candidates (HoldLine, DefendInside, BackOut, AttackInside, AttackOutside, Switchback, PassStraight),
    /// evaluates each via ActionConditionedWorldModel using either TemplateTacticalResponseModel or NeuralTacticalResponseModel,
    /// rejects infeasible/unsafe maneuvers, and ranks the rest by expected clean position gain/retention, exit pace, risk,
    /// and switching cost. Decisions change against distinct rival style histories strictly through forecasted branch outcomes,
    /// never through a hardcoded style-to-maneuver rule!
    /// </summary>
    public sealed class ActionConditionedTacticalDriver
    {
        public const float EngageS = 1.35f;
        public const float MinEngageM = 18f;
        public const float DefendRangeM = 24f;
        public const float TowGapS = 1.0f;
        public const float SwitchCostS = 0.045f;
        public const float ExitSpeedWeight = 0.025f;   // seconds-equivalent per m/s exit speed advantage
        public const float RiskWeightBase = 0.65f;
        public const float NeedMinS = 0.01f;
        public const float NeedMaxS = 0.24f;
        public const float AbortMarginS = 0.25f;
        public const float MaxCommitS = 4.5f;
        public const float SwitchbackExtraM = 35f;
        public const float MinEngagementSpeedMs = 15f;

        private readonly OpponentIdentity _identity;
        private readonly TacticalVariant _variant;
        private readonly ITacticalResponseModel _responseModel;
        private readonly ScriptedTacticalDriver _fallbackScripted = new ScriptedTacticalDriver();
        private readonly float[] _probScratch = new float[OpponentStyleEstimate.ResponseCount];
        private readonly List<ManeuverCandidate> _candidateScratch = new List<ManeuverCandidate>(6);
        private readonly StringBuilder _reasonSb = new StringBuilder(256);

        private Maneuver _committed = Maneuver.HoldLine;
        private float _committedSide;
        private bool _committedLate;
        private float _committedUntil;
        private float _committedHorizonM;
        private float _defendedExitM = float.NaN;

        public TacticalVariant Variant => _variant;
        public Maneuver Committed => _committed;
        public ManeuverPlan LastPlan { get; private set; }

        public ActionConditionedTacticalDriver(OpponentIdentity identity, TacticalVariant variant, ITacticalResponseModel responseModel)
        {
            _identity = identity;
            _variant = variant;
            _responseModel = responseModel ?? new TemplateTacticalResponseModel();
        }

        public void Release()
        {
            _committed = Maneuver.HoldLine;
            _committedLate = false;
            _fallbackScripted.Release();
        }

        public ManeuverPlan Decide(in DuelSnapshot s, in OpponentStyleEstimate style, in ActionConditionedWorldModel.RolloutDynamics dyn)
        {
            var plan = new ManeuverPlan
            {
                Variant = _variant,
                Snapshot = s,
                Style = style,
                Maneuver = Maneuver.HoldLine,
                TargetSide = s.LineMergeFree ? 0f : s.SelfSide,
                PaceScale = 1f,
                ExpiryTimeS = s.TimestampS + 0.5f,
            };

            // 1. Continue or abort an already committed legal maneuver (prevents oscillation).
            if (_committed != Maneuver.HoldLine)
                return ContinueCommitted(s, style, dyn, plan);

            // 2. Conservative policy in calm lap-1 start, slow recovery speed, fast S-bends, mid-corner, or unmodeled multi-car traffic.
            if (s.Calm) { plan.Reason = "lap-1 calm"; LastPlan = plan; return plan; }
            if (s.SelfSpeedMs < MinEngagementSpeedMs) { plan.Reason = "low speed"; LastPlan = plan; return plan; }
            if (s.SBend) { plan.Reason = "fast S-bend"; LastPlan = plan; return plan; }
            if (s.InCorner) { plan.Reason = "in corner"; LastPlan = plan; return plan; }
            if (s.MultiCarTraffic)
            {
                // Architecture v1.2 §2: in tight multi-car pack, hold lane cleanly (avoid weaving) unless directly blocked by a slow car.
                bool directlyBlocked = s.OpponentIsAhead && s.GapM < 18f && Mathf.Approximately(s.SelfSide, s.OpponentSide) && !s.InBrakingZone;
                float safeSide = s.SelfSide;
                if (directlyBlocked)
                {
                    float preferred = s.OpponentLateralM > 0f ? -1f : 1f;
                    safeSide = _fallbackScripted.Decide(s.TimestampS, s.GapM, s.LeftFree, s.RightFree, preferred, s.SelfSide, _identity.aggression * 0.65f);
                }
                else if (s.LineMergeFree && !s.InBrakingZone)
                {
                    safeSide = 0f;
                }
                plan.TargetSide = safeSide;
                plan.UsedFallback = true;
                plan.Reason = $"multi-car traffic ({s.NearbyTrafficCount + 1} cars) -> conservative fallback";
                LastPlan = plan;
                return plan;
            }

            // FIA F1 Rule — Moving Under Braking: if already braking with a rival nearby, hold current lateral lane strictly!
            if (s.InBrakingZone && s.HasOpponent && s.AbsGapM < 28f)
            {
                plan.Maneuver = Maneuver.HoldLine;
                plan.TargetSide = s.SelfSide;
                plan.Reason = "F1 rule: hold line under braking";
                LastPlan = plan;
                return plan;
            }

            if (!s.HasOpponent)
            {
                plan.Reason = "clear road";
                LastPlan = plan;
                return plan;
            }

            // 3. Generate structured candidates (D04c).
            bool attacking = s.OpponentIsAhead && s.GapM > 0f && s.GapM < Mathf.Max(MinEngageM, s.SelfSpeedMs * EngageS);
            bool defending = !s.OpponentIsAhead && s.AbsGapM <= DefendRangeM && s.CornerSide != 0f;
            if (!attacking && !defending)
            {
                plan.Reason = "out of duel range";
                LastPlan = plan;
                return plan;
            }

            List<ManeuverCandidate> candidates = GenerateCandidates(s, attacking, defending);
            if (candidates.Count == 0)
            {
                plan.Reason = "no legal candidates";
                LastPlan = plan;
                return plan;
            }

            // 4. Roll out every candidate through D04d ActionConditionedWorldModel.
            float riskWeight = RiskWeightBase * (1.25f - 0.65f * _identity.aggression);
            _reasonSb.Clear();
            StringBuilder sb = _reasonSb;
            CandidateForecast best = null;
            CandidateForecast holdForecast = null;
            bool anySupported = false;

            foreach (ManeuverCandidate cand in candidates)
            {
                CandidateForecast f = ActionConditionedWorldModel.Predict(s, style, cand, dyn, _responseModel, _probScratch);
                plan.Candidates.Add(f);

                if (!f.Feasible)
                {
                    sb.Append($"{cand.Maneuver}{LaneLabel(cand.TargetSide)} REJ({f.RejectReason}) | ");
                    continue;
                }

                anySupported |= f.Supported;
                bool blockedDirectly = s.OpponentIsAhead && Mathf.Approximately(s.SelfSide, s.OpponentSide) && s.GapM < 28f;
                bool straightPassBoost = cand.Maneuver == Maneuver.PassStraight
                    && ((s.SelfDragScale < 0.94f && s.ClosingSpeedMs > -0.5f) || (blockedDirectly && (s.ClosingSpeedMs > 0.5f || s.OpponentSpeedMs < s.SelfSpeedMs * 0.97f)));
                float switchCost = !Mathf.Approximately(cand.TargetSide, s.SelfSide)
                    ? (straightPassBoost ? SwitchCostS * 0.25f : SwitchCostS)
                    : 0f;
                float patienceBias = cand.Maneuver == Maneuver.HoldLine || cand.Maneuver == Maneuver.FollowTow
                    ? 0f
                    : defending ? Mathf.Lerp(0.0f, 0.14f, 1f - _identity.defending)
                    : straightPassBoost ? Mathf.Lerp(0.0f, 0.04f, _identity.patience)
                    : blockedDirectly ? Mathf.Lerp(0.0f, 0.07f, _identity.patience)
                    : Mathf.Lerp(NeedMinS, NeedMaxS * 0.7f, _identity.patience);

                // Score: expected clean position gain/retention + exit speed value - risk - switching cost - commitment hurdle.
                f.UtilityScore = f.ExpectedMarginS
                               + ExitSpeedWeight * f.ExpectedExitSpeedAdvantageMs
                               - riskWeight * f.ExpectedRisk
                               - switchCost
                               - patienceBias;

                sb.Append($"{cand.Maneuver}{LaneLabel(cand.TargetSide)} m={f.ExpectedMarginS:+0.00;-0.00}s r={f.ExpectedRisk:0.00} u={f.UtilityScore:+0.00;-0.00} | ");

                if (cand.Maneuver == Maneuver.HoldLine) holdForecast = f;
                if (best == null || f.UtilityScore > best.UtilityScore) best = f;
            }

            // 5. Fallback if forecast completely invalid/unsupported.
            if (best == null)
            {
                float preferred = s.OpponentLateralM > 0f ? -1f : 1f;
                plan.TargetSide = _fallbackScripted.Decide(s.TimestampS, attacking ? s.GapM : 999f, s.LeftFree, s.RightFree, preferred, s.SelfSide, _identity.aggression);
                plan.UsedFallback = true;
                plan.Reason = "fallback (no feasible forecast): " + sb;
                LastPlan = plan;
                return plan;
            }

            // Commit if the winning maneuver is an active attack or defense that beats holding the line!
            bool activeMove = best.Candidate.Maneuver != Maneuver.HoldLine
                           && best.Candidate.Maneuver != Maneuver.FollowTow
                           && best.Candidate.Maneuver != Maneuver.BackOut;

            if (activeMove && (holdForecast == null || best.UtilityScore > holdForecast.UtilityScore + 0.01f))
            {
                if (best.Candidate.Maneuver == Maneuver.DefendInside) _defendedExitM = s.CornerExitM;
                _committed = best.Candidate.Maneuver;
                _committedSide = best.Candidate.TargetSide;
                _committedLate = best.Candidate.LateBraking;
                _committedHorizonM = best.Candidate.HorizonM;
                _committedUntil = s.TimestampS + MaxCommitS;

                plan.Maneuver = _committed;
                plan.TargetSide = _committedSide;
                plan.LateBraking = _committedLate;
                plan.PaceScale = best.Candidate.PaceScale;
                plan.HorizonM = _committedHorizonM;
                plan.ExpiryTimeS = _committedUntil;
                plan.Started = true;
                plan.ExpectedMarginS = best.ExpectedMarginS;
                plan.RiskScore = best.ExpectedRisk;
                plan.UsedNeuralModel = best.UsedNeuralResponse;
                plan.UsedFallback = !anySupported;
                plan.Reason = sb.ToString();
                LastPlan = plan;
                return plan;
            }

            // No active maneuver beats holding: hold steady line (or tuck cleanly on racing line) without chasing weaving rivals!
            bool onStraightNow = s.CornerSide == 0f || s.BrakeInM > Mathf.Max(95f, s.SelfSpeedMs * 1.35f);
            if (attacking && onStraightNow && Mathf.Approximately(s.OpponentSide, 0f) && s.LineClear && s.GapM < s.SelfSpeedMs * TowGapS)
            {
                plan.Maneuver = Maneuver.FollowTow;
                plan.TargetSide = 0f;
            }
            else
            {
                plan.Maneuver = Maneuver.HoldLine;
                plan.TargetSide = s.InBrakingZone ? s.SelfSide : (s.LineMergeFree ? 0f : s.SelfSide);
            }
            plan.ExpectedMarginS = holdForecast != null ? holdForecast.ExpectedMarginS : best.ExpectedMarginS;
            plan.RiskScore = holdForecast != null ? holdForecast.ExpectedRisk : best.ExpectedRisk;
            plan.UsedNeuralModel = best.UsedNeuralResponse;
            plan.Reason = sb.ToString();
            LastPlan = plan;
            return plan;
        }

        private List<ManeuverCandidate> GenerateCandidates(in DuelSnapshot s, bool attacking, bool defending)
        {
            List<ManeuverCandidate> list = _candidateScratch;
            list.Clear();
            // When the next braking zone is still > 1.35 s (> 95 m) away, we are on a straight — evaluate PassStraight!
            bool onStraight = s.CornerSide == 0f || s.BrakeInM > Mathf.Max(95f, s.SelfSpeedMs * 1.35f);
            float straightSpan = onStraight
                ? (s.CornerSide != 0f ? Mathf.Clamp(s.BrakeInM, 80f, 250f) : Mathf.Clamp(s.SelfSpeedMs * 3.0f, 90f, 250f))
                : 0f;
            float baseHorizon = onStraight
                ? Mathf.Repeat(s.SplineM + straightSpan, s.LoopM)
                : s.CornerExitM;

            // Always include HoldLine as the reference baseline candidate.
            list.Add(new ManeuverCandidate
            {
                Maneuver = Maneuver.HoldLine,
                TargetSide = s.LineMergeFree ? 0f : s.SelfSide,
                LateBraking = false,
                PaceScale = 1f,
                HorizonM = baseHorizon,
            });

            if (defending && s.CornerSide != 0f && !onStraight && !s.InBrakingZone && s.DefensiveMovesOnStraight == 0)
            {
                bool alreadyDefendedThisCorner = !float.IsNaN(_defendedExitM) && LoopGap(s.LoopM, _defendedExitM, s.CornerExitM) < 35f;
                if (!alreadyDefendedThisCorner && !Mathf.Approximately(s.SelfSide, s.CornerSide))
                {
                    list.Add(new ManeuverCandidate
                    {
                        Maneuver = Maneuver.DefendInside,
                        TargetSide = s.CornerSide,
                        LateBraking = false,
                        PaceScale = 1f,
                        HorizonM = baseHorizon,
                    });
                }
            }

            bool stuckBehindRival = Mathf.Approximately(s.SelfSide, s.OpponentSide) && s.GapM < 26f;
            if (attacking && !s.InBrakingZone && (s.ClosingSpeedMs > -1.5f || (onStraight && s.SelfDragScale < 0.94f) || stuckBehindRival))
            {
                for (int sideIdx = -1; sideIdx <= 1; sideIdx++)
                {
                    float side = sideIdx;
                    if (Mathf.Approximately(side, s.OpponentSide)) continue;
                    // Staying on the racing line (0) is already covered by HoldLine; active attacks must take an off-line lane.
                    if (Mathf.Approximately(side, 0f)) continue;

                    if (onStraight)
                    {
                        list.Add(new ManeuverCandidate
                        {
                            Maneuver = Maneuver.PassStraight,
                            TargetSide = side,
                            LateBraking = false,
                            PaceScale = 1f,
                            HorizonM = baseHorizon,
                        });
                    }
                    else if (Mathf.Approximately(side, s.CornerSide))
                    {
                        list.Add(new ManeuverCandidate
                        {
                            Maneuver = Maneuver.AttackInside,
                            TargetSide = side,
                            LateBraking = true,
                            PaceScale = 1f,
                            HorizonM = baseHorizon,
                        });
                    }
                    else if (Mathf.Approximately(s.OpponentSide, s.CornerSide))
                    {
                        // Genuine switchback: rival defended the inside, so set up wide (-CornerSide) and cut back on exit.
                        list.Add(new ManeuverCandidate
                        {
                            Maneuver = Maneuver.Switchback,
                            TargetSide = side,
                            LateBraking = false,
                            PaceScale = 1f,
                            HorizonM = Mathf.Repeat(baseHorizon + SwitchbackExtraM, s.LoopM),
                        });
                    }
                    else
                    {
                        list.Add(new ManeuverCandidate
                        {
                            Maneuver = Maneuver.AttackOutside,
                            TargetSide = side,
                            LateBraking = false,
                            PaceScale = 1f,
                            HorizonM = baseHorizon,
                        });
                    }
                }
            }

            return list;
        }

        private ManeuverPlan ContinueCommitted(in DuelSnapshot s, in OpponentStyleEstimate style, in ActionConditionedWorldModel.RolloutDynamics dyn, ManeuverPlan plan)
        {
            bool isAttack = _committed != Maneuver.DefendInside;
            bool laneClear = _committedSide < 0f ? s.LeftClear : _committedSide > 0f ? s.RightClear : s.LineClear;
            // For attacks: if the rival is now behind us, the pass succeeded -> complete cleanly instead of "target gone" abort!
            if (isAttack && (!s.HasOpponent || !s.OpponentIsAhead))
            {
                Maneuver completed = _committed;
                Release();
                plan.Maneuver = completed;
                plan.TargetSide = s.LineMergeFree ? 0f : s.SelfSide;
                plan.Ended = true;
                plan.Reason = "pass completed";
                LastPlan = plan;
                return plan;
            }

            string abort = s.SBend ? "fast S-bend"
                         : !laneClear ? "lane closed"
                         : null;

            // Re-evaluate forecast well before the braking zone (skip entry Free check since we're already committed!).
            if (abort == null && isAttack && _committed != Maneuver.PassStraight && s.BrakeInM > s.SelfSpeedMs * 0.65f && s.HasOpponent)
            {
                var curCand = new ManeuverCandidate
                {
                    Maneuver = _committed,
                    TargetSide = _committedSide,
                    LateBraking = _committedLate,
                    PaceScale = 1f,
                    HorizonM = _committedHorizonM,
                };
                CandidateForecast f = ActionConditionedWorldModel.Predict(s, style, curCand, dyn, _responseModel, _probScratch, alreadyCommitted: true);
                plan.Candidates.Add(f);
                if (!f.Feasible && f.RejectReason != "track boundary violation") abort = f.RejectReason;
                else if (f.Feasible && f.ExpectedMarginS < -AbortMarginS) abort = $"forecast turned ({f.ExpectedMarginS:+0.00;-0.00}s)";
            }

            if (abort != null)
            {
                Release();
                plan.Maneuver = Maneuver.BackOut;
                // FIA Moving Under Braking: if already inside the braking zone, hold our parallel lane rather than cutting across!
                plan.TargetSide = s.InBrakingZone ? s.SelfSide : (s.LineMergeFree ? 0f : s.SelfSide);
                plan.PaceScale = 0.92f;
                plan.AbortReason = abort;
                plan.Reason = "back out: " + abort;
                LastPlan = plan;
                return plan;
            }

            if (s.TimestampS >= _committedUntil || Passed(s.SplineM, _committedHorizonM, s.LoopM))
            {
                Maneuver finished = _committed;
                Release();
                plan.Maneuver = finished;
                plan.TargetSide = s.SelfSide;
                plan.Ended = true;
                plan.Reason = "maneuver completed at horizon";
                LastPlan = plan;
                return plan;
            }

            plan.Maneuver = _committed;
            plan.TargetSide = _committedSide;
            plan.LateBraking = _committedLate;
            plan.HorizonM = _committedHorizonM;
            plan.ExpiryTimeS = _committedUntil;
            plan.Reason = "holding committed " + _committed;
            LastPlan = plan;
            return plan;
        }

        private static float LoopGap(float loopM, float a, float b) =>
            Mathf.Abs(Mathf.Repeat(b - a + loopM * 0.5f, loopM) - loopM * 0.5f);

        private static bool Passed(float curM, float targetM, float loopM) =>
            Mathf.Repeat(curM - targetM, loopM) < loopM * 0.5f;

        private static string LaneLabel(float side) => side < 0f ? "(L)" : side > 0f ? "(R)" : "(line)";
    }
}
