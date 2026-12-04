using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>Animated files must composite frame by frame exactly as libwebp's anim_dump does.</summary>
    public class AnimationTests
    {
        [Theory, MemberData(nameof(TestData.Animations), MemberType = typeof(TestData))]
        public void FramesMatchAnimDump(string name)
        {
            string path = TestData.PathOf(name);
            string frames = Path.ChangeExtension(path, ".frames");
            var dec = new WebPAnimationDecoder(File.ReadAllBytes(path));
            int n = 0;
            while (dec.DecodeNextFrame())
            {
                var (w, h, expected) = TestData.ReadPam(Path.Combine(frames, $"dump_{n:D4}.pam"));
                Assert.Equal(w, dec.CanvasWidth);
                Assert.Equal(h, dec.CanvasHeight);
                TestData.AssertPixelsEqual(expected, dec.Canvas.ToArray(), w);
                n++;
            }
            Assert.Equal(Directory.GetFiles(frames, "*.pam").Length, n);
            Assert.Equal(n, dec.FrameCount);
        }

        [Fact]
        public void StillDecodeOfAnimationGivesFirstFrame()
        {
            string path = TestData.PathOf("generated/anim_lossless_alpha.webp");
            var (w, h, expected) = TestData.ReadPam(Path.Combine(Path.ChangeExtension(path, ".frames"), "dump_0000.pam"));
            var image = WebPDecoder.Decode(File.ReadAllBytes(path));
            Assert.Equal(w, image.Width);
            TestData.AssertPixelsEqual(expected, image.Pixels, w);
        }

        [Fact]
        public void ReadsTimingAndLoop()
        {
            var dec = new WebPAnimationDecoder(File.ReadAllBytes(TestData.PathOf("generated/anim_lossless_alpha.webp")));
            Assert.Equal(4, dec.FrameCount);
            Assert.Equal(2, dec.LoopCount);
            dec.DecodeNextFrame();
            Assert.Equal(50, dec.FrameDuration);
            dec.DecodeNextFrame();
            Assert.Equal(100, dec.Timestamp);
        }
    }
}
