// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dec/webp_dec.c (WebPCheckCropDimensionsBasic, WebPCheckCropDimensions and the
// cropping part of WebPIoInitFromOptions).

namespace WebPSharp.Internal
{
    /// <summary>The crop asked for in the options (libwebp's use_cropping + crop_left/top/width/height).</summary>
    internal readonly struct CropRequest
    {
        public readonly bool Use;
        public readonly int X, Y, W, H;

        CropRequest(int x, int y, int w, int h)
        {
            Use = true;
            X = x; Y = y; W = w; H = h;
        }

        public static readonly CropRequest None = default;

        /// <summary>
        /// Cropping is on when any of the four crop options is set (so a set CropLeft/CropTop with a 0 width or height
        /// is an invalid crop, not "no crop").
        /// </summary>
        public static CropRequest From(WebPDecodeOptions? o)
        {
            if (o == null || (o.CropLeft == 0 && o.CropTop == 0 && o.CropWidth == 0 && o.CropHeight == 0)) return None;
            var r = new CropRequest(o.CropLeft, o.CropTop, o.CropWidth, o.CropHeight);
            if (!CheckBasic(r.X, r.Y, r.W, r.H))
                throw new System.ArgumentOutOfRangeException("options", "CropLeft and CropTop must be >= 0, CropWidth and CropHeight > 0.");
            return r;
        }

        /// <summary>
        /// The output buffer's check (WebPAllocateDecBuffer): the window, its corner snapped to even, lies inside a
        /// W x H image. Returns the window's size. Lossless sources then check the unsnapped corner (Resolve).
        /// </summary>
        public bool CheckBuffer(int imageWidth, int imageHeight)
        {
            if (!Check(imageWidth, imageHeight, X & ~1, Y & ~1, W, H))
                throw new System.ArgumentOutOfRangeException("options", "The crop window is outside the image.");
            return true;
        }

        static bool CheckBasic(int x, int y, int w, int h) => !(x < 0 || y < 0 || w <= 0 || h <= 0);

        /// <summary>WebPCheckCropDimensions: the window lies inside the image.</summary>
        public static bool Check(int imageWidth, int imageHeight, int x, int y, int w, int h) =>
            CheckBasic(x, y, w, h) &&
            !(x >= imageWidth || w > imageWidth || w > imageWidth - x ||
              y >= imageHeight || h > imageHeight || h > imageHeight - y);

        /// <summary>
        /// The cropping part of WebPIoInitFromOptions: the window for a W x H picture. Lossy (YUV 4:2:0) sources
        /// snap the top-left corner down to even coordinates (the size stays as asked); lossless doesn't.
        /// </summary>
        public CropWindow Resolve(int width, int height, bool snapEven)
        {
            if (!Use) return new CropWindow(0, 0, width, height);
            int x = X, y = Y;
            if (snapEven)
            {
                x &= ~1;
                y &= ~1;
            }
            if (!Check(width, height, x, y, W, H))
                throw new System.ArgumentOutOfRangeException("options", "The crop window is outside the image.");
            return new CropWindow(x, y, x + W, y + H);
        }
    }

    /// <summary>VP8Io's crop_left / crop_top / crop_right / crop_bottom.</summary>
    internal readonly struct CropWindow
    {
        public readonly int Left, Top, Right, Bottom;

        public CropWindow(int left, int top, int right, int bottom)
        {
            Left = left; Top = top; Right = right; Bottom = bottom;
        }

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }
}
