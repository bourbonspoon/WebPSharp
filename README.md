# WebPSharp

A pure C# port of Google's [libwebp](https://chromium.googlesource.com/webm/libwebp) decoder. One dependency-free
DLL (netstandard2.1) with no native code, so it runs anywhere .NET does: Unity on every platform (WebGL and iOS
included, where native plugins are a chore), .NET Core 3+, .NET 5+.

- Lossy (VP8), lossless (VP8L), alpha and animation
- Bit-exact with libwebp 1.6.0: every image in Google's conformance corpus decodes to the same bytes as `dwebp`
- Memory-safe: internal buffers are managed arrays, so a malformed file throws instead of corrupting memory
- Encoding is planned

## Use

```csharp
using WebPSharp;

WebPImage image = WebPDecoder.Decode(bytes);                 // RGBA, top row first
WebPImage bgra  = WebPDecoder.Decode(bytes, WebPPixelFormat.Bgra32,
                      new WebPDecodeOptions { FlipVertically = true, PremultiplyAlpha = true });

WebPInfo info = WebPDecoder.GetInfo(bytes);                  // size, alpha, animation - no decode
WebPDecoder.DecodeInto(bytes, mySpan, WebPPixelFormat.Rgba32); // into your own buffer, no copy

var anim = new WebPAnimationDecoder(bytes);                  // animated WebP
while (anim.DecodeNextFrame())
    Show(anim.Canvas, anim.FrameDuration);
```

## Unity

Package Manager > + > Add package from git URL:

```
https://github.com/bourbonspoon/WebPSharp.git?path=/unity/com.bourbonspoon.webpsharp
```

Then `WebPTexture.Load(bytes)` or `texture.LoadWebP(bytes)`. See [the package README](unity/com.bourbonspoon.webpsharp/README.md).

## Building and testing

```sh
dotnet build -c Release
tools/make-testdata.sh /path/to/libwebp   # builds dwebp, fetches the conformance corpus, makes reference decodes
dotnet test
tools/build-unity.sh                      # refreshes the DLL in the Unity package
```

## Licence

BSD-3-Clause, as libwebp. Portions Copyright (c) 2010 Google Inc. Google's patent grant for libwebp is in
[PATENTS](PATENTS).
