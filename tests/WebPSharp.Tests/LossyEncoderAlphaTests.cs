// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// BSD-3-Clause: see LICENSE.

using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// The lossy cases whose source has transparency, checked without the alpha encoder: cwebp's ALPH payload is fed
    /// to the lossy encoder through its test hook, so the RIFF/VP8X/ALPH/VP8 output must match cwebp byte for byte.
    /// This covers YUVA conversion, WebPCleanupTransparentArea and the container for those images.
    /// </summary>
    public class LossyEncoderAlphaTests
    {
        public static IEnumerable<object[]> Cases()
        {
            foreach (object[] c in EncoderTests.Cases("lossy_"))
            {
                string path = Path.Combine(TestData.Root, "encode", (string)c[0] + ".webp");
                if (File.Exists(path) && FindAlph(File.ReadAllBytes(path)) != null) yield return c;
            }
        }

        static byte[]? FindAlph(byte[] webp)
        {
            int pos = 12;
            while (pos + 8 <= webp.Length)
            {
                string tag = System.Text.Encoding.ASCII.GetString(webp, pos, 4);
                int size = BitConverter.ToInt32(webp, pos + 4);
                if (tag == "ALPH") return webp.AsSpan(pos + 8, size).ToArray();
                pos += 8 + size + (size & 1);
            }
            return null;
        }

        [Theory, MemberData(nameof(Cases))]
        public void LossyWithCwebpAlpha(string name, string source, string args)
        {
            string dir = Path.Combine(TestData.Root, "encode");
            var (w, h, rgba) = TestData.ReadPam(Path.Combine(dir, source + ".pam"));
            byte[] expected = File.ReadAllBytes(Path.Combine(dir, name + ".webp"));
            Lossy.VP8Encoder.TestAlphaOverride = FindAlph(expected);
            byte[] actual;
            try
            {
                actual = WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, EncoderTests.OptionsFromCwebpArgs(args));
            }
            finally
            {
                Lossy.VP8Encoder.TestAlphaOverride = null;
            }
            if (!expected.AsSpan().SequenceEqual(actual))
            {
                int first = 0;
                while (first < Math.Min(expected.Length, actual.Length) && expected[first] == actual[first]) first++;
                Assert.Fail($"cwebp wrote {expected.Length} bytes, we wrote {actual.Length}; first difference at byte {first}.");
            }
        }
    }
}
