# WebPSharp for Unity

WebP decoding in pure C# - no native plugins, so it works on every platform Unity builds for, WebGL and iOS included.

## Install

Package Manager > + > Add package from git URL:

```
https://github.com/bourbonspoon/WebPSharp.git?path=/unity/com.bourbonspoon.webpsharp
```

Or copy `Runtime/Plugins/WebPSharp.dll` into your project's Assets folder for the decoder alone.

## Use

```csharp
using WebPSharp;
using WebPSharp.Unity;

Texture2D tex = WebPTexture.Load(bytes);          // new texture
Texture2D thumb = WebPTexture.Load(bytes, 256);    // long edge at most 256, scaled while decoding
bool ok = existingTexture.LoadWebP(bytes);         // like ImageConversion.LoadImage
bool anim = WebPTexture.IsAnimated(bytes);         // one header read

// Decode off the main thread, upload on it (not on WebGL, which has no C# threads)
WebPImage image = WebPTexture.CanDecodeOnBackgroundThread
    ? await Task.Run(() => WebPTexture.DecodeForTexture(bytes, 1024))
    : WebPTexture.DecodeForTexture(bytes, 1024);
Texture2D big = WebPTexture.CreateTexture(image);  // main thread

// Animation
var anim = new WebPAnimationDecoder(bytes);
var frame = new Texture2D(anim.CanvasWidth, anim.CanvasHeight, TextureFormat.RGBA32, false);
while (anim.DecodeNextFrame())
{
    anim.CopyCanvasTo(frame);
    frame.Apply();
    // show it for anim.FrameDuration ms
}
```

Without Unity, `WebPDecoder.Decode(bytes)` gives RGBA pixels (or BGRA, ARGB, RGB, BGR).
