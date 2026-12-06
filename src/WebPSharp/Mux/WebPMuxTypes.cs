// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/webp/mux.h and src/webp/mux_types.h.

using System;

namespace WebPSharp
{
    /// <summary>Why a mux operation failed (libwebp's WebPMuxError).</summary>
    public enum WebPMuxError
    {
        Ok = 1,
        NotFound = 0,
        InvalidArgument = -1,
        BadData = -2,
        MemoryError = -3,
        NotEnoughData = -4,
    }

    /// <summary>
    /// Thrown when a WebP container can't be parsed or written: the <see cref="Error"/> says why. BadData and
    /// NotEnoughData mean the input isn't a valid WebP file (or image bitstream); InvalidArgument from
    /// <see cref="WebPMux.Assemble"/> means the mux's contents wouldn't make a valid file.
    /// </summary>
    public sealed class WebPMuxException : WebPException
    {
        /// <summary>Why the operation failed (libwebp's WebPMuxError).</summary>
        public WebPMuxError Error { get; }

        public WebPMuxException(WebPMuxError error, string? message = null)
            : base(message ?? DefaultMessage(error))
        {
            Error = error;
        }

        static string DefaultMessage(WebPMuxError error) => error switch
        {
            WebPMuxError.NotFound => "Not found.",
            WebPMuxError.InvalidArgument => "Invalid argument, or the result would not be a valid WebP.",
            WebPMuxError.BadData => "The WebP data is corrupt or not WebP.",
            WebPMuxError.MemoryError => "Out of memory.",
            WebPMuxError.NotEnoughData => "The WebP data is truncated.",
            _ => "Mux operation failed (" + error + ").",
        };
    }

    /// <summary>Chunk kinds (libwebp's WebPChunkId).</summary>
    public enum WebPChunkId
    {
        Vp8x = 0,
        Iccp,
        Anim,
        Anmf,
        /// <summary>Deprecated (was FRGM).</summary>
        Deprecated,
        Alpha,
        /// <summary>VP8 or VP8L.</summary>
        Image,
        Exif,
        Xmp,
        Unknown,
        Nil,
    }

    /// <summary>VP8X feature flags (libwebp's WebPFeatureFlags).</summary>
    [Flags]
    public enum WebPFeatureFlags : uint
    {
        None = 0,
        Animation = 0x00000002,
        Xmp = 0x00000004,
        Exif = 0x00000008,
        Alpha = 0x00000010,
        Iccp = 0x00000020,
        AllValid = 0x0000003e,
    }

    /// <summary>What happens to a frame's area once it has been shown (libwebp's WebPMuxAnimDispose).</summary>
    public enum WebPAnimationDispose
    {
        /// <summary>Leave the canvas as it is.</summary>
        None = 0,
        /// <summary>Clear the frame's rectangle to transparent.</summary>
        Background = 1,
    }

    /// <summary>How a frame is drawn over the canvas (libwebp's WebPMuxAnimBlend).</summary>
    public enum WebPAnimationBlend
    {
        /// <summary>Alpha-blend onto the canvas.</summary>
        Blend = 0,
        /// <summary>Replace the rectangle.</summary>
        NoBlend = 1,
    }

    /// <summary>
    /// A frame for <see cref="WebPMux.PushFrame"/>, or the image or frame <see cref="WebPMux.GetFrame"/> returns
    /// (libwebp's WebPMuxFrameInfo).
    /// </summary>
    public sealed class WebPMuxFrame
    {
        /// <summary>
        /// The image: a raw VP8/VP8L bitstream or a single-image .webp file. GetFrame returns a complete .webp file
        /// (RIFF, plus VP8X and ALPH if the frame has an alpha chunk).
        /// </summary>
        public byte[] Bitstream { get; set; } = Array.Empty<byte>();
        /// <summary>X offset on the canvas (snapped down to even).</summary>
        public int XOffset { get; set; }
        /// <summary>Y offset on the canvas (snapped down to even).</summary>
        public int YOffset { get; set; }
        /// <summary>Duration in milliseconds.</summary>
        public int Duration { get; set; }
        /// <summary><see cref="WebPChunkId.Anmf"/> for an animation frame, <see cref="WebPChunkId.Image"/> for a still image.</summary>
        public WebPChunkId Id { get; set; } = WebPChunkId.Anmf;
        public WebPAnimationDispose Dispose { get; set; }
        public WebPAnimationBlend Blend { get; set; }
    }

    /// <summary>Global animation settings (libwebp's WebPMuxAnimParams).</summary>
    public struct WebPMuxAnimParams
    {
        /// <summary>
        /// Canvas background colour as stored in the ANIM chunk: bits 0-7 blue, 8-15 green, 16-23 red, 24-31 alpha
        /// (i.e. 0xAARRGGBB). A hint only: decoders needn't paint it.
        /// </summary>
        public uint BackgroundColor;
        /// <summary>Number of times to play, 0 = forever.</summary>
        public int LoopCount;

        public WebPMuxAnimParams(uint backgroundColor, int loopCount)
        {
            BackgroundColor = backgroundColor;
            LoopCount = loopCount;
        }
    }
}
