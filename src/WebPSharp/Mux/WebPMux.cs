// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/mux/muxedit.c, muxinternal.c, muxread.c and muxi.h.

using System;
using System.Collections.Generic;
using WebPSharp.Internal;

namespace WebPSharp
{
    /// <summary>
    /// Reads, edits and writes the chunks of a WebP file: metadata (ICC, EXIF, XMP), the image, animation frames and
    /// settings. A port of libwebp's WebPMux: <see cref="Assemble"/> writes byte-for-byte what libwebp (and the
    /// webpmux tool) would. Data passed in is copied. Not thread-safe; one instance per file.
    /// </summary>
    public sealed class WebPMux
    {
        // ------------------------------------------------------------ internal model (muxi.h)

        internal sealed class Chunk
        {
            public uint Tag;
            public byte[] Data;

            public Chunk(uint tag, byte[] data)
            {
                Tag = tag;
                Data = data;
            }
        }

        internal sealed class MuxImage
        {
            public Chunk? Header;  // ANMF
            public Chunk? Alpha;   // ALPH
            public Chunk? Img;     // VP8 / VP8L
            public readonly List<Chunk> Unknown = new List<Chunk>();
            public int Width, Height;
            public bool HasAlpha;  // through ALPH or as part of VP8L
            public bool IsPartial; // only some of the chunks are filled
        }

        enum Idx { Vp8x = 0, Iccp, Anim, Anmf, Alpha, Vp8, Vp8l, Exif, Xmp, Unknown, Nil }

        const uint NilTag = 0;
        const uint UndefinedChunkSize = uint.MaxValue;
        const int MaxPositionOffset = 1 << 24;
        const int MaxDuration = 1 << 24;
        const int MaxLoopCount = 1 << 16;
        const long MaxRiffSize = (long)FormatConstants.MaxChunkPayload + FormatConstants.ChunkHeaderSize;

        static readonly (uint Tag, WebPChunkId Id, uint Size)[] Chunks =
        {
            (FormatConstants.TagVP8X, WebPChunkId.Vp8x, FormatConstants.Vp8xChunkSize),
            (FormatConstants.TagICCP, WebPChunkId.Iccp, UndefinedChunkSize),
            (FormatConstants.TagANIM, WebPChunkId.Anim, FormatConstants.AnimChunkSize),
            (FormatConstants.TagANMF, WebPChunkId.Anmf, FormatConstants.AnmfChunkSize),
            (FormatConstants.TagALPH, WebPChunkId.Alpha, UndefinedChunkSize),
            (FormatConstants.TagVP8, WebPChunkId.Image, UndefinedChunkSize),
            (FormatConstants.TagVP8L, WebPChunkId.Image, UndefinedChunkSize),
            (FormatConstants.TagEXIF, WebPChunkId.Exif, UndefinedChunkSize),
            (FormatConstants.TagXMP, WebPChunkId.Xmp, UndefinedChunkSize),
            (NilTag, WebPChunkId.Unknown, UndefinedChunkSize),
            (NilTag, WebPChunkId.Nil, UndefinedChunkSize),
        };

        readonly List<MuxImage> _images = new List<MuxImage>();
        readonly List<Chunk> _iccp = new List<Chunk>();
        readonly List<Chunk> _exif = new List<Chunk>();
        readonly List<Chunk> _xmp = new List<Chunk>();
        readonly List<Chunk> _anim = new List<Chunk>();
        readonly List<Chunk> _vp8x = new List<Chunk>();
        readonly List<Chunk> _unknown = new List<Chunk>();
        int _canvasWidth, _canvasHeight;

        /// <summary>An empty mux (WebPMuxNew): add an image or frames, then <see cref="Assemble"/>.</summary>
        public WebPMux() { }

        // ------------------------------------------------------------ helpers (muxinternal.c)

        static uint GetLE32(byte[] d, int o) => (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
        static int GetLE24(byte[] d, int o) => d[o] | d[o + 1] << 8 | d[o + 2] << 16;
        static int GetLE16(byte[] d, int o) => d[o] | d[o + 1] << 8;
        static void PutLE32(byte[] d, int o, uint v) { d[o] = (byte)v; d[o + 1] = (byte)(v >> 8); d[o + 2] = (byte)(v >> 16); d[o + 3] = (byte)(v >> 24); }
        static void PutLE24(byte[] d, int o, int v) { d[o] = (byte)v; d[o + 1] = (byte)(v >> 8); d[o + 2] = (byte)(v >> 16); }
        static void PutLE16(byte[] d, int o, int v) { d[o] = (byte)v; d[o + 1] = (byte)(v >> 8); }

        static long MuxAddRiffSize(long size, long addedSize)
        {
            if (size > MaxRiffSize || addedSize > MaxRiffSize - size) return MaxRiffSize + 1;
            return size + addedSize;
        }

        static long SizeWithPadding(long chunkSize) => FormatConstants.ChunkHeaderSize + ((chunkSize + 1) & ~1L);
        static long ChunkDiskSize(Chunk chunk) => SizeWithPadding(chunk.Data.Length);

        static Idx ChunkGetIndexFromTag(uint tag)
        {
            for (int i = 0; Chunks[i].Tag != NilTag; i++)
            {
                if (tag == Chunks[i].Tag) return (Idx)i;
            }
            return Idx.Unknown;
        }

        static WebPChunkId ChunkGetIdFromTag(uint tag)
        {
            for (int i = 0; Chunks[i].Tag != NilTag; i++)
            {
                if (tag == Chunks[i].Tag) return Chunks[i].Id;
            }
            return WebPChunkId.Unknown;
        }

        static Idx ChunkGetIndexFromId(WebPChunkId id)
        {
            for (int i = 0; Chunks[i].Id != WebPChunkId.Nil; i++)
            {
                if (id == Chunks[i].Id) return (Idx)i;
            }
            return Idx.Nil;
        }

        static uint TagFromFourCC(string fourcc)
        {
            if (fourcc == null) throw new ArgumentNullException(nameof(fourcc));
            if (fourcc.Length != 4) throw new ArgumentException("A chunk name is 4 characters, e.g. \"ICCP\", \"EXIF\" or \"XMP \".", nameof(fourcc));
            foreach (char c in fourcc)
                if (c > 0xff) throw new ArgumentException("A chunk name is 4 ASCII characters.", nameof(fourcc));
            return FormatConstants.FourCC(fourcc[0], fourcc[1], fourcc[2], fourcc[3]);
        }

        static bool IsWpi(WebPChunkId id) => id == WebPChunkId.Anmf || id == WebPChunkId.Alpha || id == WebPChunkId.Image;

        static long ChunkListDiskSize(List<Chunk> list)
        {
            long size = 0;
            foreach (Chunk c in list) size = MuxAddRiffSize(size, ChunkDiskSize(c));
            return size;
        }

        static int ChunkEmit(Chunk chunk, byte[] dst, int pos)
        {
            int chunkSize = chunk.Data.Length;
            PutLE32(dst, pos, chunk.Tag);
            PutLE32(dst, pos + FormatConstants.TagSize, (uint)chunkSize);
            Buffer.BlockCopy(chunk.Data, 0, dst, pos + FormatConstants.ChunkHeaderSize, chunkSize);
            if ((chunkSize & 1) != 0) dst[pos + FormatConstants.ChunkHeaderSize + chunkSize] = 0; // padding
            return pos + (int)ChunkDiskSize(chunk);
        }

        static int ChunkListEmit(List<Chunk> list, byte[] dst, int pos)
        {
            foreach (Chunk c in list) pos = ChunkEmit(c, dst, pos);
            return pos;
        }

        static long MuxImageDiskSize(MuxImage wpi)
        {
            long size = 0;
            if (wpi.Header != null) size = MuxAddRiffSize(size, ChunkDiskSize(wpi.Header));
            if (wpi.Alpha != null) size = MuxAddRiffSize(size, ChunkDiskSize(wpi.Alpha));
            if (wpi.Img != null) size = MuxAddRiffSize(size, ChunkDiskSize(wpi.Img));
            if (wpi.Unknown.Count > 0) size = MuxAddRiffSize(size, ChunkListDiskSize(wpi.Unknown));
            return size;
        }

        // ANMF: its size field covers the frame's sub-chunks too.
        static int ChunkEmitSpecial(Chunk header, long totalSize, byte[] dst, int pos)
        {
            int headerSize = header.Data.Length;
            long offsetToNext = totalSize - FormatConstants.ChunkHeaderSize;
            PutLE32(dst, pos, header.Tag);
            PutLE32(dst, pos + FormatConstants.TagSize, (uint)offsetToNext);
            Buffer.BlockCopy(header.Data, 0, dst, pos + FormatConstants.ChunkHeaderSize, headerSize);
            if ((headerSize & 1) != 0) dst[pos + FormatConstants.ChunkHeaderSize + headerSize] = 0;
            return pos + (int)ChunkDiskSize(header);
        }

        static int MuxImageEmit(MuxImage wpi, byte[] dst, int pos)
        {
            if (wpi.Header != null) pos = ChunkEmitSpecial(wpi.Header, MuxImageDiskSize(wpi), dst, pos);
            if (wpi.Alpha != null) pos = ChunkEmit(wpi.Alpha, dst, pos);
            if (wpi.Img != null) pos = ChunkEmit(wpi.Img, dst, pos);
            if (wpi.Unknown.Count > 0) pos = ChunkListEmit(wpi.Unknown, dst, pos);
            return pos;
        }

        static int MuxEmitRiffHeader(byte[] data, long size)
        {
            PutLE32(data, 0, FormatConstants.TagRIFF);
            PutLE32(data, FormatConstants.TagSize, (uint)size - FormatConstants.ChunkHeaderSize);
            PutLE32(data, FormatConstants.TagSize + 4, FormatConstants.TagWEBP);
            return FormatConstants.RiffHeaderSize;
        }

        List<Chunk> MuxGetChunkListFromId(WebPChunkId id) => id switch
        {
            WebPChunkId.Vp8x => _vp8x,
            WebPChunkId.Iccp => _iccp,
            WebPChunkId.Anim => _anim,
            WebPChunkId.Exif => _exif,
            WebPChunkId.Xmp => _xmp,
            _ => _unknown,
        };

        static bool MuxHasAlpha(List<MuxImage> images)
        {
            foreach (MuxImage wpi in images)
                if (wpi.HasAlpha) return true;
            return false;
        }

        static Chunk? GetChunkFromId(MuxImage wpi, WebPChunkId id) => id switch
        {
            WebPChunkId.Anmf => wpi.Header,
            WebPChunkId.Alpha => wpi.Alpha,
            WebPChunkId.Image => wpi.Img,
            _ => null,
        };

        static int MuxImageCount(List<MuxImage> images, WebPChunkId id)
        {
            int count = 0;
            foreach (MuxImage current in images)
            {
                if (id == WebPChunkId.Nil)
                {
                    count++; // count all images
                }
                else
                {
                    Chunk? c = GetChunkFromId(current, id);
                    if (c != null && ChunkGetIdFromTag(c.Tag) == id) count++;
                }
            }
            return count;
        }

        // SearchImageToGetOrDelete: nth = 0 means the last; returns the list index or -1.
        static int SearchImage(List<MuxImage> images, int nth)
        {
            if (nth == 0)
            {
                nth = images.Count;
                if (nth == 0) return -1;
            }
            return nth >= 1 && nth <= images.Count ? nth - 1 : -1;
        }

        // ChunkSearchList with nth: the nth chunk (1-based) with this tag; nth = 0 means the last.
        static Chunk? ChunkSearchList(List<Chunk> list, int nth, uint tag)
        {
            Chunk? found = null;
            int count = 0;
            foreach (Chunk c in list)
            {
                if (c.Tag != tag) continue;
                found = c;
                count++;
                if (nth > 0 && count == nth) return c;
            }
            return nth == 0 ? found : null;
        }

        static int CountChunks(List<Chunk> list, uint tag)
        {
            int count = 0;
            foreach (Chunk c in list)
                if (tag == NilTag || c.Tag == tag) count++;
            return count;
        }

        static bool MuxImageFinalize(MuxImage wpi)
        {
            byte[] image = wpi.Img!.Data;
            bool isLossless = wpi.Img.Tag == FormatConstants.TagVP8L;
            int w, h;
            bool vp8lHasAlpha = false;
            bool ok = isLossless
                ? Container.Vp8lGetInfo(image, 0, image.Length, out w, out h, out vp8lHasAlpha)
                : Container.Vp8GetInfo(image, 0, image.Length, image.Length, out w, out h);
            if (ok)
            {
                if (isLossless && wpi.Alpha != null) wpi.Alpha = null; // VP8L has its own alpha
                wpi.Width = w;
                wpi.Height = h;
                wpi.HasAlpha = vp8lHasAlpha || wpi.Alpha != null;
            }
            return ok;
        }

        // ChunkVerifyAndAssign: the chunk at data[pos..pos+dataSize), checked against riffSize.
        static WebPMuxError ChunkVerifyAndAssign(byte[] data, int pos, long dataSize, long riffSize, out Chunk? chunk)
        {
            chunk = null;
            if (dataSize < FormatConstants.ChunkHeaderSize) return WebPMuxError.NotEnoughData;
            uint chunkSize = GetLE32(data, pos + FormatConstants.TagSize);
            if (chunkSize > FormatConstants.MaxChunkPayload) return WebPMuxError.BadData;
            long chunkDiskSize = SizeWithPadding(chunkSize);
            if (chunkDiskSize > riffSize) return WebPMuxError.BadData;
            if (chunkDiskSize > dataSize) return WebPMuxError.NotEnoughData;
            byte[] payload = new byte[chunkSize];
            Buffer.BlockCopy(data, pos + FormatConstants.ChunkHeaderSize, payload, 0, (int)chunkSize);
            chunk = new Chunk(GetLE32(data, pos), payload);
            return WebPMuxError.Ok;
        }

        // ------------------------------------------------------------ reading (muxread.c)

        /// <summary>Parses a complete WebP file (WebPMuxCreate). The data is copied.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
        /// <exception cref="WebPMuxException">The data isn't a valid WebP file (BadData).</exception>
        public static WebPMux Create(byte[] data) => Create(data, 0, data?.Length ?? 0);

        /// <inheritdoc cref="Create(byte[])"/>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/>/<paramref name="count"/> are outside <paramref name="data"/>.</exception>
        public static WebPMux Create(byte[] data, int offset, int count)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (offset < 0 || count < 0 || offset > data.Length - count) throw new ArgumentOutOfRangeException(nameof(offset));
            WebPMux? mux = CreateInternal(data, offset, count);
            if (mux == null) throw new WebPMuxException(WebPMuxError.BadData);
            return mux;
        }

        /// <summary>As <see cref="Create(byte[])"/>, returning false instead of throwing (null data gives false too).</summary>
        public static bool TryCreate(byte[] data, out WebPMux? mux)
        {
            mux = data == null ? null : CreateInternal(data, 0, data.Length);
            return mux != null;
        }

        static WebPMux? CreateInternal(byte[] input, int offset, int count)
        {
            // Work on a copy that starts at 0, so offsets below are libwebp's.
            byte[] data = input;
            if (offset != 0 || count != input.Length)
            {
                data = new byte[count];
                Buffer.BlockCopy(input, offset, data, 0, count);
            }
            long size = count;
            if (size < FormatConstants.RiffHeaderSize + FormatConstants.ChunkHeaderSize) return null;
            if (GetLE32(data, 0) != FormatConstants.TagRIFF || GetLE32(data, FormatConstants.ChunkHeaderSize) != FormatConstants.TagWEBP)
                return null;

            var mux = new WebPMux();
            uint tag = GetLE32(data, FormatConstants.RiffHeaderSize);
            if (tag != FormatConstants.TagVP8 && tag != FormatConstants.TagVP8L && tag != FormatConstants.TagVP8X)
                return null; // first chunk must be VP8, VP8L or VP8X

            long riffSize = GetLE32(data, FormatConstants.TagSize);
            if (riffSize > FormatConstants.MaxChunkPayload) return null;
            riffSize = SizeWithPadding(riffSize);
            if (riffSize < FormatConstants.RiffHeaderSize) return null;
            if (riffSize > size) return null;
            if (size > riffSize) size = riffSize;

            long end = size;
            int pos = FormatConstants.RiffHeaderSize;
            size -= FormatConstants.RiffHeaderSize;

            var wpi = new MuxImage();
            while (pos != end)
            {
                if (ChunkVerifyAndAssign(data, pos, size, riffSize, out Chunk? chunk) != WebPMuxError.Ok) return null;
                long dataSize = ChunkDiskSize(chunk!);
                WebPChunkId id = ChunkGetIdFromTag(chunk!.Tag);
                switch (id)
                {
                    case WebPChunkId.Alpha:
                        if (wpi.Alpha != null) return null; // consecutive ALPH chunks
                        wpi.Alpha = chunk;
                        wpi.IsPartial = true; // waiting for a VP8 chunk
                        break;
                    case WebPChunkId.Image:
                        if (wpi.Img != null) return null;
                        wpi.Img = chunk;
                        if (!MuxImageFinalize(wpi)) return null;
                        wpi.IsPartial = false;
                        mux._images.Add(wpi);
                        wpi = new MuxImage();
                        break;
                    case WebPChunkId.Anmf:
                        if (wpi.IsPartial) return null; // previous image still incomplete
                        if (!MuxImageParse(chunk, wpi)) return null;
                        mux._images.Add(wpi);
                        wpi = new MuxImage();
                        break;
                    default: // a non-image chunk
                        if (wpi.IsPartial) return null; // a non-image chunk between ALPH and VP8
                        mux.MuxGetChunkListFromId(id).Add(chunk);
                        if (id == WebPChunkId.Vp8x)
                        {
                            if (chunk.Data.Length < FormatConstants.Vp8xChunkSize) return null;
                            mux._canvasWidth = GetLE24(data, pos + 12) + 1;
                            mux._canvasHeight = GetLE24(data, pos + 15) + 1;
                        }
                        break;
                }
                pos += (int)dataSize;
                size -= dataSize;
            }
            if (wpi.IsPartial) return null;
            if (mux.MuxValidate() != WebPMuxError.Ok) return null;
            return mux;
        }

        // MuxImageParse: the sub-chunks of an ANMF chunk.
        static bool MuxImageParse(Chunk chunk, MuxImage wpi)
        {
            byte[] bytes = chunk.Data;
            long size = bytes.Length;
            int pos = 0;
            const int hdrSize = FormatConstants.AnmfChunkSize;
            if (size < hdrSize) return false;
            byte[] header = new byte[hdrSize];
            Buffer.BlockCopy(bytes, 0, header, 0, hdrSize);
            wpi.Header = new Chunk(chunk.Tag, header);
            wpi.IsPartial = true; // waiting for ALPH and/or VP8/VP8L chunks

            // Rest of the chunk: sub-chunks. (ChunkDiskSize(header) - CHUNK_HEADER_SIZE = 16.)
            long subchunkSize = ChunkDiskSize(wpi.Header) - FormatConstants.ChunkHeaderSize;
            pos += (int)subchunkSize;
            size -= subchunkSize;
            while (pos != bytes.Length)
            {
                if (ChunkVerifyAndAssign(bytes, pos, size, size, out Chunk? sub) != WebPMuxError.Ok) return false;
                switch (ChunkGetIdFromTag(sub!.Tag))
                {
                    case WebPChunkId.Alpha:
                        if (wpi.Alpha != null) return false;
                        wpi.Alpha = sub;
                        wpi.IsPartial = true;
                        break;
                    case WebPChunkId.Image:
                        if (wpi.Img != null) return false; // only one image chunk
                        wpi.Img = sub;
                        if (!MuxImageFinalize(wpi)) return false;
                        wpi.IsPartial = false;
                        break;
                    case WebPChunkId.Unknown:
                        if (wpi.IsPartial) return false; // unknown chunk before the image
                        wpi.Unknown.Add(sub);
                        break;
                    default:
                        return false;
                }
                subchunkSize = ChunkDiskSize(sub);
                pos += (int)subchunkSize;
                size -= subchunkSize;
            }
            return !wpi.IsPartial;
        }

        WebPMuxError ValidateForSingleImage()
        {
            int numImages = MuxImageCount(_images, WebPChunkId.Image);
            int numFrames = MuxImageCount(_images, WebPChunkId.Anmf);
            if (numImages == 0) return WebPMuxError.NotFound;
            if (numImages == 1 && numFrames == 0) return WebPMuxError.Ok;
            return WebPMuxError.InvalidArgument;
        }

        WebPMuxError MuxGetCanvasInfo(out int width, out int height, out uint flags)
        {
            int w, h;
            uint f = 0;
            width = height = 0;
            flags = 0;
            Chunk? vp8x = ChunkSearchList(_vp8x, 1, FormatConstants.TagVP8X);
            if (vp8x != null)
            {
                if (vp8x.Data.Length < FormatConstants.Vp8xChunkSize) return WebPMuxError.BadData;
                f = GetLE32(vp8x.Data, 0);
                w = GetLE24(vp8x.Data, 4) + 1;
                h = GetLE24(vp8x.Data, 7) + 1;
            }
            else
            {
                MuxImage? wpi = _images.Count > 0 ? _images[0] : null;
                w = _canvasWidth;
                h = _canvasHeight;
                if (w == 0 && h == 0 && ValidateForSingleImage() == WebPMuxError.Ok)
                {
                    w = wpi!.Width;
                    h = wpi.Height;
                }
                if (wpi != null && wpi.HasAlpha) f |= FormatConstants.AlphaFlag;
            }
            if ((ulong)(uint)w * (ulong)(uint)h >= FormatConstants.MaxImageArea) return WebPMuxError.BadData;
            width = w;
            height = h;
            flags = f;
            return WebPMuxError.Ok;
        }

        /// <summary>Canvas size: from VP8X, else the set canvas size, else the single image's size (0 x 0 if there is none).</summary>
        /// <exception cref="WebPMuxException">The VP8X chunk is invalid (BadData).</exception>
        public (int Width, int Height) GetCanvasSize()
        {
            WebPMuxError err = MuxGetCanvasInfo(out int w, out int h, out _);
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);
            return (w, h);
        }

        /// <summary>The VP8X feature flags (or, without VP8X, Alpha if the image has alpha).</summary>
        /// <exception cref="WebPMuxException">The VP8X chunk is invalid (BadData).</exception>
        public WebPFeatureFlags GetFeatures()
        {
            WebPMuxError err = MuxGetCanvasInfo(out _, out _, out uint flags);
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);
            return (WebPFeatureFlags)flags;
        }

        // MuxGetSynthesizedSize + SynthesizeBitstream: a frame as a standalone .webp.
        static byte[] SynthesizeBitstream(MuxImage wpi)
        {
            if (wpi.Img == null) throw new WebPMuxException(WebPMuxError.BadData);
            bool needVp8x = wpi.Alpha != null;
            long totalSize = MuxAddRiffSize(FormatConstants.RiffHeaderSize, needVp8x ? FormatConstants.ChunkHeaderSize + FormatConstants.Vp8xChunkSize : 0);
            if (needVp8x) totalSize = MuxAddRiffSize(totalSize, ChunkDiskSize(wpi.Alpha!));
            totalSize = MuxAddRiffSize(totalSize, ChunkDiskSize(wpi.Img));
            if (totalSize > MaxRiffSize || totalSize > int.MaxValue) throw new WebPMuxException(WebPMuxError.BadData);

            byte[] data = new byte[totalSize];
            int pos = MuxEmitRiffHeader(data, totalSize);
            if (wpi.Alpha != null)
            {
                // VP8X with ALPHA_FLAG, then ALPH.
                PutLE32(data, pos, FormatConstants.TagVP8X);
                PutLE32(data, pos + FormatConstants.TagSize, FormatConstants.Vp8xChunkSize);
                PutLE32(data, pos + FormatConstants.ChunkHeaderSize, FormatConstants.AlphaFlag);
                PutLE24(data, pos + FormatConstants.ChunkHeaderSize + 4, wpi.Width - 1);
                PutLE24(data, pos + FormatConstants.ChunkHeaderSize + 7, wpi.Height - 1);
                pos += FormatConstants.ChunkHeaderSize + FormatConstants.Vp8xChunkSize;
                pos = ChunkEmit(wpi.Alpha, data, pos);
            }
            ChunkEmit(wpi.Img, data, pos);
            return data;
        }

        /// <summary>
        /// The payload of a non-image chunk ("ICCP", "EXIF", "XMP ", "ANIM", "VP8X" or any unknown one), or null if
        /// there is none (WebPMuxGetChunk). The array is a copy.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="fourcc"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="fourcc"/> isn't 4 characters, or names an image chunk ("ANMF", "ALPH", "VP8 ", "VP8L"): read those with <see cref="GetFrame"/>.</exception>
        public byte[]? GetChunk(string fourcc)
        {
            uint tag = TagFromFourCC(fourcc);
            Idx idx = ChunkGetIndexFromTag(tag);
            if (IsWpi(Chunks[(int)idx].Id)) throw new ArgumentException("Image chunks are read with GetFrame.", nameof(fourcc));
            Chunk? chunk = idx != Idx.Unknown
                ? ChunkSearchList(MuxGetChunkListFromId(Chunks[(int)idx].Id), 1, Chunks[(int)idx].Tag)
                : ChunkSearchList(_unknown, 1, tag);
            return chunk == null ? null : (byte[])chunk.Data.Clone();
        }

        /// <summary>
        /// The nth image or frame (1-based; 0 = the last), as a standalone .webp in <see cref="WebPMuxFrame.Bitstream"/>
        /// (WebPMuxGetFrame).
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">There's no such frame (libwebp's NotFound).</exception>
        /// <exception cref="WebPMuxException">The frame's data is invalid (BadData).</exception>
        public WebPMuxFrame GetFrame(int nth)
        {
            int i = nth < 0 ? -1 : SearchImage(_images, nth); // nth is a uint32_t in libwebp
            if (i < 0) throw new ArgumentOutOfRangeException(nameof(nth), nth, $"There is no frame {nth}: the mux has {_images.Count}.");
            MuxImage wpi = _images[i];
            var frame = new WebPMuxFrame();
            if (wpi.Header == null)
            {
                // MuxGetImageInternal
                frame.XOffset = 0;
                frame.YOffset = 0;
                frame.Duration = 1;
                frame.Dispose = WebPAnimationDispose.None;
                frame.Blend = WebPAnimationBlend.Blend;
                frame.Id = ChunkGetIdFromTag(wpi.Img!.Tag);
            }
            else
            {
                // MuxGetFrameInternal
                if (wpi.Header.Tag != FormatConstants.TagANMF) throw new WebPMuxException(WebPMuxError.BadData);
                byte[] bytes = wpi.Header.Data;
                if (bytes.Length < Chunks[(int)Idx.Anmf].Size) throw new WebPMuxException(WebPMuxError.BadData);
                frame.XOffset = 2 * GetLE24(bytes, 0);
                frame.YOffset = 2 * GetLE24(bytes, 3);
                int bits = bytes[15];
                frame.Duration = GetLE24(bytes, 12);
                frame.Dispose = (bits & 1) != 0 ? WebPAnimationDispose.Background : WebPAnimationDispose.None;
                frame.Blend = (bits & 2) != 0 ? WebPAnimationBlend.NoBlend : WebPAnimationBlend.Blend;
                frame.Id = ChunkGetIdFromTag(wpi.Header.Tag);
            }
            frame.Bitstream = SynthesizeBitstream(wpi);
            return frame;
        }

        /// <summary>The ANIM settings, or null if there's no ANIM chunk (WebPMuxGetAnimationParams).</summary>
        /// <exception cref="WebPMuxException">The ANIM chunk is too short (BadData).</exception>
        public WebPMuxAnimParams? GetAnimationParams()
        {
            Chunk? anim = ChunkSearchList(_anim, 1, FormatConstants.TagANIM);
            if (anim == null) return null;
            if (anim.Data.Length < Chunks[(int)Idx.Anim].Size) throw new WebPMuxException(WebPMuxError.BadData);
            return new WebPMuxAnimParams(GetLE32(anim.Data, 0), GetLE16(anim.Data, 4));
        }

        /// <summary>
        /// How many chunks of a kind there are (WebPMuxNumChunks). Image, Alpha and Anmf count the images that have one;
        /// Unknown counts the unknown chunks.
        /// </summary>
        public int NumChunks(WebPChunkId id)
        {
            if (IsWpi(id)) return MuxImageCount(_images, id);
            Idx idx = ChunkGetIndexFromId(id);
            return CountChunks(MuxGetChunkListFromId(id), Chunks[(int)idx].Tag);
        }

        // ------------------------------------------------------------ editing (muxedit.c)

        static bool DeleteChunks(List<Chunk> list, uint tag)
        {
            return list.RemoveAll(c => c.Tag == tag) > 0;
        }

        WebPMuxError MuxDeleteAllNamedData(uint tag)
        {
            WebPChunkId id = ChunkGetIdFromTag(tag);
            if (IsWpi(id)) return WebPMuxError.InvalidArgument;
            return DeleteChunks(MuxGetChunkListFromId(id), tag) ? WebPMuxError.Ok : WebPMuxError.NotFound;
        }

        // MuxSet: replaces all chunks with this tag by one holding a copy of data.
        WebPMuxError MuxSet(uint tag, byte[] data)
        {
            Idx idx = ChunkGetIndexFromTag(tag);
            if (IsWpi(Chunks[(int)idx].Id)) return WebPMuxError.InvalidArgument;
            List<Chunk>? list = idx switch
            {
                Idx.Vp8x => _vp8x,
                Idx.Iccp => _iccp,
                Idx.Anim => _anim,
                Idx.Exif => _exif,
                Idx.Xmp => _xmp,
                Idx.Unknown => _unknown,
                _ => null,
            };
            if (list == null) return WebPMuxError.NotFound;
            DeleteChunks(list, tag);
            list.Add(new Chunk(tag, data));
            return WebPMuxError.Ok;
        }

        /// <summary>
        /// Sets a non-image chunk ("ICCP", "EXIF", "XMP " or an unknown one), replacing any with the same name
        /// (WebPMuxSetChunk). The data is copied.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="fourcc"/> or <paramref name="data"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="fourcc"/> isn't 4 characters or names an image chunk, or <paramref name="data"/> is too big for a chunk.</exception>
        public void SetChunk(string fourcc, byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if ((uint)data.Length > FormatConstants.MaxChunkPayload) throw new ArgumentException("The data is too big for a chunk.", nameof(data));
            WebPMuxError err = MuxSet(TagFromFourCC(fourcc), (byte[])data.Clone());
            if (err == WebPMuxError.InvalidArgument) throw new ArgumentException("Image chunks are set with SetImage or PushFrame.", nameof(fourcc));
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);
        }

        /// <summary>Deletes every chunk with this name (WebPMuxDeleteChunk). False if there was none.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="fourcc"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="fourcc"/> isn't 4 characters or names an image chunk (delete those with <see cref="DeleteFrame"/>).</exception>
        public bool DeleteChunk(string fourcc)
        {
            WebPMuxError err = MuxDeleteAllNamedData(TagFromFourCC(fourcc));
            if (err == WebPMuxError.NotFound) return false;
            if (err == WebPMuxError.InvalidArgument) throw new ArgumentException("Image chunks are deleted with DeleteFrame.", nameof(fourcc));
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);
            return true;
        }

        // GetImageData: a raw VP8/VP8L bitstream, or the first image of a .webp file.
        static WebPMuxError GetImageData(byte[] bitstream, out byte[] image, out byte[]? alpha, out bool isLossless)
        {
            alpha = null;
            if (bitstream.Length < FormatConstants.TagSize || GetLE32(bitstream, 0) != FormatConstants.TagRIFF)
            {
                image = bitstream;
            }
            else
            {
                WebPMux? mux = CreateInternal(bitstream, 0, bitstream.Length);
                if (mux == null)
                {
                    image = Array.Empty<byte>();
                    isLossless = false;
                    return WebPMuxError.BadData;
                }
                MuxImage wpi = mux._images[0];
                image = wpi.Img!.Data;
                if (wpi.Alpha != null) alpha = wpi.Alpha.Data;
            }
            isLossless = Container.Vp8lCheckSignature(image, 0, image.Length);
            return WebPMuxError.Ok;
        }

        static WebPMuxError SetAlphaAndImageChunks(byte[] bitstream, MuxImage wpi)
        {
            WebPMuxError err = GetImageData(bitstream, out byte[] image, out byte[]? alpha, out bool isLossless);
            if (err != WebPMuxError.Ok) return err;
            uint imageTag = isLossless ? FormatConstants.TagVP8L : FormatConstants.TagVP8;
            if (alpha != null) wpi.Alpha = new Chunk(FormatConstants.TagALPH, (byte[])alpha.Clone());
            wpi.Img = new Chunk(imageTag, ReferenceEquals(image, bitstream) ? (byte[])image.Clone() : image);
            // libwebp says INVALID_ARGUMENT: the argument is image data whose header can't be read.
            return MuxImageFinalize(wpi) ? WebPMuxError.Ok : WebPMuxError.BadData;
        }

        /// <summary>
        /// Sets the (non-animated) image, replacing any images or frames (WebPMuxSetImage). <paramref name="bitstream"/>
        /// is a raw VP8/VP8L bitstream or a .webp file (whose first image is used, with its alpha).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="bitstream"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="bitstream"/> is too big for a chunk.</exception>
        /// <exception cref="WebPMuxException"><paramref name="bitstream"/> isn't a readable image (BadData).</exception>
        public void SetImage(byte[] bitstream)
        {
            if (bitstream == null) throw new ArgumentNullException(nameof(bitstream));
            if ((uint)bitstream.Length > FormatConstants.MaxChunkPayload) throw new ArgumentException("The bitstream is too big for a chunk.", nameof(bitstream));
            var wpi = new MuxImage();
            WebPMuxError err = SetAlphaAndImageChunks(bitstream, wpi);
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);
            _images.Clear();
            _images.Add(wpi);
        }

        /// <summary>
        /// Adds an animation frame at the end (WebPMuxPushFrame). Offsets are snapped down to even.
        /// <see cref="WebPMuxFrame.Id"/> must be <see cref="WebPChunkId.Anmf"/>, and a mux holding a still image can't take frames.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="frame"/> or its Bitstream is null.</exception>
        /// <exception cref="ArgumentException">The frame's Id isn't Anmf, its bitstream is too big for a chunk, or its offsets, duration or dispose are out of range.</exception>
        /// <exception cref="InvalidOperationException">The mux holds a still image (<see cref="SetImage"/>).</exception>
        /// <exception cref="WebPMuxException">The frame's bitstream isn't a readable image (BadData).</exception>
        public void PushFrame(WebPMuxFrame frame)
        {
            if (frame == null) throw new ArgumentNullException(nameof(frame));
            if (frame.Id != WebPChunkId.Anmf) throw new ArgumentException("A frame's Id must be Anmf.", nameof(frame));
            if (frame.Bitstream == null) throw new ArgumentNullException(nameof(frame), "The frame has no Bitstream.");
            if ((uint)frame.Bitstream.Length > FormatConstants.MaxChunkPayload) throw new ArgumentException("The frame's bitstream is too big for a chunk.", nameof(frame));
            int x = frame.XOffset & ~1, y = frame.YOffset & ~1; // snap offsets to even
            int dispose = (int)frame.Dispose;
            if (x < 0 || x >= MaxPositionOffset || y < 0 || y >= MaxPositionOffset ||
                frame.Duration < 0 || frame.Duration >= MaxDuration || dispose != (dispose & 1))
                throw new ArgumentException("The frame's offsets (0 to 2^25 - 1), duration (0 to 2^24 - 1 ms) or dispose are out of range.", nameof(frame));
            if (_images.Count > 0)
            {
                MuxImage image = _images[0];
                WebPChunkId imageId = image.Header != null ? ChunkGetIdFromTag(image.Header.Tag) : WebPChunkId.Image;
                if (imageId != frame.Id) throw new InvalidOperationException("The mux holds a still image: it can't take animation frames."); // conflicting frame types
            }
            var wpi = new MuxImage();
            WebPMuxError err = SetAlphaAndImageChunks(frame.Bitstream, wpi);
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);

            // CreateFrameData
            byte[] frameBytes = new byte[FormatConstants.AnmfChunkSize];
            PutLE24(frameBytes, 0, x / 2);
            PutLE24(frameBytes, 3, y / 2);
            PutLE24(frameBytes, 6, wpi.Width - 1);
            PutLE24(frameBytes, 9, wpi.Height - 1);
            PutLE24(frameBytes, 12, frame.Duration);
            frameBytes[15] = (byte)((frame.Blend == WebPAnimationBlend.NoBlend ? 2 : 0) |
                                    (frame.Dispose == WebPAnimationDispose.Background ? 1 : 0));
            wpi.Header = new Chunk(FormatConstants.TagANMF, frameBytes);
            _images.Add(wpi);
        }

        /// <summary>Deletes the nth image or frame (1-based; 0 = the last). False if there's no such frame.</summary>
        public bool DeleteFrame(int nth)
        {
            int i = nth < 0 ? -1 : SearchImage(_images, nth);
            if (i < 0) return false;
            _images.RemoveAt(i);
            return true;
        }

        /// <summary>Sets the ANIM chunk (WebPMuxSetAnimationParams). Loop count 0-65535 (0 = forever).</summary>
        /// <exception cref="ArgumentOutOfRangeException">The loop count isn't 0 to 65535.</exception>
        public void SetAnimationParams(WebPMuxAnimParams parameters)
        {
            if (parameters.LoopCount < 0 || parameters.LoopCount >= MaxLoopCount)
                throw new ArgumentOutOfRangeException(nameof(parameters), parameters.LoopCount, "LoopCount is 0 to 65535.");
            byte[] data = new byte[FormatConstants.AnimChunkSize];
            PutLE32(data, 0, parameters.BackgroundColor);
            PutLE16(data, 4, parameters.LoopCount);
            WebPMuxError err = MuxSet(FormatConstants.TagANIM, data);
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);
        }

        /// <summary>
        /// Sets the canvas size, dropping any VP8X chunk (it's rebuilt by Assemble) (WebPMuxSetCanvasSize).
        /// 0 x 0 means "from the frames".
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">A size is negative or over 2^24, the area is 2^32 or more, or only one of them is 0.</exception>
        public void SetCanvasSize(int width, int height)
        {
            if (width < 0 || height < 0 || width > FormatConstants.MaxCanvasSize || height > FormatConstants.MaxCanvasSize ||
                (ulong)width * (ulong)height >= FormatConstants.MaxImageArea ||
                ((ulong)width * (ulong)height == 0 && (width | height) != 0))
                throw new ArgumentOutOfRangeException(width < 0 || width > FormatConstants.MaxCanvasSize ? nameof(width) : nameof(height),
                    "The canvas is 1 to 2^24 pixels each way and under 2^32 pixels in all, or 0 x 0 for the frames' size.");
            WebPMuxError err = MuxDeleteAllNamedData(FormatConstants.TagVP8X);
            if (err != WebPMuxError.Ok && err != WebPMuxError.NotFound) throw new WebPMuxException(err);
            _canvasWidth = width;
            _canvasHeight = height;
        }

        // ------------------------------------------------------------ assembly

        static WebPMuxError GetImageInfo(MuxImage wpi, out int xOffset, out int yOffset, out int duration, out int width, out int height)
        {
            xOffset = yOffset = duration = 0;
            width = wpi.Width;
            height = wpi.Height;
            byte[] bytes = wpi.Header!.Data;
            if (bytes.Length != FormatConstants.AnmfChunkSize) return WebPMuxError.InvalidArgument;
            xOffset = 2 * GetLE24(bytes, 0);
            yOffset = 2 * GetLE24(bytes, 3);
            duration = GetLE24(bytes, 12);
            return WebPMuxError.Ok;
        }

        WebPMuxError GetAdjustedCanvasSize(out int width, out int height)
        {
            MuxImage wpi = _images[0];
            if (wpi.Header != null)
            {
                int maxX = 0, maxY = 0;
                foreach (MuxImage img in _images)
                {
                    WebPMuxError err = GetImageInfo(img, out int x, out int y, out _, out int w, out int h);
                    int maxXPos = x + w, maxYPos = y + h;
                    if (err != WebPMuxError.Ok) { width = height = 0; return err; }
                    if (x >= MaxPositionOffset || y >= MaxPositionOffset) { width = height = 0; return WebPMuxError.InvalidArgument; }
                    if (maxXPos > maxX) maxX = maxXPos;
                    if (maxYPos > maxY) maxY = maxYPos;
                }
                width = maxX;
                height = maxY;
            }
            else
            {
                width = wpi.Width;
                height = wpi.Height;
            }
            return WebPMuxError.Ok;
        }

        WebPMuxError CreateVP8XChunk()
        {
            uint flags = 0;
            if (_images.Count == 0 || _images[0].Img == null) return WebPMuxError.InvalidArgument;
            MuxImage images = _images[0];

            // Remove any VP8X chunk: it's rebuilt below.
            WebPMuxError err = MuxDeleteAllNamedData(FormatConstants.TagVP8X);
            if (err != WebPMuxError.Ok && err != WebPMuxError.NotFound) return err;

            // libwebp tests data.bytes != NULL, and a copied empty payload has NULL bytes: so an empty chunk sets no
            // flag (and MuxValidate then rejects the file, as webpmux does).
            if (_iccp.Count > 0 && _iccp[0].Data.Length > 0) flags |= FormatConstants.IccpFlag;
            if (_exif.Count > 0 && _exif[0].Data.Length > 0) flags |= FormatConstants.ExifFlag;
            if (_xmp.Count > 0 && _xmp[0].Data.Length > 0) flags |= FormatConstants.XmpFlag;
            if (images.Header != null && images.Header.Tag == FormatConstants.TagANMF) flags |= FormatConstants.AnimationFlag;
            if (MuxImageCount(_images, WebPChunkId.Alpha) > 0) flags |= FormatConstants.AlphaFlag; // some images have an ALPH chunk

            err = GetAdjustedCanvasSize(out int width, out int height);
            if (err != WebPMuxError.Ok) return err;
            if (width <= 0 || height <= 0) return WebPMuxError.InvalidArgument;
            if (width > FormatConstants.MaxCanvasSize || height > FormatConstants.MaxCanvasSize ||
                (ulong)width * (ulong)height >= FormatConstants.MaxImageArea)
                return WebPMuxError.InvalidArgument;

            if (_canvasWidth != 0 || _canvasHeight != 0)
            {
                if (width > _canvasWidth || height > _canvasHeight) return WebPMuxError.InvalidArgument;
                width = _canvasWidth;
                height = _canvasHeight;
            }

            if (flags == 0 && _unknown.Count == 0) return WebPMuxError.Ok; // a simple file: no VP8X needed

            if (MuxHasAlpha(_images)) flags |= FormatConstants.AlphaFlag; // a VP8L image with alpha

            byte[] data = new byte[FormatConstants.Vp8xChunkSize];
            PutLE32(data, 0, flags);
            PutLE24(data, 4, width - 1);
            PutLE24(data, 7, height - 1);
            return MuxSet(FormatConstants.TagVP8X, data);
        }

        WebPMuxError MuxCleanup()
        {
            int numFrames = NumChunks(WebPChunkId.Anmf);
            if (numFrames == 1)
            {
                MuxImage frame = _images[0];
                // A single frame the size of the canvas is just an image: drop its ANMF.
                if (frame.Header != null &&
                    ((_canvasWidth == 0 && _canvasHeight == 0) ||
                     (frame.Width == _canvasWidth && frame.Height == _canvasHeight)))
                {
                    frame.Header = null;
                    numFrames = 0;
                }
            }
            int numAnimChunks = NumChunks(WebPChunkId.Anim);
            if (numAnimChunks >= 1 && numFrames == 0)
            {
                WebPMuxError err = MuxDeleteAllNamedData(FormatConstants.TagANIM);
                if (err != WebPMuxError.Ok) return err;
            }
            return WebPMuxError.Ok;
        }

        WebPMuxError MuxGetRiffSize(out long size)
        {
            long total = FormatConstants.RiffHeaderSize;
            long images = 0;
            foreach (MuxImage wpi in _images) images = MuxAddRiffSize(images, MuxImageDiskSize(wpi));
            long[] sizes =
            {
                ChunkListDiskSize(_vp8x), ChunkListDiskSize(_iccp), ChunkListDiskSize(_anim), images,
                ChunkListDiskSize(_exif), ChunkListDiskSize(_xmp), ChunkListDiskSize(_unknown),
            };
            foreach (long s in sizes) total = MuxAddRiffSize(total, s);
            size = 0;
            if (total > MaxRiffSize) return WebPMuxError.BadData;
            size = total;
            return WebPMuxError.Ok;
        }

        /// <summary>
        /// Writes the WebP file (WebPMuxAssemble): RIFF, VP8X (rebuilt), ICCP, ANIM, images/frames, EXIF, XMP, unknown chunks.
        /// Like libwebp it tidies the mux first (a lone full-canvas frame becomes a plain image).
        /// </summary>
        /// <exception cref="WebPMuxException">
        /// The result wouldn't be a valid WebP file (InvalidArgument: no image, frames outside the canvas, an empty
        /// metadata chunk, ...), or would be too big.
        /// </exception>
        public byte[] Assemble()
        {
            WebPMuxError err = MuxCleanup();
            if (err == WebPMuxError.Ok) err = CreateVP8XChunk();
            long size = 0;
            if (err == WebPMuxError.Ok) err = MuxGetRiffSize(out size);
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);
            if (size > int.MaxValue - 64) throw new WebPMuxException(WebPMuxError.MemoryError);

            byte[] data = new byte[size];
            int pos = MuxEmitRiffHeader(data, size);
            pos = ChunkListEmit(_vp8x, data, pos);
            pos = ChunkListEmit(_iccp, data, pos);
            pos = ChunkListEmit(_anim, data, pos);
            foreach (MuxImage wpi in _images) pos = MuxImageEmit(wpi, data, pos);
            pos = ChunkListEmit(_exif, data, pos);
            pos = ChunkListEmit(_xmp, data, pos);
            pos = ChunkListEmit(_unknown, data, pos);
            System.Diagnostics.Debug.Assert(pos == size);

            err = MuxValidate();
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);
            return data;
        }

        // ------------------------------------------------------------ validation (muxinternal.c)

        static bool IsNotCompatible(uint feature, int numItems) => (feature != 0) != (numItems > 0);

        WebPMuxError ValidateChunk(Idx idx, uint feature, uint vp8xFlags, int max, out int num)
        {
            num = NumChunks(Chunks[(int)idx].Id);
            if (max > -1 && num > max) return WebPMuxError.InvalidArgument;
            if (feature != 0 && IsNotCompatible(vp8xFlags & feature, num)) return WebPMuxError.InvalidArgument;
            return WebPMuxError.Ok;
        }

        internal WebPMuxError MuxValidate()
        {
            if (_images.Count == 0) return WebPMuxError.InvalidArgument;
            WebPMuxError err = MuxGetCanvasInfo(out _, out _, out uint flags);
            if (err != WebPMuxError.Ok) return err;

            if ((err = ValidateChunk(Idx.Iccp, FormatConstants.IccpFlag, flags, 1, out _)) != WebPMuxError.Ok) return err;
            if ((err = ValidateChunk(Idx.Exif, FormatConstants.ExifFlag, flags, 1, out _)) != WebPMuxError.Ok) return err;
            if ((err = ValidateChunk(Idx.Xmp, FormatConstants.XmpFlag, flags, 1, out _)) != WebPMuxError.Ok) return err;
            if ((err = ValidateChunk(Idx.Vp8x, 0, flags, 1, out int numVp8x)) != WebPMuxError.Ok) return err;
            if ((err = ValidateChunk(Idx.Vp8, 0, flags, -1, out int numImages)) != WebPMuxError.Ok) return err;
            if (numVp8x == 0 && numImages != 1) return WebPMuxError.InvalidArgument;
            if ((err = ValidateChunk(Idx.Anim, 0, flags, 1, out int numAnim)) != WebPMuxError.Ok) return err;
            if ((err = ValidateChunk(Idx.Anmf, 0, flags, -1, out int numFrames)) != WebPMuxError.Ok) return err;

            bool hasAnimation = (flags & FormatConstants.AnimationFlag) != 0;
            if (hasAnimation && (numAnim == 0 || numFrames == 0 || numFrames != numImages)) return WebPMuxError.InvalidArgument;
            if (!hasAnimation && (numAnim == 1 || numFrames > 0)) return WebPMuxError.InvalidArgument;
            if (!hasAnimation)
            {
                if (_images.Count != 1) return WebPMuxError.InvalidArgument;
                MuxImage image = _images[0];
                if (_canvasWidth > 0 && (image.Width != _canvasWidth || image.Height != _canvasHeight))
                    return WebPMuxError.InvalidArgument;
            }

            if (MuxHasAlpha(_images))
            {
                if (numVp8x > 0)
                {
                    if ((flags & FormatConstants.AlphaFlag) == 0) return WebPMuxError.InvalidArgument;
                }
                else
                {
                    if (NumChunks(WebPChunkId.Alpha) > 0) return WebPMuxError.InvalidArgument;
                }
            }
            return WebPMuxError.Ok;
        }
    }
}
