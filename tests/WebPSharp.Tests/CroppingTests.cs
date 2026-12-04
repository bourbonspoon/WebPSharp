using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// Cropped decodes must match dwebp -crop (with -resize, -nofancy) exactly. Cases are in testdata/cropped/cases.txt
    /// (name|source|x y width height|scaled width height|extra dwebp flags), made by tools/make-crop-testdata.sh.
    /// </summary>
    public class CroppingTests
    {
        public static IEnumerable<object[]> Cases()
        {
            string file = Path.Combine(TestData.Root, "cropped", "cases.txt");
            if (!File.Exists(file)) yield break;
            foreach (string line in File.ReadAllLines(file))
            {
                string[] p = line.Split('|');
                if (p.Length == 5) yield return new object[] { p[0], p[1], p[2], p[3], p[4] };
            }
        }

        static WebPDecodeOptions Options(string crop, string size, string extra, bool flip = false, bool premultiply = false)
        {
            int[] c = crop.Split(' ').Select(int.Parse).ToArray();
            var o = new WebPDecodeOptions
            {
                CropLeft = c[0],
                CropTop = c[1],
                CropWidth = c[2],
                CropHeight = c[3],
                FancyUpsampling = !extra.Contains("-nofancy"),
                FlipVertically = flip,
                PremultiplyAlpha = premultiply,
            };
            if (size.Length > 0)
            {
                string[] wh = size.Split(' ');
                o.ScaledWidth = int.Parse(wh[0]);
                o.ScaledHeight = int.Parse(wh[1]);
            }
            return o;
        }

        [Theory, MemberData(nameof(Cases))]
        public void MatchesDwebpCrop(string name, string source, string crop, string size, string extra)
        {
            var (w, h, expected) = TestData.ReadPam(Path.Combine(TestData.Root, "cropped", name + ".pam"));
            byte[] data = File.ReadAllBytes(TestData.PathOf(source));
            var options = Options(crop, size, extra);
            var image = WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options);
            Assert.Equal(w, image.Width);
            Assert.Equal(h, image.Height);
            TestData.AssertPixelsEqual(expected, image.Pixels, w);

            WebPDecoder.GetOutputSize(WebPDecoder.GetInfo(data), options, out int ow, out int oh);
            Assert.Equal((w, h), (ow, oh));
        }

        [Theory, MemberData(nameof(Cases))]
        public void OtherFormatsFlipAndPremultiply(string name, string source, string crop, string size, string extra)
        {
            var (w, h, rgba) = TestData.ReadPam(Path.Combine(TestData.Root, "cropped", name + ".pam"));
            byte[] data = File.ReadAllBytes(TestData.PathOf(source));
            foreach (WebPPixelFormat format in new[] { WebPPixelFormat.Bgra32, WebPPixelFormat.Argb32, WebPPixelFormat.Rgb24, WebPPixelFormat.Bgr24 })
            {
                bool premultiply = format == WebPPixelFormat.Argb32 || format == WebPPixelFormat.Bgra32;
                var image = WebPDecoder.Decode(data, format, Options(crop, size, extra, flip: true, premultiply: premultiply));
                int bpp = WebPDecoder.BytesPerPixel(format);
                byte[] expected = new byte[w * h * bpp];
                for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int s = (y * w + x) * 4, d = ((h - 1 - y) * w + x) * bpp;
                    byte r = rgba[s], g = rgba[s + 1], b = rgba[s + 2], a = rgba[s + 3];
                    if (premultiply && a != 255)
                    {
                        uint m = a * 32897u;
                        r = (byte)((r * m) >> 23); g = (byte)((g * m) >> 23); b = (byte)((b * m) >> 23);
                    }
                    byte[] px = format switch
                    {
                        WebPPixelFormat.Bgra32 => new[] { b, g, r, a },
                        WebPPixelFormat.Argb32 => new[] { a, r, g, b },
                        WebPPixelFormat.Bgr24 => new[] { b, g, r },
                        _ => new[] { r, g, b },
                    };
                    Array.Copy(px, 0, expected, d, bpp);
                }
                TestData.AssertPixelsEqual(expected, image.Pixels, w, bpp);
            }
        }

        /// <summary>
        /// Lossless images and lossy ones without fancy upsampling (the loop filter is preserved for the crop window)
        /// crop to exactly the full decode's pixels, at the corner libwebp uses (snapped to even for lossy).
        /// Many random windows per file, over the whole corpus.
        /// </summary>
        [Theory]
        [MemberData(nameof(TestData.Lossless), MemberType = typeof(TestData))]
        [MemberData(nameof(TestData.Lossy), MemberType = typeof(TestData))]
        [MemberData(nameof(TestData.LossyAlpha), MemberType = typeof(TestData))]
        public void RandomCropsMatchTheFullDecode(string name)
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf(name));
            WebPInfo info = WebPDecoder.GetInfo(data);
            if ((long)info.Width * info.Height > 4_000_000) return; // the big photos have their own dwebp cases
            bool lossy = info.Compression == WebPCompression.Lossy;
            var full = WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, new WebPDecodeOptions { FancyUpsampling = false });
            var random = new Random(name.GetHashCode() & 0xffff);
            for (int i = 0; i < 12; i++)
            {
                int x = random.Next(info.Width), y = random.Next(info.Height);
                int cw = 1 + random.Next(info.Width - x), ch = 1 + random.Next(info.Height - y);
                if (i == 0) { x = y = 0; cw = info.Width; ch = info.Height; }
                var image = WebPDecoder.Decode(data, WebPPixelFormat.Rgba32,
                    new WebPDecodeOptions { FancyUpsampling = false, CropLeft = x, CropTop = y, CropWidth = cw, CropHeight = ch });
                Assert.Equal((cw, ch), (image.Width, image.Height));
                int sx = lossy ? x & ~1 : x, sy = lossy ? y & ~1 : y;
                byte[] expected = new byte[cw * ch * 4];
                for (int r = 0; r < ch; r++)
                    Array.Copy(full.Pixels, ((sy + r) * info.Width + sx) * 4, expected, r * cw * 4, cw * 4);
                TestData.AssertPixelsEqual(expected, image.Pixels, cw);
            }
        }

        [Theory]
        [MemberData(nameof(TestData.Animations), MemberType = typeof(TestData))]
        public void AnimationsCropTheFirstFrame(string name)
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf(name));
            WebPInfo info = WebPDecoder.GetInfo(data);
            if (info.Width < 4 || info.Height < 4) return;
            var full = WebPDecoder.Decode(data, WebPPixelFormat.Bgra32, new WebPDecodeOptions { PremultiplyAlpha = true });
            int x = info.Width / 3 | 1, y = info.Height / 4 | 1, cw = info.Width - x, ch = info.Height / 2;
            var image = WebPDecoder.Decode(data, WebPPixelFormat.Bgra32,
                new WebPDecodeOptions { PremultiplyAlpha = true, CropLeft = x, CropTop = y, CropWidth = cw, CropHeight = ch });
            byte[] expected = new byte[cw * ch * 4];
            for (int r = 0; r < ch; r++)
                Array.Copy(full.Pixels, ((y + r) * info.Width + x) * 4, expected, r * cw * 4, cw * 4);
            TestData.AssertPixelsEqual(expected, image.Pixels, cw);
        }

        public static IEnumerable<object[]> InvalidCrops() => new[]
        {
            // file, x, y, w, h
            new object[] { "conformance/test.webp", -1, 0, 10, 10 },
            new object[] { "conformance/test.webp", 0, -2, 10, 10 },
            new object[] { "conformance/test.webp", 5, 5, 0, 10 },
            new object[] { "conformance/test.webp", 5, 5, 10, 0 },
            new object[] { "conformance/test.webp", 5, 0, 0, 0 },
            new object[] { "conformance/test.webp", 0, 0, 129, 128 },
            new object[] { "conformance/test.webp", 0, 0, 128, 129 },
            new object[] { "conformance/test.webp", 128, 0, 1, 1 },
            new object[] { "conformance/test.webp", 2, 0, 127, 1 },     // even corner, overhangs by one
            new object[] { "conformance/test.webp", 0, 0, -5, 3 },
            new object[] { "conformance/test.webp", int.MaxValue, 0, int.MaxValue, 1 },
            new object[] { "generated/grid_odd_lossless.webp", 1, 0, 13, 7 }, // lossless: no snapping, so it overhangs
            new object[] { "generated/grid_odd_lossless.webp", 0, 7, 1, 1 },
            new object[] { "conformance/lossy_alpha1.webp", 0, 300, 1000, 8 },
            new object[] { "generated/anim_mixed.webp", 1, 0, 200, 150 },    // the canvas isn't snapped either
            new object[] { "generated/anim_mixed.webp", 0, 0, 0, 150 },
        };

        [Theory, MemberData(nameof(InvalidCrops))]
        public void InvalidCropsThrowInvalidParam(string name, int x, int y, int w, int h)
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf(name));
            var options = new WebPDecodeOptions { CropLeft = x, CropTop = y, CropWidth = w, CropHeight = h };
            var e = Assert.Throws<WebPException>(() => WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options));
            Assert.Equal(WebPStatus.InvalidParam, e.Status);
            e = Assert.Throws<WebPException>(() => WebPDecoder.DecodeInto(data, new byte[1 << 20], WebPPixelFormat.Rgba32, 0, options));
            Assert.Equal(WebPStatus.InvalidParam, e.Status);
            options.ScaledWidth = 7;
            e = Assert.Throws<WebPException>(() => WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options));
            Assert.Equal(WebPStatus.InvalidParam, e.Status);
        }

        [Fact]
        public void LossySnapsTheCornerToEven()
        {
            // dwebp does the same: a window that only fits once snapped is fine for lossy.
            byte[] data = File.ReadAllBytes(TestData.PathOf("conformance/test.webp"));
            var options = new WebPDecodeOptions { CropLeft = 1, CropTop = 3, CropWidth = 128, CropHeight = 126, FancyUpsampling = false };
            var image = WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options);
            var full = WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, new WebPDecodeOptions { FancyUpsampling = false });
            Assert.Equal((128, 126), (image.Width, image.Height));
            Assert.Equal(full.Pixels.AsSpan(2 * 128 * 4).ToArray(), image.Pixels);
        }

        [Fact]
        public void OutputSizeAndFitWithinUseTheCrop()
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf("generated/photo_q95.webp"));
            WebPInfo info = WebPDecoder.GetInfo(data);
            var options = new WebPDecodeOptions { CropLeft = 100, CropTop = 50, CropWidth = 3000, CropHeight = 1500 };
            WebPDecoder.GetOutputSize(info, options, out int w, out int h);
            Assert.Equal((3000, 1500), (w, h));

            WebPDecoder.FitWithin(info, options, 1000, out int sw, out int sh);
            Assert.Equal((1000, 500), (sw, sh));
            options.ScaledWidth = sw;
            options.ScaledHeight = sh;
            WebPDecoder.GetOutputSize(info, options, out w, out h);
            Assert.Equal((1000, 500), (w, h));
            options.ScaledHeight = 0; // aspect ratio of the crop, not the image
            WebPDecoder.GetOutputSize(info, options, out w, out h);
            Assert.Equal((1000, 500), (w, h));

            byte[] buffer = new byte[w * h * 4];
            WebPInfo decoded = WebPDecoder.DecodeInto(data, buffer, WebPPixelFormat.Rgba32, 0, options);
            Assert.Equal(11158, decoded.Width); // the image's own size
            Assert.Equal(WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options).Pixels, buffer);
            Assert.Throws<ArgumentException>(() => WebPDecoder.DecodeInto(data, new byte[w * h * 4 - 1], WebPPixelFormat.Rgba32, 0, options));

            WebPDecoder.FitWithin(info, new WebPDecodeOptions { CropWidth = 100, CropHeight = 80 }, 256, out sw, out sh);
            Assert.Equal((0, 0), (sw, sh)); // the crop already fits

            Assert.Throws<WebPException>(() => WebPDecoder.GetOutputSize(info, new WebPDecodeOptions { CropLeft = 11158, CropWidth = 1, CropHeight = 1 }, out _, out _));
        }

        [Fact]
        public void NoCropWhenAllZero()
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf("conformance/test.webp"));
            Assert.Equal(WebPDecoder.Decode(data).Pixels,
                WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, new WebPDecodeOptions { CropLeft = 0, CropTop = 0, CropWidth = 0, CropHeight = 0 }).Pixels);
        }

        [Fact]
        public void StrideIsHonoured()
        {
            byte[] data = File.ReadAllBytes(TestData.PathOf("conformance/lossy_alpha1.webp"));
            var options = new WebPDecodeOptions { CropLeft = 33, CropTop = 21, CropWidth = 101, CropHeight = 57 };
            var packed = WebPDecoder.Decode(data, WebPPixelFormat.Rgb24, options);
            int stride = 101 * 3 + 13;
            byte[] buffer = new byte[stride * 57];
            WebPDecoder.DecodeInto(data, buffer, WebPPixelFormat.Rgb24, stride, options);
            for (int y = 0; y < 57; y++)
                Assert.Equal(packed.Pixels.AsSpan(y * 303, 303).ToArray(), buffer.AsSpan(y * stride, 303).ToArray());
        }
    }
}
