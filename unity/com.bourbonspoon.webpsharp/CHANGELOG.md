# Changelog

## 1.0.0

The public API is now stable: breaking changes from here on mean a 2.0. Tested under IL2CPP on real devices - macOS
(Apple M5 Max) and iPadOS 26.2 (iPad Pro M1) pass every decode, animation and encode check byte for byte - and in CI on
macOS arm64 and Linux x64.

### Breaking: one exception hierarchy

- `WebPException` is now the abstract base of every WebPSharp exception. Decode errors throw the new
  `WebPDecodeException`, which has the `Status`; `WebPEncodeException` and `WebPMuxException` derive from
  `WebPException` too.
- The rule: bad data or a failed encode throws a `WebPException` subclass; bad arguments throw `ArgumentException`
  (or `ArgumentNullException`/`ArgumentOutOfRangeException`), misuse `InvalidOperationException`.
  - Decoding: a crop window outside the image, or a negative scaled size, throws `ArgumentOutOfRangeException`
    (was `WebPException` with `InvalidParam`).
  - Encoding: invalid options throw `ArgumentException`, a width or height of 0 or less
    `ArgumentOutOfRangeException` (were `WebPEncodeException` with `InvalidConfiguration`/`BadDimension`); an image
    over 16383 is still `WebPEncodeException` (`BadDimension`).
  - Animation encoding: invalid frame options throw `ArgumentException`, a decreasing timestamp (or one 2^24 ms or
    more after the last) `ArgumentOutOfRangeException`, adding after `Assemble` `InvalidOperationException` (were
    `WebPEncodeException` with `InvalidConfiguration`). `Assemble` with the end timestamp it already has returns the
    file again.
  - `WebPMux`: argument checks (an image chunk's fourcc in `GetChunk`/`SetChunk`/`DeleteChunk`, data too big for a
    chunk, a frame's Id/offsets/duration/dispose, loop count, canvas size, `GetFrame` past the last frame) throw
    `ArgumentException`/`ArgumentOutOfRangeException`; pushing a frame onto a still image throws
    `InvalidOperationException`; an unreadable bitstream is `WebPMuxException` with `BadData` (was
    `InvalidArgument`). `Create` and `Assemble` still throw `WebPMuxException`.
- Migration: `catch (WebPException e) { ... e.Status ... }` becomes `catch (WebPDecodeException e)`;
  `WebPException.Status` is now `WebPDecodeException.Status`. A plain `catch (WebPException)` now catches every
  WebPSharp error (decode, encode and mux). Code that caught `WebPEncodeException` or `WebPMuxException` for an
  invalid argument should catch `ArgumentException` (better: not pass it).

### Added

- Progress and cancellation for encoding (libwebp's progress hook): `IProgress<int> progress` and
  `CancellationToken cancellationToken` on `WebPEncoder.Encode`/`EncodeLossless`; a `CancellationToken` on
  `WebPAnimationEncoder.AddFrame` and `Assemble`. The percentages are libwebp's, value for value (`cwebp -progress`).
  Cancelling throws `OperationCanceledException`; a cancelled `AddFrame` leaves the animation as it was.
  Unity: `EncodeToWebP(options, metadata, progress, cancellationToken)`, `AddFrame(texture, ..., cancellationToken)`.
- `WebPAnimationEncoder.Assemble(endTimestampMs, metadata, cancellationToken)` and `Assemble(cancellationToken)`
  replace `Assemble(endTimestampMs)`, `Assemble(endTimestampMs, metadata)` and `Assemble()`. Calls compile unchanged,
  but code built against 0.4.0 needs rebuilding (as for the new optional parameters).
- `<exception>` docs on every public method.

### Fixed

- `WebPDecoder.TryGetInfo(data, offset, count)` could overflow on huge offset + count and throw; it returns false.

## 0.4.0

- Animation encoding: `WebPAnimationEncoder` (libwebp's WebPAnimEncoder) with `WebPAnimationEncoderOptions`
  (loop count, background colour, `MinimizeSize`, `KeyframeMin`/`KeyframeMax`, `AllowMixed`) -
  `AddFrame(pixels, format, timestampMs, options)` and `Assemble(endTimestampMs[, metadata])`, byte-identical to
  libwebp's `img2webp`. Unity: `encoder.AddFrame(texture, timestampMs, options)`.

## 0.3.0

- Metadata: `WebPMetadata` (ICC profile, EXIF, XMP) - `Read`/`TryRead`, `Apply` (as `webpmux -set`/`-strip`), and
  `WebPEncoder.Encode(..., options, metadata)` (byte-identical to `cwebp -metadata`). Unity:
  `texture.EncodeToWebP(options, metadata)`.
- `WebPMux`: a port of libwebp's mux - read, edit and assemble chunks, images and animation frames from existing
  WebP bitstreams, byte-identical to `webpmux`. Errors throw `WebPMuxException` (`WebPMuxError`).
- Cropped decoding: `WebPDecodeOptions.CropLeft/CropTop/CropWidth/CropHeight`, bit-exact with libwebp's `dwebp -crop`
  (alone or with scaling, which then applies to the cropped part). Only the rows the window needs are decoded; lossy
  images snap the corner to even, as libwebp. An animation's still decode crops its composited first frame.
  `GetOutputSize` accounts for the crop; `FitWithin(info, options, maxSize)` fits the cropped part.
  Unity: `WebPTexture.LoadCropped` / `DecodeCroppedForTexture`.
- `WebPEncoder.EncodeLossless(..., exact: true)`; docs say plainly that lossless without `Exact` doesn't keep the
  colour under fully transparent pixels (libwebp's default).

## 0.2.0

- Encoding: `WebPEncoder.Encode` / `EncodeLossless` - lossy (with alpha) and lossless, every libwebp option
  (`WebPEncoderOptions` = libwebp's WebPConfig, presets, `LosslessPreset(0-9)`), byte-identical to libwebp's cwebp.
- Unity: `texture.EncodeToWebP(quality)` / `EncodeToWebP(options)`, like EncodeToPNG.
- Scaled decoding (`WebPDecodeOptions.ScaledWidth/ScaledHeight`, `WebPDecoder.FitWithin`, `GetOutputSize`),
  bit-exact with libwebp's `dwebp -resize`.
- `WebPTexture.Load(bytes, maxSize)`, `WebPTexture.IsAnimated`, `WebPDecoder.IsWebP`.
- Off-main-thread loading: `WebPTexture.DecodeForTexture` (thread-safe) + `WebPTexture.CreateTexture` (main thread),
  and `WebPTexture.CanDecodeOnBackgroundThread` (false on WebGL).

## 0.1.0

- First release: decoding of lossy, lossless, alpha and animated WebP.
