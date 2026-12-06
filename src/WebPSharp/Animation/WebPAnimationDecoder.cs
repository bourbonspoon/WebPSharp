// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2015 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/demux/anim_decode.c.

using System;
using System.Runtime.InteropServices;
using WebPSharp.Animation;
using WebPSharp.Internal;

namespace WebPSharp
{
    /// <summary>
    /// Decodes an animated WebP frame by frame onto a canvas, compositing (dispose/blend) as libwebp's
    /// WebPAnimDecoder does. Also works on still images (one frame). Not thread-safe; one instance per animation.
    /// </summary>
    public sealed class WebPAnimationDecoder
    {
        readonly Demuxer _demux;
        readonly WebPDecodeOptions _frameOptions;
        readonly bool _premultiplied;
        readonly byte[] _currFrame;          // current canvas (not disposed)
        readonly byte[] _prevFrameDisposed;  // previous canvas (properly disposed)
        int _prevFrameTimestamp;
        DemuxFrame? _prevIter;
        bool _prevFrameWasKeyframe;
        int _nextFrame;                      // 1-based
        int _dirtyX, _dirtyY, _dirtyWidth, _dirtyHeight;

        public int CanvasWidth { get; }
        public int CanvasHeight { get; }
        public int FrameCount { get; }
        /// <summary>0 means loop forever.</summary>
        public int LoopCount { get; }
        /// <summary>Background colour from the ANIM chunk, as stored (byte order B, G, R, A). A hint: libwebp doesn't paint it.</summary>
        public uint BackgroundColor { get; }
        /// <summary>Canvas layout: <see cref="WebPPixelFormat.Rgba32"/> or <see cref="WebPPixelFormat.Bgra32"/>.</summary>
        public WebPPixelFormat Format { get; }

        /// <summary>The composited canvas after the last <see cref="DecodeNextFrame"/>: CanvasWidth * CanvasHeight * 4 bytes, top row first. Overwritten by the next call.</summary>
        public ReadOnlySpan<byte> Canvas => _currFrame;

        /// <summary>End time (ms) of the last decoded frame: the sum of the durations so far.</summary>
        public int Timestamp => _prevFrameTimestamp;

        /// <summary>Duration (ms) of the last decoded frame.</summary>
        public int FrameDuration => _prevIter?.Duration ?? 0;

        public bool HasMoreFrames => _nextFrame <= FrameCount;

        /// <summary>
        /// Parses an animated (or still) WebP, ready for <see cref="DecodeNextFrame"/>. <paramref name="format"/> is
        /// <see cref="WebPPixelFormat.Rgba32"/> or <see cref="WebPPixelFormat.Bgra32"/>. The data is not copied: don't
        /// change it while decoding.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="format"/> isn't Rgba32 or Bgra32.</exception>
        /// <exception cref="WebPDecodeException">The data isn't a readable WebP, or the canvas is too big for one array.</exception>
        public WebPAnimationDecoder(byte[] data, WebPPixelFormat format = WebPPixelFormat.Rgba32, bool premultiplyAlpha = false)
            : this(data, 0, data?.Length ?? 0, format, premultiplyAlpha) { }

        /// <inheritdoc cref="WebPAnimationDecoder(byte[], WebPPixelFormat, bool)"/>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/>/<paramref name="count"/> are outside <paramref name="data"/>.</exception>
        public WebPAnimationDecoder(byte[] data, int offset, int count, WebPPixelFormat format = WebPPixelFormat.Rgba32, bool premultiplyAlpha = false)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (offset < 0 || count < 0 || offset > data.Length - count) throw new ArgumentOutOfRangeException(nameof(offset));
            if (format != WebPPixelFormat.Rgba32 && format != WebPPixelFormat.Bgra32)
                throw new ArgumentException("Animations decode to Rgba32 or Bgra32.", nameof(format));
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Big-endian platforms aren't supported.");

            // WebPGetFeatures first, as libwebp does: rejects what the still decoder would.
            WebPStatus status = Container.ParseHeaders(data, offset, count, true, out _);
            if (status != WebPStatus.Ok) throw new WebPDecodeException(status);

            _demux = Demuxer.Parse(data, offset, count);
            Format = format;
            _premultiplied = premultiplyAlpha;
            _frameOptions = new WebPDecodeOptions { PremultiplyAlpha = premultiplyAlpha };
            CanvasWidth = _demux.CanvasWidth;
            CanvasHeight = _demux.CanvasHeight;
            LoopCount = _demux.LoopCount;
            BackgroundColor = _demux.BackgroundColor;
            FrameCount = _demux.Frames.Count;
            long size = (long)CanvasWidth * CanvasHeight * 4;
            if (size > int.MaxValue) throw new WebPDecodeException(WebPStatus.OutOfMemory, "Canvas too large.");
            _currFrame = new byte[size];
            _prevFrameDisposed = new byte[size];
            Reset();
        }

        /// <summary>Goes back to the first frame.</summary>
        public void Reset()
        {
            _prevFrameTimestamp = 0;
            _prevIter = null;
            _prevFrameWasKeyframe = false;
            _nextFrame = 1;
        }

        /// <summary>Decodes the next frame onto <see cref="Canvas"/>. Returns false when there are no more frames.</summary>
        /// <exception cref="WebPDecodeException">The frame's data is corrupt. The canvas may then be partly drawn; <see cref="Reset"/> starts again.</exception>
        public bool DecodeNextFrame()
        {
            if (!HasMoreFrames) return false;
            int width = CanvasWidth, height = CanvasHeight;
            DemuxFrame iter = _demux.Frames[_nextFrame - 1];
            int timestamp = (int)((uint)_prevFrameTimestamp + (uint)iter.Duration);
            int stride = width * 4;

            bool isKeyFrame = IsKeyFrame(iter, _prevIter, _prevFrameWasKeyframe, width, height);
            if (isKeyFrame)
            {
                if (!IsFullFrame(iter.Width, iter.Height, width, height) && _dirtyWidth > 0 && _dirtyHeight > 0)
                    ZeroFillFrameRect(_currFrame, stride, _dirtyX, _dirtyY, _dirtyWidth, _dirtyHeight);
                _dirtyX = iter.XOffset;
                _dirtyY = iter.YOffset;
                _dirtyWidth = iter.Width;
                _dirtyHeight = iter.Height;
            }
            else
            {
                DemuxFrame prev = _prevIter!;
                if (prev.Dispose == DisposeMethod.Background)
                    ZeroFillFrameRect(_currFrame, stride, prev.XOffset, prev.YOffset, prev.Width, prev.Height);
                if (iter.Blend == BlendMethod.Blend)
                    CopyFrameRect(_currFrame, _prevFrameDisposed, stride, iter.XOffset, iter.YOffset, iter.Width, iter.Height);
                MergeDirtyRect(iter.XOffset, iter.YOffset, iter.Width, iter.Height);
            }

            DecodeFrameInto(iter, stride);

            if (iter.FrameNum > 1 && iter.Blend == BlendMethod.Blend && !isKeyFrame)
            {
                Span<uint> curr = MemoryMarshal.Cast<byte, uint>(_currFrame.AsSpan());
                Span<uint> prevCanvas = MemoryMarshal.Cast<byte, uint>(_prevFrameDisposed.AsSpan());
                DemuxFrame prev = _prevIter!;
                if (prev.Dispose == DisposeMethod.None)
                {
                    for (int y = 0; y < iter.Height; y++)
                    {
                        int off = (iter.YOffset + y) * width + iter.XOffset;
                        BlendRow(curr.Slice(off, iter.Width), prevCanvas.Slice(off, iter.Width));
                    }
                }
                else
                {
                    for (int y = 0; y < iter.Height; y++)
                    {
                        int canvasY = iter.YOffset + y;
                        FindBlendRangeAtRow(iter, prev, canvasY, out int left1, out int width1, out int left2, out int width2);
                        if (width1 > 0)
                        {
                            int off1 = canvasY * width + left1;
                            BlendRow(curr.Slice(off1, width1), prevCanvas.Slice(off1, width1));
                        }
                        if (width2 > 0)
                        {
                            int off2 = canvasY * width + left2;
                            BlendRow(curr.Slice(off2, width2), prevCanvas.Slice(off2, width2));
                        }
                    }
                }
            }

            _prevFrameTimestamp = timestamp;
            _prevIter = iter;
            _prevFrameWasKeyframe = isKeyFrame;
            _nextFrame++;
            return true;
        }

        /// <summary>Copies <see cref="Canvas"/> into <paramref name="destination"/>, bottom row first if <paramref name="flipVertically"/> (for Unity textures).</summary>
        /// <exception cref="ArgumentException"><paramref name="destination"/> is smaller than the canvas.</exception>
        public void CopyCanvasTo(Span<byte> destination, bool flipVertically = false)
        {
            int stride = CanvasWidth * 4;
            if (destination.Length < _currFrame.Length) throw new ArgumentException("Destination is too small.", nameof(destination));
            if (!flipVertically) { _currFrame.AsSpan().CopyTo(destination); return; }
            for (int y = 0; y < CanvasHeight; y++)
                _currFrame.AsSpan(y * stride, stride).CopyTo(destination.Slice((CanvasHeight - 1 - y) * stride, stride));
        }

        unsafe void DecodeFrameInto(DemuxFrame iter, int stride)
        {
            byte[] data = _demux.Data;
            WebPStatus status = Container.ParseHeaders(data, iter.PayloadOffset, iter.PayloadSize, false, out WebPHeaders h);
            if (status != WebPStatus.Ok) throw new WebPDecodeException(status);
            if (h.Width != iter.Width || h.Height != iter.Height) throw new WebPDecodeException(WebPStatus.BitstreamError);
            long outOffset = (long)iter.YOffset * stride + (long)iter.XOffset * 4;
            fixed (byte* canvas = _currFrame)
            {
                var sink = new PixelSink(canvas + outOffset, _currFrame.Length - outOffset, stride, h.Width, h.Height, Format, false);
                WebPDecoder.DecodeFrame(data, h.Offset, h.CompressedSize, h.IsLossless, h.AlphaOffset, h.AlphaSize, sink, _frameOptions);
            }
        }

        static bool IsFullFrame(int width, int height, int canvasWidth, int canvasHeight) =>
            width == canvasWidth && height == canvasHeight;

        static bool IsKeyFrame(DemuxFrame curr, DemuxFrame? prev, bool prevFrameWasKeyFrame, int canvasWidth, int canvasHeight)
        {
            if (curr.FrameNum == 1) return true;
            if ((!curr.HasAlpha || curr.Blend == BlendMethod.NoBlend) && IsFullFrame(curr.Width, curr.Height, canvasWidth, canvasHeight))
                return true;
            return prev != null && prev.Dispose == DisposeMethod.Background &&
                   (IsFullFrame(prev.Width, prev.Height, canvasWidth, canvasHeight) || prevFrameWasKeyFrame);
        }

        static void ZeroFillFrameRect(byte[] buf, int stride, int x, int y, int width, int height)
        {
            for (int j = 0; j < height; j++) buf.AsSpan((y + j) * stride + x * 4, width * 4).Clear();
        }

        static void CopyFrameRect(byte[] src, byte[] dst, int stride, int x, int y, int width, int height)
        {
            for (int j = 0; j < height; j++)
            {
                int off = (y + j) * stride + x * 4;
                src.AsSpan(off, width * 4).CopyTo(dst.AsSpan(off, width * 4));
            }
        }

        void MergeDirtyRect(int x, int y, int width, int height)
        {
            if (_dirtyWidth == 0 || _dirtyHeight == 0)
            {
                _dirtyX = x; _dirtyY = y; _dirtyWidth = width; _dirtyHeight = height;
            }
            else
            {
                int maxX = _dirtyX + _dirtyWidth, maxY = _dirtyY + _dirtyHeight;
                int iterMaxX = x + width, iterMaxY = y + height;
                if (x < _dirtyX) _dirtyX = x;
                if (y < _dirtyY) _dirtyY = y;
                _dirtyWidth = Math.Max(iterMaxX, maxX) - _dirtyX;
                _dirtyHeight = Math.Max(iterMaxY, maxY) - _dirtyY;
            }
        }

        static void FindBlendRangeAtRow(DemuxFrame src, DemuxFrame dst, int canvasY,
                                        out int left1, out int width1, out int left2, out int width2)
        {
            int srcMaxX = src.XOffset + src.Width;
            int dstMaxX = dst.XOffset + dst.Width;
            int dstMaxY = dst.YOffset + dst.Height;
            left1 = -1; width1 = 0; left2 = -1; width2 = 0;
            if (canvasY < dst.YOffset || canvasY >= dstMaxY || src.XOffset >= dstMaxX || srcMaxX <= dst.XOffset)
            {
                left1 = src.XOffset;
                width1 = src.Width;
                return;
            }
            if (src.XOffset < dst.XOffset)
            {
                left1 = src.XOffset;
                width1 = dst.XOffset - src.XOffset;
            }
            if (srcMaxX > dstMaxX)
            {
                left2 = dstMaxX;
                width2 = srcMaxX - dstMaxX;
            }
        }

        // Pixels are little-endian uint32: channel i at bits 8*i, alpha at bits 24..31 (RGBA or BGRA alike).

        void BlendRow(Span<uint> src, Span<uint> dst)
        {
            if (_premultiplied)
            {
                for (int i = 0; i < src.Length; i++)
                {
                    uint s = src[i];
                    uint srcA = s >> 24;
                    if (srcA != 0xff) src[i] = s + ChannelwiseMultiply(dst[i], 256 - srcA);
                }
            }
            else
            {
                for (int i = 0; i < src.Length; i++)
                {
                    uint s = src[i];
                    if ((s >> 24) != 0xff) src[i] = BlendPixelNonPremult(s, dst[i]);
                }
            }
        }

        static uint ChannelwiseMultiply(uint pix, uint scale)
        {
            const uint mask = 0x00FF00FF;
            uint rb = ((pix & mask) * scale) >> 8;
            uint ag = ((pix >> 8) & mask) * scale;
            return (rb & mask) | (ag & ~mask);
        }

        static byte BlendChannelNonPremult(uint src, uint srcA, uint dst, uint dstA, uint scale, int shift)
        {
            uint srcChannel = (src >> shift) & 0xff;
            uint dstChannel = (dst >> shift) & 0xff;
            uint blendUnscaled = srcChannel * srcA + dstChannel * dstA;
            return (byte)((blendUnscaled * scale) >> 24);
        }

        static uint BlendPixelNonPremult(uint src, uint dst)
        {
            uint srcA = src >> 24;
            if (srcA == 0) return dst;
            uint dstA = dst >> 24;
            uint dstFactorA = (byte)((dstA * (256 - srcA)) >> 8);
            uint blendA = (byte)(srcA + dstFactorA);
            uint scale = (1u << 24) / blendA;
            uint r = BlendChannelNonPremult(src, srcA, dst, dstFactorA, scale, 0);
            uint g = BlendChannelNonPremult(src, srcA, dst, dstFactorA, scale, 8);
            uint b = BlendChannelNonPremult(src, srcA, dst, dstFactorA, scale, 16);
            return r | g << 8 | b << 16 | blendA << 24;
        }
    }
}
