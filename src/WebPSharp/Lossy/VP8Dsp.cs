// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dsp/dec.c (portable C versions) and src/dsp/dsp.h.
// C pointers become (array, offset) pairs; blocks use the BPS stride.

using System.Runtime.CompilerServices;
using static WebPSharp.Lossy.VP8Tables;

namespace WebPSharp.Lossy
{
    internal static class VP8Dsp
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte Clip8b(int v) => (v & ~0xff) == 0 ? (byte)v : v < 0 ? (byte)0 : (byte)255;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Mul1(int a) => (((int)((uint)a * 20091u)) >> 16) + a;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Mul2(int a) => ((int)((uint)a * 35468u)) >> 16;

        // The filters' table lookups (VP8kabs0, VP8kclip1, VP8ksclip1/2 from dec_clip_tables.c) done as
        // arithmetic: same values over the same domains, without the memory loads and bounds checks.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Abs0(int v) { int m = v >> 31; return (v ^ m) - m; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte Clip1(int v) => (uint)v <= 255 ? (byte)v : v < 0 ? (byte)0 : (byte)255;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int SClip1(int v) => v < -128 ? -128 : v > 127 ? 127 : v;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int SClip2(int v) => v < -16 ? -16 : v > 15 ? 15 : v;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(byte[] dst, int off, int v) => dst[off] = Clip8b(dst[off] + (v >> 3));

        //------------------------------------------------------------------------------
        // Transforms (Paragraph 14.4)

        public static void TransformOne(short[] input, int inOff, byte[] dst, int dstOff)
        {
            // C[4 * 4] on the stack.
            int c0, c1, c2, c3, c4, c5, c6, c7, c8, c9, c10, c11, c12, c13, c14, c15;
            {
                int i = inOff;
                // vertical pass, one column at a time -> tmp[4*k .. 4*k+3]
                int a = input[i] + input[i + 8], b = input[i] - input[i + 8];
                int c = Mul2(input[i + 4]) - Mul1(input[i + 12]);
                int d = Mul1(input[i + 4]) + Mul2(input[i + 12]);
                c0 = a + d; c1 = b + c; c2 = b - c; c3 = a - d;
                i++;
                a = input[i] + input[i + 8]; b = input[i] - input[i + 8];
                c = Mul2(input[i + 4]) - Mul1(input[i + 12]);
                d = Mul1(input[i + 4]) + Mul2(input[i + 12]);
                c4 = a + d; c5 = b + c; c6 = b - c; c7 = a - d;
                i++;
                a = input[i] + input[i + 8]; b = input[i] - input[i + 8];
                c = Mul2(input[i + 4]) - Mul1(input[i + 12]);
                d = Mul1(input[i + 4]) + Mul2(input[i + 12]);
                c8 = a + d; c9 = b + c; c10 = b - c; c11 = a - d;
                i++;
                a = input[i] + input[i + 8]; b = input[i] - input[i + 8];
                c = Mul2(input[i + 4]) - Mul1(input[i + 12]);
                d = Mul1(input[i + 4]) + Mul2(input[i + 12]);
                c12 = a + d; c13 = b + c; c14 = b - c; c15 = a - d;
            }
            // horizontal pass: row r uses tmp[r], tmp[r+4], tmp[r+8], tmp[r+12]
            HPass(c0, c4, c8, c12, dst, dstOff);
            HPass(c1, c5, c9, c13, dst, dstOff + BPS);
            HPass(c2, c6, c10, c14, dst, dstOff + 2 * BPS);
            HPass(c3, c7, c11, c15, dst, dstOff + 3 * BPS);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void HPass(int t0, int t4, int t8, int t12, byte[] dst, int o)
        {
            int dc = t0 + 4;
            int a = dc + t8;
            int b = dc - t8;
            int c = Mul2(t4) - Mul1(t12);
            int d = Mul1(t4) + Mul2(t12);
            Store(dst, o + 0, a + d);
            Store(dst, o + 1, b + c);
            Store(dst, o + 2, b - c);
            Store(dst, o + 3, a - d);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store2(byte[] dst, int o, int dc, int d, int c)
        {
            Store(dst, o + 0, dc + d);
            Store(dst, o + 1, dc + c);
            Store(dst, o + 2, dc - c);
            Store(dst, o + 3, dc - d);
        }

        // Simplified transform when only in[0], in[1] and in[4] are non-zero
        public static void TransformAC3(short[] input, int inOff, byte[] dst, int dstOff)
        {
            int a = input[inOff] + 4;
            int c4 = Mul2(input[inOff + 4]);
            int d4 = Mul1(input[inOff + 4]);
            int c1 = Mul2(input[inOff + 1]);
            int d1 = Mul1(input[inOff + 1]);
            Store2(dst, dstOff + 0 * BPS, a + d4, d1, c1);
            Store2(dst, dstOff + 1 * BPS, a + c4, d1, c1);
            Store2(dst, dstOff + 2 * BPS, a - c4, d1, c1);
            Store2(dst, dstOff + 3 * BPS, a - d4, d1, c1);
        }

        public static void TransformTwo(short[] input, int inOff, byte[] dst, int dstOff, bool doTwo)
        {
            TransformOne(input, inOff, dst, dstOff);
            if (doTwo) TransformOne(input, inOff + 16, dst, dstOff + 4);
        }

        public static void TransformUV(short[] input, int inOff, byte[] dst, int dstOff)
        {
            TransformTwo(input, inOff + 0 * 16, dst, dstOff, true);
            TransformTwo(input, inOff + 2 * 16, dst, dstOff + 4 * BPS, true);
        }

        public static void TransformDC(short[] input, int inOff, byte[] dst, int dstOff)
        {
            int DC = input[inOff] + 4;
            for (int j = 0; j < 4; ++j)
            {
                int o = dstOff + j * BPS;
                Store(dst, o, DC); Store(dst, o + 1, DC); Store(dst, o + 2, DC); Store(dst, o + 3, DC);
            }
        }

        public static void TransformDCUV(short[] input, int inOff, byte[] dst, int dstOff)
        {
            if (input[inOff + 0 * 16] != 0) TransformDC(input, inOff + 0 * 16, dst, dstOff);
            if (input[inOff + 1 * 16] != 0) TransformDC(input, inOff + 1 * 16, dst, dstOff + 4);
            if (input[inOff + 2 * 16] != 0) TransformDC(input, inOff + 2 * 16, dst, dstOff + 4 * BPS);
            if (input[inOff + 3 * 16] != 0) TransformDC(input, inOff + 3 * 16, dst, dstOff + 4 * BPS + 4);
        }

        // Paragraph 14.3
        public static void TransformWHT(short[] input, short[] output, int outOff)
        {
            System.Span<int> tmp = stackalloc int[16];
            for (int i = 0; i < 4; ++i)
            {
                int a0 = input[0 + i] + input[12 + i];
                int a1 = input[4 + i] + input[8 + i];
                int a2 = input[4 + i] - input[8 + i];
                int a3 = input[0 + i] - input[12 + i];
                tmp[0 + i] = a0 + a1;
                tmp[8 + i] = a0 - a1;
                tmp[4 + i] = a3 + a2;
                tmp[12 + i] = a3 - a2;
            }
            int o = outOff;
            for (int i = 0; i < 4; ++i)
            {
                int dc = tmp[0 + i * 4] + 3; // w/ rounder
                int a0 = dc + tmp[3 + i * 4];
                int a1 = tmp[1 + i * 4] + tmp[2 + i * 4];
                int a2 = tmp[1 + i * 4] - tmp[2 + i * 4];
                int a3 = dc - tmp[3 + i * 4];
                output[o + 0] = (short)((a0 + a1) >> 3);
                output[o + 16] = (short)((a3 + a2) >> 3);
                output[o + 32] = (short)((a0 - a1) >> 3);
                output[o + 48] = (short)((a3 - a2) >> 3);
                o += 64;
            }
        }

        //------------------------------------------------------------------------------
        // Intra predictions

        static void TrueMotion(byte[] dst, int o, int size)
        {
            int top = o - BPS;
            int clip0 = Clip1Zero - dst[top - 1];
            byte[] clip1 = VP8Tables.clip1;
            for (int y = 0; y < size; ++y)
            {
                int clip = clip0 + dst[o - 1];
                for (int x = 0; x < size; ++x)
                {
                    dst[o + x] = clip1[clip + dst[top + x]];
                }
                o += BPS;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Fill(byte[] dst, int o, int len, byte v)
        {
            for (int i = 0; i < len; i++) dst[o + i] = v;
        }

        // 16x16

        static void VE16(byte[] dst, int o)
        {
            for (int j = 0; j < 16; ++j) System.Buffer.BlockCopy(dst, o - BPS, dst, o + j * BPS, 16);
        }

        static void HE16(byte[] dst, int o)
        {
            for (int j = 16; j > 0; --j)
            {
                Fill(dst, o, 16, dst[o - 1]);
                o += BPS;
            }
        }

        static void Put16(int v, byte[] dst, int o)
        {
            for (int j = 0; j < 16; ++j) Fill(dst, o + j * BPS, 16, (byte)v);
        }

        static void DC16(byte[] dst, int o)
        {
            int DC = 16;
            for (int j = 0; j < 16; ++j) DC += dst[o - 1 + j * BPS] + dst[o + j - BPS];
            Put16(DC >> 5, dst, o);
        }

        static void DC16NoTop(byte[] dst, int o)
        {
            int DC = 8;
            for (int j = 0; j < 16; ++j) DC += dst[o - 1 + j * BPS];
            Put16(DC >> 4, dst, o);
        }

        static void DC16NoLeft(byte[] dst, int o)
        {
            int DC = 8;
            for (int i = 0; i < 16; ++i) DC += dst[o + i - BPS];
            Put16(DC >> 4, dst, o);
        }

        public static void PredLuma16(int mode, byte[] dst, int o)
        {
            switch (mode)
            {
                case 0: DC16(dst, o); break;
                case 1: TrueMotion(dst, o, 16); break;
                case 2: VE16(dst, o); break;
                case 3: HE16(dst, o); break;
                case 4: DC16NoTop(dst, o); break;
                case 5: DC16NoLeft(dst, o); break;
                default: Put16(0x80, dst, o); break; // DC16NoTopLeft
            }
        }

        // 4x4

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte AVG3(int a, int b, int c) => (byte)((a + 2 * b + c + 2) >> 2);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte AVG2(int a, int b) => (byte)((a + b + 1) >> 1);

        static void VE4(byte[] d, int o)
        {
            int top = o - BPS;
            byte v0 = AVG3(d[top - 1], d[top], d[top + 1]);
            byte v1 = AVG3(d[top], d[top + 1], d[top + 2]);
            byte v2 = AVG3(d[top + 1], d[top + 2], d[top + 3]);
            byte v3 = AVG3(d[top + 2], d[top + 3], d[top + 4]);
            for (int i = 0; i < 4; ++i)
            {
                int r = o + i * BPS;
                d[r] = v0; d[r + 1] = v1; d[r + 2] = v2; d[r + 3] = v3;
            }
        }

        static void HE4(byte[] d, int o)
        {
            int A = d[o - 1 - BPS];
            int B = d[o - 1];
            int C = d[o - 1 + BPS];
            int D = d[o - 1 + 2 * BPS];
            int E = d[o - 1 + 3 * BPS];
            Fill(d, o + 0 * BPS, 4, AVG3(A, B, C));
            Fill(d, o + 1 * BPS, 4, AVG3(B, C, D));
            Fill(d, o + 2 * BPS, 4, AVG3(C, D, E));
            Fill(d, o + 3 * BPS, 4, AVG3(D, E, E));
        }

        static void DC4(byte[] d, int o)
        {
            uint dc = 4;
            for (int i = 0; i < 4; ++i) dc += (uint)(d[o + i - BPS] + d[o - 1 + i * BPS]);
            dc >>= 3;
            for (int i = 0; i < 4; ++i) Fill(d, o + i * BPS, 4, (byte)dc);
        }

        static void RD4(byte[] d, int o)
        {
            int I = d[o - 1 + 0 * BPS];
            int J = d[o - 1 + 1 * BPS];
            int K = d[o - 1 + 2 * BPS];
            int L = d[o - 1 + 3 * BPS];
            int X = d[o - 1 - BPS];
            int A = d[o + 0 - BPS];
            int B = d[o + 1 - BPS];
            int C = d[o + 2 - BPS];
            int D = d[o + 3 - BPS];
            d[o + 0 + 3 * BPS] = AVG3(J, K, L);
            d[o + 1 + 3 * BPS] = d[o + 0 + 2 * BPS] = AVG3(I, J, K);
            d[o + 2 + 3 * BPS] = d[o + 1 + 2 * BPS] = d[o + 0 + 1 * BPS] = AVG3(X, I, J);
            d[o + 3 + 3 * BPS] = d[o + 2 + 2 * BPS] = d[o + 1 + 1 * BPS] = d[o + 0 + 0 * BPS] = AVG3(A, X, I);
            d[o + 3 + 2 * BPS] = d[o + 2 + 1 * BPS] = d[o + 1 + 0 * BPS] = AVG3(B, A, X);
            d[o + 3 + 1 * BPS] = d[o + 2 + 0 * BPS] = AVG3(C, B, A);
            d[o + 3 + 0 * BPS] = AVG3(D, C, B);
        }

        static void LD4(byte[] d, int o)
        {
            int A = d[o + 0 - BPS];
            int B = d[o + 1 - BPS];
            int C = d[o + 2 - BPS];
            int D = d[o + 3 - BPS];
            int E = d[o + 4 - BPS];
            int F = d[o + 5 - BPS];
            int G = d[o + 6 - BPS];
            int H = d[o + 7 - BPS];
            d[o + 0 + 0 * BPS] = AVG3(A, B, C);
            d[o + 1 + 0 * BPS] = d[o + 0 + 1 * BPS] = AVG3(B, C, D);
            d[o + 2 + 0 * BPS] = d[o + 1 + 1 * BPS] = d[o + 0 + 2 * BPS] = AVG3(C, D, E);
            d[o + 3 + 0 * BPS] = d[o + 2 + 1 * BPS] = d[o + 1 + 2 * BPS] = d[o + 0 + 3 * BPS] = AVG3(D, E, F);
            d[o + 3 + 1 * BPS] = d[o + 2 + 2 * BPS] = d[o + 1 + 3 * BPS] = AVG3(E, F, G);
            d[o + 3 + 2 * BPS] = d[o + 2 + 3 * BPS] = AVG3(F, G, H);
            d[o + 3 + 3 * BPS] = AVG3(G, H, H);
        }

        static void VR4(byte[] d, int o)
        {
            int I = d[o - 1 + 0 * BPS];
            int J = d[o - 1 + 1 * BPS];
            int K = d[o - 1 + 2 * BPS];
            int X = d[o - 1 - BPS];
            int A = d[o + 0 - BPS];
            int B = d[o + 1 - BPS];
            int C = d[o + 2 - BPS];
            int D = d[o + 3 - BPS];
            d[o + 0 + 0 * BPS] = d[o + 1 + 2 * BPS] = AVG2(X, A);
            d[o + 1 + 0 * BPS] = d[o + 2 + 2 * BPS] = AVG2(A, B);
            d[o + 2 + 0 * BPS] = d[o + 3 + 2 * BPS] = AVG2(B, C);
            d[o + 3 + 0 * BPS] = AVG2(C, D);
            d[o + 0 + 3 * BPS] = AVG3(K, J, I);
            d[o + 0 + 2 * BPS] = AVG3(J, I, X);
            d[o + 0 + 1 * BPS] = d[o + 1 + 3 * BPS] = AVG3(I, X, A);
            d[o + 1 + 1 * BPS] = d[o + 2 + 3 * BPS] = AVG3(X, A, B);
            d[o + 2 + 1 * BPS] = d[o + 3 + 3 * BPS] = AVG3(A, B, C);
            d[o + 3 + 1 * BPS] = AVG3(B, C, D);
        }

        static void VL4(byte[] d, int o)
        {
            int A = d[o + 0 - BPS];
            int B = d[o + 1 - BPS];
            int C = d[o + 2 - BPS];
            int D = d[o + 3 - BPS];
            int E = d[o + 4 - BPS];
            int F = d[o + 5 - BPS];
            int G = d[o + 6 - BPS];
            int H = d[o + 7 - BPS];
            d[o + 0 + 0 * BPS] = AVG2(A, B);
            d[o + 1 + 0 * BPS] = d[o + 0 + 2 * BPS] = AVG2(B, C);
            d[o + 2 + 0 * BPS] = d[o + 1 + 2 * BPS] = AVG2(C, D);
            d[o + 3 + 0 * BPS] = d[o + 2 + 2 * BPS] = AVG2(D, E);
            d[o + 0 + 1 * BPS] = AVG3(A, B, C);
            d[o + 1 + 1 * BPS] = d[o + 0 + 3 * BPS] = AVG3(B, C, D);
            d[o + 2 + 1 * BPS] = d[o + 1 + 3 * BPS] = AVG3(C, D, E);
            d[o + 3 + 1 * BPS] = d[o + 2 + 3 * BPS] = AVG3(D, E, F);
            d[o + 3 + 2 * BPS] = AVG3(E, F, G);
            d[o + 3 + 3 * BPS] = AVG3(F, G, H);
        }

        static void HU4(byte[] d, int o)
        {
            int I = d[o - 1 + 0 * BPS];
            int J = d[o - 1 + 1 * BPS];
            int K = d[o - 1 + 2 * BPS];
            int L = d[o - 1 + 3 * BPS];
            d[o + 0 + 0 * BPS] = AVG2(I, J);
            d[o + 2 + 0 * BPS] = d[o + 0 + 1 * BPS] = AVG2(J, K);
            d[o + 2 + 1 * BPS] = d[o + 0 + 2 * BPS] = AVG2(K, L);
            d[o + 1 + 0 * BPS] = AVG3(I, J, K);
            d[o + 3 + 0 * BPS] = d[o + 1 + 1 * BPS] = AVG3(J, K, L);
            d[o + 3 + 1 * BPS] = d[o + 1 + 2 * BPS] = AVG3(K, L, L);
            d[o + 3 + 2 * BPS] = d[o + 2 + 2 * BPS] = d[o + 0 + 3 * BPS] = d[o + 1 + 3 * BPS] =
                d[o + 2 + 3 * BPS] = d[o + 3 + 3 * BPS] = (byte)L;
        }

        static void HD4(byte[] d, int o)
        {
            int I = d[o - 1 + 0 * BPS];
            int J = d[o - 1 + 1 * BPS];
            int K = d[o - 1 + 2 * BPS];
            int L = d[o - 1 + 3 * BPS];
            int X = d[o - 1 - BPS];
            int A = d[o + 0 - BPS];
            int B = d[o + 1 - BPS];
            int C = d[o + 2 - BPS];
            d[o + 0 + 0 * BPS] = d[o + 2 + 1 * BPS] = AVG2(I, X);
            d[o + 0 + 1 * BPS] = d[o + 2 + 2 * BPS] = AVG2(J, I);
            d[o + 0 + 2 * BPS] = d[o + 2 + 3 * BPS] = AVG2(K, J);
            d[o + 0 + 3 * BPS] = AVG2(L, K);
            d[o + 3 + 0 * BPS] = AVG3(A, B, C);
            d[o + 2 + 0 * BPS] = AVG3(X, A, B);
            d[o + 1 + 0 * BPS] = d[o + 3 + 1 * BPS] = AVG3(I, X, A);
            d[o + 1 + 1 * BPS] = d[o + 3 + 2 * BPS] = AVG3(J, I, X);
            d[o + 1 + 2 * BPS] = d[o + 3 + 3 * BPS] = AVG3(K, J, I);
            d[o + 1 + 3 * BPS] = AVG3(L, K, J);
        }

        public static void PredLuma4(int mode, byte[] dst, int o)
        {
            switch (mode)
            {
                case 0: DC4(dst, o); break;
                case 1: TrueMotion(dst, o, 4); break;
                case 2: VE4(dst, o); break;
                case 3: HE4(dst, o); break;
                case 4: RD4(dst, o); break;
                case 5: VR4(dst, o); break;
                case 6: LD4(dst, o); break;
                case 7: VL4(dst, o); break;
                case 8: HD4(dst, o); break;
                default: HU4(dst, o); break;
            }
        }

        // Chroma

        static void Put8x8uv(byte value, byte[] dst, int o)
        {
            for (int j = 0; j < 8; ++j) Fill(dst, o + j * BPS, 8, value);
        }

        public static void PredChroma8(int mode, byte[] dst, int o)
        {
            switch (mode)
            {
                case 0: // DC8uv
                {
                    int dc0 = 8;
                    for (int i = 0; i < 8; ++i) dc0 += dst[o + i - BPS] + dst[o - 1 + i * BPS];
                    Put8x8uv((byte)(dc0 >> 4), dst, o);
                    break;
                }
                case 1: TrueMotion(dst, o, 8); break;
                case 2: // VE8uv
                    for (int j = 0; j < 8; ++j) System.Buffer.BlockCopy(dst, o - BPS, dst, o + j * BPS, 8);
                    break;
                case 3: // HE8uv
                    for (int j = 0; j < 8; ++j) Fill(dst, o + j * BPS, 8, dst[o + j * BPS - 1]);
                    break;
                case 4: // DC8uvNoTop
                {
                    int dc0 = 4;
                    for (int i = 0; i < 8; ++i) dc0 += dst[o - 1 + i * BPS];
                    Put8x8uv((byte)(dc0 >> 3), dst, o);
                    break;
                }
                case 5: // DC8uvNoLeft
                {
                    int dc0 = 4;
                    for (int i = 0; i < 8; ++i) dc0 += dst[o + i - BPS];
                    Put8x8uv((byte)(dc0 >> 3), dst, o);
                    break;
                }
                default: Put8x8uv(0x80, dst, o); break; // DC8uvNoTopLeft
            }
        }

        //------------------------------------------------------------------------------
        // Edge filtering functions

        // 4 pixels in, 2 pixels out
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void DoFilter2(byte[] p, int o, int step)
        {
            int p1 = p[o - 2 * step], p0 = p[o - step], q0 = p[o], q1 = p[o + step];
            int a = 3 * (q0 - p0) + SClip1(p1 - q1); // in [-893,892]
            int a1 = SClip2(((a + 4) >> 3));         // in [-16,15]
            int a2 = SClip2(((a + 3) >> 3));
            p[o - step] = Clip1(p0 + a2);
            p[o] = Clip1(q0 - a1);
        }

        // 4 pixels in, 4 pixels out
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void DoFilter4(byte[] p, int o, int step)
        {
            int p1 = p[o - 2 * step], p0 = p[o - step], q0 = p[o], q1 = p[o + step];
            int a = 3 * (q0 - p0);
            int a1 = SClip2(((a + 4) >> 3));
            int a2 = SClip2(((a + 3) >> 3));
            int a3 = (a1 + 1) >> 1;
            p[o - 2 * step] = Clip1(p1 + a3);
            p[o - step] = Clip1(p0 + a2);
            p[o] = Clip1(q0 - a1);
            p[o + step] = Clip1(q1 - a3);
        }

        // 6 pixels in, 6 pixels out
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void DoFilter6(byte[] p, int o, int step)
        {
            int p2 = p[o - 3 * step], p1 = p[o - 2 * step], p0 = p[o - step];
            int q0 = p[o], q1 = p[o + step], q2 = p[o + 2 * step];
            int a = SClip1(3 * (q0 - p0) + SClip1(p1 - q1));
            // a is in [-128,127], a1 in [-27,27], a2 in [-18,18] and a3 in [-9,9]
            int a1 = (27 * a + 63) >> 7;
            int a2 = (18 * a + 63) >> 7;
            int a3 = (9 * a + 63) >> 7;
            p[o - 3 * step] = Clip1(p2 + a3);
            p[o - 2 * step] = Clip1(p1 + a2);
            p[o - step] = Clip1(p0 + a1);
            p[o] = Clip1(q0 - a1);
            p[o + step] = Clip1(q1 - a2);
            p[o + 2 * step] = Clip1(q2 - a3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool Hev(byte[] p, int o, int step, int thresh)
        {
            int p1 = p[o - 2 * step], p0 = p[o - step], q0 = p[o], q1 = p[o + step];
            return Abs0(p1 - p0) > thresh || Abs0(q1 - q0) > thresh;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool NeedsFilter(byte[] p, int o, int step, int t)
        {
            int p1 = p[o - 2 * step], p0 = p[o - step], q0 = p[o], q1 = p[o + step];
            return (4 * Abs0(p0 - q0) + Abs0(p1 - q1)) <= t;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool NeedsFilter2(byte[] p, int o, int step, int t, int it)
        {
            int p3 = p[o - 4 * step], p2 = p[o - 3 * step], p1 = p[o - 2 * step];
            int p0 = p[o - step], q0 = p[o];
            int q1 = p[o + step], q2 = p[o + 2 * step], q3 = p[o + 3 * step];
            if ((4 * Abs0(p0 - q0) + Abs0(p1 - q1)) > t) return false;
            return Abs0(p3 - p2) <= it && Abs0(p2 - p1) <= it &&
                   Abs0(p1 - p0) <= it && Abs0(q3 - q2) <= it &&
                   Abs0(q2 - q1) <= it && Abs0(q1 - q0) <= it;
        }

        // Simple In-loop filtering (Paragraph 15.2)

        public static void SimpleVFilter16(byte[] p, int o, int stride, int thresh)
        {
            int thresh2 = 2 * thresh + 1;
            for (int i = 0; i < 16; ++i)
            {
                if (NeedsFilter(p, o + i, stride, thresh2)) DoFilter2(p, o + i, stride);
            }
        }

        public static void SimpleHFilter16(byte[] p, int o, int stride, int thresh)
        {
            int thresh2 = 2 * thresh + 1;
            for (int i = 0; i < 16; ++i)
            {
                if (NeedsFilter(p, o + i * stride, 1, thresh2)) DoFilter2(p, o + i * stride, 1);
            }
        }

        public static void SimpleVFilter16i(byte[] p, int o, int stride, int thresh)
        {
            for (int k = 3; k > 0; --k)
            {
                o += 4 * stride;
                SimpleVFilter16(p, o, stride, thresh);
            }
        }

        public static void SimpleHFilter16i(byte[] p, int o, int stride, int thresh)
        {
            for (int k = 3; k > 0; --k)
            {
                o += 4;
                SimpleHFilter16(p, o, stride, thresh);
            }
        }

        // Complex In-loop filtering (Paragraph 15.3)

        static void FilterLoop26(byte[] p, int o, int hstride, int vstride, int size, int thresh, int ithresh, int hevThresh)
        {
            int thresh2 = 2 * thresh + 1;
            while (size-- > 0)
            {
                if (NeedsFilter2(p, o, hstride, thresh2, ithresh))
                {
                    if (Hev(p, o, hstride, hevThresh)) DoFilter2(p, o, hstride);
                    else DoFilter6(p, o, hstride);
                }
                o += vstride;
            }
        }

        static void FilterLoop24(byte[] p, int o, int hstride, int vstride, int size, int thresh, int ithresh, int hevThresh)
        {
            int thresh2 = 2 * thresh + 1;
            while (size-- > 0)
            {
                if (NeedsFilter2(p, o, hstride, thresh2, ithresh))
                {
                    if (Hev(p, o, hstride, hevThresh)) DoFilter2(p, o, hstride);
                    else DoFilter4(p, o, hstride);
                }
                o += vstride;
            }
        }

        // on macroblock edges
        public static void VFilter16(byte[] p, int o, int stride, int thresh, int ithresh, int hevThresh) =>
            FilterLoop26(p, o, stride, 1, 16, thresh, ithresh, hevThresh);

        public static void HFilter16(byte[] p, int o, int stride, int thresh, int ithresh, int hevThresh) =>
            FilterLoop26(p, o, 1, stride, 16, thresh, ithresh, hevThresh);

        // on three inner edges
        public static void VFilter16i(byte[] p, int o, int stride, int thresh, int ithresh, int hevThresh)
        {
            for (int k = 3; k > 0; --k)
            {
                o += 4 * stride;
                FilterLoop24(p, o, stride, 1, 16, thresh, ithresh, hevThresh);
            }
        }

        public static void HFilter16i(byte[] p, int o, int stride, int thresh, int ithresh, int hevThresh)
        {
            for (int k = 3; k > 0; --k)
            {
                o += 4;
                FilterLoop24(p, o, 1, stride, 16, thresh, ithresh, hevThresh);
            }
        }

        // 8-pixels wide variant, for chroma filtering
        public static void VFilter8(byte[] p, int u, int v, int stride, int thresh, int ithresh, int hevThresh)
        {
            FilterLoop26(p, u, stride, 1, 8, thresh, ithresh, hevThresh);
            FilterLoop26(p, v, stride, 1, 8, thresh, ithresh, hevThresh);
        }

        public static void HFilter8(byte[] p, int u, int v, int stride, int thresh, int ithresh, int hevThresh)
        {
            FilterLoop26(p, u, 1, stride, 8, thresh, ithresh, hevThresh);
            FilterLoop26(p, v, 1, stride, 8, thresh, ithresh, hevThresh);
        }

        public static void VFilter8i(byte[] p, int u, int v, int stride, int thresh, int ithresh, int hevThresh)
        {
            FilterLoop24(p, u + 4 * stride, stride, 1, 8, thresh, ithresh, hevThresh);
            FilterLoop24(p, v + 4 * stride, stride, 1, 8, thresh, ithresh, hevThresh);
        }

        public static void HFilter8i(byte[] p, int u, int v, int stride, int thresh, int ithresh, int hevThresh)
        {
            FilterLoop24(p, u + 4, 1, stride, 8, thresh, ithresh, hevThresh);
            FilterLoop24(p, v + 4, 1, stride, 8, thresh, ithresh, hevThresh);
        }
    }
}
