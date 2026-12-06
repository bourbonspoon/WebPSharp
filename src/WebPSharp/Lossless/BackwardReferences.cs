// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2012 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/backward_references_enc.c/.h and src/utils/color_cache_utils.h (encoder side).

using System;
using System.Runtime.CompilerServices;
using WebPSharp.Encoder;

namespace WebPSharp.Lossless
{
    /// <summary>PixOrCopy: a literal, a color cache index or a backward copy.</summary>
    internal struct PixOrCopy
    {
        public const byte kLiteral = 0, kCacheIdx = 1, kCopy = 2;

        public byte Mode;
        public ushort Len;
        public uint ArgbOrDistance;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static PixOrCopy CreateCopy(uint distance, ushort len) => new PixOrCopy { Mode = kCopy, ArgbOrDistance = distance, Len = len };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static PixOrCopy CreateCacheIdx(int idx) => new PixOrCopy { Mode = kCacheIdx, ArgbOrDistance = (uint)idx, Len = 1 };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static PixOrCopy CreateLiteral(uint argb) => new PixOrCopy { Mode = kLiteral, ArgbOrDistance = argb, Len = 1 };

        public bool IsLiteral => Mode == kLiteral;
        public bool IsCacheIdx => Mode == kCacheIdx;
        public bool IsCopy => Mode == kCopy;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Literal(int component) => (ArgbOrDistance >> (component * 8)) & 0xff;
    }

    /// <summary>
    /// VP8LBackwardRefs. libwebp keeps a chain of fixed-size blocks; a growable array gives the same sequence.
    /// </summary>
    internal sealed class VP8LBackwardRefs
    {
        public PixOrCopy[] Refs;
        public int Size;

        public VP8LBackwardRefs(int blockSize)
        {
            const int MinBlockSize = 256;
            Refs = new PixOrCopy[blockSize < MinBlockSize ? MinBlockSize : blockSize];
        }

        /// <summary>VP8LClearBackwardRefs.</summary>
        public void Clear() => Size = 0;

        /// <summary>VP8LBackwardRefsCursorAdd.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Add(PixOrCopy v)
        {
            if (Size == Refs.Length) Grow();
            Refs[Size++] = v;
        }

        void Grow()
        {
            var n = new PixOrCopy[Refs.Length * 2];
            Array.Copy(Refs, n, Size);
            Refs = n;
        }

        /// <summary>BackwardRefsSwap.</summary>
        public static void Swap(VP8LBackwardRefs a, VP8LBackwardRefs b)
        {
            (a.Refs, b.Refs) = (b.Refs, a.Refs);
            (a.Size, b.Size) = (b.Size, a.Size);
        }

        /// <summary>BackwardRefsClone: copies 'from' into this.</summary>
        public void CloneFrom(VP8LBackwardRefs from)
        {
            if (Refs.Length < from.Size) Refs = new PixOrCopy[from.Refs.Length];
            Array.Copy(from.Refs, Refs, from.Size);
            Size = from.Size;
        }
    }

    /// <summary>VP8LColorCache (encoder side).</summary>
    internal sealed class EncColorCache
    {
        public const uint kHashMul = 0x1e35a7bdu;
        public readonly uint[] Colors;
        public readonly int HashShift;
        public readonly int HashBits;

        public EncColorCache(int hashBits)
        {
            Colors = new uint[1 << hashBits];
            HashShift = 32 - hashBits;
            HashBits = hashBits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int HashPix(uint argb, int shift) => (int)((argb * kHashMul) >> shift);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetIndex(uint argb) => HashPix(argb, HashShift);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint Lookup(int key) => Colors[key];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Set(int key, uint argb) => Colors[key] = argb;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Insert(uint argb) => Colors[HashPix(argb, HashShift)] = argb;

        /// <summary>VP8LColorCacheInsert over argb[from..to).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Insert(uint[] argb, int from, int to)
        {
            uint[] colors = Colors;
            int shift = HashShift;
            for (int i = from; i < to; ++i)
            {
                uint a = argb[i];
                colors[(int)((a * kHashMul) >> shift)] = a;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Contains(uint argb)
        {
            int key = HashPix(argb, HashShift);
            return Colors[key] == argb ? key : -1;
        }
    }

    /// <summary>VP8LHashChain.</summary>
    internal sealed class VP8LHashChain
    {
        public const int HashBits = 18;
        public const int HashSize = 1 << HashBits;

        // The 20 most significant bits hold the offset of the best match, the lower 12 its length.
        public uint[] OffsetLength;
        public int Size;

        public VP8LHashChain(int size)
        {
            OffsetLength = new uint[size];
            Size = size;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int FindOffset(int basePosition) => (int)(OffsetLength[basePosition] >> VP8LConstants.MaxLengthBits);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int FindLength(int basePosition) => (int)(OffsetLength[basePosition] & ((1u << VP8LConstants.MaxLengthBits) - 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void FindCopy(int basePosition, out int offset, out int length)
        {
            uint v = OffsetLength[basePosition];
            offset = (int)(v >> VP8LConstants.MaxLengthBits);
            length = (int)(v & ((1u << VP8LConstants.MaxLengthBits) - 1));
        }
    }

    internal static class BackwardReferences
    {
        public const int MaxColorCacheBits = 10;
        public const int MaxRefsBlockPerImage = 16;
        public const int kLZ77Standard = 1, kLZ77RLE = 2, kLZ77Box = 4;

        const int MinLength = 4;
        const int MaxLength = (1 << VP8LConstants.MaxLengthBits) - 1;
        const int LZ77WindowSize = (1 << 20) - 120;
        const uint kHashMultiplierHi = 0xc6a4a793u;
        const uint kHashMultiplierLo = 0x5bd1e996u;
        const int WindowOffsetsSizeMax = 32;

        static readonly byte[] plane_to_code_lut = {
            96,  73,  55,  39,  23, 13, 5,  1,  255, 255, 255, 255, 255, 255, 255, 255,
            101, 78,  58,  42,  26, 16, 8,  2,  0,   3,   9,   17,  27,  43,  59,  79,
            102, 86,  62,  46,  32, 20, 10, 6,  4,   7,   11,  21,  33,  47,  63,  87,
            105, 90,  70,  52,  37, 28, 18, 14, 12,  15,  19,  29,  38,  53,  71,  91,
            110, 99,  82,  66,  48, 35, 30, 24, 22,  25,  31,  36,  49,  67,  83,  100,
            115, 108, 94,  76,  64, 50, 44, 40, 34,  41,  45,  51,  65,  77,  95,  109,
            118, 113, 103, 92,  80, 68, 60, 56, 54,  57,  61,  69,  81,  93,  104, 114,
            119, 116, 111, 106, 97, 88, 84, 74, 72,  75,  85,  89,  98,  107, 112, 117 };

        /// <summary>VP8LDistanceToPlaneCode.</summary>
        public static int DistanceToPlaneCode(int xsize, int dist)
        {
            int yoffset = dist / xsize;
            int xoffset = dist - yoffset * xsize;
            if (xoffset <= 8 && yoffset < 8)
                return plane_to_code_lut[yoffset * 16 + 8 - xoffset] + 1;
            else if (xoffset > xsize - 8 && yoffset < 7)
                return plane_to_code_lut[(yoffset + 1) * 16 + 8 + (xsize - xoffset)] + 1;
            return dist + 120;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int FindMatchLength(uint[] argb, int a1, int a2, int bestLenMatch, int maxLimit)
        {
            if (argb[a1 + bestLenMatch] != argb[a2 + bestLenMatch]) return 0;
            return LosslessEncDsp.VectorMismatch(argb, a1, argb, a2, maxLimit);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint GetPixPairHash64(uint a0, uint a1)
        {
            uint key = a1 * kHashMultiplierHi;
            key += a0 * kHashMultiplierLo;
            return key >> (32 - VP8LHashChain.HashBits);
        }

        static int GetMaxItersForQuality(int quality) => 8 + (quality * quality) / 128;

        static int GetWindowSizeForHashChain(int quality, int xsize)
        {
            int maxWindowSize = quality > 75 ? LZ77WindowSize
                              : quality > 50 ? (xsize << 8)
                              : quality > 25 ? (xsize << 6)
                              : (xsize << 4);
            return maxWindowSize > LZ77WindowSize ? LZ77WindowSize : maxWindowSize;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int MaxFindCopyLength(int len) => len < MaxLength ? len : MaxLength;

        /// <summary>VP8LHashChainFill: pre-computes the best matches for argb. pic and percent are for progress.</summary>
        public static void HashChainFill(VP8LHashChain p, int quality, uint[] argb, int xsize, int ysize, bool lowEffort,
                                         WebPPicture pic, int percentRange, ref int percent)
        {
            int size = xsize * ysize;
            int iterMax = GetMaxItersForQuality(quality);
            uint windowSize = (uint)GetWindowSizeForHashChain(quality, xsize);
            int remainingPercent = percentRange;
            int percentStart = percent;
            uint[] chain = p.OffsetLength; // used as an int32 chain first
            int pos;

            if (size <= 2)
            {
                p.OffsetLength[0] = p.OffsetLength[size - 1] = 0;
                return;
            }

            percentRange = remainingPercent / 2;
            remainingPercent -= percentRange;
            var progress = new ProgressSpan(pic, percentStart, percentRange, size - 2);

            var hashToFirstIndex = new int[VP8LHashChain.HashSize];
            hashToFirstIndex.AsSpan().Fill(-1);

            bool argbComp = argb[0] == argb[1];
            for (pos = 0; pos < size - 2;)
            {
                uint hashCode;
                bool argbCompNext = argb[pos + 1] == argb[pos + 2];
                if (argbComp && argbCompNext)
                {
                    uint tmp0 = argb[pos];
                    uint len = 1;
                    while (pos + (int)len + 2 < size && argb[pos + len + 2] == argb[pos]) ++len;
                    if (len > MaxLength)
                    {
                        chain.AsSpan(pos, (int)(len - MaxLength)).Fill(0xffffffffu);
                        pos += (int)(len - MaxLength);
                        len = MaxLength;
                    }
                    while (len != 0)
                    {
                        uint tmp1 = len--;
                        hashCode = GetPixPairHash64(tmp0, tmp1);
                        chain[pos] = (uint)hashToFirstIndex[hashCode];
                        hashToFirstIndex[hashCode] = pos++;
                    }
                    argbComp = false;
                }
                else
                {
                    hashCode = GetPixPairHash64(argb[pos], argb[pos + 1]);
                    chain[pos] = (uint)hashToFirstIndex[hashCode];
                    hashToFirstIndex[hashCode] = pos++;
                    argbComp = argbCompNext;
                }
                progress.ReportOrAbort(pos, ref percent);
            }
            // Process the penultimate pixel.
            chain[pos] = (uint)hashToFirstIndex[GetPixPairHash64(argb[pos], argb[pos + 1])];

            percentStart += percentRange;
            pic.ReportProgressOrAbort(percentStart, ref percent);
            percentRange = remainingPercent;
            progress = new ProgressSpan(pic, percentStart, percentRange, size - 2);

            uint[] offsetLength = p.OffsetLength;
            offsetLength[0] = offsetLength[size - 1] = 0;
            for (uint basePosition = (uint)(size - 2); basePosition > 0;)
            {
                int maxLen = MaxFindCopyLength(size - 1 - (int)basePosition);
                int argbStart = (int)basePosition;
                int iter = iterMax;
                int bestLength = 0;
                uint bestDistance = 0;
                uint bestArgb;
                int minPos = basePosition > windowSize ? (int)(basePosition - windowSize) : 0;
                int lengthMax = maxLen < 256 ? maxLen : 256;
                uint maxBasePosition;

                pos = (int)chain[basePosition];
                if (!lowEffort)
                {
                    int currLength;
                    if (basePosition >= (uint)xsize)
                    {
                        currLength = FindMatchLength(argb, argbStart - xsize, argbStart, bestLength, maxLen);
                        if (currLength > bestLength)
                        {
                            bestLength = currLength;
                            bestDistance = (uint)xsize;
                        }
                        --iter;
                    }
                    currLength = FindMatchLength(argb, argbStart - 1, argbStart, bestLength, maxLen);
                    if (currLength > bestLength)
                    {
                        bestLength = currLength;
                        bestDistance = 1;
                    }
                    --iter;
                    if (bestLength == MaxLength) pos = minPos - 1;
                }
                bestArgb = argb[argbStart + bestLength];

                for (; pos >= minPos && --iter != 0; pos = (int)chain[pos])
                {
                    if (argb[pos + bestLength] != bestArgb) continue;
                    int currLength = LosslessEncDsp.VectorMismatch(argb, pos, argb, argbStart, maxLen);
                    if (bestLength < currLength)
                    {
                        bestLength = currLength;
                        bestDistance = basePosition - (uint)pos;
                        bestArgb = argb[argbStart + bestLength];
                        if (bestLength >= lengthMax) break;
                    }
                }
                maxBasePosition = basePosition;
                while (true)
                {
                    offsetLength[basePosition] = (bestDistance << VP8LConstants.MaxLengthBits) | (uint)bestLength;
                    --basePosition;
                    if (bestDistance == 0 || basePosition == 0) break;
                    if (basePosition < bestDistance || argb[basePosition - bestDistance] != argb[basePosition]) break;
                    if (bestLength == MaxLength && bestDistance != 1 && basePosition + MaxLength < maxBasePosition) break;
                    if (bestLength < MaxLength)
                    {
                        ++bestLength;
                        maxBasePosition = basePosition;
                    }
                }
                progress.ReportOrAbort(size - 2 - basePosition, ref percent);
            }
            pic.ReportProgressOrAbort(percentStart + percentRange, ref percent);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void AddSingleLiteral(uint pixel, EncColorCache? hashers, VP8LBackwardRefs refs)
        {
            PixOrCopy v;
            if (hashers != null)
            {
                int key = hashers.GetIndex(pixel);
                if (hashers.Lookup(key) == pixel)
                {
                    v = PixOrCopy.CreateCacheIdx(key);
                }
                else
                {
                    v = PixOrCopy.CreateLiteral(pixel);
                    hashers.Set(key, pixel);
                }
            }
            else
            {
                v = PixOrCopy.CreateLiteral(pixel);
            }
            refs.Add(v);
        }

        static void BackwardReferencesRle(int xsize, int ysize, uint[] argb, int cacheBits, VP8LBackwardRefs refs)
        {
            int pixCount = xsize * ysize;
            EncColorCache? hashers = cacheBits > 0 ? new EncColorCache(cacheBits) : null;
            refs.Clear();
            AddSingleLiteral(argb[0], hashers, refs);
            int i = 1;
            while (i < pixCount)
            {
                int maxLen = MaxFindCopyLength(pixCount - i);
                int rleLen = FindMatchLength(argb, i, i - 1, 0, maxLen);
                int prevRowLen = i < xsize ? 0 : FindMatchLength(argb, i, i - xsize, 0, maxLen);
                if (rleLen >= prevRowLen && rleLen >= MinLength)
                {
                    refs.Add(PixOrCopy.CreateCopy(1, (ushort)rleLen));
                    i += rleLen;
                }
                else if (prevRowLen >= MinLength)
                {
                    refs.Add(PixOrCopy.CreateCopy((uint)xsize, (ushort)prevRowLen));
                    hashers?.Insert(argb, i, i + prevRowLen);
                    i += prevRowLen;
                }
                else
                {
                    AddSingleLiteral(argb[i], hashers, refs);
                    i++;
                }
            }
        }

        static void BackwardReferencesLz77(int xsize, int ysize, uint[] argb, int cacheBits, VP8LHashChain hashChain, VP8LBackwardRefs refs)
        {
            int iLastCheck = -1;
            int pixCount = xsize * ysize;
            EncColorCache? hashers = cacheBits > 0 ? new EncColorCache(cacheBits) : null;
            refs.Clear();
            for (int i = 0; i < pixCount;)
            {
                hashChain.FindCopy(i, out int offset, out int len);
                if (len >= MinLength)
                {
                    int lenIni = len;
                    int maxReach = 0;
                    int jMax = i + lenIni >= pixCount ? pixCount - 1 : i + lenIni;
                    iLastCheck = i > iLastCheck ? i : iLastCheck;
                    for (int j = iLastCheck + 1; j <= jMax; ++j)
                    {
                        int lenJ = hashChain.FindLength(j);
                        int reach = j + (lenJ >= MinLength ? lenJ : 1);
                        if (reach > maxReach)
                        {
                            len = j - i;
                            maxReach = reach;
                            if (maxReach >= pixCount) break;
                        }
                    }
                }
                else
                {
                    len = 1;
                }
                if (len == 1)
                {
                    AddSingleLiteral(argb[i], hashers, refs);
                }
                else
                {
                    refs.Add(PixOrCopy.CreateCopy((uint)offset, (ushort)len));
                    hashers?.Insert(argb, i, i + len);
                }
                i += len;
            }
        }

        static void BackwardReferencesLz77Box(int xsize, int ysize, uint[] argb, int cacheBits, VP8LHashChain hashChainBest, VP8LHashChain hashChain, VP8LBackwardRefs refs)
        {
            int i;
            int pixCount = xsize * ysize;
            Span<int> windowOffsets = stackalloc int[WindowOffsetsSizeMax];
            Span<int> windowOffsetsNew = stackalloc int[WindowOffsetsSizeMax];
            windowOffsets.Clear();
            windowOffsetsNew.Clear();
            int windowOffsetsSize = 0;
            int windowOffsetsNewSize = 0;
            var counts = new ushort[pixCount];
            int bestOffsetPrev = -1, bestLengthPrev = -1;

            counts[pixCount - 1] = 1;
            for (i = pixCount - 2; i >= 0; --i)
            {
                if (argb[i] == argb[i + 1])
                    counts[i] = (ushort)(counts[i + 1] + (counts[i + 1] != MaxLength ? 1 : 0));
                else
                    counts[i] = 1;
            }

            for (int y = 0; y <= 6; ++y)
            {
                for (int x = -6; x <= 6; ++x)
                {
                    int offset = y * xsize + x;
                    if (offset <= 0) continue;
                    int planeCode = DistanceToPlaneCode(xsize, offset) - 1;
                    if (planeCode >= WindowOffsetsSizeMax) continue;
                    windowOffsets[planeCode] = offset;
                }
            }
            for (i = 0; i < WindowOffsetsSizeMax; ++i)
            {
                if (windowOffsets[i] == 0) continue;
                windowOffsets[windowOffsetsSize++] = windowOffsets[i];
            }
            for (i = 0; i < windowOffsetsSize; ++i)
            {
                bool isReachable = false;
                for (int j = 0; j < windowOffsetsSize && !isReachable; ++j)
                    isReachable |= windowOffsets[i] == windowOffsets[j] + 1;
                if (!isReachable)
                {
                    windowOffsetsNew[windowOffsetsNewSize] = windowOffsets[i];
                    ++windowOffsetsNewSize;
                }
            }

            uint[] ol = hashChain.OffsetLength;
            ol[0] = 0;
            for (i = 1; i < pixCount; ++i)
            {
                int ind;
                int bestLength = hashChainBest.FindLength(i);
                int bestOffset = 0;
                bool doCompute = true;

                if (bestLength >= MaxLength)
                {
                    bestOffset = hashChainBest.FindOffset(i);
                    for (ind = 0; ind < windowOffsetsSize; ++ind)
                    {
                        if (bestOffset == windowOffsets[ind])
                        {
                            doCompute = false;
                            break;
                        }
                    }
                }
                if (doCompute)
                {
                    bool usePrev = bestLengthPrev > 1 && bestLengthPrev < MaxLength;
                    int numInd = usePrev ? windowOffsetsNewSize : windowOffsetsSize;
                    bestLength = usePrev ? bestLengthPrev - 1 : 0;
                    bestOffset = usePrev ? bestOffsetPrev : 0;
                    for (ind = 0; ind < numInd; ++ind)
                    {
                        int currLength = 0;
                        int j = i;
                        int jOffset = usePrev ? i - windowOffsetsNew[ind] : i - windowOffsets[ind];
                        if (jOffset < 0 || argb[jOffset] != argb[i]) continue;
                        do
                        {
                            int countsJOffset = counts[jOffset];
                            int countsJ = counts[j];
                            if (countsJOffset != countsJ)
                            {
                                currLength += countsJOffset < countsJ ? countsJOffset : countsJ;
                                break;
                            }
                            currLength += countsJOffset;
                            jOffset += countsJOffset;
                            j += countsJOffset;
                        } while (currLength <= MaxLength && j < pixCount && argb[jOffset] == argb[j]);

                        if (bestLength < currLength)
                        {
                            bestOffset = usePrev ? windowOffsetsNew[ind] : windowOffsets[ind];
                            if (currLength >= MaxLength)
                            {
                                bestLength = MaxLength;
                                break;
                            }
                            else
                            {
                                bestLength = currLength;
                            }
                        }
                    }
                }
                if (bestLength <= MinLength)
                {
                    ol[i] = 0;
                    bestOffsetPrev = 0;
                    bestLengthPrev = 0;
                }
                else
                {
                    ol[i] = ((uint)bestOffset << VP8LConstants.MaxLengthBits) | (uint)bestLength;
                    bestOffsetPrev = bestOffset;
                    bestLengthPrev = bestLength;
                }
            }
            ol[0] = 0;
            BackwardReferencesLz77(xsize, ysize, argb, cacheBits, hashChain, refs);
        }

        static void BackwardReferences2DLocality(int xsize, VP8LBackwardRefs refs)
        {
            PixOrCopy[] r = refs.Refs;
            for (int i = 0; i < refs.Size; ++i)
            {
                if (r[i].IsCopy)
                {
                    int dist = (int)r[i].ArgbOrDistance;
                    r[i].ArgbOrDistance = (uint)DistanceToPlaneCode(xsize, dist);
                }
            }
        }

        /// <summary>CalculateBestCacheSize: returns the best cache bits (0 disables the cache).</summary>
        static int CalculateBestCacheSize(uint[] argb, int quality, VP8LBackwardRefs refs, int bestCacheBitsIn)
        {
            int cacheBitsMax = quality <= 25 ? 0 : bestCacheBitsIn;
            if (cacheBitsMax == 0) return 0;

            ulong entropyMin = ulong.MaxValue;
            int bestCacheBits = 0;
            var hashers = new EncColorCache?[MaxColorCacheBits + 1];
            var histos = new VP8LHistogram[MaxColorCacheBits + 1];
            for (int i = 0; i <= cacheBitsMax; ++i)
            {
                histos[i] = Histogram.Allocate(i);
                Histogram.Init(histos[i], i, true);
                if (i == 0) continue;
                hashers[i] = new EncColorCache(i);
            }

            const int NumLiteralCodes = VP8LConstants.NumLiteralCodes;
            const int NumLengthCodes = VP8LConstants.NumLengthCodes;
            int a = 0; // index into argb
            PixOrCopy[] r = refs.Refs;
            for (int ri = 0; ri < refs.Size; ++ri)
            {
                if (r[ri].IsLiteral)
                {
                    uint pix = argb[a++];
                    uint pa = (pix >> 24) & 0xff;
                    uint pr = (pix >> 16) & 0xff;
                    uint pg = (pix >> 8) & 0xff;
                    uint pb = pix & 0xff;
                    int key = EncColorCache.HashPix(pix, 32 - cacheBitsMax);
                    VP8LHistogram h0 = histos[0];
                    ++h0.Blue[pb];
                    ++h0.Literal[pg];
                    ++h0.Red[pr];
                    ++h0.Alpha[pa];
                    for (int i = cacheBitsMax; i >= 1; --i, key >>= 1)
                    {
                        EncColorCache hc = hashers[i]!;
                        if (hc.Lookup(key) == pix)
                        {
                            ++histos[i].Literal[NumLiteralCodes + NumLengthCodes + key];
                        }
                        else
                        {
                            hc.Set(key, pix);
                            VP8LHistogram hi = histos[i];
                            ++hi.Blue[pb];
                            ++hi.Literal[pg];
                            ++hi.Red[pr];
                            ++hi.Alpha[pa];
                        }
                    }
                }
                else
                {
                    int len = r[ri].Len;
                    uint argbPrev = argb[a] ^ 0xffffffffu;
                    LosslessEncDsp.PrefixEncode(len, out int code, out _, out _);
                    for (int i = 0; i <= cacheBitsMax; ++i) ++histos[i].Literal[NumLiteralCodes + code];
                    do
                    {
                        uint cur = argb[a];
                        if (cur != argbPrev)
                        {
                            int key = EncColorCache.HashPix(cur, 32 - cacheBitsMax);
                            for (int i = cacheBitsMax; i >= 1; --i, key >>= 1) hashers[i]!.Colors[key] = cur;
                            argbPrev = cur;
                        }
                        a++;
                    } while (--len != 0);
                }
            }

            for (int i = 0; i <= cacheBitsMax; ++i)
            {
                ulong entropy = Histogram.EstimateBits(histos[i]);
                if (i == 0 || entropy < entropyMin)
                {
                    entropyMin = entropy;
                    bestCacheBits = i;
                }
            }
            return bestCacheBits;
        }

        static void BackwardRefsWithLocalCache(uint[] argb, int cacheBits, VP8LBackwardRefs refs)
        {
            int pixelIndex = 0;
            var hashers = new EncColorCache(cacheBits);
            PixOrCopy[] r = refs.Refs;
            for (int ri = 0; ri < refs.Size; ++ri)
            {
                if (r[ri].IsLiteral)
                {
                    uint argbLiteral = r[ri].ArgbOrDistance;
                    int ix = hashers.Contains(argbLiteral);
                    if (ix >= 0)
                        r[ri] = PixOrCopy.CreateCacheIdx(ix);
                    else
                        hashers.Insert(argbLiteral);
                    ++pixelIndex;
                }
                else
                {
                    hashers.Insert(argb, pixelIndex, pixelIndex + r[ri].Len);
                    pixelIndex += r[ri].Len;
                }
            }
        }

        static void GetBackwardReferencesLowEffort(int width, int height, uint[] argb, VP8LHashChain hashChain, VP8LBackwardRefs refsLz77)
        {
            BackwardReferencesLz77(width, height, argb, 0, hashChain, refsLz77);
            BackwardReferences2DLocality(width, refsLz77);
        }

        static void GetBackwardReferences(int width, int height, uint[] argb, int quality, int lz77TypesToTry, int cacheBitsMax,
                                          bool doNoCache, VP8LHashChain hashChain, VP8LBackwardRefs[] refs, out int cacheBitsBest,
                                          WebPPicture pic)
        {
            cacheBitsBest = 0;
            Span<int> lz77TypesBest = stackalloc int[2];
            Span<ulong> bitCostsBest = stackalloc ulong[2];
            lz77TypesBest.Clear();
            bitCostsBest[0] = bitCostsBest[1] = ulong.MaxValue;
            VP8LHashChain? hashChainBox = null;
            VP8LBackwardRefs refsTmp = refs[doNoCache ? 2 : 1];
            VP8LHistogram histo = Histogram.Allocate(MaxColorCacheBits);

            for (int lz77Type = 1; lz77TypesToTry != 0; lz77TypesToTry &= ~lz77Type, lz77Type <<= 1)
            {
                ulong bitCost = 0;
                if ((lz77TypesToTry & lz77Type) == 0) continue;
                pic.ThrowIfCancelled();  // WebPSharp: libwebp reports progress only at the end
                switch (lz77Type)
                {
                    case kLZ77RLE:
                        BackwardReferencesRle(width, height, argb, 0, refsTmp);
                        break;
                    case kLZ77Standard:
                        BackwardReferencesLz77(width, height, argb, 0, hashChain, refsTmp);
                        break;
                    case kLZ77Box:
                        hashChainBox = new VP8LHashChain(width * height);
                        BackwardReferencesLz77Box(width, height, argb, 0, hashChain, hashChainBox, refsTmp);
                        break;
                }

                for (int i = 1; i >= 0; --i)
                {
                    int cacheBits = i == 1 ? 0 : cacheBitsMax;
                    if (i == 1 && !doNoCache) continue;
                    if (i == 0)
                    {
                        pic.ThrowIfCancelled();
                        cacheBits = CalculateBestCacheSize(argb, quality, refsTmp, cacheBits);
                        if (cacheBits > 0) BackwardRefsWithLocalCache(argb, cacheBits, refsTmp);
                    }
                    if (i == 0 && doNoCache && cacheBits == 0)
                    {
                        // No need to re-compute bit_cost as it was computed at i == 1.
                    }
                    else
                    {
                        Histogram.Create(histo, refsTmp, cacheBits);
                        bitCost = Histogram.EstimateBits(histo);
                    }
                    if (bitCost < bitCostsBest[i])
                    {
                        if (i == 1)
                            refs[1].CloneFrom(refsTmp);
                        else
                            VP8LBackwardRefs.Swap(refsTmp, refs[0]);
                        bitCostsBest[i] = bitCost;
                        lz77TypesBest[i] = lz77Type;
                        if (i == 0) cacheBitsBest = cacheBits;
                    }
                }
            }

            for (int i = 1; i >= 0; --i)
            {
                if (i == 1 && !doNoCache) continue;
                if ((lz77TypesBest[i] == kLZ77Standard || lz77TypesBest[i] == kLZ77Box) && quality >= 25)
                {
                    pic.ThrowIfCancelled();
                    VP8LHashChain hashChainTmp = lz77TypesBest[i] == kLZ77Standard ? hashChain : hashChainBox!;
                    int cacheBits = i == 1 ? 0 : cacheBitsBest;
                    BackwardReferencesCost.TraceBackwards(width, height, argb, cacheBits, hashChainTmp, refs[i], refsTmp);
                    Histogram.Create(histo, refsTmp, cacheBits);
                    ulong bitCostTrace = Histogram.EstimateBits(histo);
                    if (bitCostTrace < bitCostsBest[i]) VP8LBackwardRefs.Swap(refsTmp, refs[i]);
                }
                BackwardReferences2DLocality(width, refs[i]);
                if (i == 1 && lz77TypesBest[0] == lz77TypesBest[1] && cacheBitsBest == 0)
                {
                    refs[0].CloneFrom(refs[1]);
                    break;
                }
            }
        }

        /// <summary>VP8LGetBackwardReferences.</summary>
        public static void GetBackwardReferences(int width, int height, uint[] argb, int quality, bool lowEffort, int lz77TypesToTry,
                                                 int cacheBitsMax, bool doNoCache, VP8LHashChain hashChain, VP8LBackwardRefs[] refs, out int cacheBitsBest,
                                                 WebPPicture pic, int percentRange, ref int percent)
        {
            if (lowEffort)
            {
                // GetBackwardReferencesLowEffort sets the cache bits to 0.
                cacheBitsBest = 0;
                GetBackwardReferencesLowEffort(width, height, argb, hashChain, refs[0]);
            }
            else
            {
                GetBackwardReferences(width, height, argb, quality, lz77TypesToTry, cacheBitsMax, doNoCache, hashChain, refs, out cacheBitsBest, pic);
            }
            pic.ReportProgressOrAbort(percent + percentRange, ref percent);
        }
    }
}
