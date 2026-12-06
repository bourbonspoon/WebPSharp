// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dec/alpha_dec.c, alphai_dec.h.
//
// Differences from libwebp, none of which change the output for default options:
//  - the plane is decoded in one call into a width*height buffer (no sliding window), from row 0 down to the
//    crop window's bottom row (io->crop_bottom) as libwebp does: rows below it are left at 0.
//  - WebPDequantizeLevels (src/utils/quant_levels_dec_utils.c) is not ported: libwebp runs it only
//    when alpha dithering is requested (WebPDecoderOptions.alpha_dithering_strength > 0, off by default).

using WebPSharp.Lossless;

namespace WebPSharp.Alpha
{
    internal static class AlphaDecoder
    {
        const int AlphaHeaderLen = 1;
        const int AlphaNoCompression = 0;
        const int AlphaLosslessCompression = 1;
        const int AlphaPreprocessedLevels = 1;

        /// <summary>libwebp's ALPHDecoder: the state shared with the VP8L alpha path.</summary>
        internal sealed class ALPHDecoder
        {
            public int Width;
            public int Height;
            public int Method;
            public FilterType Filter;
            public int PreProcessing;
            public bool Use8bDecode;
            public byte[] Output = System.Array.Empty<byte>();
            public int PrevLine = -1; // offset in Output of the last output row, or -1 (NULL)

            /// <summary>AlphaApplyFilter: unfilters rows [firstRow, lastRow) of Output in place, starting at 'out'.</summary>
            public void ApplyFilter(int firstRow, int lastRow, int outOff, int stride)
            {
                if (Filter == FilterType.None) return;
                int prevLine = PrevLine;
                for (int y = firstRow; y < lastRow; ++y)
                {
                    Unfilters.Unfilter(Filter, Output, prevLine, Output, outOff, Output, outOff, stride);
                    prevLine = outOff;
                    outOff += stride;
                }
                PrevLine = prevLine;
            }
        }

        /// <summary>
        /// Decodes an ALPH chunk payload data[offset..offset+size) for a width x height image into a
        /// width*height plane (row-major, stride = width): unfiltered and dequantized, bit-exact with
        /// libwebp's ALPHDecode output. Only rows [0, lastRow) are decoded (lastRow = crop_bottom; 0 = height).
        /// Throws WebPDecodeException on error.
        /// </summary>
        public static byte[] Decode(byte[] data, int offset, int size, int width, int height, int lastRow = 0)
        {
            if (width <= 0 || height <= 0) throw new WebPDecodeException(WebPStatus.BitstreamError);
            if (lastRow <= 0 || lastRow > height) lastRow = height;
            var dec = new ALPHDecoder
            {
                Width = width,
                Height = height,
                Output = new byte[(long)width * height],
            };

            // ALPHInit
            if (size <= AlphaHeaderLen) throw new WebPDecodeException(WebPStatus.BitstreamError, "Alpha decoder initialization failed.");
            byte h = data[offset];
            dec.Method = h & 0x03;
            dec.Filter = (FilterType)((h >> 2) & 0x03);
            dec.PreProcessing = (h >> 4) & 0x03;
            int rsrv = (h >> 6) & 0x03;
            if (dec.Method < AlphaNoCompression || dec.Method > AlphaLosslessCompression ||
                (int)dec.Filter >= (int)FilterType.Last || dec.PreProcessing > AlphaPreprocessedLevels || rsrv != 0)
            {
                throw new WebPDecodeException(WebPStatus.BitstreamError, "Alpha decoder initialization failed.");
            }

            int alphaOffset = offset + AlphaHeaderLen;
            int alphaDataSize = size - AlphaHeaderLen;
            if (dec.Method == AlphaNoCompression)
            {
                long alphaDecodedSize = (long)width * height;
                if (alphaDataSize < alphaDecodedSize) throw new WebPDecodeException(WebPStatus.BitstreamError, "Alpha decoder initialization failed.");
                // ALPHDecode, method 0: unfilter every row from the raw deltas.
                int prevLine = -1;
                int deltas = alphaOffset;
                int dst = 0;
                byte[] output = dec.Output;
                for (int y = 0; y < lastRow; ++y)
                {
                    Unfilters.Unfilter(dec.Filter, output, prevLine, data, deltas, output, dst, width);
                    prevLine = dst;
                    dst += width;
                    deltas += width;
                }
            }
            else
            {
                VP8LDecoder vp8l = VP8LDecoder.DecodeAlphaHeader(dec, data, alphaOffset, alphaDataSize);
                if (!vp8l.DecodeAlphaImageStream(lastRow))
                {
                    // SUSPENDED means truncated, but the ALPH chunk is whole by now.
                    WebPStatus s = vp8l.Status == WebPStatus.Suspended || vp8l.Status == WebPStatus.Ok ? WebPStatus.BitstreamError : vp8l.Status;
                    throw new WebPDecodeException(s, "Could not decode alpha data.");
                }
            }
            return dec.Output;
        }
    }
}
