// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/cost_enc.c, src/enc/cost_enc.h, src/dsp/cost.c (portable C) and
// src/enc/token_enc.c. Probabilities, stats and costs are flat arrays: [type][band][ctx][proba];
// a C pointer to a cost table is an offset into proba_level_cost.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using static WebPSharp.Lossy.VP8EncTables;

namespace WebPSharp.Lossy
{
    /// <summary>VP8Residual: the coefficients of one block being coded or costed.</summary>
    internal sealed class VP8Residual
    {
        public int first;
        public int last;
        public short[] coeffs = Array.Empty<short>();
        public int coeffsOff;
        public int coeff_type;
        public int prob;   // offset of enc.proba_coeffs[coeff_type]
        public int stats;  // offset of enc.proba_stats[coeff_type]
        public int costs;  // offset of enc.proba_remapped_costs[coeff_type]
    }

    /// <summary>VP8TBuffer: the token buffer. Tokens are kept in emission order in one growing array.</summary>
    internal sealed class VP8TBuffer
    {
        const int MIN_PAGE_SIZE = 8192;  // minimum number of token per page
        public const uint FIXED_PROBA_BIT = 1u << 14;

        ushort[] tokens_ = new ushort[MIN_PAGE_SIZE];
        int count_;
        int page_size_ = MIN_PAGE_SIZE;
        public bool error;

        public void Init(int page_size)
        {
            page_size_ = (page_size < MIN_PAGE_SIZE) ? MIN_PAGE_SIZE : page_size;
            count_ = 0;
            error = false;
        }

        public void Clear() => count_ = 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Push(uint token)
        {
            if (count_ == tokens_.Length)
            {
                int grow = Math.Max(page_size_, tokens_.Length);
                Array.Resize(ref tokens_, tokens_.Length + grow);
            }
            tokens_[count_++] = (ushort)token;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int AddToken(int bit, uint proba_idx, uint[] stats, int s)
        {
            Push(((uint)bit << 15) | proba_idx);
            VP8Encoder.VP8RecordStats(bit, stats, s);
            return bit;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddConstantToken(int bit, uint proba)
        {
            Push(((uint)bit << 15) | FIXED_PROBA_BIT | proba);
        }

        public void EmitTokens(VP8BitWriter bw, byte[] probas)
        {
            ushort[] t = tokens_;
            for (int n = 0; n < count_; ++n)
            {
                uint token = t[n];
                int bit = (int)((token >> 15) & 1);
                if ((token & FIXED_PROBA_BIT) != 0)
                {
                    bw.PutBit(bit, (int)(token & 0xffu));  // constant proba
                }
                else
                {
                    bw.PutBit(bit, probas[token & 0x3fffu]);
                }
            }
        }

        public ulong EstimateTokenSize(byte[] probas)
        {
            ulong size = 0;
            ushort[] t = tokens_;
            for (int n = 0; n < count_; ++n)
            {
                uint token = t[n];
                int bit = (int)(token & (1 << 15));
                if ((token & FIXED_PROBA_BIT) != 0)
                {
                    size += (ulong)VP8Encoder.VP8BitCost(bit, (int)(token & 0xffu));
                }
                else
                {
                    size += (ulong)VP8Encoder.VP8BitCost(bit, probas[token & 0x3fffu]);
                }
            }
            return size;
        }
    }

    internal sealed partial class VP8Encoder
    {
        static readonly byte[] VP8EncBands = VP8Tables.kBands;  // {0,1,2,3,6,4,5,6,6,6,6,6,6,6,6,7, 0}

        public static readonly byte[] VP8Cat3 = { 173, 148, 140 };
        public static readonly byte[] VP8Cat4 = { 176, 155, 140, 135 };
        public static readonly byte[] VP8Cat5 = { 180, 157, 141, 134, 130 };
        public static readonly byte[] VP8Cat6 = { 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129 };

        const int PROBA_TYPE_SIZE = NUM_BANDS * NUM_CTX * NUM_PROBAS;
        const int LEVEL_COST_SIZE = MAX_VARIABLE_LEVEL + 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int VP8RecordStats(int bit, uint[] stats, int s)
        {
            uint p = stats[s];
            // An overflow is inbound. Note we handle this at 0xfffe0000u instead of
            // 0xffff0000u to make sure p + 1u does not overflow.
            if (p >= 0xfffe0000u)
            {
                p = ((p + 1u) >> 1) & 0x7fff7fffu;  // -> divide the stats by 2.
            }
            // record bit count (lower 16 bits) and increment total count (upper 16 bits).
            p += 0x00010000u + (uint)bit;
            stats[s] = p;
            return bit;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int VP8BitCost(int bit, int proba) => bit == 0 ? VP8EntropyCost[proba] : VP8EntropyCost[255 - proba];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int VP8LevelCost(int table, int level) =>
            VP8LevelFixedCosts[level] + proba_level_cost[table + ((level > MAX_VARIABLE_LEVEL) ? MAX_VARIABLE_LEVEL : level)];

        // remapped_costs[ctype][position][ctx] -> offset of the level-cost table.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int Costs(int costsBase, int n, int ctx) => proba_remapped_costs[costsBase + n * NUM_CTX + ctx];

        //------------------------------------------------------------------------------
        // Level cost tables

        int VariableLevelCost(int level, int p)
        {
            int pattern = VP8LevelCodes[(level - 1) * 2 + 0];
            int bits = VP8LevelCodes[(level - 1) * 2 + 1];
            int cost = 0;
            for (int i = 2; pattern != 0; ++i)
            {
                if ((pattern & 1) != 0)
                {
                    cost += VP8BitCost(bits & 1, proba_coeffs[p + i]);
                }
                bits >>= 1;
                pattern >>= 1;
            }
            return cost;
        }

        void VP8CalculateLevelCosts()
        {
            if (!proba_dirty) return;  // nothing to do.

            for (int ctype = 0; ctype < NUM_TYPES; ++ctype)
            {
                for (int band = 0; band < NUM_BANDS; ++band)
                {
                    for (int ctx = 0; ctx < NUM_CTX; ++ctx)
                    {
                        int p = ((ctype * NUM_BANDS + band) * NUM_CTX + ctx) * NUM_PROBAS;
                        int table = ((ctype * NUM_BANDS + band) * NUM_CTX + ctx) * LEVEL_COST_SIZE;
                        int cost0 = (ctx > 0) ? VP8BitCost(1, proba_coeffs[p + 0]) : 0;
                        int cost_base = VP8BitCost(1, proba_coeffs[p + 1]) + cost0;
                        proba_level_cost[table + 0] = (ushort)(VP8BitCost(0, proba_coeffs[p + 1]) + cost0);
                        for (int v = 1; v <= MAX_VARIABLE_LEVEL; ++v)
                        {
                            proba_level_cost[table + v] = (ushort)(cost_base + VariableLevelCost(v, p));
                        }
                        // Starting at level 67 and up, the variable part of the cost is
                        // actually constant.
                    }
                }
                for (int n = 0; n < 16; ++n)
                {  // replicate bands. We don't need to sentinel.
                    for (int ctx = 0; ctx < NUM_CTX; ++ctx)
                    {
                        proba_remapped_costs[(ctype * 16 + n) * NUM_CTX + ctx] =
                            ((ctype * NUM_BANDS + VP8EncBands[n]) * NUM_CTX + ctx) * LEVEL_COST_SIZE;
                    }
                }
            }
            proba_dirty = false;
        }

        //------------------------------------------------------------------------------
        // Residual

        void VP8InitResidual(int first, int coeff_type, VP8Residual res)
        {
            res.coeff_type = coeff_type;
            res.prob = coeff_type * PROBA_TYPE_SIZE;
            res.stats = coeff_type * PROBA_TYPE_SIZE;
            res.costs = coeff_type * 16 * NUM_CTX;
            res.first = first;
        }

        static void VP8SetResidualCoeffs(short[] coeffs, int off, VP8Residual res)
        {
            res.last = -1;
            for (int n = 15; n >= 0; --n)
            {
                if (coeffs[off + n] != 0)
                {
                    res.last = n;
                    break;
                }
            }
            res.coeffs = coeffs;
            res.coeffsOff = off;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int Prob(VP8Residual res, int band, int ctx, int i) => proba_coeffs[res.prob + (band * NUM_CTX + ctx) * NUM_PROBAS + i];

        int VP8GetResidualCost(int ctx0, VP8Residual res)
        {
            int n = res.first;
            // should be prob[VP8EncBands[n]], but it's equivalent for n=0 or 1
            int p0 = Prob(res, n, ctx0, 0);
            int t = Costs(res.costs, n, ctx0);
            // bit_cost(1, p0) is already incorporated in t[] tables, but only if ctx != 0
            // (as required by the syntax). For ctx0 == 0, we need to add it here or it'll
            // be missing during the loop.
            int cost = (ctx0 == 0) ? VP8BitCost(1, p0) : 0;

            if (res.last < 0)
            {
                return VP8BitCost(0, p0);
            }
            short[] c = res.coeffs;
            int co = res.coeffsOff;
            for (; n < res.last; ++n)
            {
                int v = Math.Abs((int)c[co + n]);
                int ctx = (v >= 2) ? 2 : v;
                cost += VP8LevelCost(t, v);
                t = Costs(res.costs, n + 1, ctx);
            }
            // Last coefficient is always non-zero
            {
                int v = Math.Abs((int)c[co + n]);
                cost += VP8LevelCost(t, v);
                if (n < 15)
                {
                    int b = VP8EncBands[n + 1];
                    int ctx = (v == 1) ? 1 : 2;
                    int last_p0 = Prob(res, b, ctx, 0);
                    cost += VP8BitCost(0, last_p0);
                }
            }
            return cost;
        }

        int VP8GetCostLuma4(VP8EncIterator it, short[] levels, int lo)
        {
            int x = (it.i4 & 3), y = (it.i4 >> 2);
            VP8Residual res = scratch.res;
            int R = 0;
            VP8InitResidual(0, 3, res);
            int ctx = it.top_nz[x] + it.left_nz[y];
            VP8SetResidualCoeffs(levels, lo, res);
            R += VP8GetResidualCost(ctx, res);
            return R;
        }

        int VP8GetCostLuma16(VP8EncIterator it, VP8ModeScore rd)
        {
            VP8Residual res = scratch.res;
            int R = 0;

            it.VP8IteratorNzToBytes();  // re-import the non-zero context

            // DC
            VP8InitResidual(0, 1, res);
            VP8SetResidualCoeffs(rd.y_dc_levels, 0, res);
            R += VP8GetResidualCost(it.top_nz[8] + it.left_nz[8], res);

            // AC
            VP8InitResidual(1, 0, res);
            for (int y = 0; y < 4; ++y)
            {
                for (int x = 0; x < 4; ++x)
                {
                    int ctx = it.top_nz[x] + it.left_nz[y];
                    VP8SetResidualCoeffs(rd.y_ac_levels, (x + y * 4) * 16, res);
                    R += VP8GetResidualCost(ctx, res);
                    it.top_nz[x] = it.left_nz[y] = (res.last >= 0) ? 1 : 0;
                }
            }
            return R;
        }

        int VP8GetCostUV(VP8EncIterator it, VP8ModeScore rd)
        {
            VP8Residual res = scratch.res;
            int R = 0;

            it.VP8IteratorNzToBytes();  // re-import the non-zero context

            VP8InitResidual(0, 2, res);
            for (int ch = 0; ch <= 2; ch += 2)
            {
                for (int y = 0; y < 2; ++y)
                {
                    for (int x = 0; x < 2; ++x)
                    {
                        int ctx = it.top_nz[4 + ch + x] + it.left_nz[4 + ch + y];
                        VP8SetResidualCoeffs(rd.uv_levels, (ch * 2 + x + y * 2) * 16, res);
                        R += VP8GetResidualCost(ctx, res);
                        it.top_nz[4 + ch + x] = it.left_nz[4 + ch + y] = (res.last >= 0) ? 1 : 0;
                    }
                }
            }
            return R;
        }

        //------------------------------------------------------------------------------
        // Recording of token probabilities.

        // We keep the table-free variant around for reference, in case.
        int VP8RecordCoeffs(int ctx, VP8Residual res)
        {
            int n = res.first;
            uint[] st = proba_stats;
            // should be stats[VP8EncBands[n]], but it's equivalent for n=0 or 1
            int s = res.stats + (n * NUM_CTX + ctx) * NUM_PROBAS;
            if (res.last < 0)
            {
                VP8RecordStats(0, st, s + 0);
                return 0;
            }
            short[] c = res.coeffs;
            int co = res.coeffsOff;
            while (n <= res.last)
            {
                int v;
                VP8RecordStats(1, st, s + 0);  // order of record doesn't matter
                while ((v = c[co + n++]) == 0)
                {
                    VP8RecordStats(0, st, s + 1);
                    s = res.stats + (VP8EncBands[n] * NUM_CTX + 0) * NUM_PROBAS;
                }
                VP8RecordStats(1, st, s + 1);
                if (VP8RecordStats(2u < (uint)(v + 1) ? 1 : 0, st, s + 2) == 0)
                {  // v = -1 or 1
                    s = res.stats + (VP8EncBands[n] * NUM_CTX + 1) * NUM_PROBAS;
                }
                else
                {
                    v = Math.Abs(v);
                    if (v > MAX_VARIABLE_LEVEL)
                    {
                        v = MAX_VARIABLE_LEVEL;
                    }
                    {
                        int bits = VP8LevelCodes[(v - 1) * 2 + 1];
                        int pattern = VP8LevelCodes[(v - 1) * 2 + 0];
                        for (int i = 0; (pattern >>= 1) != 0; ++i)
                        {
                            int mask = 2 << i;
                            if ((pattern & 1) != 0) VP8RecordStats((bits & mask) != 0 ? 1 : 0, st, s + 3 + i);
                        }
                    }
                    s = res.stats + (VP8EncBands[n] * NUM_CTX + 2) * NUM_PROBAS;
                }
            }
            if (n < 16) VP8RecordStats(0, st, s + 0);
            return 1;
        }

        //------------------------------------------------------------------------------
        // Token buffer (token_enc.c)

        static uint TOKEN_ID(int t, int b, int ctx) => (uint)(NUM_PROBAS * ((ctx) + NUM_CTX * ((b) + NUM_BANDS * (t))));

        int VP8RecordCoeffTokens(int ctx, VP8Residual res, VP8TBuffer tokens)
        {
            short[] coeffs = res.coeffs;
            int co = res.coeffsOff;
            int coeff_type = res.coeff_type;
            int last = res.last;
            int n = res.first;
            uint base_id = TOKEN_ID(coeff_type, n, ctx);
            uint[] st = proba_stats;
            // should be stats[VP8EncBands[n]], but it's equivalent for n=0 or 1
            int s = res.stats + (n * NUM_CTX + ctx) * NUM_PROBAS;
            if (tokens.AddToken(last >= 0 ? 1 : 0, base_id + 0, st, s + 0) == 0)
            {
                return 0;
            }

            while (n < 16)
            {
                int c = coeffs[co + n++];
                bool sign = c < 0;
                uint v = (uint)(sign ? -c : c);
                if (tokens.AddToken(v != 0 ? 1 : 0, base_id + 1, st, s + 1) == 0)
                {
                    base_id = TOKEN_ID(coeff_type, VP8EncBands[n], 0);  // ctx=0
                    s = res.stats + (VP8EncBands[n] * NUM_CTX + 0) * NUM_PROBAS;
                    continue;
                }
                if (tokens.AddToken(v > 1 ? 1 : 0, base_id + 2, st, s + 2) == 0)
                {
                    base_id = TOKEN_ID(coeff_type, VP8EncBands[n], 1);  // ctx=1
                    s = res.stats + (VP8EncBands[n] * NUM_CTX + 1) * NUM_PROBAS;
                }
                else
                {
                    if (tokens.AddToken(v > 4 ? 1 : 0, base_id + 3, st, s + 3) == 0)
                    {
                        if (tokens.AddToken(v != 2 ? 1 : 0, base_id + 4, st, s + 4) != 0)
                        {
                            tokens.AddToken(v == 4 ? 1 : 0, base_id + 5, st, s + 5);
                        }
                    }
                    else if (tokens.AddToken(v > 10 ? 1 : 0, base_id + 6, st, s + 6) == 0)
                    {
                        if (tokens.AddToken(v > 6 ? 1 : 0, base_id + 7, st, s + 7) == 0)
                        {
                            tokens.AddConstantToken(v == 6 ? 1 : 0, 159);
                        }
                        else
                        {
                            tokens.AddConstantToken(v >= 9 ? 1 : 0, 165);
                            tokens.AddConstantToken((v & 1) == 0 ? 1 : 0, 145);
                        }
                    }
                    else
                    {
                        int mask;
                        byte[] tab;
                        uint residue = v - 3;
                        if (residue < (8 << 1))
                        {  // VP8Cat3  (3b)
                            tokens.AddToken(0, base_id + 8, st, s + 8);
                            tokens.AddToken(0, base_id + 9, st, s + 9);
                            residue -= (8 << 0);
                            mask = 1 << 2;
                            tab = VP8Cat3;
                        }
                        else if (residue < (8 << 2))
                        {  // VP8Cat4  (4b)
                            tokens.AddToken(0, base_id + 8, st, s + 8);
                            tokens.AddToken(1, base_id + 9, st, s + 9);
                            residue -= (8 << 1);
                            mask = 1 << 3;
                            tab = VP8Cat4;
                        }
                        else if (residue < (8 << 3))
                        {  // VP8Cat5  (5b)
                            tokens.AddToken(1, base_id + 8, st, s + 8);
                            tokens.AddToken(0, base_id + 10, st, s + 10);
                            residue -= (8 << 2);
                            mask = 1 << 4;
                            tab = VP8Cat5;
                        }
                        else
                        {  // VP8Cat6 (11b)
                            tokens.AddToken(1, base_id + 8, st, s + 8);
                            tokens.AddToken(1, base_id + 10, st, s + 10);
                            residue -= (8 << 3);
                            mask = 1 << 10;
                            tab = VP8Cat6;
                        }
                        int ti = 0;
                        while (mask != 0)
                        {
                            tokens.AddConstantToken((residue & mask) != 0 ? 1 : 0, tab[ti++]);
                            mask >>= 1;
                        }
                    }
                    base_id = TOKEN_ID(coeff_type, VP8EncBands[n], 2);  // ctx=2
                    s = res.stats + (VP8EncBands[n] * NUM_CTX + 2) * NUM_PROBAS;
                }
                tokens.AddConstantToken(sign ? 1 : 0, 128);
                if (n == 16 || tokens.AddToken(n <= last ? 1 : 0, base_id + 0, st, s + 0) == 0)
                {
                    return 1;  // EOB
                }
            }
            return 1;
        }
    }
}
