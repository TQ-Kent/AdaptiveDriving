using F1Racing.Track;
using UnityEngine;

namespace F1Racing.Race
{
    /// <summary>One DRS zone: a detection line, then an activation stretch (spline distances, m).</summary>
    public readonly struct DrsZone
    {
        public readonly float DetectionM, StartM, EndM;
        public DrsZone(float detectionM, float startM, float endM) { DetectionM = detectionM; StartM = startM; EndM = endM; }
    }

    /// <summary>
    /// Simplified F1 sporting rules (FIA 2025-26, cut down for a short single race). Pure helpers, checked in
    /// Editor/SeamSelfCheck. RaceManager applies them identically to human and AI cars. Values are game choices, not FIA text:
    /// - Track limits: all four wheels past the white line is a strike; 3rd strike = black-and-white flag, 4th and
    ///   every later one = +5 s. A lap with a strike cannot be a best or fastest lap.
    /// - DRS: only inside a zone, from the car's 2nd lap, when it crossed the zone's detection line under 1.0 s
    ///   behind the car in front (any car, lapped or not). Braking closes it (F1CarController).
    /// - Start: moving more than 0.5 m before lights out is a jump start, +5 s.
    /// - Points 25-18-15-12-10-8-6-4-2-1 for P1-P10; fastest lap is shown, with no point (2025 rule).
    /// </summary>
    public static class RaceRules
    {
        public const float TrackLimitSlackM = 1.0f;  // car centre this far past the line: all four wheels are off
        public const int BlackWhiteFlagStrike = 3;
        public const float TrackLimitPenaltyS = 5f;
        public const float DrsGapS = 1.0f;
        public const int DrsFromLap = 2;
        public const float JumpStartM = 0.5f, JumpStartPenaltyS = 5f;
        public const float BlueFlagGapS = 1.0f;
        public const float YellowStoppedMs = 4f, YellowWarnAheadM = 250f;
        // FIA ISC Appendix L Ch. IV §2: defending/weaving on a straight (1 defensive move + legal return) & moving under braking.
        public const float WeavingThreatGapM = 35f;
        public const float WeavingAttackGapM = 40f;
        public const float WeavingMinSwingM = 1.8f;
        public const float WeavingOppositeSideM = 1.6f;
        public const float WeavingStraightCurv = 0.004f;
        public const float WeavingMinSpeedMs = 35f;
        public const float WeavingPenaltyS = 5f;
        public const float BrakingMoveThreatGapM = 25f;
        public const float BrakingMoveMinBrake = 0.25f;
        public const float BrakingMoveMinShiftM = 1.6f;
        public const float BrakingMoveMinSpeedMs = 25f;
        public const float MovingUnderBrakingPenaltyS = 5f;
        private static readonly int[] PointsTable = { 25, 18, 15, 12, 10, 8, 6, 4, 2, 1 };

        private static TrackLayoutData _zonesFor;
        private static DrsZone[] _zones;

        /// <summary>The open circuit's DRS zones (Monza: the Serraglio run to Ascari, and the main straight).</summary>
        public static DrsZone[] Zones
        {
            get
            {
                TrackLayoutData data = F1TrackGenerator.Active;
                if (data == _zonesFor) return _zones;
                var zones = new DrsZone[data.Drs.Length / 3];
                for (int i = 0; i < zones.Length; i++) zones[i] = new DrsZone(data.Drs[3 * i], data.Drs[3 * i + 1], data.Drs[3 * i + 2]);
                _zonesFor = data;
                return _zones = zones;
            }
        }

        // Slipstream: a car up to 1.2 s behind another and within 2.6 m sideways gets reduced drag (shared across human & AI).
        // Off on lap 1 until 200 m past the start line so the packed grid launch stays orderly.
        public const float SlipstreamGapS = 1.2f, SlipstreamLateralM = 2.6f, SlipstreamOffAfterStartM = 200f;

        /// <summary>0..1 tow from a car <paramref name="gapS"/> seconds ahead and <paramref name="lateralM"/> to the side.</summary>
        public static float SlipstreamFactor(float gapS, float lateralM) =>
            float.IsFinite(gapS) && gapS > 0f && gapS < SlipstreamGapS && Mathf.Abs(lateralM) < SlipstreamLateralM ? 1f - gapS / SlipstreamGapS : 0f;

        public static bool PastTrackLimit(float lateralM, float trackHalfWidthM) => Mathf.Abs(lateralM) > trackHalfWidthM + TrackLimitSlackM;

        /// <summary>Time penalty (s) for strike number <paramref name="strike"/> (1-based).</summary>
        public static float PenaltyForStrike(int strike) => strike > BlackWhiteFlagStrike ? TrackLimitPenaltyS : 0f;

        /// <summary><paramref name="lap"/> is the 1-based lap the car is on; gap is to the last car over the detection line.</summary>
        public static bool DrsEligible(int lap, float gapToCarAheadS) =>
            lap >= DrsFromLap && float.IsFinite(gapToCarAheadS) && gapToCarAheadS >= 0f && gapToCarAheadS < DrsGapS;

        /// <summary>
        /// Real FIA 1.0 s detection check using race progress so a detection line placed just before Start/Finish
        /// (e.g. Monza Parabolica exit at 5 m before StartLine 170 m) properly arms DRS for the start of Lap 2!
        /// </summary>
        public static bool DrsEligibleForProgress(float raceProgressM, float lapLengthM, float gapToCarAheadS) =>
            lapLengthM > 0f && raceProgressM >= lapLengthM * 0.75f
            && float.IsFinite(gapToCarAheadS) && gapToCarAheadS >= 0f && gapToCarAheadS < DrsGapS;

        /// <summary>True when the car moved forward over <paramref name="markM"/> between two spline distances on a loop.</summary>
        public static bool Crossed(float prevM, float curM, float markM, float loopM)
        {
            float moved = Mathf.Repeat(curM - prevM, loopM);
            if (moved <= 0f || moved > loopM * 0.25f) return false; // standing still, reversing or a reset jump
            return Mathf.Repeat(markM - prevM, loopM) <= moved;
        }

        /// <summary>Fraction [0, 1] of the step from <paramref name="prevM"/> to <paramref name="curM"/> at which <paramref name="markM"/> was crossed.</summary>
        public static float CrossingFraction(float prevM, float curM, float markM, float loopM)
        {
            float moved = Mathf.Repeat(curM - prevM, loopM);
            if (moved <= 1e-4f) return 1f;
            return Mathf.Clamp01(Mathf.Repeat(markM - prevM, loopM) / moved);
        }

        public static bool InZone(DrsZone z, float splineM, float loopM) =>
            Mathf.Repeat(splineM - z.StartM, loopM) <= Mathf.Repeat(z.EndM - z.StartM, loopM);

        public static int PointsFor(int position) => position >= 1 && position <= PointsTable.Length ? PointsTable[position - 1] : 0;
    }

    /// <summary>Counts each excursion past the track limit once: a new strike only after the car is back inside the line.</summary>
    public struct TrackLimitMonitor
    {
        private bool _off;

        /// <summary>Returns true on the step a new excursion starts.</summary>
        public bool Step(float lateralM, float trackHalfWidthM)
        {
            if (!_off && RaceRules.PastTrackLimit(lateralM, trackHalfWidthM)) return _off = true;
            if (_off && Mathf.Abs(lateralM) <= trackHalfWidthM) _off = false;
            return false;
        }
    }

    /// <summary>
    /// FIA ISC Appendix L Ch. IV §2(b) monitor: "Defending &amp; Weaving on a Straight".
    /// Tracks lateral direction changes relative to the racing line on a straight while a rival is within
    /// <see cref="RaceRules.WeavingThreatGapM"/> behind and the car is not actively attacking a close car ahead.
    /// 1 defensive move off the racing line + 1 legal return to the racing line is permitted; true defensive
    /// weaving (&gt;= 3 direction reversals on the same straight, OR crossing from one side of the racing line
    /// to the opposite side defensively) triggers an infringement (at most once per straight).
    /// </summary>
    public struct StraightWeavingMonitor
    {
        private bool _active;
        private float _anchorLat;
        private int _lastDir;
        private int _moves;
        private int _claimedSide;
        private bool _flaggedThisStraight;

        public int MovesOnCurrentStraight => _active ? _moves : 0;

        /// <summary>
        /// Backward-compatible 4-arg overload (defaults <c>isAttackingAhead = false</c>).
        /// </summary>
        public bool Step(float relLatM, float curvature, float speedMs, bool hasCloseChaser) =>
            Step(relLatM, curvature, speedMs, hasCloseChaser, false);

        /// <summary>
        /// Updates state for one step; returns true on the step an illegal defensive weaving infringement occurs.
        /// <paramref name="relLatM"/> is lateral offset from the racing line (or track centre).
        /// When <paramref name="isAttackingAhead"/> is true, offensive pull-outs and merges are never flagged.
        /// </summary>
        public bool Step(float relLatM, float curvature, float speedMs, bool hasCloseChaser, bool isAttackingAhead)
        {
            bool onStraight = Mathf.Abs(curvature) < RaceRules.WeavingStraightCurv && speedMs >= RaceRules.WeavingMinSpeedMs;
            if (!onStraight || !hasCloseChaser || isAttackingAhead)
            {
                _active = false;
                _lastDir = 0;
                _moves = 0;
                _claimedSide = 0;
                _flaggedThisStraight = false;
                return false;
            }
            if (!_active)
            {
                _active = true;
                _anchorLat = relLatM;
                _lastDir = 0;
                _moves = 0;
                _claimedSide = Mathf.Abs(relLatM) >= RaceRules.WeavingOppositeSideM ? (relLatM > 0f ? 1 : -1) : 0;
                _flaggedThisStraight = false;
                return false;
            }

            // Advance extreme anchor while continuing in the same lateral direction so gradual motion
            // tracks the true turnaround peak rather than stalling at the first threshold crossing.
            if (_lastDir != 0 && (relLatM - _anchorLat) * _lastDir > 0f)
                _anchorLat = relLatM;

            float delta = relLatM - _anchorLat;
            if (Mathf.Abs(delta) >= RaceRules.WeavingMinSwingM)
            {
                int dir = delta > 0f ? 1 : -1;
                if (dir != _lastDir)
                {
                    _moves++;
                    _lastDir = dir;
                    _anchorLat = relLatM;
                }
                else
                {
                    _anchorLat = relLatM;
                }
            }

            bool crossedOppositeSide = false;
            if (Mathf.Abs(relLatM) >= RaceRules.WeavingOppositeSideM)
            {
                int side = relLatM > 0f ? 1 : -1;
                if (_claimedSide == 0)
                    _claimedSide = side;
                else if (side != _claimedSide)
                    crossedOppositeSide = true;
            }

            if (!_flaggedThisStraight && (_moves >= 3 || crossedOppositeSide))
            {
                _flaggedThisStraight = true;
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// FIA ISC Appendix L Ch. IV §2(d)/(e) monitor: "Moving Under Braking".
    /// Flags a car that shifts laterally by at least <see cref="RaceRules.BrakingMoveMinShiftM"/> relative to the
    /// racing line while actively braking with a rival close behind/alongside (once per braking zone).
    /// </summary>
    public struct MovingUnderBrakingMonitor
    {
        private bool _braking;
        private float _startRelLat;
        private bool _flaggedThisZone;

        public bool Step(float relLatM, float brakeInput, float speedMs, bool hasCloseRival)
        {
            bool activeBrake = brakeInput >= RaceRules.BrakingMoveMinBrake && speedMs >= RaceRules.BrakingMoveMinSpeedMs && hasCloseRival;
            if (!activeBrake)
            {
                _braking = false;
                _flaggedThisZone = false;
                return false;
            }
            if (!_braking)
            {
                _braking = true;
                _startRelLat = relLatM;
                _flaggedThisZone = false;
                return false;
            }
            if (!_flaggedThisZone && Mathf.Abs(relLatM - _startRelLat) >= RaceRules.BrakingMoveMinShiftM)
            {
                _flaggedThisZone = true;
                return true;
            }
            return false;
        }
    }
}
