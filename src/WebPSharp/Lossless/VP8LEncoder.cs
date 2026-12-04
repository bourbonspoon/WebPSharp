// STUB - replaced by the VP8L (lossless) encoder port.
using WebPSharp.Encoder;

namespace WebPSharp.Lossless
{
    internal static class VP8LEncoder
    {
        /// <summary>
        /// VP8LEncodeImage: encodes pic.Argb losslessly (near-lossless too) and writes the whole file
        /// (RIFF + VP8L) into writer. Returns false with pic.ErrorCode set on failure.
        /// </summary>
        public static bool EncodeImage(WebPEncoderOptions config, WebPPicture pic, WebPWriter writer)
            => pic.SetError(WebPEncodeError.InvalidConfiguration);
    }
}
