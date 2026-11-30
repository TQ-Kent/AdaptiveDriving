using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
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
        public float temperature = 1f;            // post-hoc temperature scaling for classification logits
        public float variance_scale = 1f;         // post-hoc split-conformal variance calibration for M01
        public float epistemic_js_blend_low = 0f; // optional lower JS ramp start (0 => default fraction of max_epistemic_js)
        public float max_epistemic_js = 0.25f;
        public float max_mahalanobis_z = 6.5f;
        public float target_mean = 0f;
        public float target_std = 1f;
        public float max_latency_ms = 5f;
        public MlpMemberSpec[] members;
        public ParityTestVector[] parity_vectors;
    }

    /// <summary>
    /// Reusable L1-cache-resident activation buffers for a single neural forward pass.
    /// Owned per network or shared across sequential ensemble members for zero hot-path GC allocations.
    /// </summary>
    internal sealed class NeuralScratchWorkspace
    {
        public readonly float[] NormBuf;
        public readonly float[] EmbBuf;
        public readonly float[] BufA;
        public readonly float[] BufB;
        public readonly float[] GateBuf;

        public NeuralScratchWorkspace(int normLen, int embLen, int hiddenBufLen, int gateLen)
        {
            NormBuf = normLen > 0 ? new float[normLen] : null;
            EmbBuf = embLen > 0 ? new float[embLen] : null;
            BufA = new float[Math.Max(1, hiddenBufLen)];
            BufB = new float[Math.Max(1, hiddenBufLen)];
            GateBuf = gateLen > 0 ? new float[gateLen] : null;
        }
    }

    /// <summary>
    /// M04 UnityInferenceAdapter (pure-C# zero-GC deterministic neural runner): executes both v1 MLPs and
    /// v2 SOTA TabularResSwiGLUNet models with pre-allocated thread-safe scratch buffers, 4-way unrolled
    /// matmuls preserving exact float32 T07 parity (&lt; 1e-5), strict finite/domain checks, and low-overhead
    /// timestamp timing. Falls back cleanly on missing/invalid/NaN/OOD states.
    /// </summary>
    public sealed class NeuralMlpNetwork
    {
        private const float RmsNormEps = 1e-5f;
        private const float TwoPi = 6.28318530718f;
        private const byte ActLinear = 0;
        private const byte ActRelu = 1;
        private const byte ActTanh = 2;
        internal static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

        public ModelManifest Manifest { get; }
        public bool IsValid { get; }
        public double LastLatencyMs { get; private set; }

        private readonly MlpMemberSpec _member;
        private readonly ResSwiGLUSpec _resSpec;
        private readonly SwiGLUBlockSpec[] _blocks;
        private readonly DenseLayerSpec[] _legacyLayers;
        private readonly byte[] _legacyAct;

        private readonly bool _isResSwiGLU;
        private readonly bool _skipPaceResidual;
        private readonly bool _skipTacticalLogStyle;
        private readonly int _inDim;
        private readonly int _outDim;
        private readonly int _nFreq;
        private readonly int _embDim;
        private readonly int _hDim;
        private readonly int _ffDim;
        private readonly int _hiddenBufLen;
        private readonly int _priorSkipIndex;
        private readonly float _priorSkipWeight;
        private readonly float _targetMean;
        private readonly float _targetStd;

        private readonly float[] _featureMean;
        private readonly float[] _clampedStd;
        private readonly bool _hasBounds;
        private readonly float[] _supportMin;
        private readonly float[] _supportMax;
        private readonly bool _checkMahalanobis;
        private readonly float _maxZSqSum;

        private readonly NeuralScratchWorkspace _primaryScratch;
        private int _scratchInUse;

        internal int EmbDim => _embDim;
        internal int HiddenBufLen => _hiddenBufLen;
        internal int GateDim => _ffDim;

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

            _inDim = manifest.input_dim;
            _outDim = manifest.output_dim;
            _priorSkipIndex = manifest.prior_skip_index;
            _targetMean = manifest.target_mean;
            _targetStd = manifest.target_std;

            _featureMean = manifest.feature_mean;
            _clampedStd = new float[_inDim];
            for (int i = 0; i < _inDim; i++)
                _clampedStd[i] = Mathf.Max(1e-6f, manifest.feature_std[i]);

            _hasBounds = manifest.feature_min != null && manifest.feature_max != null
                      && manifest.feature_min.Length == _inDim && manifest.feature_max.Length == _inDim;
            if (_hasBounds)
            {
                _supportMin = new float[_inDim];
                _supportMax = new float[_inDim];
                for (int i = 0; i < _inDim; i++)
                {
                    float margin = 0.25f * Mathf.Max(0.1f, manifest.feature_max[i] - manifest.feature_min[i]);
                    _supportMin[i] = manifest.feature_min[i] - margin;
                    _supportMax[i] = manifest.feature_max[i] + margin;
                }
            }

            _checkMahalanobis = manifest.max_mahalanobis_z > 0f;
            _maxZSqSum = _checkMahalanobis
                ? manifest.max_mahalanobis_z * manifest.max_mahalanobis_z * Math.Max(1, _inDim)
                : float.PositiveInfinity;

            if (_isResSwiGLU)
            {
                _resSpec = _member.res_swiglu;
                _blocks = _resSpec.blocks;
                _nFreq = _resSpec.num_frequencies;
                _hDim = _resSpec.hidden_dim;
                _ffDim = _resSpec.ff_dim;
                _embDim = _inDim * (1 + 2 * _nFreq);
                _hiddenBufLen = Math.Max(_hDim, _outDim);
                _priorSkipWeight = _resSpec.prior_skip_weight;
            }
            else
            {
                _legacyLayers = _member.layers;
                _legacyAct = new byte[_legacyLayers.Length];
                int maxWidth = _inDim;
                for (int i = 0; i < _legacyLayers.Length; i++)
                {
                    DenseLayerSpec l = _legacyLayers[i];
                    maxWidth = Math.Max(maxWidth, Math.Max(l.in_dim, l.out_dim));
                    _legacyAct[i] = string.Equals(l.activation, "relu", StringComparison.OrdinalIgnoreCase) ? ActRelu
                                  : string.Equals(l.activation, "tanh", StringComparison.OrdinalIgnoreCase) ? ActTanh
                                  : ActLinear;
                }
                _hiddenBufLen = maxWidth;
            }

            _primaryScratch = CreateWorkspace(includeNorm: true);
            IsValid = true;
        }

        internal NeuralScratchWorkspace CreateWorkspace(bool includeNorm) =>
            new NeuralScratchWorkspace(includeNorm ? _inDim : 0, _embDim, _hiddenBufLen, _ffDim);

        private static bool ValidateMember(ModelManifest m, MlpMemberSpec mem, bool isResSwiGLU)
        {
            if (mem == null || m.input_dim <= 0 || m.output_dim <= 0) return false;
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
                    for (int i = 0; i < sp.blocks.Length; i++)
                    {
                        SwiGLUBlockSpec b = sp.blocks[i];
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
            for (int i = 0; i < mem.layers.Length; i++)
            {
                DenseLayerSpec l = mem.layers[i];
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
            if (!IsValid || rawInput == null || rawInput.Length != _inDim) return false;
            float zSqSum = 0f;
            float[] mean = _featureMean;
            float[] std = _clampedStd;
            if (_hasBounds)
            {
                float[] sMin = _supportMin;
                float[] sMax = _supportMax;
                for (int i = 0; i < _inDim; i++)
                {
                    float x = rawInput[i];
                    if (!float.IsFinite(x)) return false;
                    if (x < sMin[i] || x > sMax[i]) return false;
                    float z = (x - mean[i]) / std[i];
                    zSqSum += z * z;
                }
            }
            else
            {
                for (int i = 0; i < _inDim; i++)
                {
                    float x = rawInput[i];
                    if (!float.IsFinite(x)) return false;
                    float z = (x - mean[i]) / std[i];
                    zSqSum += z * z;
                }
            }
            return !_checkMahalanobis || zSqSum <= _maxZSqSum;
        }

        /// <summary>
        /// Single-pass standardization + support inspection (zero GC).
        /// Returns false ONLY if any raw feature is non-finite or shape is invalid; outputs <paramref name="inSupport"/>
        /// matching <see cref="IsWithinSupport"/> identically while filling clamped standardized features into <paramref name="normDst"/>.
        /// </summary>
        internal bool StandardizeAndInspectSupport(float[] rawInput, float[] normDst, out bool inSupport)
        {
            inSupport = false;
            if (!IsValid || rawInput == null || normDst == null || rawInput.Length != _inDim || normDst.Length < _inDim)
                return false;

            bool boundsOk = true;
            float zSqSum = 0f;
            float[] mean = _featureMean;
            float[] std = _clampedStd;
            if (_hasBounds)
            {
                float[] sMin = _supportMin;
                float[] sMax = _supportMax;
                for (int i = 0; i < _inDim; i++)
                {
                    float x = rawInput[i];
                    if (!float.IsFinite(x)) return false;
                    if (x < sMin[i] || x > sMax[i]) boundsOk = false;
                    float z = (x - mean[i]) / std[i];
                    zSqSum += z * z;
                    normDst[i] = z < -8f ? -8f : (z > 8f ? 8f : z);
                }
            }
            else
            {
                for (int i = 0; i < _inDim; i++)
                {
                    float x = rawInput[i];
                    if (!float.IsFinite(x)) return false;
                    float z = (x - mean[i]) / std[i];
                    zSqSum += z * z;
                    normDst[i] = z < -8f ? -8f : (z > 8f ? 8f : z);
                }
            }

            inSupport = boundsOk && (!_checkMahalanobis || zSqSum <= _maxZSqSum);
            return true;
        }

        /// <summary>Single-pass finite check + clamped standardization (shared across ensemble members, zero GC).</summary>
        internal bool StandardizeOnly(float[] rawInput, float[] normDst)
        {
            if (!IsValid || rawInput == null || normDst == null || rawInput.Length != _inDim || normDst.Length < _inDim)
                return false;

            float[] mean = _featureMean;
            float[] std = _clampedStd;
            for (int i = 0; i < _inDim; i++)
            {
                float x = rawInput[i];
                if (!float.IsFinite(x)) return false;
                float z = (x - mean[i]) / std[i];
                normDst[i] = z < -8f ? -8f : (z > 8f ? 8f : z);
            }
            return true;
        }

        /// <summary>Runs standardized forward pass writing raw model outputs into <paramref name="output"/> (zero GC on main thread).</summary>
        public bool ForwardRaw(float[] rawInput, float[] output, out float latencyMs)
        {
            latencyMs = 0f;
            if (!IsValid || rawInput == null || output == null
                || rawInput.Length != _inDim || output.Length < _outDim)
                return false;

            long t0 = Stopwatch.GetTimestamp();
            NeuralScratchWorkspace ws = AcquireScratch();
            try
            {
                if (!StandardizeOnly(rawInput, ws.NormBuf)) return false;
                if (!ForwardNormalized(rawInput, ws.NormBuf, output, ws)) return false;
            }
            finally
            {
                ReleaseScratch(ws);
            }

            LastLatencyMs = (Stopwatch.GetTimestamp() - t0) * TicksToMs;
            latencyMs = (float)LastLatencyMs;
            return true;
        }

        /// <summary>
        /// Executes the network body using pre-standardized <paramref name="normInput"/> and caller-supplied
        /// reusable <paramref name="ws"/> (zero GC, avoids repeating standardization &amp; timer overhead per ensemble member).
        /// </summary>
        internal bool ForwardNormalized(float[] rawInput, float[] normInput, float[] output, NeuralScratchWorkspace ws)
        {
            if (_isResSwiGLU)
            {
                ForwardResSwiGLU(rawInput, normInput, output, ws);
            }
            else
            {
                ForwardLegacyMlp(normInput, output, ws);
            }

            for (int i = 0; i < _outDim; i++)
                if (!float.IsFinite(output[i])) return false;

            return true;
        }

        private NeuralScratchWorkspace AcquireScratch()
        {
            if (Interlocked.CompareExchange(ref _scratchInUse, 1, 0) == 0)
                return _primaryScratch;
            // Only reached if two threads simultaneously run inference on the same network instance.
            return CreateWorkspace(includeNorm: true);
        }

        private void ReleaseScratch(NeuralScratchWorkspace ws)
        {
            if (ReferenceEquals(ws, _primaryScratch))
                Volatile.Write(ref _scratchInUse, 0);
        }

        private void ForwardResSwiGLU(float[] rawInput, float[] normInput, float[] output, NeuralScratchWorkspace ws)
        {
            ResSwiGLUSpec sp = _resSpec;
            int inDim = _inDim;
            int nFreq = _nFreq;
            int embDim = _embDim;
            float[] embBuf = ws.EmbBuf;

            // 1. Periodic/Fourier Numerical Embedding (PLR): [z, sin(2*pi*C*z), cos(2*pi*C*z)]
            for (int i = 0; i < inDim; i++) embBuf[i] = normInput[i];
            if (nFreq > 0)
            {
                int sinOff = inDim;
                int cosOff = inDim + inDim * nFreq;
                float[] freq = sp.plr_freq;
                for (int i = 0; i < inDim; i++)
                {
                    float zTwoPi = TwoPi * normInput[i];
                    int row = i * nFreq;
                    for (int k = 0; k < nFreq; k++)
                    {
                        float angle = zTwoPi * freq[row + k];
                        embBuf[sinOff + row + k] = Mathf.Sin(angle);
                        embBuf[cosOff + row + k] = Mathf.Cos(angle);
                    }
                }
            }

            // 2. Input projection: h = W_in * emb + b_in
            int hDim = _hDim;
            int ffDim = _ffDim;
            float[] h = ws.BufA;
            float[] hNorm = ws.BufB;
            float[] gateBuf = ws.GateBuf;
            LinearForward(embBuf, embDim, sp.in_weight, sp.in_bias, h, hDim);

            // 3. Pre-RMSNorm Residual SwiGLU blocks
            SwiGLUBlockSpec[] blocks = _blocks;
            if (blocks != null)
            {
                int hEnd4 = hDim - 3;
                int ffEnd4 = ffDim - 3;
                for (int bi = 0; bi < blocks.Length; bi++)
                {
                    SwiGLUBlockSpec blk = blocks[bi];
                    RmsNorm(h, blk.norm_weight, hNorm, hDim);

                    float[] wg = blk.w_gate, bg = blk.b_gate;
                    float[] wv = blk.w_val, bv = blk.b_val;
                    for (int o = 0; o < ffDim; o++)
                    {
                        float g0 = bg[o], g1 = 0f, g2 = 0f, g3 = 0f;
                        float v0 = bv[o], v1 = 0f, v2 = 0f, v3 = 0f;
                        int row = o * hDim;
                        int k = 0;
                        for (; k < hEnd4; k += 4)
                        {
                            int rk = row + k;
                            float x0 = hNorm[k], x1 = hNorm[k + 1], x2 = hNorm[k + 2], x3 = hNorm[k + 3];
                            g0 += wg[rk] * x0;
                            g1 += wg[rk + 1] * x1;
                            g2 += wg[rk + 2] * x2;
                            g3 += wg[rk + 3] * x3;
                            v0 += wv[rk] * x0;
                            v1 += wv[rk + 1] * x1;
                            v2 += wv[rk + 2] * x2;
                            v3 += wv[rk + 3] * x3;
                        }
                        float accG = (g0 + g1) + (g2 + g3);
                        float accV = (v0 + v1) + (v2 + v3);
                        for (; k < hDim; k++)
                        {
                            float xk = hNorm[k];
                            accG += wg[row + k] * xk;
                            accV += wv[row + k] * xk;
                        }
                        // SiLU(g) * v
                        gateBuf[o] = (accG / (1f + Mathf.Exp(-accG))) * accV;
                    }

                    // Residual add: h += W_out * gated + b_out
                    float[] wo = blk.w_out, bo = blk.b_out;
                    for (int o = 0; o < hDim; o++)
                    {
                        float s0 = bo[o], s1 = 0f, s2 = 0f, s3 = 0f;
                        int row = o * ffDim;
                        int k = 0;
                        for (; k < ffEnd4; k += 4)
                        {
                            int rk = row + k;
                            s0 += wo[rk] * gateBuf[k];
                            s1 += wo[rk + 1] * gateBuf[k + 1];
                            s2 += wo[rk + 2] * gateBuf[k + 2];
                            s3 += wo[rk + 3] * gateBuf[k + 3];
                        }
                        float acc = (s0 + s1) + (s2 + s3);
                        for (; k < ffDim; k++) acc += wo[row + k] * gateBuf[k];
                        h[o] += acc;
                    }
                }
            }

            // 4. Final RMSNorm + output head
            RmsNorm(h, sp.final_norm_weight, hNorm, hDim);
            int outDim = _outDim;
            LinearForward(hNorm, hDim, sp.head_weight, sp.head_bias, output, outDim);

            // 5. Domain-informed prior residual skip
            if (_skipPaceResidual)
            {
                int idx = _priorSkipIndex;
                float maskSum = 0f;
                int mEnd = Math.Min(10, rawInput.Length);
                for (int m = 5; m < mEnd; m++) maskSum += rawInput[m];
                float evGate = Mathf.Clamp01(maskSum);
                output[0] = rawInput[idx] + evGate * (output[0] * _targetStd + _targetMean);
            }
            else if (_skipTacticalLogStyle)
            {
                int idx = _priorSkipIndex;
                float pw = _priorSkipWeight;
                for (int c = 0; c < outDim; c++)
                {
                    float p = Mathf.Clamp(rawInput[idx + c], 1e-3f, 1f);
                    output[c] += pw * Mathf.Log(p);
                }
            }
        }

        private void ForwardLegacyMlp(float[] normInput, float[] output, NeuralScratchWorkspace ws)
        {
            float[] curIn = normInput;
            float[] curOut = ws.BufA;
            int inLen = _inDim;
            DenseLayerSpec[] layers = _legacyLayers;
            byte[] acts = _legacyAct;

            for (int li = 0; li < layers.Length; li++)
            {
                DenseLayerSpec layer = layers[li];
                int outLen = layer.out_dim;
                float[] w = layer.weights;
                float[] b = layer.bias;
                byte act = acts[li];
                int inEnd4 = inLen - 3;

                for (int o = 0; o < outLen; o++)
                {
                    float s0 = b[o], s1 = 0f, s2 = 0f, s3 = 0f;
                    int row = o * inLen;
                    int k = 0;
                    for (; k < inEnd4; k += 4)
                    {
                        int rk = row + k;
                        s0 += w[rk] * curIn[k];
                        s1 += w[rk + 1] * curIn[k + 1];
                        s2 += w[rk + 2] * curIn[k + 2];
                        s3 += w[rk + 3] * curIn[k + 3];
                    }
                    float acc = (s0 + s1) + (s2 + s3);
                    for (; k < inLen; k++) acc += w[row + k] * curIn[k];
                    if (act == ActRelu && acc < 0f) acc = 0f;
                    else if (act == ActTanh) acc = (float)Math.Tanh(acc);
                    curOut[o] = acc;
                }

                curIn = curOut;
                curOut = ReferenceEquals(curOut, ws.BufA) ? ws.BufB : ws.BufA;
                inLen = outLen;
            }

            for (int i = 0; i < _outDim; i++) output[i] = curIn[i];
        }

        private static void RmsNorm(float[] src, float[] weight, float[] dst, int len)
        {
            float s0 = 0f, s1 = 0f, s2 = 0f, s3 = 0f;
            int i = 0;
            int end4 = len - 3;
            for (; i < end4; i += 4)
            {
                float a = src[i], b = src[i + 1], c = src[i + 2], d = src[i + 3];
                s0 += a * a;
                s1 += b * b;
                s2 += c * c;
                s3 += d * d;
            }
            float sumSq = (s0 + s1) + (s2 + s3);
            for (; i < len; i++) sumSq += src[i] * src[i];
            float invRms = 1f / Mathf.Sqrt(sumSq / len + RmsNormEps);
            for (i = 0; i < len; i++) dst[i] = src[i] * invRms * weight[i];
        }

        private static void LinearForward(float[] src, int inLen, float[] w, float[] b, float[] dst, int outLen)
        {
            int end4 = inLen - 3;
            for (int o = 0; o < outLen; o++)
            {
                float s0 = b[o], s1 = 0f, s2 = 0f, s3 = 0f;
                int row = o * inLen;
                int k = 0;
                for (; k < end4; k += 4)
                {
                    int rk = row + k;
                    s0 += w[rk] * src[k];
                    s1 += w[rk + 1] * src[k + 1];
                    s2 += w[rk + 2] * src[k + 2];
                    s3 += w[rk + 3] * src[k + 3];
                }
                float acc = (s0 + s1) + (s2 + s3);
                for (; k < inLen; k++) acc += w[row + k] * src[k];
                dst[o] = acc;
            }
        }

        /// <summary>Forward pass + temperature-scaled numerically-stable softmax (single member).</summary>
        public bool ForwardSoftmax(float[] rawInput, float[] probs, out float latencyMs)
        {
            if (!ForwardRaw(rawInput, probs, out latencyMs)) return false;
            return ApplyTemperatureSoftmax(probs, _outDim, Manifest.temperature);
        }

        internal static bool ApplyTemperatureSoftmax(float[] logitsInPlace, int dim, float temperature)
        {
            float temp = Mathf.Max(0.05f, temperature);
            float maxLogit = float.NegativeInfinity;
            for (int i = 0; i < dim; i++)
            {
                float scaled = logitsInPlace[i] / temp;
                logitsInPlace[i] = scaled;
                if (scaled > maxLogit) maxLogit = scaled;
            }
            float sum = 0f;
            for (int i = 0; i < dim; i++)
            {
                float e = Mathf.Exp(logitsInPlace[i] - maxLogit);
                logitsInPlace[i] = e;
                sum += e;
            }
            if (sum <= 1e-8f || !float.IsFinite(sum)) return false;
            float invSum = 1f / sum;
            for (int i = 0; i < dim; i++) logitsInPlace[i] *= invSum;
            return true;
        }
    }

    /// <summary>
    /// Phase 4 SOTA Tactical Response Deep Ensemble: aggregates temperature-calibrated probability distributions
    /// across M members (works for both v1 1-member and v2 5-member ResSwiGLU ensembles) using a single shared
    /// L1-resident scratch workspace and one-pass input standardization (zero per-call GC, thread-safe),
    /// computing Jensen-Shannon epistemic divergence for smooth OOD blending and safe fallback.
    /// </summary>
    public sealed class TacticalResponseEnsembleModel
    {
        private sealed class EnsembleScratch
        {
            public readonly float[] NormBuf;
            public readonly float[] MemberOut;
            public readonly NeuralScratchWorkspace MemberWorkspace;

            public EnsembleScratch(int inDim, int outDim, int maxEmbDim, int maxHiddenBufLen, int maxGateDim)
            {
                NormBuf = new float[inDim];
                MemberOut = new float[outDim];
                MemberWorkspace = new NeuralScratchWorkspace(0, maxEmbDim, maxHiddenBufLen, maxGateDim);
            }
        }

        public ModelManifest Manifest { get; }
        public bool IsAvailable => _members != null && _members.Length > 0;
        public int MemberCount => _members != null ? _members.Length : 0;
        public float LastEpistemicJs { get; private set; }
        public float LastLatencyMs { get; private set; }

        private readonly NeuralMlpNetwork[] _members;
        private readonly int _inDim;
        private readonly int _outDim;
        private readonly float _temperature;
        private readonly int _maxEmbDim;
        private readonly int _maxHiddenBufLen;
        private readonly int _maxGateDim;
        private readonly EnsembleScratch _primaryScratch;
        private int _scratchInUse;

        public TacticalResponseEnsembleModel(ModelManifest manifest)
        {
            Manifest = manifest;
            if (manifest == null || manifest.members == null || manifest.members.Length == 0) return;
            var list = new List<NeuralMlpNetwork>(manifest.members.Length);
            int maxEmb = 0, maxHidden = 0, maxGate = 0;
            for (int i = 0; i < manifest.members.Length; i++)
            {
                var net = new NeuralMlpNetwork(manifest, i);
                if (net.IsValid)
                {
                    list.Add(net);
                    if (net.EmbDim > maxEmb) maxEmb = net.EmbDim;
                    if (net.HiddenBufLen > maxHidden) maxHidden = net.HiddenBufLen;
                    if (net.GateDim > maxGate) maxGate = net.GateDim;
                }
            }
            if (list.Count == 0) return;
            _members = list.ToArray();
            _inDim = manifest.input_dim;
            _outDim = manifest.output_dim;
            _temperature = manifest.temperature;
            _maxEmbDim = maxEmb;
            _maxHiddenBufLen = maxHidden;
            _maxGateDim = maxGate;
            _primaryScratch = new EnsembleScratch(_inDim, _outDim, _maxEmbDim, _maxHiddenBufLen, _maxGateDim);
        }

        public bool IsWithinSupport(float[] rawInput) =>
            IsAvailable && _members[0].IsWithinSupport(rawInput);

        /// <summary>
        /// Runs all ensemble members (standardizing inputs once across all M members, 0 GC), writes mean calibrated
        /// probabilities into <paramref name="probs"/>, and outputs Jensen-Shannon epistemic divergence and CPU latency.
        /// </summary>
        public bool Predict(float[] rawInput, float[] probs, out float epistemicJs, out float latencyMs) =>
            PredictCore(rawInput, probs, requireSupport: false, out epistemicJs, out latencyMs);

        /// <summary>
        /// Fused single-pass support validation + standardization + M-member ensemble inference (0 GC).
        /// Returns false immediately if inputs are non-finite or outside calibrated support bounds / RMS z-norm.
        /// </summary>
        public bool PredictIfSupported(float[] rawInput, float[] probs, out float epistemicJs, out float latencyMs) =>
            PredictCore(rawInput, probs, requireSupport: true, out epistemicJs, out latencyMs);

        private bool PredictCore(float[] rawInput, float[] probs, bool requireSupport, out float epistemicJs, out float latencyMs)
        {
            epistemicJs = 1f;
            latencyMs = 0f;
            if (!IsAvailable || rawInput == null || probs == null || rawInput.Length != _inDim || probs.Length < _outDim)
                return false;

            long t0 = Stopwatch.GetTimestamp();
            EnsembleScratch sc = AcquireScratch();
            try
            {
                if (requireSupport)
                {
                    if (!_members[0].StandardizeAndInspectSupport(rawInput, sc.NormBuf, out bool inSupport) || !inSupport)
                        return false;
                }
                else
                {
                    if (!_members[0].StandardizeOnly(rawInput, sc.NormBuf))
                        return false;
                }

                int dim = _outDim;
                for (int c = 0; c < dim; c++) probs[c] = 0f;

                float memberEntropySum = 0f;
                int mCount = _members.Length;
                float[] mOut = sc.MemberOut;
                float[] normBuf = sc.NormBuf;
                NeuralScratchWorkspace mWs = sc.MemberWorkspace;

                for (int m = 0; m < mCount; m++)
                {
                    if (!_members[m].ForwardNormalized(rawInput, normBuf, mOut, mWs)) return false;
                    if (!NeuralMlpNetwork.ApplyTemperatureSoftmax(mOut, dim, _temperature)) return false;

                    float hM = 0f;
                    for (int c = 0; c < dim; c++)
                    {
                        float p = mOut[c];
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
                latencyMs = (float)((Stopwatch.GetTimestamp() - t0) * NeuralMlpNetwork.TicksToMs);
                LastEpistemicJs = epistemicJs;
                LastLatencyMs = latencyMs;
                return true;
            }
            finally
            {
                ReleaseScratch(sc);
            }
        }

        private EnsembleScratch AcquireScratch()
        {
            if (Interlocked.CompareExchange(ref _scratchInUse, 1, 0) == 0)
                return _primaryScratch;
            return new EnsembleScratch(_inDim, _outDim, _maxEmbDim, _maxHiddenBufLen, _maxGateDim);
        }

        private void ReleaseScratch(EnsembleScratch sc)
        {
            if (ReferenceEquals(sc, _primaryScratch))
                Volatile.Write(ref _scratchInUse, 0);
        }
    }

    /// <summary>
    /// M01 PlayerPacePredictor ensemble (v1 MLP or v2 5-member SOTA ResSwiGLU ensemble):
    /// predicts normalized clean player lap pace (ratio to track reference time), calibrated heteroscedastic variance,
    /// and epistemic disagreement across ensemble members using a zero-GC shared scratch workspace.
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

        private sealed class PaceScratch
        {
            public readonly float[] NormBuf;
            public readonly float[] OutScratch;
            public readonly float[] MemberMeans;
            public readonly NeuralScratchWorkspace MemberWorkspace;

            public PaceScratch(int inDim, int memberCount, int maxEmbDim, int maxHiddenBufLen, int maxGateDim)
            {
                NormBuf = new float[inDim];
                OutScratch = new float[2];
                MemberMeans = new float[memberCount];
                MemberWorkspace = new NeuralScratchWorkspace(0, maxEmbDim, maxHiddenBufLen, maxGateDim);
            }
        }

        public ModelManifest Manifest { get; }
        public bool IsAvailable => _members != null && _members.Length > 0;
        public int MemberCount => _members != null ? _members.Length : 0;

        private readonly NeuralMlpNetwork[] _members;
        private readonly bool _isV2DirectMean;
        private readonly float _varianceScale;
        private readonly int _inDim;
        private readonly int _maxEmbDim;
        private readonly int _maxHiddenBufLen;
        private readonly int _maxGateDim;
        private readonly PaceScratch _primaryScratch;
        private int _scratchInUse;

        public PlayerPaceEnsembleModel(ModelManifest manifest)
        {
            Manifest = manifest;
            if (manifest == null || manifest.members == null || manifest.members.Length == 0) return;
            var list = new List<NeuralMlpNetwork>(manifest.members.Length);
            int maxEmb = 0, maxHidden = 0, maxGate = 0;
            for (int i = 0; i < manifest.members.Length; i++)
            {
                var net = new NeuralMlpNetwork(manifest, i);
                if (net.IsValid)
                {
                    list.Add(net);
                    if (net.EmbDim > maxEmb) maxEmb = net.EmbDim;
                    if (net.HiddenBufLen > maxHidden) maxHidden = net.HiddenBufLen;
                    if (net.GateDim > maxGate) maxGate = net.GateDim;
                }
            }
            if (list.Count == 0) return;
            _members = list.ToArray();
            _inDim = manifest.input_dim;
            _maxEmbDim = maxEmb;
            _maxHiddenBufLen = maxHidden;
            _maxGateDim = maxGate;
            _isV2DirectMean = manifest.schema_version >= 2
                           && string.Equals(manifest.prior_skip_mode, "pace_rolling_residual", StringComparison.OrdinalIgnoreCase);
            _varianceScale = manifest.variance_scale > 0f ? manifest.variance_scale : 1f;
            _primaryScratch = new PaceScratch(_inDim, _members.Length, _maxEmbDim, _maxHiddenBufLen, _maxGateDim);
        }

        public Prediction Predict(float[] features)
        {
            var pred = new Prediction { Valid = false, InSupport = false, TotalStd = 0.25f };
            if (!IsAvailable || features == null || features.Length != _inDim) return pred;

            long t0 = Stopwatch.GetTimestamp();
            PaceScratch sc = AcquireScratch();
            try
            {
                if (!_members[0].StandardizeAndInspectSupport(features, sc.NormBuf, out bool inSupport))
                    return pred;

                float meanSum = 0f;
                float aleatoricSum = 0f;
                float[] outScratch = sc.OutScratch;
                float[] memberMeans = sc.MemberMeans;
                float[] normBuf = sc.NormBuf;
                NeuralScratchWorkspace mWs = sc.MemberWorkspace;
                int mCount = _members.Length;

                for (int i = 0; i < mCount; i++)
                {
                    if (!_members[i].ForwardNormalized(features, normBuf, outScratch, mWs)) return pred;

                    float mean = _isV2DirectMean
                        ? outScratch[0]
                        : outScratch[0] * Manifest.target_std + Manifest.target_mean;
                    float logVar = Mathf.Clamp(outScratch[1], -9f, -1f);
                    float var = Mathf.Exp(logVar);
                    if (!float.IsFinite(mean) || !float.IsFinite(var)) return pred;

                    memberMeans[i] = mean;
                    meanSum += mean;
                    aleatoricSum += var;
                }

                float invM = 1f / mCount;
                float ensMean = meanSum * invM;
                float aleatoric = aleatoricSum * invM;
                float epistemic = 0f;
                for (int i = 0; i < mCount; i++)
                {
                    float d = memberMeans[i] - ensMean;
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
                pred.LatencyMs = (float)((Stopwatch.GetTimestamp() - t0) * NeuralMlpNetwork.TicksToMs);
                return pred;
            }
            finally
            {
                ReleaseScratch(sc);
            }
        }

        private PaceScratch AcquireScratch()
        {
            if (Interlocked.CompareExchange(ref _scratchInUse, 1, 0) == 0)
                return _primaryScratch;
            return new PaceScratch(_inDim, _members.Length, _maxEmbDim, _maxHiddenBufLen, _maxGateDim);
        }

        private void ReleaseScratch(PaceScratch sc)
        {
            if (ReferenceEquals(sc, _primaryScratch))
                Volatile.Write(ref _scratchInUse, 0);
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
