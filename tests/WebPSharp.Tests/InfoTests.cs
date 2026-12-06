using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    public class InfoTests
    {
        [Fact]
        public void CorpusIsPresent() => Assert.True(TestData.Available, "Run tools/make-testdata.sh /path/to/libwebp first.");

        [Fact]
        public void ReadsLossyInfo()
        {
            var info = WebPDecoder.GetInfo(File.ReadAllBytes(TestData.PathOf("conformance/test.webp")));
            Assert.Equal(128, info.Width);
            Assert.Equal(128, info.Height);
            Assert.Equal(WebPCompression.Lossy, info.Compression);
            Assert.False(info.HasAnimation);
        }

        [Fact]
        public void ReadsAnimationInfo()
        {
            var info = WebPDecoder.GetInfo(File.ReadAllBytes(TestData.PathOf("generated/anim_mixed.webp")));
            Assert.Equal(200, info.Width);
            Assert.Equal(150, info.Height);
            Assert.True(info.HasAnimation);
        }

        [Fact]
        public void RejectsGarbage()
        {
            Assert.False(WebPDecoder.TryGetInfo(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 }, out _));
            Assert.Throws<WebPDecodeException>(() => WebPDecoder.Decode(new byte[64]));
        }
    }
}
