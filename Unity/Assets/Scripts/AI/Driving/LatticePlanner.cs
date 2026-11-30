using System;
using System.Text;
using F1Racing.Race;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>A car near us as the lattice planner sees it: where it is relative to us and the plan it is expected to follow.</summary>
    public struct LatticeCar
    {
        public float GapM;              // spline metres ahead of us (negative = behind)
        public float LateralM;          // metres from the racing line (+ = right)
        public float SpeedMs;
        public Func<float, float> Plan; // its planned speed (m/s) at a spline distance; null = keeps its speed
    }

    /// <summary>One tactical tick for the lattice planner. Lateral positions are metres from the racing line.</summary>
    public struct LatticeContext
    {
        public float Now, SpeedMs, SplineM, LoopM, OffsetM, BrakeDecelMs2;
        public bool Calm, InCorner, SBend; // InCorner: the track curves within the next 20 m (at most one lane step)
        public float CornerSide, BrakeInM, CornerExitM;   // next braking zone: inside (-1/+1, 0 none), metres to it, spline m of its exit
        public float[] LaneOffsetsM;                      // lane j's offset from the line here (clamped to the track)
        public Func<float, float>[] LanePlans;            // lane j's speed plan (m/s) by spline distance
        public Func<float, float>[] LaneStretch;          // lane metres per spline metre in lane j
        public Func<float, float, float> AccelAt;         // the shared car's acceleration (m/s^2) at (speed, drag share), times this car's throttle cap
        public Func<float, float> Accel;                  // the shared car's acceleration without tow (the other cars)
        public float DrsScale;                            // this car's drag share from DRS now (1 = closed)
        public float SlipstreamCut;                       // drag cut at a full tow (F1CarController.slipstreamDragCut)
        public float HeadwayS;                            // time gap the safety filter keeps to a car ahead (DrivingSafetyFilter)
        public LatticeCar[] Cars;
        public int CarCount;
    }

    public struct LatticeDecision
    {
        public float OffsetM;      // target offset from the racing line
        public int Lane, Car;      // chosen lane; the car raced (ahead within engage range, or the attacker defended against), -1 none
        public bool Late, Started, Defending;
        public string Reason;
    }

    /// <summary>
    /// v1.2 D04 lattice variant, after the TUM multilayer graph planner and Frenet sampling planners: each tick, for each of a set
    /// of lateral offsets across the track, roll this car out HorizonS on that lane's speed plan while the cars around follow
    /// their own plans at a constant lateral position. A car ahead in the way caps our speed (being stuck behind costs progress);
    /// moving into a car alongside, or cutting in close in front of a faster one, rejects the lane. The best lane wins
    /// (progress minus distance from the line and switching), with a margin and dwell. Defence (one best-response step): against
    /// a faster car close behind before a braking zone, each lane is also scored by how close that car gets on its best reply,
    /// one move per corner, held to the exit. It only picks an offset and late braking; D05/D06 drive it, D08 overrides it.
    /// Provisional constants, to be tuned from the encounter log.
    /// </summary>
    public sealed class LatticeTacticalDriver
    {
        public const float StepS = 0.1f, HorizonS = 3f, CarLengthM = 5f, CarWidthM = 2.2f, FollowGapM = 2f, CutInS = 1f;
        public const float SwitchCostPerM = 0.3f, LineCostPerM = 0.4f, RiskM = 2f, MarginMinM = 0.5f, MarginMaxM = 2f, MinDwellS = 1f;
        public const float EngageS = 1.2f, MinEngageM = 15f, DefendRangeS = 1f, AbortGapM = 5f, AbortDecelShare = 0.8f;
        // Lattice races 2-3: cars swapped sides on the same car every second through the first chicane (7-10 resets after lap 1).
        public const float ReverseHoldS = 3f; // no move back the other way this soon after a move, unless the lane closes
        private const int Steps = 30, N = Steps + 1; // HorizonS / StepS, plus the start

        private readonly float _aggression, _defending, _patience, _slewMs;
        private int _lane = -1;
        private float _dwellUntil, _holdToM = float.NaN, _defendedExitM = float.NaN, _lastMoveDir, _lastMoveAt = float.NegativeInfinity;
        // Trajectories, [k * N + step]: the other cars; this car per lane j.
        private float[] _os = new float[0], _od = new float[0], _ov = new float[0], _ss = new float[0], _sd = new float[0], _sv = new float[0];
        private float[] _score = new float[0];
        private bool[] _inBand = new bool[0];
        private readonly StringBuilder _why = new StringBuilder();

        /// <param name="slewMs">how fast the car moves sideways (m/s), as AIDriver drives it</param>
        public LatticeTacticalDriver(OpponentIdentity id, float slewMs)
        {
            _aggression = id.aggression;
            _defending = id.defending;
            _patience = id.patience;
            _slewMs = slewMs;
        }

        /// <summary>Forget the chosen lane and any held defence (after a reset or a back-out).</summary>
        public void Release()
        {
            _lane = -1;
            _holdToM = float.NaN;
        }

        public LatticeDecision Decide(in LatticeContext c)
        {
            int n = c.LaneOffsetsM.Length, line = n / 2;
            if (_lane < 0 || _lane >= n) _lane = Nearest(c, c.OffsetM);
            if (c.SBend) { _lane = line; _holdToM = float.NaN; return Out(c, line, -1, false, false, false, "fast S-bend"); }
            Grow(n, Mathf.Max(1, c.CarCount));
            PredictOthers(c);

            bool limited = c.Calm || c.InCorner; // single file / mid-corner: at most one lane step
            int rawBest = -1;
            for (int j = 0; j < n; j++)
            {
                _score[j] = float.NaN;
                if (limited && Mathf.Abs(j - _lane) > 1) continue;
                float s = Rollout(c, 0f, c.OffsetM, c.SpeedMs, j, true, _os, _od, _ov, 0, c.CarCount, _ss, _sd, _sv, j * N, out float clear);
                if (float.IsNaN(s)) continue;
                _score[j] = s - SwitchCostPerM * (1f - 0.5f * _aggression) * Mathf.Abs(c.LaneOffsetsM[j] - c.LaneOffsetsM[_lane])
                              - LineCostPerM * Mathf.Abs(c.LaneOffsetsM[j]) - (clear < 1f ? RiskM * (1f - Mathf.Max(0f, clear)) : 0f);
                if (rawBest < 0 || _score[j] > _score[rawBest]) rawBest = j;
            }

            int attacker = Attacker(c);
            bool defend = attacker >= 0 && !limited && c.CornerSide != 0f && c.BrakeInM > c.SpeedMs * 0.5f
                          && (float.IsNaN(_defendedExitM) || Gap(c, _defendedExitM, c.CornerExitM) >= 30f);
            if (defend)
            {
                float w = Mathf.Lerp(0.5f, 2f, _defending);
                for (int j = 0; j < n; j++)
                    if (!float.IsNaN(_score[j])) _score[j] -= w * Mathf.Max(0f, AttackerBest(c, attacker, j) - _ss[j * N + Steps] + CarLengthM);
            }
            int best = -1;
            for (int j = 0; j < n; j++) if (!float.IsNaN(_score[j]) && (best < 0 || _score[j] > _score[best])) best = j;

            // A committed defence holds its lane to the corner exit, unless that lane is no longer safe.
            if (!float.IsNaN(_holdToM))
            {
                if (Passed(c, _holdToM) || float.IsNaN(_score[_lane])) _holdToM = float.NaN;
                else return Out(c, _lane, attacker, false, false, true, null);
            }
            int target = Target(c);
            if (best < 0) return Out(c, _lane, target, false, false, false, "every lane blocked");
            bool currentOk = !float.IsNaN(_score[_lane]);
            float margin = Mathf.Lerp(MarginMinM, MarginMaxM, _patience);
            float dir = Mathf.Sign(c.LaneOffsetsM[best] - c.LaneOffsetsM[_lane]);
            bool reversing = dir == -_lastMoveDir && c.Now < _lastMoveAt + ReverseHoldS;
            bool change = best != _lane && (!currentOk || (c.Now >= _dwellUntil && !reversing && _score[best] - _score[_lane] > margin));
            bool defence = false;
            if (change)
            {
                _lastMoveDir = dir;
                _lastMoveAt = c.Now;
                defence = defend && best != rawBest;
                _lane = best;
                _dwellUntil = c.Now + MinDwellS;
                if (defence) _defendedExitM = _holdToM = c.CornerExitM;
            }
            _why.Clear();
            for (int j = 0; j < n; j++)
            {
                _why.Append(c.LaneOffsetsM[j].ToString("+0;-0;0")).Append(':');
                _why.Append(float.IsNaN(_score[j]) ? "x" : (_score[j] - _score[best]).ToString("0.0")).Append(' ');
            }
            _why.Append(currentOk ? "" : "lane closed, ").Append("margin ").Append(margin.ToString("0.0")).Append(" m");
            return Out(c, _lane, defence ? attacker : target, Late(c, target), change, defence, _why.ToString());
        }

        private LatticeDecision Out(in LatticeContext c, int lane, int car, bool late, bool started, bool defending, string why) =>
            new LatticeDecision { OffsetM = c.LaneOffsetsM[lane], Lane = lane, Car = car, Late = late, Started = started, Defending = defending, Reason = why };

        /// <summary>
        /// Spline metres this car (or the attacker, for the defence) gets in HorizonS on lane <paramref name="lane"/>, or NaN if
        /// the lane runs into a car alongside or cuts in close in front of a faster one. Obstacles are trajectories [base + k*N + step].
        /// <paramref name="self"/>: this car, which gets the tow only while a car is 0-1 s ahead within 2 m sideways (the physics'
        /// rule, RaceRules.SlipstreamFactor) and its DRS; otherwise (the attacker in the defence) the shared car without tow.
        /// Tow races: giving every lane the tow made pulling out look free, so cars left the tow 12-19 m back and lost ground.
        /// </summary>
        private float Rollout(in LatticeContext c, float s0, float d0, float v0, int lane, bool self,
                              float[] obsS, float[] obsD, float[] obsV, int obsBase, int obsCount,
                              float[] recS, float[] recD, float[] recV, int recBase, out float minClear)
        {
            float s = s0, d = d0, v = Mathf.Max(1f, v0);
            minClear = float.PositiveInfinity;
            for (int k = 0; k < obsCount; k++) _inBand[k] = Mathf.Abs(d - obsD[obsBase + k * N]) < CarWidthM;
            if (recS != null) { recS[recBase] = s; recD[recBase] = d; recV[recBase] = v; }
            for (int step = 1; step <= Steps; step++)
            {
                int cur = Nearest(c, d);
                float at = c.SplineM + s;
                float target = Mathf.Min(c.LanePlans[cur](at), c.LanePlans[lane](at)); // the lane we are in and the one we move to both bind
                float accel;
                if (self)
                {
                    float tow = 0f;
                    for (int k = 0; k < obsCount; k++)
                    {
                        int i = obsBase + k * N + step - 1;
                        if (obsS[i] > s) tow = Mathf.Max(tow, RaceRules.SlipstreamFactor((obsS[i] - s) / Mathf.Max(v, 10f), d - obsD[i]));
                    }
                    accel = c.AccelAt(v, c.DrsScale * (1f - c.SlipstreamCut * tow));
                }
                else accel = c.Accel(v);
                v = Mathf.Max(1f, v < target ? Mathf.Min(target, v + Mathf.Max(0f, accel) * StepS) : target);
                float follow = CarLengthM + Mathf.Max(FollowGapM, c.HeadwayS * v); // where the safety filter really holds a follower
                float sPrev = s;
                s += v * StepS / Mathf.Max(0.5f, c.LaneStretch[cur](at));
                d = Mathf.MoveTowards(d, c.LaneOffsetsM[lane], _slewMs * StepS);
                for (int k = 0; k < obsCount; k++)
                {
                    int i = obsBase + k * N + step;
                    float rel = obsS[i] - s, lat = Mathf.Abs(d - obsD[i]);
                    if (Mathf.Abs(rel) < CarLengthM + FollowGapM) minClear = Mathf.Min(minClear, lat - CarWidthM); // cars about alongside
                    if (lat >= CarWidthM) { _inBand[k] = false; continue; }
                    if (!_inBand[k])
                    {
                        _inBand[k] = true;
                        if (Mathf.Abs(rel) < CarLengthM) return float.NaN;                             // moved into a car alongside
                        if (rel < 0f && (obsV[i] - v) * CutInS > -rel - CarLengthM) return float.NaN; // cut in front of a faster car
                    }
                    if (rel > 0f && s > obsS[i] - follow)
                    {
                        s = Mathf.Max(sPrev, obsS[i] - follow); // stuck behind it
                        v = Mathf.Min(v, obsV[i]);
                    }
                }
                if (recS != null) { int r = recBase + step; recS[r] = s; recD[r] = d; recV[r] = v; }
            }
            return s;
        }

        /// <summary>The other cars on their own plans at a constant lateral position (non-interactive prediction).</summary>
        private void PredictOthers(in LatticeContext c)
        {
            for (int k = 0; k < c.CarCount; k++)
            {
                LatticeCar car = c.Cars[k];
                float s = car.GapM, v = Mathf.Max(1f, car.SpeedMs);
                Func<float, float> stretch = c.LaneStretch[Nearest(c, car.LateralM)];
                for (int step = 0; step <= Steps; step++)
                {
                    if (step > 0)
                    {
                        float at = c.SplineM + s, target = car.Plan != null ? car.Plan(at) : v;
                        v = Mathf.Max(1f, v < target ? Mathf.Min(target, v + Mathf.Max(0f, c.Accel(v)) * StepS) : target);
                        s += v * StepS / Mathf.Max(0.5f, stretch(at));
                    }
                    int i = k * N + step;
                    _os[i] = s; _od[i] = car.LateralM; _ov[i] = v;
                }
            }
        }

        /// <summary>Best progress the attacker gets against this car driving lane <paramref name="ourLane"/> (same car spec, our lane plans).</summary>
        private float AttackerBest(in LatticeContext c, int k, int ourLane)
        {
            LatticeCar a = c.Cars[k];
            float best = float.NegativeInfinity;
            for (int j = 0; j < c.LaneOffsetsM.Length; j++)
            {
                float s = Rollout(c, a.GapM, a.LateralM, a.SpeedMs, j, false, _ss, _sd, _sv, ourLane * N, 1, null, null, null, 0, out _);
                if (!float.IsNaN(s)) best = Mathf.Max(best, s - LineCostPerM * Mathf.Abs(c.LaneOffsetsM[j]));
            }
            return best;
        }

        /// <summary>The nearest faster car close behind (not alongside), or -1.</summary>
        private static int Attacker(in LatticeContext c)
        {
            int best = -1;
            for (int k = 0; k < c.CarCount; k++)
            {
                LatticeCar o = c.Cars[k];
                if (o.GapM < -CarLengthM && o.GapM > -CarLengthM - c.SpeedMs * DefendRangeS && o.SpeedMs > c.SpeedMs
                    && (best < 0 || o.GapM > c.Cars[best].GapM)) best = k;
            }
            return best;
        }

        /// <summary>The nearest car ahead within engage range (the one this car races), or -1.</summary>
        private static int Target(in LatticeContext c)
        {
            int best = -1;
            for (int k = 0; k < c.CarCount; k++)
            {
                float g = c.Cars[k].GapM;
                if (g > 0f && g < Mathf.Max(MinEngageM, c.SpeedMs * EngageS) && (best < 0 || g < c.Cars[best].GapM)) best = k;
            }
            return best;
        }

        /// <summary>
        /// Brake later (attack) only beside the car ahead on the inside of the next corner, and only if braking to its speed before
        /// reaching it is still possible (v1.2: a late inside attack must have an abort path).
        /// </summary>
        private bool Late(in LatticeContext c, int target)
        {
            if (target < 0 || c.CornerSide == 0f) return false;
            LatticeCar t = c.Cars[target];
            float side = c.LaneOffsetsM[_lane] - t.LateralM;
            if (Mathf.Abs(side) < CarWidthM || Mathf.Sign(side) != c.CornerSide) return false;
            float closing = Mathf.Max(0f, c.SpeedMs - t.SpeedMs);
            return t.GapM <= AbortGapM || closing * closing / (2f * AbortDecelShare * c.BrakeDecelMs2) <= t.GapM - AbortGapM;
        }

        private static int Nearest(in LatticeContext c, float offsetM)
        {
            float[] o = c.LaneOffsetsM;
            int best = 0;
            for (int j = 1; j < o.Length; j++) if (Mathf.Abs(o[j] - offsetM) < Mathf.Abs(o[best] - offsetM)) best = j;
            return best;
        }

        private void Grow(int lanes, int cars)
        {
            if (_score.Length < lanes) { _score = new float[lanes]; _ss = new float[lanes * N]; _sd = new float[lanes * N]; _sv = new float[lanes * N]; }
            if (_inBand.Length < cars) { _inBand = new bool[cars]; _os = new float[cars * N]; _od = new float[cars * N]; _ov = new float[cars * N]; }
        }

        private static float Gap(in LatticeContext c, float a, float b) => Mathf.Abs(Mathf.Repeat(b - a + c.LoopM * 0.5f, c.LoopM) - c.LoopM * 0.5f);
        private static bool Passed(in LatticeContext c, float splineM) => Mathf.Repeat(c.SplineM - splineM, c.LoopM) < c.LoopM * 0.5f;
    }
}
