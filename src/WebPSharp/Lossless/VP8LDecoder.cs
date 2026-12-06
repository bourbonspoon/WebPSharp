// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dec/vp8l_dec.c, vp8li_dec.h and src/utils/color_cache_utils.c/.h.
//
// Differences from libwebp, none of which change the decoded pixels:
//  - no sliding window: the decoder keeps the whole (packed) image, so a backward reference
//    never needs a window shift; no incremental decoding, cropping, scaling or YUV output.
//  - Huffman tables live in one growing array instead of a chain of segments, and the packed
//    tables in their own arrays.

using System;
using System.Runtime.CompilerServices;
using WebPSharp.Internal;
using static WebPSharp.Lossless.VP8LConstants;

namespace WebPSharp.Lossless
{
    /// <summary>VP8LMetadata: the entropy-coding state of the image level being decoded.</summary>
    internal sealed class VP8LMetadata
    {
        public int ColorCacheSize;
        public uint[]? ColorCache;    // VP8LColorCache.colors
        public int ColorCacheShift;   // 32 - hash_bits
        public int HuffmanMask;
        public int HuffmanSubsampleBits;
        public int HuffmanXSize;
        public uint[]? HuffmanImage;
        public int NumHtreeGroups;
        public HTreeGroup[] HtreeGroups = Array.Empty<HTreeGroup>();
        public HuffmanTables? HuffmanTables;

        public void Clear()
        {
            ColorCacheSize = 0;
            ColorCache = null;
            ColorCacheShift = 0;
            HuffmanMask = 0;
            HuffmanSubsampleBits = 0;
            HuffmanXSize = 0;
            HuffmanImage = null;
            NumHtreeGroups = 0;
            HtreeGroups = Array.Empty<HTreeGroup>();
            HuffmanTables = null;
        }
    }

    internal sealed class VP8LDecoder
    {
        const int NumArgbCacheRows = 16;
        const int CodeToPlaneCodes = 120;
        const int BitsSpecialMarker = 0x100;
        const int NumCodeLengthCodes = 19;
        const int kCodeLengthLiterals = 16;
        const int kCodeLengthRepeatCode = 16;
        const int GREEN = 0, RED = 1, BLUE = 2, ALPHA = 3, DIST = 4;
        const uint kHashMul = 0x1e35a7bdu;

        static readonly byte[] kCodeLengthExtraBits = { 2, 3, 7 };
        static readonly byte[] kCodeLengthRepeatOffsets = { 3, 3, 11 };
        static readonly ushort[] kAlphabetSize =
        {
            NumLiteralCodes + NumLengthCodes, NumLiteralCodes, NumLiteralCodes, NumLiteralCodes, NumDistanceCodes,
        };
        static readonly byte[] kLiteralMap = { 0, 1, 1, 1, 0 };
        static readonly byte[] kCodeLengthCodeOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        static readonly byte[] kCodeToPlane =
        {
            0x18, 0x07, 0x17, 0x19, 0x28, 0x06, 0x27, 0x29, 0x16, 0x1a, 0x26, 0x2a,
            0x38, 0x05, 0x37, 0x39, 0x15, 0x1b, 0x36, 0x3a, 0x25, 0x2b, 0x48, 0x04,
            0x47, 0x49, 0x14, 0x1c, 0x35, 0x3b, 0x46, 0x4a, 0x24, 0x2c, 0x58, 0x45,
            0x4b, 0x34, 0x3c, 0x03, 0x57, 0x59, 0x13, 0x1d, 0x56, 0x5a, 0x23, 0x2d,
            0x44, 0x4c, 0x55, 0x5b, 0x33, 0x3d, 0x68, 0x02, 0x67, 0x69, 0x12, 0x1e,
            0x66, 0x6a, 0x22, 0x2e, 0x54, 0x5c, 0x43, 0x4d, 0x65, 0x6b, 0x32, 0x3e,
            0x78, 0x01, 0x77, 0x79, 0x53, 0x5d, 0x11, 0x1f, 0x64, 0x6c, 0x42, 0x4e,
            0x76, 0x7a, 0x21, 0x2f, 0x75, 0x7b, 0x31, 0x3f, 0x63, 0x6d, 0x52, 0x5e,
            0x00, 0x74, 0x7c, 0x41, 0x4f, 0x10, 0x20, 0x62, 0x6e, 0x30, 0x73, 0x7d,
            0x51, 0x5f, 0x40, 0x72, 0x7e, 0x61, 0x6f, 0x50, 0x71, 0x7f, 0x60, 0x70,
        };

        const int FixedTableSize = 630 * 3 + 410;
        static readonly ushort[] kTableSize =
        {
            FixedTableSize + 654, FixedTableSize + 656, FixedTableSize + 658, FixedTableSize + 662,
            FixedTableSize + 670, FixedTableSize + 686, FixedTableSize + 718, FixedTableSize + 782,
            FixedTableSize + 912, FixedTableSize + 1168, FixedTableSize + 1680, FixedTableSize + 2704,
        };

        enum ProcessMode { None, Rgba, Alpha }

        public WebPStatus Status = WebPStatus.Ok;
        readonly VP8LBitReader _br = new VP8LBitReader();
        readonly VP8LMetadata _hdr = new VP8LMetadata();

        // Decoded (still transformed) pixels for the full image, then the top-row scratch and the ARGB cache.
        uint[] _pixels = Array.Empty<uint>();
        int _argbCache;           // offset of argb_cache in _pixels
        byte[]? _pixels8;         // paletted-alpha 8-bit path

        public int Width, Height; // current level's (packed) size
        int _ioWidth, _ioHeight;  // final image size
        int _lastRow, _lastPixel, _lastOutRow;

        public int NextTransform;
        public readonly VP8LTransform[] Transforms = new VP8LTransform[NumTransforms];
        uint _transformsSeen;

        readonly ushort[] _sorted = new ushort[HuffmanUtils.MaxCodeLengthsSize];

        PixelSink? _sink;
        bool _scaled;
        Internal.CropRequest _cropRequest;
        Internal.CropWindow _crop;
        Internal.ArgbRescaler? _rescaler;
        Alpha.AlphaDecoder.ALPHDecoder? _alph;

        VP8LDecoder()
        {
            for (int i = 0; i < Transforms.Length; ++i) Transforms[i] = new VP8LTransform();
        }

        bool SetError(WebPStatus error)
        {
            // The oldest error reported takes precedence over the new one.
            if (Status == WebPStatus.Ok || Status == WebPStatus.Suspended) Status = error;
            return false;
        }

        // ------------------------------------------------------------------ public entry

        /// <summary>
        /// Decodes the VP8L bitstream data[offset..offset+size) into sink. Throws WebPDecodeException on error.
        /// If <paramref name="scaled"/>, the sink's size is the output size and rows are rescaled into it
        /// (libwebp's io->use_scaling path); otherwise it must be the crop window's size. <paramref name="crop"/>
        /// is applied first (io->use_cropping), and decoding stops at the window's bottom row, as libwebp does.
        /// </summary>
        public static void DecodeImage(byte[] data, int offset, int size, PixelSink sink, bool scaled = false, Internal.CropRequest crop = default)
        {
            var dec = new VP8LDecoder();
            dec._sink = sink;
            dec._scaled = scaled;
            dec._cropRequest = crop;
            if (!dec.DecodeHeader(data, offset, size) || !dec.DecodeImageInternal())
            {
                WebPStatus s = dec.Status == WebPStatus.Ok ? WebPStatus.BitstreamError : dec.Status;
                if (s == WebPStatus.Suspended) s = WebPStatus.NotEnoughData;
                throw new WebPDecodeException(s);
            }
        }

        bool ReadImageInfo(out int width, out int height, out bool hasAlpha)
        {
            width = height = 0;
            hasAlpha = false;
            if (_br.ReadBits(8) != Internal.FormatConstants.Vp8lMagicByte) return false;
            width = (int)_br.ReadBits(Internal.FormatConstants.Vp8lImageSizeBits) + 1;
            height = (int)_br.ReadBits(Internal.FormatConstants.Vp8lImageSizeBits) + 1;
            hasAlpha = _br.ReadBits(1) != 0;
            if (_br.ReadBits(Internal.FormatConstants.Vp8lVersionBits) != 0) return false;
            return !_br.Eos;
        }

        // VP8LDecodeHeader
        bool DecodeHeader(byte[] data, int offset, int size)
        {
            _br.Init(data, offset, size);
            if (!ReadImageInfo(out int width, out int height, out _)) return SetError(WebPStatus.BitstreamError);
            _crop = _cropRequest.Resolve(width, height, snapEven: false); // WebPIoInitFromOptions (RGB source: no snapping)
            if (_sink != null && !_scaled && (_crop.Width != _sink.Width || _crop.Height != _sink.Height)) return SetError(WebPStatus.BitstreamError);
            _ioWidth = width;
            _ioHeight = height;
            return DecodeImageStream(width, height, true, out _);
        }

        // VP8LDecodeImage
        bool DecodeImageInternal()
        {
            if (!AllocateInternalBuffers32b(_ioWidth)) return false;
            if (_scaled) _rescaler = new Internal.ArgbRescaler(_crop.Width, _crop.Height, _sink!); // AllocateAndInitRescaler
            return DecodeImageData(_pixels, Width, Height, _crop.Bottom, ProcessMode.Rgba);
        }

        // ------------------------------------------------------------------ Huffman codes

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int ReadSymbolFast(uint[] table, int tableOff, ulong val, ref int bitPos)
        {
            uint prefetched = VP8LBitReader.PrefetchBitsFast(val, bitPos);
            int idx = tableOff + (int)(prefetched & HuffmanUtils.HuffmanTableMask);
            uint code = table[idx];
            int nbits = (int)(code & 0xff);
            if (nbits > HuffmanUtils.HuffmanTableBits)
            {
                bitPos += HuffmanUtils.HuffmanTableBits;
                idx += (int)(code >> 16) + (int)((prefetched >> HuffmanUtils.HuffmanTableBits) & ((1u << (nbits - HuffmanUtils.HuffmanTableBits)) - 1));
                code = table[idx];
                nbits = (int)(code & 0xff);
            }
            bitPos += nbits;
            return (int)(code >> 16);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int ReadSymbol(uint[] table, int tableOff)
        {
            return ReadSymbolFast(table, tableOff, _br.Val, ref _br.BitPos);
        }

        int GetCopyDistance(int distanceSymbol)
        {
            if (distanceSymbol < 4) return distanceSymbol + 1;
            int extraBits = (distanceSymbol - 2) >> 1;
            if (_br.Eos || extraBits > VP8LBitReader.MaxNumBitRead)
            {
                _br.Eos = true;
                _br.BitPos = 0;
                return 1;
            }
            _br.FillBitWindow();
            int offset = (2 + (distanceSymbol & 1)) << extraBits;
            int bits = (int)(_br.PrefetchBits() & ((1u << extraBits) - 1));
            _br.BitPos += extraBits;
            return offset + bits + 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int PlaneCodeToDistance(int xsize, int planeCode)
        {
            if (planeCode > CodeToPlaneCodes) return planeCode - CodeToPlaneCodes;
            int distCode = kCodeToPlane[planeCode - 1];
            int yoffset = distCode >> 4;
            int xoffset = 8 - (distCode & 0xf);
            int dist = yoffset * xsize + xoffset;
            return dist >= 1 ? dist : 1; // dist < 1 can happen if xsize is very small
        }

        static int AccumulateHCode(uint hcode, int shift, ref HuffmanCode32 huff)
        {
            int bits = (int)(hcode & 0xff);
            huff.Bits += bits;
            huff.Value |= (hcode >> 16) << shift;
            return bits;
        }

        static void BuildPackedTable(HTreeGroup g, uint[] table)
        {
            var packed = new HuffmanCode32[HuffmanUtils.HuffmanPackedTableSize];
            for (uint code = 0; code < HuffmanUtils.HuffmanPackedTableSize; ++code)
            {
                uint bits = code;
                ref HuffmanCode32 huff = ref packed[bits];
                uint hcode = table[g.HTrees[GREEN] + (int)bits];
                if ((hcode >> 16) >= NumLiteralCodes)
                {
                    huff.Bits = (int)(hcode & 0xff) + BitsSpecialMarker;
                    huff.Value = hcode >> 16;
                }
                else
                {
                    huff.Bits = 0;
                    huff.Value = 0;
                    bits >>= AccumulateHCode(hcode, 8, ref huff);
                    bits >>= AccumulateHCode(table[g.HTrees[RED] + (int)bits], 16, ref huff);
                    bits >>= AccumulateHCode(table[g.HTrees[BLUE] + (int)bits], 0, ref huff);
                    bits >>= AccumulateHCode(table[g.HTrees[ALPHA] + (int)bits], 24, ref huff);
                }
            }
            g.PackedTable = packed;
        }

        bool ReadHuffmanCodeLengths(int[] codeLengthCodeLengths, int numSymbols, int[] codeLengths)
        {
            int symbol;
            int maxSymbol;
            int prevCodeLen = DefaultCodeLength;
            var tables = new HuffmanTables(1 << HuffmanUtils.LengthsTableBits);

            int size = HuffmanUtils.BuildHuffmanTable(tables, HuffmanUtils.LengthsTableBits, codeLengthCodeLengths, NumCodeLengthCodes, _sorted);
            if (size <= 0) return SetError(WebPStatus.BitstreamError);
            uint[] table = tables.Table;

            if (_br.ReadBits(1) != 0)
            {
                // use length
                int lengthNBits = 2 + 2 * (int)_br.ReadBits(3);
                maxSymbol = 2 + (int)_br.ReadBits(lengthNBits);
                if (maxSymbol > numSymbols) return SetError(WebPStatus.BitstreamError);
            }
            else
            {
                maxSymbol = numSymbols;
            }

            symbol = 0;
            while (!_br.Eos && symbol < numSymbols)
            {
                if (maxSymbol-- == 0) break;
                _br.FillBitWindow();
                uint p = table[(int)(_br.PrefetchBits() & HuffmanUtils.LengthsTableMask)];
                _br.BitPos += (int)(p & 0xff);
                if (_br.IsEndOfStream()) break;
                int codeLen = (int)(p >> 16);
                if (codeLen < kCodeLengthLiterals)
                {
                    codeLengths[symbol++] = codeLen;
                    if (codeLen != 0) prevCodeLen = codeLen;
                }
                else
                {
                    bool usePrev = codeLen == kCodeLengthRepeatCode;
                    int slot = codeLen - kCodeLengthLiterals;
                    int extraBits = kCodeLengthExtraBits[slot];
                    int repeatOffset = kCodeLengthRepeatOffsets[slot];
                    int repeat = (int)_br.ReadBits(extraBits) + repeatOffset;
                    if (symbol + repeat > numSymbols) return SetError(WebPStatus.BitstreamError);
                    int length = usePrev ? prevCodeLen : 0;
                    while (repeat-- > 0) codeLengths[symbol++] = length;
                }
            }
            _br.Eos = _br.IsEndOfStream();
            if (_br.Eos) return SetError(WebPStatus.BitstreamError);
            return true;
        }

        // ReadHuffmanCode: returns the table size (built at tables.Used if tables != null), 0 on error.
        int ReadHuffmanCode(int alphabetSize, int[] codeLengths, HuffmanTables? tables)
        {
            bool ok;
            int size = 0;
            bool simpleCode = _br.ReadBits(1) != 0;

            Array.Clear(codeLengths, 0, alphabetSize);

            if (simpleCode)
            {
                // Read symbols, codes & code lengths directly.
                int numSymbols = (int)_br.ReadBits(1) + 1;
                int firstSymbolLenCode = (int)_br.ReadBits(1);
                // The first code is either 1 bit or 8 bit code.
                int symbol = (int)_br.ReadBits(firstSymbolLenCode == 0 ? 1 : 8);
                // 'symbol' can exceed 'alphabetSize', but not codeLengths' size.
                codeLengths[symbol] = 1;
                // The second code (if present), is always 8 bits long.
                if (numSymbols == 2)
                {
                    symbol = (int)_br.ReadBits(8);
                    codeLengths[symbol] = 1;
                }
                ok = true;
            }
            else
            {
                // Decode Huffman-coded code lengths.
                int[] codeLengthCodeLengths = new int[NumCodeLengthCodes];
                int numCodes = (int)_br.ReadBits(4) + 4;
                for (int i = 0; i < numCodes; ++i)
                {
                    codeLengthCodeLengths[kCodeLengthCodeOrder[i]] = (int)_br.ReadBits(3);
                }
                ok = ReadHuffmanCodeLengths(codeLengthCodeLengths, alphabetSize, codeLengths);
            }

            ok = ok && !_br.Eos;
            if (ok)
            {
                size = HuffmanUtils.BuildHuffmanTable(tables, HuffmanUtils.HuffmanTableBits, codeLengths, alphabetSize, _sorted);
            }
            if (!ok || size <= 0)
            {
                SetError(WebPStatus.BitstreamError);
                return 0;
            }
            return size;
        }

        bool ReadHuffmanCodes(int xsize, int ysize, int colorCacheBits, bool allowRecursion)
        {
            uint[]? huffmanImage = null;
            int numHtreeGroups = 1;
            int numHtreeGroupsMax = 1;
            int[]? mapping = null;

            if (allowRecursion && _br.ReadBits(1) != 0)
            {
                // use meta Huffman codes.
                int huffmanPrecision = MinHuffmanBits + (int)_br.ReadBits(NumHuffmanBits);
                int huffmanXSize = LosslessDsp.SubSampleSize(xsize, huffmanPrecision);
                int huffmanYSize = LosslessDsp.SubSampleSize(ysize, huffmanPrecision);
                int huffmanPixs = huffmanXSize * huffmanYSize;
                if (!DecodeImageStream(huffmanXSize, huffmanYSize, false, out huffmanImage)) goto Error;
                _hdr.HuffmanSubsampleBits = huffmanPrecision;
                for (int i = 0; i < huffmanPixs; ++i)
                {
                    // The huffman data is stored in red and green bytes.
                    int group = (int)((huffmanImage![i] >> 8) & 0xffff);
                    huffmanImage[i] = (uint)group;
                    if (group >= numHtreeGroupsMax) numHtreeGroupsMax = group + 1;
                }
                // Use a smaller mapping if num_htree_groups_max seems too big (see libwebp).
                if (numHtreeGroupsMax > 200 || numHtreeGroupsMax > huffmanPixs)
                {
                    mapping = new int[numHtreeGroupsMax];
                    for (int i = 0; i < numHtreeGroupsMax; ++i) mapping[i] = -1;
                    numHtreeGroups = 0;
                    for (int i = 0; i < huffmanPixs; ++i)
                    {
                        ref int mappedGroup = ref mapping[huffmanImage![i]];
                        if (mappedGroup == -1) mappedGroup = numHtreeGroups++;
                        huffmanImage[i] = (uint)mappedGroup;
                    }
                }
                else
                {
                    numHtreeGroups = numHtreeGroupsMax;
                }
                if (numHtreeGroups == 1)
                {
                    huffmanImage = null;
                    _hdr.HuffmanSubsampleBits = 0;
                }
            }

            if (_br.Eos) goto Error;

            if (!ReadHuffmanCodesHelper(colorCacheBits, numHtreeGroups, numHtreeGroupsMax, mapping,
                                        out HuffmanTables? tables, out HTreeGroup[]? groups))
            {
                goto Error;
            }

            _hdr.HuffmanImage = huffmanImage;
            _hdr.NumHtreeGroups = numHtreeGroups;
            _hdr.HtreeGroups = groups!;
            _hdr.HuffmanTables = tables;
            return true;

        Error:
            _hdr.HuffmanTables = null;
            return false;
        }

        bool ReadHuffmanCodesHelper(int colorCacheBits, int numHtreeGroups, int numHtreeGroupsMax, int[]? mapping,
                                    out HuffmanTables? huffmanTables, out HTreeGroup[]? htreeGroups)
        {
            huffmanTables = null;
            htreeGroups = null;
            int maxAlphabetSize = kAlphabetSize[0] + (colorCacheBits > 0 ? 1 << colorCacheBits : 0);
            int tableSize = kTableSize[colorCacheBits];

            if ((mapping == null && numHtreeGroups != numHtreeGroupsMax) || numHtreeGroups > numHtreeGroupsMax)
            {
                return SetError(WebPStatus.BitstreamError);
            }
            // Each Huffman group has 5 trees, each requiring at least 4 bits in the bitstream.
            if ((ulong)(_br.Len - _br.Pos) * 8 + VP8LBitReader.LBits < (ulong)numHtreeGroupsMax * 20)
            {
                return SetError(WebPStatus.BitstreamError);
            }

            int[] codeLengths = new int[maxAlphabetSize];
            var groups = new HTreeGroup[numHtreeGroups];
            for (int i = 0; i < numHtreeGroups; ++i) groups[i] = new HTreeGroup();
            int maxGroupsPerChunk = numHtreeGroups > 256 ? 52 : 16;
            var tables = new HuffmanTables((numHtreeGroups > maxGroupsPerChunk ? maxGroupsPerChunk : numHtreeGroups) * tableSize);

            for (int i = 0; i < numHtreeGroupsMax; ++i)
            {
                if (mapping != null && mapping[i] == -1)
                {
                    // Unused in the Huffman image: just make sure the codes are valid.
                    for (int j = 0; j < HuffmanCodesPerMetaCode; ++j)
                    {
                        int alphabetSize = kAlphabetSize[j];
                        if (j == 0 && colorCacheBits > 0) alphabetSize += 1 << colorCacheBits;
                        if (ReadHuffmanCode(alphabetSize, codeLengths, null) == 0) return false;
                    }
                }
                else
                {
                    HTreeGroup g = groups[mapping == null ? i : mapping[i]];
                    int[] htrees = g.HTrees;
                    int totalSize = 0;
                    bool isTrivialLiteral = true;
                    int maxBits = 0;
                    for (int j = 0; j < HuffmanCodesPerMetaCode; ++j)
                    {
                        int alphabetSize = kAlphabetSize[j];
                        if (j == 0 && colorCacheBits > 0) alphabetSize += 1 << colorCacheBits;
                        int size = ReadHuffmanCode(alphabetSize, codeLengths, tables);
                        htrees[j] = tables.Used;
                        if (size == 0) return false;
                        uint first = tables.Table[htrees[j]];
                        if (isTrivialLiteral && kLiteralMap[j] == 1) isTrivialLiteral = (first & 0xff) == 0;
                        totalSize += (int)(first & 0xff);
                        tables.Used += size;
                        if (j <= ALPHA)
                        {
                            int localMaxBits = codeLengths[0];
                            for (int k = 1; k < alphabetSize; ++k)
                            {
                                if (codeLengths[k] > localMaxBits) localMaxBits = codeLengths[k];
                            }
                            maxBits += localMaxBits;
                        }
                    }
                    uint[] t = tables.Table;
                    g.IsTrivialLiteral = isTrivialLiteral;
                    g.IsTrivialCode = false;
                    g.IsTrivialAlpha = (t[htrees[ALPHA]] & 0xff) == 0;
                    g.LiteralArb = 0;
                    if (isTrivialLiteral)
                    {
                        uint red = t[htrees[RED]] >> 16;
                        uint blue = t[htrees[BLUE]] >> 16;
                        uint alpha = t[htrees[ALPHA]] >> 16;
                        g.LiteralArb = (alpha << 24) | (red << 16) | blue;
                        if (totalSize == 0 && (t[htrees[GREEN]] >> 16) < NumLiteralCodes)
                        {
                            g.IsTrivialCode = true;
                            g.LiteralArb |= (t[htrees[GREEN]] >> 16) << 8;
                        }
                    }
                    else if (g.IsTrivialAlpha)
                    {
                        g.LiteralArb = (t[htrees[ALPHA]] >> 16) << 24;
                    }
                    g.PackedTable = null;
                    if (!g.IsTrivialCode && maxBits < HuffmanUtils.HuffmanPackedBits)
                    {
                        BuildPackedTable(g, t);
                    }
                }
            }
            huffmanTables = tables;
            htreeGroups = groups;
            return true;
        }

        // ------------------------------------------------------------------ transforms

        // For security reasons, the color map is remapped to span all possible bundled values.
        static void ExpandColorMap(int numColors, VP8LTransform transform)
        {
            int finalNumColors = 1 << (8 >> transform.Bits);
            uint[] newColorMap = new uint[finalNumColors];
            uint[] data = transform.Data;
            newColorMap[0] = data[0];
            for (int i = 1; i < numColors; ++i)
            {
                // byte-wise add of the previous entry (VP8LAddPixels)
                newColorMap[i] = LosslessDsp.AddPixels(data[i], newColorMap[i - 1]);
            }
            // the tail stays black (0)
            transform.Data = newColorMap;
        }

        // Only 'xsize' can be modified (by the color indexing transform).
        bool ReadTransform(ref int xsize, int ysize)
        {
            bool ok = true;
            VP8LTransform transform = Transforms[NextTransform];
            var type = (VP8LImageTransformType)_br.ReadBits(2);

            // Each transform type can only be present once in the stream.
            if ((_transformsSeen & (1u << (int)type)) != 0) return false;
            _transformsSeen |= 1u << (int)type;

            transform.Type = type;
            transform.XSize = xsize;
            transform.YSize = ysize;
            transform.Data = Array.Empty<uint>();
            ++NextTransform;

            switch (type)
            {
                case VP8LImageTransformType.Predictor:
                case VP8LImageTransformType.CrossColor:
                {
                    transform.Bits = MinTransformBits + (int)_br.ReadBits(NumTransformBits);
                    ok = DecodeImageStream(LosslessDsp.SubSampleSize(transform.XSize, transform.Bits),
                                           LosslessDsp.SubSampleSize(transform.YSize, transform.Bits), false, out uint[]? d);
                    if (ok) transform.Data = d!;
                    break;
                }
                case VP8LImageTransformType.ColorIndexing:
                {
                    int numColors = (int)_br.ReadBits(8) + 1;
                    int bits = numColors > 16 ? 0 : numColors > 4 ? 1 : numColors > 2 ? 2 : 3;
                    xsize = LosslessDsp.SubSampleSize(transform.XSize, bits);
                    transform.Bits = bits;
                    ok = DecodeImageStream(numColors, 1, false, out uint[]? d);
                    if (ok)
                    {
                        transform.Data = d!;
                        ExpandColorMap(numColors, transform);
                    }
                    break;
                }
                case VP8LImageTransformType.SubtractGreen:
                    break;
            }
            return ok;
        }

        // ------------------------------------------------------------------ image streams

        void UpdateDecoder(int width, int height)
        {
            int numBits = _hdr.HuffmanSubsampleBits;
            Width = width;
            Height = height;
            _hdr.HuffmanXSize = LosslessDsp.SubSampleSize(width, numBits);
            _hdr.HuffmanMask = numBits == 0 ? ~0 : (1 << numBits) - 1;
        }

        bool DecodeImageStream(int xsize, int ysize, bool isLevel0, out uint[]? decodedData)
        {
            bool ok = true;
            int transformXSize = xsize;
            int transformYSize = ysize;
            uint[]? data = null;
            int colorCacheBits = 0;
            decodedData = null;

            // Read the transforms (may recurse).
            if (isLevel0)
            {
                while (ok && _br.ReadBits(1) != 0)
                {
                    ok = ReadTransform(ref transformXSize, transformYSize);
                }
            }

            // Color cache
            if (ok && _br.ReadBits(1) != 0)
            {
                colorCacheBits = (int)_br.ReadBits(4);
                ok = colorCacheBits >= 1 && colorCacheBits <= MaxCacheBits;
                if (!ok)
                {
                    SetError(WebPStatus.BitstreamError);
                    goto End;
                }
            }

            // Read the Huffman codes (may recurse).
            ok = ok && ReadHuffmanCodes(transformXSize, transformYSize, colorCacheBits, isLevel0);
            if (!ok)
            {
                SetError(WebPStatus.BitstreamError);
                goto End;
            }

            // Finish setting up the color-cache.
            if (colorCacheBits > 0)
            {
                _hdr.ColorCacheSize = 1 << colorCacheBits;
                _hdr.ColorCache = new uint[1 << colorCacheBits];
                _hdr.ColorCacheShift = 32 - colorCacheBits;
            }
            else
            {
                _hdr.ColorCacheSize = 0;
            }
            UpdateDecoder(transformXSize, transformYSize);

            if (isLevel0) goto End; // level 0 complete

            data = new uint[(long)transformXSize * transformYSize];

            // Use the Huffman trees to decode the LZ77 encoded data.
            ok = DecodeImageData(data, transformXSize, transformYSize, transformYSize, ProcessMode.None);
            ok = ok && !_br.Eos;

        End:
            if (!ok)
            {
                data = null;
                _hdr.Clear();
            }
            else
            {
                decodedData = data;
                _lastPixel = 0; // reset for future decode calls
                if (!isLevel0) _hdr.Clear(); // clean up temporary data behind
            }
            return ok;
        }

        // ------------------------------------------------------------------ buffers

        bool AllocateInternalBuffers32b(int finalWidth)
        {
            long numPixels = (long)Width * Height;
            long cacheTopPixels = finalWidth;
            long cachePixels = (long)finalWidth * NumArgbCacheRows;
            long total = numPixels + cacheTopPixels + cachePixels;
            if (total > int.MaxValue) return SetError(WebPStatus.OutOfMemory);
            _pixels = new uint[total];
            _argbCache = (int)(numPixels + cacheTopPixels);
            return true;
        }

        // ------------------------------------------------------------------ row processing

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        HTreeGroup GetHtreeGroupForPos(int x, int y, int width, out int blockSize)
        {
            int bits = _hdr.HuffmanSubsampleBits;
            if (bits == 0)
            {
                blockSize = width - x;
                return _hdr.HtreeGroups[0];
            }
            int xsize = _hdr.HuffmanXSize;
            uint[] himg = _hdr.HuffmanImage!;
            int huffmanRow = xsize * (y >> bits);
            int tileX = x >> bits;
            uint metaIndex = himg[huffmanRow + tileX];
            do
            {
                ++tileX;
            } while (tileX < xsize && himg[huffmanRow + tileX] == metaIndex);
            int blockColEnd = tileX << bits;
            blockSize = (blockColEnd < width ? blockColEnd : width) - x;
            return _hdr.HtreeGroups[metaIndex];
        }

        void ApplyInverseTransforms(int startRow, int numRows, uint[] rows, int rowsOff)
        {
            int n = NextTransform;
            int cachePixs = Width * numRows;
            int endRow = startRow + numRows;
            uint[] rowsIn = rows;
            int inOff = rowsOff;
            bool copied = false;
            while (n-- > 0)
            {
                LosslessDsp.InverseTransform(Transforms[n], startRow, endRow, rowsIn, inOff, _pixels, _argbCache);
                rowsIn = _pixels;
                inOff = _argbCache;
                copied = true;
            }
            if (!copied)
            {
                // No transform called, hence just copy.
                Array.Copy(rows, rowsOff, _pixels, _argbCache, cachePixs);
            }
        }

        // ProcessRows: transforms and emits the rows decoded since the last call.
        void ProcessRows(int row, bool waitForBiggestBatch)
        {
            if (waitForBiggestBatch && row % NumArgbCacheRows != 0) return;
            int numRows = row - _lastRow;
            if (numRows > 0)
            {
                ApplyInverseTransforms(_lastRow, numRows, _pixels, _lastRow * Width);
                // SetCropWindow: the part of these rows inside the crop window.
                int yStart = _lastRow, yEnd = row;
                int inData = _argbCache;
                int stride = _ioWidth;
                if (yEnd > _crop.Bottom) yEnd = _crop.Bottom; // make sure we don't overflow on last row.
                if (yStart < _crop.Top)
                {
                    inData += (_crop.Top - yStart) * stride;
                    yStart = _crop.Top;
                }
                if (yStart < yEnd) // non-empty crop window
                {
                    inData += _crop.Left;
                    int mbW = _crop.Width, mbH = yEnd - yStart;
                    if (_rescaler != null)
                    {
                        // EmitRescaledRowsRGBA: the rescaler writes the output rows itself.
                        _rescaler.AddRows(_pixels, inData, mbH, stride);
                    }
                    else
                    {
                        PixelSink sink = _sink!;
                        for (int k = 0; k < mbH; ++k)
                        {
                            sink.WriteArgbRow(_lastOutRow + k, _pixels, inData + k * stride, mbW);
                        }
                    }
                    _lastOutRow += mbH;
                }
            }
            _lastRow = row;
        }

        void ProcessRowsFor(ProcessMode mode, int row, bool wait)
        {
            if (mode == ProcessMode.Rgba) ProcessRows(row, wait);
            else ExtractAlphaRows(row, wait);
        }

        // ------------------------------------------------------------------ main decode loop

        // DecodeLiterals: decodes the current literal pixel (green 'code' already read) and any following
        // literals in the block. Returns the next non-literal symbol, or 0 at block end / end of stream.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int DecodeLiterals(HTreeGroup g, uint[] table, int code, int blockEnd, bool isTrivialAlpha, uint[] data, ref int src)
        {
            VP8LBitReader br = _br;
            ulong val = br.Val;
            int bitPos = br.BitPos;
            int nextCode = 0;
            int[] ht = g.HTrees;
            int tRed = ht[RED], tBlue = ht[BLUE], tAlpha = ht[ALPHA], tGreen = ht[GREEN];
            uint literalArb = g.LiteralArb;
            int s = src;
            for (;;)
            {
                int red = ReadSymbolFast(table, tRed, val, ref bitPos);
                br.FillBitWindowFast(ref val, ref bitPos);
                int blue = ReadSymbolFast(table, tBlue, val, ref bitPos);
                uint alpha = isTrivialAlpha ? literalArb : (uint)ReadSymbolFast(table, tAlpha, val, ref bitPos) << 24;
                if (br.IsEndOfStreamFast(bitPos)) break;
                data[s++] = alpha | ((uint)red << 16) | ((uint)code << 8) | (uint)blue;
                if (s >= blockEnd) break;
                br.FillBitWindowFast(ref val, ref bitPos);
                code = ReadSymbolFast(table, tGreen, val, ref bitPos);
                if (code >= NumLiteralCodes)
                {
                    nextCode = code;
                    break;
                }
            }
            br.Val = val;
            br.BitPos = bitPos;
            src = s;
            return nextCode;
        }

        // ReadPackedSymbols
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int ReadPackedSymbols(HuffmanCode32[] packed, int blockEnd, uint[] data, ref int src)
        {
            VP8LBitReader br = _br;
            ulong val = br.Val;
            int bitPos = br.BitPos;
            int nextCode = 0;
            int s = src;
            for (;;)
            {
                uint index = VP8LBitReader.PrefetchBitsFast(val, bitPos) & (HuffmanUtils.HuffmanPackedTableSize - 1);
                HuffmanCode32 code = packed[index];
                if (code.Bits >= BitsSpecialMarker)
                {
                    bitPos += code.Bits - BitsSpecialMarker;
                    nextCode = (int)code.Value;
                    break;
                }
                bitPos += code.Bits;
                if (br.IsEndOfStreamFast(bitPos)) break;
                data[s++] = code.Value;
                if (s >= blockEnd) break;
                br.FillBitWindowFast(ref val, ref bitPos);
            }
            br.Val = val;
            br.BitPos = bitPos;
            src = s;
            return nextCode;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void ColorCacheInsert(uint[] colors, int shift, uint[] argb, int from, int to)
        {
            for (int i = from; i < to; ++i)
            {
                uint a = argb[i];
                colors[(int)((a * kHashMul) >> shift)] = a;
            }
        }

        bool DecodeImageData(uint[] data, int width, int height, int lastRow, ProcessMode processFunc)
        {
            int row = _lastPixel / width;
            VP8LBitReader br = _br;
            VP8LMetadata hdr = _hdr;
            int src = _lastPixel;
            int lastCached = src;
            int rowStart = row * width;
            int srcEnd = height * width;
            int srcLast = lastRow * width;
            const int lenCodeLimit = NumLiteralCodes + NumLengthCodes;
            int colorCacheLimit = lenCodeLimit + hdr.ColorCacheSize;
            uint[]? colorCache = hdr.ColorCacheSize > 0 ? hdr.ColorCache : null;
            int ccShift = hdr.ColorCacheShift;
            int mask = hdr.HuffmanMask;
            uint[] table = hdr.HuffmanTables!.Table;

            while (!br.Eos && src < srcLast)
            {
                int col = src - rowStart;
                HTreeGroup g = GetHtreeGroupForPos(col, row, width, out int blockSize);
                int blockEnd = mask == ~0 ? srcLast : src + blockSize;
                if (g.IsTrivialCode)
                {
                    uint literalArb = g.LiteralArb;
                    for (; src < blockEnd; ++src) data[src] = literalArb;
                }
                else
                {
                    int greenTree = g.HTrees[GREEN];
                    while (src < blockEnd)
                    {
                        int code;
                        br.FillBitWindow();
                        if (g.PackedTable != null)
                        {
                            code = ReadPackedSymbols(g.PackedTable, blockEnd, data, ref src);
                            if (code == 0)
                            {
                                if (br.IsEndOfStream()) goto EndOfLoop;
                                break;
                            }
                        }
                        else
                        {
                            code = ReadSymbol(table, greenTree);
                            if (code < NumLiteralCodes)
                            {
                                if (g.IsTrivialLiteral)
                                {
                                    uint literalArb = g.LiteralArb;
                                    ulong val = br.Val;
                                    int bitPos = br.BitPos;
                                    for (;;)
                                    {
                                        if (br.IsEndOfStreamFast(bitPos))
                                        {
                                            br.Val = val;
                                            br.BitPos = bitPos;
                                            goto EndOfLoop;
                                        }
                                        data[src++] = literalArb | ((uint)code << 8);
                                        if (src >= blockEnd)
                                        {
                                            code = 0;
                                            break;
                                        }
                                        br.FillBitWindowFast(ref val, ref bitPos);
                                        code = ReadSymbolFast(table, greenTree, val, ref bitPos);
                                        if (code >= NumLiteralCodes) break;
                                    }
                                    br.Val = val;
                                    br.BitPos = bitPos;
                                }
                                else if (g.IsTrivialAlpha)
                                {
                                    code = DecodeLiterals(g, table, code, blockEnd, true, data, ref src);
                                }
                                else
                                {
                                    code = DecodeLiterals(g, table, code, blockEnd, false, data, ref src);
                                }
                                if (code == 0)
                                {
                                    if (br.IsEndOfStream()) goto EndOfLoop;
                                    break;
                                }
                            }
                        }
                        if (code < lenCodeLimit)
                        {
                            // Backward reference
                            int lengthSym = code - NumLiteralCodes;
                            int length = GetCopyDistance(lengthSym);
                            int distSymbol = ReadSymbol(table, g.HTrees[DIST]);
                            int distCode = GetCopyDistance(distSymbol);
                            int dist = PlaneCodeToDistance(width, distCode);
                            if (br.IsEndOfStream()) goto EndOfLoop;
                            if (src < dist || srcEnd - src < length) goto Error;
                            CopyBlock32b(data, src, dist, length);
                            src += length;
                        }
                        else if (code < colorCacheLimit)
                        {
                            // Color cache
                            int key = code - lenCodeLimit;
                            if (br.IsEndOfStream()) goto EndOfLoop;
                            ColorCacheInsert(colorCache!, ccShift, data, lastCached, src);
                            lastCached = src;
                            data[src++] = colorCache![key];
                        }
                        else
                        {
                            goto Error; // not reached
                        }
                    }
                }
                if (src - rowStart >= width)
                {
                    do
                    {
                        rowStart += width;
                        ++row;
                        if (processFunc != ProcessMode.None && row <= lastRow) ProcessRowsFor(processFunc, row, true);
                    } while (src - rowStart >= width);
                }
            }
        EndOfLoop:
            br.Eos = br.IsEndOfStream();
            if (!br.Eos)
            {
                // Process the remaining rows corresponding to the last row-block.
                if (processFunc != ProcessMode.None) ProcessRowsFor(processFunc, row > lastRow ? lastRow : row, false);
                Status = WebPStatus.Ok;
                _lastPixel = src;
                if (src < srcEnd && colorCache != null) ColorCacheInsert(colorCache, ccShift, data, lastCached, src);
                return true;
            }
        Error:
            return SetError(WebPStatus.BitstreamError);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void CopyBlock32b(uint[] data, int dst, int dist, int length)
        {
            int src = dst - dist;
            if (dist >= length)
            {
                Array.Copy(data, src, data, dst, length); // no overlap
            }
            else
            {
                for (int i = 0; i < length; ++i) data[dst + i] = data[src + i];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void CopyBlock8b(byte[] data, int dst, int dist, int length)
        {
            int src = dst - dist;
            if (dist >= length)
            {
                Buffer.BlockCopy(data, src, data, dst, length); // no overlap
            }
            else
            {
                for (int i = 0; i < length; ++i) data[dst + i] = data[src + i];
            }
        }

        // ------------------------------------------------------------------ alpha (ALPH chunk, method 1)

        bool Is8bOptimizable()
        {
            if (_hdr.ColorCacheSize > 0) return false;
            uint[] t = _hdr.HuffmanTables!.Table;
            for (int i = 0; i < _hdr.NumHtreeGroups; ++i)
            {
                int[] ht = _hdr.HtreeGroups[i].HTrees;
                if ((t[ht[RED]] & 0xff) > 0) return false;
                if ((t[ht[BLUE]] & 0xff) > 0) return false;
                if ((t[ht[ALPHA]] & 0xff) > 0) return false;
            }
            return true;
        }

        /// <summary>VP8LDecodeAlphaHeader: returns the decoder, or throws with the status libwebp would report.</summary>
        internal static VP8LDecoder DecodeAlphaHeader(Alpha.AlphaDecoder.ALPHDecoder alph, byte[] data, int offset, int size)
        {
            var dec = new VP8LDecoder();
            dec.Width = alph.Width;
            dec.Height = alph.Height;
            dec._ioWidth = alph.Width;
            dec._ioHeight = alph.Height;
            dec._alph = alph;
            dec._br.Init(data, offset, size);

            if (!dec.DecodeImageStream(alph.Width, alph.Height, true, out _))
            {
                // The whole ALPH chunk is available, so SUSPENDED means a truncated stream.
                WebPStatus s = dec.Status == WebPStatus.Suspended || dec.Status == WebPStatus.Ok ? WebPStatus.BitstreamError : dec.Status;
                throw new WebPDecodeException(s, "Could not decode alpha data.");
            }

            // Special case: alpha that uses only the color indexing transform and no color cache
            // is decoded with 1 byte per pixel.
            if (dec.NextTransform == 1 && dec.Transforms[0].Type == VP8LImageTransformType.ColorIndexing && dec.Is8bOptimizable())
            {
                alph.Use8bDecode = true;
                dec._pixels8 = new byte[(long)dec.Width * dec.Height];
            }
            else
            {
                alph.Use8bDecode = false;
                if (!dec.AllocateInternalBuffers32b(alph.Width)) throw new WebPDecodeException(WebPStatus.OutOfMemory);
            }
            return dec;
        }

        /// <summary>VP8LDecodeAlphaImageStream: decodes alpha rows up to lastRow.</summary>
        internal bool DecodeAlphaImageStream(int lastRow)
        {
            if (_lastRow >= lastRow) return true; // done
            return _alph!.Use8bDecode
                ? DecodeAlphaData(_pixels8!, Width, Height, lastRow)
                : DecodeImageData(_pixels, Width, Height, lastRow, ProcessMode.Alpha);
        }

        // Special row-processing that only stores the alpha data (green channel).
        void ExtractAlphaRows(int lastRow, bool waitForBiggestBatch)
        {
            int curRow = _lastRow;
            int numRows = lastRow - curRow;
            int inOff = curRow * Width;

            if (waitForBiggestBatch && lastRow % NumArgbCacheRows != 0) return;
            Alpha.AlphaDecoder.ALPHDecoder alph = _alph!;
            byte[] output = alph.Output;
            int width = _ioWidth; // the final width (!= Width)
            while (numRows > 0)
            {
                int numRowsToProcess = numRows > NumArgbCacheRows ? NumArgbCacheRows : numRows;
                int cachePixs = width * numRowsToProcess;
                int dst = curRow * width;
                ApplyInverseTransforms(curRow, numRowsToProcess, _pixels, inOff);
                // WebPExtractGreen
                uint[] src = _pixels;
                int s = _argbCache;
                for (int i = 0; i < cachePixs; ++i) output[dst + i] = (byte)(src[s + i] >> 8);
                alph.ApplyFilter(curRow, curRow + numRowsToProcess, dst, width);
                numRows -= numRowsToProcess;
                inOff += numRowsToProcess * Width;
                curRow += numRowsToProcess;
            }
            _lastRow = _lastOutRow = lastRow;
        }

        void ExtractPalettedAlphaRows(int lastRow)
        {
            // For horizontal, vertical and gradient filtering, the part above is needed for the predictors.
            // libwebp skips the rows above crop_top when there's no filter; they're never output, so here every
            // row is processed (the same pixels in the window, a little more work).
            Alpha.AlphaDecoder.ALPHDecoder alph = _alph!;
            int firstRow = _lastRow;
            if (lastRow > firstRow)
            {
                int width = _ioWidth;
                int outOff = firstRow * width;
                int inOff = firstRow * Width;
                LosslessDsp.ColorIndexInverseTransformAlpha(Transforms[0], firstRow, lastRow, _pixels8!, inOff, alph.Output, outOff);
                alph.ApplyFilter(firstRow, lastRow, outOff, width);
                _lastOutRow = lastRow;
            }
            _lastRow = lastRow;
        }

        bool DecodeAlphaData(byte[] data, int width, int height, int lastRow)
        {
            bool ok = true;
            int row = _lastPixel / width;
            int col = _lastPixel % width;
            VP8LBitReader br = _br;
            VP8LMetadata hdr = _hdr;
            int src = _lastPixel;
            int srcEnd = height * width;
            int srcLast = lastRow * width;
            const int lenCodeLimit = NumLiteralCodes + NumLengthCodes;
            int mask = hdr.HuffmanMask;
            uint[] table = hdr.HuffmanTables!.Table;

            while (!br.Eos && src < srcLast)
            {
                HTreeGroup g = GetHtreeGroupForPos(col, row, width, out int blockSize);
                int blockStart = src;
                int blockEnd = mask == ~0 ? srcLast : src + blockSize;
                while (!br.Eos && src < blockEnd)
                {
                    br.FillBitWindow();
                    int code = ReadSymbol(table, g.HTrees[GREEN]);
                    if (code < NumLiteralCodes)
                    {
                        data[src] = (byte)code;
                        ++src;
                    }
                    else if (code < lenCodeLimit)
                    {
                        // Backward reference
                        int lengthSym = code - NumLiteralCodes;
                        int length = GetCopyDistance(lengthSym);
                        int distSymbol = ReadSymbol(table, g.HTrees[DIST]);
                        int distCode = GetCopyDistance(distSymbol);
                        int dist = PlaneCodeToDistance(width, distCode);
                        if (src >= dist && srcEnd - src >= length)
                        {
                            CopyBlock8b(data, src, dist, length);
                        }
                        else
                        {
                            ok = false;
                            goto End;
                        }
                        src += length;
                    }
                    else
                    {
                        // Not reached
                        ok = false;
                        goto End;
                    }
                    br.Eos = br.IsEndOfStream();
                }
                col += src - blockStart;
                while (col >= width)
                {
                    col -= width;
                    ++row;
                    if (row <= lastRow && row % NumArgbCacheRows == 0)
                    {
                        ExtractPalettedAlphaRows(row);
                    }
                }
            }
            // Process the remaining rows corresponding to the last row-block.
            ExtractPalettedAlphaRows(row > lastRow ? lastRow : row);

        End:
            br.Eos = br.IsEndOfStream();
            if (!ok || br.Eos)
            {
                return SetError(br.Eos ? WebPStatus.Suspended : WebPStatus.BitstreamError);
            }
            _lastPixel = src;
            return ok;
        }
    }
}
