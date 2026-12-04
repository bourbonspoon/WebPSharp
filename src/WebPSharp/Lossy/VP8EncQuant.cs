// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/quant_enc.c (quantization, trellis, mode decisions) and src/dsp/quant.h.

using System;
using static WebPSharp.Lossy.VP8EncDsp;
using static WebPSharp.Lossy.VP8EncTables;

namespace WebPSharp.Lossy
{
    internal sealed partial class VP8Encoder
    {
        const int DO_TRELLIS_I4 = 1;
        const int DO_TRELLIS_I16 = 1;  // not a huge gain, but ok at low bitrate.
        const int DO_TRELLIS_UV = 0;   // disable trellis for UV. Risky. Not worth.

        const int MID_ALPHA = 64;      // neutral value for susceptibility
        const int MIN_ALPHA = 30;      // lowest usable value for susceptibility
        const int MAX_ALPHA_Q = 100;   // higher meaningful value for susceptibility (MAX_ALPHA in quant_enc.c)

        const double SNS_TO_DQ = 0.9;  // Scaling constant between the sns value and the QP

        const int FLATNESS_LIMIT_I16 = 0;  // I16 mode (special case)
        const int FLATNESS_LIMIT_I4 = 3;   // I4 mode
        const int FLATNESS_LIMIT_UV = 2;   // UV mode
        const int FLATNESS_PENALTY = 140;  // roughly ~1bit per block

        static long MULT_8B(int a, int b) => (a * b + 128) >> 8;

        const int RD_DISTO_MULT = 256;  // distortion multiplier (equivalent of lambda)

        static readonly byte[] kZigzag = { 0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15 };
        static readonly int[] VP8Scan = VP8EncDsp.VP8DspScan;  // first 16 entries are the luma ones

        //------------------------------------------------------------------------------
        // Initialize quantization parameters in VP8Matrix

        const int SHARPEN_BITS = 11;  // number of descaling bits for sharpening bias

        // Returns the average quantizer
        static int ExpandMatrix(VP8Matrix m, int type)
        {
            int i, sum;
            for (i = 0; i < 2; ++i)
            {
                int is_ac_coeff = (i > 0) ? 1 : 0;
                int bias = kBiasMatrices[type * 2 + is_ac_coeff];
                m.iq[i] = (ushort)((1 << QFIX) / m.q[i]);
                m.bias[i] = (uint)(bias << 9);  // BIAS(bias)
                // zthresh is the exact value such that QUANTDIV(coeff, iQ, B) is:
                //   * zero if coeff <= zthresh
                //   * non-zero if coeff > zthresh
                m.zthresh[i] = ((uint)((1 << QFIX) - 1) - m.bias[i]) / m.iq[i];
            }
            for (i = 2; i < 16; ++i)
            {
                m.q[i] = m.q[1];
                m.iq[i] = m.iq[1];
                m.bias[i] = m.bias[1];
                m.zthresh[i] = m.zthresh[1];
            }
            for (sum = 0, i = 0; i < 16; ++i)
            {
                if (type == 0)
                {  // we only use sharpening for AC luma coeffs
                    m.sharpen[i] = (ushort)((kFreqSharpening[i] * m.q[i]) >> SHARPEN_BITS);
                }
                else
                {
                    m.sharpen[i] = 0;
                }
                sum += m.q[i];
            }
            return (sum + 8) >> 4;
        }

        static void CheckLambdaValue(ref int v) { if (v < 1) v = 1; }

        void SetupMatrices()
        {
            int tlambda_scale = (method >= 4) ? config.SnsStrength : 0;
            int num_segments = segment_num_segments;
            for (int i = 0; i < num_segments; ++i)
            {
                VP8SegmentInfo m = dqm[i];
                int q = m.quant;
                int q_i4, q_i16, q_uv;
                m.y1.q[0] = VP8Tables.kDcTable[clip(q + dq_y1_dc, 0, 127)];
                m.y1.q[1] = VP8Tables.kAcTable[clip(q, 0, 127)];

                m.y2.q[0] = (ushort)(VP8Tables.kDcTable[clip(q + dq_y2_dc, 0, 127)] * 2);
                // For all x in [0..284], x*155/100 is bitwise equal to (x*101581) >> 16.
                // The smallest precision for that is '(x*6349) >> 12' but 16 is a good
                // word size.
                m.y2.q[1] = kAcTable2[clip(q + dq_y2_ac, 0, 127)];

                m.uv.q[0] = VP8Tables.kDcTable[clip(q + dq_uv_dc, 0, 117)];
                m.uv.q[1] = VP8Tables.kAcTable[clip(q + dq_uv_ac, 0, 127)];

                q_i4 = ExpandMatrix(m.y1, 0);
                q_i16 = ExpandMatrix(m.y2, 1);
                q_uv = ExpandMatrix(m.uv, 2);

                m.lambda_i4 = (3 * q_i4 * q_i4) >> 7;
                m.lambda_i16 = (3 * q_i16 * q_i16);
                m.lambda_uv = (3 * q_uv * q_uv) >> 6;
                m.lambda_mode = (1 * q_i4 * q_i4) >> 7;
                m.lambda_trellis_i4 = (7 * q_i4 * q_i4) >> 3;
                m.lambda_trellis_i16 = (q_i16 * q_i16) >> 2;
                m.lambda_trellis_uv = (q_uv * q_uv) << 1;
                m.tlambda = (tlambda_scale * q_i4) >> 5;

                // none of these constants should be < 1
                CheckLambdaValue(ref m.lambda_i4);
                CheckLambdaValue(ref m.lambda_i16);
                CheckLambdaValue(ref m.lambda_uv);
                CheckLambdaValue(ref m.lambda_mode);
                CheckLambdaValue(ref m.lambda_trellis_i4);
                CheckLambdaValue(ref m.lambda_trellis_i16);
                CheckLambdaValue(ref m.lambda_trellis_uv);
                CheckLambdaValue(ref m.tlambda);

                m.min_disto = 20 * m.y1.q[0];  // quantization-aware min disto
                m.max_edge = 0;

                m.i4_penalty = 1000 * q_i4 * q_i4;
            }
        }

        //------------------------------------------------------------------------------
        // Initialize filtering parameters

        // Very small filter-strength values have close to no visual effect. So we can
        // save a little decoding-CPU by turning filtering off for these.
        const int FSTRENGTH_CUTOFF = 2;

        void SetupFilterStrength()
        {
            int level0 = 5 * config.FilterStrength;
            for (int i = 0; i < NUM_MB_SEGMENTS; ++i)
            {
                VP8SegmentInfo m = dqm[i];
                // We focus on the quantization of AC coeffs.
                int qstep = VP8Tables.kAcTable[clip(m.quant, 0, 127)] >> 2;
                int base_strength = VP8FilterStrengthFromDelta(filter_sharpness, qstep);
                // Segments with lower complexity ('beta') will be less filtered.
                int f = base_strength * level0 / (256 + m.beta);
                m.fstrength = (f < FSTRENGTH_CUTOFF) ? 0 : (f > 63) ? 63 : f;
            }
            // We record the initial strength (mainly for the case of 1-segment only).
            filter_level = dqm[0].fstrength;
            filter_simple = (config.FilterType == 0) ? 1 : 0;
            filter_sharpness = config.FilterSharpness;
        }

        //------------------------------------------------------------------------------

        // Note: if you change the values below, remember that the max range
        // allowed by the syntax for DQ_UV is [-16,16].
        const int MAX_DQ_UV = 6;
        const int MIN_DQ_UV = -4;

        // We want to emulate jpeg-like behaviour where the expected "good" quality
        // is around q=75. Internally, our "good" middle is around c=50. So we
        // map accordingly using linear piece-wise function
        static double QualityToCompression(double c)
        {
            double linear_c = (c < 0.75) ? c * (2.0 / 3.0) : 2.0 * c - 1.0;
            // The file size roughly scales as pow(quantizer, 3.). Actually, the
            // exponent is somewhere between 2.8 and 3.2, but we're mostly interested
            // in the mid-quant range. So we scale the compressibility inversely to
            // this power-law: quant ~= compression ^ 1/3. This law holds well for
            // low quant. Finer modeling for high-quant would make use of kAcTable[]
            // more explicitly.
            double v = Math.Pow(linear_c, 1 / 3.0);
            return v;
        }

        static double QualityToJPEGCompression(double c, double alpha)
        {
            // We map the complexity 'alpha' and quality setting 'c' to a compression
            // exponent empirically matched to the compression curve of libjpeg6b.
            // On average, the WebP output size will be roughly similar to that of a
            // JPEG file compressed with same quality factor.
            const double amin = 0.30;
            const double amax = 0.85;
            const double exp_min = 0.4;
            const double exp_max = 0.9;
            const double slope = (exp_min - exp_max) / (amax - amin);
            // Linearly interpolate 'expn' from exp_min to exp_max
            // in the [amin, amax] range.
            double expn = (alpha > amax)   ? exp_min
                        : (alpha < amin) ? exp_max
                                         : exp_max + slope * (alpha - amin);
            double v = Math.Pow(c, expn);
            return v;
        }

        static bool SegmentsAreEquivalent(VP8SegmentInfo S1, VP8SegmentInfo S2) =>
            (S1.quant == S2.quant) && (S1.fstrength == S2.fstrength);

        void SimplifySegments()
        {
            Span<int> map = stackalloc int[NUM_MB_SEGMENTS];
            map[0] = 0; map[1] = 1; map[2] = 2; map[3] = 3;
            // 'num_segments' is previously validated and <= NUM_MB_SEGMENTS, but an
            // explicit check is needed to avoid a spurious warning about 'i' exceeding
            // array bounds of 'dqm' with some compilers (noticed with gcc-4.9).
            int num_segments = (segment_num_segments < NUM_MB_SEGMENTS) ? segment_num_segments : NUM_MB_SEGMENTS;
            int num_final_segments = 1;
            int s1, s2;
            for (s1 = 1; s1 < num_segments; ++s1)
            {  // find similar segments
                VP8SegmentInfo S1 = dqm[s1];
                bool found = false;
                // check if we already have similar segment
                for (s2 = 0; s2 < num_final_segments; ++s2)
                {
                    VP8SegmentInfo S2 = dqm[s2];
                    if (SegmentsAreEquivalent(S1, S2))
                    {
                        found = true;
                        break;
                    }
                }
                map[s1] = s2;
                if (!found)
                {
                    if (num_final_segments != s1)
                    {
                        dqm[num_final_segments].CopyFrom(dqm[s1]);
                    }
                    ++num_final_segments;
                }
            }
            if (num_final_segments < num_segments)
            {  // Remap
                int i = mb_w * mb_h;
                while (i-- > 0) mb_info[i].segment = (byte)map[mb_info[i].segment];
                segment_num_segments = num_final_segments;
                // Replicate the trailing segment infos (it's mostly cosmetics)
                for (i = num_final_segments; i < num_segments; ++i)
                {
                    dqm[i].CopyFrom(dqm[num_final_segments - 1]);
                }
            }
        }

        void VP8SetSegmentParams(float quality)
        {
            int dq_uv_ac_, dq_uv_dc_;
            int num_segments = segment_num_segments;
            double amp = SNS_TO_DQ * config.SnsStrength / 100.0 / 128.0;
            double Q = quality / 100.0;
            double c_base = config.EmulateJpegSize ? QualityToJPEGCompression(Q, alpha / 255.0)
                                                   : QualityToCompression(Q);
            for (int i = 0; i < num_segments; ++i)
            {
                // We modulate the base coefficient to accommodate for the quantization
                // susceptibility and allow denser segments to be quantized more.
                double expn = 1.0 - amp * dqm[i].alpha;
                double c = Math.Pow(c_base, expn);
                int q = (int)(127.0 * (1.0 - c));
                dqm[i].quant = clip(q, 0, 127);
            }

            // purely indicative in the bitstream (except for the 1-segment case)
            base_quant = dqm[0].quant;

            // fill-in values for the unused segments (required by the syntax)
            for (int i = num_segments; i < NUM_MB_SEGMENTS; ++i)
            {
                dqm[i].quant = base_quant;
            }

            // uv_alpha is normally spread around ~60. The useful range is
            // typically ~30 (quite bad) to ~100 (ok to decimate UV more).
            // We map it to the safe maximal range of MAX/MIN_DQ_UV for dq_uv.
            dq_uv_ac_ = (uv_alpha - MID_ALPHA) * (MAX_DQ_UV - MIN_DQ_UV) / (MAX_ALPHA_Q - MIN_ALPHA);
            // we rescale by the user-defined strength of adaptation
            dq_uv_ac_ = dq_uv_ac_ * config.SnsStrength / 100;
            // and make it safe.
            dq_uv_ac_ = clip(dq_uv_ac_, MIN_DQ_UV, MAX_DQ_UV);
            // We also boost the dc-uv-quant a little, based on sns-strength, since
            // U/V channels are quite more reactive to high quants (flat DC-blocks
            // tend to appear, and are unpleasant).
            dq_uv_dc_ = -4 * config.SnsStrength / 100;
            dq_uv_dc_ = clip(dq_uv_dc_, -15, 15);  // 4bit-signed max allowed

            dq_y1_dc = 0;  // TODO(skal): dq-lum
            dq_y2_dc = 0;
            dq_y2_ac = 0;
            dq_uv_dc = dq_uv_dc_;
            dq_uv_ac = dq_uv_ac_;

            SetupFilterStrength();  // initialize segments' filtering, eventually

            if (num_segments > 1) SimplifySegments();

            SetupMatrices();  // finalize quantization matrices
        }

        //------------------------------------------------------------------------------
        // Form the predictions in cache

        // Must be ordered using {DC_PRED, TM_PRED, V_PRED, H_PRED} as index
        void VP8MakeLuma16Preds(VP8EncIterator it)
        {
            int l = it.x != 0 ? VP8EncIterator.y_left : -1;
            int t = it.y != 0 ? it.y_top : -1;
            EncPredLuma16(it.yuv, it.yuv_p, it.left, l, it.topBuf, t);
        }

        void VP8MakeChroma8Preds(VP8EncIterator it)
        {
            int l = it.x != 0 ? VP8EncIterator.u_left : -1;
            int t = it.y != 0 ? it.uv_top : -1;
            EncPredChroma8(it.yuv, it.yuv_p, it.left, l, it.topBuf, t);
        }

        // Form all the ten Intra4x4 predictions in the 'yuv_p' cache
        // for the 4x4 block it->i4
        static void MakeIntra4Preds(VP8EncIterator it)
        {
            EncPredLuma4(it.yuv, it.yuv_p, it.i4_boundary, it.i4_top);
        }

        //------------------------------------------------------------------------------
        // Distortion measurement

        static void InitScore(VP8ModeScore rd)
        {
            rd.D = 0;
            rd.SD = 0;
            rd.R = 0;
            rd.H = 0;
            rd.nz = 0;
            rd.score = MAX_COST;
        }

        static void CopyScore(VP8ModeScore dst, VP8ModeScore src)
        {
            dst.D = src.D;
            dst.SD = src.SD;
            dst.R = src.R;
            dst.H = src.H;
            dst.nz = src.nz;  // note that nz is not accumulated, but just copied.
            dst.score = src.score;
        }

        static void AddScore(VP8ModeScore dst, VP8ModeScore src)
        {
            dst.D += src.D;
            dst.SD += src.SD;
            dst.R += src.R;
            dst.H += src.H;
            dst.nz |= src.nz;  // here, new nz bits are accumulated.
            dst.score += src.score;
        }

        //------------------------------------------------------------------------------
        // Performs trellis-optimized quantization.

        // Trellis node: prev (best previous node), sign, level -> scratch.nodePrev/nodeSign/nodeLevel[n * 2 + m]
        // Score state: score (partial RD score), costs (shortcut to cost tables) -> scratch.ssScore/ssCosts

        const int MIN_DELTA = 0;  // how much lower level to try
        const int MAX_DELTA = 1;  // how much higher
        const int NUM_NODES = MIN_DELTA + 1 + MAX_DELTA;

        static void SetRDScore(int lambda, VP8ModeScore rd)
        {
            rd.score = (rd.R + rd.H) * lambda + RD_DISTO_MULT * (rd.D + rd.SD);
        }

        static long RDScoreTrellis(int lambda, long rate, long distortion) =>
            rate * lambda + RD_DISTO_MULT * distortion;

        // Coefficient type.
        const int TYPE_I16_AC = 0, TYPE_I16_DC = 1, TYPE_CHROMA_A = 2, TYPE_I4_AC = 3;

        int TrellisQuantizeBlock(short[] input, int i0, short[] output, int o0, int ctx0, int coeff_type, VP8Matrix mtx, int lambda)
        {
            int probas = coeff_type * PROBA_TYPE_SIZE;
            int costs = coeff_type * 16 * NUM_CTX;
            int first = (coeff_type == TYPE_I16_AC) ? 1 : 0;
            sbyte[] nodePrev = scratch.nodePrev, nodeSign = scratch.nodeSign;
            short[] nodeLevel = scratch.nodeLevel;
            long[] ssScore = scratch.ssScore;
            int[] ssCosts = scratch.ssCosts;
            int ss_cur = 0;               // &SCORE_STATE(0, MIN_DELTA)
            int ss_prev = NUM_NODES;      // &SCORE_STATE(1, MIN_DELTA)
            int best_path0 = -1, best_path1 = -1, best_path2 = -1;  // store best-last/best-level/best-previous
            long best_score;
            int n, m, p, last;

            {
                long cost;
                int thresh = mtx.q[1] * mtx.q[1] / 4;
                int last_proba = proba_coeffs[probas + (VP8EncBands[first] * NUM_CTX + ctx0) * NUM_PROBAS + 0];

                // compute the position of the last interesting coefficient
                last = first - 1;
                for (n = 15; n >= first; --n)
                {
                    int j = kZigzag[n];
                    int err = input[i0 + j] * input[i0 + j];
                    if (err > thresh)
                    {
                        last = n;
                        break;
                    }
                }
                // we don't need to go inspect up to n = 16 coeffs. We can just go up
                // to last + 1 (inclusive) without losing much.
                if (last < 15) ++last;

                // compute 'skip' score. This is the max score one can do.
                cost = VP8BitCost(0, last_proba);
                best_score = RDScoreTrellis(lambda, cost, 0);

                // initialize source node.
                for (m = -MIN_DELTA; m <= MAX_DELTA; ++m)
                {
                    long rate = (ctx0 == 0) ? VP8BitCost(1, last_proba) : 0;
                    ssScore[ss_cur + m] = RDScoreTrellis(lambda, rate, 0);
                    ssCosts[ss_cur + m] = Costs(costs, first, ctx0);
                }
            }

            // traverse trellis.
            for (n = first; n <= last; ++n)
            {
                int j = kZigzag[n];
                uint Q = mtx.q[j];
                uint iQ = mtx.iq[j];
                const uint B = 0x00 << 9;  // BIAS(0x00): neutral bias
                // note: it's important to take sign of the _original_ coeff,
                // so we don't have to consider level < 0 afterward.
                int sign = input[i0 + j] < 0 ? 1 : 0;
                int coeff0 = (sign != 0 ? -input[i0 + j] : input[i0 + j]) + mtx.sharpen[j];
                int level0 = QUANTDIV((uint)coeff0, iQ, B);
                int thresh_level = QUANTDIV((uint)coeff0, iQ, 0x80 << 9);
                if (thresh_level > MAX_LEVEL) thresh_level = MAX_LEVEL;
                if (level0 > MAX_LEVEL) level0 = MAX_LEVEL;

                {  // Swap current and previous score states
                    int tmp = ss_cur;
                    ss_cur = ss_prev;
                    ss_prev = tmp;
                }

                // test all alternate level values around level0.
                for (m = -MIN_DELTA; m <= MAX_DELTA; ++m)
                {
                    int cur = n * NUM_NODES + m + MIN_DELTA;
                    int level = level0 + m;
                    int ctx = (level > 2) ? 2 : level;
                    int band = VP8EncBands[n + 1];
                    long base_score;
                    long best_cur_score;
                    int best_prev;
                    long cost, score;

                    ssCosts[ss_cur + m] = (n + 1 < 16) ? Costs(costs, n + 1, ctx) : -1;
                    if (level < 0 || level > thresh_level)
                    {
                        ssScore[ss_cur + m] = MAX_COST;
                        // Node is dead.
                        continue;
                    }

                    {
                        // Compute delta_error = how much coding this level will
                        // subtract to max_error as distortion.
                        // Here, distortion = sum of (|coeff_i| - level_i * Q_i)^2
                        int new_error = coeff0 - level * (int)Q;
                        int delta_error = kWeightTrellis[j] * (new_error * new_error - coeff0 * coeff0);
                        base_score = RDScoreTrellis(lambda, 0, delta_error);
                    }

                    // Inspect all possible non-dead predecessors. Retain only the best one.
                    // The base_score is added to all scores so it is only added for the final
                    // value after the loop.
                    cost = VP8LevelCost(ssCosts[ss_prev + -MIN_DELTA], level);
                    best_cur_score = ssScore[ss_prev + -MIN_DELTA] + RDScoreTrellis(lambda, cost, 0);
                    best_prev = -MIN_DELTA;
                    for (p = -MIN_DELTA + 1; p <= MAX_DELTA; ++p)
                    {
                        // Dead nodes (with ss_prev[p].score >= MAX_COST) are automatically
                        // eliminated since their score can't be better than the current best.
                        cost = VP8LevelCost(ssCosts[ss_prev + p], level);
                        // Examine node assuming it's a non-terminal one.
                        score = ssScore[ss_prev + p] + RDScoreTrellis(lambda, cost, 0);
                        if (score < best_cur_score)
                        {
                            best_cur_score = score;
                            best_prev = p;
                        }
                    }
                    best_cur_score += base_score;
                    // Store best finding in current node.
                    nodeSign[cur] = (sbyte)sign;
                    nodeLevel[cur] = (short)level;
                    nodePrev[cur] = (sbyte)best_prev;
                    ssScore[ss_cur + m] = best_cur_score;

                    // Now, record best terminal node (and thus best entry in the graph).
                    if (level != 0 && best_cur_score < best_score)
                    {
                        long last_pos_cost = (n < 15) ? VP8BitCost(0, proba_coeffs[probas + (band * NUM_CTX + ctx) * NUM_PROBAS + 0]) : 0;
                        long last_pos_score = RDScoreTrellis(lambda, last_pos_cost, 0);
                        score = best_cur_score + last_pos_score;
                        if (score < best_score)
                        {
                            best_score = score;
                            best_path0 = n;          // best eob position
                            best_path1 = m;          // best node index
                            best_path2 = best_prev;  // best predecessor
                        }
                    }
                }
            }

            // Fresh start
            // Beware! We must preserve in[0]/out[0] value for TYPE_I16_AC case.
            if (coeff_type == TYPE_I16_AC)
            {
                Array.Clear(input, i0 + 1, 15);
                Array.Clear(output, o0 + 1, 15);
            }
            else
            {
                Array.Clear(input, i0, 16);
                Array.Clear(output, o0, 16);
            }
            if (best_path0 == -1)
            {
                return 0;  // skip!
            }

            {
                // Unwind the best path.
                // Note: best-prev on terminal node is not necessarily equal to the
                // best_prev for non-terminal. So we patch best_path[2] in.
                int nzv = 0;
                int best_node = best_path1;
                n = best_path0;
                nodePrev[n * NUM_NODES + best_node + MIN_DELTA] = (sbyte)best_path2;  // force best-prev for terminal

                for (; n >= first; --n)
                {
                    int node = n * NUM_NODES + best_node + MIN_DELTA;
                    int j = kZigzag[n];
                    output[o0 + n] = (short)(nodeSign[node] != 0 ? -nodeLevel[node] : nodeLevel[node]);
                    nzv |= (nodeLevel[node] != 0) ? 1 : 0;  // only tested against 0
                    input[i0 + j] = (short)(output[o0 + n] * mtx.q[j]);
                    best_node = nodePrev[node];
                }
                return (nzv != 0) ? 1 : 0;
            }
        }

        //------------------------------------------------------------------------------
        // Performs: difference, transform, quantize, back-transform, add
        // all at once. Output is the reconstructed block in *yuv_out, and the
        // quantized levels in *levels.

        int ReconstructIntra16(VP8EncIterator it, VP8ModeScore rd, int yuv_out, int mode)
        {
            byte[] yuv = it.yuv;
            int refo = it.yuv_p + VP8I16ModeOffsets[mode];
            int src = it.yuv_in + Y_OFF_ENC;
            VP8SegmentInfo dq = dqm[mb_info[it.mb].segment];
            int nzv = 0;
            int n;
            short[] tmp = scratch.tmp256, dc_tmp = scratch.dc_tmp;

            for (n = 0; n < 16; n += 2)
            {
                FTransform2(yuv, src + VP8Scan[n], yuv, refo + VP8Scan[n], tmp, n * 16);
            }
            FTransformWHT(tmp, 0, dc_tmp, 0);
            nzv |= QuantizeBlock(dc_tmp, 0, rd.y_dc_levels, 0, dq.y2) << 24;

            if (DO_TRELLIS_I16 != 0 && it.do_trellis)
            {
                int x, y;
                it.VP8IteratorNzToBytes();
                for (y = 0, n = 0; y < 4; ++y)
                {
                    for (x = 0; x < 4; ++x, ++n)
                    {
                        int ctx = it.top_nz[x] + it.left_nz[y];
                        int non_zero = TrellisQuantizeBlock(tmp, n * 16, rd.y_ac_levels, n * 16, ctx, TYPE_I16_AC, dq.y1, dq.lambda_trellis_i16);
                        it.top_nz[x] = it.left_nz[y] = non_zero;
                        rd.y_ac_levels[n * 16] = 0;
                        nzv |= non_zero << n;
                    }
                }
            }
            else
            {
                for (n = 0; n < 16; n += 2)
                {
                    // Zero-out the first coeff, so that: a) nz is correct below, and
                    // b) finding 'last' non-zero coeffs in SetResidualCoeffs() is simplified.
                    tmp[n * 16] = tmp[(n + 1) * 16] = 0;
                    nzv |= Quantize2Blocks(tmp, n * 16, rd.y_ac_levels, n * 16, dq.y1) << n;
                }
            }

            // Transform back
            VP8Dsp.TransformWHT(dc_tmp, tmp, 0);
            for (n = 0; n < 16; n += 2)
            {
                ITransform(yuv, refo + VP8Scan[n], tmp, n * 16, yuv, yuv_out + VP8Scan[n], true);
            }

            return nzv;
        }

        int ReconstructIntra4(VP8EncIterator it, short[] levels, int lo, int src, int yuv_out, int mode)
        {
            byte[] yuv = it.yuv;
            int refo = it.yuv_p + VP8I4ModeOffsets[mode];
            VP8SegmentInfo dq = dqm[mb_info[it.mb].segment];
            int nzv;
            short[] tmp = scratch.tmp16;

            FTransform(yuv, src, yuv, refo, tmp, 0);
            if (DO_TRELLIS_I4 != 0 && it.do_trellis)
            {
                int x = it.i4 & 3, y = it.i4 >> 2;
                int ctx = it.top_nz[x] + it.left_nz[y];
                nzv = TrellisQuantizeBlock(tmp, 0, levels, lo, ctx, TYPE_I4_AC, dq.y1, dq.lambda_trellis_i4);
            }
            else
            {
                nzv = QuantizeBlock(tmp, 0, levels, lo, dq.y1);
            }
            ITransform(yuv, refo, tmp, 0, yuv, yuv_out, false);

            return nzv;
        }

        //------------------------------------------------------------------------------
        // DC-error diffusion

        // Diffusion weights. We under-correct a bit (15/16th of the error is actually
        // diffused) to avoid 'rainbow' chessboard pattern of blocks at q~=0.
        const int C1 = 7;  // fraction of error sent to the 4x4 block below
        const int C2 = 8;  // fraction of error sent to the 4x4 block on the right
        const int DSHIFT = 4;
        const int DSCALE = 1;  // storage descaling, needed to make the error fit int8_t

        // Quantize as usual, but also compute and return the quantization error.
        // Error is already divided by DSHIFT.
        static int QuantizeSingle(short[] v, int vo, VP8Matrix mtx)
        {
            int V = v[vo];
            bool sign = V < 0;
            if (sign) V = -V;
            if (V > (int)mtx.zthresh[0])
            {
                int qV = QUANTDIV((uint)V, mtx.iq[0], mtx.bias[0]) * mtx.q[0];
                int err = V - qV;
                v[vo] = (short)(sign ? -qV : qV);
                return (sign ? -err : err) >> DSCALE;
            }
            v[vo] = 0;
            return (sign ? -V : V) >> DSCALE;
        }

        static void CorrectDCValues(VP8EncIterator it, VP8Matrix mtx, short[] tmp, VP8ModeScore rd)
        {
            //         | top[0] | top[1]
            // --------+--------+---------
            // left[0] | tmp[0]   tmp[1]  <->   err0 err1
            // left[1] | tmp[2]   tmp[3]        err2 err3
            //
            // Final errors {err1,err2,err3} are preserved and later restored
            // as top[]/left[] on the next block.
            sbyte[] tderr = it.top_derr!;
            for (int ch = 0; ch <= 1; ++ch)
            {
                int top = it.x * 4 + ch * 2;
                int left = ch * 2;
                int c = ch * 4 * 16;
                int err0, err1, err2, err3;
                tmp[c + 0 * 16] += (short)((C1 * tderr[top + 0] + C2 * it.left_derr[left + 0]) >> (DSHIFT - DSCALE));
                err0 = QuantizeSingle(tmp, c + 0 * 16, mtx);
                tmp[c + 1 * 16] += (short)((C1 * tderr[top + 1] + C2 * err0) >> (DSHIFT - DSCALE));
                err1 = QuantizeSingle(tmp, c + 1 * 16, mtx);
                tmp[c + 2 * 16] += (short)((C1 * err0 + C2 * it.left_derr[left + 1]) >> (DSHIFT - DSCALE));
                err2 = QuantizeSingle(tmp, c + 2 * 16, mtx);
                tmp[c + 3 * 16] += (short)((C1 * err1 + C2 * err2) >> (DSHIFT - DSCALE));
                err3 = QuantizeSingle(tmp, c + 3 * 16, mtx);
                rd.derr[ch * 3 + 0] = (sbyte)err1;
                rd.derr[ch * 3 + 1] = (sbyte)err2;
                rd.derr[ch * 3 + 2] = (sbyte)err3;
            }
        }

        static void StoreDiffusionErrors(VP8EncIterator it, VP8ModeScore rd)
        {
            sbyte[] tderr = it.top_derr!;
            for (int ch = 0; ch <= 1; ++ch)
            {
                int top = it.x * 4 + ch * 2;
                int left = ch * 2;
                it.left_derr[left + 0] = rd.derr[ch * 3 + 0];                         // restore err1
                it.left_derr[left + 1] = (sbyte)((3 * rd.derr[ch * 3 + 2]) >> 2);     //     ... 3/4th of err3
                tderr[top + 0] = rd.derr[ch * 3 + 1];                                 //     ... err2
                tderr[top + 1] = (sbyte)(rd.derr[ch * 3 + 2] - it.left_derr[left + 1]);  //     ... 1/4th of err3.
            }
        }

        //------------------------------------------------------------------------------

        int ReconstructUV(VP8EncIterator it, VP8ModeScore rd, int yuv_out, int mode)
        {
            byte[] yuv = it.yuv;
            int refo = it.yuv_p + VP8UVModeOffsets[mode];
            int src = it.yuv_in + U_OFF_ENC;
            VP8SegmentInfo dq = dqm[mb_info[it.mb].segment];
            int nzv = 0;
            int n;
            short[] tmp = scratch.tmp128;

            for (n = 0; n < 8; n += 2)
            {
                FTransform2(yuv, src + VP8ScanUV[n], yuv, refo + VP8ScanUV[n], tmp, n * 16);
            }
            if (it.top_derr != null) CorrectDCValues(it, dq.uv, tmp, rd);

            if (DO_TRELLIS_UV != 0 && it.do_trellis)
            {
                n = 0;
                for (int ch = 0; ch <= 2; ch += 2)
                {
                    for (int y = 0; y < 2; ++y)
                    {
                        for (int x = 0; x < 2; ++x, ++n)
                        {
                            int ctx = it.top_nz[4 + ch + x] + it.left_nz[4 + ch + y];
                            int non_zero = TrellisQuantizeBlock(tmp, n * 16, rd.uv_levels, n * 16, ctx, TYPE_CHROMA_A, dq.uv, dq.lambda_trellis_uv);
                            it.top_nz[4 + ch + x] = it.left_nz[4 + ch + y] = non_zero;
                            nzv |= non_zero << n;
                        }
                    }
                }
            }
            else
            {
                for (n = 0; n < 8; n += 2)
                {
                    nzv |= Quantize2Blocks(tmp, n * 16, rd.uv_levels, n * 16, dq.uv) << n;
                }
            }

            for (n = 0; n < 8; n += 2)
            {
                ITransform(yuv, refo + VP8ScanUV[n], tmp, n * 16, yuv, yuv_out + VP8ScanUV[n], true);
            }
            return nzv << 16;
        }

        //------------------------------------------------------------------------------
        // RD-opt decision. Reconstruct each modes, evalue distortion and bit-cost.
        // Pick the mode is lower RD-cost = Rate + lambda * Distortion.

        static void StoreMaxDelta(VP8SegmentInfo dq, short[] DCs)
        {
            // We look at the first three AC coefficients to determine what is the average
            // delta between each sub-4x4 block.
            int v0 = Math.Abs((int)DCs[1]);
            int v1 = Math.Abs((int)DCs[2]);
            int v2 = Math.Abs((int)DCs[4]);
            int max_v = (v1 > v0) ? v1 : v0;
            max_v = (v2 > max_v) ? v2 : max_v;
            if (max_v > dq.max_edge) dq.max_edge = max_v;
        }

        static void SwapOut(VP8EncIterator it)
        {
            int tmp = it.yuv_out;
            it.yuv_out = it.yuv_out2;
            it.yuv_out2 = tmp;
        }

        void PickBestIntra16(VP8EncIterator it, VP8ModeScore rd)
        {
            const int kNumBlocks = 16;
            VP8SegmentInfo dq = dqm[mb_info[it.mb].segment];
            int lambda = dq.lambda_i16;
            int tlambda = dq.tlambda;
            byte[] yuv = it.yuv;
            int src = it.yuv_in + Y_OFF_ENC;
            VP8ModeScore rd_cur = scratch.rd_tmp;
            VP8ModeScore rd_best = rd;
            bool is_flat = IsFlatSource16(yuv, it.yuv_in + Y_OFF_ENC);

            rd.mode_i16 = -1;
            for (int mode = 0; mode < 4; ++mode)
            {
                int tmp_dst = it.yuv_out2 + Y_OFF_ENC;  // scratch buffer
                rd_cur.mode_i16 = mode;

                // Reconstruct
                rd_cur.nz = (uint)ReconstructIntra16(it, rd_cur, tmp_dst, mode);

                // Measure RD-score
                rd_cur.D = SSE16x16(yuv, src, yuv, tmp_dst);
                rd_cur.SD = tlambda != 0 ? MULT_8B(tlambda, TDisto16x16(yuv, src, yuv, tmp_dst, kWeightY)) : 0;
                rd_cur.H = VP8FixedCostsI16[mode];
                rd_cur.R = VP8GetCostLuma16(it, rd_cur);
                if (is_flat)
                {
                    // refine the first impression (which was in pixel space)
                    is_flat = IsFlat(rd_cur.y_ac_levels, 0, kNumBlocks, FLATNESS_LIMIT_I16);
                    if (is_flat)
                    {
                        // Block is very flat. We put emphasis on the distortion being very low!
                        rd_cur.D *= 2;
                        rd_cur.SD *= 2;
                    }
                }

                // Since we always examine Intra16 first, we can overwrite *rd directly.
                SetRDScore(lambda, rd_cur);
                if (mode == 0 || rd_cur.score < rd_best.score)
                {
                    VP8ModeScore t = rd_cur; rd_cur = rd_best; rd_best = t;  // SwapModeScore
                    SwapOut(it);
                }
            }
            if (rd_best != rd)
            {
                rd.CopyAllFrom(rd_best);
            }
            SetRDScore(dq.lambda_mode, rd);  // finalize score for mode decision.
            it.VP8SetIntra16Mode(rd.mode_i16);

            // we have a blocky macroblock (only DCs are non-zero) with fairly high
            // distortion, record max delta so we can later adjust the minimal filtering
            // strength needed to smooth these blocks out.
            if ((rd.nz & 0x100ffff) == 0x1000000 && rd.D > dq.min_disto)
            {
                StoreMaxDelta(dq, rd.y_dc_levels);
            }
        }

        //------------------------------------------------------------------------------

        // return the cost array corresponding to the surrounding prediction modes.
        int GetCostModeI4(VP8EncIterator it, byte[] modes)
        {
            int pw = preds_w;
            int x = (it.i4 & 3), y = it.i4 >> 2;
            int left = (x == 0) ? preds[it.preds + y * pw - 1] : modes[it.i4 - 1];
            int top = (y == 0) ? preds[it.preds - pw + x] : modes[it.i4 - 4];
            return (top * 10 + left) * 10;  // offset of VP8FixedCostsI4[top][left]
        }

        bool PickBestIntra4(VP8EncIterator it, VP8ModeScore rd)
        {
            VP8SegmentInfo dq = dqm[mb_info[it.mb].segment];
            int lambda = dq.lambda_i4;
            int tlambda = dq.tlambda;
            byte[] yuv = it.yuv;
            int src0 = it.yuv_in + Y_OFF_ENC;
            int best_blocks = it.yuv_out2 + Y_OFF_ENC;
            int total_header_bits = 0;
            VP8ModeScore rd_best = scratch.rd_best4;
            short[] tmp_levels = scratch.tmp_levels;
            // rd_i4 and rd_tmp: only their scores are used.
            long i4_D, i4_SD, i4_H, i4_R, i4_score; uint i4_nz;

            if (max_i4_header_bits == 0)
            {
                return false;
            }

            InitScore(rd_best);
            rd_best.H = 211;  // '211' is the value of VP8BitCost(0, 145)
            SetRDScore(dq.lambda_mode, rd_best);
            it.VP8IteratorStartI4();
            do
            {
                const int kNumBlocks = 1;
                int best_mode = -1;
                int src = src0 + VP8Scan[it.i4];
                int mode_costs = GetCostModeI4(it, rd.modes_i4);
                int best_block = best_blocks + VP8Scan[it.i4];
                int tmp_dst = it.yuv_p + I4TMP;  // scratch buffer.

                // InitScore(&rd_i4)
                i4_D = 0; i4_SD = 0; i4_R = 0; i4_H = 0; i4_nz = 0; i4_score = MAX_COST;
                MakeIntra4Preds(it);
                for (int mode = 0; mode < 10; ++mode)
                {
                    long t_D, t_SD, t_H, t_R, t_score; uint t_nz;

                    // Reconstruct
                    t_nz = (uint)(ReconstructIntra4(it, tmp_levels, 0, src, tmp_dst, mode) << it.i4);

                    // Compute RD-score
                    t_D = SSE4x4(yuv, src, yuv, tmp_dst);
                    t_SD = tlambda != 0 ? MULT_8B(tlambda, TDisto4x4(yuv, src, yuv, tmp_dst, kWeightY)) : 0;
                    t_H = VP8FixedCostsI4[mode_costs + mode];

                    // Add flatness penalty, to avoid flat area to be mispredicted
                    // by a complex mode.
                    if (mode > 0 && IsFlat(tmp_levels, 0, kNumBlocks, FLATNESS_LIMIT_I4))
                    {
                        t_R = FLATNESS_PENALTY * kNumBlocks;
                    }
                    else
                    {
                        t_R = 0;
                    }

                    // early-out check
                    t_score = (t_R + t_H) * lambda + RD_DISTO_MULT * (t_D + t_SD);
                    if (best_mode >= 0 && t_score >= i4_score) continue;

                    // finish computing score
                    t_R += VP8GetCostLuma4(it, tmp_levels, 0);
                    t_score = (t_R + t_H) * lambda + RD_DISTO_MULT * (t_D + t_SD);

                    if (best_mode < 0 || t_score < i4_score)
                    {
                        i4_D = t_D; i4_SD = t_SD; i4_R = t_R; i4_H = t_H; i4_nz = t_nz; i4_score = t_score;
                        best_mode = mode;
                        int tsw = tmp_dst; tmp_dst = best_block; best_block = tsw;  // SwapPtr
                        Array.Copy(tmp_levels, 0, rd_best.y_ac_levels, it.i4 * 16, 16);
                    }
                }
                i4_score = (i4_R + i4_H) * dq.lambda_mode + RD_DISTO_MULT * (i4_D + i4_SD);  // SetRDScore(lambda_mode)
                // AddScore(&rd_best, &rd_i4)
                rd_best.D += i4_D; rd_best.SD += i4_SD; rd_best.R += i4_R; rd_best.H += i4_H;
                rd_best.nz |= i4_nz; rd_best.score += i4_score;
                if (rd_best.score >= rd.score)
                {
                    return false;
                }
                total_header_bits += (int)i4_H;  // <- equal to mode_costs[best_mode];
                if (total_header_bits > max_i4_header_bits)
                {
                    return false;
                }
                // Copy selected samples if not in the right place already.
                if (best_block != best_blocks + VP8Scan[it.i4])
                {
                    Copy4x4(yuv, best_block, yuv, best_blocks + VP8Scan[it.i4]);
                }
                rd.modes_i4[it.i4] = (byte)best_mode;
                it.top_nz[it.i4 & 3] = it.left_nz[it.i4 >> 2] = (i4_nz != 0 ? 1 : 0);
            } while (it.VP8IteratorRotateI4(best_blocks));

            // finalize state
            CopyScore(rd, rd_best);
            it.VP8SetIntra4Mode(rd.modes_i4);
            SwapOut(it);
            Array.Copy(rd_best.y_ac_levels, rd.y_ac_levels, 256);
            return true;  // select intra4x4 over intra16x16
        }

        //------------------------------------------------------------------------------

        void PickBestUV(VP8EncIterator it, VP8ModeScore rd)
        {
            const int kNumBlocks = 8;
            VP8SegmentInfo dq = dqm[mb_info[it.mb].segment];
            int lambda = dq.lambda_uv;
            byte[] yuv = it.yuv;
            int src = it.yuv_in + U_OFF_ENC;
            int tmp_dst = it.yuv_out2 + U_OFF_ENC;  // scratch buffer
            int dst0 = it.yuv_out + U_OFF_ENC;
            int dst = dst0;
            VP8ModeScore rd_uv = scratch.rd_uv;
            long b_D = 0, b_SD = 0, b_H = 0, b_R = 0, b_score = MAX_COST; uint b_nz = 0;  // rd_best

            rd.mode_uv = -1;
            for (int mode = 0; mode < 4; ++mode)
            {
                // Reconstruct
                rd_uv.nz = (uint)ReconstructUV(it, rd_uv, tmp_dst, mode);

                // Compute RD-score
                rd_uv.D = SSE16x8(yuv, src, yuv, tmp_dst);
                rd_uv.SD = 0;  // not calling TDisto here: it tends to flatten areas.
                rd_uv.H = VP8FixedCostsUV[mode];
                rd_uv.R = VP8GetCostUV(it, rd_uv);
                if (mode > 0 && IsFlat(rd_uv.uv_levels, 0, kNumBlocks, FLATNESS_LIMIT_UV))
                {
                    rd_uv.R += FLATNESS_PENALTY * kNumBlocks;
                }

                SetRDScore(lambda, rd_uv);
                if (mode == 0 || rd_uv.score < b_score)
                {
                    b_D = rd_uv.D; b_SD = rd_uv.SD; b_H = rd_uv.H; b_R = rd_uv.R; b_nz = rd_uv.nz; b_score = rd_uv.score;
                    rd.mode_uv = mode;
                    Array.Copy(rd_uv.uv_levels, rd.uv_levels, rd.uv_levels.Length);
                    if (it.top_derr != null)
                    {
                        Array.Copy(rd_uv.derr, rd.derr, 6);
                    }
                    int tsw = dst; dst = tmp_dst; tmp_dst = tsw;  // SwapPtr
                }
            }
            it.VP8SetIntraUVMode(rd.mode_uv);
            // AddScore(rd, &rd_best)
            rd.D += b_D; rd.SD += b_SD; rd.R += b_R; rd.H += b_H; rd.nz |= b_nz; rd.score += b_score;
            if (dst != dst0)
            {  // copy 16x8 block if needed
                Copy16x8(yuv, dst, yuv, dst0);
            }
            if (it.top_derr != null)
            {  // store diffusion errors for next block
                StoreDiffusionErrors(it, rd);
            }
        }

        //------------------------------------------------------------------------------
        // Final reconstruction and quantization.

        void SimpleQuantize(VP8EncIterator it, VP8ModeScore rd)
        {
            bool is_i16 = mb_info[it.mb].type == 1;
            int nzv = 0;

            if (is_i16)
            {
                nzv = ReconstructIntra16(it, rd, it.yuv_out + Y_OFF_ENC, preds[it.preds]);
            }
            else
            {
                it.VP8IteratorStartI4();
                do
                {
                    int mode = preds[it.preds + (it.i4 & 3) + (it.i4 >> 2) * preds_w];
                    int src = it.yuv_in + Y_OFF_ENC + VP8Scan[it.i4];
                    int dst = it.yuv_out + Y_OFF_ENC + VP8Scan[it.i4];
                    MakeIntra4Preds(it);
                    nzv |= ReconstructIntra4(it, rd.y_ac_levels, it.i4 * 16, src, dst, mode) << it.i4;
                } while (it.VP8IteratorRotateI4(it.yuv_out + Y_OFF_ENC));
            }

            nzv |= ReconstructUV(it, rd, it.yuv_out + U_OFF_ENC, mb_info[it.mb].uv_mode);
            rd.nz = (uint)nzv;
        }

        // Refine intra16/intra4 sub-modes based on distortion only (not rate).
        void RefineUsingDistortion(VP8EncIterator it, bool try_both_modes, bool refine_uv_mode, VP8ModeScore rd)
        {
            long best_score = MAX_COST;
            int nzv = 0;
            int mode;
            bool is_i16 = try_both_modes || (mb_info[it.mb].type == 1);
            byte[] yuv = it.yuv;

            VP8SegmentInfo dq = dqm[mb_info[it.mb].segment];
            // Some empiric constants, of approximate order of magnitude.
            const int lambda_d_i16 = 106;
            const int lambda_d_i4 = 11;
            const int lambda_d_uv = 120;
            long score_i4 = dq.i4_penalty;
            long i4_bit_sum = 0;
            long bit_limit = try_both_modes ? mb_header_limit : MAX_COST;  // no early-out allowed

            if (is_i16)
            {  // First, evaluate Intra16 distortion
                int best_mode = -1;
                int src = it.yuv_in + Y_OFF_ENC;
                for (mode = 0; mode < 4; ++mode)
                {
                    int refo = it.yuv_p + VP8I16ModeOffsets[mode];
                    long score = (long)SSE16x16(yuv, src, yuv, refo) * RD_DISTO_MULT + VP8FixedCostsI16[mode] * lambda_d_i16;
                    if (mode > 0 && VP8FixedCostsI16[mode] > bit_limit)
                    {
                        continue;
                    }

                    if (score < best_score)
                    {
                        best_mode = mode;
                        best_score = score;
                    }
                }
                if (it.x == 0 || it.y == 0)
                {
                    // avoid starting a checkerboard resonance from the border. See bug #432.
                    if (IsFlatSource16(yuv, src))
                    {
                        best_mode = (it.x == 0) ? 0 : 2;
                        try_both_modes = false;  // stick to i16
                    }
                }
                it.VP8SetIntra16Mode(best_mode);
                // we'll reconstruct later, if i16 mode actually gets selected
            }

            // Next, evaluate Intra4
            if (try_both_modes || !is_i16)
            {
                // We don't evaluate the rate here, but just account for it through a
                // constant penalty (i4 mode usually needs more bits compared to i16).
                is_i16 = false;
                it.VP8IteratorStartI4();
                do
                {
                    int best_i4_mode = -1;
                    long best_i4_score = MAX_COST;
                    int src = it.yuv_in + Y_OFF_ENC + VP8Scan[it.i4];
                    int mode_costs = GetCostModeI4(it, rd.modes_i4);

                    MakeIntra4Preds(it);
                    for (mode = 0; mode < 10; ++mode)
                    {
                        int refo = it.yuv_p + VP8I4ModeOffsets[mode];
                        long score = SSE4x4(yuv, src, yuv, refo) * RD_DISTO_MULT + VP8FixedCostsI4[mode_costs + mode] * lambda_d_i4;
                        if (score < best_i4_score)
                        {
                            best_i4_mode = mode;
                            best_i4_score = score;
                        }
                    }
                    i4_bit_sum += VP8FixedCostsI4[mode_costs + best_i4_mode];
                    rd.modes_i4[it.i4] = (byte)best_i4_mode;
                    score_i4 += best_i4_score;
                    if (score_i4 >= best_score || i4_bit_sum > bit_limit)
                    {
                        // Intra4 won't be better than Intra16. Bail out and pick Intra16.
                        is_i16 = true;
                        break;
                    }
                    else
                    {  // reconstruct partial block inside yuv_out2 buffer
                        int tmp_dst = it.yuv_out2 + Y_OFF_ENC + VP8Scan[it.i4];
                        nzv |= ReconstructIntra4(it, rd.y_ac_levels, it.i4 * 16, src, tmp_dst, best_i4_mode) << it.i4;
                    }
                } while (it.VP8IteratorRotateI4(it.yuv_out2 + Y_OFF_ENC));
            }

            // Final reconstruction, depending on which mode is selected.
            if (!is_i16)
            {
                it.VP8SetIntra4Mode(rd.modes_i4);
                SwapOut(it);
                best_score = score_i4;
            }
            else
            {
                nzv = ReconstructIntra16(it, rd, it.yuv_out + Y_OFF_ENC, preds[it.preds]);
            }

            // ... and UV!
            if (refine_uv_mode)
            {
                int best_mode = -1;
                long best_uv_score = MAX_COST;
                int src = it.yuv_in + U_OFF_ENC;
                for (mode = 0; mode < 4; ++mode)
                {
                    int refo = it.yuv_p + VP8UVModeOffsets[mode];
                    long score = (long)SSE16x8(yuv, src, yuv, refo) * RD_DISTO_MULT + VP8FixedCostsUV[mode] * lambda_d_uv;
                    if (score < best_uv_score)
                    {
                        best_mode = mode;
                        best_uv_score = score;
                    }
                }
                it.VP8SetIntraUVMode(best_mode);
            }
            nzv |= ReconstructUV(it, rd, it.yuv_out + U_OFF_ENC, mb_info[it.mb].uv_mode);

            rd.nz = (uint)nzv;
            rd.score = best_score;
        }

        //------------------------------------------------------------------------------
        // Entry point

        bool VP8Decimate(VP8EncIterator it, VP8ModeScore rd, int rd_opt)
        {
            bool is_skipped;

            InitScore(rd);

            // We can perform predictions for Luma16x16 and Chroma8x8 already.
            // Luma4x4 predictions needs to be done as-we-go.
            VP8MakeLuma16Preds(it);
            VP8MakeChroma8Preds(it);

            if (rd_opt > RD_OPT_NONE)
            {
                it.do_trellis = rd_opt >= RD_OPT_TRELLIS_ALL;
                PickBestIntra16(it, rd);
                if (method >= 2)
                {
                    PickBestIntra4(it, rd);
                }
                PickBestUV(it, rd);
                if (rd_opt == RD_OPT_TRELLIS)
                {  // finish off with trellis-optim now
                    it.do_trellis = true;
                    SimpleQuantize(it, rd);
                }
            }
            else
            {
                // At this point we have heuristically decided intra16 / intra4.
                // For method >= 2, pick the best intra4/intra16 based on SSE (~tad slower).
                // For method <= 1, we don't re-examine the decision but just go ahead with
                // quantization/reconstruction.
                RefineUsingDistortion(it, method >= 2, method >= 1, rd);
            }
            is_skipped = rd.nz == 0;
            it.VP8SetSkip(is_skipped);
            return is_skipped;
        }
    }
}
