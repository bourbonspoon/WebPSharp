// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/frame_enc.c (the coding loops, size/PSNR search, token loop) without the
// statistics (WebPAuxStats / extra_info) and progress reporting, which don't change the output.

using System;
using static WebPSharp.Lossy.VP8EncTables;

namespace WebPSharp.Lossy
{
    internal sealed partial class VP8Encoder
    {
        // #define DEBUG_SEARCH  // useful to track search convergence

        //------------------------------------------------------------------------------
        // multi-pass convergence

        const int HEADER_SIZE_ESTIMATE = 12 + 8 + 10;  // RIFF_HEADER_SIZE + CHUNK_HEADER_SIZE + VP8_FRAME_HEADER_SIZE
        const double DQ_LIMIT = 0.4;  // convergence is considered reached if dq < DQ_LIMIT
        // we allow 2k of extra head-room in PARTITION0 limit.
        const ulong PARTITION0_SIZE_LIMIT = ((1UL << 19) - 2048UL) << 11;

        static float Clamp(float v, float min, float max) => (v < min) ? min : (v > max) ? max : v;

        sealed class PassStats
        {  // struct for organizing convergence in either size or PSNR
            public bool is_first;
            public float dq;
            public float q, last_q;
            public float qmin, qmax;
            public double value, last_value;  // PSNR or size
            public double target;
            public bool do_size_search;
        }

        bool InitPassStats(PassStats s)
        {
            ulong target_size = (ulong)config.TargetSize;
            bool do_size_search = target_size != 0;
            float target_PSNR = config.TargetPsnr;

            s.is_first = true;
            s.dq = 10.0f;
            s.qmin = 1.0f * config.QMin;
            s.qmax = 1.0f * config.QMax;
            s.q = s.last_q = Clamp(config.Quality, s.qmin, s.qmax);
            s.target = do_size_search ? (double)target_size
                     : (target_PSNR > 0.0) ? target_PSNR
                                           : 40.0;  // default, just in case
            s.value = s.last_value = 0.0;
            s.do_size_search = do_size_search;
            return do_size_search;
        }

        static float ComputeNextQ(PassStats s)
        {
            float dq;
            if (s.is_first)
            {
                dq = (s.value > s.target) ? -s.dq : s.dq;
                s.is_first = false;
            }
            else if (s.value != s.last_value)
            {
                double slope = (s.target - s.value) / (s.last_value - s.value);
                dq = (float)(slope * (s.last_q - s.q));
            }
            else
            {
                dq = 0.0f;  // we're done?!
            }
            // Limit variable to avoid large swings.
            s.dq = Clamp(dq, -30.0f, 30.0f);
            s.last_q = s.q;
            s.last_value = s.value;
            s.q = Clamp(s.q + s.dq, s.qmin, s.qmax);
            return s.q;
        }

        //------------------------------------------------------------------------------
        // Tables for level coding

        void ResetStats()
        {
            VP8CalculateLevelCosts();
            proba_nb_skip = 0;
        }

        //------------------------------------------------------------------------------
        // Skip decision probability

        const int SKIP_PROBA_THRESHOLD = 250;  // value below which using skip_proba is OK.

        static int CalcSkipProba(ulong nb, ulong total) => (int)(total != 0 ? (total - nb) * 255 / total : 255);

        // Returns the bit-cost for coding the skip probability.
        int FinalizeSkipProba()
        {
            int nb_mbs = mb_w * mb_h;
            int nb_events = proba_nb_skip;
            int size;
            proba_skip_proba = CalcSkipProba((ulong)nb_events, (ulong)nb_mbs);
            proba_use_skip_proba = proba_skip_proba < SKIP_PROBA_THRESHOLD;
            size = 256;  // 'use_skip_proba' bit
            if (proba_use_skip_proba)
            {
                size += nb_events * VP8BitCost(1, proba_skip_proba) + (nb_mbs - nb_events) * VP8BitCost(0, proba_skip_proba);
                size += 8 * 256;  // cost of signaling the 'skip_proba' itself.
            }
            return size;
        }

        // Collect statistics and deduce probabilities for next coding pass.
        // Return the total bit-cost for coding the probability updates.
        static int CalcTokenProba(int nb, int total) => nb != 0 ? (255 - nb * 255 / total) : 255;

        // Cost of coding 'nb' 1's and 'total-nb' 0's using 'proba' probability.
        static int BranchCost(int nb, int total, int proba) =>
            nb * VP8BitCost(1, proba) + (total - nb) * VP8BitCost(0, proba);

        void ResetTokenStats() => Array.Clear(proba_stats, 0, proba_stats.Length);

        int FinalizeTokenProbas()
        {
            bool has_changed = false;
            int size = 0;
            byte[] proba0 = VP8Tables.CoeffsProba0, update = VP8Tables.CoeffsUpdateProba;
            for (int i = 0; i < NUM_TYPES * NUM_BANDS * NUM_CTX * NUM_PROBAS; ++i)
            {
                uint stats = proba_stats[i];
                int nb = (int)((stats >> 0) & 0xffff);
                int total = (int)((stats >> 16) & 0xffff);
                int update_proba = update[i];
                int old_p = proba0[i];
                int new_p = CalcTokenProba(nb, total);
                int old_cost = BranchCost(nb, total, old_p) + VP8BitCost(0, update_proba);
                int new_cost = BranchCost(nb, total, new_p) + VP8BitCost(1, update_proba) + 8 * 256;
                bool use_new_p = old_cost > new_cost;
                size += VP8BitCost(use_new_p ? 1 : 0, update_proba);
                if (use_new_p)
                {  // only use proba that seem meaningful enough.
                    proba_coeffs[i] = (byte)new_p;
                    has_changed |= new_p != old_p;
                    size += 8 * 256;
                }
                else
                {
                    proba_coeffs[i] = (byte)old_p;
                }
            }
            proba_dirty = has_changed;
            return size;
        }

        //------------------------------------------------------------------------------
        // Finalize Segment probability based on the coding tree

        static int GetProba(int a, int b)
        {
            int total = a + b;
            return (total == 0) ? 255  // that's the default probability.
                                : (255 * a + total / 2) / total;  // rounded proba
        }

        void ResetSegments()
        {
            for (int n = 0; n < mb_w * mb_h; ++n) mb_info[n].segment = 0;
        }

        void SetSegmentProbas()
        {
            Span<int> p = stackalloc int[NUM_MB_SEGMENTS];
            p.Clear();
            for (int n = 0; n < mb_w * mb_h; ++n)
            {
                ++p[mb_info[n].segment];
            }
            if (segment_num_segments > 1)
            {
                byte[] probas = proba_segments;
                probas[0] = (byte)GetProba(p[0] + p[1], p[2] + p[3]);
                probas[1] = (byte)GetProba(p[0], p[1]);
                probas[2] = (byte)GetProba(p[2], p[3]);

                segment_update_map = (probas[0] != 255) || (probas[1] != 255) || (probas[2] != 255) ? 1 : 0;
                if (segment_update_map == 0) ResetSegments();
                segment_size =
                    p[0] * (VP8BitCost(0, probas[0]) + VP8BitCost(0, probas[1])) +
                    p[1] * (VP8BitCost(0, probas[0]) + VP8BitCost(1, probas[1])) +
                    p[2] * (VP8BitCost(1, probas[0]) + VP8BitCost(0, probas[2])) +
                    p[3] * (VP8BitCost(1, probas[0]) + VP8BitCost(1, probas[2]));
            }
            else
            {
                segment_update_map = 0;
                segment_size = 0;
            }
        }

        //------------------------------------------------------------------------------
        // Coefficient coding

        int PutCoeffs(VP8BitWriter bw, int ctx, VP8Residual res)
        {
            int n = res.first;
            // should be prob[VP8EncBands[n]], but it's equivalent for n=0 or 1
            int p = res.prob + (n * NUM_CTX + ctx) * NUM_PROBAS;
            byte[] pc = proba_coeffs;
            short[] coeffs = res.coeffs;
            int co = res.coeffsOff;
            if (bw.PutBit(res.last >= 0 ? 1 : 0, pc[p + 0]) == 0)
            {
                return 0;
            }

            while (n < 16)
            {
                int c = coeffs[co + n++];
                bool sign = c < 0;
                int v = sign ? -c : c;
                if (bw.PutBit(v != 0 ? 1 : 0, pc[p + 1]) == 0)
                {
                    p = res.prob + (VP8EncBands[n] * NUM_CTX + 0) * NUM_PROBAS;
                    continue;
                }
                if (bw.PutBit(v > 1 ? 1 : 0, pc[p + 2]) == 0)
                {
                    p = res.prob + (VP8EncBands[n] * NUM_CTX + 1) * NUM_PROBAS;
                }
                else
                {
                    if (bw.PutBit(v > 4 ? 1 : 0, pc[p + 3]) == 0)
                    {
                        if (bw.PutBit(v != 2 ? 1 : 0, pc[p + 4]) != 0)
                        {
                            bw.PutBit(v == 4 ? 1 : 0, pc[p + 5]);
                        }
                    }
                    else if (bw.PutBit(v > 10 ? 1 : 0, pc[p + 6]) == 0)
                    {
                        if (bw.PutBit(v > 6 ? 1 : 0, pc[p + 7]) == 0)
                        {
                            bw.PutBit(v == 6 ? 1 : 0, 159);
                        }
                        else
                        {
                            bw.PutBit(v >= 9 ? 1 : 0, 165);
                            bw.PutBit((v & 1) == 0 ? 1 : 0, 145);
                        }
                    }
                    else
                    {
                        int mask;
                        byte[] tab;
                        if (v < 3 + (8 << 1))
                        {  // VP8Cat3  (3b)
                            bw.PutBit(0, pc[p + 8]);
                            bw.PutBit(0, pc[p + 9]);
                            v -= 3 + (8 << 0);
                            mask = 1 << 2;
                            tab = VP8Cat3;
                        }
                        else if (v < 3 + (8 << 2))
                        {  // VP8Cat4  (4b)
                            bw.PutBit(0, pc[p + 8]);
                            bw.PutBit(1, pc[p + 9]);
                            v -= 3 + (8 << 1);
                            mask = 1 << 3;
                            tab = VP8Cat4;
                        }
                        else if (v < 3 + (8 << 3))
                        {  // VP8Cat5  (5b)
                            bw.PutBit(1, pc[p + 8]);
                            bw.PutBit(0, pc[p + 10]);
                            v -= 3 + (8 << 2);
                            mask = 1 << 4;
                            tab = VP8Cat5;
                        }
                        else
                        {  // VP8Cat6 (11b)
                            bw.PutBit(1, pc[p + 8]);
                            bw.PutBit(1, pc[p + 10]);
                            v -= 3 + (8 << 3);
                            mask = 1 << 10;
                            tab = VP8Cat6;
                        }
                        int ti = 0;
                        while (mask != 0)
                        {
                            bw.PutBit((v & mask) != 0 ? 1 : 0, tab[ti++]);
                            mask >>= 1;
                        }
                    }
                    p = res.prob + (VP8EncBands[n] * NUM_CTX + 2) * NUM_PROBAS;
                }
                bw.PutBitUniform(sign ? 1 : 0);
                if (n == 16 || bw.PutBit(n <= res.last ? 1 : 0, pc[p + 0]) == 0)
                {
                    return 1;  // EOB
                }
            }
            return 1;
        }

        void CodeResiduals(VP8BitWriter bw, VP8EncIterator it, VP8ModeScore rd)
        {
            VP8Residual res = scratch.res;
            bool i16 = mb_info[it.mb].type == 1;

            it.VP8IteratorNzToBytes();

            if (i16)
            {
                VP8InitResidual(0, 1, res);
                VP8SetResidualCoeffs(rd.y_dc_levels, 0, res);
                it.top_nz[8] = it.left_nz[8] = PutCoeffs(bw, it.top_nz[8] + it.left_nz[8], res);
                VP8InitResidual(1, 0, res);
            }
            else
            {
                VP8InitResidual(0, 3, res);
            }

            // luma-AC
            for (int y = 0; y < 4; ++y)
            {
                for (int x = 0; x < 4; ++x)
                {
                    int ctx = it.top_nz[x] + it.left_nz[y];
                    VP8SetResidualCoeffs(rd.y_ac_levels, (x + y * 4) * 16, res);
                    it.top_nz[x] = it.left_nz[y] = PutCoeffs(bw, ctx, res);
                }
            }

            // U/V
            VP8InitResidual(0, 2, res);
            for (int ch = 0; ch <= 2; ch += 2)
            {
                for (int y = 0; y < 2; ++y)
                {
                    for (int x = 0; x < 2; ++x)
                    {
                        int ctx = it.top_nz[4 + ch + x] + it.left_nz[4 + ch + y];
                        VP8SetResidualCoeffs(rd.uv_levels, (ch * 2 + x + y * 2) * 16, res);
                        it.top_nz[4 + ch + x] = it.left_nz[4 + ch + y] = PutCoeffs(bw, ctx, res);
                    }
                }
            }
            it.VP8IteratorBytesToNz();
        }

        // Same as CodeResiduals, but doesn't actually write anything.
        // Instead, it just records the event distribution.
        void RecordResiduals(VP8EncIterator it, VP8ModeScore rd)
        {
            VP8Residual res = scratch.res;

            it.VP8IteratorNzToBytes();

            if (mb_info[it.mb].type == 1)
            {  // i16x16
                VP8InitResidual(0, 1, res);
                VP8SetResidualCoeffs(rd.y_dc_levels, 0, res);
                it.top_nz[8] = it.left_nz[8] = VP8RecordCoeffs(it.top_nz[8] + it.left_nz[8], res);
                VP8InitResidual(1, 0, res);
            }
            else
            {
                VP8InitResidual(0, 3, res);
            }

            // luma-AC
            for (int y = 0; y < 4; ++y)
            {
                for (int x = 0; x < 4; ++x)
                {
                    int ctx = it.top_nz[x] + it.left_nz[y];
                    VP8SetResidualCoeffs(rd.y_ac_levels, (x + y * 4) * 16, res);
                    it.top_nz[x] = it.left_nz[y] = VP8RecordCoeffs(ctx, res);
                }
            }

            // U/V
            VP8InitResidual(0, 2, res);
            for (int ch = 0; ch <= 2; ch += 2)
            {
                for (int y = 0; y < 2; ++y)
                {
                    for (int x = 0; x < 2; ++x)
                    {
                        int ctx = it.top_nz[4 + ch + x] + it.left_nz[4 + ch + y];
                        VP8SetResidualCoeffs(rd.uv_levels, (ch * 2 + x + y * 2) * 16, res);
                        it.top_nz[4 + ch + x] = it.left_nz[4 + ch + y] = VP8RecordCoeffs(ctx, res);
                    }
                }
            }

            it.VP8IteratorBytesToNz();
        }

        //------------------------------------------------------------------------------
        // Token buffer

        bool RecordTokens(VP8EncIterator it, VP8ModeScore rd, VP8TBuffer tok)
        {
            VP8Residual res = scratch.res;

            it.VP8IteratorNzToBytes();
            if (mb_info[it.mb].type == 1)
            {  // i16x16
                int ctx = it.top_nz[8] + it.left_nz[8];
                VP8InitResidual(0, 1, res);
                VP8SetResidualCoeffs(rd.y_dc_levels, 0, res);
                it.top_nz[8] = it.left_nz[8] = VP8RecordCoeffTokens(ctx, res, tok);
                VP8InitResidual(1, 0, res);
            }
            else
            {
                VP8InitResidual(0, 3, res);
            }

            // luma-AC
            for (int y = 0; y < 4; ++y)
            {
                for (int x = 0; x < 4; ++x)
                {
                    int ctx = it.top_nz[x] + it.left_nz[y];
                    VP8SetResidualCoeffs(rd.y_ac_levels, (x + y * 4) * 16, res);
                    it.top_nz[x] = it.left_nz[y] = VP8RecordCoeffTokens(ctx, res, tok);
                }
            }

            // U/V
            VP8InitResidual(0, 2, res);
            for (int ch = 0; ch <= 2; ch += 2)
            {
                for (int y = 0; y < 2; ++y)
                {
                    for (int x = 0; x < 2; ++x)
                    {
                        int ctx = it.top_nz[4 + ch + x] + it.left_nz[4 + ch + y];
                        VP8SetResidualCoeffs(rd.uv_levels, (ch * 2 + x + y * 2) * 16, res);
                        it.top_nz[4 + ch + x] = it.left_nz[4 + ch + y] = VP8RecordCoeffTokens(ctx, res, tok);
                    }
                }
            }
            it.VP8IteratorBytesToNz();
            return !tok.error;
        }

        //------------------------------------------------------------------------------
        // ExtraInfo map / Debug function (StoreSideInfo / ResetSideInfo): statistics only, not ported.

        static double GetPSNR(ulong mse, ulong size) =>
            (mse > 0 && size > 0) ? 10.0 * Math.Log10(255.0 * 255.0 * size / mse) : 99;

        //------------------------------------------------------------------------------
        //  StatLoop(): only collect statistics (number of skips, token usage, ...).
        //  This is used for deciding optimal probabilities. It also modifies the
        //  quantizer value if some target (size, PSNR) was specified.

        void SetLoopParams(float q)
        {
            // Make sure the quality parameter is inside valid bounds
            q = Clamp(q, 0.0f, 100.0f);

            VP8SetSegmentParams(q);  // setup segment quantizations and filters
            SetSegmentProbas();      // compute segment probabilities

            ResetStats();
        }

        // Returns false if the user aborted. 'size_p0' is partition #0's estimated size.
        bool OneStatPass(int rd_opt, int nb_mbs, int percent_delta, PassStats s, out ulong size_p0)
        {
            size_p0 = 0;
            var it = Iterator();
            ulong size = 0;
            ulong p0 = 0;
            ulong distortion = 0;
            ulong pixel_count = (ulong)nb_mbs * 384;
            VP8ModeScore info = scratch.info;

            SetLoopParams(s.q);
            do
            {
                it.VP8IteratorImport(null);
                if (VP8Decimate(it, info, rd_opt))
                {
                    // Just record the number of skips and act like skip_proba is not used.
                    ++proba_nb_skip;
                }
                RecordResiduals(it, info);
                size += (ulong)(info.R + info.H);
                p0 += (ulong)info.H;
                distortion += (ulong)info.D;
                if (percent_delta != 0 && !it.VP8IteratorProgress(percent_delta))
                {
                    return false;
                }
                it.VP8IteratorSaveBoundary();
            } while (it.VP8IteratorNext() && --nb_mbs > 0);

            p0 += (ulong)segment_size;
            if (s.do_size_search)
            {
                size += (ulong)FinalizeSkipProba();
                size += (ulong)FinalizeTokenProbas();
                size = ((size + p0 + 1024) >> 11) + HEADER_SIZE_ESTIMATE;
                s.value = (double)size;
            }
            else
            {
                s.value = GetPSNR(distortion, pixel_count);
            }
            size_p0 = p0;
            return true;
        }

        VP8EncIterator? iterator_;

        // One iterator, re-initialized like the C's stack VP8EncIterator for each loop.
        VP8EncIterator Iterator()
        {
            if (iterator_ == null) iterator_ = new VP8EncIterator(this);
            else iterator_.VP8IteratorInit();
            return iterator_;
        }

        bool StatLoop()
        {
            int m = method;
            bool ds = do_search;
            bool fast_probe = (m == 0 || m == 3) && !ds;
            int num_pass_left = config.Pass;
            const int task_percent = 20;
            int percent_per_pass = (task_percent + num_pass_left / 2) / num_pass_left;
            int final_percent = percent + task_percent;
            int rd_opt = (m >= 3 || ds) ? RD_OPT_BASIC : RD_OPT_NONE;
            int nb_mbs = mb_w * mb_h;
            var stats = new PassStats();

            InitPassStats(stats);
            ResetTokenStats();

            // Fast mode: quick analysis pass over few mbs. Better than nothing.
            if (fast_probe)
            {
                if (m == 3)
                {  // we need more stats for method 3 to be reliable.
                    nb_mbs = (nb_mbs > 200) ? nb_mbs >> 1 : 100;
                }
                else
                {
                    nb_mbs = (nb_mbs > 200) ? nb_mbs >> 2 : 50;
                }
            }

            while (num_pass_left-- > 0)
            {
                bool is_last_pass = (Math.Abs(stats.dq) <= DQ_LIMIT) || (num_pass_left == 0) || (max_i4_header_bits == 0);
                if (!OneStatPass(rd_opt, nb_mbs, percent_per_pass, stats, out ulong size_p0))
                {
                    return false;
                }
                if (max_i4_header_bits > 0 && size_p0 > PARTITION0_SIZE_LIMIT)
                {
                    ++num_pass_left;
                    max_i4_header_bits >>= 1;  // strengthen header bit limitation...
                    continue;                  // ...and start over
                }
                if (is_last_pass)
                {
                    break;
                }
                // If no target size: just do several pass without changing 'q'
                if (ds)
                {
                    ComputeNextQ(stats);
                    if (Math.Abs(stats.dq) <= DQ_LIMIT) break;
                }
            }
            if (!ds || !stats.do_size_search)
            {
                // Need to finalize probas now, since it wasn't done during the search.
                FinalizeSkipProba();
                FinalizeTokenProbas();
            }
            VP8CalculateLevelCosts();  // finalize costs
            return pic.ReportProgress(final_percent, ref percent);
        }

        //------------------------------------------------------------------------------
        // Main loops
        //

        static readonly byte[] kAverageBytesPerMB = { 50, 24, 16, 9, 7, 5, 3, 2 };

        bool InitBitWriters()
        {
            bool ok = true;
            int average_bytes_per_MB = kAverageBytesPerMB[base_quant >> 4];
            int bytes_per_parts = mb_w * mb_h * average_bytes_per_MB / num_parts;
            for (int p = 0; ok && p < num_parts; ++p)
            {
                ok = parts[p].Init(bytes_per_parts);
            }
            if (!ok)
            {
                VP8EncFreeBitWriters();  // malloc error occurred
                return pic.SetError(WebPEncodeError.OutOfMemory);
            }
            return ok;
        }

        bool PostLoopFinalize(VP8EncIterator it, bool ok)
        {
            if (ok)
            {  // Finalize the partitions, check for extra errors.
                for (int p = 0; p < num_parts; ++p)
                {
                    parts[p].Finish();
                    ok &= !parts[p].error;
                }
            }

            if (ok)
            {  // All good. Finish up.
                VP8AdjustFilterStrength(it);  // ...and store filter stats.
            }
            else
            {
                // Something bad happened -> need to do some memory cleanup.
                VP8EncFreeBitWriters();
                return pic.SetError(WebPEncodeError.OutOfMemory);
            }
            return ok;
        }

        //------------------------------------------------------------------------------
        //  VP8EncLoop(): does the final bitstream coding.

        static void ResetAfterSkip(VP8Encoder enc, VP8EncIterator it)
        {
            if (enc.mb_info[it.mb].type == 1)
            {
                enc.nz[it.nz] = 0;  // reset all predictors
                it.left_nz[8] = 0;
            }
            else
            {
                enc.nz[it.nz] &= (1 << 24);  // preserve the dc_nz bit
            }
        }

        bool VP8EncLoop()
        {
            bool ok = true;

            if (!StatLoop()) return false;  // stats-collection loop

            if (!InitBitWriters()) return false;
            var it = Iterator();
            VP8InitFilter(it);
            VP8ModeScore info = scratch.info;
            do
            {
                bool dont_use_skip = !proba_use_skip_proba;
                int rd_opt = rd_opt_level;

                it.VP8IteratorImport(null);
                // Warning! order is important: first call VP8Decimate() and
                // *then* decide how to code the skip decision if there's one.
                if (!VP8Decimate(it, info, rd_opt) || dont_use_skip)
                {
                    CodeResiduals(it.bw, it, info);
                    if (it.bw.error)
                    {
                        // enc->pic->error_code is set in PostLoopFinalize().
                        ok = false;
                        break;
                    }
                }
                else
                {  // reset predictors after a skip
                    ResetAfterSkip(this, it);
                }
                VP8StoreFilterStats(it);
                ok = it.VP8IteratorProgress(20);
                it.VP8IteratorSaveBoundary();
            } while (ok && it.VP8IteratorNext());

            return PostLoopFinalize(it, ok);
        }

        //------------------------------------------------------------------------------
        // Single pass using Token Buffer.

        const int MIN_COUNT = 96;  // minimum number of macroblocks before updating stats

        bool VP8EncTokenLoop()
        {
            // Roughly refresh the proba eight times per pass
            int max_count = (mb_w * mb_h) >> 3;
            int num_pass_left = config.Pass;
            int remaining_progress = 40;  // percents
            bool ds = do_search;
            VP8EncIterator it = null!;
            int rd_opt = rd_opt_level;
            ulong pixel_count = (ulong)mb_w * (ulong)mb_h * 384;
            var stats = new PassStats();
            bool ok = true;
            VP8ModeScore info = scratch.info;

            InitPassStats(stats);
            if (max_count < MIN_COUNT) max_count = MIN_COUNT;

            while (ok && num_pass_left-- > 0)
            {
                bool is_last_pass = (Math.Abs(stats.dq) <= DQ_LIMIT) || (num_pass_left == 0) || (max_i4_header_bits == 0);
                ulong size_p0 = 0;
                ulong distortion = 0;
                int cnt = max_count;
                // The final number of passes is not trivial to know in advance.
                int pass_progress = remaining_progress / (2 + num_pass_left);
                remaining_progress -= pass_progress;
                it = Iterator();
                SetLoopParams(stats.q);
                if (is_last_pass)
                {
                    ResetTokenStats();
                    VP8InitFilter(it);  // don't collect stats until last pass (too costly)
                }
                tokens.Clear();
                do
                {
                    it.VP8IteratorImport(null);
                    if (--cnt < 0)
                    {
                        FinalizeTokenProbas();
                        VP8CalculateLevelCosts();  // refresh cost tables for rd-opt
                        cnt = max_count;
                    }
                    VP8Decimate(it, info, rd_opt);
                    ok = RecordTokens(it, info, tokens);
                    if (!ok)
                    {
                        pic.SetError(WebPEncodeError.OutOfMemory);
                        break;
                    }
                    size_p0 += (ulong)info.H;
                    distortion += (ulong)info.D;
                    if (is_last_pass)
                    {
                        VP8StoreFilterStats(it);
                        ok = it.VP8IteratorProgress(pass_progress);
                    }
                    it.VP8IteratorSaveBoundary();
                } while (ok && it.VP8IteratorNext());
                if (!ok) break;

                size_p0 += (ulong)segment_size;
                if (stats.do_size_search)
                {
                    ulong size = (ulong)FinalizeTokenProbas();
                    size += tokens.EstimateTokenSize(proba_coeffs);
                    size = (size + size_p0 + 1024) >> 11;  // -> size in bytes
                    size += HEADER_SIZE_ESTIMATE;
                    stats.value = (double)size;
                }
                else
                {  // compute and store PSNR
                    stats.value = GetPSNR(distortion, pixel_count);
                }

                if (max_i4_header_bits > 0 && size_p0 > PARTITION0_SIZE_LIMIT)
                {
                    ++num_pass_left;
                    max_i4_header_bits >>= 1;  // strengthen header bit limitation...
                    continue;                  // ...and start over
                }
                if (is_last_pass)
                {
                    break;  // done
                }
                if (ds)
                {
                    ComputeNextQ(stats);  // Adjust q
                }
            }
            if (ok)
            {
                if (!stats.do_size_search)
                {
                    FinalizeTokenProbas();
                }
                ok = InitBitWriters();
                if (ok) tokens.EmitTokens(parts[0], proba_coeffs);
            }
            ok = ok && pic.ReportProgress(percent + remaining_progress, ref percent);
            return PostLoopFinalize(it, ok);
        }
    }
}
