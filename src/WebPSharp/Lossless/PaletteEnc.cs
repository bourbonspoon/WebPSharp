// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2023 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/palette.c/.h.

using System;

namespace WebPSharp.Lossless
{
    internal enum PaletteSorting
    {
        kSortedDefault = 0,
        kMinimizeDelta = 1,
        kModifiedZeng = 2,
        kMinLAFromZeng = 3,
        kMinLAFromDelta = 4,
        kUnusedPalette = 5,
        kPaletteSortingNum = 6,
    }

    internal static class PaletteEnc
    {
        public const int MaxPaletteSize = 256;
        const int ColorHashSize = MaxPaletteSize * 4;
        const int ColorHashRightShift = 22;
        const int MinLAMaxSweeps = 40;

        static uint PaletteComponentDistance(uint v) => v <= 128 ? v : 256 - v;

        static uint PaletteColorDistance(uint col1, uint col2)
        {
            uint diff = LosslessEncDsp.SubPixels(col1, col2);
            const int kMoreWeightForRGBThanForAlpha = 9;
            uint score = PaletteComponentDistance(diff & 0xff);
            score += PaletteComponentDistance((diff >> 8) & 0xff);
            score += PaletteComponentDistance((diff >> 16) & 0xff);
            score *= kMoreWeightForRGBThanForAlpha;
            score += PaletteComponentDistance((diff >> 24) & 0xff);
            return score;
        }

        /// <summary>SearchColorNoIdx: the color must be in sorted[0..numColors).</summary>
        public static int SearchColorNoIdx(uint[] sorted, uint color, int numColors)
        {
            int low = 0, hi = numColors;
            if (sorted[low] == color) return low;
            while (true)
            {
                int mid = (low + hi) >> 1;
                if (sorted[mid] == color) return mid;
                if (sorted[mid] < color) low = mid; else hi = mid;
            }
        }

        /// <summary>PrepareMapToPalette.</summary>
        public static void PrepareMapToPalette(uint[] palette, int numColors, uint[] sorted, uint[] idxMap)
        {
            Array.Copy(palette, sorted, numColors);
            Array.Sort(sorted, 0, numColors);
            for (int i = 0; i < numColors; ++i) idxMap[SearchColorNoIdx(sorted, palette[i], numColors)] = (uint)i;
        }

        /// <summary>GetColorPalette: number of colors (MaxPaletteSize + 1 if more); fills the sorted palette if not null.</summary>
        public static int GetColorPalette(uint[] argbIn, int stride, int width, int height, uint[]? palette) =>
            GetColorPalette(argbIn, 0, stride, width, height, palette);

        /// <summary>As above, for the picture starting at <paramref name="offset"/> (a view, as WebPGetColorPalette on a sub-picture).</summary>
        public static int GetColorPalette(uint[] argbIn, int offset, int stride, int width, int height, uint[]? palette)
        {
            int numColors = 0;
            var inUse = new byte[ColorHashSize];
            var colors = new uint[ColorHashSize];
            int argb = offset;
            uint lastPix = ~argbIn[offset];
            for (int y = 0; y < height; ++y)
            {
                for (int x = 0; x < width; ++x)
                {
                    if (argbIn[argb + x] == lastPix) continue;
                    lastPix = argbIn[argb + x];
                    int key = EncColorCache.HashPix(lastPix, ColorHashRightShift);
                    while (true)
                    {
                        if (inUse[key] == 0)
                        {
                            colors[key] = lastPix;
                            inUse[key] = 1;
                            ++numColors;
                            if (numColors > MaxPaletteSize) return MaxPaletteSize + 1;
                            break;
                        }
                        else if (colors[key] == lastPix)
                        {
                            break;
                        }
                        else
                        {
                            ++key;
                            key &= ColorHashSize - 1;
                        }
                    }
                }
                argb += stride;
            }
            if (palette != null)
            {
                numColors = 0;
                for (int i = 0; i < ColorHashSize; ++i)
                {
                    if (inUse[i] != 0) palette[numColors++] = colors[i];
                }
                Array.Sort(palette, 0, numColors);
            }
            return numColors;
        }

        static bool PaletteHasNonMonotonousDeltas(uint[] palette, int numColors)
        {
            uint predict = 0;
            byte signFound = 0;
            for (int i = 0; i < numColors; ++i)
            {
                uint diff = LosslessEncDsp.SubPixels(palette[i], predict);
                byte rd = (byte)(diff >> 16);
                byte gd = (byte)(diff >> 8);
                byte bd = (byte)diff;
                if (rd != 0) signFound |= (byte)(rd < 0x80 ? 1 : 2);
                if (gd != 0) signFound |= (byte)(gd < 0x80 ? 8 : 16);
                if (bd != 0) signFound |= (byte)(bd < 0x80 ? 64 : 128);
                predict = palette[i];
            }
            return (signFound & (signFound << 1)) != 0;
        }

        static void PaletteSortMinimizeDeltas(uint[] paletteSorted, int numColors, uint[] palette)
        {
            uint predict = 0;
            Array.Copy(paletteSorted, palette, numColors);
            if (!PaletteHasNonMonotonousDeltas(paletteSorted, numColors)) return;
            if (numColors > 17)
            {
                if (palette[0] == 0)
                {
                    --numColors;
                    (palette[numColors], palette[0]) = (palette[0], palette[numColors]);
                }
            }
            for (int i = 0; i < numColors; ++i)
            {
                int bestIx = i;
                uint bestScore = ~0u;
                for (int k = i; k < numColors; ++k)
                {
                    uint curScore = PaletteColorDistance(palette[k], predict);
                    if (bestScore > curScore)
                    {
                        bestScore = curScore;
                        bestIx = k;
                    }
                }
                (palette[bestIx], palette[i]) = (palette[i], palette[bestIx]);
                predict = palette[i];
            }
        }

        static void CoOccurrenceFindMax(uint[] cooccurrence, int numColors, out byte c1, out byte c2)
        {
            uint bestSum = 0;
            c1 = 0;
            for (int i = 0; i < numColors; ++i)
            {
                uint sum = 0;
                for (int j = 0; j < numColors; ++j) sum += cooccurrence[i * numColors + j];
                if (sum > bestSum)
                {
                    bestSum = sum;
                    c1 = (byte)i;
                }
            }
            c2 = 0;
            uint bestCooccurrence = 0;
            for (int i = 0; i < numColors; ++i)
            {
                if (cooccurrence[c1 * numColors + i] > bestCooccurrence)
                {
                    bestCooccurrence = cooccurrence[c1 * numColors + i];
                    c2 = (byte)i;
                }
            }
        }

        static void CoOccurrenceBuild(uint[] argb, int stride, int width, int height, uint[] paletteSorted, int numColors, uint[] cooccurrence)
        {
            var lines = new uint[2 * width];
            int lineTop = 0;
            int lineCurrent = width;
            int src = 0;
            uint prevPix = ~argb[0];
            uint prevIdx = 0;
            for (int y = 0; y < height; ++y)
            {
                for (int x = 0; x < width; ++x)
                {
                    uint pix = argb[src + x];
                    if (pix != prevPix)
                    {
                        prevIdx = (uint)SearchColorNoIdx(paletteSorted, pix, numColors);
                        prevPix = pix;
                    }
                    lines[lineCurrent + x] = prevIdx;
                    if (x > 0 && prevIdx != lines[lineCurrent + x - 1])
                    {
                        uint leftIdx = lines[lineCurrent + x - 1];
                        ++cooccurrence[prevIdx * numColors + leftIdx];
                        ++cooccurrence[leftIdx * numColors + prevIdx];
                    }
                    if (y > 0 && prevIdx != lines[lineTop + x])
                    {
                        uint topIdx = lines[lineTop + x];
                        ++cooccurrence[prevIdx * numColors + topIdx];
                        ++cooccurrence[topIdx * numColors + prevIdx];
                    }
                }
                (lineTop, lineCurrent) = (lineCurrent, lineTop);
                src += stride;
            }
        }

        static void MinLACutProfile(uint[] cooccurrence, int numColors, byte[] order, long[] cut)
        {
            long running = 0;
            cut[0] = 0;
            for (int k = 0; k < numColors; ++k)
            {
                int row = order[k] * numColors;
                long toBefore = 0, toAfter = 0;
                for (int m = 0; m < k; ++m) toBefore += cooccurrence[row + order[m]];
                for (int m = k + 1; m < numColors; ++m) toAfter += cooccurrence[row + order[m]];
                running += toAfter - toBefore;
                cut[k + 1] = running;
            }
        }

        static int ActualColorIdx(byte[] order, int at, int m, int j) => j == m ? order[at] : j < at ? order[j] : order[j + 1];

        static int MinLABestSlot(uint[] cooccurrence, int numColors, int at, long[] cut, byte[] order, ulong[] rowSum)
        {
            int color = order[at];
            int row = color * numColors;
            int m = numColors - 1;
            long totalW = (long)rowSum[color];
            long leftW = 0, leftWr = 0, preV = 0;
            int bestJ = 0;
            long best = long.MaxValue, atCost = 0;
            for (int j = 0; j < numColors; ++j)
            {
                int r = ActualColorIdx(order, at, m, j);
                long own = j * (2 * leftW - totalW) - leftW - 2 * leftWr;
                long straddle = j <= at ? cut[j] - preV : cut[j + 1] - (totalW - preV - cooccurrence[row + order[j]]);
                long cost = own + straddle;
                if (cost < best)
                {
                    best = cost;
                    bestJ = j;
                }
                if (j == at) atCost = cost;
                preV += cooccurrence[row + order[j]];
                leftW += cooccurrence[row + r];
                leftWr += (long)cooccurrence[row + r] * j;
            }
            return atCost == best ? at : bestJ;
        }

        static void PaletteMinLARefine(uint[] cooccurrence, int numColors, byte[] order)
        {
            var cut = new long[MaxPaletteSize + 1];
            var rowSum = new ulong[MaxPaletteSize];
            for (int c = 0; c < numColors; ++c)
            {
                ulong sum = 0;
                for (int u = 0; u < numColors; ++u) sum += cooccurrence[c * numColors + u];
                rowSum[c] = sum;
            }
            MinLACutProfile(cooccurrence, numColors, order, cut);
            for (int sweep = 0; sweep < MinLAMaxSweeps; ++sweep)
            {
                int moved = 0;
                for (int at = 0; at < numColors; ++at)
                {
                    int bestJ = MinLABestSlot(cooccurrence, numColors, at, cut, order, rowSum);
                    if (bestJ != at)
                    {
                        byte color = order[at];
                        if (bestJ > at)
                            Array.Copy(order, at + 1, order, at, bestJ - at);
                        else
                            Array.Copy(order, bestJ, order, bestJ + 1, at - bestJ);
                        order[bestJ] = color;
                        MinLACutProfile(cooccurrence, numColors, order, cut);
                        ++moved;
                    }
                }
                if (moved == 0) break;
            }
        }

        static void PaletteMinLARefineColors(uint[] argb, int stride, int width, int height, uint[] paletteIn, int numColors, uint[] palette)
        {
            var cooccurrence = new uint[numColors * numColors];
            var order = new byte[MaxPaletteSize];
            CoOccurrenceBuild(argb, stride, width, height, paletteIn, numColors, cooccurrence);
            for (int i = 0; i < numColors; ++i) order[i] = (byte)SearchColorNoIdx(paletteIn, palette[i], numColors);
            PaletteMinLARefine(cooccurrence, numColors, order);
            for (int i = 0; i < numColors; ++i) palette[i] = paletteIn[order[i]];
        }

        static void PaletteSortModifiedZeng(uint[] argb, int stride, int width, int height, uint[] paletteIn, int numColors, bool doMinLA, uint[] palette)
        {
            if (numColors <= 1) return;
            var remapping = new byte[MaxPaletteSize];
            var order = new byte[MaxPaletteSize];
            var sumIndex = new byte[MaxPaletteSize];
            var sumSum = new uint[MaxPaletteSize];
            var cooccurrence = new uint[numColors * numColors];
            CoOccurrenceBuild(argb, stride, width, height, paletteIn, numColors, cooccurrence);
            CoOccurrenceFindMax(cooccurrence, numColors, out remapping[0], out remapping[1]);

            int first = 0;
            int last = 1;
            int numSums = numColors - 2;
            if (numSums > 0)
            {
                int bestSum = 0;
                sumIndex[0] = 0;
                sumSum[0] = 0;
                for (int i = 0, j = 0; i < numColors; ++i)
                {
                    if (i == remapping[0] || i == remapping[1]) continue;
                    sumIndex[j] = (byte)i;
                    sumSum[j] = cooccurrence[i * numColors + remapping[0]] + cooccurrence[i * numColors + remapping[1]];
                    if (sumSum[j] > sumSum[bestSum]) bestSum = j;
                    ++j;
                }
                while (numSums > 0)
                {
                    byte bestIndex = sumIndex[bestSum];
                    int delta = 0;
                    int n = numColors - numSums;
                    for (int j = 0; j < n; ++j)
                    {
                        int lJ = remapping[(first + j) % numColors];
                        delta += (n - 1 - 2 * j) * (int)cooccurrence[bestIndex * numColors + lJ];
                    }
                    if (delta > 0)
                    {
                        first = first == 0 ? numColors - 1 : first - 1;
                        remapping[first] = bestIndex;
                    }
                    else
                    {
                        ++last;
                        remapping[last] = bestIndex;
                    }
                    sumIndex[bestSum] = sumIndex[numSums - 1];
                    sumSum[bestSum] = sumSum[numSums - 1];
                    --numSums;
                    bestSum = 0;
                    for (int i = 0; i < numSums; ++i)
                    {
                        sumSum[i] += cooccurrence[bestIndex * numColors + sumIndex[i]];
                        if (sumSum[i] > sumSum[bestSum]) bestSum = i;
                    }
                }
            }
            for (int i = 0; i < numColors; ++i) order[i] = remapping[(first + i) % numColors];
            if (doMinLA) PaletteMinLARefine(cooccurrence, numColors, order);
            for (int i = 0; i < numColors; ++i) palette[i] = paletteIn[order[i]];
        }

        /// <summary>PaletteSort.</summary>
        public static void PaletteSort(PaletteSorting method, uint[] argb, int stride, int width, int height, uint[] paletteSorted, int numColors, uint[] palette)
        {
            if (numColors == 1)
            {
                palette[0] = paletteSorted[0];
                return;
            }
            switch (method)
            {
                case PaletteSorting.kSortedDefault:
                    if (paletteSorted[0] == 0 && numColors > 17)
                    {
                        Array.Copy(paletteSorted, 1, palette, 0, numColors - 1);
                        palette[numColors - 1] = 0;
                    }
                    else
                    {
                        Array.Copy(paletteSorted, palette, numColors);
                    }
                    return;
                case PaletteSorting.kMinimizeDelta:
                    PaletteSortMinimizeDeltas(paletteSorted, numColors, palette);
                    return;
                case PaletteSorting.kModifiedZeng:
                case PaletteSorting.kMinLAFromZeng:
                    PaletteSortModifiedZeng(argb, stride, width, height, paletteSorted, numColors, method == PaletteSorting.kMinLAFromZeng, palette);
                    return;
                case PaletteSorting.kMinLAFromDelta:
                    PaletteSortMinimizeDeltas(paletteSorted, numColors, palette);
                    PaletteMinLARefineColors(argb, stride, width, height, paletteSorted, numColors, palette);
                    return;
            }
        }
    }
}
