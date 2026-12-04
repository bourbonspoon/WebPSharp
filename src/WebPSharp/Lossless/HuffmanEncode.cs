// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/huffman_encode_utils.c/.h.

using System;
using System.Collections.Generic;

namespace WebPSharp.Lossless
{
    /// <summary>HuffmanTreeToken: the tree header in coded form.</summary>
    internal struct HuffmanTreeToken
    {
        public byte Code;       // value (0..15) or escape code (16, 17, 18)
        public byte ExtraBits;  // extra bits for escape codes
    }

    /// <summary>HuffmanTreeCode: code lengths and codes of NumSymbols symbols, views into shared arrays.</summary>
    internal struct HuffmanTreeCode
    {
        public int NumSymbols;
        public byte[] CodeLengths;
        public int CodeLengthsOffset;
        public ushort[] Codes;
        public int CodesOffset;
    }

    /// <summary>HuffmanTree node.</summary>
    internal struct HuffmanTree
    {
        public uint TotalCount;
        public int Value;
        public int PoolIndexLeft;
        public int PoolIndexRight;
    }

    internal static class HuffmanEncode
    {
        const int MaxAllowedCodeLength = 15;

        sealed class TreeComparer : IComparer<HuffmanTree>
        {
            public static readonly TreeComparer Instance = new TreeComparer();
            // More total_count first, then larger value first... as CompareHuffmanTrees: value ascending on ties.
            public int Compare(HuffmanTree t1, HuffmanTree t2)
            {
                if (t1.TotalCount > t2.TotalCount) return -1;
                if (t1.TotalCount < t2.TotalCount) return 1;
                if (t1.Value == t2.Value) return 0;
                return t1.Value < t2.Value ? -1 : 1;
            }
        }

        static bool ValuesShouldBeCollapsedToStrideAverage(int a, int b) => Math.Abs(a - b) < 4;

        static void OptimizeHuffmanForRle(int length, byte[] goodForRle, uint[] counts, int c)
        {
            int i;
            for (; length >= 0; --length)
            {
                if (length == 0) return; // all zeros
                if (counts[c + length - 1] != 0) break;
            }
            {
                uint symbol = counts[c];
                int stride = 0;
                for (i = 0; i < length + 1; ++i)
                {
                    if (i == length || counts[c + i] != symbol)
                    {
                        if ((symbol == 0 && stride >= 5) || (symbol != 0 && stride >= 7))
                        {
                            for (int k = 0; k < stride; ++k) goodForRle[i - k - 1] = 1;
                        }
                        stride = 1;
                        if (i != length) symbol = counts[c + i];
                    }
                    else
                    {
                        ++stride;
                    }
                }
            }
            {
                uint stride = 0;
                uint limit = counts[c];
                uint sum = 0;
                for (i = 0; i < length + 1; ++i)
                {
                    if (i == length || goodForRle[i] != 0 || (i != 0 && goodForRle[i - 1] != 0) ||
                        !ValuesShouldBeCollapsedToStrideAverage((int)counts[c + i], (int)limit))
                    {
                        if (stride >= 4 || (stride >= 3 && sum == 0))
                        {
                            uint count = (sum + stride / 2) / stride;
                            if (count < 1) count = 1;
                            if (sum == 0) count = 0;
                            for (uint k = 0; k < stride; ++k) counts[c + i - (int)k - 1] = count;
                        }
                        stride = 0;
                        sum = 0;
                        if (i < length - 3)
                            limit = (counts[c + i] + counts[c + i + 1] + counts[c + i + 2] + counts[c + i + 3] + 2) / 4;
                        else if (i < length)
                            limit = counts[c + i];
                        else
                            limit = 0;
                    }
                    ++stride;
                    if (i != length)
                    {
                        sum += counts[c + i];
                        if (stride >= 4) limit = (sum + stride / 2) / stride;
                    }
                }
            }
        }

        static void SetBitDepths(HuffmanTree[] trees, int node, int poolBase, byte[] bitDepths, int bd, int level)
        {
            ref HuffmanTree t = ref trees[node];
            if (t.PoolIndexLeft >= 0)
            {
                SetBitDepths(trees, poolBase + t.PoolIndexLeft, poolBase, bitDepths, bd, level + 1);
                SetBitDepths(trees, poolBase + trees[node].PoolIndexRight, poolBase, bitDepths, bd, level + 1);
            }
            else
            {
                bitDepths[bd + t.Value] = (byte)level;
            }
        }

        static void GenerateOptimalTree(uint[] histogram, int h, int histogramSize, HuffmanTree[] tree, int treeDepthLimit, byte[] bitDepths, int bd)
        {
            int treeSizeOrig = 0;
            for (int i = 0; i < histogramSize; ++i)
                if (histogram[h + i] != 0) ++treeSizeOrig;
            if (treeSizeOrig == 0) return;

            int poolBase = treeSizeOrig; // tree_pool = tree + tree_size_orig
            for (uint countMin = 1; ; countMin *= 2)
            {
                int treeSize = treeSizeOrig;
                int idx = 0;
                for (int j = 0; j < histogramSize; ++j)
                {
                    uint hv = histogram[h + j];
                    if (hv != 0)
                    {
                        uint count = hv < countMin ? countMin : hv;
                        tree[idx].TotalCount = count;
                        tree[idx].Value = j;
                        tree[idx].PoolIndexLeft = -1;
                        tree[idx].PoolIndexRight = -1;
                        ++idx;
                    }
                }
                Array.Sort(tree, 0, treeSize, TreeComparer.Instance);
                if (treeSize > 1)
                {
                    int treePoolSize = 0;
                    while (treeSize > 1)
                    {
                        tree[poolBase + treePoolSize++] = tree[treeSize - 1];
                        tree[poolBase + treePoolSize++] = tree[treeSize - 2];
                        uint count = tree[poolBase + treePoolSize - 1].TotalCount + tree[poolBase + treePoolSize - 2].TotalCount;
                        treeSize -= 2;
                        int k;
                        for (k = 0; k < treeSize; ++k)
                        {
                            if (tree[k].TotalCount <= count) break;
                        }
                        Array.Copy(tree, k, tree, k + 1, treeSize - k);
                        tree[k].TotalCount = count;
                        tree[k].Value = -1;
                        tree[k].PoolIndexLeft = treePoolSize - 1;
                        tree[k].PoolIndexRight = treePoolSize - 2;
                        treeSize = treeSize + 1;
                    }
                    SetBitDepths(tree, 0, poolBase, bitDepths, bd, 0);
                }
                else if (treeSize == 1)
                {
                    bitDepths[bd + tree[0].Value] = 1;
                }
                {
                    int maxDepth = bitDepths[bd];
                    for (int j = 1; j < histogramSize; ++j)
                        if (maxDepth < bitDepths[bd + j]) maxDepth = bitDepths[bd + j];
                    if (maxDepth <= treeDepthLimit) break;
                }
            }
        }

        static int CodeRepeatedValues(int repetitions, HuffmanTreeToken[] tokens, int t, int value, int prevValue)
        {
            if (value != prevValue)
            {
                tokens[t].Code = (byte)value;
                tokens[t].ExtraBits = 0;
                ++t;
                --repetitions;
            }
            while (repetitions >= 1)
            {
                if (repetitions < 3)
                {
                    for (int i = 0; i < repetitions; ++i)
                    {
                        tokens[t].Code = (byte)value;
                        tokens[t].ExtraBits = 0;
                        ++t;
                    }
                    break;
                }
                else if (repetitions < 7)
                {
                    tokens[t].Code = 16;
                    tokens[t].ExtraBits = (byte)(repetitions - 3);
                    ++t;
                    break;
                }
                else
                {
                    tokens[t].Code = 16;
                    tokens[t].ExtraBits = 3;
                    ++t;
                    repetitions -= 6;
                }
            }
            return t;
        }

        static int CodeRepeatedZeros(int repetitions, HuffmanTreeToken[] tokens, int t)
        {
            while (repetitions >= 1)
            {
                if (repetitions < 3)
                {
                    for (int i = 0; i < repetitions; ++i)
                    {
                        tokens[t].Code = 0;
                        tokens[t].ExtraBits = 0;
                        ++t;
                    }
                    break;
                }
                else if (repetitions < 11)
                {
                    tokens[t].Code = 17;
                    tokens[t].ExtraBits = (byte)(repetitions - 3);
                    ++t;
                    break;
                }
                else if (repetitions < 139)
                {
                    tokens[t].Code = 18;
                    tokens[t].ExtraBits = (byte)(repetitions - 11);
                    ++t;
                    break;
                }
                else
                {
                    tokens[t].Code = 18;
                    tokens[t].ExtraBits = 0x7f;
                    ++t;
                    repetitions -= 138;
                }
            }
            return t;
        }

        /// <summary>VP8LCreateCompressedHuffmanTree: returns the number of tokens used.</summary>
        public static int CreateCompressedHuffmanTree(in HuffmanTreeCode tree, HuffmanTreeToken[] tokens)
        {
            int t = 0;
            int depthSize = tree.NumSymbols;
            int prevValue = 8;
            int i = 0;
            byte[] cl = tree.CodeLengths;
            int clo = tree.CodeLengthsOffset;
            while (i < depthSize)
            {
                int value = cl[clo + i];
                int k = i + 1;
                while (k < depthSize && cl[clo + k] == value) ++k;
                int runs = k - i;
                if (value == 0)
                {
                    t = CodeRepeatedZeros(runs, tokens, t);
                }
                else
                {
                    t = CodeRepeatedValues(runs, tokens, t, value, prevValue);
                    prevValue = value;
                }
                i += runs;
            }
            return t;
        }

        static readonly byte[] kReversedBits = { 0x0, 0x8, 0x4, 0xc, 0x2, 0xa, 0x6, 0xe, 0x1, 0x9, 0x5, 0xd, 0x3, 0xb, 0x7, 0xf };

        static uint ReverseBits(int numBits, uint bits)
        {
            uint retval = 0;
            int i = 0;
            while (i < numBits)
            {
                i += 4;
                retval |= (uint)kReversedBits[bits & 0xf] << (MaxAllowedCodeLength + 1 - i);
                bits >>= 4;
            }
            retval >>= (MaxAllowedCodeLength + 1 - numBits);
            return retval;
        }

        static void ConvertBitDepthsToSymbols(in HuffmanTreeCode tree)
        {
            Span<uint> nextCode = stackalloc uint[MaxAllowedCodeLength + 1];
            Span<int> depthCount = stackalloc int[MaxAllowedCodeLength + 1];
            depthCount.Clear();
            int len = tree.NumSymbols;
            for (int i = 0; i < len; ++i) ++depthCount[tree.CodeLengths[tree.CodeLengthsOffset + i]];
            depthCount[0] = 0;
            nextCode[0] = 0;
            uint code = 0;
            for (int i = 1; i <= MaxAllowedCodeLength; ++i)
            {
                code = (code + (uint)depthCount[i - 1]) << 1;
                nextCode[i] = code;
            }
            for (int i = 0; i < len; ++i)
            {
                int codeLength = tree.CodeLengths[tree.CodeLengthsOffset + i];
                tree.Codes[tree.CodesOffset + i] = (ushort)ReverseBits(codeLength, nextCode[codeLength]++);
            }
        }

        /// <summary>
        /// VP8LCreateHuffmanTree: histogram[h..h+NumSymbols) is modified in place (RLE optimisation).
        /// bufRle holds at least NumSymbols bytes, huffTree at least 3 * NumSymbols nodes.
        /// </summary>
        public static void CreateHuffmanTree(uint[] histogram, int h, int treeDepthLimit, byte[] bufRle, HuffmanTree[] huffTree, in HuffmanTreeCode huffCode)
        {
            int numSymbols = huffCode.NumSymbols;
            Array.Clear(bufRle, 0, numSymbols);
            OptimizeHuffmanForRle(numSymbols, bufRle, histogram, h);
            GenerateOptimalTree(histogram, h, numSymbols, huffTree, treeDepthLimit, huffCode.CodeLengths, huffCode.CodeLengthsOffset);
            ConvertBitDepthsToSymbols(huffCode);
        }
    }
}
