// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/bit_reader_utils.c, bit_reader_utils.h (the VP8L part).

using System.Runtime.CompilerServices;

namespace WebPSharp.Lossless
{
    /// <summary>
    /// The lossless bit reader: a 64-bit window over a byte buffer, read LSB first.
    /// Pos and Len are absolute indices into Buf. Hot loops copy Val/BitPos into locals
    /// and use the static *Fast helpers, as libwebp does.
    /// </summary>
    internal sealed class VP8LBitReader
    {
        public const int MaxNumBitRead = 24;  // VP8L_MAX_NUM_BIT_READ
        public const int LBits = 64;          // VP8L_LBITS
        public const int WBits = 32;          // VP8L_WBITS
        const int Log8WBits = 4;              // VP8L_LOG8_WBITS

        static readonly uint[] kBitMask =
        {
            0, 0x000001, 0x000003, 0x000007, 0x00000f, 0x00001f, 0x00003f,
            0x00007f, 0x0000ff, 0x0001ff, 0x0003ff, 0x0007ff, 0x000fff, 0x001fff,
            0x003fff, 0x007fff, 0x00ffff, 0x01ffff, 0x03ffff, 0x07ffff, 0x0fffff,
            0x1fffff, 0x3fffff, 0x7fffff, 0xffffff,
        };

        public ulong Val;     // pre-fetched bits
        public byte[] Buf = System.Array.Empty<byte>();
        public int Len;       // end of the buffer (absolute index)
        public int Pos;       // next byte to load (absolute index)
        public int BitPos;    // current bit-reading position in Val
        public bool Eos;      // a bit was read past the end of the buffer

        /// <summary>VP8LInitBitReader over buf[offset..offset+length).</summary>
        public void Init(byte[] buf, int offset, int length)
        {
            Buf = buf;
            Len = offset + length;
            BitPos = 0;
            Eos = false;
            ulong value = 0;
            int n = length > 8 ? 8 : length;
            for (int i = 0; i < n; ++i) value |= (ulong)buf[offset + i] << (8 * i);
            Val = value;
            Pos = offset + n;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint PrefetchBitsFast(ulong val, int bitPos) => (uint)(val >> (bitPos & (LBits - 1)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public uint PrefetchBits() => (uint)(Val >> (BitPos & (LBits - 1)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsEndOfStreamFast(int bitPos) => Eos || (bitPos > LBits && Pos == Len);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsEndOfStream() => Eos || (BitPos > LBits && Pos == Len);

        void SetEndOfStream()
        {
            Eos = true;
            BitPos = 0; // to avoid undefined behaviour with shifts
        }

        // If not at EOS, reload up to LBits byte-by-byte.
        void ShiftBytes()
        {
            while (BitPos >= 8 && Pos < Len)
            {
                Val >>= 8;
                Val |= (ulong)Buf[Pos] << (LBits - 8);
                ++Pos;
                BitPos -= 8;
            }
            if (IsEndOfStream()) SetEndOfStream();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint LoadLE32(byte[] b, int p) => (uint)(b[p] | b[p + 1] << 8 | b[p + 2] << 16 | b[p + 3] << 24);

        public void DoFillBitWindow()
        {
            if (Pos + 8 < Len)
            {
                Val >>= WBits;
                BitPos -= WBits;
                Val |= (ulong)LoadLE32(Buf, Pos) << (LBits - WBits);
                Pos += Log8WBits;
                return;
            }
            ShiftBytes(); // slow path
        }

        /// <summary>VP8LFillBitWindowFast: refills the caller's local copy of Val/BitPos.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void FillBitWindowFast(ref ulong val, ref int bitPos)
        {
            if (bitPos >= WBits)
            {
                int pos = Pos;
                if (pos + 8 < Len)
                {
                    val = (val >> WBits) | ((ulong)LoadLE32(Buf, pos) << (LBits - WBits));
                    bitPos -= WBits;
                    Pos = pos + Log8WBits;
                    return;
                }
                Val = val;
                BitPos = bitPos;
                DoFillBitWindow();
                val = Val;
                bitPos = BitPos;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void FillBitWindow()
        {
            if (BitPos >= WBits) FillBitWindowFast(ref Val, ref BitPos);
        }

        /// <summary>Reads n_bits (0..24). Flags Eos if the read crosses the end of the buffer.</summary>
        public uint ReadBits(int nBits)
        {
            if (!Eos && nBits <= MaxNumBitRead)
            {
                uint val = PrefetchBits() & kBitMask[nBits];
                BitPos += nBits;
                ShiftBytes();
                return val;
            }
            SetEndOfStream();
            return 0;
        }
    }
}
