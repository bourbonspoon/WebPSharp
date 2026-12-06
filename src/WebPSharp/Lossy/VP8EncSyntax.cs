// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2011 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/enc/syntax_enc.c (headers, partition 0 and the RIFF/VP8X/ALPH/VP8 container)
// and src/enc/tree_enc.c (default probabilities, intra mode coding, probability updates).

using System;
using WebPSharp.Encoder;
using static WebPSharp.Lossy.VP8Tables;

namespace WebPSharp.Lossy
{
    internal sealed partial class VP8Encoder
    {
        const int TAG_SIZE = 4;
        const int CHUNK_HEADER_SIZE = 8;
        const int RIFF_HEADER_SIZE = 12;
        const int VP8_FRAME_HEADER_SIZE = 10;
        const int VP8X_CHUNK_SIZE = 10;
        const int VP8_MAX_PARTITION0_SIZE = 1 << 19;  // max size of mode partition
        const int VP8_MAX_PARTITION_SIZE = 1 << 24;   // max size for token partition
        const uint VP8_SIGNATURE = 0x9d012a;
        const uint ALPHA_FLAG = 0x00000010;

        //------------------------------------------------------------------------------
        // tree_enc.c

        void VP8DefaultProbas()
        {
            proba_use_skip_proba = false;
            proba_segments[0] = proba_segments[1] = proba_segments[2] = 255;
            Buffer.BlockCopy(CoeffsProba0, 0, proba_coeffs, 0, proba_coeffs.Length);
            // Note: we could hard-code the level_costs corresponding to VP8CoeffsProba0,
            // but that's ~11k of static data. Better call VP8CalculateLevelCost() later.
            proba_dirty = true;
        }

        static int PutI4Mode(VP8BitWriter bw, int mode, int prob)
        {
            byte[] pr = kBModesProba;
            if (bw.PutBit(mode != B_DC_PRED ? 1 : 0, pr[prob + 0]) != 0)
            {
                if (bw.PutBit(mode != B_TM_PRED ? 1 : 0, pr[prob + 1]) != 0)
                {
                    if (bw.PutBit(mode != B_VE_PRED ? 1 : 0, pr[prob + 2]) != 0)
                    {
                        if (bw.PutBit(mode >= B_LD_PRED ? 1 : 0, pr[prob + 3]) == 0)
                        {
                            if (bw.PutBit(mode != B_HE_PRED ? 1 : 0, pr[prob + 4]) != 0)
                            {
                                bw.PutBit(mode != B_RD_PRED ? 1 : 0, pr[prob + 5]);
                            }
                        }
                        else
                        {
                            if (bw.PutBit(mode != B_LD_PRED ? 1 : 0, pr[prob + 6]) != 0)
                            {
                                if (bw.PutBit(mode != B_VL_PRED ? 1 : 0, pr[prob + 7]) != 0)
                                {
                                    bw.PutBit(mode != B_HD_PRED ? 1 : 0, pr[prob + 8]);
                                }
                            }
                        }
                    }
                }
            }
            return mode;
        }

        static void PutI16Mode(VP8BitWriter bw, int mode)
        {
            if (bw.PutBit((mode == TM_PRED || mode == H_PRED) ? 1 : 0, 156) != 0)
            {
                bw.PutBit(mode == TM_PRED ? 1 : 0, 128);  // TM or HE
            }
            else
            {
                bw.PutBit(mode == V_PRED ? 1 : 0, 163);  // VE or DC
            }
        }

        static void PutUVMode(VP8BitWriter bw, int uv_mode)
        {
            if (bw.PutBit(uv_mode != DC_PRED ? 1 : 0, 142) != 0)
            {
                if (bw.PutBit(uv_mode != V_PRED ? 1 : 0, 114) != 0)
                {
                    bw.PutBit(uv_mode != H_PRED ? 1 : 0, 183);  // else: TM_PRED
                }
            }
        }

        static void PutSegment(VP8BitWriter bw, int s, byte[] p)
        {
            int o = 0;
            if (bw.PutBit(s >= 2 ? 1 : 0, p[0]) != 0) o = 1;
            bw.PutBit(s & 1, p[o + 1]);
        }

        void VP8CodeIntraModes()
        {
            var it = Iterator();
            do
            {
                ref VP8MBInfo m = ref mb_info[it.mb];
                int p = it.preds;
                if (segment_update_map != 0)
                {
                    PutSegment(bw, m.segment, proba_segments);
                }
                if (proba_use_skip_proba)
                {
                    bw.PutBit(m.skip, proba_skip_proba);
                }
                if (bw.PutBit(m.type != 0 ? 1 : 0, 145) != 0)
                {  // i16x16
                    PutI16Mode(bw, preds[p]);
                }
                else
                {
                    int top_pred = p - preds_w;
                    for (int y = 0; y < 4; ++y)
                    {
                        int left = preds[p - 1];
                        for (int x = 0; x < 4; ++x)
                        {
                            int probas = (preds[top_pred + x] * NUM_BMODES + left) * (NUM_BMODES - 1);
                            left = PutI4Mode(bw, preds[p + x], probas);
                        }
                        top_pred = p;
                        p += preds_w;
                    }
                }
                PutUVMode(bw, m.uv_mode);
            } while (it.VP8IteratorNext());
        }

        void VP8WriteProbas()
        {
            for (int i = 0; i < NUM_TYPES * NUM_BANDS * NUM_CTX * NUM_PROBAS; ++i)
            {
                byte p0 = proba_coeffs[i];
                int update = p0 != CoeffsProba0[i] ? 1 : 0;
                if (bw.PutBit(update, CoeffsUpdateProba[i]) != 0)
                {
                    bw.PutBits(p0, 8);
                }
            }
            if (bw.PutBitUniform(proba_use_skip_proba ? 1 : 0) != 0)
            {
                bw.PutBits((uint)proba_skip_proba, 8);
            }
        }

        //------------------------------------------------------------------------------
        // syntax_enc.c

        bool IsVP8XNeeded() => has_alpha;  // Currently the only case when VP8X is needed.

        static void PutLE32(byte[] b, int o, uint v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24);
        }

        static void PutLE24(byte[] b, int o, uint v)
        {
            b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16);
        }

        static void PutRIFFHeader(WebPWriter w, uint riff_size)
        {
            byte[] riff = { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' };
            PutLE32(riff, TAG_SIZE, riff_size);
            w.Write(riff, 0, riff.Length);
        }

        void PutVP8XHeader(WebPWriter w)
        {
            byte[] vp8x = new byte[CHUNK_HEADER_SIZE + VP8X_CHUNK_SIZE];
            vp8x[0] = (byte)'V'; vp8x[1] = (byte)'P'; vp8x[2] = (byte)'8'; vp8x[3] = (byte)'X';
            uint flags = 0;
            if (has_alpha)
            {
                flags |= ALPHA_FLAG;
            }
            PutLE32(vp8x, TAG_SIZE, VP8X_CHUNK_SIZE);
            PutLE32(vp8x, CHUNK_HEADER_SIZE, flags);
            PutLE24(vp8x, CHUNK_HEADER_SIZE + 4, (uint)(pic.Width - 1));
            PutLE24(vp8x, CHUNK_HEADER_SIZE + 7, (uint)(pic.Height - 1));
            w.Write(vp8x, 0, vp8x.Length);
        }

        void PutAlphaChunk(WebPWriter w)
        {
            byte[] hdr = { (byte)'A', (byte)'L', (byte)'P', (byte)'H', 0, 0, 0, 0 };
            byte[] a = alpha_data!;
            PutLE32(hdr, TAG_SIZE, (uint)a.Length);
            w.Write(hdr, 0, hdr.Length);
            w.Write(a, 0, a.Length);
            // Padding.
            if ((a.Length & 1) != 0) w.Write(new byte[1], 0, 1);
        }

        static void PutVP8Header(WebPWriter w, uint vp8_size)
        {
            byte[] hdr = { (byte)'V', (byte)'P', (byte)'8', (byte)' ', 0, 0, 0, 0 };
            PutLE32(hdr, TAG_SIZE, vp8_size);
            w.Write(hdr, 0, hdr.Length);
        }

        bool PutVP8FrameHeader(WebPWriter w, int prof, int size0)
        {
            byte[] hdr = new byte[VP8_FRAME_HEADER_SIZE];
            if (size0 >= VP8_MAX_PARTITION0_SIZE)
            {  // partition #0 is too big to fit
                return pic.SetError(WebPEncodeError.Partition0Overflow);
            }

            // Paragraph 9.1.
            uint bits = 0                           // keyframe (1b)
                        | ((uint)prof << 1)          // profile (3b)
                        | (1 << 4)                   // visible (1b)
                        | ((uint)size0 << 5);        // partition length (19b)
            hdr[0] = (byte)((bits >> 0) & 0xff);
            hdr[1] = (byte)((bits >> 8) & 0xff);
            hdr[2] = (byte)((bits >> 16) & 0xff);
            // signature
            hdr[3] = (byte)((VP8_SIGNATURE >> 16) & 0xff);
            hdr[4] = (byte)((VP8_SIGNATURE >> 8) & 0xff);
            hdr[5] = (byte)((VP8_SIGNATURE >> 0) & 0xff);
            // dimensions
            hdr[6] = (byte)(pic.Width & 0xff);
            hdr[7] = (byte)(pic.Width >> 8);
            hdr[8] = (byte)(pic.Height & 0xff);
            hdr[9] = (byte)(pic.Height >> 8);

            w.Write(hdr, 0, hdr.Length);
            return true;
        }

        // WebP Headers.
        bool PutWebPHeaders(WebPWriter w, int size0, uint vp8_size, uint riff_size)
        {
            // RIFF header.
            PutRIFFHeader(w, riff_size);

            // VP8X.
            if (IsVP8XNeeded())
            {
                PutVP8XHeader(w);
            }

            // Alpha.
            if (has_alpha)
            {
                PutAlphaChunk(w);
            }

            // VP8 header.
            PutVP8Header(w, vp8_size);

            // VP8 frame header.
            return PutVP8FrameHeader(w, profile, size0);
        }

        // Segmentation header
        void PutSegmentHeader(VP8BitWriter b)
        {
            if (b.PutBitUniform(segment_num_segments > 1 ? 1 : 0) != 0)
            {
                // We always 'update' the quant and filter strength values
                const int update_data = 1;
                b.PutBitUniform(segment_update_map);
                if (b.PutBitUniform(update_data) != 0)
                {
                    // we always use absolute values, not relative ones
                    b.PutBitUniform(1);  // (segment_feature_mode = 1. Paragraph 9.3.)
                    for (int s = 0; s < NUM_MB_SEGMENTS; ++s)
                    {
                        b.PutSignedBits(dqm[s].quant, 7);
                    }
                    for (int s = 0; s < NUM_MB_SEGMENTS; ++s)
                    {
                        b.PutSignedBits(dqm[s].fstrength, 6);
                    }
                }
                if (segment_update_map != 0)
                {
                    for (int s = 0; s < 3; ++s)
                    {
                        if (b.PutBitUniform(proba_segments[s] != 255 ? 1 : 0) != 0)
                        {
                            b.PutBits(proba_segments[s], 8);
                        }
                    }
                }
            }
        }

        // Filtering parameters header
        void PutFilterHeader(VP8BitWriter b)
        {
            bool use_lf_delta = filter_i4x4_lf_delta != 0;
            b.PutBitUniform(filter_simple);
            b.PutBits((uint)filter_level, 6);
            b.PutBits((uint)filter_sharpness, 3);
            if (b.PutBitUniform(use_lf_delta ? 1 : 0) != 0)
            {
                // '0' is the default value for i4x4_lf_delta at frame #0.
                bool need_update = filter_i4x4_lf_delta != 0;
                if (b.PutBitUniform(need_update ? 1 : 0) != 0)
                {
                    // we don't use ref_lf_delta => emit four 0 bits
                    b.PutBits(0, 4);
                    // we use mode_lf_delta for i4x4
                    b.PutSignedBits(filter_i4x4_lf_delta, 6);
                    b.PutBits(0, 3);  // all others unused
                }
            }
        }

        // Nominal quantization parameters
        void PutQuant(VP8BitWriter b)
        {
            b.PutBits((uint)base_quant, 7);
            b.PutSignedBits(dq_y1_dc, 4);
            b.PutSignedBits(dq_y2_dc, 4);
            b.PutSignedBits(dq_y2_ac, 4);
            b.PutSignedBits(dq_uv_dc, 4);
            b.PutSignedBits(dq_uv_ac, 4);
        }

        // Partition sizes
        bool EmitPartitionsSize(WebPWriter w)
        {
            byte[] buf = new byte[3 * (8 - 1)];
            int p;
            for (p = 0; p < num_parts - 1; ++p)
            {
                int part_size = parts[p].Size;
                if (part_size >= VP8_MAX_PARTITION_SIZE)
                {
                    return pic.SetError(WebPEncodeError.PartitionOverflow);
                }
                buf[3 * p + 0] = (byte)((part_size >> 0) & 0xff);
                buf[3 * p + 1] = (byte)((part_size >> 8) & 0xff);
                buf[3 * p + 2] = (byte)((part_size >> 16) & 0xff);
            }
            if (p != 0) w.Write(buf, 0, 3 * p);
            return true;
        }

        //------------------------------------------------------------------------------

        bool GeneratePartition0()
        {
            int mb_size = mb_w * mb_h;

            if (!bw.Init(mb_size * 7 / 8))
            {  // ~7 bits per macroblock
                return pic.SetError(WebPEncodeError.OutOfMemory);
            }
            bw.PutBitUniform(0);  // colorspace
            bw.PutBitUniform(0);  // clamp type

            PutSegmentHeader(bw);
            PutFilterHeader(bw);
            bw.PutBits(num_parts == 8 ? 3u : num_parts == 4 ? 2u : num_parts == 2 ? 1u : 0u, 2);
            PutQuant(bw);
            bw.PutBitUniform(0);  // no proba update
            VP8WriteProbas();
            VP8CodeIntraModes();
            bw.Finish();

            if (bw.error)
            {
                return pic.SetError(WebPEncodeError.OutOfMemory);
            }
            return true;
        }

        void VP8EncFreeBitWriters()
        {
            bw.WipeOut();
            for (int p = 0; p < num_parts; ++p)
            {
                parts[p].WipeOut();
            }
        }

        bool VP8EncWrite(WebPWriter w)
        {
            const int task_percent = 19;
            int percent_per_part = task_percent / num_parts;
            int final_percent = percent + task_percent;
            bool ok;
            long vp8_size, pad, riff_size;

            // Partition #0 with header and partition sizes
            ok = GeneratePartition0();
            if (!ok) return false;

            // Compute VP8 size
            vp8_size = VP8_FRAME_HEADER_SIZE + bw.Size + 3 * (num_parts - 1);
            for (int p = 0; p < num_parts; ++p)
            {
                vp8_size += parts[p].Size;
            }
            pad = vp8_size & 1;
            vp8_size += pad;

            // Compute RIFF size
            // At the minimum it is: "WEBPVP8 nnnn" + VP8 data size.
            riff_size = TAG_SIZE + CHUNK_HEADER_SIZE + vp8_size;
            if (IsVP8XNeeded())
            {  // Add size for: VP8X header + data.
                riff_size += CHUNK_HEADER_SIZE + VP8X_CHUNK_SIZE;
            }
            if (has_alpha)
            {  // Add size for: ALPH header + data.
                long padded_alpha_size = alpha_data!.Length + (alpha_data.Length & 1);
                riff_size += CHUNK_HEADER_SIZE + padded_alpha_size;
            }
            // RIFF size should fit in 32-bits.
            if (riff_size > 0xfffffffeL)
            {
                return pic.SetError(WebPEncodeError.FileTooBig);
            }

            // Emit headers and partition #0
            {
                int size0 = bw.Size;
                ok = ok && PutWebPHeaders(w, size0, (uint)vp8_size, (uint)riff_size);
                if (ok) w.Write(bw.buf, 0, size0);
                ok = ok && EmitPartitionsSize(w);
                bw.WipeOut();  // will free the internal buffer.
            }

            // Token partitions
            for (int p = 0; p < num_parts; ++p)
            {
                int size = parts[p].Size;
                if (size != 0 && ok) w.Write(parts[p].buf, 0, size);
                parts[p].WipeOut();  // will free the internal buffer.
                ok = ok && pic.ReportProgress(percent + percent_per_part, ref percent);
            }

            // Padding byte
            if (ok && pad != 0)
            {
                w.Write(new byte[1], 0, 1);
            }

            ok = ok && pic.ReportProgress(final_percent, ref percent);
            if (!ok) pic.SetError(WebPEncodeError.BadWrite);
            return ok;
        }
    }
}
