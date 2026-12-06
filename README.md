# WebPSharp

A pure C# port of Google's [libwebp](https://chromium.googlesource.com/webm/libwebp): WebP decoding and encoding. One dependency-free
DLL (netstandard2.1) with no native code, so it runs anywhere .NET does: Unity on every platform (WebGL and iOS
included, where native plugins are a chore), .NET Core 3+, .NET 5+.

- Lossy (VP8), lossless (VP8L), alpha and animation
- Scaling and cropping while decoding (bit-exact with `dwebp -resize` / `-crop`), for thumbnails and parts of big images
- Bit-exact with libwebp 1.6.0: every image in Google's conformance corpus decodes to the same bytes as `dwebp`
- Encoding, lossy (with alpha) and lossless, with every libwebp option: byte-identical to libwebp's `cwebp`
- Animation encoding from whole frames (`WebPAnimationEncoder`, libwebp's WebPAnimEncoder): changed-area cropping,
  dispose/blend choice, keyframes, mixed lossy/lossless - byte-identical to `img2webp`
- Metadata (ICC profile, EXIF, XMP) and container editing: libwebp's mux (`WebPMux`), byte-identical to `webpmux`
  and `cwebp -metadata`
- Memory-safe: internal buffers are managed arrays, so a malformed file throws instead of corrupting memory

## Install

.NET: `dotnet add package BourbonSpoon.WebPSharp` (the namespace and DLL are `WebPSharp`). Or download
`WebPSharp.dll` from [the releases](https://github.com/bourbonspoon/WebPSharp/releases). Unity: see [below](#unity).

## Use

```csharp
using WebPSharp;

WebPImage image = WebPDecoder.Decode(bytes);                 // RGBA, top row first
WebPImage bgra  = WebPDecoder.Decode(bytes, WebPPixelFormat.Bgra32,
                      new WebPDecodeOptions { FlipVertically = true, PremultiplyAlpha = true });

WebPImage thumb = WebPDecoder.Decode(bytes, WebPPixelFormat.Rgba32,
                      new WebPDecodeOptions { ScaledWidth = 256 }); // scaled while decoding, aspect kept
WebPImage part  = WebPDecoder.Decode(bytes, WebPPixelFormat.Rgba32,
                      new WebPDecodeOptions { CropLeft = 100, CropTop = 50, CropWidth = 640, CropHeight = 480 }); // only this part is decoded

WebPInfo info = WebPDecoder.GetInfo(bytes);                  // size, alpha, animation - no decode
WebPDecoder.DecodeInto(bytes, mySpan, WebPPixelFormat.Rgba32); // into your own buffer, no copy

var anim = new WebPAnimationDecoder(bytes);                  // animated WebP
while (anim.DecodeNextFrame())
    Show(anim.Canvas, anim.FrameDuration);

byte[] webp = WebPEncoder.Encode(rgba, width, height, WebPPixelFormat.Rgba32,
                  new WebPEncoderOptions { Quality = 80 });  // lossy; libwebp defaults otherwise
byte[] lossless = WebPEncoder.EncodeLossless(rgba, width, height, WebPPixelFormat.Rgba32, level: 9);
var photo = WebPEncoderOptions.FromPreset(WebPPreset.Photo, 85); // cwebp -preset photo -q 85

var meta = new WebPMetadata { Icc = iccProfile, Exif = exif, Xmp = xmp };
byte[] tagged = WebPEncoder.Encode(rgba, width, height, WebPPixelFormat.Rgba32, options, meta); // cwebp -metadata all
WebPMetadata read = WebPMetadata.Read(tagged);               // null where a chunk is missing
byte[] stripped = WebPMetadata.Apply(tagged, new WebPMetadata { Exif = Array.Empty<byte>() }); // webpmux -strip exif

var enc = new WebPAnimationEncoder(width, height);           // animation from whole frames, as img2webp
enc.AddFrame(frame0, WebPPixelFormat.Rgba32, timestampMs: 0); // lossless unless options say otherwise
enc.AddFrame(frame1, WebPPixelFormat.Rgba32, 100, new WebPEncoderOptions { Quality = 75 });
byte[] movie = enc.Assemble(endTimestampMs: 200);            // frame1 lasts 100 ms

var mux = new WebPMux();                                     // libwebp's WebPMux: chunks, frames, canvas
mux.PushFrame(new WebPMuxFrame { Bitstream = frame1Webp, Duration = 100 });
mux.PushFrame(new WebPMuxFrame { Bitstream = frame2Webp, Duration = 100, XOffset = 16, YOffset = 8 });
mux.SetAnimationParams(new WebPMuxAnimParams(0xFFFFFFFF, loopCount: 0));
byte[] animated = mux.Assemble();                            // as webpmux -frame ... -loop 0
```

`WebPEncoderOptions` is libwebp's `WebPConfig` field for field (`Method`, `SnsStrength`, `FilterStrength`,
`AlphaQuality`, `NearLossless`, `Exact`, `UseSharpYuv`, `TargetSize`, ...), so cwebp's flags map straight across.
As in libwebp, lossless keeps every visible pixel but simplifies the colour under fully transparent ones;
set `Exact = true` (or `EncodeLossless(..., exact: true)`) to keep those too.

`WebPAnimationEncoderOptions` is libwebp's `WebPAnimEncoderOptions`: `LoopCount`, `BackgroundColor`,
`MinimizeSize` (img2webp `-min_size`), `KeyframeMin`/`KeyframeMax` (`-kmin`/`-kmax`, sanitised as libwebp) and
`AllowMixed` (`-mixed`). Each frame is the whole canvas; the encoder crops it to what changed, merges repeated
frames, and picks the smaller dispose/blend method. Timestamps must not decrease. `Assemble(endTimestampMs, metadata)`
adds ICC/EXIF/XMP.

### Errors

One rule throughout: bad data, or an encode that fails, throws a `WebPException` - `WebPDecodeException` (with a
`WebPStatus`) when a file can't be read, `WebPEncodeException` (`WebPEncodeError`) when an image can't be encoded,
`WebPMuxException` (`WebPMuxError`) when a container can't be read or written. Bad arguments or misuse throw .NET's
own: `ArgumentException` and its subclasses (an invalid option, a crop window outside the image, a decreasing
timestamp), `InvalidOperationException` (adding a frame after `Assemble`). So `catch (WebPException)` catches every
"this file/image won't go" failure and nothing that is a bug in the calling code. The `Try...` methods
(`WebPDecoder.TryGetInfo`, `WebPMetadata.TryRead`, `WebPMux.TryCreate`) never throw for bad data.

### Progress and cancellation

Every encode takes an optional `IProgress<int>` and `CancellationToken` (libwebp's progress hook):

```csharp
byte[] webp = WebPEncoder.EncodeLossless(rgba, width, height, WebPPixelFormat.Rgba32, level: 9,
                  progress: new Progress<int>(p => bar.Value = p), cancellationToken: token);
```

The percentages are libwebp's own, value for value (as `cwebp -progress` prints them): uneven steps, never down,
ending at 100. `Report` is called synchronously on the encoding thread - `Progress<T>` passes it on to the thread
it was made on. Cancelling throws `OperationCanceledException` within a few tens of milliseconds, even mid-way
through a big lossless encode, and leaves nothing behind. `WebPAnimationEncoder.AddFrame` and `Assemble` take a
token too (a cancelled `AddFrame` leaves the animation as it was). Neither changes the output.

## Unity

Package Manager > + > Add package from git URL:

```
https://github.com/bourbonspoon/WebPSharp.git?path=/unity/com.bourbonspoon.webpsharp
```

Then `WebPTexture.Load(bytes)` (or `Load(bytes, maxSize)` for a thumbnail) or `texture.LoadWebP(bytes)`;
`WebPTexture.DecodeForTexture` + `CreateTexture` split the decode (any thread) from the upload (main thread). See [the package README](https://github.com/bourbonspoon/WebPSharp/blob/main/unity/com.bourbonspoon.webpsharp/README.md).

## Building and testing

```sh
dotnet build -c Release
tools/make-testdata.sh /path/to/libwebp   # builds dwebp/cwebp, fetches the conformance corpus, makes references
dotnet test
tools/build-unity.sh                      # refreshes the DLL in the Unity package
```

## Licence

BSD-3-Clause, as libwebp. Portions Copyright (c) 2010 Google Inc. Google's patent grant for libwebp is in
[PATENTS](https://github.com/bourbonspoon/WebPSharp/blob/main/PATENTS).
