// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dsp/lossless.c, lossless.h, lossless_common.h (portable C only).

using System;
using System.Runtime.CompilerServices;

namespace WebPSharp.Lossless
{
    internal static class VP8LConstants
    {
        public const int HuffmanCodesPerMetaCode = 5;
        public const int NumLiteralCodes = 256;
        public const int NumLengthCodes = 24;
        public const int NumDistanceCodes = 40;
        public const int MaxCacheBits = 11;
        public const int MinHuffmanBits = 2;
        public const int NumHuffmanBits = 3;
        public const int MinTransformBits = 2;
        public const int NumTransformBits = 3;
        public const int NumTransforms = 4;
        public const int MaxLengthBits = 12;
        public const int MaxLength = (1 << MaxLengthBits) - 1;
        public const int DefaultCodeLength = 8;
        public const uint ArgbBlack = 0xff000000u;
    }

    internal enum VP8LImageTransformType
    {
        Predictor = 0,
        CrossColor = 1,
        SubtractGreen = 2,
        ColorIndexing = 3,
    }

    internal sealed class VP8LTransform
    {
        public VP8LImageTransformType Type;
        public int Bits;   // subsampling bits defining the transform window
        public int XSize;  // transform window X size
        public int YSize;  // transform window Y size
        public uint[] Data = Array.Empty<uint>();
    }

    internal static class LosslessDsp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int SubSampleSize(int size, int samplingBits) =>
            (int)(((uint)size + (1u << samplingBits) - 1) >> samplingBits);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint AddPixels(uint a, uint b)
        {
            uint alphaAndGreen = (a & 0xff00ff00u) + (b & 0xff00ff00u);
            uint redAndBlue = (a & 0x00ff00ffu) + (b & 0x00ff00ffu);
            return (alphaAndGreen & 0xff00ff00u) | (redAndBlue & 0x00ff00ffu);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Average2(uint a0, uint a1) => (((a0 ^ a1) & 0xfefefefeu) >> 1) + (a0 & a1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Average3(uint a0, uint a1, uint a2) => Average2(Average2(a0, a2), a1);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Average4(uint a0, uint a1, uint a2, uint a3) => Average2(Average2(a0, a1), Average2(a2, a3));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Clip255(uint a) => a < 256 ? a : ~a >> 24;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint AddSubtractComponentFull(int a, int b, int c) => Clip255((uint)(a + b - c));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint ClampedAddSubtractFull(uint c0, uint c1, uint c2)
        {
            uint a = AddSubtractComponentFull((int)(c0 >> 24), (int)(c1 >> 24), (int)(c2 >> 24));
            uint r = AddSubtractComponentFull((int)((c0 >> 16) & 0xff), (int)((c1 >> 16) & 0xff), (int)((c2 >> 16) & 0xff));
            uint g = AddSubtractComponentFull((int)((c0 >> 8) & 0xff), (int)((c1 >> 8) & 0xff), (int)((c2 >> 8) & 0xff));
            uint b = AddSubtractComponentFull((int)(c0 & 0xff), (int)(c1 & 0xff), (int)(c2 & 0xff));
            return (a << 24) | (r << 16) | (g << 8) | b;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint AddSubtractComponentHalf(int a, int b) => Clip255((uint)(a + (a - b) / 2));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint ClampedAddSubtractHalf(uint c0, uint c1, uint c2)
        {
            uint ave = Average2(c0, c1);
            uint a = AddSubtractComponentHalf((int)(ave >> 24), (int)(c2 >> 24));
            uint r = AddSubtractComponentHalf((int)((ave >> 16) & 0xff), (int)((c2 >> 16) & 0xff));
            uint g = AddSubtractComponentHalf((int)((ave >> 8) & 0xff), (int)((c2 >> 8) & 0xff));
            uint b = AddSubtractComponentHalf((int)(ave & 0xff), (int)(c2 & 0xff));
            return (a << 24) | (r << 16) | (g << 8) | b;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Sub3(int a, int b, int c)
        {
            int pb = b - c;
            int pa = a - c;
            return Math.Abs(pb) - Math.Abs(pa);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Select(uint a, uint b, uint c)
        {
            int paMinusPb =
                Sub3((int)(a >> 24), (int)(b >> 24), (int)(c >> 24)) +
                Sub3((int)((a >> 16) & 0xff), (int)((b >> 16) & 0xff), (int)((c >> 16) & 0xff)) +
                Sub3((int)((a >> 8) & 0xff), (int)((b >> 8) & 0xff), (int)((c >> 8) & 0xff)) +
                Sub3((int)(a & 0xff), (int)(b & 0xff), (int)(c & 0xff));
            return paMinusPb <= 0 ? a : b;
        }

        /// <summary>
        /// PredictorAdd{mode}_C over num pixels: out[o + x] = in[i + x] + pred(left = out[o + x - 1], top = out[u + x ...]).
        /// in/out may be the same array (in-place), as in libwebp. One switch per run of pixels.
        /// </summary>
        static void PredictorAdd(int mode, uint[] inp, int i, uint[] outp, int u, int n, int o)
        {
            int x;
            switch (mode)
            {
                case 0:
                default: // 14, 15: padding sentinels = mode 0
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], VP8LConstants.ArgbBlack);
                    break;
                case 1:
                {
                    uint left = outp[o - 1];
                    for (x = 0; x < n; ++x) outp[o + x] = left = AddPixels(inp[i + x], left);
                    break;
                }
                case 2:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], outp[u + x]);
                    break;
                case 3:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], outp[u + x + 1]);
                    break;
                case 4:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], outp[u + x - 1]);
                    break;
                case 5:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], Average3(outp[o + x - 1], outp[u + x], outp[u + x + 1]));
                    break;
                case 6:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], Average2(outp[o + x - 1], outp[u + x - 1]));
                    break;
                case 7:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], Average2(outp[o + x - 1], outp[u + x]));
                    break;
                case 8:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], Average2(outp[u + x - 1], outp[u + x]));
                    break;
                case 9:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], Average2(outp[u + x], outp[u + x + 1]));
                    break;
                case 10:
                    for (x = 0; x < n; ++x)
                        outp[o + x] = AddPixels(inp[i + x], Average4(outp[o + x - 1], outp[u + x - 1], outp[u + x], outp[u + x + 1]));
                    break;
                case 11:
                    for (x = 0; x < n; ++x) outp[o + x] = AddPixels(inp[i + x], Select(outp[u + x], outp[o + x - 1], outp[u + x - 1]));
                    break;
                case 12:
                    for (x = 0; x < n; ++x)
                        outp[o + x] = AddPixels(inp[i + x], ClampedAddSubtractFull(outp[o + x - 1], outp[u + x], outp[u + x - 1]));
                    break;
                case 13:
                    for (x = 0; x < n; ++x)
                        outp[o + x] = AddPixels(inp[i + x], ClampedAddSubtractHalf(outp[o + x - 1], outp[u + x], outp[u + x - 1]));
                    break;
            }
        }

        static void PredictorInverseTransform(VP8LTransform transform, int yStart, int yEnd, uint[] inp, int i, uint[] outp, int o)
        {
            int width = transform.XSize;
            if (yStart == 0)
            {
                // First row follows the L (mode=1) mode.
                PredictorAdd(0, inp, i, outp, 0, 1, o);
                PredictorAdd(1, inp, i + 1, outp, 0, width - 1, o + 1);
                i += width;
                o += width;
                ++yStart;
            }

            int y = yStart;
            int tileWidth = 1 << transform.Bits;
            int mask = tileWidth - 1;
            int tilesPerRow = SubSampleSize(width, transform.Bits);
            uint[] data = transform.Data;
            int predModeBase = (y >> transform.Bits) * tilesPerRow;

            while (y < yEnd)
            {
                int predModeSrc = predModeBase;
                int x = 1;
                // First pixel follows the T (mode=2) mode.
                PredictorAdd(2, inp, i, outp, o - width, 1, o);
                while (x < width)
                {
                    int mode = (int)((data[predModeSrc++] >> 8) & 0xf);
                    int xEnd = (x & ~mask) + tileWidth;
                    if (xEnd > width) xEnd = width;
                    PredictorAdd(mode, inp, i + x, outp, o + x - width, xEnd - x, o + x);
                    x = xEnd;
                }
                i += width;
                o += width;
                ++y;
                if ((y & mask) == 0) predModeBase += tilesPerRow;
            }
        }

        // VP8LAddGreenToBlueAndRed_C
        static void AddGreenToBlueAndRed(uint[] src, int s, int numPixels, uint[] dst, int d)
        {
            for (int k = 0; k < numPixels; ++k)
            {
                uint argb = src[s + k];
                uint green = (argb >> 8) & 0xff;
                uint redBlue = argb & 0x00ff00ffu;
                redBlue += (green << 16) | green;
                redBlue &= 0x00ff00ffu;
                dst[d + k] = (argb & 0xff00ff00u) | redBlue;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int ColorTransformDelta(sbyte colorPred, sbyte color) => (colorPred * color) >> 5;

        // VP8LTransformColorInverse_C, with the multipliers unpacked from a color code.
        static void TransformColorInverse(uint colorCode, uint[] src, int s, int numPixels, uint[] dst, int d)
        {
            sbyte greenToRed = (sbyte)(colorCode & 0xff);
            sbyte greenToBlue = (sbyte)((colorCode >> 8) & 0xff);
            sbyte redToBlue = (sbyte)((colorCode >> 16) & 0xff);
            for (int k = 0; k < numPixels; ++k)
            {
                uint argb = src[s + k];
                sbyte green = (sbyte)(argb >> 8);
                uint red = argb >> 16;
                int newRed = (int)(red & 0xff);
                int newBlue = (int)(argb & 0xff);
                newRed += ColorTransformDelta(greenToRed, green);
                newRed &= 0xff;
                newBlue += ColorTransformDelta(greenToBlue, green);
                newBlue += ColorTransformDelta(redToBlue, (sbyte)newRed);
                newBlue &= 0xff;
                dst[d + k] = (argb & 0xff00ff00u) | ((uint)newRed << 16) | (uint)newBlue;
            }
        }

        static void ColorSpaceInverseTransform(VP8LTransform transform, int yStart, int yEnd, uint[] src, int s, uint[] dst, int d)
        {
            int width = transform.XSize;
            int tileWidth = 1 << transform.Bits;
            int mask = tileWidth - 1;
            int safeWidth = width & ~mask;
            int remainingWidth = width - safeWidth;
            int tilesPerRow = SubSampleSize(width, transform.Bits);
            int y = yStart;
            uint[] data = transform.Data;
            int predRow = (y >> transform.Bits) * tilesPerRow;

            while (y < yEnd)
            {
                int pred = predRow;
                int srcSafeEnd = s + safeWidth;
                int srcEnd = s + width;
                while (s < srcSafeEnd)
                {
                    TransformColorInverse(data[pred++], src, s, tileWidth, dst, d);
                    s += tileWidth;
                    d += tileWidth;
                }
                if (s < srcEnd)
                {
                    TransformColorInverse(data[pred++], src, s, remainingWidth, dst, d);
                    s += remainingWidth;
                    d += remainingWidth;
                }
                ++y;
                if ((y & mask) == 0) predRow += tilesPerRow;
            }
        }

        // ColorIndexInverseTransform_C (32b): src indices are in the green channel.
        static void ColorIndexInverseTransform(VP8LTransform transform, int yStart, int yEnd, uint[] src, int s, uint[] dst, int d)
        {
            int bitsPerPixel = 8 >> transform.Bits;
            int width = transform.XSize;
            uint[] colorMap = transform.Data;
            if (bitsPerPixel < 8)
            {
                int pixelsPerByte = 1 << transform.Bits;
                uint bitMask = (1u << bitsPerPixel) - 1;
                for (int y = yStart; y < yEnd; ++y)
                {
                    uint packed = 0;
                    for (int x = 0; x < width; ++x)
                    {
                        if ((x & (pixelsPerByte - 1)) == 0) packed = (src[s++] >> 8) & 0xff;
                        dst[d++] = colorMap[packed & bitMask];
                        packed >>= bitsPerPixel;
                    }
                }
            }
            else
            {
                // MapARGB_C
                for (int y = yStart; y < yEnd; ++y)
                {
                    for (int x = 0; x < width; ++x) dst[d++] = colorMap[(src[s++] >> 8) & 0xff];
                }
            }
        }

        /// <summary>VP8LColorIndexInverseTransformAlpha: 8-bit indices to 8-bit alpha (green of the palette).</summary>
        public static void ColorIndexInverseTransformAlpha(VP8LTransform transform, int yStart, int yEnd, byte[] src, int s, byte[] dst, int d)
        {
            int bitsPerPixel = 8 >> transform.Bits;
            int width = transform.XSize;
            uint[] colorMap = transform.Data;
            if (bitsPerPixel < 8)
            {
                int pixelsPerByte = 1 << transform.Bits;
                uint bitMask = (1u << bitsPerPixel) - 1;
                for (int y = yStart; y < yEnd; ++y)
                {
                    uint packed = 0;
                    for (int x = 0; x < width; ++x)
                    {
                        if ((x & (pixelsPerByte - 1)) == 0) packed = src[s++];
                        dst[d++] = (byte)(colorMap[packed & bitMask] >> 8);
                        packed >>= bitsPerPixel;
                    }
                }
            }
            else
            {
                // MapAlpha_C
                for (int y = yStart; y < yEnd; ++y)
                {
                    for (int x = 0; x < width; ++x) dst[d++] = (byte)(colorMap[src[s++]] >> 8);
                }
            }
        }

        /// <summary>
        /// VP8LInverseTransform: rows [rowStart, rowEnd) from inp[i..] to outp[o..]. outp[o - width .. o)
        /// must hold the previous output row (the predictor's top row); it is updated for the next call.
        /// </summary>
        public static void InverseTransform(VP8LTransform transform, int rowStart, int rowEnd, uint[] inp, int i, uint[] outp, int o)
        {
            int width = transform.XSize;
            switch (transform.Type)
            {
                case VP8LImageTransformType.SubtractGreen:
                    AddGreenToBlueAndRed(inp, i, (rowEnd - rowStart) * width, outp, o);
                    break;
                case VP8LImageTransformType.Predictor:
                    PredictorInverseTransform(transform, rowStart, rowEnd, inp, i, outp, o);
                    if (rowEnd != transform.YSize)
                    {
                        // The last predicted row is the top row for the next call.
                        Array.Copy(outp, o + (rowEnd - rowStart - 1) * width, outp, o - width, width);
                    }
                    break;
                case VP8LImageTransformType.CrossColor:
                    ColorSpaceInverseTransform(transform, rowStart, rowEnd, inp, i, outp, o);
                    break;
                case VP8LImageTransformType.ColorIndexing:
                    if (inp == outp && i == o && transform.Bits > 0)
                    {
                        // Move packed pixels to the end of the unpacked region, so unpacking can happen in place.
                        int outStride = (rowEnd - rowStart) * width;
                        int inStride = (rowEnd - rowStart) * SubSampleSize(transform.XSize, transform.Bits);
                        int src = o + outStride - inStride;
                        Array.Copy(outp, o, outp, src, inStride);
                        ColorIndexInverseTransform(transform, rowStart, rowEnd, outp, src, outp, o);
                    }
                    else
                    {
                        ColorIndexInverseTransform(transform, rowStart, rowEnd, inp, i, outp, o);
                    }
                    break;
            }
        }
    }
}
