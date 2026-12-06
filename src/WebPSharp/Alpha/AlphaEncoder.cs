// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/alpha_enc.c (EncodeAlpha, ApplyFiltersAndEncode, EncodeAlphaInternal, EncodeLossless).

using System;
using System.Threading;
using WebPSharp.Encoder;
using WebPSharp.Lossless;

namespace WebPSharp.Alpha
{
    internal static class AlphaEncoder
    {
        const int AlphaNoCompression = 0;
        const int AlphaLosslessCompression = 1;
        const int AlphaPreprocessedLevels = 1;
        const uint FilterTryNone = 1u << AlphaFiltersEnc.FilterNone;
        const uint FilterTryAll = (1u << AlphaFiltersEnc.FilterLast) - 1;

        /// <summary>EncodeLossless: the alpha plane goes in the green channel of a VP8L stream (no header).</summary>
        static VP8LBitWriter? EncodeLossless(byte[] data, int width, int height, int effortLevel, bool useQuality100,
                                             CancellationToken cancellationToken)
        {
            // libwebp's alpha picture has no progress hook. This one gets the cancellation token only (no progress
            // reports), so that a cancel stops the alpha plane's encode too.
            var picture = new WebPPicture
            {
                Width = width,
                Height = height,
                UseArgb = true,
                Argb = new uint[width * height],
                ArgbStride = width,
                CancellationToken = cancellationToken,
            };
            // WebPDispatchAlphaToGreen: leave A/R/B channels zero'd.
            for (int i = 0; i < width * height; ++i) picture.Argb[i] = (uint)data[i] << 8;

            var config = new WebPEncoderOptions
            {
                Lossless = true,
                // Exact, or RGB under transparent alpha would be altered: this is an internal image, not the input.
                Exact = true,
                Method = effortLevel,
                Quality = useQuality100 && effortLevel == 6 ? 100 : 8f * effortLevel,
            };
            var bw = new VP8LBitWriter((width * (long)height) >> 3);
            bool ok = VP8LEncoder.EncodeStream(config, picture, bw);
            ok = ok && !bw.Error;
            return ok ? bw : null;
        }

        sealed class FilterTrial
        {
            public long Score = long.MaxValue;
            public byte[]? Data;
        }

        static FilterTrial? EncodeAlphaInternal(byte[] data, int width, int height, int method, int filter, bool reduceLevels,
                                                int effortLevel, byte[]? tmpAlpha, CancellationToken cancellationToken)
        {
            int dataSize = width * height;
            byte[] alphaSrc;
            byte[] output;
            int outputSize;
            VP8LBitWriter? tmpBw = null;

            if (tmpAlpha != null && AlphaFiltersEnc.Apply(filter, data, width, height, width, tmpAlpha))
                alphaSrc = tmpAlpha;
            else
                alphaSrc = data;

            output = alphaSrc;
            outputSize = dataSize;
            if (method != AlphaNoCompression)
            {
                tmpBw = EncodeLossless(alphaSrc, width, height, effortLevel, !reduceLevels, cancellationToken);
                if (tmpBw == null) return null;
                tmpBw.Finish();
                if (tmpBw.Error) return null;
                long size = tmpBw.NumBytes;
                if (size > dataSize)
                {
                    // Compressed size is larger than source: revert to uncompressed mode.
                    method = AlphaNoCompression;
                }
                else
                {
                    output = tmpBw.Buffer;
                    outputSize = (int)size;
                }
            }
            if (method == AlphaNoCompression)
            {
                output = alphaSrc;
                outputSize = dataSize;
            }

            int header = method | (filter << 2);
            if (reduceLevels) header |= AlphaPreprocessedLevels << 4;
            var result = new byte[1 + outputSize];
            result[0] = (byte)header;
            Array.Copy(output, 0, result, 1, outputSize);
            return new FilterTrial { Score = result.Length, Data = result };
        }

        static int GetNumColors(byte[] data, int width, int height, int stride)
        {
            var color = new byte[256];
            for (int j = 0; j < height; ++j)
            {
                int p = j * stride;
                for (int i = 0; i < width; ++i) color[data[p + i]] = 1;
            }
            int colors = 0;
            for (int j = 0; j < 256; ++j)
                if (color[j] > 0) ++colors;
            return colors;
        }

        static uint GetFilterMap(byte[] alpha, int width, int height, int filter, int effortLevel)
        {
            uint bitMap = 0;
            if (filter == AlphaFiltersEnc.FilterFast)
            {
                bool tryFilterNone = effortLevel > 3;
                const int kMinColorsForFilterNone = 16;
                const int kMaxColorsForFilterNone = 192;
                int numColors = GetNumColors(alpha, width, height, width);
                filter = numColors <= kMinColorsForFilterNone ? AlphaFiltersEnc.FilterNone : AlphaFiltersEnc.EstimateBestFilter(alpha, width, height);
                bitMap |= 1u << filter;
                if (tryFilterNone || numColors > kMaxColorsForFilterNone) bitMap |= FilterTryNone;
            }
            else if (filter == AlphaFiltersEnc.FilterNone)
            {
                bitMap = FilterTryNone;
            }
            else
            {
                bitMap = FilterTryAll;
            }
            return bitMap;
        }

        static byte[]? ApplyFiltersAndEncode(byte[] alpha, int width, int height, int dataSize, int method, int filter, bool reduceLevels,
                                             int effortLevel, CancellationToken cancellationToken)
        {
            uint tryMap = GetFilterMap(alpha, width, height, filter, effortLevel);
            FilterTrial best = new FilterTrial();
            if (tryMap != FilterTryNone)
            {
                var filteredAlpha = new byte[dataSize];
                for (filter = AlphaFiltersEnc.FilterNone; tryMap != 0; ++filter, tryMap >>= 1)
                {
                    if ((tryMap & 1) != 0)
                    {
                        FilterTrial? trial = EncodeAlphaInternal(alpha, width, height, method, filter, reduceLevels, effortLevel, filteredAlpha,
                                                                 cancellationToken);
                        if (trial == null) return null;
                        if (trial.Score < best.Score) best = trial;
                    }
                }
            }
            else
            {
                FilterTrial? trial = EncodeAlphaInternal(alpha, width, height, method, AlphaFiltersEnc.FilterNone, reduceLevels, effortLevel, null,
                                                         cancellationToken);
                if (trial == null) return null;
                best = trial;
            }
            return best.Data;
        }

        /// <summary>
        /// EncodeAlpha (alpha_enc.c): encodes pic.A (pic.Width x pic.Height, stride pic.AStride) into an ALPH chunk
        /// payload (header byte + data, no chunk header). quality 0-100, method 0 (raw) or 1 (lossless),
        /// filter 0 none / 1 horizontal / 2 vertical / 3 gradient / WEBP_FILTER_BEST / WEBP_FILTER_FAST as alpha_enc.c,
        /// effortLevel = config.Method. Returns null with pic.ErrorCode set on failure.
        /// </summary>
        public static byte[]? EncodeAlpha(WebPPicture pic, int quality, int method, int filter, int effortLevel)
        {
            int width = pic.Width;
            int height = pic.Height;
            int dataSize = width * height;
            bool reduceLevels = quality < 100;

            if (quality < 0 || quality > 100) { pic.SetError(WebPEncodeError.InvalidConfiguration); return null; }
            if (method < AlphaNoCompression || method > AlphaLosslessCompression) { pic.SetError(WebPEncodeError.InvalidConfiguration); return null; }
            if (pic.A == null) { pic.SetError(WebPEncodeError.NullParameter); return null; }
            if (method == AlphaNoCompression) filter = AlphaFiltersEnc.FilterNone;

            byte[] quantAlpha;
            try
            {
                quantAlpha = new byte[dataSize];
            }
            catch (OutOfMemoryException)
            {
                pic.SetError(WebPEncodeError.OutOfMemory);
                return null;
            }
            // WebPCopyPlane: extract alpha (width x height) from (stride x height).
            for (int y = 0; y < height; ++y) Array.Copy(pic.A, y * pic.AStride, quantAlpha, y * width, width);

            bool ok = true;
            if (reduceLevels)
            {
                int alphaLevels = quality <= 70 ? 2 + quality / 5 : 16 + (quality - 70) * 8;
                ok = QuantLevels.QuantizeLevels(quantAlpha, width, height, alphaLevels, out _);
            }
            byte[]? output = null;
            if (ok)
            {
                try
                {
                    output = ApplyFiltersAndEncode(quantAlpha, width, height, dataSize, method, filter, reduceLevels, effortLevel,
                                                   pic.CancellationToken);
                }
                catch (OutOfMemoryException)
                {
                    output = null;
                }
                ok = output != null;
            }
            if (!ok)
            {
                // Imprecise, as libwebp - except that a cancelled alpha encode (which libwebp can't have) is an abort.
                pic.SetError(pic.CancellationToken.IsCancellationRequested ? WebPEncodeError.UserAbort : WebPEncodeError.OutOfMemory);
            }
            return output;
        }
    }
}
