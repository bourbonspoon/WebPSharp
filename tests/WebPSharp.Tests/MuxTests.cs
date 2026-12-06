using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// WebPMux against webpmux (testdata/metadata, from tools/make-metadata-testdata.sh): assembled files must be
    /// byte-identical, canonical files must round-trip, and broken input may only throw WebPMuxException/WebPException.
    /// </summary>
    public class MuxTests
    {
        static byte[] Bytes(string relative) => File.ReadAllBytes(Path.Combine(TestData.Root, relative));

        static void AssertBytes(byte[] expected, byte[] actual)
        {
            if (expected.AsSpan().SequenceEqual(actual)) return;
            int first = 0;
            while (first < Math.Min(expected.Length, actual.Length) && expected[first] == actual[first]) first++;
            Assert.Fail($"expected {expected.Length} bytes, got {actual.Length}; first difference at byte {first}.");
        }

        static bool HaveMux => TestData.Available && Directory.Exists(Path.Combine(TestData.Root, "metadata", "conf"));

        // Files written by cwebp, img2webp or webpmux: all assembled the way WebPMuxAssemble would.
        public static IEnumerable<object[]> CanonicalFiles() =>
            !HaveMux ? Enumerable.Empty<object[]>() :
            new[] { "generated", "encode", "metadata" }
                .SelectMany(d => Directory.GetFiles(Path.Combine(TestData.Root, d), "*.webp"))
                .OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => new object[] { TestData.Name(f) });

        public static IEnumerable<object[]> ConformanceFiles() =>
            !HaveMux ? Enumerable.Empty<object[]>() :
            Directory.GetFiles(Path.Combine(TestData.Root, "conformance"), "*.webp")
                .OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => new object[] { Path.GetFileNameWithoutExtension(f) });

        [Theory, MemberData(nameof(CanonicalFiles))]
        public void CanonicalFilesRoundTrip(string name)
        {
            byte[] file = Bytes(name);
            AssertBytes(file, WebPMux.Create(file).Assemble());
        }

        /// <summary>Every conformance file through webpmux -set exif: same bytes, or both refuse it.</summary>
        [Theory, MemberData(nameof(ConformanceFiles))]
        public void SetExifMatchesWebpmuxOnConformance(string name)
        {
            byte[] input = Bytes("conformance/" + name + ".webp");
            byte[] exif = Bytes("metadata/rawexif_meta.exif");
            string expectedPath = Path.Combine(TestData.Root, "metadata", "conf", name + ".webp");
            if (!File.Exists(expectedPath))
            {
                Assert.Throws<WebPMuxException>(() =>
                {
                    WebPMux m = WebPMux.Create(input);
                    m.SetChunk("EXIF", exif);
                    m.Assemble();
                });
                return;
            }
            WebPMux mux = WebPMux.Create(input);
            mux.SetChunk("EXIF", exif);
            AssertBytes(File.ReadAllBytes(expectedPath), mux.Assemble());
        }

        static WebPMuxFrame Frame(string src, int duration, int x = 0, int y = 0,
                                  WebPAnimationDispose dispose = WebPAnimationDispose.None,
                                  WebPAnimationBlend blend = WebPAnimationBlend.Blend) =>
            new WebPMuxFrame
            {
                Bitstream = Bytes("src/" + src),
                Duration = duration, XOffset = x, YOffset = y, Dispose = dispose, Blend = blend,
            };

        [Fact]
        public void FramesMatchWebpmux()
        {
            if (!HaveMux) return;
            // webpmux -frame f0.webp +100 -frame f1.webp +50+11+21 -frame a0.webp +80+0+0+1-b
            //         -frame a1.webp +40+30+20+0+b -loop 5 -bgcolor 255,10,20,30
            var mux = new WebPMux();
            mux.PushFrame(Frame("f0.webp", 100));
            mux.PushFrame(Frame("f1.webp", 50, 11, 21));
            mux.PushFrame(Frame("a0.webp", 80, 0, 0, WebPAnimationDispose.Background, WebPAnimationBlend.NoBlend));
            mux.PushFrame(Frame("a1.webp", 40, 30, 20));
            mux.SetAnimationParams(new WebPMuxAnimParams(0xFF0A141E, 5));
            byte[] file = mux.Assemble();
            AssertBytes(Bytes("metadata/mux_frames.webp"), file);

            WebPMux back = WebPMux.Create(file);
            Assert.Equal((210, 170), back.GetCanvasSize());
            Assert.Equal(WebPFeatureFlags.Animation | WebPFeatureFlags.Alpha, back.GetFeatures());
            Assert.Equal(4, back.NumChunks(WebPChunkId.Anmf));
            Assert.Equal(4, back.NumChunks(WebPChunkId.Image));
            Assert.Equal(1, back.NumChunks(WebPChunkId.Anim));
            Assert.Equal(new WebPMuxAnimParams(0xFF0A141E, 5), back.GetAnimationParams());

            WebPMuxFrame f1 = back.GetFrame(2);
            Assert.Equal((10, 20, 50), (f1.XOffset, f1.YOffset, f1.Duration)); // offsets snapped to even
            Assert.Equal(WebPChunkId.Anmf, f1.Id);
            AssertBytes(Bytes("src/f1.webp"), f1.Bitstream); // a simple file comes back as it went in
            WebPMuxFrame a0 = back.GetFrame(3);
            Assert.Equal(WebPAnimationDispose.Background, a0.Dispose);
            Assert.Equal(WebPAnimationBlend.NoBlend, a0.Blend);
            AssertBytes(Bytes("src/a0.webp"), a0.Bitstream);
            AssertBytes(Bytes("src/a1.webp"), back.GetFrame(0).Bitstream); // 0 = the last
            Assert.Equal("nth", Assert.Throws<ArgumentOutOfRangeException>(() => back.GetFrame(5)).ParamName);

            // The animation decoder agrees with webpmux's file.
            Assert.Equal(4, new WebPAnimationDecoder(file).FrameCount);
        }

        [Fact]
        public void SingleFullCanvasFrameBecomesAnImage()
        {
            if (!HaveMux) return;
            // webpmux -frame f0.webp +100 -loop 3: the ANMF and ANIM are dropped.
            var mux = new WebPMux();
            mux.PushFrame(Frame("f0.webp", 100));
            mux.SetAnimationParams(new WebPMuxAnimParams(0xFFFFFFFF, 3));
            byte[] file = mux.Assemble();
            AssertBytes(Bytes("metadata/mux_frames_single.webp"), file);
            AssertBytes(Bytes("src/f0.webp"), file);
        }

        [Fact]
        public void LosslessFramesMatchWebpmux()
        {
            if (!HaveMux) return;
            var mux = new WebPMux();
            mux.PushFrame(Frame("a2.webp", 10));
            mux.PushFrame(Frame("a3.webp", 20, 2, 2, WebPAnimationDispose.Background));
            mux.SetAnimationParams(new WebPMuxAnimParams(0xFFFFFFFF, 0));
            AssertBytes(Bytes("metadata/mux_frames_lossless.webp"), mux.Assemble());
        }

        [Fact]
        public void SetLoopMatchesWebpmux()
        {
            if (!HaveMux) return;
            WebPMux mux = WebPMux.Create(Bytes("generated/anim_lossless_alpha.webp"));
            WebPMuxAnimParams p = mux.GetAnimationParams()!.Value;
            p.LoopCount = 7;
            mux.SetAnimationParams(p);
            AssertBytes(Bytes("metadata/mux_set_loop.webp"), mux.Assemble());
        }

        [Fact]
        public void ChunksAndImages()
        {
            if (!HaveMux) return;
            byte[] lossyAll = Bytes("metadata/lossy_all.webp");
            WebPMux mux = WebPMux.Create(lossyAll);
            Assert.Equal(WebPFeatureFlags.Iccp | WebPFeatureFlags.Exif | WebPFeatureFlags.Xmp, mux.GetFeatures());
            Assert.Equal((512, 384), mux.GetCanvasSize());
            Assert.Equal(Bytes("metadata/photo_meta.icc"), mux.GetChunk("ICCP"));
            Assert.Null(mux.GetChunk("ANIM"));
            Assert.Null(mux.GetAnimationParams());
            Assert.Null(mux.GetChunk("ZZZZ"));
            Assert.Equal(1, mux.NumChunks(WebPChunkId.Iccp));
            Assert.Equal(1, mux.NumChunks(WebPChunkId.Image));
            Assert.Equal(0, mux.NumChunks(WebPChunkId.Anmf));
            Assert.Equal(1, mux.NumChunks(WebPChunkId.Vp8x));
            Assert.Equal("fourcc", Assert.Throws<ArgumentException>(() => mux.GetChunk("ALPH")).ParamName);

            WebPMuxFrame image = mux.GetFrame(1);
            Assert.Equal(WebPChunkId.Image, image.Id);
            Assert.Equal(1, image.Duration);

            // Unknown chunks are kept, after the metadata, and force a VP8X.
            mux.SetChunk("ABCD", new byte[] { 1, 2, 3 });
            Assert.Equal(new byte[] { 1, 2, 3 }, mux.GetChunk("ABCD"));
            Assert.Equal(1, mux.NumChunks(WebPChunkId.Unknown));
            byte[] withUnknown = mux.Assemble();
            Assert.Equal(lossyAll.Length + 12, withUnknown.Length);
            Assert.True(mux.DeleteChunk("ABCD"));
            Assert.False(mux.DeleteChunk("ABCD"));

            // Replacing the image keeps the metadata. The canvas size read from VP8X stays (as in libwebp), so an image
            // of another size needs it cleared.
            mux.SetImage(Bytes("generated/alpha_q50.webp"));
            Assert.Equal(WebPMuxError.InvalidArgument, Assert.Throws<WebPMuxException>(() => mux.Assemble()).Error);
            mux.SetCanvasSize(0, 0);
            byte[] file = mux.Assemble();
            WebPMux back = WebPMux.Create(file);
            Assert.True(back.GetFeatures().HasFlag(WebPFeatureFlags.Alpha));
            Assert.Equal(Bytes("metadata/photo_meta.exif"), back.GetChunk("EXIF"));
            Assert.Equal(WebPDecoder.Decode(Bytes("generated/alpha_q50.webp"), WebPPixelFormat.Rgba32).Pixels,
                         WebPDecoder.Decode(file, WebPPixelFormat.Rgba32).Pixels);

            // A still image can't take animation frames.
            Assert.Throws<InvalidOperationException>(() => mux.PushFrame(Frame("f0.webp", 1)));
            Assert.True(mux.DeleteFrame(1));
            Assert.False(mux.DeleteFrame(1));
            Assert.Equal(WebPMuxError.InvalidArgument, Assert.Throws<WebPMuxException>(() => mux.Assemble()).Error);
        }

        [Fact]
        public void CanvasSize()
        {
            if (!HaveMux) return;
            var mux = new WebPMux();
            mux.PushFrame(Frame("f0.webp", 100));
            mux.PushFrame(Frame("f1.webp", 100, 4, 4));
            mux.SetAnimationParams(new WebPMuxAnimParams(0, 0));
            mux.SetCanvasSize(300, 250);
            WebPMux back = WebPMux.Create(mux.Assemble());
            Assert.Equal((300, 250), back.GetCanvasSize());
            mux.SetCanvasSize(100, 100); // smaller than the frames
            Assert.Equal(WebPMuxError.InvalidArgument, Assert.Throws<WebPMuxException>(() => mux.Assemble()).Error);
            Assert.Throws<ArgumentOutOfRangeException>(() => mux.SetCanvasSize(0, 5));
            Assert.Throws<ArgumentOutOfRangeException>(() => mux.SetCanvasSize(-1, 5));
            Assert.Throws<ArgumentOutOfRangeException>(() => mux.SetCanvasSize((1 << 24) + 1, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => mux.SetCanvasSize(1 << 24, 1 << 24));
        }

        [Fact]
        public void InvalidArguments()
        {
            var mux = new WebPMux();
            Assert.Equal(WebPMuxError.InvalidArgument, Assert.Throws<WebPMuxException>(() => mux.Assemble()).Error);
            Assert.Throws<ArgumentOutOfRangeException>(() => mux.SetAnimationParams(new WebPMuxAnimParams(0, 65536)));
            Assert.Throws<ArgumentOutOfRangeException>(() => mux.SetAnimationParams(new WebPMuxAnimParams(0, -1)));
            // Bad data is a WebPMuxException; a bad argument an ArgumentException.
            Assert.Equal(WebPMuxError.BadData, Assert.Throws<WebPMuxException>(() => mux.SetImage(new byte[] { 1, 2, 3 })).Error);
            Assert.Equal(WebPMuxError.BadData, Assert.Throws<WebPMuxException>(() => mux.PushFrame(new WebPMuxFrame { Bitstream = new byte[10] })).Error);
            Assert.Throws<ArgumentException>(() => mux.PushFrame(new WebPMuxFrame { Bitstream = new byte[10], Id = WebPChunkId.Image }));
            Assert.Throws<ArgumentNullException>(() => mux.PushFrame(new WebPMuxFrame { Bitstream = null! }));
            Assert.Throws<ArgumentException>(() => mux.SetChunk("TOOLONG", new byte[1]));
            Assert.Equal("fourcc", Assert.Throws<ArgumentException>(() => mux.SetChunk("VP8 ", new byte[1])).ParamName);
            Assert.Equal("fourcc", Assert.Throws<ArgumentException>(() => mux.DeleteChunk("ANMF")).ParamName);
            Assert.Equal(WebPMuxError.BadData,
                Assert.Throws<WebPMuxException>(() => WebPMux.Create(new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' })).Error);
            Assert.False(WebPMux.TryCreate(new byte[30], out _));
            if (!HaveMux) return;
            var frame = Frame("f0.webp", 1 << 24);
            Assert.Throws<ArgumentException>(() => mux.PushFrame(frame));
            frame = Frame("f0.webp", 1, -2);
            Assert.Throws<ArgumentException>(() => mux.PushFrame(frame));
        }

        public static IEnumerable<object[]> FuzzFiles()
        {
            if (!HaveMux) yield break;
            foreach (string f in new[]
            {
                "metadata/lossy_all.webp", "metadata/lossless_alpha_all.webp", "metadata/mux_frames.webp",
                "metadata/lossy_rawexif.webp", "generated/anim_mixed.webp", "conformance/lossy_alpha1.webp",
            })
                yield return new object[] { f };
        }

        static void Exercise(byte[] data)
        {
            try
            {
                if (!WebPMux.TryCreate(data, out WebPMux? mux)) return;
                mux!.GetFeatures();
                mux.GetCanvasSize();
                mux.GetAnimationParams();
                mux.GetChunk("ICCP");
                mux.GetChunk("XMP ");
                int n = mux.NumChunks(WebPChunkId.Image);
                for (int i = 1; i <= n; i++)
                {
                    WebPMuxFrame f = mux.GetFrame(i);
                    WebPDecoder.TryGetInfo(f.Bitstream, out _);
                }
                WebPMetadata.Read(data);
                mux.SetChunk("EXIF", new byte[] { 7, 7, 7 });
                byte[] again = mux.Assemble();
                WebPMux.Create(again).Assemble();
                if (n > 0)
                {
                    var other = new WebPMux();
                    other.PushFrame(new WebPMuxFrame { Bitstream = data, Duration = 10, XOffset = 2 });
                    other.SetAnimationParams(new WebPMuxAnimParams(0, 0));
                    other.Assemble();
                    other.SetImage(data);
                    other.Assemble();
                }
            }
            catch (WebPMuxException) { }
            catch (WebPException) { }
        }

        [Theory, MemberData(nameof(FuzzFiles))]
        public void FuzzOnlyThrowsMuxExceptions(string name)
        {
            byte[] original = Bytes(name);
            var random = new Random(name.Length * 7919 + original.Length);
            for (int iter = 0; iter < 400; iter++)
            {
                byte[] data = (byte[])original.Clone();
                switch (iter % 4)
                {
                    case 0: // flip bytes
                        for (int k = random.Next(1, 8); k > 0; k--) data[random.Next(data.Length)] ^= (byte)random.Next(1, 256);
                        break;
                    case 1: // truncate
                        Array.Resize(ref data, random.Next(data.Length));
                        break;
                    case 2: // corrupt a chunk size or the RIFF size (headers are in the first few hundred bytes)
                        int at = 4 + 2 * random.Next(Math.Min(data.Length, 400) / 2 - 3);
                        uint v = (uint)random.Next() * (uint)random.Next(1, 4);
                        data[at] = (byte)v; data[at + 1] = (byte)(v >> 8); data[at + 2] = (byte)(v >> 16); data[at + 3] = (byte)(v >> 24);
                        break;
                    default: // flip bits near the start, where the chunk headers are
                        for (int k = random.Next(1, 4); k > 0; k--) data[random.Next(Math.Min(64, data.Length))] ^= (byte)(1 << random.Next(8));
                        break;
                }
                Exercise(data);
            }
        }

        [Fact]
        public void FuzzRandomBytes()
        {
            var random = new Random(42);
            for (int iter = 0; iter < 2000; iter++)
            {
                byte[] data = new byte[random.Next(0, 80)];
                random.NextBytes(data);
                if (data.Length >= 16 && iter % 2 == 0)
                {
                    "RIFF"u8.CopyTo(data);
                    "WEBP"u8.CopyTo(data.AsSpan(8));
                    (iter % 4 == 0 ? "VP8X"u8 : "VP8L"u8).CopyTo(data.AsSpan(12));
                }
                Exercise(data);
            }
        }
    }
}
