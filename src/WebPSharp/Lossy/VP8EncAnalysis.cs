// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/analysis_enc.c (macroblock analysis and segment assignment), single-threaded.

using System;
using static WebPSharp.Lossy.VP8EncDsp;

namespace WebPSharp.Lossy
{
    internal sealed partial class VP8Encoder
    {
        const int MAX_ITERS_K_MEANS = 6;
        static readonly byte[] kDC4Modes = new byte[16];

        // Smooth the segment map by replacing isolated block by the majority of its neighbours.
        void SmoothSegmentMap()
        {
            int w = mb_w;
            int h = mb_h;
            const int majority_cnt_3_x_3_grid = 5;
            byte[] tmp = new byte[w * h];
            Span<int> cnt = stackalloc int[NUM_MB_SEGMENTS];

            for (int y = 1; y < h - 1; ++y)
            {
                for (int x = 1; x < w - 1; ++x)
                {
                    cnt.Clear();
                    int m = x + w * y;
                    int majority_seg = mb_info[m].segment;
                    // Check the 8 neighbouring segment values.
                    cnt[mb_info[m - w - 1].segment]++;  // top-left
                    cnt[mb_info[m - w + 0].segment]++;  // top
                    cnt[mb_info[m - w + 1].segment]++;  // top-right
                    cnt[mb_info[m - 1].segment]++;      // left
                    cnt[mb_info[m + 1].segment]++;      // right
                    cnt[mb_info[m + w - 1].segment]++;  // bottom-left
                    cnt[mb_info[m + w + 0].segment]++;  // bottom
                    cnt[mb_info[m + w + 1].segment]++;  // bottom-right
                    for (int n = 0; n < NUM_MB_SEGMENTS; ++n)
                    {
                        if (cnt[n] >= majority_cnt_3_x_3_grid)
                        {
                            majority_seg = n;
                            break;
                        }
                    }
                    tmp[x + y * w] = (byte)majority_seg;
                }
            }
            for (int y = 1; y < h - 1; ++y)
            {
                for (int x = 1; x < w - 1; ++x)
                {
                    mb_info[x + w * y].segment = tmp[x + y * w];
                }
            }
        }

        static int clip(int v, int m, int M) => (v < m) ? m : (v > M) ? M : v;

        void SetSegmentAlphas(int[] centers, int mid)
        {
            int nb = segment_num_segments;
            int min = centers[0], max = centers[0];

            if (nb > 1)
            {
                for (int n = 0; n < nb; ++n)
                {
                    if (min > centers[n]) min = centers[n];
                    if (max < centers[n]) max = centers[n];
                }
            }
            if (max == min) max = min + 1;
            for (int n = 0; n < nb; ++n)
            {
                int a = 255 * (centers[n] - mid) / (max - min);
                int beta = 255 * (centers[n] - min) / (max - min);
                dqm[n].alpha = clip(a, -127, 127);
                dqm[n].beta = clip(beta, 0, 255);
            }
        }

        const int MAX_ALPHA = 255;                // 8b of precision for susceptibilities.
        const int ALPHA_SCALE = 2 * MAX_ALPHA;    // scaling factor for alpha.
        const int DEFAULT_ALPHA = -1;

        static int FinalAlphaValue(int a)
        {
            a = MAX_ALPHA - a;
            return clip(a, 0, MAX_ALPHA);
        }

        static int GetAlpha(int max_value, int last_non_zero)
        {
            // 'alpha' will later be clipped to [0..MAX_ALPHA] range, clamping outer values.
            return (max_value > 1) ? ALPHA_SCALE * last_non_zero / max_value : 0;
        }

        void AssignSegments(int[] alphas)
        {
            // 'num_segments' is previously validated and <= NUM_MB_SEGMENTS, but an
            // explicit check is needed to avoid spurious warning about 'n + 1' exceeding
            // array bounds of 'centers' with some compilers (noticed with gcc-4.9).
            int nb = (segment_num_segments < NUM_MB_SEGMENTS) ? segment_num_segments : NUM_MB_SEGMENTS;
            int[] centers = new int[NUM_MB_SEGMENTS];
            int weighted_average = 0;
            int[] map = new int[MAX_ALPHA + 1];
            int a, n, k;
            int min_a, max_a, range_a;
            int[] accum = new int[NUM_MB_SEGMENTS], dist_accum = new int[NUM_MB_SEGMENTS];

            // bracket the input
            for (n = 0; n <= MAX_ALPHA && alphas[n] == 0; ++n) { }
            min_a = n;
            for (n = MAX_ALPHA; n > min_a && alphas[n] == 0; --n) { }
            max_a = n;
            range_a = max_a - min_a;

            // Spread initial centers evenly
            for (k = 0, n = 1; k < nb; ++k, n += 2)
            {
                centers[k] = min_a + (n * range_a) / (2 * nb);
            }

            for (k = 0; k < MAX_ITERS_K_MEANS; ++k)
            {  // few iters are enough
                int total_weight;
                int displaced;
                // Reset stats
                for (n = 0; n < nb; ++n)
                {
                    accum[n] = 0;
                    dist_accum[n] = 0;
                }
                // Assign nearest center for each 'a'
                n = 0;  // track the nearest center for current 'a'
                for (a = min_a; a <= max_a; ++a)
                {
                    if (alphas[a] != 0)
                    {
                        while (n + 1 < nb && Math.Abs(a - centers[n + 1]) < Math.Abs(a - centers[n]))
                        {
                            n++;
                        }
                        map[a] = n;
                        // accumulate contribution into best centroid
                        dist_accum[n] += a * alphas[a];
                        accum[n] += alphas[a];
                    }
                }
                // All point are classified. Move the centroids to the
                // center of their respective cloud.
                displaced = 0;
                weighted_average = 0;
                total_weight = 0;
                for (n = 0; n < nb; ++n)
                {
                    if (accum[n] != 0)
                    {
                        int new_center = (dist_accum[n] + accum[n] / 2) / accum[n];
                        displaced += Math.Abs(centers[n] - new_center);
                        centers[n] = new_center;
                        weighted_average += new_center * accum[n];
                        total_weight += accum[n];
                    }
                }
                weighted_average = (weighted_average + total_weight / 2) / total_weight;
                if (displaced < 5) break;  // no need to keep on looping...
            }

            // Map each original value to the closest centroid
            for (n = 0; n < mb_w * mb_h; ++n)
            {
                int alpha_ = mb_info[n].alpha;
                mb_info[n].segment = (byte)map[alpha_];
                mb_info[n].alpha = (byte)centers[map[alpha_]];  // for the record.
            }

            if (nb > 1)
            {
                bool smooth = (config.Preprocessing & 1) != 0;
                if (smooth) SmoothSegmentMap();
            }

            SetSegmentAlphas(centers, weighted_average);  // pick some alphas.
        }

        //------------------------------------------------------------------------------
        // Macroblock analysis: collect histogram for each mode, deduce the maximal
        // susceptibility and set best modes for this macroblock.
        // Segment assignment is done later.

        // Number of modes to inspect for 'alpha' evaluation. We don't need to test all
        // the possible modes during the analysis phase: we risk falling into a local
        // optimum, or be subject to boundary effect
        const int MAX_INTRA16_MODE = 2;
        const int MAX_UV_MODE = 2;

        int MBAnalyzeBestIntra16Mode(VP8EncIterator it)
        {
            const int max_mode = MAX_INTRA16_MODE;
            int best_alpha = DEFAULT_ALPHA;
            int best_mode = 0;

            VP8MakeLuma16Preds(it);
            for (int mode = 0; mode < max_mode; ++mode)
            {
                CollectHistogram(it.yuv, it.yuv_in + Y_OFF_ENC, it.yuv, it.yuv_p + VP8I16ModeOffsets[mode], 0, 16,
                                 scratch.distribution, scratch.tmp16, out int max_value, out int last_non_zero);
                int a = GetAlpha(max_value, last_non_zero);
                if (a > best_alpha)
                {
                    best_alpha = a;
                    best_mode = mode;
                }
            }
            it.VP8SetIntra16Mode(best_mode);
            return best_alpha;
        }

        int FastMBAnalyze(VP8EncIterator it)
        {
            // Empirical cut-off value, should be around 16 (~=block size). We use the
            // [8-17] range and favor intra4 at high quality, intra16 for low quality.
            int q = (int)config.Quality;
            ulong kThreshold = (ulong)(8 + (17 - 8) * q / 100);
            uint[] dc = scratch.dc16;
            ulong m, m2;
            int k;
            for (k = 0; k < 16; k += 4)
            {
                Mean16x4(it.yuv, it.yuv_in + Y_OFF_ENC + k * BPS, dc, k);
            }
            for (m = 0, m2 = 0, k = 0; k < 16; ++k)
            {
                uint dc2 = dc[k] * dc[k];
                m += dc[k];
                m2 += dc2;
            }
            if (kThreshold * m2 < m * m)
            {
                it.VP8SetIntra16Mode(0);  // DC16
            }
            else
            {
                it.VP8SetIntra4Mode(kDC4Modes);  // DC4
            }
            return 0;
        }

        int MBAnalyzeBestUVMode(VP8EncIterator it)
        {
            int best_alpha = DEFAULT_ALPHA;
            int smallest_alpha = 0;
            int best_mode = 0;
            const int max_mode = MAX_UV_MODE;

            VP8MakeChroma8Preds(it);
            for (int mode = 0; mode < max_mode; ++mode)
            {
                CollectHistogram(it.yuv, it.yuv_in + U_OFF_ENC, it.yuv, it.yuv_p + VP8UVModeOffsets[mode], 16, 16 + 4 + 4,
                                 scratch.distribution, scratch.tmp16, out int max_value, out int last_non_zero);
                int a = GetAlpha(max_value, last_non_zero);
                if (a > best_alpha)
                {
                    best_alpha = a;
                }
                // The best prediction mode tends to be the one with the smallest alpha.
                if (mode == 0 || a < smallest_alpha)
                {
                    smallest_alpha = a;
                    best_mode = mode;
                }
            }
            it.VP8SetIntraUVMode(best_mode);
            return best_alpha;
        }

        void MBAnalyze(VP8EncIterator it, int[] alphas, ref int alpha_sum, ref int uv_alpha_sum)
        {
            int best_alpha, best_uv_alpha;

            it.VP8SetIntra16Mode(0);  // default: Intra16, DC_PRED
            it.VP8SetSkip(false);     // not skipped
            it.VP8SetSegment(0);      // default segment, spec-wise.

            if (method <= 1)
            {
                best_alpha = FastMBAnalyze(it);
            }
            else
            {
                best_alpha = MBAnalyzeBestIntra16Mode(it);
            }
            best_uv_alpha = MBAnalyzeBestUVMode(it);

            // Final susceptibility mix
            best_alpha = (3 * best_alpha + best_uv_alpha + 2) >> 2;
            best_alpha = FinalAlphaValue(best_alpha);
            alphas[best_alpha]++;
            mb_info[it.mb].alpha = (byte)best_alpha;  // for later remapping.

            // Accumulate for later complexity analysis.
            alpha_sum += best_alpha;  // mixed susceptibility (not just luma)
            uv_alpha_sum += best_uv_alpha;
        }

        bool ResetAllMBInfo()
        {
            for (int n = 0; n < mb_w * mb_h; ++n)
            {
                // DefaultMBInfo
                mb_info[n].type = 1;  // I16x16
                mb_info[n].uv_mode = 0;
                mb_info[n].skip = 0;     // not skipped
                mb_info[n].segment = 0;  // default segment
                mb_info[n].alpha = 0;
            }
            // Default susceptibilities.
            dqm[0].alpha = 0;
            dqm[0].beta = 0;
            // Note: we can't compute this 'alpha' / 'uv_alpha' -> set to default value.
            alpha = 0;
            uv_alpha = 0;
            return pic.ReportProgress(percent + 20, ref percent);
        }

        // Main analysis loop:
        // Collect all susceptibilities for each macroblock and record their
        // distribution in alphas[]. Segments is assigned a-posteriori, based on
        // this histogram.
        // We also pick an intra16 prediction mode, which shouldn't be considered
        // final except for fast-encode settings. We can also pick some intra4 modes
        // and decide intra4/intra16, but that's usually almost always a bad choice at
        // this stage.
        bool VP8EncAnalyze()
        {
            bool ok = true;
            bool do_segments =
                config.EmulateJpegSize ||  // We need the complexity evaluation.
                (segment_num_segments > 1) ||
                (method <= 1);  // for method 0 - 1, we need preds[] to be filled.
            if (do_segments)
            {
                int last_row = mb_h;
                int total_mb = last_row * mb_w;
                int[] alphas = new int[MAX_ALPHA + 1];
                int alpha_sum = 0, uv_alpha_sum = 0;
                var it = new VP8EncIterator(this);
                it.VP8IteratorSetRow(0);
                it.VP8IteratorSetCountDown(last_row * mb_w);
                // DoSegmentsJob; a single job records the progress (delta_progress = 20).
                const int delta_progress = 20;
                if (!it.VP8IteratorIsDone())
                {
                    do
                    {
                        it.VP8IteratorImport(scratch.tmp32);
                        MBAnalyze(it, alphas, ref alpha_sum, ref uv_alpha_sum);
                        ok = it.VP8IteratorProgress(delta_progress);
                    } while (ok && it.VP8IteratorNext());
                }
                if (ok)
                {
                    alpha = alpha_sum / total_mb;
                    uv_alpha = uv_alpha_sum / total_mb;
                    AssignSegments(alphas);
                }
            }
            else
            {  // Use only one default segment.
                ok = ResetAllMBInfo();
            }
            if (!ok)
            {
                return pic.ErrorCode != WebPEncodeError.Ok ? false : pic.SetError(WebPEncodeError.OutOfMemory);  // imprecise
            }
            return ok;
        }
    }
}
