using System;
using System.Collections.Generic;
using System.IO;
using WebPSharp.Alpha;
using WebPSharp.Encoder;
using WebPSharp.Internal;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// The ALPH encoder alone (EncodeAlpha) must write exactly the ALPH payload cwebp wrote for every lossy_alpha* case.
    /// The input plane is the source PAM's alpha, unchanged: libwebp's WebPCleanupTransparentArea (run when !exact)
    /// only flattens Y/U/V under transparent blocks and never changes A, so the same plane serves -exact and not.
    /// </summary>
    public class AlphaEncoderTests
    {
        public static IEnumerable<object[]> LossyAlphaCases() => EncoderTests.Cases("lossy_alpha");

        // WEBP_FILTER_TYPE as alpha_enc.c picks it from config.alpha_filtering.
        const int WebPFilterNone = 0, WebPFilterBest = 5, WebPFilterFast = 6;

        [Theory, MemberData(nameof(LossyAlphaCases))]
        public void AlphaPayloadMatchesCwebp(string name, string source, string args)
        {
            string dir = Path.Combine(TestData.Root, "encode");
            byte[] file = File.ReadAllBytes(Path.Combine(dir, name + ".webp"));
            Assert.Equal(WebPStatus.Ok, Container.ParseHeaders(file, 0, file.Length, false, out WebPHeaders h));
            Assert.True(h.AlphaOffset >= 0, "cwebp wrote no ALPH chunk");
            byte[] expected = file.AsSpan(h.AlphaOffset, h.AlphaSize).ToArray();

            var (w, ht, rgba) = TestData.ReadPam(Path.Combine(dir, source + ".pam"));
            var a = new byte[w * ht];
            for (int i = 0; i < a.Length; i++) a[i] = rgba[i * 4 + 3];
            var pic = new WebPPicture { Width = w, Height = ht, A = a, AStride = w };

            WebPEncoderOptions o = EncoderTests.OptionsFromCwebpArgs(args);
            int filter = o.AlphaFiltering == 0 ? WebPFilterNone : o.AlphaFiltering == 1 ? WebPFilterFast : WebPFilterBest;
            byte[]? actual = AlphaEncoder.EncodeAlpha(pic, o.AlphaQuality, o.AlphaCompression ? 1 : 0, filter, o.Method);

            Assert.NotNull(actual);
            Assert.Equal(WebPEncodeError.Ok, pic.ErrorCode);
            if (!expected.AsSpan().SequenceEqual(actual))
            {
                int first = 0;
                while (first < Math.Min(expected.Length, actual!.Length) && expected[first] == actual[first]) first++;
                Assert.Fail($"cwebp's ALPH payload is {expected.Length} bytes, ours {actual!.Length}; first difference at byte {first}.");
            }
        }

        /// <summary>Our ALPH payload decodes back to the alpha plane (exactly when quality is 100, else to at most the level count).</summary>
        [Theory]
        [InlineData(100, 1, WebPFilterFast, 4)]
        [InlineData(100, 1, WebPFilterBest, 6)]
        [InlineData(100, 0, WebPFilterNone, 4)]
        [InlineData(100, 1, WebPFilterNone, 0)]
        [InlineData(30, 1, WebPFilterFast, 4)]
        public void AlphaRoundTrip(int quality, int method, int filter, int effort)
        {
            var (w, ht, rgba) = TestData.ReadPam(Path.Combine(TestData.Root, "encode", "alpha.pam"));
            var a = new byte[w * ht];
            for (int i = 0; i < a.Length; i++) a[i] = rgba[i * 4 + 3];
            var pic = new WebPPicture { Width = w, Height = ht, A = (byte[])a.Clone(), AStride = w };
            byte[]? payload = AlphaEncoder.EncodeAlpha(pic, quality, method, filter, effort);
            Assert.NotNull(payload);
            byte[] plane = AlphaDecoder.Decode(payload!, 0, payload!.Length, w, ht);
            if (quality == 100)
            {
                TestData.AssertPixelsEqual(a, plane, w, 1);
            }
            else
            {
                var levels = new HashSet<byte>(plane);
                Assert.True(levels.Count <= 2 + quality / 5, $"{levels.Count} alpha levels");
            }
        }
    }
}
