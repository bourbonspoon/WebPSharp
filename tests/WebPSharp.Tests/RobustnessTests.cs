using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>Corrupt input must either decode or throw WebPException - never any other exception, never hang.</summary>
    public class RobustnessTests
    {
        public static IEnumerable<object[]> Files() => new[]
        {
            new object[] { "conformance/lossy_alpha2.webp" },
            new object[] { "conformance/lossless_vec_1_13.webp" },
            new object[] { "conformance/small_31x13.webp" },
            new object[] { "generated/alpha_none_raw.webp" },
            new object[] { "generated/anim_mixed.webp" },
            new object[] { "generated/anim_lossless_alpha.webp" },
        };

        static void DecodeAnyway(byte[] data)
        {
            try
            {
                WebPDecoder.Decode(data);
            }
            catch (WebPException) { }
            try
            {
                // Scaled: a downscale (loop filter bypassed) and an odd upscale.
                WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, new WebPDecodeOptions { ScaledWidth = 7 });
                WebPDecoder.Decode(data, WebPPixelFormat.Bgra32, new WebPDecodeOptions { ScaledWidth = 301, ScaledHeight = 13, PremultiplyAlpha = true });
            }
            catch (WebPException) { }
            try
            {
                // Cropped: a window in the middle (odd corner), and the same window scaled.
                if (WebPDecoder.TryGetInfo(data, out var info) && info.Width > 2 && info.Height > 2)
                {
                    var crop = new WebPDecodeOptions
                    {
                        CropLeft = info.Width / 3 | 1, CropTop = info.Height / 3 | 1,
                        CropWidth = info.Width / 2, CropHeight = info.Height / 2,
                    };
                    WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, crop);
                    crop.ScaledWidth = 5;
                    crop.PremultiplyAlpha = true;
                    WebPDecoder.Decode(data, WebPPixelFormat.Argb32, crop);
                }
            }
            catch (WebPException) { }
            try
            {
                if (WebPDecoder.TryGetInfo(data, out var info) && info.HasAnimation)
                {
                    var anim = new WebPAnimationDecoder(data);
                    while (anim.DecodeNextFrame()) { }
                }
            }
            catch (WebPException) { }
        }

        [Theory, MemberData(nameof(Files))]
        public void SurvivesTruncation(string name)
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf(name));
            int step = Math.Max(1, data.Length / 150);
            for (int len = 0; len < data.Length; len += step) DecodeAnyway(data.AsSpan(0, len).ToArray());
        }

        [Theory, MemberData(nameof(Files))]
        public void SurvivesBitFlips(string name)
        {
            byte[] original = File.ReadAllBytes(TestData.PathOf(name));
            var random = new Random(name.GetHashCode() & 0xffff ^ 1234);
            for (int i = 0; i < 300; i++)
            {
                byte[] data = (byte[])original.Clone();
                int flips = 1 + random.Next(4);
                for (int f = 0; f < flips; f++)
                {
                    // Bias towards the headers, where a flip reaches the most code.
                    int pos = random.Next(2) == 0 ? random.Next(Math.Min(64, data.Length)) : random.Next(data.Length);
                    data[pos] ^= (byte)(1 << random.Next(8));
                }
                DecodeAnyway(data);
            }
        }
    }
}
