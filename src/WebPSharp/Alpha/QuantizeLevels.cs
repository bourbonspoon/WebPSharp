// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/quant_levels_utils.c.

namespace WebPSharp.Alpha
{
    internal static class QuantLevels
    {
        const int NumSymbols = 256;
        const int MaxIter = 6;
        const double ErrorThreshold = 1e-4;

        /// <summary>QuantizeLevels: reduces data (width x height) to at most numLevels values. Returns false on bad arguments.</summary>
        public static bool QuantizeLevels(byte[] data, int width, int height, int numLevels, out ulong sse)
        {
            sse = 0;
            var freq = new int[NumSymbols];
            var qLevel = new int[NumSymbols];
            var invQLevel = new double[NumSymbols];
            int minS = 255, maxS = 0;
            double lastErr = 1e38, err = 0.0;
            if (width <= 0 || height <= 0) return false;
            if (numLevels < 2 || numLevels > 256) return false;

            long dataSize = (long)height * width;
            double errThreshold = ErrorThreshold * dataSize;
            int numLevelsIn = 0;
            for (long n = 0; n < dataSize; ++n)
            {
                byte v = data[n];
                numLevelsIn += freq[v] == 0 ? 1 : 0;
                if (minS > v) minS = v;
                if (maxS < v) maxS = v;
                ++freq[v];
            }
            if (numLevelsIn > numLevels)
            {
                for (int i = 0; i < numLevels; ++i)
                    invQLevel[i] = minS + (double)(maxS - minS) * i / (numLevels - 1);
                qLevel[minS] = 0;
                qLevel[maxS] = numLevels - 1;

                var qSum = new double[NumSymbols];
                var qCount = new double[NumSymbols];
                for (int iter = 0; iter < MaxIter; ++iter)
                {
                    System.Array.Clear(qSum, 0, NumSymbols);
                    System.Array.Clear(qCount, 0, NumSymbols);
                    int slot = 0;
                    for (int s = minS; s <= maxS; ++s)
                    {
                        while (slot < numLevels - 1 && 2 * s > invQLevel[slot] + invQLevel[slot + 1]) ++slot;
                        if (freq[s] > 0)
                        {
                            qSum[slot] += s * freq[s];
                            qCount[slot] += freq[s];
                        }
                        qLevel[s] = slot;
                    }
                    if (numLevels > 2)
                    {
                        for (slot = 1; slot < numLevels - 1; ++slot)
                        {
                            double count = qCount[slot];
                            if (count > 0.0) invQLevel[slot] = qSum[slot] / count;
                        }
                    }
                    err = 0.0;
                    for (int s = minS; s <= maxS; ++s)
                    {
                        double error = s - invQLevel[qLevel[s]];
                        err += freq[s] * error * error;
                    }
                    if (lastErr - err < errThreshold) break;
                    lastErr = err;
                }
                var map = new byte[NumSymbols];
                for (int s = minS; s <= maxS; ++s)
                {
                    int slot = qLevel[s];
                    map[s] = (byte)(invQLevel[slot] + .5);
                }
                for (long n = 0; n < dataSize; ++n) data[n] = map[data[n]];
            }
            sse = (ulong)err;
            return true;
        }
    }
}
