// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/webp_enc.c (WebPEncode).

using System;
using System.Threading;
using WebPSharp.Encoder;

namespace WebPSharp
{
    /// <summary>
    /// Encodes images to WebP, lossy or lossless. Thread-safe: every call is independent.
    /// With the same pixels and settings the output is byte-identical to libwebp's (cwebp's).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Errors: invalid arguments or options throw <see cref="ArgumentException"/> (or a subclass); an image WebP can't
    /// hold (wider or taller than <see cref="MaxDimension"/>) or an encode that fails throws
    /// <see cref="WebPEncodeException"/>.
    /// </para>
    /// <para>
    /// Progress and cancellation (libwebp's progress hook): <c>progress</c> is told the percent done, 0 to 100,
    /// exactly as libwebp reports it to its hook (and cwebp -progress prints it): it never goes down, the steps are
    /// uneven, a value can repeat, and the last is 100. It is called synchronously on the encoding thread (a <see cref="Progress{T}"/> passes the values on to its
    /// SynchronizationContext itself). Cancelling <c>cancellationToken</c> stops the encode at its next progress point
    /// (with checks in between where those are far apart) and throws <see cref="OperationCanceledException"/>.
    /// Neither changes the output.
    /// </para>
    /// </remarks>
    public static class WebPEncoder
    {
        public const int MaxDimension = 16383;

        /// <summary>
        /// Encodes pixels to a complete .webp file. <paramref name="stride"/> is bytes per row (0 = tightly packed).
        /// <paramref name="flipVertically"/> reads the rows bottom-up, as Unity's textures store them. Null options
        /// means libwebp's defaults (lossy, quality 75). See the class remarks for <paramref name="progress"/> and
        /// <paramref name="cancellationToken"/>.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="options"/> are invalid (<see cref="WebPEncoderOptions.IsValid"/> is false), <paramref name="stride"/> is smaller than a row, or <paramref name="pixels"/> is too small.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="width"/> or <paramref name="height"/> isn't positive.</exception>
        /// <exception cref="WebPEncodeException">The image is wider or taller than <see cref="MaxDimension"/> (BadDimension), or the encode failed.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public static byte[] Encode(ReadOnlySpan<byte> pixels, int width, int height, WebPPixelFormat format,
                                    WebPEncoderOptions? options = null, int stride = 0, bool flipVertically = false,
                                    IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            options ??= new WebPEncoderOptions();
            if (!options.IsValid()) throw new ArgumentException("A WebPEncoderOptions setting is out of range (see IsValid).", nameof(options));
            if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive.");
            if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");
            if (width > MaxDimension || height > MaxDimension) throw new WebPEncodeException(WebPEncodeError.BadDimension);
            int rowBytes = width * WebPDecoder.BytesPerPixel(format);
            if (stride == 0) stride = rowBytes;
            if (stride < rowBytes) throw new ArgumentException("Stride is smaller than a row.", nameof(stride));
            if ((long)stride * (height - 1) + rowBytes > pixels.Length) throw new ArgumentException("Pixel buffer is too small.", nameof(pixels));
            cancellationToken.ThrowIfCancellationRequested();

            WebPPicture pic = WebPPicture.ImportArgb(pixels, width, height, stride, format, flipVertically);
            pic.Progress = progress;
            pic.CancellationToken = cancellationToken;
            var writer = new WebPWriter();
            try
            {
                Encode(options, pic, writer);
            }
            catch (WebPEncodeException e) when (e.Error == WebPEncodeError.UserAbort)
            {
                throw new OperationCanceledException("The encode was cancelled.", e, cancellationToken);
            }
            return writer.ToArray();
        }

        /// <summary>
        /// As <see cref="Encode(ReadOnlySpan{byte}, int, int, WebPPixelFormat, WebPEncoderOptions?, int, bool, IProgress{int}?, CancellationToken)"/>,
        /// with an ICC profile, EXIF and/or XMP added: the bytes are cwebp -metadata all's (VP8X, ICCP, image, EXIF, XMP).
        /// Null or empty fields are left out; null <paramref name="metadata"/> writes none.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="options"/> are invalid, <paramref name="stride"/> is smaller than a row, or <paramref name="pixels"/> is too small.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="width"/> or <paramref name="height"/> isn't positive.</exception>
        /// <exception cref="WebPEncodeException">The image is too big for WebP, or the encode failed (FileTooBig: the metadata would make the file bigger than 4GB).</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public static byte[] Encode(ReadOnlySpan<byte> pixels, int width, int height, WebPPixelFormat format,
                                    WebPEncoderOptions? options, WebPMetadata? metadata, int stride = 0, bool flipVertically = false,
                                    IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            byte[] webp = Encode(pixels, width, height, format, options, stride, flipVertically, progress, cancellationToken);
            return WebPMetadata.WriteWebPWithMetadata(webp, width, height, metadata);
        }

        /// <summary>
        /// Lossless encode at an effort level 0 (fastest) to 9 (smallest), as cwebp -lossless -z.
        /// Every visible pixel is kept exactly; with <paramref name="exact"/> false (libwebp's default) the colour under
        /// fully transparent pixels is not, as it's simplified to compress better. Pass true to keep it.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> isn't 0 to 9, or <paramref name="width"/> or <paramref name="height"/> isn't positive.</exception>
        /// <exception cref="ArgumentException"><paramref name="stride"/> is smaller than a row, or <paramref name="pixels"/> is too small.</exception>
        /// <exception cref="WebPEncodeException">The image is too big for WebP, or the encode failed.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public static byte[] EncodeLossless(ReadOnlySpan<byte> pixels, int width, int height, WebPPixelFormat format,
                                            int level = 6, int stride = 0, bool flipVertically = false, bool exact = false,
                                            IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            WebPEncoderOptions options = WebPEncoderOptions.LosslessPreset(level);
            options.Exact = exact;
            return Encode(pixels, width, height, format, options, stride, flipVertically, progress, cancellationToken);
        }

        /// <summary>
        /// Port of WebPEncode: options and dimensions already validated. Throws <see cref="WebPEncodeException"/> on
        /// failure, with UserAbort when pic's progress hook asked to stop.
        /// </summary>
        internal static void Encode(WebPEncoderOptions config, WebPPicture pic, WebPWriter writer)
        {
            bool ok;
            if (!config.Lossless)
            {
                // Lossy owns the rest of WebPEncode's lossy branch: ARGB -> YUVA (plain, dithered or sharp),
                // WebPCleanupTransparentArea when !Exact, analysis, coding, alpha and the container.
                ok = Lossy.VP8Encoder.Encode(config, pic, writer);
            }
            else
            {
                if (!config.Exact) PictureTools.ReplaceTransparentPixels(pic, 0x000000);
                ok = Lossless.VP8LEncoder.EncodeImage(config, pic, writer);
            }
            if (!ok) throw new WebPEncodeException(pic.ErrorCode == WebPEncodeError.Ok ? WebPEncodeError.OutOfMemory : pic.ErrorCode);
        }
    }
}
