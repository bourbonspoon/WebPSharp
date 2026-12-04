// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dsp/filters.c (forward filters, portable C) and src/utils/filters_utils.c.

using System;

namespace WebPSharp.Alpha
{
    internal static class AlphaFiltersEnc
    {
        // WEBP_FILTER_TYPE
        public const int FilterNone = 0, FilterHorizontal = 1, FilterVertical = 2, FilterGradient = 3, FilterLast = 4,
                         FilterBest = 5, FilterFast = 6;

        static void PredictLine(byte[] src, int s, byte[] pred, int p, byte[] dst, int d, int length)
        {
            for (int i = 0; i < length; ++i) dst[d + i] = (byte)(src[s + i] - pred[p + i]);
        }

        static void HorizontalFilter(byte[] input, int width, int height, int stride, byte[] output)
        {
            int inp = 0, preds = 0, outp = 0;
            output[0] = input[0];
            PredictLine(input, inp + 1, input, preds, output, outp + 1, width - 1);
            preds += stride;
            inp += stride;
            outp += stride;
            for (int row = 1; row < height; ++row)
            {
                PredictLine(input, inp, input, preds - stride, output, outp, 1);
                PredictLine(input, inp + 1, input, preds, output, outp + 1, width - 1);
                preds += stride;
                inp += stride;
                outp += stride;
            }
        }

        static void VerticalFilter(byte[] input, int width, int height, int stride, byte[] output)
        {
            int inp = 0, preds = 0, outp = 0;
            output[0] = input[0];
            PredictLine(input, inp + 1, input, preds, output, outp + 1, width - 1);
            inp += stride;
            outp += stride;
            for (int row = 1; row < height; ++row)
            {
                PredictLine(input, inp, input, preds, output, outp, width);
                preds += stride;
                inp += stride;
                outp += stride;
            }
        }

        static int GradientPredictor(byte a, byte b, byte c)
        {
            int g = a + b - c;
            return (g & ~0xff) == 0 ? g : g < 0 ? 0 : 255;
        }

        static void GradientFilter(byte[] input, int width, int height, int stride, byte[] output)
        {
            int inp = 0, preds = 0, outp = 0;
            output[0] = input[0];
            PredictLine(input, inp + 1, input, preds, output, outp + 1, width - 1);
            preds += stride;
            inp += stride;
            outp += stride;
            for (int row = 1; row < height; ++row)
            {
                PredictLine(input, inp, input, preds - stride, output, outp, 1);
                for (int w = 1; w < width; ++w)
                {
                    int pred = GradientPredictor(input[preds + w - 1], input[preds + w - stride], input[preds + w - stride - 1]);
                    output[outp + w] = (byte)(input[inp + w] - pred);
                }
                preds += stride;
                inp += stride;
                outp += stride;
            }
        }

        /// <summary>WebPFilters[filter]: false for WEBP_FILTER_NONE (no filter function).</summary>
        public static bool Apply(int filter, byte[] data, int width, int height, int stride, byte[] filteredData)
        {
            switch (filter)
            {
                case FilterHorizontal: HorizontalFilter(data, width, height, stride, filteredData); return true;
                case FilterVertical: VerticalFilter(data, width, height, stride, filteredData); return true;
                case FilterGradient: GradientFilter(data, width, height, stride, filteredData); return true;
                default: return false;
            }
        }

        /// <summary>WebPEstimateBestFilter: data is width x height, stride width.</summary>
        public static int EstimateBestFilter(byte[] data, int width, int height)
        {
            const int SMAX = 16;
            var bins = new int[FilterLast * SMAX];
            for (int j = 2; j < height - 1; j += 2)
            {
                int p = j * width;
                int mean = data[p];
                for (int i = 2; i < width - 1; i += 2)
                {
                    int diff0 = Math.Abs(data[p + i] - mean) >> 4;
                    int diff1 = Math.Abs(data[p + i] - data[p + i - 1]) >> 4;
                    int diff2 = Math.Abs(data[p + i] - data[p + i - width]) >> 4;
                    int gradPred = GradientPredictor(data[p + i - 1], data[p + i - width], data[p + i - width - 1]);
                    int diff3 = Math.Abs(data[p + i] - gradPred) >> 4;
                    bins[FilterNone * SMAX + diff0] = 1;
                    bins[FilterHorizontal * SMAX + diff1] = 1;
                    bins[FilterVertical * SMAX + diff2] = 1;
                    bins[FilterGradient * SMAX + diff3] = 1;
                    mean = (3 * mean + data[p + i] + 2) >> 2;
                }
            }
            int bestFilter = FilterNone;
            int bestScore = 0x7fffffff;
            for (int filter = FilterNone; filter < FilterLast; ++filter)
            {
                int score = 0;
                for (int i = 0; i < SMAX; ++i)
                {
                    if (bins[filter * SMAX + i] > 0) score += i;
                }
                if (score < bestScore)
                {
                    bestScore = score;
                    bestFilter = filter;
                }
            }
            return bestFilter;
        }
    }
}
