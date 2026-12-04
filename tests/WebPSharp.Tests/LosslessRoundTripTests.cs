using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// Every lossless_* case (except near-lossless, which changes pixels by design) must decode back to its source.
    /// Pixels with alpha 0 only keep their RGB with -exact: otherwise libwebp zeroes them (WebPReplaceTransparentPixels)
    /// and the predictor may then replace them with whatever its prediction is, so only their alpha is checked.
    /// </summary>
    public class LosslessRoundTripTests
    {
        public static IEnumerable<object[]> Cases()
        {
            foreach (object[] c in EncoderTests.Cases("lossless_"))
                if (!((string)c[2]).Contains("-near_lossless")) yield return c;
        }

        [Theory, MemberData(nameof(Cases))]
        public void DecodesToSource(string name, string source, string args)
        {
            var (w, h, rgba) = TestData.ReadPam(Path.Combine(TestData.Root, "encode", source + ".pam"));
            WebPEncoderOptions o = EncoderTests.OptionsFromCwebpArgs(args);
            byte[] webp = WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, o);
            WebPImage img = WebPDecoder.Decode(webp, WebPPixelFormat.Rgba32);
            Assert.Equal(w, img.Width);
            Assert.Equal(h, img.Height);

            byte[] actual = img.Pixels;
            if (!o.Exact)
            {
                actual = (byte[])actual.Clone();
                for (int i = 0; i < actual.Length; i += 4)
                    if (rgba[i + 3] == 0) actual[i] = actual[i + 1] = actual[i + 2] = rgba[i] = rgba[i + 1] = rgba[i + 2] = 0;
            }
            TestData.AssertPixelsEqual(rgba, actual, w);
        }
    }
}
