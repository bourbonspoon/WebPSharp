// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2017 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/backward_references_cost_enc.c.

using System;
using System.Runtime.CompilerServices;

namespace WebPSharp.Lossless
{
    internal static class BackwardReferencesCost
    {
        const int ValuesInByte = 256;
        const int MaxLength = (1 << VP8LConstants.MaxLengthBits) - 1;
        const int NumLengthCodes = VP8LConstants.NumLengthCodes;
        const int NumDistanceCodes = VP8LConstants.NumDistanceCodes;
        const int CostCacheIntervalSizeMax = 500;

        sealed class CostModel
        {
            public readonly uint[] Alpha = new uint[ValuesInByte];
            public readonly uint[] Red = new uint[ValuesInByte];
            public readonly uint[] Blue = new uint[ValuesInByte];
            public readonly uint[] Distance = new uint[NumDistanceCodes];
            public readonly uint[] Literal;
            public CostModel(int cacheBits) { Literal = new uint[Histogram.NumCodes(cacheBits)]; }
        }

        static void ConvertPopulationCountTableToBitEstimates(int numSymbols, uint[] populationCounts, uint[] output)
        {
            uint sum = 0;
            int nonzeros = 0;
            for (int i = 0; i < numSymbols; ++i)
            {
                sum += populationCounts[i];
                if (populationCounts[i] > 0) ++nonzeros;
            }
            if (nonzeros <= 1)
            {
                Array.Clear(output, 0, numSymbols);
            }
            else
            {
                uint logsum = LosslessEncDsp.FastLog2(sum);
                for (int i = 0; i < numSymbols; ++i) output[i] = logsum - LosslessEncDsp.FastLog2(populationCounts[i]);
            }
        }

        static void CostModelBuild(CostModel m, int xsize, int cacheBits, VP8LBackwardRefs refs)
        {
            VP8LHistogram histo = Histogram.Allocate(cacheBits);
            Histogram.Init(histo, cacheBits, true);
            Histogram.StoreRefs(refs, true, xsize, histo);
            ConvertPopulationCountTableToBitEstimates(Histogram.NumCodes(histo.PaletteCodeBits), histo.Literal, m.Literal);
            ConvertPopulationCountTableToBitEstimates(ValuesInByte, histo.Red, m.Red);
            ConvertPopulationCountTableToBitEstimates(ValuesInByte, histo.Blue, m.Blue);
            ConvertPopulationCountTableToBitEstimates(ValuesInByte, histo.Alpha, m.Alpha);
            ConvertPopulationCountTableToBitEstimates(NumDistanceCodes, histo.Distance, m.Distance);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long GetLiteralCost(CostModel m, uint v) =>
            (long)m.Alpha[v >> 24] + m.Red[(v >> 16) & 0xff] + m.Literal[(v >> 8) & 0xff] + m.Blue[v & 0xff];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long GetCacheCost(CostModel m, uint idx) => m.Literal[ValuesInByte + NumLengthCodes + idx];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long GetLengthCost(CostModel m, uint length)
        {
            LosslessEncDsp.PrefixEncodeBits((int)length, out int code, out int extraBits);
            return (long)m.Literal[ValuesInByte + code] + ((long)extraBits << LosslessEncDsp.Log2PrecisionBits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long GetDistanceCost(CostModel m, uint distance)
        {
            LosslessEncDsp.PrefixEncodeBits((int)distance, out int code, out int extraBits);
            return (long)m.Distance[code] + ((long)extraBits << LosslessEncDsp.Log2PrecisionBits);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void AddSingleLiteralWithCostModel(uint[] argb, EncColorCache? hashers, CostModel costModel, int idx,
                                                  long prevCost, long[] cost, ushort[] distArray)
        {
            long costVal = prevCost;
            uint color = argb[idx];
            int ix = hashers != null ? hashers.Contains(color) : -1;
            if (ix >= 0)
            {
                costVal += LosslessEncDsp.DivRound(GetCacheCost(costModel, (uint)ix) * 68, 100);
            }
            else
            {
                hashers?.Insert(color);
                costVal += LosslessEncDsp.DivRound(GetLiteralCost(costModel, color) * 82, 100);
            }
            if (cost[idx] > costVal)
            {
                cost[idx] = costVal;
                distArray[idx] = 1;
            }
        }

        // ------------------------------------------------------------------ CostManager

        /// <summary>
        /// CostManager. The intervals live in a pool indexed by int (-1 for NULL). libwebp's two free lists
        /// (fixed and malloc'd) only differ in where the memory comes from, so one free list is used here.
        /// </summary>
        sealed class CostManager
        {
            // Interval pool.
            public long[] ICost = new long[64];
            public int[] IStart = new int[64];
            public int[] IEnd = new int[64];
            public int[] IIndex = new int[64];
            public int[] IPrev = new int[64];
            public int[] INext = new int[64];
            int _poolUsed;
            int _free = -1;

            public int Head = -1;
            public int Count;
            public long[] CacheCost = Array.Empty<long>();
            public int[] CacheStart = Array.Empty<int>();
            public int[] CacheEnd = Array.Empty<int>();
            public int CacheIntervalsSize;
            public readonly long[] CostCache = new long[MaxLength];
            public long[] Costs = Array.Empty<long>();
            public ushort[] DistArray = Array.Empty<ushort>();

            public int NewInterval()
            {
                if (_free >= 0)
                {
                    int n = _free;
                    _free = INext[n];
                    return n;
                }
                if (_poolUsed == ICost.Length)
                {
                    int size = ICost.Length * 2;
                    Array.Resize(ref ICost, size);
                    Array.Resize(ref IStart, size);
                    Array.Resize(ref IEnd, size);
                    Array.Resize(ref IIndex, size);
                    Array.Resize(ref IPrev, size);
                    Array.Resize(ref INext, size);
                }
                return _poolUsed++;
            }

            public void FreeInterval(int n)
            {
                INext[n] = _free;
                _free = n;
            }
        }

        static void CostManagerInit(CostManager manager, ushort[] distArray, int pixCount, CostModel costModel)
        {
            int costCacheSize = pixCount > MaxLength ? MaxLength : pixCount;
            manager.DistArray = distArray;
            for (int i = 0; i < costCacheSize; ++i) manager.CostCache[i] = GetLengthCost(costModel, (uint)i);
            int cacheIntervalsSize = 1;
            for (int i = 1; i < costCacheSize; ++i)
                if (manager.CostCache[i] != manager.CostCache[i - 1]) ++cacheIntervalsSize;
            manager.CacheIntervalsSize = cacheIntervalsSize;
            manager.CacheCost = new long[cacheIntervalsSize];
            manager.CacheStart = new int[cacheIntervalsSize];
            manager.CacheEnd = new int[cacheIntervalsSize];
            {
                int cur = 0;
                manager.CacheStart[0] = 0;
                manager.CacheEnd[0] = 1;
                manager.CacheCost[0] = manager.CostCache[0];
                for (int i = 1; i < costCacheSize; ++i)
                {
                    long costVal = manager.CostCache[i];
                    if (costVal != manager.CacheCost[cur])
                    {
                        ++cur;
                        manager.CacheStart[cur] = i;
                        manager.CacheCost[cur] = costVal;
                    }
                    manager.CacheEnd[cur] = i + 1;
                }
            }
            manager.Costs = new long[pixCount];
            manager.Costs.AsSpan().Fill(long.MaxValue);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void UpdateCost(CostManager manager, int i, int position, long cost)
        {
            int k = i - position;
            if (manager.Costs[i] > cost)
            {
                manager.Costs[i] = cost;
                manager.DistArray[i] = (ushort)(k + 1);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void UpdateCostPerInterval(CostManager manager, int start, int end, int position, long cost)
        {
            for (int i = start; i < end; ++i) UpdateCost(manager, i, position, cost);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void ConnectIntervals(CostManager manager, int prev, int next)
        {
            if (prev >= 0)
                manager.INext[prev] = next;
            else
                manager.Head = next;
            if (next >= 0) manager.IPrev[next] = prev;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void PopInterval(CostManager manager, int interval)
        {
            if (interval < 0) return;
            ConnectIntervals(manager, manager.IPrev[interval], manager.INext[interval]);
            manager.FreeInterval(interval);
            --manager.Count;
        }

        static void UpdateCostAtIndex(CostManager manager, int i, bool doCleanIntervals)
        {
            int current = manager.Head;
            while (current >= 0 && manager.IStart[current] <= i)
            {
                int next = manager.INext[current];
                if (manager.IEnd[current] <= i)
                {
                    if (doCleanIntervals) PopInterval(manager, current);
                }
                else
                {
                    UpdateCost(manager, i, manager.IIndex[current], manager.ICost[current]);
                }
                current = next;
            }
        }

        static void PositionOrphanInterval(CostManager manager, int current, int previous)
        {
            int[] istart = manager.IStart;
            if (previous < 0) previous = manager.Head;
            while (previous >= 0 && istart[current] < istart[previous]) previous = manager.IPrev[previous];
            while (previous >= 0 && manager.INext[previous] >= 0 && istart[manager.INext[previous]] < istart[current])
                previous = manager.INext[previous];
            if (previous >= 0)
                ConnectIntervals(manager, current, manager.INext[previous]);
            else
                ConnectIntervals(manager, current, manager.Head);
            ConnectIntervals(manager, previous, current);
        }

        static void InsertInterval(CostManager manager, int intervalIn, long cost, int position, int start, int end)
        {
            if (start >= end) return;
            if (manager.Count >= CostCacheIntervalSizeMax)
            {
                UpdateCostPerInterval(manager, start, end, position, cost);
                return;
            }
            int intervalNew = manager.NewInterval();
            manager.ICost[intervalNew] = cost;
            manager.IIndex[intervalNew] = position;
            manager.IStart[intervalNew] = start;
            manager.IEnd[intervalNew] = end;
            PositionOrphanInterval(manager, intervalNew, intervalIn);
            ++manager.Count;
        }

        static void PushInterval(CostManager manager, long distanceCost, int position, int len)
        {
            const int kSkipDistance = 10;
            if (len < kSkipDistance)
            {
                long[] costs = manager.Costs;
                long[] costCache = manager.CostCache;
                ushort[] distArray = manager.DistArray;
                for (int j = position; j < position + len; ++j)
                {
                    int k = j - position;
                    long costTmp = distanceCost + costCache[k];
                    if (costs[j] > costTmp)
                    {
                        costs[j] = costTmp;
                        distArray[j] = (ushort)(k + 1);
                    }
                }
                return;
            }

            int interval = manager.Head;
            for (int i = 0; i < manager.CacheIntervalsSize && manager.CacheStart[i] < len; ++i)
            {
                int start = position + manager.CacheStart[i];
                int end = position + (manager.CacheEnd[i] > len ? len : manager.CacheEnd[i]);
                long cost = distanceCost + manager.CacheCost[i];

                int intervalNext;
                for (; interval >= 0 && manager.IStart[interval] < end; interval = intervalNext)
                {
                    intervalNext = manager.INext[interval];
                    if (start >= manager.IEnd[interval]) continue;
                    if (cost >= manager.ICost[interval])
                    {
                        int startNew = manager.IEnd[interval];
                        InsertInterval(manager, interval, cost, position, start, manager.IStart[interval]);
                        start = startNew;
                        if (start >= end) break;
                        continue;
                    }
                    if (start <= manager.IStart[interval])
                    {
                        if (manager.IEnd[interval] <= end)
                        {
                            PopInterval(manager, interval);
                        }
                        else
                        {
                            manager.IStart[interval] = end;
                            break;
                        }
                    }
                    else
                    {
                        if (end < manager.IEnd[interval])
                        {
                            int endOriginal = manager.IEnd[interval];
                            manager.IEnd[interval] = start;
                            InsertInterval(manager, interval, manager.ICost[interval], manager.IIndex[interval], end, endOriginal);
                            interval = manager.INext[interval];
                            break;
                        }
                        else
                        {
                            manager.IEnd[interval] = start;
                        }
                    }
                }
                InsertInterval(manager, interval, cost, position, start, end);
            }
        }

        static void BackwardReferencesHashChainDistanceOnly(int xsize, int ysize, uint[] argb, int cacheBits,
                                                            VP8LHashChain hashChain, VP8LBackwardRefs refs, ushort[] distArray)
        {
            int pixCount = xsize * ysize;
            var costModel = new CostModel(cacheBits);
            EncColorCache? hashers = cacheBits > 0 ? new EncColorCache(cacheBits) : null;
            var costManager = new CostManager();
            int offsetPrev = -1, lenPrev = -1;
            long offsetCost = -1;
            int firstOffsetIsConstant = -1;
            int reach = 0;

            CostModelBuild(costModel, xsize, cacheBits, refs);
            CostManagerInit(costManager, distArray, pixCount, costModel);
            long[] costs = costManager.Costs;

            distArray[0] = 0;
            AddSingleLiteralWithCostModel(argb, hashers, costModel, 0, 0, costs, distArray);

            for (int i = 1; i < pixCount; ++i)
            {
                long prevCost = costs[i - 1];
                hashChain.FindCopy(i, out int offset, out int len);
                AddSingleLiteralWithCostModel(argb, hashers, costModel, i, prevCost, costs, distArray);

                if (len >= 2)
                {
                    if (offset != offsetPrev)
                    {
                        int code = BackwardReferences.DistanceToPlaneCode(xsize, offset);
                        offsetCost = GetDistanceCost(costModel, (uint)code);
                        firstOffsetIsConstant = 1;
                        PushInterval(costManager, prevCost + offsetCost, i, len);
                    }
                    else
                    {
                        if (firstOffsetIsConstant != 0)
                        {
                            reach = i - 1 + lenPrev - 1;
                            firstOffsetIsConstant = 0;
                        }
                        if (i + len - 1 > reach)
                        {
                            int offsetJ, lenJ = 0;
                            int j;
                            for (j = i; j <= reach; ++j)
                            {
                                hashChain.FindCopy(j + 1, out offsetJ, out lenJ);
                                if (offsetJ != offset)
                                {
                                    hashChain.FindCopy(j, out offsetJ, out lenJ);
                                    break;
                                }
                            }
                            UpdateCostAtIndex(costManager, j - 1, false);
                            UpdateCostAtIndex(costManager, j, false);
                            PushInterval(costManager, costs[j - 1] + offsetCost, j, lenJ);
                            reach = j + lenJ - 1;
                        }
                    }
                }
                UpdateCostAtIndex(costManager, i, true);
                offsetPrev = offset;
                lenPrev = len;
            }
        }

        static void BackwardReferencesHashChainFollowChosenPath(uint[] argb, int cacheBits, ushort[] chosenPath, int pathStart, int chosenPathSize,
                                                                VP8LHashChain hashChain, VP8LBackwardRefs refs)
        {
            EncColorCache? hashers = cacheBits > 0 ? new EncColorCache(cacheBits) : null;
            int i = 0;
            refs.Clear();
            for (int ix = 0; ix < chosenPathSize; ++ix)
            {
                int len = chosenPath[pathStart + ix];
                if (len != 1)
                {
                    int offset = hashChain.FindOffset(i);
                    refs.Add(PixOrCopy.CreateCopy((uint)offset, (ushort)len));
                    hashers?.Insert(argb, i, i + len);
                    i += len;
                }
                else
                {
                    PixOrCopy v;
                    int idx = hashers != null ? hashers.Contains(argb[i]) : -1;
                    if (idx >= 0)
                    {
                        v = PixOrCopy.CreateCacheIdx(idx);
                    }
                    else
                    {
                        hashers?.Insert(argb[i]);
                        v = PixOrCopy.CreateLiteral(argb[i]);
                    }
                    refs.Add(v);
                    ++i;
                }
            }
        }

        /// <summary>VP8LBackwardReferencesTraceBackwards.</summary>
        public static void TraceBackwards(int xsize, int ysize, uint[] argb, int cacheBits, VP8LHashChain hashChain,
                                          VP8LBackwardRefs refsSrc, VP8LBackwardRefs refsDst)
        {
            int distArraySize = xsize * ysize;
            var distArray = new ushort[distArraySize];
            BackwardReferencesHashChainDistanceOnly(xsize, ysize, argb, cacheBits, hashChain, refsSrc, distArray);

            // TraceBackwards: pack the path at the end of dist_array.
            int path = distArraySize;
            int cur = distArraySize - 1;
            while (cur >= 0)
            {
                int k = distArray[cur];
                --path;
                distArray[path] = (ushort)k;
                cur -= k;
            }
            BackwardReferencesHashChainFollowChosenPath(argb, cacheBits, distArray, path, distArraySize - path, hashChain, refsDst);
        }
    }
}
