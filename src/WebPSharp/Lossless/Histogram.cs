// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2012 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/histogram_enc.c/.h.

using System;
using System.Runtime.CompilerServices;
using WebPSharp.Encoder;

namespace WebPSharp.Lossless
{
    /// <summary>VP8LHistogram.</summary>
    internal sealed class VP8LHistogram
    {
        // 'Literal' holds green literal, palette-code and copy-length-prefix histograms.
        public readonly uint[] Literal;
        public readonly uint[] Red = new uint[VP8LConstants.NumLiteralCodes];
        public readonly uint[] Blue = new uint[VP8LConstants.NumLiteralCodes];
        public readonly uint[] Alpha = new uint[VP8LConstants.NumLiteralCodes];
        public readonly uint[] Distance = new uint[VP8LConstants.NumDistanceCodes];
        public int PaletteCodeBits;
        // Only used within GetHistoImageSymbols.
        public readonly ushort[] TrivialSymbol = new ushort[5];
        public ulong BitCost;
        public readonly ulong[] Costs = new ulong[5];
        public readonly byte[] IsUsed = new byte[5];
        public ushort BinId;

        public VP8LHistogram(int cacheBits)
        {
            Literal = new uint[Histogram.NumCodes(cacheBits)];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint[] Population(int index) => index switch
        {
            0 => Literal,
            1 => Red,
            2 => Blue,
            3 => Alpha,
            _ => Distance,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int PopulationLength(int index) => index switch
        {
            0 => Histogram.NumCodes(PaletteCodeBits),
            4 => VP8LConstants.NumDistanceCodes,
            _ => VP8LConstants.NumLiteralCodes,
        };
    }

    /// <summary>VP8LHistogramSet. Histograms[] is reshuffled by the clustering; Clear() restores the original order.</summary>
    internal sealed class VP8LHistogramSet
    {
        public int Size;
        public readonly int MaxSize;
        public readonly VP8LHistogram[] Histograms;
        readonly VP8LHistogram[] _backing;

        public VP8LHistogramSet(int size, int cacheBits)
        {
            MaxSize = size;
            Size = size;
            Histograms = new VP8LHistogram[size];
            _backing = new VP8LHistogram[size];
            for (int i = 0; i < size; ++i)
            {
                _backing[i] = Histograms[i] = new VP8LHistogram(cacheBits);
                Histogram.Init(_backing[i], cacheBits, false);
            }
        }

        /// <summary>VP8LHistogramSetClear: everything to 0, stats included.</summary>
        public void Clear()
        {
            int cacheBits = Histograms[0].PaletteCodeBits;
            Size = MaxSize;
            for (int i = 0; i < MaxSize; ++i)
            {
                VP8LHistogram h = _backing[i];
                Histograms[i] = h;
                Array.Clear(h.Literal, 0, Histogram.NumCodes(cacheBits));
                Array.Clear(h.Red, 0, h.Red.Length);
                Array.Clear(h.Blue, 0, h.Blue.Length);
                Array.Clear(h.Alpha, 0, h.Alpha.Length);
                Array.Clear(h.Distance, 0, h.Distance.Length);
                Array.Clear(h.TrivialSymbol, 0, 5);
                Array.Clear(h.Costs, 0, 5);
                Array.Clear(h.IsUsed, 0, 5);
                h.BitCost = 0;
                h.BinId = 0;
                h.PaletteCodeBits = cacheBits;
            }
        }

        /// <summary>HistogramSetRemoveHistogram.</summary>
        public void RemoveHistogram(int i)
        {
            Histograms[i] = Histograms[Size - 1];
            --Size;
        }
    }

    internal static class Histogram
    {
        const int NumPartitions = 4;
        const int BinSize = NumPartitions * NumPartitions * NumPartitions;
        const int MaxHistoGreedy = 100;
        const int LITERAL = 0, RED = 1, BLUE = 2, ALPHA = 3, DISTANCE = 4;
        const int NumLiteralCodes = VP8LConstants.NumLiteralCodes;
        const int NumLengthCodes = VP8LConstants.NumLengthCodes;
        const int NumDistanceCodes = VP8LConstants.NumDistanceCodes;
        const int CodeLengthCodes = 19;
        const int Log2PrecisionBits = LosslessEncDsp.Log2PrecisionBits;
        const ushort NonTrivialSym = 0xffff;

        /// <summary>VP8LHistogramNumCodes.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int NumCodes(int paletteCodeBits) =>
            NumLiteralCodes + NumLengthCodes + (paletteCodeBits > 0 ? (1 << paletteCodeBits) : 0);

        static void StatsClear(VP8LHistogram h)
        {
            for (int i = 0; i < 5; ++i)
            {
                h.TrivialSymbol[i] = NonTrivialSym;
                h.IsUsed[i] = 1;
            }
            h.BitCost = 0;
            Array.Clear(h.Costs, 0, 5);
        }

        static void Clear(VP8LHistogram h)
        {
            Array.Clear(h.Literal, 0, NumCodes(h.PaletteCodeBits));
            Array.Clear(h.Red, 0, h.Red.Length);
            Array.Clear(h.Blue, 0, h.Blue.Length);
            Array.Clear(h.Alpha, 0, h.Alpha.Length);
            Array.Clear(h.Distance, 0, h.Distance.Length);
            h.BinId = 0;
            StatsClear(h);
        }

        static void Copy(VP8LHistogram src, VP8LHistogram dst)
        {
            int literalSize = NumCodes(dst.PaletteCodeBits);
            Array.Copy(src.Red, dst.Red, NumLiteralCodes);
            Array.Copy(src.Blue, dst.Blue, NumLiteralCodes);
            Array.Copy(src.Alpha, dst.Alpha, NumLiteralCodes);
            Array.Copy(src.Distance, dst.Distance, NumDistanceCodes);
            dst.PaletteCodeBits = src.PaletteCodeBits;
            Array.Copy(src.TrivialSymbol, dst.TrivialSymbol, 5);
            dst.BitCost = src.BitCost;
            Array.Copy(src.Costs, dst.Costs, 5);
            Array.Copy(src.IsUsed, dst.IsUsed, 5);
            dst.BinId = src.BinId;
            Array.Copy(src.Literal, dst.Literal, literalSize);
        }

        /// <summary>VP8LHistogramCreate.</summary>
        public static void Create(VP8LHistogram h, VP8LBackwardRefs refs, int paletteCodeBits)
        {
            if (paletteCodeBits >= 0) h.PaletteCodeBits = paletteCodeBits;
            Clear(h);
            StoreRefs(refs, false, 0, h);
        }

        /// <summary>VP8LHistogramInit.</summary>
        public static void Init(VP8LHistogram h, int paletteCodeBits, bool initArrays)
        {
            h.PaletteCodeBits = paletteCodeBits;
            if (initArrays) Clear(h); else StatsClear(h);
        }

        /// <summary>VP8LAllocateHistogram.</summary>
        public static VP8LHistogram Allocate(int cacheBits)
        {
            var h = new VP8LHistogram(cacheBits);
            Init(h, cacheBits, false);
            return h;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void AddSinglePixOrCopy(VP8LHistogram histo, in PixOrCopy v, bool useDistanceModifier, int xsize)
        {
            if (v.IsLiteral)
            {
                uint argb = v.ArgbOrDistance;
                ++histo.Alpha[argb >> 24];
                ++histo.Red[(argb >> 16) & 0xff];
                ++histo.Literal[(argb >> 8) & 0xff];
                ++histo.Blue[argb & 0xff];
            }
            else if (v.IsCacheIdx)
            {
                ++histo.Literal[NumLiteralCodes + NumLengthCodes + (int)v.ArgbOrDistance];
            }
            else
            {
                LosslessEncDsp.PrefixEncodeBits(v.Len, out int code, out _);
                ++histo.Literal[NumLiteralCodes + code];
                int dist = (int)v.ArgbOrDistance;
                if (useDistanceModifier) dist = BackwardReferences.DistanceToPlaneCode(xsize, dist);
                LosslessEncDsp.PrefixEncodeBits(dist, out code, out _);
                ++histo.Distance[code];
            }
        }

        /// <summary>VP8LHistogramStoreRefs (the only distance modifier libwebp uses is VP8LDistanceToPlaneCode).</summary>
        public static void StoreRefs(VP8LBackwardRefs refs, bool useDistanceModifier, int xsize, VP8LHistogram histo)
        {
            PixOrCopy[] r = refs.Refs;
            for (int i = 0; i < refs.Size; ++i) AddSinglePixOrCopy(histo, in r[i], useDistanceModifier, xsize);
        }

        // ------------------------------------------------------------------ entropy

        static ulong BitsEntropyRefine(in VP8LBitEntropy entropy)
        {
            ulong mix;
            if (entropy.Nonzeros < 5)
            {
                if (entropy.Nonzeros <= 1) return 0;
                if (entropy.Nonzeros == 2)
                {
                    return (ulong)LosslessEncDsp.DivRound((long)(99 * ((ulong)entropy.Sum << Log2PrecisionBits) + entropy.Entropy), 100);
                }
                mix = entropy.Nonzeros == 3 ? 950UL : 700UL;
            }
            else
            {
                mix = 627;
            }
            ulong minLimit = (ulong)(2 * entropy.Sum - entropy.MaxVal) << Log2PrecisionBits;
            minLimit = (ulong)LosslessEncDsp.DivRound((long)(mix * minLimit + (1000 - mix) * entropy.Entropy), 1000);
            return entropy.Entropy < minLimit ? minLimit : entropy.Entropy;
        }

        /// <summary>VP8LBitsEntropy.</summary>
        public static ulong BitsEntropy(uint[] array, int offset, int n)
        {
            var entropy = default(VP8LBitEntropy);
            LosslessEncDsp.BitsEntropyUnrefined(array, offset, n, ref entropy);
            return BitsEntropyRefine(entropy);
        }

        static ulong InitialHuffmanCost()
        {
            const ulong kHuffmanCodeOfHuffmanCodeSize = CodeLengthCodes * 3;
            return (kHuffmanCodeOfHuffmanCodeSize << Log2PrecisionBits) - (ulong)LosslessEncDsp.DivRound(91L << Log2PrecisionBits, 10);
        }

        static ulong FinalHuffmanCost(in VP8LStreaks stats)
        {
            ulong retval = InitialHuffmanCost();
            uint retvalExtra = (uint)stats.Counts0 * 1600 + 240 * (uint)stats.Streaks01;
            retvalExtra += (uint)stats.Counts1 * 2640 + 720 * (uint)stats.Streaks11;
            retvalExtra += 1840 * (uint)stats.Streaks00;
            retvalExtra += 3360 * (uint)stats.Streaks10;
            return retval + ((ulong)retvalExtra << (Log2PrecisionBits - 10));
        }

        static ulong PopulationCost(uint[] population, int length, out ushort trivialSym, out byte isUsed)
        {
            var bitEntropy = default(VP8LBitEntropy);
            var stats = default(VP8LStreaks);
            LosslessEncDsp.GetEntropyUnrefined(population, 0, length, ref bitEntropy, ref stats);
            trivialSym = bitEntropy.Nonzeros == 1 ? (ushort)bitEntropy.NonzeroCode : NonTrivialSym;
            isUsed = (byte)(stats.Streaks10 != 0 || stats.Streaks11 != 0 ? 1 : 0);
            return BitsEntropyRefine(bitEntropy) + FinalHuffmanCost(stats);
        }

        static ulong GetCombinedEntropy(VP8LHistogram h1, VP8LHistogram h2, int index)
        {
            bool isH1Used = h1.IsUsed[index] != 0;
            bool isH2Used = h2.IsUsed[index] != 0;
            bool isTrivial = h1.TrivialSymbol[index] != NonTrivialSym && h1.TrivialSymbol[index] == h2.TrivialSymbol[index];
            if (isTrivial || !isH1Used || !isH2Used)
            {
                if (isH1Used) return h1.Costs[index];
                return h2.Costs[index];
            }
            var bitEntropy = default(VP8LBitEntropy);
            var stats = default(VP8LStreaks);
            LosslessEncDsp.GetCombinedEntropyUnrefined(h1.Population(index), 0, h2.Population(index), 0, h2.PopulationLength(index), ref bitEntropy, ref stats);
            return BitsEntropyRefine(bitEntropy) + FinalHuffmanCost(stats);
        }

        /// <summary>VP8LHistogramEstimateBits.</summary>
        public static ulong EstimateBits(VP8LHistogram h)
        {
            ulong cost = 0;
            for (int i = 0; i < 5; ++i)
                cost += PopulationCost(h.Population(i), h.PopulationLength(i), out _, out _);
            cost += (ulong)(LosslessEncDsp.ExtraCost(h.Literal, NumLiteralCodes, NumLengthCodes) +
                            LosslessEncDsp.ExtraCost(h.Distance, 0, NumDistanceCodes)) << Log2PrecisionBits;
            return cost;
        }

        // ------------------------------------------------------------------ combine / cost eval

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void SaturateAdd(ulong a, ref long b)
        {
            if (b < 0 || (long)a <= long.MaxValue - b)
                b += (long)a;
            else
                b = long.MaxValue;
        }

        static bool GetCombinedHistogramEntropy(VP8LHistogram a, VP8LHistogram b, long costThresholdIn, out ulong cost, ulong[] costs)
        {
            ulong costThreshold = (ulong)costThresholdIn;
            cost = 0;
            if (costThresholdIn <= 0) return false;
            for (int i = 0; i < 5; ++i)
            {
                costs[i] = GetCombinedEntropy(a, b, i);
                cost += costs[i];
                if (cost >= costThreshold) return false;
            }
            return true;
        }

        static void HistogramAdd(VP8LHistogram h1, VP8LHistogram h2, VP8LHistogram hout)
        {
            for (int i = 0; i < 5; ++i)
            {
                int length = h1.PopulationLength(i);
                uint[] p1 = h1.Population(i);
                uint[] p2 = h2.Population(i);
                uint[] pout = hout.Population(i);
                if (h2 == hout)
                {
                    if (h1.IsUsed[i] != 0)
                    {
                        if (hout.IsUsed[i] != 0)
                            LosslessEncDsp.AddVectorEq(p1, 0, pout, 0, length);
                        else
                            Array.Copy(p1, pout, length);
                    }
                }
                else
                {
                    if (h1.IsUsed[i] != 0)
                    {
                        if (h2.IsUsed[i] != 0)
                            LosslessEncDsp.AddVector(p1, 0, p2, 0, pout, 0, length);
                        else
                            Array.Copy(p1, pout, length);
                    }
                    else if (h2.IsUsed[i] != 0)
                    {
                        Array.Copy(p2, pout, length);
                    }
                    else
                    {
                        Array.Clear(pout, 0, length);
                    }
                }
            }
            for (int i = 0; i < 5; ++i)
            {
                hout.TrivialSymbol[i] = h1.TrivialSymbol[i] == h2.TrivialSymbol[i] ? h1.TrivialSymbol[i] : NonTrivialSym;
                hout.IsUsed[i] = (byte)(h1.IsUsed[i] != 0 || h2.IsUsed[i] != 0 ? 1 : 0);
            }
        }

        static void UpdateHistogramCost(ulong bitCost, ulong[] costs, int co, VP8LHistogram h)
        {
            h.BitCost = bitCost;
            for (int i = 0; i < 5; ++i) h.Costs[i] = costs[co + i];
        }

        static bool HistogramAddEval(VP8LHistogram a, VP8LHistogram b, VP8LHistogram outH, long costThreshold, ulong[] scratchCosts)
        {
            ulong sumCost = a.BitCost + b.BitCost;
            SaturateAdd(sumCost, ref costThreshold);
            if (!GetCombinedHistogramEntropy(a, b, costThreshold, out ulong bitCost, scratchCosts)) return false;
            HistogramAdd(a, b, outH);
            UpdateHistogramCost(bitCost, scratchCosts, 0, outH);
            return true;
        }

        static bool HistogramAddThresh(VP8LHistogram a, VP8LHistogram b, long costThreshold, out long costOut, ulong[] scratchCosts)
        {
            costOut = 0;
            SaturateAdd(a.BitCost, ref costThreshold);
            if (!GetCombinedHistogramEntropy(a, b, costThreshold, out ulong cost, scratchCosts)) return false;
            costOut = (long)cost - (long)a.BitCost;
            return true;
        }

        // ------------------------------------------------------------------ entropy bins

        static void ComputeHistogramCost(VP8LHistogram h)
        {
            for (int i = 0; i < 5; ++i)
            {
                h.Costs[i] = PopulationCost(h.Population(i), h.PopulationLength(i), out h.TrivialSymbol[i], out h.IsUsed[i]);
            }
            h.BitCost = h.Costs[LITERAL] + h.Costs[RED] + h.Costs[BLUE] + h.Costs[ALPHA] + h.Costs[DISTANCE];
        }

        static int GetBinIdForEntropy(ulong min, ulong max, ulong val)
        {
            ulong range = max - min;
            if (range > 0)
            {
                ulong delta = val - min;
                return (int)((NumPartitions - 1e-6) * delta / range);
            }
            return 0;
        }

        static void HistogramBuild(int xsize, int histoBits, VP8LBackwardRefs backwardRefs, VP8LHistogramSet imageHisto)
        {
            int x = 0, y = 0;
            int histoXsize = LosslessEncDsp.SubSampleSize(xsize, histoBits);
            imageHisto.Clear();
            VP8LHistogram[] histograms = imageHisto.Histograms;
            PixOrCopy[] r = backwardRefs.Refs;
            for (int i = 0; i < backwardRefs.Size; ++i)
            {
                int ix = (y >> histoBits) * histoXsize + (x >> histoBits);
                AddSinglePixOrCopy(histograms[ix], in r[i], false, 0);
                x += r[i].Len;
                while (x >= xsize)
                {
                    x -= xsize;
                    ++y;
                }
            }
        }

        static void HistogramAnalyzeInPlace(VP8LHistogramSet imageHisto)
        {
            int writeIdx = 0;
            VP8LHistogram[] histograms = imageHisto.Histograms;
            for (int i = 0; i < imageHisto.MaxSize; ++i)
            {
                VP8LHistogram histo = histograms[i];
                ComputeHistogramCost(histo);
                if (histo.IsUsed[LITERAL] == 0 && histo.IsUsed[RED] == 0 && histo.IsUsed[BLUE] == 0 &&
                    histo.IsUsed[ALPHA] == 0 && histo.IsUsed[DISTANCE] == 0)
                {
                    // empty tile
                }
                else
                {
                    if (writeIdx != i) (histograms[writeIdx], histograms[i]) = (histograms[i], histograms[writeIdx]);
                    ++writeIdx;
                }
            }
            imageHisto.Size = writeIdx;
        }

        static void HistogramAnalyzeEntropyBin(VP8LHistogramSet imageHisto, bool lowEffort)
        {
            VP8LHistogram[] histograms = imageHisto.Histograms;
            int histoSize = imageHisto.Size;
            ulong literalMax = 0, literalMin = ulong.MaxValue;
            ulong redMax = 0, redMin = ulong.MaxValue;
            ulong blueMax = 0, blueMin = ulong.MaxValue;
            for (int i = 0; i < histoSize; ++i)
            {
                VP8LHistogram h = histograms[i];
                if (literalMax < h.Costs[LITERAL]) literalMax = h.Costs[LITERAL];
                if (literalMin > h.Costs[LITERAL]) literalMin = h.Costs[LITERAL];
                if (redMax < h.Costs[RED]) redMax = h.Costs[RED];
                if (redMin > h.Costs[RED]) redMin = h.Costs[RED];
                if (blueMax < h.Costs[BLUE]) blueMax = h.Costs[BLUE];
                if (blueMin > h.Costs[BLUE]) blueMin = h.Costs[BLUE];
            }
            for (int i = 0; i < histoSize; ++i)
            {
                VP8LHistogram h = histograms[i];
                int binId = GetBinIdForEntropy(literalMin, literalMax, h.Costs[LITERAL]);
                if (!lowEffort)
                {
                    binId = binId * NumPartitions + GetBinIdForEntropy(redMin, redMax, h.Costs[RED]);
                    binId = binId * NumPartitions + GetBinIdForEntropy(blueMin, blueMax, h.Costs[BLUE]);
                }
                h.BinId = (ushort)binId;
            }
        }

        static void HistogramCombineEntropyBin(VP8LHistogramSet imageHisto, VP8LHistogram curCombo, int numBins, int combineCostFactor, bool lowEffort)
        {
            VP8LHistogram[] histograms = imageHisto.Histograms;
            Span<short> binFirst = stackalloc short[BinSize];
            Span<ushort> binFailures = stackalloc ushort[BinSize];
            var scratchCosts = new ulong[5];
            for (int idx = 0; idx < numBins; ++idx)
            {
                binFirst[idx] = -1;
                binFailures[idx] = 0;
            }
            for (int idx = 0; idx < imageHisto.Size;)
            {
                int binId = histograms[idx].BinId;
                int first = binFirst[binId];
                if (first == -1)
                {
                    binFirst[binId] = (short)idx;
                    ++idx;
                }
                else if (lowEffort)
                {
                    HistogramAdd(histograms[idx], histograms[first], histograms[first]);
                    imageHisto.RemoveHistogram(idx);
                }
                else
                {
                    ulong bitCost = histograms[idx].BitCost;
                    long bitCostThresh = -LosslessEncDsp.DivRound((long)bitCost * combineCostFactor, 100);
                    if (HistogramAddEval(histograms[first], histograms[idx], curCombo, bitCostThresh, scratchCosts))
                    {
                        const int maxCombineFailures = 32;
                        bool tryCombine =
                            curCombo.TrivialSymbol[RED] != NonTrivialSym &&
                            curCombo.TrivialSymbol[BLUE] != NonTrivialSym &&
                            curCombo.TrivialSymbol[ALPHA] != NonTrivialSym;
                        if (!tryCombine)
                        {
                            tryCombine =
                                histograms[idx].TrivialSymbol[RED] == NonTrivialSym ||
                                histograms[idx].TrivialSymbol[BLUE] == NonTrivialSym ||
                                histograms[idx].TrivialSymbol[ALPHA] == NonTrivialSym;
                            tryCombine &=
                                histograms[first].TrivialSymbol[RED] == NonTrivialSym ||
                                histograms[first].TrivialSymbol[BLUE] == NonTrivialSym ||
                                histograms[first].TrivialSymbol[ALPHA] == NonTrivialSym;
                        }
                        if (tryCombine || binFailures[binId] >= maxCombineFailures)
                        {
                            (curCombo, histograms[first]) = (histograms[first], curCombo);
                            imageHisto.RemoveHistogram(idx);
                        }
                        else
                        {
                            ++binFailures[binId];
                            ++idx;
                        }
                    }
                    else
                    {
                        ++idx;
                    }
                }
            }
            if (lowEffort)
            {
                for (int idx = 0; idx < imageHisto.Size; ++idx) ComputeHistogramCost(histograms[idx]);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint MyRand(ref uint seed)
        {
            seed = (uint)(((ulong)seed * 48271u) % 2147483647u);
            return seed;
        }

        // ------------------------------------------------------------------ histogram pair queue

        /// <summary>HistoQueue: pairs as parallel arrays, costs[5] per pair in Costs[5 * i].</summary>
        sealed class HistoQueue
        {
            public readonly int[] Idx1;
            public readonly int[] Idx2;
            public readonly long[] CostDiff;
            public readonly ulong[] CostCombo;
            public readonly ulong[] Costs;
            public int Size;
            public readonly int MaxSize;

            public HistoQueue(int maxSize)
            {
                MaxSize = maxSize;
                Idx1 = new int[maxSize + 1];
                Idx2 = new int[maxSize + 1];
                CostDiff = new long[maxSize + 1];
                CostCombo = new ulong[maxSize + 1];
                Costs = new ulong[(maxSize + 1) * 5];
            }

            public void CopyPair(int from, int to)
            {
                Idx1[to] = Idx1[from];
                Idx2[to] = Idx2[from];
                CostDiff[to] = CostDiff[from];
                CostCombo[to] = CostCombo[from];
                Array.Copy(Costs, from * 5, Costs, to * 5, 5);
            }

            public void SwapPairs(int a, int b)
            {
                (Idx1[a], Idx1[b]) = (Idx1[b], Idx1[a]);
                (Idx2[a], Idx2[b]) = (Idx2[b], Idx2[a]);
                (CostDiff[a], CostDiff[b]) = (CostDiff[b], CostDiff[a]);
                (CostCombo[a], CostCombo[b]) = (CostCombo[b], CostCombo[a]);
                for (int i = 0; i < 5; ++i) (Costs[a * 5 + i], Costs[b * 5 + i]) = (Costs[b * 5 + i], Costs[a * 5 + i]);
            }

            /// <summary>HistoQueuePopPair.</summary>
            public void PopPair(int pair)
            {
                CopyPair(Size - 1, pair);
                --Size;
            }

            /// <summary>HistoQueueUpdateHead.</summary>
            public void UpdateHead(int pair)
            {
                if (CostDiff[pair] < CostDiff[0]) SwapPairs(0, pair);
            }

            /// <summary>HistoQueueFixPair.</summary>
            public void FixPair(int badId, int goodId, int pair)
            {
                if (Idx1[pair] == badId) Idx1[pair] = goodId;
                if (Idx2[pair] == badId) Idx2[pair] = goodId;
                if (Idx1[pair] > Idx2[pair]) (Idx1[pair], Idx2[pair]) = (Idx2[pair], Idx1[pair]);
            }
        }

        static bool HistoQueueUpdatePair(HistoQueue q, VP8LHistogram h1, VP8LHistogram h2, long costThreshold, int pair, ulong[] scratchCosts)
        {
            long sumCost = (long)(h1.BitCost + h2.BitCost);
            SaturateAdd((ulong)sumCost, ref costThreshold);
            if (!GetCombinedHistogramEntropy(h1, h2, costThreshold, out ulong costCombo, scratchCosts)) return false;
            q.CostCombo[pair] = costCombo;
            Array.Copy(scratchCosts, 0, q.Costs, pair * 5, 5);
            q.CostDiff[pair] = (long)costCombo - sumCost;
            return true;
        }

        static long HistoQueuePush(HistoQueue q, VP8LHistogram[] histograms, int idx1, int idx2, long threshold, ulong[] scratchCosts)
        {
            if (q.Size == q.MaxSize) return 0;
            if (idx1 > idx2) (idx1, idx2) = (idx2, idx1);
            // The temporary slot at index Size holds the candidate pair.
            int pair = q.Size;
            q.Idx1[pair] = idx1;
            q.Idx2[pair] = idx2;
            if (!HistoQueueUpdatePair(q, histograms[idx1], histograms[idx2], threshold, pair, scratchCosts)) return 0;
            long costDiff = q.CostDiff[pair];
            q.Size++;
            q.UpdateHead(q.Size - 1);
            return costDiff;
        }

        static void HistogramCombineGreedy(VP8LHistogramSet imageHisto, WebPPicture pic)
        {
            int imageHistoSize = imageHisto.Size;
            VP8LHistogram[] histograms = imageHisto.Histograms;
            var q = new HistoQueue(imageHistoSize * imageHistoSize);
            var scratchCosts = new ulong[5];

            for (int i = 0; i < imageHistoSize; ++i)
                for (int j = i + 1; j < imageHistoSize; ++j)
                    HistoQueuePush(q, histograms, i, j, 0, scratchCosts);

            while (q.Size > 0)
            {
                pic.ThrowIfCancelled();  // WebPSharp: libwebp has no progress point here
                int idx1 = q.Idx1[0];
                int idx2 = q.Idx2[0];
                HistogramAdd(histograms[idx2], histograms[idx1], histograms[idx1]);
                UpdateHistogramCost(q.CostCombo[0], q.Costs, 0, histograms[idx1]);
                imageHisto.RemoveHistogram(idx2);
                for (int i = 0; i < q.Size;)
                {
                    int p1 = q.Idx1[i], p2 = q.Idx2[i];
                    if (p1 == idx1 || p2 == idx1 || p1 == idx2 || p2 == idx2)
                    {
                        q.PopPair(i);
                    }
                    else
                    {
                        q.FixPair(imageHisto.Size, idx2, i);
                        q.UpdateHead(i);
                        ++i;
                    }
                }
                for (int i = 0; i < imageHisto.Size; ++i)
                {
                    if (i == idx1) continue;
                    HistoQueuePush(q, imageHisto.Histograms, idx1, i, 0, scratchCosts);
                }
            }
        }

        static bool HistogramCombineStochastic(VP8LHistogramSet imageHisto, int minClusterSize, WebPPicture pic)
        {
            uint seed = 1;
            int triesWithNoSuccess = 0;
            int outerIters = imageHisto.Size;
            int numTriesNoSuccess = outerIters / 2;
            VP8LHistogram[] histograms = imageHisto.Histograms;
            const int kHistoQueueSize = 9;
            var scratchCosts = new ulong[5];

            if (imageHisto.Size < minClusterSize) return true;

            var q = new HistoQueue(kHistoQueueSize);
            for (int iter = 0; iter < outerIters && imageHisto.Size >= minClusterSize && ++triesWithNoSuccess < numTriesNoSuccess; ++iter)
            {
                pic.ThrowIfCancelled();  // WebPSharp: libwebp has no progress point here
                long bestCost = q.Size == 0 ? 0 : q.CostDiff[0];
                uint randRange = (uint)((imageHisto.Size - 1) * imageHisto.Size);
                int numTries = imageHisto.Size / 2;

                for (int j = 0; imageHisto.Size >= 2 && j < numTries; ++j)
                {
                    uint tmp = MyRand(ref seed) % randRange;
                    uint idx1 = tmp / (uint)(imageHisto.Size - 1);
                    uint idx2 = tmp % (uint)(imageHisto.Size - 1);
                    if (idx2 >= idx1) ++idx2;
                    long currCost = HistoQueuePush(q, histograms, (int)idx1, (int)idx2, bestCost, scratchCosts);
                    if (currCost < 0)
                    {
                        bestCost = currCost;
                        if (q.Size == q.MaxSize) break;
                    }
                }
                if (q.Size == 0) continue;

                int bestIdx1 = q.Idx1[0];
                int bestIdx2 = q.Idx2[0];
                HistogramAdd(histograms[bestIdx2], histograms[bestIdx1], histograms[bestIdx1]);
                UpdateHistogramCost(q.CostCombo[0], q.Costs, 0, histograms[bestIdx1]);
                imageHisto.RemoveHistogram(bestIdx2);

                for (int j = 0; j < q.Size;)
                {
                    bool isIdx1Best = q.Idx1[j] == bestIdx1 || q.Idx1[j] == bestIdx2;
                    bool isIdx2Best = q.Idx2[j] == bestIdx1 || q.Idx2[j] == bestIdx2;
                    if (isIdx1Best && isIdx2Best)
                    {
                        q.PopPair(j);
                        continue;
                    }
                    if (isIdx1Best || isIdx2Best)
                    {
                        q.FixPair(bestIdx2, bestIdx1, j);
                        if (!HistoQueueUpdatePair(q, histograms[q.Idx1[j]], histograms[q.Idx2[j]], 0, j, scratchCosts))
                        {
                            q.PopPair(j);
                            continue;
                        }
                    }
                    q.FixPair(imageHisto.Size, bestIdx2, j);
                    q.UpdateHead(j);
                    ++j;
                }
                triesWithNoSuccess = 0;
            }
            return imageHisto.Size <= minClusterSize;
        }

        // ------------------------------------------------------------------ refinement

        static void HistogramRemapStreaming(int xsize, int histogramBits, int histoXsize, int histoYsize, int cacheBits,
                                            VP8LBackwardRefs refs, VP8LHistogramSet clusters, VP8LHistogramSet outSet, uint[] symbols,
                                            WebPPicture pic)
        {
            var rowHistos = new VP8LHistogramSet(histoXsize, cacheBits);
            int outSize = clusters.Size;
            int x = 0, y = 0;
            var scratchCosts = new ulong[5];
            outSet.Clear();
            outSet.Size = outSize;
            PixOrCopy[] r = refs.Refs;
            int c = 0, cEnd = refs.Size;
            for (int ty = 0; ty < histoYsize; ++ty)
            {
                pic.ThrowIfCancelled();  // WebPSharp: libwebp has no progress point here
                int yEnd = (ty + 1) << histogramBits;
                if (c >= cEnd || y >= yEnd)
                {
                    for (int tx = 0; tx < histoXsize; ++tx)
                    {
                        int i = ty * histoXsize + tx;
                        symbols[i] = symbols[i - 1];
                    }
                    continue;
                }
                rowHistos.Clear();
                while (c < cEnd && y < yEnd)
                {
                    while (c < cEnd && x < xsize)
                    {
                        AddSinglePixOrCopy(rowHistos.Histograms[x >> histogramBits], in r[c], false, 0);
                        x += r[c].Len;
                        ++c;
                    }
                    while (x >= xsize)
                    {
                        x -= xsize;
                        ++y;
                    }
                }
                for (int tx = 0; tx < histoXsize; ++tx)
                {
                    int i = ty * histoXsize + tx;
                    VP8LHistogram h = rowHistos.Histograms[tx];
                    int bestOut = 0;
                    long bestBits = long.MaxValue;
                    ComputeHistogramCost(h);
                    if (h.IsUsed[LITERAL] == 0 && h.IsUsed[RED] == 0 && h.IsUsed[BLUE] == 0 && h.IsUsed[ALPHA] == 0 && h.IsUsed[DISTANCE] == 0)
                    {
                        symbols[i] = symbols[i - 1];
                        continue;
                    }
                    for (int k = 0; k < outSize; ++k)
                    {
                        if (HistogramAddThresh(clusters.Histograms[k], h, bestBits, out long curBits, scratchCosts))
                        {
                            bestBits = curBits;
                            bestOut = k;
                        }
                    }
                    symbols[i] = (uint)bestOut;
                    HistogramAdd(h, outSet.Histograms[bestOut], outSet.Histograms[bestOut]);
                }
            }
        }

        static int GetCombineCostFactor(int histoSize, int quality)
        {
            int combineCostFactor = 16;
            if (quality < 90)
            {
                if (histoSize > 256) combineCostFactor /= 2;
                if (histoSize > 512) combineCostFactor /= 2;
                if (histoSize > 1024) combineCostFactor /= 2;
                if (quality <= 50) combineCostFactor /= 2;
            }
            return combineCostFactor;
        }

        /// <summary>VP8LGetHistoImageSymbols: returns the final compact histogram set. pic and percent are for progress.</summary>
        public static VP8LHistogramSet GetHistoImageSymbols(int xsize, int ysize, VP8LBackwardRefs refs, int quality, bool lowEffort,
                                                           int histogramBits, int cacheBits, uint[] histogramSymbols,
                                                           WebPPicture pic, int percentRange, ref int percent)
        {
            int histoXsize = histogramBits != 0 ? LosslessEncDsp.SubSampleSize(xsize, histogramBits) : 1;
            int histoYsize = histogramBits != 0 ? LosslessEncDsp.SubSampleSize(ysize, histogramBits) : 1;
            int imageHistoRawSize = histoXsize * histoYsize;
            var imageHisto = new VP8LHistogramSet(imageHistoRawSize, cacheBits);
            int entropyCombineNumBins = lowEffort ? NumPartitions : BinSize;

            HistogramBuild(xsize, histogramBits, refs, imageHisto);
            HistogramAnalyzeInPlace(imageHisto);
            bool entropyCombine = imageHisto.Size > entropyCombineNumBins * 2 && quality < 100;
            if (entropyCombine)
            {
                int combineCostFactor = GetCombineCostFactor(imageHistoRawSize, quality);
                VP8LHistogram tmpHisto = Allocate(cacheBits);
                HistogramAnalyzeEntropyBin(imageHisto, lowEffort);
                HistogramCombineEntropyBin(imageHisto, tmpHisto, entropyCombineNumBins, combineCostFactor, lowEffort);
            }
            if (!lowEffort || !entropyCombine)
            {
                int thresholdSize = (int)(1 + LosslessEncDsp.DivRound((long)quality * quality * quality * (MaxHistoGreedy - 1), 100 * 100 * 100));
                bool doGreedy = HistogramCombineStochastic(imageHisto, thresholdSize, pic);
                if (doGreedy) HistogramCombineGreedy(imageHisto, pic);
            }

            int outSize = imageHisto.Size;
            var outHisto = new VP8LHistogramSet(outSize, cacheBits);
            for (int i = 0; i < outSize; ++i) Copy(imageHisto.Histograms[i], outHisto.Histograms[i]);
            if (outSize == 1)
            {
                for (int i = 0; i < imageHistoRawSize; ++i) histogramSymbols[i] = 0;
            }
            else
            {
                VP8LHistogramSet clusters = outHisto;
                outHisto = new VP8LHistogramSet(outSize, cacheBits);
                HistogramRemapStreaming(xsize, histogramBits, histoXsize, histoYsize, cacheBits, refs, clusters, outHisto, histogramSymbols, pic);
            }
            pic.ReportProgressOrAbort(percent + percentRange, ref percent);
            return outHisto;
        }
    }
}
