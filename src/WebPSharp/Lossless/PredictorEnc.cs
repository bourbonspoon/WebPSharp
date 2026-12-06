// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2016 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/predictor_enc.c.

using System;
using System.Runtime.CompilerServices;
using WebPSharp.Encoder;

namespace WebPSharp.Lossless
{
    internal static class PredictorEnc
    {
        const int HistoSize = 4 * 256;
        const long kSpatialPredictorBias = 15L << LosslessEncDsp.Log2PrecisionBits;
        const int kPredLowEffort = 11;
        const uint kMaskAlpha = 0xff000000;
        const int kNumPredModes = 14;
        const uint ArgbBlack = 0xff000000;
        public const int MaxTransformBits = 2 + (1 << 3) - 1; // MIN_TRANSFORM_BITS + (1 << NUM_TRANSFORM_BITS) - 1

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int GetMin(int a, int b) => a > b ? b : a;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int GetMax(int a, int b) => a < b ? b : a;

        static long PredictionCostBias(uint[] counts, int c, ulong weight0, ulong expVal)
        {
            const int significantSymbols = 256 >> 4;
            const ulong expDecayFactor = 6;
            ulong bits = (weight0 * counts[c]) << LosslessEncDsp.Log2PrecisionBits;
            expVal <<= LosslessEncDsp.Log2PrecisionBits;
            for (int i = 1; i < significantSymbols; ++i)
            {
                bits += (ulong)LosslessEncDsp.DivRound((long)(expVal * (counts[c + i] + counts[c + 256 - i])), 100);
                expVal = (ulong)LosslessEncDsp.DivRound((long)(expDecayFactor * expVal), 10);
            }
            return -LosslessEncDsp.DivRound((long)bits, 10);
        }

        static long PredictionCostSpatialHistogram(uint[] accumulated, int a, uint[] tile, int t, int mode, int leftMode, int aboveMode, uint diffMask)
        {
            long retval = 0;
            for (int i = 0; i < 4; ++i)
            {
                if (((diffMask >> i) & 1) != 0)
                {
                    const ulong kExpValue = 94;
                    retval += PredictionCostBias(tile, t + i * 256, 1, kExpValue);
                    retval += (long)LosslessEncDsp.CombinedShannonEntropy(tile, t + i * 256, accumulated, a + i * 256);
                }
            }
            if (mode == leftMode) retval -= kSpatialPredictorBias;
            if (mode == aboveMode) retval -= kSpatialPredictorBias;
            return retval;
        }

        static void UpdateHisto(uint[] histoArgb, int h, uint[] residuals, int maxX, uint diffMask)
        {
            for (int plane = 0; plane < 4; ++plane)
            {
                if (((diffMask >> plane) & 1) != 0)
                {
                    int histo = h + plane * 256;
                    int shift = (3 - plane) * 8;
                    for (int x = 0; x < maxX; ++x) ++histoArgb[histo + ((residuals[x] >> shift) & 0xff)];
                }
            }
        }

        static uint GetPlaneDiffMask(uint[] argb, int width, int height, int maxQuantization, bool exact, out int minMode)
        {
            int n = width * height;
            uint first = argb[0];
            uint hasDiff = 0;
            uint diffMask = 0;
            minMode = 0;
            if (maxQuantization > 1) return 0xf;
            for (int i = 1; i < n; ++i) hasDiff |= argb[i] ^ first;
            if (!exact)
            {
                if ((hasDiff & 0xff000000u) == 0)
                {
                    if ((first & 0xff000000u) == 0)
                    {
                        minMode = 1;
                        return 0;
                    }
                }
                else
                {
                    hasDiff |= first & 0x00ffffffu;
                }
            }
            if ((hasDiff & 0xff000000u) != 0) diffMask |= 1;
            if ((hasDiff & 0x00ff0000u) != 0) diffMask |= 2;
            if ((hasDiff & 0x0000ff00u) != 0) diffMask |= 4;
            if ((hasDiff & 0x000000ffu) != 0) diffMask |= 8;
            for (int i = 0; i < 4; ++i)
            {
                if (((diffMask >> i) & 1) == 0)
                {
                    uint mask = 0xff000000u >> (8 * i);
                    if ((first & mask) != (ArgbBlack & mask)) minMode = 1;
                }
            }
            return diffMask;
        }

        static void PredictBatch(int mode, int xStart, int y, int numPixels, uint[] rows, int current, int upper, uint[] outp, int o)
        {
            if (xStart == 0)
            {
                if (y == 0)
                    LosslessEncDsp.PredictorSub(0, rows, current, rows, 0, 1, outp, o);
                else
                    LosslessEncDsp.PredictorSub(2, rows, current, rows, upper, 1, outp, o);
                ++xStart;
                ++o;
                --numPixels;
            }
            if (y == 0)
                LosslessEncDsp.PredictorSub(1, rows, current + xStart, rows, 0, numPixels, outp, o);
            else
                LosslessEncDsp.PredictorSub(mode, rows, current + xStart, rows, upper + xStart, numPixels, outp, o);
        }

        // ------------------------------------------------------------------ near lossless

        static int MaxDiffBetweenPixels(uint p1, uint p2)
        {
            int diffA = Math.Abs((int)(p1 >> 24) - (int)(p2 >> 24));
            int diffR = Math.Abs((int)((p1 >> 16) & 0xff) - (int)((p2 >> 16) & 0xff));
            int diffG = Math.Abs((int)((p1 >> 8) & 0xff) - (int)((p2 >> 8) & 0xff));
            int diffB = Math.Abs((int)(p1 & 0xff) - (int)(p2 & 0xff));
            return GetMax(GetMax(diffA, diffR), GetMax(diffG, diffB));
        }

        static int MaxDiffAroundPixel(uint current, uint up, uint down, uint left, uint right)
        {
            int diffUp = MaxDiffBetweenPixels(current, up);
            int diffDown = MaxDiffBetweenPixels(current, down);
            int diffLeft = MaxDiffBetweenPixels(current, left);
            int diffRight = MaxDiffBetweenPixels(current, right);
            return GetMax(GetMax(diffUp, diffDown), GetMax(diffLeft, diffRight));
        }

        static uint AddGreenToBlueAndRed(uint argb)
        {
            uint green = (argb >> 8) & 0xff;
            uint redBlue = argb & 0x00ff00ffu;
            redBlue += (green << 16) | green;
            redBlue &= 0x00ff00ffu;
            return (argb & 0xff00ff00u) | redBlue;
        }

        static void MaxDiffsForRow(int width, int stride, uint[] argb, int a, byte[] maxDiffs, int md, bool usedSubtractGreen)
        {
            if (width <= 2) return;
            uint current = argb[a];
            uint right = argb[a + 1];
            if (usedSubtractGreen)
            {
                current = AddGreenToBlueAndRed(current);
                right = AddGreenToBlueAndRed(right);
            }
            for (int x = 1; x < width - 1; ++x)
            {
                uint up = argb[a - stride + x];
                uint down = argb[a + stride + x];
                uint left = current;
                current = right;
                right = argb[a + x + 1];
                if (usedSubtractGreen)
                {
                    up = AddGreenToBlueAndRed(up);
                    down = AddGreenToBlueAndRed(down);
                    right = AddGreenToBlueAndRed(right);
                }
                maxDiffs[md + x] = (byte)MaxDiffAroundPixel(current, up, down, left, right);
            }
        }

        static byte NearLosslessComponent(byte value, byte predict, byte boundary, int quantization)
        {
            int residual = (value - predict) & 0xff;
            int boundaryResidual = (boundary - predict) & 0xff;
            int lower = residual & ~(quantization - 1);
            int upper = lower + quantization;
            int bias = ((boundary - value) & 0xff) < boundaryResidual ? 1 : 0;
            if (residual - lower < upper - residual + bias)
            {
                if (residual > boundaryResidual && lower <= boundaryResidual) return (byte)(lower + (quantization >> 1));
                return (byte)lower;
            }
            else
            {
                if (residual <= boundaryResidual && upper > boundaryResidual) return (byte)(lower + (quantization >> 1));
                return (byte)(upper & 0xff);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte NearLosslessDiff(byte a, byte b) => (byte)((a - b) & 0xff);

        static uint NearLossless(uint value, uint predict, int maxQuantization, int maxDiff, bool usedSubtractGreen)
        {
            byte newGreen = 0;
            byte greenDiff = 0;
            byte a, r, g, b;
            if (maxDiff <= 2) return LosslessEncDsp.SubPixels(value, predict);
            int quantization = maxQuantization;
            while (quantization >= maxDiff) quantization >>= 1;
            if ((value >> 24) == 0 || (value >> 24) == 0xff)
                a = NearLosslessDiff((byte)(value >> 24), (byte)(predict >> 24));
            else
                a = NearLosslessComponent((byte)(value >> 24), (byte)(predict >> 24), 0xff, quantization);
            g = NearLosslessComponent((byte)(value >> 8), (byte)(predict >> 8), 0xff, quantization);
            if (usedSubtractGreen)
            {
                newGreen = (byte)(((predict >> 8) + g) & 0xff);
                greenDiff = NearLosslessDiff(newGreen, (byte)(value >> 8));
            }
            r = NearLosslessComponent(NearLosslessDiff((byte)(value >> 16), greenDiff), (byte)(predict >> 16), (byte)(0xff - newGreen), quantization);
            b = NearLosslessComponent(NearLosslessDiff((byte)value, greenDiff), (byte)predict, (byte)(0xff - newGreen), quantization);
            return ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        }

        static void GetResidual(int width, int height, uint[] rows, int upperRow, int currentRow, byte[] maxDiffs, int md, int mode,
                                int xStart, int xEnd, int y, int maxQuantization, bool exact, bool usedSubtractGreen, uint[] outp, int o)
        {
            if (exact)
            {
                PredictBatch(mode, xStart, y, xEnd - xStart, rows, currentRow, upperRow, outp, o);
                return;
            }
            for (int x = xStart; x < xEnd; ++x)
            {
                uint predict;
                uint residual;
                if (y == 0)
                    predict = x == 0 ? ArgbBlack : rows[currentRow + x - 1];
                else if (x == 0)
                    predict = rows[upperRow + x];
                else
                    predict = LosslessEncDsp.Predict(mode, rows, currentRow + x - 1, rows, upperRow + x);

                if (maxQuantization == 1 || mode == 0 || y == 0 || y == height - 1 || x == 0 || x == width - 1)
                {
                    residual = LosslessEncDsp.SubPixels(rows[currentRow + x], predict);
                }
                else
                {
                    residual = NearLossless(rows[currentRow + x], predict, maxQuantization, maxDiffs[md + x], usedSubtractGreen);
                    rows[currentRow + x] = LosslessEncDsp.AddPixels(predict, residual);
                }
                if ((rows[currentRow + x] & kMaskAlpha) == 0)
                {
                    residual &= kMaskAlpha;
                    rows[currentRow + x] = predict & ~kMaskAlpha;
                    if (x == 0 && y != 0) rows[upperRow + width] = rows[currentRow];
                }
                outp[o + x - xStart] = residual;
            }
        }

        // ------------------------------------------------------------------ best predictors

        static void GetBestPredictorForTile(uint[] allArgb, int subsamplingIndex, int tileX, int tileY, int tilesPerRow,
                                            uint[] allAccumulatedArgb, uint[] modesRaw, int modesOff, uint[] allPredHistos,
                                            int minMode, uint diffMask)
        {
            int accumulated = subsamplingIndex * HistoSize;
            int predHistos = subsamplingIndex * kNumPredModes;
            int leftMode = tileX > 0 ? (int)((modesRaw[modesOff + tileY * tilesPerRow + tileX - 1] >> 8) & 0xff) : 0xff;
            int aboveMode = tileY > 0 ? (int)((modesRaw[modesOff + (tileY - 1) * tilesPerRow + tileX] >> 8) & 0xff) : 0xff;
            long bestDiff = long.MaxValue;
            int bestMode = minMode;
            int bestHisto = (subsamplingIndex * kNumPredModes + bestMode) * HistoSize;
            for (int mode = minMode; mode < kNumPredModes; ++mode)
            {
                int histoArgb = (subsamplingIndex * kNumPredModes + mode) * HistoSize;
                long curDiff = PredictionCostSpatialHistogram(allAccumulatedArgb, accumulated, allArgb, histoArgb, mode, leftMode, aboveMode, diffMask);
                if (curDiff < bestDiff)
                {
                    bestHisto = histoArgb;
                    bestDiff = curDiff;
                    bestMode = mode;
                }
            }
            for (int plane = 0; plane < 4; ++plane)
            {
                if (((diffMask >> plane) & 1) != 0)
                    LosslessEncDsp.AddVectorEq(allArgb, bestHisto + plane * 256, allAccumulatedArgb, accumulated + plane * 256, 256);
            }
            modesRaw[modesOff + tileY * tilesPerRow + tileX] = ArgbBlack | ((uint)bestMode << 8);
            ++allPredHistos[predHistos + bestMode];
        }

        static void ComputeResidualsForTile(int width, int height, int tileX, int tileY, int minBits, int updateUpToIndex,
                                            uint[] allArgb, uint[] scratch, byte[] maxDiffs, uint[] argb, uint[] residuals,
                                            int maxQuantization, bool exact, bool usedSubtractGreen, int minMode, uint diffMask)
        {
            int startX = tileX << minBits;
            int startY = tileY << minBits;
            int tileSize = 1 << minBits;
            int maxY = GetMin(tileSize, height - startY);
            int maxX = GetMin(tileSize, width - startX);
            int haveLeft = startX > 0 ? 1 : 0;
            int contextStartX = startX - haveLeft;
            int contextWidth = maxX + haveLeft + (maxX < width - startX ? 1 : 0);
            int upperRow = 0;
            int currentRow = width + 1;

            for (int mode = minMode; mode < kNumPredModes; ++mode)
            {
                int histoArgb = mode * HistoSize; // subsampling index 0
                if (startY > 0)
                {
                    Array.Copy(argb, (startY - 1) * width + contextStartX, scratch, currentRow + contextStartX, maxX + haveLeft + 1);
                }
                for (int relativeY = 0; relativeY < maxY; ++relativeY)
                {
                    int y = startY + relativeY;
                    int tmp = upperRow;
                    upperRow = currentRow;
                    currentRow = tmp;
                    Array.Copy(argb, y * width + contextStartX, scratch, currentRow + contextStartX, maxX + haveLeft + (y + 1 < height ? 1 : 0));
                    if (maxQuantization > 1 && y >= 1 && y + 1 < height)
                    {
                        MaxDiffsForRow(contextWidth, width, argb, y * width + contextStartX, maxDiffs, contextStartX, usedSubtractGreen);
                    }
                    GetResidual(width, height, scratch, upperRow, currentRow, maxDiffs, 0, mode, startX, startX + maxX, y,
                                maxQuantization, exact, usedSubtractGreen, residuals, 0);
                    UpdateHisto(allArgb, histoArgb, residuals, maxX, diffMask);
                    for (int subsamplingIndex = 1; subsamplingIndex <= updateUpToIndex; ++subsamplingIndex)
                    {
                        int superHisto = (subsamplingIndex * kNumPredModes + mode) * HistoSize;
                        UpdateHisto(allArgb, superHisto, residuals, maxX, diffMask);
                    }
                }
            }
        }

        static void CopyImageWithPrediction(int width, int height, int bits, uint[] modes, uint[] scratch, byte[] maxDiffs, uint[] argb,
                                            bool lowEffort, int maxQuantization, bool exact, bool usedSubtractGreen)
        {
            int tilesPerRow = LosslessEncDsp.SubSampleSize(width, bits);
            int upperRow = 0;
            int currentRow = width + 1;
            int currentMaxDiffs = 0;
            int lowerMaxDiffs = width;
            for (int y = 0; y < height; ++y)
            {
                int tmp32 = upperRow;
                upperRow = currentRow;
                currentRow = tmp32;
                Array.Copy(argb, y * width, scratch, currentRow, width + (y + 1 < height ? 1 : 0));
                if (lowEffort)
                {
                    PredictBatch(kPredLowEffort, 0, y, width, scratch, currentRow, upperRow, argb, y * width);
                }
                else
                {
                    if (maxQuantization > 1)
                    {
                        int tmp8 = currentMaxDiffs;
                        currentMaxDiffs = lowerMaxDiffs;
                        lowerMaxDiffs = tmp8;
                        if (y + 2 < height)
                            MaxDiffsForRow(width, width, argb, (y + 1) * width, maxDiffs, lowerMaxDiffs, usedSubtractGreen);
                    }
                    for (int x = 0; x < width;)
                    {
                        int mode = (int)((modes[(y >> bits) * tilesPerRow + (x >> bits)] >> 8) & 0xff);
                        int xEnd = x + (1 << bits);
                        if (xEnd > width) xEnd = width;
                        GetResidual(width, height, scratch, upperRow, currentRow, maxDiffs, currentMaxDiffs, mode, x, xEnd, y,
                                    maxQuantization, exact, usedSubtractGreen, argb, y * width + x);
                        x = xEnd;
                    }
                }
            }
        }

        /// <summary>VP8LOptimizeSampling: image[off..] is subsampled in place; returns the best bits.</summary>
        public static int OptimizeSampling(uint[] image, int off, int fullWidth, int fullHeight, int bits, int maxBits)
        {
            int width = LosslessEncDsp.SubSampleSize(fullWidth, bits);
            int height = LosslessEncDsp.SubSampleSize(fullHeight, bits);
            int squareSize;
            int bestBits = bits;
            while (bestBits < maxBits)
            {
                int newSquareSize = 1 << (bestBits + 1 - bits);
                bool isGood = true;
                squareSize = 1 << (bestBits - bits);
                for (int y = 0; y + squareSize < height; y += newSquareSize)
                {
                    if (!image.AsSpan(off + y * width, width).SequenceEqual(image.AsSpan(off + (y + squareSize) * width, width)))
                    {
                        isGood = false;
                        break;
                    }
                }
                if (isGood) ++bestBits; else break;
            }
            if (bestBits == bits) return bits;
            while (bestBits > bits)
            {
                bool isGood = true;
                squareSize = 1 << (bestBits - bits);
                for (int y = 0; isGood && y < height; ++y)
                {
                    for (int x = 0; isGood && x < width; x += squareSize)
                    {
                        int end = GetMin(x + squareSize, width);
                        for (int i = x + 1; i < end; ++i)
                        {
                            if (image[off + y * width + i] != image[off + y * width + x])
                            {
                                isGood = false;
                                break;
                            }
                        }
                    }
                }
                if (isGood) break;
                --bestBits;
            }
            if (bestBits == bits) return bits;
            int oldWidth = width;
            squareSize = 1 << (bestBits - bits);
            width = LosslessEncDsp.SubSampleSize(fullWidth, bestBits);
            height = LosslessEncDsp.SubSampleSize(fullHeight, bestBits);
            for (int y = 0; y < height; ++y)
                for (int x = 0; x < width; ++x)
                    image[off + y * width + x] = image[off + squareSize * (y * oldWidth + x)];
            return bestBits;
        }

        static int GetBestPredictorsAndSubSampling(int width, int height, int minBits, int maxBits, uint[] scratch, byte[] maxDiffs, uint[] argb,
                                                   int maxQuantization, bool exact, bool usedSubtractGreen, int minMode, uint diffMask,
                                                   uint[] modesRaw, int[] modesOff, out int bestModeOff,
                                                   WebPPicture pic, int percentRange, ref int percent)
        {
            int percentStart = percent;
            int tilesPerRow = LosslessEncDsp.SubSampleSize(width, minBits);
            int tilesPerCol = LosslessEncDsp.SubSampleSize(height, minBits);
            int maxSubsamplingIndex = maxBits - minBits;
            var allArgb = new uint[(maxSubsamplingIndex + 1) * kNumPredModes * HistoSize];
            var allAccumulatedArgb = new uint[(maxSubsamplingIndex + 1) * HistoSize];
            var allPredHistos = new uint[(maxSubsamplingIndex + 1) * kNumPredModes];
            var residuals = new uint[1 << MaxTransformBits];
            int maxTileSize = 1 << maxSubsamplingIndex;
            int updateUpToIndex = GetMax(GetMin(4, maxBits), minBits) - minBits;
            int localTileX = 0, localTileY = 0;
            int maxTileX = 0, maxTileY = 0;
            int tileX = 0, tileY = 0;
            int subsamplingIndex;

            while (tileY < tilesPerCol)
            {
                pic.ThrowIfCancelled();  // WebPSharp: libwebp reports progress only per row of the biggest tiles
                ComputeResidualsForTile(width, height, tileX, tileY, minBits, updateUpToIndex, allArgb, scratch, maxDiffs, argb, residuals,
                                        maxQuantization, exact, usedSubtractGreen, minMode, diffMask);
                subsamplingIndex = 0;
                while (true)
                {
                    int superTileX = tileX >> subsamplingIndex;
                    int superTileY = tileY >> subsamplingIndex;
                    int superTilesPerRow = LosslessEncDsp.SubSampleSize(width, minBits + subsamplingIndex);
                    GetBestPredictorForTile(allArgb, subsamplingIndex, superTileX, superTileY, superTilesPerRow, allAccumulatedArgb,
                                            modesRaw, modesOff[subsamplingIndex], allPredHistos, minMode, diffMask);
                    if (subsamplingIndex == maxSubsamplingIndex) break;
                    ++subsamplingIndex;
                    if (subsamplingIndex > updateUpToIndex && subsamplingIndex <= maxSubsamplingIndex)
                    {
                        for (int mode = minMode; mode < kNumPredModes; ++mode)
                        {
                            int src = ((subsamplingIndex - 1) * kNumPredModes + mode) * HistoSize;
                            int dst = (subsamplingIndex * kNumPredModes + mode) * HistoSize;
                            for (int plane = 0; plane < 4; ++plane)
                            {
                                if (((diffMask >> plane) & 1) != 0)
                                    LosslessEncDsp.AddVectorEq(allArgb, src + plane * 256, allArgb, dst + plane * 256, 256);
                            }
                        }
                    }
                    if (!((tileX == tilesPerRow - 1 || (localTileX + 1) % (1 << subsamplingIndex) == 0) &&
                          (tileY == tilesPerCol - 1 || (localTileY + 1) % (1 << subsamplingIndex) == 0)))
                    {
                        --subsamplingIndex;
                        break;
                    }
                }
                if (diffMask == 0xf)
                {
                    Array.Clear(allArgb, 0, HistoSize * kNumPredModes * (subsamplingIndex + 1));
                }
                else
                {
                    for (int s = 0; s <= subsamplingIndex; ++s)
                    {
                        for (int mode = minMode; mode < kNumPredModes; ++mode)
                        {
                            int histo = (s * kNumPredModes + mode) * HistoSize;
                            for (int plane = 0; plane < 4; ++plane)
                            {
                                if (((diffMask >> plane) & 1) != 0) Array.Clear(allArgb, histo + plane * 256, 256);
                            }
                        }
                    }
                }
                if (subsamplingIndex == maxSubsamplingIndex)
                {
                    if (tileX == tilesPerRow - 1)
                    {
                        maxTileX = 0;
                        ++maxTileY;
                    }
                    else
                    {
                        ++maxTileX;
                    }
                    localTileX = 0;
                    localTileY = 0;
                }
                else
                {
                    int coordX = localTileX >> subsamplingIndex;
                    int coordY = localTileY >> subsamplingIndex;
                    if (tileX == tilesPerRow - 1 && coordX % 2 == 0)
                    {
                        ++coordY;
                    }
                    else
                    {
                        if (coordX % 2 == 0)
                        {
                            ++coordX;
                        }
                        else
                        {
                            ++coordY;
                            --coordX;
                        }
                    }
                    localTileX = coordX << subsamplingIndex;
                    localTileY = coordY << subsamplingIndex;
                }
                tileX = maxTileX * maxTileSize + localTileX;
                tileY = maxTileY * maxTileSize + localTileY;

                if (tileX == 0) pic.ReportProgressOrAbort(percentStart + percentRange * tileY / tilesPerCol, ref percent);
            }

            long bestCost = long.MaxValue;
            int bestBits = 0;
            bestModeOff = 0;
            for (subsamplingIndex = 0; subsamplingIndex <= maxSubsamplingIndex; ++subsamplingIndex)
            {
                int accumulated = subsamplingIndex * HistoSize;
                long cost = (long)LosslessEncDsp.ShannonEntropy(allPredHistos, subsamplingIndex * kNumPredModes, kNumPredModes);
                for (int plane = 0; plane < 4; ++plane)
                {
                    if (((diffMask >> plane) & 1) != 0)
                        cost += (long)LosslessEncDsp.ShannonEntropy(allAccumulatedArgb, accumulated + plane * 256, 256);
                }
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestBits = minBits + subsamplingIndex;
                    bestModeOff = modesOff[subsamplingIndex];
                }
            }
            return OptimizeSampling(modesRaw, bestModeOff, width, height, bestBits, MaxTransformBits);
        }

        /// <summary>
        /// VP8LResidualImage: finds the best predictor per tile and turns argb into residuals.
        /// scratch holds at least 2 * (width + 1) pixels; maxDiffs at least 2 * width bytes. Returns the best bits.
        /// </summary>
        public static int ResidualImage(int width, int height, int minBits, int maxBits, bool lowEffort, uint[] argb, uint[] scratch,
                                        byte[] maxDiffs, uint[] image, int nearLosslessQuality, bool exact, bool usedSubtractGreen,
                                        WebPPicture pic, int percentRange, ref int percent)
        {
            int percentStart = percent;
            int maxQuantization = 1 << LosslessEncDsp.NearLosslessBits(nearLosslessQuality);
            int bestBits;
            if (lowEffort)
            {
                int tilesPerRow = LosslessEncDsp.SubSampleSize(width, maxBits);
                int tilesPerCol = LosslessEncDsp.SubSampleSize(height, maxBits);
                for (int i = 0; i < tilesPerRow * tilesPerCol; ++i) image[i] = ArgbBlack | (kPredLowEffort << 8);
                bestBits = maxBits;
            }
            else
            {
                uint diffMask = GetPlaneDiffMask(argb, width, height, maxQuantization, exact, out int minMode);
                int sumNumPixels = 0;
                var numPixels = new int[MaxTransformBits + 1];
                for (int bits = minBits; bits <= maxBits; ++bits)
                {
                    numPixels[bits] = LosslessEncDsp.SubSampleSize(width, bits) * LosslessEncDsp.SubSampleSize(height, bits);
                    sumNumPixels += numPixels[bits];
                }
                var modesRaw = new uint[sumNumPixels];
                var modesOff = new int[maxBits - minBits + 1];
                modesOff[0] = 0;
                for (int bits = minBits + 1; bits <= maxBits; ++bits)
                    modesOff[bits - minBits] = modesOff[bits - 1 - minBits] + numPixels[bits - 1];
                bestBits = GetBestPredictorsAndSubSampling(width, height, minBits, maxBits, scratch, maxDiffs, argb, maxQuantization, exact,
                                                           usedSubtractGreen, minMode, diffMask, modesRaw, modesOff, out int bestModeOff,
                                                           pic, percentRange, ref percent);
                Array.Copy(modesRaw, bestModeOff, image, 0,
                           LosslessEncDsp.SubSampleSize(width, bestBits) * LosslessEncDsp.SubSampleSize(height, bestBits));
            }
            CopyImageWithPrediction(width, height, bestBits, image, scratch, maxDiffs, argb, lowEffort, maxQuantization, exact, usedSubtractGreen);
            pic.ReportProgressOrAbort(percentStart + percentRange, ref percent);
            return bestBits;
        }

        // ------------------------------------------------------------------ color transform

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static VP8LMultipliers ColorCodeToMultipliers(uint colorCode) => new VP8LMultipliers
        {
            GreenToRed = (byte)(colorCode & 0xff),
            GreenToBlue = (byte)((colorCode >> 8) & 0xff),
            RedToBlue = (byte)((colorCode >> 16) & 0xff),
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint MultipliersToColorCode(in VP8LMultipliers m) =>
            0xff000000u | ((uint)m.RedToBlue << 16) | ((uint)m.GreenToBlue << 8) | m.GreenToRed;

        static long PredictionCostCrossColor(uint[] accumulated, uint[] counts)
        {
            const ulong kExpValue = 240;
            return (long)LosslessEncDsp.CombinedShannonEntropy(counts, 0, accumulated, 0) + PredictionCostBias(counts, 0, 3, kExpValue);
        }

        static long GetPredictionCostCrossColorRed(uint[] argb, int a, int stride, int tileWidth, int tileHeight, VP8LMultipliers prevX,
                                                   VP8LMultipliers prevY, int greenToRed, uint[] accumulatedRedHisto, uint[] histo)
        {
            Array.Clear(histo, 0, 256);
            LosslessEncDsp.CollectColorRedTransforms(argb, a, stride, tileWidth, tileHeight, greenToRed, histo);
            long curDiff = PredictionCostCrossColor(accumulatedRedHisto, histo);
            if ((byte)greenToRed == prevX.GreenToRed) curDiff -= 3L << LosslessEncDsp.Log2PrecisionBits;
            if ((byte)greenToRed == prevY.GreenToRed) curDiff -= 3L << LosslessEncDsp.Log2PrecisionBits;
            if (greenToRed == 0) curDiff -= 3L << LosslessEncDsp.Log2PrecisionBits;
            return curDiff;
        }

        static void GetBestGreenToRed(uint[] argb, int a, int stride, int tileWidth, int tileHeight, VP8LMultipliers prevX, VP8LMultipliers prevY,
                                      int quality, uint[] accumulatedRedHisto, uint[] histo, ref VP8LMultipliers bestTx)
        {
            int kMaxIters = 4 + ((7 * quality) >> 8);
            int greenToRedBest = 0;
            long bestDiff = GetPredictionCostCrossColorRed(argb, a, stride, tileWidth, tileHeight, prevX, prevY, greenToRedBest, accumulatedRedHisto, histo);
            for (int iter = 0; iter < kMaxIters; ++iter)
            {
                int delta = 32 >> iter;
                for (int offset = -delta; offset <= delta; offset += 2 * delta)
                {
                    int greenToRedCur = offset + greenToRedBest;
                    long curDiff = GetPredictionCostCrossColorRed(argb, a, stride, tileWidth, tileHeight, prevX, prevY, greenToRedCur, accumulatedRedHisto, histo);
                    if (curDiff < bestDiff)
                    {
                        bestDiff = curDiff;
                        greenToRedBest = greenToRedCur;
                    }
                }
            }
            bestTx.GreenToRed = (byte)(greenToRedBest & 0xff);
        }

        static long GetPredictionCostCrossColorBlue(uint[] argb, int a, int stride, int tileWidth, int tileHeight, VP8LMultipliers prevX,
                                                    VP8LMultipliers prevY, int greenToBlue, int redToBlue, uint[] accumulatedBlueHisto, uint[] histo)
        {
            Array.Clear(histo, 0, 256);
            LosslessEncDsp.CollectColorBlueTransforms(argb, a, stride, tileWidth, tileHeight, greenToBlue, redToBlue, histo);
            long curDiff = PredictionCostCrossColor(accumulatedBlueHisto, histo);
            const long bias = 3L << LosslessEncDsp.Log2PrecisionBits;
            if ((byte)greenToBlue == prevX.GreenToBlue) curDiff -= bias;
            if ((byte)greenToBlue == prevY.GreenToBlue) curDiff -= bias;
            if ((byte)redToBlue == prevX.RedToBlue) curDiff -= bias;
            if ((byte)redToBlue == prevY.RedToBlue) curDiff -= bias;
            if (greenToBlue == 0) curDiff -= bias;
            if (redToBlue == 0) curDiff -= bias;
            return curDiff;
        }

        static readonly sbyte[] kBlueOffset = { 0, -1, 0, 1, -1, 0, 1, 0, -1, -1, -1, 1, 1, -1, 1, 1 };
        static readonly sbyte[] kBlueDeltaLut = { 16, 16, 8, 4, 2, 2, 2 };

        static void GetBestGreenRedToBlue(uint[] argb, int a, int stride, int tileWidth, int tileHeight, VP8LMultipliers prevX, VP8LMultipliers prevY,
                                          int quality, uint[] accumulatedBlueHisto, uint[] histo, ref VP8LMultipliers bestTx)
        {
            const int kGreenRedToBlueNumAxis = 8;
            const int kGreenRedToBlueMaxIters = 7;
            int iters = quality < 25 ? 1 : quality > 50 ? kGreenRedToBlueMaxIters : 4;
            int greenToBlueBest = 0;
            int redToBlueBest = 0;
            int skipDelta = -1;
            long bestDiff = GetPredictionCostCrossColorBlue(argb, a, stride, tileWidth, tileHeight, prevX, prevY, greenToBlueBest, redToBlueBest, accumulatedBlueHisto, histo);
            for (int iter = 0; iter < iters; ++iter)
            {
                int delta = kBlueDeltaLut[iter];
                if (delta == skipDelta) continue;
                skipDelta = delta;
                for (int axis = 0; axis < kGreenRedToBlueNumAxis; ++axis)
                {
                    int greenToBlueCur = kBlueOffset[2 * axis] * delta + greenToBlueBest;
                    int redToBlueCur = kBlueOffset[2 * axis + 1] * delta + redToBlueBest;
                    long curDiff = GetPredictionCostCrossColorBlue(argb, a, stride, tileWidth, tileHeight, prevX, prevY, greenToBlueCur, redToBlueCur, accumulatedBlueHisto, histo);
                    if (curDiff < bestDiff)
                    {
                        bestDiff = curDiff;
                        greenToBlueBest = greenToBlueCur;
                        redToBlueBest = redToBlueCur;
                        skipDelta = -1;
                    }
                }
                if (delta == 2 && greenToBlueBest == 0 && redToBlueBest == 0) break;
            }
            bestTx.GreenToBlue = (byte)(greenToBlueBest & 0xff);
            bestTx.RedToBlue = (byte)(redToBlueBest & 0xff);
        }

        static VP8LMultipliers GetBestColorTransformForTile(int tileX, int tileY, int bits, VP8LMultipliers prevX, VP8LMultipliers prevY, int quality,
                                                            int xsize, int ysize, uint[] accumulatedRedHisto, uint[] accumulatedBlueHisto, uint[] argb, uint[] histo)
        {
            int maxTileSize = 1 << bits;
            int tileYOffset = tileY * maxTileSize;
            int tileXOffset = tileX * maxTileSize;
            int allXMax = GetMin(tileXOffset + maxTileSize, xsize);
            int allYMax = GetMin(tileYOffset + maxTileSize, ysize);
            int tileWidth = allXMax - tileXOffset;
            int tileHeight = allYMax - tileYOffset;
            int tileArgb = tileYOffset * xsize + tileXOffset;
            var bestTx = default(VP8LMultipliers);
            GetBestGreenToRed(argb, tileArgb, xsize, tileWidth, tileHeight, prevX, prevY, quality, accumulatedRedHisto, histo, ref bestTx);
            GetBestGreenRedToBlue(argb, tileArgb, xsize, tileWidth, tileHeight, prevX, prevY, quality, accumulatedBlueHisto, histo, ref bestTx);
            return bestTx;
        }

        static void CopyTileWithColorTransform(int xsize, int ysize, int tileX, int tileY, int maxTileSize, in VP8LMultipliers colorTransform, uint[] argb)
        {
            int xscan = GetMin(maxTileSize, xsize - tileX);
            int yscan = GetMin(maxTileSize, ysize - tileY);
            int a = tileY * xsize + tileX;
            while (yscan-- > 0)
            {
                LosslessEncDsp.TransformColor(colorTransform, argb, a, xscan);
                a += xsize;
            }
        }

        /// <summary>VP8LColorSpaceTransform: returns the best bits. pic and percent are for progress.</summary>
        public static int ColorSpaceTransform(int width, int height, int bits, int quality, uint[] argb, uint[] image,
                                              WebPPicture pic, int percentRange, ref int percent)
        {
            int percentStart = percent;
            int maxTileSize = 1 << bits;
            int tileXsize = LosslessEncDsp.SubSampleSize(width, bits);
            int tileYsize = LosslessEncDsp.SubSampleSize(height, bits);
            var accumulatedRedHisto = new uint[256];
            var accumulatedBlueHisto = new uint[256];
            var histo = new uint[256];
            var prevX = default(VP8LMultipliers);
            var prevY = default(VP8LMultipliers);
            for (int tileY = 0; tileY < tileYsize; ++tileY)
            {
                for (int tileX = 0; tileX < tileXsize; ++tileX)
                {
                    pic.ThrowIfCancelled();  // WebPSharp: libwebp reports progress only per row of tiles
                    int tileXOffset = tileX * maxTileSize;
                    int tileYOffset = tileY * maxTileSize;
                    int allXMax = GetMin(tileXOffset + maxTileSize, width);
                    int allYMax = GetMin(tileYOffset + maxTileSize, height);
                    int offset = tileY * tileXsize + tileX;
                    if (tileY != 0) prevY = ColorCodeToMultipliers(image[offset - tileXsize]);
                    prevX = GetBestColorTransformForTile(tileX, tileY, bits, prevX, prevY, quality, width, height,
                                                         accumulatedRedHisto, accumulatedBlueHisto, argb, histo);
                    image[offset] = MultipliersToColorCode(prevX);
                    CopyTileWithColorTransform(width, height, tileXOffset, tileYOffset, maxTileSize, prevX, argb);
                    for (int y = tileYOffset; y < allYMax; ++y)
                    {
                        int ix = y * width + tileXOffset;
                        int ixEnd = ix + allXMax - tileXOffset;
                        for (; ix < ixEnd; ++ix)
                        {
                            uint pix = argb[ix];
                            if (ix >= 2 && pix == argb[ix - 2] && pix == argb[ix - 1]) continue;
                            if (ix >= width + 2 && argb[ix - 2] == argb[ix - width - 2] && argb[ix - 1] == argb[ix - width - 1] && pix == argb[ix - width])
                                continue;
                            ++accumulatedRedHisto[(pix >> 16) & 0xff];
                            ++accumulatedBlueHisto[pix & 0xff];
                        }
                    }
                }
                pic.ReportProgressOrAbort(percentStart + percentRange * tileY / tileYsize, ref percent);
            }
            return OptimizeSampling(image, 0, width, height, bits, MaxTransformBits);
        }
    }
}
