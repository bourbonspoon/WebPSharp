// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/webp_enc.c (WebPEncode's lossy branch, InitVP8Encoder, MapConfigToTools),
// src/enc/vp8i_enc.h (VP8Encoder and its parts) and src/enc/alpha_enc.c (VP8EncStartAlpha/FinishAlpha).
// The VP8Encoder struct is this class; the functions of the other enc/*.c files are its methods
// (VP8EncAnalysis.cs, VP8EncQuant.cs, VP8EncFrame.cs, ...). No threads.

using System;
using WebPSharp.Encoder;

namespace WebPSharp.Lossy
{
    /// <summary>VP8MBInfo: per-macroblock information.</summary>
    internal struct VP8MBInfo
    {
        public byte type;     // 0=i4x4, 1=i16x16
        public byte uv_mode;
        public byte skip;
        public byte segment;
        public byte alpha;    // quantization-susceptibility
    }

    /// <summary>VP8SegmentInfo: quantization and filtering parameters of one segment.</summary>
    internal sealed class VP8SegmentInfo
    {
        public readonly VP8Matrix y1 = new VP8Matrix(), y2 = new VP8Matrix(), uv = new VP8Matrix();
        public int alpha;       // quantization-susceptibility
        public int beta;        // filter-susceptibility
        public int quant;       // final segment quantizer.
        public int fstrength;   // final in-loop filtering strength
        public int max_edge;    // max edge delta (for filtering strength)
        public int min_disto;   // minimum distortion required to trigger filtering record
        public int lambda_i16, lambda_i4, lambda_uv;
        public int lambda_mode, lambda_trellis, tlambda;
        public int lambda_trellis_i16, lambda_trellis_i4, lambda_trellis_uv;
        public long i4_penalty;  // penalty for using Intra4

        public void CopyFrom(VP8SegmentInfo o)
        {
            y1.CopyFrom(o.y1); y2.CopyFrom(o.y2); uv.CopyFrom(o.uv);
            alpha = o.alpha; beta = o.beta; quant = o.quant; fstrength = o.fstrength;
            max_edge = o.max_edge; min_disto = o.min_disto;
            lambda_i16 = o.lambda_i16; lambda_i4 = o.lambda_i4; lambda_uv = o.lambda_uv;
            lambda_mode = o.lambda_mode; lambda_trellis = o.lambda_trellis; tlambda = o.tlambda;
            lambda_trellis_i16 = o.lambda_trellis_i16; lambda_trellis_i4 = o.lambda_trellis_i4;
            lambda_trellis_uv = o.lambda_trellis_uv; i4_penalty = o.i4_penalty;
        }
    }

    /// <summary>VP8ModeScore: a macroblock's coding decisions and their rate/distortion.</summary>
    internal sealed class VP8ModeScore
    {
        public long D, SD;   // Distortion, spectral distortion
        public long H, R, score;  // header bits, rate, score.
        public readonly short[] y_dc_levels = new short[16];   // Quantized levels for luma-DC, luma-AC, chroma.
        public readonly short[] y_ac_levels = new short[16 * 16];
        public readonly short[] uv_levels = new short[(4 + 4) * 16];
        public int mode_i16;                                  // mode number for intra16 prediction
        public readonly byte[] modes_i4 = new byte[16];        // mode numbers for intra4 predictions
        public int mode_uv;                                   // mode number of chroma prediction
        public uint nz;                                       // non-zero blocks
        public readonly sbyte[] derr = new sbyte[2 * 3];       // DC diffusion errors for U/V for blocks #1/2/3

        public void CopyAllFrom(VP8ModeScore o)
        {
            D = o.D; SD = o.SD; H = o.H; R = o.R; score = o.score;
            Array.Copy(o.y_dc_levels, y_dc_levels, 16);
            Array.Copy(o.y_ac_levels, y_ac_levels, 256);
            Array.Copy(o.uv_levels, uv_levels, uv_levels.Length);
            mode_i16 = o.mode_i16;
            Array.Copy(o.modes_i4, modes_i4, 16);
            mode_uv = o.mode_uv;
            nz = o.nz;
            Array.Copy(o.derr, derr, 6);
        }
    }

    internal sealed partial class VP8Encoder
    {
        public const int NUM_MB_SEGMENTS = 4;
        public const int NUM_TYPES = 4, NUM_BANDS = 8, NUM_CTX = 3, NUM_PROBAS = 11;
        public const int MAX_LF_LEVELS = 64;
        public const int ERROR_DIFFUSION_QUALITY = 98;
        public const long MAX_COST = 0x7fffffffffffffL;

        public const int RD_OPT_NONE = 0, RD_OPT_BASIC = 1, RD_OPT_TRELLIS = 2, RD_OPT_TRELLIS_ALL = 3;

        public readonly WebPEncoderOptions config;
        public readonly WebPPicture pic;

        // headers
        public int filter_simple, filter_level, filter_sharpness, filter_i4x4_lf_delta;  // VP8EncFilterHeader
        public int segment_num_segments, segment_update_map, segment_size;              // VP8EncSegmentHeader
        public int profile;

        // dimension, in macroblock units.
        public int mb_w, mb_h;
        public int preds_w;  // stride of the *preds prediction plane (=4*mb_w + 1)

        public int num_parts;
        public readonly VP8BitWriter bw = new VP8BitWriter();  // part0
        public readonly VP8BitWriter[] parts;                  // token partitions
        public readonly VP8TBuffer tokens = new VP8TBuffer();   // token buffer

        // transparency blob
        public bool has_alpha;
        public byte[]? alpha_data;

        // quantization info (for each segment)
        public readonly VP8SegmentInfo[] dqm = new VP8SegmentInfo[NUM_MB_SEGMENTS];
        public int base_quant;  // nominal quantizer value. Only used for relative coding of segments' quant.
        public int alpha;       // global susceptibility (<=> complexity)
        public int uv_alpha;    // U/V quantization susceptibility
        public int dq_y1_dc, dq_y2_dc, dq_y2_ac, dq_uv_dc, dq_uv_ac;

        // probabilities and statistics (VP8EncProba)
        public readonly byte[] proba_segments = new byte[3];  // probabilities for segment tree
        public int proba_skip_proba;                           // final probability for skip
        public readonly byte[] proba_coeffs = new byte[NUM_TYPES * NUM_BANDS * NUM_CTX * NUM_PROBAS];
        public readonly uint[] proba_stats = new uint[NUM_TYPES * NUM_BANDS * NUM_CTX * NUM_PROBAS];
        public readonly ushort[] proba_level_cost = new ushort[NUM_TYPES * NUM_BANDS * NUM_CTX * (VP8EncTables.MAX_VARIABLE_LEVEL + 1)];
        public readonly int[] proba_remapped_costs = new int[NUM_TYPES * 16 * NUM_CTX];  // offsets into proba_level_cost
        public bool proba_dirty;                               // if true, need to call VP8CalculateLevelCosts()
        public bool proba_use_skip_proba;                      // Note: we always use skip_proba for now.
        public int proba_nb_skip;                              // number of skipped blocks

        // Encoding parameters
        public int method;               // 0=fastest, 6=best/slowest.
        public int rd_opt_level;         // Deepest RD optimization performed.
        public int max_i4_header_bits;   // partition #0 safeness factor
        public long mb_header_limit;     // rough limit for header bits per MB
        public bool do_search;           // search for target size or PSNR
        public bool use_tokens;          // if true, use token buffer

        // Memory
        public readonly VP8MBInfo[] mb_info;  // contextual macroblock infos (mb_w + 1)
        public readonly byte[] preds;        // predictions modes: (4*mb_w+1) * (4*mb_h+1)
        public readonly int predsBase;       // offset of enc->preds (1 + preds_w)
        public readonly uint[] nz;           // non-zero bit context: mb_w+1; enc->nz is nz[1..]
        public readonly byte[] y_top;        // top luma samples (mb_w*16), then top u/v samples (mb_w*16)
        public readonly int uv_top;          // offset of uv_top in y_top
        public readonly double[]? lf_stats;  // autofilter stats [NUM_MB_SEGMENTS][MAX_LF_LEVELS] (if NULL, autofilter is off)
        public readonly sbyte[]? top_derr;   // diffusion error, [mb_w][2 (u/v)][2 (top or left)] (NULL if disabled)

        // Scratch shared by the per-macroblock code (no allocation in the loops).
        internal readonly EncScratch scratch = new EncScratch();

        VP8Encoder(WebPEncoderOptions config, WebPPicture picture)
        {
            this.config = config;
            pic = picture;
            bool use_filter = config.FilterStrength > 0 || config.AutoFilter;
            mb_w = (picture.Width + 15) >> 4;
            mb_h = (picture.Height + 15) >> 4;
            preds_w = 4 * mb_w + 1;
            int preds_h = 4 * mb_h + 1;
            int top_stride = mb_w * 16;
            for (int i = 0; i < NUM_MB_SEGMENTS; ++i) dqm[i] = new VP8SegmentInfo();

            num_parts = 1 << config.Partitions;
            parts = new VP8BitWriter[8];
            for (int i = 0; i < 8; ++i) parts[i] = new VP8BitWriter();
            mb_info = new VP8MBInfo[mb_w * mb_h];
            preds = new byte[preds_w * preds_h];
            predsBase = 1 + preds_w;
            nz = new uint[mb_w + 1];
            y_top = new byte[2 * top_stride];
            uv_top = top_stride;
            lf_stats = config.AutoFilter ? new double[NUM_MB_SEGMENTS * MAX_LF_LEVELS] : null;
            top_derr = (config.Quality <= ERROR_DIFFUSION_QUALITY || config.Pass > 1) ? new sbyte[mb_w * 4] : null;

            profile = use_filter ? ((config.FilterType == 1) ? 0 : 1) : 2;

            MapConfigToTools();
            VP8DefaultProbas();
            ResetSegmentHeader();
            ResetFilterHeader();
            ResetBoundaryPredictions();
            VP8EncInitAlpha();
            {
                float scale = 1.0f + config.Quality * 5.0f / 100.0f;  // in [1,6]
                tokens.Init((int)(mb_w * mb_h * 4 * scale));
            }
        }

        void MapConfigToTools()
        {
            int m = config.Method;
            int limit = 100 - config.PartitionLimit;
            method = m;
            rd_opt_level = (m >= 6) ? RD_OPT_TRELLIS_ALL
                         : (m >= 5) ? RD_OPT_TRELLIS
                         : (m >= 3) ? RD_OPT_BASIC
                                    : RD_OPT_NONE;
            max_i4_header_bits =
                256 * 16 * 16 *                 // upper bound: up to 16bit per 4x4 block
                (limit * limit) / (100 * 100);  // ... modulated with a quadratic curve.
            // partition0 = 512k max.
            mb_header_limit = (long)256 * 510 * 8 * 1024 / (mb_w * mb_h);
            do_search = config.TargetSize > 0 || config.TargetPsnr > 0;  // (set in the C before MapConfigToTools)
            if (!config.LowMemory)
            {
                use_tokens = rd_opt_level >= RD_OPT_BASIC;  // need rd stats
                if (use_tokens)
                {
                    num_parts = 1;  // doesn't work with multi-partition
                }
            }
        }

        void ResetSegmentHeader()
        {
            segment_num_segments = config.Segments;
            segment_update_map = segment_num_segments > 1 ? 1 : 0;
            segment_size = 0;
        }

        void ResetFilterHeader()
        {
            filter_simple = 1;
            filter_level = 0;
            filter_sharpness = 0;
            filter_i4x4_lf_delta = 0;
        }

        void ResetBoundaryPredictions()
        {
            // init boundary values once for all
            // Note: actually, initializing the preds[] is only needed for intra4.
            int top = predsBase - preds_w;
            int left = predsBase - 1;
            for (int i = -1; i < 4 * mb_w; ++i) preds[top + i] = VP8Tables.B_DC_PRED;
            for (int i = 0; i < 4 * mb_h; ++i) preds[left + i * preds_w] = VP8Tables.B_DC_PRED;
            nz[0] = 0;  // constant
        }

        // ---------------------------------------------------------------- alpha (alpha_enc.c)

        void VP8EncInitAlpha()
        {
            has_alpha = HasTransparency(pic);
            alpha_data = null;
        }

        static bool HasTransparency(WebPPicture p)
        {
            byte[]? a = p.A;
            if (a == null) return false;
            for (int y = 0; y < p.Height; ++y)
            {
                int o = y * p.AStride;
                for (int x = 0; x < p.Width; ++x) if (a[o + x] != 0xff) return true;
            }
            return false;
        }

        /// <summary>Test hook, not part of libwebp: when set, used as the ALPH payload instead of calling the alpha encoder,
        /// so the VP8X/VP8 parts of transparent images can be checked against cwebp on their own.</summary>
        [ThreadStatic] internal static byte[]? TestAlphaOverride;

        bool VP8EncStartAlpha()
        {
            if (has_alpha)
            {
                const int WEBP_FILTER_NONE = 0, WEBP_FILTER_BEST = 5, WEBP_FILTER_FAST = 6;
                int effort_level = config.Method;  // maps to [0..6]
                int filter = config.AlphaFiltering == 0 ? WEBP_FILTER_NONE
                           : config.AlphaFiltering == 1 ? WEBP_FILTER_FAST
                                                        : WEBP_FILTER_BEST;
                byte[]? data = TestAlphaOverride ?? Alpha.AlphaEncoder.EncodeAlpha(pic, config.AlphaQuality, config.AlphaCompression ? 1 : 0, filter, effort_level);
                if (data == null) return false;
                alpha_data = data;
            }
            return true;
        }

        bool VP8EncFinishAlpha() => true;

        // ---------------------------------------------------------------- WebPEncode, lossy branch

        /// <summary>
        /// The lossy branch of WebPEncode: makes YUVA from pic.Argb (plain, dithered or sharp YUV as config says),
        /// WebPCleanupTransparentArea unless config.Exact, then analysis, coding, alpha (via Alpha.AlphaEncoder)
        /// and the whole file (RIFF/VP8X/ALPH/VP8) into writer. Returns false with pic.ErrorCode set on failure.
        /// </summary>
        public static bool Encode(WebPEncoderOptions config, WebPPicture pic, WebPWriter writer)
        {
            if (pic.UseArgb || pic.Y == null || pic.U == null || pic.V == null)
            {
                if (config.UseSharpYuv || (config.Preprocessing & 4) != 0)
                {
                    if (!PictureCsp.WebPPictureSharpARGBToYUVA(pic)) return false;
                }
                else
                {
                    float dithering = 0.0f;
                    if ((config.Preprocessing & 2) != 0)
                    {
                        float x = config.Quality / 100.0f;
                        float x2 = x * x;
                        // slowly decrease dithering amplitude from 1.0 down to 0.5
                        dithering = 1.0f + (0.5f - 1.0f) * x2 * x2;
                    }
                    if (!PictureCsp.WebPPictureARGBToYUVADithered(pic, dithering)) return false;
                }
            }
            if (!config.Exact)
            {
                PictureCsp.WebPCleanupTransparentArea(pic);
            }

            var enc = new VP8Encoder(config, pic);
            bool ok = enc.VP8EncAnalyze();
            ok = ok && enc.VP8EncStartAlpha();
            if (!enc.use_tokens)
            {
                ok = ok && enc.VP8EncLoop();
            }
            else
            {
                ok = ok && enc.VP8EncTokenLoop();
            }
            ok = ok && enc.VP8EncFinishAlpha();
            ok = ok && enc.VP8EncWrite(writer);
            if (!ok) enc.VP8EncFreeBitWriters();
            enc.tokens.Clear();
            return ok;
        }
    }

    /// <summary>Per-encode scratch buffers for the per-macroblock code.</summary>
    internal sealed class EncScratch
    {
        public readonly VP8ModeScore info = new VP8ModeScore();
        public readonly VP8ModeScore rd_tmp = new VP8ModeScore();   // PickBestIntra16's other candidate
        public readonly VP8ModeScore rd_best4 = new VP8ModeScore(); // PickBestIntra4's rd_best
        public readonly VP8ModeScore rd_uv = new VP8ModeScore();    // PickBestUV's candidate
        public readonly short[] tmp256 = new short[16 * 16];
        public readonly short[] dc_tmp = new short[16];
        public readonly short[] tmp16 = new short[16];
        public readonly short[] tmp_levels = new short[16];
        public readonly short[] tmp128 = new short[8 * 16];
        public readonly int[] distribution = new int[VP8EncDsp.MAX_COEFF_THRESH + 1];
        public readonly uint[] dc16 = new uint[16];
        public readonly byte[] tmp32 = new byte[32];
        public readonly VP8Residual res = new VP8Residual();
        // Trellis nodes and score states.
        public readonly sbyte[] nodePrev = new sbyte[16 * 2];
        public readonly sbyte[] nodeSign = new sbyte[16 * 2];
        public readonly short[] nodeLevel = new short[16 * 2];
        public readonly long[] ssScore = new long[2 * 2];
        public readonly int[] ssCosts = new int[2 * 2];
    }
}
