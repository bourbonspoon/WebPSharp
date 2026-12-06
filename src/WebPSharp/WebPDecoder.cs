// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dec/webp_dec.c and src/dec/buffer_dec.c (decode entry points, output size with crop and scale).

using System;
using WebPSharp.Internal;

namespace WebPSharp
{
    /// <summary>
    /// Decodes WebP images (lossy, lossless, with or without alpha). Thread-safe: every call is independent.
    /// Data that can't be decoded throws <see cref="WebPDecodeException"/> (a <see cref="WebPException"/>); invalid
    /// arguments or options throw <see cref="ArgumentException"/> or a subclass.
    /// </summary>
    public static class WebPDecoder
    {
        /// <summary>Bytes per pixel of a format: 4, or 3 for the formats without alpha.</summary>
        public static int BytesPerPixel(WebPPixelFormat format) =>
            format == WebPPixelFormat.Rgb24 || format == WebPPixelFormat.Bgr24 ? 3 : 4;

        // ---------------------------------------------------------------- info

        /// <summary>Reads width, height and features from the headers; false if the data isn't a readable WebP.</summary>
        public static bool TryGetInfo(byte[] data, out WebPInfo info) => TryGetInfo(data, 0, data?.Length ?? 0, out info);

        /// <summary>As <see cref="TryGetInfo(byte[], out WebPInfo)"/> for part of an array. Never throws: bad arguments also give false.</summary>
        public static bool TryGetInfo(byte[] data, int offset, int count, out WebPInfo info)
        {
            info = default;
            if (data == null || offset < 0 || count < 0 || offset > data.Length - count) return false; // no int overflow
            if (Container.ParseHeaders(data, offset, count, true, out WebPHeaders h) != WebPStatus.Ok) return false;
            info = new WebPInfo(h.Width, h.Height, h.HasAlpha, h.HasAnimation, h.Compression);
            return true;
        }

        /// <inheritdoc cref="TryGetInfo(byte[], out WebPInfo)"/>
        public static bool TryGetInfo(ReadOnlySpan<byte> data, out WebPInfo info)
        {
            // The headers live in the first few hundred bytes unless there are big metadata chunks first.
            return TryGetInfo(data.ToArray(), out info);
        }

        /// <summary>Reads width, height and features from the headers.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
        /// <exception cref="WebPDecodeException">The data isn't a readable WebP.</exception>
        public static WebPInfo GetInfo(byte[] data) => GetInfo(data, 0, data?.Length ?? 0);

        /// <inheritdoc cref="GetInfo(byte[])"/>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="offset"/>/<paramref name="count"/> are outside <paramref name="data"/>.</exception>
        public static WebPInfo GetInfo(byte[] data, int offset, int count)
        {
            CheckRange(data, offset, count);
            WebPStatus status = Container.ParseHeaders(data, offset, count, true, out WebPHeaders h);
            if (status != WebPStatus.Ok) throw new WebPDecodeException(status);
            return new WebPInfo(h.Width, h.Height, h.HasAlpha, h.HasAnimation, h.Compression);
        }

        // ---------------------------------------------------------------- decode to a new buffer

        /// <summary>Decodes into a new, tightly packed buffer.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">offset/count are outside <paramref name="data"/>, or the options' crop or scaled size is invalid (a crop outside the image).</exception>
        /// <exception cref="WebPDecodeException">The data isn't a readable WebP, or the image is too big for one array.</exception>
        public static WebPImage Decode(byte[] data, WebPPixelFormat format = WebPPixelFormat.Rgba32, WebPDecodeOptions? options = null) =>
            Decode(data, 0, data?.Length ?? 0, format, options);

        /// <inheritdoc cref="Decode(byte[], WebPPixelFormat, WebPDecodeOptions?)"/>
        public static WebPImage Decode(byte[] data, int offset, int count, WebPPixelFormat format = WebPPixelFormat.Rgba32, WebPDecodeOptions? options = null)
        {
            CheckRange(data, offset, count);
            WebPHeaders h = ParseForDecode(data, offset, count);
            OutputSize(h.Width, h.Height, options, out int outWidth, out int outHeight);
            int stride = outWidth * BytesPerPixel(format);
            long size = (long)stride * outHeight;
            if (size > MaxArrayBytes) throw new WebPDecodeException(WebPStatus.OutOfMemory, $"A {outWidth}x{outHeight} image is too large for one array: use DecodeInto with native memory.");
            byte[] pixels = new byte[size];
            unsafe
            {
                fixed (byte* p = pixels)
                {
                    DecodeParsed(data, offset, count, h, p, pixels.Length, stride, format, options);
                }
            }
            return new WebPImage(outWidth, outHeight, format, pixels);
        }

        /// <summary>Decodes into a new buffer. Copies <paramref name="data"/> first: pass a byte[] to avoid that.</summary>
        /// <exception cref="ArgumentOutOfRangeException">The options' crop or scaled size is invalid.</exception>
        /// <exception cref="WebPDecodeException">The data isn't a readable WebP, or the image is too big for one array.</exception>
        public static WebPImage Decode(ReadOnlySpan<byte> data, WebPPixelFormat format = WebPPixelFormat.Rgba32, WebPDecodeOptions? options = null) =>
            Decode(data.ToArray(), format, options);

        // ---------------------------------------------------------------- decode into the caller's buffer

        /// <summary>
        /// Decodes into <paramref name="output"/> - for example a Unity texture's raw data, to skip a copy.
        /// <paramref name="stride"/> is bytes per row; 0 means tightly packed. Returns the image's info (its own size:
        /// when cropping or scaling, the output is <see cref="GetOutputSize"/>).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="output"/> is too small for the image (or the crop/scaled size) at <paramref name="stride"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">offset/count are outside <paramref name="data"/>, or the options' crop or scaled size is invalid.</exception>
        /// <exception cref="WebPDecodeException">The data isn't a readable WebP.</exception>
        public static WebPInfo DecodeInto(byte[] data, Span<byte> output, WebPPixelFormat format = WebPPixelFormat.Rgba32, int stride = 0, WebPDecodeOptions? options = null) =>
            DecodeInto(data, 0, data?.Length ?? 0, output, format, stride, options);

        /// <inheritdoc cref="DecodeInto(byte[], Span{byte}, WebPPixelFormat, int, WebPDecodeOptions?)"/>
        public static unsafe WebPInfo DecodeInto(byte[] data, int offset, int count, Span<byte> output, WebPPixelFormat format = WebPPixelFormat.Rgba32, int stride = 0, WebPDecodeOptions? options = null)
        {
            CheckRange(data, offset, count);
            WebPHeaders h = ParseForDecode(data, offset, count);
            fixed (byte* p = output)
            {
                DecodeParsed(data, offset, count, h, p, output.Length, stride, format, options);
            }
            return new WebPInfo(h.Width, h.Height, h.HasAlpha, h.HasAnimation, h.Compression);
        }

        /// <summary>Decodes into native memory (for example NativeArray.GetUnsafePtr()). <paramref name="outputLength"/> is in bytes.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="data"/> or <paramref name="output"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="outputLength"/> is too small for the image at <paramref name="stride"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The options' crop or scaled size is invalid.</exception>
        /// <exception cref="WebPDecodeException">The data isn't a readable WebP.</exception>
        public static unsafe WebPInfo DecodeInto(byte[] data, IntPtr output, long outputLength, WebPPixelFormat format = WebPPixelFormat.Rgba32, int stride = 0, WebPDecodeOptions? options = null)
        {
            CheckRange(data, 0, data?.Length ?? 0);
            if (output == IntPtr.Zero) throw new ArgumentNullException(nameof(output));
            WebPHeaders h = ParseForDecode(data!, 0, data!.Length);
            DecodeParsed(data, 0, data.Length, h, (byte*)output, outputLength, stride, format, options);
            return new WebPInfo(h.Width, h.Height, h.HasAlpha, h.HasAnimation, h.Compression);
        }

        // ---------------------------------------------------------------- helpers

        /// <summary>True if the data starts like a WebP file ("RIFF", size, "WEBP"). Doesn't validate the rest.</summary>
        public static bool IsWebP(ReadOnlySpan<byte> data) =>
            data.Length >= 12 &&
            data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
            data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P';

        /// <summary>
        /// The size a decode with <paramref name="options"/> produces: the image's size, or the crop's, then scaled if
        /// asked (a 0 ScaledWidth or ScaledHeight keeps the aspect ratio, rounding up, as libwebp).
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The crop is outside the image, or the scaled size is invalid.</exception>
        public static void GetOutputSize(WebPInfo info, WebPDecodeOptions? options, out int width, out int height) =>
            OutputSize(info.Width, info.Height, options, out width, out height);

        /// <summary>
        /// ScaledWidth/ScaledHeight that fit the image inside maxSize x maxSize, keeping the aspect ratio and never
        /// enlarging: both 0 (no scaling) if it already fits. For <see cref="WebPDecodeOptions"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxSize"/> isn't positive.</exception>
        public static void FitWithin(WebPInfo info, int maxSize, out int scaledWidth, out int scaledHeight) =>
            FitWithin(info.Width, info.Height, maxSize, out scaledWidth, out scaledHeight);

        /// <summary>
        /// As <see cref="FitWithin(WebPInfo, int, out int, out int)"/>, for a decode with <paramref name="options"/>'
        /// crop: the cropped part is what has to fit (scaling applies after cropping).
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxSize"/> isn't positive, or the crop is outside the image.</exception>
        public static void FitWithin(WebPInfo info, WebPDecodeOptions? options, int maxSize, out int scaledWidth, out int scaledHeight)
        {
            int w = info.Width, h = info.Height;
            CropRequest crop = CropRequest.From(options);
            if (crop.Use && crop.CheckBuffer(w, h))
            {
                w = crop.W;
                h = crop.H;
            }
            FitWithin(w, h, maxSize, out scaledWidth, out scaledHeight);
        }

        static void FitWithin(int width, int height, int maxSize, out int scaledWidth, out int scaledHeight)
        {
            if (maxSize <= 0) throw new ArgumentOutOfRangeException(nameof(maxSize));
            scaledWidth = scaledHeight = 0;
            if (width <= maxSize && height <= maxSize) return;
            if (width >= height)
            {
                scaledWidth = maxSize;
                scaledHeight = (int)Math.Max(1, ((long)height * maxSize + width / 2) / width);
            }
            else
            {
                scaledHeight = maxSize;
                scaledWidth = (int)Math.Max(1, ((long)width * maxSize + height / 2) / height);
            }
        }

        // ---------------------------------------------------------------- internals

        static bool IsScaling(WebPDecodeOptions? options) =>
            options != null && (options.ScaledWidth != 0 || options.ScaledHeight != 0);

        // WebPAllocateDecBuffer's size: crop (corner snapped to even, as the buffer check does), then scale.
        static void OutputSize(int width, int height, WebPDecodeOptions? options, out int outWidth, out int outHeight)
        {
            CropRequest crop = CropRequest.From(options);
            if (crop.Use && crop.CheckBuffer(width, height))
            {
                width = crop.W;
                height = crop.H;
            }
            outWidth = width;
            outHeight = height;
            if (!IsScaling(options)) return;
            int w = options!.ScaledWidth, h = options.ScaledHeight;
            if (!WebPRescaler.GetScaledDimensions(width, height, ref w, ref h))
                throw new ArgumentOutOfRangeException("options", "Invalid ScaledWidth/ScaledHeight.");
            outWidth = w;
            outHeight = h;
        }

        // Largest byte[] .NET allows.
        const long MaxArrayBytes = 0x7FFFFFC7;

        static void CheckRange(byte[]? data, int offset, int count)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (offset < 0 || count < 0 || offset > data.Length - count) throw new ArgumentOutOfRangeException(nameof(offset));
        }

        static WebPHeaders ParseForDecode(byte[] data, int offset, int count)
        {
            WebPStatus status = Container.ParseHeaders(data, offset, count, false, out WebPHeaders h);
            if (status != WebPStatus.Ok) throw new WebPDecodeException(status);
            return h;
        }

        static unsafe void DecodeParsed(byte[] data, int offset, int count, in WebPHeaders h, byte* output, long outputLength, int stride, WebPPixelFormat format, WebPDecodeOptions? options)
        {
            options ??= WebPDecodeOptions.Default;
            OutputSize(h.Width, h.Height, options, out int outWidth, out int outHeight);
            bool scaled = IsScaling(options);
            if (stride == 0) stride = outWidth * BytesPerPixel(format);
            var sink = new PixelSink(output, outputLength, stride, outWidth, outHeight, format, options.FlipVertically);
            CropRequest crop = CropRequest.From(options);
            if (h.HasAnimation)
            {
                // The canvas is RGBA, so the crop's corner isn't snapped (as for lossless).
                CropWindow win = crop.Resolve(h.Width, h.Height, snapEven: false);
                if (scaled) DecodeFirstAnimationFrameScaled(data, offset, count, h, win, sink, options);
                else DecodeFirstAnimationFrame(data, offset, count, h, win, sink, options);
                return;
            }
            DecodeFrame(data, h.Offset, h.CompressedSize, h.IsLossless, h.AlphaOffset, h.AlphaSize, sink, options, scaled, crop);
        }

        /// <summary>
        /// A scaled still decode of an animation: the crop window of the first frame's canvas, rescaled as libwebp's
        /// lossless decoder rescales (premultiply, rescale, unpremultiply), then premultiplied if asked.
        /// </summary>
        static void DecodeFirstAnimationFrameScaled(byte[] data, int offset, int count, in WebPHeaders h, CropWindow win, PixelSink sink, WebPDecodeOptions options)
        {
            var anim = new WebPAnimationDecoder(data, offset, count, WebPPixelFormat.Rgba32, false);
            if (anim.CanvasWidth != h.Width || anim.CanvasHeight != h.Height) throw new WebPDecodeException(WebPStatus.BitstreamError);
            anim.DecodeNextFrame();
            ReadOnlySpan<byte> canvas = anim.Canvas;
            int w = win.Width, ht = win.Height, canvasStride = anim.CanvasWidth * 4;
            uint[] argb = new uint[(long)w * ht];
            for (int y = 0, i = 0; y < ht; y++)
            {
                int o = (win.Top + y) * canvasStride + win.Left * 4;
                for (int x = 0; x < w; x++, i++, o += 4)
                    argb[i] = (uint)canvas[o + 3] << 24 | (uint)canvas[o] << 16 | (uint)canvas[o + 1] << 8 | canvas[o + 2];
            }
            new ArgbRescaler(w, ht, sink).AddRows(argb, 0, ht);
            if (options.PremultiplyAlpha) sink.PremultiplyAll();
        }

        /// <summary>A still decode of an animation gives its first frame, composited on the canvas (then cropped).</summary>
        static void DecodeFirstAnimationFrame(byte[] data, int offset, int count, in WebPHeaders h, CropWindow win, PixelSink sink, WebPDecodeOptions options)
        {
            bool bgra = sink.Format == WebPPixelFormat.Bgra32;
            var anim = new WebPAnimationDecoder(data, offset, count, bgra ? WebPPixelFormat.Bgra32 : WebPPixelFormat.Rgba32, options.PremultiplyAlpha);
            if (anim.CanvasWidth != h.Width || anim.CanvasHeight != h.Height ||
                win.Width != sink.Width || win.Height != sink.Height) throw new WebPDecodeException(WebPStatus.BitstreamError);
            anim.DecodeNextFrame();
            ReadOnlySpan<byte> canvas = anim.Canvas;
            int canvasStride = anim.CanvasWidth * 4;
            int srcStride = sink.Width * 4;
            for (int y = 0; y < sink.Height; y++)
            {
                ReadOnlySpan<byte> src = canvas.Slice((win.Top + y) * canvasStride + win.Left * 4, srcStride);
                Span<byte> dst = sink.Row(y);
                switch (sink.Format)
                {
                    case WebPPixelFormat.Rgba32:
                    case WebPPixelFormat.Bgra32:
                        src.CopyTo(dst);
                        break;
                    case WebPPixelFormat.Argb32:
                        for (int i = 0, o = 0; o < srcStride; i += 4, o += 4) { dst[i] = src[o + 3]; dst[i + 1] = src[o]; dst[i + 2] = src[o + 1]; dst[i + 3] = src[o + 2]; }
                        break;
                    case WebPPixelFormat.Rgb24:
                        for (int i = 0, o = 0; o < srcStride; i += 3, o += 4) { dst[i] = src[o]; dst[i + 1] = src[o + 1]; dst[i + 2] = src[o + 2]; }
                        break;
                    case WebPPixelFormat.Bgr24:
                        for (int i = 0, o = 0; o < srcStride; i += 3, o += 4) { dst[i] = src[o + 2]; dst[i + 1] = src[o + 1]; dst[i + 2] = src[o]; }
                        break;
                }
            }
        }

        /// <summary>Decodes one VP8/VP8L bitstream (plus optional ALPH) into a sink. Shared with the animation decoder.</summary>
        internal static void DecodeFrame(byte[] data, int offset, int size, bool isLossless, int alphaOffset, int alphaSize, PixelSink sink, WebPDecodeOptions options, bool scaled = false, CropRequest crop = default)
        {
            if (isLossless)
            {
                Lossless.VP8LDecoder.DecodeImage(data, offset, size, sink, scaled, crop);
            }
            else
            {
                Lossy.VP8Decoder.DecodeImage(data, offset, size, data, alphaOffset, alphaSize, sink, options.FancyUpsampling, scaled, crop);
            }
            if (options.PremultiplyAlpha) sink.PremultiplyAll();
        }
    }
}
