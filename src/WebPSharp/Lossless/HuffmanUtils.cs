// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/huffman_utils.c, huffman_utils.h.

using System;

namespace WebPSharp.Lossless
{
    /// <summary>A packed-table entry (libwebp's HuffmanCode32).</summary>
    internal struct HuffmanCode32
    {
        public int Bits;    // bits used, or BITS_SPECIAL_MARKER + bits if not a literal
        public uint Value;  // packed ARGB literal, or the non-literal symbol
    }

    /// <summary>
    /// One meta code's five Huffman trees. The trees are offsets into the decoder's shared table array
    /// (VP8LMetadata.HuffmanTables), whose entries are HuffmanCode packed as (value &lt;&lt; 16) | bits.
    /// </summary>
    internal sealed class HTreeGroup
    {
        public readonly int[] HTrees = new int[VP8LConstants.HuffmanCodesPerMetaCode];
        public bool IsTrivialLiteral;  // red, blue and alpha trees each have a single code
        public uint LiteralArb;        // ARGB of the trivial literal (green 0), or alpha << 24 if only alpha is trivial
        public bool IsTrivialCode;     // IsTrivialLiteral with a single green code too
        public bool IsTrivialAlpha;    // the alpha tree has a single code
        public HuffmanCode32[]? PackedTable;
    }

    internal static class HuffmanUtils
    {
        public const int HuffmanTableBits = 8;
        public const int HuffmanTableMask = (1 << HuffmanTableBits) - 1;
        public const int LengthsTableBits = 7;
        public const int LengthsTableMask = (1 << LengthsTableBits) - 1;
        public const int HuffmanPackedBits = 6;
        public const int HuffmanPackedTableSize = 1 << HuffmanPackedBits;
        const int MaxAllowedCodeLength = 15;

        /// <summary>Largest code_lengths_size: 11-bit color cache + literals + length codes.</summary>
        public const int MaxCodeLengthsSize = (1 << 11) + 256 + 24;

        public static uint MakeCode(int bits, int value) => ((uint)value << 16) | (uint)bits;

        // Returns reverse(reverse(key, len) + 1, len).
        static uint GetNextKey(uint key, int len)
        {
            uint step = 1u << (len - 1);
            while ((key & step) != 0) step >>= 1;
            return step != 0 ? (key & (step - 1)) + step : key;
        }

        // Stores code in table[0], table[step], ..., table[end - step], relative to 'off'.
        static void ReplicateValue(uint[] table, int off, int step, int end, uint code)
        {
            int currentEnd = end;
            do
            {
                currentEnd -= step;
                table[off + currentEnd] = code;
            } while (currentEnd > 0);
        }

        static int NextTableBitSize(Span<int> count, int len, int rootBits)
        {
            int left = 1 << (len - rootBits);
            while (len < MaxAllowedCodeLength)
            {
                left -= count[len];
                if (left <= 0) break;
                ++len;
                left <<= 1;
            }
            return len - rootBits;
        }

        /// <summary>
        /// BuildHuffmanTable. With rootTable == null only validates and returns the table size.
        /// Returns 0 on an invalid code.
        /// </summary>
        static int BuildHuffmanTable(uint[]? rootTable, int rootOff, int rootBits, int[] codeLengths, int codeLengthsSize, ushort[]? sorted)
        {
            int tableOff = rootOff;           // next available space in table
            int totalSize = 1 << rootBits;    // total size root table + 2nd level tables
            int len;
            int symbol;
            Span<int> count = stackalloc int[MaxAllowedCodeLength + 1];
            Span<int> offset = stackalloc int[MaxAllowedCodeLength + 1];

            for (symbol = 0; symbol < codeLengthsSize; ++symbol)
            {
                int cl = codeLengths[symbol];
                if ((uint)cl > MaxAllowedCodeLength) return 0;
                ++count[cl];
            }
            if (count[0] == codeLengthsSize) return 0;

            offset[1] = 0;
            for (len = 1; len < MaxAllowedCodeLength; ++len)
            {
                if (count[len] > (1 << len)) return 0;
                offset[len + 1] = offset[len] + count[len];
            }

            for (symbol = 0; symbol < codeLengthsSize; ++symbol)
            {
                int symbolCodeLength = codeLengths[symbol];
                if (symbolCodeLength > 0)
                {
                    if (sorted != null)
                    {
                        if (offset[symbolCodeLength] >= codeLengthsSize) return 0;
                        sorted[offset[symbolCodeLength]++] = (ushort)symbol;
                    }
                    else
                    {
                        offset[symbolCodeLength]++;
                    }
                }
            }

            // Special case code with only one value.
            if (offset[MaxAllowedCodeLength] == 1)
            {
                if (sorted != null) ReplicateValue(rootTable!, tableOff, 1, totalSize, MakeCode(0, sorted[0]));
                return totalSize;
            }

            {
                int step;
                uint low = 0xffffffffu;
                uint mask = (uint)totalSize - 1;
                uint key = 0;
                int numNodes = 1;
                int numOpen = 1;
                int tableBits = rootBits;
                int tableSize = 1 << tableBits;
                symbol = 0;
                // Fill in root table.
                for (len = 1, step = 2; len <= rootBits; ++len, step <<= 1)
                {
                    numOpen <<= 1;
                    numNodes += numOpen;
                    numOpen -= count[len];
                    if (numOpen < 0) return 0;
                    if (rootTable == null) continue;
                    for (; count[len] > 0; --count[len])
                    {
                        uint code = MakeCode(len, sorted![symbol++]);
                        ReplicateValue(rootTable, tableOff + (int)key, step, tableSize, code);
                        key = GetNextKey(key, len);
                    }
                }

                // Fill in 2nd level tables and add pointers to root table.
                for (len = rootBits + 1, step = 2; len <= MaxAllowedCodeLength; ++len, step <<= 1)
                {
                    numOpen <<= 1;
                    numNodes += numOpen;
                    numOpen -= count[len];
                    if (numOpen < 0) return 0;
                    for (; count[len] > 0; --count[len])
                    {
                        if ((key & mask) != low)
                        {
                            if (rootTable != null) tableOff += tableSize;
                            tableBits = NextTableBitSize(count, len, rootBits);
                            tableSize = 1 << tableBits;
                            totalSize += tableSize;
                            low = key & mask;
                            if (rootTable != null)
                            {
                                rootTable[rootOff + (int)low] = MakeCode(tableBits + rootBits, (tableOff - rootOff) - (int)low);
                            }
                        }
                        if (rootTable != null)
                        {
                            uint code = MakeCode(len - rootBits, sorted![symbol++]);
                            ReplicateValue(rootTable, tableOff + (int)(key >> rootBits), step, tableSize, code);
                        }
                        key = GetNextKey(key, len);
                    }
                }

                // Check if tree is full.
                if (numNodes != 2 * offset[MaxAllowedCodeLength] - 1) return 0;
            }
            return totalSize;
        }

        /// <summary>
        /// VP8LBuildHuffmanTable. If tables is null, only validates. Otherwise builds the table at
        /// tables.Used (growing the array as needed) without advancing Used. Returns the size, 0 if invalid.
        /// </summary>
        public static int BuildHuffmanTable(HuffmanTables? tables, int rootBits, int[] codeLengths, int codeLengthsSize, ushort[] sorted)
        {
            int totalSize = BuildHuffmanTable(null, 0, rootBits, codeLengths, codeLengthsSize, null);
            if (totalSize == 0 || tables == null) return totalSize;
            tables.EnsureCapacity(totalSize);
            BuildHuffmanTable(tables.Table, tables.Used, rootBits, codeLengths, codeLengthsSize, sorted);
            return totalSize;
        }
    }

    /// <summary>
    /// All Huffman tables of one image level, in one growing array (libwebp chains segments instead;
    /// the decoded output is the same). Tables are referenced by offset, so growth is safe.
    /// </summary>
    internal sealed class HuffmanTables
    {
        public uint[] Table;
        public int Used;

        public HuffmanTables(int initialSize)
        {
            Table = new uint[Math.Max(initialSize, 1)];
            Used = 0;
        }

        public void EnsureCapacity(int size)
        {
            if (Used + size > Table.Length)
            {
                int newSize = Math.Max(Table.Length * 2, Used + size);
                Array.Resize(ref Table, newSize);
            }
        }
    }
}
