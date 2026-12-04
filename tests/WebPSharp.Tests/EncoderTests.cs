using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// Every case in testdata/encode/cases.txt (name|source|cwebp args) must encode to exactly cwebp's bytes,
    /// and decode back to what libwebp decodes from cwebp's file.
    /// </summary>
    public class EncoderTests
    {
        public static IEnumerable<object[]> Cases(string kind)
        {
            string file = Path.Combine(TestData.Root, "encode", "cases.txt");
            if (!File.Exists(file)) yield break;
            foreach (string line in File.ReadAllLines(file))
            {
                string[] parts = line.Split('|');
                if (parts.Length == 3 && parts[0].StartsWith(kind, StringComparison.Ordinal))
                    yield return new object[] { parts[0], parts[1], parts[2] };
            }
        }

        public static IEnumerable<object[]> LossyCases() => Cases("lossy_");
        public static IEnumerable<object[]> LosslessCases() => Cases("lossless_");

        [Theory, MemberData(nameof(LossyCases))]
        public void Lossy(string name, string source, string args) => Check(name, source, args);

        [Theory, MemberData(nameof(LosslessCases))]
        public void Lossless(string name, string source, string args) => Check(name, source, args);

        static void Check(string name, string source, string args)
        {
            string dir = Path.Combine(TestData.Root, "encode");
            var (w, h, rgba) = TestData.ReadPam(Path.Combine(dir, source + ".pam"));
            byte[] expected = File.ReadAllBytes(Path.Combine(dir, name + ".webp"));
            byte[] actual = WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, OptionsFromCwebpArgs(args));
            if (!expected.AsSpan().SequenceEqual(actual))
            {
                int first = 0;
                while (first < Math.Min(expected.Length, actual.Length) && expected[first] == actual[first]) first++;
                Assert.Fail($"cwebp wrote {expected.Length} bytes, we wrote {actual.Length}; first difference at byte {first}.");
            }
        }

        /// <summary>The cwebp flags used in cases.txt, applied in cwebp's order (preset first, -z last).</summary>
        public static WebPEncoderOptions OptionsFromCwebpArgs(string args)
        {
            string[] a = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var o = new WebPEncoderOptions();
            int presetAt = Array.IndexOf(a, "-preset");
            if (presetAt >= 0)
            {
                var preset = (WebPPreset)Enum.Parse(typeof(WebPPreset), a[presetAt + 1], ignoreCase: true);
                o = WebPEncoderOptions.FromPreset(preset, o.Quality);
            }
            int? z = null;
            bool useZ = true;
            float F(string s) => float.Parse(s, CultureInfo.InvariantCulture);
            int I(string s) => int.Parse(s, CultureInfo.InvariantCulture);
            for (int i = 0; i < a.Length; i++)
            {
                switch (a[i])
                {
                    case "-preset": i++; break;
                    case "-q": o.Quality = F(a[++i]); useZ = false; break;
                    case "-m": o.Method = I(a[++i]); useZ = false; break;
                    case "-z": z = I(a[++i]); break;
                    case "-lossless": o.Lossless = true; break;
                    case "-near_lossless": o.NearLossless = I(a[++i]); o.Lossless = true; break;
                    case "-hint": o.ImageHint = (WebPImageHint)Enum.Parse(typeof(WebPImageHint), a[++i], ignoreCase: true); break;
                    case "-exact": o.Exact = true; break;
                    case "-sns": o.SnsStrength = I(a[++i]); break;
                    case "-f": o.FilterStrength = I(a[++i]); break;
                    case "-sharpness": o.FilterSharpness = I(a[++i]); break;
                    case "-nostrong": o.FilterType = 0; break;
                    case "-af": o.AutoFilter = true; break;
                    case "-segments": o.Segments = I(a[++i]); break;
                    case "-pass": o.Pass = I(a[++i]); break;
                    case "-size": o.TargetSize = I(a[++i]); break;
                    case "-psnr": o.TargetPsnr = F(a[++i]); break;
                    case "-qrange": o.QMin = I(a[++i]); o.QMax = I(a[++i]); break;
                    case "-partition_limit": o.PartitionLimit = I(a[++i]); break;
                    case "-pre": o.Preprocessing = I(a[++i]); break;
                    case "-jpeg_like": o.EmulateJpegSize = true; break;
                    case "-low_memory": o.LowMemory = true; break;
                    case "-sharp_yuv": o.UseSharpYuv = true; break;
                    case "-alpha_q": o.AlphaQuality = I(a[++i]); break;
                    case "-alpha_method": o.AlphaCompression = I(a[++i]) != 0; break;
                    case "-alpha_filter": o.AlphaFiltering = a[++i] switch { "none" => 0, "fast" => 1, _ => 2 }; break;
                    default: throw new ArgumentException("Unmapped cwebp flag " + a[i]);
                }
            }
            // cwebp: "If a target size or PSNR was given, but somehow the -pass option was omitted, force a reasonable value."
            if ((o.TargetSize > 0 || o.TargetPsnr > 0) && o.Pass == 1) o.Pass = 6;
            if (z.HasValue && useZ)
            {
                var p = WebPEncoderOptions.LosslessPreset(z.Value); // as WebPConfigLosslessPreset: implies lossless
                o.Lossless = true;
                o.Method = p.Method;
                o.Quality = p.Quality;
            }
            return o;
        }
    }
}
