// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/filter_enc.c (filter strength selection, including -af autofilter).
// The loop filters themselves are the decoder's (VP8Dsp), used on the BPS-stride cache.

using System;
using static WebPSharp.Lossy.VP8EncDsp;

namespace WebPSharp.Lossy
{
    internal sealed partial class VP8Encoder
    {
        const int MAX_DELTA_SIZE = 64;

        // This table gives, for a given sharpness, the filtering strength to be
        // used (at least) in order to filter a given edge step delta.
        // This is constructed by brute force inspection: for all delta, we iterate
        // over all possible filtering strength / thresh until needs_filter() returns
        // true.
        static int VP8FilterStrengthFromDelta(int sharpness, int delta)
        {
            int pos = (delta < MAX_DELTA_SIZE) ? delta : MAX_DELTA_SIZE - 1;
            return VP8EncTables.kLevelsFromDelta[sharpness * MAX_DELTA_SIZE + pos];
        }

        //------------------------------------------------------------------------------
        // Paragraph 15.2: compute the inner-edge filtering strength

        static int GetILevel(int sharpness, int level)
        {
            if (sharpness > 0)
            {
                if (sharpness > 4)
                {
                    level >>= 2;
                }
                else
                {
                    level >>= 1;
                }
                if (level > 9 - sharpness)
                {
                    level = 9 - sharpness;
                }
            }
            if (level < 1) level = 1;
            return level;
        }

        void DoFilter(VP8EncIterator it, int level)
        {
            int ilevel = GetILevel(config.FilterSharpness, level);
            int limit = 2 * level + ilevel;
            byte[] yuv = it.yuv;
            int y_dst = it.yuv_out2 + Y_OFF_ENC;
            int u_dst = it.yuv_out2 + U_OFF_ENC;
            int v_dst = it.yuv_out2 + V_OFF_ENC;

            // copy current block to yuv_out2
            Buffer.BlockCopy(yuv, it.yuv_out, yuv, y_dst, YUV_SIZE_ENC);

            if (filter_simple == 1)
            {  // simple
                VP8Dsp.SimpleHFilter16i(yuv, y_dst, BPS, limit);
                VP8Dsp.SimpleVFilter16i(yuv, y_dst, BPS, limit);
            }
            else
            {  // complex
                int hev_thresh = (level >= 40) ? 2 : (level >= 15) ? 1 : 0;
                VP8Dsp.HFilter16i(yuv, y_dst, BPS, limit, ilevel, hev_thresh);
                VP8Dsp.HFilter8i(yuv, u_dst, v_dst, BPS, limit, ilevel, hev_thresh);
                VP8Dsp.VFilter16i(yuv, y_dst, BPS, limit, ilevel, hev_thresh);
                VP8Dsp.VFilter8i(yuv, u_dst, v_dst, BPS, limit, ilevel, hev_thresh);
            }
        }

        //------------------------------------------------------------------------------
        // SSIM metric for one macroblock

        static double GetMBSSIM(byte[] yuv, int yuv1, int yuv2)
        {
            const int VP8_SSIM_KERNEL = 3;
            double sum = 0.0;

            // compute SSIM in a 10 x 10 window
            for (int y = VP8_SSIM_KERNEL; y < 16 - VP8_SSIM_KERNEL; y++)
            {
                for (int x = VP8_SSIM_KERNEL; x < 16 - VP8_SSIM_KERNEL; x++)
                {
                    sum += SSIMGetClipped(yuv, yuv1 + Y_OFF_ENC, BPS, yuv, yuv2 + Y_OFF_ENC, BPS, x, y, 16, 16);
                }
            }
            for (int x = 1; x < 7; x++)
            {
                for (int y = 1; y < 7; y++)
                {
                    sum += SSIMGetClipped(yuv, yuv1 + U_OFF_ENC, BPS, yuv, yuv2 + U_OFF_ENC, BPS, x, y, 8, 8);
                    sum += SSIMGetClipped(yuv, yuv1 + V_OFF_ENC, BPS, yuv, yuv2 + V_OFF_ENC, BPS, x, y, 8, 8);
                }
            }
            return sum;
        }

        //------------------------------------------------------------------------------
        // Exposed APIs: Encoder should call the following 3 functions to adjust
        // loop filter strength

        static void VP8InitFilter(VP8EncIterator it)
        {
            if (it.lf_stats != null)
            {
                Array.Clear(it.lf_stats, 0, it.lf_stats.Length);
            }
        }

        void VP8StoreFilterStats(VP8EncIterator it)
        {
            double[]? lf = it.lf_stats;
            int s = mb_info[it.mb].segment;
            int level0 = dqm[s].fstrength;

            // explore +/-quant range of values around level0
            int delta_min = -dqm[s].quant;
            int delta_max = dqm[s].quant;
            int step_size = (delta_max - delta_min >= 4) ? 4 : 1;

            if (lf == null) return;

            // NOTE: Currently we are applying filter only across the sublock edges
            // There are two reasons for that.
            // 1. Applying filter on macro block edges will change the pixels in
            // the left and top macro blocks. That will be hard to restore
            // 2. Macro Blocks on the bottom and right edges of the image are not
            // stored in yuv_out, so they can't be filtered.
            if (mb_info[it.mb].type == 1 && mb_info[it.mb].skip != 0) return;

            // Always try filter level  zero
            lf[s * MAX_LF_LEVELS + 0] += GetMBSSIM(it.yuv, it.yuv_in, it.yuv_out);

            for (int d = delta_min; d <= delta_max; d += step_size)
            {
                int level = level0 + d;
                if (level <= 0 || level >= MAX_LF_LEVELS)
                {
                    continue;
                }
                DoFilter(it, level);
                lf[s * MAX_LF_LEVELS + level] += GetMBSSIM(it.yuv, it.yuv_in, it.yuv_out2);
            }
        }

        void VP8AdjustFilterStrength(VP8EncIterator it)
        {
            if (it.lf_stats != null)
            {
                double[] lf = it.lf_stats;
                for (int s = 0; s < NUM_MB_SEGMENTS; s++)
                {
                    int best_level = 0;
                    // Improvement over filter level 0 should be at least 1e-5 (relatively)
                    double best_v = 1.00001 * lf[s * MAX_LF_LEVELS + 0];
                    for (int i = 1; i < MAX_LF_LEVELS; i++)
                    {
                        double v = lf[s * MAX_LF_LEVELS + i];
                        if (v > best_v)
                        {
                            best_v = v;
                            best_level = i;
                        }
                    }
                    dqm[s].fstrength = best_level;
                }
                return;
            }
            if (config.FilterStrength > 0)
            {
                int max_level = 0;
                for (int s = 0; s < NUM_MB_SEGMENTS; s++)
                {
                    VP8SegmentInfo dq = dqm[s];
                    // this '>> 3' accounts for some inverse WHT scaling
                    int delta = (dq.max_edge * dq.y2.q[1]) >> 3;
                    int level = VP8FilterStrengthFromDelta(filter_sharpness, delta);
                    if (level > dq.fstrength)
                    {
                        dq.fstrength = level;
                    }
                    if (max_level < dq.fstrength)
                    {
                        max_level = dq.fstrength;
                    }
                }
                filter_level = max_level;
            }
        }
    }
}
