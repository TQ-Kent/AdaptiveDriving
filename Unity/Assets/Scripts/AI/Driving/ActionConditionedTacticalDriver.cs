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
    /// epistemic/response uncertainty caution, and switching cost. Decisions change against distinct rival style histories
    /// strictly through forecasted branch outcomes, never through a hardcoded style-to-maneuver rule!
    /// </summary>
    public sealed class ActionConditionedTacticalDriver
    {
        public const float EngageS = 1.35f;
        public const float MinEngageM = 18f;
        public const float DefendRangeM = 24f;
        public const float DefendImmediateGapM = 14f;
        public const float DefendThreatAtBrakeM = 15f;
        public const float DefendMinBrakeInM = 35f;
        public const float DefendMinBrakeInS = 0.60f;
        public const float DefendMaxBrakeInM = 165f;
        public const float DefendMaxBrakeInS = 2.15f;
        public const float AlongsideExtendGapM = 12f;
        public const float AlongsideMinClosingMs = 0.25f;
        public const float AbortCooldownS = 0.85f;
        public const float TowGapS = 1.0f;
        public const float SwitchCostS = 0.045f;
        public const float ExitSpeedWeight = 0.025f;       // seconds-equivalent per m/s exit speed advantage
        public const float CornerExitSpeedWeight = 0.038f; // stronger exit-drive reward for corner attacks & switchbacks
        public const float RiskWeightBase = 0.65f;
        public const float NeedMinS = 0.01f;
        public const float NeedMaxS = 0.24f;
        public const float AbortMarginS = 0.25f;
        public const float MaxCommitS = 5.5f;
        public const float SwitchbackExtraM = 45f;
        public const float MinEngagementSpeedMs = 15f;

        private const int ForecastPoolSize = 8;
        private const float LogResponseCount = 1.609438f; // ln(5)

        private static readonly string[] ManeuverNames =
        {
            "HoldLine", "FollowTow", "PassStraight", "AttackInside",
            "AttackOutside", "Switchback", "DefendInside", "BackOut",
        };

        private static readonly string[] HoldingReasons =
        {
            "holding committed HoldLine",
            "holding committed FollowTow",
            "holding committed PassStraight",
            "holding committed AttackInside",
            "holding committed AttackOutside",
            "holding committed Switchback",
            "holding committed DefendInside",
            "holding committed BackOut",
        };

        private readonly OpponentIdentity _identity;
        private readonly TacticalVariant _variant;
        private readonly ITacticalResponseModel _responseModel;
        private readonly ScriptedTacticalDriver _fallbackScripted = new ScriptedTacticalDriver();
        private readonly float[] _probScratch = new float[OpponentStyleEstimate.ResponseCount];
        private readonly List<ManeuverCandidate> _candidateScratch = new List<ManeuverCandidate>(ForecastPoolSize);
        private readonly StringBuilder _reasonSb = new StringBuilder(256);
        // Zero-GC hot-path pools reused across 10 Hz tactical ticks for all 22 AI drivers.
        private readonly ManeuverPlan _plan = new ManeuverPlan();
        private readonly CandidateForecast[] _forecastPool = new CandidateForecast[ForecastPoolSize];
        private readonly ResponseBranchForecast[][] _branchPools = new ResponseBranchForecast[ForecastPoolSize][];

        private Maneuver _committed = Maneuver.HoldLine;
        private float _committedSide;
        private bool _committedLate;
        private float _committedUntil;
        private float _committedHorizonM;
        private float _defendedExitM = float.NaN;
        private float _reengageCooldownUntil;

        public TacticalVariant Variant => _variant;
        public Maneuver Committed => _committed;
        public ManeuverPlan LastPlan { get; private set; }

        public ActionConditionedTacticalDriver(OpponentIdentity identity, TacticalVariant variant, ITacticalResponseModel responseModel)
        {
            _identity = identity;
            _variant = variant;
            _responseModel = responseModel ?? new TemplateTacticalResponseModel();
            for (int i = 0; i < ForecastPoolSize; i++)
            {
                _forecastPool[i] = new CandidateForecast();
                var branches = new ResponseBranchForecast[OpponentStyleEstimate.ResponseCount];
                for (int b = 0; b < branches.Length; b++)
                    branches[b] = new ResponseBranchForecast();
                _branchPools[i] = branches;
            }
        }

        public void Release()
        {
            _committed = Maneuver.HoldLine;
            _committedLate = false;
            _fallbackScripted.Release();
        }

        /// <summary>
        /// Evaluates candidates and returns this driver's reused <see cref="ManeuverPlan"/> (<see cref="LastPlan"/>)
        /// for zero-GC hot-path execution. Callers inspecting results across multiple ticks should copy needed fields
        /// before the next <see cref="Decide"/> call on the same driver instance.
        /// </summary>
        public ManeuverPlan Decide(in DuelSnapshot s, in OpponentStyleEstimate style, in ActionConditionedWorldModel.RolloutDynamics dyn)
        {
            ManeuverPlan plan = _plan;
            plan.Reset(_variant, s, style, s.LineMergeFree ? 0f : s.SelfSide, s.TimestampS + 0.5f);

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
                plan.Reason = "multi-car traffic -> conservative fallback";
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

            bool attackCooldownActive = attacking && s.TimestampS < _reengageCooldownUntil;
            List<ManeuverCandidate> candidates = GenerateCandidates(s, attacking && !attackCooldownActive, defending, dyn.OpponentDragScale);
            if (candidates.Count == 0)
            {
                plan.Reason = "no legal candidates";
                LastPlan = plan;
                return plan;
            }

            // 4. Roll out every candidate through D04d ActionConditionedWorldModel (reusing pooled forecast/branch buffers).
            float riskWeight = RiskWeightBase * (1.25f - 0.65f * _identity.aggression);
            bool onStraightNow = s.CornerSide == 0f || s.BrakeInM > Mathf.Max(95f, s.SelfSpeedMs * 1.35f);
            float exitSpeedWeight = (attacking && !onStraightNow) ? CornerExitSpeedWeight : ExitSpeedWeight;
            CandidateForecast best = null;
            CandidateForecast holdForecast = null;
            bool anySupported = false;

            int count = Mathf.Min(candidates.Count, ForecastPoolSize);
            for (int idx = 0; idx < count; idx++)
            {
                ManeuverCandidate cand = candidates[idx];
                CandidateForecast f = ActionConditionedWorldModel.PredictInto(
                    s, style, cand, dyn, _responseModel, _forecastPool[idx], _branchPools[idx], _probScratch);
                plan.Candidates.Add(f);

                if (!f.Feasible) continue;

                anySupported |= f.Supported;
                bool blockedDirectly = s.OpponentIsAhead && Mathf.Approximately(s.SelfSide, s.OpponentSide) && s.GapM < 28f;
                bool straightPassBoost = cand.Maneuver == Maneuver.PassStraight
                    && ((s.SelfDragScale < 0.94f && s.ClosingSpeedMs > -0.5f) || (blockedDirectly && (s.ClosingSpeedMs > 0.5f || s.OpponentSpeedMs < s.SelfSpeedMs * 0.97f)));
                float switchCost = !Mathf.Approximately(cand.TargetSide, s.SelfSide)
                    ? (straightPassBoost ? SwitchCostS * 0.25f : SwitchCostS)
                    : 0f;

                float patienceBias;
                if (cand.Maneuver == Maneuver.HoldLine || cand.Maneuver == Maneuver.FollowTow)
                    patienceBias = 0f;
                else if (defending)
                    patienceBias = Mathf.Lerp(0.0f, 0.14f, 1f - _identity.defending);
                else if (straightPassBoost)
                    patienceBias = Mathf.Lerp(0.0f, 0.04f, _identity.patience);
                else if (cand.Maneuver == Maneuver.Switchback && Mathf.Approximately(s.OpponentSide, s.CornerSide))
                    patienceBias = Mathf.Lerp(NeedMinS, NeedMaxS * 0.35f, 1f - _identity.patience * 0.5f);
                else if (cand.Maneuver == Maneuver.AttackOutside)
                    patienceBias = Mathf.Lerp(NeedMinS + 0.02f, NeedMaxS * 0.85f, _identity.patience);
                else if (blockedDirectly)
                    patienceBias = Mathf.Lerp(0.0f, 0.07f, _identity.patience);
                else
                    patienceBias = Mathf.Lerp(NeedMinS, NeedMaxS * 0.7f, _identity.patience);

                // Straight-line corner-setup craft: when pulling out on a straight ahead of a corner,
                // prefer the inside lane of that corner (when free) so a side-by-side pass owns the apex!
                float cornerSetupBonus = (cand.Maneuver == Maneuver.PassStraight
                                          && s.CornerSide != 0f
                                          && s.BrakeInM > 0f && s.BrakeInM <= 260f
                                          && Mathf.Approximately(cand.TargetSide, s.CornerSide))
                    ? 0.025f : 0f;

                // Epistemic & aleatoric uncertainty caution: when response entropy or neural ensemble disagreement
                // is elevated, penalize risky active maneuvers relative to HoldLine so AI acts conservatively under OOD uncertainty.
                float normEntropy = Mathf.Clamp01(f.ResponseEntropy / LogResponseCount);
                float entropyExcess = Mathf.Max(0f, normEntropy - 0.72f);
                float jsExcess = Mathf.Clamp01((f.EpistemicJs - 0.035f) / 0.12f);
                float uncertaintyExposure = cand.Maneuver == Maneuver.HoldLine || cand.Maneuver == Maneuver.FollowTow ? 0f
                                          : cand.LateBraking ? 1.0f
                                          : cand.Maneuver == Maneuver.AttackOutside ? 0.90f
                                          : cand.Maneuver == Maneuver.PassStraight ? 0.55f
                                          : cand.Maneuver == Maneuver.Switchback ? 0.45f
                                          : 0.35f; // DefendInside
                float uncertaintyPenalty = uncertaintyExposure * (0.08f * entropyExcess + 0.14f * jsExcess);

                // Score: expected clean position gain/retention + exit speed value + corner setup - risk - switching cost - commitment hurdle - uncertainty caution.
                f.UtilityScore = f.ExpectedMarginS
                               + exitSpeedWeight * f.ExpectedExitSpeedAdvantageMs
                               + cornerSetupBonus
                               - riskWeight * f.ExpectedRisk
                               - switchCost
                               - patienceBias
                               - uncertaintyPenalty;

                if (cand.Maneuver == Maneuver.HoldLine) holdForecast = f;
                if (best == null || f.UtilityScore > best.UtilityScore) best = f;
            }

            // 5. Fallback if forecast completely invalid/unsupported.
            if (best == null)
            {
                float preferred = s.OpponentLateralM > 0f ? -1f : 1f;
                plan.TargetSide = _fallbackScripted.Decide(s.TimestampS, attacking ? s.GapM : 999f, s.LeftFree, s.RightFree, preferred, s.SelfSide, _identity.aggression);
                plan.UsedFallback = true;
                plan.Reason = FormatCandidateSummary(plan.Candidates, "fallback (no feasible forecast): ");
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
                plan.EpistemicJs = best.EpistemicJs;
                plan.UsedNeuralModel = best.UsedNeuralResponse;
                plan.UsedFallback = !anySupported;
                plan.Reason = FormatCandidateSummary(plan.Candidates, null);
                LastPlan = plan;
                return plan;
            }

            // No active maneuver beats holding: stay calmly tucked in the tow on straights (no lane flickering or chasing weaving rivals!).
            bool canTowOnLine = Mathf.Approximately(s.OpponentSide, 0f)
                && (s.LineClear || (Mathf.Approximately(s.SelfSide, 0f) && s.GapM > 12f));
            if (attacking && onStraightNow && canTowOnLine && s.GapM < s.SelfSpeedMs * TowGapS)
            {
                plan.Maneuver = Maneuver.FollowTow;
                plan.TargetSide = 0f;
                plan.Reason = "follow tow";
            }
            else
            {
                plan.Maneuver = Maneuver.HoldLine;
                plan.TargetSide = s.InBrakingZone ? s.SelfSide : (s.LineMergeFree ? 0f : s.SelfSide);
                plan.Reason = "hold line";
            }
            CandidateForecast reference = holdForecast ?? best;
            plan.ExpectedMarginS = reference.ExpectedMarginS;
            plan.RiskScore = reference.ExpectedRisk;
            plan.EpistemicJs = reference.EpistemicJs;
            plan.UsedNeuralModel = best.UsedNeuralResponse;
            LastPlan = plan;
            return plan;
        }

        private List<ManeuverCandidate> GenerateCandidates(in DuelSnapshot s, bool attacking, bool defending, float oppDragScale)
        {
            List<ManeuverCandidate> list = _candidateScratch;
            list.Clear();
            // When the next braking zone is still > 1.35 s (> 95 m) away, attackers evaluate PassStraight.
            bool onStraight = s.CornerSide == 0f || s.BrakeInM > Mathf.Max(95f, s.SelfSpeedMs * 1.35f);

            // Real defense threat gating: judge fast-closing DRS/tow chasers cleanly before the braking zone
            // without over-defending against distant, non-threatening cars that cannot reach our inside.
            bool oppHasDrsOrTow = oppDragScale > 0.1f && oppDragScale < 0.92f;
            float oppEstClosingMs = s.ClosingSpeedMs + (oppHasDrsOrTow ? (0.92f - oppDragScale) * 10f : 0f);
            float tToBrakeS = s.BrakeInM / Mathf.Max(15f, s.SelfSpeedMs);
            float projectedGapAtBrakeM = s.AbsGapM - Mathf.Max(0f, oppEstClosingMs) * tToBrakeS;
            bool realDefenseThreat = s.HasOverlap || s.AbsGapM <= DefendImmediateGapM || projectedGapAtBrakeM <= DefendThreatAtBrakeM;

            // FIA-compliant widened DefendInside window: evaluate and commit 1 defensive move BEFORE the braking zone
            // (BrakeInM in (Max(35m, 0.60*v), Max(165m, 2.15*v)]) with zero prior defensive moves on this straight).
            bool defendApproachWindow = defending
                && realDefenseThreat
                && s.CornerSide != 0f
                && !s.InBrakingZone
                && s.DefensiveMovesOnStraight == 0
                && s.BrakeInM > Mathf.Max(DefendMinBrakeInM, s.SelfSpeedMs * DefendMinBrakeInS)
                && s.BrakeInM <= Mathf.Max(DefendMaxBrakeInM, s.SelfSpeedMs * DefendMaxBrakeInS);

            bool useCornerHorizon = !onStraight || defendApproachWindow;
            float straightSpan = !useCornerHorizon
                ? (s.CornerSide != 0f ? Mathf.Clamp(s.BrakeInM, 80f, 250f) : Mathf.Clamp(s.SelfSpeedMs * 3.0f, 90f, 250f))
                : 0f;
            float baseHorizon = useCornerHorizon
                ? s.CornerExitM
                : Mathf.Repeat(s.SplineM + straightSpan, s.LoopM);

            // Always include HoldLine as the reference baseline candidate.
            list.Add(new ManeuverCandidate
            {
                Maneuver = Maneuver.HoldLine,
                TargetSide = s.LineMergeFree ? 0f : s.SelfSide,
                LateBraking = false,
                PaceScale = 1f,
                HorizonM = baseHorizon,
            });

            if (defendApproachWindow)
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

            // Slingshot tow discipline: on a long straight, stay calmly tucked in the rival's wake while further back
            // (> pullOutTriggerM) to harvest slipstream + DRS speed, then pull out cleanly BEFORE DrivingSafetyFilter
            // lifts throttle (RacingHeadwayS = 0.15s / LiftContactS = 1.5s) with ~0.85s lateral slew lead.
            float headwayTriggerM = 5.5f + s.SelfSpeedMs * 0.22f;
            float closingTriggerM = 6.0f + Mathf.Max(0f, s.ClosingSpeedMs) * 2.1f;
            float pullOutTriggerM = Mathf.Clamp(Mathf.Max(headwayTriggerM, closingTriggerM), 18f, 44f);
            bool longStraightRun = s.CornerSide == 0f || s.BrakeInM > Mathf.Max(130f, s.SelfSpeedMs * 1.55f);
            bool harvestTowInLine = onStraight && longStraightRun
                && Mathf.Approximately(s.SelfSide, s.OpponentSide)
                && s.GapM > pullOutTriggerM;

            bool stuckBehindRival = Mathf.Approximately(s.SelfSide, s.OpponentSide) && s.GapM < 26f;
            if (attacking && !s.InBrakingZone && !harvestTowInLine && (s.ClosingSpeedMs > -1.5f || (onStraight && s.SelfDragScale < 0.94f) || stuckBehindRival))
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
                        // Inside lunge only within genuine striking distance (prevents hopeless distant divebombs).
                        if (s.HasOverlap || (s.GapM <= Mathf.Max(22f, s.SelfSpeedMs * 0.42f) && (s.ClosingSpeedMs > -0.5f || stuckBehindRival)))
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
                    }
                    else if (Mathf.Approximately(s.OpponentSide, s.CornerSide))
                    {
                        // Genuine switchback: rival defended the inside, so set up wide (-CornerSide) and cut back on exit.
                        if (s.HasOverlap || s.GapM <= Mathf.Max(26f, s.SelfSpeedMs * 0.45f))
                        {
                            list.Add(new ManeuverCandidate
                            {
                                Maneuver = Maneuver.Switchback,
                                TargetSide = side,
                                LateBraking = false,
                                PaceScale = 1f,
                                HorizonM = Mathf.Repeat(baseHorizon + SwitchbackExtraM, s.LoopM),
                            });
                        }
                    }
                    else if (s.HasOverlap || (s.GapM <= 18f && (s.ClosingSpeedMs > 1.0f || s.OpponentSpeedMs < s.SelfSpeedMs * 0.95f)))
                    {
                        // Outside corner attack only when already alongside or closely closing with clear pace advantage;
                        // otherwise stay on HoldLine for cleaner corner exit drive.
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

            // For attacks: complete cleanly once target is gone OR we are clearly ahead with zero overlap.
            // If our nose is ahead (!OpponentIsAhead) while still alongside (HasOverlap), hold our parallel lane
            // cleanly instead of chopping across the rival's front wing.
            if (isAttack && (!s.HasOpponent || (!s.OpponentIsAhead && !s.HasOverlap)))
            {
                Maneuver completed = _committed;
                Release();
                plan.Maneuver = completed;
                plan.TargetSide = (!s.InBrakingZone && s.LineMergeFree) ? 0f : s.SelfSide;
                plan.Ended = true;
                plan.Reason = "pass completed";
                LastPlan = plan;
                return plan;
            }

            string abort = s.SBend ? "fast S-bend"
                         : !laneClear ? "lane closed"
                         : null;

            // Re-evaluate forecast well before the braking zone (skip entry Free check since we're already committed,
            // and never abort mid-pass once already longitudinally overlapped side-by-side).
            if (abort == null && isAttack && !s.HasOverlap && _committed != Maneuver.PassStraight && s.BrakeInM > s.SelfSpeedMs * 0.65f && s.HasOpponent && s.OpponentIsAhead)
            {
                var curCand = new ManeuverCandidate
                {
                    Maneuver = _committed,
                    TargetSide = _committedSide,
                    LateBraking = _committedLate,
                    PaceScale = 1f,
                    HorizonM = _committedHorizonM,
                };
                CandidateForecast f = ActionConditionedWorldModel.PredictInto(
                    s, style, curCand, dyn, _responseModel, _forecastPool[0], _branchPools[0], _probScratch, alreadyCommitted: true);
                plan.Candidates.Add(f);
                plan.EpistemicJs = f.EpistemicJs;
                float abortThreshold = _committed == Maneuver.Switchback ? AbortMarginS * 1.4f : AbortMarginS;
                if (!f.Feasible && f.RejectReason != "track boundary violation") abort = f.RejectReason;
                else if (f.Feasible && f.ExpectedMarginS < -abortThreshold) abort = $"forecast turned ({f.ExpectedMarginS:+0.00;-0.00}s)";
            }

            if (abort != null)
            {
                Release();
                _reengageCooldownUntil = s.TimestampS + AbortCooldownS;
                plan.Maneuver = Maneuver.BackOut;
                // FIA Moving Under Braking: if already inside the braking zone, hold our parallel lane rather than cutting across!
                plan.TargetSide = s.InBrakingZone ? s.SelfSide : (s.LineMergeFree ? 0f : s.SelfSide);
                plan.PaceScale = 0.92f;
                plan.AbortReason = abort;
                plan.Reason = abort;
                LastPlan = plan;
                return plan;
            }

            // Do NOT prematurely end an active attack at _committedHorizonM while actively alongside (s.HasOverlap),
            // closing within AlongsideExtendGapM with speed advantage, or carrying into the braking zone right behind —
            // extend commitment into the braking zone/corner up to MaxCommitS!
            bool expired = s.TimestampS >= _committedUntil;
            bool reachedHorizon = Passed(s.SplineM, _committedHorizonM, s.LoopM);
            bool activelyCompletingPass = isAttack
                && (_committed == Maneuver.PassStraight
                    || _committed == Maneuver.AttackInside
                    || _committed == Maneuver.AttackOutside
                    || _committed == Maneuver.Switchback)
                && s.HasOpponent
                && (s.HasOverlap
                    || (s.OpponentIsAhead && s.GapM <= AlongsideExtendGapM && s.ClosingSpeedMs > AlongsideMinClosingMs)
                    || (s.OpponentIsAhead && s.InBrakingZone && s.GapM <= 10f));

            if (reachedHorizon && activelyCompletingPass && !expired)
            {
                if (_committed == Maneuver.PassStraight && s.CornerSide != 0f)
                {
                    float toExit = Mathf.Repeat(s.CornerExitM - s.SplineM, s.LoopM);
                    if (toExit > 15f && toExit < 240f)
                        _committedHorizonM = s.CornerExitM;
                }
                reachedHorizon = false;
            }

            if (expired || reachedHorizon)
            {
                Maneuver finished = _committed;
                Release();
                plan.Maneuver = finished;
                plan.TargetSide = (isAttack && !s.OpponentIsAhead && !s.HasOverlap && !s.InBrakingZone && s.LineMergeFree)
                    ? 0f
                    : s.SelfSide;
                plan.Ended = true;
                plan.Reason = (isAttack && (!s.HasOpponent || !s.OpponentIsAhead))
                    ? "pass completed"
                    : "maneuver completed at horizon";
                LastPlan = plan;
                return plan;
            }

            float holdSide = _committedSide;
            // Switchback cutback: once past apex with clear racing line and no overlap/braking, cut back onto the line for exit drive.
            if (_committed == Maneuver.Switchback
                && !s.InBrakingZone && !s.HasOverlap && s.LineMergeFree
                && Passed(s.SplineM, Mathf.Repeat(_committedHorizonM - SwitchbackExtraM - 20f, s.LoopM), s.LoopM))
            {
                holdSide = 0f;
            }

            plan.Maneuver = _committed;
            plan.TargetSide = holdSide;
            plan.LateBraking = _committedLate;
            plan.HorizonM = _committedHorizonM;
            plan.ExpiryTimeS = _committedUntil;
            plan.Reason = HoldingReason(_committed);
            LastPlan = plan;
            return plan;
        }

        private string FormatCandidateSummary(List<CandidateForecast> candidates, string prefix)
        {
            _reasonSb.Clear();
            if (!string.IsNullOrEmpty(prefix)) _reasonSb.Append(prefix);
            for (int i = 0; i < candidates.Count; i++)
            {
                CandidateForecast f = candidates[i];
                _reasonSb.Append(ManeuverName(f.Candidate.Maneuver)).Append(LaneLabel(f.Candidate.TargetSide));
                if (!f.Feasible)
                {
                    _reasonSb.Append(" REJ(").Append(f.RejectReason).Append(") | ");
                }
                else
                {
                    _reasonSb.Append(" m=").Append(f.ExpectedMarginS.ToString("+0.00;-0.00"))
                             .Append("s r=").Append(f.ExpectedRisk.ToString("0.00"))
                             .Append(" u=").Append(f.UtilityScore.ToString("+0.00;-0.00"))
                             .Append(" | ");
                }
            }
            return _reasonSb.ToString();
        }

        private static string ManeuverName(Maneuver m)
        {
            int idx = (int)m;
            return (uint)idx < (uint)ManeuverNames.Length ? ManeuverNames[idx] : "Unknown";
        }

        private static string HoldingReason(Maneuver m)
        {
            int idx = (int)m;
            return (uint)idx < (uint)HoldingReasons.Length ? HoldingReasons[idx] : "holding committed";
        }

        private static float LoopGap(float loopM, float a, float b) =>
            Mathf.Abs(Mathf.Repeat(b - a + loopM * 0.5f, loopM) - loopM * 0.5f);

        private static bool Passed(float curM, float targetM, float loopM) =>
            Mathf.Repeat(curM - targetM, loopM) < loopM * 0.5f;

        private static string LaneLabel(float side) => side < 0f ? "(L)" : side > 0f ? "(R)" : "(line)";
    }
}
