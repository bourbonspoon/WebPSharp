// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2022 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp sharpyuv/sharpyuv.c, sharpyuv/sharpyuv_dsp.c (portable C), sharpyuv/sharpyuv_gamma.c
// and sharpyuv/sharpyuv_csp.c, for what WebPPictureSharpARGBToYUVA uses: 8-bit RGB in, 8-bit YUV out,
// the kSharpYuvMatrixWebp matrix and the default (BT.709) transfer function.

using System;

namespace WebPSharp.Lossy
{
    internal static class SharpYuv
    {
        const int kNumIterations = 4;
        const int SHARPYUV_YUV_FIX = 16;  // fixed-point precision for RGB->YUV
        const int RGB_BIT_DEPTH = 8, YUV_BIT_DEPTH = 8;
        const int SFIX = 2;                               // GetPrecisionShift(8)
        const int Y_BIT_DEPTH = RGB_BIT_DEPTH + SFIX;     // 10
        const int MAX_Y = (1 << Y_BIT_DEPTH) - 1;

        // kWebpMatrix, with the offsets scaled by sfix (SharpYuvConvertWithOptions).
        static readonly int[] kRgbToY = { 16839, 33059, 6420, (16 << 16) << SFIX };
        static readonly int[] kRgbToU = { -9719, -19081, 28800, (128 << 16) << SFIX };
        static readonly int[] kRgbToV = { 28800, -24116, -4684, (128 << 16) << SFIX };

        // ---------------------------------------------------------------- gamma (sharpyuv_gamma.c)

        const int GAMMA_TO_LINEAR_TAB_BITS = 10;
        const int GAMMA_TO_LINEAR_TAB_SIZE = 1 << GAMMA_TO_LINEAR_TAB_BITS;
        const int LINEAR_TO_GAMMA_TAB_BITS = 9;
        const int LINEAR_TO_GAMMA_TAB_SIZE = 1 << LINEAR_TO_GAMMA_TAB_BITS;
        const int GAMMA_TO_LINEAR_BITS = 16;
        static readonly uint[] kGammaToLinearTabS = new uint[GAMMA_TO_LINEAR_TAB_SIZE + 2];
        static readonly uint[] kLinearToGammaTabS = new uint[LINEAR_TO_GAMMA_TAB_SIZE + 2];

        static SharpYuv()
        {
            const double kGammaF = 1.0 / 0.45;
            double a = 0.09929682680944;
            double thresh = 0.018053968510807;
            double final_scale = 1 << GAMMA_TO_LINEAR_BITS;
            // Precompute gamma to linear table.
            {
                double norm = 1.0 / GAMMA_TO_LINEAR_TAB_SIZE;
                double a_rec = 1.0 / (1.0 + a);
                for (int v = 0; v <= GAMMA_TO_LINEAR_TAB_SIZE; ++v)
                {
                    double g = norm * v;
                    double value;
                    if (g <= thresh * 4.5)
                    {
                        value = g / 4.5;
                    }
                    else
                    {
                        value = Math.Pow(a_rec * (g + a), kGammaF);
                    }
                    kGammaToLinearTabS[v] = (uint)(value * final_scale + 0.5);
                }
                // to prevent small rounding errors to cause read-overflow:
                kGammaToLinearTabS[GAMMA_TO_LINEAR_TAB_SIZE + 1] = kGammaToLinearTabS[GAMMA_TO_LINEAR_TAB_SIZE];
            }
            // Precompute linear to gamma table.
            {
                double scale = 1.0 / LINEAR_TO_GAMMA_TAB_SIZE;
                for (int v = 0; v <= LINEAR_TO_GAMMA_TAB_SIZE; ++v)
                {
                    double g = scale * v;
                    double value;
                    if (g <= thresh)
                    {
                        value = 4.5 * g;
                    }
                    else
                    {
                        value = (1.0 + a) * Math.Pow(g, 1.0 / kGammaF) - a;
                    }
                    kLinearToGammaTabS[v] = (uint)(final_scale * value + 0.5);
                }
                // to prevent small rounding errors to cause read-overflow:
                kLinearToGammaTabS[LINEAR_TO_GAMMA_TAB_SIZE + 1] = kLinearToGammaTabS[LINEAR_TO_GAMMA_TAB_SIZE];
            }
        }

        // ToLinear(v, 10, kGammaToLinearTabS): shift = 0, a plain lookup.
        static uint GammaToLinear(int v) => kGammaToLinearTabS[v];

        // FromLinear(value, 10, kLinearToGammaTabS): FixedPointInterpolation(value, tab, 7, -6), clipped.
        static int LinearToGamma(uint value)
        {
            const int tab_pos_shift_right = GAMMA_TO_LINEAR_BITS - LINEAR_TO_GAMMA_TAB_BITS;  // 7
            uint tab_pos = value >> tab_pos_shift_right;
            uint x = value - (tab_pos << tab_pos_shift_right);  // fractional part
            uint v0 = kLinearToGammaTabS[tab_pos + 0] >> (GAMMA_TO_LINEAR_BITS - Y_BIT_DEPTH);
            uint v1 = kLinearToGammaTabS[tab_pos + 1] >> (GAMMA_TO_LINEAR_BITS - Y_BIT_DEPTH);
            uint v2 = (v1 - v0) * x;  // note: v1 >= v0.
            const int half = 1 << (tab_pos_shift_right - 1);
            uint result = v0 + ((v2 + half) >> tab_pos_shift_right);
            return (result > MAX_Y) ? MAX_Y : (int)result;
        }

        // ---------------------------------------------------------------- helpers (sharpyuv_dsp.h)

        static ushort SharpYuvClip16(int v, int max) => (v < 0) ? (ushort)0 : (v > max) ? (ushort)max : (ushort)v;

        static short SharpYuvClipS16(int v) => (short)((v < -32768) ? -32768 : (v > 32767) ? 32767 : v);

        static int SharpYuvRGBToGray(long r, long g, long b)
        {
            long luma = 13933 * r + 46871 * g + 4732 * b + (1L << (SHARPYUV_YUV_FIX - 1));
            return (int)(luma >> SHARPYUV_YUV_FIX);
        }

        static int SharpYuvConvertComponent(int r, int g, int b, int[] coeffs, int sfix)
        {
            long srounder = 1L << (SHARPYUV_YUV_FIX + sfix - 1);
            long luma = (long)coeffs[0] * r + (long)coeffs[1] * g + (long)coeffs[2] * b + coeffs[3] + srounder;
            return (int)(luma >> (SHARPYUV_YUV_FIX + sfix));
        }

        static ushort clip_bit_depth(int y, int bit_depth)
        {
            int max = (1 << bit_depth) - 1;
            return (y & ~max) == 0 ? (ushort)y : (y < 0) ? (ushort)0 : (ushort)max;
        }

        // ---------------------------------------------------------------- sharpyuv.c

        static void UpdateW(ushort[] src, int s, ushort[] dst, int d, int w)
        {
            for (int i = 0; i < w; ++i)
            {
                uint R = GammaToLinear(src[s + 0 * w + i]);
                uint G = GammaToLinear(src[s + 1 * w + i]);
                uint B = GammaToLinear(src[s + 2 * w + i]);
                int Y = SharpYuvRGBToGray(R, G, B);
                dst[d + i] = (ushort)LinearToGamma((uint)Y);
            }
        }

        static int ScaleDown(int a, int b, int c, int d)
        {
            uint A = GammaToLinear(a);
            uint B = GammaToLinear(b);
            uint C = GammaToLinear(c);
            uint D = GammaToLinear(d);
            return LinearToGamma((A + B + C + D + 2) >> 2);
        }

        static void UpdateChroma(ushort[] src, int src1, int src2, short[] dst, int d, int uv_w)
        {
            for (int i = 0; i < uv_w; ++i)
            {
                int r = ScaleDown(src[src1 + 0 * uv_w + 0], src[src1 + 0 * uv_w + 1], src[src2 + 0 * uv_w + 0], src[src2 + 0 * uv_w + 1]);
                int g = ScaleDown(src[src1 + 2 * uv_w + 0], src[src1 + 2 * uv_w + 1], src[src2 + 2 * uv_w + 0], src[src2 + 2 * uv_w + 1]);
                int b = ScaleDown(src[src1 + 4 * uv_w + 0], src[src1 + 4 * uv_w + 1], src[src2 + 4 * uv_w + 0], src[src2 + 4 * uv_w + 1]);
                int W = SharpYuvRGBToGray(r, g, b);
                dst[d + 0 * uv_w] = (short)(r - W);
                dst[d + 1 * uv_w] = (short)(g - W);
                dst[d + 2 * uv_w] = (short)(b - W);
                d += 1;
                src1 += 2;
                src2 += 2;
            }
        }

        static void StoreGray(ushort[] rgb, int s, ushort[] y, int d, int w)
        {
            for (int i = 0; i < w; ++i)
            {
                y[d + i] = (ushort)SharpYuvRGBToGray(rgb[s + 0 * w + i], rgb[s + 1 * w + i], rgb[s + 2 * w + i]);
            }
        }

        static ushort Filter2(int A, int B, int W0, int bit_depth)
        {
            int v0 = (A * 3 + B + 2) >> 2;
            return clip_bit_depth(v0 + W0, bit_depth);
        }

        // Import one row of 8-bit RGB (from 0xAARRGGBB words), with the precision shift.
        static void ImportOneRow(uint[] argb, int row, int pic_width, ushort[] dst, int d)
        {
            int w = (pic_width + 1) & ~1;
            for (int i = 0; i < pic_width; ++i)
            {
                uint v = argb[row + i];
                dst[d + i + 0 * w] = (ushort)(((v >> 16) & 0xff) << SFIX);
                dst[d + i + 1 * w] = (ushort)(((v >> 8) & 0xff) << SFIX);
                dst[d + i + 2 * w] = (ushort)((v & 0xff) << SFIX);
            }
            if ((pic_width & 1) != 0)
            {  // replicate rightmost pixel
                dst[d + pic_width + 0 * w] = dst[d + pic_width + 0 * w - 1];
                dst[d + pic_width + 1 * w] = dst[d + pic_width + 1 * w - 1];
                dst[d + pic_width + 2 * w] = dst[d + pic_width + 2 * w - 1];
            }
        }

        static void FilterRow(short[] uv, int A, int B, int len, ushort[] best_y, int by, ushort[] outp, int o, int bit_depth)
        {
            int max_y = (1 << bit_depth) - 1;
            for (int i = 0; i < len; ++i, ++A, ++B)
            {
                int v0 = (uv[A + 0] * 9 + uv[A + 1] * 3 + uv[B + 0] * 3 + uv[B + 1] + 8) >> 4;
                int v1 = (uv[A + 1] * 9 + uv[A + 0] * 3 + uv[B + 1] * 3 + uv[B + 0] + 8) >> 4;
                outp[o + 2 * i + 0] = SharpYuvClip16(best_y[by + 2 * i + 0] + v0, max_y);
                outp[o + 2 * i + 1] = SharpYuvClip16(best_y[by + 2 * i + 1] + v1, max_y);
            }
        }

        static void InterpolateTwoRows(ushort[] best_y, int by, short[] uv, int prev_uv, int cur_uv, int next_uv, int w,
                                       ushort[] outp, int out1, int out2, int bit_depth)
        {
            int uv_w = w >> 1;
            int len = (w - 1) >> 1;  // length to filter
            int k = 3;
            while (k-- > 0)
            {  // process each R/G/B segments in turn
                // special boundary case for i==0
                outp[out1 + 0] = Filter2(uv[cur_uv + 0], uv[prev_uv + 0], best_y[by + 0], bit_depth);
                outp[out2 + 0] = Filter2(uv[cur_uv + 0], uv[next_uv + 0], best_y[by + w], bit_depth);

                FilterRow(uv, cur_uv, prev_uv, len, best_y, by + 0 + 1, outp, out1 + 1, bit_depth);
                FilterRow(uv, cur_uv, next_uv, len, best_y, by + w + 1, outp, out2 + 1, bit_depth);

                // special boundary case for i == w - 1 when w is even
                if ((w & 1) == 0)
                {
                    outp[out1 + w - 1] = Filter2(uv[cur_uv + uv_w - 1], uv[prev_uv + uv_w - 1], best_y[by + w - 1 + 0], bit_depth);
                    outp[out2 + w - 1] = Filter2(uv[cur_uv + uv_w - 1], uv[next_uv + uv_w - 1], best_y[by + w - 1 + w], bit_depth);
                }
                out1 += w;
                out2 += w;
                prev_uv += uv_w;
                cur_uv += uv_w;
                next_uv += uv_w;
            }
        }

        static ulong UpdateY(ushort[] refA, int r, ushort[] src, int s, ushort[] dst, int d, int len, int bit_depth)
        {
            ulong diff = 0;
            int max_y = (1 << bit_depth) - 1;
            for (int i = 0; i < len; ++i)
            {
                int diff_y = refA[r + i] - src[s + i];
                int new_y = dst[d + i] + diff_y;
                dst[d + i] = SharpYuvClip16(new_y, max_y);
                diff += (ulong)Math.Abs(diff_y);
            }
            return diff;
        }

        static void UpdateRGB(short[] refA, int r, short[] src, int s, short[] dst, int d, int len)
        {
            for (int i = 0; i < len; ++i)
            {
                int diff_uv = refA[r + i] - src[s + i];
                dst[d + i] = SharpYuvClipS16(dst[d + i] + diff_uv);
            }
        }

        static void ConvertWRGBToYUV(ushort[] best_y, short[] best_uv, byte[] yp, int y_stride, byte[] up, byte[] vp, int uv_stride,
                                     int width, int height)
        {
            int w = (width + 1) & ~1;
            int h = (height + 1) & ~1;
            int uv_w = w >> 1;
            int uv_h = h >> 1;
            int three_uv_w = 3 * uv_w;
            int by = 0, buv = 0, y_ptr = 0, u_ptr = 0;

            for (int j = 0; j < height; ++j)
            {
                // SharpYuvConvertRowY
                for (int i = 0; i < width; ++i)
                {
                    int off = i >> 1;
                    int W = best_y[by + i];
                    int r = best_uv[buv + off + 0 * uv_w] + W;
                    int g = best_uv[buv + off + 1 * uv_w] + W;
                    int b = best_uv[buv + off + 2 * uv_w] + W;
                    int y = SharpYuvConvertComponent(r, g, b, kRgbToY, SFIX);
                    yp[y_ptr + i] = (byte)SharpYuvClip16(y, 255);
                }
                by += w;
                buv += ((j & 1) != 0) ? three_uv_w : 0;
                y_ptr += y_stride;
            }
            buv = 0;
            for (int j = 0; j < uv_h; ++j)
            {
                // SharpYuvConvertRowUV
                for (int i = 0; i < uv_w; ++i)
                {
                    int r = best_uv[buv + i + 0 * uv_w];
                    int g = best_uv[buv + i + 1 * uv_w];
                    int b = best_uv[buv + i + 2 * uv_w];
                    int u = SharpYuvConvertComponent(r, g, b, kRgbToU, SFIX);
                    int v = SharpYuvConvertComponent(r, g, b, kRgbToV, SFIX);
                    up[u_ptr + i] = (byte)SharpYuvClip16(u, 255);
                    vp[u_ptr + i] = (byte)SharpYuvClip16(v, 255);
                }
                buv += three_uv_w;
                u_ptr += uv_stride;
            }
        }

        /// <summary>
        /// SharpYuvConvert(r, g, b, step 4, stride, 8, y, u, v, 8, width, height, kSharpYuvMatrixWebp) on the
        /// 0xAARRGGBB words of argb. U and V have stride uv_stride and (width+1)/2 columns.
        /// </summary>
        public static bool SharpYuvConvert(uint[] argb, int argb_stride, byte[] yp, int y_stride, byte[] up, byte[] vp, int uv_stride,
                                           int width, int height)
        {
            int w = (width + 1) & ~1;
            int h = (height + 1) & ~1;
            int uv_w = w >> 1;
            int uv_h = h >> 1;
            int two_w = 2 * w, three_w = 3 * w, three_uv_w = 3 * uv_w;
            ulong prev_diff_y_sum = ~0UL;
            int j, iter;

            // TODO(skal): allocate one big memory chunk. But for now, it's easier
            // for valgrind debugging to have several chunks.
            ushort[] tmp_buffer = new ushort[three_w * 2];  // scratch
            ushort[] best_y_base = new ushort[w * h];
            ushort[] target_y_base = new ushort[w * h];
            ushort[] best_rgb_y = new ushort[w * 2];
            short[] best_uv_base = new short[three_uv_w * uv_h];
            short[] target_uv_base = new short[three_uv_w * uv_h];
            short[] best_rgb_uv = new short[three_uv_w];
            int best_y = 0, target_y = 0, best_uv = 0, target_uv = 0;
            ulong diff_y_threshold = 3UL * (ulong)w * (ulong)h;

            int row = 0;
            for (j = 0; j < height; j += 2)
            {
                bool is_last_row = j == height - 1;
                int src1 = 0;
                int src2 = three_w;

                // prepare two rows of input
                ImportOneRow(argb, row, width, tmp_buffer, src1);
                if (!is_last_row)
                {
                    ImportOneRow(argb, row + argb_stride, width, tmp_buffer, src2);
                }
                else
                {
                    Array.Copy(tmp_buffer, src1, tmp_buffer, src2, three_w);
                }
                StoreGray(tmp_buffer, src1, best_y_base, best_y + 0, w);
                StoreGray(tmp_buffer, src2, best_y_base, best_y + w, w);

                UpdateW(tmp_buffer, src1, target_y_base, target_y, w);
                UpdateW(tmp_buffer, src2, target_y_base, target_y + w, w);
                UpdateChroma(tmp_buffer, src1, src2, target_uv_base, target_uv, uv_w);
                Array.Copy(target_uv_base, target_uv, best_uv_base, best_uv, three_uv_w);
                best_y += two_w;
                best_uv += three_uv_w;
                target_y += two_w;
                target_uv += three_uv_w;
                if (height - j > 2) row += 2 * argb_stride;
            }

            // Iterate and resolve clipping conflicts.
            for (iter = 0; iter < kNumIterations; ++iter)
            {
                int cur_uv = 0;
                int prev_uv = 0;
                ulong diff_y_sum = 0;

                best_y = 0;
                best_uv = 0;
                target_y = 0;
                target_uv = 0;
                j = 0;
                do
                {
                    int src1 = 0;
                    int src2 = three_w;
                    {
                        int next_uv = cur_uv + ((j < h - 2) ? three_uv_w : 0);
                        InterpolateTwoRows(best_y_base, best_y, best_uv_base, prev_uv, cur_uv, next_uv, w, tmp_buffer, src1, src2, Y_BIT_DEPTH);
                        prev_uv = cur_uv;
                        cur_uv = next_uv;
                    }

                    UpdateW(tmp_buffer, src1, best_rgb_y, 0, w);
                    UpdateW(tmp_buffer, src2, best_rgb_y, w, w);
                    UpdateChroma(tmp_buffer, src1, src2, best_rgb_uv, 0, uv_w);

                    // update two rows of Y and one row of RGB
                    diff_y_sum += UpdateY(target_y_base, target_y, best_rgb_y, 0, best_y_base, best_y, two_w, Y_BIT_DEPTH);
                    UpdateRGB(target_uv_base, target_uv, best_rgb_uv, 0, best_uv_base, best_uv, three_uv_w);

                    best_y += two_w;
                    best_uv += three_uv_w;
                    target_y += two_w;
                    target_uv += three_uv_w;
                    j += 2;
                } while (j < h);
                // test exit condition
                if (diff_y_sum < diff_y_threshold) break;
                if (iter > 0 && diff_y_sum > prev_diff_y_sum) break;
                prev_diff_y_sum = diff_y_sum;
            }

            // final reconstruction
            ConvertWRGBToYUV(best_y_base, best_uv_base, yp, y_stride, up, vp, uv_stride, width, height);
            return true;
        }
    }
}
