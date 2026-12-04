// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/bit_writer_utils.c/.h (VP8LBitWriter, 64-bit accumulator flavour).

using System;
using System.Runtime.CompilerServices;

namespace WebPSharp.Lossless
{
    /// <summary>VP8LBitWriter: bits go into bytes LSB first, at increasing addresses.</summary>
    internal sealed class VP8LBitWriter
    {
        const int WriterBytes = 4;
        const int WriterBits = 32;
        const ulong MinExtraSize = 32768;

        ulong _bits;          // bit accumulator
        int _used;            // number of bits used in accumulator
        byte[] _buf = Array.Empty<byte>();
        int _cur;             // current write position
        public bool Error;    // a memory allocation failed while writing

        public VP8LBitWriter(long expectedSize)
        {
            Resize(expectedSize);
        }

        public byte[] Buffer => _buf;
        public int Used => _used;

        /// <summary>VP8LBitWriterNumBytes.</summary>
        public long NumBytes => _cur + ((_used + 7) >> 3);

        bool Resize(long extraSize)
        {
            long maxBytes = _buf.Length;
            long currentSize = _cur;
            long sizeRequired = currentSize + extraSize;
            if (maxBytes > 0 && sizeRequired <= maxBytes) return true;
            long allocatedSize = (3 * maxBytes) >> 1;
            if (allocatedSize < sizeRequired) allocatedSize = sizeRequired;
            allocatedSize = ((allocatedSize >> 10) + 1) << 10;
            if (allocatedSize > int.MaxValue - 64) { Error = true; return false; }
            var allocated = new byte[allocatedSize];
            if (currentSize > 0) System.Buffer.BlockCopy(_buf, 0, allocated, 0, (int)currentSize);
            _buf = allocated;
            return true;
        }

        /// <summary>VP8LBitWriterClone: copies src's state into this writer.</summary>
        public bool CloneFrom(VP8LBitWriter src)
        {
            int currentSize = src._cur;
            _cur = 0;
            if (!Resize(currentSize)) return false;
            System.Buffer.BlockCopy(src._buf, 0, _buf, 0, currentSize);
            _bits = src._bits;
            _used = src._used;
            Error = src.Error;
            _cur = currentSize;
            return true;
        }

        /// <summary>The position part of a writer (libwebp copies the struct: 'bw_init = *bw').</summary>
        public struct State
        {
            public ulong Bits;
            public int Used;
            public int Cur;
            public bool Error;
        }

        public State GetState() => new State { Bits = _bits, Used = _used, Cur = _cur, Error = Error };

        /// <summary>VP8LBitWriterReset: rewinds this writer to the position saved in bwInit.</summary>
        public void Reset(in State bwInit)
        {
            _bits = bwInit.Bits;
            _used = bwInit.Used;
            _cur = bwInit.Cur;
            Error = bwInit.Error;
        }

        /// <summary>VP8LBitWriterSwap.</summary>
        public static void Swap(VP8LBitWriter a, VP8LBitWriter b)
        {
            (a._bits, b._bits) = (b._bits, a._bits);
            (a._used, b._used) = (b._used, a._used);
            (a._buf, b._buf) = (b._buf, a._buf);
            (a._cur, b._cur) = (b._cur, a._cur);
            (a.Error, b.Error) = (b.Error, a.Error);
        }

        void FlushBits()
        {
            if (_buf.Length - _cur < WriterBytes)
            {
                long extraSize = _buf.Length + (long)MinExtraSize;
                if (!Resize(extraSize))
                {
                    _cur = 0;
                    Error = true;
                    return;
                }
            }
            uint w = (uint)_bits;
            _buf[_cur] = (byte)w;
            _buf[_cur + 1] = (byte)(w >> 8);
            _buf[_cur + 2] = (byte)(w >> 16);
            _buf[_cur + 3] = (byte)(w >> 24);
            _cur += WriterBytes;
            _bits >>= WriterBits;
            _used -= WriterBits;
        }

        /// <summary>VP8LPutBits: up to 32 bits.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void PutBits(uint bits, int nBits)
        {
            if (nBits == 0) return;
            if (_used >= WriterBits) FlushBits();
            _bits |= (ulong)bits << _used;
            _used += nBits;
        }

        /// <summary>VP8LBitWriterFinish: flushes the leftover bits. The result is Buffer[0..NumBytes).</summary>
        public void Finish()
        {
            if (Resize((_used + 7) >> 3))
            {
                while (_used > 0)
                {
                    _buf[_cur++] = (byte)_bits;
                    _bits >>= 8;
                    _used -= 8;
                }
                _used = 0;
            }
        }

        /// <summary>Bytes written so far (after Finish).</summary>
        public int Position => _cur;
    }
}
