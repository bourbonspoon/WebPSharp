// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors. BSD-3-Clause: see LICENSE.md.

using System;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace WebPSharp.Unity
{
    /// <summary>Loads WebP images into Texture2D, the way ImageConversion.LoadImage does PNG and JPEG.</summary>
    public static class WebPTexture
    {
        /// <summary>
        /// Decodes a WebP into a new RGBA32 texture. Animated WebPs give their first frame.
        /// Throws <see cref="WebPException"/> if the data isn't a readable WebP.
        /// </summary>
        /// <param name="mipChain">Generate mipmaps.</param>
        /// <param name="linear">Linear (not sRGB) colour data.</param>
        /// <param name="markNonReadable">Free the CPU copy after upload, as LoadImage's markNonReadable.</param>
        public static Texture2D Load(byte[] data, bool mipChain = false, bool linear = false, bool markNonReadable = false)
        {
            WebPInfo info = WebPDecoder.GetInfo(data);
            var texture = new Texture2D(info.Width, info.Height, TextureFormat.RGBA32, mipChain, linear);
            try
            {
                DecodeIntoTexture(data, texture);
                texture.Apply(mipChain, markNonReadable);
                return texture;
            }
            catch
            {
                UnityEngine.Object.Destroy(texture);
                throw;
            }
        }

        /// <summary>
        /// Like ImageConversion.LoadImage for WebP: resizes <paramref name="texture"/> to the image (RGBA32) and fills it.
        /// Returns false if the data isn't a readable WebP (if its headers are fine but the image data is corrupt, the texture has already been resized).
        /// </summary>
        public static bool LoadWebP(this Texture2D texture, byte[] data, bool markNonReadable = false)
        {
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            if (!WebPDecoder.TryGetInfo(data, out WebPInfo info)) return false;
            bool mips = texture.mipmapCount > 1;
            try
            {
#if UNITY_2021_2_OR_NEWER
                texture.Reinitialize(info.Width, info.Height, TextureFormat.RGBA32, mips);
#else
                texture.Resize(info.Width, info.Height, TextureFormat.RGBA32, mips);
#endif
                DecodeIntoTexture(data, texture);
            }
            catch (WebPException)
            {
                return false;
            }
            texture.Apply(mips, markNonReadable);
            return true;
        }

        /// <summary>True if the bytes look like a WebP file (RIFF....WEBP).</summary>
        public static bool IsWebP(byte[] data) =>
            data != null && data.Length >= 12 &&
            data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';

        /// <summary>Copies an animation decoder's current canvas into a texture of the canvas size (RGBA32), ready to Apply.</summary>
        public static void CopyCanvasTo(this WebPAnimationDecoder decoder, Texture2D texture)
        {
            if (texture.width != decoder.CanvasWidth || texture.height != decoder.CanvasHeight || texture.format != TextureFormat.RGBA32)
                throw new ArgumentException("Texture must be RGBA32 and the size of the animation's canvas.", nameof(texture));
            if (decoder.Format != WebPPixelFormat.Rgba32)
                throw new ArgumentException("Decoder must output Rgba32.", nameof(decoder));
            decoder.CopyCanvasTo(PixelSpan(texture), flipVertically: true);
        }

        // Decodes straight into the texture's own memory: no intermediate pixel array.
        static void DecodeIntoTexture(byte[] data, Texture2D texture)
        {
            WebPDecoder.DecodeInto(data, PixelSpan(texture), WebPPixelFormat.Rgba32, 0,
                new WebPDecodeOptions { FlipVertically = true });
        }

        static unsafe Span<byte> PixelSpan(Texture2D texture)
        {
            var pixels = texture.GetPixelData<byte>(0);
            return new Span<byte>(NativeArrayUnsafeUtility.GetUnsafePtr(pixels), pixels.Length);
        }
    }
}
