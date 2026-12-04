// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dsp/enc.c, src/dsp/quant.h and src/dsp/ssim.c (portable C versions), plus the
// cache layout constants of src/enc/vp8i_enc.h. C pointers become (array, offset) pairs; a missing
// left/top border (NULL in C) is an offset of -1.

using System;
using System.Runtime.CompilerServices;

namespace WebPSharp.Lossy
{
    /// <summary>VP8Matrix: quantization matrix of one kind of block.</summary>
    internal sealed class VP8Matrix
    {
        public readonly ushort[] q = new ushort[16];        // quantizer steps
        public readonly ushort[] iq = new ushort[16];       // reciprocals, fixed point.
        public readonly uint[] bias = new uint[16];         // rounding bias
        public readonly uint[] zthresh = new uint[16];      // value below which a coefficient is zeroed
        public readonly ushort[] sharpen = new ushort[16];  // frequency boosters for slight sharpening

        public void CopyFrom(VP8Matrix o)
        {
            Array.Copy(o.q, q, 16); Array.Copy(o.iq, iq, 16); Array.Copy(o.bias, bias, 16);
            Array.Copy(o.zthresh, zthresh, 16); Array.Copy(o.sharpen, sharpen, 16);
        }
    }

    internal static class VP8EncDsp
    {
        public const int BPS = 32;
        public const int YUV_SIZE_ENC = BPS * 16;
        public const int PRED_SIZE_ENC = 32 * BPS + 16 * BPS + 8 * BPS;  // I16+Chroma+I4 preds
        public const int Y_OFF_ENC = 0;
        public const int U_OFF_ENC = 16;
        public const int V_OFF_ENC = 16 + 8;

        public const int I16DC16 = 0 * 16 * BPS;
        public const int I16TM16 = I16DC16 + 16;
        public const int I16VE16 = 1 * 16 * BPS;
        public const int I16HE16 = I16VE16 + 16;
        public const int C8DC8 = 2 * 16 * BPS;
        public const int C8TM8 = C8DC8 + 1 * 16;
        public const int C8VE8 = 2 * 16 * BPS + 8 * BPS;
        public const int C8HE8 = C8VE8 + 1 * 16;
        public const int I4DC4 = 3 * 16 * BPS + 0;
        public const int I4TM4 = I4DC4 + 4;
        public const int I4VE4 = I4DC4 + 8;
        public const int I4HE4 = I4DC4 + 12;
        public const int I4RD4 = I4DC4 + 16;
        public const int I4VR4 = I4DC4 + 20;
        public const int I4LD4 = I4DC4 + 24;
        public const int I4VL4 = I4DC4 + 28;
        public const int I4HD4 = 3 * 16 * BPS + 4 * BPS;
        public const int I4HU4 = I4HD4 + 4;
        public const int I4TMP = I4HD4 + 8;

        public const int QFIX = 17;
        public const int MAX_COEFF_THRESH = 31;

        public static readonly ushort[] VP8I16ModeOffsets = { I16DC16, I16TM16, I16VE16, I16HE16 };
        public static readonly ushort[] VP8UVModeOffsets = { C8DC8, C8TM8, C8VE8, C8HE8 };
        public static readonly ushort[] VP8I4ModeOffsets = { I4DC4, I4TM4, I4VE4, I4HE4, I4RD4, I4VR4, I4LD4, I4VL4, I4HD4, I4HU4 };

        public static readonly int[] VP8DspScan = {
            0 + 0 * BPS,  4 + 0 * BPS,  8 + 0 * BPS,  12 + 0 * BPS,
            0 + 4 * BPS,  4 + 4 * BPS,  8 + 4 * BPS,  12 + 4 * BPS,
            0 + 8 * BPS,  4 + 8 * BPS,  8 + 8 * BPS,  12 + 8 * BPS,
            0 + 12 * BPS, 4 + 12 * BPS, 8 + 12 * BPS, 12 + 12 * BPS,
            0 + 0 * BPS,  4 + 0 * BPS,  0 + 4 * BPS,  4 + 4 * BPS,   // U
            8 + 0 * BPS,  12 + 0 * BPS, 8 + 4 * BPS,  12 + 4 * BPS,  // V
        };
        public static readonly int[] VP8ScanUV = {
            0 + 0 * BPS, 4 + 0 * BPS,  0 + 4 * BPS, 4 + 4 * BPS,   // U
            8 + 0 * BPS, 12 + 0 * BPS, 8 + 4 * BPS, 12 + 4 * BPS,  // V
        };

        static readonly byte[] kZigzag = { 0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15 };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte clip_8b(int v) => (v & ~0xff) == 0 ? (byte)v : v < 0 ? (byte)0 : (byte)255;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Mul1(int a) => (int)((uint)(((int)((uint)a * 20091u)) >> 16) + (uint)a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Mul2(int a) => ((int)((uint)a * 35468u)) >> 16;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int QUANTDIV(uint n, uint iQ, uint B) => (int)((n * iQ + B) >> QFIX);

        // ---------------------------------------------------------------- transforms

        public static void CollectHistogram(byte[] refA, int refOff, byte[] predA, int predOff, int start_block, int end_block,
                                            int[] distribution, short[] outTmp, out int max_value, out int last_non_zero)
        {
            Array.Clear(distribution, 0, MAX_COEFF_THRESH + 1);
            for (int j = start_block; j < end_block; ++j)
            {
                FTransform(refA, refOff + VP8DspScan[j], predA, predOff + VP8DspScan[j], outTmp, 0);
                for (int k = 0; k < 16; ++k)
                {
                    int v = Math.Abs((int)outTmp[k]) >> 3;
                    int clipped_value = v > MAX_COEFF_THRESH ? MAX_COEFF_THRESH : v;
                    ++distribution[clipped_value];
                }
            }
            // VP8SetHistogramData
            int maxv = 0, lnz = 1;
            for (int k = 0; k <= MAX_COEFF_THRESH; ++k)
            {
                int value = distribution[k];
                if (value > 0)
                {
                    if (value > maxv) maxv = value;
                    lnz = k;
                }
            }
            max_value = maxv;
            last_non_zero = lnz;
        }

        static void ITransformOne(byte[] refA, int r, short[] input, int i0, byte[] dst, int d, Span<int> C)
        {
            int t = 0;
            int ip = i0;
            for (int i = 0; i < 4; ++i)
            {  // vertical pass
                int a = input[ip + 0] + input[ip + 8];
                int b = input[ip + 0] - input[ip + 8];
                int c = Mul2(input[ip + 4]) - Mul1(input[ip + 12]);
                int dd = Mul1(input[ip + 4]) + Mul2(input[ip + 12]);
                C[t + 0] = a + dd;
                C[t + 1] = b + c;
                C[t + 2] = b - c;
                C[t + 3] = a - dd;
                t += 4;
                ip++;
            }
            t = 0;
            for (int i = 0; i < 4; ++i)
            {  // horizontal pass
                int dc = C[t + 0] + 4;
                int a = dc + C[t + 8];
                int b = dc - C[t + 8];
                int c = Mul2(C[t + 4]) - Mul1(C[t + 12]);
                int dd = Mul1(C[t + 4]) + Mul2(C[t + 12]);
                int ro = r + i * BPS, dof = d + i * BPS;
                dst[dof + 0] = clip_8b(refA[ro + 0] + ((a + dd) >> 3));
                dst[dof + 1] = clip_8b(refA[ro + 1] + ((b + c) >> 3));
                dst[dof + 2] = clip_8b(refA[ro + 2] + ((b - c) >> 3));
                dst[dof + 3] = clip_8b(refA[ro + 3] + ((a - dd) >> 3));
                t++;
            }
        }

        public static void ITransform(byte[] refA, int r, short[] input, int i0, byte[] dst, int d, bool do_two)
        {
            Span<int> C = stackalloc int[16];
            ITransformOne(refA, r, input, i0, dst, d, C);
            if (do_two) ITransformOne(refA, r + 4, input, i0 + 16, dst, d + 4, C);
        }

        public static void FTransform(byte[] src, int s, byte[] refA, int r, short[] output, int o)
        {
            // tmp[] kept in locals, in the C's order of evaluation.
            int t0, t1, t2, t3, t4, t5, t6, t7, t8, t9, t10, t11, t12, t13, t14, t15;
            {
                int d0 = src[s + 0] - refA[r + 0], d1 = src[s + 1] - refA[r + 1], d2 = src[s + 2] - refA[r + 2], d3 = src[s + 3] - refA[r + 3];
                int a0 = d0 + d3, a1 = d1 + d2, a2 = d1 - d2, a3 = d0 - d3;
                t0 = (a0 + a1) * 8; t1 = (a2 * 2217 + a3 * 5352 + 1812) >> 9; t2 = (a0 - a1) * 8; t3 = (a3 * 2217 - a2 * 5352 + 937) >> 9;
                s += BPS; r += BPS;
            }
            {
                int d0 = src[s + 0] - refA[r + 0], d1 = src[s + 1] - refA[r + 1], d2 = src[s + 2] - refA[r + 2], d3 = src[s + 3] - refA[r + 3];
                int a0 = d0 + d3, a1 = d1 + d2, a2 = d1 - d2, a3 = d0 - d3;
                t4 = (a0 + a1) * 8; t5 = (a2 * 2217 + a3 * 5352 + 1812) >> 9; t6 = (a0 - a1) * 8; t7 = (a3 * 2217 - a2 * 5352 + 937) >> 9;
                s += BPS; r += BPS;
            }
            {
                int d0 = src[s + 0] - refA[r + 0], d1 = src[s + 1] - refA[r + 1], d2 = src[s + 2] - refA[r + 2], d3 = src[s + 3] - refA[r + 3];
                int a0 = d0 + d3, a1 = d1 + d2, a2 = d1 - d2, a3 = d0 - d3;
                t8 = (a0 + a1) * 8; t9 = (a2 * 2217 + a3 * 5352 + 1812) >> 9; t10 = (a0 - a1) * 8; t11 = (a3 * 2217 - a2 * 5352 + 937) >> 9;
                s += BPS; r += BPS;
            }
            {
                int d0 = src[s + 0] - refA[r + 0], d1 = src[s + 1] - refA[r + 1], d2 = src[s + 2] - refA[r + 2], d3 = src[s + 3] - refA[r + 3];
                int a0 = d0 + d3, a1 = d1 + d2, a2 = d1 - d2, a3 = d0 - d3;
                t12 = (a0 + a1) * 8; t13 = (a2 * 2217 + a3 * 5352 + 1812) >> 9; t14 = (a0 - a1) * 8; t15 = (a3 * 2217 - a2 * 5352 + 937) >> 9;
            }
            FColumn(t0, t4, t8, t12, output, o + 0);
            FColumn(t1, t5, t9, t13, output, o + 1);
            FColumn(t2, t6, t10, t14, output, o + 2);
            FColumn(t3, t7, t11, t15, output, o + 3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void FColumn(int c0, int c4, int c8, int c12, short[] output, int o)
        {
            int a0 = c0 + c12;  // 15b
            int a1 = c4 + c8;
            int a2 = c4 - c8;
            int a3 = c0 - c12;
            output[o + 0] = (short)((a0 + a1 + 7) >> 4);  // 12b
            output[o + 4] = (short)(((a2 * 2217 + a3 * 5352 + 12000) >> 16) + (a3 != 0 ? 1 : 0));
            output[o + 8] = (short)((a0 - a1 + 7) >> 4);
            output[o + 12] = (short)((a3 * 2217 - a2 * 5352 + 51000) >> 16);
        }

        public static void FTransform2(byte[] src, int s, byte[] refA, int r, short[] output, int o)
        {
            FTransform(src, s, refA, r, output, o);
            FTransform(src, s + 4, refA, r + 4, output, o + 16);
        }

        public static void FTransformWHT(short[] input, int i0, short[] output, int o)
        {
            Span<int> tmp = stackalloc int[16];
            int ip = i0;
            for (int i = 0; i < 4; ++i, ip += 64)
            {
                int a0 = input[ip + 0 * 16] + input[ip + 2 * 16];  // 13b
                int a1 = input[ip + 1 * 16] + input[ip + 3 * 16];
                int a2 = input[ip + 1 * 16] - input[ip + 3 * 16];
                int a3 = input[ip + 0 * 16] - input[ip + 2 * 16];
                tmp[0 + i * 4] = a0 + a1;  // 14b
                tmp[1 + i * 4] = a3 + a2;
                tmp[2 + i * 4] = a3 - a2;
                tmp[3 + i * 4] = a0 - a1;
            }
            for (int i = 0; i < 4; ++i)
            {
                int a0 = tmp[0 + i] + tmp[8 + i];  // 15b
                int a1 = tmp[4 + i] + tmp[12 + i];
                int a2 = tmp[4 + i] - tmp[12 + i];
                int a3 = tmp[0 + i] - tmp[8 + i];
                int b0 = a0 + a1;  // 16b
                int b1 = a3 + a2;
                int b2 = a3 - a2;
                int b3 = a0 - a1;
                output[o + 0 + i] = (short)(b0 >> 1);  // 15b
                output[o + 4 + i] = (short)(b1 >> 1);
                output[o + 8 + i] = (short)(b2 >> 1);
                output[o + 12 + i] = (short)(b3 >> 1);
            }
        }

        // ---------------------------------------------------------------- intra predictions

        static void Fill(byte[] dst, int d, int value, int size)
        {
            byte v = (byte)value;
            for (int j = 0; j < size; ++j)
            {
                int o = d + j * BPS;
                for (int i = 0; i < size; ++i) dst[o + i] = v;
            }
        }

        static void VerticalPred(byte[] dst, int d, byte[] top, int t, int size)
        {
            if (t >= 0)
            {
                for (int j = 0; j < size; ++j) Buffer.BlockCopy(top, t, dst, d + j * BPS, size);
            }
            else
            {
                Fill(dst, d, 127, size);
            }
        }

        static void HorizontalPred(byte[] dst, int d, byte[] left, int l, int size)
        {
            if (l >= 0)
            {
                for (int j = 0; j < size; ++j)
                {
                    byte v = left[l + j];
                    int o = d + j * BPS;
                    for (int i = 0; i < size; ++i) dst[o + i] = v;
                }
            }
            else
            {
                Fill(dst, d, 129, size);
            }
        }

        static void TrueMotion(byte[] dst, int d, byte[] left, int l, byte[] top, int t, int size)
        {
            if (l >= 0)
            {
                if (t >= 0)
                {
                    byte[] clip1 = VP8Tables.clip1;
                    int clip = 255 - left[l - 1];
                    for (int y = 0; y < size; ++y)
                    {
                        int clip_table = clip + left[l + y];
                        for (int x = 0; x < size; ++x)
                        {
                            dst[d + x] = clip1[clip_table + top[t + x]];
                        }
                        d += BPS;
                    }
                }
                else
                {
                    HorizontalPred(dst, d, left, l, size);
                }
            }
            else
            {
                if (t >= 0)
                {
                    VerticalPred(dst, d, top, t, size);
                }
                else
                {
                    Fill(dst, d, 129, size);
                }
            }
        }

        static void DCMode(byte[] dst, int d, byte[] left, int l, byte[] top, int t, int size, int round, int shift)
        {
            int DC = 0;
            if (t >= 0)
            {
                for (int j = 0; j < size; ++j) DC += top[t + j];
                if (l >= 0)
                {  // top and left present
                    for (int j = 0; j < size; ++j) DC += left[l + j];
                }
                else
                {  // top, but no left
                    DC += DC;
                }
                DC = (DC + round) >> shift;
            }
            else if (l >= 0)
            {  // left but no top
                for (int j = 0; j < size; ++j) DC += left[l + j];
                DC += DC;
                DC = (DC + round) >> shift;
            }
            else
            {  // no top, no left, nothing.
                DC = 0x80;
            }
            Fill(dst, d, DC, size);
        }

        /// <summary>IntraChromaPreds_C. left: u_left (v_left is left + 16). top: uv_top (v at top + 8).</summary>
        public static void EncPredChroma8(byte[] dst, int d, byte[] left, int l, byte[] top, int t)
        {
            DCMode(dst, C8DC8 + d, left, l, top, t, 8, 8, 4);
            VerticalPred(dst, C8VE8 + d, top, t, 8);
            HorizontalPred(dst, C8HE8 + d, left, l, 8);
            TrueMotion(dst, C8TM8 + d, left, l, top, t, 8);
            d += 8;
            if (t >= 0) t += 8;
            if (l >= 0) l += 16;
            DCMode(dst, C8DC8 + d, left, l, top, t, 8, 8, 4);
            VerticalPred(dst, C8VE8 + d, top, t, 8);
            HorizontalPred(dst, C8HE8 + d, left, l, 8);
            TrueMotion(dst, C8TM8 + d, left, l, top, t, 8);
        }

        public static void EncPredLuma16(byte[] dst, int d, byte[] left, int l, byte[] top, int t)
        {
            DCMode(dst, I16DC16 + d, left, l, top, t, 16, 16, 5);
            VerticalPred(dst, I16VE16 + d, top, t, 16);
            HorizontalPred(dst, I16HE16 + d, left, l, 16);
            TrueMotion(dst, I16TM16 + d, left, l, top, t, 16);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte AVG3(int a, int b, int c) => (byte)((a + 2 * b + c + 2) >> 2);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte AVG2(int a, int b) => (byte)((a + b + 1) >> 1);

        static void VE4(byte[] dst, int d, byte[] top, int t)
        {
            byte v0 = AVG3(top[t - 1], top[t + 0], top[t + 1]);
            byte v1 = AVG3(top[t + 0], top[t + 1], top[t + 2]);
            byte v2 = AVG3(top[t + 1], top[t + 2], top[t + 3]);
            byte v3 = AVG3(top[t + 2], top[t + 3], top[t + 4]);
            for (int i = 0; i < 4; ++i)
            {
                int o = d + i * BPS;
                dst[o] = v0; dst[o + 1] = v1; dst[o + 2] = v2; dst[o + 3] = v3;
            }
        }

        static void Row4(byte[] dst, int o, byte v) { dst[o] = v; dst[o + 1] = v; dst[o + 2] = v; dst[o + 3] = v; }

        static void HE4(byte[] dst, int d, byte[] top, int t)
        {
            int X = top[t - 1], I = top[t - 2], J = top[t - 3], K = top[t - 4], L = top[t - 5];
            Row4(dst, d + 0 * BPS, AVG3(X, I, J));
            Row4(dst, d + 1 * BPS, AVG3(I, J, K));
            Row4(dst, d + 2 * BPS, AVG3(J, K, L));
            Row4(dst, d + 3 * BPS, AVG3(K, L, L));
        }

        static void DC4(byte[] dst, int d, byte[] top, int t)
        {
            uint dc = 4;
            for (int i = 0; i < 4; ++i) dc += (uint)(top[t + i] + top[t - 5 + i]);
            Fill(dst, d, (int)(dc >> 3), 4);
        }

        static void RD4(byte[] dst, int d, byte[] top, int t)
        {
            int X = top[t - 1], I = top[t - 2], J = top[t - 3], K = top[t - 4], L = top[t - 5];
            int A = top[t + 0], B = top[t + 1], C = top[t + 2], D = top[t + 3];
            dst[d + 0 + 3 * BPS] = AVG3(J, K, L);
            dst[d + 0 + 2 * BPS] = dst[d + 1 + 3 * BPS] = AVG3(I, J, K);
            dst[d + 0 + 1 * BPS] = dst[d + 1 + 2 * BPS] = dst[d + 2 + 3 * BPS] = AVG3(X, I, J);
            dst[d + 0 + 0 * BPS] = dst[d + 1 + 1 * BPS] = dst[d + 2 + 2 * BPS] = dst[d + 3 + 3 * BPS] = AVG3(A, X, I);
            dst[d + 1 + 0 * BPS] = dst[d + 2 + 1 * BPS] = dst[d + 3 + 2 * BPS] = AVG3(B, A, X);
            dst[d + 2 + 0 * BPS] = dst[d + 3 + 1 * BPS] = AVG3(C, B, A);
            dst[d + 3 + 0 * BPS] = AVG3(D, C, B);
        }

        static void LD4(byte[] dst, int d, byte[] top, int t)
        {
            int A = top[t + 0], B = top[t + 1], C = top[t + 2], D = top[t + 3];
            int E = top[t + 4], F = top[t + 5], G = top[t + 6], H = top[t + 7];
            dst[d + 0 + 0 * BPS] = AVG3(A, B, C);
            dst[d + 1 + 0 * BPS] = dst[d + 0 + 1 * BPS] = AVG3(B, C, D);
            dst[d + 2 + 0 * BPS] = dst[d + 1 + 1 * BPS] = dst[d + 0 + 2 * BPS] = AVG3(C, D, E);
            dst[d + 3 + 0 * BPS] = dst[d + 2 + 1 * BPS] = dst[d + 1 + 2 * BPS] = dst[d + 0 + 3 * BPS] = AVG3(D, E, F);
            dst[d + 3 + 1 * BPS] = dst[d + 2 + 2 * BPS] = dst[d + 1 + 3 * BPS] = AVG3(E, F, G);
            dst[d + 3 + 2 * BPS] = dst[d + 2 + 3 * BPS] = AVG3(F, G, H);
            dst[d + 3 + 3 * BPS] = AVG3(G, H, H);
        }

        static void VR4(byte[] dst, int d, byte[] top, int t)
        {
            int X = top[t - 1], I = top[t - 2], J = top[t - 3], K = top[t - 4];
            int A = top[t + 0], B = top[t + 1], C = top[t + 2], D = top[t + 3];
            dst[d + 0 + 0 * BPS] = dst[d + 1 + 2 * BPS] = AVG2(X, A);
            dst[d + 1 + 0 * BPS] = dst[d + 2 + 2 * BPS] = AVG2(A, B);
            dst[d + 2 + 0 * BPS] = dst[d + 3 + 2 * BPS] = AVG2(B, C);
            dst[d + 3 + 0 * BPS] = AVG2(C, D);
            dst[d + 0 + 3 * BPS] = AVG3(K, J, I);
            dst[d + 0 + 2 * BPS] = AVG3(J, I, X);
            dst[d + 0 + 1 * BPS] = dst[d + 1 + 3 * BPS] = AVG3(I, X, A);
            dst[d + 1 + 1 * BPS] = dst[d + 2 + 3 * BPS] = AVG3(X, A, B);
            dst[d + 2 + 1 * BPS] = dst[d + 3 + 3 * BPS] = AVG3(A, B, C);
            dst[d + 3 + 1 * BPS] = AVG3(B, C, D);
        }

        static void VL4(byte[] dst, int d, byte[] top, int t)
        {
            int A = top[t + 0], B = top[t + 1], C = top[t + 2], D = top[t + 3];
            int E = top[t + 4], F = top[t + 5], G = top[t + 6], H = top[t + 7];
            dst[d + 0 + 0 * BPS] = AVG2(A, B);
            dst[d + 1 + 0 * BPS] = dst[d + 0 + 2 * BPS] = AVG2(B, C);
            dst[d + 2 + 0 * BPS] = dst[d + 1 + 2 * BPS] = AVG2(C, D);
            dst[d + 3 + 0 * BPS] = dst[d + 2 + 2 * BPS] = AVG2(D, E);
            dst[d + 0 + 1 * BPS] = AVG3(A, B, C);
            dst[d + 1 + 1 * BPS] = dst[d + 0 + 3 * BPS] = AVG3(B, C, D);
            dst[d + 2 + 1 * BPS] = dst[d + 1 + 3 * BPS] = AVG3(C, D, E);
            dst[d + 3 + 1 * BPS] = dst[d + 2 + 3 * BPS] = AVG3(D, E, F);
            dst[d + 3 + 2 * BPS] = AVG3(E, F, G);
            dst[d + 3 + 3 * BPS] = AVG3(F, G, H);
        }

        static void HU4(byte[] dst, int d, byte[] top, int t)
        {
            int I = top[t - 2], J = top[t - 3], K = top[t - 4], L = top[t - 5];
            dst[d + 0 + 0 * BPS] = AVG2(I, J);
            dst[d + 2 + 0 * BPS] = dst[d + 0 + 1 * BPS] = AVG2(J, K);
            dst[d + 2 + 1 * BPS] = dst[d + 0 + 2 * BPS] = AVG2(K, L);
            dst[d + 1 + 0 * BPS] = AVG3(I, J, K);
            dst[d + 3 + 0 * BPS] = dst[d + 1 + 1 * BPS] = AVG3(J, K, L);
            dst[d + 3 + 1 * BPS] = dst[d + 1 + 2 * BPS] = AVG3(K, L, L);
            dst[d + 3 + 2 * BPS] = dst[d + 2 + 2 * BPS] = dst[d + 0 + 3 * BPS] = dst[d + 1 + 3 * BPS] =
                dst[d + 2 + 3 * BPS] = dst[d + 3 + 3 * BPS] = (byte)L;
        }

        static void HD4(byte[] dst, int d, byte[] top, int t)
        {
            int X = top[t - 1], I = top[t - 2], J = top[t - 3], K = top[t - 4], L = top[t - 5];
            int A = top[t + 0], B = top[t + 1], C = top[t + 2];
            dst[d + 0 + 0 * BPS] = dst[d + 2 + 1 * BPS] = AVG2(I, X);
            dst[d + 0 + 1 * BPS] = dst[d + 2 + 2 * BPS] = AVG2(J, I);
            dst[d + 0 + 2 * BPS] = dst[d + 2 + 3 * BPS] = AVG2(K, J);
            dst[d + 0 + 3 * BPS] = AVG2(L, K);
            dst[d + 3 + 0 * BPS] = AVG3(A, B, C);
            dst[d + 2 + 0 * BPS] = AVG3(X, A, B);
            dst[d + 1 + 0 * BPS] = dst[d + 3 + 1 * BPS] = AVG3(I, X, A);
            dst[d + 1 + 1 * BPS] = dst[d + 3 + 2 * BPS] = AVG3(J, I, X);
            dst[d + 1 + 2 * BPS] = dst[d + 3 + 3 * BPS] = AVG3(K, J, I);
            dst[d + 1 + 3 * BPS] = AVG3(L, K, J);
        }

        static void TM4(byte[] dst, int d, byte[] top, int t)
        {
            byte[] clip1 = VP8Tables.clip1;
            int clip = 255 - top[t - 1];
            for (int y = 0; y < 4; ++y)
            {
                int clip_table = clip + top[t - 2 - y];
                for (int x = 0; x < 4; ++x)
                {
                    dst[d + x] = clip1[clip_table + top[t + x]];
                }
                d += BPS;
            }
        }

        /// <summary>Intra4Preds_C: top is it->i4_top (left samples at top[-2..-5], top-left at top[-1]).</summary>
        public static void EncPredLuma4(byte[] dst, int d, byte[] top, int t)
        {
            DC4(dst, I4DC4 + d, top, t);
            TM4(dst, I4TM4 + d, top, t);
            VE4(dst, I4VE4 + d, top, t);
            HE4(dst, I4HE4 + d, top, t);
            RD4(dst, I4RD4 + d, top, t);
            VR4(dst, I4VR4 + d, top, t);
            LD4(dst, I4LD4 + d, top, t);
            VL4(dst, I4VL4 + d, top, t);
            HD4(dst, I4HD4 + d, top, t);
            HU4(dst, I4HU4 + d, top, t);
        }

        // ---------------------------------------------------------------- metrics

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int GetSSE(byte[] a, int ao, byte[] b, int bo, int w, int h)
        {
            int count = 0;
            for (int y = 0; y < h; ++y)
            {
                for (int x = 0; x < w; ++x)
                {
                    int diff = a[ao + x] - b[bo + x];
                    count += diff * diff;
                }
                ao += BPS;
                bo += BPS;
            }
            return count;
        }

        public static int SSE16x16(byte[] a, int ao, byte[] b, int bo) => GetSSE(a, ao, b, bo, 16, 16);
        public static int SSE16x8(byte[] a, int ao, byte[] b, int bo) => GetSSE(a, ao, b, bo, 16, 8);
        public static int SSE8x8(byte[] a, int ao, byte[] b, int bo) => GetSSE(a, ao, b, bo, 8, 8);
        public static int SSE4x4(byte[] a, int ao, byte[] b, int bo) => GetSSE(a, ao, b, bo, 4, 4);

        public static void Mean16x4(byte[] refA, int r, uint[] dc, int dcOff)
        {
            for (int k = 0; k < 4; ++k)
            {
                uint avg = 0;
                for (int y = 0; y < 4; ++y)
                {
                    for (int x = 0; x < 4; ++x)
                    {
                        avg += refA[r + x + y * BPS];
                    }
                }
                dc[dcOff + k] = avg;
                r += 4;  // go to next 4x4 block.
            }
        }

        static int TTransform(byte[] input, int ip, ushort[] w)
        {
            int sum = 0;
            Span<int> tmp = stackalloc int[16];
            for (int i = 0; i < 4; ++i, ip += BPS)
            {
                int a0 = input[ip + 0] + input[ip + 2];
                int a1 = input[ip + 1] + input[ip + 3];
                int a2 = input[ip + 1] - input[ip + 3];
                int a3 = input[ip + 0] - input[ip + 2];
                tmp[0 + i * 4] = a0 + a1;
                tmp[1 + i * 4] = a3 + a2;
                tmp[2 + i * 4] = a3 - a2;
                tmp[3 + i * 4] = a0 - a1;
            }
            for (int i = 0; i < 4; ++i)
            {
                int a0 = tmp[0 + i] + tmp[8 + i];
                int a1 = tmp[4 + i] + tmp[12 + i];
                int a2 = tmp[4 + i] - tmp[12 + i];
                int a3 = tmp[0 + i] - tmp[8 + i];
                int b0 = a0 + a1;
                int b1 = a3 + a2;
                int b2 = a3 - a2;
                int b3 = a0 - a1;
                sum += w[i + 0] * Math.Abs(b0);
                sum += w[i + 4] * Math.Abs(b1);
                sum += w[i + 8] * Math.Abs(b2);
                sum += w[i + 12] * Math.Abs(b3);
            }
            return sum;
        }

        public static int TDisto4x4(byte[] a, int ao, byte[] b, int bo, ushort[] w)
        {
            int sum1 = TTransform(a, ao, w);
            int sum2 = TTransform(b, bo, w);
            return Math.Abs(sum2 - sum1) >> 5;
        }

        public static int TDisto16x16(byte[] a, int ao, byte[] b, int bo, ushort[] w)
        {
            int D = 0;
            for (int y = 0; y < 16 * BPS; y += 4 * BPS)
            {
                for (int x = 0; x < 16; x += 4)
                {
                    D += TDisto4x4(a, ao + x + y, b, bo + x + y, w);
                }
            }
            return D;
        }

        // ---------------------------------------------------------------- quantization

        public static int QuantizeBlock(short[] input, int i0, short[] output, int o0, VP8Matrix mtx)
        {
            int last = -1;
            for (int n = 0; n < 16; ++n)
            {
                int j = kZigzag[n];
                int inj = input[i0 + j];
                bool sign = inj < 0;
                uint coeff = (uint)((sign ? -inj : inj) + mtx.sharpen[j]);
                if (coeff > mtx.zthresh[j])
                {
                    uint Q = mtx.q[j];
                    uint iQ = mtx.iq[j];
                    uint B = mtx.bias[j];
                    int level = QUANTDIV(coeff, iQ, B);
                    if (level > VP8EncTables.MAX_LEVEL) level = VP8EncTables.MAX_LEVEL;
                    if (sign) level = -level;
                    input[i0 + j] = (short)(level * (int)Q);
                    output[o0 + n] = (short)level;
                    if (level != 0) last = n;
                }
                else
                {
                    output[o0 + n] = 0;
                    input[i0 + j] = 0;
                }
            }
            return last >= 0 ? 1 : 0;
        }

        public static int Quantize2Blocks(short[] input, int i0, short[] output, int o0, VP8Matrix mtx)
        {
            int nz = QuantizeBlock(input, i0 + 0 * 16, output, o0 + 0 * 16, mtx) << 0;
            nz |= QuantizeBlock(input, i0 + 1 * 16, output, o0 + 1 * 16, mtx) << 1;
            return nz;
        }

        // ---------------------------------------------------------------- copies & flatness

        public static void Copy4x4(byte[] src, int s, byte[] dst, int d)
        {
            for (int y = 0; y < 4; ++y) Buffer.BlockCopy(src, s + y * BPS, dst, d + y * BPS, 4);
        }

        public static void Copy16x8(byte[] src, int s, byte[] dst, int d)
        {
            for (int y = 0; y < 8; ++y) Buffer.BlockCopy(src, s + y * BPS, dst, d + y * BPS, 16);
        }

        public static bool IsFlat(short[] levels, int l, int num_blocks, int thresh)
        {
            int score = 0;
            while (num_blocks-- > 0)
            {
                for (int i = 1; i < 16; ++i)
                {  // omit DC, we're only interested in AC
                    if (levels[l + i] != 0) score++;
                    if (score > thresh) return false;
                }
                l += 16;
            }
            return true;
        }

        public static bool IsFlatSource16(byte[] src, int s)
        {
            byte v = src[s];
            for (int i = 0; i < 16; ++i)
            {
                for (int x = 0; x < 16; ++x)
                {
                    if (src[s + x] != v) return false;
                }
                s += BPS;
            }
            return true;
        }

        // ---------------------------------------------------------------- SSIM (ssim.c)

        const int VP8_SSIM_KERNEL = 3;
        static readonly uint[] kWeight = { 1, 2, 3, 4, 3, 2, 1 };

        static double SSIMCalculation(uint w, uint xm, uint ym, uint xxm, uint xym, uint yym, uint N)
        {
            uint w2 = N * N;
            uint C1 = 20 * w2;
            uint C2 = 60 * w2;
            uint C3 = 8 * 8 * w2;  // 'dark' limit ~= 6
            ulong xmxm = (ulong)xm * xm;
            ulong ymym = (ulong)ym * ym;
            if (xmxm + ymym >= C3)
            {
                long xmym = (long)xm * ym;
                long sxy = (long)xym * N - xmym;  // can be negative
                ulong sxx = (ulong)xxm * N - xmxm;
                ulong syy = (ulong)yym * N - ymym;
                // we descale by 8 to prevent overflow during the fnum/fden multiply.
                ulong num_S = (2 * (ulong)(sxy < 0 ? 0 : sxy) + C2) >> 8;
                ulong den_S = (sxx + syy + C2) >> 8;
                ulong fnum = (ulong)(2 * xmym + C1) * num_S;
                ulong fden = (xmxm + ymym + C1) * den_S;
                double r = (double)fnum / fden;
                return r;
            }
            return 1.0;  // area is too dark to contribute meaningfully
        }

        public static double SSIMGetClipped(byte[] src1, int s1o, int stride1, byte[] src2, int s2o, int stride2,
                                            int xo, int yo, int W, int H)
        {
            uint sw = 0, xm = 0, ym = 0, xxm = 0, xym = 0, yym = 0;
            int ymin = (yo - VP8_SSIM_KERNEL < 0) ? 0 : yo - VP8_SSIM_KERNEL;
            int ymax = (yo + VP8_SSIM_KERNEL > H - 1) ? H - 1 : yo + VP8_SSIM_KERNEL;
            int xmin = (xo - VP8_SSIM_KERNEL < 0) ? 0 : xo - VP8_SSIM_KERNEL;
            int xmax = (xo + VP8_SSIM_KERNEL > W - 1) ? W - 1 : xo + VP8_SSIM_KERNEL;
            s1o += ymin * stride1;
            s2o += ymin * stride2;
            for (int y = ymin; y <= ymax; ++y, s1o += stride1, s2o += stride2)
            {
                for (int x = xmin; x <= xmax; ++x)
                {
                    uint w = kWeight[VP8_SSIM_KERNEL + x - xo] * kWeight[VP8_SSIM_KERNEL + y - yo];
                    uint a = src1[s1o + x];
                    uint b = src2[s2o + x];
                    sw += w;
                    xm += w * a;
                    ym += w * b;
                    xxm += w * a * a;
                    xym += w * a * b;
                    yym += w * b * b;
                }
            }
            return SSIMCalculation(sw, xm, ym, xxm, xym, yym, sw);
        }
    }
}
