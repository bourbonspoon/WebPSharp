// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2012 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/rescaler_utils.c/.h and src/dsp/rescaler.c (portable C).

using System;

namespace WebPSharp.Internal
{
    /// <summary>
    /// libwebp's WebPRescaler: streams rows in at the source size and out at the destination size
    /// (box filter shrinking, bilinear expanding), one byte channel at a time. Every decoder use passes
    /// dst_stride = 0, so the exported row always lands in <see cref="Dst"/>.
    /// </summary>
    internal sealed class WebPRescaler
    {
        const int RFIX = 32;                       // WEBP_RESCALER_RFIX
        const ulong ONE = 1UL << RFIX;             // WEBP_RESCALER_ONE
        const ulong ROUNDER = ONE >> 1;

        public readonly bool XExpand, YExpand, Use64Bit;
        public readonly int NumChannels;
        readonly uint _fxScale, _fyScale, _fxyScale;
        public int YAccum;
        readonly int _yAdd, _ySub, _xAdd, _xSub;
        public readonly int SrcWidth, SrcHeight, DstWidth, DstHeight;
        public int SrcY, DstY;

        /// <summary>The last exported row: DstWidth * NumChannels bytes.</summary>
        public readonly byte[] Dst;

        uint[] _irow;
        uint[] _frow;
        readonly ulong[]? _irow64;

        static uint Frac(ulong x, ulong y) => (uint)((x << RFIX) / y); // WEBP_RESCALER_FRAC

        static ulong MultFix(ulong x, uint y) => unchecked(x * y + ROUNDER) >> RFIX;
        static ulong MultFixFloor(ulong x, uint y) => unchecked(x * y) >> RFIX;

        /// <summary>WebPRescalerNeeds64Bit.</summary>
        public static bool Needs64Bit(int srcWidth, int srcHeight, int dstWidth, int dstHeight)
        {
            if (srcHeight >= dstHeight && dstHeight > 0)
            {
                ulong maxRowContrib = srcWidth >= dstWidth
                    ? 255UL * (ulong)srcWidth + (ulong)dstWidth / 2
                    : 255UL * (ulong)(dstWidth - 1);
                ulong numRows = ((ulong)srcHeight + (ulong)dstHeight - 1) / (ulong)dstHeight + 1;
                ulong maxAccum = maxRowContrib * numRows;
                return maxAccum > uint.MaxValue;
            }
            return false;
        }

        /// <summary>
        /// WebPRescalerGetScaledDimensions: a 0 width or height (not both) keeps the aspect ratio, rounding up.
        /// False on invalid or overflowing dimensions (leaving the outputs unchanged).
        /// </summary>
        public static bool GetScaledDimensions(int srcWidth, int srcHeight, ref int scaledWidth, ref int scaledHeight)
        {
            if (srcWidth <= 0 || srcHeight <= 0 || scaledWidth < 0 || scaledHeight < 0 || (scaledWidth == 0 && scaledHeight == 0))
                return false;
            int width = scaledWidth, height = scaledHeight;
            const int maxSize = int.MaxValue / 2;
            if (width == 0)
            {
                ulong w64 = ((ulong)srcWidth * (ulong)height + (ulong)srcHeight - 1) / (ulong)srcHeight;
                if (w64 > maxSize) return false;
                width = (int)w64;
            }
            else if (height == 0)
            {
                ulong h64 = ((ulong)srcHeight * (ulong)width + (ulong)srcWidth - 1) / (ulong)srcWidth;
                if (h64 > maxSize) return false;
                height = (int)h64;
            }
            if (width <= 0 || height <= 0 || width > maxSize || height > maxSize) return false;
            scaledWidth = width;
            scaledHeight = height;
            return true;
        }

        /// <summary>WebPRescalerInit (the work buffers are allocated here, zeroed).</summary>
        public WebPRescaler(int srcWidth, int srcHeight, int dstWidth, int dstHeight, int numChannels)
        {
            long elements = (long)dstWidth * numChannels;
            if (elements > int.MaxValue / 8) throw new WebPDecodeException(WebPStatus.OutOfMemory, "Scaled image too large.");
            int xAdd = srcWidth, xSub = dstWidth;
            int yAdd = srcHeight, ySub = dstHeight;
            XExpand = srcWidth < dstWidth;
            YExpand = srcHeight < dstHeight;
            Use64Bit = Needs64Bit(srcWidth, srcHeight, dstWidth, dstHeight);
            SrcWidth = srcWidth;
            SrcHeight = srcHeight;
            DstWidth = dstWidth;
            DstHeight = dstHeight;
            NumChannels = numChannels;
            Dst = new byte[elements];
            _frow = new uint[elements];
            if (Use64Bit)
            {
                _irow = Array.Empty<uint>();
                _irow64 = new ulong[elements];
            }
            else
            {
                _irow = new uint[elements];
            }

            // for 'x_expand', we use bilinear interpolation
            _xAdd = XExpand ? (xSub - 1) : xAdd;
            _xSub = XExpand ? (xAdd - 1) : xSub;
            if (!XExpand) _fxScale = Frac(1, (ulong)_xSub);
            // vertical scaling parameters
            _yAdd = YExpand ? yAdd - 1 : yAdd;
            _ySub = YExpand ? ySub - 1 : ySub;
            YAccum = YExpand ? _ySub : _yAdd;
            if (!YExpand)
            {
                ulong num = (ulong)dstHeight * ONE;
                ulong den = (ulong)_xAdd * (ulong)_yAdd;
                ulong ratio = num / den;
                // ratio == ONE can't be represented: special-cased as fxy_scale = 0 in ExportRow.
                _fxyScale = ratio != (uint)ratio ? 0 : (uint)ratio;
                _fyScale = Frac(1, (ulong)_ySub);
            }
            else
            {
                _fyScale = Frac(1, (ulong)_xAdd);
            }
        }

        public bool InputDone => SrcY >= SrcHeight;
        public bool OutputDone => DstY >= DstHeight;
        public bool HasPendingOutput => !OutputDone && YAccum <= 0;

        /// <summary>WebPRescaleNeededLines.</summary>
        public int NeededLines(int maxNumLines)
        {
            int numLines = (YAccum + _ySub - 1) / _ySub;
            return numLines > maxNumLines ? maxNumLines : numLines;
        }

        /// <summary>WebPRescalerImport: src holds numLines rows, srcStride bytes apart. Returns the rows imported.</summary>
        public int Import(int numLines, ReadOnlySpan<byte> src, int srcStride)
        {
            int totalImported = 0;
            int pos = 0;
            int n = NumChannels * DstWidth;
            while (totalImported < numLines && !HasPendingOutput)
            {
                if (YExpand)
                {
                    uint[] tmp = _irow;
                    _irow = _frow;
                    _frow = tmp;
                }
                ImportRow(src.Slice(pos));
                if (!YExpand) // Accumulate the contribution of the new row.
                {
                    uint[] frow = _frow;
                    if (Use64Bit)
                    {
                        ulong[] irow64 = _irow64!;
                        for (int x = 0; x < n; ++x) irow64[x] += frow[x];
                    }
                    else
                    {
                        uint[] irow = _irow;
                        for (int x = 0; x < n; ++x) irow[x] = unchecked(irow[x] + frow[x]);
                    }
                }
                ++SrcY;
                pos += srcStride;
                ++totalImported;
                YAccum -= _ySub;
            }
            return totalImported;
        }

        void ImportRow(ReadOnlySpan<byte> src)
        {
            if (!XExpand) ImportRowShrink(src);
            else ImportRowExpand(src);
        }

        void ImportRowExpand(ReadOnlySpan<byte> src)
        {
            int xStride = NumChannels;
            int xOutMax = DstWidth * NumChannels;
            uint[] frow = _frow;
            uint xAdd = (uint)_xAdd;
            for (int channel = 0; channel < xStride; ++channel)
            {
                int xIn = channel;
                int xOut = channel;
                // simple bilinear interpolation
                int accum = _xAdd;
                uint left = src[xIn];
                uint right = SrcWidth > 1 ? src[xIn + xStride] : left;
                xIn += xStride;
                while (true)
                {
                    frow[xOut] = unchecked(right * xAdd + (left - right) * (uint)accum);
                    xOut += xStride;
                    if (xOut >= xOutMax) break;
                    accum -= _xSub;
                    if (accum < 0)
                    {
                        left = right;
                        xIn += xStride;
                        right = src[xIn];
                        accum += _xAdd;
                    }
                }
            }
        }

        void ImportRowShrink(ReadOnlySpan<byte> src)
        {
            int xStride = NumChannels;
            int xOutMax = DstWidth * NumChannels;
            uint[] frow = _frow;
            uint xSub = (uint)_xSub;
            for (int channel = 0; channel < xStride; ++channel)
            {
                int xIn = channel;
                int xOut = channel;
                uint sum = 0;
                int accum = 0;
                while (xOut < xOutMax)
                {
                    uint b = 0;
                    accum += _xAdd;
                    while (accum > 0)
                    {
                        accum -= _xSub;
                        b = src[xIn];
                        sum += b;
                        xIn += xStride;
                    }
                    // Emit next horizontal pixel.
                    uint frac = unchecked(b * (uint)(-accum));
                    frow[xOut] = unchecked(sum * xSub - frac);
                    // fresh fractional start for next pixel
                    sum = (uint)MultFix(frac, _fxScale);
                    xOut += xStride;
                }
            }
        }

        /// <summary>WebPRescalerExportRow: writes the next output row into <see cref="Dst"/> (if one is pending).</summary>
        public void ExportRow()
        {
            if (YAccum > 0) return;
            if (YExpand) ExportRowExpand();
            else if (_fxyScale != 0)
            {
                if (Use64Bit) ExportRowShrink64();
                else ExportRowShrink();
            }
            else
            {
                // special case
                int n = NumChannels * DstWidth;
                byte[] dst = Dst;
                if (Use64Bit)
                {
                    ulong[] irow64 = _irow64!;
                    for (int i = 0; i < n; ++i) { dst[i] = (byte)irow64[i]; irow64[i] = 0; }
                }
                else
                {
                    uint[] irow = _irow;
                    for (int i = 0; i < n; ++i) { dst[i] = (byte)irow[i]; irow[i] = 0; }
                }
            }
            YAccum += _yAdd;
            ++DstY;
        }

        void ExportRowExpand()
        {
            byte[] dst = Dst;
            uint[] irow = _irow;
            uint[] frow = _frow;
            int xOutMax = DstWidth * NumChannels;
            if (YAccum == 0)
            {
                for (int x = 0; x < xOutMax; ++x)
                {
                    uint j = frow[x];
                    int v = (int)MultFix(j, _fyScale);
                    dst[x] = v > 255 ? (byte)255 : (byte)v;
                }
            }
            else
            {
                uint b = Frac((ulong)(-YAccum), (ulong)_ySub);
                uint a = (uint)(ONE - b);
                for (int x = 0; x < xOutMax; ++x)
                {
                    ulong i = unchecked((ulong)a * frow[x] + (ulong)b * irow[x]);
                    uint j = (uint)(unchecked(i + ROUNDER) >> RFIX);
                    int v = (int)MultFix(j, _fyScale);
                    dst[x] = v > 255 ? (byte)255 : (byte)v;
                }
            }
        }

        void ExportRowShrink()
        {
            byte[] dst = Dst;
            uint[] irow = _irow;
            uint[] frow = _frow;
            int xOutMax = DstWidth * NumChannels;
            uint yscale = unchecked(_fyScale * (uint)(-YAccum));
            if (yscale != 0)
            {
                for (int x = 0; x < xOutMax; ++x)
                {
                    uint frac = (uint)MultFixFloor(frow[x], yscale);
                    int v = (int)MultFix(unchecked(irow[x] - frac), _fxyScale);
                    dst[x] = v > 255 ? (byte)255 : (byte)v;
                    irow[x] = frac; // new fractional start
                }
            }
            else
            {
                for (int x = 0; x < xOutMax; ++x)
                {
                    int v = (int)MultFix(irow[x], _fxyScale);
                    dst[x] = v > 255 ? (byte)255 : (byte)v;
                    irow[x] = 0;
                }
            }
        }

        void ExportRowShrink64()
        {
            byte[] dst = Dst;
            ulong[] irow = _irow64!;
            uint[] frow = _frow;
            int xOutMax = DstWidth * NumChannels;
            uint yscale = unchecked(_fyScale * (uint)(-YAccum));
            if (yscale != 0)
            {
                for (int x = 0; x < xOutMax; ++x)
                {
                    uint frac = (uint)MultFixFloor(frow[x], yscale);
                    int v = (int)MultFix(unchecked(irow[x] - frac), _fxyScale);
                    dst[x] = v > 255 ? (byte)255 : (byte)v;
                    irow[x] = frac;
                }
            }
            else
            {
                for (int x = 0; x < xOutMax; ++x)
                {
                    int v = (int)MultFix(irow[x], _fxyScale);
                    dst[x] = v > 255 ? (byte)255 : (byte)v;
                    irow[x] = 0;
                }
            }
        }
    }
}
