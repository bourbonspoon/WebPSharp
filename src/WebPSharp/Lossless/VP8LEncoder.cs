// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2012 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/vp8l_enc.c and src/enc/vp8li_enc.h. libwebp's optional second
// thread (thread_level > 0) is not used: all crunch configs run on the calling thread, as cwebp does by default.

using System;
using WebPSharp.Encoder;

namespace WebPSharp.Lossless
{
    internal static class VP8LEncoder
    {
        const int MinHuffmanBits = 2;
        const int MaxHuffmanBits = MinHuffmanBits + (1 << 3) - 1;
        const int MinTransformBits = 2;
        const int NumTransformBits = 3;
        const int MaxTransformBits = PredictorEnc.MaxTransformBits;
        const int MaxPredictorImageSize = 1 << 14;
        const int MaxHuffImageSize = 2600;
        const int MaxPaletteSize = PaletteEnc.MaxPaletteSize;
        const int MaxColorCacheBits = BackwardReferences.MaxColorCacheBits;
        const int CodeLengthCodes = 19;
        const int NumLengthCodes = VP8LConstants.NumLengthCodes;
        const int NumDistanceCodes = VP8LConstants.NumDistanceCodes;
        const int MinPaletteSizeForSpatialSort = 225;
        const int CrunchSubconfigsMax = 2;
        const int ImageSizeBits = 14;

        const uint TransformPresent = 1;
        const uint PredictorTransform = 0, CrossColorTransform = 1, SubtractGreenTransform = 2, ColorIndexingTransform = 3;

        // EntropyIx
        const int kDirect = 0, kSpatial = 1, kSubGreen = 2, kSpatialSubGreen = 3, kPalette = 4, kPaletteAndSpatial = 5, kNumEntropyIx = 6;
        const int CrunchConfigsMax = kNumEntropyIx + 2 * (int)PaletteSorting.kPaletteSortingNum;

        // HistoIx
        const int kHistoAlpha = 0, kHistoAlphaPred = 1, kHistoGreen = 2, kHistoGreenPred = 3, kHistoRed = 4, kHistoRedPred = 5,
                  kHistoBlue = 6, kHistoBluePred = 7, kHistoRedSubGreen = 8, kHistoRedPredSubGreen = 9, kHistoBlueSubGreen = 10,
                  kHistoBluePredSubGreen = 11, kHistoPalette = 12, kHistoTotal = 13;
        const int NumBuckets = 256;

        // VP8LEncoderARGBContent
        const int kEncoderNone = 0, kEncoderARGB = 1, kEncoderNearLossless = 2, kEncoderPalette = 3;

        struct CrunchSubConfig
        {
            public int Lz77;
            public bool DoNoCache;
        }

        sealed class CrunchConfig
        {
            public int EntropyIdx;
            public PaletteSorting PaletteSortingType;
            public readonly CrunchSubConfig[] SubConfigs = new CrunchSubConfig[CrunchSubconfigsMax];
            public int SubConfigsSize;
        }

        /// <summary>VP8LEncoder.</summary>
        sealed class Enc
        {
            public WebPEncoderOptions Config = null!;
            public WebPPicture Pic = null!;

            // transform_mem: argb, then the predictor scratch rows, then transform data. libwebp keeps them in one
            // allocation; here they are separate arrays but the reallocation rule (and so argb_content) is the same.
            public uint[] Argb = Array.Empty<uint>();
            public int ArgbContent = kEncoderNone;
            public uint[] ArgbScratch = Array.Empty<uint>();
            public byte[] MaxDiffs = Array.Empty<byte>();
            public uint[] TransformData = Array.Empty<uint>();
            public bool HasTransformMem;
            public ulong TransformMemSize;
            public int CurrentWidth;

            public int HistoBits;
            public int PredictorTransformBits;
            public int CrossColorTransformBits;
            public int CacheBits;

            public bool UseCrossColor;
            public bool UseSubtractGreen;
            public bool UsePredict;
            public bool UsePalette;
            public int PaletteSize;
            public readonly uint[] Palette = new uint[MaxPaletteSize];
            public readonly uint[] PaletteSorted = new uint[MaxPaletteSize];

            public VP8LBackwardRefs[] Refs = null!;      // refs[0..3]
            public VP8LBackwardRefs[] RefsFrom2 = null!; // &refs[2]
            public VP8LHashChain HashChain = null!;
        }

        // ------------------------------------------------------------------ analysis

        static void AddSingleSubGreen(uint p, uint[] h, int r, int b)
        {
            int green = (int)p >> 8;
            ++h[r + ((((int)p >> 16) - green) & 0xff)];
            ++h[b + ((((int)p >> 0) - green) & 0xff)];
        }

        static void AddSingle(uint p, uint[] h, int a, int r, int g, int b)
        {
            ++h[a + ((p >> 24) & 0xff)];
            ++h[r + ((p >> 16) & 0xff)];
            ++h[g + ((p >> 8) & 0xff)];
            ++h[b + (p & 0xff)];
        }

        static byte HashPix(uint pix) => (byte)(((((ulong)pix + (pix >> 19)) * 0x39c5fba7UL) & 0xffffffffUL) >> 24);

        static readonly byte[] kHistoPairs = {
            kHistoRed, kHistoBlue,
            kHistoRedPred, kHistoBluePred,
            kHistoRedSubGreen, kHistoBlueSubGreen,
            kHistoRedPredSubGreen, kHistoBluePredSubGreen,
            kHistoRed, kHistoBlue };

        static void AnalyzeEntropy(uint[] argb, int width, int height, int argbStride, bool usePalette, int paletteSize, uint[] paletteSorted,
                                   int transformBits, out int minEntropyIx, out bool redAndBlueAlwaysZero, out bool redAndBlueTransformedAlwaysZero)
        {
            if (usePalette && paletteSize <= 16)
            {
                minEntropyIx = kPalette;
                redAndBlueAlwaysZero = true;
                for (int i = 0; i < paletteSize; ++i)
                {
                    if ((paletteSorted[i] & 0x00ff00ffu) != 0)
                    {
                        redAndBlueAlwaysZero = false;
                        break;
                    }
                }
                redAndBlueTransformedAlwaysZero = true;
                return;
            }

            var histo = new uint[kHistoTotal * NumBuckets];
            {
                int prevRow = -1;
                int currRow = 0;
                uint pixPrev = argb[0];
                for (int y = 0; y < height; ++y)
                {
                    for (int x = 0; x < width; ++x)
                    {
                        uint pix = argb[currRow + x];
                        uint pixDiff = LosslessEncDsp.SubPixels(pix, pixPrev);
                        pixPrev = pix;
                        if (pixDiff == 0 || (prevRow >= 0 && pix == argb[prevRow + x])) continue;
                        AddSingle(pix, histo, kHistoAlpha * NumBuckets, kHistoRed * NumBuckets, kHistoGreen * NumBuckets, kHistoBlue * NumBuckets);
                        AddSingle(pixDiff, histo, kHistoAlphaPred * NumBuckets, kHistoRedPred * NumBuckets, kHistoGreenPred * NumBuckets, kHistoBluePred * NumBuckets);
                        AddSingleSubGreen(pix, histo, kHistoRedSubGreen * NumBuckets, kHistoBlueSubGreen * NumBuckets);
                        AddSingleSubGreen(pixDiff, histo, kHistoRedPredSubGreen * NumBuckets, kHistoBluePredSubGreen * NumBuckets);
                        ++histo[kHistoPalette * NumBuckets + HashPix(pix)];
                    }
                    prevRow = currRow;
                    currRow += argbStride;
                }
            }
            {
                var entropyComp = new ulong[kHistoTotal];
                var entropy = new ulong[kNumEntropyIx];
                int lastModeToAnalyze = usePalette ? kPalette : kSpatialSubGreen;
                ++histo[kHistoRedPredSubGreen * NumBuckets];
                ++histo[kHistoBluePredSubGreen * NumBuckets];
                ++histo[kHistoRedPred * NumBuckets];
                ++histo[kHistoGreenPred * NumBuckets];
                ++histo[kHistoBluePred * NumBuckets];
                ++histo[kHistoAlphaPred * NumBuckets];
                for (int i = 0; i < kHistoTotal; ++i) entropyComp[i] = Histogram.BitsEntropy(histo, i * NumBuckets, NumBuckets);
                entropy[kDirect] = entropyComp[kHistoAlpha] + entropyComp[kHistoRed] + entropyComp[kHistoGreen] + entropyComp[kHistoBlue];
                entropy[kSpatial] = entropyComp[kHistoAlphaPred] + entropyComp[kHistoRedPred] + entropyComp[kHistoGreenPred] + entropyComp[kHistoBluePred];
                entropy[kSubGreen] = entropyComp[kHistoAlpha] + entropyComp[kHistoRedSubGreen] + entropyComp[kHistoGreen] + entropyComp[kHistoBlueSubGreen];
                entropy[kSpatialSubGreen] = entropyComp[kHistoAlphaPred] + entropyComp[kHistoRedPredSubGreen] + entropyComp[kHistoGreenPred] + entropyComp[kHistoBluePredSubGreen];
                entropy[kPalette] = entropyComp[kHistoPalette];
                ulong tiles = (ulong)LosslessEncDsp.SubSampleSize(width, transformBits) * (ulong)LosslessEncDsp.SubSampleSize(height, transformBits);
                entropy[kSpatial] += tiles * LosslessEncDsp.FastLog2(14);
                entropy[kSpatialSubGreen] += tiles * LosslessEncDsp.FastLog2(24);
                entropy[kPalette] += ((ulong)paletteSize * 8UL) << LosslessEncDsp.Log2PrecisionBits;
                minEntropyIx = kDirect;
                for (int i = kDirect + 1; i <= lastModeToAnalyze; ++i)
                {
                    if (entropy[minEntropyIx] > entropy[i]) minEntropyIx = i;
                }
            }
            redAndBlueAlwaysZero = (argb[0] & 0x00ff00ffu) == 0;
            for (int i = 1; redAndBlueAlwaysZero && i < NumBuckets; ++i)
            {
                if ((histo[kHistoRed * NumBuckets + i] | histo[kHistoBlue * NumBuckets + i]) != 0)
                {
                    redAndBlueAlwaysZero = false;
                    break;
                }
            }
            {
                int redHisto = kHistoPairs[minEntropyIx * 2] * NumBuckets;
                int blueHisto = kHistoPairs[minEntropyIx * 2 + 1] * NumBuckets;
                redAndBlueTransformedAlwaysZero = true;
                for (int i = 1; i < NumBuckets; ++i)
                {
                    if ((histo[redHisto + i] | histo[blueHisto + i]) != 0)
                    {
                        redAndBlueTransformedAlwaysZero = false;
                        break;
                    }
                }
            }
        }

        static int ClampBits(int width, int height, int bits, int minBits, int maxBits, int imageSizeMax)
        {
            bits = bits < minBits ? minBits : bits > maxBits ? maxBits : bits;
            int imageSize = LosslessEncDsp.SubSampleSize(width, bits) * LosslessEncDsp.SubSampleSize(height, bits);
            while (bits < maxBits && imageSize > imageSizeMax)
            {
                ++bits;
                imageSize = LosslessEncDsp.SubSampleSize(width, bits) * LosslessEncDsp.SubSampleSize(height, bits);
            }
            while (bits > minBits && imageSize == 1)
            {
                imageSize = LosslessEncDsp.SubSampleSize(width, bits - 1) * LosslessEncDsp.SubSampleSize(height, bits - 1);
                if (imageSize != 1) break;
                --bits;
            }
            return bits;
        }

        static int GetHistoBits(int method, bool usePalette, int width, int height)
        {
            int histoBits = (usePalette ? 9 : 7) - method;
            return ClampBits(width, height, histoBits, MinHuffmanBits, MaxHuffmanBits, MaxHuffImageSize);
        }

        static int GetTransformBits(int method, int histoBits)
        {
            int maxTransformBits = method < 4 ? 6 : method > 4 ? 4 : 5;
            return histoBits > maxTransformBits ? maxTransformBits : histoBits;
        }

        static void AddPaletteSortingConfigs(int entropyIdx, bool includeModifiedZeng, CrunchConfig[] crunchConfigs, ref int crunchConfigsSize)
        {
            for (int sortingMethod = 0; sortingMethod < (int)PaletteSorting.kPaletteSortingNum; ++sortingMethod)
            {
                var typed = (PaletteSorting)sortingMethod;
                if (typed == PaletteSorting.kUnusedPalette || typed == PaletteSorting.kSortedDefault) continue;
                if (typed == PaletteSorting.kModifiedZeng && !includeModifiedZeng) continue;
                if ((typed == PaletteSorting.kMinLAFromZeng || typed == PaletteSorting.kMinLAFromDelta) && entropyIdx != kPaletteAndSpatial) continue;
                crunchConfigs[crunchConfigsSize].EntropyIdx = entropyIdx;
                crunchConfigs[crunchConfigsSize].PaletteSortingType = typed;
                ++crunchConfigsSize;
            }
        }

        static void EncoderAnalyze(Enc enc, CrunchConfig[] crunchConfigs, out int crunchConfigsSize, out bool redAndBlueTransformedAlwaysZero)
        {
            WebPPicture pic = enc.Pic;
            int width = pic.Width;
            int height = pic.Height;
            WebPEncoderOptions config = enc.Config;
            int method = config.Method;
            bool lowEffort = config.Method == 0;
            int nLz77s;
            bool doNoCache = false;
            redAndBlueTransformedAlwaysZero = false;

            enc.PaletteSize = PaletteEnc.GetColorPalette(pic.Argb!, pic.ArgbStride, width, height, enc.PaletteSorted);
            bool usePalette = enc.PaletteSize <= MaxPaletteSize;
            if (!usePalette) enc.PaletteSize = 0;

            enc.HistoBits = GetHistoBits(method, usePalette, width, height);
            int transformBits = GetTransformBits(method, enc.HistoBits);
            enc.PredictorTransformBits = transformBits;
            enc.CrossColorTransformBits = transformBits;

            if (lowEffort)
            {
                crunchConfigs[0].EntropyIdx = usePalette ? kPalette : kSpatialSubGreen;
                crunchConfigs[0].PaletteSortingType = usePalette ? PaletteSorting.kSortedDefault : PaletteSorting.kUnusedPalette;
                nLz77s = 1;
                crunchConfigsSize = 1;
            }
            else
            {
                nLz77s = enc.PaletteSize > 0 && enc.PaletteSize <= 16 ? 2 : 1;
                AnalyzeEntropy(pic.Argb!, width, height, pic.ArgbStride, usePalette, enc.PaletteSize, enc.PaletteSorted, transformBits,
                               out int minEntropyIx, out bool redAndBlueAlwaysZero, out redAndBlueTransformedAlwaysZero);
                if (method == 6 && config.Quality == 100)
                {
                    doNoCache = true;
                    crunchConfigsSize = 0;
                    for (int i = 0; i < kNumEntropyIx; ++i)
                    {
                        if ((i == kSubGreen || i == kSpatialSubGreen) && redAndBlueAlwaysZero) continue;
                        if ((i != kPalette && i != kPaletteAndSpatial) || usePalette)
                        {
                            if (usePalette && (i == kPalette || i == kPaletteAndSpatial))
                            {
                                AddPaletteSortingConfigs(i, true, crunchConfigs, ref crunchConfigsSize);
                            }
                            else
                            {
                                crunchConfigs[crunchConfigsSize].EntropyIdx = i;
                                crunchConfigs[crunchConfigsSize].PaletteSortingType = PaletteSorting.kUnusedPalette;
                                ++crunchConfigsSize;
                            }
                        }
                    }
                }
                else
                {
                    crunchConfigsSize = 1;
                    crunchConfigs[0].EntropyIdx = minEntropyIx;
                    crunchConfigs[0].PaletteSortingType = usePalette ? PaletteSorting.kMinimizeDelta : PaletteSorting.kUnusedPalette;
                    if (method >= 4 && config.Quality >= 50)
                    {
                        if (method == 5) doNoCache = true;
                        if (usePalette && (minEntropyIx == kPalette || enc.PaletteSize >= MinPaletteSizeForSpatialSort))
                        {
                            AddPaletteSortingConfigs(kPaletteAndSpatial, false, crunchConfigs, ref crunchConfigsSize);
                        }
                    }
                }
            }
            for (int i = 0; i < crunchConfigsSize; ++i)
            {
                for (int j = 0; j < nLz77s; ++j)
                {
                    crunchConfigs[i].SubConfigs[j].Lz77 = j == 0 ? BackwardReferences.kLZ77Standard | BackwardReferences.kLZ77RLE : BackwardReferences.kLZ77Box;
                    crunchConfigs[i].SubConfigs[j].DoNoCache = doNoCache;
                }
                crunchConfigs[i].SubConfigsSize = nLz77s;
            }
        }

        static void EncoderInit(Enc enc)
        {
            int pixCnt = enc.Pic.Width * enc.Pic.Height;
            int refsBlockSize = (pixCnt - 1) / BackwardReferences.MaxRefsBlockPerImage + 1;
            enc.HashChain = new VP8LHashChain(pixCnt);
            enc.Refs = new VP8LBackwardRefs[4];
            for (int i = 0; i < 4; ++i) enc.Refs[i] = new VP8LBackwardRefs(refsBlockSize);
            enc.RefsFrom2 = new[] { enc.Refs[2], enc.Refs[3] };
        }

        // ------------------------------------------------------------------ Huffman codes

        static HuffmanTreeCode[] GetHuffBitLengthsAndCodes(VP8LHistogramSet histogramImage)
        {
            int histogramImageSize = histogramImage.Size;
            var huffmanCodes = new HuffmanTreeCode[5 * histogramImageSize];
            int totalLengthSize = 0;
            int maxNumSymbols = 0;
            for (int i = 0; i < histogramImageSize; ++i)
            {
                VP8LHistogram histo = histogramImage.Histograms[i];
                for (int k = 0; k < 5; ++k)
                {
                    int numSymbols = k == 0 ? Histogram.NumCodes(histo.PaletteCodeBits) : k == 4 ? NumDistanceCodes : 256;
                    huffmanCodes[5 * i + k].NumSymbols = numSymbols;
                    totalLengthSize += numSymbols;
                }
            }
            var codes = new ushort[totalLengthSize];
            var lengths = new byte[totalLengthSize];
            int offset = 0;
            for (int i = 0; i < 5 * histogramImageSize; ++i)
            {
                int bitLength = huffmanCodes[i].NumSymbols;
                huffmanCodes[i].Codes = codes;
                huffmanCodes[i].CodesOffset = offset;
                huffmanCodes[i].CodeLengths = lengths;
                huffmanCodes[i].CodeLengthsOffset = offset;
                offset += bitLength;
                if (maxNumSymbols < bitLength) maxNumSymbols = bitLength;
            }
            var bufRle = new byte[maxNumSymbols];
            var huffTree = new HuffmanTree[3 * maxNumSymbols];
            for (int i = 0; i < histogramImageSize; ++i)
            {
                VP8LHistogram histo = histogramImage.Histograms[i];
                HuffmanEncode.CreateHuffmanTree(histo.Literal, 0, 15, bufRle, huffTree, huffmanCodes[5 * i + 0]);
                HuffmanEncode.CreateHuffmanTree(histo.Red, 0, 15, bufRle, huffTree, huffmanCodes[5 * i + 1]);
                HuffmanEncode.CreateHuffmanTree(histo.Blue, 0, 15, bufRle, huffTree, huffmanCodes[5 * i + 2]);
                HuffmanEncode.CreateHuffmanTree(histo.Alpha, 0, 15, bufRle, huffTree, huffmanCodes[5 * i + 3]);
                HuffmanEncode.CreateHuffmanTree(histo.Distance, 0, 15, bufRle, huffTree, huffmanCodes[5 * i + 4]);
            }
            return huffmanCodes;
        }

        static readonly byte[] kStorageOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };

        static void StoreHuffmanTreeOfHuffmanTreeToBitMask(VP8LBitWriter bw, byte[] codeLengthBitdepth)
        {
            int codesToStore = CodeLengthCodes;
            for (; codesToStore > 4; --codesToStore)
            {
                if (codeLengthBitdepth[kStorageOrder[codesToStore - 1]] != 0) break;
            }
            bw.PutBits((uint)(codesToStore - 4), 4);
            for (int i = 0; i < codesToStore; ++i) bw.PutBits(codeLengthBitdepth[kStorageOrder[i]], 3);
        }

        static void ClearHuffmanTreeIfOnlyOneSymbol(in HuffmanTreeCode huffmanCode)
        {
            int count = 0;
            for (int k = 0; k < huffmanCode.NumSymbols; ++k)
            {
                if (huffmanCode.CodeLengths[huffmanCode.CodeLengthsOffset + k] != 0)
                {
                    ++count;
                    if (count > 1) return;
                }
            }
            for (int k = 0; k < huffmanCode.NumSymbols; ++k)
            {
                huffmanCode.CodeLengths[huffmanCode.CodeLengthsOffset + k] = 0;
                huffmanCode.Codes[huffmanCode.CodesOffset + k] = 0;
            }
        }

        static void StoreHuffmanTreeToBitMask(VP8LBitWriter bw, HuffmanTreeToken[] tokens, int numTokens, in HuffmanTreeCode huffmanCode)
        {
            for (int i = 0; i < numTokens; ++i)
            {
                int ix = tokens[i].Code;
                int extraBits = tokens[i].ExtraBits;
                bw.PutBits(huffmanCode.Codes[huffmanCode.CodesOffset + ix], huffmanCode.CodeLengths[huffmanCode.CodeLengthsOffset + ix]);
                switch (ix)
                {
                    case 16: bw.PutBits((uint)extraBits, 2); break;
                    case 17: bw.PutBits((uint)extraBits, 3); break;
                    case 18: bw.PutBits((uint)extraBits, 7); break;
                }
            }
        }

        static void StoreFullHuffmanCode(VP8LBitWriter bw, HuffmanTree[] huffTree, HuffmanTreeToken[] tokens, in HuffmanTreeCode tree)
        {
            var codeLengthBitdepth = new byte[CodeLengthCodes];
            var codeLengthBitdepthSymbols = new ushort[CodeLengthCodes];
            var huffmanCode = new HuffmanTreeCode
            {
                NumSymbols = CodeLengthCodes,
                CodeLengths = codeLengthBitdepth,
                Codes = codeLengthBitdepthSymbols,
            };
            bw.PutBits(0, 1);
            int numTokens = HuffmanEncode.CreateCompressedHuffmanTree(tree, tokens);
            {
                var histogram = new uint[CodeLengthCodes];
                var bufRle = new byte[CodeLengthCodes];
                for (int i = 0; i < numTokens; ++i) ++histogram[tokens[i].Code];
                HuffmanEncode.CreateHuffmanTree(histogram, 0, 7, bufRle, huffTree, huffmanCode);
            }
            StoreHuffmanTreeOfHuffmanTreeToBitMask(bw, codeLengthBitdepth);
            ClearHuffmanTreeIfOnlyOneSymbol(huffmanCode);
            {
                int trailingZeroBits = 0;
                int trimmedLength = numTokens;
                int i = numTokens;
                while (i-- > 0)
                {
                    int ix = tokens[i].Code;
                    if (ix == 0 || ix == 17 || ix == 18)
                    {
                        --trimmedLength;
                        trailingZeroBits += codeLengthBitdepth[ix];
                        if (ix == 17) trailingZeroBits += 3;
                        else if (ix == 18) trailingZeroBits += 7;
                    }
                    else
                    {
                        break;
                    }
                }
                bool writeTrimmedLength = trimmedLength > 1 && trailingZeroBits > 12;
                int length = writeTrimmedLength ? trimmedLength : numTokens;
                bw.PutBits(writeTrimmedLength ? 1u : 0u, 1);
                if (writeTrimmedLength)
                {
                    if (trimmedLength == 2)
                    {
                        bw.PutBits(0, 3 + 2);
                    }
                    else
                    {
                        int nbits = LosslessEncDsp.BitsLog2Floor((uint)(trimmedLength - 2));
                        int nbitpairs = nbits / 2 + 1;
                        bw.PutBits((uint)(nbitpairs - 1), 3);
                        bw.PutBits((uint)(trimmedLength - 2), nbitpairs * 2);
                    }
                }
                StoreHuffmanTreeToBitMask(bw, tokens, length, huffmanCode);
            }
        }

        static void StoreHuffmanCode(VP8LBitWriter bw, HuffmanTree[] huffTree, HuffmanTreeToken[] tokens, in HuffmanTreeCode huffmanCode)
        {
            int count = 0;
            int symbol0 = 0, symbol1 = 0;
            const int kMaxBits = 8;
            const int kMaxSymbol = 1 << kMaxBits;
            for (int i = 0; i < huffmanCode.NumSymbols && count < 3; ++i)
            {
                if (huffmanCode.CodeLengths[huffmanCode.CodeLengthsOffset + i] != 0)
                {
                    if (count == 0) symbol0 = i;
                    else if (count == 1) symbol1 = i;
                    ++count;
                }
            }
            if (count == 0)
            {
                bw.PutBits(0x01, 4);
            }
            else if (count <= 2 && symbol0 < kMaxSymbol && symbol1 < kMaxSymbol)
            {
                bw.PutBits(1, 1);
                bw.PutBits((uint)(count - 1), 1);
                if (symbol0 <= 1)
                {
                    bw.PutBits(0, 1);
                    bw.PutBits((uint)symbol0, 1);
                }
                else
                {
                    bw.PutBits(1, 1);
                    bw.PutBits((uint)symbol0, 8);
                }
                if (count == 2) bw.PutBits((uint)symbol1, 8);
            }
            else
            {
                StoreFullHuffmanCode(bw, huffTree, tokens, huffmanCode);
            }
        }

        static void StoreImageToBitMask(VP8LBitWriter bw, int width, int histoBits, VP8LBackwardRefs refs, uint[] histogramSymbols, HuffmanTreeCode[] huffmanCodes)
        {
            int histoXsize = histoBits != 0 ? LosslessEncDsp.SubSampleSize(width, histoBits) : 1;
            int tileMask = histoBits == 0 ? 0 : -(1 << histoBits);
            int x = 0;
            int y = 0;
            int tileX = x & tileMask;
            int tileY = y & tileMask;
            int histogramIx = (int)((histogramSymbols[0] >> 8) & 0xffff);
            int codes = 5 * histogramIx;
            PixOrCopy[] r = refs.Refs;
            for (int c = 0; c < refs.Size; ++c)
            {
                if (tileX != (x & tileMask) || tileY != (y & tileMask))
                {
                    tileX = x & tileMask;
                    tileY = y & tileMask;
                    histogramIx = (int)((histogramSymbols[(y >> histoBits) * histoXsize + (x >> histoBits)] >> 8) & 0xffff);
                    codes = 5 * histogramIx;
                }
                ref PixOrCopy v = ref r[c];
                if (v.Mode == PixOrCopy.kLiteral)
                {
                    uint argb = v.ArgbOrDistance;
                    // order[] = {1, 2, 0, 3}: green, red, blue, alpha.
                    WriteHuffmanCode(bw, huffmanCodes[codes], (int)((argb >> 8) & 0xff));
                    WriteHuffmanCode(bw, huffmanCodes[codes + 1], (int)((argb >> 16) & 0xff));
                    WriteHuffmanCode(bw, huffmanCodes[codes + 2], (int)(argb & 0xff));
                    WriteHuffmanCode(bw, huffmanCodes[codes + 3], (int)(argb >> 24));
                }
                else if (v.Mode == PixOrCopy.kCacheIdx)
                {
                    int code = (int)v.ArgbOrDistance;
                    WriteHuffmanCode(bw, huffmanCodes[codes], 256 + NumLengthCodes + code);
                }
                else
                {
                    int distance = (int)v.ArgbOrDistance;
                    LosslessEncDsp.PrefixEncode(v.Len, out int code, out int nBits, out int bits);
                    ref HuffmanTreeCode hc = ref huffmanCodes[codes];
                    int depth = hc.CodeLengths[hc.CodeLengthsOffset + 256 + code];
                    int symbol = hc.Codes[hc.CodesOffset + 256 + code];
                    bw.PutBits(((uint)bits << depth) | (uint)symbol, depth + nBits);
                    LosslessEncDsp.PrefixEncode(distance, out code, out nBits, out bits);
                    WriteHuffmanCode(bw, huffmanCodes[codes + 4], code);
                    bw.PutBits((uint)bits, nBits);
                }
                x += v.Len;
                while (x >= width)
                {
                    x -= width;
                    ++y;
                }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static void WriteHuffmanCode(VP8LBitWriter bw, in HuffmanTreeCode code, int codeIndex)
        {
            int depth = code.CodeLengths[code.CodeLengthsOffset + codeIndex];
            int symbol = code.Codes[code.CodesOffset + codeIndex];
            bw.PutBits((uint)symbol, depth);
        }

        /// <summary>EncodeImageNoHuffman: cache-bits = 0, a single histogram. pic and percent are for progress.</summary>
        static void EncodeImageNoHuffman(VP8LBitWriter bw, uint[] argb, VP8LHashChain hashChain, VP8LBackwardRefs[] refsArray,
                                         int width, int height, int quality, bool lowEffort,
                                         WebPPicture pic, int percentRange, ref int percent)
        {
            var huffTree = new HuffmanTree[3 * CodeLengthCodes];
            var histogramSymbols = new uint[1];

            BackwardReferences.HashChainFill(hashChain, quality, argb, width, height, lowEffort, pic, percentRange / 2, ref percent);
            BackwardReferences.GetBackwardReferences(width, height, argb, quality, false,
                                                     BackwardReferences.kLZ77Standard | BackwardReferences.kLZ77RLE, 0, false, hashChain,
                                                     refsArray, out int cacheBits, pic, percentRange - percentRange / 2, ref percent);
            VP8LBackwardRefs refs = refsArray[0];
            var histogramImage = new VP8LHistogramSet(1, cacheBits);
            histogramImage.Clear();
            Histogram.StoreRefs(refs, false, 0, histogramImage.Histograms[0]);

            HuffmanTreeCode[] huffmanCodes = GetHuffBitLengthsAndCodes(histogramImage);
            bw.PutBits(0, 1);
            int maxTokens = 0;
            for (int i = 0; i < 5; ++i)
                if (maxTokens < huffmanCodes[i].NumSymbols) maxTokens = huffmanCodes[i].NumSymbols;
            var tokens = new HuffmanTreeToken[maxTokens];
            for (int i = 0; i < 5; ++i)
            {
                StoreHuffmanCode(bw, huffTree, tokens, huffmanCodes[i]);
                ClearHuffmanTreeIfOnlyOneSymbol(huffmanCodes[i]);
            }
            StoreImageToBitMask(bw, width, 0, refs, histogramSymbols, huffmanCodes);
        }

        static void EncodeImageInternal(VP8LBitWriter bw, uint[] argb, VP8LHashChain hashChain, VP8LBackwardRefs[] refsArray, VP8LBackwardRefs[] refsFrom2,
                                        int width, int height, int quality, bool lowEffort, CrunchConfig config, ref int cacheBits,
                                        int histogramBitsIn, long initBytePosition, WebPPicture pic, int percentRange, ref int percent)
        {
            int remainingPercent = percentRange;
            int percentStart = percent;
            int histogramImageXysize = LosslessEncDsp.SubSampleSize(width, histogramBitsIn) * LosslessEncDsp.SubSampleSize(height, histogramBitsIn);
            var huffTree = new HuffmanTree[3 * CodeLengthCodes];
            var histogramArgb = new uint[histogramImageXysize];
            VP8LBitWriter.State bwInit = bw.GetState();
            var bwBest = new VP8LBitWriter(0);
            var hashChainHistogram = new VP8LHashChain(histogramImageXysize);
            long bwSizeBest = long.MaxValue;

            percentRange = remainingPercent / 5;
            BackwardReferences.HashChainFill(hashChain, quality, argb, width, height, lowEffort, pic, percentRange, ref percent);
            percentStart += percentRange;
            remainingPercent -= percentRange;

            int cacheBitsInit = cacheBits == 0 ? MaxColorCacheBits : cacheBits;
            if (config.SubConfigsSize > 1 || config.SubConfigs[0].DoNoCache)
            {
                bwBest.CloneFrom(bw);
            }

            for (int subConfigsIdx = 0; subConfigsIdx < config.SubConfigsSize; ++subConfigsIdx)
            {
                CrunchSubConfig subConfig = config.SubConfigs[subConfigsIdx];
                int iRemainingPercent = remainingPercent / config.SubConfigsSize;
                int iPercentRange = iRemainingPercent / 4;
                iRemainingPercent -= iPercentRange;
                BackwardReferences.GetBackwardReferences(width, height, argb, quality, lowEffort, subConfig.Lz77, cacheBitsInit,
                                                         subConfig.DoNoCache, hashChain, refsArray, out int cacheBitsBest,
                                                         pic, iPercentRange, ref percent);
                for (int iCache = 0; iCache < (subConfig.DoNoCache ? 2 : 1); ++iCache)
                {
                    int cacheBitsTmp = iCache == 0 ? cacheBitsBest : 0;
                    int histogramBits = histogramBitsIn;
                    if (iCache == 1 && cacheBitsBest == 0) break;

                    bw.Reset(bwInit);

                    iPercentRange = iRemainingPercent / 3;
                    iRemainingPercent -= iPercentRange;
                    VP8LHistogramSet histogramImage = Histogram.GetHistoImageSymbols(width, height, refsArray[iCache], quality, lowEffort,
                                                                                    histogramBits, cacheBitsTmp, histogramArgb,
                                                                                    pic, iPercentRange, ref percent);
                    HuffmanTreeCode[] huffmanCodes = GetHuffBitLengthsAndCodes(histogramImage);

                    if (cacheBitsTmp > 0)
                    {
                        bw.PutBits(1, 1);
                        bw.PutBits((uint)cacheBitsTmp, 4);
                    }
                    else
                    {
                        bw.PutBits(0, 1);
                    }

                    uint histogramImageSize = 0;
                    for (int i = 0; i < histogramImageXysize; ++i)
                    {
                        if (histogramArgb[i] >= histogramImageSize) histogramImageSize = histogramArgb[i] + 1;
                        histogramArgb[i] <<= 8;
                    }
                    bool writeHistogramImage = histogramImageSize > 1;
                    bw.PutBits(writeHistogramImage ? 1u : 0u, 1);
                    if (writeHistogramImage)
                    {
                        histogramBits = PredictorEnc.OptimizeSampling(histogramArgb, 0, width, height, histogramBitsIn, MaxHuffmanBits);
                        bw.PutBits((uint)(histogramBits - 2), 3);
                        iPercentRange = iRemainingPercent / 2;
                        iRemainingPercent -= iPercentRange;
                        EncodeImageNoHuffman(bw, histogramArgb, hashChainHistogram, refsFrom2,
                                             LosslessEncDsp.SubSampleSize(width, histogramBits), LosslessEncDsp.SubSampleSize(height, histogramBits),
                                             quality, lowEffort, pic, iPercentRange, ref percent);
                    }

                    {
                        int maxTokens = 0;
                        for (int i = 0; i < 5 * histogramImageSize; ++i)
                            if (maxTokens < huffmanCodes[i].NumSymbols) maxTokens = huffmanCodes[i].NumSymbols;
                        var tokens = new HuffmanTreeToken[maxTokens];
                        for (int i = 0; i < 5 * histogramImageSize; ++i)
                        {
                            StoreHuffmanCode(bw, huffTree, tokens, huffmanCodes[i]);
                            ClearHuffmanTreeIfOnlyOneSymbol(huffmanCodes[i]);
                        }
                    }

                    StoreImageToBitMask(bw, width, histogramBits, refsArray[iCache], histogramArgb, huffmanCodes);

                    if (bw.NumBytes < bwSizeBest)
                    {
                        bwSizeBest = bw.NumBytes;
                        cacheBits = cacheBitsTmp;
                        VP8LBitWriter.Swap(bw, bwBest);
                    }
                }
            }
            VP8LBitWriter.Swap(bw, bwBest);

            pic.ReportProgressOrAbort(percentStart + remainingPercent, ref percent);
        }

        // ------------------------------------------------------------------ transforms

        static void ApplySubtractGreen(Enc enc, int width, int height, VP8LBitWriter bw)
        {
            bw.PutBits(TransformPresent, 1);
            bw.PutBits(SubtractGreenTransform, 2);
            LosslessEncDsp.SubtractGreenFromBlueAndRed(enc.Argb, 0, width * height);
        }

        static int ApplyPredictFilter(Enc enc, int width, int height, int quality, bool lowEffort, bool usedSubtractGreen, VP8LBitWriter bw,
                                      int percentRange, ref int percent)
        {
            int nearLosslessStrength = enc.UsePalette ? 100 : enc.Config.NearLossless;
            int maxBits = ClampBits(width, height, enc.PredictorTransformBits, MinTransformBits, MaxTransformBits, MaxPredictorImageSize);
            int minBits = ClampBits(width, height, maxBits - 2 * (enc.Config.Method > 4 ? enc.Config.Method - 4 : 0),
                                    MinTransformBits, MaxTransformBits, MaxPredictorImageSize);
            int bestBits = PredictorEnc.ResidualImage(width, height, minBits, maxBits, lowEffort, enc.Argb, enc.ArgbScratch, enc.MaxDiffs,
                                                      enc.TransformData, nearLosslessStrength, enc.Config.Exact, usedSubtractGreen,
                                                      enc.Pic, percentRange / 2, ref percent);
            bw.PutBits(TransformPresent, 1);
            bw.PutBits(PredictorTransform, 2);
            bw.PutBits((uint)(bestBits - MinTransformBits), NumTransformBits);
            EncodeImageNoHuffman(bw, enc.TransformData, enc.HashChain, enc.Refs,
                                 LosslessEncDsp.SubSampleSize(width, bestBits), LosslessEncDsp.SubSampleSize(height, bestBits), quality, lowEffort,
                                 enc.Pic, percentRange - percentRange / 2, ref percent);
            return bestBits;
        }

        static int ApplyCrossColorFilter(Enc enc, int width, int height, int quality, bool lowEffort, VP8LBitWriter bw,
                                         int percentRange, ref int percent)
        {
            int minBits = enc.CrossColorTransformBits;
            int bestBits = PredictorEnc.ColorSpaceTransform(width, height, minBits, quality, enc.Argb, enc.TransformData,
                                                            enc.Pic, percentRange / 2, ref percent);
            bw.PutBits(TransformPresent, 1);
            bw.PutBits(CrossColorTransform, 2);
            bw.PutBits((uint)(bestBits - MinTransformBits), NumTransformBits);
            EncodeImageNoHuffman(bw, enc.TransformData, enc.HashChain, enc.Refs,
                                 LosslessEncDsp.SubSampleSize(width, bestBits), LosslessEncDsp.SubSampleSize(height, bestBits), quality, lowEffort,
                                 enc.Pic, percentRange - percentRange / 2, ref percent);
            return bestBits;
        }

        // ------------------------------------------------------------------ buffers

        /// <summary>AllocateTransformBuffer: argb (W x H), 2 rows of prediction context and the transform data.</summary>
        static void AllocateTransformBuffer(Enc enc, int width, int height)
        {
            ulong imageSize = (ulong)width * (ulong)height;
            ulong argbScratchSize = enc.UsePredict ? (ulong)((width + 1) * 2 + (width * 2 + 4 - 1) / 4) : 0;
            ulong transformDataSize = enc.UsePredict || enc.UseCrossColor
                ? (ulong)LosslessEncDsp.SubSampleSize(width, MinTransformBits) * (ulong)LosslessEncDsp.SubSampleSize(height, MinTransformBits)
                : 0;
            const ulong maxAlignmentInWords = (31 + 4 - 1) / 4;
            ulong memSize = imageSize + maxAlignmentInWords + argbScratchSize + maxAlignmentInWords + transformDataSize;
            if (!enc.HasTransformMem || memSize > enc.TransformMemSize)
            {
                if (memSize > int.MaxValue) throw new WebPEncodeException(WebPEncodeError.OutOfMemory);
                // The argb part may later be used for any image of up to memSize pixels, as in libwebp.
                enc.Argb = new uint[memSize];
                enc.HasTransformMem = true;
                enc.TransformMemSize = memSize;
                enc.ArgbContent = kEncoderNone;
            }
            if (enc.UsePredict && enc.ArgbScratch.Length < 2 * (width + 1))
            {
                enc.ArgbScratch = new uint[2 * (width + 1)];
                enc.MaxDiffs = new byte[2 * width];
            }
            if (enc.TransformData.Length < (long)transformDataSize) enc.TransformData = new uint[transformDataSize];
            enc.CurrentWidth = width;
        }

        static void MakeInputImageCopy(Enc enc)
        {
            WebPPicture picture = enc.Pic;
            int width = picture.Width;
            int height = picture.Height;
            AllocateTransformBuffer(enc, width, height);
            if (enc.ArgbContent == kEncoderARGB) return;
            uint[] src = picture.Argb!;
            for (int y = 0; y < height; ++y) Array.Copy(src, y * picture.ArgbStride, enc.Argb, y * width, width);
            enc.ArgbContent = kEncoderARGB;
        }

        // ------------------------------------------------------------------ palette

        const int ApplyPaletteGreedyMax = 4;
        const int PaletteInvSizeBits = 11;
        const int PaletteInvSize = 1 << PaletteInvSizeBits;

        static uint SearchColorGreedy(uint[] palette, uint color)
        {
            if (color == palette[0]) return 0;
            if (color == palette[1]) return 1;
            if (color == palette[2]) return 2;
            return 3;
        }

        static uint ApplyPaletteHash0(uint color) => (color >> 8) & 0xff;
        static uint ApplyPaletteHash1(uint color) => (uint)((ulong)(color & 0x00ffffffu) * 4222244071UL) >> (32 - PaletteInvSizeBits);
        static uint ApplyPaletteHash2(uint color) => (uint)((ulong)(color & 0x00ffffffu) * ((1UL << 31) - 1)) >> (32 - PaletteInvSizeBits);

        /// <summary>ApplyPalette: remaps src to packed palette indices in dst.</summary>
        static void ApplyPalette(uint[] src, int srcStride, uint[] dst, int dstStride, uint[] palette, int paletteSize,
                                 int width, int height, int xbits)
        {
            var tmpRow = new byte[width];
            // mode: 0..2 hash LUT, 3 sorted search, 4 greedy.
            int mode;
            ushort[]? buffer = null;
            uint[]? idxMap = null, paletteSortedLocal = null;
            if (paletteSize < ApplyPaletteGreedyMax)
            {
                mode = 4;
            }
            else
            {
                buffer = new ushort[PaletteInvSize];
                int i;
                for (i = 0; i < 3; ++i)
                {
                    bool useLUT = true;
                    buffer.AsSpan().Fill(0xffff);
                    for (int j = 0; j < paletteSize; ++j)
                    {
                        uint ind = i == 0 ? ApplyPaletteHash0(palette[j]) : i == 1 ? ApplyPaletteHash1(palette[j]) : ApplyPaletteHash2(palette[j]);
                        if (buffer[ind] != 0xffff)
                        {
                            useLUT = false;
                            break;
                        }
                        buffer[ind] = (ushort)j;
                    }
                    if (useLUT) break;
                }
                mode = i;
                if (mode == 3)
                {
                    idxMap = new uint[MaxPaletteSize];
                    paletteSortedLocal = new uint[MaxPaletteSize];
                    PaletteEnc.PrepareMapToPalette(palette, paletteSize, paletteSortedLocal, idxMap);
                }
            }

            uint prevPix = palette[0];
            uint prevIdx = 0;
            int s = 0, d = 0;
            for (int y = 0; y < height; ++y)
            {
                for (int x = 0; x < width; ++x)
                {
                    uint pix = src[s + x];
                    if (pix != prevPix)
                    {
                        switch (mode)
                        {
                            case 0: prevIdx = buffer![ApplyPaletteHash0(pix)]; break;
                            case 1: prevIdx = buffer![ApplyPaletteHash1(pix)]; break;
                            case 2: prevIdx = buffer![ApplyPaletteHash2(pix)]; break;
                            case 3: prevIdx = idxMap![PaletteEnc.SearchColorNoIdx(paletteSortedLocal!, pix, paletteSize)]; break;
                            default: prevIdx = SearchColorGreedy(palette, pix); break;
                        }
                        prevPix = pix;
                    }
                    tmpRow[x] = (byte)prevIdx;
                }
                LosslessEncDsp.BundleColorMap(tmpRow, 0, width, xbits, dst, d);
                s += srcStride;
                d += dstStride;
            }
        }

        static void MapImageFromPalette(Enc enc)
        {
            WebPPicture pic = enc.Pic;
            int width = pic.Width;
            int height = pic.Height;
            int paletteSize = enc.PaletteSize;
            int xbits;
            if (paletteSize <= 4)
                xbits = paletteSize <= 2 ? 3 : 2;
            else
                xbits = paletteSize <= 16 ? 1 : 0;
            AllocateTransformBuffer(enc, LosslessEncDsp.SubSampleSize(width, xbits), height);
            ApplyPalette(pic.Argb!, pic.ArgbStride, enc.Argb, enc.CurrentWidth, enc.Palette, paletteSize, width, height, xbits);
            enc.ArgbContent = kEncoderPalette;
        }

        static void EncodePalette(VP8LBitWriter bw, bool lowEffort, Enc enc, int percentRange, ref int percent)
        {
            var tmpPalette = new uint[MaxPaletteSize];
            int paletteSize = enc.PaletteSize;
            uint[] palette = enc.Palette;
            int encodedPaletteSize = palette[paletteSize - 1] == 0 && paletteSize > 17 ? paletteSize - 1 : paletteSize;
            bw.PutBits(TransformPresent, 1);
            bw.PutBits(ColorIndexingTransform, 2);
            bw.PutBits((uint)(encodedPaletteSize - 1), 8);
            for (int i = encodedPaletteSize - 1; i >= 1; --i) tmpPalette[i] = LosslessEncDsp.SubPixels(palette[i], palette[i - 1]);
            tmpPalette[0] = palette[0];
            EncodeImageNoHuffman(bw, tmpPalette, enc.HashChain, enc.Refs, encodedPaletteSize, 1, 20, lowEffort, enc.Pic, percentRange, ref percent);
        }

        // ------------------------------------------------------------------ main calls

        static void EncodeStreamHook(WebPEncoderOptions config, WebPPicture picture, VP8LBitWriter bw, Enc enc, CrunchConfig[] crunchConfigs,
                                     int numCrunchConfigs, bool redAndBlueTransformedAlwaysZero)
        {
            int quality = (int)config.Quality;
            bool lowEffort = config.Method == 0;
            int width = picture.Width;
            int height = picture.Height;
            long bytePosition = bw.NumBytes;
            int percent = 2;  // for WebPProgressHook
            long bestSize = long.MaxValue;
            VP8LBitWriter.State bwInit = bw.GetState();
            var bwBest = new VP8LBitWriter(0);
            var testedPalettes = new uint[(int)PaletteSorting.kPaletteSortingNum][];
            for (int i = 0; i < testedPalettes.Length; ++i) testedPalettes[i] = new uint[MaxPaletteSize];
            int numTestedPalettes = 0;

            if (numCrunchConfigs > 1) bwBest.CloneFrom(bw);

            for (int idx = 0; idx < numCrunchConfigs; ++idx)
            {
                int entropyIdx = crunchConfigs[idx].EntropyIdx;
                int remainingPercent = 97 / numCrunchConfigs, percentRange;
                enc.UsePalette = entropyIdx == kPalette || entropyIdx == kPaletteAndSpatial;
                enc.UseSubtractGreen = entropyIdx == kSubGreen || entropyIdx == kSpatialSubGreen;
                enc.UsePredict = entropyIdx == kSpatial || entropyIdx == kSpatialSubGreen || entropyIdx == kPaletteAndSpatial;
                if (lowEffort || enc.UsePalette)
                    enc.UseCrossColor = false;
                else
                    enc.UseCrossColor = redAndBlueTransformedAlwaysZero ? false : enc.UsePredict;
                enc.CacheBits = 0;

                bool useNearLossless = config.NearLossless < 100 && !enc.UsePalette && !enc.UsePredict;
                if (useNearLossless)
                {
                    AllocateTransformBuffer(enc, width, height);
                    if (enc.ArgbContent != kEncoderNearLossless)
                        NearLosslessEnc.Apply(picture.Argb!, picture.ArgbStride, width, height, config.NearLossless, enc.Argb);
                    enc.ArgbContent = kEncoderNearLossless;
                }
                else
                {
                    enc.ArgbContent = kEncoderNone;
                }

                if (enc.UsePalette)
                {
                    PaletteEnc.PaletteSort(crunchConfigs[idx].PaletteSortingType, picture.Argb!, picture.ArgbStride, width, height,
                                           enc.PaletteSorted, enc.PaletteSize, enc.Palette);
                    if (idx == 0 || crunchConfigs[idx].EntropyIdx != crunchConfigs[idx - 1].EntropyIdx) numTestedPalettes = 0;
                    bool isDuplicate = false;
                    for (int p = 0; p < numTestedPalettes; ++p)
                    {
                        if (testedPalettes[p].AsSpan(0, enc.PaletteSize).SequenceEqual(enc.Palette.AsSpan(0, enc.PaletteSize)))
                        {
                            isDuplicate = true;
                            break;
                        }
                    }
                    if (isDuplicate)
                    {
                        picture.ReportProgressOrAbort(percent + remainingPercent, ref percent);
                        continue;
                    }
                    Array.Copy(enc.Palette, testedPalettes[numTestedPalettes], enc.PaletteSize);
                    ++numTestedPalettes;
                    percentRange = remainingPercent / 4;
                    EncodePalette(bw, lowEffort, enc, percentRange, ref percent);
                    remainingPercent -= percentRange;
                    MapImageFromPalette(enc);
                    if (enc.PaletteSize < (1 << MaxColorCacheBits))
                        enc.CacheBits = LosslessEncDsp.BitsLog2Floor((uint)enc.PaletteSize) + 1;
                }

                if (enc.ArgbContent != kEncoderNearLossless && enc.ArgbContent != kEncoderPalette)
                    MakeInputImageCopy(enc);

                if (enc.UseSubtractGreen) ApplySubtractGreen(enc, enc.CurrentWidth, height, bw);
                if (enc.UsePredict)
                {
                    percentRange = remainingPercent / 3;
                    ApplyPredictFilter(enc, enc.CurrentWidth, height, quality, lowEffort, enc.UseSubtractGreen, bw, percentRange, ref percent);
                    remainingPercent -= percentRange;
                }
                if (enc.UseCrossColor)
                {
                    percentRange = remainingPercent / 2;
                    ApplyCrossColorFilter(enc, enc.CurrentWidth, height, quality, lowEffort, bw, percentRange, ref percent);
                    remainingPercent -= percentRange;
                }
                bw.PutBits(0, 1); // No more transforms.

                EncodeImageInternal(bw, enc.Argb, enc.HashChain, enc.Refs, enc.RefsFrom2, enc.CurrentWidth, height, quality, lowEffort,
                                    crunchConfigs[idx], ref enc.CacheBits, enc.HistoBits, bytePosition, picture, remainingPercent, ref percent);

                if (bw.NumBytes < bestSize)
                {
                    bestSize = bw.NumBytes;
                    VP8LBitWriter.Swap(bw, bwBest);
                }
                if (numCrunchConfigs > 1) bw.Reset(bwInit);
            }
            VP8LBitWriter.Swap(bwBest, bw);
        }

        /// <summary>VP8LEncodeStream: encodes picture.Argb (no RIFF, no VP8L header) into bw. Returns false with picture.ErrorCode set.</summary>
        internal static bool EncodeStream(WebPEncoderOptions config, WebPPicture picture, VP8LBitWriter bwMain)
        {
            var enc = new Enc { Config = config, Pic = picture };
            var crunchConfigs = new CrunchConfig[CrunchConfigsMax];
            for (int i = 0; i < crunchConfigs.Length; ++i) crunchConfigs[i] = new CrunchConfig();
            try
            {
                EncoderAnalyze(enc, crunchConfigs, out int numCrunchConfigs, out bool redAndBlueTransformedAlwaysZero);
                EncoderInit(enc);
                EncodeStreamHook(config, picture, bwMain, enc, crunchConfigs, numCrunchConfigs, redAndBlueTransformedAlwaysZero);
            }
            catch (OutOfMemoryException)
            {
                return picture.SetError(WebPEncodeError.OutOfMemory);
            }
            catch (WebPEncodeException e)
            {
                return picture.SetError(e.Error);
            }
            return picture.ErrorCode == WebPEncodeError.Ok;
        }

        static bool HasTransparency(WebPPicture pic)
        {
            uint[] argb = pic.Argb!;
            for (int y = 0; y < pic.Height; ++y)
            {
                int row = y * pic.ArgbStride;
                for (int x = 0; x < pic.Width; ++x)
                {
                    if ((argb[row + x] >> 24) != 0xff) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// VP8LEncodeImage: encodes pic.Argb losslessly (near-lossless too) and writes the whole file
        /// (RIFF + VP8L) into writer. Returns false with pic.ErrorCode set on failure.
        /// </summary>
        public static bool EncodeImage(WebPEncoderOptions config, WebPPicture pic, WebPWriter writer)
        {
            if (pic.Argb == null) return pic.SetError(WebPEncodeError.NullParameter);
            int percent = 0;
            int width = pic.Width;
            int height = pic.Height;
            long initialSize = config.ImageHint == WebPImageHint.Graph ? (long)width * height : (long)width * height * 2;
            VP8LBitWriter bw;
            try
            {
                bw = new VP8LBitWriter(initialSize);
            }
            catch (OutOfMemoryException)
            {
                return pic.SetError(WebPEncodeError.OutOfMemory);
            }

            if (!pic.ReportProgress(1, ref percent)) return pic.SetError(WebPEncodeError.UserAbort);

            // WriteImageSize, WriteRealAlphaAndVersion.
            bw.PutBits((uint)(width - 1), ImageSizeBits);
            bw.PutBits((uint)(height - 1), ImageSizeBits);
            bw.PutBits(HasTransparency(pic) ? 1u : 0u, 1);
            bw.PutBits(0, 3); // VP8L_VERSION

            if (!pic.ReportProgress(2, ref percent)) return pic.SetError(WebPEncodeError.UserAbort);

            if (!EncodeStream(config, pic, bw)) return false;

            if (!pic.ReportProgress(99, ref percent)) return pic.SetError(WebPEncodeError.UserAbort);

            // WriteImage.
            bw.Finish();
            if (bw.Error) return pic.SetError(WebPEncodeError.OutOfMemory);
            long webpllSize = bw.NumBytes;
            long vp8lSize = 1 + webpllSize;
            long pad = vp8lSize & 1;
            long riffSize = 4 + 8 + vp8lSize + pad;
            if (riffSize > uint.MaxValue) return pic.SetError(WebPEncodeError.FileTooBig);
            Span<byte> riff = stackalloc byte[12 + 8 + 1];
            riff[0] = (byte)'R'; riff[1] = (byte)'I'; riff[2] = (byte)'F'; riff[3] = (byte)'F';
            PutLE32(riff, 4, (uint)riffSize);
            riff[8] = (byte)'W'; riff[9] = (byte)'E'; riff[10] = (byte)'B'; riff[11] = (byte)'P';
            riff[12] = (byte)'V'; riff[13] = (byte)'P'; riff[14] = (byte)'8'; riff[15] = (byte)'L';
            PutLE32(riff, 16, (uint)vp8lSize);
            riff[20] = 0x2f; // VP8L_MAGIC_BYTE
            writer.Write(riff);
            writer.Write(bw.Buffer, 0, (int)webpllSize);
            if (pad != 0)
            {
                Span<byte> padByte = stackalloc byte[1];
                padByte[0] = 0;
                writer.Write(padByte);
            }
            if (!pic.ReportProgress(100, ref percent)) return pic.SetError(WebPEncodeError.UserAbort);
            return true;
        }

        static void PutLE32(Span<byte> b, int o, uint v)
        {
            b[o] = (byte)v;
            b[o + 1] = (byte)(v >> 8);
            b[o + 2] = (byte)(v >> 16);
            b[o + 3] = (byte)(v >> 24);
        }
    }
}
