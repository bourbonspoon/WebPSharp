# Changelog

## Unreleased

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
