using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>Every still in the corpus must decode bit-exactly as libwebp's dwebp does.</summary>
    public class ConformanceTests
    {
        static void Check(string name, bool fancy = true)
        {
            string path = TestData.PathOf(name);
            string refPath = Path.ChangeExtension(path, fancy ? ".pam" : ".nofancy.pam");
            var (w, h, expected) = TestData.ReadPam(refPath);
            var image = WebPDecoder.Decode(File.ReadAllBytes(path), WebPPixelFormat.Rgba32,
                new WebPDecodeOptions { FancyUpsampling = fancy });
            Assert.Equal(w, image.Width);
            Assert.Equal(h, image.Height);
            TestData.AssertPixelsEqual(expected, image.Pixels, w);
        }

        [Theory, MemberData(nameof(TestData.Lossless), MemberType = typeof(TestData))]
        public void Lossless(string name) => Check(name);

        [Theory, MemberData(nameof(TestData.Lossy), MemberType = typeof(TestData))]
        public void Lossy(string name) => Check(name);

        [Theory, MemberData(nameof(TestData.Lossy), MemberType = typeof(TestData))]
        public void LossyNoFancy(string name) => Check(name, fancy: false);

        [Theory, MemberData(nameof(TestData.LossyAlpha), MemberType = typeof(TestData))]
        public void LossyAlpha(string name) => Check(name);

        [Theory, MemberData(nameof(TestData.LossyAlpha), MemberType = typeof(TestData))]
        public void LossyAlphaNoFancy(string name) => Check(name, fancy: false);
    }
}
