// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/webp_enc.c (WebPEncode).

using System;
using WebPSharp.Encoder;

namespace WebPSharp
{
    /// <summary>
    /// Encodes images to WebP, lossy or lossless. Thread-safe: every call is independent.
    /// With the same pixels and settings the output is byte-identical to libwebp's (cwebp's).
    /// Errors throw <see cref="WebPEncodeException"/>.
    /// </summary>
    public static class WebPEncoder
    {
        public const int MaxDimension = 16383;

        /// <summary>
        /// Encodes pixels to a complete .webp file. <paramref name="stride"/> is bytes per row (0 = tightly packed).
        /// <paramref name="flipVertically"/> reads the rows bottom-up, as Unity's textures store them.
        /// </summary>
        public static byte[] Encode(ReadOnlySpan<byte> pixels, int width, int height, WebPPixelFormat format,
                                    WebPEncoderOptions? options = null, int stride = 0, bool flipVertically = false)
        {
            options ??= new WebPEncoderOptions();
            if (!options.IsValid()) throw new WebPEncodeException(WebPEncodeError.InvalidConfiguration);
            if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
                throw new WebPEncodeException(WebPEncodeError.BadDimension);
            int rowBytes = width * WebPDecoder.BytesPerPixel(format);
            if (stride == 0) stride = rowBytes;
            if (stride < rowBytes) throw new ArgumentException("Stride is smaller than a row.", nameof(stride));
            if ((long)stride * (height - 1) + rowBytes > pixels.Length) throw new ArgumentException("Pixel buffer is too small.", nameof(pixels));

            WebPPicture pic = WebPPicture.ImportArgb(pixels, width, height, stride, format, flipVertically);
            var writer = new WebPWriter();
            Encode(options, pic, writer);
            return writer.ToArray();
        }

        /// <summary>
        /// As <see cref="Encode(ReadOnlySpan{byte}, int, int, WebPPixelFormat, WebPEncoderOptions?, int, bool)"/>, with
        /// an ICC profile, EXIF and/or XMP added: the bytes are cwebp -metadata all's (VP8X, ICCP, image, EXIF, XMP).
        /// Null or empty fields are left out; null <paramref name="metadata"/> writes none.
        /// </summary>
        public static byte[] Encode(ReadOnlySpan<byte> pixels, int width, int height, WebPPixelFormat format,
                                    WebPEncoderOptions? options, WebPMetadata? metadata, int stride = 0, bool flipVertically = false)
        {
            byte[] webp = Encode(pixels, width, height, format, options, stride, flipVertically);
            return WebPMetadata.WriteWebPWithMetadata(webp, width, height, metadata);
        }

        /// <summary>
        /// Lossless encode at an effort level 0 (fastest) to 9 (smallest), as cwebp -lossless -z.
        /// Every visible pixel is kept exactly; with <paramref name="exact"/> false (libwebp's default) the colour under
        /// fully transparent pixels is not, as it's simplified to compress better. Pass true to keep it.
        /// </summary>
        public static byte[] EncodeLossless(ReadOnlySpan<byte> pixels, int width, int height, WebPPixelFormat format,
                                            int level = 6, int stride = 0, bool flipVertically = false, bool exact = false)
        {
            WebPEncoderOptions options = WebPEncoderOptions.LosslessPreset(level);
            options.Exact = exact;
            return Encode(pixels, width, height, format, options, stride, flipVertically);
        }

        /// <summary>Port of WebPEncode: options and dimensions already validated.</summary>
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
