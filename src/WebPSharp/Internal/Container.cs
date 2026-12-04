// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dec/webp_dec.c (ParseHeadersInternal and helpers),
// VP8GetInfo (src/dec/vp8_dec.c) and VP8LGetInfo (src/dec/vp8l_dec.c).

namespace WebPSharp.Internal
{
    internal static class FormatConstants
    {
        public const int TagSize = 4;
        public const int ChunkHeaderSize = 8;
        public const int RiffHeaderSize = 12;
        public const int Vp8xChunkSize = 10;
        public const int AnmfChunkSize = 16;
        public const int AnimChunkSize = 6;
        public const int Vp8FrameHeaderSize = 10;
        public const int Vp8lFrameHeaderSize = 5;
        public const int Vp8lMagicByte = 0x2f;
        public const int Vp8lImageSizeBits = 14;
        public const int Vp8lVersionBits = 3;
        public const uint MaxChunkPayload = ~0u - ChunkHeaderSize - 1;
        public const ulong MaxImageArea = 1UL << 32;
        public const int MaxCanvasSize = 1 << 24;

        // VP8X flags (mux_types.h).
        public const uint AnimationFlag = 0x00000002;
        public const uint XmpFlag = 0x00000004;
        public const uint ExifFlag = 0x00000008;
        public const uint AlphaFlag = 0x00000010;
        public const uint IccpFlag = 0x00000020;

        public static uint FourCC(char a, char b, char c, char d) =>
            (uint)a | (uint)b << 8 | (uint)c << 16 | (uint)d << 24;

        public static readonly uint TagRIFF = FourCC('R', 'I', 'F', 'F');
        public static readonly uint TagWEBP = FourCC('W', 'E', 'B', 'P');
        public static readonly uint TagVP8X = FourCC('V', 'P', '8', 'X');
        public static readonly uint TagVP8 = FourCC('V', 'P', '8', ' ');
        public static readonly uint TagVP8L = FourCC('V', 'P', '8', 'L');
        public static readonly uint TagALPH = FourCC('A', 'L', 'P', 'H');
        public static readonly uint TagANIM = FourCC('A', 'N', 'I', 'M');
        public static readonly uint TagANMF = FourCC('A', 'N', 'M', 'F');
        public static readonly uint TagICCP = FourCC('I', 'C', 'C', 'P');
        public static readonly uint TagEXIF = FourCC('E', 'X', 'I', 'F');
        public static readonly uint TagXMP = FourCC('X', 'M', 'P', ' ');
    }

    /// <summary>Where the image bitstream sits in the file (libwebp's WebPHeaderStructure).</summary>
    internal struct WebPHeaders
    {
        public int Offset;          // start of the VP8/VP8L payload in the data
        public int CompressedSize;  // its size
        public bool IsLossless;
        public int AlphaOffset;     // ALPH payload, or -1
        public int AlphaSize;
        public uint RiffSize;
        public int Width, Height;
        public bool HasAlpha, HasAnimation;
        public WebPCompression Compression;
    }

    internal static class Container
    {
        static uint GetLE32(byte[] d, int o) => (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
        static int GetLE24(byte[] d, int o) => d[o] | d[o + 1] << 8 | d[o + 2] << 16;
        static uint Tag(byte[] d, int o) => GetLE32(d, o);

        public static bool Vp8CheckSignature(byte[] d, int o, int size) =>
            size >= 3 && d[o] == 0x9d && d[o + 1] == 0x01 && d[o + 2] == 0x2a;

        public static bool Vp8GetInfo(byte[] d, int o, int dataSize, long chunkSize, out int width, out int height)
        {
            width = height = 0;
            if (dataSize < FormatConstants.Vp8FrameHeaderSize) return false;
            if (!Vp8CheckSignature(d, o + 3, dataSize - 3)) return false;
            uint bits = (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16);
            bool keyFrame = (bits & 1) == 0;
            int w = ((d[o + 7] << 8) | d[o + 6]) & 0x3fff;
            int h = ((d[o + 9] << 8) | d[o + 8]) & 0x3fff;
            if (!keyFrame) return false;
            if (((bits >> 1) & 7) > 3) return false;    // unknown profile
            if (((bits >> 4) & 1) == 0) return false;   // first frame is invisible
            if ((bits >> 5) >= chunkSize) return false; // inconsistent partition length
            if (w == 0 || h == 0) return false;
            width = w;
            height = h;
            return true;
        }

        public static bool Vp8lCheckSignature(byte[] d, int o, int size) =>
            size >= FormatConstants.Vp8lFrameHeaderSize && d[o] == FormatConstants.Vp8lMagicByte && (d[o + 4] >> 5) == 0;

        public static bool Vp8lGetInfo(byte[] d, int o, int size, out int width, out int height, out bool hasAlpha)
        {
            width = height = 0;
            hasAlpha = false;
            if (size < FormatConstants.Vp8lFrameHeaderSize || !Vp8lCheckSignature(d, o, size)) return false;
            // 8 bits magic, 14 width-1, 14 height-1, 1 alpha, 3 version: all inside the first 5 bytes.
            ulong bits = (ulong)d[o] | (ulong)d[o + 1] << 8 | (ulong)d[o + 2] << 16 | (ulong)d[o + 3] << 24 | (ulong)d[o + 4] << 32;
            if ((bits & 0xff) != FormatConstants.Vp8lMagicByte) return false;
            width = (int)((bits >> 8) & 0x3fff) + 1;
            height = (int)((bits >> 22) & 0x3fff) + 1;
            hasAlpha = ((bits >> 36) & 1) != 0;
            if (((bits >> 37) & 7) != 0) return false;
            return true;
        }

        /// <summary>
        /// Port of ParseHeadersInternal with have_all_data = 1. Data is data[offset..offset+size).
        /// If <paramref name="infoOnly"/>, an animated file returns as soon as its VP8X is read.
        /// </summary>
        public static WebPStatus ParseHeaders(byte[] data, int offset, int size, bool infoOnly, out WebPHeaders h)
        {
            h = default;
            h.AlphaOffset = -1;
            if (data == null || size < FormatConstants.RiffHeaderSize) return WebPStatus.NotEnoughData;

            int pos = offset;
            int remaining = size;
            const bool haveAllData = true;

            // RIFF
            if (Tag(data, pos) == FormatConstants.TagRIFF)
            {
                if (Tag(data, pos + 8) != FormatConstants.TagWEBP) return WebPStatus.BitstreamError;
                uint riffSize = GetLE32(data, pos + 4);
                if (riffSize < FormatConstants.TagSize + FormatConstants.ChunkHeaderSize) return WebPStatus.BitstreamError;
                if (riffSize > FormatConstants.MaxChunkPayload) return WebPStatus.BitstreamError;
                if (haveAllData && riffSize > (uint)(remaining - FormatConstants.ChunkHeaderSize)) return WebPStatus.NotEnoughData;
                h.RiffSize = riffSize;
                pos += FormatConstants.RiffHeaderSize;
                remaining -= FormatConstants.RiffHeaderSize;
            }
            bool foundRiff = h.RiffSize > 0;

            // VP8X
            bool foundVp8x = false;
            int canvasWidth = 0, canvasHeight = 0;
            uint flags = 0;
            if (remaining < FormatConstants.ChunkHeaderSize) return WebPStatus.NotEnoughData;
            if (Tag(data, pos) == FormatConstants.TagVP8X)
            {
                uint chunkSize = GetLE32(data, pos + 4);
                if (chunkSize != FormatConstants.Vp8xChunkSize) return WebPStatus.BitstreamError;
                const int vp8xSize = FormatConstants.ChunkHeaderSize + FormatConstants.Vp8xChunkSize;
                if (remaining < vp8xSize) return WebPStatus.NotEnoughData;
                flags = GetLE32(data, pos + 8);
                canvasWidth = 1 + GetLE24(data, pos + 12);
                canvasHeight = 1 + GetLE24(data, pos + 15);
                if ((ulong)canvasWidth * (ulong)canvasHeight >= FormatConstants.MaxImageArea) return WebPStatus.BitstreamError;
                pos += vp8xSize;
                remaining -= vp8xSize;
                foundVp8x = true;
            }
            bool animationPresent = (flags & FormatConstants.AnimationFlag) != 0;
            if (!foundRiff && foundVp8x) return WebPStatus.BitstreamError;
            h.HasAlpha = (flags & FormatConstants.AlphaFlag) != 0;
            h.HasAnimation = animationPresent;
            h.Compression = WebPCompression.Mixed;
            h.Width = canvasWidth;
            h.Height = canvasHeight;
            // An animation has no top-level bitstream: the demuxer handles its frames.
            if (foundVp8x && animationPresent) return WebPStatus.Ok;

            if (remaining < FormatConstants.TagSize) return WebPStatus.NotEnoughData;

            // Optional chunks (after RIFF + VP8X, or a bare ALPH).
            if ((foundRiff && foundVp8x) || (!foundRiff && !foundVp8x && Tag(data, pos) == FormatConstants.TagALPH))
            {
                ulong totalSize = FormatConstants.TagSize + FormatConstants.ChunkHeaderSize + FormatConstants.Vp8xChunkSize;
                while (true)
                {
                    if (remaining < FormatConstants.ChunkHeaderSize) return WebPStatus.NotEnoughData;
                    uint chunkSize = GetLE32(data, pos + 4);
                    if (chunkSize > FormatConstants.MaxChunkPayload) return WebPStatus.BitstreamError;
                    uint diskChunkSize = (FormatConstants.ChunkHeaderSize + chunkSize + 1) & ~1u;
                    totalSize += diskChunkSize;
                    if (h.RiffSize > 0 && totalSize > h.RiffSize) return WebPStatus.BitstreamError;
                    uint tag = Tag(data, pos);
                    if (tag == FormatConstants.TagVP8 || tag == FormatConstants.TagVP8L) break;
                    if ((uint)remaining < diskChunkSize) return WebPStatus.NotEnoughData;
                    if (tag == FormatConstants.TagALPH)
                    {
                        h.AlphaOffset = pos + FormatConstants.ChunkHeaderSize;
                        h.AlphaSize = (int)chunkSize;
                    }
                    pos += (int)diskChunkSize;
                    remaining -= (int)diskChunkSize;
                }
            }

            // VP8 / VP8L chunk header (or a raw bitstream).
            if (remaining < FormatConstants.ChunkHeaderSize) return WebPStatus.NotEnoughData;
            long compressedSize;
            {
                uint tag = Tag(data, pos);
                bool isVp8 = tag == FormatConstants.TagVP8;
                bool isVp8l = tag == FormatConstants.TagVP8L;
                const uint minimalSize = FormatConstants.TagSize + FormatConstants.ChunkHeaderSize;
                if (isVp8 || isVp8l)
                {
                    uint chunkSize = GetLE32(data, pos + 4);
                    if (h.RiffSize >= minimalSize && chunkSize > h.RiffSize - minimalSize) return WebPStatus.BitstreamError;
                    if (haveAllData && chunkSize > (uint)(remaining - FormatConstants.ChunkHeaderSize)) return WebPStatus.NotEnoughData;
                    compressedSize = chunkSize;
                    pos += FormatConstants.ChunkHeaderSize;
                    remaining -= FormatConstants.ChunkHeaderSize;
                    h.IsLossless = isVp8l;
                }
                else
                {
                    h.IsLossless = Vp8lCheckSignature(data, pos, remaining);
                    compressedSize = remaining;
                }
            }
            if (compressedSize > FormatConstants.MaxChunkPayload) return WebPStatus.BitstreamError;
            if (!animationPresent) h.Compression = h.IsLossless ? WebPCompression.Lossless : WebPCompression.Lossy;

            int imageWidth, imageHeight;
            if (!h.IsLossless)
            {
                if (remaining < FormatConstants.Vp8FrameHeaderSize) return WebPStatus.NotEnoughData;
                if (!Vp8GetInfo(data, pos, remaining, compressedSize, out imageWidth, out imageHeight)) return WebPStatus.BitstreamError;
            }
            else
            {
                if (remaining < FormatConstants.Vp8lFrameHeaderSize) return WebPStatus.NotEnoughData;
                if (!Vp8lGetInfo(data, pos, remaining, out imageWidth, out imageHeight, out bool alpha)) return WebPStatus.BitstreamError;
                h.HasAlpha = alpha; // as libwebp: VP8LGetInfo writes has_alpha over the VP8X flag
            }
            if (foundVp8x && (canvasWidth != imageWidth || canvasHeight != imageHeight)) return WebPStatus.BitstreamError;

            h.Offset = pos;
            h.CompressedSize = (int)compressedSize;
            h.Width = imageWidth;
            h.Height = imageHeight;
            h.HasAlpha |= h.AlphaOffset >= 0;
            return WebPStatus.Ok;
        }
    }
}
