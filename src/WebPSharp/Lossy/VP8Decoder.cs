// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2010 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dec/vp8_dec.c, src/dec/frame_dec.c, src/dec/tree_dec.c,
// src/dec/quant_dec.c, src/dec/vp8i_dec.h and src/dec/io_dec.c (EmitFancyRGB,
// EmitSampledRGB, EmitAlphaRGB, the rescaling emitters). Single-threaded, no dithering; cropping
// (FinishRow's crop window, VP8EnterCritical's filter limits) and scaling as libwebp.

using System;
using WebPSharp.Internal;
using static WebPSharp.Lossy.VP8Tables;

namespace WebPSharp.Lossy
{
    internal struct VP8FInfo
    {
        public byte FLimit;    // filter limit in [3..189], or 0 if no filtering
        public byte FILevel;   // inner limit in [1..63]
        public byte FInner;    // do inner filtering?
        public byte HevThresh; // high edge variance threshold in [0..2]
    }

    internal struct VP8QuantMatrix
    {
        public int Y1Dc, Y1Ac, Y2Dc, Y2Ac, UvDc, UvAc;
        public int UvQuant; // U/V quantizer value
    }

    /// <summary>Per-macroblock reconstruction data (VP8MBData, minus coeffs and imodes kept in flat arrays).</summary>
    internal struct VP8MBData
    {
        public bool IsI4x4;
        public byte UvMode;
        public uint NonZeroY;
        public uint NonZeroUV;
        public bool Skip;
        public byte Segment;
    }

    internal sealed class VP8Decoder
    {
        // ---------------------------------------------------------------- entry point

        /// <summary>
        /// Decodes the VP8 bitstream data[offset..offset+size) into sink. If alphaOffset >= 0, the ALPH
        /// payload alphaData[alphaOffset..+alphaSize) is decoded with Alpha.AlphaDecoder and applied.
        /// Throws WebPDecodeException on error.
        /// </summary>
        /// <remarks>
        /// If <paramref name="scaled"/>, the sink's size is the output size and the picture is rescaled into it
        /// (libwebp's io->use_scaling: EmitRescaledRGB / EmitRescaledAlphaRGB; fancy upsampling is off, and the
        /// loop filter is bypassed for large downscales); otherwise the sink must be the crop window's size.
        /// <paramref name="crop"/> is applied first (io->use_cropping; its corner snaps to even coordinates), and
        /// only the macroblocks the window needs are decoded and filtered, as libwebp does.
        /// </remarks>
        public static void DecodeImage(byte[] data, int offset, int size, byte[] alphaData, int alphaOffset, int alphaSize,
                                       PixelSink sink, bool fancyUpsampling, bool scaled = false, CropRequest crop = default)
        {
            var dec = new VP8Decoder();
            dec.GetHeaders(data, offset, size);
            CropWindow win = crop.Resolve(dec._picWidth, dec._picHeight, snapEven: true);
            dec._cropLeft = win.Left;
            dec._cropTop = win.Top;
            dec._cropRight = win.Right;
            dec._cropBottom = win.Bottom;
            if (!scaled && (win.Width != sink.Width || win.Height != sink.Height))
                throw new WebPDecodeException(WebPStatus.BitstreamError, "VP8 frame size doesn't match the container.");
            dec._sink = sink;
            dec._layout = RgbLayout.For(sink.Format);
            dec._fancy = fancyUpsampling;
            if (scaled)
            {
                // WebPIoInitFromOptions: disable filter (only for large downscaling ratio), no fancy upsampling.
                int w = dec._picWidth, h = dec._picHeight;
                dec._bypassFiltering = sink.Width < w * 3 / 4 && sink.Height < h * 3 / 4;
                dec._fancy = false;
                dec.InitRGBRescaler();
            }
            dec.EnterCritical();
            dec.InitFrame();
            dec.ParseFrame();

            // libwebp decodes the ALPH chunk whenever there is one (FinishRow), even for RGB output,
            // so a corrupt alpha plane fails the decode either way.
            if (alphaOffset >= 0)
            {
                byte[] plane = Alpha.AlphaDecoder.Decode(alphaData, alphaOffset, alphaSize, dec._picWidth, dec._picHeight, win.Bottom);
                if (plane == null) throw new WebPDecodeException(WebPStatus.BitstreamError, "Could not decode alpha data.");
                if (sink.AlphaIndex >= 0)
                {
                    if (scaled) EmitRescaledAlpha(plane, dec._picWidth, win, sink);
                    else EmitAlpha(plane, dec._picWidth, win, sink);
                }
            }
        }

        /// <summary>
        /// EmitRescaledAlphaRGB + ExportAlpha: rescales the crop window of the alpha plane into the alpha channel.
        /// (libwebp streams it row batch by row batch; the rescaler's output doesn't depend on the batching.)
        /// </summary>
        static void EmitRescaledAlpha(byte[] plane, int width, CropWindow win, PixelSink sink)
        {
            int height = win.Height;
            var scaler = new WebPRescaler(win.Width, height, sink.Width, sink.Height, 1);
            int ai = sink.AlphaIndex, outW = sink.Width;
            int start = win.Top * width + win.Left;
            int j = 0, y = 0;
            while (j < height)
            {
                int imported = scaler.Import(height - j, plane.AsSpan(start + j * width), width);
                j += imported;
                int exported = 0;
                while (scaler.HasPendingOutput)
                {
                    scaler.ExportRow();
                    Span<byte> row = sink.Row(y++);
                    byte[] a = scaler.Dst;
                    for (int x = 0, o = ai; x < outW; x++, o += 4) row[o] = a[x];
                    exported++;
                }
                if (imported == 0 && exported == 0) throw new WebPDecodeException(WebPStatus.BitstreamError, "Rescaler out of step.");
            }
        }

        /// <summary>EmitAlphaRGB / WebPDispatchAlpha: copies the crop window of the alpha plane into the alpha channel.</summary>
        static void EmitAlpha(byte[] plane, int width, CropWindow win, PixelSink sink)
        {
            int w = sink.Width, ai = sink.AlphaIndex;
            for (int y = 0; y < sink.Height; y++)
            {
                Span<byte> row = sink.Row(y);
                int src = (win.Top + y) * width + win.Left;
                for (int x = 0, o = ai; x < w; x++, o += 4) row[o] = plane[src + x];
            }
        }

        // ---------------------------------------------------------------- state

        // Main data source
        readonly VP8BitReader _br = new VP8BitReader();

        // headers
        bool _keyFrame;
        int _profile;
        bool _show;
        uint _partitionLength;
        int _picWidth, _picHeight;
        int _xscale, _yscale, _colorspace, _clampType;

        // filter header
        bool _filterSimple;
        int _filterLevel, _filterSharpness;
        bool _useLfDelta;
        readonly int[] _refLfDelta = new int[NUM_REF_LF_DELTAS];
        readonly int[] _modeLfDelta = new int[NUM_MODE_LF_DELTAS];

        // segment header
        bool _useSegment, _updateMap, _absoluteDelta;
        readonly sbyte[] _quantizer = new sbyte[NUM_MB_SEGMENTS];
        readonly sbyte[] _filterStrength = new sbyte[NUM_MB_SEGMENTS];

        // dimension, in macroblock units.
        int _mbW, _mbH;
        int _cropLeft, _cropTop, _cropRight, _cropBottom; // VP8Io's crop window
        int _tlMbX, _tlMbY; // top-left MB that must be in-loop filtered
        int _brMbX, _brMbY; // last bottom-right MB that must be decoded

        int _numPartsMinusOne;
        readonly VP8BitReader[] _parts = new VP8BitReader[MAX_NUM_PARTITIONS];

        readonly VP8QuantMatrix[] _dqm = new VP8QuantMatrix[NUM_MB_SEGMENTS];

        // probabilities: bands[t][b].probas[c][p] flattened; bandsPtr[t*17+n] = offset of bands[t][kBands[n]].
        readonly byte[] _segmentsProba = new byte[MB_FEATURE_TREE_PROBS];
        readonly byte[] _proba = new byte[NUM_TYPES * NUM_BANDS * NUM_CTX * NUM_PROBAS];
        readonly int[] _bandsPtr = new int[NUM_TYPES * 17];
        bool _useSkipProba;
        int _skipP;

        // Boundary data cache and persistent buffers.
        byte[] _intraT = Array.Empty<byte>();  // top intra modes values: 4 * mb_w
        readonly byte[] _intraL = new byte[4]; // left intra modes values
        byte[] _yuvT = Array.Empty<byte>();    // top y/u/v samples: 32 bytes per MB (y[16], u[8], v[8])
        byte[] _mbNz = Array.Empty<byte>();    // VP8MB.nz, index 0 is the 'left' entry (mb_info - 1)
        byte[] _mbNzDc = Array.Empty<byte>();  // VP8MB.nz_dc, same indexing
        VP8FInfo[] _fInfo = Array.Empty<VP8FInfo>();
        readonly byte[] _yuvB = new byte[YUV_SIZE];

        // macroblock row cache: [extra Y rows][16 Y rows][extra U][8 U rows][extra V][8 V rows]
        byte[] _cache = Array.Empty<byte>();
        int _cacheY, _cacheU, _cacheV;
        int _cacheYStride, _cacheUVStride;

        // Per macroblock non-persistent infos.
        int _mbX, _mbY;
        VP8MBData[] _mbData = Array.Empty<VP8MBData>();
        short[] _coeffs = Array.Empty<short>();  // 384 per MB
        byte[] _imodes = Array.Empty<byte>();    // 16 per MB
        readonly short[] _dc = new short[16];

        // Filtering side-info
        int _filterType; // 0=off, 1=simple, 2=complex
        readonly VP8FInfo[] _fstrengths = new VP8FInfo[NUM_MB_SEGMENTS * 2];

        // Output
        PixelSink _sink = null!;
        RgbLayout _layout;
        bool _fancy;
        bool _bypassFiltering;
        WebPRescaler? _scalerY, _scalerU, _scalerV; // set when scaling (InitRGBRescaler)
        int _lastY;                                 // WebPDecParams.last_y: output rows written so far
        byte[] _tmpY = Array.Empty<byte>(), _tmpU = Array.Empty<byte>(), _tmpV = Array.Empty<byte>();

        VP8Decoder()
        {
            for (int i = 0; i < _parts.Length; i++) _parts[i] = new VP8BitReader();
        }

        static WebPDecodeException Error(WebPStatus status, string msg) => new WebPDecodeException(status, msg);

        // ---------------------------------------------------------------- header parsing (vp8_dec.c)

        void ResetSegmentHeader()
        {
            _useSegment = false;
            _updateMap = false;
            _absoluteDelta = true;
            Array.Clear(_quantizer, 0, _quantizer.Length);
            Array.Clear(_filterStrength, 0, _filterStrength.Length);
        }

        // Paragraph 9.3
        bool ParseSegmentHeader()
        {
            VP8BitReader br = _br;
            _useSegment = br.Get() != 0;
            if (_useSegment)
            {
                _updateMap = br.Get() != 0;
                if (br.Get() != 0) // update data
                {
                    _absoluteDelta = br.Get() != 0;
                    for (int s = 0; s < NUM_MB_SEGMENTS; ++s)
                        _quantizer[s] = (sbyte)(br.Get() != 0 ? br.GetSignedValue(7) : 0);
                    for (int s = 0; s < NUM_MB_SEGMENTS; ++s)
                        _filterStrength[s] = (sbyte)(br.Get() != 0 ? br.GetSignedValue(6) : 0);
                }
                if (_updateMap)
                {
                    for (int s = 0; s < MB_FEATURE_TREE_PROBS; ++s)
                        _segmentsProba[s] = (byte)(br.Get() != 0 ? br.GetValue(8) : 255u);
                }
            }
            else
            {
                _updateMap = false;
            }
            return !br.Eof;
        }

        // Paragraph 9.5
        WebPStatus ParsePartitions(byte[] buf, int start, int size)
        {
            int sz = start;
            int bufEnd = start + size;
            int sizeLeft = size;
            _numPartsMinusOne = (1 << (int)_br.GetValue(2)) - 1;
            int lastPart = _numPartsMinusOne;
            if (size < 3 * lastPart)
            {
                // we can't even read the sizes with sz[]! That's a failure.
                return WebPStatus.NotEnoughData;
            }
            int partStart = start + lastPart * 3;
            sizeLeft -= lastPart * 3;
            for (int p = 0; p < lastPart; ++p)
            {
                int psize = buf[sz] | (buf[sz + 1] << 8) | (buf[sz + 2] << 16);
                if (psize > sizeLeft) psize = sizeLeft;
                if (!_parts[p].Init(buf, partStart, psize)) return WebPStatus.BitstreamError;
                partStart += psize;
                sizeLeft -= psize;
                sz += 3;
            }
            if (!_parts[lastPart].Init(buf, partStart, sizeLeft)) return WebPStatus.BitstreamError;
            if (partStart < bufEnd) return WebPStatus.Ok;
            return WebPStatus.NotEnoughData;
        }

        // Paragraph 9.4
        bool ParseFilterHeader()
        {
            VP8BitReader br = _br;
            _filterSimple = br.Get() != 0;
            _filterLevel = (int)br.GetValue(6);
            _filterSharpness = (int)br.GetValue(3);
            _useLfDelta = br.Get() != 0;
            if (_useLfDelta)
            {
                if (br.Get() != 0) // update lf-delta?
                {
                    for (int i = 0; i < NUM_REF_LF_DELTAS; ++i)
                        if (br.Get() != 0) _refLfDelta[i] = br.GetSignedValue(6);
                    for (int i = 0; i < NUM_MODE_LF_DELTAS; ++i)
                        if (br.Get() != 0) _modeLfDelta[i] = br.GetSignedValue(6);
                }
            }
            _filterType = _filterLevel == 0 ? 0 : _filterSimple ? 1 : 2;
            return !br.Eof;
        }

        // VP8GetHeaders
        void GetHeaders(byte[] data, int offset, int size)
        {
            int buf = offset;
            int bufSize = size;
            if (bufSize < 4) throw Error(WebPStatus.NotEnoughData, "Truncated header.");

            // Paragraph 9.1
            {
                uint bits = (uint)(data[buf] | (data[buf + 1] << 8) | (data[buf + 2] << 16));
                _keyFrame = (bits & 1) == 0;
                _profile = (int)((bits >> 1) & 7);
                _show = ((bits >> 4) & 1) != 0;
                _partitionLength = bits >> 5;
                if (_profile > 3) throw Error(WebPStatus.BitstreamError, "Incorrect keyframe parameters.");
                if (!_show) throw Error(WebPStatus.UnsupportedFeature, "Frame not displayable.");
                buf += 3;
                bufSize -= 3;
            }

            if (_keyFrame)
            {
                // Paragraph 9.2
                if (bufSize < 7) throw Error(WebPStatus.NotEnoughData, "cannot parse picture header");
                if (!Container.Vp8CheckSignature(data, buf, bufSize)) throw Error(WebPStatus.BitstreamError, "Bad code word");
                _picWidth = ((data[buf + 4] << 8) | data[buf + 3]) & 0x3fff;
                _xscale = data[buf + 4] >> 6; // ratio: 1, 5/4 5/3 or 2
                _picHeight = ((data[buf + 6] << 8) | data[buf + 5]) & 0x3fff;
                _yscale = data[buf + 6] >> 6;
                buf += 7;
                bufSize -= 7;

                _mbW = (_picWidth + 15) >> 4;
                _mbH = (_picHeight + 15) >> 4;

                // VP8ResetProba
                _segmentsProba[0] = _segmentsProba[1] = _segmentsProba[2] = 255;
                ResetSegmentHeader();
            }

            // Check if we have all the partition #0 available, and initialize dec->br
            // to read this partition (and this partition only).
            if (_partitionLength > (uint)bufSize) throw Error(WebPStatus.NotEnoughData, "bad partition length");

            if (!_br.Init(data, buf, (int)_partitionLength)) throw Error(WebPStatus.BitstreamError, "cannot initialize bitreader");
            buf += (int)_partitionLength;
            bufSize -= (int)_partitionLength;

            if (_keyFrame)
            {
                _colorspace = _br.Get();
                _clampType = _br.Get();
            }
            if (!ParseSegmentHeader()) throw Error(WebPStatus.BitstreamError, "cannot parse segment header");
            // Filter specs
            if (!ParseFilterHeader()) throw Error(WebPStatus.BitstreamError, "cannot parse filter header");
            WebPStatus status = ParsePartitions(data, buf, bufSize);
            if (status != WebPStatus.Ok) throw Error(status, "cannot parse partitions");

            // quantizer change
            ParseQuant();

            // Frame buffer marking
            if (!_keyFrame) throw Error(WebPStatus.UnsupportedFeature, "Not a key frame.");

            _br.Get(); // ignore the value of 'update_proba'

            ParseProba();
        }

        // ---------------------------------------------------------------- quant_dec.c

        static int Clip(int v, int m) => v < 0 ? 0 : v > m ? m : v;

        // Paragraph 9.6
        void ParseQuant()
        {
            VP8BitReader br = _br;
            int base_q0 = (int)br.GetValue(7);
            int dqy1_dc = br.Get() != 0 ? br.GetSignedValue(4) : 0;
            int dqy2_dc = br.Get() != 0 ? br.GetSignedValue(4) : 0;
            int dqy2_ac = br.Get() != 0 ? br.GetSignedValue(4) : 0;
            int dquv_dc = br.Get() != 0 ? br.GetSignedValue(4) : 0;
            int dquv_ac = br.Get() != 0 ? br.GetSignedValue(4) : 0;
            for (int i = 0; i < NUM_MB_SEGMENTS; ++i)
            {
                int q;
                if (_useSegment)
                {
                    q = _quantizer[i];
                    if (!_absoluteDelta) q += base_q0;
                }
                else
                {
                    if (i > 0)
                    {
                        _dqm[i] = _dqm[0];
                        continue;
                    }
                    q = base_q0;
                }
                ref VP8QuantMatrix m = ref _dqm[i];
                m.Y1Dc = kDcTable[Clip(q + dqy1_dc, 127)];
                m.Y1Ac = kAcTable[Clip(q + 0, 127)];
                m.Y2Dc = kDcTable[Clip(q + dqy2_dc, 127)] * 2;
                // For all x in [0..284], x*155/100 is bitwise equal to (x*101581) >> 16.
                m.Y2Ac = (kAcTable[Clip(q + dqy2_ac, 127)] * 101581) >> 16;
                if (m.Y2Ac < 8) m.Y2Ac = 8;
                m.UvDc = kDcTable[Clip(q + dquv_dc, 117)];
                m.UvAc = kAcTable[Clip(q + dquv_ac, 127)];
                m.UvQuant = q + dquv_ac; // for dithering strength evaluation
            }
        }

        // ---------------------------------------------------------------- tree_dec.c

        void ParseProba()
        {
            VP8BitReader br = _br;
            byte[] update = CoeffsUpdateProba, defaults = CoeffsProba0;
            for (int t = 0; t < NUM_TYPES; ++t)
            {
                for (int b = 0; b < NUM_BANDS; ++b)
                {
                    for (int c = 0; c < NUM_CTX; ++c)
                    {
                        int idx = ((t * NUM_BANDS + b) * NUM_CTX + c) * NUM_PROBAS;
                        for (int p = 0; p < NUM_PROBAS; ++p)
                        {
                            int v = br.GetBit(update[idx + p]) != 0 ? (int)br.GetValue(8) : defaults[idx + p];
                            _proba[idx + p] = (byte)v;
                        }
                    }
                }
                for (int b = 0; b < 16 + 1; ++b)
                {
                    _bandsPtr[t * 17 + b] = (t * NUM_BANDS + kBands[b]) * NUM_CTX * NUM_PROBAS;
                }
            }
            _useSkipProba = br.Get() != 0;
            if (_useSkipProba) _skipP = (int)br.GetValue(8);
        }

        void ParseIntraMode(int mbX)
        {
            VP8BitReader br = _br;
            int top = 4 * mbX;
            byte[] intraT = _intraT, left = _intraL;
            ref VP8MBData block = ref _mbData[mbX];

            // Note: we don't save segment map (yet), as we don't expect
            // to decode more than 1 keyframe.
            if (_updateMap)
            {
                // Hardcoded tree parsing
                block.Segment = (byte)(br.GetBit(_segmentsProba[0]) == 0
                    ? br.GetBit(_segmentsProba[1])
                    : br.GetBit(_segmentsProba[2]) + 2);
            }
            else
            {
                block.Segment = 0; // default for intra
            }
            if (_useSkipProba) block.Skip = br.GetBit(_skipP) != 0;

            block.IsI4x4 = br.GetBit(145) == 0;
            int modes = mbX * 16;
            if (!block.IsI4x4)
            {
                // Hardcoded 16x16 intra-mode decision tree.
                int ymode = br.GetBit(156) != 0
                    ? (br.GetBit(128) != 0 ? TM_PRED : H_PRED)
                    : (br.GetBit(163) != 0 ? V_PRED : DC_PRED);
                _imodes[modes] = (byte)ymode;
                intraT[top] = intraT[top + 1] = intraT[top + 2] = intraT[top + 3] = (byte)ymode;
                left[0] = left[1] = left[2] = left[3] = (byte)ymode;
            }
            else
            {
                byte[] probas = kBModesProba;
                for (int y = 0; y < 4; ++y)
                {
                    int ymode = left[y];
                    for (int x = 0; x < 4; ++x)
                    {
                        int prob = (intraT[top + x] * NUM_BMODES + ymode) * (NUM_BMODES - 1);
                        // Hardcoded tree parsing
                        ymode =
                            br.GetBit(probas[prob + 0]) == 0 ? B_DC_PRED
                            : br.GetBit(probas[prob + 1]) == 0 ? B_TM_PRED
                            : br.GetBit(probas[prob + 2]) == 0 ? B_VE_PRED
                            : br.GetBit(probas[prob + 3]) == 0
                                ? (br.GetBit(probas[prob + 4]) == 0
                                    ? B_HE_PRED
                                    : (br.GetBit(probas[prob + 5]) == 0 ? B_RD_PRED : B_VR_PRED))
                                : (br.GetBit(probas[prob + 6]) == 0
                                    ? B_LD_PRED
                                    : (br.GetBit(probas[prob + 7]) == 0
                                        ? B_VL_PRED
                                        : (br.GetBit(probas[prob + 8]) == 0 ? B_HD_PRED : B_HU_PRED)));
                        intraT[top + x] = (byte)ymode;
                    }
                    _imodes[modes] = intraT[top];
                    _imodes[modes + 1] = intraT[top + 1];
                    _imodes[modes + 2] = intraT[top + 2];
                    _imodes[modes + 3] = intraT[top + 3];
                    modes += 4;
                    left[y] = (byte)ymode;
                }
            }
            // Hardcoded UVMode decision tree
            block.UvMode = (byte)(br.GetBit(142) == 0 ? DC_PRED
                : br.GetBit(114) == 0 ? V_PRED
                : br.GetBit(183) != 0 ? TM_PRED
                : H_PRED);
        }

        bool ParseIntraModeRow()
        {
            for (int mbX = 0; mbX < _mbW; ++mbX) ParseIntraMode(mbX);
            return !_br.Eof;
        }

        // ---------------------------------------------------------------- residual decoding (vp8_dec.c)

        /// <summary>
        /// Returns the position of the last non-zero coeff plus one (GetCoeffsFast, with GetLargeValue inlined).
        /// The bit reader's state is held in locals for the whole call so it can stay in registers.
        /// </summary>
        int GetCoeffs(VP8BitReader br, int bands, int ctx, int dqDc, int dqAc, int n, short[] output, int outOff)
        {
            byte[] proba = _proba;
            int[] bandsPtr = _bandsPtr;
            ulong value = br.Value;
            uint range = br.Range;
            int bits = br.Bits;
            int result = 16;
            int p = bandsPtr[bands + n] + ctx * NUM_PROBAS;
            for (; n < 16; ++n)
            {
                if (VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 0]) == 0)
                {
                    result = n; // previous coeff was last non-zero coeff
                    break;
                }
                bool end = false;
                while (VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 1]) == 0) // sequence of zero coeffs
                {
                    p = bandsPtr[bands + ++n];
                    if (n == 16) { end = true; break; }
                }
                if (end) break;
                // non zero coeff
                int pCtx = bandsPtr[bands + n + 1];
                int v;
                if (VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 2]) == 0)
                {
                    v = 1;
                    p = pCtx + NUM_PROBAS;
                }
                else
                {
                    // GetLargeValue (RFC 6386 section 13.2)
                    if (VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 3]) == 0)
                    {
                        if (VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 4]) == 0) v = 2;
                        else v = 3 + VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 5]);
                    }
                    else
                    {
                        if (VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 6]) == 0)
                        {
                            if (VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 7]) == 0)
                            {
                                v = 5 + VP8BitReader.GetBitL(br, ref value, ref range, ref bits, 159);
                            }
                            else
                            {
                                v = 7 + 2 * VP8BitReader.GetBitL(br, ref value, ref range, ref bits, 165);
                                v += VP8BitReader.GetBitL(br, ref value, ref range, ref bits, 145);
                            }
                        }
                        else
                        {
                            int bit1 = VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 8]);
                            int bit0 = VP8BitReader.GetBitL(br, ref value, ref range, ref bits, proba[p + 9 + bit1]);
                            int cat = 2 * bit1 + bit0;
                            v = 0;
                            byte[] tab = kCat3456[cat];
                            for (int i = 0; tab[i] != 0; ++i)
                            {
                                v += v + VP8BitReader.GetBitL(br, ref value, ref range, ref bits, tab[i]);
                            }
                            v += 3 + (8 << cat);
                        }
                    }
                    p = pCtx + 2 * NUM_PROBAS;
                }
                output[outOff + kZigzag[n]] = (short)(VP8BitReader.GetSignedL(br, ref value, ref range, ref bits, v) * (n > 0 ? dqAc : dqDc));
            }
            br.Value = value;
            br.Range = range;
            br.Bits = bits;
            return result;
        }

        static uint NzCodeBits(uint nzCoeffs, int nz, int dcNz)
        {
            nzCoeffs <<= 2;
            nzCoeffs |= (uint)(nz > 3 ? 3 : nz > 1 ? 2 : dcNz);
            return nzCoeffs;
        }

        bool ParseResiduals(int mbX, VP8BitReader tokenBr)
        {
            ref VP8MBData block = ref _mbData[mbX];
            ref VP8QuantMatrix q = ref _dqm[block.Segment];
            short[] coeffs = _coeffs;
            int dst = mbX * 384;
            int mb = mbX + 1; // index of this MB in _mbNz / _mbNzDc; 0 is the left one
            byte[] mbNz = _mbNz, mbNzDc = _mbNzDc;
            uint nonZeroY = 0;
            uint nonZeroUV = 0;
            int first;
            int acProba;

            Array.Clear(coeffs, dst, 384);
            if (!block.IsI4x4) // parse DC
            {
                short[] dc = _dc;
                Array.Clear(dc, 0, 16);
                int ctx = mbNzDc[mb] + mbNzDc[0];
                int nz = GetCoeffs(tokenBr, 1 * 17, ctx, q.Y2Dc, q.Y2Ac, 0, dc, 0);
                mbNzDc[mb] = mbNzDc[0] = (byte)(nz > 0 ? 1 : 0);
                if (nz > 1) // more than just the DC -> perform the full transform
                {
                    VP8Dsp.TransformWHT(dc, coeffs, dst);
                }
                else // only DC is non-zero -> inlined simplified transform
                {
                    short dc0 = (short)((dc[0] + 3) >> 3);
                    for (int i = 0; i < 16 * 16; i += 16) coeffs[dst + i] = dc0;
                }
                first = 1;
                acProba = 0 * 17;
            }
            else
            {
                first = 0;
                acProba = 3 * 17;
            }

            byte tnz = (byte)(mbNz[mb] & 0x0f);
            byte lnz = (byte)(mbNz[0] & 0x0f);
            for (int y = 0; y < 4; ++y)
            {
                int l = lnz & 1;
                uint nzCoeffs = 0;
                for (int x = 0; x < 4; ++x)
                {
                    int ctx = l + (tnz & 1);
                    int nz = GetCoeffs(tokenBr, acProba, ctx, q.Y1Dc, q.Y1Ac, first, coeffs, dst);
                    l = nz > first ? 1 : 0;
                    tnz = (byte)((tnz >> 1) | (l << 7));
                    nzCoeffs = NzCodeBits(nzCoeffs, nz, coeffs[dst] != 0 ? 1 : 0);
                    dst += 16;
                }
                tnz >>= 4;
                lnz = (byte)((lnz >> 1) | (l << 7));
                nonZeroY = (nonZeroY << 8) | nzCoeffs;
            }
            uint outTNz = tnz;
            uint outLNz = (uint)(lnz >> 4);

            for (int ch = 0; ch < 4; ch += 2)
            {
                uint nzCoeffs = 0;
                tnz = (byte)(mbNz[mb] >> (4 + ch));
                lnz = (byte)(mbNz[0] >> (4 + ch));
                for (int y = 0; y < 2; ++y)
                {
                    int l = lnz & 1;
                    for (int x = 0; x < 2; ++x)
                    {
                        int ctx = l + (tnz & 1);
                        int nz = GetCoeffs(tokenBr, 2 * 17, ctx, q.UvDc, q.UvAc, 0, coeffs, dst);
                        l = nz > 0 ? 1 : 0;
                        tnz = (byte)((tnz >> 1) | (l << 3));
                        nzCoeffs = NzCodeBits(nzCoeffs, nz, coeffs[dst] != 0 ? 1 : 0);
                        dst += 16;
                    }
                    tnz >>= 2;
                    lnz = (byte)((lnz >> 1) | (l << 5));
                }
                // Note: we don't really need the per-4x4 details for U/V blocks.
                nonZeroUV |= nzCoeffs << (4 * ch);
                outTNz |= (uint)(tnz << 4) << ch;
                outLNz |= (uint)(lnz & 0xf0) << ch;
            }
            mbNz[mb] = (byte)outTNz;
            mbNz[0] = (byte)outLNz;

            block.NonZeroY = nonZeroY;
            block.NonZeroUV = nonZeroUV;

            return (nonZeroY | nonZeroUV) == 0; // will be used for further optimization
        }

        bool DecodeMB(VP8BitReader tokenBr)
        {
            int mbX = _mbX;
            ref VP8MBData block = ref _mbData[mbX];
            bool skip = _useSkipProba && block.Skip;

            if (!skip)
            {
                skip = ParseResiduals(mbX, tokenBr);
            }
            else
            {
                _mbNz[0] = _mbNz[mbX + 1] = 0;
                if (!block.IsI4x4)
                {
                    _mbNzDc[0] = _mbNzDc[mbX + 1] = 0;
                }
                block.NonZeroY = 0;
                block.NonZeroUV = 0;
            }

            if (_filterType > 0) // store filter info
            {
                ref VP8FInfo finfo = ref _fInfo[mbX];
                finfo = _fstrengths[block.Segment * 2 + (block.IsI4x4 ? 1 : 0)];
                finfo.FInner |= (byte)(skip ? 0 : 1);
            }

            return !tokenBr.Eof;
        }

        void InitScanline()
        {
            _mbNz[0] = 0;
            _mbNzDc[0] = 0;
            _intraL[0] = _intraL[1] = _intraL[2] = _intraL[3] = B_DC_PRED;
            _mbX = 0;
        }

        void ParseFrame()
        {
            for (_mbY = 0; _mbY < _brMbY; ++_mbY)
            {
                // Parse bitstream for this row.
                VP8BitReader tokenBr = _parts[_mbY & _numPartsMinusOne];
                if (!ParseIntraModeRow())
                    throw Error(WebPStatus.NotEnoughData, "Premature end-of-partition0 encountered.");
                for (; _mbX < _mbW; ++_mbX)
                {
                    if (!DecodeMB(tokenBr))
                        throw Error(WebPStatus.NotEnoughData, "Premature end-of-file encountered.");
                }
                InitScanline(); // Prepare for next scanline

                // Reconstruct, filter and emit the row.
                ProcessRow();
            }
        }

        // ---------------------------------------------------------------- frame_dec.c

        static int CheckMode(int mbX, int mbY, int mode)
        {
            if (mode == B_DC_PRED)
            {
                if (mbX == 0) return mbY == 0 ? B_DC_PRED_NOTOPLEFT : B_DC_PRED_NOLEFT;
                return mbY == 0 ? B_DC_PRED_NOTOP : B_DC_PRED;
            }
            return mode;
        }

        static void DoTransform(uint bits, short[] src, int srcOff, byte[] dst, int dstOff)
        {
            switch (bits >> 30)
            {
                case 3: VP8Dsp.TransformTwo(src, srcOff, dst, dstOff, false); break;
                case 2: VP8Dsp.TransformAC3(src, srcOff, dst, dstOff); break;
                case 1: VP8Dsp.TransformDC(src, srcOff, dst, dstOff); break;
                default: break;
            }
        }

        static void DoUVTransform(uint bits, short[] src, int srcOff, byte[] dst, int dstOff)
        {
            if ((bits & 0xff) != 0) // any non-zero coeff at all?
            {
                if ((bits & 0xaa) != 0) VP8Dsp.TransformUV(src, srcOff, dst, dstOff); // any non-zero AC coefficient?
                else VP8Dsp.TransformDCUV(src, srcOff, dst, dstOff);
            }
        }

        static void Copy32b(byte[] buf, int dst, int src)
        {
            buf[dst] = buf[src]; buf[dst + 1] = buf[src + 1]; buf[dst + 2] = buf[src + 2]; buf[dst + 3] = buf[src + 3];
        }

        void ReconstructRow()
        {
            int mbY = _mbY;
            byte[] yuvB = _yuvB;
            const int yDst = Y_OFF;
            const int uDst = U_OFF;
            const int vDst = V_OFF;

            // Initialize left-most block.
            for (int j = 0; j < 16; ++j) yuvB[yDst + j * BPS - 1] = 129;
            for (int j = 0; j < 8; ++j)
            {
                yuvB[uDst + j * BPS - 1] = 129;
                yuvB[vDst + j * BPS - 1] = 129;
            }

            // Init top-left sample on left column too.
            if (mbY > 0)
            {
                yuvB[yDst - 1 - BPS] = yuvB[uDst - 1 - BPS] = yuvB[vDst - 1 - BPS] = 129;
            }
            else
            {
                // we only need to do this init once at block (0,0).
                // Afterward, it remains valid for the whole topmost row.
                Array.Fill(yuvB, (byte)127, yDst - BPS - 1, 16 + 4 + 1);
                Array.Fill(yuvB, (byte)127, uDst - BPS - 1, 8 + 1);
                Array.Fill(yuvB, (byte)127, vDst - BPS - 1, 8 + 1);
            }

            // Reconstruct one row.
            for (int mbX = 0; mbX < _mbW; ++mbX)
            {
                ref VP8MBData block = ref _mbData[mbX];

                // Rotate in the left samples from previously decoded block. We move four
                // pixels at a time for alignment reason, and because of in-loop filter.
                if (mbX > 0)
                {
                    for (int j = -1; j < 16; ++j) Copy32b(yuvB, yDst + j * BPS - 4, yDst + j * BPS + 12);
                    for (int j = -1; j < 8; ++j)
                    {
                        Copy32b(yuvB, uDst + j * BPS - 4, uDst + j * BPS + 4);
                        Copy32b(yuvB, vDst + j * BPS - 4, vDst + j * BPS + 4);
                    }
                }
                {
                    // bring top samples into the cache
                    int topYuv = mbX * 32; // y at +0, u at +16, v at +24
                    byte[] yuvT = _yuvT;
                    int coeffs = mbX * 384;
                    uint bits = block.NonZeroY;

                    if (mbY > 0)
                    {
                        Buffer.BlockCopy(yuvT, topYuv, yuvB, yDst - BPS, 16);
                        Buffer.BlockCopy(yuvT, topYuv + 16, yuvB, uDst - BPS, 8);
                        Buffer.BlockCopy(yuvT, topYuv + 24, yuvB, vDst - BPS, 8);
                    }

                    // predict and add residuals
                    if (block.IsI4x4) // 4x4
                    {
                        int topRight = yDst - BPS + 16;
                        if (mbY > 0)
                        {
                            if (mbX >= _mbW - 1) // on rightmost border
                            {
                                byte v = yuvT[topYuv + 15];
                                yuvB[topRight] = yuvB[topRight + 1] = yuvB[topRight + 2] = yuvB[topRight + 3] = v;
                            }
                            else
                            {
                                Buffer.BlockCopy(yuvT, topYuv + 32, yuvB, topRight, 4);
                            }
                        }
                        // replicate the top-right pixels below
                        Copy32b(yuvB, topRight + 4 * BPS, topRight);
                        Copy32b(yuvB, topRight + 8 * BPS, topRight);
                        Copy32b(yuvB, topRight + 12 * BPS, topRight);

                        // predict and add residuals for all 4x4 blocks in turn.
                        int modes = mbX * 16;
                        for (int n = 0; n < 16; ++n, bits <<= 2)
                        {
                            int dst = yDst + kScan[n];
                            VP8Dsp.PredLuma4(_imodes[modes + n], yuvB, dst);
                            DoTransform(bits, _coeffs, coeffs + n * 16, yuvB, dst);
                        }
                    }
                    else // 16x16
                    {
                        int predFunc = CheckMode(mbX, mbY, _imodes[mbX * 16]);
                        VP8Dsp.PredLuma16(predFunc, yuvB, yDst);
                        if (bits != 0)
                        {
                            for (int n = 0; n < 16; ++n, bits <<= 2)
                            {
                                DoTransform(bits, _coeffs, coeffs + n * 16, yuvB, yDst + kScan[n]);
                            }
                        }
                    }
                    {
                        // Chroma
                        uint bitsUv = block.NonZeroUV;
                        int predFunc = CheckMode(mbX, mbY, block.UvMode);
                        VP8Dsp.PredChroma8(predFunc, yuvB, uDst);
                        VP8Dsp.PredChroma8(predFunc, yuvB, vDst);
                        DoUVTransform(bitsUv >> 0, _coeffs, coeffs + 16 * 16, yuvB, uDst);
                        DoUVTransform(bitsUv >> 8, _coeffs, coeffs + 20 * 16, yuvB, vDst);
                    }

                    // stash away top samples for next block
                    if (mbY < _mbH - 1)
                    {
                        Buffer.BlockCopy(yuvB, yDst + 15 * BPS, yuvT, topYuv, 16);
                        Buffer.BlockCopy(yuvB, uDst + 7 * BPS, yuvT, topYuv + 16, 8);
                        Buffer.BlockCopy(yuvB, vDst + 7 * BPS, yuvT, topYuv + 24, 8);
                    }
                }
                // Transfer reconstructed samples from yuv_b cache to final destination.
                {
                    // cache_id is always 0 (single-threaded, one cache line).
                    int yOut = _cacheY + mbX * 16;
                    int uOut = _cacheU + mbX * 8;
                    int vOut = _cacheV + mbX * 8;
                    byte[] cache = _cache;
                    for (int j = 0; j < 16; ++j)
                        Buffer.BlockCopy(yuvB, yDst + j * BPS, cache, yOut + j * _cacheYStride, 16);
                    for (int j = 0; j < 8; ++j)
                    {
                        Buffer.BlockCopy(yuvB, uDst + j * BPS, cache, uOut + j * _cacheUVStride, 8);
                        Buffer.BlockCopy(yuvB, vDst + j * BPS, cache, vOut + j * _cacheUVStride, 8);
                    }
                }
            }
        }

        void DoFilter(int mbX, int mbY)
        {
            int yBps = _cacheYStride;
            ref VP8FInfo fInfo = ref _fInfo[mbX];
            byte[] cache = _cache;
            int yDst = _cacheY + mbX * 16;
            int ilevel = fInfo.FILevel;
            int limit = fInfo.FLimit;
            if (limit == 0) return;
            if (_filterType == 1) // simple
            {
                if (mbX > 0) VP8Dsp.SimpleHFilter16(cache, yDst, yBps, limit + 4);
                if (fInfo.FInner != 0) VP8Dsp.SimpleHFilter16i(cache, yDst, yBps, limit);
                if (mbY > 0) VP8Dsp.SimpleVFilter16(cache, yDst, yBps, limit + 4);
                if (fInfo.FInner != 0) VP8Dsp.SimpleVFilter16i(cache, yDst, yBps, limit);
            }
            else // complex
            {
                int uvBps = _cacheUVStride;
                int uDst = _cacheU + mbX * 8;
                int vDst = _cacheV + mbX * 8;
                int hevThresh = fInfo.HevThresh;
                if (mbX > 0)
                {
                    VP8Dsp.HFilter16(cache, yDst, yBps, limit + 4, ilevel, hevThresh);
                    VP8Dsp.HFilter8(cache, uDst, vDst, uvBps, limit + 4, ilevel, hevThresh);
                }
                if (fInfo.FInner != 0)
                {
                    VP8Dsp.HFilter16i(cache, yDst, yBps, limit, ilevel, hevThresh);
                    VP8Dsp.HFilter8i(cache, uDst, vDst, uvBps, limit, ilevel, hevThresh);
                }
                if (mbY > 0)
                {
                    VP8Dsp.VFilter16(cache, yDst, yBps, limit + 4, ilevel, hevThresh);
                    VP8Dsp.VFilter8(cache, uDst, vDst, uvBps, limit + 4, ilevel, hevThresh);
                }
                if (fInfo.FInner != 0)
                {
                    VP8Dsp.VFilter16i(cache, yDst, yBps, limit, ilevel, hevThresh);
                    VP8Dsp.VFilter8i(cache, uDst, vDst, uvBps, limit, ilevel, hevThresh);
                }
            }
        }

        void FilterRow()
        {
            for (int mbX = _tlMbX; mbX < _brMbX; ++mbX) DoFilter(mbX, _mbY);
        }

        // Precompute the filtering strength for each segment and each i4x4/i16x16 mode.
        void PrecomputeFilterStrengths()
        {
            if (_filterType <= 0) return;
            for (int s = 0; s < NUM_MB_SEGMENTS; ++s)
            {
                // First, compute the initial level
                int baseLevel;
                if (_useSegment)
                {
                    baseLevel = _filterStrength[s];
                    if (!_absoluteDelta) baseLevel += _filterLevel;
                }
                else
                {
                    baseLevel = _filterLevel;
                }
                for (int i4x4 = 0; i4x4 <= 1; ++i4x4)
                {
                    ref VP8FInfo info = ref _fstrengths[s * 2 + i4x4];
                    int level = baseLevel;
                    if (_useLfDelta)
                    {
                        level += _refLfDelta[0];
                        if (i4x4 != 0) level += _modeLfDelta[0];
                    }
                    level = level < 0 ? 0 : level > 63 ? 63 : level;
                    if (level > 0)
                    {
                        int ilevel = level;
                        if (_filterSharpness > 0)
                        {
                            if (_filterSharpness > 4) ilevel >>= 2;
                            else ilevel >>= 1;
                            if (ilevel > 9 - _filterSharpness) ilevel = 9 - _filterSharpness;
                        }
                        if (ilevel < 1) ilevel = 1;
                        info.FILevel = (byte)ilevel;
                        info.FLimit = (byte)(2 * level + ilevel);
                        info.HevThresh = (byte)(level >= 40 ? 2 : level >= 15 ? 1 : 0);
                    }
                    else
                    {
                        info.FLimit = 0; // no filtering
                    }
                    info.FInner = (byte)i4x4;
                }
            }
        }

        // VP8EnterCritical
        void EnterCritical()
        {
            // Disable filtering per user request (here: large downscales)
            if (_bypassFiltering) _filterType = 0;

            int extraPixels = kFilterExtraRows[_filterType];
            if (_filterType == 2)
            {
                // For complex filter, we need to preserve the dependency chain.
                _tlMbX = 0;
                _tlMbY = 0;
            }
            else
            {
                // For simple filter, we can filter only the cropped region.
                // We include 'extra_pixels' on the other side of the boundary, since
                // vertical or horizontal filtering of the previous macroblock can
                // modify some abutting pixels.
                _tlMbX = (_cropLeft - extraPixels) >> 4;
                _tlMbY = (_cropTop - extraPixels) >> 4;
                if (_tlMbX < 0) _tlMbX = 0;
                if (_tlMbY < 0) _tlMbY = 0;
            }
            // We need some 'extra' pixels on the right/bottom.
            _brMbY = (_cropBottom + 15 + extraPixels) >> 4;
            _brMbX = (_cropRight + 15 + extraPixels) >> 4;
            if (_brMbX > _mbW) _brMbX = _mbW;
            if (_brMbY > _mbH) _brMbY = _mbH;
            PrecomputeFilterStrengths();
        }

        // VP8InitFrame / AllocateMemory (single-threaded: one cache line)
        void InitFrame()
        {
            int mbW = _mbW;
            _intraT = new byte[4 * mbW];             // initialised to B_DC_PRED (0)
            _yuvT = new byte[32 * mbW];
            _mbNz = new byte[mbW + 1];
            _mbNzDc = new byte[mbW + 1];
            _fInfo = _filterType > 0 ? new VP8FInfo[mbW] : Array.Empty<VP8FInfo>();
            _mbData = new VP8MBData[mbW];
            _coeffs = new short[384 * mbW];
            _imodes = new byte[16 * mbW];

            _cacheYStride = 16 * mbW;
            _cacheUVStride = 8 * mbW;
            int extraRows = kFilterExtraRows[_filterType];
            int cacheHeight = (16 * 1 + extraRows) * 3 / 2;
            _cache = new byte[_cacheYStride * cacheHeight];
            int extraY = extraRows * _cacheYStride;
            int extraUV = (extraRows / 2) * _cacheUVStride;
            _cacheY = extraY;
            _cacheU = _cacheY + 16 * _cacheYStride + extraUV;
            _cacheV = _cacheU + 8 * _cacheUVStride + extraUV;

            InitScanline();

            if (_fancy)
            {
                int uvWidth = (_picWidth + 1) >> 1;
                _tmpY = new byte[_picWidth];
                _tmpU = new byte[uvWidth];
                _tmpV = new byte[uvWidth];
            }
        }

        void ProcessRow()
        {
            ReconstructRow();
            bool filterRow = _filterType > 0 && _mbY >= _tlMbY && _mbY <= _brMbY;
            FinishRow(filterRow);
        }

        // Finalize and transmit a complete row.
        void FinishRow(bool filterRow)
        {
            int extraYRows = kFilterExtraRows[_filterType];
            int ysize = extraYRows * _cacheYStride;
            int uvsize = (extraYRows / 2) * _cacheUVStride;
            int ydst = _cacheY - ysize;
            int udst = _cacheU - uvsize;
            int vdst = _cacheV - uvsize;
            int mbY = _mbY;
            bool isFirstRow = mbY == 0;
            bool isLastRow = mbY >= _brMbY - 1;

            if (filterRow) FilterRow();

            {
                int yStart = mbY * 16;
                int yEnd = (mbY + 1) * 16;
                int ioY, ioU, ioV;
                if (!isFirstRow)
                {
                    yStart -= extraYRows;
                    ioY = ydst;
                    ioU = udst;
                    ioV = vdst;
                }
                else
                {
                    ioY = _cacheY;
                    ioU = _cacheU;
                    ioV = _cacheV;
                }
                if (!isLastRow) yEnd -= extraYRows;
                if (yEnd > _cropBottom) yEnd = _cropBottom; // make sure we don't overflow on last row.

                if (yStart < _cropTop)
                {
                    int deltaY = _cropTop - yStart; // even: crop_top is snapped
                    yStart = _cropTop;
                    if (yStart < yEnd)
                    {
                        ioY += _cacheYStride * deltaY;
                        ioU += _cacheUVStride * (deltaY >> 1);
                        ioV += _cacheUVStride * (deltaY >> 1);
                    }
                }
                if (yStart < yEnd)
                {
                    ioY += _cropLeft;
                    ioU += _cropLeft >> 1;
                    ioV += _cropLeft >> 1;
                    int ioMbY = yStart - _cropTop;    // io->mb_y: relative to the crop window
                    int mbW = _cropRight - _cropLeft; // io->mb_w
                    int mbH = yEnd - yStart;          // io->mb_h
                    if (_scalerY != null) _lastY += EmitRescaledRGB(ioY, ioU, ioV, mbH);
                    else if (_fancy) EmitFancyRGB(ioY, ioU, ioV, ioMbY, mbW, mbH);
                    else EmitSampledRGB(ioY, ioU, ioV, ioMbY, mbW, mbH);
                }
            }

            // rotate top samples if needed
            if (!isLastRow)
            {
                Buffer.BlockCopy(_cache, ydst + 16 * _cacheYStride, _cache, _cacheY - ysize, ysize);
                Buffer.BlockCopy(_cache, udst + 8 * _cacheUVStride, _cache, _cacheU - uvsize, uvsize);
                Buffer.BlockCopy(_cache, vdst + 8 * _cacheUVStride, _cache, _cacheV - uvsize, uvsize);
            }
        }

        // ---------------------------------------------------------------- io_dec.c

        // InitRGBRescaler: Y, U and V of the crop window are each rescaled to the output size, then converted.
        void InitRGBRescaler()
        {
            int outW = _sink.Width, outH = _sink.Height;
            int inW = _cropRight - _cropLeft, inH = _cropBottom - _cropTop; // io->mb_w, io->mb_h
            int uvInWidth = (inW + 1) >> 1;
            int uvInHeight = (inH + 1) >> 1;
            _scalerY = new WebPRescaler(inW, inH, outW, outH, 1);
            _scalerU = new WebPRescaler(uvInWidth, uvInHeight, outW, outH, 1);
            _scalerV = new WebPRescaler(uvInWidth, uvInHeight, outW, outH, 1);
        }

        // EmitRescaledRGB: feeds mbH luma rows (and their chroma rows) to the rescalers, exports what's ready.
        int EmitRescaledRGB(int ioY, int ioU, int ioV, int mbH)
        {
            WebPRescaler sy = _scalerY!, su = _scalerU!, sv = _scalerV!;
            byte[] cache = _cache;
            int yStride = _cacheYStride, uvStride = _cacheUVStride;
            int uvMbH = (mbH + 1) >> 1;
            int j = 0, uvJ = 0;
            int numLinesOut = 0;
            while (j < mbH)
            {
                int yLinesIn = sy.Import(mbH - j, cache.AsSpan(ioY + j * yStride), yStride);
                j += yLinesIn;
                int uLinesIn = 0;
                if (su.NeededLines(uvMbH - uvJ) != 0)
                {
                    uLinesIn = su.Import(uvMbH - uvJ, cache.AsSpan(ioU + uvJ * uvStride), uvStride);
                    int vLinesIn = sv.Import(uvMbH - uvJ, cache.AsSpan(ioV + uvJ * uvStride), uvStride);
                    if (uLinesIn != vLinesIn) throw new WebPDecodeException(WebPStatus.BitstreamError, "Rescaler out of step.");
                    uvJ += uLinesIn;
                }
                int exported = ExportRGB(_lastY + numLinesOut);
                numLinesOut += exported;
                if (yLinesIn == 0 && uLinesIn == 0 && exported == 0)
                    throw new WebPDecodeException(WebPStatus.BitstreamError, "Rescaler out of step.");
            }
            return numLinesOut;
        }

        // ExportRGB: for RGB rescaling, U/V can be +1/-1 line from Y, hence the double test.
        int ExportRGB(int yPos)
        {
            WebPRescaler sy = _scalerY!, su = _scalerU!, sv = _scalerV!;
            int numLinesOut = 0;
            while (sy.HasPendingOutput && su.HasPendingOutput)
            {
                sy.ExportRow();
                su.ExportRow();
                sv.ExportRow();
                VP8Yuv.Yuv444Row(sy.Dst, su.Dst, sv.Dst, _sink.Row(yPos + numLinesOut), sy.DstWidth, _layout);
                ++numLinesOut;
            }
            return numLinesOut;
        }

        // Point-sampling U/V sampler (EmitSampledRGB + WebPSamplerProcessPlane).
        void EmitSampledRGB(int y, int u, int v, int mbY, int mbW, int mbH)
        {
            byte[] cache = _cache;
            int w = mbW;
            for (int j = 0; j < mbH; ++j)
            {
                VP8Yuv.SampleRow(cache, y, cache, u, v, _sink.Row(mbY + j), w, _layout);
                y += _cacheYStride;
                if ((j & 1) != 0)
                {
                    u += _cacheUVStride;
                    v += _cacheUVStride;
                }
            }
        }

        // Fancy upsampling. Leaves one row unfinished behind (saved in tmp_y/u/v) except at the end.
        void EmitFancyRGB(int curY, int curU, int curV, int mbY, int mbW, int mbH)
        {
            byte[] cache = _cache;
            byte[] tmpY = _tmpY, tmpU = _tmpU, tmpV = _tmpV;
            PixelSink sink = _sink;
            int yStride = _cacheYStride, uvStride = _cacheUVStride;
            int y = mbY;
            int yEnd = mbY + mbH;
            int uvW = (mbW + 1) / 2;
            int dst = y; // output row index

            if (y == 0)
            {
                // First line is special cased. We mirror the u/v samples at boundary.
                VP8Yuv.UpsampleLinePair(cache, curY, cache, 0, false, cache, curU, cache, curV, cache, curU, cache, curV,
                    sink.Row(dst), default, mbW, _layout);
            }
            else
            {
                // We can finish the left-over line from previous call.
                VP8Yuv.UpsampleLinePair(tmpY, 0, cache, curY, true, tmpU, 0, tmpV, 0, cache, curU, cache, curV,
                    sink.Row(dst - 1), sink.Row(dst), mbW, _layout);
            }
            // Loop over each output pairs of row.
            int topU = curU, topV = curV;
            for (; y + 2 < yEnd; y += 2)
            {
                topU = curU;
                topV = curV;
                curU += uvStride;
                curV += uvStride;
                dst += 2;
                curY += 2 * yStride;
                VP8Yuv.UpsampleLinePair(cache, curY - yStride, cache, curY, true, cache, topU, cache, topV, cache, curU, cache, curV,
                    sink.Row(dst - 1), sink.Row(dst), mbW, _layout);
            }
            // move to last row
            curY += yStride;
            if (_cropTop + yEnd < _cropBottom)
            {
                // Save the unfinished samples for next call (as we're not done yet).
                Buffer.BlockCopy(cache, curY, tmpY, 0, mbW);
                Buffer.BlockCopy(cache, curU, tmpU, 0, uvW);
                Buffer.BlockCopy(cache, curV, tmpV, 0, uvW);
            }
            else
            {
                // Process the very last row of even-sized picture
                if ((yEnd & 1) == 0)
                {
                    VP8Yuv.UpsampleLinePair(cache, curY, cache, 0, false, cache, curU, cache, curV, cache, curU, cache, curV,
                        sink.Row(dst + 1), default, mbW, _layout);
                }
            }
        }
    }
}
