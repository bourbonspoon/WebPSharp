using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>
    /// WebPMetadata against testdata/metadata (tools/make-metadata-testdata.sh): encoding with metadata must give
    /// cwebp -metadata's bytes, Apply must give webpmux -set/-strip's, and Read must return what went in.
    /// </summary>
    public class MetadataTests
    {
        static string Dir => Path.Combine(TestData.Root, "metadata");
        static byte[] Bytes(string relative) => File.ReadAllBytes(Path.Combine(TestData.Root, relative));
        static byte[]? Optional(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;

        public static IEnumerable<object[]> Cases()
        {
            string file = Path.Combine(Dir, "cases.txt");
            if (!TestData.Available || !File.Exists(file)) yield break;
            foreach (string line in File.ReadAllLines(file))
            {
                string[] p = line.Split('|');
                if (p.Length == 4) yield return new object[] { p[0], p[1], p[2], p[3] };
            }
        }

        /// <summary>The payloads cwebp keeps from a PNG set for a -metadata list, and the other cwebp args.</summary>
        static (WebPMetadata Metadata, string Args) Split(string set, string args)
        {
            string[] a = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            int at = Array.IndexOf(a, "-metadata");
            string[] kinds = at >= 0 ? a[at + 1].Split(',') : Array.Empty<string>();
            bool all = kinds.Contains("all");
            string prefix = Path.Combine(Dir, set);
            var m = new WebPMetadata(
                all || kinds.Contains("icc") ? Optional(prefix + ".icc") : null,
                all || kinds.Contains("exif") ? Optional(prefix + ".exif") : null,
                all || kinds.Contains("xmp") ? Optional(prefix + ".xmp") : null);
            string rest = string.Join(" ", at >= 0 ? a.Take(at).Concat(a.Skip(at + 2)) : a);
            return (m, rest);
        }

        static void AssertBytes(byte[] expected, byte[] actual)
        {
            if (expected.AsSpan().SequenceEqual(actual)) return;
            int first = 0;
            while (first < Math.Min(expected.Length, actual.Length) && expected[first] == actual[first]) first++;
            Assert.Fail($"expected {expected.Length} bytes, got {actual.Length}; first difference at byte {first}.");
        }

        [Theory, MemberData(nameof(Cases))]
        public void EncodeMatchesCwebp(string name, string set, string source, string args)
        {
            var (metadata, rest) = Split(set, args);
            var (w, h, rgba) = TestData.ReadPam(Path.Combine(TestData.Root, "encode", source + ".pam"));
            byte[] actual = WebPEncoder.Encode(rgba, w, h, WebPPixelFormat.Rgba32, EncoderTests.OptionsFromCwebpArgs(rest), metadata);
            AssertBytes(Bytes("metadata/" + name + ".webp"), actual);
        }

        [Theory, MemberData(nameof(Cases))]
        public void ReadReturnsWhatCwebpWrote(string name, string set, string source, string args)
        {
            _ = source;
            var (expected, _) = Split(set, args);
            WebPMetadata m = WebPMetadata.Read(Bytes("metadata/" + name + ".webp"));
            Assert.Equal(expected.Icc, m.Icc);
            Assert.Equal(expected.Exif, m.Exif);
            Assert.Equal(expected.Xmp, m.Xmp);
            Assert.True(WebPMetadata.TryRead(Bytes("metadata/" + name + ".webp"), out WebPMetadata? m2));
            Assert.Equal(m.Icc, m2!.Icc);
        }

        [Theory, MemberData(nameof(Cases))]
        public void CwebpOutputDecodes(string name, string set, string source, string args)
        {
            _ = set; _ = args;
            byte[] file = Bytes("metadata/" + name + ".webp");
            var (w, h, _) = TestData.ReadPam(Path.Combine(TestData.Root, "encode", source + ".pam"));
            WebPImage img = WebPDecoder.Decode(file, WebPPixelFormat.Rgba32);
            Assert.Equal(w, img.Width);
            Assert.Equal(h, img.Height);
            // A canonical file: the mux rewrites it unchanged.
            AssertBytes(file, WebPMux.Create(file).Assemble());
        }

        [Fact]
        public void NoMetadataIsAPlainEncode()
        {
            byte[] rgba = new byte[16 * 12 * 4];
            for (int i = 0; i < rgba.Length; i++) rgba[i] = (byte)(i * 7);
            byte[] plain = WebPEncoder.Encode(rgba, 16, 12, WebPPixelFormat.Rgba32);
            AssertBytes(plain, WebPEncoder.Encode(rgba, 16, 12, WebPPixelFormat.Rgba32, null, (WebPMetadata?)null));
            AssertBytes(plain, WebPEncoder.Encode(rgba, 16, 12, WebPPixelFormat.Rgba32, null, new WebPMetadata()));
            AssertBytes(plain, WebPEncoder.Encode(rgba, 16, 12, WebPPixelFormat.Rgba32, null,
                new WebPMetadata(Array.Empty<byte>(), Array.Empty<byte>(), Array.Empty<byte>())));
            WebPMetadata read = WebPMetadata.Read(plain);
            Assert.Null(read.Icc);
            Assert.Null(read.Exif);
            Assert.Null(read.Xmp);
            Assert.True(read.IsEmpty);
        }

        [Fact]
        public void MetadataSurvivesEncodeAndDecode()
        {
            byte[] rgba = new byte[9 * 5 * 4];
            for (int i = 0; i < rgba.Length; i++) rgba[i] = (byte)(i * 13 + 1);
            var m = new WebPMetadata(new byte[] { 1, 2, 3 }, new byte[] { (byte)'M', (byte)'M', 0, 42, 9 }, new byte[] { (byte)'<', (byte)'x', (byte)'/', (byte)'>' });
            foreach (bool lossless in new[] { false, true })
            {
                byte[] file = WebPEncoder.Encode(rgba, 9, 5, WebPPixelFormat.Rgba32, new WebPEncoderOptions { Lossless = lossless }, m);
                WebPMetadata back = WebPMetadata.Read(file);
                Assert.Equal(m.Icc, back.Icc);
                Assert.Equal(m.Exif, back.Exif);
                Assert.Equal(m.Xmp, back.Xmp);
                WebPImage plain = WebPDecoder.Decode(WebPEncoder.Encode(rgba, 9, 5, WebPPixelFormat.Rgba32, new WebPEncoderOptions { Lossless = lossless }), WebPPixelFormat.Rgba32);
                Assert.Equal(plain.Pixels, WebPDecoder.Decode(file, WebPPixelFormat.Rgba32).Pixels);
                WebPInfo info = WebPDecoder.GetInfo(file);
                Assert.True(info.HasAlpha); // the pixels have alpha < 255
            }
        }

        // webpmux -set / -strip, rebuilt with WebPMetadata.Apply. Each: output, input, ICC, EXIF, XMP
        // (a path to set, "" to strip, null to leave).
        public static IEnumerable<object?[]> MuxCases()
        {
            if (!TestData.Available || !Directory.Exists(Path.Combine(TestData.Root, "metadata"))) yield break;
            yield return new object?[] { "mux_set_icc_lossy", "generated/photo_q50.webp", "metadata/photo_meta.icc", null, null };
            yield return new object?[] { "mux_set_exif_lossless", "generated/grid_lossless.webp", null, "metadata/odd_meta.exif", null };
            yield return new object?[] { "mux_set_xmp_alpha", "generated/alpha_q50.webp", null, null, "metadata/odd_meta.xmp" };
            yield return new object?[] { "mux_set_xmp_anim", "generated/anim_lossy.webp", null, null, "metadata/xmponly_meta.xmp" };
            yield return new object?[] { "mux_set_icc_anim_alpha", "generated/anim_lossless_alpha.webp", "metadata/alpha_meta.icc", null, null };
            yield return new object?[] { "mux_set_icc_replace", "metadata/lossy_all.webp", "metadata/alpha_meta.icc", null, null };
            yield return new object?[] { "mux_strip_icc", "metadata/lossy_all.webp", "", null, null };
            yield return new object?[] { "mux_strip_icc_exif", "metadata/mux_strip_icc.webp", null, "", null };
            yield return new object?[] { "mux_strip_all", "metadata/mux_strip_icc_exif.webp", null, null, "" };
            yield return new object?[] { "mux_strip_all", "metadata/lossy_all.webp", "", "", "" };
            yield return new object?[] { "mux_strip_exif_alpha", "metadata/lossless_alpha_all.webp", null, "", null };
            yield return new object?[] { "mux_strip_xmp_odd", "metadata/lossy_odd_all.webp", null, null, "" };
        }

        static byte[]? Arg(string? path) => path == null ? null : path.Length == 0 ? Array.Empty<byte>() : Bytes(path);

        [Theory, MemberData(nameof(MuxCases))]
        public void ApplyMatchesWebpmux(string output, string input, string? icc, string? exif, string? xmp)
        {
            var m = new WebPMetadata(Arg(icc), Arg(exif), Arg(xmp));
            byte[] actual = WebPMetadata.Apply(Bytes(input), m);
            AssertBytes(Bytes("metadata/" + output + ".webp"), actual);
            WebPMetadata back = WebPMetadata.Read(actual);
            if (m.Icc != null) Assert.Equal(m.Icc.Length == 0 ? null : m.Icc, back.Icc);
            if (m.Exif != null) Assert.Equal(m.Exif.Length == 0 ? null : m.Exif, back.Exif);
            if (m.Xmp != null) Assert.Equal(m.Xmp.Length == 0 ? null : m.Xmp, back.Xmp);
        }

        [Fact]
        public void ApplyingNothingRewritesTheFileUnchanged()
        {
            if (!TestData.Available) return;
            byte[] file = Bytes("metadata/lossy_all.webp");
            AssertBytes(file, WebPMetadata.Apply(file, new WebPMetadata()));
        }

        [Fact]
        public void BadInputThrowsMuxException()
        {
            Assert.False(WebPMetadata.TryRead(new byte[] { 1, 2, 3 }, out _));
            Assert.Throws<WebPMuxException>(() => WebPMetadata.Read(new byte[40]));
            Assert.Throws<WebPMuxException>(() => WebPMetadata.Apply(new byte[40], new WebPMetadata()));
        }
    }
}
