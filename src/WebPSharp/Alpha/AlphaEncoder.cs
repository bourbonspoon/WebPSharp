// STUB - replaced by the ALPH encoder port (src/enc/alpha_enc.c), done with the VP8L encoder port.
using WebPSharp.Encoder;

namespace WebPSharp.Alpha
{
    internal static class AlphaEncoder
    {
        /// <summary>
        /// EncodeAlpha (alpha_enc.c): encodes pic.A (pic.Width x pic.Height, stride pic.AStride) into an ALPH chunk
        /// payload (header byte + data, no chunk header). quality 0-100, method 0 (raw) or 1 (lossless),
        /// filter 0 none / 1 horizontal / 2 vertical / 3 gradient / WEBP_FILTER_BEST / WEBP_FILTER_FAST as alpha_enc.c,
        /// effortLevel = config.Method. Returns null with pic.ErrorCode set on failure.
        /// </summary>
        public static byte[]? EncodeAlpha(WebPPicture pic, int quality, int method, int filter, int effortLevel)
        {
            pic.SetError(WebPEncodeError.InvalidConfiguration);
            return null;
        }
    }
}
