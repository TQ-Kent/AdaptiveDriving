using System;
using F1Racing.Race;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>
    /// D04d Action-Conditioned Tactical World Model (architecture v1.2 §2 &amp; sequence Phase 2-4).
    /// Given a DuelSnapshot, an OpponentStyleEstimate, a ManeuverCandidate, and a response probability model
    /// (rule-based template OR neural-trained MLP), rolls out time-indexed 2D track-relative trajectories for both cars
    /// across all plausible opponent response branches, returning weighted exit margins, exit-speed deltas,
    /// clearances, constraint violations, and risk scores.
    /// </summary>
    public static class ActionConditionedWorldModel
    {
        public const float RolloutStepS = 0.10f;
        public const float DefaultHorizonS = 6.5f;   // enough to reach corner exit cleanly without linear extrapolation blowup
        public const float LaneOffsetM = 3.5f;
        public const float LateralSlewMs = 4.0f;     // matches AIDriver.ActiveManeuverSlewMs (4.2 m/s) during committed pull-outs
        public const float CarHalfWidthM = 1.0f;
        public const float CarHalfLengthM = 2.5f;
        public const float MinSafeClearanceM = 1.15f;

        private static readonly TemplateTacticalResponseModel FallbackTemplate = new TemplateTacticalResponseModel();

        /// <summary>Plan &amp; dynamics callbacks bound to the current track and shared vehicle spec.</summary>
        public struct RolloutDynamics
        {
            /// <summary>(laneSide [-1,0,+1], lateBraking, splineM) -> planned target speed (m/s).</summary>
            public Func<float, bool, float, float> SelfPlanSpeed;
            /// <summary>(laneSide [-1,0,+1], lateBraking, splineM) -> opponent estimated target speed (m/s).</summary>
            public Func<float, bool, float, float> OpponentPlanSpeed;
            /// <summary>(speedMs, dragScale) -> full throttle accel (m/s^2) under shared car spec.</summary>
            public Func<float, float, float> AccelAt;
            /// <summary>Opponent's current observed drag scale (1.0 normal, lower when opponent also has DRS/tow).</summary>
            public float OpponentDragScale;
            /// <summary>(laneSide [-1,0,+1], splineM) -> lane arc-length / centre-line arc-length.</summary>
            public Func<float, float, float> LaneStretch;
            /// <summary>(splineM) -> racing line lateral offset from track centre (m).</summary>
            public Func<float, float> RacingLineOffset;
        }

        /// <summary>
        /// Evaluates one <paramref name="candidate"/> across all 5 opponent responses and aggregates weighted outcomes.
        /// When <paramref name="alreadyCommitted"/> is true, skips initial-entry Free checks (caller checks Clear instead).
        /// </summary>
        public static CandidateForecast Predict(
            in DuelSnapshot s,
            in OpponentStyleEstimate style,
            in ManeuverCandidate candidate,
            in RolloutDynamics dyn,
            ITacticalResponseModel responseModel,
            float[] probScratch = null,
            bool alreadyCommitted = false)
        {
            return PredictInto(s, style, candidate, dyn, responseModel, new CandidateForecast(), null, probScratch, alreadyCommitted);
        }

        /// <summary>
        /// Zero-allocation variant of <see cref="Predict"/>: writes results into caller-owned <paramref name="dst"/>
        /// and reuses <paramref name="branchPool"/> entries (length &gt;= 5) when provided.
        /// </summary>
        public static CandidateForecast PredictInto(
            in DuelSnapshot s,
            in OpponentStyleEstimate style,
            in ManeuverCandidate candidate,
            in RolloutDynamics dyn,
            ITacticalResponseModel responseModel,
            CandidateForecast dst,
            ResponseBranchForecast[] branchPool = null,
            float[] probScratch = null,
            bool alreadyCommitted = false)
        {
            CandidateForecast forecast = dst ?? new CandidateForecast();
            forecast.Reset(candidate, !s.MultiCarTraffic && s.HasOpponent);

            // Pre-rollout static feasibility checks.
            string staticReject = CheckStaticConstraints(s, candidate, alreadyCommitted);
            if (staticReject != null)
            {
                forecast.Feasible = false;
                forecast.RejectReason = staticReject;
                return forecast;
            }

            if (dyn.SelfPlanSpeed == null || dyn.OpponentPlanSpeed == null || dyn.AccelAt == null)
            {
                forecast.Feasible = false;
                forecast.Supported = false;
                forecast.RejectReason = "missing dynamics";
                return forecast;
            }

            float[] probs = probScratch ?? new float[OpponentStyleEstimate.ResponseCount];
            bool modelSupported = false;
            bool modelOk = responseModel != null && responseModel.Predict(s, style, candidate, probs, out modelSupported);
            if (responseModel is NeuralTacticalResponseModel neural && neural.IsNeural)
            {
                float js = neural.LastEpistemicJs;
                forecast.EpistemicJs = float.IsFinite(js) && js > 0f ? js : 0f;
            }
            if (!modelOk)
            {
                FallbackTemplate.Predict(s, style, candidate, probs, out modelSupported);
                forecast.UsedNeuralResponse = false;
                forecast.Supported = false;
            }
            else
            {
                forecast.UsedNeuralResponse = responseModel.IsNeural && modelSupported;
                forecast.Supported &= modelSupported;
            }

            // Compute entropy of response distribution (uncertainty indicator).
            float entropy = 0f;
            for (int i = 0; i < OpponentStyleEstimate.ResponseCount; i++)
                if (probs[i] > 1e-6f) entropy -= probs[i] * Mathf.Log(probs[i]);
            forecast.ResponseEntropy = entropy;

            float weightedMargin = 0f, weightedExitV = 0f, weightedRisk = 0f, weightSum = 0f;
            float yieldOnlyWeight = 0f, nonYieldMargin = 0f, nonYieldWeight = 0f;
            bool anyBoundaryViolation = false;
            bool severeRoomViolation = false;

            for (int i = 0; i < OpponentStyleEstimate.ResponseCount; i++)
            {
                var resp = (OpponentResponse)i;
                float w = probs[i];
                if (w <= 1e-4f) continue;

                ResponseBranchForecast branch = (branchPool != null && i < branchPool.Length && branchPool[i] != null)
                    ? branchPool[i]
                    : new ResponseBranchForecast();
                RolloutBranchInto(s, candidate, resp, w, dyn, branch);
                forecast.Branches.Add(branch);
                if (!branch.Valid) continue;

                weightSum += w;
                weightedMargin += w * branch.ExitMarginS;
                weightedExitV += w * branch.ExitSpeedAdvantageMs;
                weightedRisk += w * branch.RiskScore;
                forecast.MinClearanceAcrossBranchesM = Mathf.Min(forecast.MinClearanceAcrossBranchesM, branch.MinClearanceM);

                if (branch.TrackBoundaryViolation && w > 0.15f) anyBoundaryViolation = true;
                if (branch.InsufficientRoom && w > 0.25f) severeRoomViolation = true;
                if (resp == OpponentResponse.YieldBackOut) yieldOnlyWeight += w;
                else { nonYieldMargin += w * branch.ExitMarginS; nonYieldWeight += w; }
            }

            if (weightSum <= 1e-4f || !float.IsFinite(weightedMargin))
            {
                forecast.Feasible = false;
                forecast.Supported = false;
                forecast.RejectReason = "no valid forecast";
                return forecast;
            }

            forecast.ExpectedMarginS = weightedMargin / weightSum;
            forecast.ExpectedExitSpeedAdvantageMs = weightedExitV / weightSum;
            forecast.ExpectedRisk = weightedRisk / weightSum;

            // Architecture v1.2 §2: reject track-boundary violations, insufficient room, and late attacks that only work if opponent yields.
            if (anyBoundaryViolation)
            {
                forecast.Feasible = false;
                forecast.RejectReason = "track boundary violation";
            }
            else if (severeRoomViolation && candidate.Maneuver != Maneuver.HoldLine && candidate.Maneuver != Maneuver.BackOut)
            {
                forecast.Feasible = false;
                forecast.RejectReason = "insufficient room under overlap";
            }
            else if (candidate.LateBraking && nonYieldWeight > 0.2f && (nonYieldMargin / nonYieldWeight) < -0.18f && forecast.ExpectedMarginS > 0f && yieldOnlyWeight > 0f)
            {
                forecast.Feasible = false;
                forecast.RejectReason = "late attack requires opponent yield";
            }

            return forecast;
        }

        private static string CheckStaticConstraints(in DuelSnapshot s, in ManeuverCandidate cand, bool alreadyCommitted)
        {
            if (cand.Maneuver == Maneuver.HoldLine || cand.Maneuver == Maneuver.BackOut || cand.Maneuver == Maneuver.FollowTow)
                return null;

            if (!alreadyCommitted)
            {
                bool laneFree = cand.TargetSide < 0f ? s.LeftFree : cand.TargetSide > 0f ? s.RightFree : s.LineFree;
                if (!laneFree) return "no room";

                if (cand.TargetSide * s.SelfSide < 0f)
                    return "crossing the track";

                // Overlap rule: cannot sweep into opponent's lane while longitudinally overlapped.
                if (s.HasOverlap && Mathf.Approximately(cand.TargetSide, s.OpponentSide))
                    return "overlap lane occupied";
            }

            // Architecture v1.2 §2: a late inside attack MUST have a feasible abort path (brake to opponent speed before contact).
            if (cand.LateBraking && s.OpponentIsAhead && s.GapM > LookaheadTacticalDriver.AbortGapM)
            {
                float closing = Mathf.Max(0f, s.SelfSpeedMs - s.OpponentSpeedMs);
                float decel = Mathf.Max(5f, LookaheadTacticalDriver.AbortDecelShare * s.SelfBrakeDecelMs2);
                float stopDist = closing * closing / (2f * decel);
                if (stopDist > s.GapM - LookaheadTacticalDriver.AbortGapM)
                    return "no feasible abort path";
            }

            // FIA F1 Rule — Moving Under Braking: never initiate a lateral lane change once inside the braking zone with a rival close!
            if (!alreadyCommitted && s.InBrakingZone && !Mathf.Approximately(cand.TargetSide, s.SelfSide) && s.AbsGapM < 28f)
                return "F1 rule: no moving under braking";

            // FIA F1 Rule — Defending & Weaving on a Straight: at most ONE defensive move per straight (no weaving to break tow).
            if (cand.Maneuver == Maneuver.DefendInside)
            {
                if (s.InBrakingZone || s.BrakeInM <= Mathf.Max(35f, s.SelfSpeedMs * 0.60f))
                    return "F1 rule: too late to defend (braking zone)";
                if (s.DefensiveMovesOnStraight >= 1)
                    return "F1 rule: one defensive move per straight";
            }

            return null;
        }

        /// <summary>Smooth longitudinal + lateral slipstream wake factor [0, 1] as a car pulls out of a rival's tow.</summary>
        private static float SmoothWakeTow(float gapM, float selfSpeedMs, float absLatDeltaM)
        {
            if (gapM <= 0f || absLatDeltaM >= RaceRules.SlipstreamLateralM) return 0f;
            float gapS = gapM / Mathf.Max(10f, selfSpeedMs);
            if (gapS >= RaceRules.SlipstreamGapS) return 0f;
            float longFactor = 1f - gapS / RaceRules.SlipstreamGapS;
            float u = absLatDeltaM / RaceRules.SlipstreamLateralM;
            float latFactor = 1f - u * u * (3f - 2f * u); // smoothstep wake fade 1 -> 0 across [0, 2.6 m]
            return longFactor * latFactor;
        }

        /// <summary>Rolls out both cars in 2D track-relative coordinates (s, lateral, v) into <paramref name="branch"/>.</summary>
        private static void RolloutBranchInto(
            in DuelSnapshot s,
            in ManeuverCandidate cand,
            OpponentResponse response,
            float weight,
            in RolloutDynamics dyn,
            ResponseBranchForecast branch)
        {
            branch.Reset(response, weight);

            float loopM = Mathf.Max(100f, s.LoopM);
            float horizonDistM = Mathf.Repeat(cand.HorizonM - s.SplineM, loopM);
            if (horizonDistM < 15f || horizonDistM > loopM * 0.5f) horizonDistM = Mathf.Clamp(s.SelfSpeedMs * 2.8f, 45f, 250f);
            else horizonDistM = Mathf.Clamp(horizonDistM, 35f, 360f);

            // Corner-phase thresholds anchored against BrakeInM so defending from 120-180 m out does not
            // apply corner-exit speed penalties while still on the straight before the braking point.
            bool hasUpcomingCorner = s.CornerSide != 0f && s.BrakeInM > 0f && s.BrakeInM < horizonDistM;
            float defendApexS = Mathf.Max(horizonDistM * 0.48f, hasUpcomingCorner ? Mathf.Min(s.BrakeInM + 10f, horizonDistM * 0.78f) : 0f);
            float oppSwitchS = Mathf.Max(horizonDistM * 0.52f, hasUpcomingCorner ? Mathf.Min(s.BrakeInM + 15f, horizonDistM * 0.80f) : 0f);
            float oppExitS = Mathf.Max(horizonDistM * 0.50f, hasUpcomingCorner ? Mathf.Min(s.BrakeInM + 15f, horizonDistM * 0.80f) : 0f);
            float selfSwitchS = Mathf.Max(horizonDistM * 0.55f, hasUpcomingCorner ? Mathf.Min(s.BrakeInM + 18f, horizonDistM * 0.82f) : 0f);
            float selfSwitchExitS = Mathf.Max(horizonDistM * 0.60f, hasUpcomingCorner ? Mathf.Min(s.BrakeInM + 22f, horizonDistM * 0.85f) : 0f);

            // Initial states relative to self's start splineM (selfS = 0, oppS = GapM).
            float selfS = 0f;
            float oppS = s.GapM;
            float selfV = Mathf.Max(5f, s.SelfSpeedMs);
            float oppV = Mathf.Max(5f, s.OpponentSpeedMs);
            float selfLat = s.SelfLateralM;
            float oppLat = s.OpponentLateralM;
            float selfTargetSide = cand.TargetSide;
            bool selfLate = cand.LateBraking;

            // Separate slipstream wake fade from persistent DRS drag reduction (symmetric for attacker & fast-closing chaser).
            float baseSelfDrag = s.SelfDragScale > 0.1f ? s.SelfDragScale : 1f;
            float baseOppDrag = dyn.OpponentDragScale > 0.1f ? dyn.OpponentDragScale : 1f;
            float initTow = s.OpponentIsAhead ? SmoothWakeTow(s.GapM, s.SelfSpeedMs, Mathf.Abs(s.OpponentLateralM - s.SelfLateralM)) : 0f;
            float drsLikely = Mathf.Clamp01((0.75f - baseSelfDrag) / 0.15f);
            float towCutCoeff = Mathf.Lerp(0.42f, 0.16f, drsLikely);
            float cleanAirSelfDrag = (baseSelfDrag < 1f && initTow > 0.05f)
                ? Mathf.Clamp(baseSelfDrag / Mathf.Max(0.55f, 1f - towCutCoeff * initTow), baseSelfDrag, 1f)
                : baseSelfDrag;

            float initOppTow = !s.OpponentIsAhead ? SmoothWakeTow(-s.GapM, s.OpponentSpeedMs, Mathf.Abs(s.SelfLateralM - s.OpponentLateralM)) : 0f;
            float oppDrsLikely = Mathf.Clamp01((0.75f - baseOppDrag) / 0.15f);
            float oppTowCutCoeff = Mathf.Lerp(0.42f, 0.16f, oppDrsLikely);
            float cleanAirOppDrag = (baseOppDrag < 0.99f && initOppTow > 0.05f)
                ? Mathf.Clamp(baseOppDrag / Mathf.Max(0.55f, 1f - oppTowCutCoeff * initOppTow), baseOppDrag, 1f)
                : baseOppDrag;

            // Determine opponent's lane, braking, and exit behavior under this response branch!
            ResolveOpponentBranchPolicy(s, cand, response, out float oppTargetSide, out bool oppLate, out float oppExitBoost, out float oppPaceScale, out bool oppSwitchesLate);

            float selfFinishT = float.PositiveInfinity, oppFinishT = float.PositiveInfinity;
            float selfFinishV = selfV, oppFinishV = oppV;
            float maxEdgeM = Mathf.Max(2f, s.TrackHalfWidthM - 1.2f);
            float t = 0f;

            while (t <= DefaultHorizonS && (float.IsInfinity(selfFinishT) || float.IsInfinity(oppFinishT)))
            {
                float selfAbsM = s.SplineM + selfS;
                float oppAbsM = s.SplineM + oppS;

                // Switchback maneuver: wait until past apex then cut back onto the racing line for exit drive.
                float activeSelfSide = (cand.Maneuver == Maneuver.Switchback && selfS > selfSwitchS) ? 0f : selfTargetSide;
                float activeOppSide = (oppSwitchesLate && oppS > oppSwitchS) ? 0f : oppTargetSide;

                float lineSelf = dyn.RacingLineOffset != null ? dyn.RacingLineOffset(selfAbsM) : 0f;
                float lineOpp = dyn.RacingLineOffset != null ? dyn.RacingLineOffset(oppAbsM) : 0f;
                float selfGoalLat = Mathf.Clamp(lineSelf + activeSelfSide * LaneOffsetM, -maxEdgeM, maxEdgeM);
                float oppGoalLat = Mathf.Clamp(lineOpp + activeOppSide * LaneOffsetM, -maxEdgeM, maxEdgeM);

                // Lateral motion (slewing toward target lane).
                selfLat = Mathf.MoveTowards(selfLat, selfGoalLat, LateralSlewMs * RolloutStepS);
                oppLat = Mathf.MoveTowards(oppLat, oppGoalLat, LateralSlewMs * RolloutStepS);

                // Track boundary check: match real sporting track limits (+0.4 m slack beyond white line, not falsely aborting on kerb sweeps).
                if (t > RolloutStepS && Mathf.Abs(selfLat) > s.TrackHalfWidthM + 0.4f) branch.TrackBoundaryViolation = true;

                // Target speeds from lane-specific speed plans.
                float selfPlanV = dyn.SelfPlanSpeed(activeSelfSide, selfLate, selfAbsM) * Mathf.Clamp(cand.PaceScale, 0.5f, 1.0f);
                float oppPlanV = dyn.OpponentPlanSpeed(activeOppSide, oppLate, oppAbsM) * oppPaceScale;

                // Defending the tight inside of a corner compromises exit traction relative to the racing line (symmetric for both cars).
                if (cand.Maneuver == Maneuver.DefendInside && selfS > defendApexS)
                    selfPlanV *= 0.94f;
                if (s.OpponentIsAhead && s.CornerSide != 0f && Mathf.Approximately(activeOppSide, s.CornerSide) && oppS > defendApexS)
                    oppPlanV *= 0.955f;
                // Switchback exit traction advantage ONLY when actually cutting back from outside the corner onto the racing line.
                if (cand.Maneuver == Maneuver.Switchback && s.CornerSide != 0f && Mathf.Approximately(cand.TargetSide, -s.CornerSide) && selfS > selfSwitchExitS)
                    selfPlanV *= 1.055f;
                if (oppExitBoost > 1f && oppS > oppExitS)
                    oppPlanV *= oppExitBoost;

                // Longitudinal integration using shared vehicle acceleration curve with smooth slipstream wake fade on pull-out!
                float curTow = oppS > selfS ? SmoothWakeTow(oppS - selfS, selfV, Mathf.Abs(oppLat - selfLat)) : 0f;
                float selfDrag = (baseSelfDrag < 1f && initTow > 0.05f)
                    ? Mathf.Clamp(cleanAirSelfDrag * (1f - towCutCoeff * curTow), baseSelfDrag, 1f)
                    : (baseSelfDrag >= 0.99f && curTow > 0.05f ? Mathf.Clamp(1f - 0.35f * curTow, 0.65f, 1f) : baseSelfDrag);
                float curOppTow = selfS > oppS ? SmoothWakeTow(selfS - oppS, oppV, Mathf.Abs(selfLat - oppLat)) : 0f;
                float oppDrag = (baseOppDrag < 0.99f && initOppTow > 0.05f)
                    ? Mathf.Clamp(cleanAirOppDrag * (1f - oppTowCutCoeff * curOppTow), baseOppDrag, 1f)
                    : baseOppDrag;

                // Physical same-lane blocking matching DrivingSafetyFilter: a car staying directly behind a slower rival
                // loses DRS, lifts throttle (aero coasting) below RacingHeadwayS (0.15 s) or LiftContactS (1.5 s),
                // and brakes below BrakeContactS (0.75 s) — it cannot ghost through the rival on HoldLine!
                bool sameLaneBehind = s.OpponentIsAhead && selfS < oppS && Mathf.Abs(selfLat - oppLat) < CarHalfWidthM * 2f + 0.35f;
                float selfThrottleScale = 1f;
                float selfSafetyBrake = 0f;
                if (sameLaneBehind)
                {
                    float clearGapM = Mathf.Max(0f, oppS - selfS - CarHalfLengthM * 2f);
                    float timeGapS = clearGapM / Mathf.Max(1f, selfV);
                    float closingMs = selfV - oppV;
                    float contactS = closingMs > 0.05f ? clearGapM / closingMs : float.PositiveInfinity;
                    if (timeGapS < DrivingSafetyFilter.RacingHeadwayS && selfV > 3f)
                    {
                        selfDrag = 1f;
                        selfThrottleScale = 0f;
                        selfSafetyBrake = Mathf.Max(selfSafetyBrake, Mathf.Clamp01(1f - 2f * timeGapS / DrivingSafetyFilter.RacingHeadwayS) * 0.5f);
                    }
                    if (contactS <= DrivingSafetyFilter.LiftContactS)
                    {
                        selfDrag = 1f;
                        selfThrottleScale = Mathf.Min(selfThrottleScale, 0.2f);
                        if (contactS < DrivingSafetyFilter.BrakeContactS && selfV > 3f)
                        {
                            selfThrottleScale = 0f;
                            selfSafetyBrake = Mathf.Max(selfSafetyBrake, Mathf.Clamp01(closingMs * 0.25f));
                        }
                    }
                }

                float selfA = Mathf.Max(0f, dyn.AccelAt(selfV, selfDrag));
                float oppA = Mathf.Max(0f, dyn.AccelAt(oppV, oppDrag));
                if (selfThrottleScale <= 0f)
                {
                    // Lifted off throttle (aero drag coasting + optional safety braking).
                    float decel = 0.0008f * selfV * selfV + s.SelfBrakeDecelMs2 * selfSafetyBrake;
                    selfV = Mathf.Max(1f, selfV - decel * RolloutStepS);
                }
                else if (selfThrottleScale < 1f)
                {
                    // Partial lift (20% throttle under LiftContactS): net accel drops sharply against full aero drag.
                    float netA = selfA * selfThrottleScale - 0.0006f * selfV * selfV * (1f - selfThrottleScale);
                    selfV = selfV < selfPlanV ? Mathf.Min(selfPlanV, selfV + netA * RolloutStepS) : Mathf.Max(selfPlanV, selfV - s.SelfBrakeDecelMs2 * RolloutStepS);
                }
                else
                {
                    selfV = selfV < selfPlanV ? Mathf.Min(selfPlanV, selfV + selfA * RolloutStepS) : Mathf.Max(selfPlanV, selfV - s.SelfBrakeDecelMs2 * RolloutStepS);
                }
                oppV = oppV < oppPlanV ? Mathf.Min(oppPlanV, oppV + oppA * RolloutStepS) : Mathf.Max(oppPlanV, oppV - s.SelfBrakeDecelMs2 * RolloutStepS);
                selfV = Mathf.Max(1f, selfV);
                oppV = Mathf.Max(1f, oppV);

                float kSelf = dyn.LaneStretch != null ? Mathf.Max(0.5f, dyn.LaneStretch(activeSelfSide, selfAbsM)) : 1f;
                float kOpp = dyn.LaneStretch != null ? Mathf.Max(0.5f, dyn.LaneStretch(activeOppSide, oppAbsM)) : 1f;

                float prevSelfS = selfS, prevOppS = oppS;
                selfS += selfV * RolloutStepS / kSelf;
                oppS += oppV * RolloutStepS / kOpp;
                if (sameLaneBehind && prevSelfS < prevOppS)
                    selfS = Mathf.Min(selfS, oppS - 5.2f);
                t += RolloutStepS;

                if (float.IsInfinity(selfFinishT) && selfS >= horizonDistM)
                {
                    float frac = Mathf.Clamp01((horizonDistM - prevSelfS) / Mathf.Max(1e-4f, selfS - prevSelfS));
                    selfFinishT = (t - RolloutStepS) + frac * RolloutStepS;
                    selfFinishV = selfV;
                }
                if (float.IsInfinity(oppFinishT) && oppS >= horizonDistM)
                {
                    float frac = Mathf.Clamp01((horizonDistM - prevOppS) / Mathf.Max(1e-4f, oppS - prevOppS));
                    oppFinishT = (t - RolloutStepS) + frac * RolloutStepS;
                    oppFinishV = oppV;
                }

                // Clearance and overlap geometry.
                float ds = Mathf.Abs(oppS - selfS);
                float dLat = Mathf.Abs(oppLat - selfLat);
                bool overlap = ds < CarHalfLengthM * 2f;
                float clearance;
                if (overlap)
                {
                    clearance = Mathf.Max(0f, dLat - CarHalfWidthM * 2f);
                }
                else
                {
                    float gapLong = Mathf.Max(0f, ds - CarHalfLengthM * 2f);
                    float gapSide = Mathf.Max(0f, dLat - CarHalfWidthM * 2f);
                    clearance = Mathf.Sqrt(gapLong * gapLong + gapSide * gapSide);
                }
                branch.MinClearanceM = Mathf.Min(branch.MinClearanceM, clearance);
                if (overlap && dLat < CarHalfWidthM * 2f + 0.35f) branch.InsufficientRoom = true;
            }

            // If either car didn't finish within the rollout horizon, extrapolate with a realistic speed floor & cap.
            if (float.IsInfinity(selfFinishT))
            {
                selfFinishT = t + Mathf.Min(3f, Mathf.Max(0f, horizonDistM - selfS) / Mathf.Max(15f, selfV));
                selfFinishV = selfV;
            }
            if (float.IsInfinity(oppFinishT))
            {
                oppFinishT = t + Mathf.Min(3f, Mathf.Max(0f, horizonDistM - oppS) / Mathf.Max(15f, oppV));
                oppFinishV = oppV;
            }

            if (!float.IsFinite(selfFinishT) || !float.IsFinite(oppFinishT))
            {
                branch.Valid = false;
                return;
            }

            // Margin > 0 means self beats opponent to the horizon (ahead / retained lead); bounded against horizon edge artifacts.
            branch.ExitMarginS = Mathf.Clamp(oppFinishT - selfFinishT, -2.5f, 2.5f);
            branch.ExitSpeedAdvantageMs = Mathf.Clamp(selfFinishV - oppFinishV, -20f, 20f);

            // Risk score combines proximity clearance, late-braking aggression, outside-overlap washout risk, and overlap tightness.
            float clearanceRisk = branch.MinClearanceM < MinSafeClearanceM
                ? Mathf.Clamp01((MinSafeClearanceM - branch.MinClearanceM) / MinSafeClearanceM) * 0.45f
                : 0f;
            float boundaryRisk = branch.TrackBoundaryViolation ? 0.50f : 0f;
            float roomRisk = branch.InsufficientRoom ? 0.40f : 0f;
            float lateRisk = cand.LateBraking ? 0.05f : 0f;
            float outsideOverlapRisk = (cand.Maneuver == Maneuver.AttackOutside && branch.MinClearanceM < MinSafeClearanceM * 1.35f) ? 0.045f : 0f;
            branch.RiskScore = clearanceRisk + boundaryRisk + roomRisk + lateRisk + outsideOverlapRisk;
        }

        private static void ResolveOpponentBranchPolicy(
            in DuelSnapshot s,
            in ManeuverCandidate cand,
            OpponentResponse response,
            out float oppSide,
            out bool oppLate,
            out float oppExitBoost,
            out float oppPaceScale,
            out bool oppSwitchesLate)
        {
            oppSide = s.OpponentSide;
            oppLate = false;
            oppExitBoost = 1f;
            oppPaceScale = 1f;
            oppSwitchesLate = false;

            float inside = s.CornerSide;
            switch (response)
            {
                case OpponentResponse.HoldLine:
                    oppSide = s.OpponentSide;
                    break;
                case OpponentResponse.DefendInside:
                    oppSide = inside != 0f ? inside : s.OpponentSide;
                    // Moving off the racing line onto the tighter inside costs slight corner exit speed unless squared off.
                    oppPaceScale = 0.985f;
                    break;
                case OpponentResponse.LateBrake:
                    // If behind us and we didn't cover inside, rival dives down the inside late; if we defended inside, rival brakes late on outside.
                    if (!s.OpponentIsAhead)
                        oppSide = (inside != 0f && !Mathf.Approximately(cand.TargetSide, inside)) ? inside : (inside != 0f ? -inside : -cand.TargetSide);
                    else
                        oppSide = s.OpponentSide;
                    oppLate = true;
                    // Inside lunge when door is open gains strong entry/apex pace; forced outside lunge loses pace.
                    oppPaceScale = (!s.OpponentIsAhead && inside != 0f && Mathf.Approximately(oppSide, inside)) ? 1.08f : 0.93f;
                    break;
                case OpponentResponse.Switchback:
                    // Rival sets up wide and cuts back onto the racing line on exit ONLY when we vacated it (defending inside).
                    if (inside != 0f)
                    {
                        bool lineOpen = Mathf.Approximately(cand.TargetSide, inside);
                        oppSide = -inside;
                        oppSwitchesLate = lineOpen;
                        oppExitBoost = lineOpen ? 1.15f : 1.01f;
                    }
                    break;
                case OpponentResponse.YieldBackOut:
                    oppSide = s.OpponentSide;
                    oppPaceScale = 0.91f;
                    break;
            }
        }
    }
}
