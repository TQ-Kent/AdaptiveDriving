using F1Racing.AI.Models;
using UnityEngine;

namespace F1Racing.AI.Driving
{
    /// <summary>
    /// Response probability predictor conditioned on (duel snapshot, style estimate, candidate maneuver).
    /// Supports both rule-based templates (Phase 2-3) and neural-trained ensembles (Phase 4) behind one contract.
    /// </summary>
    public interface ITacticalResponseModel
    {
        string ModelId { get; }
        bool IsNeural { get; }
        /// <summary>
        /// Fills <paramref name="probs"/> (length 5, ordered by <see cref="OpponentResponse"/>) with probabilities summing to 1.
        /// Returns false if unsupported/invalid (caller falls back to template model).
        /// </summary>
        bool Predict(in DuelSnapshot snapshot, in OpponentStyleEstimate style, in ManeuverCandidate candidate, float[] probs, out bool supported);
    }

    /// <summary>
    /// Phase 2-3 rule-based template response model: combines action-conditioned geometric/tactical priors
    /// with the opponent's observed style posterior (<see cref="OpponentStyleEstimate"/>).
    /// Zero per-call GC allocations and zero external dependencies.
    /// </summary>
    public sealed class TemplateTacticalResponseModel : ITacticalResponseModel
    {
        public string ModelId => "template-v1.2";
        public bool IsNeural => false;

        public bool Predict(in DuelSnapshot s, in OpponentStyleEstimate style, in ManeuverCandidate cand, float[] probs, out bool supported)
        {
            supported = s.HasOpponent && !s.MultiCarTraffic;
            if (probs == null || probs.Length < OpponentStyleEstimate.ResponseCount) return false;

            float pHold, pDefend, pLate, pSwitch, pYield;
            if (!s.OpponentIsAhead)
            {
                if (cand.Maneuver == Maneuver.DefendInside)
                {
                    pHold = 0.24f; pDefend = 0.04f; pLate = 0.12f; pSwitch = 0.42f; pYield = 0.18f;
                }
                else
                {
                    pHold = 0.28f; pDefend = 0.05f; pLate = 0.42f; pSwitch = 0.12f; pYield = 0.13f;
                }
            }
            else
            {
                switch (cand.Maneuver)
                {
                    case Maneuver.AttackInside:
                        pHold = 0.26f; pDefend = 0.34f; pLate = 0.16f; pSwitch = 0.16f; pYield = 0.08f;
                        break;
                    case Maneuver.AttackOutside:
                        pHold = 0.36f; pDefend = 0.22f; pLate = 0.22f; pSwitch = 0.10f; pYield = 0.10f;
                        break;
                    case Maneuver.Switchback:
                        pHold = 0.22f; pDefend = 0.36f; pLate = 0.22f; pSwitch = 0.10f; pYield = 0.10f;
                        break;
                    default:
                        pHold = 0.50f; pDefend = 0.18f; pLate = 0.10f; pSwitch = 0.08f; pYield = 0.14f;
                        break;
                }
            }

            float closeBoost = Mathf.Clamp01(s.ClosingSpeedMs / 15f) * 0.12f;
            if (!s.OpponentIsAhead && cand.Maneuver == Maneuver.HoldLine) pLate += closeBoost;
            if (s.OpponentIsAhead && cand.Maneuver == Maneuver.AttackInside) pDefend += closeBoost;

            float styleWeight = style.IsNeutralPrior ? 0.25f : Mathf.Lerp(0.35f, 0.78f, 1f - style.Uncertainty);
            float baseWeight = 1f - styleWeight;

            // Zero-GC geometric blend (log-linear opinion pool): P(r|a,style) ~ P_template(r|a)^baseWeight * P_style(r)^styleWeight
            float b0 = Mathf.Pow(Mathf.Max(0.01f, pHold), baseWeight) * Mathf.Pow(Mathf.Max(0.01f, style.PHoldLine), styleWeight);
            float b1 = Mathf.Pow(Mathf.Max(0.01f, pDefend), baseWeight) * Mathf.Pow(Mathf.Max(0.01f, style.PDefendInside), styleWeight);
            float b2 = Mathf.Pow(Mathf.Max(0.01f, pLate), baseWeight) * Mathf.Pow(Mathf.Max(0.01f, style.PLateBrake), styleWeight);
            float b3 = Mathf.Pow(Mathf.Max(0.01f, pSwitch), baseWeight) * Mathf.Pow(Mathf.Max(0.01f, style.PSwitchback), styleWeight);
            float b4 = Mathf.Pow(Mathf.Max(0.01f, pYield), baseWeight) * Mathf.Pow(Mathf.Max(0.01f, style.PYieldBackOut), styleWeight);

            float invSum = 1f / Mathf.Max(1e-6f, b0 + b1 + b2 + b3 + b4);
            probs[0] = b0 * invSum;
            probs[1] = b1 * invSum;
            probs[2] = b2 * invSum;
            probs[3] = b3 * invSum;
            probs[4] = b4 * invSum;
            return true;
        }
    }

    /// <summary>
    /// Phase 4 SOTA neural-trained response probability model: wraps an approved PyTorch-trained ResSwiGLU ensemble
    /// loaded via <see cref="TacticalResponseEnsembleModel"/>. Extracts the canonical 22-feature vector shared with
    /// Python (T04/T07 parity), validates support bounds + Jensen-Shannon epistemic uncertainty in zero-GC scratch
    /// buffers, smoothly blends toward the calibrated template prior as epistemic JS rises across [BlendLowJs, MaxEpistemicJs],
    /// and marks <c>supported = false</c> with full template fallback beyond <c>max_epistemic_js</c> or on NaN/OOD states.
    /// </summary>
    public sealed class NeuralTacticalResponseModel : ITacticalResponseModel
    {
        public const int FeatureCount = 22;
        public const float DefaultMaxEpistemicJs = 0.25f;
        public const float DefaultBlendLowFraction = 0.35f;

        private readonly TacticalResponseEnsembleModel _ensemble;
        private readonly TemplateTacticalResponseModel _fallback = new TemplateTacticalResponseModel();
        private readonly float[] _features = new float[FeatureCount];
        private readonly float[] _templateScratch = new float[OpponentStyleEstimate.ResponseCount];
        private float _lastLatencyMs;
        private float _lastEpistemicJs;
        private float _lastOodBlendAlpha;

        /// <summary>
        /// Fraction of <see cref="MaxEpistemicJs"/> where smooth epistemic blending toward the calibrated template prior begins.
        /// Ignored when the manifest explicitly supplies a valid <c>epistemic_js_blend_low</c> in (0, max_epistemic_js).
        /// </summary>
        public float BlendLowFraction { get; set; } = DefaultBlendLowFraction;

        public string ModelId => _ensemble != null && _ensemble.Manifest != null ? _ensemble.Manifest.model_version : "neural-unavailable";
        public bool IsNeural => _ensemble != null && _ensemble.IsAvailable;
        public int MemberCount => _ensemble != null ? _ensemble.MemberCount : 0;
        public float LastLatencyMs => _lastLatencyMs;
        public float LastEpistemicJs => _lastEpistemicJs;
        public float LastOodBlendAlpha => _lastOodBlendAlpha;

        public float MaxEpistemicJs =>
            _ensemble != null && _ensemble.Manifest != null && _ensemble.Manifest.max_epistemic_js > 0f
                ? _ensemble.Manifest.max_epistemic_js
                : DefaultMaxEpistemicJs;

        public float BlendLowJs
        {
            get
            {
                float hi = MaxEpistemicJs;
                float mLow = _ensemble != null && _ensemble.Manifest != null ? _ensemble.Manifest.epistemic_js_blend_low : 0f;
                return (mLow > 0f && mLow < hi) ? mLow : hi * Mathf.Clamp(BlendLowFraction, 0.05f, 0.90f);
            }
        }

        public NeuralTacticalResponseModel(TacticalResponseEnsembleModel ensemble)
        {
            _ensemble = ensemble;
        }

        /// <summary>Backward-compatible overload: upgrades a single-member network reference to its full manifest ensemble.</summary>
        public NeuralTacticalResponseModel(NeuralMlpNetwork network)
        {
            _ensemble = network != null && network.IsValid ? new TacticalResponseEnsembleModel(network.Manifest) : null;
        }

        /// <summary>
        /// Smooth normalized epistemic blend factor alpha = clamp((js - low) / (high - low), 0, 1).
        /// 0 = pure neural ensemble posterior; (0, 1) = smooth blend with calibrated template prior; 1 = template prior.
        /// </summary>
        public static float ComputeOodBlendAlpha(float epistemicJs, float lowJs, float highJs)
        {
            if (!float.IsFinite(epistemicJs)) return 1f;
            float span = highJs - lowJs;
            if (span <= 1e-6f) return epistemicJs > highJs ? 1f : 0f;
            return Mathf.Clamp01((epistemicJs - lowJs) / span);
        }

        /// <summary>
        /// Exact canonical 22-feature encoding shared verbatim with Python `training/track_kinematics.py` (T07 parity).
        /// </summary>
        public static void EncodeFeatures(in DuelSnapshot s, in OpponentStyleEstimate style, in ManeuverCandidate cand, float[] dst)
        {
            // 0..7: track-relative kinematic duel context
            dst[0] = s.OpponentIsAhead ? 1f : 0f;
            dst[1] = Mathf.Clamp(s.GapM, -60f, 60f) / 60f;
            dst[2] = Mathf.Clamp(s.SelfSpeedMs, 0f, 110f) / 100f;
            dst[3] = Mathf.Clamp(s.OpponentSpeedMs, 0f, 110f) / 100f;
            dst[4] = Mathf.Clamp(s.ClosingSpeedMs, -40f, 40f) / 25f;
            dst[5] = Mathf.Clamp(s.SelfSide, -1f, 1f);
            dst[6] = Mathf.Clamp(s.OpponentSide, -1f, 1f);
            dst[7] = Mathf.Clamp(s.CornerSide, -1f, 1f);
            // 8..10: corner geometry & traffic
            dst[8] = Mathf.Clamp(s.BrakeInM, 0f, 250f) / 200f;
            dst[9] = Mathf.Clamp(Mathf.Abs(s.Curvature) * 100f, 0f, 5f);
            dst[10] = Mathf.Clamp(s.NearbyTrafficCount, 0, 5) / 5f;
            // 11..16: opponent observed style posterior + support confidence
            dst[11] = style.PHoldLine;
            dst[12] = style.PDefendInside;
            dst[13] = style.PLateBrake;
            dst[14] = style.PSwitchback;
            dst[15] = style.PYieldBackOut;
            dst[16] = 1f - Mathf.Clamp01(style.Uncertainty);
            // 17..21: candidate maneuver features (action-conditioning!)
            dst[17] = Mathf.Clamp(cand.TargetSide, -1f, 1f);
            dst[18] = cand.LateBraking ? 1f : 0f;
            dst[19] = cand.Maneuver == Maneuver.DefendInside ? 1f : 0f;
            dst[20] = (cand.Maneuver == Maneuver.AttackInside || cand.Maneuver == Maneuver.AttackOutside || cand.Maneuver == Maneuver.PassStraight) ? 1f : 0f;
            dst[21] = cand.Maneuver == Maneuver.Switchback ? 1f : 0f;
        }

        public bool Predict(in DuelSnapshot s, in OpponentStyleEstimate style, in ManeuverCandidate cand, float[] probs, out bool supported)
        {
            _lastLatencyMs = 0f;
            _lastEpistemicJs = 0f;
            _lastOodBlendAlpha = 0f;

            if (_ensemble == null || !_ensemble.IsAvailable || s.MultiCarTraffic)
            {
                _lastOodBlendAlpha = 1f;
                bool ok = _fallback.Predict(s, style, cand, probs, out _);
                supported = false;
                return ok;
            }

            EncodeFeatures(s, style, cand, _features);
            if (!_ensemble.PredictIfSupported(_features, probs, out float js, out float latencyMs))
            {
                _lastLatencyMs = latencyMs;
                _lastOodBlendAlpha = 1f;
                _fallback.Predict(s, style, cand, probs, out _);
                supported = false;
                return false;
            }

            _lastLatencyMs = latencyMs;
            _lastEpistemicJs = float.IsFinite(js) ? js : 0f;

            // Sanity-verify probability simplex before blending.
            float sum = 0f;
            for (int i = 0; i < OpponentStyleEstimate.ResponseCount; i++)
            {
                if (!float.IsFinite(probs[i]) || probs[i] < 0f)
                {
                    _lastOodBlendAlpha = 1f;
                    _fallback.Predict(s, style, cand, probs, out _);
                    supported = false;
                    return false;
                }
                sum += probs[i];
            }
            if (Mathf.Abs(sum - 1f) > 0.05f)
            {
                _lastOodBlendAlpha = 1f;
                _fallback.Predict(s, style, cand, probs, out _);
                supported = false;
                return false;
            }

            // Smooth epistemic-uncertainty-aware OOD blending:
            // - js <= BlendLowJs: pure neural ensemble posterior (alpha = 0, zero template overhead).
            // - BlendLowJs < js <= MaxEpistemicJs: continuous convex blend toward calibrated template prior (supported = true).
            // - js > MaxEpistemicJs (or non-finite): full template prior fallback with supported = false.
            float highJs = MaxEpistemicJs;
            float lowJs = BlendLowJs;
            if (!float.IsFinite(js) || js > highJs)
            {
                _lastOodBlendAlpha = 1f;
                _fallback.Predict(s, style, cand, probs, out _);
                supported = false;
                return false;
            }

            float alpha = ComputeOodBlendAlpha(js, lowJs, highJs);
            _lastOodBlendAlpha = alpha;
            if (alpha > 1e-5f)
            {
                if (_fallback.Predict(s, style, cand, _templateScratch, out _))
                {
                    float keep = 1f - alpha;
                    float blendSum = 0f;
                    for (int i = 0; i < OpponentStyleEstimate.ResponseCount; i++)
                    {
                        float v = keep * probs[i] + alpha * _templateScratch[i];
                        probs[i] = v;
                        blendSum += v;
                    }
                    float invSum = 1f / Mathf.Max(1e-6f, blendSum);
                    for (int i = 0; i < OpponentStyleEstimate.ResponseCount; i++)
                        probs[i] *= invSum;
                }
            }

            supported = true;
            return true;
        }
    }
}
