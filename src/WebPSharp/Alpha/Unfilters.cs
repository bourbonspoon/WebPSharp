// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dsp/filters.c (the unfilters, portable C) and the WEBP_FILTER_TYPE enum of src/dsp/dsp.h.

using System;

namespace WebPSharp.Alpha
{
    internal enum FilterType
    {
        None = 0,
        Horizontal = 1,
        Vertical = 2,
        Gradient = 3,
        Last = 4,
    }

    internal static class Unfilters
    {
        /// <summary>
        /// WebPUnfilters[filter](prev, in, out, width). prevOff = -1 means no previous row (NULL).
        /// in and out may be the same row (in-place), as libwebp allows.
        /// </summary>
        public static void Unfilter(FilterType filter, byte[] prev, int prevOff, byte[] inp, int inOff, byte[] outp, int outOff, int width)
        {
            switch (filter)
            {
                case FilterType.None:
                    if (outp != inp || outOff != inOff) Buffer.BlockCopy(inp, inOff, outp, outOff, width);
                    break;
                case FilterType.Horizontal:
                    HorizontalUnfilter(prev, prevOff, inp, inOff, outp, outOff, width);
                    break;
                case FilterType.Vertical:
                    if (prevOff < 0)
                    {
                        HorizontalUnfilter(prev, -1, inp, inOff, outp, outOff, width);
                    }
                    else
                    {
                        for (int i = 0; i < width; ++i) outp[outOff + i] = (byte)(prev[prevOff + i] + inp[inOff + i]);
                    }
                    break;
                case FilterType.Gradient:
                    if (prevOff < 0)
                    {
                        HorizontalUnfilter(prev, -1, inp, inOff, outp, outOff, width);
                    }
                    else
                    {
                        byte top = prev[prevOff], topLeft = top, left = top;
                        for (int i = 0; i < width; ++i)
                        {
                            top = prev[prevOff + i]; // read first, in case prev == out
                            left = (byte)(inp[inOff + i] + GradientPredictor(left, top, topLeft));
                            topLeft = top;
                            outp[outOff + i] = left;
                        }
                    }
                    break;
            }
        }

        static void HorizontalUnfilter(byte[] prev, int prevOff, byte[] inp, int inOff, byte[] outp, int outOff, int width)
        {
            byte pred = prevOff < 0 ? (byte)0 : prev[prevOff];
            for (int i = 0; i < width; ++i)
            {
                outp[outOff + i] = (byte)(pred + inp[inOff + i]);
                pred = outp[outOff + i];
            }
        }

        static int GradientPredictor(byte a, byte b, byte c)
        {
            int g = a + b - c;
            return (g & ~0xff) == 0 ? g : g < 0 ? 0 : 255; // clip to 8bit
        }
    }
}
