using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace WebPSharp.Tests
{
    /// <summary>The corpus made by tools/make-testdata.sh: .webp files with dwebp's .pam decodes beside them.</summary>
    public static class TestData
    {
        public static readonly string Root = FindRoot();

        static string FindRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (dir != null)
            {
                string candidate = Path.Combine(dir, "testdata");
                if (Directory.Exists(Path.Combine(candidate, "conformance"))) return candidate;
                dir = Path.GetDirectoryName(dir);
            }
            return "";
        }

        public static bool Available => Root.Length > 0;

        public static IEnumerable<string> AllStills() =>
            !Available ? Array.Empty<string>() :
            Directory.GetFiles(Path.Combine(Root, "conformance"), "*.webp")
                .Concat(Directory.GetFiles(Path.Combine(Root, "generated"), "*.webp"))
                .Where(f => File.Exists(Path.ChangeExtension(f, ".pam")))
                .OrderBy(f => f, StringComparer.Ordinal);

        public static IEnumerable<string> AllAnimations() =>
            !Available ? Array.Empty<string>() :
            Directory.GetFiles(Path.Combine(Root, "generated"), "*.webp")
                .Concat(Directory.GetFiles(Path.Combine(Root, "conformance"), "*.webp"))
                .Where(f => Directory.Exists(Path.ChangeExtension(f, ".frames")))
                .OrderBy(f => f, StringComparer.Ordinal);

        public static string Name(string path) => Path.GetFileName(Path.GetDirectoryName(path)) + "/" + Path.GetFileName(path);
        public static string PathOf(string name) => Path.Combine(Root, name);

        static IEnumerable<object[]> Where(Func<WebPInfo, bool> pred) =>
            AllStills().Where(f => WebPDecoder.TryGetInfo(File.ReadAllBytes(f), out var i) && pred(i)).Select(f => new object[] { Name(f) });

        public static IEnumerable<object[]> Lossy() => Where(i => i.Compression == WebPCompression.Lossy && !i.HasAlpha);
        public static IEnumerable<object[]> LossyAlpha() => Where(i => i.Compression == WebPCompression.Lossy && i.HasAlpha);
        public static IEnumerable<object[]> Lossless() => Where(i => i.Compression == WebPCompression.Lossless);
        public static IEnumerable<object[]> Animations() => AllAnimations().Select(f => new object[] { Name(f) });

        /// <summary>Reads a PAM (P7, RGB_ALPHA) as written by dwebp -pam / anim_dump -pam.</summary>
        public static (int Width, int Height, byte[] Rgba) ReadPam(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            int pos = 0, width = 0, height = 0, depth = 0;
            while (true)
            {
                int end = Array.IndexOf(bytes, (byte)'\n', pos);
                string line = Encoding.ASCII.GetString(bytes, pos, end - pos);
                pos = end + 1;
                if (line == "ENDHDR") break;
                string[] parts = line.Split(' ');
                if (parts[0] == "WIDTH") width = int.Parse(parts[1]);
                else if (parts[0] == "HEIGHT") height = int.Parse(parts[1]);
                else if (parts[0] == "DEPTH") depth = int.Parse(parts[1]);
            }
            Assert.Equal(4, depth);
            byte[] rgba = new byte[width * height * 4];
            Array.Copy(bytes, pos, rgba, 0, rgba.Length);
            return (width, height, rgba);
        }

        /// <summary>Asserts two RGBA buffers match, reporting where they first differ.</summary>
        public static void AssertPixelsEqual(byte[] expected, byte[] actual, int width, int bpp = 4)
        {
            Assert.Equal(expected.Length, actual.Length);
            int diffs = 0, first = -1;
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != actual[i]) { diffs++; if (first < 0) first = i; }
            }
            if (diffs > 0)
            {
                int px = first / bpp;
                Assert.Fail($"{diffs} bytes differ; first at x={px % width} y={px / width} channel {first % bpp}: expected {expected[first]}, got {actual[first]}");
            }
        }
    }
}
