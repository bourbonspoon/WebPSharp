// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/utils/bit_writer_utils.c (the VP8 boolean encoder).

using System;

namespace WebPSharp.Lossy
{
    internal sealed class VP8BitWriter
    {
        int range_;    // range-1
        int value_;
        int run_;      // number of outstanding bytes of value 0xff
        int nb_bits_;  // number of pending bits
        public byte[] buf = Array.Empty<byte>();
        public int pos;
        int max_pos_;
        public bool error;

        static readonly byte[] kNorm = {  // renorm_sizes[i] = 8 - log2(i)
            7, 6, 6, 5, 5, 5, 5, 4, 4, 4, 4, 4, 4, 4, 4, 3, 3, 3, 3, 3, 3, 3,
            3, 3, 3, 3, 3, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
            2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0 };

        static readonly byte[] kNewRange = {  // range = ((range + 1) << kVP8Log2Range[range]) - 1
            127, 127, 191, 127, 159, 191, 223, 127, 143, 159, 175, 191, 207, 223, 239,
            127, 135, 143, 151, 159, 167, 175, 183, 191, 199, 207, 215, 223, 231, 239,
            247, 127, 131, 135, 139, 143, 147, 151, 155, 159, 163, 167, 171, 175, 179,
            183, 187, 191, 195, 199, 203, 207, 211, 215, 219, 223, 227, 231, 235, 239,
            243, 247, 251, 127, 129, 131, 133, 135, 137, 139, 141, 143, 145, 147, 149,
            151, 153, 155, 157, 159, 161, 163, 165, 167, 169, 171, 173, 175, 177, 179,
            181, 183, 185, 187, 189, 191, 193, 195, 197, 199, 201, 203, 205, 207, 209,
            211, 213, 215, 217, 219, 221, 223, 225, 227, 229, 231, 233, 235, 237, 239,
            241, 243, 245, 247, 249, 251, 253, 127 };

        public VP8BitWriter() { Init(0); }

        bool BitWriterResize(long extra_size)
        {
            long needed_size = (long)pos + extra_size;
            if (needed_size > int.MaxValue - 64) { error = true; return false; }
            if (needed_size <= max_pos_) return true;
            long new_size = 2L * max_pos_;
            if (new_size < needed_size) new_size = needed_size;
            if (new_size < 1024) new_size = 1024;
            if (new_size > int.MaxValue - 64) new_size = needed_size;
            byte[] new_buf = new byte[new_size];
            if (pos > 0) Buffer.BlockCopy(buf, 0, new_buf, 0, pos);
            buf = new_buf;
            max_pos_ = (int)new_size;
            return true;
        }

        void Flush()
        {
            int s = 8 + nb_bits_;
            int bits = value_ >> s;
            value_ -= bits << s;
            nb_bits_ -= 8;
            if ((bits & 0xff) != 0xff)
            {
                int p = pos;
                if (!BitWriterResize(run_ + 1)) return;
                if ((bits & 0x100) != 0)
                {  // overflow -> propagate carry over pending 0xff's
                    if (p > 0) buf[p - 1]++;
                }
                if (run_ > 0)
                {
                    byte value = (bits & 0x100) != 0 ? (byte)0x00 : (byte)0xff;
                    for (; run_ > 0; --run_) buf[p++] = value;
                }
                buf[p++] = (byte)(bits & 0xff);
                pos = p;
            }
            else
            {
                run_++;  // delay writing of bytes 0xff, pending eventual carry.
            }
        }

        public int PutBit(int bit, int prob)
        {
            int split = (range_ * prob) >> 8;
            if (bit != 0)
            {
                value_ += split + 1;
                range_ -= split + 1;
            }
            else
            {
                range_ = split;
            }
            if (range_ < 127)
            {  // emit 'shift' bits out and renormalize
                int shift = kNorm[range_];
                range_ = kNewRange[range_];
                value_ <<= shift;
                nb_bits_ += shift;
                if (nb_bits_ > 0) Flush();
            }
            return bit;
        }

        public bool PutBit(bool bit, int prob) => PutBit(bit ? 1 : 0, prob) != 0;

        public int PutBitUniform(int bit)
        {
            int split = range_ >> 1;
            if (bit != 0)
            {
                value_ += split + 1;
                range_ -= split + 1;
            }
            else
            {
                range_ = split;
            }
            if (range_ < 127)
            {
                range_ = kNewRange[range_];
                value_ <<= 1;
                nb_bits_ += 1;
                if (nb_bits_ > 0) Flush();
            }
            return bit;
        }

        public bool PutBitUniform(bool bit) => PutBitUniform(bit ? 1 : 0) != 0;

        public void PutBits(uint value, int nb_bits)
        {
            for (uint mask = 1u << (nb_bits - 1); mask != 0; mask >>= 1)
            {
                PutBitUniform((value & mask) != 0 ? 1 : 0);
            }
        }

        public void PutSignedBits(int value, int nb_bits)
        {
            if (PutBitUniform(value != 0 ? 1 : 0) == 0) return;
            if (value < 0)
            {
                PutBits((uint)(((-value) << 1) | 1), nb_bits + 1);
            }
            else
            {
                PutBits((uint)(value << 1), nb_bits + 1);
            }
        }

        public bool Init(long expected_size)
        {
            range_ = 255 - 1;
            value_ = 0;
            run_ = 0;
            nb_bits_ = -8;
            pos = 0;
            max_pos_ = 0;
            error = false;
            buf = Array.Empty<byte>();
            return expected_size > 0 ? BitWriterResize(expected_size) : true;
        }

        public byte[] Finish()
        {
            PutBits(0, 9 - nb_bits_);
            nb_bits_ = 0;  // pad with zeroes
            Flush();
            return buf;
        }

        /// <summary>VP8BitWriterPos: bit position.</summary>
        public ulong Pos => (ulong)(pos + run_) * 8 + (ulong)(8 + nb_bits_);

        public int Size => pos;

        public void WipeOut()
        {
            buf = Array.Empty<byte>();
            range_ = value_ = run_ = nb_bits_ = pos = max_pos_ = 0;
            error = false;
        }
    }
}
