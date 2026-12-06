// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2012 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dec/vp8l_dec.c (AllocateAndInitRescaler, EmitRescaledRowsRGBA, Export)
// and src/dsp/alpha_processing.c (WebPMultARGBRow_C, without tables).

using System;
using System.Runtime.InteropServices;

namespace WebPSharp.Internal
{
    /// <summary>
    /// Scales ARGB rows (0xAARRGGBB) into a sink as libwebp's lossless decoder does: premultiply,
    /// rescale the four byte channels (memory order B, G, R, A), unpremultiply, convert.
    /// </summary>
    internal sealed class ArgbRescaler
    {
        readonly WebPRescaler _rescaler;
        readonly PixelSink _sink;
        readonly uint[] _scaled;
        int _outRow;

        public ArgbRescaler(int srcWidth, int srcHeight, PixelSink sink)
        {
            if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Big-endian platforms aren't supported.");
            _rescaler = new WebPRescaler(srcWidth, srcHeight, sink.Width, sink.Height, 4);
            _sink = sink;
            _scaled = new uint[sink.Width];
        }

        /// <summary>
        /// EmitRescaledRowsRGBA: takes numRows rows of SrcWidth pixels from rows[offset..], <paramref name="stride"/>
        /// pixels apart (0 = SrcWidth). The rows are premultiplied in place.
        /// </summary>
        public void AddRows(uint[] rows, int offset, int numRows, int stride = 0)
        {
            int width = _rescaler.SrcWidth;
            if (stride == 0) stride = width;
            int numLinesIn = 0;
            while (numLinesIn < numRows)
            {
                int rowIn = offset + numLinesIn * stride;
                int linesLeft = numRows - numLinesIn;
                int neededLines = _rescaler.NeededLines(linesLeft);
                for (int n = 0; n < neededLines; n++) MultARGBRow(rows, rowIn + n * stride, width, false);
                ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<uint>(rows, rowIn, neededLines == 0 ? 0 : (neededLines - 1) * stride + width));
                int linesImported = _rescaler.Import(neededLines, bytes, stride * 4);
                if (linesImported != neededLines) throw new WebPDecodeException(WebPStatus.BitstreamError, "Rescaler out of step.");
                numLinesIn += linesImported;
                Export();
            }
        }

        void Export()
        {
            WebPRescaler r = _rescaler;
            int dstWidth = r.DstWidth;
            uint[] scaled = _scaled;
            while (r.HasPendingOutput)
            {
                r.ExportRow();
                MemoryMarshal.Cast<byte, uint>(r.Dst.AsSpan()).CopyTo(scaled);
                MultARGBRow(scaled, 0, dstWidth, true);
                _sink.WriteArgbRow(_outRow++, scaled, 0, dstWidth);
            }
        }

        // ---------------------------------------------------------------- alpha_processing.c

        const int MFIX = 24;
        const uint HALF = (1u << MFIX) >> 1;
        const uint KINV_255 = (1u << MFIX) / 255u;

        static uint Mult(uint x, uint mult) => unchecked((x & 0xff) * mult + HALF) >> MFIX;

        /// <summary>WebPMultARGBRow_C: premultiplies (inverse = false) or unpremultiplies a row of ARGB.</summary>
        public static void MultARGBRow(uint[] ptr, int offset, int width, bool inverse)
        {
            for (int x = offset, end = offset + width; x < end; ++x)
            {
                uint argb = ptr[x];
                if (argb < 0xff000000u) // alpha < 255
                {
                    if (argb <= 0x00ffffffu) // alpha == 0
                    {
                        ptr[x] = 0;
                    }
                    else
                    {
                        uint alpha = (argb >> 24) & 0xff;
                        uint scale = inverse ? (255u << MFIX) / alpha : alpha * KINV_255;
                        uint o = argb & 0xff000000u;
                        o |= Mult(argb, scale);
                        o |= Mult(argb >> 8, scale) << 8;
                        o |= Mult(argb >> 16, scale) << 16;
                        ptr[x] = o;
                    }
                }
            }
        }
    }
}
