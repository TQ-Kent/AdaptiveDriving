using System.Collections.Generic;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>
    /// D04b PlayerStyleEstimator (architecture v1.2 §2 &amp; sequence Phase 3):
    /// Summarizes context-specific opponent tendencies from COMPLETED observed encounters only.
    /// Uses a Dirichlet-Multinomial Bayesian update starting from a neutral prior when an opponent is new.
    /// Never infers style from skipped practice, never reads private/future inputs, and never updates from imagined branches.
    /// </summary>
    public sealed class PlayerStyleEstimator
    {
        // Weak neutral prior pseudo-counts (sum = 5.0 so 3-5 encounters meaningfully shift the posterior).
        private static readonly float[] NeutralPrior = { 1.8f, 1.1f, 0.9f, 0.7f, 0.5f }; // Hold, Defend, LateBrake, Switchback, Yield
        private const float DecayFactor = 0.96f; // mild recency weighting so style adapts without oscillating

        private sealed class Bucket
        {
            public readonly float[] Counts = new float[OpponentStyleEstimate.ResponseCount];
            public int Observations;

            public Bucket()
            {
                for (int i = 0; i < Counts.Length; i++) Counts[i] = NeutralPrior[i];
            }

            public void Observe(OpponentResponse response, float weight = 1f)
            {
                int idx = (int)response;
                if (idx < 0 || idx >= Counts.Length) return;
                // Mild exponential decay on prior-excluded evidence so recent encounters carry slightly higher weight.
                for (int i = 0; i < Counts.Length; i++)
                    Counts[i] = NeutralPrior[i] + (Counts[i] - NeutralPrior[i]) * DecayFactor;
                Counts[idx] += Mathf.Max(0.1f, weight);
                Observations++;
            }

            public OpponentStyleEstimate ToEstimate(string opponentId)
            {
                float sum = 0f;
                for (int i = 0; i < Counts.Length; i++) sum += Counts[i];
                sum = Mathf.Max(1e-5f, sum);
                return new OpponentStyleEstimate
                {
                    OpponentId = opponentId ?? "",
                    SupportCount = Observations,
                    Uncertainty = 1f / (1f + Observations * 0.35f),
                    IsNeutralPrior = Observations == 0,
                    PHoldLine = Counts[(int)OpponentResponse.HoldLine] / sum,
                    PDefendInside = Counts[(int)OpponentResponse.DefendInside] / sum,
                    PLateBrake = Counts[(int)OpponentResponse.LateBrake] / sum,
                    PSwitchback = Counts[(int)OpponentResponse.Switchback] / sum,
                    PYieldBackOut = Counts[(int)OpponentResponse.YieldBackOut] / sum,
                };
            }
        }

        // Keyed by (opponentId, opponentWasAhead) so attacking vs defending tendencies stay distinct.
        private readonly Dictionary<string, Bucket> _buckets = new Dictionary<string, Bucket>();

        private static string BucketKey(string opponentId, bool opponentIsAhead) =>
            (opponentId ?? "unknown") + (opponentIsAhead ? "|ahead" : "|behind");

        /// <summary>Returns the current posterior style estimate for <paramref name="opponentId"/> in this duel role.</summary>
        public OpponentStyleEstimate Estimate(string opponentId, bool opponentIsAhead)
        {
            if (string.IsNullOrEmpty(opponentId)) return OpponentStyleEstimate.Neutral();
            if (_buckets.TryGetValue(BucketKey(opponentId, opponentIsAhead), out Bucket b))
                return b.ToEstimate(opponentId);
            return OpponentStyleEstimate.Neutral(opponentId);
        }

        /// <summary>Updates style tendencies strictly from a completed observed encounter.</summary>
        public void RecordObservedEncounter(string opponentId, bool opponentWasAhead, OpponentResponse observedResponse, float weight = 1f)
        {
            if (string.IsNullOrEmpty(opponentId)) return;
            string key = BucketKey(opponentId, opponentWasAhead);
            if (!_buckets.TryGetValue(key, out Bucket b))
                _buckets[key] = b = new Bucket();
            b.Observe(observedResponse, weight);
        }

        /// <summary>
        /// Pre-seeds an opponent's observed encounter history (for deterministic hairpin duel tests &amp; Phase 3 demos
        /// where identical starting geometry is tested against distinct observed histories).
        /// </summary>
        public void SeedHistory(string opponentId, bool opponentWasAhead, IEnumerable<OpponentResponse> history)
        {
            if (history == null) return;
            foreach (OpponentResponse r in history)
                RecordObservedEncounter(opponentId, opponentWasAhead, r);
        }

        public void Clear() => _buckets.Clear();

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
