using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// Scaled decodes must match dwebp -resize exactly. Cases are in testdata/scaled/cases.txt
    /// (name|source|width height|extra dwebp flags), made by tools/make-scaled-testdata.sh.
    /// </summary>
    public class ScalingTests
    {
        public static IEnumerable<object[]> Cases()
        {
            string file = Path.Combine(TestData.Root, "scaled", "cases.txt");
            if (!File.Exists(file)) yield break;
            foreach (string line in File.ReadAllLines(file))
            {
                string[] p = line.Split('|');
                if (p.Length == 4) yield return new object[] { p[0], p[1], p[2], p[3] };
            }
        }

        static WebPDecodeOptions Options(string size, string extra, bool flip = false, bool premultiply = false)
        {
            string[] wh = size.Split(' ');
            return new WebPDecodeOptions
            {
                ScaledWidth = int.Parse(wh[0]),
                ScaledHeight = int.Parse(wh[1]),
                FancyUpsampling = !extra.Contains("-nofancy"),
                FlipVertically = flip,
                PremultiplyAlpha = premultiply,
            };
        }

        [Theory, MemberData(nameof(Cases))]
        public void MatchesDwebpResize(string name, string source, string size, string extra)
        {
            var (w, h, expected) = TestData.ReadPam(Path.Combine(TestData.Root, "scaled", name + ".pam"));
            byte[] data = File.ReadAllBytes(TestData.PathOf(source));
            var options = Options(size, extra);
            var image = WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options);
            Assert.Equal(w, image.Width);
            Assert.Equal(h, image.Height);
            TestData.AssertPixelsEqual(expected, image.Pixels, w);

            WebPDecoder.GetOutputSize(WebPDecoder.GetInfo(data), options, out int ow, out int oh);
            Assert.Equal((w, h), (ow, oh));
        }

        [Theory, MemberData(nameof(Cases))]
        public void OtherFormatsFlipAndPremultiply(string name, string source, string size, string extra)
        {
            var (w, h, rgba) = TestData.ReadPam(Path.Combine(TestData.Root, "scaled", name + ".pam"));
            byte[] data = File.ReadAllBytes(TestData.PathOf(source));
            foreach (WebPPixelFormat format in new[] { WebPPixelFormat.Bgra32, WebPPixelFormat.Argb32, WebPPixelFormat.Rgb24 })
            {
                var image = WebPDecoder.Decode(data, format, Options(size, extra, flip: true, premultiply: format == WebPPixelFormat.Argb32));
                int bpp = WebPDecoder.BytesPerPixel(format);
                byte[] expected = new byte[w * h * bpp];
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = (y * w + x) * 4, d = ((h - 1 - y) * w + x) * bpp;
                    byte r = rgba[s], g = rgba[s + 1], b = rgba[s + 2], a = rgba[s + 3];
                    if (format == WebPPixelFormat.Argb32 && a != 255)
                    {
                        uint m = a * 32897u;
                        r = (byte)((r * m) >> 23); g = (byte)((g * m) >> 23); b = (byte)((b * m) >> 23);
                    }
                    byte[] px = format switch
                    {
                        WebPPixelFormat.Bgra32 => new[] { b, g, r, a },
                        WebPPixelFormat.Argb32 => new[] { a, r, g, b },
                        _ => new[] { r, g, b },
                    };
                    Array.Copy(px, 0, expected, d, bpp);
                }
                TestData.AssertPixelsEqual(expected, image.Pixels, w, bpp);
            }
        }

        [Fact]
        public void DecodeIntoUsesTheScaledSize()
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf("conformance/test.webp"));
            var options = new WebPDecodeOptions { ScaledWidth = 64 };
            WebPDecoder.GetOutputSize(WebPDecoder.GetInfo(data), options, out int w, out int h);
            Assert.Equal((64, 64), (w, h));
            byte[] buffer = new byte[w * h * 4];
            WebPInfo info = WebPDecoder.DecodeInto(data, buffer, WebPPixelFormat.Rgba32, 0, options);
            Assert.Equal(128, info.Width); // the image's own size
            Assert.Equal(WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options).Pixels, buffer);
            Assert.Throws<ArgumentException>(() => WebPDecoder.DecodeInto(data, new byte[w * h * 4 - 1], WebPPixelFormat.Rgba32, 0, options));
        }

        [Fact]
        public void FitWithinKeepsAspectAndNeverEnlarges()
        {
            var info = new WebPInfo(11158, 2156, false, false, WebPCompression.Lossy);
            WebPDecoder.FitWithin(info, 1024, out int w, out int h);
            Assert.Equal((1024, 198), (w, h));
            WebPDecoder.FitWithin(new WebPInfo(100, 400, false, false, WebPCompression.Lossy), 256, out w, out h);
            Assert.Equal((64, 256), (w, h));
            WebPDecoder.FitWithin(new WebPInfo(100, 50, false, false, WebPCompression.Lossy), 256, out w, out h);
            Assert.Equal((0, 0), (w, h));
            WebPDecoder.FitWithin(new WebPInfo(5000, 1, false, false, WebPCompression.Lossy), 100, out w, out h);
            Assert.Equal((100, 1), (w, h));
        }

        [Fact]
        public void RejectsNegativeScale()
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf("conformance/test.webp"));
            var e = Assert.Throws<ArgumentOutOfRangeException>(() => WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, new WebPDecodeOptions { ScaledWidth = -1 }));
            Assert.Equal("options", e.ParamName);
        }

        [Fact]
        public void IsWebPSniffs()
        {
            Assert.True(WebPDecoder.IsWebP(File.ReadAllBytes(TestData.PathOf("conformance/test.webp"))));
            Assert.False(WebPDecoder.IsWebP(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E' }));
            Assert.False(WebPDecoder.IsWebP(new byte[3]));
        }
    }
}
