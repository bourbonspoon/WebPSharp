// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2014 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/mux/anim_encode.c (WebPAnimEncoder), with the picture helpers it uses from
// src/enc/picture_enc.c / picture_tools_enc.c (WebPPictureView, WebPPictureCopy, WebPCopyPixels) folded in:
// every canvas here is a full-size ARGB array, and a "view" is a rectangle of one.

using System;
using System.Threading;
using WebPSharp.Encoder;
using WebPSharp.Internal;

namespace WebPSharp
{
    /// <summary>
    /// Settings for a whole animation (libwebp's WebPAnimEncoderOptions). The defaults are libwebp's: loop forever,
    /// white background, no keyframes, no size minimisation, no mixing of lossy and lossless frames.
    /// </summary>
    public sealed class WebPAnimationEncoderOptions
    {
        /// <summary>How many times the animation plays: 0 = forever. 0-65535.</summary>
        public int LoopCount { get; set; }

        /// <summary>Background colour hint for players, as 0xAARRGGBB in the order the ANIM chunk stores it (B, G, R, A bytes). White by default.</summary>
        public uint BackgroundColor { get; set; } = 0xffffffff;

        /// <summary>
        /// Try harder for a smaller file (slower): every frame is encoded with both dispose methods (and, with
        /// <see cref="AllowMixed"/>, both compressions). Turns keyframes off.
        /// </summary>
        public bool MinimizeSize { get; set; }

        /// <summary>
        /// Minimum distance between keyframes (libwebp's kmin). Keyframes make seeking cheaper and files bigger.
        /// Sanitised as libwebp does: kmin &lt; kmax, kmin &gt;= kmax / 2 + 1 and kmax - kmin &lt;= 30.
        /// </summary>
        public int KeyframeMin { get; set; } = int.MaxValue - 1;

        /// <summary>
        /// Maximum distance between keyframes (libwebp's kmax): 0 or less = no keyframes (the default), 1 = every frame is a keyframe.
        /// </summary>
        public int KeyframeMax { get; set; } = int.MaxValue;

        /// <summary>
        /// Let each frame be lossy or lossless, whichever is smaller (a heuristic picks the candidates to try unless
        /// <see cref="MinimizeSize"/>). Each frame's <see cref="WebPEncoderOptions.Lossless"/> is then only a starting point.
        /// </summary>
        public bool AllowMixed { get; set; }

        internal WebPAnimationEncoderOptions Clone() => (WebPAnimationEncoderOptions)MemberwiseClone();
    }

    /// <summary>
    /// Encodes an animated WebP from whole-canvas frames (libwebp's WebPAnimEncoder, as used by img2webp and
    /// gif2webp): each frame is cropped to what changed, given the cheaper dispose/blend methods, and optionally made
    /// a keyframe. The output is byte-identical to libwebp's. Add frames in time order, then call
    /// <see cref="Assemble(int, WebPMetadata?, CancellationToken)"/> once.
    /// <code>
    /// var enc = new WebPAnimationEncoder(width, height);
    /// enc.AddFrame(frame0, WebPPixelFormat.Rgba32, 0);
    /// enc.AddFrame(frame1, WebPPixelFormat.Rgba32, 100);
    /// byte[] webp = enc.Assemble(200); // frame1 lasts 100 ms
    /// </code>
    /// Not thread-safe; one encoder per animation.
    /// </summary>
    public sealed class WebPAnimationEncoder
    {
        // ------------------------------------------------------------ internal structs

        struct FrameRectangle
        {
            public int XOffset, YOffset, Width, Height;

            public FrameRectangle(int x, int y, int w, int h)
            {
                XOffset = x; YOffset = y; Width = w; Height = h;
            }
        }

        // WebPMuxFrameInfo.
        struct FrameInfo
        {
            public byte[]? Bitstream;
            public int XOffset, YOffset, Duration;
            public WebPAnimationDispose Dispose;
            public WebPAnimationBlend Blend;
        }

        // Two candidates of encoded data for an animation frame; one is chosen later.
        sealed class EncodedFrame
        {
            public FrameInfo SubFrame;  // encoded frame rectangle
            public FrameInfo KeyFrame;  // encoded frame if it is a keyframe
            public bool IsKeyFrame;     // true if 'KeyFrame' has been chosen

            public void Release()
            {
                SubFrame = default;
                KeyFrame = default;
                IsKeyFrame = false;
            }
        }

        // A candidate encoded frame and its metadata.
        sealed class Candidate
        {
            public byte[]? Mem;          // encoded bytes
            public FrameInfo Info;
            public FrameRectangle Rect;  // coordinates and dimensions of this candidate
            public bool CarriesOver;     // at least one pixel in Rect is carried over from the previous frame
        }

        // Rectangles for one dispose method (SubFrameParams). The sub-frame pictures are views of the current
        // canvas copy: here they're just the rectangles, read when the frame is encoded.
        struct SubFrameParams
        {
            public bool ShouldTry;         // should try this set of parameters
            public bool EmptyRectAllowed;  // frame with empty rectangle can be skipped
            public FrameRectangle RectLL;     // frame rectangle for lossless compression
            public FrameRectangle RectLossy;  // for lossy: could be smaller than RectLL as pixels with small diffs can be ignored
        }

        const long DeltaInfinity = 1L << 32;
        const int KeyframeNone = -1;
        const int MaxCachedFrames = 30;
        const int MaxDuration = 1 << 24;
        const int MaxImageDimension = 16383;  // WEBP_MAX_DIMENSION
        const uint TransparentColor = 0x00000000;  // matches WebPReplaceTransparentPixels(), a no-op for lossless then
        const int MinColorsLossy = 31;      // don't try lossy below this threshold
        const int MaxColorsLossless = 194;  // don't try lossless above this threshold

        const int LLDispNone = 0, LLDispBg = 1, LossyDispNone = 2, LossyDispBg = 3, CandidateCount = 4;

        readonly int _canvasWidth;
        readonly int _canvasHeight;
        readonly WebPAnimationEncoderOptions _options;  // sanitised copy

        WebPEncoderOptions? _lastConfig;          // cached in case a re-encode is needed
        WebPEncoderOptions? _lastConfigReversed;  // lossless <-> lossy of _lastConfig; only used with AllowMixed

        uint[]? _currCanvas;  // the frame being added (only during AddFrame)

        // Canvas buffers, all _canvasWidth x _canvasHeight with stride _canvasWidth.
        readonly uint[] _currCanvasCopy;   // possibly modified current canvas
        bool _currCanvasCopyModified;      // true if pixels in _currCanvasCopy differ from those in _currCanvas
        readonly uint[] _prevCanvas;       // previous canvas (original animation)
        // The previous original input frame with some parts carried over from even earlier ones, to approximate the
        // canvas at decoding. Compared with the current canvas to see what parts need not be encoded explicitly.
        readonly uint[] _canvasCarryover;
        uint[]? _canvasCarryoverDisposed;  // scratch: _canvasCarryover with the previous rectangle disposed

        // One flag per pixel of a subframe (1 = carries the previous frame's pixel over), for the candidate being
        // tried and the best one so far.
        byte[] _candidateCarryoverMask;
        bool _bestCandidateCarriesOver;
        byte[] _bestCandidateCarryoverMask;

        // Encoded data.
        readonly EncodedFrame[] _encodedFrames;
        int _size;        // number of allocated frames
        int _start;       // frame start index
        int _count;       // number of valid frames
        int _flushCount;  // if > 0, '_flushCount' frames starting from '_start' are ready to be added to the mux

        // Keyframe related.
        long _bestDelta;           // min(canvas size - frame size) over the frames; can be negative
        int _keyframe;             // index of selected keyframe relative to '_start'
        int _countSinceKeyFrame;   // frames seen since the last keyframe

        int _firstTimestamp;           // timestamp of the first frame
        int _prevTimestamp;            // timestamp of the last added frame
        bool _prevCandidateUndecided;  // not yet decided if the previous frame is a subframe or a keyframe
        FrameRectangle _prevRect;      // previous frame rectangle; only valid if !_prevCandidateUndecided

        bool _isFirstFrame;   // first frame is yet to be added / being added
        bool _gotNullFrame;   // the end timestamp has been given

        int _inFrameCount;    // number of input frames processed so far
        int _outFrameCount;   // number of frames added to the mux so far (may differ from _inFrameCount: merging)

        readonly WebPMux _mux = new WebPMux();

        // The token of the AddFrame/Assemble call in progress, given to every picture encoded (libwebp passes the
        // frame's progress_hook on to its sub-frames the same way).
        CancellationToken _cancellationToken;

        /// <summary>The canvas width every frame has.</summary>
        public int CanvasWidth => _canvasWidth;

        /// <summary>The canvas height every frame has.</summary>
        public int CanvasHeight => _canvasHeight;

        /// <summary>
        /// Starts an animation of <paramref name="canvasWidth"/> x <paramref name="canvasHeight"/> pixels
        /// (WebPAnimEncoderNew). Null options means the defaults. The options are copied.
        /// </summary>
        public WebPAnimationEncoder(int canvasWidth, int canvasHeight, WebPAnimationEncoderOptions? options = null)
        {
            if (canvasWidth <= 0 || canvasHeight <= 0 || (ulong)canvasWidth * (ulong)canvasHeight >= FormatConstants.MaxImageArea)
                throw new ArgumentOutOfRangeException(canvasWidth <= 0 ? nameof(canvasWidth) : nameof(canvasHeight), "The canvas must be at least 1x1 and under 2^32 pixels.");
            long area = (long)canvasWidth * canvasHeight;
            if (area > MaxArrayElements) throw new WebPEncodeException(WebPEncodeError.OutOfMemory, $"A {canvasWidth}x{canvasHeight} canvas is too large.");
            if (options != null && (options.LoopCount < 0 || options.LoopCount > 0xffff))
                throw new ArgumentOutOfRangeException(nameof(options), "LoopCount is 0 to 65535.");

            _canvasWidth = canvasWidth;
            _canvasHeight = canvasHeight;
            if (options != null)
            {
                _options = options.Clone();
                SanitizeEncoderOptions(_options);
            }
            else
            {
                _options = new WebPAnimationEncoderOptions();  // DefaultEncoderOptions
            }

            // Canvas buffers: all start fully transparent (calloc), canvas_carryover is cleared explicitly.
            _currCanvasCopy = new uint[area];
            _prevCanvas = new uint[area];
            _canvasCarryover = new uint[area];
            _currCanvasCopyModified = true;

            // Allocated for the whole canvas so that they can be reused for any subframe.
            _candidateCarryoverMask = new byte[area];
            _bestCandidateCarryoverMask = new byte[area];

            ResetCounters();
            // Note: one extra storage is for the previous frame.
            long size = (long)_options.KeyframeMax - _options.KeyframeMin + 1;
            // We need space for at least 2 frames. But when kmin, kmax are both zero, size will be 1.
            if (size < 2) size = 2;
            _size = (int)size;
            _encodedFrames = new EncodedFrame[_size];
            for (int i = 0; i < _size; i++) _encodedFrames[i] = new EncodedFrame();

            _countSinceKeyFrame = 0;
            _firstTimestamp = 0;
            _prevTimestamp = 0;
            _prevCandidateUndecided = false;
            _isFirstFrame = true;
            _gotNullFrame = false;
        }

        const long MaxArrayElements = 0x7FFFFFC7 / 4;

        void ResetCounters()
        {
            _start = 0;
            _count = 0;
            _flushCount = 0;
            _bestDelta = DeltaInfinity;
            _keyframe = KeyframeNone;
        }

        static void DisableKeyframes(WebPAnimationEncoderOptions o)
        {
            o.KeyframeMax = int.MaxValue;
            o.KeyframeMin = o.KeyframeMax - 1;
        }

        static void SanitizeEncoderOptions(WebPAnimationEncoderOptions o)
        {
            if (o.MinimizeSize) DisableKeyframes(o);

            if (o.KeyframeMax == 1)
            {
                // All frames will be keyframes.
                o.KeyframeMin = 0;
                o.KeyframeMax = 0;
                return;
            }
            else if (o.KeyframeMax <= 0)
            {
                DisableKeyframes(o);
            }

            if (o.KeyframeMin >= o.KeyframeMax)
            {
                o.KeyframeMin = o.KeyframeMax - 1;
            }
            else
            {
                int kminLimit = o.KeyframeMax / 2 + 1;
                if (o.KeyframeMin < kminLimit && kminLimit < o.KeyframeMax)
                {
                    // This ensures that keyframe + kmin >= kmax is always true. So, we can flush all the frames in
                    // the 'count_since_key_frame == kmax' case.
                    o.KeyframeMin = kminLimit;
                }
            }
            // Limit the max number of frames that are allocated. kmax >= 2 here, so this can't overflow.
            if (o.KeyframeMin < o.KeyframeMax - MaxCachedFrames)
            {
                o.KeyframeMin = o.KeyframeMax - MaxCachedFrames;
            }
        }

        // ------------------------------------------------------------ pixel helpers

        // ClearRectangle / WebPUtilClearPic.
        void ClearRectangle(uint[] picture, int left, int top, int width, int height)
        {
            for (int j = top; j < top + height; ++j)
            {
                Array.Clear(picture, j * _canvasWidth + left, width);  // TRANSPARENT_COLOR is 0
            }
        }

        void ClearPic(uint[] picture, in FrameRectangle rect) => ClearRectangle(picture, rect.XOffset, rect.YOffset, rect.Width, rect.Height);

        // Returns true if 'length' pixels in 'src' and 'dst' are equal, with the given steps between pixels.
        static bool ComparePixelsLossless(uint[] src, int s, int srcStep, uint[] dst, int d, int dstStep, int length)
        {
            while (length-- > 0)
            {
                if (src[s] != dst[d]) return false;
                s += srcStep;
                d += dstStep;
            }
            return true;
        }

        // True if each channel of 'src' and 'dst' is at most off by 'maxAllowedDiff' (weighted by alpha).
        static bool PixelsAreSimilar(uint src, uint dst, int maxAllowedDiff)
        {
            int srcA = (int)(src >> 24) & 0xff;
            int srcR = (int)(src >> 16) & 0xff;
            int srcG = (int)(src >> 8) & 0xff;
            int srcB = (int)src & 0xff;
            int dstA = (int)(dst >> 24) & 0xff;
            int dstR = (int)(dst >> 16) & 0xff;
            int dstG = (int)(dst >> 8) & 0xff;
            int dstB = (int)dst & 0xff;
            return srcA == dstA &&
                   Math.Abs(srcR - dstR) * dstA <= maxAllowedDiff * 255 &&
                   Math.Abs(srcG - dstG) * dstA <= maxAllowedDiff * 255 &&
                   Math.Abs(srcB - dstB) * dstA <= maxAllowedDiff * 255;
        }

        static bool ComparePixelsLossy(uint[] src, int s, int srcStep, uint[] dst, int d, int dstStep, int length, int maxAllowedDiff)
        {
            while (length-- > 0)
            {
                if (!PixelsAreSimilar(src[s], dst[d], maxAllowedDiff)) return false;
                s += srcStep;
                d += dstStep;
            }
            return true;
        }

        static bool ComparePixels(bool isLossless, uint[] src, int s, int srcStep, uint[] dst, int d, int dstStep, int length, int maxAllowedDiff) =>
            isLossless ? ComparePixelsLossless(src, s, srcStep, dst, d, dstStep, length)
                       : ComparePixelsLossy(src, s, srcStep, dst, d, dstStep, length, maxAllowedDiff);

        static bool IsEmptyRect(in FrameRectangle rect) => rect.Width == 0 || rect.Height == 0;

        static int QualityToMaxDiff(float quality)
        {
            double val = Math.Pow(quality / 100.0, 0.5);
            double maxDiff = 31 * (1 - val) + 1 * val;
            return (int)(maxDiff + 0.5);
        }

        // Assumes that an initial valid guess of change rectangle 'rect' is passed.
        void MinimizeChangeRectangle(uint[] src, uint[] dst, ref FrameRectangle rect, bool isLossless, float quality)
        {
            int stride = _canvasWidth;
            int maxAllowedDiffLossy = QualityToMaxDiff(quality);
            int maxAllowedDiff = isLossless ? 0 : maxAllowedDiffLossy;

            if (IsEmptyRect(rect)) goto NoChange;

            // Left boundary.
            for (int i = rect.XOffset; i < rect.XOffset + rect.Width; ++i)
            {
                int o = rect.YOffset * stride + i;
                if (ComparePixels(isLossless, src, o, stride, dst, o, stride, rect.Height, maxAllowedDiff))
                {
                    --rect.Width;  // redundant column
                    ++rect.XOffset;
                }
                else
                {
                    break;
                }
            }
            if (rect.Width == 0) goto NoChange;

            // Right boundary.
            for (int i = rect.XOffset + rect.Width - 1; i >= rect.XOffset; --i)
            {
                int o = rect.YOffset * stride + i;
                if (ComparePixels(isLossless, src, o, stride, dst, o, stride, rect.Height, maxAllowedDiff))
                {
                    --rect.Width;  // redundant column
                }
                else
                {
                    break;
                }
            }
            if (rect.Width == 0) goto NoChange;

            // Top boundary.
            for (int j = rect.YOffset; j < rect.YOffset + rect.Height; ++j)
            {
                int o = j * stride + rect.XOffset;
                if (ComparePixels(isLossless, src, o, 1, dst, o, 1, rect.Width, maxAllowedDiff))
                {
                    --rect.Height;  // redundant row
                    ++rect.YOffset;
                }
                else
                {
                    break;
                }
            }
            if (rect.Height == 0) goto NoChange;

            // Bottom boundary.
            for (int j = rect.YOffset + rect.Height - 1; j >= rect.YOffset; --j)
            {
                int o = j * stride + rect.XOffset;
                if (ComparePixels(isLossless, src, o, 1, dst, o, 1, rect.Width, maxAllowedDiff))
                {
                    --rect.Height;  // redundant row
                }
                else
                {
                    break;
                }
            }
            if (rect.Height == 0) goto NoChange;

            if (!IsEmptyRect(rect)) return;
        NoChange:
            rect = default;
        }

        // Snap rectangle to even offsets (and adjust dimensions if needed).
        static void SnapToEvenOffsets(ref FrameRectangle rect)
        {
            rect.Width += rect.XOffset & 1;
            rect.Height += rect.YOffset & 1;
            rect.XOffset &= ~1;
            rect.YOffset &= ~1;
        }

        // Given previous and current canvas, picks the optimal rectangle for the current frame based on
        // 'isLossless' and other parameters. Assumes that the initial guess 'rect' is valid.
        void GetSubRect(uint[] prevCanvas, uint[] currCanvas, bool isKeyFrame, bool isFirstFrame, bool emptyRectAllowed,
                        bool isLossless, float quality, ref FrameRectangle rect)
        {
            if (!isKeyFrame || isFirstFrame)
            {
                // Optimize frame rectangle. This behaves as expected for the first frame, as 'prevCanvas' is
                // initialized to a fully transparent canvas in the beginning.
                MinimizeChangeRectangle(prevCanvas, currCanvas, ref rect, isLossless, quality);
            }

            if (IsEmptyRect(rect))
            {
                if (emptyRectAllowed) return;  // no need to get the sub-frame
                // Force a 1x1 rectangle.
                rect.Width = 1;
                rect.Height = 1;
            }

            SnapToEvenOffsets(ref rect);
            // WebPPictureView(currCanvas, rect) can't fail here: the rectangle lies inside the canvas.
        }

        // Picks optimal frame rectangle for both lossless and lossy compression. The initial guess for frame
        // rectangles will be the full canvas.
        void GetSubRects(uint[] prevCanvas, uint[] currCanvas, bool isKeyFrame, bool isFirstFrame, float quality, ref SubFrameParams p)
        {
            // Lossless frame rectangle.
            p.RectLL = new FrameRectangle(0, 0, _canvasWidth, _canvasHeight);
            GetSubRect(prevCanvas, currCanvas, isKeyFrame, isFirstFrame, p.EmptyRectAllowed, true, quality, ref p.RectLL);
            // Lossy frame rectangle.
            p.RectLossy = p.RectLL;  // seed with lossless rect
            GetSubRect(prevCanvas, currCanvas, isKeyFrame, isFirstFrame, p.EmptyRectAllowed, false, quality, ref p.RectLossy);
        }

        void DisposeFrameRectangle(WebPAnimationDispose disposeMethod, in FrameRectangle rect, uint[] currCanvas)
        {
            if (disposeMethod == WebPAnimationDispose.Background) ClearPic(currCanvas, rect);
        }

        static long RectArea(in FrameRectangle rect) => (long)rect.Width * rect.Height;

        bool IsLosslessBlendingPossible(uint[] src, uint[] dst, in FrameRectangle rect)
        {
            for (int j = rect.YOffset; j < rect.YOffset + rect.Height; ++j)
            {
                int o = j * _canvasWidth;
                for (int i = rect.XOffset; i < rect.XOffset + rect.Width; ++i)
                {
                    uint srcPixel = src[o + i];
                    uint dstPixel = dst[o + i];
                    uint dstAlpha = dstPixel >> 24;
                    if (dstAlpha != 0xff && srcPixel != dstPixel)
                    {
                        // In this case, if we use blending, we can't attain the desired 'dstPixel' value for this
                        // pixel. So, blending is not possible.
                        return false;
                    }
                }
            }
            return true;
        }

        bool IsLossyBlendingPossible(uint[] src, uint[] dst, in FrameRectangle rect, float quality)
        {
            int maxAllowedDiffLossy = QualityToMaxDiff(quality);
            for (int j = rect.YOffset; j < rect.YOffset + rect.Height; ++j)
            {
                int o = j * _canvasWidth;
                for (int i = rect.XOffset; i < rect.XOffset + rect.Width; ++i)
                {
                    uint srcPixel = src[o + i];
                    uint dstPixel = dst[o + i];
                    uint dstAlpha = dstPixel >> 24;
                    if (dstAlpha != 0xff && !PixelsAreSimilar(srcPixel, dstPixel, maxAllowedDiffLossy))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        // For pixels in 'rect', replace those pixels in 'dst' that are same as 'src' by transparent pixels.
        // Returns true if at least one pixel gets modified, remembering them as 1s in carryoverMask.
        bool IncreaseTransparency(uint[] src, in FrameRectangle rect, uint[] dst, byte[] carryoverMask)
        {
            bool modified = false;
            int carryoverRow = 0;  // carryoverMask spans over the rect part of the canvas
            for (int j = rect.YOffset; j < rect.YOffset + rect.Height; ++j)
            {
                int o = j * _canvasWidth;
                for (int i = rect.XOffset; i < rect.XOffset + rect.Width; ++i)
                {
                    if (src[o + i] == dst[o + i] && dst[o + i] != TransparentColor)
                    {
                        dst[o + i] = TransparentColor;
                        carryoverMask[carryoverRow + i - rect.XOffset] = 1;
                        modified = true;
                    }
                }
                carryoverRow += rect.Width;
            }
            return modified;
        }

        // Replace similar blocks of pixels by a 'see-through' transparent block with uniform average color.
        // Assumes lossy compression is being used. Returns true if at least one pixel gets modified, remembering
        // them as 1s in carryoverMask.
        bool FlattenSimilarBlocks(uint[] src, in FrameRectangle rect, uint[] dst, float quality, byte[] carryoverMask)
        {
            int stride = _canvasWidth;
            int maxAllowedDiffLossy = QualityToMaxDiff(quality);
            bool modified = false;
            const int blockSize = 8;
            int yStart = (rect.YOffset + blockSize) & ~(blockSize - 1);
            int yEnd = (rect.YOffset + rect.Height) & ~(blockSize - 1);
            int xStart = (rect.XOffset + blockSize) & ~(blockSize - 1);
            int xEnd = (rect.XOffset + rect.Width) & ~(blockSize - 1);
            // carryoverMask spans over the rect part of the canvas.
            int carryoverMaskRow = (yStart - rect.YOffset) * rect.Width + (xStart - rect.XOffset);
            // Iterate over each block and count similar pixels.
            for (int j = yStart; j < yEnd; j += blockSize)
            {
                int carryoverMaskBlock = carryoverMaskRow;
                for (int i = xStart; i < xEnd; i += blockSize)
                {
                    int cnt = 0;
                    int avgR = 0, avgG = 0, avgB = 0;
                    int psrc = j * stride + i;
                    int pdst = j * stride + i;
                    for (int y = 0; y < blockSize; ++y)
                    {
                        for (int x = 0; x < blockSize; ++x)
                        {
                            uint srcPixel = src[psrc + x + y * stride];
                            int alpha = (int)(srcPixel >> 24);
                            if (alpha == 0xff && PixelsAreSimilar(srcPixel, dst[pdst + x + y * stride], maxAllowedDiffLossy))
                            {
                                ++cnt;
                                avgR += (int)(srcPixel >> 16) & 0xff;
                                avgG += (int)(srcPixel >> 8) & 0xff;
                                avgB += (int)srcPixel & 0xff;
                            }
                        }
                    }
                    // If we have a fully similar block, we replace it with an average transparent block. This
                    // compresses better in lossy mode.
                    if (cnt == blockSize * blockSize)
                    {
                        uint color = (uint)((0x00 << 24) | ((avgR / cnt) << 16) | ((avgG / cnt) << 8) | (avgB / cnt));
                        for (int y = 0; y < blockSize; ++y)
                        {
                            for (int x = 0; x < blockSize; ++x)
                            {
                                dst[pdst + x + y * stride] = color;
                                carryoverMask[carryoverMaskBlock + y * rect.Width + x] = 1;
                            }
                        }
                        modified = true;
                    }
                    carryoverMaskBlock += blockSize;
                }
                carryoverMaskRow += blockSize * rect.Width;
            }
            return modified;
        }

        // Replace the semi-transparent pixels of 'dst' in 'rect' by fully transparent ones, keeping their color.
        // Assumes IsLossyBlendingPossible() returned true, so these pixels are similar to the canvas: blending them
        // over it would compound their alpha instead of keeping it.
        bool ClearSemiTransparentPixels(in FrameRectangle rect, uint[] dst, byte[] carryoverMask)
        {
            bool modified = false;
            int carryoverRow = 0;
            for (int j = rect.YOffset; j < rect.YOffset + rect.Height; ++j)
            {
                int o = j * _canvasWidth;
                for (int i = rect.XOffset; i < rect.XOffset + rect.Width; ++i)
                {
                    uint alpha = dst[o + i] >> 24;
                    if (alpha != 0x00 && alpha != 0xff)
                    {
                        dst[o + i] &= 0x00ffffffu;
                        carryoverMask[carryoverRow + i - rect.XOffset] = 1;
                        modified = true;
                    }
                }
                carryoverRow += rect.Width;
            }
            return modified;
        }

        // ------------------------------------------------------------ encoding

        // EncodeFrame (WebPEncode into a memory writer) on a rectangle of a canvas. The sub-frame is copied out:
        // anything the encoder changes in its picture (lossless clears the RGB of transparent pixels when !Exact)
        // would only reach a canvas copy that is always re-copied before it is read again.
        WebPEncodeError EncodeFrame(WebPEncoderOptions config, uint[] canvas, in FrameRectangle rect, out byte[]? output)
        {
            var pic = new WebPPicture { Width = rect.Width, Height = rect.Height, UseArgb = true, ArgbStride = rect.Width,
                                        CancellationToken = _cancellationToken };
            var argb = new uint[(long)rect.Width * rect.Height];
            for (int y = 0; y < rect.Height; y++)
            {
                Array.Copy(canvas, (rect.YOffset + y) * _canvasWidth + rect.XOffset, argb, y * rect.Width, rect.Width);
            }
            pic.Argb = argb;
            return EncodePicture(config, pic, out output);
        }

        static WebPEncodeError EncodePicture(WebPEncoderOptions config, WebPPicture pic, out byte[]? output)
        {
            output = null;
            pic.UseArgb = true;
            if (pic.Width > MaxImageDimension || pic.Height > MaxImageDimension) return WebPEncodeError.BadDimension;
            var writer = new WebPWriter();
            try
            {
                WebPEncoder.Encode(config, pic, writer);
            }
            catch (WebPEncodeException e)
            {
                return e.Error;
            }
            output = writer.ToArray();
            return WebPEncodeError.Ok;
        }

        // Generates a candidate encoded frame given a picture and metadata.
        WebPEncodeError EncodeCandidate(in FrameRectangle rect, WebPEncoderOptions encoderConfig, bool useBlending, Candidate candidate)
        {
            WebPEncoderOptions config = encoderConfig;
            candidate.Mem = null;
            candidate.CarriesOver = false;

            // Set frame rect and info.
            candidate.Rect = rect;
            candidate.Info = new FrameInfo
            {
                XOffset = rect.XOffset,
                YOffset = rect.YOffset,
                Dispose = WebPAnimationDispose.None,  // set later
                Blend = useBlending ? WebPAnimationBlend.Blend : WebPAnimationBlend.NoBlend,
                Duration = 0,                         // set in the next call to AddFrame
            };

            if (!config.Lossless && useBlending)
            {
                // Disable filtering to avoid blockiness in reconstructed frames at the time of decoding.
                config = config.Clone();
                config.AutoFilter = false;
                config.FilterStrength = 0;
            }
            WebPEncodeError error = EncodeFrame(config, _currCanvasCopy, rect, out byte[]? mem);
            if (error != WebPEncodeError.Ok) return error;
            candidate.Mem = mem;
            candidate.Info.Bitstream = mem;
            return WebPEncodeError.Ok;
        }

        void CopyCurrentCanvas()
        {
            if (_currCanvasCopyModified)
            {
                Array.Copy(_currCanvas!, _currCanvasCopy, _currCanvasCopy.Length);  // WebPCopyPixels
                _currCanvasCopyModified = false;
            }
        }

        EncodedFrame GetFrame(int position) => _encodedFrames[_start + position];

        // Opposite of SetPreviousDisposeMethod().
        WebPAnimationDispose GetPreviousDisposeMethod()
        {
            EncodedFrame prev = GetFrame(_count - 2);
            return prev.IsKeyFrame ? prev.KeyFrame.Dispose : prev.SubFrame.Dispose;
        }

        // Sets dispose method of the previous frame to be 'disposeMethod'.
        void SetPreviousDisposeMethod(WebPAnimationDispose disposeMethod)
        {
            EncodedFrame prev = GetFrame(_count - 2);
            if (_prevCandidateUndecided)
            {
                prev.SubFrame.Dispose = disposeMethod;
                prev.KeyFrame.Dispose = disposeMethod;
            }
            else if (prev.IsKeyFrame)
            {
                prev.KeyFrame.Dispose = disposeMethod;
            }
            else
            {
                prev.SubFrame.Dispose = disposeMethod;
            }
        }

        // Pick the candidate encoded frame with smallest size and release other candidates.
        void PickBestCandidate(Candidate candidate, WebPAnimationDispose disposeMethod, bool isKeyFrame,
                               ref Candidate? bestCandidate, EncodedFrame encodedFrame)
        {
            if (bestCandidate == null || candidate.Mem!.Length < bestCandidate.Mem!.Length)
            {
                if (isKeyFrame)
                {
                    encodedFrame.KeyFrame = candidate.Info;
                }
                else
                {
                    encodedFrame.SubFrame = candidate.Info;
                    // Note: Previous dispose method only matters for non-keyframes. Also, we don't want to modify
                    // previous dispose method that was selected when a non keyframe was assumed.
                    SetPreviousDisposeMethod(disposeMethod);

                    _bestCandidateCarriesOver = candidate.CarriesOver;
                    if (candidate.CarriesOver)
                    {
                        // Save the carryover mask, to be able to generate the canvas_carryover of the next frame
                        // later in case this candidate stays the best one: swap the two buffers.
                        byte[] tmp = _bestCandidateCarryoverMask;
                        _bestCandidateCarryoverMask = _candidateCarryoverMask;
                        _candidateCarryoverMask = tmp;
                    }
                }

                // Release the memory of the previous best candidate if any.
                if (bestCandidate != null) bestCandidate.Mem = null;
                bestCandidate = candidate;
            }
            else
            {
                // Release the memory of the current candidate which is not the best one.
                candidate.Mem = null;
            }
        }

        // Generates candidates for a given dispose method given pre-filled subframe 'p'.
        WebPEncodeError GenerateCandidates(Candidate[] candidates, WebPAnimationDispose disposeMethod,
                                           uint[]? canvasCarryoverDisposed, bool isLossless, bool isKeyFrame,
                                           ref SubFrameParams p, WebPEncoderOptions configLL, WebPEncoderOptions configLossy,
                                           ref Candidate? bestCandidate, EncodedFrame encodedFrame)
        {
            WebPEncodeError error = WebPEncodeError.Ok;
            bool isDisposeNone = disposeMethod == WebPAnimationDispose.None;
            Candidate candidateLL = isDisposeNone ? candidates[LLDispNone] : candidates[LLDispBg];
            Candidate candidateLossy = isDisposeNone ? candidates[LossyDispNone] : candidates[LossyDispBg];
            uint[] currCanvas = _currCanvasCopy;
            uint[] canvasCarryover = isDisposeNone ? _canvasCarryover : canvasCarryoverDisposed!;
            bool evaluateLL, evaluateLossy;

            CopyCurrentCanvas();
            bool useBlendingLL = !isKeyFrame && IsLosslessBlendingPossible(canvasCarryover, currCanvas, p.RectLL);
            bool useBlendingLossy = !isKeyFrame && IsLossyBlendingPossible(canvasCarryover, currCanvas, p.RectLossy, configLossy.Quality);

            // Pick candidates to be tried.
            if (!_options.AllowMixed)
            {
                evaluateLL = isLossless;
                evaluateLossy = !isLossless;
            }
            else if (_options.MinimizeSize)
            {
                evaluateLL = true;
                evaluateLossy = true;
            }
            else
            {
                // Use a heuristic for trying lossless and/or lossy compression.
                int numColors = Lossless.PaletteEnc.GetColorPalette(currCanvas, p.RectLL.YOffset * _canvasWidth + p.RectLL.XOffset,
                                                                    _canvasWidth, p.RectLL.Width, p.RectLL.Height, null);
                evaluateLL = numColors < MaxColorsLossless;
                evaluateLossy = numColors >= MinColorsLossy;
            }

            // Generate candidates.
            if (evaluateLL)
            {
                CopyCurrentCanvas();
                if (useBlendingLL)
                {
                    // Reset the whole carryover mask to "all pixels are explicitly encoded in this current frame".
                    Array.Clear(_candidateCarryoverMask, 0, (int)RectArea(p.RectLL));
                    _currCanvasCopyModified = IncreaseTransparency(canvasCarryover, p.RectLL, currCanvas, _candidateCarryoverMask);
                }
                error = EncodeCandidate(p.RectLL, configLL, useBlendingLL, candidateLL);
                if (error != WebPEncodeError.Ok) return error;
                candidateLL.CarriesOver = _currCanvasCopyModified;
                // WebPEncode() clears the RGB bits of fully transparent pixels in lossless mode when exact=0,
                // modifying curr_canvas_copy in-place.
                _currCanvasCopyModified = true;
                PickBestCandidate(candidateLL, disposeMethod, isKeyFrame, ref bestCandidate, encodedFrame);
            }
            if (evaluateLossy)
            {
                CopyCurrentCanvas();
                if (useBlendingLossy)
                {
                    Array.Clear(_candidateCarryoverMask, 0, (int)RectArea(p.RectLossy));
                    _currCanvasCopyModified = FlattenSimilarBlocks(canvasCarryover, p.RectLossy, currCanvas,
                                                                   configLossy.Quality, _candidateCarryoverMask);
                    if (ClearSemiTransparentPixels(p.RectLossy, currCanvas, _candidateCarryoverMask))
                    {
                        _currCanvasCopyModified = true;
                    }
                }
                error = EncodeCandidate(p.RectLossy, configLossy, useBlendingLossy, candidateLossy);
                if (error != WebPEncodeError.Ok) return error;
                candidateLossy.CarriesOver = _currCanvasCopyModified;
                _currCanvasCopyModified = true;
                PickBestCandidate(candidateLossy, disposeMethod, isKeyFrame, ref bestCandidate, encodedFrame);
            }
            return error;
        }

        // A lossless and a lossy 1x1 fully transparent frame (complete .webp files).
        static readonly byte[] Lossless1x1 =
        {
            0x52, 0x49, 0x46, 0x46, 0x14, 0x00, 0x00, 0x00, 0x57, 0x45,
            0x42, 0x50, 0x56, 0x50, 0x38, 0x4c, 0x08, 0x00, 0x00, 0x00,
            0x2f, 0x00, 0x00, 0x00, 0x10, 0x88, 0x88, 0x08,
        };

        static readonly byte[] Lossy1x1 =
        {
            0x52, 0x49, 0x46, 0x46, 0x40, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50,
            0x56, 0x50, 0x38, 0x58, 0x0a, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x41, 0x4c, 0x50, 0x48, 0x02, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x56, 0x50, 0x38, 0x20, 0x18, 0x00, 0x00, 0x00,
            0x30, 0x01, 0x00, 0x9d, 0x01, 0x2a, 0x01, 0x00, 0x01, 0x00, 0x02, 0x00,
            0x34, 0x25, 0xa4, 0x00, 0x03, 0x70, 0x00, 0xfe, 0xfb, 0xfd, 0x50, 0x00,
        };

        void IncreasePreviousDuration(int duration)
        {
            EncodedFrame prev = GetFrame(_count - 1);
            int newDuration = prev.SubFrame.Duration + duration;
            if (newDuration >= MaxDuration)
            {
                // Special case: separate out the previous frame from earlier merged frames to avoid overflow. We add
                // a 1x1 transparent frame for the previous frame, with blending on.
                var rect = new FrameRectangle(0, 0, 1, 1);
                bool canUseLossless = (_lastConfig != null && _lastConfig.Lossless) || _options.AllowMixed;
                EncodedFrame curr = GetFrame(_count);
                curr.IsKeyFrame = false;
                curr.SubFrame = new FrameInfo
                {
                    XOffset = 0,
                    YOffset = 0,
                    Dispose = WebPAnimationDispose.None,
                    Blend = WebPAnimationBlend.Blend,
                    Duration = duration,
                    Bitstream = canUseLossless ? Lossless1x1 : Lossy1x1,
                };
                ++_count;
                ++_countSinceKeyFrame;
                if (_keyframe != KeyframeNone)
                {
                    // Freeze the already chosen keyframe before flushing all previous frames.
                    _countSinceKeyFrame = _count - 1 - _keyframe;
                    _bestDelta = DeltaInfinity;
                    _keyframe = KeyframeNone;
                }
                _flushCount = _count - 1;
                _prevCandidateUndecided = false;
                _prevRect = rect;
            }
            else
            {
                // Regular case: increase duration of the previous frame by 'duration'.
                prev.SubFrame.Duration = newDuration;
                prev.KeyFrame.Duration = newDuration;
            }
        }

        // Copies the pixels that are identical in 'a' and 'b' to 'dst'.
        static void CopyIdenticalPixels(uint[] a, uint[] b, uint[] dst)
        {
            for (int i = 0; i < dst.Length; i++)
            {
                if (a[i] == b[i]) dst[i] = a[i];
            }
        }

        // Copies the pixels where 'mask' is 0 from the 'rect' of 'src' to the same rectangle of 'dst'.
        void CopyMaskedPixels(uint[] src, byte[] mask, uint[] dst, in FrameRectangle rect)
        {
            int rowMask = 0;
            for (int y = 0; y < rect.Height; ++y)
            {
                int o = (rect.YOffset + y) * _canvasWidth + rect.XOffset;
                for (int x = 0; x < rect.Width; ++x)
                {
                    if (mask[rowMask + x] == 0) dst[o + x] = src[o + x];
                }
                rowMask += rect.Width;
            }
        }

        // WebPCopyPixels between two views of the same rectangle.
        void CopyRect(uint[] src, uint[] dst, in FrameRectangle rect)
        {
            for (int y = 0; y < rect.Height; ++y)
            {
                int o = (rect.YOffset + y) * _canvasWidth + rect.XOffset;
                Array.Copy(src, o, dst, o, rect.Width);
            }
        }

        // Depending on the configuration, tries different compressions (lossy/lossless), dispose methods, blending
        // methods etc. to encode the current frame and outputs the best one in 'encodedFrame'.
        // 'frameSkipped' will be set to true if this frame should actually be skipped.
        WebPEncodeError SetFrame(WebPEncoderOptions config, bool isKeyFrame, out FrameRectangle bestCandidateRect,
                                 EncodedFrame encodedFrame, out bool frameSkipped)
        {
            WebPEncodeError error = WebPEncodeError.Ok;
            uint[] currCanvas = _currCanvasCopy;
            uint[] canvasCarryover = _canvasCarryover;
            var candidates = new Candidate[CandidateCount];
            for (int i = 0; i < CandidateCount; i++) candidates[i] = new Candidate();
            Candidate? bestCandidate = null;
            bool isLossless = config.Lossless;
            bool considerLossless = isLossless || _options.AllowMixed;
            bool considerLossy = !isLossless || _options.AllowMixed;
            bool isFirstFrame = _isFirstFrame;

            // First frame cannot be skipped as there is no 'previous frame' to merge it to. So, empty rectangle is
            // not allowed for the first frame.
            bool emptyRectAllowedNone = !isFirstFrame;

            // Even if there is exact pixel match between 'disposed previous canvas' and 'current canvas', we can't
            // skip current frame, as there may not be exact pixel match between 'previous canvas' and 'current
            // canvas'. So, we don't allow empty rectangle in this case.
            const bool emptyRectAllowedBg = false;

            // If current frame is a keyframe, dispose method of previous frame doesn't matter, so we don't try
            // dispose to background. Also, if keyframe insertion is on, and previous frame could be picked as either
            // a subframe or a keyframe, then we can't be sure about what frame rectangle would be disposed. In that
            // case too, we don't try dispose to background.
            bool disposeBgPossible = !isKeyFrame && !_prevCandidateUndecided;

            var disposeNoneParams = new SubFrameParams { ShouldTry = true, EmptyRectAllowed = emptyRectAllowedNone };
            var disposeBgParams = new SubFrameParams { ShouldTry = false, EmptyRectAllowed = emptyRectAllowedBg };

            WebPEncoderOptions configLL = config.Clone();
            WebPEncoderOptions configLossy = config.Clone();
            configLL.Lossless = true;
            configLossy.Lossless = false;
            _lastConfig = config;
            _lastConfigReversed = config.Lossless ? configLossy : configLL;
            frameSkipped = false;
            bestCandidateRect = default;

            // Change-rectangle assuming previous frame was DISPOSE_NONE.
            GetSubRects(canvasCarryover, currCanvas, isKeyFrame, isFirstFrame, configLossy.Quality, ref disposeNoneParams);

            if ((considerLossless && IsEmptyRect(disposeNoneParams.RectLL)) ||
                (considerLossy && IsEmptyRect(disposeNoneParams.RectLossy)))
            {
                // Don't encode the frame at all. Instead, the duration of the previous frame will be increased later.
                frameSkipped = true;
                return error;
            }

            if (disposeBgPossible)
            {
                // Change-rectangle assuming previous frame was DISPOSE_BACKGROUND.
                _canvasCarryoverDisposed ??= new uint[_canvasCarryover.Length];
                Array.Copy(canvasCarryover, _canvasCarryoverDisposed, canvasCarryover.Length);
                DisposeFrameRectangle(WebPAnimationDispose.Background, _prevRect, _canvasCarryoverDisposed);

                GetSubRects(_canvasCarryoverDisposed, currCanvas, isKeyFrame, isFirstFrame, configLossy.Quality, ref disposeBgParams);

                if (_options.MinimizeSize)
                {
                    // Try both dispose methods.
                    disposeBgParams.ShouldTry = true;
                    disposeNoneParams.ShouldTry = true;
                }
                else if ((isLossless && RectArea(disposeBgParams.RectLL) < RectArea(disposeNoneParams.RectLL)) ||
                         (!isLossless && RectArea(disposeBgParams.RectLossy) < RectArea(disposeNoneParams.RectLossy)))
                {
                    disposeBgParams.ShouldTry = true;  // pick DISPOSE_BACKGROUND
                    disposeNoneParams.ShouldTry = false;
                }
            }

            if (disposeNoneParams.ShouldTry)
            {
                error = GenerateCandidates(candidates, WebPAnimationDispose.None, null, isLossless, isKeyFrame,
                                           ref disposeNoneParams, configLL, configLossy, ref bestCandidate, encodedFrame);
                if (error != WebPEncodeError.Ok) return error;
            }

            if (disposeBgParams.ShouldTry)
            {
                error = GenerateCandidates(candidates, WebPAnimationDispose.Background, _canvasCarryoverDisposed, isLossless,
                                           isKeyFrame, ref disposeBgParams, configLL, configLossy, ref bestCandidate, encodedFrame);
                if (error != WebPEncodeError.Ok) return error;
            }

            bestCandidateRect = bestCandidate!.Rect;
            return error;
        }

        // The penalty incurred if we encode the given frame as a keyframe instead of a subframe.
        static long KeyFramePenalty(EncodedFrame encodedFrame) =>
            (long)encodedFrame.KeyFrame.Bitstream!.Length - encodedFrame.SubFrame.Bitstream!.Length;

        WebPEncodeError CacheFrame(WebPEncoderOptions config)
        {
            bool ok = false;
            bool frameSkipped = false;
            WebPEncodeError error = WebPEncodeError.Ok;
            int position = _count;
            EncodedFrame encodedFrame = GetFrame(position);
            FrameRectangle bestKeyCandidateRect = default, bestSubCandidateRect = default;
            bool candidateUndecided = false;
            WebPEncoderOptions? origLastConfig = _lastConfig;
            WebPEncoderOptions? origLastConfigReversed = _lastConfigReversed;
            WebPAnimationDispose origPrevDispose = WebPAnimationDispose.None;

            ++_count;
            if (!_isFirstFrame) origPrevDispose = GetPreviousDisposeMethod();

            if (_isFirstFrame)
            {
                // Add this as a keyframe.
                error = SetFrame(config, true, out bestKeyCandidateRect, encodedFrame, out frameSkipped);
                if (error != WebPEncodeError.Ok) goto End;
                encodedFrame.IsKeyFrame = true;
                _flushCount = 0;
                _countSinceKeyFrame = 0;
                candidateUndecided = false;
            }
            else
            {
                ++_countSinceKeyFrame;

                // When some parts of the current original input frame did not change since the previous original
                // input frame, consider the encoder already did its best job at encoding these parts: copy these
                // pixels to canvas_carryover so that they are detected as unchanged in SetFrame(). If all parts are
                // identical, the whole frame may be skipped.
                CopyIdenticalPixels(_prevCanvas, _currCanvas!, _canvasCarryover);

                if (_countSinceKeyFrame <= _options.KeyframeMin)
                {
                    // Add this as a frame rectangle.
                    error = SetFrame(config, false, out bestSubCandidateRect, encodedFrame, out frameSkipped);
                    if (error != WebPEncodeError.Ok) goto End;
                    if (frameSkipped) goto Skip;
                    encodedFrame.IsKeyFrame = false;
                    _flushCount = _count - 1;
                    candidateUndecided = false;
                }
                else
                {
                    // Add this as a frame rectangle to enc.
                    error = SetFrame(config, false, out bestSubCandidateRect, encodedFrame, out frameSkipped);
                    if (error != WebPEncodeError.Ok) goto End;
                    if (frameSkipped) goto Skip;

                    // Add this as a keyframe to enc, too.
                    error = SetFrame(config, true, out bestKeyCandidateRect, encodedFrame, out frameSkipped);
                    if (error != WebPEncodeError.Ok) goto End;

                    // Analyze size difference of the two variants.
                    long currDelta = KeyFramePenalty(encodedFrame);
                    if (currDelta <= _bestDelta)
                    {
                        // Pick this as the keyframe.
                        if (_keyframe != KeyframeNone)
                        {
                            GetFrame(_keyframe).IsKeyFrame = false;
                        }
                        encodedFrame.IsKeyFrame = true;
                        candidateUndecided = true;
                        _keyframe = position;
                        _bestDelta = currDelta;
                        _flushCount = _count - 1;  // we can flush previous frames
                    }
                    else
                    {
                        encodedFrame.IsKeyFrame = false;
                        candidateUndecided = false;
                    }
                    // Note: We need '>=' below because when kmin and kmax are both zero, count_since_key_frame will
                    // always be > kmax.
                    if (_countSinceKeyFrame >= _options.KeyframeMax)
                    {
                        // Start a new sequence of kmin subframes, followed by (kmax-kmin) candidate frames. Exactly
                        // one of these candidate frames will end up as a keyframe in the output encoded animation.
                        _countSinceKeyFrame = 0;
                        _bestDelta = DeltaInfinity;
                        // Freeze the previous candidate, whether it is a keyframe or not.
                        candidateUndecided = false;
                        _keyframe = KeyframeNone;
                        // Flush all previous frames.
                        _flushCount = _count - 1;
                    }
                }
            }

            if (encodedFrame.IsKeyFrame)
            {
                // A keyframe does not carry any pixels over from previous frames.
                Array.Copy(_currCanvas!, _canvasCarryover, _canvasCarryover.Length);
            }
            else
            {
                FrameRectangle currRect = bestSubCandidateRect;

                // There is no carried over pixel in the disposed rectangle, if any. Note that this could not have
                // been done earlier because the decision to dispose a frame is taken when encoding a next frame's
                // candidate.
                WebPAnimationDispose prevDisposeMethod = GetPreviousDisposeMethod();
                DisposeFrameRectangle(prevDisposeMethod, _prevRect, _canvasCarryover);

                // The pixels outside the current frame rectangle are not carried over: focus on the current frame
                // rectangle.
                if (_bestCandidateCarriesOver)
                {
                    // Carry over the pixels that were set to fully transparent in the current frame (meaning they
                    // are left untouched in canvas_carryover). Copy the other pixels (the explicitly encoded ones)
                    // from the original input canvas to next frame's canvas_carryover.
                    CopyMaskedPixels(_currCanvas!, _bestCandidateCarryoverMask, _canvasCarryover, currRect);
                }
                else
                {
                    // No pixel is carried over from previous frames, either because the current subframe is not
                    // blended, or because no pixel was set to TRANSPARENT_COLOR.
                    CopyRect(_currCanvas!, _canvasCarryover, currRect);
                }
            }

            // Save the current frame environment as the previous frame environment for the next call.
            Array.Copy(_currCanvas!, _prevCanvas, _prevCanvas.Length);
            _prevCandidateUndecided = candidateUndecided;
            if (!candidateUndecided)
            {
                _prevRect = encodedFrame.IsKeyFrame ? bestKeyCandidateRect : bestSubCandidateRect;
            }
            // else: the previous frame rectangle is not known for sure. Do not save it.

            _isFirstFrame = false;

        Skip:
            ok = true;
            ++_inFrameCount;

        End:
            if (!ok || frameSkipped)
            {
                encodedFrame.Release();
                if (!ok)
                {
                    _lastConfig = origLastConfig;
                    _lastConfigReversed = origLastConfigReversed;
                    if (!_isFirstFrame) SetPreviousDisposeMethod(origPrevDispose);
                }
                // We reset some counters, as the frame addition failed/was skipped.
                --_count;
                if (!_isFirstFrame) --_countSinceKeyFrame;
            }
            return error;
        }

        WebPMuxError FlushFrames()
        {
            while (_flushCount > 0)
            {
                EncodedFrame curr = GetFrame(0);
                FrameInfo info = curr.IsKeyFrame ? curr.KeyFrame : curr.SubFrame;
                try
                {
                    _mux.PushFrame(new WebPMuxFrame
                    {
                        Bitstream = info.Bitstream!,
                        XOffset = info.XOffset,
                        YOffset = info.YOffset,
                        Duration = info.Duration,
                        Id = WebPChunkId.Anmf,
                        Dispose = info.Dispose,
                        Blend = info.Blend,
                    });
                }
                catch (WebPMuxException e)
                {
                    return e.Error;
                }
                catch (ArgumentException)  // libwebp's mux reports bad arguments as INVALID_ARGUMENT
                {
                    return WebPMuxError.InvalidArgument;
                }
                catch (InvalidOperationException)
                {
                    return WebPMuxError.InvalidArgument;
                }
                ++_outFrameCount;
                curr.Release();
                ++_start;
                --_flushCount;
                --_count;
                if (_keyframe != KeyframeNone) --_keyframe;
            }

            if (_count > 0 && _start != 0)
            {
                // Move remaining frames starting at _start to index 0.
                for (int i = 0; i < _count; ++i)
                {
                    int oldIdx = _start + i;
                    EncodedFrame temp = _encodedFrames[i];
                    _encodedFrames[i] = _encodedFrames[oldIdx];
                    _encodedFrames[oldIdx] = temp;
                    temp.Release();
                }
                _start = 0;
            }
            else if (_count == 0)
            {
                _start = 0;
            }
            return WebPMuxError.Ok;
        }

        // ------------------------------------------------------------ public API

        /// <summary>
        /// Adds a whole-canvas frame shown from <paramref name="timestampMs"/> (WebPAnimEncoderAdd): its duration is
        /// set by the next frame's timestamp, or by <see cref="Assemble(int, WebPMetadata?, CancellationToken)"/>.
        /// Timestamps must not decrease (equal timestamps give a 0 ms frame), and a frame may last at most 2^24 - 1 ms.
        /// <paramref name="options"/> are the frame's encoder settings; null means lossless at libwebp's defaults
        /// (as WebPAnimEncoderAdd with a NULL config). A frame identical to the previous one is merged into it.
        /// If the call throws, the animation is left as it was: the frame can be added again.
        /// </summary>
        /// <param name="cancellationToken">
        /// Stops the frame's encodes (each frame is encoded several ways to find the smallest) and throws
        /// <see cref="OperationCanceledException"/>; the animation is then left as it was. There's no progress
        /// report: libwebp reports each of a frame's encodes from 0 to 100 separately, which says little.
        /// </param>
        /// <exception cref="ArgumentException"><paramref name="pixels"/> is too small for the canvas, <paramref name="stride"/> is smaller than a row, or <paramref name="options"/> are invalid.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timestampMs"/> is before the previous frame's, or 2^24 ms or more after it.</exception>
        /// <exception cref="InvalidOperationException">The animation has been assembled.</exception>
        /// <exception cref="WebPEncodeException">The frame couldn't be encoded (BadDimension: the changed area is wider or taller than 16383).</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public void AddFrame(ReadOnlySpan<byte> pixels, WebPPixelFormat format, int timestampMs,
                             WebPEncoderOptions? options = null, int stride = 0, bool flipVertically = false,
                             CancellationToken cancellationToken = default)
        {
            int rowBytes = _canvasWidth * WebPDecoder.BytesPerPixel(format);
            if (stride == 0) stride = rowBytes;
            if (stride < rowBytes) throw new ArgumentException("Stride is smaller than a row.", nameof(stride));
            if ((long)stride * (_canvasHeight - 1) + rowBytes > pixels.Length) throw new ArgumentException("Pixel buffer is too small for the canvas.", nameof(pixels));
            if (options != null && !options.IsValid())
                throw new ArgumentException("A WebPEncoderOptions setting is out of range (see IsValid).", nameof(options));
            CheckCanAdd(timestampMs, nameof(timestampMs));
            cancellationToken.ThrowIfCancellationRequested();

            // Later changes to the caller's options don't reach cached frames.
            WebPEncoderOptions config = options != null ? options.Clone() : new WebPEncoderOptions { Lossless = true };
            WebPPicture frame = WebPPicture.ImportArgb(pixels, _canvasWidth, _canvasHeight, stride, format, flipVertically);
            _cancellationToken = cancellationToken;
            try
            {
                Add(frame.Argb, timestampMs, config, nameof(timestampMs));
            }
            finally
            {
                _cancellationToken = default;
            }
        }

        // The checks WebPAnimEncoderAdd makes before it changes anything.
        void CheckCanAdd(int timestamp, string paramName)
        {
            if (!_isFirstFrame && _count == 0)
            {
                // Assemble() flushed all frames, including the previous one.
                throw new InvalidOperationException("The animation is already assembled.");
            }
            if (!_isFirstFrame)
            {
                // Make sure timestamps are non-decreasing (integer wrap-around is OK).
                uint prevFrameDuration = unchecked((uint)timestamp - (uint)_prevTimestamp);
                if (prevFrameDuration >= MaxDuration)
                {
                    throw new ArgumentOutOfRangeException(paramName, timestamp,
                        "Timestamps must be non-decreasing (and at most 2^24 - 1 ms apart).");
                }
            }
        }

        // WebPAnimEncoderAdd past argument validation; 'frame' null = the end timestamp.
        void Add(uint[]? frame, int timestamp, WebPEncoderOptions? config, string paramName)
        {
            CheckCanAdd(timestamp, paramName);
            uint prevFrameDuration = 0;
            int prevDuration = 0;
            bool willSplit = false;
            if (!_isFirstFrame) prevFrameDuration = unchecked((uint)timestamp - (uint)_prevTimestamp);

            if (!_isFirstFrame)
            {
                EncodedFrame prev = GetFrame(_count - 1);
                prevDuration = prev.SubFrame.Duration;
                willSplit = prevDuration + (int)prevFrameDuration >= MaxDuration;
                IncreasePreviousDuration((int)prevFrameDuration);
                // IncreasePreviousDuration() may add a frame to avoid exceeding MAX_DURATION which could cause
                // CacheFrame() to over read 'encoded_frames' before the next flush.
                if (_flushCount > 0 || _count == _size)
                {
                    WebPMuxError muxError = FlushFrames();
                    if (muxError != WebPMuxError.Ok) throw new WebPMuxException(muxError);
                }
            }
            else
            {
                _firstTimestamp = timestamp;
            }

            if (frame == null)
            {
                // Special: last call.
                _gotNullFrame = true;
                _prevTimestamp = timestamp;
                return;
            }

            _currCanvas = frame;  // store reference
            CopyCurrentCanvas();

            WebPEncodeError error = CacheFrame(config!);
            WebPMuxError flushError = WebPMuxError.Ok;
            if (error == WebPEncodeError.Ok) flushError = FlushFrames();
            bool ok = error == WebPEncodeError.Ok && flushError == WebPMuxError.Ok;

            _currCanvas = null;
            _currCanvasCopyModified = true;
            if (ok)
            {
                _prevTimestamp = timestamp;
            }
            else if (!_isFirstFrame)
            {
                if (willSplit)
                {
                    _prevTimestamp = timestamp;
                }
                else
                {
                    EncodedFrame prev = GetFrame(_count - 1);
                    prev.SubFrame.Duration = prevDuration;
                    prev.KeyFrame.Duration = prevDuration;
                }
            }
            if (error == WebPEncodeError.UserAbort)
            {
                throw new OperationCanceledException("Adding the frame was cancelled.", _cancellationToken);
            }
            if (error != WebPEncodeError.Ok) throw new WebPEncodeException(error);
            if (flushError != WebPMuxError.Ok) throw new WebPMuxException(flushError);
        }

        // ------------------------------------------------------------ bitstream assembly

        // Decodes 'frame' onto the cleared canvas buffer.
        bool DecodeFrameOntoCanvas(byte[] image, int xOffset, int yOffset, uint[] canvas)
        {
            Array.Clear(canvas, 0, canvas.Length);
            if (!WebPDecoder.TryGetInfo(image, out WebPInfo info)) return false;
            if (xOffset < 0 || yOffset < 0 || xOffset + info.Width > _canvasWidth || yOffset + info.Height > _canvasHeight) return false;
            WebPImage decoded;
            try
            {
                decoded = WebPDecoder.Decode(image, WebPPixelFormat.Bgra32);
            }
            catch (WebPException)
            {
                return false;
            }
            byte[] px = decoded.Pixels;
            for (int y = 0; y < info.Height; y++)
            {
                int o = (yOffset + y) * _canvasWidth + xOffset;
                for (int x = 0, i = y * info.Width * 4; x < info.Width; x++, i += 4)
                {
                    canvas[o + x] = (uint)px[i + 3] << 24 | (uint)px[i + 2] << 16 | (uint)px[i + 1] << 8 | px[i];
                }
            }
            return true;
        }

        byte[]? FrameToFullCanvas(WebPMuxFrame frame)
        {
            uint[] canvasBuf = _currCanvasCopy;
            if (!DecodeFrameOntoCanvas(frame.Bitstream, frame.XOffset, frame.YOffset, canvasBuf)) return null;
            // The whole canvas is encoded in place, so the second encode sees what the first changed, as libwebp.
            var pic = new WebPPicture { Width = _canvasWidth, Height = _canvasHeight, UseArgb = true, Argb = canvasBuf, ArgbStride = _canvasWidth,
                                        CancellationToken = _cancellationToken };
            if (EncodePicture(_lastConfig!, pic, out byte[]? mem1) != WebPEncodeError.Ok) return null;

            if (_options.AllowMixed)
            {
                if (EncodePicture(_lastConfigReversed!, pic, out byte[]? mem2) != WebPEncodeError.Ok) return null;
                return mem2!.Length < mem1!.Length ? mem2 : mem1;
            }
            return mem1;
        }

        // Convert a single-frame animation to a non-animated image if appropriate.
        WebPMuxError OptimizeSingleFrame(ref byte[] webpData)
        {
            if (!WebPMux.TryCreate(webpData, out WebPMux? mux) || mux == null) return WebPMuxError.BadData;
            try
            {
                WebPMuxFrame frame = mux.GetFrame(1);
                if (frame.Id != WebPChunkId.Anmf) return WebPMuxError.Ok;  // non-animation: nothing to do
                mux.GetCanvasSize();
                byte[]? fullImage = FrameToFullCanvas(frame);
                if (fullImage == null) return WebPMuxError.BadData;
                mux.SetImage(fullImage);
                byte[] webpData2 = mux.Assemble();
                if (webpData2.Length < webpData.Length) webpData = webpData2;  // pick 'webpData2' if smaller
                return WebPMuxError.Ok;
            }
            catch (WebPMuxException e)
            {
                return e.Error;
            }
            catch (ArgumentOutOfRangeException)  // GetFrame: no such frame
            {
                return WebPMuxError.NotFound;
            }
            catch (ArgumentException)
            {
                return WebPMuxError.InvalidArgument;
            }
        }

        /// <summary>
        /// Ends the animation at <paramref name="endTimestampMs"/>, which sets the last frame's duration, and returns
        /// the .webp file (WebPAnimEncoderAdd(NULL, endTimestampMs) then WebPAnimEncoderAssemble, as img2webp), with
        /// an ICC profile, EXIF and/or XMP if <paramref name="metadata"/> has them (null or empty fields are left out).
        /// A one-frame animation becomes a still image if that is smaller. No frames can be added after; calling it
        /// again with the same end timestamp (say after a cancel) returns the file again.
        /// </summary>
        /// <param name="cancellationToken">
        /// Stops the one encode Assemble can make (a one-frame animation re-encoded as a still image) and throws
        /// <see cref="OperationCanceledException"/>; call Assemble again to finish.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="endTimestampMs"/> is before the last frame's timestamp, or 2^24 ms or more after it.</exception>
        /// <exception cref="InvalidOperationException">No frames were added, or the animation was assembled with another end timestamp.</exception>
        /// <exception cref="WebPException">Writing the file failed.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public byte[] Assemble(int endTimestampMs, WebPMetadata? metadata = null, CancellationToken cancellationToken = default)
        {
            if (_inFrameCount == 0) throw new InvalidOperationException("No frames to assemble.");
            cancellationToken.ThrowIfCancellationRequested();
            if (!(_gotNullFrame && endTimestampMs == _prevTimestamp))  // not already ended there
            {
                Add(null, endTimestampMs, null, nameof(endTimestampMs));
            }
            byte[] webp = AssembleInternal(cancellationToken);
            return metadata == null ? webp : WebPMetadata.Apply(webp, WithoutEmpty(metadata));
        }

        /// <summary>
        /// Returns the .webp file without an end timestamp (WebPAnimEncoderAssemble alone): the last frame lasts the
        /// average duration of the frames before it (a single frame lasts 0 ms).
        /// </summary>
        /// <exception cref="InvalidOperationException">No frames were added.</exception>
        /// <exception cref="WebPException">Writing the file failed.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public byte[] Assemble(CancellationToken cancellationToken = default)
        {
            if (_inFrameCount == 0) throw new InvalidOperationException("No frames to assemble.");
            cancellationToken.ThrowIfCancellationRequested();
            return AssembleInternal(cancellationToken);
        }

        static WebPMetadata WithoutEmpty(WebPMetadata m) => new WebPMetadata
        {
            Icc = m.Icc != null && m.Icc.Length > 0 ? m.Icc : null,
            Exif = m.Exif != null && m.Exif.Length > 0 ? m.Exif : null,
            Xmp = m.Xmp != null && m.Xmp.Length > 0 ? m.Xmp : null,
        };

        byte[] AssembleInternal(CancellationToken cancellationToken)
        {

            if (!_gotNullFrame && _inFrameCount > 1 && _count > 0)
            {
                // Set duration of the last frame to be avg of durations of previous frames.
                double deltaTime = unchecked((uint)_prevTimestamp - (uint)_firstTimestamp);
                int averageDuration = (int)(deltaTime / (_inFrameCount - 1));
                IncreasePreviousDuration(averageDuration);
            }

            // Flush any remaining frames.
            _flushCount = _count;
            WebPMuxError err = FlushFrames();
            if (err != WebPMuxError.Ok) throw new WebPMuxException(err);

            // Set definitive canvas size, the animation parameters, and assemble.
            _mux.SetCanvasSize(_canvasWidth, _canvasHeight);
            _mux.SetAnimationParams(new WebPMuxAnimParams(_options.BackgroundColor, _options.LoopCount));
            byte[] webpData = _mux.Assemble();

            if (_outFrameCount == 1)
            {
                _cancellationToken = cancellationToken;
                try
                {
                    err = OptimizeSingleFrame(ref webpData);
                }
                finally
                {
                    _cancellationToken = default;
                }
                if (err != WebPMuxError.Ok)
                {
                    cancellationToken.ThrowIfCancellationRequested();  // the re-encode was stopped
                    throw new WebPMuxException(err, "Assembling the WebP failed.");
                }
            }
            return webpData;
        }
    }
}
