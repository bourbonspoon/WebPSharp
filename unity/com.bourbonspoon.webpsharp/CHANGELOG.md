# Changelog

## Unreleased

- Scaled decoding (`WebPDecodeOptions.ScaledWidth/ScaledHeight`, `WebPDecoder.FitWithin`, `GetOutputSize`),
  bit-exact with libwebp's `dwebp -resize`.
- `WebPTexture.Load(bytes, maxSize)`, `WebPTexture.IsAnimated`, `WebPDecoder.IsWebP`.
- Off-main-thread loading: `WebPTexture.DecodeForTexture` (thread-safe) + `WebPTexture.CreateTexture` (main thread),
  and `WebPTexture.CanDecodeOnBackgroundThread` (false on WebGL).

## 0.1.0

- First release: decoding of lossy, lossless, alpha and animated WebP.
