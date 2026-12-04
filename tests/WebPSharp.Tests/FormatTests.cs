using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>Every output format, flipping and premultiplying, checked against the RGBA reference.</summary>
    public class FormatTests
    {
        public static IEnumerable<object[]> Files() => new[]
        {
            new object[] { "conformance/lossy_alpha1.webp" },
            new object[] { "conformance/lossless_vec_2_7.webp" },
            new object[] { "generated/alpha_exact_lossless.webp" },
            new object[] { "generated/photo_odd.webp" },
            new object[] { "generated/grid_odd_lossless.webp" },
            new object[] { "generated/anim_mixed.webp" },
        };

        static (int W, int H, byte[] Rgba) Reference(string name)
        {
            string path = TestData.PathOf(name);
            string pam = Path.ChangeExtension(path, ".pam");
            if (!File.Exists(pam)) pam = Path.Combine(Path.ChangeExtension(path, ".frames"), "dump_0000.pam");
            return TestData.ReadPam(pam);
        }

        static byte[] Convert(byte[] rgba, int w, int h, WebPPixelFormat format, bool flip, bool premultiply)
        {
            int bpp = WebPDecoder.BytesPerPixel(format);
            byte[] output = new byte[w * h * bpp];
            for (int y = 0; y < h; y++)
            {
                int dy = flip ? h - 1 - y : y;
                for (int x = 0; x < w; x++)
                {
                    int s = (y * w + x) * 4, d = (dy * w + x) * bpp;
                    byte r = rgba[s], g = rgba[s + 1], b = rgba[s + 2], a = rgba[s + 3];
                    if (premultiply && bpp == 4 && a != 255)
                    {
                        uint m = a * 32897u;
                        r = (byte)((r * m) >> 23); g = (byte)((g * m) >> 23); b = (byte)((b * m) >> 23);
                    }
                    byte[] px = format switch
                    {
                        WebPPixelFormat.Rgba32 => new[] { r, g, b, a },
                        WebPPixelFormat.Bgra32 => new[] { b, g, r, a },
                        WebPPixelFormat.Argb32 => new[] { a, r, g, b },
                        WebPPixelFormat.Rgb24 => new[] { r, g, b },
                        _ => new[] { b, g, r },
                    };
                    Array.Copy(px, 0, output, d, bpp);
                }
            }
            return output;
        }

        [Theory, MemberData(nameof(Files))]
        public void AllFormats(string name)
        {
            var (w, h, rgba) = Reference(name);
            byte[] data = File.ReadAllBytes(TestData.PathOf(name));
            foreach (WebPPixelFormat format in Enum.GetValues(typeof(WebPPixelFormat)))
            foreach (bool flip in new[] { false, true })
            foreach (bool premultiply in new[] { false, true })
            {
                if (premultiply && name.Contains("anim")) continue; // animation blends premultiplied: different maths
                var image = WebPDecoder.Decode(data, format, new WebPDecodeOptions { FlipVertically = flip, PremultiplyAlpha = premultiply });
                TestData.AssertPixelsEqual(Convert(rgba, w, h, format, flip, premultiply), image.Pixels, w, WebPDecoder.BytesPerPixel(format));
            }
        }

        [Fact]
        public void DecodesIntoPaddedStride()
        {
            const string name = "conformance/lossy_alpha1.webp";
            var (w, h, rgba) = Reference(name);
            int stride = w * 4 + 12;
            byte[] buffer = new byte[stride * h];
            for (int i = 0; i < buffer.Length; i++) buffer[i] = 0xAB;
            WebPDecoder.DecodeInto(File.ReadAllBytes(TestData.PathOf(name)), buffer, WebPPixelFormat.Rgba32, stride);
            for (int y = 0; y < h; y++)
            {
                Assert.True(buffer.AsSpan(y * stride, w * 4).SequenceEqual(rgba.AsSpan(y * w * 4, w * 4)), $"row {y}");
                Assert.True(buffer.AsSpan(y * stride + w * 4, 12).IndexOfAnyExcept((byte)0xAB) < 0, $"padding of row {y} was written");
            }
        }

        [Fact]
        public void RejectsSmallBuffer()
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf("conformance/test.webp"));
            Assert.Throws<ArgumentException>(() => WebPDecoder.DecodeInto(data, new byte[128 * 128 * 4 - 1]));
        }
    }
}
