// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/webp/encode.h (WebPPicture, WebPMemoryWriter, WebPProgressHook), the ARGB import of
// src/enc/picture_csp_enc.c (Import with use_argb = 1) and src/enc/webp_enc.c (WebPReportProgress).

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace WebPSharp.Encoder
{
    /// <summary>
    /// libwebp's WebPPicture: the encoder's input, as ARGB (UseArgb) and/or YUV(A) planes.
    /// Planes start at index 0 of their arrays; strides are in elements (ARGB: pixels, planes: bytes).
    /// </summary>
    internal sealed class WebPPicture
    {
        public int Width, Height;

        /// <summary>True when Argb is the master copy (lossless, sharp YUV); false when Y/U/V(/A) are.</summary>
        public bool UseArgb;

        /// <summary>0xAARRGGBB per pixel.</summary>
        public uint[]? Argb;
        public int ArgbStride;

        /// <summary>YUV 4:2:0. A is null unless the picture has alpha (colorspace WEBP_YUV420A).</summary>
        public byte[]? Y, U, V, A;
        public int YStride, UVStride, AStride;

        public WebPEncodeError ErrorCode;

        public bool SetError(WebPEncodeError error)
        {
            if (ErrorCode == WebPEncodeError.Ok) ErrorCode = error; // keep the first error, as libwebp
            return false;
        }

        // ---------------------------------------------------------------- progress_hook

        /// <summary>
        /// libwebp's progress_hook + user_data. The hook reports the percent to Progress (if any) and asks to abort
        /// when CancellationToken is cancelled. libwebp's "progress_hook != NULL" is <see cref="HasProgressHook"/>.
        /// </summary>
        public IProgress<int>? Progress;
        public CancellationToken CancellationToken;

        public bool HasProgressHook => Progress != null || CancellationToken.CanBeCanceled;

        bool ProgressHook(int percent)
        {
            Progress?.Report(percent);
            return !CancellationToken.IsCancellationRequested;
        }

        /// <summary>WebPReportProgress: calls the hook when the percent changes; false (UserAbort set) if it asks to abort.</summary>
        public bool ReportProgress(int percent, ref int percentStore)
        {
            if (percent != percentStore)
            {
                percentStore = percent;
                if (HasProgressHook && !ProgressHook(percent))
                {
                    return SetError(WebPEncodeError.UserAbort);  // user abort requested
                }
            }
            return true;  // ok
        }

        /// <summary>ReportProgress for the lossless encoder, which unwinds by exception: throws on abort.</summary>
        public void ReportProgressOrAbort(int percent, ref int percentStore)
        {
            if (!ReportProgress(percent, ref percentStore)) throw new WebPEncodeException(WebPEncodeError.UserAbort);
        }

        /// <summary>
        /// Not in libwebp: a cancellation check between its progress points, where they are far apart (no report, so
        /// the hook sees exactly libwebp's calls). Throws on abort, for the lossless encoder.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ThrowIfCancelled()
        {
            if (CancellationToken.IsCancellationRequested) Abort();
        }

        /// <summary>As <see cref="ThrowIfCancelled"/>, for the lossy encoder: false (UserAbort set) on abort.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool KeepGoing() => !CancellationToken.IsCancellationRequested || SetError(WebPEncodeError.UserAbort);

        void Abort()
        {
            SetError(WebPEncodeError.UserAbort);
            throw new WebPEncodeException(WebPEncodeError.UserAbort);
        }

        /// <summary>Imports caller pixels as ARGB (WebPPictureImportRGBA/BGRA/RGB/BGR with use_argb = 1).</summary>
        public static WebPPicture ImportArgb(ReadOnlySpan<byte> pixels, int width, int height, int stride, WebPPixelFormat format, bool flipVertically)
        {
            int bpp = WebPDecoder.BytesPerPixel(format);
            var pic = new WebPPicture { Width = width, Height = height, UseArgb = true, ArgbStride = width, Argb = new uint[(long)width * height] };
            uint[] argb = pic.Argb;
            for (int y = 0; y < height; y++)
            {
                ReadOnlySpan<byte> row = pixels.Slice((flipVertically ? height - 1 - y : y) * stride, width * bpp);
                int o = y * width;
                switch (format)
                {
                    case WebPPixelFormat.Rgba32:
                        for (int x = 0, i = 0; x < width; x++, i += 4) argb[o + x] = (uint)row[i + 3] << 24 | (uint)row[i] << 16 | (uint)row[i + 1] << 8 | row[i + 2];
                        break;
                    case WebPPixelFormat.Bgra32:
                        for (int x = 0, i = 0; x < width; x++, i += 4) argb[o + x] = (uint)row[i + 3] << 24 | (uint)row[i + 2] << 16 | (uint)row[i + 1] << 8 | row[i];
                        break;
                    case WebPPixelFormat.Argb32:
                        for (int x = 0, i = 0; x < width; x++, i += 4) argb[o + x] = (uint)row[i] << 24 | (uint)row[i + 1] << 16 | (uint)row[i + 2] << 8 | row[i + 3];
                        break;
                    case WebPPixelFormat.Rgb24:
                        for (int x = 0, i = 0; x < width; x++, i += 3) argb[o + x] = 0xff000000u | (uint)row[i] << 16 | (uint)row[i + 1] << 8 | row[i + 2];
                        break;
                    case WebPPixelFormat.Bgr24:
                        for (int x = 0, i = 0; x < width; x++, i += 3) argb[o + x] = 0xff000000u | (uint)row[i + 2] << 16 | (uint)row[i + 1] << 8 | row[i];
                        break;
                }
            }
            return pic;
        }
    }

    /// <summary>
    /// WebPReportProgress(pic, start + range * done / total, &amp;percent) made after every step of a loop, as libwebp's
    /// lossless encoder does per pixel or per tile, without a division per step: the percent is only worked out when
    /// it can have changed, so the hook gets exactly libwebp's calls. Does nothing without a hook.
    /// WebPSharp: the cancellation token is also checked every 1/64 of the loop, as a small range (or 0) can leave a
    /// long loop without a report - and so without a chance to stop.
    /// </summary>
    internal struct ProgressSpan
    {
        readonly WebPPicture _pic;
        readonly int _start, _range;
        readonly long _total;
        readonly long _checkStep;  // steps between token checks; long.MaxValue for none
        long _next;  // the first 'done' at which the percent can differ from the last one worked out, or the next check

        public ProgressSpan(WebPPicture pic, int start, int range, long total)
        {
            _pic = pic;
            _start = start;
            _range = range;
            _total = total;
            _checkStep = pic.CancellationToken.CanBeCanceled ? Math.Max(1, total / 64) : long.MaxValue;
            _next = pic.HasProgressHook && total > 0 ? 0 : long.MaxValue;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Report(long done, ref int percent) => done < _next || ReportSlow(done, ref percent);

        bool ReportSlow(long done, ref int percent)
        {
            long q = _range * done / _total;
            if (!_pic.ReportProgress(_start + (int)q, ref percent)) return false;  // the hook: only if the percent changed
            if (!_pic.KeepGoing()) return false;
            // range * done / total reaches q + 1 at done = ceil((q + 1) * total / range).
            long nextReport = _range <= 0 ? long.MaxValue : ((q + 1) * _total + _range - 1) / _range;
            _next = _checkStep == long.MaxValue ? nextReport : Math.Min(nextReport, done + _checkStep);
            return true;
        }

        /// <summary>Report for the lossless encoder: throws on abort.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReportOrAbort(long done, ref int percent)
        {
            if (done >= _next && !ReportSlow(done, ref percent)) throw new WebPEncodeException(WebPEncodeError.UserAbort);
        }
    }

    /// <summary>libwebp's WebPMemoryWriter: a growing byte buffer the encoders append the file to.</summary>
    internal sealed class WebPWriter
    {
        byte[] _buffer = new byte[4096];
        public int Size { get; private set; }

        public void Write(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0) return;
            long needed = (long)Size + data.Length;
            if (needed > _buffer.Length)
            {
                if (needed > int.MaxValue - 64) throw new WebPEncodeException(WebPEncodeError.FileTooBig);
                long newSize = Math.Max(needed, Math.Min((long)_buffer.Length * 2, int.MaxValue - 64));
                Array.Resize(ref _buffer, (int)newSize);
            }
            data.CopyTo(_buffer.AsSpan(Size));
            Size += data.Length;
        }

        public void Write(byte[] data, int offset, int count) => Write(new ReadOnlySpan<byte>(data, offset, count));

        public byte[] ToArray() => _buffer.AsSpan(0, Size).ToArray();
    }
}
