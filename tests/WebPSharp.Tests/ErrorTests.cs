using System;
using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// The error rule: bad data or a failed encode throws a WebPException subclass; bad arguments throw
    /// ArgumentException (or a subclass) and misuse InvalidOperationException. The Try methods never throw for bad data.
    /// </summary>
    public class ErrorTests
    {
        [Fact]
        public void EveryWebPSharpExceptionIsAWebPException()
        {
            Assert.True(typeof(WebPException).IsAbstract);
            Assert.IsAssignableFrom<WebPException>(new WebPDecodeException(WebPStatus.BitstreamError));
            Assert.IsAssignableFrom<WebPException>(new WebPEncodeException(WebPEncodeError.OutOfMemory));
            Assert.IsAssignableFrom<WebPException>(new WebPMuxException(WebPMuxError.BadData));

            // One catch for all three kinds of failure.
            byte[] notWebP = new byte[64];
            Assert.ThrowsAny<WebPException>(() => WebPDecoder.Decode(notWebP));
            Assert.ThrowsAny<WebPException>(() => WebPMux.Create(notWebP));
            Assert.ThrowsAny<WebPException>(() => WebPEncoder.Encode(new byte[16384 * 4], 16384, 1, WebPPixelFormat.Rgba32));
            Assert.Equal(WebPStatus.BitstreamError, Assert.Throws<WebPDecodeException>(() => WebPDecoder.Decode(notWebP)).Status);
        }

        [Fact]
        public void BadArgumentsAreArgumentExceptions()
        {
            byte[] webp = File.ReadAllBytes(TestData.PathOf("conformance/test.webp"));
            Assert.Throws<ArgumentNullException>(() => WebPDecoder.Decode((byte[])null!));
            Assert.Throws<ArgumentNullException>(() => WebPMetadata.Read(null!));
            Assert.Throws<ArgumentNullException>(() => WebPMetadata.Apply(webp, null!));
            Assert.Throws<ArgumentNullException>(() => new WebPAnimationDecoder(null!));
            Assert.Throws<ArgumentException>(() => WebPDecoder.DecodeInto(webp, new byte[16], WebPPixelFormat.Rgba32));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                WebPDecoder.Decode(webp, WebPPixelFormat.Rgba32, new WebPDecodeOptions { CropLeft = 1, CropWidth = 100000, CropHeight = 1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                WebPDecoder.Decode(webp, WebPPixelFormat.Rgba32, new WebPDecodeOptions { ScaledHeight = -5 }));
        }

        [Fact]
        public void TryMethodsNeverThrowForBadData()
        {
            Assert.False(WebPDecoder.TryGetInfo(null!, out _));
            Assert.False(WebPDecoder.TryGetInfo(new byte[10], 5, int.MaxValue, out _));
            Assert.False(WebPDecoder.TryGetInfo(new byte[10], int.MaxValue, 5, out _));
            Assert.False(WebPDecoder.TryGetInfo(new byte[10], -1, 5, out _));
            Assert.False(WebPMetadata.TryRead(null!, out _));
            Assert.False(WebPMux.TryCreate(null!, out _));

            var random = new Random(1234);
            foreach (string name in new[] { "metadata/lossy_all.webp", "generated/anim_mixed.webp", "conformance/lossless_vec_1_13.webp" })
            {
                byte[] original = File.ReadAllBytes(TestData.PathOf(name));
                for (int iter = 0; iter < 300; iter++)
                {
                    byte[] data = iter % 2 == 0 ? original.AsSpan(0, random.Next(original.Length)).ToArray() : (byte[])original.Clone();
                    if (iter % 2 == 1)
                        for (int k = random.Next(1, 8); k > 0; k--) data[random.Next(data.Length)] ^= (byte)random.Next(1, 256);
                    WebPDecoder.TryGetInfo(data, out _);
                    WebPDecoder.TryGetInfo(data.AsSpan(), out _);
                    WebPMetadata.TryRead(data, out _);
                    WebPMux.TryCreate(data, out _);
                }
            }
        }
    }
}
