// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/picture_tools_enc.c (WebPReplaceTransparentPixels).
// WebPCleanupTransparentArea (lossy) lives with the lossy encoder.

namespace WebPSharp.Encoder
{
    internal static class PictureTools
    {
        /// <summary>Sets the colour of every fully transparent ARGB pixel to <paramref name="color"/> (alpha stays 0).</summary>
        public static void ReplaceTransparentPixels(WebPPicture pic, uint color)
        {
            if (pic.UseArgb && pic.Argb != null)
            {
                color &= 0xffffffu; // force alpha = 0
                uint[] argb = pic.Argb;
                for (int y = 0; y < pic.Height; y++)
                {
                    int o = y * pic.ArgbStride;
                    for (int x = 0; x < pic.Width; x++)
                    {
                        if ((argb[o + x] & 0xff000000u) == 0) argb[o + x] = color;
                    }
                }
            }
        }
    }
}
