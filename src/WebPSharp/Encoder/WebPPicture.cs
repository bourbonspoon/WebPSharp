// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/webp/encode.h (WebPPicture, WebPMemoryWriter) and the ARGB import of
// src/enc/picture_csp_enc.c (Import with use_argb = 1).

using System;

namespace WebPSharp.Encoder
{
    /// <summary>
    /// libwebp's WebPPicture: the encoder's input, as ARGB (UseArgb) and/or YUV(A) planes.
    /// Planes start at index 0 of their arrays; strides are in elements (ARGB: pixels, planes: bytes).
    /// </summary>
    internal sealed class WebPPicture
    {
        public int Width, Height;

        /// <summary>True when Argb is the master copy (lossless, sharp YUV); false when Y/U/V(/A) are.</summary>
        public bool UseArgb;

        /// <summary>0xAARRGGBB per pixel.</summary>
        public uint[]? Argb;
        public int ArgbStride;

        /// <summary>YUV 4:2:0. A is null unless the picture has alpha (colorspace WEBP_YUV420A).</summary>
        public byte[]? Y, U, V, A;
        public int YStride, UVStride, AStride;

        public WebPEncodeError ErrorCode;

        public bool SetError(WebPEncodeError error)
        {
            if (ErrorCode == WebPEncodeError.Ok) ErrorCode = error; // keep the first error, as libwebp
            return false;
        }

        /// <summary>Imports caller pixels as ARGB (WebPPictureImportRGBA/BGRA/RGB/BGR with use_argb = 1).</summary>
        public static WebPPicture ImportArgb(ReadOnlySpan<byte> pixels, int width, int height, int stride, WebPPixelFormat format, bool flipVertically)
        {
            int bpp = WebPDecoder.BytesPerPixel(format);
            var pic = new WebPPicture { Width = width, Height = height, UseArgb = true, ArgbStride = width, Argb = new uint[(long)width * height] };
            uint[] argb = pic.Argb;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> row = pixels.Slice((flipVertically ? height - 1 - y : y) * stride, width * bpp);
                int o = y * width;
                switch (format)
                {
                    case WebPPixelFormat.Rgba32:
                        for (int x = 0, i = 0; x < width; x++, i += 4) argb[o + x] = (uint)row[i + 3] << 24 | (uint)row[i] << 16 | (uint)row[i + 1] << 8 | row[i + 2];
                        break;
                    case WebPPixelFormat.Bgra32:
                        for (int x = 0, i = 0; x < width; x++, i += 4) argb[o + x] = (uint)row[i + 3] << 24 | (uint)row[i + 2] << 16 | (uint)row[i + 1] << 8 | row[i];
                        break;
                    case WebPPixelFormat.Argb32:
                        for (int x = 0, i = 0; x < width; x++, i += 4) argb[o + x] = (uint)row[i] << 24 | (uint)row[i + 1] << 16 | (uint)row[i + 2] << 8 | row[i + 3];
                        break;
                    case WebPPixelFormat.Rgb24:
                        for (int x = 0, i = 0; x < width; x++, i += 3) argb[o + x] = 0xff000000u | (uint)row[i] << 16 | (uint)row[i + 1] << 8 | row[i + 2];
                        break;
                    case WebPPixelFormat.Bgr24:
                        for (int x = 0, i = 0; x < width; x++, i += 3) argb[o + x] = 0xff000000u | (uint)row[i + 2] << 16 | (uint)row[i + 1] << 8 | row[i];
                        break;
                }
            }
            return pic;
        }
    }

    /// <summary>libwebp's WebPMemoryWriter: a growing byte buffer the encoders append the file to.</summary>
    internal sealed class WebPWriter
    {
        byte[] _buffer = new byte[4096];
        public int Size { get; private set; }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0) return;
            long needed = (long)Size + data.Length;
            if (needed > _buffer.Length)
            {
                if (needed > int.MaxValue - 64) throw new WebPEncodeException(WebPEncodeError.FileTooBig);
                long newSize = Math.Max(needed, Math.Min((long)_buffer.Length * 2, int.MaxValue - 64));
                Array.Resize(ref _buffer, (int)newSize);
            }
            data.CopyTo(_buffer.AsSpan(Size));
            Size += data.Length;
        }

        public void Write(byte[] data, int offset, int count) => Write(new ReadOnlySpan<byte>(data, offset, count));

        public byte[] ToArray() => _buffer.AsSpan(0, Size).ToArray();
    }
}
