/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* ZlibInflate.cs -- raw deflate decoding, transcoded from zlib     (ZINF_)   */
/*----------------------------------------------------------------------------*/
/* A managed transcode of zlib 1.3.1's inflate -- inftrees.c, inffast.c and   */
/* inflate.c -- so the library decodes deflate data in the caller's buffers,  */
/* with no allocation of its own and no framework stream, and gives the same  */
/* answers as zlib 1.3.1 itself.                                              */
/*                                                                            */
/* ALTERED SOURCE, PLAINLY MARKED, AS zlib's LICENCE ASKS.  The original is   */
/* zlib 1.3.1, Copyright (C) 1995-2024 Jean-loup Gailly and Mark Adler, under */
/* this licence:                                                              */
/*                                                                            */
/*   This software is provided 'as-is', without any express or implied        */
/*   warranty.  In no event will the authors be held liable for any damages   */
/*   arising from the use of this software.                                   */
/*                                                                            */
/*   Permission is granted to anyone to use this software for any purpose,    */
/*   including commercial applications, and to alter it and redistribute it   */
/*   freely, subject to the following restrictions:                           */
/*                                                                            */
/*   1. The origin of this software must not be misrepresented; you must not  */
/*      claim that you wrote the original software. If you use this software  */
/*      in a product, an acknowledgment in the product documentation would be */
/*      appreciated but is not required.                                      */
/*   2. Altered source versions must be plainly marked as such, and must not  */
/*      be misrepresented as being the original software.                     */
/*   3. This notice may not be removed or altered from any source             */
/*      distribution.                                                         */
/*                                                                            */
/*   Jean-loup Gailly        Mark Adler                                       */
/*   jloup@gzip.org          madler@alumni.caltech.edu                        */
/*                                                                            */
/* What is altered: the language (C to C# 5), the names (to this library's    */
/* GROUP_ and Hungarian rules), the comments (to its standard), and the       */
/* storage -- every table and window is an array the caller passes in, a      */
/* code entry is packed into one int, and a C pointer into a table becomes    */
/* an index.  The algorithms, their order and their answers are zlib's.       */
/*                                                                            */
/* What is here: the code-table builder (inftrees.c's inflate_table), the     */
/* decode's record and modes (inflate.h, its raw-deflate part), the fast      */
/* decoder (inffast.c's inflate_fast), the fixed tables (inffixed.h), the     */
/* window update and the state machine (inflate.c's updatewindow and          */
/* inflate, raw deflate only).  ZLIB_clsStreamCodec.ZLIB_TryInflateInto is    */
/* its caller, framing RFC 1950 around it.                                    */
/*----------------------------------------------------------------------------*/

/* The framework: nothing beyond the base types. */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* ZINF_enmCodeType:                                                      */
    /* Which of deflate's three codes a table is built for -- inftrees.h's    */
    /* codetype.  It decides the base and extra-bits tables a symbol maps     */
    /* through and the space limit the table is checked against.              */
    /*------------------------------------------------------------------------*/

    public enum ZINF_enmCodeType
    {
        Codes,                                           // the code-length code of a dynamic block's header (no base or extra)
        Lens,                                            // the literal / length code
        Dists                                            // the distance code
    }

    /*------------------------------------------------------------------------*/
    /* ZINF_enmMode:                                                          */
    /* Where the decode stands between calls -- inflate.h's inflate_mode,     */
    /* its raw-deflate modes only: this library frames RFC 1950 itself        */
    /* (ZlibStreamCodec.cs), so zlib's gzip and zlib header and trailer modes */
    /* have no use here.                                                      */
    /*------------------------------------------------------------------------*/

    public enum ZINF_enmMode
    {
        Type,                                            // waiting for a block's type bits, the last-block flag included
        TypeDo,                                          // the same, without the check that leaves inflate on a new block
        Stored,                                          // waiting for a stored block's length and its complement
        CopyFirst,                                       // zlib's COPY_: as Copy, the first time in only
        Copy,                                            // copying a stored block, waiting for input or output
        Table,                                           // waiting for a dynamic block's three table sizes
        LenLens,                                         // waiting for the code-length code's lengths
        CodeLens,                                        // waiting for the literal/length and distance codes' lengths
        LenFirst,                                        // zlib's LEN_: as Len, the first time in only
        Len,                                             // waiting for a literal/length/end-of-block code
        LenExt,                                          // waiting for a length's extra bits
        Dist,                                            // waiting for a distance code
        DistExt,                                         // waiting for a distance's extra bits
        Match,                                           // waiting for output room to copy a match
        Lit,                                             // waiting for output room to write a literal
        Done,                                            // the last block ended: stays here until reset
        Bad                                              // the data was in error: stays here until reset
    }

    /*------------------------------------------------------------------------*/
    /* ZINF_clsState:                                                         */
    /* One decode in progress -- zlib's z_stream (the input and output        */
    /* windows) and its inflate_state together, a pointer into an array       */
    /* becoming the array and an index.  A small record the caller may reuse; */
    /* every array it holds -- the sliding window, the code table, the code   */
    /* lengths and the sort's work area -- is the caller's, sized by the      */
    /* constants of ZINF_clsCodec.  Plain public fields: it is the decode's   */
    /* working record, exposed as the library exposes its other states.       */
    /*------------------------------------------------------------------------*/

    public sealed class ZINF_clsState
    {
        public byte[]       ZINFS_arrIn;                 // the compressed bytes being read (z_stream's next_in, as array and index)
        public int          ZINFS_iInNext;               // the next byte to read in ZINFS_arrIn
        public int          ZINFS_iInAvail;              // bytes left to read from there (avail_in)
        public byte[]       ZINFS_arrOut;                // where the decoded bytes go (next_out, as array and index)
        public int          ZINFS_iOutNext;              // the next byte to write in ZINFS_arrOut
        public int          ZINFS_iOutAvail;             // room left from there (avail_out)
        public string       ZINFS_sMsg;                  // why the decode went Bad, zlib's msg text; null otherwise
        public ZINF_enmMode ZINFS_enmMode;               // where the decode stands
        public bool         ZINFS_bLast;                 // true while the last block is being decoded
        public byte[]       ZINFS_arrWindow;             // the sliding window, the caller's, 1 << ZINFS_iWindowBits bytes or more
        public int          ZINFS_iWindowBits;           // the window's size as a power of two (zlib's wbits; 15 for deflate's 32 KB)
        public int          ZINFS_iWindowSize;           // the window's size, 0 while no window is in use
        public int          ZINFS_iWindowHave;           // bytes of the window that are valid
        public int          ZINFS_iWindowNext;           // where the next byte goes in the window
        public ulong        ZINFS_ulHold;                // the input bit accumulator, least significant bits first
        public int          ZINFS_iBits;                 // how many bits ZINFS_ulHold holds
        public int          ZINFS_iLength;               // a literal, or the length of a match or stored copy
        public int          ZINFS_iOffset;               // the distance back a match copies from
        public int          ZINFS_iExtra;                // extra bits still to read
        public int[]        ZINFS_aiLenTable;            // the array the literal/length table is in: the fixed table or ZINFS_aiCodes
        public int          ZINFS_iLenStart;             // the literal/length root table's first entry in it
        public int[]        ZINFS_aiDistTable;           // the array the distance table is in: the fixed table or ZINFS_aiCodes
        public int          ZINFS_iDistStart;            // the distance root table's first entry in it
        public int          ZINFS_iLenBits;              // the literal/length root table's index bits
        public int          ZINFS_iDistBits;             // the distance root table's index bits
        public int          ZINFS_iCodeCount;            // a dynamic block's code-length code lengths (ncode)
        public int          ZINFS_iLenCount;             // its literal/length code lengths (nlen)
        public int          ZINFS_iDistCount;            // its distance code lengths (ndist)
        public int          ZINFS_iHave;                 // code lengths read so far into ZINFS_arrLens
        public int          ZINFS_iCodesNext;            // the next free entry of ZINFS_aiCodes
        public ushort[]     ZINFS_arrLens;               // the code lengths being read, the caller's, ZINF_clsCodec.ZINF_LENS_ENTRIES or more
        public ushort[]     ZINFS_arrWork;               // the table builder's sort area, the caller's, ZINF_clsCodec.ZINF_WORK_ENTRIES or more
        public int[]        ZINFS_aiCodes;               // the dynamic code tables, the caller's, ZINF_clsCodec.ZINF_ENOUGH entries or more
        public bool         ZINFS_bSane;                 // true (zlib's default): a distance past the window's start is an error
        public int          ZINFS_iBack;                 // bits back of the last unprocessed literal/length code
        public int          ZINFS_iWas;                  // a match's length as first read
    }

    /*------------------------------------------------------------------------*/
    /* ZINF_clsCodec:                                                         */
    /* The transcoded inflate's functions and constants.  Static: every byte  */
    /* of state is the caller's, so nothing is kept between calls.            */
    /*------------------------------------------------------------------------*/

    public static class ZINF_clsCodec
    {
        /*--------------------------------------------------------------------*/
        /* zlib's acknowledgment string, kept as inftrees.c keeps it: its     */
        /* author asks that a product which cannot acknowledge zlib in its    */
        /* documentation keep this string in its executable.                  */
        /*--------------------------------------------------------------------*/

        public const string ZINF_COPYRIGHT = " inflate 1.3.1 Copyright 1995-2024 Mark Adler ";  // inftrees.c's inflate_copyright, word for word

        /*--------------------------------------------------------------------*/
        /* A CODE ENTRY, packed into one int -- inftrees.h's four-byte        */
        /* "code" record, bit for bit the same fields:                        */
        /*                                                                    */
        /*   bits  0- 7  op   : 0 a literal; 0000tttt a link to a sub-table   */
        /*                      of tttt index bits; 0001eeee a length or      */
        /*                      distance with eeee extra bits; 96 (01100000)  */
        /*                      the end of the block; 64 (01000000) a code    */
        /*                      that is not valid.                            */
        /*   bits  8-15  bits : the bits of the code (or of this part of it)  */
        /*                      to drop from the bit buffer.                  */
        /*   bits 16-31  val  : the literal byte, the base length or          */
        /*                      distance, or the offset from this table to    */
        /*                      the sub-table.                                */
        /*                                                                    */
        /* One int rather than a struct, so a table is a plain int[] the      */
        /* caller passes and the decoder reads with shifts.                   */
        /*--------------------------------------------------------------------*/

        public const int ZINF_OP_LITERAL    = 0;          // op: a literal byte
        public const int ZINF_OP_LENGTH     = 16;         // op: 0001eeee, a length or distance base with eeee extra bits
        public const int ZINF_OP_END        = 32 + 64;    // op: the end of the block
        public const int ZINF_OP_INVALID    = 64;         // op: a code that is not valid
        public const int ZINF_ENTRY_BITS_SHIFT = 8;       // where the bits field sits in a packed entry
        public const int ZINF_ENTRY_VAL_SHIFT  = 16;      // where the val field sits in a packed entry

        /*--------------------------------------------------------------------*/
        /* The table-space limits -- inftrees.h.  ENOUGH_LENS and             */
        /* ENOUGH_DISTS are the largest literal/length and distance tables    */
        /* any code can need with the root sizes inflate uses (9 and 6 bits), */
        /* found by zlib's exhaustive search (examples/enough.c); ENOUGH is   */
        /* the one array both are built in.                                   */
        /*--------------------------------------------------------------------*/

        public const int ZINF_MAXBITS       = 15;                                   // the longest code deflate allows, in bits
        public const int ZINF_ENOUGH_LENS   = 852;                                  // entries; the largest literal/length table ("enough 286 9 15")
        public const int ZINF_ENOUGH_DISTS  = 592;                                  // entries; the largest distance table ("enough 30 6 15")
        public const int ZINF_ENOUGH        = ZINF_ENOUGH_LENS + ZINF_ENOUGH_DISTS; // entries; the code table inflate builds both in
        public const int ZINF_LENS_ENTRIES  = 320;                                  // entries; the code lengths a dynamic block can give (inflate_state's lens)
        public const int ZINF_WORK_ENTRIES  = 288;                                  // entries; the table builder's sort area (inflate_state's work)
        public const int ZINF_FAST_IN_MIN   = 6;                                    // bytes; the input ZINF_InflateFast needs in hand
        public const int ZINF_FAST_OUT_MIN  = 258;                                  // bytes; the output room ZINF_InflateFast needs (the longest match)

        /*--------------------------------------------------------------------*/
        /* The base and extra-bits tables -- inftrees.c's lbase, lext, dbase  */
        /* and dext, value for value.  An extra-bits entry is already the op: */
        /* 16 plus the extra bits; lext's 203 and 77 and dext's two 64s are   */
        /* zlib's markers for the codes deflate never sends (286, 287, 30,    */
        /* 31), which decode as invalid.                                      */
        /*--------------------------------------------------------------------*/

        private static readonly ushort[] ZINF_arrLengthBase = new ushort[]   // length codes 257..285: the base length
        {
            3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31,
            35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258, 0, 0
        };

        private static readonly ushort[] ZINF_arrLengthExtra = new ushort[]  // length codes 257..285: 16 + the extra bits
        {
            16, 16, 16, 16, 16, 16, 16, 16, 17, 17, 17, 17, 18, 18, 18, 18,
            19, 19, 19, 19, 20, 20, 20, 20, 21, 21, 21, 21, 16, 203, 77
        };

        private static readonly ushort[] ZINF_arrDistBase = new ushort[]     // distance codes 0..29: the base distance
        {
            1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193,
            257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145,
            8193, 12289, 16385, 24577, 0, 0
        };

        private static readonly ushort[] ZINF_arrDistExtra = new ushort[]    // distance codes 0..29: 16 + the extra bits
        {
            16, 16, 16, 16, 17, 17, 18, 18, 19, 19, 20, 20, 21, 21, 22, 22,
            23, 23, 24, 24, 25, 25, 26, 26, 27, 27,
            28, 28, 29, 29, 64, 64
        };

        /*--------------------------------------------------------------------*/
        /* The order a dynamic block sends the code-length code's lengths --  */
        /* RFC 1951 section 3.2.7, inflate()'s order[].                       */
        /*--------------------------------------------------------------------*/

        private static readonly int[] ZINF_aiCodeLengthOrder = new int[]   // inflate()'s order[]: the order a dynamic block sends the code-length code's lengths
        {
            16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15
        };

        /*--------------------------------------------------------------------*/
        /* THE FIXED CODES' TABLES -- inffixed.h's lenfix (a 9-bit root, 512  */
        /* entries) and distfix (a 5-bit root, 32 entries), entry for entry,  */
        /* packed as this file's header describes.  Constant data, never      */
        /* built at run time: a fixed-Huffman block decodes straight through  */
        /* them, as zlib's does.  They are what ZINF_BuildTable makes from    */
        /* deflate's fixed code lengths but for one thing, as in zlib: the    */
        /* two codes deflate never sends (286, 287) are a plain invalid op    */
        /* (64) here and the builder's version markers (203, 77) there, every */
        /* one of which decodes as an invalid code.                           */
        /*--------------------------------------------------------------------*/

        public const int ZINF_FIXED_LEN_BITS  = 9;          // the fixed literal/length table's root index bits
        public const int ZINF_FIXED_DIST_BITS = 5;          // the fixed distance table's root index bits

        private static readonly int[] ZINF_aiFixedLen = new int[]   // inffixed.h's lenfix, packed
        {
            1888, 5244928, 1050624, 7538708, 2033426, 7342080, 3147776, 12585216,
            657168, 6293504, 2099200, 10488064, 2048, 8390656, 4196352, 14682368,
            395024, 5769216, 1574912, 9439488, 3868435, 7866368, 3672064, 13633792,
            1115921, 6817792, 2623488, 11536640, 526336, 8914944, 4720640, 15730944,
            263952, 5507072, 1312768, 14878741, 2819859, 7604224, 3409920, 13109504,
            853777, 6555648, 2361344, 11012352, 264192, 8652800, 4458496, 15206656,
            526096, 6031360, 1837056, 9963776, 5441300, 8128512, 3934208, 14158080,
            1509138, 7079936, 2885632, 12060928, 788480, 9177088, 4982784, 16255232,
            198416, 5376000, 1181696, 10684437, 2295571, 7473152, 3278848, 12847360,
            722705, 6424576, 2230272, 10750208, 133120, 8521728, 4327424, 14944512,
            460560, 5900288, 1705984, 9701632, 4392724, 7997440, 3803136, 13895936,
            1246994, 6948864, 2754560, 11798784, 657408, 9046016, 4851712, 15993088,
            329488, 5638144, 1443840, 2112, 3344147, 7735296, 3540992, 13371648,
            984849, 6686720, 2492416, 11274496, 395264, 8783872, 4589568, 15468800,
            591632, 6162432, 1968128, 10225920, 6489876, 8259584, 4065280, 14420224,
            1771282, 7211008, 3016704, 12323072, 919552, 9308160, 5113856, 16517376,
            1888, 5310464, 1116160, 8587285, 2033426, 7407616, 3213312, 12716288,
            657168, 6359040, 2164736, 10619136, 67584, 8456192, 4261888, 14813440,
            395024, 5834752, 1640448, 9570560, 3868435, 7931904, 3737600, 13764864,
            1115921, 6883328, 2689024, 11667712, 591872, 8980480, 4786176, 15862016,
            263952, 5572608, 1378304, 16910352, 2819859, 7669760, 3475456, 13240576,
            853777, 6621184, 2426880, 11143424, 329728, 8718336, 4524032, 15337728,
            526096, 6096896, 1902592, 10094848, 5441300, 8194048, 3999744, 14289152,
            1509138, 7145472, 2951168, 12192000, 854016, 9242624, 5048320, 16386304,
            198416, 5441536, 1247232, 12781589, 2295571, 7538688, 3344384, 12978432,
            722705, 6490112, 2295808, 10881280, 198656, 8587264, 4392960, 15075584,
            460560, 5965824, 1771520, 9832704, 4392724, 8062976, 3868672, 14027008,
            1246994, 7014400, 2820096, 11929856, 722944, 9111552, 4917248, 16124160,
            329488, 5703680, 1509376, 2112, 3344147, 7800832, 3606528, 13502720,
            984849, 6752256, 2557952, 11405568, 460800, 8849408, 4655104, 15599872,
            591632, 6227968, 2033664, 10356992, 6489876, 8325120, 4130816, 14551296,
            1771282, 7276544, 3082240, 12454144, 985088, 9373696, 5179392, 16648448,
            1888, 5244928, 1050624, 7538708, 2033426, 7342080, 3147776, 12650752,
            657168, 6293504, 2099200, 10553600, 2048, 8390656, 4196352, 14747904,
            395024, 5769216, 1574912, 9505024, 3868435, 7866368, 3672064, 13699328,
            1115921, 6817792, 2623488, 11602176, 526336, 8914944, 4720640, 15796480,
            263952, 5507072, 1312768, 14878741, 2819859, 7604224, 3409920, 13175040,
            853777, 6555648, 2361344, 11077888, 264192, 8652800, 4458496, 15272192,
            526096, 6031360, 1837056, 10029312, 5441300, 8128512, 3934208, 14223616,
            1509138, 7079936, 2885632, 12126464, 788480, 9177088, 4982784, 16320768,
            198416, 5376000, 1181696, 10684437, 2295571, 7473152, 3278848, 12912896,
            722705, 6424576, 2230272, 10815744, 133120, 8521728, 4327424, 15010048,
            460560, 5900288, 1705984, 9767168, 4392724, 7997440, 3803136, 13961472,
            1246994, 6948864, 2754560, 11864320, 657408, 9046016, 4851712, 16058624,
            329488, 5638144, 1443840, 2112, 3344147, 7735296, 3540992, 13437184,
            984849, 6686720, 2492416, 11340032, 395264, 8783872, 4589568, 15534336,
            591632, 6162432, 1968128, 10291456, 6489876, 8259584, 4065280, 14485760,
            1771282, 7211008, 3016704, 12388608, 919552, 9308160, 5113856, 16582912,
            1888, 5310464, 1116160, 8587285, 2033426, 7407616, 3213312, 12781824,
            657168, 6359040, 2164736, 10684672, 67584, 8456192, 4261888, 14878976,
            395024, 5834752, 1640448, 9636096, 3868435, 7931904, 3737600, 13830400,
            1115921, 6883328, 2689024, 11733248, 591872, 8980480, 4786176, 15927552,
            263952, 5572608, 1378304, 16910352, 2819859, 7669760, 3475456, 13306112,
            853777, 6621184, 2426880, 11208960, 329728, 8718336, 4524032, 15403264,
            526096, 6096896, 1902592, 10160384, 5441300, 8194048, 3999744, 14354688,
            1509138, 7145472, 2951168, 12257536, 854016, 9242624, 5048320, 16451840,
            198416, 5441536, 1247232, 12781589, 2295571, 7538688, 3344384, 13043968,
            722705, 6490112, 2295808, 10946816, 198656, 8587264, 4392960, 15141120,
            460560, 5965824, 1771520, 9898240, 4392724, 8062976, 3868672, 14092544,
            1246994, 7014400, 2820096, 11995392, 722944, 9111552, 4917248, 16189696,
            329488, 5703680, 1509376, 2112, 3344147, 7800832, 3606528, 13568256,
            984849, 6752256, 2557952, 11471104, 460800, 8849408, 4655104, 15665408,
            591632, 6227968, 2033664, 10422528, 6489876, 8325120, 4130816, 14616832,
            1771282, 7276544, 3082240, 12519680, 985088, 9373696, 5179392, 16713984
        };

        private static readonly int[] ZINF_aiFixedDist = new int[]  // inffixed.h's distfix, packed
        {
            66832, 16844055, 1115411, 268502299, 328977, 67175705, 4261141, 1073808669,
            197904, 33621272, 2163988, 536937756, 591122, 134284570, 8455446, 1344,
            132368, 25232663, 1639699, 402720027, 460049, 100730137, 6358293, 1610679581,
            263440, 50398488, 3212564, 805373212, 853266, 201393434, 12649750, 1344
        };

        /*--------------------------------------------------------------------*/
        /* ZINF_FixedTablesSame:                                              */
        /*                                                                    */
        /* Whether the two constant fixed tables are, entry for entry, what   */
        /* ZINF_BuildTable makes from deflate's fixed code lengths, the two   */
        /* never-sent codes' invalid markers allowed to differ (the tables'   */
        /* comment says why).  Public for testability; nothing in the         */
        /* library calls it.                                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when both tables match the built ones.             */
        /*--------------------------------------------------------------------*/

        public static bool ZINF_FixedTablesSame()
        {
            ushort[] arrLens;
            ushort[] arrWork;
            int[]    aiBuilt;
            int      iNext;
            int      iBits;
            int      i;

            /* The builder's three arrays, made for this call: a check run   */
            /* for testing, so its allocation does not matter.               */
            arrLens = new ushort[ZINF_LENS_ENTRIES];
            arrWork = new ushort[ZINF_WORK_ENTRIES];
            aiBuilt = new int[ZINF_ENOUGH];

            /* Deflate's fixed literal/length lengths: 8, 9, 7, 8 bits by range. */
            for (i = 0; i < 288; i++)
            {   /* One symbol per iteration, its fixed length by its range. */
                if (i < 144)
                {   /* 0-143: eight bits. */
                    arrLens[i] = 8;
                }
                else if (i < 256)
                {   /* 144-255: nine. */
                    arrLens[i] = 9;
                }
                else if (i < 280)
                {   /* 256-279: seven. */
                    arrLens[i] = 7;
                }
                else
                {   /* 280-287: eight. */
                    arrLens[i] = 8;
                }
            }

            /* The literal/length table built, then compared entry by entry. */
            iNext = 0;
            iBits = ZINF_FIXED_LEN_BITS;
            ZINF_BuildTable(ZINF_enmCodeType.Lens, arrLens, 0, 288, aiBuilt, ref iNext, ref iBits, arrWork);
            for (i = 0; i < ZINF_aiFixedLen.Length; i++)
            {   /* One entry per iteration.  THE ONE ALLOWED DIFFERENCE: the    */
                /* two codes deflate never sends (286, 287) are op 64 in        */
                /* inffixed.h but the builder's version markers (203, 77) --    */
                /* every one of them an invalid code (bit 64 set, bits 16 and   */
                /* 32 clear) -- with the same bits and value.                   */
                if (aiBuilt[i] != ZINF_aiFixedLen[i] &&
                    !((aiBuilt[i] & 0x70) == ZINF_OP_INVALID && (ZINF_aiFixedLen[i] & 0x70) == ZINF_OP_INVALID &&
                      (aiBuilt[i] >> ZINF_ENTRY_BITS_SHIFT) == (ZINF_aiFixedLen[i] >> ZINF_ENTRY_BITS_SHIFT)))
                {   /* A difference in the literal/length table beyond that one. */
                    return(false);
                }
            }

            /* The fixed distances: five bits each, 32 of them. */
            for (i = 0; i < 32; i++)
            {   /* One distance per iteration. */
                arrLens[i] = 5;
            }

            /* The distance table built, then compared entry by entry; here   */
            /* the two never-sent codes (30, 31) match exactly.               */
            iNext = 0;
            iBits = ZINF_FIXED_DIST_BITS;
            ZINF_BuildTable(ZINF_enmCodeType.Dists, arrLens, 0, 32, aiBuilt, ref iNext, ref iBits, arrWork);
            for (i = 0; i < ZINF_aiFixedDist.Length; i++)
            {   /* One entry per iteration. */
                if (aiBuilt[i] != ZINF_aiFixedDist[i])
                {   /* A difference in the distance table. */
                    return(false);
                }
            }

            /* Both tables are the built ones. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* The table builder's two small work arrays -- inflate_table's count  */
        /* and offs, which zlib keeps on its stack.  C# has no stack arrays in */
        /* safe code, so each thread makes its own pair once, at its first     */
        /* build, and reuses it: no allocation per call, and two threads       */
        /* building at once never share one.  [ThreadStatic] fields take no    */
        /* initializer; ZINF_BuildTable makes them when it finds them null.    */
        /*---------------------------------------------------------------------*/

        [ThreadStatic] private static int[] Zinf_aiCount;  // codes of each length, ZINF_MAXBITS + 1 entries; this thread's own
        [ThreadStatic] private static int[] Zinf_aiOffs;   // each length's first slot in the sorted list, ZINF_MAXBITS + 1 entries; this thread's own

        /*--------------------------------------------------------------------*/
        /* ZINF_PackEntry:                                                    */
        /*                                                                    */
        /* One code entry from its three fields, in the packing the decoder   */
        /* reads.  No range checks: every caller is this file's table         */
        /* builder, whose fields are in range by construction.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iOp   : the op field, 0 to 255.                                */
        /*     iBits : the bits field, 0 to 255.                              */
        /*     iVal  : the val field, 0 to 65535.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the packed entry.                                        */
        /*--------------------------------------------------------------------*/

        public static int ZINF_PackEntry(int iOp, int iBits, int iVal)
        {
            /* op low, bits next, val high -- the layout this file's header gives. */
            return(iOp | (iBits << ZINF_ENTRY_BITS_SHIFT) | (iVal << ZINF_ENTRY_VAL_SHIFT));
        }

        /*--------------------------------------------------------------------*/
        /* ZINF_BuildTable:                                                   */
        /*                                                                    */
        /* inftrees.c's inflate_table: builds the decoding tables for one     */
        /* canonical Huffman code from its code lengths, into the caller's    */
        /* code table from index iTableNext on.  The root table has           */
        /* 2^iBits entries; a code longer than the root's index bits goes     */
        /* through a sub-table after it, linked from the root entry its low   */
        /* bits name, so one table look-up decodes every code of up to iBits  */
        /* bits and two decode the rest.  It is zlib's routine, step for      */
        /* step, so the tables are entry for entry zlib's.                    */
        /*                                                                    */
        /* The lengths are TRUSTED to be 0 to 15 (0: the symbol does not      */
        /* occur), as zlib trusts them -- inflate reads each through a        */
        /* 3-bit or code-length code that cannot give more.  The set is       */
        /* checked: an over-subscribed set, or an incomplete one (but for the */
        /* one-code distance and length sets deflate allows), is refused.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     enmType    : which code is built -- its base and extra tables  */
        /*                  and its space limit.                              */
        /*     arrLens    : the code lengths, one per symbol.                 */
        /*     iLensStart : the first symbol's index in arrLens.              */
        /*     iCodes     : how many symbols.                                 */
        /*     aiTable    : the code table; entries from iTableNext on are    */
        /*                  written.  Its room is the caller's to give:       */
        /*                  ZINF_ENOUGH entries hold both tables inflate      */
        /*                  builds.                                           */
        /*     iTableNext : on entry the first entry to write; on success,    */
        /*                  the first entry past the tables written --        */
        /*                  inflate_table's advanced *table pointer.          */
        /*     iBits      : on entry the root table's index bits asked for;   */
        /*                  on success the bits used, which differ when the   */
        /*                  codes are all shorter or all longer.              */
        /*     arrWork    : scratch of iCodes or more entries for the sort    */
        /*                  by length.                                        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : 0 built; -1 the lengths do not make a valid code; 1 the  */
        /*           table would pass its ZINF_ENOUGH_* limit -- zlib's three */
        /*           answers.                                                 */
        /*--------------------------------------------------------------------*/

        public static int ZINF_BuildTable(ZINF_enmCodeType enmType, ushort[] arrLens, int iLensStart, int iCodes,
                                          int[] aiTable, ref int iTableNext, ref int iBits, ushort[] arrWork)
        {
            int      iLen;
            int      iSym;
            int      iMin;
            int      iMax;
            int      iRoot;
            int      iCurr;
            int      iDrop;
            int      iLeft;
            int      iUsed;
            int      iHuff;
            int      iIncr;
            int      iFill;
            int      iLow;
            int      iMask;
            int      iHere;
            int      iNext;
            int      iMatch;
            int      iHereOp;
            int      iHereVal;
            ushort[] arrBase;
            ushort[] arrExtra;
            int[]    aiCount;
            int[]    aiOffs;

            /* THE COUNTS AND OFFSETS: this thread's pair, made at its first   */
            /* build and reused after (inflate_table's stack arrays).          */
            if (Zinf_aiCount == null)
            {   /* This thread's first build: its pair, once. */
                Zinf_aiCount = new int[ZINF_MAXBITS + 1];
                Zinf_aiOffs  = new int[ZINF_MAXBITS + 1];
            }
            aiCount = Zinf_aiCount;
            aiOffs  = Zinf_aiOffs;

            /* STEP 1: how many codes there are of each length -- the counts      */
            /* cleared first, since the pair is reused; every length is trusted   */
            /* to be 0-15.                                                        */
            Array.Clear(aiCount, 0, aiCount.Length);
            for (iSym = 0; iSym < iCodes; iSym++)
            {   /* One symbol per iteration: its length's count up by one. */
                aiCount[arrLens[iLensStart + iSym]]++;
            }

            /* STEP 2: the longest code, and the root held to it -- a root   */
            /* longer than the longest code would only replicate entries.    */
            iRoot = iBits;
            for (iMax = ZINF_MAXBITS; iMax >= 1; iMax--)
            {   /* One length per iteration, from the longest down. */
                if (aiCount[iMax] != 0)
                {   /* The longest length in use. */
                    break;
                }
            }

            if (iRoot > iMax)
            {   /* The root asked for is longer than any code: shrink it. */
                iRoot = iMax;
            }

            if (iMax == 0)
            {   /* NO SYMBOLS AT ALL.  zlib still builds a table -- two entries   */
                /* of one bit, each marking an invalid code -- so the decode      */
                /* reports the error when it first uses the code, not here.       */
                iHere = ZINF_PackEntry(ZINF_OP_INVALID, 1, 0);
                aiTable[iTableNext]     = iHere;
                aiTable[iTableNext + 1] = iHere;
                iTableNext = iTableNext + 2;
                iBits      = 1;
                return(0);
            }

            /* The shortest code, and the root held to at least it. */
            for (iMin = 1; iMin < iMax; iMin++)
            {   /* One length per iteration, from the shortest up. */
                if (aiCount[iMin] != 0)
                {   /* The shortest length in use. */
                    break;
                }
            }

            if (iRoot < iMin)
            {   /* Every code is longer than the root asked for: grow it. */
                iRoot = iMin;
            }

            /* STEP 3: the set must be a code.  iLeft counts the codes of each   */
            /* length still free; it doubles a length and loses those used.      */
            /* Below zero, more codes were asked for than the length allows      */
            /* (over-subscribed); above zero at the end, codes are missing.      */
            iLeft = 1;
            for (iLen = 1; iLen <= ZINF_MAXBITS; iLen++)
            {   /* One length per iteration. */
                iLeft = (iLeft << 1) - aiCount[iLen];
                if (iLeft < 0)
                {   /* Over-subscribed: not a prefix code. */
                    return(-1);
                }
            }

            if (iLeft > 0 && (enmType == ZINF_enmCodeType.Codes || iMax != 1))
            {   /* Incomplete.  Allowed only for a length or distance code of a   */
                /* single one-bit code, which deflate permits; the code-length    */
                /* code must always be complete.                                  */
                return(-1);
            }

            /* STEP 4: where each length's symbols start in the sorted list. */
            aiOffs[1] = 0;
            for (iLen = 1; iLen < ZINF_MAXBITS; iLen++)
            {   /* One length per iteration: the next starts after this one's codes. */
                aiOffs[iLen + 1] = aiOffs[iLen] + aiCount[iLen];
            }

            /* STEP 5: the symbols sorted by length, in symbol order within a     */
            /* length -- canonical Huffman order, the order codes are given in.   */
            for (iSym = 0; iSym < iCodes; iSym++)
            {   /* One symbol per iteration; a zero length is not in the code. */
                if (arrLens[iLensStart + iSym] != 0)
                {   /* Placed at its length's next slot. */
                    arrWork[aiOffs[arrLens[iLensStart + iSym]]] = (ushort)iSym;
                    aiOffs[arrLens[iLensStart + iSym]]++;
                }
            }

            /* STEP 6: the code type's mapping from symbol to entry.  A symbol    */
            /* below iMatch is a literal (or, for the code-length code, its own   */
            /* value); one at or past it maps through the base and extra          */
            /* tables; the one in between -- 256 for the length code -- is the    */
            /* end of the block.  The code-length code never maps (iMatch 20,     */
            /* past its 19 symbols), so its tables are never read.                */
            if (enmType == ZINF_enmCodeType.Codes)
            {   /* The code-length code: values as they are. */
                arrBase  = ZINF_arrLengthBase;
                arrExtra = ZINF_arrLengthExtra;
                iMatch   = 20;
            }
            else if (enmType == ZINF_enmCodeType.Lens)
            {   /* The literal / length code: 257 and up are lengths. */
                arrBase  = ZINF_arrLengthBase;
                arrExtra = ZINF_arrLengthExtra;
                iMatch   = 257;
            }
            else
            {   /* The distance code: every symbol maps. */
                arrBase  = ZINF_arrDistBase;
                arrExtra = ZINF_arrDistExtra;
                iMatch   = 0;
            }

            /* STEP 7: the fill loop's state.  iHuff is the code being entered,   */
            /* reversed (deflate sends codes most significant bit first, the      */
            /* table indexes the bits as they arrive); iNext the table being      */
            /* filled, iCurr its index bits, iDrop the bits a sub-table's index   */
            /* drops (0 in the root); iLow the root entry the current             */
            /* sub-table hangs from, -1 so the first long code starts one.        */
            iHuff = 0;
            iSym  = 0;
            iLen  = iMin;
            iNext = iTableNext;
            iCurr = iRoot;
            iDrop = 0;
            iLow  = -1;
            iUsed = 1 << iRoot;
            iMask = iUsed - 1;

            if ((enmType == ZINF_enmCodeType.Lens && iUsed > ZINF_ENOUGH_LENS) ||
                (enmType == ZINF_enmCodeType.Dists && iUsed > ZINF_ENOUGH_DISTS))
            {   /* The root table alone would pass the limit: zlib's "not enough". */
                return(1);
            }

            for (;;)
            {   /* One code per iteration: its entry, replicated, then the next code. */

                /* The entry: a literal, a mapped length or distance, or the end   */
                /* of the block.  The unsigned compare is zlib's: a symbol below   */
                /* iMatch - 1 is a literal (for Lens, 0-255), iMatch - 1 itself    */
                /* (256) the end of the block.                                     */
                if ((uint)arrWork[iSym] + 1U < (uint)iMatch)
                {   /* A literal, or a code-length code's own value. */
                    iHereOp  = ZINF_OP_LITERAL;
                    iHereVal = arrWork[iSym];
                }
                else if (arrWork[iSym] >= iMatch)
                {   /* A length or distance: its extra bits as the op, its base as the value. */
                    iHereOp  = arrExtra[arrWork[iSym] - iMatch];
                    iHereVal = arrBase[arrWork[iSym] - iMatch];
                }
                else
                {   /* The end of the block. */
                    iHereOp  = ZINF_OP_END;
                    iHereVal = 0;
                }

                /* The entry packed: its op, the bits it takes below this   */
                /* table's index (iLen - iDrop), its value.                 */
                iHere = ZINF_PackEntry(iHereOp, iLen - iDrop, iHereVal);

                /* Replicated into every index whose low (iLen - iDrop) bits are   */
                /* the code: a code shorter than the table's index bits owns       */
                /* every entry its bits prefix.  iMin keeps the table's size for   */
                /* the step to the next sub-table below.                           */
                iIncr = 1 << (iLen - iDrop);
                iFill = 1 << iCurr;
                iMin  = iFill;
                do
                {   /* One copy per iteration, from the top down to the code's own index. */
                    iFill = iFill - iIncr;
                    aiTable[iNext + (iHuff >> iDrop) + iFill] = iHere;
                }
                while (iFill != 0);

                /* The next code of this length, counted BACKWARDS (the bits are   */
                /* reversed): clear the trailing ones, set the bit above them.     */
                iIncr = 1 << (iLen - 1);
                while ((iHuff & iIncr) != 0)
                {   /* One trailing one per iteration, carried into the bit below. */
                    iIncr = iIncr >> 1;
                }

                if (iIncr != 0)
                {   /* The carry stops at this bit. */
                    iHuff = iHuff & (iIncr - 1);
                    iHuff = iHuff + iIncr;
                }
                else
                {   /* Every bit was one: the last code of this length. */
                    iHuff = 0;
                }

                /* The next symbol; when this length's codes are done, the next   */
                /* length -- or, after the longest, the end of the loop.          */
                iSym++;
                aiCount[iLen]--;
                if (aiCount[iLen] == 0)
                {   /* This length is used up. */
                    if (iLen == iMax)
                    {   /* Every code is entered. */
                        break;
                    }

                    /* Otherwise the next symbol's length, the next in use. */
                    iLen = arrLens[iLensStart + arrWork[iSym]];
                }

                if (iLen > iRoot && (iHuff & iMask) != iLow)
                {   /* A code longer than the root, under a root entry with no     */
                    /* sub-table yet: a new sub-table starts after the last one.   */
                    if (iDrop == 0)
                    {   /* The first sub-table: from here on the root's bits are dropped. */
                        iDrop = iRoot;
                    }

                    /* Past the table just filled (iMin is its size). */
                    iNext = iNext + iMin;

                    /* The sub-table's size: enough index bits for this length,   */
                    /* then more while longer codes still need room under it.     */
                    iCurr = iLen - iDrop;
                    iLeft = 1 << iCurr;
                    while (iCurr + iDrop < iMax)
                    {   /* One more bit per iteration, while the codes do not fit. */
                        iLeft = iLeft - aiCount[iCurr + iDrop];
                        if (iLeft <= 0)
                        {   /* The codes of these lengths fit. */
                            break;
                        }

                        /* Not yet: one more index bit doubles the room. */
                        iCurr++;
                        iLeft = iLeft << 1;
                    }

                    /* The space it takes, checked against the limit. */
                    iUsed = iUsed + (1 << iCurr);
                    if ((enmType == ZINF_enmCodeType.Lens && iUsed > ZINF_ENOUGH_LENS) ||
                        (enmType == ZINF_enmCodeType.Dists && iUsed > ZINF_ENOUGH_DISTS))
                    {   /* zlib's "not enough": cannot happen with the roots inflate uses. */
                        return(1);
                    }

                    /* The root entry pointing at it: the link op (its index     */
                    /* bits), the root bits to drop, its offset from the root.   */
                    iLow = iHuff & iMask;
                    aiTable[iTableNext + iLow] = ZINF_PackEntry(iCurr, iRoot, iNext - iTableNext);
                }
            }

            if (iHuff != 0)
            {   /* AN INCOMPLETE CODE leaves at most one entry unfilled (only a   */
                /* one-bit code gets this far incomplete): it marks an invalid    */
                /* code.                                                          */
                aiTable[iNext + iHuff] = ZINF_PackEntry(ZINF_OP_INVALID, iLen - iDrop, 0);
            }

            /* The tables built: the next free entry past them, and the root's   */
            /* bits as used.                                                     */
            iTableNext = iTableNext + iUsed;
            iBits      = iRoot;
            return(0);
        }

        /*--------------------------------------------------------------------*/
        /* ZINF_InflateFast:                                                  */
        /*                                                                    */
        /* inffast.c's inflate_fast: decodes literals, lengths and distances  */
        /* in one tight loop while there is input for the longest code and    */
        /* room for the longest match, so neither has to be checked per code. */
        /* It stops at the end of a block (mode Type), at a data error (mode  */
        /* Bad, ZINFS_sMsg zlib's words), or when the input or the room runs  */
        /* low, leaving the state machine to finish one code at a time.  It   */
        /* is zlib's routine step for step: the same reads, the same copies,  */
        /* the same order, so it decodes byte for byte as zlib does.          */
        /*                                                                    */
        /* ENTRY CONDITIONS, which the caller (the state machine) guarantees  */
        /* as zlib's does, and which are not re-checked: mode Len; at least   */
        /* ZINF_FAST_IN_MIN input bytes and ZINF_FAST_OUT_MIN bytes of room;  */
        /* fewer than eight bits in the accumulator.                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the decode; its input, output, window, accumulator   */
        /*               and mode are read and moved on.                      */
        /*     iStart  : the output room when the caller's call began (zlib's */
        /*               start) -- how far back the output written this call  */
        /*               reaches, for a match that copies from it.            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the state is advanced; its mode says why it stopped.    */
        /*--------------------------------------------------------------------*/

        public static void ZINF_InflateFast(ZINF_clsState stateIo, int iStart)
        {
            byte[] arrIn;
            byte[] arrOut;
            byte[] arrWindow;
            int[]  aiLcode;
            int[]  aiDcode;
            int    iIn;
            int    iLast;
            int    iOut;
            int    iBeg;
            int    iEnd;
            int    iWsize;
            int    iWhave;
            int    iWnext;
            ulong  ulHold;
            int    iBits;
            int    iLstart;
            int    iDstart;
            int    iLmask;
            int    iDmask;
            int    iHere;
            int    iOp;
            int    iLen;
            int    iDist;
            int    iFrom;
            bool   bStop;

            /* STEP 1: zlib's locals, from the stream and the state: the input     */
            /* and where the loop must stop reading (5 bytes short of the end,     */
            /* the most one pass can read); the output, where this call's output   */
            /* began (iBeg) and where the loop must stop writing (257 short of     */
            /* the end, the longest match less one).                               */
            arrIn     = stateIo.ZINFS_arrIn;
            iIn       = stateIo.ZINFS_iInNext;
            iLast     = iIn + (stateIo.ZINFS_iInAvail - 5);
            arrOut    = stateIo.ZINFS_arrOut;
            iOut      = stateIo.ZINFS_iOutNext;
            iBeg      = iOut - (iStart - stateIo.ZINFS_iOutAvail);
            iEnd      = iOut + (stateIo.ZINFS_iOutAvail - 257);
            iWsize    = stateIo.ZINFS_iWindowSize;
            iWhave    = stateIo.ZINFS_iWindowHave;
            iWnext    = stateIo.ZINFS_iWindowNext;
            arrWindow = stateIo.ZINFS_arrWindow;
            ulHold    = stateIo.ZINFS_ulHold;
            iBits     = stateIo.ZINFS_iBits;
            aiLcode   = stateIo.ZINFS_aiLenTable;
            iLstart   = stateIo.ZINFS_iLenStart;
            aiDcode   = stateIo.ZINFS_aiDistTable;
            iDstart   = stateIo.ZINFS_iDistStart;
            iLmask    = (1 << stateIo.ZINFS_iLenBits) - 1;
            iDmask    = (1 << stateIo.ZINFS_iDistBits) - 1;
            bStop     = false;

            do
            {   /* One literal or one length/distance pair per iteration. */

                /* Fifteen bits in hand -- the longest code -- two bytes at a   */
                /* time.                                                        */
                if (iBits < 15)
                {   /* Two more bytes into the accumulator. */
                    ulHold = ulHold + ((ulong)arrIn[iIn] << iBits);
                    iIn++;
                    iBits = iBits + 8;
                    ulHold = ulHold + ((ulong)arrIn[iIn] << iBits);
                    iIn++;
                    iBits = iBits + 8;
                }

                /* The literal/length root entry the low bits index. */
                iHere = aiLcode[iLstart + (int)(ulHold & (ulong)iLmask)];

                for (;;)
                {   /* zlib's dolen: one table entry per iteration -- a second   */
                    /* level's entry loops back here, anything else leaves.      */
                    iOp    = (iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF;
                    ulHold = ulHold >> iOp;
                    iBits  = iBits - iOp;
                    iOp    = iHere & 0xFF;

                    if (iOp == 0)
                    {   /* A literal: its byte straight to the output. */
                        arrOut[iOut] = (byte)((iHere >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF);
                        iOut++;
                        break;
                    }

                    if ((iOp & 16) != 0)
                    {   /* A length: its base, its extra bits, then the distance. */
                        iLen = (iHere >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF;
                        iOp  = iOp & 15;
                        if (iOp != 0)
                        {   /* Extra bits: at most one more byte is needed. */
                            if (iBits < iOp)
                            {   /* One more byte. */
                                ulHold = ulHold + ((ulong)arrIn[iIn] << iBits);
                                iIn++;
                                iBits = iBits + 8;
                            }

                            /* The extra bits added to the base, then dropped. */
                            iLen   = iLen + (int)(ulHold & (ulong)((1 << iOp) - 1));
                            ulHold = ulHold >> iOp;
                            iBits  = iBits - iOp;
                        }

                        /* Fifteen bits again for the distance code. */
                        if (iBits < 15)
                        {   /* Two more bytes into the accumulator. */
                            ulHold = ulHold + ((ulong)arrIn[iIn] << iBits);
                            iIn++;
                            iBits = iBits + 8;
                            ulHold = ulHold + ((ulong)arrIn[iIn] << iBits);
                            iIn++;
                            iBits = iBits + 8;
                        }

                        /* The distance root entry the low bits index. */
                        iHere = aiDcode[iDstart + (int)(ulHold & (ulong)iDmask)];

                        for (;;)
                        {   /* zlib's dodist: one distance entry per     */
                            /* iteration -- a second level loops back,   */
                            /* a match or an error leaves.               */
                            iOp    = (iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF;
                            ulHold = ulHold >> iOp;
                            iBits  = iBits - iOp;
                            iOp    = iHere & 0xFF;

                            if ((iOp & 16) != 0)
                            {   /* A distance: its base, its extra bits   */
                                /* (up to 13, so up to two more bytes),   */
                                /* then the copy.                         */
                                iDist = (iHere >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF;
                                iOp   = iOp & 15;
                                if (iBits < iOp)
                                {   /* One more byte, and a second if still short. */
                                    ulHold = ulHold + ((ulong)arrIn[iIn] << iBits);
                                    iIn++;
                                    iBits = iBits + 8;
                                    if (iBits < iOp)
                                    {   /* The second byte. */
                                        ulHold = ulHold + ((ulong)arrIn[iIn] << iBits);
                                        iIn++;
                                        iBits = iBits + 8;
                                    }
                                }

                                /* The extra bits added to the base, then dropped. */
                                iDist  = iDist + (int)(ulHold & (ulong)((1 << iOp) - 1));
                                ulHold = ulHold >> iOp;
                                iBits  = iBits - iOp;

                                /* How far back this call's output     */
                                /* reaches; a match reaching further   */
                                /* starts in the window.               */
                                iOp = iOut - iBeg;
                                if (iDist > iOp)
                                {   /* Some or all of the match is in the window. */
                                    iOp = iDist - iOp;
                                    if (iOp > iWhave && stateIo.ZINFS_bSane)
                                    {   /* Further back than the window   */
                                        /* holds: an error, in zlib's     */
                                        /* words.                         */
                                        stateIo.ZINFS_sMsg    = "invalid distance too far back";
                                        stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                                        bStop = true;
                                        break;
                                    }

                                    if (iWnext == 0)
                                    {   /* The common case: the window has not wrapped. */
                                        iFrom = iWsize - iOp;
                                        if (iOp < iLen)
                                        {   /* Part from the window's end, the rest from the output. */
                                            iLen = iLen - iOp;
                                            do
                                            {   /* One byte per iteration from the window. */
                                                arrOut[iOut] = arrWindow[iFrom];
                                                iOut++;
                                                iFrom++;
                                                iOp--;
                                            }
                                            while (iOp != 0);
                                            Zinf_CopyFromOutput(arrOut, ref iOut, iDist, iLen);
                                            break;
                                        }
                                    }
                                    else if (iWnext < iOp)
                                    {   /* The match starts before the window's wrap point. */
                                        iFrom = iWsize + iWnext - iOp;
                                        iOp   = iOp - iWnext;
                                        if (iOp < iLen)
                                        {   /* Part from the window's end ... */
                                            iLen = iLen - iOp;
                                            do
                                            {   /* One byte per iteration from the window's end. */
                                                arrOut[iOut] = arrWindow[iFrom];
                                                iOut++;
                                                iFrom++;
                                                iOp--;
                                            }
                                            while (iOp != 0);
                                            iFrom = 0;
                                            if (iWnext < iLen)
                                            {   /* ... part from its start, the rest from the output. */
                                                iOp  = iWnext;
                                                iLen = iLen - iOp;
                                                do
                                                {   /* One byte per iteration from the window's start. */
                                                    arrOut[iOut] = arrWindow[iFrom];
                                                    iOut++;
                                                    iFrom++;
                                                    iOp--;
                                                }
                                                while (iOp != 0);
                                                Zinf_CopyFromOutput(arrOut, ref iOut, iDist, iLen);
                                                break;
                                            }
                                        }
                                    }
                                    else
                                    {   /* Contiguous in the window. */
                                        iFrom = iWnext - iOp;
                                        if (iOp < iLen)
                                        {   /* Part from the window, the rest from the output. */
                                            iLen = iLen - iOp;
                                            do
                                            {   /* One byte per iteration from the window. */
                                                arrOut[iOut] = arrWindow[iFrom];
                                                iOut++;
                                                iFrom++;
                                                iOp--;
                                            }
                                            while (iOp != 0);
                                            Zinf_CopyFromOutput(arrOut, ref iOut, iDist, iLen);
                                            break;
                                        }
                                    }

                                    /* The whole remaining match from   */
                                    /* the window, three bytes a step   */
                                    /* as zlib unrolls it.              */
                                    while (iLen > 2)
                                    {   /* Three bytes per iteration. */
                                        arrOut[iOut]     = arrWindow[iFrom];
                                        arrOut[iOut + 1] = arrWindow[iFrom + 1];
                                        arrOut[iOut + 2] = arrWindow[iFrom + 2];
                                        iOut  = iOut + 3;
                                        iFrom = iFrom + 3;
                                        iLen  = iLen - 3;
                                    }

                                    if (iLen != 0)
                                    {   /* One or two bytes left. */
                                        arrOut[iOut] = arrWindow[iFrom];
                                        iOut++;
                                        if (iLen > 1)
                                        {   /* The second. */
                                            arrOut[iOut] = arrWindow[iFrom + 1];
                                            iOut++;
                                        }
                                    }

                                    /* The match copied: out of the distance loop. */
                                    break;
                                }

                                /* The whole match from this call's own output. */
                                Zinf_CopyFromOutput(arrOut, ref iOut, iDist, iLen);
                                break;
                            }

                            if ((iOp & 64) == 0)
                            {   /* A second-level distance entry: its sub-table, indexed by the next bits. */
                                iHere = aiDcode[iDstart + ((iHere >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF) +
                                                (int)(ulHold & (ulong)((1 << iOp) - 1))];
                                continue;
                            }

                            /* Neither a distance nor a link: not a valid code. */
                            stateIo.ZINFS_sMsg    = "invalid distance code";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            bStop = true;
                            break;
                        }

                        /* The length's match handled, or its error met: out   */
                        /* of the length loop.                                 */
                        break;
                    }

                    if ((iOp & 64) == 0)
                    {   /* A second-level literal/length entry: its sub-table. */
                        iHere = aiLcode[iLstart + ((iHere >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF) +
                                        (int)(ulHold & (ulong)((1 << iOp) - 1))];
                        continue;
                    }

                    if ((iOp & 32) != 0)
                    {   /* The end of the block: the state machine reads the next. */
                        stateIo.ZINFS_enmMode = ZINF_enmMode.Type;
                        bStop = true;
                        break;
                    }

                    /* Neither a literal, a length, a link nor the end: not valid. */
                    stateIo.ZINFS_sMsg    = "invalid literal/length code";
                    stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                    bStop = true;
                    break;
                }
            }
            while (!bStop && iIn < iLast && iOut < iEnd);

            /* Whole unused bytes go back to the input (fewer than eight bits   */
            /* were held on entry, so this never backs up past it).             */
            iLen   = iBits >> 3;
            iIn    = iIn - iLen;
            iBits  = iBits - (iLen << 3);
            ulHold = ulHold & (((ulong)1 << iBits) - 1);

            /* The stream and state moved on, as zlib's are. */
            stateIo.ZINFS_iInAvail  = stateIo.ZINFS_iInAvail - (iIn - stateIo.ZINFS_iInNext);
            stateIo.ZINFS_iInNext   = iIn;
            stateIo.ZINFS_iOutAvail = stateIo.ZINFS_iOutAvail - (iOut - stateIo.ZINFS_iOutNext);
            stateIo.ZINFS_iOutNext  = iOut;
            stateIo.ZINFS_ulHold    = ulHold;
            stateIo.ZINFS_iBits     = iBits;
        }

        /*--------------------------------------------------------------------*/
        /* Zinf_CopyFromOutput:                                               */
        /*                                                                    */
        /* The last part of a match, from the output already written iDist    */
        /* bytes back -- inflate_fast's "from = out - dist" copies, three     */
        /* bytes a step as zlib unrolls them.  Byte by byte, never a block    */
        /* copy: a match may overlap the bytes it is writing (a run), and     */
        /* each byte must be read after the one before it was written.        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrOut : the output.                                           */
        /*     iOut   : where the copy writes; moved past it.                 */
        /*     iDist  : how far back it reads from.                           */
        /*     iLen   : how many bytes; at least one when called for the      */
        /*              whole match (a match is at least three), possibly     */
        /*              zero for a remainder.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the bytes are written.                                  */
        /*--------------------------------------------------------------------*/

        private static void Zinf_CopyFromOutput(byte[] arrOut, ref int iOut, int iDist, int iLen)
        {
            int iFrom;

            /* Three bytes a step while three or more remain. */
            iFrom = iOut - iDist;
            while (iLen > 2)
            {   /* Three bytes per iteration, each read after the last is written. */
                arrOut[iOut]     = arrOut[iFrom];
                arrOut[iOut + 1] = arrOut[iFrom + 1];
                arrOut[iOut + 2] = arrOut[iFrom + 2];
                iOut  = iOut + 3;
                iFrom = iFrom + 3;
                iLen  = iLen - 3;
            }

            if (iLen != 0)
            {   /* One or two bytes left. */
                arrOut[iOut] = arrOut[iFrom];
                iOut++;
                if (iLen > 1)
                {   /* The second. */
                    arrOut[iOut] = arrOut[iFrom + 1];
                    iOut++;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zinf_UpdateWindow:                                                 */
        /*                                                                    */
        /* inflate.c's updatewindow: after a call, the last bytes it wrote    */
        /* -- up to the window's size -- go into the circular window, so the  */
        /* next call's matches can reach back past its own output.  zlib      */
        /* allocates the window here at first use; here it is the caller's,   */
        /* and one missing or shorter than 1 << ZINFS_iWindowBits is answered */
        /* false, as zlib answers its failed allocation.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the decode; its window fields are moved on.          */
        /*     iEnd    : one past the last byte written this call, in         */
        /*               ZINFS_arrOut (zlib's strm->next_out).                */
        /*     iCopy   : how many bytes this call wrote (out - avail_out).    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the window is updated; false for a missing or */
        /*            short window (zlib's 1, a memory error).                */
        /*--------------------------------------------------------------------*/

        private static bool Zinf_UpdateWindow(ZINF_clsState stateIo, int iEnd, int iCopy)
        {
            int iDist;
            int iSize;

            /* The window is the caller's: there must be one, of full size. */
            iSize = 1 << stateIo.ZINFS_iWindowBits;
            if (stateIo.ZINFS_arrWindow == null || stateIo.ZINFS_arrWindow.Length < iSize)
            {   /* No usable window: zlib's memory error. */
                return(false);
            }

            if (stateIo.ZINFS_iWindowSize == 0)
            {   /* The window's first use: its size set, nothing in it yet. */
                stateIo.ZINFS_iWindowSize = iSize;
                stateIo.ZINFS_iWindowNext = 0;
                stateIo.ZINFS_iWindowHave = 0;
            }

            if (iCopy >= stateIo.ZINFS_iWindowSize)
            {   /* A whole window's worth or more: the last window-full of the   */
                /* output replaces it, unwrapped.                                */
                Array.Copy(stateIo.ZINFS_arrOut, iEnd - stateIo.ZINFS_iWindowSize, stateIo.ZINFS_arrWindow, 0,
                           stateIo.ZINFS_iWindowSize);
                stateIo.ZINFS_iWindowNext = 0;
                stateIo.ZINFS_iWindowHave = stateIo.ZINFS_iWindowSize;
            }
            else
            {   /* Less: as much as fits before the window's end, the rest   */
                /* wrapped to its start.                                     */
                iDist = stateIo.ZINFS_iWindowSize - stateIo.ZINFS_iWindowNext;
                if (iDist > iCopy)
                {   /* All of it fits before the end. */
                    iDist = iCopy;
                }

                /* That much copied in at the write point; what is left   */
                /* wraps below.                                           */
                Array.Copy(stateIo.ZINFS_arrOut, iEnd - iCopy, stateIo.ZINFS_arrWindow, stateIo.ZINFS_iWindowNext, iDist);
                iCopy = iCopy - iDist;

                if (iCopy != 0)
                {   /* The rest wraps to the start, and the window is now full. */
                    Array.Copy(stateIo.ZINFS_arrOut, iEnd - iCopy, stateIo.ZINFS_arrWindow, 0, iCopy);
                    stateIo.ZINFS_iWindowNext = iCopy;
                    stateIo.ZINFS_iWindowHave = stateIo.ZINFS_iWindowSize;
                }
                else
                {   /* No wrap: the write point moves on, wrapping at the end;   */
                    /* the window fills until it is whole.                       */
                    stateIo.ZINFS_iWindowNext = stateIo.ZINFS_iWindowNext + iDist;
                    if (stateIo.ZINFS_iWindowNext == stateIo.ZINFS_iWindowSize)
                    {   /* At the end: back to the start. */
                        stateIo.ZINFS_iWindowNext = 0;
                    }

                    if (stateIo.ZINFS_iWindowHave < stateIo.ZINFS_iWindowSize)
                    {   /* Not yet full: these bytes count. */
                        stateIo.ZINFS_iWindowHave = stateIo.ZINFS_iWindowHave + iDist;
                    }
                }
            }

            /* The window holds the output's last bytes. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* zlib's return codes, the values zlib.h gives them, so a caller     */
        /* reads these answers as it reads zlib's own.                        */
        /*--------------------------------------------------------------------*/

        public const int ZINF_OK         = 0;            // progress made, more to come (Z_OK)
        public const int ZINF_STREAM_END = 1;            // the last block ended (Z_STREAM_END)
        public const int ZINF_DATA_ERROR = -3;           // the data is not valid deflate; ZINFS_sMsg says why (Z_DATA_ERROR)
        public const int ZINF_MEM_ERROR  = -4;           // the caller's window is missing or short (Z_MEM_ERROR)
        public const int ZINF_BUF_ERROR  = -5;           // no progress possible, or not finished when asked to finish (Z_BUF_ERROR)

        /*--------------------------------------------------------------------*/
        /* ZINF_ResetState:                                                   */
        /*                                                                    */
        /* inflateReset2 for raw deflate: the record made ready for a new     */
        /* stream over the caller's buffers -- nothing allocated.  The mode   */
        /* goes straight to TypeDo, where zlib's HEAD sends a raw stream.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo     : the record to reset.                             */
        /*     arrWindow   : the window, 1 << iWindowBits bytes or more.      */
        /*     iWindowBits : the window's power of two (15 for deflate).      */
        /*     aiCodes     : ZINF_ENOUGH entries or more.                     */
        /*     arrLens     : ZINF_LENS_ENTRIES entries or more.               */
        /*     arrWork     : ZINF_WORK_ENTRIES entries or more.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the record is reset.                                    */
        /*--------------------------------------------------------------------*/

        public static void ZINF_ResetState(ZINF_clsState stateIo, byte[] arrWindow, int iWindowBits,
                                           int[] aiCodes, ushort[] arrLens, ushort[] arrWork)
        {
            /* The caller's storage. */
            stateIo.ZINFS_arrWindow   = arrWindow;
            stateIo.ZINFS_iWindowBits = iWindowBits;
            stateIo.ZINFS_aiCodes     = aiCodes;
            stateIo.ZINFS_arrLens     = arrLens;
            stateIo.ZINFS_arrWork     = arrWork;

            /* inflateResetKeep and inflateReset's fields, as zlib sets them. */
            stateIo.ZINFS_sMsg        = null;
            stateIo.ZINFS_enmMode     = ZINF_enmMode.TypeDo;
            stateIo.ZINFS_bLast       = false;
            stateIo.ZINFS_ulHold      = 0;
            stateIo.ZINFS_iBits       = 0;
            stateIo.ZINFS_aiLenTable  = aiCodes;
            stateIo.ZINFS_iLenStart   = 0;
            stateIo.ZINFS_aiDistTable = aiCodes;
            stateIo.ZINFS_iDistStart  = 0;
            stateIo.ZINFS_iCodesNext  = 0;
            stateIo.ZINFS_bSane       = true;
            stateIo.ZINFS_iBack       = -1;
            stateIo.ZINFS_iWindowSize = 0;
            stateIo.ZINFS_iWindowHave = 0;
            stateIo.ZINFS_iWindowNext = 0;
        }

        /*--------------------------------------------------------------------*/
        /* Zinf_NeedBits:                                                     */
        /*                                                                    */
        /* inflate.c's NEEDBITS (and PULLBYTE, as NEEDBITS of one more bit    */
        /* than held): bytes into the accumulator until it holds iNeed bits.  */
        /* zlib's macro jumps to inflate's exit when the input runs out; here */
        /* the answer is false and the caller makes that jump.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIn  : the input.                                            */
        /*     iNext  : the next input byte; moved on.                        */
        /*     iHave  : input bytes left; counted down.                       */
        /*     ulHold : the accumulator.                                      */
        /*     iBits  : its bit count.                                        */
        /*     iNeed  : the bits wanted.                                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when iNeed bits are held; false when the input ran */
        /*            out first (the bytes read so far stay read).            */
        /*--------------------------------------------------------------------*/

        private static bool Zinf_NeedBits(byte[] arrIn, ref int iNext, ref int iHave, ref ulong ulHold,
                                          ref int iBits, int iNeed)
        {
            while (iBits < iNeed)
            {   /* One byte per iteration, while bits are short. */
                if (iHave == 0)
                {   /* No input left: the caller leaves and is called again. */
                    return(false);
                }

                /* One byte in, above the bits already held. */
                iHave--;
                ulHold = ulHold + ((ulong)arrIn[iNext] << iBits);
                iNext++;
                iBits = iBits + 8;
            }

            /* Enough bits held. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* ZINF_Inflate:                                                      */
        /*                                                                    */
        /* inflate.c's inflate() for raw deflate: decodes as much input as    */
        /* there is into as much output room as there is, the state machine   */
        /* resuming wherever the last call stopped, and updates the window.   */
        /* Each mode is zlib's, in zlib's order, with zlib's messages; the    */
        /* modes of zlib's gzip and zlib framing, and its Z_BLOCK / Z_TREES   */
        /* flushes, are not here (this library frames RFC 1950 itself).       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the decode, reset by ZINF_ResetState, its input and  */
        /*               output set by the caller.                            */
        /*     bFinish : zlib's Z_FINISH -- true when the caller has given    */
        /*               all the input and room it will (only the answer      */
        /*               changes: not finished is then ZINF_BUF_ERROR).       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : ZINF_OK, ZINF_STREAM_END, ZINF_DATA_ERROR (ZINFS_sMsg    */
        /*           says why), ZINF_MEM_ERROR or ZINF_BUF_ERROR, as zlib.    */
        /*--------------------------------------------------------------------*/

        public static int ZINF_Inflate(ZINF_clsState stateIo, bool bFinish)
        {
            byte[] arrIn;
            byte[] arrOut;
            int    iNext;
            int    iPut;
            int    iHave;
            int    iLeft;
            ulong  ulHold;
            int    iBits;
            int    iInStart;
            int    iOutStart;
            int    iCopy;
            int    iFrom;
            bool   bFromWindow;
            int    iHere;
            int    iLast;
            int    iLen;
            int    iRet;
            int    iTableNext;
            int    iTableBits;
            int[]  aiOrder;

            /* The order code-length code lengths are sent in (inflate()'s order[]). */
            aiOrder = ZINF_aiCodeLengthOrder;

            if (stateIo.ZINFS_enmMode == ZINF_enmMode.Type)
            {   /* Between blocks: skip the block-boundary check, as zlib does. */
                stateIo.ZINFS_enmMode = ZINF_enmMode.TypeDo;
            }

            /* LOAD(): the stream into locals, and where this call started. */
            arrIn     = stateIo.ZINFS_arrIn;
            iNext     = stateIo.ZINFS_iInNext;
            iHave     = stateIo.ZINFS_iInAvail;
            arrOut    = stateIo.ZINFS_arrOut;
            iPut      = stateIo.ZINFS_iOutNext;
            iLeft     = stateIo.ZINFS_iOutAvail;
            ulHold    = stateIo.ZINFS_ulHold;
            iBits     = stateIo.ZINFS_iBits;
            iInStart  = iHave;
            iOutStart = iLeft;
            iRet      = ZINF_OK;

            for (;;)
            {   /* One mode per iteration (zlib's for (;;) switch). */
                switch (stateIo.ZINFS_enmMode)
                {
                    case ZINF_enmMode.Type:
                    case ZINF_enmMode.TypeDo:
                    {   /* A block's header: after the last block, the end. */
                        if (stateIo.ZINFS_bLast)
                        {   /* BYTEBITS() to the byte boundary; raw deflate has no trailer. */
                            ulHold = ulHold >> (iBits & 7);
                            iBits  = iBits - (iBits & 7);
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Done;
                            break;
                        }

                        if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, 3))
                        {   /* Input ran out. */
                            goto ZINF_Inflate_Leave;
                        }

                        /* BFINAL, the last-block flag: one bit. */
                        stateIo.ZINFS_bLast = (ulHold & 1UL) != 0;
                        ulHold = ulHold >> 1;
                        iBits  = iBits - 1;

                        if ((ulHold & 3UL) == 0UL)
                        {   /* A stored block. */
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Stored;
                        }
                        else if ((ulHold & 3UL) == 1UL)
                        {   /* A fixed block: fixedtables(), the constant tables. */
                            stateIo.ZINFS_aiLenTable  = ZINF_aiFixedLen;
                            stateIo.ZINFS_iLenStart   = 0;
                            stateIo.ZINFS_iLenBits    = ZINF_FIXED_LEN_BITS;
                            stateIo.ZINFS_aiDistTable = ZINF_aiFixedDist;
                            stateIo.ZINFS_iDistStart  = 0;
                            stateIo.ZINFS_iDistBits   = ZINF_FIXED_DIST_BITS;
                            stateIo.ZINFS_enmMode     = ZINF_enmMode.LenFirst;
                        }
                        else if ((ulHold & 3UL) == 2UL)
                        {   /* A dynamic block. */
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Table;
                        }
                        else
                        {   /* Type 3 is reserved. */
                            stateIo.ZINFS_sMsg    = "invalid block type";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                        }

                        /* The two type bits dropped, whichever mode follows. */
                        ulHold = ulHold >> 2;
                        iBits  = iBits - 2;
                        break;
                    }

                    case ZINF_enmMode.Stored:
                    {   /* A stored block's length and its complement, on a byte boundary. */
                        ulHold = ulHold >> (iBits & 7);
                        iBits  = iBits - (iBits & 7);
                        if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, 32))
                        {   /* Input ran out. */
                            goto ZINF_Inflate_Leave;
                        }

                        if ((ulHold & 0xFFFFUL) != ((ulHold >> 16) ^ 0xFFFFUL))
                        {   /* The two do not agree. */
                            stateIo.ZINFS_sMsg    = "invalid stored block lengths";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            break;
                        }

                        /* The length kept, the accumulator emptied (zlib's   */
                        /* INITBITS), and on to the copy.                     */
                        stateIo.ZINFS_iLength = (int)(ulHold & 0xFFFFUL);
                        ulHold = 0;
                        iBits  = 0;
                        stateIo.ZINFS_enmMode = ZINF_enmMode.CopyFirst;
                        goto case ZINF_enmMode.CopyFirst;
                    }

                    case ZINF_enmMode.CopyFirst:
                    {   /* COPY_: on to Copy. */
                        stateIo.ZINFS_enmMode = ZINF_enmMode.Copy;
                        goto case ZINF_enmMode.Copy;
                    }

                    case ZINF_enmMode.Copy:
                    {   /* A stored block's bytes, as many as input and room allow. */
                        iCopy = stateIo.ZINFS_iLength;
                        if (iCopy != 0)
                        {   /* Bytes still to copy. */
                            if (iCopy > iHave)
                            {   /* Held to the input. */
                                iCopy = iHave;
                            }

                            if (iCopy > iLeft)
                            {   /* Held to the room. */
                                iCopy = iLeft;
                            }

                            if (iCopy == 0)
                            {   /* Nothing can move now. */
                                goto ZINF_Inflate_Leave;
                            }

                            /* The bytes copied straight through, every count   */
                            /* moved on; the next turn copies more.             */
                            Array.Copy(arrIn, iNext, arrOut, iPut, iCopy);
                            iHave = iHave - iCopy;
                            iNext = iNext + iCopy;
                            iLeft = iLeft - iCopy;
                            iPut  = iPut + iCopy;
                            stateIo.ZINFS_iLength = stateIo.ZINFS_iLength - iCopy;
                            break;
                        }

                        /* The block copied whole: on to the next block's header. */
                        stateIo.ZINFS_enmMode = ZINF_enmMode.Type;
                        break;
                    }

                    case ZINF_enmMode.Table:
                    {   /* A dynamic block's three counts. */
                        if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, 14))
                        {   /* Input ran out. */
                            goto ZINF_Inflate_Leave;
                        }

                        /* HLIT, HDIST and HCLEN: five, five and four bits. */
                        stateIo.ZINFS_iLenCount  = (int)(ulHold & 0x1FUL) + 257;
                        ulHold = ulHold >> 5;
                        stateIo.ZINFS_iDistCount = (int)(ulHold & 0x1FUL) + 1;
                        ulHold = ulHold >> 5;
                        stateIo.ZINFS_iCodeCount = (int)(ulHold & 0xFUL) + 4;
                        ulHold = ulHold >> 4;
                        iBits  = iBits - 14;

                        if (stateIo.ZINFS_iLenCount > 286 || stateIo.ZINFS_iDistCount > 30)
                        {   /* More symbols than deflate has. */
                            stateIo.ZINFS_sMsg    = "too many length or distance symbols";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            break;
                        }

                        /* On to the code-length code's lengths, none read yet. */
                        stateIo.ZINFS_iHave   = 0;
                        stateIo.ZINFS_enmMode = ZINF_enmMode.LenLens;
                        goto case ZINF_enmMode.LenLens;
                    }

                    case ZINF_enmMode.LenLens:
                    {   /* The code-length code's lengths, three bits each, in aiOrder. */
                        while (stateIo.ZINFS_iHave < stateIo.ZINFS_iCodeCount)
                        {   /* One length per iteration. */
                            if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, 3))
                            {   /* Input ran out. */
                                goto ZINF_Inflate_Leave;
                            }

                            /* The length stored at its place in the order. */
                            stateIo.ZINFS_arrLens[aiOrder[stateIo.ZINFS_iHave]] = (ushort)(ulHold & 7UL);
                            stateIo.ZINFS_iHave++;
                            ulHold = ulHold >> 3;
                            iBits  = iBits - 3;
                        }

                        /* The lengths not sent (HCLEN short of 19) are zero. */
                        while (stateIo.ZINFS_iHave < 19)
                        {   /* One unsent length per iteration: zero. */
                            stateIo.ZINFS_arrLens[aiOrder[stateIo.ZINFS_iHave]] = 0;
                            stateIo.ZINFS_iHave++;
                        }

                        /* Its table, a 7-bit root, at the code table's start. */
                        iTableNext = 0;
                        iTableBits = 7;
                        stateIo.ZINFS_aiLenTable = stateIo.ZINFS_aiCodes;
                        stateIo.ZINFS_iLenStart  = 0;
                        if (ZINF_BuildTable(ZINF_enmCodeType.Codes, stateIo.ZINFS_arrLens, 0, 19, stateIo.ZINFS_aiCodes,
                                            ref iTableNext, ref iTableBits, stateIo.ZINFS_arrWork) != 0)
                        {   /* Not a code. */
                            stateIo.ZINFS_sMsg    = "invalid code lengths set";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            break;
                        }

                        /* The table's end and root bits kept, and the code   */
                        /* lengths counted from zero again.                   */
                        stateIo.ZINFS_iCodesNext = iTableNext;
                        stateIo.ZINFS_iLenBits   = iTableBits;
                        stateIo.ZINFS_iHave      = 0;
                        stateIo.ZINFS_enmMode    = ZINF_enmMode.CodeLens;
                        goto case ZINF_enmMode.CodeLens;
                    }

                    case ZINF_enmMode.CodeLens:
                    {   /* The literal/length and distance lengths, through the code-length code. */
                        while (stateIo.ZINFS_iHave < stateIo.ZINFS_iLenCount + stateIo.ZINFS_iDistCount)
                        {   /* One length, or one repeat, per iteration. */
                            for (;;)
                            {   /* One more byte per iteration until the entry's bits are held. */
                                iHere = stateIo.ZINFS_aiLenTable[stateIo.ZINFS_iLenStart +
                                                                 (int)(ulHold & (ulong)((1 << stateIo.ZINFS_iLenBits) - 1))];
                                if (((iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF) <= iBits)
                                {   /* The code is held. */
                                    break;
                                }

                                /* Not yet held: one more byte. */
                                if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, iBits + 1))
                                {   /* Input ran out. */
                                    goto ZINF_Inflate_Leave;
                                }
                            }

                            /* The entry's bits and its value: a length (0-15)   */
                            /* or a repeat code (16, 17, 18).                    */
                            iLen  = (iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF;
                            iFrom = (iHere >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF;
                            if (iFrom < 16)
                            {   /* A length itself. */
                                ulHold = ulHold >> iLen;
                                iBits  = iBits - iLen;
                                stateIo.ZINFS_arrLens[stateIo.ZINFS_iHave] = (ushort)iFrom;
                                stateIo.ZINFS_iHave++;
                                continue;
                            }

                            if (iFrom == 16)
                            {   /* Repeat the previous length 3-6 times. */
                                if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, iLen + 2))
                                {   /* Input ran out. */
                                    goto ZINF_Inflate_Leave;
                                }

                                /* The code's bits dropped. */
                                ulHold = ulHold >> iLen;
                                iBits  = iBits - iLen;

                                if (stateIo.ZINFS_iHave == 0)
                                {   /* Nothing to repeat. */
                                    stateIo.ZINFS_sMsg    = "invalid bit length repeat";
                                    stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                                    break;
                                }

                                /* The previous length, 3 plus two bits times. */
                                iLast = stateIo.ZINFS_arrLens[stateIo.ZINFS_iHave - 1];
                                iCopy = 3 + (int)(ulHold & 3UL);
                                ulHold = ulHold >> 2;
                                iBits  = iBits - 2;
                            }
                            else if (iFrom == 17)
                            {   /* Zero 3-10 times. */
                                if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, iLen + 3))
                                {   /* Input ran out. */
                                    goto ZINF_Inflate_Leave;
                                }

                                /* The code's bits dropped; zero, 3 plus three bits times. */
                                ulHold = ulHold >> iLen;
                                iBits  = iBits - iLen;
                                iLast  = 0;
                                iCopy  = 3 + (int)(ulHold & 7UL);
                                ulHold = ulHold >> 3;
                                iBits  = iBits - 3;
                            }
                            else
                            {   /* Zero 11-138 times. */
                                if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, iLen + 7))
                                {   /* Input ran out. */
                                    goto ZINF_Inflate_Leave;
                                }

                                /* The code's bits dropped; zero, 11 plus seven bits times. */
                                ulHold = ulHold >> iLen;
                                iBits  = iBits - iLen;
                                iLast  = 0;
                                iCopy  = 11 + (int)(ulHold & 0x7FUL);
                                ulHold = ulHold >> 7;
                                iBits  = iBits - 7;
                            }

                            if (stateIo.ZINFS_iHave + iCopy > stateIo.ZINFS_iLenCount + stateIo.ZINFS_iDistCount)
                            {   /* The repeat runs past the lengths. */
                                stateIo.ZINFS_sMsg    = "invalid bit length repeat";
                                stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                                break;
                            }

                            /* The repeat written out. */
                            while (iCopy > 0)
                            {   /* One repeated length per iteration. */
                                stateIo.ZINFS_arrLens[stateIo.ZINFS_iHave] = (ushort)iLast;
                                stateIo.ZINFS_iHave++;
                                iCopy--;
                            }
                        }

                        if (stateIo.ZINFS_enmMode == ZINF_enmMode.Bad)
                        {   /* A repeat error above. */
                            break;
                        }

                        if (stateIo.ZINFS_arrLens[256] == 0)
                        {   /* No end-of-block code. */
                            stateIo.ZINFS_sMsg    = "invalid code -- missing end-of-block";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            break;
                        }

                        /* The literal/length table, a 9-bit root, at the code table's start. */
                        iTableNext = 0;
                        iTableBits = 9;
                        stateIo.ZINFS_aiLenTable = stateIo.ZINFS_aiCodes;
                        stateIo.ZINFS_iLenStart  = 0;
                        if (ZINF_BuildTable(ZINF_enmCodeType.Lens, stateIo.ZINFS_arrLens, 0, stateIo.ZINFS_iLenCount,
                                            stateIo.ZINFS_aiCodes, ref iTableNext, ref iTableBits, stateIo.ZINFS_arrWork) != 0)
                        {   /* Not a code. */
                            stateIo.ZINFS_sMsg    = "invalid literal/lengths set";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            break;
                        }

                        /* Its root bits as built. */
                        stateIo.ZINFS_iLenBits = iTableBits;

                        /* The distance table, a 6-bit root, after it. */
                        stateIo.ZINFS_aiDistTable = stateIo.ZINFS_aiCodes;
                        stateIo.ZINFS_iDistStart  = iTableNext;
                        iTableBits = 6;
                        if (ZINF_BuildTable(ZINF_enmCodeType.Dists, stateIo.ZINFS_arrLens, stateIo.ZINFS_iLenCount,
                                            stateIo.ZINFS_iDistCount, stateIo.ZINFS_aiCodes, ref iTableNext, ref iTableBits,
                                            stateIo.ZINFS_arrWork) != 0)
                        {   /* Not a code. */
                            stateIo.ZINFS_sMsg    = "invalid distances set";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            break;
                        }

                        /* Its root bits and the tables' end kept; on to the codes. */
                        stateIo.ZINFS_iDistBits  = iTableBits;
                        stateIo.ZINFS_iCodesNext = iTableNext;
                        stateIo.ZINFS_enmMode    = ZINF_enmMode.LenFirst;
                        goto case ZINF_enmMode.LenFirst;
                    }

                    case ZINF_enmMode.LenFirst:
                    {   /* LEN_: on to Len. */
                        stateIo.ZINFS_enmMode = ZINF_enmMode.Len;
                        goto case ZINF_enmMode.Len;
                    }

                    case ZINF_enmMode.Len:
                    {   /* A literal/length code: the fast loop when input and room allow. */
                        if (iHave >= ZINF_FAST_IN_MIN && iLeft >= ZINF_FAST_OUT_MIN)
                        {   /* RESTORE(), inflate_fast, LOAD(). */
                            Zinf_Restore(stateIo, iNext, iHave, iPut, iLeft, ulHold, iBits);
                            ZINF_InflateFast(stateIo, iOutStart);
                            iNext  = stateIo.ZINFS_iInNext;
                            iHave  = stateIo.ZINFS_iInAvail;
                            iPut   = stateIo.ZINFS_iOutNext;
                            iLeft  = stateIo.ZINFS_iOutAvail;
                            ulHold = stateIo.ZINFS_ulHold;
                            iBits  = stateIo.ZINFS_iBits;
                            if (stateIo.ZINFS_enmMode == ZINF_enmMode.Type)
                            {   /* The block ended inside the fast loop. */
                                stateIo.ZINFS_iBack = -1;
                            }

                            /* The fast loop's work done: the mode it left decides. */
                            break;
                        }

                        /* One code at a time: its entry, a second level if linked. */
                        stateIo.ZINFS_iBack = 0;
                        if (!Zinf_DecodeEntry(stateIo, stateIo.ZINFS_aiLenTable, stateIo.ZINFS_iLenStart,
                                              stateIo.ZINFS_iLenBits, true, arrIn, ref iNext, ref iHave, ref ulHold,
                                              ref iBits, out iHere))
                        {   /* Input ran out. */
                            goto ZINF_Inflate_Leave;
                        }

                        /* The entry's value: a literal byte or a base length. */
                        stateIo.ZINFS_iLength = (iHere >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF;

                        if ((iHere & 0xFF) == 0)
                        {   /* A literal. */
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Lit;
                            break;
                        }

                        if ((iHere & 32) != 0)
                        {   /* The end of the block. */
                            stateIo.ZINFS_iBack   = -1;
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Type;
                            break;
                        }

                        if ((iHere & 64) != 0)
                        {   /* Not a valid code. */
                            stateIo.ZINFS_sMsg    = "invalid literal/length code";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            break;
                        }

                        /* A length: its extra bits next. */
                        stateIo.ZINFS_iExtra  = iHere & 15;
                        stateIo.ZINFS_enmMode = ZINF_enmMode.LenExt;
                        goto case ZINF_enmMode.LenExt;
                    }

                    case ZINF_enmMode.LenExt:
                    {   /* A length's extra bits. */
                        if (stateIo.ZINFS_iExtra != 0)
                        {   /* Read and added. */
                            if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, stateIo.ZINFS_iExtra))
                            {   /* Input ran out. */
                                goto ZINF_Inflate_Leave;
                            }

                            /* The extra bits added to the length, then dropped. */
                            stateIo.ZINFS_iLength = stateIo.ZINFS_iLength +
                                                    (int)(ulHold & (ulong)((1 << stateIo.ZINFS_iExtra) - 1));
                            ulHold = ulHold >> stateIo.ZINFS_iExtra;
                            iBits  = iBits - stateIo.ZINFS_iExtra;
                            stateIo.ZINFS_iBack = stateIo.ZINFS_iBack + stateIo.ZINFS_iExtra;
                        }

                        /* The length as read, kept; on to the distance. */
                        stateIo.ZINFS_iWas    = stateIo.ZINFS_iLength;
                        stateIo.ZINFS_enmMode = ZINF_enmMode.Dist;
                        goto case ZINF_enmMode.Dist;
                    }

                    case ZINF_enmMode.Dist:
                    {   /* A distance code, a second level if linked. */
                        if (!Zinf_DecodeEntry(stateIo, stateIo.ZINFS_aiDistTable, stateIo.ZINFS_iDistStart,
                                              stateIo.ZINFS_iDistBits, false, arrIn, ref iNext, ref iHave, ref ulHold,
                                              ref iBits, out iHere))
                        {   /* Input ran out. */
                            goto ZINF_Inflate_Leave;
                        }

                        if ((iHere & 64) != 0)
                        {   /* Not a valid code. */
                            stateIo.ZINFS_sMsg    = "invalid distance code";
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                            break;
                        }

                        /* A distance: its base, and its extra bits next. */
                        stateIo.ZINFS_iOffset = (iHere >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF;
                        stateIo.ZINFS_iExtra  = iHere & 15;
                        stateIo.ZINFS_enmMode = ZINF_enmMode.DistExt;
                        goto case ZINF_enmMode.DistExt;
                    }

                    case ZINF_enmMode.DistExt:
                    {   /* A distance's extra bits. */
                        if (stateIo.ZINFS_iExtra != 0)
                        {   /* Read and added. */
                            if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, stateIo.ZINFS_iExtra))
                            {   /* Input ran out. */
                                goto ZINF_Inflate_Leave;
                            }

                            /* The extra bits added to the distance, then dropped. */
                            stateIo.ZINFS_iOffset = stateIo.ZINFS_iOffset +
                                                    (int)(ulHold & (ulong)((1 << stateIo.ZINFS_iExtra) - 1));
                            ulHold = ulHold >> stateIo.ZINFS_iExtra;
                            iBits  = iBits - stateIo.ZINFS_iExtra;
                            stateIo.ZINFS_iBack = stateIo.ZINFS_iBack + stateIo.ZINFS_iExtra;
                        }

                        /* On to the match's bytes. */
                        stateIo.ZINFS_enmMode = ZINF_enmMode.Match;
                        goto case ZINF_enmMode.Match;
                    }

                    case ZINF_enmMode.Match:
                    {   /* A match's bytes, from the window or the output, as room allows. */
                        if (iLeft == 0)
                        {   /* No room. */
                            goto ZINF_Inflate_Leave;
                        }

                        /* How far back this call's output reaches; a match   */
                        /* reaching further starts in the window.             */
                        iCopy = iOutStart - iLeft;
                        if (stateIo.ZINFS_iOffset > iCopy)
                        {   /* From the window. */
                            iCopy = stateIo.ZINFS_iOffset - iCopy;
                            if (iCopy > stateIo.ZINFS_iWindowHave && stateIo.ZINFS_bSane)
                            {   /* Further back than the window holds. */
                                stateIo.ZINFS_sMsg    = "invalid distance too far back";
                                stateIo.ZINFS_enmMode = ZINF_enmMode.Bad;
                                break;
                            }

                            if (iCopy > stateIo.ZINFS_iWindowNext)
                            {   /* Before the window's write point: from its end. */
                                iCopy = iCopy - stateIo.ZINFS_iWindowNext;
                                iFrom = stateIo.ZINFS_iWindowSize - iCopy;
                            }
                            else
                            {   /* After it: from just behind the write point. */
                                iFrom = stateIo.ZINFS_iWindowNext - iCopy;
                            }

                            if (iCopy > stateIo.ZINFS_iLength)
                            {   /* No more than the match. */
                                iCopy = stateIo.ZINFS_iLength;
                            }

                            /* This turn's bytes come from the window. */
                            bFromWindow = true;
                        }
                        else
                        {   /* From the output. */
                            iFrom       = iPut - stateIo.ZINFS_iOffset;
                            iCopy       = stateIo.ZINFS_iLength;
                            bFromWindow = false;
                        }

                        if (iCopy > iLeft)
                        {   /* No more than the room. */
                            iCopy = iLeft;
                        }

                        /* The room and the match counted down, then the bytes copied. */
                        iLeft = iLeft - iCopy;
                        stateIo.ZINFS_iLength = stateIo.ZINFS_iLength - iCopy;
                        do
                        {   /* One byte per iteration, overlap-safe. */
                            if (bFromWindow)
                            {   /* From the window. */
                                arrOut[iPut] = stateIo.ZINFS_arrWindow[iFrom];
                            }
                            else
                            {   /* From the output. */
                                arrOut[iPut] = arrOut[iFrom];
                            }

                            /* Every position on by one. */
                            iPut++;
                            iFrom++;
                            iCopy--;
                        }
                        while (iCopy != 0);

                        if (stateIo.ZINFS_iLength == 0)
                        {   /* The match is done. */
                            stateIo.ZINFS_enmMode = ZINF_enmMode.Len;
                        }

                        /* This turn's copy done: the mode says what follows. */
                        break;
                    }

                    case ZINF_enmMode.Lit:
                    {   /* A literal's byte, when there is room. */
                        if (iLeft == 0)
                        {   /* No room. */
                            goto ZINF_Inflate_Leave;
                        }

                        /* The byte written; on to the next code. */
                        arrOut[iPut] = (byte)stateIo.ZINFS_iLength;
                        iPut++;
                        iLeft--;
                        stateIo.ZINFS_enmMode = ZINF_enmMode.Len;
                        break;
                    }

                    case ZINF_enmMode.Done:
                    {   /* The stream has ended. */
                        iRet = ZINF_STREAM_END;
                        goto ZINF_Inflate_Leave;
                    }

                    default:
                    {   /* Bad: the data was in error. */
                        iRet = ZINF_DATA_ERROR;
                        goto ZINF_Inflate_Leave;
                    }
                }
            }

        ZINF_Inflate_Leave:
            /* RESTORE(), the window updated when output was made (or a   */
            /* window is in use), then zlib's answer.                     */
            Zinf_Restore(stateIo, iNext, iHave, iPut, iLeft, ulHold, iBits);
            if (stateIo.ZINFS_iWindowSize != 0 ||
                (iOutStart != iLeft && stateIo.ZINFS_enmMode != ZINF_enmMode.Bad &&
                 (stateIo.ZINFS_enmMode != ZINF_enmMode.Done || !bFinish)))
            {   /* The window catches up with this call's output. */
                if (!Zinf_UpdateWindow(stateIo, iPut, iOutStart - iLeft))
                {   /* No usable window. */
                    return(ZINF_MEM_ERROR);
                }
            }

            if (((iInStart == iHave && iOutStart == iLeft) || bFinish) && iRet == ZINF_OK)
            {   /* No progress, or not finished when asked to finish. */
                iRet = ZINF_BUF_ERROR;
            }

            /* zlib's answer for this call. */
            return(iRet);
        }

        /*--------------------------------------------------------------------*/
        /* Zinf_Restore:                                                      */
        /*                                                                    */
        /* inflate.c's RESTORE(): the call's local positions and accumulator  */
        /* back into the record.                                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iNext   : the next input byte.                                 */
        /*     iHave   : input bytes left.                                    */
        /*     iPut    : the next output byte.                                */
        /*     iLeft   : output room left.                                    */
        /*     ulHold  : the accumulator.                                     */
        /*     iBits   : its bit count.                                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the record holds them.                                  */
        /*--------------------------------------------------------------------*/

        private static void Zinf_Restore(ZINF_clsState stateIo, int iNext, int iHave, int iPut, int iLeft,
                                         ulong ulHold, int iBits)
        {
            /* The six values, as zlib's macro stores them. */
            stateIo.ZINFS_iInNext   = iNext;
            stateIo.ZINFS_iInAvail  = iHave;
            stateIo.ZINFS_iOutNext  = iPut;
            stateIo.ZINFS_iOutAvail = iLeft;
            stateIo.ZINFS_ulHold    = ulHold;
            stateIo.ZINFS_iBits     = iBits;
        }

        /*--------------------------------------------------------------------*/
        /* Zinf_DecodeEntry:                                                  */
        /*                                                                    */
        /* inflate()'s one-code-at-a-time look-up in the Len and Dist modes:  */
        /* the root entry, with bytes pulled until its bits are held; then,   */
        /* when it links to a sub-table, the sub-table's entry the same way;  */
        /* then the code's bits dropped and counted in ZINFS_iBack.  If the   */
        /* input runs out first, nothing is dropped, so the next call starts  */
        /* the look-up again, as zlib's does.                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo    : the record (its ZINFS_iBack is counted).          */
        /*     aiTable    : the table's array.                                */
        /*     iStart     : the root table's first entry.                     */
        /*     iTableBits : the root's index bits.                            */
        /*     bLenCode   : true for the literal/length code, where op 0 is a */
        /*                  literal and not a link; false for distances.      */
        /*     arrIn      : the input.                                        */
        /*     iNext      : the next input byte; moved on.                    */
        /*     iHave      : input bytes left; counted down.                   */
        /*     ulHold     : the accumulator.                                  */
        /*     iBits      : its bit count.                                    */
        /*     iHereOut   : receives the code's entry.                        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the code is read; false when the input ran    */
        /*            out first.                                              */
        /*--------------------------------------------------------------------*/

        private static bool Zinf_DecodeEntry(ZINF_clsState stateIo, int[] aiTable, int iStart, int iTableBits,
                                             bool bLenCode, byte[] arrIn, ref int iNext, ref int iHave,
                                             ref ulong ulHold, ref int iBits, out int iHereOut)
        {
            int iHere;
            int iLast;
            int iLastBits;
            int iLastOp;

            /* Nothing read yet. */
            iHereOut = 0;

            for (;;)
            {   /* One more byte per iteration until the root entry's bits are held. */
                iHere = aiTable[iStart + (int)(ulHold & (ulong)((1 << iTableBits) - 1))];
                if (((iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF) <= iBits)
                {   /* Held. */
                    break;
                }

                /* Not yet held: one more byte. */
                if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, iBits + 1))
                {   /* Input ran out. */
                    return(false);
                }
            }

            if ((iHere & 0xF0) == 0 && (!bLenCode || (iHere & 0xFF) != 0))
            {   /* A link (op 0000tttt, tttt not zero for the length code): the   */
                /* sub-table's entry, indexed by the bits after the root's.       */
                iLast     = iHere;
                iLastBits = (iLast >> ZINF_ENTRY_BITS_SHIFT) & 0xFF;
                iLastOp   = iLast & 0xFF;
                for (;;)
                {   /* One more byte per iteration until both parts' bits are held. */
                    iHere = aiTable[iStart + ((iLast >> ZINF_ENTRY_VAL_SHIFT) & 0xFFFF) +
                                    ((int)(ulHold & (ulong)((1 << (iLastBits + iLastOp)) - 1)) >> iLastBits)];
                    if (iLastBits + ((iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF) <= iBits)
                    {   /* Held. */
                        break;
                    }

                    /* Not yet held: one more byte. */
                    if (!Zinf_NeedBits(arrIn, ref iNext, ref iHave, ref ulHold, ref iBits, iBits + 1))
                    {   /* Input ran out. */
                        return(false);
                    }
                }

                /* The root part's bits dropped and counted; the sub-table's   */
                /* entry is the code's.                                        */
                ulHold = ulHold >> iLastBits;
                iBits  = iBits - iLastBits;
                stateIo.ZINFS_iBack = stateIo.ZINFS_iBack + iLastBits;
            }

            /* The code's own bits dropped and counted, and its entry handed out. */
            ulHold = ulHold >> ((iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF);
            iBits  = iBits - ((iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF);
            stateIo.ZINFS_iBack = stateIo.ZINFS_iBack + ((iHere >> ZINF_ENTRY_BITS_SHIFT) & 0xFF);
            iHereOut = iHere;

            /* The code's entry. */
            return(true);
        }
    }
}
