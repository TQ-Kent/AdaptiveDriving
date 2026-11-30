using System.Collections.Generic;
using F1Racing.Vehicle;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>D05: pure-pursuit steering toward a look-ahead point in the car's local frame.</summary>
    public static class PathFollower
    {
        /// <summary>Normalized steer [-1, 1] (positive = right) for a target at <paramref name="localTarget"/>.</summary>
        public static float Steer(Vector3 localTarget, float wheelbase, float maxSteerDeg) =>
            Mathf.Clamp(SteerDemand(localTarget, wheelbase, maxSteerDeg), -1f, 1f);

        /// <summary>Unclamped steer: |value| &gt; 1 means the path needs more lock than the car has at this speed (understeer).</summary>
        public static float SteerDemand(Vector3 localTarget, float wheelbase, float maxSteerDeg)
        {
            float ld = localTarget.magnitude;
            if (ld < 0.1f || maxSteerDeg <= 0f) return 0f;
            float alpha = Mathf.Atan2(localTarget.x, localTarget.z);
            float wheelDeg = Mathf.Atan(2f * wheelbase * Mathf.Sin(alpha) / ld) * Mathf.Rad2Deg;
            return wheelDeg / maxSteerDeg;
        }

        /// <summary>
        /// Damped pure-pursuit steering: combines raw pure-pursuit demand with excess-only yaw-rate damping,
        /// gentle cross-track lateral-velocity damping, C1 micro-jitter attenuation (deadzone-free), and speed-scaled
        /// slew limiting — with no stacked output LPF that would fight <see cref="F1CarController.steerSpeed"/>.
        /// </summary>
        public static float SteerSmoothed(
            Vector3 localTarget,
            float wheelbase,
            float maxSteerDeg,
            float speedMs,
            float lateralVelErrorMs,
            float yawRateRadS,
            float prevSteer,
            float dt,
            out float rawDemand)
        {
            rawDemand = SteerDemand(localTarget, wheelbase, maxSteerDeg);
            if (!float.IsFinite(rawDemand) || maxSteerDeg <= 0f)
            {
                rawDemand = 0f;
                return 0f;
            }

            float clamped = Mathf.Clamp(rawDemand, -1f, 1f);
            float speedFactor = Mathf.InverseLerp(6f, 32f, speedMs);
            if (speedFactor <= 0f || dt <= 0f) return clamped;

            float highSpeed = Mathf.InverseLerp(25f, 85f, speedMs);

            // 1. Excess-only yaw-rate damping: ONLY damps when actual yaw rate exceeds or opposes the requested
            //    kinematic yaw rate — never overdrives steering while the rack is still turning in!
            float desiredSteerRad = clamped * maxSteerDeg * Mathf.Deg2Rad;
            float desiredYawRate = wheelbase > 0.1f ? (speedMs / wheelbase) * Mathf.Tan(desiredSteerRad) : 0f;
            float excessYaw = (yawRateRadS * desiredYawRate >= 0f && Mathf.Abs(yawRateRadS) <= Mathf.Abs(desiredYawRate))
                ? 0f
                : (yawRateRadS - desiredYawRate);
            float exMag = Mathf.Abs(excessYaw);
            float exSoft = exMag / (exMag + 0.06f); // C1 smooth micro-jitter attenuation, deadzone-free
            float yawGain = Mathf.Lerp(0.06f, 0.11f, highSpeed);
            float yawDamp = -Mathf.Clamp(excessYaw * exSoft * yawGain, -0.22f, 0.22f) * speedFactor;

            // 2. Gentle cross-track lateral-velocity damping with C1 micro-jitter attenuation:
            //    arrests real drift/lane overshoot while staying glass-smooth on straights.
            float latHeadingRad = lateralVelErrorMs / Mathf.Max(speedMs, 12f);
            float latMag = Mathf.Abs(latHeadingRad);
            float latSoft = latMag / (latMag + 0.012f);
            float latGain = Mathf.Lerp(0.50f, 0.75f, highSpeed);
            float latDamp = -Mathf.Clamp(latHeadingRad * latSoft * latGain, -0.15f, 0.15f) * speedFactor;

            float targetSteer = Mathf.Clamp(clamped + yawDamp + latDamp, -1f, 1f);

            // 3. Speed-scaled slew-rate guard only (F1CarController.steerSpeed already provides the rack filter,
            //    so avoiding a second LPF eliminates double-lag phase loss and high-speed shaking).
            float maxRate = Mathf.Lerp(10.5f, 4.5f, Mathf.InverseLerp(30f, 90f, speedMs));
            return Mathf.Clamp(Mathf.MoveTowards(prevSteer, targetSteer, maxRate * dt), -1f, 1f);
        }

        /// <summary>
        /// Critically-damped smooth S-curve lateral offset slewing with bounded speed and acceleration so cars glide
        /// cleanly across lanes without snapping or overshooting.
        /// </summary>
        public static float SlewLateralOffset(
            float current,
            float target,
            ref float velocity,
            float smoothTime,
            float maxSpeed,
            float maxAccel,
            float dt,
            float minOffset,
            float maxOffset)
        {
            if (dt <= 0f) return Mathf.Clamp(current, minOffset, maxOffset);
            float desiredVel = velocity;
            float nextPos = Mathf.SmoothDamp(current, target, ref desiredVel, Mathf.Max(0.05f, smoothTime), maxSpeed, dt);
            float maxDv = maxAccel * dt;
            float dv = desiredVel - velocity;
            if (Mathf.Abs(dv) > maxDv)
            {
                velocity = Mathf.Clamp(velocity + Mathf.Sign(dv) * maxDv, -maxSpeed, maxSpeed);
                nextPos = current + velocity * dt;
                if ((target - current) * (target - nextPos) < 0f && Mathf.Abs(velocity) < maxAccel * 0.25f)
                {
                    nextPos = target;
                    velocity = 0f;
                }
            }
            else
            {
                velocity = desiredVel;
            }
            float clamped = Mathf.Clamp(nextPos, minOffset, maxOffset);
            if (!Mathf.Approximately(clamped, nextPos)) velocity = 0f;
            return clamped;
        }
    }

    /// <summary>
    /// D06 helper: per racing-line point, the share of this car's own corner limit it plans to drive (1 = the physics plan).
    /// Lowered where it understeered, crashed or ran wide, so the braking pass moves braking earlier; raised back toward 1
    /// every lap, so a corner is tried faster again. Saved per track (TrackLearning). A share, not m/s: a slower driver keeps
    /// its slower plan. Race 23: absolute m/s caps made all 22 drivers equally fast in 158 of 497 points and never rose.
    /// Driver skill only; not difficulty, not physics.
    /// </summary>
    public sealed class CornerMemory
    {
        public const float MinScale = 0.45f; // lowered so high-speed S-bends (Ascari) can trim cleanly even with stronger DRS vMax
        private const int ApproachBins = 8, PastBins = 2; // with 5 m bins: 40 m before to 10 m after the trouble spot
        private readonly float[] _scale;
        private readonly float _length;

        public IReadOnlyList<float> Scale => _scale;

        public CornerMemory(int bins, float loopLength)
        {
            _scale = new float[bins];
            for (int i = 0; i < bins; i++) _scale[i] = 1f;
            _length = loopLength;
        }

        /// <summary>Raise every point by <paramref name="amount"/> toward 1 (once a lap). True if anything changed.</summary>
        public bool Recover(float amount)
        {
            bool changed = false;
            for (int i = 0; i < _scale.Length; i++)
                if (_scale[i] < 1f) { _scale[i] = Mathf.Min(1f, _scale[i] + amount); changed = true; }
            return changed;
        }

        /// <summary>Plan at most <paramref name="share"/> of the corner limit from 40 m before to 10 m after <paramref name="distance"/>. True if anything changed.</summary>
        public bool CapAt(float distance, float share)
        {
            if (!float.IsFinite(share)) return false;
            share = Mathf.Max(MinScale, share);
            int n = _scale.Length, b = (int)(Mathf.Repeat(distance, _length) / _length * n) % n;
            bool changed = false;
            for (int j = b - ApproachBins; j <= b + PastBins; j++)
            {
                int k = ((j % n) + n) % n;
                if (share < _scale[k]) { _scale[k] = share; changed = true; }
            }
            return changed;
        }

        /// <summary>Lower the plan around <paramref name="distance"/> by <paramref name="amount"/> (floored at MinScale). True if anything changed.</summary>
        public bool Learn(float distance, float amount)
        {
            if (!float.IsFinite(amount) || amount <= 0f) return false;
            int n = _scale.Length, b = (int)(Mathf.Repeat(distance, _length) / _length * n) % n;
            bool changed = false;
            for (int j = b - ApproachBins; j <= b + PastBins; j++)
            {
                int k = ((j % n) + n) % n;
                float s = Mathf.Max(MinScale, _scale[k] - amount);
                if (s < _scale[k]) { _scale[k] = s; changed = true; }
            }
            return changed;
        }

        /// <summary>Start from shares learned in earlier races (TrackLearning). Ignored when the bin count differs.</summary>
        public void Preload(IReadOnlyList<float> saved)
        {
            if (saved == null || saved.Count != _scale.Length) return;
            for (int i = 0; i < _scale.Length; i++)
                if (saved[i] > 0f && saved[i] < _scale[i]) _scale[i] = Mathf.Max(MinScale, saved[i]);
        }
    }

    /// <summary>D06: throttle/brake toward the target speed.</summary>
    public static class PaceController
    {
        /// <summary>Backward-compatible 5-arg pace command (zero steering/slip trim).</summary>
        public static void Command(float speed, float targetSpeed, PaceSettings pace, out float throttle, out float brake) =>
            Command(speed, targetSpeed, pace, 0f, 0f, out throttle, out brake);

        /// <summary>
        /// Smooth throttle/brake controller with continuous coast-to-trail-brake blending and progressive corner-exit
        /// throttle modulation based on steering demand and sideslip angle.
        /// </summary>
        public static void Command(
            float speed,
            float targetSpeed,
            PaceSettings pace,
            float absSteerDemand,
            float absSlipDeg,
            out float throttle,
            out float brake)
        {
            float err = targetSpeed - speed;
            if (err >= 0f)
            {
                float baseThrottle = pace.throttleDemand * Mathf.Clamp01(0.30f + 0.35f * err);
                // Progressive corner-exit throttle: crisp full power below 72% lock, smoothly modulating past peak lock/slip.
                float steerMod = 1f - 0.24f * Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.72f, 1.05f, absSteerDemand));
                float slipMod = 1f - 0.30f * Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(6.5f, 14.5f, absSlipDeg));
                throttle = baseThrottle * Mathf.Min(steerMod, slipMod);
                brake = 0f;
            }
            else if (err > -1.0f)
            {
                // Continuous coast ramp from cruise throttle (0.30) down to 0 without a step jump.
                throttle = pace.throttleDemand * 0.30f * (1f + err);
                brake = 0f;
            }
            else
            {
                // Smooth trail-brake engagement from 0 at err = -1.0 up to full braking by err = -3.4,
                // bleeding light/moderate brake pressure on hard turn-in (friction-circle trail-braking).
                throttle = 0f;
                float over = -err - 1.0f;
                float rawBrake = Mathf.Clamp01(over * 0.42f);
                brake = Mathf.Pow(rawBrake, 1.15f);
                if (absSteerDemand > 0.75f && brake < 0.85f)
                {
                    float trailBleed = 1f - 0.18f * Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.75f, 1.05f, absSteerDemand));
                    brake *= trailBleed;
                }
            }
            if (speed < 3f) brake = 0f; // brake held at low speed means reverse in the shared car
        }
    }

    /// <summary>Rich observable duel context for the upgraded rule-based <see cref="ScriptedTacticalDriver"/>.</summary>
    public struct ScriptedTacticalContext
    {
        public float Now;
        public float SelfSpeedMs;
        public float CurrentSide;           // -1 left, 0 line, +1 right
        public float GapAheadM;
        public float AheadSpeedMs;
        public float AheadSide;             // -1 left, 0 line, +1 right
        public float PreferredSide;
        public float GapBehindM;
        public float BehindSpeedMs;
        public float CornerSide;            // -1 left, +1 right, 0 straight
        public float BrakeInM;
        public bool InBrakingZone;
        public bool InSBend;
        public bool LeftFree, RightFree;
        public bool LeftClear, RightClear;
        public bool LineMergeFree;
        public int DefensiveMovesOnStraight;
        public float Aggression;
        public float Defending;
        public float Patience;
    }

    /// <summary>
    /// D04 interface (architecture v1.2 §2). The tactical layer only picks a lane (-1 left, 0 line, +1 right); D05/D06 drive
    /// it and D08 can override it. Later variants (lookahead, world-model planner) plug in here beside the scripted baseline.
    /// </summary>
    public interface ITacticalDriver
    {
        /// <summary>At the start: stay in the grid lane until <paramref name="until"/>, even with a car ahead in it.</summary>
        void HoldLane(float side, float until);
        /// <summary>Corner attack: take <paramref name="side"/> until <paramref name="until"/> while that lane stays free.</summary>
        void Commit(float side, float until);
        /// <summary>Drop any held or committed lane (a dive backed out or ended).</summary>
        void Release();
        float Decide(float now, float gapAheadM, bool leftFree, bool rightFree, float preferredSide, float currentSide, float aggression);
    }

    /// <summary>
    /// D04 rule-based tactical driver: closing-speed-aware overtake initiation, corner-inside preferred-side selection,
    /// anti-weaving hysteresis, braking-zone lane lock, FIA one-move defensive discipline, and clean merge-back.
    /// </summary>
    public sealed class ScriptedTacticalDriver : ITacticalDriver
    {
        private const float HoldSeconds = 2.0f;
        private const float DefendHoldSeconds = 2.2f;
        private const float ReengageCooldownS = 0.75f;
        private bool _overtaking, _defending, _startHold;
        private float _side, _holdUntil, _cooldownUntil;

        public bool IsOvertaking => _overtaking && !_startHold;
        public bool IsDefending => _defending && !_startHold;

        public void Commit(float side, float until)
        {
            _overtaking = true;
            _defending = false;
            _startHold = false;
            _side = side;
            _holdUntil = until;
        }

        public void Release()
        {
            _overtaking = false;
            _defending = false;
            _startHold = false;
        }

        public void HoldLane(float side, float until)
        {
            _overtaking = _startHold = true;
            _defending = false;
            _side = side;
            _holdUntil = until;
        }

        /// <summary>
        /// Backward-compatible ITacticalDriver entry point: returns -1 left, 0 centre, +1 right.
        /// With a car close ahead it moves to a free lane (preferred first), or stays in <paramref name="currentSide"/>
        /// when both are blocked.
        /// </summary>
        public float Decide(float now, float gapAheadM, bool leftFree, bool rightFree, float preferredSide, float currentSide, float aggression)
        {
            float engage = Mathf.Lerp(15f, 30f, aggression);
            if (_overtaking || _defending)
            {
                bool sideFree = _side < 0f ? leftFree : _side > 0f ? rightFree : true;
                bool holding = now < _holdUntil;
                if ((holding && (_startHold || sideFree)) || (!_defending && sideFree && gapAheadM < engage + 10f)) return _side;
                _overtaking = _defending = _startHold = false; // pass done, or the lane closed
            }
            if (gapAheadM >= engage) return 0f;

            float side = preferredSide < 0f && leftFree ? -1f
                       : preferredSide > 0f && rightFree ? 1f
                       : rightFree ? 1f
                       : leftFree ? -1f
                       : 0f;
            if (side == 0f) return currentSide; // both lanes blocked: follow where we are
            _overtaking = true;
            _defending = false;
            _side = side;
            _holdUntil = now + HoldSeconds;
            return side;
        }

        /// <summary>
        /// Full context-aware rule-based racecraft decision: enforces braking-zone lane lock, early closing-speed
        /// overtake setup, anti-weaving hysteresis, FIA one-move defensive discipline, and safe merge-back.
        /// </summary>
        public float Decide(in ScriptedTacticalContext ctx)
        {
            // 1. Standing-start grid lane hold.
            if (_startHold)
            {
                if (ctx.Now < _holdUntil) return _side;
                _startHold = _overtaking = _defending = false;
            }

            // 2. Fast S-bends: never initiate or hold an off-line move; merge back only when clear.
            if (ctx.InSBend)
            {
                _overtaking = _defending = false;
                return ctx.LineMergeFree ? 0f : ctx.CurrentSide;
            }

            // 3. FIA Moving Under Braking: lock lateral lane once inside the braking zone with a rival close.
            bool rivalNearUnderBraking = ctx.InBrakingZone && (ctx.GapAheadM < 25f || ctx.GapBehindM < 25f);
            if (rivalNearUnderBraking)
            {
                if ((_overtaking || _defending) && Mathf.Approximately(_side, ctx.CurrentSide)) return _side;
                return ctx.CurrentSide;
            }

            // Closing-speed-aware overtake engagement distance (pulls out early with DRS/tow before D08 lifts throttle).
            float closingMs = ctx.SelfSpeedMs - ctx.AheadSpeedMs;
            float baseEngage = Mathf.Lerp(15f, 29f, ctx.Aggression) * Mathf.Lerp(1.12f, 0.88f, ctx.Patience);
            float closingBonus = closingMs > 0.5f ? Mathf.Clamp(closingMs * 1.45f, 0f, 18f) : 0f;
            float engage = Mathf.Clamp(baseEngage + closingBonus, 15f, 44f);

            // 4. Maintain or cleanly finish an already active overtake or defense (anti-weaving hysteresis).
            if (_overtaking || _defending)
            {
                bool sideClear = _side < 0f ? ctx.LeftClear : _side > 0f ? ctx.RightClear : true;
                bool holding = ctx.Now < _holdUntil;
                if (_defending)
                {
                    if (sideClear && (holding || (ctx.CornerSide != 0f && ctx.GapBehindM < 18f))) return _side;
                    _defending = false;
                    _cooldownUntil = ctx.Now + ReengageCooldownS;
                    return ctx.LineMergeFree ? 0f : ctx.CurrentSide;
                }
                else
                {
                    if (sideClear && (holding || ctx.GapAheadM < engage + 10f)) return _side;
                    _overtaking = false;
                    _cooldownUntil = ctx.Now + ReengageCooldownS;
                    if (!sideClear) return ctx.LineMergeFree ? 0f : ctx.CurrentSide;
                }
            }

            // 5. Overtake initiation when closing on a rival ahead.
            if (ctx.GapAheadM < engage)
            {
                // Already in a different, clear lane beside/ahead of the rival: hold our clean lane instead of weaving.
                bool currentLaneClear = ctx.CurrentSide < 0f ? ctx.LeftClear : ctx.CurrentSide > 0f ? ctx.RightClear : true;
                if (!Mathf.Approximately(ctx.AheadSide, ctx.CurrentSide) && currentLaneClear)
                    return ctx.CurrentSide;

                if (ctx.Now < _cooldownUntil) return ctx.CurrentSide;

                bool closingOrStuck = closingMs > -0.5f || ctx.GapAheadM < 14f;
                if (closingOrStuck)
                {
                    float wantSide = ctx.PreferredSide;
                    // Approaching a corner: prefer the inside line if open and not occupied by the rival.
                    bool approachingCorner = ctx.CornerSide != 0f
                        && ctx.BrakeInM > Mathf.Max(35f, ctx.SelfSpeedMs * 0.55f)
                        && ctx.BrakeInM < Mathf.Max(150f, ctx.SelfSpeedMs * 1.9f);
                    if (approachingCorner && !Mathf.Approximately(ctx.AheadSide, ctx.CornerSide))
                        wantSide = ctx.CornerSide;

                    float chosen = ChooseSafeSide(wantSide, ctx.CurrentSide, ctx.LeftFree, ctx.RightFree);
                    if (chosen != 0f)
                    {
                        _overtaking = true;
                        _defending = false;
                        _side = chosen;
                        _holdUntil = ctx.Now + HoldSeconds;
                        return chosen;
                    }
                }
                return ctx.CurrentSide;
            }

            // 6. FIA One-Move Defensive Discipline: cover the inside once before the braking zone when a faster car closes behind.
            bool inDefendWindow = ctx.CornerSide != 0f
                && ctx.BrakeInM > Mathf.Max(35f, ctx.SelfSpeedMs * 0.60f)
                && ctx.BrakeInM <= Mathf.Max(165f, ctx.SelfSpeedMs * 2.15f);
            if (inDefendWindow && ctx.Now >= _cooldownUntil && ctx.DefensiveMovesOnStraight == 0)
            {
                float defendRange = Mathf.Lerp(12f, 26f, ctx.Defending);
                bool chaserThreat = ctx.GapBehindM <= defendRange
                    && (ctx.BehindSpeedMs > ctx.SelfSpeedMs + 0.4f || ctx.GapBehindM < 10f);
                bool notOnInside = !Mathf.Approximately(ctx.CurrentSide, ctx.CornerSide);
                bool noCross = ctx.CurrentSide * ctx.CornerSide >= 0f;
                bool insideFree = ctx.CornerSide < 0f ? ctx.LeftFree : ctx.RightFree;
                if (chaserThreat && notOnInside && noCross && insideFree)
                {
                    _defending = true;
                    _overtaking = false;
                    _side = ctx.CornerSide;
                    _holdUntil = ctx.Now + DefendHoldSeconds;
                    return _side;
                }
            }

            // 7. Clear road: merge smoothly back to the racing line ONLY when safe.
            return ctx.LineMergeFree ? 0f : ctx.CurrentSide;
        }

        private static float ChooseSafeSide(float preferredSide, float currentSide, bool leftFree, bool rightFree)
        {
            // Never snap straight across from -1 to +1 in one move (avoids crossing the pack on straights/entries).
            bool allowLeft = leftFree && currentSide <= 0f;
            bool allowRight = rightFree && currentSide >= 0f;
            if (preferredSide < 0f && allowLeft) return -1f;
            if (preferredSide > 0f && allowRight) return 1f;
            if (allowRight) return 1f;
            if (allowLeft) return -1f;
            return 0f;
        }
    }

    /// <summary>
    /// D07: resets the car through the same <see cref="F1CarController.ResetToTrack"/> the player uses.
    /// shortcut: resets to the nearest centreline point even if another car is there; add a clear-spot search if it happens in play.
    /// </summary>
    public sealed class RecoveryController
    {
        private const float ProgressStepM = 3f, StuckS = 3f, BlockedStuckS = 10f;
        private float _stuck, _wrongWay, _offTrack, _flipped, _bestProgress = float.NegativeInfinity;

        /// <summary>
        /// True when the car must be reset; <paramref name="reason"/> says why. Stuck means no race progress
        /// (<paramref name="raceProgressM"/>) for 3 s, so a car circling or pinned at speed counts too. A car waiting
        /// behind traffic (<paramref name="blocked"/>) gets 10 s, so it is reset only when the car ahead is itself stuck.
        /// </summary>
        public bool Tick(float dt, float raceProgressM, float headingDot, float lateralAbsM, float halfWidthM, float upY, bool blocked, out string reason)
        {
            if (raceProgressM > _bestProgress + ProgressStepM) { _bestProgress = raceProgressM; _stuck = 0f; }
            else _stuck += dt;
            _wrongWay = headingDot < -0.17f ? _wrongWay + dt : 0f; // more than ~100 degrees off the track direction
            _offTrack = lateralAbsM > halfWidthM + 1.5f ? _offTrack + dt : 0f;
            _flipped = upY < 0.3f ? _flipped + dt : 0f;
            reason = _stuck >= (blocked ? BlockedStuckS : StuckS) ? "stuck" : _wrongWay >= 1.5f ? "wrong_way" : _offTrack >= 2f ? "off_track" : _flipped >= 1.5f ? "flipped" : null;
            if (reason == null) return false;
            _stuck = _wrongWay = _offTrack = _flipped = 0f;
            _bestProgress = float.NegativeInfinity; // the reset moves the car; measure progress from where it lands
            return true;
        }
    }

    /// <summary>D08: final command restriction for a car directly ahead. Reduces risk; does not guarantee no contact.</summary>
    public static class DrivingSafetyFilter
    {
        /// <summary>Time gap (s) and closing speed (m/s) to the nearest car ahead; gap is +inf when the way is clear.</summary>
        public static void Sense(Rigidbody self, RaycastHit[] buffer, float speed, out float timeGapS, out float closingMs)
        {
            timeGapS = float.PositiveInfinity;
            closingMs = 0f;
            Vector3 fwd = self.rotation * Vector3.forward;
            float range = Mathf.Max(10f, speed * 1.5f);
            int hits = Physics.SphereCastNonAlloc(self.position + Vector3.up * 0.5f + fwd * 2.8f, 0.9f, fwd,
                                                  buffer, range, ~0, QueryTriggerInteraction.Ignore);
            float best = float.MaxValue;
            for (int i = 0; i < hits; i++)
            {
                Rigidbody other = buffer[i].rigidbody;
                if (other == null || other == self || buffer[i].distance >= best || !other.TryGetComponent<F1CarController>(out _)) continue;
                best = buffer[i].distance;
                closingMs = speed - Vector3.Dot(other.linearVelocity, fwd);
            }
            if (best < float.MaxValue) timeGapS = best / Mathf.Max(speed, 1f);
        }

        /// <summary>Race 17: 21 cars reached the first chicane 0.06-0.15 s apart and piled up when the leaders braked. Keep a
        /// minimum gap even when not closing: lift below it, brake up to half below half of it. Provisional value.</summary>
        public const float MinHeadwayS = 0.3f;
        /// <summary>Race 29: with closing handled by time to contact, the 0.3 s floor held followers at exactly 0.30-0.33 s, short of
        /// the tow that brings a car alongside. After the start the floor is this. Provisional.</summary>
        public const float RacingHeadwayS = 0.15f;
        /// <summary>Time to contact (s) at the current closing speed: lift below the first, brake below the second. Provisional.</summary>
        public const float LiftContactS = 1.5f, BrakeContactS = 0.75f;

        public static VehicleCommand Apply(VehicleCommand cmd, float speed, float timeGapS, float closingMs, float minHeadwayS = MinHeadwayS)
        {
            if (timeGapS < minHeadwayS && speed > 3f)
            {
                cmd.Drs = false;
                cmd.Throttle = 0f;
                cmd.Brake = Mathf.Max(cmd.Brake, Mathf.Clamp01(1f - 2f * timeGapS / minHeadwayS) * 0.5f);
            }
            // Race 28: lifting and shutting DRS on any closing within 0.8 s held followers 0.4-0.9 s back, out of the tow and
            // DRS they had earned (Max behind Kimi all race). Act on time to contact with smooth progressive lift & trail-brake.
            if (closingMs <= 0f) return cmd;
            float contactS = timeGapS * Mathf.Max(speed, 1f) / closingMs;
            if (contactS > LiftContactS + 0.30f) return cmd;
            if (contactS > LiftContactS)
            {
                // Gentle early slipstream throttle ease (1.80 -> 1.50 s) while keeping DRS open until LiftContactS.
                float easeCap = Mathf.Lerp(0.35f, 1f, (contactS - LiftContactS) / 0.30f);
                cmd.Throttle = Mathf.Min(cmd.Throttle, easeCap);
                return cmd;
            }
            cmd.Drs = false;
            float liftCap = Mathf.Lerp(0f, 0.2f, Mathf.Clamp01((contactS - BrakeContactS) / Mathf.Max(0.1f, LiftContactS - BrakeContactS)));
            cmd.Throttle = Mathf.Min(cmd.Throttle, liftCap);
            if (contactS < BrakeContactS && speed > 3f)
            {
                cmd.Throttle = 0f;
                float urgency = Mathf.Clamp01((BrakeContactS - contactS) / (BrakeContactS * 0.5f));
                float brakeScale = Mathf.Lerp(0.30f, 1f, urgency);
                cmd.Brake = Mathf.Max(cmd.Brake, Mathf.Clamp01(closingMs * 0.25f) * brakeScale);
            }
            return cmd;
        }
    }
}
