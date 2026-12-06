// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.

using System;

namespace WebPSharp.Internal
{
    /// <summary>
    /// The decoder's output: the caller's pixel buffer, pinned for the length of one decode.
    /// Decoders write only through <see cref="Row"/>, which hands out a bounds-checked span of one row,
    /// so a corrupt file can never write outside the buffer. Flipping is a negative stride.
    /// </summary>
    internal sealed unsafe class PixelSink
    {
        readonly byte* _row0;
        readonly long _stride;

        public readonly int Width;
        public readonly int Height;
        public readonly WebPPixelFormat Format;
        public readonly int BytesPerPixel;
        public readonly int RowBytes;

        /// <param name="buffer">Start of the caller's buffer.</param>
        /// <param name="bufferLength">Its length in bytes (already checked by the caller to hold the image).</param>
        /// <param name="stride">Bytes between rows (positive).</param>
        public PixelSink(byte* buffer, long bufferLength, int stride, int width, int height, WebPPixelFormat format, bool flip)
        {
            Width = width;
            Height = height;
            Format = format;
            BytesPerPixel = WebPDecoder.BytesPerPixel(format);
            RowBytes = width * BytesPerPixel;
            if (stride < RowBytes || (long)stride * (height - 1) + RowBytes > bufferLength)
                throw new ArgumentException("Output buffer is too small for the image.");
            _row0 = flip ? buffer + (long)stride * (height - 1) : buffer;
            _stride = flip ? -stride : stride;
        }

        public bool HasAlpha => Format == WebPPixelFormat.Rgba32 || Format == WebPPixelFormat.Bgra32 || Format == WebPPixelFormat.Argb32;

        /// <summary>Row y (0 = top of the image) as a span of Width * BytesPerPixel bytes.</summary>
        public Span<byte> Row(int y)
        {
            if ((uint)y >= (uint)Height) throw new WebPDecodeException(WebPStatus.BitstreamError, "Row out of range.");
            return new Span<byte>(_row0 + y * _stride, RowBytes);
        }

        /// <summary>
        /// Writes ARGB pixels (0xAARRGGBB, libwebp's internal lossless layout) into row y.
        /// Port of VP8LConvertFromBGRA for the non-premultiplied modes.
        /// </summary>
        public void WriteArgbRow(int y, uint[] src, int srcOffset, int count)
        {
            Span<byte> row = Row(y);
            if ((uint)count > (uint)Width) throw new WebPDecodeException(WebPStatus.BitstreamError, "Row too long.");
            ReadOnlySpan<uint> s = new ReadOnlySpan<uint>(src, srcOffset, count);
            switch (Format)
            {
                case WebPPixelFormat.Rgba32:
                    for (int i = 0, o = 0; i < s.Length; i++, o += 4)
                    {
                        uint argb = s[i];
                        row[o] = (byte)(argb >> 16); row[o + 1] = (byte)(argb >> 8); row[o + 2] = (byte)argb; row[o + 3] = (byte)(argb >> 24);
                    }
                    break;
                case WebPPixelFormat.Bgra32:
                    for (int i = 0, o = 0; i < s.Length; i++, o += 4)
                    {
                        uint argb = s[i];
                        row[o] = (byte)argb; row[o + 1] = (byte)(argb >> 8); row[o + 2] = (byte)(argb >> 16); row[o + 3] = (byte)(argb >> 24);
                    }
                    break;
                case WebPPixelFormat.Argb32:
                    for (int i = 0, o = 0; i < s.Length; i++, o += 4)
                    {
                        uint argb = s[i];
                        row[o] = (byte)(argb >> 24); row[o + 1] = (byte)(argb >> 16); row[o + 2] = (byte)(argb >> 8); row[o + 3] = (byte)argb;
                    }
                    break;
                case WebPPixelFormat.Rgb24:
                    for (int i = 0, o = 0; i < s.Length; i++, o += 3)
                    {
                        uint argb = s[i];
                        row[o] = (byte)(argb >> 16); row[o + 1] = (byte)(argb >> 8); row[o + 2] = (byte)argb;
                    }
                    break;
                case WebPPixelFormat.Bgr24:
                    for (int i = 0, o = 0; i < s.Length; i++, o += 3)
                    {
                        uint argb = s[i];
                        row[o] = (byte)argb; row[o + 1] = (byte)(argb >> 8); row[o + 2] = (byte)(argb >> 16);
                    }
                    break;
            }
        }

        /// <summary>Byte offset of alpha within a pixel, or -1 if the format has none.</summary>
        public int AlphaIndex => Format switch
        {
            WebPPixelFormat.Rgba32 => 3,
            WebPPixelFormat.Bgra32 => 3,
            WebPPixelFormat.Argb32 => 0,
            _ => -1,
        };

        /// <summary>
        /// Premultiplies every row by alpha. Port of ApplyAlphaMultiply_C (src/dsp/alpha_processing.c):
        /// (x * a * 32897) >> 23, bit-exact with libwebp's premultiplied modes.
        /// </summary>
        public void PremultiplyAll()
        {
            int ai = AlphaIndex;
            if (ai < 0) return;
            int c0 = ai == 0 ? 1 : 0;
            for (int y = 0; y < Height; y++)
            {
                Span<byte> row = Row(y);
                for (int o = 0; o < row.Length; o += 4)
                {
                    uint a = row[o + ai];
                    if (a != 0xff)
                    {
                        uint mult = a * 32897u;
                        row[o + c0] = (byte)((row[o + c0] * mult) >> 23);
                        row[o + c0 + 1] = (byte)((row[o + c0 + 1] * mult) >> 23);
                        row[o + c0 + 2] = (byte)((row[o + c0 + 2] * mult) >> 23);
                    }
                }
            }
        }
    }
}
