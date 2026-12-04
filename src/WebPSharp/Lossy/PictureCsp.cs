// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2014 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/picture_csp_enc.c (ARGB -> YUVA: plain, dithered, sharp), src/dsp/yuv.c
// (WebPImportYUVAFromRGBA_C, accumulation with gamma, USE_GAMMA_COMPRESSION + USE_INVERSE_ALPHA_TABLE),
// src/dsp/yuv.h, src/dsp/alpha_processing.c (ExtractAlpha_C), src/utils/random_utils.[ch] and
// src/enc/picture_tools_enc.c (WebPCleanupTransparentArea, YUV branch).
// The ARGB source is pic.Argb (0xAARRGGBB words); "step" is one pixel.

using System;
using WebPSharp.Encoder;

namespace WebPSharp.Lossy
{
    internal static class PictureCsp
    {
        const int YUV_FIX = 16;  // fixed-point precision for RGB->YUV
        const int YUV_HALF = 1 << (YUV_FIX - 1);
        const int kMinDimensionIterativeConversion = 4;

        // ---------------------------------------------------------------- VP8Random

        sealed class VP8Random
        {
            const int VP8_RANDOM_DITHER_FIX = 8;  // fixed-point precision for dithering
            const int VP8_RANDOM_TABLE_SIZE = 55;
            int index1_, index2_;
            readonly uint[] tab_ = new uint[VP8_RANDOM_TABLE_SIZE];
            readonly int amp_;

            public VP8Random(float dithering)
            {
                Array.Copy(VP8EncTables.kRandomTable, tab_, VP8_RANDOM_TABLE_SIZE);
                index1_ = 0;
                index2_ = 31;
                amp_ = (dithering < 0.0) ? 0
                     : (dithering > 1.0) ? (1 << VP8_RANDOM_DITHER_FIX)
                                         : (int)(uint)((1 << VP8_RANDOM_DITHER_FIX) * dithering);
            }

            // Returns a centered pseudo-random number with 'num_bits' amplitude.
            // (uses D.Knuth's Difference-based random generator).
            public int RandomBits(int num_bits)
            {
                int diff = (int)(tab_[index1_] - tab_[index2_]);
                if (diff < 0) diff = (int)((uint)diff + (1u << 31));
                tab_[index1_] = (uint)diff;
                if (++index1_ == VP8_RANDOM_TABLE_SIZE) index1_ = 0;
                if (++index2_ == VP8_RANDOM_TABLE_SIZE) index2_ = 0;
                // sign-extend, 0-center
                diff = (int)((uint)diff << 1) >> (32 - num_bits);
                diff = (diff * amp_) >> VP8_RANDOM_DITHER_FIX;  // restrict range
                diff += 1 << (num_bits - 1);                    // shift back to 0.5-center
                return diff;
            }
        }

        // ---------------------------------------------------------------- yuv.h

        static int VP8ClipUV(int uv, int rounding)
        {
            uv = (uv + rounding + (128 << (YUV_FIX + 2))) >> (YUV_FIX + 2);
            return ((uv & ~0xff) == 0) ? uv : (uv < 0) ? 0 : 255;
        }

        static int VP8RGBToY(int r, int g, int b, int rounding)
        {
            int luma = 16839 * r + 33059 * g + 6420 * b;
            return (luma + rounding + (16 << YUV_FIX)) >> YUV_FIX;  // no need to clip
        }

        static int VP8RGBToU(int r, int g, int b, int rounding) => VP8ClipUV(-9719 * r - 19081 * g + 28800 * b, rounding);

        static int VP8RGBToV(int r, int g, int b, int rounding) => VP8ClipUV(+28800 * r - 24116 * g - 4684 * b, rounding);

        // ---------------------------------------------------------------- gamma (yuv.c)

        const int GAMMA_FIX = 12;      // fixed-point precision for linear values
        const int GAMMA_TAB_FIX = 7;   // fixed-point fractional bits precision
        const int GAMMA_TAB_SIZE = 1 << (GAMMA_FIX - GAMMA_TAB_FIX);
        const double kGamma = 0.80;
        const int kGammaScale = (1 << GAMMA_FIX) - 1;
        const int kGammaTabScale = 1 << GAMMA_TAB_FIX;
        const int kGammaTabRounder = kGammaTabScale >> 1;
        const int kAlphaFix = 19;

        static readonly int[] kLinearToGammaTab = new int[GAMMA_TAB_SIZE + 1];
        static readonly ushort[] kGammaToLinearTab = new ushort[256];

        static PictureCsp()
        {
            double scale = (double)(1 << GAMMA_TAB_FIX) / kGammaScale;
            double norm = 1.0 / 255.0;
            for (int v = 0; v <= 255; ++v)
            {
                kGammaToLinearTab[v] = (ushort)(Math.Pow(norm * v, kGamma) * kGammaScale + 0.5);
            }
            for (int v = 0; v <= GAMMA_TAB_SIZE; ++v)
            {
                kLinearToGammaTab[v] = (int)(255.0 * Math.Pow(scale * v, 1.0 / kGamma) + 0.5);
            }
        }

        static uint GammaToLinear(int v) => kGammaToLinearTab[v];

        static int Interpolate(int v)
        {
            int tab_pos = v >> (GAMMA_TAB_FIX + 2);    // integer part
            int x = v & ((kGammaTabScale << 2) - 1);  // fractional part
            int v0 = kLinearToGammaTab[tab_pos];
            int v1 = kLinearToGammaTab[tab_pos + 1];
            int y = v1 * x + v0 * ((kGammaTabScale << 2) - x);  // interpolate
            return y;
        }

        // Convert a linear value 'v' to YUV_FIX+2 fixed-point precision
        // U/V value, suitable for RGBToU/V calls.
        static int LinearToGamma(uint base_value, int shift)
        {
            int y = Interpolate((int)(base_value << shift));  // final uplifted value
            return (y + kGammaTabRounder) >> GAMMA_TAB_FIX;    // descale
        }

        // Channel c of 0xAARRGGBB: shift 16 = r, 8 = g, 0 = b, 24 = a.
        static int Ch(uint[] p, int i, int shift) => (int)((p[i] >> shift) & 0xff);

        static int SUM4(uint[] p, int i, int step, int stride, int sh) =>
            LinearToGamma(GammaToLinear(Ch(p, i, sh)) + GammaToLinear(Ch(p, i + step, sh)) +
                          GammaToLinear(Ch(p, i + stride, sh)) + GammaToLinear(Ch(p, i + stride + step, sh)), 0);

        static int SUM2(uint[] p, int i, int stride, int sh) =>
            LinearToGamma(GammaToLinear(Ch(p, i, sh)) + GammaToLinear(Ch(p, i + stride, sh)), 1);

        static int LinearToGammaWeighted(uint[] p, int i, int sh, uint total_a, int step, int stride)
        {
            uint sum =
                (uint)Ch(p, i, 24) * GammaToLinear(Ch(p, i, sh)) +
                (uint)Ch(p, i + step, 24) * GammaToLinear(Ch(p, i + step, sh)) +
                (uint)Ch(p, i + stride, 24) * GammaToLinear(Ch(p, i + stride, sh)) +
                (uint)Ch(p, i + stride + step, 24) * GammaToLinear(Ch(p, i + stride + step, sh));
            // DIVIDE_BY_ALPHA(sum, total_a)
            return LinearToGamma((sum * VP8EncTables.kInvAlpha[total_a]) >> (kAlphaFix - 2), 0);
        }

        // WebPAccumulateRGBA: dst gets 4 ushorts (r, g, b, a) per pair of columns.
        static void AccumulateRGBA(uint[] p, int i0, int stride, ushort[] dst, int width)
        {
            int i, j, d = 0;
            for (i = 0, j = i0; i < (width >> 1); i += 1, j += 2, d += 4)
            {
                uint a = (uint)(Ch(p, j, 24) + Ch(p, j + stride, 24) + Ch(p, j + 1, 24) + Ch(p, j + 1 + stride, 24));
                int r, g, b;
                if (a == 4 * 0xff || a == 0)
                {
                    r = SUM4(p, j, 1, stride, 16);
                    g = SUM4(p, j, 1, stride, 8);
                    b = SUM4(p, j, 1, stride, 0);
                }
                else
                {
                    r = LinearToGammaWeighted(p, j, 16, a, 1, stride);
                    g = LinearToGammaWeighted(p, j, 8, a, 1, stride);
                    b = LinearToGammaWeighted(p, j, 0, a, 1, stride);
                }
                dst[d + 0] = (ushort)r;
                dst[d + 1] = (ushort)g;
                dst[d + 2] = (ushort)b;
                dst[d + 3] = (ushort)a;
            }
            if ((width & 1) != 0)
            {
                uint a = 2u * (uint)(Ch(p, j, 24) + Ch(p, j + stride, 24));
                int r, g, b;
                if (a == 4 * 0xff || a == 0)
                {
                    r = SUM2(p, j, stride, 16);
                    g = SUM2(p, j, stride, 8);
                    b = SUM2(p, j, stride, 0);
                }
                else
                {
                    r = LinearToGammaWeighted(p, j, 16, a, 0, stride);
                    g = LinearToGammaWeighted(p, j, 8, a, 0, stride);
                    b = LinearToGammaWeighted(p, j, 0, a, 0, stride);
                }
                dst[d + 0] = (ushort)r;
                dst[d + 1] = (ushort)g;
                dst[d + 2] = (ushort)b;
                dst[d + 3] = (ushort)a;
            }
        }

        static void AccumulateRGB(uint[] p, int i0, int stride, ushort[] dst, int width)
        {
            int i, j, d = 0;
            for (i = 0, j = i0; i < (width >> 1); i += 1, j += 2, d += 4)
            {
                dst[d + 0] = (ushort)SUM4(p, j, 1, stride, 16);
                dst[d + 1] = (ushort)SUM4(p, j, 1, stride, 8);
                dst[d + 2] = (ushort)SUM4(p, j, 1, stride, 0);
            }
            if ((width & 1) != 0)
            {
                dst[d + 0] = (ushort)SUM2(p, j, stride, 16);
                dst[d + 1] = (ushort)SUM2(p, j, stride, 8);
                dst[d + 2] = (ushort)SUM2(p, j, stride, 0);
            }
        }

        // ExtractAlpha_C: returns true if all alpha values are 0xff.
        static bool ExtractAlpha(uint[] p, int i0, int stride, int width, int height, byte[] alpha, int a0, int alpha_stride)
        {
            uint alpha_mask = 0xff;
            for (int j = 0; j < height; ++j)
            {
                for (int i = 0; i < width; ++i)
                {
                    uint alpha_value = p[i0 + i] >> 24;
                    alpha[a0 + i] = (byte)alpha_value;
                    alpha_mask &= alpha_value;
                }
                i0 += stride;
                a0 += alpha_stride;
            }
            return alpha_mask == 0xff;
        }

        static void ConvertBGRToY(uint[] p, int i0, byte[] y, int y0, int width)
        {
            for (int i = 0; i < width; ++i)
            {
                uint v = p[i0 + i];
                y[y0 + i] = (byte)VP8RGBToY((int)((v >> 16) & 0xff), (int)((v >> 8) & 0xff), (int)(v & 0xff), YUV_HALF);
            }
        }

        static void ConvertRGBA32ToUV(ushort[] rgb, byte[] u, byte[] v, int o, int width)
        {
            for (int i = 0, k = 0; i < width; i += 1, k += 4)
            {
                int r = rgb[k + 0], g = rgb[k + 1], b = rgb[k + 2];
                u[o + i] = (byte)VP8RGBToU(r, g, b, YUV_HALF << 2);
                v[o + i] = (byte)VP8RGBToV(r, g, b, YUV_HALF << 2);
            }
        }

        static void ConvertRowToY(uint[] p, int i0, byte[] dst_y, int y0, int width, VP8Random rg)
        {
            for (int i = 0; i < width; i += 1)
            {
                uint v = p[i0 + i];
                dst_y[y0 + i] = (byte)VP8RGBToY((int)((v >> 16) & 0xff), (int)((v >> 8) & 0xff), (int)(v & 0xff), rg.RandomBits(YUV_FIX));
            }
        }

        static void ConvertRowsToUV(ushort[] rgb, byte[] dst_u, byte[] dst_v, int o, int width, VP8Random rg)
        {
            for (int i = 0, k = 0; i < width; i += 1, k += 4)
            {
                int r = rgb[k + 0], g = rgb[k + 1], b = rgb[k + 2];
                dst_u[o + i] = (byte)VP8RGBToU(r, g, b, rg.RandomBits(YUV_FIX + 2));
                dst_v[o + i] = (byte)VP8RGBToV(r, g, b, rg.RandomBits(YUV_FIX + 2));
            }
        }

        // ---------------------------------------------------------------- ImportYUVAFromRGBA

        static bool CheckNonOpaque(uint[] argb, int width, int height, int stride)
        {
            for (int y = 0; y < height; ++y)
            {
                int o = y * stride;
                for (int x = 0; x < width; ++x) if ((argb[o + x] >> 24) != 0xff) return true;
            }
            return false;
        }

        static bool ImportYUVAFromRGBA(WebPPicture picture, float dithering, bool use_iterative_conversion)
        {
            uint[] argb = picture.Argb!;
            int stride = picture.ArgbStride;
            int width = picture.Width;
            int height = picture.Height;
            bool has_alpha = CheckNonOpaque(argb, width, height, stride);

            picture.UseArgb = false;

            // disable smart conversion if source is too small (overkill).
            if (width < kMinDimensionIterativeConversion || height < kMinDimensionIterativeConversion)
            {
                use_iterative_conversion = false;
            }

            // WebPPictureAllocYUVA
            int uv_width = (width + 1) >> 1;
            int uv_height = (height + 1) >> 1;
            picture.YStride = width;
            picture.UVStride = uv_width;
            picture.AStride = has_alpha ? width : 0;
            picture.Y = new byte[(long)width * height];
            picture.U = new byte[(long)uv_width * uv_height];
            picture.V = new byte[(long)uv_width * uv_height];
            picture.A = has_alpha ? new byte[(long)width * height] : null;

            byte[] Y = picture.Y, U = picture.U, V = picture.V;
            byte[]? A = picture.A;

            if (use_iterative_conversion)
            {
                if (!SharpYuv.SharpYuvConvert(argb, stride, Y, picture.YStride, U, V, picture.UVStride, width, height))
                {
                    return picture.SetError(WebPEncodeError.OutOfMemory);
                }
                if (has_alpha)
                {
                    ExtractAlpha(argb, 0, stride, width, height, A!, 0, picture.AStride);
                }
            }
            else
            {
                ushort[] tmp_rgb = new ushort[4 * uv_width];
                int src = 0, dst_y = 0, dst_uv = 0, dst_a = 0;
                VP8Random? rg = null;
                if (dithering > 0.0)
                {
                    rg = new VP8Random(dithering);
                }

                // Downsample Y/U/V planes, two rows at a time
                for (int y = 0; y < (height >> 1); ++y)
                {
                    bool rows_have_alpha = has_alpha;
                    if (rg == null)
                    {
                        ConvertBGRToY(argb, src, Y, dst_y, width);
                        ConvertBGRToY(argb, src + stride, Y, dst_y + picture.YStride, width);
                    }
                    else
                    {
                        ConvertRowToY(argb, src, Y, dst_y, width, rg);
                        ConvertRowToY(argb, src + stride, Y, dst_y + picture.YStride, width, rg);
                    }
                    dst_y += 2 * picture.YStride;
                    if (has_alpha)
                    {
                        rows_have_alpha &= !ExtractAlpha(argb, src, stride, width, 2, A!, dst_a, picture.AStride);
                        dst_a += 2 * picture.AStride;
                    }
                    // Collect averaged R/G/B(/A)
                    if (!rows_have_alpha)
                    {
                        AccumulateRGB(argb, src, stride, tmp_rgb, width);
                    }
                    else
                    {
                        AccumulateRGBA(argb, src, stride, tmp_rgb, width);
                    }
                    // Convert to U/V
                    if (rg == null)
                    {
                        ConvertRGBA32ToUV(tmp_rgb, U, V, dst_uv, uv_width);
                    }
                    else
                    {
                        ConvertRowsToUV(tmp_rgb, U, V, dst_uv, uv_width, rg);
                    }
                    dst_uv += picture.UVStride;
                    src += 2 * stride;
                }
                if ((height & 1) != 0)
                {  // extra last row
                    bool row_has_alpha = has_alpha;
                    if (rg == null)
                    {
                        ConvertBGRToY(argb, src, Y, dst_y, width);
                    }
                    else
                    {
                        ConvertRowToY(argb, src, Y, dst_y, width, rg);
                    }
                    if (row_has_alpha)
                    {
                        row_has_alpha &= !ExtractAlpha(argb, src, 0, width, 1, A!, dst_a, 0);
                    }
                    // Collect averaged R/G/B(/A)
                    if (!row_has_alpha)
                    {
                        // Collect averaged R/G/B
                        AccumulateRGB(argb, src, /*rgb_stride=*/0, tmp_rgb, width);
                    }
                    else
                    {
                        AccumulateRGBA(argb, src, /*rgb_stride=*/0, tmp_rgb, width);
                    }
                    if (rg == null)
                    {
                        ConvertRGBA32ToUV(tmp_rgb, U, V, dst_uv, uv_width);
                    }
                    else
                    {
                        ConvertRowsToUV(tmp_rgb, U, V, dst_uv, uv_width, rg);
                    }
                }
            }
            return true;
        }

        public static bool WebPPictureARGBToYUVADithered(WebPPicture picture, float dithering) =>
            ImportYUVAFromRGBA(picture, dithering, false);

        public static bool WebPPictureSharpARGBToYUVA(WebPPicture picture) =>
            ImportYUVAFromRGBA(picture, 0.0f, true);

        // ---------------------------------------------------------------- WebPCleanupTransparentArea

        const int SIZE = 8;
        const int SIZE2 = SIZE / 2;

        static void Flatten(byte[] p, int o, int v, int stride, int size)
        {
            byte b = (byte)v;
            for (int y = 0; y < size; ++y)
            {
                for (int x = 0; x < size; ++x) p[o + x] = b;
                o += stride;
            }
        }

        // Smoothen the luma components of transparent pixels. Return true if the whole
        // block is transparent.
        static bool SmoothenBlock(byte[] a, int a_ptr, int a_stride, byte[] yp, int y_ptr, int y_stride, int width, int height)
        {
            int sum = 0, count = 0;
            int alpha_ptr = a_ptr;
            int luma_ptr = y_ptr;
            for (int y = 0; y < height; ++y)
            {
                for (int x = 0; x < width; ++x)
                {
                    if (a[alpha_ptr + x] != 0)
                    {
                        ++count;
                        sum += yp[luma_ptr + x];
                    }
                }
                alpha_ptr += a_stride;
                luma_ptr += y_stride;
            }
            if (count > 0 && count < width * height)
            {
                byte avg_u8 = (byte)(sum / count);
                alpha_ptr = a_ptr;
                luma_ptr = y_ptr;
                for (int y = 0; y < height; ++y)
                {
                    for (int x = 0; x < width; ++x)
                    {
                        if (a[alpha_ptr + x] == 0) yp[luma_ptr + x] = avg_u8;
                    }
                    alpha_ptr += a_stride;
                    luma_ptr += y_stride;
                }
            }
            return count == 0;
        }

        public static void WebPCleanupTransparentArea(WebPPicture pic)
        {
            if (pic.UseArgb) return;  // the lossy path always has YUV here
            int width = pic.Width;
            int height = pic.Height;
            int y_stride = pic.YStride;
            int uv_stride = pic.UVStride;
            int a_stride = pic.AStride;
            byte[]? A = pic.A;
            if (A == null) return;
            byte[] Y = pic.Y!, U = pic.U!, V = pic.V!;
            int y_ptr = 0, u_ptr = 0, v_ptr = 0, a_ptr = 0;
            int v0 = 0, v1 = 0, v2 = 0;
            int x, y;

            for (y = 0; y + SIZE <= height; y += SIZE)
            {
                bool need_reset = true;
                for (x = 0; x + SIZE <= width; x += SIZE)
                {
                    if (SmoothenBlock(A, a_ptr + x, a_stride, Y, y_ptr + x, y_stride, SIZE, SIZE))
                    {
                        if (need_reset)
                        {
                            v0 = Y[y_ptr + x];
                            v1 = U[u_ptr + (x >> 1)];
                            v2 = V[v_ptr + (x >> 1)];
                            need_reset = false;
                        }
                        Flatten(Y, y_ptr + x, v0, y_stride, SIZE);
                        Flatten(U, u_ptr + (x >> 1), v1, uv_stride, SIZE2);
                        Flatten(V, v_ptr + (x >> 1), v2, uv_stride, SIZE2);
                    }
                    else
                    {
                        need_reset = true;
                    }
                }
                if (x < width)
                {
                    SmoothenBlock(A, a_ptr + x, a_stride, Y, y_ptr + x, y_stride, width - x, SIZE);
                }
                a_ptr += SIZE * a_stride;
                y_ptr += SIZE * y_stride;
                u_ptr += SIZE2 * uv_stride;
                v_ptr += SIZE2 * uv_stride;
            }
            if (y < height)
            {
                int sub_height = height - y;
                for (x = 0; x + SIZE <= width; x += SIZE)
                {
                    SmoothenBlock(A, a_ptr + x, a_stride, Y, y_ptr + x, y_stride, SIZE, sub_height);
                }
                if (x < width)
                {
                    SmoothenBlock(A, a_ptr + x, a_stride, Y, y_ptr + x, y_stride, width - x, sub_height);
                }
            }
        }
    }
}
