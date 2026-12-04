// STUB - replaced by the ALPH port (src/dec/alpha_dec.c), done with the VP8L port.
namespace WebPSharp.Alpha
{
    internal static class AlphaDecoder
    {
        /// <summary>
        /// Decodes an ALPH chunk payload data[offset..offset+size) for a width x height image into a
        /// width*height plane (row-major, stride = width): unfiltered and dequantized, bit-exact with
        /// libwebp's ALPHDecode output. Throws WebPException on error.
        /// </summary>
        public static byte[] Decode(byte[] data, int offset, int size, int width, int height)
            => throw new WebPException(WebPStatus.UnsupportedFeature, "Alpha decoding not implemented yet.");
    }
}
