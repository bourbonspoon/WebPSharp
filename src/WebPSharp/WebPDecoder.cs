// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.

using System;
using WebPSharp.Internal;

namespace WebPSharp
{
    /// <summary>
    /// Decodes WebP images (lossy, lossless, with or without alpha). Thread-safe: every call is independent.
    /// Errors throw <see cref="WebPException"/>.
    /// </summary>
    public static class WebPDecoder
    {
        /// <summary>Bytes per pixel of a format: 4, or 3 for the formats without alpha.</summary>
        public static int BytesPerPixel(WebPPixelFormat format) =>
            format == WebPPixelFormat.Rgb24 || format == WebPPixelFormat.Bgr24 ? 3 : 4;

        // ---------------------------------------------------------------- info

        /// <summary>Reads width, height and features from the headers; false if the data isn't a readable WebP.</summary>
        public static bool TryGetInfo(byte[] data, out WebPInfo info) => TryGetInfo(data, 0, data?.Length ?? 0, out info);

        public static bool TryGetInfo(byte[] data, int offset, int count, out WebPInfo info)
        {
            info = default;
            if (data == null || offset < 0 || count < 0 || offset + count > data.Length) return false;
            if (Container.ParseHeaders(data, offset, count, true, out WebPHeaders h) != WebPStatus.Ok) return false;
            info = new WebPInfo(h.Width, h.Height, h.HasAlpha, h.HasAnimation, h.Compression);
            return true;
        }

        public static bool TryGetInfo(ReadOnlySpan<byte> data, out WebPInfo info)
        {
            // The headers live in the first few hundred bytes unless there are big metadata chunks first.
            return TryGetInfo(data.ToArray(), out info);
        }

        /// <summary>Reads width, height and features from the headers. Throws if the data isn't a readable WebP.</summary>
        public static WebPInfo GetInfo(byte[] data) => GetInfo(data, 0, data?.Length ?? 0);

        public static WebPInfo GetInfo(byte[] data, int offset, int count)
        {
            CheckRange(data, offset, count);
            WebPStatus status = Container.ParseHeaders(data, offset, count, true, out WebPHeaders h);
            if (status != WebPStatus.Ok) throw new WebPException(status);
            return new WebPInfo(h.Width, h.Height, h.HasAlpha, h.HasAnimation, h.Compression);
        }

        // ---------------------------------------------------------------- decode to a new buffer

        /// <summary>Decodes into a new, tightly packed buffer.</summary>
        public static WebPImage Decode(byte[] data, WebPPixelFormat format = WebPPixelFormat.Rgba32, WebPDecodeOptions? options = null) =>
            Decode(data, 0, data?.Length ?? 0, format, options);

        public static WebPImage Decode(byte[] data, int offset, int count, WebPPixelFormat format = WebPPixelFormat.Rgba32, WebPDecodeOptions? options = null)
        {
            CheckRange(data, offset, count);
            WebPHeaders h = ParseForDecode(data, offset, count);
            int stride = h.Width * BytesPerPixel(format);
            byte[] pixels = new byte[(long)stride * h.Height];
            DecodeParsed(data, h, pixels, stride, format, options);
            return new WebPImage(h.Width, h.Height, format, pixels);
        }

        /// <summary>Decodes into a new buffer. Copies <paramref name="data"/> first: pass a byte[] to avoid that.</summary>
        public static WebPImage Decode(ReadOnlySpan<byte> data, WebPPixelFormat format = WebPPixelFormat.Rgba32, WebPDecodeOptions? options = null) =>
            Decode(data.ToArray(), format, options);

        // ---------------------------------------------------------------- decode into the caller's buffer

        /// <summary>
        /// Decodes into <paramref name="output"/> - for example a Unity texture's raw data, to skip a copy.
        /// <paramref name="stride"/> is bytes per row; 0 means tightly packed. Returns the image's info.
        /// </summary>
        public static WebPInfo DecodeInto(byte[] data, Span<byte> output, WebPPixelFormat format = WebPPixelFormat.Rgba32, int stride = 0, WebPDecodeOptions? options = null) =>
            DecodeInto(data, 0, data?.Length ?? 0, output, format, stride, options);

        public static unsafe WebPInfo DecodeInto(byte[] data, int offset, int count, Span<byte> output, WebPPixelFormat format = WebPPixelFormat.Rgba32, int stride = 0, WebPDecodeOptions? options = null)
        {
            CheckRange(data, offset, count);
            WebPHeaders h = ParseForDecode(data, offset, count);
            fixed (byte* p = output)
            {
                DecodeParsed(data, h, p, output.Length, stride, format, options);
            }
            return new WebPInfo(h.Width, h.Height, h.HasAlpha, h.HasAnimation, h.Compression);
        }

        /// <summary>Decodes into native memory (for example NativeArray.GetUnsafePtr()). <paramref name="outputLength"/> is in bytes.</summary>
        public static unsafe WebPInfo DecodeInto(byte[] data, IntPtr output, long outputLength, WebPPixelFormat format = WebPPixelFormat.Rgba32, int stride = 0, WebPDecodeOptions? options = null)
        {
            CheckRange(data, 0, data?.Length ?? 0);
            if (output == IntPtr.Zero) throw new ArgumentNullException(nameof(output));
            WebPHeaders h = ParseForDecode(data!, 0, data!.Length);
            DecodeParsed(data, h, (byte*)output, outputLength, stride, format, options);
            return new WebPInfo(h.Width, h.Height, h.HasAlpha, h.HasAnimation, h.Compression);
        }

        // ---------------------------------------------------------------- internals

        static void CheckRange(byte[]? data, int offset, int count)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (offset < 0 || count < 0 || offset > data.Length - count) throw new ArgumentOutOfRangeException(nameof(offset));
        }

        static WebPHeaders ParseForDecode(byte[] data, int offset, int count)
        {
            WebPStatus status = Container.ParseHeaders(data, offset, count, false, out WebPHeaders h);
            if (status != WebPStatus.Ok) throw new WebPException(status);
            if (h.HasAnimation)
                throw new WebPException(WebPStatus.UnsupportedFeature, "The WebP is animated: use WebPAnimationDecoder.");
            return h;
        }

        static unsafe void DecodeParsed(byte[] data, in WebPHeaders h, byte[] output, int stride, WebPPixelFormat format, WebPDecodeOptions? options)
        {
            fixed (byte* p = output)
            {
                DecodeParsed(data, h, p, output.Length, stride, format, options);
            }
        }

        internal static unsafe void DecodeParsed(byte[] data, in WebPHeaders h, byte* output, long outputLength, int stride, WebPPixelFormat format, WebPDecodeOptions? options)
        {
            options ??= WebPDecodeOptions.Default;
            if (stride == 0) stride = h.Width * BytesPerPixel(format);
            var sink = new PixelSink(output, outputLength, stride, h.Width, h.Height, format, options.FlipVertically);
            DecodeFrame(data, h.Offset, h.CompressedSize, h.IsLossless, h.AlphaOffset, h.AlphaSize, sink, options);
        }

        /// <summary>Decodes one VP8/VP8L bitstream (plus optional ALPH) into a sink. Shared with the animation decoder.</summary>
        internal static void DecodeFrame(byte[] data, int offset, int size, bool isLossless, int alphaOffset, int alphaSize, PixelSink sink, WebPDecodeOptions options)
        {
            if (isLossless)
            {
                Lossless.VP8LDecoder.DecodeImage(data, offset, size, sink);
            }
            else
            {
                Lossy.VP8Decoder.DecodeImage(data, offset, size, data, alphaOffset, alphaSize, sink, options.FancyUpsampling);
            }
            if (options.PremultiplyAlpha) sink.PremultiplyAll();
        }
    }
}
