using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// Progress reports and cancellation (libwebp's progress hook): the reports are libwebp's, value for value
    /// (checked against cwebp -progress), a cancel stops the encode with OperationCanceledException, and neither
    /// changes the output.
    /// </summary>
    public class ProgressTests
    {
        // Calls back on the encoding thread (Progress<T> would post to the thread pool).
        sealed class SyncProgress : IProgress<int>
        {
            readonly Action<int> _report;
            public SyncProgress(Action<int> report) => _report = report;
            public void Report(int value) => _report(value);
        }

        static (int W, int H, byte[] Rgba) Source(string name) =>
            TestData.ReadPam(Path.Combine(TestData.Root, "encode", name + ".pam"));

        static List<int> Encode(string source, string args, CancellationToken token = default)
        {
            var (w, h, rgba) = Source(source);
            var reports = new List<int>();
            WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, EncoderTests.OptionsFromCwebpArgs(args), 0, false,
                               new SyncProgress(reports.Add), token);
            return reports;
        }

        public static IEnumerable<object[]> AllCases() => EncoderTests.Cases("lossy_").Concat(EncoderTests.Cases("lossless_"));

        public static IEnumerable<object[]> SomeCases() =>
            AllCases().Where(c => new[] { "lossy_default", "lossy_pass6", "lossy_size", "lossy_alpha_m6", "lossy_tiny",
                                          "lossless_default", "lossless_z0", "lossless_z9", "lossless_near60",
                                          "lossless_alpha", "lossless_grid_z9", "lossless_one" }.Contains((string)c[0]));

        [Theory, MemberData(nameof(SomeCases))]
        public void ProgressNeverGoesDownAndEndsAt100(string name, string source, string args)
        {
            _ = name;
            List<int> reports = Encode(source, args);
            Assert.NotEmpty(reports);
            Assert.Equal(100, reports[reports.Count - 1]);
            for (int i = 0; i < reports.Count; i++)
            {
                Assert.InRange(reports[i], 0, 100);
                // Never down. libwebp can repeat a value: lossless reports 99 at the end of the stream and again
                // after it (two counters), and cwebp -progress shows it twice too.
                if (i > 0) Assert.True(reports[i] >= reports[i - 1], $"report {i}: {reports[i - 1]} then {reports[i]}");
            }
        }

        [Theory, MemberData(nameof(SomeCases))]
        public void ProgressAndTokenDontChangeTheBytes(string name, string source, string args)
        {
            var (w, h, rgba) = Source(source);
            WebPEncoderOptions options = EncoderTests.OptionsFromCwebpArgs(args);
            using var cts = new CancellationTokenSource();
            byte[] plain = WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, options);
            byte[] hooked = WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, options, 0, false, new SyncProgress(_ => { }), cts.Token);
            Assert.Equal(File.ReadAllBytes(Path.Combine(TestData.Root, "encode", name + ".webp")), plain);
            Assert.Equal(plain, hooked);
        }

        static string Cwebp => Path.Combine(TestData.Root, "bin", "cwebp");

        static readonly Regex CwebpReport = new Regex(@"\]:\s*(\d+) %", RegexOptions.Compiled);

        /// <summary>Every encode case reports exactly what cwebp -progress prints, in the same order.</summary>
        [Theory, MemberData(nameof(AllCases))]
        public void ProgressMatchesCwebp(string name, string source, string args)
        {
            if (!File.Exists(Cwebp)) return;
            string output = Path.Combine(Path.GetTempPath(), "webpsharp_progress_" + name + ".webp");
            var psi = new ProcessStartInfo(Cwebp)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            foreach (string a in args.Split(' ', StringSplitOptions.RemoveEmptyEntries)) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("-progress");
            psi.ArgumentList.Add(Path.Combine(TestData.Root, "encode", source + ".pam"));
            psi.ArgumentList.Add("-o");
            psi.ArgumentList.Add(output);
            string stderr;
            using (Process p = Process.Start(psi)!)
            {
                p.StandardOutput.ReadToEndAsync();
                stderr = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
            }
            File.Delete(output);
            List<int> expected = CwebpReport.Matches(stderr).Select(m => int.Parse(m.Groups[1].Value)).ToList();
            Assert.NotEmpty(expected);
            Assert.Equal(expected, Encode(source, args));
        }

        [Fact]
        public void CancelledBeforeStartThrowsWithoutReporting()
        {
            var (w, h, rgba) = Source("photo");
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var reports = new List<int>();
            var e = Assert.Throws<OperationCanceledException>(() =>
                WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, null, 0, false, new SyncProgress(reports.Add), cts.Token));
            Assert.Equal(cts.Token, e.CancellationToken);
            Assert.Empty(reports);
            Assert.Throws<OperationCanceledException>(() =>
                WebPEncoder.EncodeLossless(rgba, w, h, WebPPixelFormat.Rgba32, cancellationToken: cts.Token));
        }

        public static IEnumerable<object[]> CancelCases() => new[]
        {
            new object[] { "photo", "-q 75" },
            new object[] { "photo", "-q 80 -pass 6 -size 12000" },
            new object[] { "alpha", "-q 75 -alpha_filter best" },
            new object[] { "photo", "-lossless" },
            new object[] { "photo", "-lossless -z 9" },
            new object[] { "alpha", "-lossless" },
            new object[] { "grid", "-lossless -z 9" },
            new object[] { "photo", "-near_lossless 60" },
        };

        /// <summary>Cancelling from the progress callback at 30% stops the encode at that very report.</summary>
        [Theory, MemberData(nameof(CancelCases))]
        public void CancelFromTheCallbackStopsAtOnce(string source, string args)
        {
            var (w, h, rgba) = Source(source);
            using var cts = new CancellationTokenSource();
            var reports = new List<int>();
            var progress = new SyncProgress(p =>
            {
                reports.Add(p);
                if (p >= 30) cts.Cancel();
            });
            var e = Assert.Throws<OperationCanceledException>(() =>
                WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, EncoderTests.OptionsFromCwebpArgs(args), 0, false, progress, cts.Token));
            Assert.Equal(cts.Token, e.CancellationToken);
            Assert.Equal(WebPEncodeError.UserAbort, Assert.IsType<WebPEncodeException>(e.InnerException).Error);
            Assert.Single(reports, p => p >= 30); // nothing reported after the cancel
            Assert.InRange(reports[reports.Count - 1], 30, 99);

            // Nothing is left behind: the next encode is as before.
            Assert.Equal(File.ReadAllBytes(Path.Combine(TestData.Root, "encode", "lossy_default.webp")),
                         WebPEncoder.Encode(Source("photo").Rgba, 512, 384, WebPPixelFormat.Rgba32));
        }

        static byte[] Pixels(int w, int h, int seed)
        {
            var px = new byte[w * h * 4];
            var r = new Random(seed);
            for (int i = 0; i < px.Length; i += 4)
            {
                int x = i / 4 % w, y = i / 4 / w;
                px[i] = (byte)(x * 3 + seed * 40);
                px[i + 1] = (byte)(y * 5 + seed * 7);
                px[i + 2] = (byte)r.Next(256);
                px[i + 3] = 255;
            }
            return px;
        }

        /// <summary>
        /// A cancelled AddFrame leaves the animation as it was, wherever it stopped: the frame can be added again and
        /// the file is the same as one never cancelled. Cancel times vary, so some land before the call and some in it.
        /// </summary>
        [Fact]
        public void CancelledAddFrameLeavesTheAnimationAsItWas()
        {
            const int W = 192, H = 160;
            byte[] f0 = Pixels(W, H, 1), f1 = Pixels(W, H, 2), f2 = Pixels(W, H, 3);
            var options = new WebPEncoderOptions { Quality = 70 };
            var animOptions = new WebPAnimationEncoderOptions { AllowMixed = true };
            var clean = new WebPAnimationEncoder(W, H, animOptions);
            clean.AddFrame(f0, WebPPixelFormat.Rgba32, 0, options);
            clean.AddFrame(f1, WebPPixelFormat.Rgba32, 100, options);
            clean.AddFrame(f2, WebPPixelFormat.Rgba32, 200, options);
            byte[] expected = clean.Assemble(300);

            int cancelled = 0;
            foreach (int delayMs in new[] { 0, 1, 2, 3, 5, 8, 13, 20, 40 })
            {
                var enc = new WebPAnimationEncoder(W, H, animOptions);
                enc.AddFrame(f0, WebPPixelFormat.Rgba32, 0, options);
                using (var cts = new CancellationTokenSource())
                {
                    if (delayMs == 0) cts.Cancel(); else cts.CancelAfter(delayMs);
                    try
                    {
                        enc.AddFrame(f1, WebPPixelFormat.Rgba32, 100, options, cancellationToken: cts.Token);
                    }
                    catch (OperationCanceledException e)
                    {
                        Assert.Equal(cts.Token, e.CancellationToken);
                        cancelled++;
                        enc.AddFrame(f1, WebPPixelFormat.Rgba32, 100, options);
                    }
                }
                enc.AddFrame(f2, WebPPixelFormat.Rgba32, 200, options);
                Assert.Equal(expected, enc.Assemble(300));
            }
            Assert.True(cancelled > 0);
        }

        /// <summary>Assemble's one encode (a one-frame animation tried as a still image) can be cancelled, then retried.</summary>
        [Fact]
        public void CancelledAssembleCanBeRetried()
        {
            const int W = 192, H = 160;
            byte[] f0 = Pixels(W, H, 4);
            var clean = new WebPAnimationEncoder(W, H);
            clean.AddFrame(f0, WebPPixelFormat.Rgba32, 0);
            byte[] expected = clean.Assemble(100);

            foreach (int delayMs in new[] { 0, 1, 3, 10 })
            {
                var enc = new WebPAnimationEncoder(W, H);
                enc.AddFrame(f0, WebPPixelFormat.Rgba32, 0);
                using var cts = new CancellationTokenSource();
                if (delayMs == 0) cts.Cancel(); else cts.CancelAfter(delayMs);
                try
                {
                    Assert.Equal(expected, enc.Assemble(100, null, cts.Token));
                }
                catch (OperationCanceledException e)
                {
                    Assert.Equal(cts.Token, e.CancellationToken);
                    Assert.Equal(expected, enc.Assemble(100));
                }
            }
        }
    }
}
