using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// WebPAnimationEncoder against img2webp: every case in testdata/animenc/cases.txt (name|set|img2webp args) must
    /// produce img2webp's exact bytes, and decode back to the input frames at their timestamps.
    /// </summary>
    public class AnimationEncoderTests
    {
        readonly Xunit.Abstractions.ITestOutputHelper _output;

        public AnimationEncoderTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

        static string Dir => Path.Combine(TestData.Root, "animenc");

        public static IEnumerable<object[]> Cases()
        {
            string file = Path.Combine(Dir, "cases.txt");
            if (!File.Exists(file)) yield break;
            foreach (string line in File.ReadAllLines(file))
            {
                string[] parts = line.Split('|');
                if (parts.Length == 3) yield return new object[] { parts[0], parts[1], parts[2] };
            }
        }

        sealed class Frame
        {
            public byte[] Rgba = Array.Empty<byte>();
            public int Timestamp;
            public int Duration;
            public WebPEncoderOptions Options = new WebPEncoderOptions();
        }

        sealed class Animation
        {
            public int Width, Height;
            public WebPAnimationEncoderOptions Options = new WebPAnimationEncoderOptions();
            public readonly List<Frame> Frames = new List<Frame>();
            public int EndTimestamp;
        }

        static readonly Dictionary<string, (int, int, byte[])[]> FrameSets = new Dictionary<string, (int, int, byte[])[]>();

        static (int Width, int Height, byte[] Rgba)[] LoadSet(string set)
        {
            lock (FrameSets)
            {
                if (!FrameSets.TryGetValue(set, out var frames))
                {
                    var list = new List<(int, int, byte[])>();
                    for (int i = 0; File.Exists(Path.Combine(Dir, set, $"frame{i}.pam")); i++)
                        list.Add(TestData.ReadPam(Path.Combine(Dir, set, $"frame{i}.pam")));
                    frames = list.ToArray();
                    FrameSets[set] = frames;
                }
                return frames;
            }
        }

        /// <summary>img2webp's two option passes (examples/img2webp.c): global options first, then frame options in order.</summary>
        static Animation ParseImg2WebP(string set, string args)
        {
            var frames = LoadSet(set);
            var tokens = new List<string>();
            foreach (string t in args.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (t == "@*") tokens.AddRange(Enumerable.Range(0, frames.Length).Select(i => "@" + i));
                else tokens.Add(t);
            }

            var anim = new Animation { Width = frames[0].Width, Height = frames[0].Height };
            var config = new WebPEncoderOptions();
            var used = new bool[tokens.Count];
            for (int c = 0; c < tokens.Count; c++)
            {
                switch (tokens[c])
                {
                    case "-kmin": anim.Options.KeyframeMin = int.Parse(tokens[c + 1], CultureInfo.InvariantCulture); used[c] = used[++c] = true; break;
                    case "-kmax": anim.Options.KeyframeMax = int.Parse(tokens[c + 1], CultureInfo.InvariantCulture); used[c] = used[++c] = true; break;
                    case "-loop": anim.Options.LoopCount = int.Parse(tokens[c + 1], CultureInfo.InvariantCulture); used[c] = used[++c] = true; break;
                    case "-min_size": anim.Options.MinimizeSize = true; used[c] = true; break;
                    case "-mixed": anim.Options.AllowMixed = true; config.Lossless = false; used[c] = true; break;
                    case "-near_lossless": config.NearLossless = int.Parse(tokens[c + 1], CultureInfo.InvariantCulture); used[c] = used[++c] = true; break;
                    case "-sharp_yuv": config.UseSharpYuv = true; used[c] = true; break;
                }
            }

            config.Lossless = true;
            int duration = 100, timestamp = 0;
            for (int c = 0; c < tokens.Count; c++)
            {
                if (used[c]) continue;
                string t = tokens[c];
                switch (t)
                {
                    case "-lossy": if (!anim.Options.AllowMixed) config.Lossless = false; break;
                    case "-lossless": if (!anim.Options.AllowMixed) config.Lossless = true; break;
                    case "-q": config.Quality = float.Parse(tokens[++c], CultureInfo.InvariantCulture); break;
                    case "-m": config.Method = int.Parse(tokens[++c], CultureInfo.InvariantCulture); break;
                    case "-d": duration = int.Parse(tokens[++c], CultureInfo.InvariantCulture); break;
                    case "-exact": config.Exact = true; break;
                    case "-noexact": config.Exact = false; break;
                    default:
                        Assert.StartsWith("@", t);
                        anim.Frames.Add(new Frame
                        {
                            Rgba = frames[int.Parse(t.Substring(1), CultureInfo.InvariantCulture)].Rgba,
                            Timestamp = timestamp,
                            Duration = duration,
                            Options = config.Clone(),
                        });
                        timestamp += duration;
                        break;
                }
            }
            anim.EndTimestamp = timestamp;
            return anim;
        }

        static byte[] Encode(Animation anim)
        {
            var enc = new WebPAnimationEncoder(anim.Width, anim.Height, anim.Options);
            foreach (Frame f in anim.Frames) enc.AddFrame(f.Rgba, WebPPixelFormat.Rgba32, f.Timestamp, f.Options);
            return enc.Assemble(anim.EndTimestamp);
        }

        static void AssertSameBytes(byte[] expected, byte[] actual, string what)
        {
            if (expected.AsSpan().SequenceEqual(actual)) return;
            int first = 0;
            while (first < Math.Min(expected.Length, actual.Length) && expected[first] == actual[first]) first++;
            Assert.Fail($"{what} wrote {expected.Length} bytes, we wrote {actual.Length}; first difference at byte {first}.");
        }

        [Theory, MemberData(nameof(Cases))]
        public void MatchesImg2WebP(string name, string set, string args)
        {
            Animation anim = ParseImg2WebP(set, args);
            byte[] expected = File.ReadAllBytes(Path.Combine(Dir, name + ".webp"));
            AssertSameBytes(expected, Encode(anim), "img2webp");
        }

        [Theory, MemberData(nameof(Cases))]
        public void DecodesToTheInputFrames(string name, string set, string args)
        {
            Animation anim = ParseImg2WebP(set, args);
            byte[] webp = Encode(anim);
            bool exact = anim.Frames.All(f => f.Options.Lossless && f.Options.NearLossless == 100) && !anim.Options.AllowMixed;
            // Per-pixel random noise is lossy's worst case: it keeps only the rough colour.
            CheckDecode(anim, webp, exact, name, maxMeanError: set == "noise" ? 48 : 12);
        }

        /// <summary>
        /// Decodes the animation and compares the canvas shown at each input frame's timestamp with that frame:
        /// exactly where it is visible (and its alpha everywhere) for lossless, within a mean error for lossy.
        /// The total duration must be the end timestamp.
        /// </summary>
        static void CheckDecode(Animation anim, byte[] webp, bool exact, string name, double maxMeanError)
        {
            var dec = new WebPAnimationDecoder(webp);
            Assert.Equal(anim.Width, dec.CanvasWidth);
            Assert.Equal(anim.Height, dec.CanvasHeight);
            if (dec.FrameCount > 1) Assert.Equal(anim.Options.LoopCount, dec.LoopCount);

            var canvases = new List<(int Start, int End, byte[] Canvas)>();
            int start = 0;
            while (dec.DecodeNextFrame())
            {
                canvases.Add((start, dec.Timestamp, dec.Canvas.ToArray()));
                start = dec.Timestamp;
            }
            int first = anim.Frames[0].Timestamp;
            if (canvases.Count > 1) Assert.Equal(anim.EndTimestamp - first, start);

            foreach (Frame f in anim.Frames)
            {
                if (f.Duration == 0) continue;
                // A still image (single-frame output) has no timing: it shows every input frame.
                byte[] canvas = canvases.Count == 1 ? canvases[0].Canvas
                    : canvases.First(c => c.Start <= f.Timestamp - first && f.Timestamp - first < c.End).Canvas;
                long sum = 0, count = 0;
                for (int i = 0; i < f.Rgba.Length; i += 4)
                {
                    int alpha = f.Rgba[i + 3];
                    if (exact)
                    {
                        if (alpha == 0)
                        {
                            Assert.True(canvas[i + 3] == 0, $"{name} at {f.Timestamp} ms: pixel {i / 4} should be transparent.");
                        }
                        else if (canvas[i] != f.Rgba[i] || canvas[i + 1] != f.Rgba[i + 1] || canvas[i + 2] != f.Rgba[i + 2] || canvas[i + 3] != alpha)
                        {
                            Assert.Fail($"{name} at {f.Timestamp} ms: pixel {i / 4} is {canvas[i]},{canvas[i + 1]},{canvas[i + 2]},{canvas[i + 3]}, " +
                                        $"input {f.Rgba[i]},{f.Rgba[i + 1]},{f.Rgba[i + 2]},{alpha}.");
                        }
                    }
                    else
                    {
                        for (int ch = 0; ch < 4; ch++) sum += Math.Abs(canvas[i + ch] - f.Rgba[i + ch]) * (ch == 3 ? 1 : alpha) / (ch == 3 ? 1 : 255);
                        count += 4;
                    }
                }
                if (!exact)
                {
                    double mean = (double)sum / count;
                    Assert.True(mean < maxMeanError, $"{name} at {f.Timestamp} ms: mean error {mean:F2}.");
                }
            }
        }

        // ------------------------------------------------------------ API behaviour

        static byte[] Pixels(int w, int h, int seed, bool alpha = false)
        {
            var rnd = new Random(seed);
            var px = new byte[w * h * 4];
            // Blocky content, so sub-rectangles and palettes come into play.
            int bw = 1 + rnd.Next(6), bh = 1 + rnd.Next(6);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    var r = new Random(seed * 7919 + (x / bw) * 31 + (y / bh) * 1009);
                    int i = (y * w + x) * 4;
                    px[i] = (byte)r.Next(256);
                    px[i + 1] = (byte)r.Next(256);
                    px[i + 2] = (byte)r.Next(256);
                    px[i + 3] = alpha ? (byte)(r.Next(3) switch { 0 => 0, 1 => 255, _ => r.Next(256) }) : (byte)255;
                    if (px[i + 3] == 0) px[i] = px[i + 1] = px[i + 2] = 0;
                }
            }
            return px;
        }

        [Fact]
        public void NullOptionsMeanLosslessDefaults()
        {
            byte[] a = Pixels(40, 30, 1), b = Pixels(40, 30, 2);
            var e1 = new WebPAnimationEncoder(40, 30);
            e1.AddFrame(a, WebPPixelFormat.Rgba32, 0);
            e1.AddFrame(b, WebPPixelFormat.Rgba32, 100);
            var e2 = new WebPAnimationEncoder(40, 30, new WebPAnimationEncoderOptions());
            e2.AddFrame(a, WebPPixelFormat.Rgba32, 0, new WebPEncoderOptions { Lossless = true });
            e2.AddFrame(b, WebPPixelFormat.Rgba32, 100, new WebPEncoderOptions { Lossless = true });
            Assert.Equal(e2.Assemble(200), e1.Assemble(200));
        }

        [Fact]
        public void PixelFormatsStrideAndFlipGiveTheSameFile()
        {
            const int w = 33, h = 21;
            byte[] f0 = Pixels(w, h, 5, alpha: true), f1 = Pixels(w, h, 6, alpha: true);
            var reference = new WebPAnimationEncoder(w, h);
            reference.AddFrame(f0, WebPPixelFormat.Rgba32, 0);
            reference.AddFrame(f1, WebPPixelFormat.Rgba32, 80);
            byte[] expected = reference.Assemble(160);

            foreach (WebPPixelFormat format in new[] { WebPPixelFormat.Bgra32, WebPPixelFormat.Argb32 })
            {
                int stride = w * 4 + 12;
                var enc = new WebPAnimationEncoder(w, h);
                enc.AddFrame(Convert(f0, w, h, format, stride, flip: true), format, 0, null, stride, flipVertically: true);
                enc.AddFrame(Convert(f1, w, h, format, stride, flip: true), format, 80, null, stride, flipVertically: true);
                Assert.Equal(expected, enc.Assemble(160));
            }
        }

        static byte[] Convert(byte[] rgba, int w, int h, WebPPixelFormat format, int stride, bool flip)
        {
            var dst = new byte[stride * h];
            for (int y = 0; y < h; y++)
            {
                int d = (flip ? h - 1 - y : y) * stride;
                for (int x = 0; x < w; x++, d += 4)
                {
                    int s = (y * w + x) * 4;
                    byte r = rgba[s], g = rgba[s + 1], b = rgba[s + 2], a = rgba[s + 3];
                    if (format == WebPPixelFormat.Bgra32) { dst[d] = b; dst[d + 1] = g; dst[d + 2] = r; dst[d + 3] = a; }
                    else { dst[d] = a; dst[d + 1] = r; dst[d + 2] = g; dst[d + 3] = b; }
                }
            }
            return dst;
        }

        [Fact]
        public void OpaqueRgb24MatchesRgba32()
        {
            const int w = 20, h = 14;
            byte[] f0 = Pixels(w, h, 11), f1 = Pixels(w, h, 12);
            byte[] Rgb(byte[] p) => Enumerable.Range(0, w * h).SelectMany(i => new[] { p[i * 4], p[i * 4 + 1], p[i * 4 + 2] }).ToArray();
            var a = new WebPAnimationEncoder(w, h);
            a.AddFrame(f0, WebPPixelFormat.Rgba32, 0, new WebPEncoderOptions());
            a.AddFrame(f1, WebPPixelFormat.Rgba32, 50, new WebPEncoderOptions());
            var b = new WebPAnimationEncoder(w, h);
            b.AddFrame(Rgb(f0), WebPPixelFormat.Rgb24, 0, new WebPEncoderOptions());
            b.AddFrame(Rgb(f1), WebPPixelFormat.Rgb24, 50, new WebPEncoderOptions());
            Assert.Equal(a.Assemble(100), b.Assemble(100));
        }

        [Fact]
        public void AssembleWithoutEndTimestampUsesTheAverageDuration()
        {
            var enc = new WebPAnimationEncoder(16, 16);
            enc.AddFrame(Pixels(16, 16, 1), WebPPixelFormat.Rgba32, 0);
            enc.AddFrame(Pixels(16, 16, 2), WebPPixelFormat.Rgba32, 100);
            enc.AddFrame(Pixels(16, 16, 3), WebPPixelFormat.Rgba32, 300);
            var dec = new WebPAnimationDecoder(enc.Assemble());
            var durations = new List<int>();
            while (dec.DecodeNextFrame()) durations.Add(dec.FrameDuration);
            Assert.Equal(new[] { 100, 200, 150 }, durations);
        }

        [Fact]
        public void MetadataIsAddedAsWebPMetadataApplyWould()
        {
            var meta = new WebPMetadata(new byte[] { 1, 2, 3, 4, 5 }, new byte[] { 9, 8, 7 }, System.Text.Encoding.UTF8.GetBytes("<x:xmpmeta/>"));
            WebPAnimationEncoder Make()
            {
                var e = new WebPAnimationEncoder(24, 24);
                e.AddFrame(Pixels(24, 24, 1), WebPPixelFormat.Rgba32, 0);
                e.AddFrame(Pixels(24, 24, 2), WebPPixelFormat.Rgba32, 40);
                return e;
            }
            byte[] withMeta = Make().Assemble(80, meta);
            Assert.Equal(WebPMetadata.Apply(Make().Assemble(80), meta), withMeta);
            WebPMetadata back = WebPMetadata.Read(withMeta);
            Assert.Equal(meta.Icc, back.Icc);
            Assert.Equal(meta.Exif, back.Exif);
            Assert.Equal(meta.Xmp, back.Xmp);
            Assert.Equal(2, new WebPAnimationDecoder(withMeta).FrameCount);
            // Null metadata (or all-empty fields) adds nothing.
            Assert.Equal(Make().Assemble(80), Make().Assemble(80, null));
            Assert.Equal(Make().Assemble(80), Make().Assemble(80, new WebPMetadata(Array.Empty<byte>(), null, null)));
        }

        [Fact]
        public void LaterChangesToTheCallersOptionsDontReachTheEncoder()
        {
            byte[] f0 = Pixels(32, 32, 1), f1 = Pixels(32, 32, 2);
            var opts = new WebPAnimationEncoderOptions { KeyframeMin = 1, KeyframeMax = 2 };
            var config = new WebPEncoderOptions { Quality = 60 };
            var a = new WebPAnimationEncoder(32, 32, opts);
            opts.AllowMixed = true;
            a.AddFrame(f0, WebPPixelFormat.Rgba32, 0, config);
            config.Quality = 5;
            a.AddFrame(f1, WebPPixelFormat.Rgba32, 100, new WebPEncoderOptions { Quality = 60 });

            var b = new WebPAnimationEncoder(32, 32, new WebPAnimationEncoderOptions { KeyframeMin = 1, KeyframeMax = 2 });
            b.AddFrame(f0, WebPPixelFormat.Rgba32, 0, new WebPEncoderOptions { Quality = 60 });
            b.AddFrame(f1, WebPPixelFormat.Rgba32, 100, new WebPEncoderOptions { Quality = 60 });
            Assert.Equal(b.Assemble(200), a.Assemble(200));
        }

        // ------------------------------------------------------------ argument validation

        [Theory]
        [InlineData(0, 10)]
        [InlineData(10, 0)]
        [InlineData(-1, 10)]
        [InlineData(10, int.MinValue)]
        [InlineData(65536, 65536)]
        public void BadCanvasSizesAreRejected(int w, int h)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new WebPAnimationEncoder(w, h));
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(65536)]
        public void BadLoopCountIsRejected(int loop)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new WebPAnimationEncoder(8, 8, new WebPAnimationEncoderOptions { LoopCount = loop }));
        }

        [Fact]
        public void BadBuffersAreRejected()
        {
            var enc = new WebPAnimationEncoder(10, 10);
            Assert.Throws<ArgumentException>(() => enc.AddFrame(new byte[10 * 10 * 4 - 1], WebPPixelFormat.Rgba32, 0));
            Assert.Throws<ArgumentException>(() => enc.AddFrame(new byte[10 * 10 * 4], WebPPixelFormat.Rgba32, 0, null, stride: 39));
            Assert.Throws<ArgumentException>(() => enc.AddFrame(new byte[10 * 10 * 4], WebPPixelFormat.Rgba32, 0, null, stride: 44));
            Assert.Throws<ArgumentException>(() => enc.AddFrame(new byte[10 * 10 * 3 - 1], WebPPixelFormat.Rgb24, 0));
            // Nothing was added: assembling now has no frames.
            Assert.Throws<InvalidOperationException>(() => enc.Assemble(0));
        }

        [Fact]
        public void InvalidFrameOptionsAreRejected()
        {
            var enc = new WebPAnimationEncoder(8, 8);
            var e = Assert.Throws<ArgumentException>(() => enc.AddFrame(new byte[256], WebPPixelFormat.Rgba32, 0, new WebPEncoderOptions { Quality = 101 }));
            Assert.Equal("options", e.ParamName);
            e = Assert.Throws<ArgumentException>(() => enc.AddFrame(new byte[256], WebPPixelFormat.Rgba32, 0, new WebPEncoderOptions { Method = 7 }));
            Assert.Equal("options", e.ParamName);
        }

        [Fact]
        public void TimestampsMustNotDecrease()
        {
            var enc = new WebPAnimationEncoder(8, 8);
            enc.AddFrame(Pixels(8, 8, 1), WebPPixelFormat.Rgba32, 1000);
            var e = Assert.Throws<ArgumentOutOfRangeException>(() => enc.AddFrame(Pixels(8, 8, 2), WebPPixelFormat.Rgba32, 999));
            Assert.Equal("timestampMs", e.ParamName);
            // More than 2^24 - 1 ms after the previous frame.
            Assert.Throws<ArgumentOutOfRangeException>(() => enc.AddFrame(Pixels(8, 8, 2), WebPPixelFormat.Rgba32, 1000 + (1 << 24)));
            Assert.Equal("endTimestampMs", Assert.Throws<ArgumentOutOfRangeException>(() => enc.Assemble(999)).ParamName);
            // Equal timestamps are fine (a 0 ms frame), as is a gap just under 2^24.
            enc.AddFrame(Pixels(8, 8, 2), WebPPixelFormat.Rgba32, 1000);
            enc.AddFrame(Pixels(8, 8, 3), WebPPixelFormat.Rgba32, 1000 + (1 << 24) - 1);
            byte[] webp = enc.Assemble(1000 + (1 << 24) - 1 + 50);
            var dec = new WebPAnimationDecoder(webp);
            var durations = new List<int>();
            while (dec.DecodeNextFrame()) durations.Add(dec.FrameDuration);
            Assert.Equal((1 << 24) - 1 + 50, durations.Sum());
        }

        [Fact]
        public void FailedCallsLeaveTheAnimationAsItWas()
        {
            byte[] f0 = Pixels(24, 16, 1), f1 = Pixels(24, 16, 2), f2 = Pixels(24, 16, 3);
            var clean = new WebPAnimationEncoder(24, 16);
            clean.AddFrame(f0, WebPPixelFormat.Rgba32, 0);
            clean.AddFrame(f1, WebPPixelFormat.Rgba32, 70);
            clean.AddFrame(f2, WebPPixelFormat.Rgba32, 150);

            var noisy = new WebPAnimationEncoder(24, 16);
            noisy.AddFrame(f0, WebPPixelFormat.Rgba32, 0);
            Assert.ThrowsAny<Exception>(() => noisy.AddFrame(f1, WebPPixelFormat.Rgba32, -5));
            Assert.ThrowsAny<Exception>(() => noisy.AddFrame(f1, WebPPixelFormat.Rgba32, 70, new WebPEncoderOptions { Segments = 0 }));
            Assert.ThrowsAny<Exception>(() => noisy.AddFrame(new byte[3], WebPPixelFormat.Rgba32, 70));
            noisy.AddFrame(f1, WebPPixelFormat.Rgba32, 70);
            noisy.AddFrame(f2, WebPPixelFormat.Rgba32, 150);
            Assert.Equal(clean.Assemble(230), noisy.Assemble(230));
        }

        [Fact]
        public void NothingCanBeAddedAfterAssemble()
        {
            var enc = new WebPAnimationEncoder(8, 8);
            enc.AddFrame(Pixels(8, 8, 1), WebPPixelFormat.Rgba32, 0);
            byte[] webp = enc.Assemble(100);
            Assert.Throws<InvalidOperationException>(() => enc.AddFrame(Pixels(8, 8, 2), WebPPixelFormat.Rgba32, 200));
            Assert.Throws<InvalidOperationException>(() => enc.Assemble(200));
            // Assemble() (no end timestamp), or with the same one, returns the same file again.
            Assert.Equal(webp, enc.Assemble());
            Assert.Equal(webp, enc.Assemble(100));
        }

        [Fact]
        public void NoFramesCantBeAssembled()
        {
            Assert.Throws<InvalidOperationException>(() => new WebPAnimationEncoder(8, 8).Assemble());
            Assert.Throws<InvalidOperationException>(() => new WebPAnimationEncoder(8, 8).Assemble(100));
        }

        [Fact]
        public void FramesLargerThanWebPAllowsFailWithBadDimension()
        {
            var enc = new WebPAnimationEncoder(16384, 1);
            var px = new byte[16384 * 4];
            for (int i = 0; i < px.Length; i++) px[i] = 0xff;
            var e = Assert.Throws<WebPEncodeException>(() => enc.AddFrame(px, WebPPixelFormat.Rgba32, 0));
            Assert.Equal(WebPEncodeError.BadDimension, e.Error);
        }

        /// <summary>
        /// Random small animations with random settings: they must encode, and decode back to the input frames
        /// (exactly for lossless with Exact, as transparent pixels are compared by alpha only otherwise).
        /// </summary>
        [Fact]
        public void RandomAnimationsRoundTrip()
        {
            var rnd = new Random(20261204);
            for (int iter = 0; iter < 120; iter++)
            {
                int w = 1 + rnd.Next(40), h = 1 + rnd.Next(40);
                bool alpha = rnd.Next(2) == 0;
                var anim = new Animation
                {
                    Width = w,
                    Height = h,
                    Options = new WebPAnimationEncoderOptions
                    {
                        MinimizeSize = rnd.Next(4) == 0,
                        AllowMixed = rnd.Next(4) == 0,
                        KeyframeMin = rnd.Next(-3, 8),
                        KeyframeMax = rnd.Next(-2, 10),
                        LoopCount = rnd.Next(3),
                    },
                };
                bool lossless = rnd.Next(2) == 0;
                int frames = 1 + rnd.Next(7);
                int t = rnd.Next(-1000, 1000);
                byte[] prev = Pixels(w, h, rnd.Next(), alpha);
                for (int i = 0; i < frames; i++)
                {
                    // Mostly small edits of the previous frame, sometimes a repeat, sometimes all new.
                    byte[] px = (byte[])prev.Clone();
                    int kind = rnd.Next(4);
                    if (kind == 3) px = Pixels(w, h, rnd.Next(), alpha);
                    else if (kind != 2)
                    {
                        byte[] patch = Pixels(w, h, rnd.Next(), alpha);
                        int x0 = rnd.Next(w), y0 = rnd.Next(h), x1 = rnd.Next(x0, w), y1 = rnd.Next(y0, h);
                        for (int y = y0; y <= y1; y++)
                            Array.Copy(patch, (y * w + x0) * 4, px, (y * w + x0) * 4, (x1 - x0 + 1) * 4);
                    }
                    int d = rnd.Next(5) == 0 ? 0 : 1 + rnd.Next(300);
                    anim.Frames.Add(new Frame
                    {
                        Rgba = px,
                        Timestamp = t,
                        Duration = d,
                        Options = lossless ? new WebPEncoderOptions { Lossless = true, Exact = true, Method = rnd.Next(7), Quality = rnd.Next(101) }
                                           : new WebPEncoderOptions { Quality = 50 + rnd.Next(51), Method = rnd.Next(7) },
                    });
                    t += d;
                    prev = px;
                }
                anim.EndTimestamp = t;
                byte[] webp = Encode(anim);
                CheckDecode(anim, webp, lossless && !anim.Options.AllowMixed, $"random #{iter} ({w}x{h})", maxMeanError: 48);
            }
        }

        [Fact]
        public void PhotoTiming()
        {
            // Not an assertion on speed: encodes the 10-frame 512x384 photo animation at default settings (lossless)
            // and lossy, and reports how long it took, for comparison with img2webp.
            if (!File.Exists(Path.Combine(Dir, "photo", "frame0.pam"))) return;
            foreach (string args in new[] { "@*", "-lossy @*" })
            {
                Animation anim = ParseImg2WebP("photo", args);
                Encode(anim);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Encode(anim);
                _output.WriteLine($"photo '{args}': {sw.ElapsedMilliseconds} ms");
            }
        }
    }
}
