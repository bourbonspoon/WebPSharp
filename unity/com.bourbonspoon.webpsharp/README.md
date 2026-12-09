# WebPSharp for Unity

WebP decoding and encoding in pure C# - no native plugins, so it works on every platform Unity builds for, WebGL and iOS included.

## Install

Package Manager > + > Add package from git URL:

```
https://github.com/bourbonspoon/WebPSharp.git?path=/unity/com.bourbonspoon.webpsharp
```

Add `#v1.0.0` (or another tag) to the end to pin a version.

Or copy `Runtime/Plugins/WebPSharp.dll` into your project's Assets folder for the core API alone (no Texture2D helpers).

## Use

```csharp
using WebPSharp;
using WebPSharp.Unity;

Texture2D tex = WebPTexture.Load(bytes);          // new texture
Texture2D thumb = WebPTexture.Load(bytes, 256);    // long edge at most 256, scaled while decoding
Texture2D part = WebPTexture.LoadCropped(bytes, 100, 50, 640, 480); // x, y (top-left origin), width, height
bool ok = existingTexture.LoadWebP(bytes);         // like ImageConversion.LoadImage
bool animated = WebPTexture.IsAnimated(bytes);     // one header read

// Decode off the main thread, upload on it (not on WebGL, which has no C# threads)
WebPImage image = WebPTexture.CanDecodeOnBackgroundThread
    ? await Task.Run(() => WebPTexture.DecodeForTexture(bytes, 1024))
    : WebPTexture.DecodeForTexture(bytes, 1024);
Texture2D big = WebPTexture.CreateTexture(image);  // main thread

// Encode (like EncodeToPNG; the texture must be readable)
byte[] lossy = tex.EncodeToWebP(80);                    // quality 0-100, alpha kept
byte[] lossless = tex.EncodeToWebP(lossless: true);    // colour under alpha=0 not kept (libwebp default)
byte[] exact = tex.EncodeToWebP(new WebPEncoderOptions { Lossless = true, Exact = true }); // every byte kept
byte[] tuned = tex.EncodeToWebP(WebPEncoderOptions.FromPreset(WebPPreset.Photo, 85));
byte[] tagged = tex.EncodeToWebP(null, new WebPMetadata { Icc = iccProfile }); // + ICC/EXIF/XMP, as cwebp -metadata

// Animation
var anim = new WebPAnimationDecoder(bytes);
var frame = new Texture2D(anim.CanvasWidth, anim.CanvasHeight, TextureFormat.RGBA32, false);
while (anim.DecodeNextFrame())
{
    anim.CopyCanvasTo(frame);
    frame.Apply();
    // show it for anim.FrameDuration ms
}

// Encode an animation from textures (each the canvas size, readable)
var enc = new WebPAnimationEncoder(width, height, new WebPAnimationEncoderOptions { LoopCount = 0 });
enc.AddFrame(frame0, 0);                                       // lossless by default
enc.AddFrame(frame1, 100, new WebPEncoderOptions { Quality = 75 }); // or lossy
byte[] movie = enc.Assemble(200);                              // the last frame lasts 100 ms
```

Errors: unreadable data, or an encode that fails, throws a `WebPException` (`WebPDecodeException`,
`WebPEncodeException` or `WebPMuxException`); bad arguments throw `ArgumentException` (a crop window outside the
image, invalid options) and misuse `InvalidOperationException`. `catch (WebPException)` catches all of the former.

Progress and cancellation: `EncodeToWebP(options, metadata, progress, cancellationToken)` and
`AddFrame(texture, timestampMs, options, cancellationToken)`. Progress is reported on the calling thread, which for
a texture is the main thread - so for a progress bar, copy the pixels (`texture.GetPixelData<byte>(0).ToArray()`)
and call `WebPEncoder.Encode(..., progress, cancellationToken)` in a `Task.Run` with a `Progress<int>` made on the
main thread. Cancelling throws `OperationCanceledException`.

Without Unity, `WebPDecoder.Decode(bytes)` gives RGBA pixels (or BGRA, ARGB, RGB, BGR) and
`WebPEncoder.Encode(pixels, width, height, format, options)` makes a .webp.
