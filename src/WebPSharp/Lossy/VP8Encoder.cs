// STUB - replaced by the VP8 (lossy) encoder port.
using WebPSharp.Encoder;

namespace WebPSharp.Lossy
{
    internal static class VP8Encoder
    {
        /// <summary>
        /// The lossy branch of WebPEncode: makes YUVA from pic.Argb (plain, dithered or sharp YUV as config says),
        /// WebPCleanupTransparentArea unless config.Exact, then analysis, coding, alpha (via Alpha.AlphaEncoder)
        /// and the whole file (RIFF/VP8X/ALPH/VP8) into writer. Returns false with pic.ErrorCode set on failure.
        /// </summary>
        public static bool Encode(WebPEncoderOptions config, WebPPicture pic, WebPWriter writer)
            => pic.SetError(WebPEncodeError.InvalidConfiguration);
    }
}
