// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2015 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/near_lossless_enc.c.

using System;

namespace WebPSharp.Lossless
{
    internal static class NearLosslessEnc
    {
        const int MinDimForNearLossless = 64;

        static uint FindClosestDiscretized(uint a, int bits)
        {
            uint mask = (1u << bits) - 1;
            uint biased = a + (mask >> 1) + ((a >> bits) & 1);
            if (biased > 0xff) return 0xff;
            return biased & ~mask;
        }

        static uint ClosestDiscretizedArgb(uint a, int bits) =>
            (FindClosestDiscretized(a >> 24, bits) << 24) |
            (FindClosestDiscretized((a >> 16) & 0xff, bits) << 16) |
            (FindClosestDiscretized((a >> 8) & 0xff, bits) << 8) |
            FindClosestDiscretized(a & 0xff, bits);

        static bool IsNear(uint a, uint b, int limit)
        {
            for (int k = 0; k < 4; ++k)
            {
                int delta = (int)((a >> (k * 8)) & 0xff) - (int)((b >> (k * 8)) & 0xff);
                if (delta >= limit || delta <= -limit) return false;
            }
            return true;
        }

        static bool IsSmooth(uint[] buf, int prevRow, int currRow, int nextRow, int ix, int limit) =>
            IsNear(buf[currRow + ix], buf[currRow + ix - 1], limit) &&
            IsNear(buf[currRow + ix], buf[currRow + ix + 1], limit) &&
            IsNear(buf[currRow + ix], buf[prevRow + ix], limit) &&
            IsNear(buf[currRow + ix], buf[nextRow + ix], limit);

        static void NearLossless(int xsize, int ysize, uint[] argbSrc, int src, int stride, int limitBits, uint[] copyBuffer, uint[] argbDst)
        {
            int limit = 1 << limitBits;
            int prevRow = 0;
            int currRow = xsize;
            int nextRow = 2 * xsize;
            int dst = 0;
            Array.Copy(argbSrc, src, copyBuffer, currRow, xsize);
            Array.Copy(argbSrc, src + stride, copyBuffer, nextRow, xsize);
            for (int y = 0; y < ysize; ++y, src += stride, dst += xsize)
            {
                if (y == 0 || y == ysize - 1)
                {
                    Array.Copy(argbSrc, src, argbDst, dst, xsize);
                }
                else
                {
                    Array.Copy(argbSrc, src + stride, copyBuffer, nextRow, xsize);
                    argbDst[dst] = argbSrc[src];
                    argbDst[dst + xsize - 1] = argbSrc[src + xsize - 1];
                    for (int x = 1; x < xsize - 1; ++x)
                    {
                        if (IsSmooth(copyBuffer, prevRow, currRow, nextRow, x, limit))
                            argbDst[dst + x] = copyBuffer[currRow + x];
                        else
                            argbDst[dst + x] = ClosestDiscretizedArgb(copyBuffer[currRow + x], limitBits);
                    }
                }
                int temp = prevRow;
                prevRow = currRow;
                currRow = nextRow;
                nextRow = temp;
            }
        }

        /// <summary>VP8ApplyNearLossless: argbDst gets width * height pixels.</summary>
        public static void Apply(uint[] picArgb, int picStride, int xsize, int ysize, int quality, uint[] argbDst)
        {
            int limitBits = LosslessEncDsp.NearLosslessBits(quality);
            if ((xsize < MinDimForNearLossless && ysize < MinDimForNearLossless) || ysize < 3)
            {
                for (int i = 0; i < ysize; ++i) Array.Copy(picArgb, i * picStride, argbDst, i * xsize, xsize);
                return;
            }
            var copyBuffer = new uint[xsize * 3];
            NearLossless(xsize, ysize, picArgb, 0, picStride, limitBits, copyBuffer, argbDst);
            for (int i = limitBits - 1; i != 0; --i)
                NearLossless(xsize, ysize, argbDst, 0, xsize, i, copyBuffer, argbDst);
        }
    }
}
