using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace F1Racing.AI.Models
{
    /// <summary>Legacy v1 dense layer (y = act(W * x + b)), flattened row-major for Unity JsonUtility.</summary>
    [Serializable]
    public sealed class DenseLayerSpec
    {
        public int in_dim;
        public int out_dim;
        public string activation; // "relu" | "tanh" | "linear"
        public float[] weights;   // length = out_dim * in_dim, row-major
        public float[] bias;      // length = out_dim
    }

    /// <summary>v2 Pre-RMSNorm Residual SwiGLU block matching Python `training/sota_tabular.py`.</summary>
    [Serializable]
    public sealed class SwiGLUBlockSpec
    {
        public float[] norm_weight; // length = hidden_dim
        public float[] w_gate;      // length = ff_dim * hidden_dim, row-major
        public float[] b_gate;      // length = ff_dim
        public float[] w_val;       // length = ff_dim * hidden_dim, row-major
        public float[] b_val;       // length = ff_dim
        public float[] w_out;       // length = hidden_dim * ff_dim, row-major
        public float[] b_out;       // length = hidden_dim
    }

    /// <summary>v2 SOTA TabularResSwiGLUNet member weights (PLR Fourier embeddings + RMSNorm + SwiGLU + prior skip).</summary>
    [Serializable]
    public sealed class ResSwiGLUSpec
    {
        public int num_frequencies;
        public float[] plr_freq;          // length = input_dim * num_frequencies, row-major
        public int hidden_dim;
        public int ff_dim;
        public float[] in_weight;         // length = hidden_dim * emb_dim, row-major
        public float[] in_bias;           // length = hidden_dim
        public SwiGLUBlockSpec[] blocks;
        public float[] final_norm_weight; // length = hidden_dim
        public float[] head_weight;       // length = output_dim * hidden_dim, row-major
        public float[] head_bias;         // length = output_dim
        public float prior_skip_weight = 1f;
    }

    /// <summary>One exported neural ensemble member (matches ONNX graph layer-for-layer for T07 parity).</summary>
    [Serializable]
    public sealed class MlpMemberSpec
    {
        public string member_id;
        public string onnx_file;
        public string onnx_sha256;
        public DenseLayerSpec[] layers;   // v1 legacy sequential MLP
        public ResSwiGLUSpec res_swiglu;  // v2 SOTA TabularResSwiGLUNet
    }

    /// <summary>Stored parity test case exported by Python T07 so Unity can verify bit-level agreement.</summary>
    [Serializable]
    public sealed class ParityTestVector
    {
        public float[] input;
        public float[] expected_output;
    }

    /// <summary>
    /// M05 ModelManifest (v1 &amp; v2): defines schema, architecture, normalization, support domain,
    /// calibration parameters (temperature, variance_scale, epistemic OOD threshold), ONNX hashes, and parity vectors.
    /// </summary>
    [Serializable]
    public sealed class ModelManifest
    {
        public int schema_version = 2;
        public string arch_type = "mlp";          // "mlp" (v1) | "res_swiglu" (v2)
        public string prior_skip_mode = "none";   // "none" | "pace_rolling_residual" | "tactical_log_style"
        public int prior_skip_index = 0;
        public string model_name;
        public string model_version;
        public string driver_version;
        public string track_scope;
        public string task; // "tactical_response" | "player_pace_ensemble"
        public int input_dim;
        public int output_dim;
        public string[] feature_names;
        public float[] feature_mean;
        public float[] feature_std;
        public float[] feature_min;
        public float[] feature_max;
        public float temperature = 1f;       // post-hoc temperature scaling for classification logits
        public float variance_scale = 1f;    // post-hoc split-conformal variance calibration for M01
        public float max_epistemic_js = 0.25f;
        public float max_mahalanobis_z = 6.5f;
        public float target_mean = 0f;
        public float target_std = 1f;
        public float max_latency_ms = 5f;
        public MlpMemberSpec[] members;
        public ParityTestVector[] parity_vectors;
    }

    /// <summary>
    /// M04 UnityInferenceAdapter (pure-C# zero-GC deterministic neural runner): executes both v1 MLPs and
    /// v2 SOTA TabularResSwiGLUNet models with pre-allocated scratch buffers, strict finite/domain checks,
    /// and measured CPU latency. Falls back cleanly on missing/invalid/NaN/OOD states.
    /// </summary>
    public sealed class NeuralMlpNetwork
    {
        private const float RmsNormEps = 1e-5f;
        private const float TwoPi = 6.28318530718f;

        public ModelManifest Manifest { get; }
        public bool IsValid { get; }
        public double LastLatencyMs { get; private set; }

        private readonly MlpMemberSpec _member;
        private readonly bool _isResSwiGLU;
        private readonly bool _skipPaceResidual;
        private readonly bool _skipTacticalLogStyle;
        private readonly float[] _normBuf;
        private readonly float[] _embBuf;
        private readonly float[] _bufA;
        private readonly float[] _bufB;
        private readonly float[] _gateBuf;
        private readonly Stopwatch _sw = new Stopwatch();

        public NeuralMlpNetwork(ModelManifest manifest, int memberIndex = 0)
        {
            Manifest = manifest;
            if (manifest == null || manifest.members == null || memberIndex < 0 || memberIndex >= manifest.members.Length)
            {
                IsValid = false;
                return;
            }
            _member = manifest.members[memberIndex];
            _isResSwiGLU = string.Equals(manifest.arch_type, "res_swiglu", StringComparison.OrdinalIgnoreCase);
            _skipPaceResidual = string.Equals(manifest.prior_skip_mode, "pace_rolling_residual", StringComparison.OrdinalIgnoreCase);
            _skipTacticalLogStyle = string.Equals(manifest.prior_skip_mode, "tactical_log_style", StringComparison.OrdinalIgnoreCase);

            if (!ValidateMember(manifest, _member, _isResSwiGLU))
            {
                IsValid = false;
                return;
            }

            _normBuf = new float[manifest.input_dim];
            if (_isResSwiGLU)
            {
                ResSwiGLUSpec sp = _member.res_swiglu;
                int embDim = manifest.input_dim * (1 + 2 * sp.num_frequencies);
                _embBuf = new float[embDim];
                _bufA = new float[Math.Max(sp.hidden_dim, manifest.output_dim)];
                _bufB = new float[Math.Max(sp.hidden_dim, manifest.output_dim)];
                _gateBuf = new float[sp.ff_dim];
            }
            else
            {
                int maxWidth = manifest.input_dim;
                foreach (DenseLayerSpec l in _member.layers)
                    maxWidth = Math.Max(maxWidth, Math.Max(l.in_dim, l.out_dim));
                _bufA = new float[maxWidth];
                _bufB = new float[maxWidth];
            }
            IsValid = true;
        }

        private static bool ValidateMember(ModelManifest m, MlpMemberSpec mem, bool isResSwiGLU)
        {
            if (mem == null) return false;
            if (m.feature_mean == null || m.feature_std == null || m.feature_mean.Length != m.input_dim || m.feature_std.Length != m.input_dim)
                return false;

            if (isResSwiGLU)
            {
                ResSwiGLUSpec sp = mem.res_swiglu;
                if (sp == null || sp.hidden_dim <= 0 || sp.ff_dim <= 0 || sp.num_frequencies < 0) return false;
                if (sp.num_frequencies > 0 && (sp.plr_freq == null || sp.plr_freq.Length != m.input_dim * sp.num_frequencies))
                    return false;
                int embDim = m.input_dim * (1 + 2 * sp.num_frequencies);
                if (sp.in_weight == null || sp.in_weight.Length != sp.hidden_dim * embDim) return false;
                if (sp.in_bias == null || sp.in_bias.Length != sp.hidden_dim) return false;
                if (sp.blocks != null)
                {
                    foreach (SwiGLUBlockSpec b in sp.blocks)
                    {
                        if (b == null) return false;
                        if (b.norm_weight == null || b.norm_weight.Length != sp.hidden_dim) return false;
                        if (b.w_gate == null || b.w_gate.Length != sp.ff_dim * sp.hidden_dim) return false;
                        if (b.b_gate == null || b.b_gate.Length != sp.ff_dim) return false;
                        if (b.w_val == null || b.w_val.Length != sp.ff_dim * sp.hidden_dim) return false;
                        if (b.b_val == null || b.b_val.Length != sp.ff_dim) return false;
                        if (b.w_out == null || b.w_out.Length != sp.hidden_dim * sp.ff_dim) return false;
                        if (b.b_out == null || b.b_out.Length != sp.hidden_dim) return false;
                    }
                }
                if (sp.final_norm_weight == null || sp.final_norm_weight.Length != sp.hidden_dim) return false;
                if (sp.head_weight == null || sp.head_weight.Length != m.output_dim * sp.hidden_dim) return false;
                if (sp.head_bias == null || sp.head_bias.Length != m.output_dim) return false;
                return true;
            }

            if (mem.layers == null || mem.layers.Length == 0) return false;
            int expectedIn = m.input_dim;
            foreach (DenseLayerSpec l in mem.layers)
            {
                if (l == null || l.in_dim != expectedIn || l.out_dim <= 0) return false;
                if (l.weights == null || l.weights.Length != l.in_dim * l.out_dim) return false;
                if (l.bias == null || l.bias.Length != l.out_dim) return false;
                expectedIn = l.out_dim;
            }
            return expectedIn == m.output_dim;
        }

        /// <summary>Checks whether all raw features are finite, inside calibrated support bounds, and within RMS z-norm OOD bound.</summary>
        public bool IsWithinSupport(float[] rawInput)
        {
            if (!IsValid || rawInput == null || rawInput.Length != Manifest.input_dim) return false;
            bool hasBounds = Manifest.feature_min != null && Manifest.feature_max != null
                          && Manifest.feature_min.Length == Manifest.input_dim && Manifest.feature_max.Length == Manifest.input_dim;
            float zSqSum = 0f;
            int n = Manifest.input_dim;
            for (int i = 0; i < n; i++)
            {
                float x = rawInput[i];
                if (!float.IsFinite(x)) return false;
                if (hasBounds)
                {
                    float margin = 0.25f * Mathf.Max(0.1f, Manifest.feature_max[i] - Manifest.feature_min[i]);
                    if (x < Manifest.feature_min[i] - margin || x > Manifest.feature_max[i] + margin) return false;
                }
                float std = Mathf.Max(1e-6f, Manifest.feature_std[i]);
                float z = (x - Manifest.feature_mean[i]) / std;
                zSqSum += z * z;
            }
            if (Manifest.max_mahalanobis_z > 0f)
            {
                float rmsZ = Mathf.Sqrt(zSqSum / Math.Max(1, n));
                if (rmsZ > Manifest.max_mahalanobis_z) return false;
            }
            return true;
        }

        /// <summary>Runs standardized forward pass writing raw model outputs into <paramref name="output"/> (zero GC).</summary>
        public bool ForwardRaw(float[] rawInput, float[] output, out float latencyMs)
        {
            latencyMs = 0f;
            if (!IsValid || rawInput == null || output == null
                || rawInput.Length != Manifest.input_dim || output.Length < Manifest.output_dim)
                return false;

            _sw.Restart();
            int inDim = Manifest.input_dim;
            for (int i = 0; i < inDim; i++)
            {
                float x = rawInput[i];
                if (!float.IsFinite(x)) return false;
                float std = Mathf.Max(1e-6f, Manifest.feature_std[i]);
                float z = (x - Manifest.feature_mean[i]) / std;
                _normBuf[i] = Mathf.Clamp(z, -8f, 8f);
            }

            if (_isResSwiGLU)
            {
                ForwardResSwiGLU(rawInput, output);
            }
            else
            {
                ForwardLegacyMlp(output);
            }

            for (int i = 0; i < Manifest.output_dim; i++)
                if (!float.IsFinite(output[i])) return false;

            _sw.Stop();
            LastLatencyMs = _sw.Elapsed.TotalMilliseconds;
            latencyMs = (float)LastLatencyMs;
            return true;
        }

        private void ForwardResSwiGLU(float[] rawInput, float[] output)
        {
            ResSwiGLUSpec sp = _member.res_swiglu;
            int inDim = Manifest.input_dim;
            int nFreq = sp.num_frequencies;
            int embDim = inDim * (1 + 2 * nFreq);

            // 1. Periodic/Fourier Numerical Embedding (PLR): [z, sin(2*pi*C*z), cos(2*pi*C*z)]
            for (int i = 0; i < inDim; i++) _embBuf[i] = _normBuf[i];
            if (nFreq > 0)
            {
                int sinOff = inDim;
                int cosOff = inDim + inDim * nFreq;
                float[] freq = sp.plr_freq;
                for (int i = 0; i < inDim; i++)
                {
                    float zTwoPi = TwoPi * _normBuf[i];
                    int row = i * nFreq;
                    for (int k = 0; k < nFreq; k++)
                    {
                        float angle = zTwoPi * freq[row + k];
                        _embBuf[sinOff + row + k] = Mathf.Sin(angle);
                        _embBuf[cosOff + row + k] = Mathf.Cos(angle);
                    }
                }
            }

            // 2. Input projection: h = W_in * emb + b_in
            int hDim = sp.hidden_dim;
            int ffDim = sp.ff_dim;
            float[] h = _bufA;
            float[] hNorm = _bufB;
            LinearForward(_embBuf, embDim, sp.in_weight, sp.in_bias, h, hDim);

            // 3. Pre-RMSNorm Residual SwiGLU blocks
            if (sp.blocks != null)
            {
                for (int bi = 0; bi < sp.blocks.Length; bi++)
                {
                    SwiGLUBlockSpec blk = sp.blocks[bi];
                    RmsNorm(h, blk.norm_weight, hNorm, hDim);

                    float[] wg = blk.w_gate, bg = blk.b_gate;
                    float[] wv = blk.w_val, bv = blk.b_val;
                    for (int o = 0; o < ffDim; o++)
                    {
                        float accG = bg[o];
                        float accV = bv[o];
                        int row = o * hDim;
                        for (int k = 0; k < hDim; k++)
                        {
                            float xk = hNorm[k];
                            accG += wg[row + k] * xk;
                            accV += wv[row + k] * xk;
                        }
                        // SiLU(g) * v
                        _gateBuf[o] = (accG / (1f + Mathf.Exp(-accG))) * accV;
                    }

                    // Residual add: h += W_out * gated + b_out
                    float[] wo = blk.w_out, bo = blk.b_out;
                    for (int o = 0; o < hDim; o++)
                    {
                        float acc = bo[o];
                        int row = o * ffDim;
                        for (int k = 0; k < ffDim; k++) acc += wo[row + k] * _gateBuf[k];
                        h[o] += acc;
                    }
                }
            }

            // 4. Final RMSNorm + output head
            RmsNorm(h, sp.final_norm_weight, hNorm, hDim);
            int outDim = Manifest.output_dim;
            LinearForward(hNorm, hDim, sp.head_weight, sp.head_bias, output, outDim);

            // 5. Domain-informed prior residual skip
            if (_skipPaceResidual)
            {
                int idx = Manifest.prior_skip_index;
                float maskSum = 0f;
                for (int m = 5; m < 10 && m < rawInput.Length; m++) maskSum += rawInput[m];
                float evGate = Mathf.Clamp01(maskSum);
                output[0] = rawInput[idx] + evGate * (output[0] * Manifest.target_std + Manifest.target_mean);
            }
            else if (_skipTacticalLogStyle)
            {
                int idx = Manifest.prior_skip_index;
                float pw = sp.prior_skip_weight;
                for (int c = 0; c < outDim; c++)
                {
                    float p = Mathf.Clamp(rawInput[idx + c], 1e-3f, 1f);
                    output[c] += pw * Mathf.Log(p);
                }
            }
        }

        private void ForwardLegacyMlp(float[] output)
        {
            float[] curIn = _normBuf;
            float[] curOut = _bufA;
            int inLen = Manifest.input_dim;

            for (int li = 0; li < _member.layers.Length; li++)
            {
                DenseLayerSpec layer = _member.layers[li];
                int outLen = layer.out_dim;
                float[] w = layer.weights;
                float[] b = layer.bias;
                bool isRelu = string.Equals(layer.activation, "relu", StringComparison.OrdinalIgnoreCase);
                bool isTanh = string.Equals(layer.activation, "tanh", StringComparison.OrdinalIgnoreCase);

                for (int o = 0; o < outLen; o++)
                {
                    float acc = b[o];
                    int row = o * inLen;
                    for (int k = 0; k < inLen; k++) acc += w[row + k] * curIn[k];
                    if (isRelu && acc < 0f) acc = 0f;
                    else if (isTanh) acc = (float)Math.Tanh(acc);
                    curOut[o] = acc;
                }

                curIn = curOut;
                curOut = ReferenceEquals(curOut, _bufA) ? _bufB : _bufA;
                inLen = outLen;
            }

            for (int i = 0; i < Manifest.output_dim; i++) output[i] = curIn[i];
        }

        private static void RmsNorm(float[] src, float[] weight, float[] dst, int len)
        {
            float sumSq = 0f;
            for (int i = 0; i < len; i++) sumSq += src[i] * src[i];
            float invRms = 1f / Mathf.Sqrt(sumSq / len + RmsNormEps);
            for (int i = 0; i < len; i++) dst[i] = src[i] * invRms * weight[i];
        }

        private static void LinearForward(float[] src, int inLen, float[] w, float[] b, float[] dst, int outLen)
        {
            for (int o = 0; o < outLen; o++)
            {
                float acc = b[o];
                int row = o * inLen;
                for (int k = 0; k < inLen; k++) acc += w[row + k] * src[k];
                dst[o] = acc;
            }
        }

        /// <summary>Forward pass + temperature-scaled numerically-stable softmax (single member).</summary>
        public bool ForwardSoftmax(float[] rawInput, float[] probs, out float latencyMs)
        {
            if (!ForwardRaw(rawInput, probs, out latencyMs)) return false;
            return ApplyTemperatureSoftmax(probs, Manifest.output_dim, Manifest.temperature);
        }

        internal static bool ApplyTemperatureSoftmax(float[] logitsInPlace, int dim, float temperature)
        {
            float temp = Mathf.Max(0.05f, temperature);
            float maxLogit = float.NegativeInfinity;
            for (int i = 0; i < dim; i++)
            {
                logitsInPlace[i] /= temp;
                if (logitsInPlace[i] > maxLogit) maxLogit = logitsInPlace[i];
            }
            float sum = 0f;
            for (int i = 0; i < dim; i++)
            {
                logitsInPlace[i] = Mathf.Exp(logitsInPlace[i] - maxLogit);
                sum += logitsInPlace[i];
            }
            if (sum <= 1e-8f || !float.IsFinite(sum)) return false;
            for (int i = 0; i < dim; i++) logitsInPlace[i] /= sum;
            return true;
        }
    }

    /// <summary>
    /// Phase 4 SOTA Tactical Response Deep Ensemble: aggregates temperature-calibrated probability distributions
    /// across M members (works for both v1 1-member and v2 5-member ResSwiGLU ensembles) and computes Jensen-Shannon
    /// epistemic divergence for safe OOD fallback (zero per-call GC).
    /// </summary>
    public sealed class TacticalResponseEnsembleModel
    {
        public ModelManifest Manifest { get; }
        public bool IsAvailable => _members != null && _members.Length > 0;
        public int MemberCount => _members != null ? _members.Length : 0;

        private readonly NeuralMlpNetwork[] _members;
        private readonly float[] _scratch;

        public TacticalResponseEnsembleModel(ModelManifest manifest)
        {
            Manifest = manifest;
            if (manifest == null || manifest.members == null || manifest.members.Length == 0) return;
            var list = new List<NeuralMlpNetwork>(manifest.members.Length);
            for (int i = 0; i < manifest.members.Length; i++)
            {
                var net = new NeuralMlpNetwork(manifest, i);
                if (net.IsValid) list.Add(net);
            }
            if (list.Count == 0) return;
            _members = list.ToArray();
            _scratch = new float[manifest.output_dim];
        }

        public bool IsWithinSupport(float[] rawInput) =>
            IsAvailable && _members[0].IsWithinSupport(rawInput);

        /// <summary>
        /// Runs all ensemble members, writes mean calibrated probabilities into <paramref name="probs"/>,
        /// and outputs Jensen-Shannon epistemic divergence <paramref name="epistemicJs"/> and total CPU latency.
        /// </summary>
        public bool Predict(float[] rawInput, float[] probs, out float epistemicJs, out float latencyMs)
        {
            epistemicJs = 1f;
            latencyMs = 0f;
            if (!IsAvailable || rawInput == null || probs == null || probs.Length < Manifest.output_dim)
                return false;

            int dim = Manifest.output_dim;
            for (int c = 0; c < dim; c++) probs[c] = 0f;

            float memberEntropySum = 0f;
            float totalMs = 0f;
            int mCount = _members.Length;
            for (int m = 0; m < mCount; m++)
            {
                if (!_members[m].ForwardSoftmax(rawInput, _scratch, out float ms)) return false;
                totalMs += ms;
                float hM = 0f;
                for (int c = 0; c < dim; c++)
                {
                    float p = _scratch[c];
                    probs[c] += p;
                    if (p > 1e-7f) hM -= p * Mathf.Log(p);
                }
                memberEntropySum += hM;
            }

            float invM = 1f / mCount;
            float hMean = 0f;
            for (int c = 0; c < dim; c++)
            {
                float p = probs[c] * invM;
                probs[c] = p;
                if (p > 1e-7f) hMean -= p * Mathf.Log(p);
            }

            epistemicJs = Mathf.Max(0f, hMean - memberEntropySum * invM);
            latencyMs = totalMs;
            return true;
        }
    }

    /// <summary>
    /// M01 PlayerPacePredictor ensemble (v1 MLP or v2 5-member SOTA ResSwiGLU ensemble):
    /// predicts normalized clean player lap pace (ratio to track reference time), calibrated heteroscedastic variance,
    /// and epistemic disagreement across ensemble members.
    /// </summary>
    public sealed class PlayerPaceEnsembleModel
    {
        public const int FeatureCount = 16;

        public struct Prediction
        {
            public bool Valid;
            public bool InSupport;
            public float NormalizedPaceMean;   // T_player / T_reference
            public float AleatoricVariance;
            public float EpistemicVariance;
            public float TotalStd;
            public float EnsembleDisagreement; // std of member means
            public float LatencyMs;
        }

        public ModelManifest Manifest { get; }
        public bool IsAvailable => _members != null && _members.Length > 0;
        public int MemberCount => _members != null ? _members.Length : 0;

        private readonly NeuralMlpNetwork[] _members;
        private readonly bool _isV2DirectMean;
        private readonly float _varianceScale;
        private readonly float[] _outScratch = new float[2];
        private readonly float[] _memberMeans;

        public PlayerPaceEnsembleModel(ModelManifest manifest)
        {
            Manifest = manifest;
            if (manifest == null || manifest.members == null || manifest.members.Length == 0) return;
            var list = new List<NeuralMlpNetwork>(manifest.members.Length);
            for (int i = 0; i < manifest.members.Length; i++)
            {
                var net = new NeuralMlpNetwork(manifest, i);
                if (net.IsValid) list.Add(net);
            }
            if (list.Count == 0) return;
            _members = list.ToArray();
            _memberMeans = new float[_members.Length];
            _isV2DirectMean = manifest.schema_version >= 2
                           && string.Equals(manifest.prior_skip_mode, "pace_rolling_residual", StringComparison.OrdinalIgnoreCase);
            _varianceScale = manifest.variance_scale > 0f ? manifest.variance_scale : 1f;
        }

        public Prediction Predict(float[] features)
        {
            var pred = new Prediction { Valid = false, InSupport = false, TotalStd = 0.25f };
            if (!IsAvailable || features == null || features.Length != Manifest.input_dim) return pred;

            bool inSupport = _members[0].IsWithinSupport(features);
            float totalLatency = 0f;
            float meanSum = 0f;
            float aleatoricSum = 0f;

            for (int i = 0; i < _members.Length; i++)
            {
                if (!_members[i].ForwardRaw(features, _outScratch, out float ms)) return pred;
                totalLatency += ms;

                float mean = _isV2DirectMean
                    ? _outScratch[0]
                    : _outScratch[0] * Manifest.target_std + Manifest.target_mean;
                float logVar = Mathf.Clamp(_outScratch[1], -9f, -1f);
                float var = Mathf.Exp(logVar);
                if (!float.IsFinite(mean) || !float.IsFinite(var)) return pred;

                _memberMeans[i] = mean;
                meanSum += mean;
                aleatoricSum += var;
            }

            float invM = 1f / _members.Length;
            float ensMean = meanSum * invM;
            float aleatoric = aleatoricSum * invM;
            float epistemic = 0f;
            for (int i = 0; i < _members.Length; i++)
            {
                float d = _memberMeans[i] - ensMean;
                epistemic += d * d;
            }
            epistemic *= invM;

            // Total calibrated predictive variance (law of total variance * split-conformal calibration scale)
            float totalVar = Mathf.Max(1e-6f, (aleatoric + epistemic) * _varianceScale);
            pred.Valid = true;
            pred.InSupport = inSupport;
            pred.NormalizedPaceMean = Mathf.Clamp(ensMean, 0.70f, 1.60f);
            pred.AleatoricVariance = aleatoric;
            pred.EpistemicVariance = epistemic;
            pred.EnsembleDisagreement = Mathf.Sqrt(epistemic);
            pred.TotalStd = Mathf.Sqrt(totalVar);
            pred.LatencyMs = totalLatency;
            return pred;
        }
    }

    /// <summary>
    /// M05 ModelRegistry: loads approved neural manifests and M02 calibration tables from StreamingAssets/AIModels
    /// (with rollback / safe null return when artifacts are absent or invalid). Never mutates weights at runtime.
    /// </summary>
    public static class ModelRegistry
    {
        public const string TacticalResponseFile = "tactical_response_manifest.json";
        public const string PaceEnsembleFile = "m01_pace_ensemble_manifest.json";
        public const string CalibratedPaceTableFile = "m02_pace_table.json";

        private static NeuralMlpNetwork _tacticalResponseNet;
        private static TacticalResponseEnsembleModel _tacticalResponseEnsemble;
        private static PlayerPaceEnsembleModel _paceEnsemble;
        private static CalibratedAIPaceModel _calibratedAiPace;
        private static bool _loaded;

        public static string ModelsDirectory => Path.Combine(Application.streamingAssetsPath, "AIModels");

        public static NeuralMlpNetwork TacticalResponseNetwork { get { EnsureLoaded(); return _tacticalResponseNet; } }
        public static TacticalResponseEnsembleModel TacticalResponseEnsemble { get { EnsureLoaded(); return _tacticalResponseEnsemble; } }
        public static PlayerPaceEnsembleModel PaceEnsemble { get { EnsureLoaded(); return _paceEnsemble; } }
        public static CalibratedAIPaceModel CalibratedAIPace { get { EnsureLoaded(); return _calibratedAiPace; } }

        public static void Reload()
        {
            _loaded = false;
            EnsureLoaded();
        }

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            string tacPath = Path.Combine(ModelsDirectory, TacticalResponseFile);
            ModelManifest tacManifest = LoadManifest(tacPath);
            if (tacManifest != null)
            {
                var net = new NeuralMlpNetwork(tacManifest, 0);
                _tacticalResponseNet = net.IsValid ? net : null;
                var ens = new TacticalResponseEnsembleModel(tacManifest);
                _tacticalResponseEnsemble = ens.IsAvailable ? ens : null;
            }
            else
            {
                _tacticalResponseNet = null;
                _tacticalResponseEnsemble = null;
            }
            _paceEnsemble = LoadPaceEnsemble(Path.Combine(ModelsDirectory, PaceEnsembleFile));
            _calibratedAiPace = CalibratedAIPaceModel.LoadFromFile(Path.Combine(ModelsDirectory, CalibratedPaceTableFile));
        }

        public static ModelManifest LoadManifest(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var m = JsonUtility.FromJson<ModelManifest>(File.ReadAllText(path));
                return m != null && (m.schema_version == 1 || m.schema_version == 2) ? m : null;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ModelRegistry] failed to load manifest {path}: {ex.Message}");
                return null;
            }
        }

        public static PlayerPaceEnsembleModel LoadPaceEnsemble(string path)
        {
            ModelManifest m = LoadManifest(path);
            if (m == null) return null;
            var ens = new PlayerPaceEnsembleModel(m);
            return ens.IsAvailable ? ens : null;
        }

        /// <summary>T07 parity check: verifies loaded C# runtime reproduces Python/ONNX parity test vectors within tolerance.</summary>
        public static bool VerifyParity(ModelManifest manifest, bool softmax, float tolerance, out float maxError, out string summary)
        {
            maxError = 0f;
            summary = "no manifest or vectors";
            if (manifest == null || manifest.parity_vectors == null || manifest.parity_vectors.Length == 0)
                return false;

            if (softmax)
            {
                var ens = new TacticalResponseEnsembleModel(manifest);
                if (!ens.IsAvailable) { summary = "invalid tactical ensemble"; return false; }
                var outBuf = new float[manifest.output_dim];
                foreach (ParityTestVector vec in manifest.parity_vectors)
                {
                    if (!ens.Predict(vec.input, outBuf, out _, out _)) { summary = "tactical forward failed"; return false; }
                    for (int i = 0; i < manifest.output_dim; i++)
                        maxError = Mathf.Max(maxError, Mathf.Abs(outBuf[i] - vec.expected_output[i]));
                }
                summary = $"{manifest.model_name} v{manifest.model_version} ({ens.MemberCount}x): {manifest.parity_vectors.Length} vectors, maxErr={maxError:E2}";
                return maxError <= tolerance;
            }
            else
            {
                var ens = new PlayerPaceEnsembleModel(manifest);
                if (!ens.IsAvailable) { summary = "invalid pace ensemble"; return false; }
                foreach (ParityTestVector vec in manifest.parity_vectors)
                {
                    PlayerPaceEnsembleModel.Prediction p = ens.Predict(vec.input);
                    if (!p.Valid) { summary = "ensemble forward failed"; return false; }
                    maxError = Mathf.Max(maxError, Mathf.Abs(p.NormalizedPaceMean - vec.expected_output[0]));
                    if (vec.expected_output.Length > 1)
                        maxError = Mathf.Max(maxError, Mathf.Abs(p.TotalStd - vec.expected_output[1]));
                }
                summary = $"{manifest.model_name} v{manifest.model_version} ({ens.MemberCount}x): {manifest.parity_vectors.Length} vectors, maxErr={maxError:E2}";
                return maxError <= tolerance;
            }
        }
    }
}
