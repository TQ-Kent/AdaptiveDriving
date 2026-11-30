using System;
using System.Collections.Generic;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>
    /// D04b PlayerStyleEstimator (architecture v1.2 §2 &amp; sequence Phase 3):
    /// Summarizes context-specific opponent tendencies from COMPLETED observed encounters only.
    /// Uses recency-weighted Dirichlet-Multinomial Bayesian updates:
    /// - Starts from an immutable safety prior floor (<c>NeutralPrior</c>, sum = 5.0) so safety priors are never forgotten.
    /// - Retains full weight for initial encounters up to <see cref="MinSupportBeforeDecay"/> so early learning is crisp.
    /// - Applies gentle exponential forgetting (<see cref="RecencyDecay"/>, default 0.94) to prior-excluded evidence past the
    ///   threshold so AI adapts smoothly if a human or rival shifts driving style mid-race or across stints.
    /// Zero per-lookup GC allocations (separate ahead/behind maps). Never reads private/future inputs or imagined branches.
    /// </summary>
    public sealed class PlayerStyleEstimator
    {
        // Weak neutral safety prior floor pseudo-counts (sum = 5.0 so 3-6 encounters meaningfully shift the posterior).
        private static readonly float[] NeutralPrior = { 1.8f, 1.1f, 0.9f, 0.7f, 0.5f }; // Hold, Defend, LateBrake, Switchback, Yield
        private const float NeutralPriorSum = 5.0f;

        public const float DefaultRecencyDecay = 0.94f;
        public const int DefaultMinSupportBeforeDecay = 4;

        public float RecencyDecay { get; }
        public int MinSupportBeforeDecay { get; }

        private sealed class Bucket
        {
            // Stores ONLY prior-excluded recency-weighted evidence (>= 0); NeutralPrior acts as an immutable floor.
            public readonly float[] Evidence = new float[OpponentStyleEstimate.ResponseCount];
            public float EffectiveSupport;
            public int Observations;

            public void Observe(OpponentResponse response, float weight, float recencyDecay, int minSupportBeforeDecay)
            {
                int idx = (int)response;
                if (idx < 0 || idx >= Evidence.Length) return;
                float w = float.IsFinite(weight) ? Mathf.Clamp(weight, 0.1f, 4.0f) : 1f;

                // Apply exponential forgetting only after minimum support is reached; NeutralPrior floor is untouched.
                if (Observations >= minSupportBeforeDecay && recencyDecay < 1f)
                {
                    for (int i = 0; i < Evidence.Length; i++)
                        Evidence[i] *= recencyDecay;
                }

                Evidence[idx] += w;
                Observations++;
                RecomputeSupport();
            }

            public void ApplyDecay(float factor)
            {
                float f = Mathf.Clamp01(factor);
                for (int i = 0; i < Evidence.Length; i++)
                    Evidence[i] *= f;
                RecomputeSupport();
            }

            private void RecomputeSupport()
            {
                float sum = 0f;
                for (int i = 0; i < Evidence.Length; i++)
                    sum += Evidence[i];
                EffectiveSupport = sum;
            }

            public OpponentStyleEstimate ToEstimate(string opponentId)
            {
                float invSum = 1f / Mathf.Max(1e-5f, NeutralPriorSum + EffectiveSupport);
                return new OpponentStyleEstimate
                {
                    OpponentId = opponentId ?? "",
                    SupportCount = Observations,
                    Uncertainty = 1f / (1f + EffectiveSupport * 0.35f),
                    IsNeutralPrior = Observations == 0 || EffectiveSupport <= 1e-4f,
                    PHoldLine = (NeutralPrior[(int)OpponentResponse.HoldLine] + Evidence[(int)OpponentResponse.HoldLine]) * invSum,
                    PDefendInside = (NeutralPrior[(int)OpponentResponse.DefendInside] + Evidence[(int)OpponentResponse.DefendInside]) * invSum,
                    PLateBrake = (NeutralPrior[(int)OpponentResponse.LateBrake] + Evidence[(int)OpponentResponse.LateBrake]) * invSum,
                    PSwitchback = (NeutralPrior[(int)OpponentResponse.Switchback] + Evidence[(int)OpponentResponse.Switchback]) * invSum,
                    PYieldBackOut = (NeutralPrior[(int)OpponentResponse.YieldBackOut] + Evidence[(int)OpponentResponse.YieldBackOut]) * invSum,
                };
            }
        }

        // Separate ahead/behind maps eliminate string-concatenation allocations on every 10 Hz Estimate() lookup.
        private readonly Dictionary<string, Bucket> _aheadBuckets = new Dictionary<string, Bucket>(16, StringComparer.Ordinal);
        private readonly Dictionary<string, Bucket> _behindBuckets = new Dictionary<string, Bucket>(16, StringComparer.Ordinal);

        public PlayerStyleEstimator()
            : this(DefaultRecencyDecay, DefaultMinSupportBeforeDecay)
        {
        }

        public PlayerStyleEstimator(float recencyDecay, int minSupportBeforeDecay = DefaultMinSupportBeforeDecay)
        {
            RecencyDecay = float.IsFinite(recencyDecay) ? Mathf.Clamp(recencyDecay, 0.50f, 1.00f) : DefaultRecencyDecay;
            MinSupportBeforeDecay = Math.Max(0, minSupportBeforeDecay);
        }

        private Dictionary<string, Bucket> MapFor(bool opponentIsAhead) =>
            opponentIsAhead ? _aheadBuckets : _behindBuckets;

        /// <summary>Returns the current posterior style estimate for <paramref name="opponentId"/> in this duel role (zero GC).</summary>
        public OpponentStyleEstimate Estimate(string opponentId, bool opponentIsAhead)
        {
            if (string.IsNullOrEmpty(opponentId)) return OpponentStyleEstimate.Neutral();
            if (MapFor(opponentIsAhead).TryGetValue(opponentId, out Bucket b))
                return b.ToEstimate(opponentId);
            return OpponentStyleEstimate.Neutral(opponentId);
        }

        /// <summary>Returns the current recency-weighted effective observation support (0 when unseen).</summary>
        public float GetEffectiveSupport(string opponentId, bool opponentIsAhead)
        {
            if (string.IsNullOrEmpty(opponentId)) return 0f;
            return MapFor(opponentIsAhead).TryGetValue(opponentId, out Bucket b) ? b.EffectiveSupport : 0f;
        }

        /// <summary>Updates style tendencies strictly from a completed observed encounter.</summary>
        public void RecordObservedEncounter(string opponentId, bool opponentWasAhead, OpponentResponse observedResponse, float weight = 1f)
        {
            if (string.IsNullOrEmpty(opponentId)) return;
            Dictionary<string, Bucket> map = MapFor(opponentWasAhead);
            if (!map.TryGetValue(opponentId, out Bucket b))
                map[opponentId] = b = new Bucket();
            b.Observe(observedResponse, weight, RecencyDecay, MinSupportBeforeDecay);
        }

        /// <summary>
        /// Applies gentle cross-stint / cross-session forgetting to all tracked rivals' prior-excluded evidence
        /// while strictly preserving the safety prior floor.
        /// </summary>
        public void ApplyStintDecay(float decayFactor = 0.75f)
        {
            float factor = float.IsFinite(decayFactor) ? Mathf.Clamp01(decayFactor) : 0.75f;
            foreach (KeyValuePair<string, Bucket> kv in _aheadBuckets) kv.Value.ApplyDecay(factor);
            foreach (KeyValuePair<string, Bucket> kv in _behindBuckets) kv.Value.ApplyDecay(factor);
        }

        /// <summary>
        /// Pre-seeds an opponent's observed encounter history (for deterministic hairpin duel tests &amp; Phase 3-4 demos
        /// where identical starting geometry is tested against distinct observed histories).
        /// </summary>
        public void SeedHistory(string opponentId, bool opponentWasAhead, IEnumerable<OpponentResponse> history)
        {
            if (history == null) return;
            foreach (OpponentResponse r in history)
                RecordObservedEncounter(opponentId, opponentWasAhead, r);
        }

        public void Clear()
        {
            _aheadBuckets.Clear();
            _behindBuckets.Clear();
        }

        /// <summary>
        /// Classifies what the rival ACTUALLY did during a completed encounter from observable track-relative states only.
        /// </summary>
        public static OpponentResponse ClassifyObservedResponse(
            bool opponentWasAhead,
            float cornerSide,
            float oppStartSide,
            float oppMidSide,
            float oppEndSide,
            float oppStartSpeedMs,
            float oppEndSpeedMs,
            float selfEndSpeedMs,
            bool selfPassedOpponent)
        {
            // When opponent was behind (attacking us): did they dive late inside, switch back on exit, hold line, or yield?
            if (!opponentWasAhead)
            {
                bool movedInside = cornerSide != 0f && Mathf.Approximately(oppMidSide, cornerSide) && !Mathf.Approximately(oppStartSide, cornerSide);
                bool switchedBack = cornerSide != 0f && Mathf.Approximately(oppMidSide, -cornerSide) && Mathf.Approximately(oppEndSide, 0f) && oppEndSpeedMs > selfEndSpeedMs + 1.5f;
                if (switchedBack) return OpponentResponse.Switchback;
                if (movedInside && oppEndSpeedMs >= oppStartSpeedMs * 0.35f) return OpponentResponse.LateBrake;
                if (oppEndSpeedMs < selfEndSpeedMs - 4f && selfPassedOpponent) return OpponentResponse.YieldBackOut;
                return OpponentResponse.HoldLine;
            }

            // When opponent was ahead (defending against us):
            if (cornerSide != 0f && Mathf.Approximately(oppMidSide, cornerSide) && !Mathf.Approximately(oppStartSide, cornerSide))
                return OpponentResponse.DefendInside;
            if (cornerSide != 0f && !Mathf.Approximately(oppMidSide, cornerSide) && Mathf.Approximately(oppEndSide, 0f) && oppEndSpeedMs > selfEndSpeedMs + 2f)
                return OpponentResponse.Switchback;
            if (oppEndSpeedMs < selfEndSpeedMs - 5f && selfPassedOpponent)
                return OpponentResponse.YieldBackOut;
            if (cornerSide != 0f && Mathf.Approximately(oppMidSide, cornerSide) && oppEndSpeedMs >= selfEndSpeedMs)
                return OpponentResponse.LateBrake;
            return OpponentResponse.HoldLine;
        }
    }
}
