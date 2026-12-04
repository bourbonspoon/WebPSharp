// WebPSharp - a pure C# port of libwebp.
// Copyright (c) 2026 Tim Gunn and the WebPSharp contributors.
// Portions Copyright (c) 2015 Google Inc. BSD-3-Clause: see LICENSE.
//
// Ported from libwebp src/dsp/lossless_enc.c (portable C), the encoder half of src/dsp/lossless.h and
// src/dsp/lossless_common.h (fast log2, prefix encoding, pixel arithmetic) and the predictors of src/dsp/lossless.c.

using System;
using System.Runtime.CompilerServices;

namespace WebPSharp.Lossless
{
    /// <summary>VP8LMultipliers: members are bytes, so negative values wrap mod 256.</summary>
    internal struct VP8LMultipliers
    {
        public byte GreenToRed;
        public byte GreenToBlue;
        public byte RedToBlue;
    }

    /// <summary>VP8LStreaks: counts[2] (0 = zero streak, 1 = non-zero), streaks[2][2] (streak &lt;= 3 / &gt; 3).</summary>
    internal struct VP8LStreaks
    {
        public int Counts0, Counts1;
        public int Streaks00, Streaks01, Streaks10, Streaks11;
    }

    /// <summary>VP8LBitEntropy.</summary>
    internal struct VP8LBitEntropy
    {
        public ulong Entropy;
        public uint Sum;
        public int Nonzeros;
        public uint MaxVal;
        public uint NonzeroCode;
    }

    internal static class LosslessEncDsp
    {
        public const int LogLookupIdxMax = 256;
        public const int ApproxLogWithCorrectionMax = 65536;
        public const int ApproxLogMax = 4096;
        public const int Log2PrecisionBits = 23;
        public const double Log2ReciprocalFixedDouble = 12102203.161561485379934310913085937500;
        public const ulong Log2ReciprocalFixed = 12102203UL;
        public const int PrefixLookupIdxMax = 512;
        public const uint NonTrivialSym = 0xffff; // VP8L_NON_TRIVIAL_SYM

        public static readonly uint[] kLog2Table = {
            0u, 0u, 8388608u, 13295629u, 16777216u, 19477745u, 21684237u, 23549800u,
            25165824u, 26591258u, 27866353u, 29019816u, 30072845u, 31041538u, 31938408u, 32773374u,
            33554432u, 34288123u, 34979866u, 35634199u, 36254961u, 36845429u, 37408424u, 37946388u,
            38461453u, 38955489u, 39430146u, 39886887u, 40327016u, 40751698u, 41161982u, 41558811u,
            41943040u, 42315445u, 42676731u, 43027545u, 43368474u, 43700062u, 44022807u, 44337167u,
            44643569u, 44942404u, 45234037u, 45518808u, 45797032u, 46069003u, 46334996u, 46595268u,
            46850061u, 47099600u, 47344097u, 47583753u, 47818754u, 48049279u, 48275495u, 48497560u,
            48715624u, 48929828u, 49140306u, 49347187u, 49550590u, 49750631u, 49947419u, 50141058u,
            50331648u, 50519283u, 50704053u, 50886044u, 51065339u, 51242017u, 51416153u, 51587818u,
            51757082u, 51924012u, 52088670u, 52251118u, 52411415u, 52569616u, 52725775u, 52879946u,
            53032177u, 53182516u, 53331012u, 53477707u, 53622645u, 53765868u, 53907416u, 54047327u,
            54185640u, 54322389u, 54457611u, 54591338u, 54723604u, 54854440u, 54983876u, 55111943u,
            55238669u, 55364082u, 55488208u, 55611074u, 55732705u, 55853126u, 55972361u, 56090432u,
            56207362u, 56323174u, 56437887u, 56551524u, 56664103u, 56775645u, 56886168u, 56995691u,
            57104232u, 57211808u, 57318436u, 57424133u, 57528914u, 57632796u, 57735795u, 57837923u,
            57939198u, 58039632u, 58139239u, 58238033u, 58336027u, 58433234u, 58529666u, 58625336u,
            58720256u, 58814437u, 58907891u, 59000628u, 59092661u, 59183999u, 59274652u, 59364632u,
            59453947u, 59542609u, 59630625u, 59718006u, 59804761u, 59890898u, 59976426u, 60061354u,
            60145690u, 60229443u, 60312620u, 60395229u, 60477278u, 60558775u, 60639726u, 60720140u,
            60800023u, 60879382u, 60958224u, 61036555u, 61114383u, 61191714u, 61268554u, 61344908u,
            61420785u, 61496188u, 61571124u, 61645600u, 61719620u, 61793189u, 61866315u, 61939001u,
            62011253u, 62083076u, 62154476u, 62225457u, 62296024u, 62366182u, 62435935u, 62505289u,
            62574248u, 62642816u, 62710997u, 62778797u, 62846219u, 62913267u, 62979946u, 63046260u,
            63112212u, 63177807u, 63243048u, 63307939u, 63372484u, 63436687u, 63500551u, 63564080u,
            63627277u, 63690146u, 63752690u, 63814912u, 63876816u, 63938405u, 63999682u, 64060650u,
            64121313u, 64181673u, 64241734u, 64301498u, 64360969u, 64420148u, 64479040u, 64537646u,
            64595970u, 64654014u, 64711782u, 64769274u, 64826495u, 64883447u, 64940132u, 64996553u,
            65052711u, 65108611u, 65164253u, 65219641u, 65274776u, 65329662u, 65384299u, 65438691u,
            65492840u, 65546747u, 65600416u, 65653847u, 65707044u, 65760008u, 65812741u, 65865245u,
            65917522u, 65969575u, 66021404u, 66073013u, 66124403u, 66175575u, 66226531u, 66277275u,
            66327806u, 66378127u, 66428240u, 66478146u, 66527847u, 66577345u, 66626641u, 66675737u,
            66724635u, 66773336u, 66821842u, 66870154u, 66918274u, 66966204u, 67013944u, 67061497u,
        };
        public static readonly ulong[] kSLog2Table = {
            0UL, 0UL, 16777216UL, 39886887UL, 67108864UL, 97388723UL,
            130105423UL, 164848600UL, 201326592UL, 239321324UL, 278663526UL, 319217973UL,
            360874141UL, 403539997UL, 447137711UL, 491600606UL, 536870912UL, 582898099UL,
            629637592UL, 677049776UL, 725099212UL, 773754010UL, 822985323UL, 872766924UL,
            923074875UL, 973887230UL, 1025183802UL, 1076945958UL, 1129156447UL, 1181799249UL,
            1234859451UL, 1288323135UL, 1342177280UL, 1396409681UL, 1451008871UL, 1505964059UL,
            1561265072UL, 1616902301UL, 1672866655UL, 1729149526UL, 1785742744UL, 1842638548UL,
            1899829557UL, 1957308741UL, 2015069397UL, 2073105127UL, 2131409817UL, 2189977618UL,
            2248802933UL, 2307880396UL, 2367204859UL, 2426771383UL, 2486575220UL, 2546611805UL,
            2606876748UL, 2667365819UL, 2728074942UL, 2789000187UL, 2850137762UL, 2911484006UL,
            2973035382UL, 3034788471UL, 3096739966UL, 3158886666UL, 3221225472UL, 3283753383UL,
            3346467489UL, 3409364969UL, 3472443085UL, 3535699182UL, 3599130679UL, 3662735070UL,
            3726509920UL, 3790452862UL, 3854561593UL, 3918833872UL, 3983267519UL, 4047860410UL,
            4112610476UL, 4177515704UL, 4242574127UL, 4307783833UL, 4373142952UL, 4438649662UL,
            4504302186UL, 4570098787UL, 4636037770UL, 4702117480UL, 4768336298UL, 4834692645UL,
            4901184974UL, 4967811774UL, 5034571569UL, 5101462912UL, 5168484389UL, 5235634615UL,
            5302912235UL, 5370315922UL, 5437844376UL, 5505496324UL, 5573270518UL, 5641165737UL,
            5709180782UL, 5777314477UL, 5845565671UL, 5913933235UL, 5982416059UL, 6051013057UL,
            6119723161UL, 6188545324UL, 6257478518UL, 6326521733UL, 6395673979UL, 6464934282UL,
            6534301685UL, 6603775250UL, 6673354052UL, 6743037185UL, 6812823756UL, 6882712890UL,
            6952703725UL, 7022795412UL, 7092987118UL, 7163278025UL, 7233667324UL, 7304154222UL,
            7374737939UL, 7445417707UL, 7516192768UL, 7587062379UL, 7658025806UL, 7729082328UL,
            7800231234UL, 7871471825UL, 7942803410UL, 8014225311UL, 8085736859UL, 8157337394UL,
            8229026267UL, 8300802839UL, 8372666477UL, 8444616560UL, 8516652476UL, 8588773618UL,
            8660979393UL, 8733269211UL, 8805642493UL, 8878098667UL, 8950637170UL, 9023257446UL,
            9095958945UL, 9168741125UL, 9241603454UL, 9314545403UL, 9387566451UL, 9460666086UL,
            9533843800UL, 9607099093UL, 9680431471UL, 9753840445UL, 9827325535UL, 9900886263UL,
            9974522161UL, 10048232765UL, 10122017615UL, 10195876260UL, 10269808253UL, 10343813150UL,
            10417890516UL, 10492039919UL, 10566260934UL, 10640553138UL, 10714916116UL, 10789349456UL,
            10863852751UL, 10938425600UL, 11013067604UL, 11087778372UL, 11162557513UL, 11237404645UL,
            11312319387UL, 11387301364UL, 11462350205UL, 11537465541UL, 11612647010UL, 11687894253UL,
            11763206912UL, 11838584638UL, 11914027082UL, 11989533899UL, 12065104750UL, 12140739296UL,
            12216437206UL, 12292198148UL, 12368021795UL, 12443907826UL, 12519855920UL, 12595865759UL,
            12671937032UL, 12748069427UL, 12824262637UL, 12900516358UL, 12976830290UL, 13053204134UL,
            13129637595UL, 13206130381UL, 13282682202UL, 13359292772UL, 13435961806UL, 13512689025UL,
            13589474149UL, 13666316903UL, 13743217014UL, 13820174211UL, 13897188225UL, 13974258793UL,
            14051385649UL, 14128568535UL, 14205807192UL, 14283101363UL, 14360450796UL, 14437855239UL,
            14515314443UL, 14592828162UL, 14670396151UL, 14748018167UL, 14825693972UL, 14903423326UL,
            14981205995UL, 15059041743UL, 15136930339UL, 15214871554UL, 15292865160UL, 15370910930UL,
            15449008641UL, 15527158071UL, 15605359001UL, 15683611210UL, 15761914485UL, 15840268608UL,
            15918673369UL, 15997128556UL, 16075633960UL, 16154189373UL, 16232794589UL, 16311449405UL,
            16390153617UL, 16468907026UL, 16547709431UL, 16626560636UL, 16705460444UL, 16784408661UL,
            16863405094UL, 16942449552UL, 17021541845UL, 17100681785UL,
        };
        public static readonly sbyte[] kPrefixEncodeCodeCode = {
            0, 0, 1, 2, 3, 4, 4, 5, 5, 6, 6, 6, 6, 7, 7, 7,
            7, 8, 8, 8, 8, 8, 8, 8, 8, 9, 9, 9, 9, 9, 9, 9,
            9, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10, 10,
            10, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11, 11,
            11, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12,
            12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12, 12,
            12, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13,
            13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13, 13,
            13, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14,
            14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14,
            14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14,
            14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14, 14,
            14, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
            15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
            15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
            15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
            15, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
            16, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
            17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
            17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
            17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
            17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
            17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
            17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
            17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17,
        };
        public static readonly sbyte[] kPrefixEncodeCodeExtraBits = {
            0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 2,
            2, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3,
            3, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,
            4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,
            4, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
            5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
            5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
            5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5,
            5, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
            6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
            6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
            6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
            6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
            6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
            6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
            6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6, 6,
            6, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
            7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
        };
        public static readonly byte[] kPrefixEncodeExtraBitsValue = {
            0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 1, 2, 3, 0, 1, 2,
            3, 0, 1, 2, 3, 4, 5, 6, 7, 0, 1, 2, 3, 4, 5, 6,
            7, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            15, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            15, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30,
            31, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30,
            31, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30,
            31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46,
            47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62,
            63, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30,
            31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46,
            47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62,
            63, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30,
            31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46,
            47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62,
            63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78,
            79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94,
            95, 96, 97, 98, 99, 100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110,
            111, 112, 113, 114, 115, 116, 117, 118, 119, 120, 121, 122, 123, 124, 125, 126,
            127, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14,
            15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30,
            31, 32, 33, 34, 35, 36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46,
            47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58, 59, 60, 61, 62,
            63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74, 75, 76, 77, 78,
            79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89, 90, 91, 92, 93, 94,
            95, 96, 97, 98, 99, 100, 101, 102, 103, 104, 105, 106, 107, 108, 109, 110,
            111, 112, 113, 114, 115, 116, 117, 118, 119, 120, 121, 122, 123, 124, 125, 126,
        };

        // ------------------------------------------------------------------ bit helpers

        /// <summary>floor(log2(n)), n &gt; 0 (BitsLog2Floor).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BitsLog2Floor(uint n)
        {
            int log = 0;
            if (n >= 1u << 16) { log += 16; n >>= 16; }
            if (n >= 1u << 8) { log += 8; n >>= 8; }
            if (n >= 1u << 4) { log += 4; n >>= 4; }
            if (n >= 1u << 2) { log += 2; n >>= 2; }
            if (n >= 1u << 1) { log += 1; }
            return log;
        }

        /// <summary>Count of trailing zeros, n &gt; 0 (BitsCtz).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int BitsCtz(uint n)
        {
            int c = 0;
            while ((n & 1) == 0) { n >>= 1; c++; }
            return c;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int SubSampleSize(int size, int samplingBits) =>
            (int)(((uint)size + (1u << samplingBits) - 1) >> samplingBits);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int NearLosslessBits(int nearLosslessQuality) => 5 - nearLosslessQuality / 20;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong RightShiftRound(ulong v, int shift) => (v + (1UL << shift >> 1)) >> shift;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long DivRound(long a, long b) => ((a < 0) == (b < 0)) ? ((a + b / 2) / b) : ((a - b / 2) / b);

        // ------------------------------------------------------------------ fast log

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint FastLog2(uint v) => v < LogLookupIdxMax ? kLog2Table[v] : FastLog2Slow(v);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ulong FastSLog2(uint v) => v < LogLookupIdxMax ? kSLog2Table[v] : FastSLog2Slow(v);

        static ulong FastSLog2Slow(uint v)
        {
            if (v < ApproxLogWithCorrectionMax)
            {
                ulong origV = v;
                ulong logCnt = (ulong)(BitsLog2Floor(v) - 7);
                uint y = 1u << (int)logCnt;
                v >>= (int)logCnt;
                ulong correction = Log2ReciprocalFixed * (origV & (y - 1));
                return origV * (kLog2Table[v] + (logCnt << Log2PrecisionBits)) + correction;
            }
            return (ulong)(Log2ReciprocalFixedDouble * v * Math.Log((double)v) + .5);
        }

        static uint FastLog2Slow(uint v)
        {
            if (v < ApproxLogWithCorrectionMax)
            {
                uint origV = v;
                uint logCnt = (uint)(BitsLog2Floor(v) - 7);
                uint y = 1u << (int)logCnt;
                v >>= (int)logCnt;
                uint log2 = kLog2Table[v] + (logCnt << Log2PrecisionBits);
                if (origV >= ApproxLogMax)
                {
                    ulong correction = Log2ReciprocalFixed * (origV & (y - 1));
                    log2 += (uint)DivRound((long)correction, origV);
                }
                return log2;
            }
            return (uint)(Log2ReciprocalFixedDouble * Math.Log((double)v) + .5);
        }

        // ------------------------------------------------------------------ prefix encoding

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void PrefixEncodeBits(int distance, out int code, out int extraBits)
        {
            if (distance < PrefixLookupIdxMax)
            {
                code = kPrefixEncodeCodeCode[distance];
                extraBits = kPrefixEncodeCodeExtraBits[distance];
            }
            else
            {
                int highestBit = BitsLog2Floor((uint)--distance);
                int secondHighestBit = (distance >> (highestBit - 1)) & 1;
                extraBits = highestBit - 1;
                code = 2 * highestBit + secondHighestBit;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void PrefixEncode(int distance, out int code, out int extraBits, out int extraBitsValue)
        {
            if (distance < PrefixLookupIdxMax)
            {
                code = kPrefixEncodeCodeCode[distance];
                extraBits = kPrefixEncodeCodeExtraBits[distance];
                extraBitsValue = kPrefixEncodeExtraBitsValue[distance];
            }
            else
            {
                int highestBit = BitsLog2Floor((uint)--distance);
                int secondHighestBit = (distance >> (highestBit - 1)) & 1;
                extraBits = highestBit - 1;
                extraBitsValue = distance & ((1 << extraBits) - 1);
                code = 2 * highestBit + secondHighestBit;
            }
        }

        // ------------------------------------------------------------------ pixel arithmetic

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint AddPixels(uint a, uint b)
        {
            uint alphaAndGreen = (a & 0xff00ff00u) + (b & 0xff00ff00u);
            uint redAndBlue = (a & 0x00ff00ffu) + (b & 0x00ff00ffu);
            return (alphaAndGreen & 0xff00ff00u) | (redAndBlue & 0x00ff00ffu);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint SubPixels(uint a, uint b)
        {
            uint alphaAndGreen = 0x00ff00ffu + (a & 0xff00ff00u) - (b & 0xff00ff00u);
            uint redAndBlue = 0xff00ff00u + (a & 0x00ff00ffu) - (b & 0x00ff00ffu);
            return (alphaAndGreen & 0xff00ff00u) | (redAndBlue & 0x00ff00ffu);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Average2(uint a0, uint a1) => (((a0 ^ a1) & 0xfefefefeu) >> 1) + (a0 & a1);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Average3(uint a0, uint a1, uint a2) => Average2(Average2(a0, a2), a1);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Average4(uint a0, uint a1, uint a2, uint a3) => Average2(Average2(a0, a1), Average2(a2, a3));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Clip255(uint a) => a < 256 ? a : ~a >> 24;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint AddSubtractComponentFull(int a, int b, int c) => Clip255((uint)(a + b - c));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint ClampedAddSubtractFull(uint c0, uint c1, uint c2)
        {
            uint a = AddSubtractComponentFull((int)(c0 >> 24), (int)(c1 >> 24), (int)(c2 >> 24));
            uint r = AddSubtractComponentFull((int)((c0 >> 16) & 0xff), (int)((c1 >> 16) & 0xff), (int)((c2 >> 16) & 0xff));
            uint g = AddSubtractComponentFull((int)((c0 >> 8) & 0xff), (int)((c1 >> 8) & 0xff), (int)((c2 >> 8) & 0xff));
            uint b = AddSubtractComponentFull((int)(c0 & 0xff), (int)(c1 & 0xff), (int)(c2 & 0xff));
            return (a << 24) | (r << 16) | (g << 8) | b;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint AddSubtractComponentHalf(int a, int b) => Clip255((uint)(a + (a - b) / 2));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint ClampedAddSubtractHalf(uint c0, uint c1, uint c2)
        {
            uint ave = Average2(c0, c1);
            uint a = AddSubtractComponentHalf((int)(ave >> 24), (int)(c2 >> 24));
            uint r = AddSubtractComponentHalf((int)((ave >> 16) & 0xff), (int)((c2 >> 16) & 0xff));
            uint g = AddSubtractComponentHalf((int)((ave >> 8) & 0xff), (int)((c2 >> 8) & 0xff));
            uint b = AddSubtractComponentHalf((int)(ave & 0xff), (int)(c2 & 0xff));
            return (a << 24) | (r << 16) | (g << 8) | b;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static int Sub3(int a, int b, int c)
        {
            int pb = b - c;
            int pa = a - c;
            return Math.Abs(pb) - Math.Abs(pa);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Select(uint a, uint b, uint c)
        {
            int paMinusPb =
                Sub3((int)(a >> 24), (int)(b >> 24), (int)(c >> 24)) +
                Sub3((int)((a >> 16) & 0xff), (int)((b >> 16) & 0xff), (int)((c >> 16) & 0xff)) +
                Sub3((int)((a >> 8) & 0xff), (int)((b >> 8) & 0xff), (int)((c >> 8) & 0xff)) +
                Sub3((int)(a & 0xff), (int)(b & 0xff), (int)(c & 0xff));
            return paMinusPb <= 0 ? a : b;
        }

        /// <summary>VP8LPredictor{mode}_C: left = arr[l], top row starts at arr[t] (top[-1] = arr[t - 1]).</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint Predict(int mode, uint[] la, int l, uint[] ta, int t)
        {
            switch (mode)
            {
                default: return 0xff000000u;
                case 1: return la[l];
                case 2: return ta[t];
                case 3: return ta[t + 1];
                case 4: return ta[t - 1];
                case 5: return Average3(la[l], ta[t], ta[t + 1]);
                case 6: return Average2(la[l], ta[t - 1]);
                case 7: return Average2(la[l], ta[t]);
                case 8: return Average2(ta[t - 1], ta[t]);
                case 9: return Average2(ta[t], ta[t + 1]);
                case 10: return Average4(la[l], ta[t - 1], ta[t], ta[t + 1]);
                case 11: return Select(ta[t], la[l], ta[t - 1]);
                case 12: return ClampedAddSubtractFull(la[l], ta[t], ta[t - 1]);
                case 13: return ClampedAddSubtractHalf(la[l], ta[t], ta[t - 1]);
            }
        }

        /// <summary>
        /// VP8LPredictorsSub[mode]: out[o + x] = in[i + x] - pred(left = in[i + x - 1], top = upper[u + x]).
        /// Modes 14 and 15 are mode 0 (padding sentinels).
        /// </summary>
        public static void PredictorSub(int mode, uint[] inp, int i, uint[] upper, int u, int numPixels, uint[] outp, int o)
        {
            int x;
            switch (mode)
            {
                case 0:
                case 14:
                case 15:
                    for (x = 0; x < numPixels; ++x) outp[o + x] = SubPixels(inp[i + x], 0xff000000u);
                    break;
                case 1:
                    for (x = 0; x < numPixels; ++x) outp[o + x] = SubPixels(inp[i + x], inp[i + x - 1]);
                    break;
                case 2:
                    for (x = 0; x < numPixels; ++x) outp[o + x] = SubPixels(inp[i + x], upper[u + x]);
                    break;
                case 3:
                    for (x = 0; x < numPixels; ++x) outp[o + x] = SubPixels(inp[i + x], upper[u + x + 1]);
                    break;
                case 4:
                    for (x = 0; x < numPixels; ++x) outp[o + x] = SubPixels(inp[i + x], upper[u + x - 1]);
                    break;
                default:
                    for (x = 0; x < numPixels; ++x) outp[o + x] = SubPixels(inp[i + x], Predict(mode, inp, i + x - 1, upper, u + x));
                    break;
            }
        }

        // ------------------------------------------------------------------ entropy

        public static ulong CombinedShannonEntropy(uint[] X, int xo, uint[] Y, int yo)
        {
            ulong retval = 0;
            uint sumX = 0, sumXY = 0;
            for (int i = 0; i < 256; ++i)
            {
                uint x = X[xo + i];
                if (x != 0)
                {
                    uint xy = x + Y[yo + i];
                    sumX += x;
                    retval += FastSLog2(x);
                    sumXY += xy;
                    retval += FastSLog2(xy);
                }
                else if (Y[yo + i] != 0)
                {
                    sumXY += Y[yo + i];
                    retval += FastSLog2(Y[yo + i]);
                }
            }
            retval = FastSLog2(sumX) + FastSLog2(sumXY) - retval;
            return retval;
        }

        public static ulong ShannonEntropy(uint[] X, int xo, int n)
        {
            ulong retval = 0;
            uint sumX = 0;
            for (int i = 0; i < n; ++i)
            {
                int x = (int)X[xo + i];
                if (x != 0)
                {
                    sumX += (uint)x;
                    retval += FastSLog2((uint)x);
                }
            }
            retval = FastSLog2(sumX) - retval;
            return retval;
        }

        public static void BitEntropyInit(ref VP8LBitEntropy e)
        {
            e.Entropy = 0;
            e.Sum = 0;
            e.Nonzeros = 0;
            e.MaxVal = 0;
            e.NonzeroCode = NonTrivialSym;
        }

        public static void BitsEntropyUnrefined(uint[] array, int ao, int n, ref VP8LBitEntropy entropy)
        {
            BitEntropyInit(ref entropy);
            for (int i = 0; i < n; ++i)
            {
                uint v = array[ao + i];
                if (v != 0)
                {
                    entropy.Sum += v;
                    entropy.NonzeroCode = (uint)i;
                    ++entropy.Nonzeros;
                    entropy.Entropy += FastSLog2(v);
                    if (entropy.MaxVal < v) entropy.MaxVal = v;
                }
            }
            entropy.Entropy = FastSLog2(entropy.Sum) - entropy.Entropy;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void GetEntropyUnrefinedHelper(uint valPrev, int i, int iPrev, ref VP8LBitEntropy bitEntropy, ref VP8LStreaks stats)
        {
            int streak = i - iPrev;
            if (valPrev != 0)
            {
                bitEntropy.Sum += valPrev * (uint)streak;
                bitEntropy.Nonzeros += streak;
                bitEntropy.NonzeroCode = (uint)iPrev;
                bitEntropy.Entropy += FastSLog2(valPrev) * (ulong)streak;
                if (bitEntropy.MaxVal < valPrev) bitEntropy.MaxVal = valPrev;
                if (streak > 3) { stats.Counts1++; stats.Streaks11 += streak; }
                else stats.Streaks10 += streak;
            }
            else
            {
                if (streak > 3) { stats.Counts0++; stats.Streaks01 += streak; }
                else stats.Streaks00 += streak;
            }
        }

        public static void GetEntropyUnrefined(uint[] X, int xo, int length, ref VP8LBitEntropy bitEntropy, ref VP8LStreaks stats)
        {
            int i;
            int iPrev = 0;
            uint xPrev = X[xo];
            stats = default;
            BitEntropyInit(ref bitEntropy);
            for (i = 1; i < length; ++i)
            {
                uint x = X[xo + i];
                if (x != xPrev)
                {
                    GetEntropyUnrefinedHelper(xPrev, i, iPrev, ref bitEntropy, ref stats);
                    xPrev = x;
                    iPrev = i;
                }
            }
            GetEntropyUnrefinedHelper(xPrev, i, iPrev, ref bitEntropy, ref stats);
            bitEntropy.Entropy = FastSLog2(bitEntropy.Sum) - bitEntropy.Entropy;
        }

        public static void GetCombinedEntropyUnrefined(uint[] X, int xo, uint[] Y, int yo, int length, ref VP8LBitEntropy bitEntropy, ref VP8LStreaks stats)
        {
            int i;
            int iPrev = 0;
            uint xyPrev = X[xo] + Y[yo];
            stats = default;
            BitEntropyInit(ref bitEntropy);
            for (i = 1; i < length; ++i)
            {
                uint xy = X[xo + i] + Y[yo + i];
                if (xy != xyPrev)
                {
                    GetEntropyUnrefinedHelper(xyPrev, i, iPrev, ref bitEntropy, ref stats);
                    xyPrev = xy;
                    iPrev = i;
                }
            }
            GetEntropyUnrefinedHelper(xyPrev, i, iPrev, ref bitEntropy, ref stats);
            bitEntropy.Entropy = FastSLog2(bitEntropy.Sum) - bitEntropy.Entropy;
        }

        /// <summary>ExtraCost_C.</summary>
        public static uint ExtraCost(uint[] population, int po, int length)
        {
            uint cost = population[po + 4] + population[po + 5];
            for (int i = 2; i < length / 2 - 1; ++i)
                cost += (uint)i * (population[po + 2 * i + 2] + population[po + 2 * i + 3]);
            return cost;
        }

        // ------------------------------------------------------------------ transforms

        public static void SubtractGreenFromBlueAndRed(uint[] argbData, int o, int numPixels)
        {
            for (int i = 0; i < numPixels; ++i)
            {
                int argb = (int)argbData[o + i];
                int green = (argb >> 8) & 0xff;
                uint newR = (uint)((((argb >> 16) & 0xff) - green) & 0xff);
                uint newB = (uint)(((argb & 0xff) - green) & 0xff);
                argbData[o + i] = ((uint)argb & 0xff00ff00u) | (newR << 16) | newB;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int ColorTransformDelta(sbyte colorPred, sbyte color) => (colorPred * color) >> 5;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static sbyte U32ToS8(uint v) => (sbyte)(byte)(v & 0xff);

        public static void TransformColor(in VP8LMultipliers m, uint[] data, int o, int numPixels)
        {
            for (int i = 0; i < numPixels; ++i)
            {
                uint argb = data[o + i];
                sbyte green = U32ToS8(argb >> 8);
                sbyte red = U32ToS8(argb >> 16);
                int newRed = red & 0xff;
                int newBlue = (int)(argb & 0xff);
                newRed -= ColorTransformDelta((sbyte)m.GreenToRed, green);
                newRed &= 0xff;
                newBlue -= ColorTransformDelta((sbyte)m.GreenToBlue, green);
                newBlue -= ColorTransformDelta((sbyte)m.RedToBlue, red);
                newBlue &= 0xff;
                data[o + i] = (argb & 0xff00ff00u) | ((uint)newRed << 16) | (uint)newBlue;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte TransformColorRed(byte greenToRed, uint argb)
        {
            sbyte green = U32ToS8(argb >> 8);
            int newRed = (int)(argb >> 16);
            newRed -= ColorTransformDelta((sbyte)greenToRed, green);
            return (byte)(newRed & 0xff);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static byte TransformColorBlue(byte greenToBlue, byte redToBlue, uint argb)
        {
            sbyte green = U32ToS8(argb >> 8);
            sbyte red = U32ToS8(argb >> 16);
            int newBlue = (int)(argb & 0xff);
            newBlue -= ColorTransformDelta((sbyte)greenToBlue, green);
            newBlue -= ColorTransformDelta((sbyte)redToBlue, red);
            return (byte)(newBlue & 0xff);
        }

        public static void CollectColorRedTransforms(uint[] argb, int o, int stride, int tileWidth, int tileHeight, int greenToRed, uint[] histo)
        {
            while (tileHeight-- > 0)
            {
                for (int x = 0; x < tileWidth; ++x) ++histo[TransformColorRed((byte)greenToRed, argb[o + x])];
                o += stride;
            }
        }

        public static void CollectColorBlueTransforms(uint[] argb, int o, int stride, int tileWidth, int tileHeight, int greenToBlue, int redToBlue, uint[] histo)
        {
            while (tileHeight-- > 0)
            {
                for (int x = 0; x < tileWidth; ++x) ++histo[TransformColorBlue((byte)greenToBlue, (byte)redToBlue, argb[o + x])];
                o += stride;
            }
        }

        // ------------------------------------------------------------------ vectors

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddVector(uint[] a, int ao, uint[] b, int bo, uint[] outp, int oo, int size)
        {
            for (int i = 0; i < size; ++i) outp[oo + i] = a[ao + i] + b[bo + i];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void AddVectorEq(uint[] a, int ao, uint[] outp, int oo, int size)
        {
            for (int i = 0; i < size; ++i) outp[oo + i] += a[ao + i];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int VectorMismatch(uint[] array1, int o1, uint[] array2, int o2, int length)
        {
            int matchLen = 0;
            while (matchLen < length && array1[o1 + matchLen] == array2[o2 + matchLen]) ++matchLen;
            return matchLen;
        }

        public static void BundleColorMap(byte[] row, int ro, int width, int xbits, uint[] dst, int d)
        {
            if (xbits > 0)
            {
                int bitDepth = 1 << (3 - xbits);
                int mask = (1 << xbits) - 1;
                uint code = 0xff000000;
                for (int x = 0; x < width; ++x)
                {
                    int xsub = x & mask;
                    if (xsub == 0) code = 0xff000000;
                    code |= (uint)row[ro + x] << (8 + bitDepth * xsub);
                    dst[d + (x >> xbits)] = code;
                }
            }
            else
            {
                for (int x = 0; x < width; ++x) dst[d + x] = 0xff000000 | ((uint)row[ro + x] << 8);
            }
        }
    }
}
