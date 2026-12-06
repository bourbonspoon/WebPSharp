// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors. BSD-3-Clause: see LICENSE.md.

using System;
using System.Threading;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace WebPSharp.Unity
{
    /// <summary>Loads WebP images into Texture2D, the way ImageConversion.LoadImage does PNG and JPEG.</summary>
    public static class WebPTexture
    {
        /// <summary>
        /// Decodes a WebP into a new RGBA32 texture. Animated WebPs give their first frame.
        /// Throws <see cref="WebPDecodeException"/> if the data isn't a readable WebP (catch <see cref="WebPException"/>
        /// for every WebPSharp error), and <see cref="ArgumentNullException"/> for null data.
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
        /// Decodes a WebP into a new RGBA32 texture whose long edge is at most <paramref name="maxSize"/> (aspect kept,
        /// never enlarged). Scaling happens during the decode, so a huge image is never held at full size: use it
        /// for thumbnails. Animated WebPs give their first frame.
        /// </summary>
        public static Texture2D Load(byte[] data, int maxSize, bool mipChain = false, bool linear = false, bool markNonReadable = false)
        {
            return CreateTexture(DecodeForTexture(data, maxSize), mipChain, linear, markNonReadable);
        }

        /// <summary>
        /// The thread-safe half of loading: decodes (scaled so the long edge is at most <paramref name="maxSize"/>
        /// if it's above 0) to RGBA32 rows in Unity's bottom-up order. Pass the result to <see cref="CreateTexture"/>
        /// on the main thread. Throws <see cref="WebPDecodeException"/> if the data isn't a readable WebP.
        /// </summary>
        /// <example>
        /// Decoding off the main thread, uploading on it:
        /// <code>
        /// async Task&lt;Texture2D&gt; LoadWebPAsync(byte[] bytes)
        /// {
        ///     WebPImage image = WebPTexture.CanDecodeOnBackgroundThread
        ///         ? await Task.Run(() => WebPTexture.DecodeForTexture(bytes, 1024))
        ///         : WebPTexture.DecodeForTexture(bytes, 1024);
        ///     // Awaited from the main thread, this continues on the main thread (Unity's SynchronizationContext).
        ///     return WebPTexture.CreateTexture(image);
        /// }
        /// </code>
        /// </example>
        public static WebPImage DecodeForTexture(byte[] data, int maxSize = 0)
        {
            var options = new WebPDecodeOptions { FlipVertically = true };
            if (maxSize > 0)
            {
                WebPDecoder.FitWithin(WebPDecoder.GetInfo(data), maxSize, out int w, out int h);
                options.ScaledWidth = w;
                options.ScaledHeight = h;
            }
            return WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options);
        }

        /// <summary>
        /// Decodes only part of a WebP into a new RGBA32 texture: the <paramref name="width"/> x <paramref name="height"/>
        /// window at (<paramref name="x"/>, <paramref name="y"/>) in the image's own coordinates (top-left origin, as
        /// the file stores its rows - not Unity's bottom-up ones). Only the rows the window needs are decoded. Lossy
        /// images snap x and y down to even values, as libwebp does. If <paramref name="maxSize"/> is above 0 the
        /// window is then scaled so its long edge is at most that. Animated WebPs crop their first frame.
        /// Throws <see cref="ArgumentOutOfRangeException"/> if the window isn't inside the image, and
        /// <see cref="WebPDecodeException"/> if the data isn't a readable WebP.
        /// </summary>
        public static Texture2D LoadCropped(byte[] data, int x, int y, int width, int height, int maxSize = 0,
                                            bool mipChain = false, bool linear = false, bool markNonReadable = false)
        {
            return CreateTexture(DecodeCroppedForTexture(data, x, y, width, height, maxSize), mipChain, linear, markNonReadable);
        }

        /// <summary>The thread-safe half of <see cref="LoadCropped"/>, as <see cref="DecodeForTexture"/>.</summary>
        public static WebPImage DecodeCroppedForTexture(byte[] data, int x, int y, int width, int height, int maxSize = 0)
        {
            var options = new WebPDecodeOptions { FlipVertically = true, CropLeft = x, CropTop = y, CropWidth = width, CropHeight = height };
            if (maxSize > 0)
            {
                WebPDecoder.FitWithin(WebPDecoder.GetInfo(data), options, maxSize, out int w, out int h);
                options.ScaledWidth = w;
                options.ScaledHeight = h;
            }
            return WebPDecoder.Decode(data, WebPPixelFormat.Rgba32, options);
        }

        /// <summary>
        /// Uploads an image from <see cref="DecodeForTexture"/> (or any Rgba32 decode made with FlipVertically) into
        /// a new RGBA32 texture. Main thread only, as all Texture2D calls.
        /// </summary>
        public static Texture2D CreateTexture(WebPImage image, bool mipChain = false, bool linear = false, bool markNonReadable = false)
        {
            if (image == null) throw new ArgumentNullException(nameof(image));
            if (image.Format != WebPPixelFormat.Rgba32) throw new ArgumentException("Image must be Rgba32.", nameof(image));
            var texture = new Texture2D(image.Width, image.Height, TextureFormat.RGBA32, mipChain, linear);
            texture.GetPixelData<byte>(0).CopyFrom(image.Pixels);
            texture.Apply(mipChain, markNonReadable);
            return texture;
        }

        /// <summary>
        /// False in WebGL builds, which have no C# threads: Task.Run gives no parallelism there (don't count on the
        /// work running off the main thread), so call <see cref="DecodeForTexture"/> directly instead.
        /// </summary>
        public static bool CanDecodeOnBackgroundThread
        {
            get
            {
#if UNITY_WEBGL && !UNITY_EDITOR
                return false;
#else
                return true;
#endif
            }
        }

        /// <summary>True if the bytes are an animated WebP (one header read, no decode).</summary>
        public static bool IsAnimated(byte[] data) =>
            data != null && WebPDecoder.TryGetInfo(data, out WebPInfo info) && info.HasAnimation;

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
        public static bool IsWebP(byte[] data) => data != null && WebPDecoder.IsWebP(data);

        /// <summary>Copies an animation decoder's current canvas into a texture of the canvas size (RGBA32), ready to Apply.</summary>
        public static void CopyCanvasTo(this WebPAnimationDecoder decoder, Texture2D texture)
        {
            if (texture.width != decoder.CanvasWidth || texture.height != decoder.CanvasHeight || texture.format != TextureFormat.RGBA32)
                throw new ArgumentException("Texture must be RGBA32 and the size of the animation's canvas.", nameof(texture));
            if (decoder.Format != WebPPixelFormat.Rgba32)
                throw new ArgumentException("Decoder must output Rgba32.", nameof(decoder));
            decoder.CopyCanvasTo(PixelSpan(texture), flipVertically: true);
        }

        /// <summary>
        /// Encodes a readable texture to WebP, like Texture2D.EncodeToPNG. Lossy at <paramref name="quality"/> (0-100)
        /// unless <paramref name="lossless"/>. Alpha is kept. Use the options overload for full control.
        /// Lossless keeps every visible pixel exactly, but - as libwebp by default - not the colour under fully
        /// transparent pixels (it's simplified to compress better). To keep that too, pass options with Exact = true:
        /// <c>texture.EncodeToWebP(new WebPEncoderOptions { Lossless = true, Exact = true })</c>.
        /// </summary>
        public static byte[] EncodeToWebP(this Texture2D texture, float quality = 75, bool lossless = false) =>
            EncodeToWebP(texture, lossless ? WebPEncoderOptions.LosslessPreset() : new WebPEncoderOptions { Quality = quality });

        /// <summary>Encodes a readable texture to WebP with the given options (thread-safe once the pixels are read; this reads them on the calling thread).</summary>
        public static byte[] EncodeToWebP(this Texture2D texture, WebPEncoderOptions options) => EncodeToWebP(texture, options, null);

        /// <summary>
        /// As <see cref="EncodeToWebP(Texture2D, WebPEncoderOptions)"/>, adding an ICC profile, EXIF and/or XMP
        /// (as cwebp -metadata). Null options means the defaults (lossy, quality 75); null metadata adds none.
        /// </summary>
        /// <param name="progress">
        /// Told the percent done (0-100) as libwebp reports it, synchronously on the calling thread - which is the
        /// main thread here, so the screen won't redraw until the encode is done. For a progress bar, copy the pixels
        /// (texture.GetPixelData) and call <see cref="WebPEncoder.Encode(ReadOnlySpan{byte}, int, int, WebPPixelFormat, WebPEncoderOptions, WebPMetadata, int, bool, IProgress{int}, CancellationToken)"/>
        /// on a worker thread with a <see cref="Progress{T}"/> made on the main thread.
        /// </param>
        /// <param name="cancellationToken">Stops the encode and throws <see cref="OperationCanceledException"/>.</param>
        /// <exception cref="ArgumentNullException"><paramref name="texture"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="options"/> are invalid.</exception>
        /// <exception cref="WebPEncodeException">The texture is wider or taller than 16383, or the encode failed.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
        public static byte[] EncodeToWebP(this Texture2D texture, WebPEncoderOptions options, WebPMetadata metadata,
                                          IProgress<int> progress = null, CancellationToken cancellationToken = default)
        {
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            int w = texture.width, h = texture.height;
            if (texture.format == TextureFormat.RGBA32)
            {
                return WebPEncoder.Encode(PixelSpan(texture), w, h, WebPPixelFormat.Rgba32, options, metadata, 0, true, progress, cancellationToken);
            }
            if (texture.format == TextureFormat.BGRA32)
            {
                return WebPEncoder.Encode(PixelSpan(texture), w, h, WebPPixelFormat.Bgra32, options, metadata, 0, true, progress, cancellationToken);
            }
            if (texture.format == TextureFormat.RGB24)
            {
                return WebPEncoder.Encode(PixelSpan(texture), w, h, WebPPixelFormat.Rgb24, options, metadata, 0, true, progress, cancellationToken);
            }
            // Any other readable format: let Unity convert to Color32 (R, G, B, A bytes).
            Color32[] pixels = texture.GetPixels32();
            ReadOnlySpan<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan());
            return WebPEncoder.Encode(bytes, w, h, WebPPixelFormat.Rgba32, options, metadata, 0, true, progress, cancellationToken);
        }

        /// <summary>
        /// Adds a readable texture as the next frame of an animation (<see cref="WebPAnimationEncoder.AddFrame(ReadOnlySpan{byte}, WebPPixelFormat, int, WebPEncoderOptions, int, bool, CancellationToken)"/>),
        /// shown from <paramref name="timestampMs"/>. The texture must be the encoder's canvas size. Null options
        /// means lossless (libwebp's default for animations); pass e.g. <c>new WebPEncoderOptions { Quality = 75 }</c>
        /// for lossy. The pixels are read on the calling thread.
        /// <code>
        /// var enc = new WebPAnimationEncoder(w, h);
        /// enc.AddFrame(frame0, 0);
        /// enc.AddFrame(frame1, 100);
        /// File.WriteAllBytes(path, enc.Assemble(200));
        /// </code>
        /// Throws as <see cref="WebPAnimationEncoder"/>'s AddFrame; a cancelled or failed call leaves the animation as it was.
        /// </summary>
        public static void AddFrame(this WebPAnimationEncoder encoder, Texture2D texture, int timestampMs, WebPEncoderOptions options = null,
                                    CancellationToken cancellationToken = default)
        {
            if (encoder == null) throw new ArgumentNullException(nameof(encoder));
            if (texture == null) throw new ArgumentNullException(nameof(texture));
            if (texture.width != encoder.CanvasWidth || texture.height != encoder.CanvasHeight)
                throw new ArgumentException($"The texture is {texture.width}x{texture.height}; the animation is {encoder.CanvasWidth}x{encoder.CanvasHeight}.", nameof(texture));
            if (texture.format == TextureFormat.RGBA32)
            {
                encoder.AddFrame(PixelSpan(texture), WebPPixelFormat.Rgba32, timestampMs, options, 0, true, cancellationToken);
            }
            else if (texture.format == TextureFormat.BGRA32)
            {
                encoder.AddFrame(PixelSpan(texture), WebPPixelFormat.Bgra32, timestampMs, options, 0, true, cancellationToken);
            }
            else if (texture.format == TextureFormat.ARGB32)
            {
                encoder.AddFrame(PixelSpan(texture), WebPPixelFormat.Argb32, timestampMs, options, 0, true, cancellationToken);
            }
            else if (texture.format == TextureFormat.RGB24)
            {
                encoder.AddFrame(PixelSpan(texture), WebPPixelFormat.Rgb24, timestampMs, options, 0, true, cancellationToken);
            }
            else
            {
                // Any other readable format: let Unity convert to Color32 (R, G, B, A bytes).
                Color32[] pixels = texture.GetPixels32();
                ReadOnlySpan<byte> bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan());
                encoder.AddFrame(bytes, WebPPixelFormat.Rgba32, timestampMs, options, 0, true, cancellationToken);
            }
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
