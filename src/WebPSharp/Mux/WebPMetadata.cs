// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp examples/cwebp.c (WriteWebPWithMetadata, UpdateFlagsAndSize, WriteMetadataChunk);
// Read and Apply follow examples/webpmux.c (-get / -set / -strip).

using System;
using WebPSharp.Internal;

namespace WebPSharp
{
    /// <summary>
    /// The metadata chunks of a WebP file: an ICC colour profile, EXIF and XMP. Each is the chunk's raw payload, or
    /// null if there's none. The bytes aren't interpreted: EXIF is a TIFF-header EXIF block, XMP is the XML packet.
    /// </summary>
    public sealed class WebPMetadata
    {
        /// <summary>ICC profile (the ICCP chunk).</summary>
        public byte[]? Icc { get; set; }
        /// <summary>EXIF data (the EXIF chunk).</summary>
        public byte[]? Exif { get; set; }
        /// <summary>XMP packet (the "XMP " chunk).</summary>
        public byte[]? Xmp { get; set; }

        public WebPMetadata() { }

        public WebPMetadata(byte[]? icc, byte[]? exif, byte[]? xmp)
        {
            Icc = icc;
            Exif = exif;
            Xmp = xmp;
        }

        /// <summary>True if there's nothing to write (every field null or empty).</summary>
        public bool IsEmpty => (Icc == null || Icc.Length == 0) && (Exif == null || Exif.Length == 0) && (Xmp == null || Xmp.Length == 0);

        /// <summary>
        /// Reads a file's metadata chunks, as webpmux -get icc/exif/xmp. Fields the file doesn't have are null.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="webp"/> is null.</exception>
        /// <exception cref="WebPMuxException">The file isn't a valid WebP container (BadData).</exception>
        public static WebPMetadata Read(byte[] webp)
        {
            WebPMux mux = WebPMux.Create(webp);
            return new WebPMetadata(mux.GetChunk("ICCP"), mux.GetChunk("EXIF"), mux.GetChunk("XMP "));
        }

        /// <summary>As <see cref="Read"/>, returning false instead of throwing (null gives false too).</summary>
        public static bool TryRead(byte[] webp, out WebPMetadata? metadata)
        {
            metadata = null;
            if (!WebPMux.TryCreate(webp, out WebPMux? mux)) return false;
            metadata = new WebPMetadata(mux!.GetChunk("ICCP"), mux.GetChunk("EXIF"), mux.GetChunk("XMP "));
            return true;
        }

        /// <summary>
        /// Returns a copy of <paramref name="webp"/> with metadata set, as webpmux -set icc/exif/xmp (and -strip): for each
        /// field, null leaves the file's chunk as it is, an empty array removes it, and anything else replaces it.
        /// The file is rewritten by <see cref="WebPMux"/>, so the output is what webpmux writes.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="webp"/> or <paramref name="metadata"/> is null.</exception>
        /// <exception cref="ArgumentException">A field is too big for a chunk.</exception>
        /// <exception cref="WebPMuxException">The file isn't a valid WebP container (BadData), or webpmux would refuse to write the result (InvalidArgument).</exception>
        public static byte[] Apply(byte[] webp, WebPMetadata metadata)
        {
            if (metadata == null) throw new ArgumentNullException(nameof(metadata));
            WebPMux mux = WebPMux.Create(webp);
            Set(mux, "ICCP", metadata.Icc);
            Set(mux, "EXIF", metadata.Exif);
            Set(mux, "XMP ", metadata.Xmp);
            return mux.Assemble();
        }

        static void Set(WebPMux mux, string fourcc, byte[]? data)
        {
            if (data == null) return;
            if (data.Length == 0) mux.DeleteChunk(fourcc);
            else mux.SetChunk(fourcc, data);
        }

        // ------------------------------------------------------------ cwebp -metadata

        const int ChunkHeaderSize = FormatConstants.ChunkHeaderSize;
        const int TagSize = FormatConstants.TagSize;

        // UpdateFlagsAndSize: a payload is written if it's present and non-empty.
        static bool UpdateFlagsAndSize(byte[]? payload, uint flag, ref uint vp8xFlags, ref ulong metadataSize)
        {
            if (payload != null && payload.Length > 0)
            {
                vp8xFlags |= flag;
                metadataSize += (ulong)(ChunkHeaderSize + payload.Length + (payload.Length & 1));
                return true;
            }
            return false;
        }

        static int WriteLE(byte[] dst, int pos, uint val, int num)
        {
            for (int i = 0; i < num; ++i)
            {
                dst[pos + i] = (byte)(val & 0xff);
                val >>= 8;
            }
            return pos + num;
        }

        static int WriteMetadataChunk(byte[] dst, int pos, string fourcc, byte[] payload)
        {
            for (int i = 0; i < TagSize; i++) dst[pos + i] = (byte)fourcc[i];
            pos = WriteLE(dst, pos + TagSize, (uint)payload.Length, 4);
            Buffer.BlockCopy(payload, 0, dst, pos, payload.Length);
            pos += payload.Length;
            if ((payload.Length & 1) != 0) dst[pos++] = 0;
            return pos;
        }

        /// <summary>
        /// cwebp's WriteWebPWithMetadata: adds metadata to a freshly encoded file (simple VP8/VP8L, or VP8X+ALPH+VP8)
        /// without re-muxing. Chunk order: VP8X, ICCP, image, EXIF, XMP. <paramref name="width"/>/<paramref name="height"/>
        /// are the picture's.
        /// </summary>
        internal static byte[] WriteWebPWithMetadata(byte[] webp, int width, int height, WebPMetadata? metadata)
        {
            const uint kAlphaFlag = 0x10, kEXIFFlag = 0x08, kICCPFlag = 0x20, kXMPFlag = 0x04;
            const int kRiffHeaderSize = 12;
            const ulong kMaxChunkPayload = ~0u - ChunkHeaderSize - 1;
            const int kMinSize = kRiffHeaderSize + ChunkHeaderSize;
            if (metadata == null) return webp;

            uint flags = 0;
            ulong metadataSize = 0;
            bool writeExif = UpdateFlagsAndSize(metadata.Exif, kEXIFFlag, ref flags, ref metadataSize);
            bool writeIccp = UpdateFlagsAndSize(metadata.Icc, kICCPFlag, ref flags, ref metadataSize);
            bool writeXmp = UpdateFlagsAndSize(metadata.Xmp, kXMPFlag, ref flags, ref metadataSize);

            int webpSize = webp.Length;
            if (webpSize < kMinSize) throw new WebPEncodeException(WebPEncodeError.BadWrite);
            if ((ulong)(webpSize - ChunkHeaderSize) + metadataSize > kMaxChunkPayload)
                throw new WebPEncodeException(WebPEncodeError.FileTooBig, "Adding the metadata would make the file bigger than 4GB.");
            if (metadataSize == 0) return webp; // no metadata: the original file

            const int kVP8XChunkSize = 18;
            bool hasVp8x = webp[kRiffHeaderSize] == 'V' && webp[kRiffHeaderSize + 1] == 'P' &&
                           webp[kRiffHeaderSize + 2] == '8' && webp[kRiffHeaderSize + 3] == 'X';
            ulong riffSize64 = (ulong)(webpSize - ChunkHeaderSize) + (ulong)(hasVp8x ? 0 : kVP8XChunkSize) + metadataSize;
            ulong total = riffSize64 + ChunkHeaderSize;
            if (total > int.MaxValue) throw new WebPEncodeException(WebPEncodeError.FileTooBig);
            byte[] dst = new byte[total];

            int src = 0, pos = 0;
            // RIFF, then the new RIFF size (the file header's size isn't counted).
            Buffer.BlockCopy(webp, 0, dst, 0, TagSize);
            pos = WriteLE(dst, TagSize, (uint)riffSize64, 4);
            src += ChunkHeaderSize;
            webpSize -= ChunkHeaderSize;
            // WEBP
            Buffer.BlockCopy(webp, src, dst, pos, TagSize);
            pos += TagSize;
            src += TagSize;
            webpSize -= TagSize;
            if (hasVp8x)
            {
                // Copy the existing VP8X with the metadata flags added.
                Buffer.BlockCopy(webp, src, dst, pos, kVP8XChunkSize);
                dst[pos + ChunkHeaderSize] |= (byte)(flags & 0xff);
                pos += kVP8XChunkSize;
                src += kVP8XChunkSize;
                webpSize -= kVP8XChunkSize;
            }
            else
            {
                bool isLossless = webp[src] == 'V' && webp[src + 1] == 'P' && webp[src + 2] == '8' && webp[src + 3] == 'L';
                // VP8L keeps "has alpha" in the 29th bit after the signature.
                if (isLossless && (webp[src + ChunkHeaderSize + 4] & (1 << 4)) != 0) flags |= kAlphaFlag;
                dst[pos++] = (byte)'V'; dst[pos++] = (byte)'P'; dst[pos++] = (byte)'8'; dst[pos++] = (byte)'X';
                pos = WriteLE(dst, pos, FormatConstants.Vp8xChunkSize, 4);
                pos = WriteLE(dst, pos, flags, 4);
                pos = WriteLE(dst, pos, (uint)(width - 1), 3);
                pos = WriteLE(dst, pos, (uint)(height - 1), 3);
            }
            if (writeIccp) pos = WriteMetadataChunk(dst, pos, "ICCP", metadata.Icc!);
            // The image.
            Buffer.BlockCopy(webp, src, dst, pos, webpSize);
            pos += webpSize;
            if (writeExif) pos = WriteMetadataChunk(dst, pos, "EXIF", metadata.Exif!);
            if (writeXmp) pos = WriteMetadataChunk(dst, pos, "XMP ", metadata.Xmp!);
            System.Diagnostics.Debug.Assert(pos == dst.Length);
            return dst;
        }
    }
}
