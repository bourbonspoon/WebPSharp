using System;
using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>Every input layout (format, stride, flip) must give the same file as the RGBA input.</summary>
    public class EncoderApiTests
    {
        static (int W, int H, byte[] Rgba) Source(string name) => TestData.ReadPam(Path.Combine(TestData.Root, "encode", name + ".pam"));

        static byte[] Convert(byte[] rgba, int w, int h, WebPPixelFormat format, bool flip, int padding)
        {
            int bpp = WebPDecoder.BytesPerPixel(format);
            int stride = w * bpp + padding;
            byte[] o = new byte[stride * h];
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 4, d = (flip ? h - 1 - y : y) * stride + x * bpp;
                byte r = rgba[s], g = rgba[s + 1], b = rgba[s + 2], a = rgba[s + 3];
                byte[] px = format switch
                {
                    WebPPixelFormat.Rgba32 => new[] { r, g, b, a },
                    WebPPixelFormat.Bgra32 => new[] { b, g, r, a },
                    WebPPixelFormat.Argb32 => new[] { a, r, g, b },
                    WebPPixelFormat.Rgb24 => new[] { r, g, b },
                    _ => new[] { b, g, r },
                };
                Array.Copy(px, 0, o, d, bpp);
            }
            return o;
        }

        [Theory]
        [InlineData("alpha", false)]
        [InlineData("alpha", true)]
        [InlineData("photo_odd", false)]
        [InlineData("photo_odd", true)]
        public void InputLayoutsAgree(string source, bool lossless)
        {
            var (w, h, rgba) = Source(source);
            var options = lossless ? WebPEncoderOptions.LosslessPreset(2) : new WebPEncoderOptions { Quality = 60, Method = 2 };
            byte[] reference = WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, options);
            byte[] opaque = new byte[rgba.Length];
            for (int i = 0; i < rgba.Length; i++) opaque[i] = (i & 3) == 3 ? (byte)255 : rgba[i];
            byte[] opaqueReference = WebPEncoder.Encode(opaque, w, h, WebPPixelFormat.Rgba32, options);
            foreach (WebPPixelFormat format in Enum.GetValues(typeof(WebPPixelFormat)))
            foreach (bool flip in new[] { false, true })
            {
                bool hasAlpha = WebPDecoder.BytesPerPixel(format) == 4;
                byte[] input = Convert(rgba, w, h, format, flip, padding: 5);
                int stride = w * WebPDecoder.BytesPerPixel(format) + 5;
                byte[] actual = WebPEncoder.Encode(input, w, h, format, options, stride, flipVertically: flip);
                Assert.True((hasAlpha ? reference : opaqueReference).AsSpan().SequenceEqual(actual), $"{format} flip={flip}");
            }
        }

        [Fact]
        public void RoundTripsLosslessExact()
        {
            var (w, h, rgba) = Source("alpha");
            byte[] webp = WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, new WebPEncoderOptions { Lossless = true, Exact = true });
            TestData.AssertPixelsEqual(rgba, WebPDecoder.Decode(webp).Pixels, w);
        }

        [Fact]
        public void RejectsBadInput()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => WebPEncoder.Encode(new byte[4], 0, 1, WebPPixelFormat.Rgba32));
            Assert.Throws<ArgumentOutOfRangeException>(() => WebPEncoder.Encode(new byte[4], 1, 0, WebPPixelFormat.Rgba32));
            Assert.Equal("options", Assert.Throws<ArgumentException>(() =>
                WebPEncoder.Encode(new byte[4], 1, 1, WebPPixelFormat.Rgba32, new WebPEncoderOptions { Quality = 101 })).ParamName);
            Assert.Equal(WebPEncodeError.BadDimension, Assert.Throws<WebPEncodeException>(() =>
                WebPEncoder.Encode(new byte[16384 * 4], 16384, 1, WebPPixelFormat.Rgba32)).Error);
            Assert.Throws<ArgumentOutOfRangeException>(() => WebPEncoder.EncodeLossless(new byte[4], 1, 1, WebPPixelFormat.Rgba32, level: 10));
            Assert.Throws<ArgumentException>(() => WebPEncoder.Encode(new byte[15], 2, 2, WebPPixelFormat.Rgba32));
        }
    }
}
