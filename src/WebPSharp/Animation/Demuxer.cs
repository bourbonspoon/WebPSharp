// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2012 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/demux/demux.c, for complete data only (no incremental parsing).

using System.Collections.Generic;
using WebPSharp.Internal;

namespace WebPSharp.Animation
{
    internal enum DisposeMethod { None = 0, Background = 1 }
    internal enum BlendMethod { Blend = 0, NoBlend = 1 }

    internal sealed class DemuxFrame
    {
        public int XOffset, YOffset, Width, Height, Duration;
        public DisposeMethod Dispose;
        public BlendMethod Blend;
        public int FrameNum;
        public bool HasAlpha;
        // img_components[0] (VP8/VP8L chunk incl. header) and [1] (ALPH chunk incl. header).
        public int ImageOffset, ImageSize;
        public int AlphaOffset, AlphaSize;

        /// <summary>Start and size of the frame's bitstream: from the ALPH chunk (if any) to the end of the image chunk.</summary>
        public int PayloadOffset => AlphaSize > 0 ? AlphaOffset : ImageOffset;
        public int PayloadSize => AlphaSize > 0 ? ImageOffset + ImageSize - AlphaOffset : ImageSize;
    }

    /// <summary>Parses a whole WebP file into its frames and global info (libwebp's WebPDemuxer).</summary>
    internal sealed class Demuxer
    {
        public byte[] Data { get; }
        public int CanvasWidth { get; private set; }
        public int CanvasHeight { get; private set; }
        public int LoopCount { get; private set; } = 1;
        public uint BackgroundColor { get; private set; } = 0xffffffff;
        public uint FeatureFlags { get; private set; }
        public bool IsExtendedFormat { get; private set; }
        public List<DemuxFrame> Frames { get; } = new List<DemuxFrame>();

        const uint AllValidFlags = FormatConstants.AlphaFlag | FormatConstants.AnimationFlag | FormatConstants.IccpFlag |
                                   FormatConstants.ExifFlag | FormatConstants.XmpFlag;

        // MemBuffer
        int _start, _end, _riffEnd;

        Demuxer(byte[] data, int offset, int size)
        {
            Data = data;
            _start = offset;
            _end = offset + size;
        }

        public static Demuxer Parse(byte[] data, int offset, int size)
        {
            var d = new Demuxer(data, offset, size);
            WebPStatus status = d.ParseAll();
            if (status != WebPStatus.Ok) throw new WebPDecodeException(status);
            return d;
        }

        int DataSize => _end - _start;
        bool SizeIsInvalid(long size) => size > _riffEnd - _start;
        uint ReadLE32() { uint v = (uint)(Data[_start] | Data[_start + 1] << 8 | Data[_start + 2] << 16 | Data[_start + 3] << 24); _start += 4; return v; }
        int ReadLE24() { int v = Data[_start] | Data[_start + 1] << 8 | Data[_start + 2] << 16; _start += 3; return v; }
        int ReadLE16() { int v = Data[_start] | Data[_start + 1] << 8; _start += 2; return v; }
        byte ReadByte() => Data[_start++];

        WebPStatus ParseAll()
        {
            // ReadHeader
            if (DataSize < FormatConstants.RiffHeaderSize + FormatConstants.ChunkHeaderSize) return WebPStatus.NotEnoughData;
            if (Tag(_start) != FormatConstants.TagRIFF || Tag(_start + 8) != FormatConstants.TagWEBP) return WebPStatus.BitstreamError;
            uint riffSize = (uint)(Data[_start + 4] | Data[_start + 5] << 8 | Data[_start + 6] << 16 | Data[_start + 7] << 24);
            if (riffSize < FormatConstants.ChunkHeaderSize || riffSize > FormatConstants.MaxChunkPayload) return WebPStatus.BitstreamError;
            long riffEnd = (long)_start + riffSize + FormatConstants.ChunkHeaderSize;
            if (riffEnd > _end) return WebPStatus.NotEnoughData; // complete data only
            _riffEnd = (int)riffEnd;
            _end = _riffEnd;
            _start += FormatConstants.RiffHeaderSize;

            if (DataSize < FormatConstants.TagSize) return WebPStatus.NotEnoughData;
            uint tag = Tag(_start);
            WebPStatus status;
            bool valid;
            if (tag == FormatConstants.TagVP8 || tag == FormatConstants.TagVP8L)
            {
                status = ParseSingleImage();
                valid = status == WebPStatus.Ok && IsValidSimpleFormat();
            }
            else if (tag == FormatConstants.TagVP8X)
            {
                status = ParseVP8X();
                valid = status == WebPStatus.Ok && IsValidExtendedFormat();
            }
            else return WebPStatus.BitstreamError;
            if (status != WebPStatus.Ok) return status;
            return valid ? WebPStatus.Ok : WebPStatus.BitstreamError;
        }

        uint Tag(int at) => (uint)(Data[at] | Data[at + 1] << 8 | Data[at + 2] << 16 | Data[at + 3] << 24);

        WebPStatus StoreFrame(int frameNum, uint minSize, DemuxFrame frame, out bool complete)
        {
            complete = false;
            int alphaChunks = 0, imageChunks = 0;
            if (DataSize < FormatConstants.ChunkHeaderSize || DataSize < minSize) return WebPStatus.NotEnoughData;
            bool done = false;
            do
            {
                int chunkStart = _start;
                uint fourcc = ReadLE32();
                uint payloadSize = ReadLE32();
                if (payloadSize > FormatConstants.MaxChunkPayload) return WebPStatus.BitstreamError;
                uint padded = payloadSize + (payloadSize & 1);
                if (SizeIsInvalid(padded)) return WebPStatus.BitstreamError;
                if (padded > DataSize) return WebPStatus.NotEnoughData; // complete data only
                int chunkSize = FormatConstants.ChunkHeaderSize + (int)padded;

                if (fourcc == FormatConstants.TagALPH)
                {
                    if (alphaChunks == 0)
                    {
                        alphaChunks++;
                        frame.AlphaOffset = chunkStart;
                        frame.AlphaSize = chunkSize;
                        frame.HasAlpha = true;
                        frame.FrameNum = frameNum;
                        _start += (int)padded;
                    }
                    else { _start -= FormatConstants.ChunkHeaderSize; done = true; }
                }
                else if (fourcc == FormatConstants.TagVP8L || fourcc == FormatConstants.TagVP8)
                {
                    if (fourcc == FormatConstants.TagVP8L && alphaChunks > 0) return WebPStatus.BitstreamError; // VP8L has its own alpha
                    if (imageChunks == 0)
                    {
                        // WebPGetFeatures on the chunk alone.
                        WebPStatus s = Container.ParseHeaders(Data, chunkStart, chunkSize, true, out WebPHeaders h);
                        if (s != WebPStatus.Ok) return WebPStatus.BitstreamError;
                        imageChunks++;
                        frame.ImageOffset = chunkStart;
                        frame.ImageSize = chunkSize;
                        frame.Width = h.Width;
                        frame.Height = h.Height;
                        frame.HasAlpha |= h.HasAlpha;
                        frame.FrameNum = frameNum;
                        complete = true;
                        _start += (int)padded;
                    }
                    else { _start -= FormatConstants.ChunkHeaderSize; done = true; }
                }
                else { _start -= FormatConstants.ChunkHeaderSize; done = true; }

                if (_start == _riffEnd) done = true;
                else if (DataSize < FormatConstants.ChunkHeaderSize) return WebPStatus.NotEnoughData;
            } while (!done);
            return imageChunks == 0 ? WebPStatus.BitstreamError : WebPStatus.Ok;
        }

        WebPStatus ParseAnimationFrame(uint frameChunkSize)
        {
            bool isAnimation = (FeatureFlags & FormatConstants.AnimationFlag) != 0;
            if (SizeIsInvalid(FormatConstants.AnmfChunkSize)) return WebPStatus.BitstreamError;
            if (frameChunkSize < FormatConstants.AnmfChunkSize) return WebPStatus.BitstreamError;
            if (DataSize < FormatConstants.AnmfChunkSize) return WebPStatus.NotEnoughData;
            var frame = new DemuxFrame
            {
                XOffset = 2 * ReadLE24(),
                YOffset = 2 * ReadLE24(),
                Width = 1 + ReadLE24(),
                Height = 1 + ReadLE24(),
                Duration = ReadLE24(),
            };
            int bits = ReadByte();
            frame.Dispose = (bits & 1) != 0 ? DisposeMethod.Background : DisposeMethod.None;
            frame.Blend = (bits & 2) != 0 ? BlendMethod.NoBlend : BlendMethod.Blend;
            if ((ulong)frame.Width * (ulong)frame.Height >= FormatConstants.MaxImageArea) return WebPStatus.BitstreamError;

            int startOffset = _start;
            uint anmfPayloadSize = frameChunkSize - FormatConstants.AnmfChunkSize;
            WebPStatus status = StoreFrame(Frames.Count + 1, anmfPayloadSize, frame, out _);
            if (status == WebPStatus.Ok && _start - startOffset > anmfPayloadSize) status = WebPStatus.BitstreamError;
            if (status == WebPStatus.Ok && isAnimation && frame.FrameNum > 0) Frames.Add(frame);
            return status;
        }

        WebPStatus ParseSingleImage()
        {
            if (Frames.Count > 0) return WebPStatus.BitstreamError;
            if (SizeIsInvalid(FormatConstants.ChunkHeaderSize)) return WebPStatus.BitstreamError;
            if (DataSize < FormatConstants.ChunkHeaderSize) return WebPStatus.NotEnoughData;
            var frame = new DemuxFrame();
            WebPStatus status = StoreFrame(1, 0, frame, out _);
            if (status == WebPStatus.Ok && frame.FrameNum > 0)
            {
                bool hasAlpha = (FeatureFlags & FormatConstants.AlphaFlag) != 0;
                if (!hasAlpha && frame.AlphaSize > 0)
                {
                    frame.AlphaOffset = 0;
                    frame.AlphaSize = 0;
                    frame.HasAlpha = false;
                }
                if (!IsExtendedFormat && frame.Width > 0 && frame.Height > 0)
                {
                    CanvasWidth = frame.Width;
                    CanvasHeight = frame.Height;
                    FeatureFlags |= frame.HasAlpha ? FormatConstants.AlphaFlag : 0;
                }
                Frames.Add(frame);
            }
            return status;
        }

        WebPStatus ParseVP8XChunks()
        {
            bool isAnimation = (FeatureFlags & FormatConstants.AnimationFlag) != 0;
            int animChunks = 0;
            WebPStatus status = WebPStatus.Ok;
            do
            {
                uint fourcc = ReadLE32();
                uint chunkSize = ReadLE32();
                if (chunkSize > FormatConstants.MaxChunkPayload) return WebPStatus.BitstreamError;
                uint padded = chunkSize + (chunkSize & 1);
                if (SizeIsInvalid(padded)) return WebPStatus.BitstreamError;

                if (fourcc == FormatConstants.TagVP8X) return WebPStatus.BitstreamError;
                if (fourcc == FormatConstants.TagALPH || fourcc == FormatConstants.TagVP8 || fourcc == FormatConstants.TagVP8L)
                {
                    if (animChunks > 0 || isAnimation) return WebPStatus.BitstreamError;
                    _start -= FormatConstants.ChunkHeaderSize;
                    status = ParseSingleImage();
                }
                else if (fourcc == FormatConstants.TagANIM)
                {
                    if (padded < FormatConstants.AnimChunkSize) return WebPStatus.BitstreamError;
                    if (DataSize < padded) return WebPStatus.NotEnoughData;
                    if (animChunks == 0)
                    {
                        animChunks++;
                        BackgroundColor = ReadLE32();
                        LoopCount = ReadLE16();
                        _start += (int)padded - FormatConstants.AnimChunkSize;
                    }
                    else _start += (int)padded;
                }
                else if (fourcc == FormatConstants.TagANMF)
                {
                    if (animChunks == 0) return WebPStatus.BitstreamError; // ANIM precedes frames
                    status = ParseAnimationFrame(padded);
                }
                else
                {
                    // ICCP / EXIF / XMP / unknown: skipped.
                    if (padded > DataSize) return WebPStatus.NotEnoughData;
                    _start += (int)padded;
                }

                if (_start == _riffEnd) break;
                if (DataSize < FormatConstants.ChunkHeaderSize) status = WebPStatus.NotEnoughData;
            } while (status == WebPStatus.Ok);
            return status;
        }

        WebPStatus ParseVP8X()
        {
            if (DataSize < FormatConstants.ChunkHeaderSize) return WebPStatus.NotEnoughData;
            IsExtendedFormat = true;
            _start += FormatConstants.TagSize;
            uint vp8xSize = ReadLE32();
            if (vp8xSize > FormatConstants.MaxChunkPayload || vp8xSize < FormatConstants.Vp8xChunkSize) return WebPStatus.BitstreamError;
            vp8xSize += vp8xSize & 1;
            if (SizeIsInvalid(vp8xSize)) return WebPStatus.BitstreamError;
            if (DataSize < vp8xSize) return WebPStatus.NotEnoughData;
            FeatureFlags = ReadByte();
            _start += 3;
            CanvasWidth = 1 + ReadLE24();
            CanvasHeight = 1 + ReadLE24();
            if ((ulong)CanvasWidth * (ulong)CanvasHeight >= FormatConstants.MaxImageArea) return WebPStatus.BitstreamError;
            _start += (int)vp8xSize - FormatConstants.Vp8xChunkSize;
            if (SizeIsInvalid(FormatConstants.ChunkHeaderSize)) return WebPStatus.BitstreamError;
            if (DataSize < FormatConstants.ChunkHeaderSize) return WebPStatus.NotEnoughData;
            return ParseVP8XChunks();
        }

        bool IsValidSimpleFormat()
        {
            if (CanvasWidth <= 0 || CanvasHeight <= 0) return false;
            if (Frames.Count == 0) return false;
            return Frames[0].Width > 0 && Frames[0].Height > 0;
        }

        bool IsValidExtendedFormat()
        {
            bool isAnimation = (FeatureFlags & FormatConstants.AnimationFlag) != 0;
            if (CanvasWidth <= 0 || CanvasHeight <= 0) return false;
            if (LoopCount < 0) return false;
            if (Frames.Count == 0) return false;
            if ((FeatureFlags & ~AllValidFlags) != 0) return false;
            foreach (DemuxFrame f in Frames)
            {
                if (!isAnimation && f.FrameNum > 1) return false;
                if (f.AlphaSize == 0 && f.ImageSize == 0) return false;
                if (f.AlphaSize > 0 && f.AlphaOffset > f.ImageOffset) return false;
                if (f.Width <= 0 || f.Height <= 0) return false;
                if (!isAnimation)
                {
                    if (f.XOffset != 0 || f.YOffset != 0 || f.Width != CanvasWidth || f.Height != CanvasHeight) return false;
                }
                else
                {
                    if (f.XOffset < 0 || f.YOffset < 0) return false;
                    if (f.Width + f.XOffset > CanvasWidth || f.Height + f.YOffset > CanvasHeight) return false;
                }
            }
            return true;
        }
    }
}
