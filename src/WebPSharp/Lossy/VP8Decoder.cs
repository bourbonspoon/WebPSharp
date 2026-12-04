// STUB - replaced by the VP8 (lossy) port.
namespace WebPSharp.Lossy
{
    internal static class VP8Decoder
    {
        /// <summary>
        /// Decodes the VP8 bitstream data[offset..offset+size) into sink. If alphaOffset >= 0, the ALPH
        /// payload alphaData[alphaOffset..+alphaSize) is decoded with Alpha.AlphaDecoder and applied.
        /// Throws WebPException on error.
        /// </summary>
        public static void DecodeImage(byte[] data, int offset, int size, byte[] alphaData, int alphaOffset, int alphaSize,
                                       Internal.PixelSink sink, bool fancyUpsampling)
            => throw new WebPException(WebPStatus.UnsupportedFeature, "Lossy decoding not implemented yet.");
    }
}
