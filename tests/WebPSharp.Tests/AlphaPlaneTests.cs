using System.IO;
using WebPSharp.Internal;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>The ALPH decoder alone must reproduce dwebp's alpha channel (which is the plane, unmodified).</summary>
    public class AlphaPlaneTests
    {
        [Theory, MemberData(nameof(TestData.LossyAlpha), MemberType = typeof(TestData))]
        public void AlphaPlaneMatchesReference(string name)
        {
            string path = TestData.PathOf(name);
            byte[] data = File.ReadAllBytes(path);
            Assert.Equal(WebPStatus.Ok, Container.ParseHeaders(data, 0, data.Length, false, out WebPHeaders h));
            Assert.True(h.AlphaOffset >= 0, "no ALPH chunk");
            byte[] plane = Alpha.AlphaDecoder.Decode(data, h.AlphaOffset, h.AlphaSize, h.Width, h.Height);

            var (w, ht, rgba) = TestData.ReadPam(Path.ChangeExtension(path, ".pam"));
            Assert.Equal(h.Width, w);
            Assert.Equal(h.Height, ht);
            byte[] expected = new byte[w * ht];
            for (int i = 0; i < expected.Length; i++) expected[i] = rgba[i * 4 + 3];
            TestData.AssertPixelsEqual(expected, plane, w, 1);
        }
    }
}
