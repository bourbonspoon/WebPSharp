// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.

using System;

namespace WebPSharp
{
    /// <summary>
    /// Result of a decode, mirroring libwebp's VP8StatusCode: <see cref="WebPDecodeException.Status"/>. InvalidParam is
    /// kept for parity but not thrown: invalid decode options throw <see cref="ArgumentException"/>.
    /// </summary>
    public enum WebPStatus
    {
        Ok = 0,
        OutOfMemory = 1,
        InvalidParam = 2,
        BitstreamError = 3,
        UnsupportedFeature = 4,
        Suspended = 5,
        UserAbort = 6,
        NotEnoughData = 7,
    }

    /// <summary>
    /// The base of every WebPSharp failure that comes from the WebP data or the encoding itself: a file that can't be
    /// read (<see cref="WebPDecodeException"/>), an image that can't be encoded (<see cref="WebPEncodeException"/>) or
    /// a container that can't be parsed or written (<see cref="WebPMuxException"/>). Catch it to handle all three.
    /// </summary>
    /// <remarks>
    /// Mistakes in the call itself are not WebPExceptions but the usual .NET ones: <see cref="ArgumentException"/>
    /// (and <see cref="ArgumentNullException"/>, <see cref="ArgumentOutOfRangeException"/>) for invalid arguments or
    /// options - a buffer that's too small, a crop outside the image, a quality of 101 - and
    /// <see cref="InvalidOperationException"/> for a call the object's state doesn't allow. A cancelled encode throws
    /// <see cref="OperationCanceledException"/>.
    /// </remarks>
    public abstract class WebPException : Exception
    {
        protected WebPException(string message) : base(message) { }

        protected WebPException(string message, Exception? innerException) : base(message, innerException) { }
    }

    /// <summary>Thrown when WebP data can't be decoded or parsed: the <see cref="Status"/> says why.</summary>
    public sealed class WebPDecodeException : WebPException
    {
        /// <summary>Why the data couldn't be read (libwebp's VP8StatusCode).</summary>
        public WebPStatus Status { get; }

        public WebPDecodeException(WebPStatus status, string? message = null)
            : base(message ?? DefaultMessage(status))
        {
            Status = status;
        }

        static string DefaultMessage(WebPStatus status) => status switch
        {
            WebPStatus.OutOfMemory => "Out of memory.",
            WebPStatus.InvalidParam => "Invalid parameter.",
            WebPStatus.BitstreamError => "The WebP data is corrupt or not WebP.",
            WebPStatus.UnsupportedFeature => "The WebP data uses a feature that isn't supported.",
            WebPStatus.NotEnoughData => "The WebP data is truncated.",
            _ => "WebP decoding failed (" + status + ").",
        };
    }

    /// <summary>Byte layout of decoded pixels, in memory order.</summary>
    public enum WebPPixelFormat
    {
        /// <summary>R, G, B, A - Unity's TextureFormat.RGBA32.</summary>
        Rgba32,
        /// <summary>B, G, R, A - Unity's TextureFormat.BGRA32, System.Drawing's Format32bppArgb.</summary>
        Bgra32,
        /// <summary>A, R, G, B - Unity's TextureFormat.ARGB32.</summary>
        Argb32,
        /// <summary>R, G, B - alpha dropped.</summary>
        Rgb24,
        /// <summary>B, G, R - alpha dropped.</summary>
        Bgr24,
    }

    /// <summary>How the image data is compressed.</summary>
    public enum WebPCompression
    {
        /// <summary>Unknown or mixed (animations can mix both).</summary>
        Mixed = 0,
        Lossy = 1,
        Lossless = 2,
    }

    /// <summary>What a WebP file holds, read from its headers without decoding it.</summary>
    public readonly struct WebPInfo
    {
        public int Width { get; }
        public int Height { get; }
        public bool HasAlpha { get; }
        public bool HasAnimation { get; }
        public WebPCompression Compression { get; }

        public WebPInfo(int width, int height, bool hasAlpha, bool hasAnimation, WebPCompression compression)
        {
            Width = width;
            Height = height;
            HasAlpha = hasAlpha;
            HasAnimation = hasAnimation;
            Compression = compression;
        }

        public override string ToString() =>
            $"{Width}x{Height} {Compression}{(HasAlpha ? " alpha" : "")}{(HasAnimation ? " animated" : "")}";
    }

    /// <summary>Options for decoding. The defaults match libwebp's (and dwebp's).</summary>
    public sealed class WebPDecodeOptions
    {
        /// <summary>Write the bottom row first, as Unity's textures expect.</summary>
        public bool FlipVertically { get; set; }

        /// <summary>Multiply colour by alpha (premultiplied alpha). Ignored for formats without alpha.</summary>
        public bool PremultiplyAlpha { get; set; }

        /// <summary>Smooth chroma upsampling for lossy images (libwebp's default). Off is faster and blockier. Not used when scaling.</summary>
        public bool FancyUpsampling { get; set; } = true;

        /// <summary>
        /// Decode at this width instead of the image's own (libwebp's scaled_width): 0 = not scaled. If only one of
        /// ScaledWidth/ScaledHeight is set, the other follows the aspect ratio. Scaling happens while decoding, so a
        /// big image never exists at full size. Downscaling averages (box filter); upscaling is bilinear.
        /// See <see cref="WebPDecoder.FitWithin(WebPInfo, int, out int, out int)"/> and <see cref="WebPDecoder.GetOutputSize"/>.
        /// </summary>
        public int ScaledWidth { get; set; }

        /// <summary>
        /// Decode at this height (libwebp's scaled_height): 0 = not scaled, or follows ScaledWidth's aspect ratio.
        /// Negative sizes throw <see cref="ArgumentOutOfRangeException"/>.
        /// </summary>
        public int ScaledHeight { get; set; }

        /// <summary>
        /// Left edge of the part of the image to decode (libwebp's crop_left). Cropping is on when CropWidth and
        /// CropHeight are set (0 = no crop); the window must lie inside the image, or the decode throws
        /// <see cref="ArgumentOutOfRangeException"/>. Only the rows and macroblocks the
        /// window needs are decoded. Lossy images snap CropLeft and CropTop down to even values (their chroma is
        /// half-size), as libwebp does; the output is still CropWidth x CropHeight. Cropping happens before scaling:
        /// ScaledWidth/ScaledHeight then apply to the cropped part. A still decode of an animation crops its first
        /// frame as composited on the canvas.
        /// </summary>
        public int CropLeft { get; set; }

        /// <summary>Top edge of the part to decode (libwebp's crop_top). Snapped down to even for lossy images.</summary>
        public int CropTop { get; set; }

        /// <summary>Width of the part to decode (libwebp's crop_width): 0 = no crop.</summary>
        public int CropWidth { get; set; }

        /// <summary>Height of the part to decode (libwebp's crop_height): 0 = no crop.</summary>
        public int CropHeight { get; set; }

        internal static readonly WebPDecodeOptions Default = new WebPDecodeOptions();
    }

    /// <summary>A decoded image: tightly packed pixels, top row first unless decoded with FlipVertically.</summary>
    public sealed class WebPImage
    {
        public int Width { get; }
        public int Height { get; }
        public WebPPixelFormat Format { get; }
        public byte[] Pixels { get; }
        public int Stride => Width * WebPDecoder.BytesPerPixel(Format);

        public WebPImage(int width, int height, WebPPixelFormat format, byte[] pixels)
        {
            Width = width;
            Height = height;
            Format = format;
            Pixels = pixels;
        }
    }
}
