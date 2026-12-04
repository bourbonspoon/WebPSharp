// STUB - replaced by the VP8L (lossless) port.
namespace WebPSharp.Lossless
{
    internal static class VP8LDecoder
    {
        /// <summary>Decodes the VP8L bitstream data[offset..offset+size) into sink. Throws WebPException on error.</summary>
        public static void DecodeImage(byte[] data, int offset, int size, Internal.PixelSink sink)
            => throw new WebPException(WebPStatus.UnsupportedFeature, "Lossless decoding not implemented yet.");
    }
}
