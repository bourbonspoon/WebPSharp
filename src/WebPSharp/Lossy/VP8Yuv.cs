// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dsp/yuv.h, src/dsp/yuv.c (samplers) and src/dsp/upsampling.c
// (fancy upsampler). One generic routine per sampler writes every output format through
// per-format channel offsets, giving the same bytes as libwebp's per-format variants.

using System;
using System.Runtime.CompilerServices;

namespace WebPSharp.Lossy
{
    /// <summary>Byte positions of R, G, B (and A, or -1) within a pixel of Step bytes.</summary>
    internal readonly struct RgbLayout
    {
        public readonly int R, G, B, A, Step;

        RgbLayout(int r, int g, int b, int a, int step) { R = r; G = g; B = b; A = a; Step = step; }

        public static RgbLayout For(WebPPixelFormat format) => format switch
        {
            WebPPixelFormat.Rgba32 => new RgbLayout(0, 1, 2, 3, 4),
            WebPPixelFormat.Bgra32 => new RgbLayout(2, 1, 0, 3, 4),
            WebPPixelFormat.Argb32 => new RgbLayout(1, 2, 3, 0, 4),
            WebPPixelFormat.Rgb24 => new RgbLayout(0, 1, 2, -1, 3),
            WebPPixelFormat.Bgr24 => new RgbLayout(2, 1, 0, -1, 3),
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
    }

    internal static class VP8Yuv
    {
        const int YUV_FIX2 = 6;
        const int YUV_MASK2 = (256 << YUV_FIX2) - 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int MultHi(int v, int coeff) => (v * coeff) >> 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte Clip8(int v) => (v & ~YUV_MASK2) == 0 ? (byte)(v >> YUV_FIX2) : v < 0 ? (byte)0 : (byte)255;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte YuvToR(int y, int v) => Clip8(MultHi(y, 19077) + MultHi(v, 26149) - 14234);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte YuvToG(int y, int u, int v) => Clip8(MultHi(y, 19077) - MultHi(u, 6419) - MultHi(v, 13320) + 8708);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte YuvToB(int y, int u) => Clip8(MultHi(y, 19077) + MultHi(u, 33050) - 17685);

        /// <summary>VP8YuvToRgb/Bgr/Rgba/Bgra/Argb: one pixel at dst[o..].</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Put(int y, int u, int v, Span<byte> dst, int o, in RgbLayout l)
        {
            dst[o + l.R] = YuvToR(y, v);
            dst[o + l.G] = YuvToG(y, u, v);
            dst[o + l.B] = YuvToB(y, u);
            if (l.A >= 0) dst[o + l.A] = 0xff;
        }

        /// <summary>WebPYuv444ToRgb/Rgba/...: one Y, U and V sample per pixel (the rescaled path).</summary>
        public static void Yuv444Row(byte[] y, byte[] u, byte[] v, Span<byte> dst, int len, in RgbLayout l)
        {
            int step = l.Step;
            for (int i = 0, o = 0; i < len; i++, o += step) Put(y[i], u[i], v[i], dst, o, l);
        }

        /// <summary>
        /// Point-sampling row (yuv.c ROW_FUNC): each u/v sample covers two pixels.
        /// </summary>
        public static void SampleRow(byte[] yBuf, int yOff, byte[] uvBuf, int uOff, int vOff, Span<byte> dst, int len, in RgbLayout l)
        {
            int step = l.Step;
            int o = 0;
            int pairs = len >> 1;
            for (int i = 0; i < pairs; i++)
            {
                int u = uvBuf[uOff + i], v = uvBuf[vOff + i];
                Put(yBuf[yOff], u, v, dst, o, l);
                Put(yBuf[yOff + 1], u, v, dst, o + step, l);
                yOff += 2;
                o += 2 * step;
            }
            if ((len & 1) != 0)
            {
                Put(yBuf[yOff], uvBuf[uOff + pairs], uvBuf[vOff + pairs], dst, o, l);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint LoadUV(byte u, byte v) => (uint)(u | (v << 16));

        /// <summary>
        /// Fancy upsampler (upsampling.c UPSAMPLE_FUNC): converts a pair of luma rows, interpolating
        /// the chroma of the 'top' and 'cur' chroma rows. If hasBottom is false only the top row is written.
        /// </summary>
        public static void UpsampleLinePair(
            byte[] topY, int topYOff, byte[] bottomY, int bottomYOff, bool hasBottom,
            byte[] topU, int topUOff, byte[] topV, int topVOff,
            byte[] curU, int curUOff, byte[] curV, int curVOff,
            Span<byte> topDst, Span<byte> bottomDst, int len, in RgbLayout l)
        {
            int xstep = l.Step;
            int lastPixelPair = (len - 1) >> 1;
            uint tl_uv = LoadUV(topU[topUOff], topV[topVOff]); // top-left sample
            uint l_uv = LoadUV(curU[curUOff], curV[curVOff]);  // left-sample
            {
                uint uv0 = (3 * tl_uv + l_uv + 0x00020002u) >> 2;
                Put(topY[topYOff], (int)(uv0 & 0xff), (int)(uv0 >> 16), topDst, 0, l);
            }
            if (hasBottom)
            {
                uint uv0 = (3 * l_uv + tl_uv + 0x00020002u) >> 2;
                Put(bottomY[bottomYOff], (int)(uv0 & 0xff), (int)(uv0 >> 16), bottomDst, 0, l);
            }
            for (int x = 1; x <= lastPixelPair; ++x)
            {
                uint t_uv = LoadUV(topU[topUOff + x], topV[topVOff + x]); // top sample
                uint uv = LoadUV(curU[curUOff + x], curV[curVOff + x]);   // sample
                // precompute invariant values associated with first and second diagonals
                uint avg = tl_uv + t_uv + l_uv + uv + 0x00080008u;
                uint diag_12 = (avg + 2 * (t_uv + l_uv)) >> 3;
                uint diag_03 = (avg + 2 * (tl_uv + uv)) >> 3;
                {
                    uint uv0 = (diag_12 + tl_uv) >> 1;
                    uint uv1 = (diag_03 + t_uv) >> 1;
                    Put(topY[topYOff + 2 * x - 1], (int)(uv0 & 0xff), (int)(uv0 >> 16), topDst, (2 * x - 1) * xstep, l);
                    Put(topY[topYOff + 2 * x - 0], (int)(uv1 & 0xff), (int)(uv1 >> 16), topDst, (2 * x - 0) * xstep, l);
                }
                if (hasBottom)
                {
                    uint uv0 = (diag_03 + l_uv) >> 1;
                    uint uv1 = (diag_12 + uv) >> 1;
                    Put(bottomY[bottomYOff + 2 * x - 1], (int)(uv0 & 0xff), (int)(uv0 >> 16), bottomDst, (2 * x - 1) * xstep, l);
                    Put(bottomY[bottomYOff + 2 * x + 0], (int)(uv1 & 0xff), (int)(uv1 >> 16), bottomDst, (2 * x + 0) * xstep, l);
                }
                tl_uv = t_uv;
                l_uv = uv;
            }
            if ((len & 1) == 0)
            {
                {
                    uint uv0 = (3 * tl_uv + l_uv + 0x00020002u) >> 2;
                    Put(topY[topYOff + len - 1], (int)(uv0 & 0xff), (int)(uv0 >> 16), topDst, (len - 1) * xstep, l);
                }
                if (hasBottom)
                {
                    uint uv0 = (3 * l_uv + tl_uv + 0x00020002u) >> 2;
                    Put(bottomY[bottomYOff + len - 1], (int)(uv0 & 0xff), (int)(uv0 >> 16), bottomDst, (len - 1) * xstep, l);
                }
            }
        }
    }
}
