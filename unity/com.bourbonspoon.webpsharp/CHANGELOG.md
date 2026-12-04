# Changelog

## Unreleased

- Metadata: `WebPMetadata` (ICC profile, EXIF, XMP) - `Read`/`TryRead`, `Apply` (as `webpmux -set`/`-strip`), and
  `WebPEncoder.Encode(..., options, metadata)` (byte-identical to `cwebp -metadata`). Unity:
  `texture.EncodeToWebP(options, metadata)`.
- `WebPMux`: a port of libwebp's mux - read, edit and assemble chunks, images and animation frames from existing
  WebP bitstreams, byte-identical to `webpmux`. Errors throw `WebPMuxException` (`WebPMuxError`).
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
