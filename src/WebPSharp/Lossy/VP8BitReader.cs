// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/bit_reader_utils.c, bit_reader_utils.h and
// bit_reader_inl_utils.h (the VP8 boolean decoder), with BITS = 56 as on 64-bit targets.

using System.Runtime.CompilerServices;

namespace WebPSharp.Lossy
{
    /// <summary>VP8 boolean (arithmetic) decoder over a slice of a byte array.</summary>
    internal sealed class VP8BitReader
    {
        const int BITS = 56;

        // boolean decoder
        public ulong Value;   // current value
        public uint Range;    // current range minus 1. In [127, 254] interval.
        public int Bits;      // number of valid bits left
        // read buffer
        byte[] _buf = System.Array.Empty<byte>();
        int _pos;             // next byte to be read
        int _end;             // end of read buffer
        int _max;             // max packed-read position on buffer
        public bool Eof;      // true if input is exhausted

        /// <summary>VP8InitBitReader. Returns false if the first byte breaks the Value &lt; Range invariant.</summary>
        public bool Init(byte[] buf, int start, int size)
        {
            Range = 255 - 1;
            Value = 0;
            Bits = -8; // to load the very first 8bits
            Eof = false;
            _buf = buf;
            _pos = start;
            _end = start + size;
            _max = size >= 8 ? start + size - 8 + 1 : start;
            LoadNewBytes();
            return (Value >> Bits) <= Range;
        }

        [MethodImpl(MethodImplOptions.NoInlining)] // rare path: keep GetBit small
        void LoadNewBytes()
        {
            if (_pos < _max)
            {
                byte[] b = _buf;
                int p = _pos;
                // Big-endian 64-bit read, keeping the top 56 bits.
                ulong bits = (ulong)b[p] << 48 | (ulong)b[p + 1] << 40 | (ulong)b[p + 2] << 32 | (ulong)b[p + 3] << 24
                           | (ulong)b[p + 4] << 16 | (ulong)b[p + 5] << 8 | b[p + 6];
                _pos = p + (BITS >> 3);
                Value = bits | (Value << BITS);
                Bits += BITS;
            }
            else
            {
                LoadFinalBytes();
            }
        }

        void LoadFinalBytes()
        {
            // Only read 8bits at a time
            if (_pos < _end)
            {
                Bits += 8;
                Value = _buf[_pos++] | (Value << 8);
            }
            else if (!Eof)
            {
                Value <<= 8;
                Bits += 8;
                Eof = true;
            }
            else
            {
                Bits = 0; // This is to avoid undefined behaviour with shifts.
            }
        }

        /// <summary>
        /// Read a bit with probability 'prob'. Speed-critical. This is libwebp's VP8GetBitAlt, which gives
        /// the same results as VP8GetBit but only renormalises (via tables) when range drops to 0x7e or below.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetBit(int prob)
        {
            uint range = Range;
            if (Bits < 0) LoadNewBytes();
            int pos = Bits;
            uint split = (range * (uint)prob) >> 8;
            uint value = (uint)(Value >> pos);
            int bit;
            if (value > split)
            {
                range -= split + 1;
                Value -= (ulong)(split + 1) << pos;
                bit = 1;
            }
            else
            {
                range = split;
                bit = 0;
            }
            if (range <= 0x7e)
            {
                Bits -= kVP8Log2Range[range];
                range = kVP8NewRange[range];
            }
            Range = range;
            return bit;
        }

        /// <summary>GetBit over state held in the caller's locals (see VP8Decoder.GetCoeffs).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetBitL(VP8BitReader br, ref ulong value, ref uint range, ref int bits, int prob)
        {
            if (bits < 0) br.Refill(ref value, ref bits);
            int pos = bits;
            uint r = range;
            uint split = (r * (uint)prob) >> 8;
            uint v = (uint)(value >> pos);
            int bit;
            if (v > split)
            {
                r -= split + 1;
                value -= (ulong)(split + 1) << pos;
                bit = 1;
            }
            else
            {
                r = split;
                bit = 0;
            }
            if (r <= 0x7e)
            {
                bits -= kVP8Log2Range[r];
                r = kVP8NewRange[r];
            }
            range = r;
            return bit;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int GetSignedL(VP8BitReader br, ref ulong value, ref uint range, ref int bits, int v)
        {
            if (bits < 0) br.Refill(ref value, ref bits);
            int pos = bits;
            uint split = range >> 1;
            uint val = (uint)(value >> pos);
            int mask = (int)(split - val) >> 31; // -1 or 0
            bits -= 1;
            range = (range + (uint)mask) | 1;
            value -= (ulong)((split + 1) & (uint)mask) << pos;
            return (v ^ mask) - mask;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void Refill(ref ulong value, ref int bits)
        {
            Value = value; Bits = bits;
            LoadNewBytes();
            value = Value; bits = Bits;
        }

        static readonly byte[] kVP8Log2Range = {
            7, 6, 6, 5, 5, 5, 5, 4, 4, 4, 4, 4, 4, 4, 4, 3, 3, 3, 3, 3, 3, 3,
            3, 3, 3, 3, 3, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
            2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0 };

        // range = ((range + 1) << kVP8Log2Range[range]) - 1
        static readonly byte[] kVP8NewRange = {
            127, 127, 191, 127, 159, 191, 223, 127, 143, 159, 175, 191, 207, 223, 239,
            127, 135, 143, 151, 159, 167, 175, 183, 191, 199, 207, 215, 223, 231, 239,
            247, 127, 131, 135, 139, 143, 147, 151, 155, 159, 163, 167, 171, 175, 179,
            183, 187, 191, 195, 199, 203, 207, 211, 215, 219, 223, 227, 231, 235, 239,
            243, 247, 251, 127, 129, 131, 133, 135, 137, 139, 141, 143, 145, 147, 149,
            151, 153, 155, 157, 159, 161, 163, 165, 167, 169, 171, 173, 175, 177, 179,
            181, 183, 185, 187, 189, 191, 193, 195, 197, 199, 201, 203, 205, 207, 209,
            211, 213, 215, 217, 219, 221, 223, 225, 227, 229, 231, 233, 235, 237, 239,
            241, 243, 245, 247, 249, 251, 253, 127 };

        /// <summary>Simplified GetBit for prob = 0x80; returns v or -v.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int GetSigned(int v)
        {
            if (Bits < 0) LoadNewBytes();
            int pos = Bits;
            uint split = Range >> 1;
            uint value = (uint)(Value >> pos);
            int mask = (int)(split - value) >> 31; // -1 or 0
            Bits -= 1;
            Range += (uint)mask;
            Range |= 1;
            Value -= (ulong)((split + 1) & (uint)mask) << pos;
            return (v ^ mask) - mask;
        }

        public uint GetValue(int bits)
        {
            uint v = 0;
            while (bits-- > 0)
            {
                v |= (uint)GetBit(0x80) << bits;
            }
            return v;
        }

        public int Get() => (int)GetValue(1);

        public int GetSignedValue(int bits)
        {
            int value = (int)GetValue(bits);
            return Get() != 0 ? -value : value;
        }
    }
}
