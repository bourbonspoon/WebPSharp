// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/webp/encode.h (WebPConfig, WebPEncodingError) and src/enc/config_enc.c.

using System;

namespace WebPSharp
{
    /// <summary>
    /// Why an encode failed (libwebp's WebPEncodingError): <see cref="WebPEncodeException.Error"/>. InvalidConfiguration
    /// and UserAbort are kept for parity but not thrown: invalid options throw <see cref="ArgumentException"/>, and a
    /// cancelled encode throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public enum WebPEncodeError
    {
        Ok = 0,
        OutOfMemory,
        BitstreamOutOfMemory,
        NullParameter,
        InvalidConfiguration,
        BadDimension,
        Partition0Overflow,
        PartitionOverflow,
        BadWrite,
        FileTooBig,
        UserAbort,
    }

    /// <summary>Thrown when an image can't be encoded: the <see cref="Error"/> says why.</summary>
    public sealed class WebPEncodeException : WebPException
    {
        /// <summary>Why the encode failed (libwebp's WebPEncodingError).</summary>
        public WebPEncodeError Error { get; }

        public WebPEncodeException(WebPEncodeError error, string? message = null)
            : base(message ?? DefaultMessage(error))
        {
            Error = error;
        }

        static string DefaultMessage(WebPEncodeError error) => error switch
        {
            WebPEncodeError.OutOfMemory => "Out of memory.",
            WebPEncodeError.BitstreamOutOfMemory => "Out of memory while flushing the bitstream.",
            WebPEncodeError.InvalidConfiguration => "Invalid encoder options.",
            WebPEncodeError.BadDimension => "Width and height must be 1 to 16383.",
            WebPEncodeError.Partition0Overflow => "Partition 0 is too big to fit 512k: try a lower quality, or PartitionLimit.",
            WebPEncodeError.PartitionOverflow => "A partition is too big to fit 16M.",
            WebPEncodeError.FileTooBig => "The file would be bigger than 4GB.",
            _ => "WebP encoding failed (" + error + ").",
        };
    }

    /// <summary>Starting points for lossy settings (libwebp's WebPPreset, cwebp -preset).</summary>
    public enum WebPPreset
    {
        Default = 0,
        /// <summary>Digital picture, like a portrait or indoor shot.</summary>
        Picture,
        /// <summary>Outdoor photograph with natural lighting.</summary>
        Photo,
        /// <summary>Hand or line drawing, with high-contrast details.</summary>
        Drawing,
        /// <summary>Small, colourful image.</summary>
        Icon,
        /// <summary>Text-like.</summary>
        Text,
    }

    /// <summary>Hint about the image's content (lossless only, libwebp's WebPImageHint).</summary>
    public enum WebPImageHint
    {
        Default = 0,
        Picture,
        Photo,
        Graph,
    }

    /// <summary>
    /// Encoder settings: libwebp's WebPConfig, field for field. The defaults are libwebp's (and cwebp's):
    /// lossy, quality 75, method 4. Use <see cref="FromPreset"/> or <see cref="LosslessPreset"/> for the usual starting points.
    /// </summary>
    public sealed class WebPEncoderOptions
    {
        /// <summary>Lossless (VP8L) instead of lossy (VP8).</summary>
        public bool Lossless { get; set; }
        /// <summary>0-100. Lossy: visual quality. Lossless: effort (0 fastest, 100 smallest).</summary>
        public float Quality { get; set; } = 75;
        /// <summary>0 (fast) to 6 (slower, smaller).</summary>
        public int Method { get; set; } = 4;
        public WebPImageHint ImageHint { get; set; }
        /// <summary>If non-zero, the size in bytes to aim for (lossy). Takes precedence over Quality.</summary>
        public int TargetSize { get; set; }
        /// <summary>If non-zero, the PSNR to aim for (lossy). Takes precedence over TargetSize.</summary>
        public float TargetPsnr { get; set; }
        /// <summary>Maximum number of segments, 1-4.</summary>
        public int Segments { get; set; } = 4;
        /// <summary>Spatial noise shaping, 0 (off) to 100.</summary>
        public int SnsStrength { get; set; } = 50;
        /// <summary>Loop filter strength, 0 (off) to 100.</summary>
        public int FilterStrength { get; set; } = 60;
        /// <summary>Loop filter sharpness, 0 (sharpest filtering) to 7 (least).</summary>
        public int FilterSharpness { get; set; }
        /// <summary>0 = simple, 1 = strong.</summary>
        public int FilterType { get; set; } = 1;
        /// <summary>Choose the filter strength automatically.</summary>
        public bool AutoFilter { get; set; }
        /// <summary>Compress the alpha plane (with lossless). Off stores it raw.</summary>
        public bool AlphaCompression { get; set; } = true;
        /// <summary>Alpha plane prediction: 0 none, 1 fast, 2 best.</summary>
        public int AlphaFiltering { get; set; } = 1;
        /// <summary>0 (smallest) to 100 (lossless alpha).</summary>
        public int AlphaQuality { get; set; } = 100;
        /// <summary>Entropy-analysis passes, 1-10.</summary>
        public int Pass { get; set; } = 1;
        /// <summary>Bit 0: segment smoothing. Bit 1: pseudo-random dithering. Bit 2: sharp YUV. 0-7.</summary>
        public int Preprocessing { get; set; }
        /// <summary>log2 of the number of token partitions, 0-3.</summary>
        public int Partitions { get; set; }
        /// <summary>Quality degradation allowed to fit the 512k limit on mode coding, 0-100.</summary>
        public int PartitionLimit { get; set; }
        /// <summary>Remap parameters to give sizes similar to JPEG's at the same quality.</summary>
        public bool EmulateJpegSize { get; set; }
        /// <summary>Use less memory, more CPU.</summary>
        public bool LowMemory { get; set; }
        /// <summary>Near-lossless preprocessing: 0 (most loss) to 100 (off).</summary>
        public int NearLossless { get; set; } = 100;
        /// <summary>
        /// Keep the RGB values under fully transparent pixels. Off (libwebp's default) they're simplified to compress
        /// better - so even Lossless output only matches the input exactly where alpha &gt; 0 unless this is set.
        /// </summary>
        public bool Exact { get; set; }
        /// <summary>Sharper (slower) RGB to YUV conversion for lossy.</summary>
        public bool UseSharpYuv { get; set; }
        /// <summary>Minimum and maximum quality the size/PSNR search may use.</summary>
        public int QMin { get; set; }
        public int QMax { get; set; } = 100;

        // libwebp fields that don't change the output here: thread_level (no threads), show_compressed
        // (only for statistics), use_delta_palette (reserved).

        /// <summary>Lossy settings for a kind of picture, as cwebp -preset (WebPConfigPreset).</summary>
        public static WebPEncoderOptions FromPreset(WebPPreset preset, float quality = 75)
        {
            var o = new WebPEncoderOptions { Quality = quality };
            switch (preset)
            {
                case WebPPreset.Picture:
                    o.SnsStrength = 80; o.FilterSharpness = 4; o.FilterStrength = 35; o.Preprocessing &= ~2;
                    break;
                case WebPPreset.Photo:
                    o.SnsStrength = 80; o.FilterSharpness = 3; o.FilterStrength = 30; o.Preprocessing |= 2;
                    break;
                case WebPPreset.Drawing:
                    o.SnsStrength = 25; o.FilterSharpness = 6; o.FilterStrength = 10;
                    break;
                case WebPPreset.Icon:
                    o.SnsStrength = 0; o.FilterStrength = 0; o.Preprocessing &= ~2;
                    break;
                case WebPPreset.Text:
                    o.SnsStrength = 0; o.FilterStrength = 0; o.Preprocessing &= ~2; o.Segments = 2;
                    break;
            }
            return o;
        }

        static readonly (int Method, int Quality)[] LosslessPresets =
            { (0, 0), (1, 20), (2, 25), (3, 30), (3, 50), (4, 50), (4, 75), (4, 90), (5, 90), (6, 100) };

        /// <summary>Lossless at an effort level 0 (fastest) to 9 (smallest), as cwebp -z (WebPConfigLosslessPreset).</summary>
        public static WebPEncoderOptions LosslessPreset(int level = 6)
        {
            if (level < 0 || level > 9) throw new ArgumentOutOfRangeException(nameof(level), "Level is 0 to 9.");
            return new WebPEncoderOptions { Lossless = true, Method = LosslessPresets[level].Method, Quality = LosslessPresets[level].Quality };
        }

        /// <summary>True if every setting is in range (WebPValidateConfig).</summary>
        public bool IsValid() =>
            Quality >= 0 && Quality <= 100 &&
            TargetSize >= 0 &&
            TargetPsnr >= 0 &&
            Method >= 0 && Method <= 6 &&
            Segments >= 1 && Segments <= 4 &&
            SnsStrength >= 0 && SnsStrength <= 100 &&
            FilterStrength >= 0 && FilterStrength <= 100 &&
            FilterSharpness >= 0 && FilterSharpness <= 7 &&
            FilterType >= 0 && FilterType <= 1 &&
            Pass >= 1 && Pass <= 10 &&
            QMin >= 0 && QMax <= 100 && QMin <= QMax &&
            Preprocessing >= 0 && Preprocessing <= 7 &&
            Partitions >= 0 && Partitions <= 3 &&
            PartitionLimit >= 0 && PartitionLimit <= 100 &&
            AlphaFiltering >= 0 && AlphaFiltering <= 2 &&
            AlphaQuality >= 0 && AlphaQuality <= 100 &&
            NearLossless >= 0 && NearLossless <= 100 &&
            ImageHint >= WebPImageHint.Default && ImageHint <= WebPImageHint.Graph;

        internal WebPEncoderOptions Clone() => (WebPEncoderOptions)MemberwiseClone();
    }
}
