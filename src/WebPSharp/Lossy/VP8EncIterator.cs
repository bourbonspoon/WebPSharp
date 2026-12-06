// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/iterator_enc.c (VP8EncIterator).
// The four work buffers (yuv_in, yuv_out, yuv_out2, yuv_p) live in one array, addressed by offsets, so
// that swapping yuv_out and yuv_out2 is swapping two ints.

using System;
using static WebPSharp.Lossy.VP8EncDsp;

namespace WebPSharp.Lossy
{
    internal sealed class VP8EncIterator
    {
        public int x, y;                    // current macroblock
        public readonly byte[] yuv = new byte[3 * YUV_SIZE_ENC + PRED_SIZE_ENC];
        public int yuv_in, yuv_out, yuv_out2, yuv_p;  // offsets in yuv: input, output, scratch, predictions
        public readonly VP8Encoder enc;
        public int mb;                      // index of the current macroblock in enc.mb_info
        public VP8BitWriter bw = null!;     // current bit-writer
        public int preds;                   // offset of the intra mode predictors (4x4 blocks) in enc.preds
        public int nz;                      // index of the non-zero pattern in enc.nz (C's it->nz is enc.nz + nz)
        public readonly byte[] i4_boundary = new byte[40];  // 32+5 boundary samples needed by intra4x4
        public int i4_top;                  // offset of the top samples in i4_boundary
        public int i4;                      // current intra4x4 mode being tested
        public readonly int[] top_nz = new int[9];   // top-non-zero context.
        public readonly int[] left_nz = new int[9];  // left-non-zero. left_nz[8] is independent.
        public bool do_trellis;             // if true, perform extra level optimisation
        public int count_down;              // number of mb still to be processed
        public int count_down0;             // starting counter value (for progress)
        public int percent0;                // saved initial progress percent

        public readonly double[]? lf_stats;  // filter stats (borrowed from enc)
        public readonly sbyte[]? top_derr;   // diffusion error (borrowed from enc), [mb_w][2][2]
        public readonly sbyte[] left_derr = new sbyte[2 * 2];  // left error diffusion (u/v)

        // y_left / u_left / v_left: one buffer, each with a [-1] sample.
        public readonly byte[] left = new byte[1 + 16 + 16 + 16 + 16];
        public const int y_left = 1, u_left = y_left + 16 + 16, v_left = u_left + 16;

        // top luma samples at position 'x' and top u/v samples: enc.y_top, or the analysis' tmp_32.
        public byte[] topBuf = null!;
        public int y_top, uv_top;

        public VP8EncIterator(VP8Encoder enc)
        {
            this.enc = enc;
            lf_stats = enc.lf_stats;
            top_derr = enc.top_derr;
            VP8IteratorInit();
        }

        public void VP8IteratorInit()
        {
            percent0 = enc.percent;
            yuv_in = 0;
            yuv_out = yuv_in + YUV_SIZE_ENC;
            yuv_out2 = yuv_out + YUV_SIZE_ENC;
            yuv_p = yuv_out2 + YUV_SIZE_ENC;
            VP8IteratorReset();
        }

        void InitLeft()
        {
            left[y_left - 1] = left[u_left - 1] = left[v_left - 1] = (byte)((y > 0) ? 129 : 127);
            for (int i = 0; i < 16; ++i) left[y_left + i] = 129;
            for (int i = 0; i < 8; ++i) left[u_left + i] = 129;
            for (int i = 0; i < 8; ++i) left[v_left + i] = 129;
            left_nz[8] = 0;
            if (top_derr != null) Array.Clear(left_derr, 0, 4);
        }

        void InitTop()
        {
            int top_size = enc.mb_w * 16;
            byte[] t = enc.y_top;
            for (int i = 0; i < 2 * top_size; ++i) t[i] = 127;
            Array.Clear(enc.nz, 1, enc.mb_w);
            if (enc.top_derr != null) Array.Clear(enc.top_derr, 0, enc.mb_w * 4);
        }

        public void VP8IteratorSetRow(int row)
        {
            x = 0;
            y = row;
            bw = enc.parts[row & (enc.num_parts - 1)];
            preds = enc.predsBase + row * 4 * enc.preds_w;
            nz = 1;
            mb = row * enc.mb_w;
            topBuf = enc.y_top;
            y_top = 0;
            uv_top = enc.uv_top;
            InitLeft();
        }

        void VP8IteratorReset()
        {
            VP8IteratorSetRow(0);
            VP8IteratorSetCountDown(enc.mb_w * enc.mb_h);  // default
            InitTop();
            do_trellis = false;
        }

        public void VP8IteratorSetCountDown(int count) { count_down = count_down0 = count; }

        /// <summary>Reports progress, from percent0 up to percent0 + delta as the macroblocks get done. False on abort.</summary>
        public bool VP8IteratorProgress(int delta)
        {
            if (delta != 0 && enc.pic.HasProgressHook)
            {
                int done = count_down0 - count_down;
                int percent = (count_down0 <= 0) ? percent0 : percent0 + delta * done / count_down0;
                // WebPSharp: the token is checked per macroblock too, as the hook only runs when the percent changes.
                return enc.pic.ReportProgress(percent, ref enc.percent) && enc.pic.KeepGoing();
            }
            return true;
        }

        public bool VP8IteratorIsDone() => count_down <= 0;

        // Import the source samples into the cache. Takes care of replicating boundary pixels if necessary.

        static void ImportBlock(byte[] src, int s, int src_stride, byte[] dst, int d, int w, int h, int size)
        {
            for (int i = 0; i < h; ++i)
            {
                Buffer.BlockCopy(src, s, dst, d, w);
                if (w < size)
                {
                    byte v = dst[d + w - 1];
                    for (int k = w; k < size; ++k) dst[d + k] = v;
                }
                d += BPS;
                s += src_stride;
            }
            for (int i = h; i < size; ++i)
            {
                Buffer.BlockCopy(dst, d - BPS, dst, d, size);
                d += BPS;
            }
        }

        static void ImportLine(byte[] src, int s, int src_stride, byte[] dst, int d, int len, int total_len)
        {
            int i;
            for (i = 0; i < len; ++i, s += src_stride) dst[d + i] = src[s];
            for (; i < total_len; ++i) dst[d + i] = dst[d + len - 1];
        }

        /// <summary>VP8IteratorImport. tmp_32 != null (analysis) also imports the left/top borders from the source.</summary>
        public void VP8IteratorImport(byte[]? tmp_32)
        {
            WebPSharp.Encoder.WebPPicture pic = enc.pic;
            byte[] py = pic.Y!, pu = pic.U!, pv = pic.V!;
            int ysrc = (y * pic.YStride + x) * 16;
            int usrc = (y * pic.UVStride + x) * 8;
            int vsrc = (y * pic.UVStride + x) * 8;
            int w = Math.Min(pic.Width - x * 16, 16);
            int h = Math.Min(pic.Height - y * 16, 16);
            int uv_w = (w + 1) >> 1;
            int uv_h = (h + 1) >> 1;

            ImportBlock(py, ysrc, pic.YStride, yuv, yuv_in + Y_OFF_ENC, w, h, 16);
            ImportBlock(pu, usrc, pic.UVStride, yuv, yuv_in + U_OFF_ENC, uv_w, uv_h, 8);
            ImportBlock(pv, vsrc, pic.UVStride, yuv, yuv_in + V_OFF_ENC, uv_w, uv_h, 8);

            if (tmp_32 == null) return;

            // Import source (uncompressed) samples into boundary.
            if (x == 0)
            {
                InitLeft();
            }
            else
            {
                if (y == 0)
                {
                    left[y_left - 1] = left[u_left - 1] = left[v_left - 1] = 127;
                }
                else
                {
                    left[y_left - 1] = py[ysrc - 1 - pic.YStride];
                    left[u_left - 1] = pu[usrc - 1 - pic.UVStride];
                    left[v_left - 1] = pv[vsrc - 1 - pic.UVStride];
                }
                ImportLine(py, ysrc - 1, pic.YStride, left, y_left, h, 16);
                ImportLine(pu, usrc - 1, pic.UVStride, left, u_left, uv_h, 8);
                ImportLine(pv, vsrc - 1, pic.UVStride, left, v_left, uv_h, 8);
            }

            topBuf = tmp_32;
            y_top = 0;
            uv_top = 16;
            if (y == 0)
            {
                for (int i = 0; i < 32; ++i) tmp_32[i] = 127;
            }
            else
            {
                ImportLine(py, ysrc - pic.YStride, 1, tmp_32, 0, w, 16);
                ImportLine(pu, usrc - pic.UVStride, 1, tmp_32, 16, uv_w, 8);
                ImportLine(pv, vsrc - pic.UVStride, 1, tmp_32, 16 + 8, uv_w, 8);
            }
        }

        // VP8IteratorExport: only for config->show_compressed, which WebPSharp doesn't have.

        // Non-zero context setup/teardown

        static int BIT(uint nzv, int n) => (int)((nzv >> n) & 1);

        public void VP8IteratorNzToBytes()
        {
            uint tnz = enc.nz[nz], lnz = enc.nz[nz - 1];
            top_nz[0] = BIT(tnz, 12);
            top_nz[1] = BIT(tnz, 13);
            top_nz[2] = BIT(tnz, 14);
            top_nz[3] = BIT(tnz, 15);
            // Top-U
            top_nz[4] = BIT(tnz, 18);
            top_nz[5] = BIT(tnz, 19);
            // Top-V
            top_nz[6] = BIT(tnz, 22);
            top_nz[7] = BIT(tnz, 23);
            // DC
            top_nz[8] = BIT(tnz, 24);

            // left-Y
            left_nz[0] = BIT(lnz, 3);
            left_nz[1] = BIT(lnz, 7);
            left_nz[2] = BIT(lnz, 11);
            left_nz[3] = BIT(lnz, 15);
            // left-U
            left_nz[4] = BIT(lnz, 17);
            left_nz[5] = BIT(lnz, 19);
            // left-V
            left_nz[6] = BIT(lnz, 21);
            left_nz[7] = BIT(lnz, 23);
            // left-DC is special, iterated separately
        }

        public void VP8IteratorBytesToNz()
        {
            uint n = 0;
            // top
            n |= (uint)((top_nz[0] << 12) | (top_nz[1] << 13));
            n |= (uint)((top_nz[2] << 14) | (top_nz[3] << 15));
            n |= (uint)((top_nz[4] << 18) | (top_nz[5] << 19));
            n |= (uint)((top_nz[6] << 22) | (top_nz[7] << 23));
            n |= (uint)(top_nz[8] << 24);  // we propagate the _top_ bit, esp. for intra4
            // left
            n |= (uint)((left_nz[0] << 3) | (left_nz[1] << 7));
            n |= (uint)(left_nz[2] << 11);
            n |= (uint)((left_nz[4] << 17) | (left_nz[6] << 21));
            enc.nz[nz] = n;
        }

        // Advance to the next position, doing the bookkeeping.

        public void VP8IteratorSaveBoundary()
        {
            int ysrc = yuv_out + Y_OFF_ENC;
            int uvsrc = yuv_out + U_OFF_ENC;
            if (x < enc.mb_w - 1)
            {  // left
                for (int i = 0; i < 16; ++i)
                {
                    left[y_left + i] = yuv[ysrc + 15 + i * BPS];
                }
                for (int i = 0; i < 8; ++i)
                {
                    left[u_left + i] = yuv[uvsrc + 7 + i * BPS];
                    left[v_left + i] = yuv[uvsrc + 15 + i * BPS];
                }
                // top-left (before 'top'!)
                left[y_left - 1] = topBuf[y_top + 15];
                left[u_left - 1] = topBuf[uv_top + 0 + 7];
                left[v_left - 1] = topBuf[uv_top + 8 + 7];
            }
            if (y < enc.mb_h - 1)
            {  // top
                Buffer.BlockCopy(yuv, ysrc + 15 * BPS, topBuf, y_top, 16);
                Buffer.BlockCopy(yuv, uvsrc + 7 * BPS, topBuf, uv_top, 8 + 8);
            }
        }

        public bool VP8IteratorNext()
        {
            if (++x == enc.mb_w)
            {
                VP8IteratorSetRow(++y);
            }
            else
            {
                preds += 4;
                mb += 1;
                nz += 1;
                y_top += 16;
                uv_top += 16;
            }
            return 0 < --count_down;
        }

        // Helper functions to set mode properties

        public void VP8SetIntra16Mode(int mode)
        {
            int p = preds;
            byte m = (byte)mode;
            for (int yy = 0; yy < 4; ++yy)
            {
                enc.preds[p] = m; enc.preds[p + 1] = m; enc.preds[p + 2] = m; enc.preds[p + 3] = m;
                p += enc.preds_w;
            }
            enc.mb_info[mb].type = 1;
        }

        public void VP8SetIntra4Mode(byte[] modes)
        {
            int p = preds;
            for (int yy = 0, m = 0; yy < 4; ++yy, m += 4)
            {
                Buffer.BlockCopy(modes, m, enc.preds, p, 4);
                p += enc.preds_w;
            }
            enc.mb_info[mb].type = 0;
        }

        public void VP8SetIntraUVMode(int mode) => enc.mb_info[mb].uv_mode = (byte)mode;

        public void VP8SetSkip(bool skip) => enc.mb_info[mb].skip = (byte)(skip ? 1 : 0);

        public void VP8SetSegment(int segment) => enc.mb_info[mb].segment = (byte)segment;

        // Intra4x4 sub-blocks iteration
        //
        //  We store and update the boundary samples into an array of 37 pixels. They
        //  are updated as we iterate and reconstructs each intra4x4 blocks in turn.
        //  The position of the samples has the following snake pattern:
        //
        // 16|17 18 19 20|21 22 23 24|25 26 27 28|29 30 31 32|33 34 35 36  <- Top-right
        // --+-----------+-----------+-----------+-----------+
        // 15|         19|         23|         27|         31|
        // 14|         18|         22|         26|         30|
        // 13|         17|         21|         25|         29|
        // 12|13 14 15 16|17 18 19 20|21 22 23 24|25 26 27 28|
        // --+-----------+-----------+-----------+-----------+
        // 11|         15|         19|         23|         27|
        // 10|         14|         18|         22|         26|
        //  9|         13|         17|         21|         25|
        //  8| 9 10 11 12|13 14 15 16|17 18 19 20|21 22 23 24|
        // --+-----------+-----------+-----------+-----------+
        //  7|         11|         15|         19|         23|
        //  6|         10|         14|         18|         22|
        //  5|          9|         13|         17|         21|
        //  4| 5  6  7  8| 9 10 11 12|13 14 15 16|17 18 19 20|
        // --+-----------+-----------+-----------+-----------+
        //  3|          7|         11|         15|         19|
        //  2|          6|         10|         14|         18|
        //  1|          5|          9|         13|         17|
        //  0| 1  2  3  4| 5  6  7  8| 9 10 11 12|13 14 15 16|
        // --+-----------+-----------+-----------+-----------+

        static readonly byte[] VP8TopLeftI4 = { 17, 21, 25, 29, 13, 17, 21, 25, 9, 13, 17, 21, 5, 9, 13, 17 };

        public void VP8IteratorStartI4()
        {
            i4 = 0;  // first 4x4 sub-block
            i4_top = VP8TopLeftI4[0];

            // Import the boundary samples
            for (int i = 0; i < 17; ++i)
            {  // left
                i4_boundary[i] = left[y_left + 15 - i];
            }
            for (int i = 0; i < 16; ++i)
            {  // top
                i4_boundary[17 + i] = topBuf[y_top + i];
            }
            // top-right samples have a special case on the far right of the picture
            if (x < enc.mb_w - 1)
            {
                for (int i = 16; i < 16 + 4; ++i)
                {
                    i4_boundary[17 + i] = topBuf[y_top + i];
                }
            }
            else
            {  // else, replicate the last valid pixel four times
                for (int i = 16; i < 16 + 4; ++i)
                {
                    i4_boundary[17 + i] = i4_boundary[17 + 15];
                }
            }
            VP8IteratorNzToBytes();  // import the non-zero context
        }

        /// <summary>VP8IteratorRotateI4: yuv_out is an offset in yuv.</summary>
        public bool VP8IteratorRotateI4(int yuv_out_off)
        {
            int blk = yuv_out_off + VP8EncDsp.VP8DspScan[i4];
            int top = i4_top;
            // Update the cache with 7 fresh samples
            for (int i = 0; i <= 3; ++i)
            {
                i4_boundary[top - 4 + i] = yuv[blk + i + 3 * BPS];  // store future top samples
            }
            if ((i4 & 3) != 3)
            {  // if not on the right sub-blocks #3, #7, #11, #15
                for (int i = 0; i <= 2; ++i)
                {  // store future left samples
                    i4_boundary[top + i] = yuv[blk + 3 + (2 - i) * BPS];
                }
            }
            else
            {  // else replicate top-right samples, as says the specs.
                for (int i = 0; i <= 3; ++i)
                {
                    i4_boundary[top + i] = i4_boundary[top + i + 4];
                }
            }
            // move pointers to next sub-block
            ++i4;
            if (i4 == 16)
            {  // we're done
                return false;
            }
            i4_top = VP8TopLeftI4[i4];
            return true;
        }
    }
}
