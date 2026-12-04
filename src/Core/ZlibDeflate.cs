/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* ZlibDeflate.cs -- raw deflate encoding, transcoded from zlib     (ZDEF_)   */
/*----------------------------------------------------------------------------*/
/* A managed transcode of zlib 1.3.1's deflate -- deflate.c and trees.c,      */
/* with trees.h's tables -- so the library compresses in the caller's         */
/* buffers, with no allocation of its own beyond the small tree arrays a      */
/* record makes once, and no framework stream, and writes the same bytes as   */
/* zlib 1.3.1 itself.                                                         */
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
/* storage -- the window, the hash chains and the pending buffer are arrays   */
/* the caller passes in, a C pointer becomes an index, and a tree's two C     */
/* unions (freq / code, dad / len) become two ushort arrays.  What is left    */
/* out: the zlib and gzip wrappers (the library frames RFC 1950 itself),      */
/* the stored, Huffman-only and RLE compressors, every flush but none and     */
/* finish, the strategies but the default, and detect_data_type, which only   */
/* tells a caller text from binary.  The algorithms, their order and the      */
/* bytes they write are zlib's.                                               */
/*----------------------------------------------------------------------------*/

/* The framework: the base types and Array.Copy / Array.Clear. */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* ZDEF_clsTreeDesc:                                                      */
    /* One Huffman tree under construction and what describes it -- trees.c's */
    /* tree_desc with its static_tree_desc folded in.  A ct_data entry's two  */
    /* unions are two arrays: the freq / code word and the dad / len word.    */
    /*------------------------------------------------------------------------*/

    public sealed class ZDEF_clsTreeDesc
    {
        public ushort[] ZDEFT_arrFc;           // each node's frequency, then (after gen_codes) its code -- ct_data.fc
        public ushort[] ZDEFT_arrDl;           // each node's father, then (after gen_bitlen) its bit length -- ct_data.dl
        public int      ZDEFT_iMaxCode;        // the largest code with a non-zero frequency, set by the build
        public ushort[] ZDEFT_arrStaticLen;    // the matching static tree's lengths, or null (the bit-length tree)
        public int[]    ZDEFT_aiExtraBits;     // extra bits for each code from ZDEFT_iExtraBase on
        public int      ZDEFT_iExtraBase;      // the first code that has extra bits
        public int      ZDEFT_iElems;          // how many leaves the tree has
        public int      ZDEFT_iMaxLength;      // the longest code it may give, in bits
    }

    /*------------------------------------------------------------------------*/
    /* ZDEF_clsState:                                                         */
    /* One compression in progress -- zlib's z_stream (the input and output   */
    /* windows) and its deflate_state together.  A record the caller reuses;  */
    /* its large arrays -- the window, the two hash arrays and the pending    */
    /* buffer -- are the caller's, sized by ZDEF_clsCodec's constants, and    */
    /* the small tree arrays are made by ZDEF_ResetState the first time and   */
    /* reused after.  Plain public fields, as the library's other states.     */
    /*------------------------------------------------------------------------*/

    public sealed class ZDEF_clsState
    {
        public byte[]   ZDEFS_arrIn;           // the bytes being compressed (next_in, as array and index)
        public int      ZDEFS_iInNext;         // the next byte to read in ZDEFS_arrIn
        public int      ZDEFS_iInAvail;        // bytes left to read from there (avail_in)
        public byte[]   ZDEFS_arrOut;          // where the compressed bytes go (next_out, as array and index)
        public int      ZDEFS_iOutNext;        // the next byte to write in ZDEFS_arrOut
        public int      ZDEFS_iOutAvail;       // room left from there (avail_out)
        public string   ZDEFS_sMsg;            // zlib's message for the last error answer; null otherwise
        public int      ZDEFS_iStatus;         // INIT, BUSY or FINISH (ZDEF_clsCodec's ZDEF_*_STATE)
        public int      ZDEFS_iLastFlush;      // the flush of the previous call, -2 at first, -1 to avoid a needless BUF_ERROR
        public byte[]   ZDEFS_arrPending;      // the pending output, the symbol buffer laid over its upper part -- the caller's
        public int      ZDEFS_iPendingOut;     // the next pending byte to hand out
        public int      ZDEFS_iPending;        // pending bytes not yet handed out
        public int      ZDEFS_iLitBufsize;     // symbols the block buffer holds (lit_bufsize)
        public int      ZDEFS_iSymBuf;         // where the symbol buffer starts in ZDEFS_arrPending
        public int      ZDEFS_iSymNext;        // the next free byte of the symbol buffer, from its start
        public int      ZDEFS_iSymEnd;         // the symbol buffer's full mark, from its start
        public byte[]   ZDEFS_arrWindow;       // the sliding window, two window sizes -- the caller's
        public int      ZDEFS_iWSize;          // the window size (w_size)
        public int      ZDEFS_iWMask;          // ZDEFS_iWSize - 1
        public int      ZDEFS_iWindowSize;     // the window array's used length, 2 x ZDEFS_iWSize
        public ushort[] ZDEFS_arrPrev;         // each position's previous position with the same hash -- the caller's
        public ushort[] ZDEFS_arrHead;         // each hash's most recent position -- the caller's
        public int      ZDEFS_iInsH;           // the running hash of the string being inserted
        public int      ZDEFS_iHashSize;       // entries in ZDEFS_arrHead
        public int      ZDEFS_iHashMask;       // ZDEFS_iHashSize - 1
        public int      ZDEFS_iHashShift;      // how far the hash shifts per byte
        public long     ZDEFS_lBlockStart;     // the window offset where the block began; negative after a slide past it
        public int      ZDEFS_iMatchLength;    // the length of the best match
        public int      ZDEFS_iPrevMatch;      // the previous match's start
        public bool     ZDEFS_bMatchAvailable; // true when a byte waits for the lazy decision
        public int      ZDEFS_iStrStart;       // the start of the string being looked at
        public int      ZDEFS_iMatchStart;     // the start of the matching string
        public int      ZDEFS_iLookahead;      // valid bytes ahead in the window
        public int      ZDEFS_iPrevLength;     // the best match length at the previous step
        public int      ZDEFS_iMaxChainLength; // the hash-chain search limit
        public int      ZDEFS_iMaxLazyMatch;   // no lazy search above this length; for the fast compressor, the insert limit
        public int      ZDEFS_iLevel;          // the compression level, 1 to 9
        public int      ZDEFS_iGoodMatch;      // above this previous length the chain search is quartered
        public int      ZDEFS_iNiceMatch;      // stop searching once a match is this long
        public ushort[] ZDEFS_arrDynLtreeFc;   // the literal / length tree's freq / code, HEAP_SIZE entries
        public ushort[] ZDEFS_arrDynLtreeDl;   // its dad / len
        public ushort[] ZDEFS_arrDynDtreeFc;   // the distance tree's freq / code, 2 x D_CODES + 1 entries
        public ushort[] ZDEFS_arrDynDtreeDl;   // its dad / len
        public ushort[] ZDEFS_arrBlTreeFc;     // the bit-length tree's freq / code, 2 x BL_CODES + 1 entries
        public ushort[] ZDEFS_arrBlTreeDl;     // its dad / len
        public ZDEF_clsTreeDesc ZDEFS_descL;   // the literal / length tree's description
        public ZDEF_clsTreeDesc ZDEFS_descD;   // the distance tree's
        public ZDEF_clsTreeDesc ZDEFS_descBl;  // the bit-length tree's
        public ushort[] ZDEFS_arrBlCount;      // codes of each bit length, MAX_BITS + 1 entries
        public ushort[] ZDEFS_arrNextCode;     // gen_codes' next code per length, MAX_BITS + 1 entries (a stack array in zlib's gen_codes)
        public int[]    ZDEFS_aiHeap;          // the heap the trees are built in, 2 x L_CODES + 1 entries
        public int      ZDEFS_iHeapLen;        // elements in the heap
        public int      ZDEFS_iHeapMax;        // the sorted part's start
        public byte[]   ZDEFS_arrDepth;        // each subtree's depth, the tie breaker, 2 x L_CODES + 1 entries
        public ulong    ZDEFS_ulOptLen;        // the block's bit length with the dynamic trees (wraps as zlib's ulg does)
        public ulong    ZDEFS_ulStaticLen;     // its bit length with the static trees
        public int      ZDEFS_iInsert;         // bytes at the window's end not yet inserted in the hash
        public int      ZDEFS_iBiBuf;          // the output bit buffer, 16 bits used, least significant first
        public int      ZDEFS_iBiValid;        // bits held in ZDEFS_iBiBuf
        public long     ZDEFS_lHighWater;      // how far the window's bytes beyond the data have been zeroed
    }

    /*------------------------------------------------------------------------*/
    /* ZDEF_clsCodec:                                                         */
    /* The transcoded deflate's functions, constants and tables.  Static:     */
    /* every byte of state is the caller's record and arrays.                 */
    /*------------------------------------------------------------------------*/

    public static class ZDEF_clsCodec
    {
        /*--------------------------------------------------------------------*/
        /* The buffers a caller provides, for zlib's default window and       */
        /* memory level (15 and 8) -- documentation table.                    */
        /*--------------------------------------------------------------------*/

        public const int ZDEF_WINDOW_BITS    = 15;                               // the raw window's power of two
        public const int ZDEF_MEM_LEVEL      = 8;                                // zlib's default memory level
        public const int ZDEF_WINDOW_BYTES   = 2 << ZDEF_WINDOW_BITS;            // the window array: two window sizes
        public const int ZDEF_PREV_ENTRIES   = 1 << ZDEF_WINDOW_BITS;            // the prev array: one per window position
        public const int ZDEF_HEAD_ENTRIES   = 1 << (ZDEF_MEM_LEVEL + 7);        // the head array: one per hash value
        public const int ZDEF_PENDING_BYTES  = (1 << (ZDEF_MEM_LEVEL + 6)) * 4;  // the pending buffer: lit_bufsize x 4

        /*--------------------------------------------------------------------*/
        /* ZDEF_Deflate's answers, zlib's values -- documentation table.      */
        /*--------------------------------------------------------------------*/

        public const int ZDEF_OK           = 0;     // progress made, more to come (Z_OK)
        public const int ZDEF_STREAM_END   = 1;     // finished: every byte compressed and handed out (Z_STREAM_END)
        public const int ZDEF_STREAM_ERROR = -2;    // a missing array or a bad call order (Z_STREAM_ERROR)
        public const int ZDEF_BUF_ERROR    = -5;    // no progress possible (Z_BUF_ERROR)

        /*--------------------------------------------------------------------*/
        /* deflate.h's and trees.c's constants -- documentation table.        */
        /*--------------------------------------------------------------------*/

        private const int ZDEF_LENGTH_CODES = 29;                                     // length codes, not counting the special END_BLOCK
        private const int ZDEF_LITERALS     = 256;                                    // literal bytes 0..255
        private const int ZDEF_L_CODES      = ZDEF_LITERALS + 1 + ZDEF_LENGTH_CODES;  // literal / length codes
        private const int ZDEF_D_CODES      = 30;                                     // distance codes
        private const int ZDEF_BL_CODES     = 19;                                     // codes used to send the bit lengths
        private const int ZDEF_HEAP_SIZE    = 2 * ZDEF_L_CODES + 1;                   // the heap's and the literal tree's entries
        private const int ZDEF_MAX_BITS     = 15;                                     // no code is longer
        private const int ZDEF_MAX_BL_BITS  = 7;                                      // no bit-length code is longer
        private const int ZDEF_END_BLOCK    = 256;                                    // the end-of-block literal code
        private const int ZDEF_REP_3_6      = 16;                                     // repeat the previous bit length 3-6 times
        private const int ZDEF_REPZ_3_10    = 17;                                     // repeat a zero length 3-10 times
        private const int ZDEF_REPZ_11_138  = 18;                                     // repeat a zero length 11-138 times
        private const int ZDEF_BUF_SIZE     = 16;                                     // bits in the bit buffer (Buf_size)
        private const int ZDEF_MIN_MATCH    = 3;                                      // the shortest match
        private const int ZDEF_MAX_MATCH    = 258;                                    // the longest match
        private const int ZDEF_MIN_LOOKAHEAD = ZDEF_MAX_MATCH + ZDEF_MIN_MATCH + 1;   // lookahead kept for a search
        private const int ZDEF_WIN_INIT     = ZDEF_MAX_MATCH;                         // bytes zeroed beyond the data
        private const int ZDEF_TOO_FAR      = 4096;                                   // a length-3 match farther than this is dropped
        private const int ZDEF_STORED_BLOCK = 0;                                      // block type: stored
        private const int ZDEF_STATIC_TREES = 1;                                      // block type: the fixed codes
        private const int ZDEF_DYN_TREES    = 2;                                      // block type: dynamic codes
        private const int ZDEF_SMALLEST     = 1;                                      // the heap index of the least frequent node
        private const int ZDEF_INIT_STATE   = 42;                                     // status: nothing written yet
        private const int ZDEF_BUSY_STATE   = 113;                                    // status: compressing
        private const int ZDEF_FINISH_STATE = 666;                                    // status: the final block written
        private const int ZDEF_NEED_MORE    = 0;                                      // block_state: more input or room needed
        private const int ZDEF_BLOCK_DONE   = 1;                                      // block_state: a block flush was done
        private const int ZDEF_FINISH_STARTED = 2;                                    // block_state: finish begun, more room needed
        private const int ZDEF_FINISH_DONE  = 3;                                      // block_state: finish done
        private const int ZDEF_NO_FLUSH     = 0;                                      // Z_NO_FLUSH
        private const int ZDEF_FINISH       = 4;                                      // Z_FINISH

        /*--------------------------------------------------------------------*/
        /* deflate.c's configuration table, levels 0 to 9: good, lazy, nice,  */
        /* chain; levels 1-3 use the fast compressor, 4-9 the lazy one.       */
        /* Level 0 (stored) is not transcoded -- the wrapper stores itself.   */
        /*--------------------------------------------------------------------*/

        private static readonly int[] ZDEF_aiGood  = { 0, 4, 4, 4, 4, 8,   8,   8,   32,   32 };     // good_length per level
        private static readonly int[] ZDEF_aiLazy  = { 0, 4, 5, 6, 4, 16,  16,  32,  128,  258 };    // max_lazy per level
        private static readonly int[] ZDEF_aiNice  = { 0, 8, 16, 32, 16, 32, 128, 128, 258,  258 };  // nice_length per level
        private static readonly int[] ZDEF_aiChain = { 0, 4, 8, 32, 16, 32, 128, 256, 1024, 4096 };  // max_chain per level

        /*--------------------------------------------------------------------*/
        /* trees.c's extra-bits tables and the bit-length codes' send order.  */
        /*--------------------------------------------------------------------*/

        private static readonly int[] ZDEF_aiExtraLBits =    // extra bits for each length code
        {
            0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0
        };
        private static readonly int[] ZDEF_aiExtraDBits =    // extra bits for each distance code
        {
            0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13
        };
        private static readonly int[] ZDEF_aiExtraBlBits =   // extra bits for each bit-length code
        {
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 3, 7
        };
        private static readonly byte[] ZDEF_arrBlOrder =     // the order the bit-length codes' lengths are sent in
        {
            16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15
        };

        /*--------------------------------------------------------------------*/
        /* trees.h's tables, as zlib ships them: the static literal tree's    */
        /* codes and lengths (L_CODES + 2 entries; 286 and 287 complete the   */
        /* canonical code), the static distance tree's, the distance and      */
        /* length code maps, and the base length and distance of each code.   */
        /*--------------------------------------------------------------------*/

        private static readonly ushort[] ZDEF_arrStaticLtreeCode =    // the static literal / length tree's codes, bit-reversed
        {
             12, 140,  76, 204,  44, 172, 108, 236,  28, 156,  92, 220,  60, 188, 124, 252,
              2, 130,  66, 194,  34, 162,  98, 226,  18, 146,  82, 210,  50, 178, 114, 242,
             10, 138,  74, 202,  42, 170, 106, 234,  26, 154,  90, 218,  58, 186, 122, 250,
              6, 134,  70, 198,  38, 166, 102, 230,  22, 150,  86, 214,  54, 182, 118, 246,
             14, 142,  78, 206,  46, 174, 110, 238,  30, 158,  94, 222,  62, 190, 126, 254,
              1, 129,  65, 193,  33, 161,  97, 225,  17, 145,  81, 209,  49, 177, 113, 241,
              9, 137,  73, 201,  41, 169, 105, 233,  25, 153,  89, 217,  57, 185, 121, 249,
              5, 133,  69, 197,  37, 165, 101, 229,  21, 149,  85, 213,  53, 181, 117, 245,
             13, 141,  77, 205,  45, 173, 109, 237,  29, 157,  93, 221,  61, 189, 125, 253,
             19, 275, 147, 403,  83, 339, 211, 467,  51, 307, 179, 435, 115, 371, 243, 499,
             11, 267, 139, 395,  75, 331, 203, 459,  43, 299, 171, 427, 107, 363, 235, 491,
             27, 283, 155, 411,  91, 347, 219, 475,  59, 315, 187, 443, 123, 379, 251, 507,
              7, 263, 135, 391,  71, 327, 199, 455,  39, 295, 167, 423, 103, 359, 231, 487,
             23, 279, 151, 407,  87, 343, 215, 471,  55, 311, 183, 439, 119, 375, 247, 503,
             15, 271, 143, 399,  79, 335, 207, 463,  47, 303, 175, 431, 111, 367, 239, 495,
             31, 287, 159, 415,  95, 351, 223, 479,  63, 319, 191, 447, 127, 383, 255, 511,
              0,  64,  32,  96,  16,  80,  48, 112,   8,  72,  40, 104,  24,  88,  56, 120,
              4,  68,  36, 100,  20,  84,  52, 116,   3, 131,  67, 195,  35, 163,  99, 227
        };
        private static readonly ushort[] ZDEF_arrStaticLtreeLen =     // the static literal / length tree's lengths
        {
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,   8,
              9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,
              9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,
              9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,
              9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,
              9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,
              9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,
              9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,   9,
              7,   7,   7,   7,   7,   7,   7,   7,   7,   7,   7,   7,   7,   7,   7,   7,
              7,   7,   7,   7,   7,   7,   7,   7,   8,   8,   8,   8,   8,   8,   8,   8
        };
        private static readonly ushort[] ZDEF_arrStaticDtreeCode =    // the static distance tree's codes, bit-reversed
        {
              0,  16,   8,  24,   4,  20,  12,  28,   2,  18,  10,  26,   6,  22,  14,  30,
              1,  17,   9,  25,   5,  21,  13,  29,   3,  19,  11,  27,   7,  23
        };
        private static readonly ushort[] ZDEF_arrStaticDtreeLen =     // the static distance tree's lengths: all 5
        {
              5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,
              5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5,   5
        };
        private static readonly byte[] ZDEF_arrDistCode =              // distance - 1 to its code: 0..255 direct, then by the top bits (d_code)
        {
              0,   1,   2,   3,   4,   4,   5,   5,   6,   6,   6,   6,   7,   7,   7,   7,
              8,   8,   8,   8,   8,   8,   8,   8,   9,   9,   9,   9,   9,   9,   9,   9,
             10,  10,  10,  10,  10,  10,  10,  10,  10,  10,  10,  10,  10,  10,  10,  10,
             11,  11,  11,  11,  11,  11,  11,  11,  11,  11,  11,  11,  11,  11,  11,  11,
             12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,
             12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,  12,
             13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,
             13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,  13,
             14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,
             14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,
             14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,
             14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,  14,
             15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,
             15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,
             15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,
             15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,  15,
              0,   0,  16,  17,  18,  18,  19,  19,  20,  20,  20,  20,  21,  21,  21,  21,
             22,  22,  22,  22,  22,  22,  22,  22,  23,  23,  23,  23,  23,  23,  23,  23,
             24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,
             25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,
             26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,
             26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,
             27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,
             27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,
             28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,
             28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,
             28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,
             28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,  28,
             29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,
             29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,
             29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,
             29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29,  29
        };
        private static readonly byte[] ZDEF_arrLengthCode =            // match length - 3 to its length code
        {
              0,   1,   2,   3,   4,   5,   6,   7,   8,   8,   9,   9,  10,  10,  11,  11,
             12,  12,  12,  12,  13,  13,  13,  13,  14,  14,  14,  14,  15,  15,  15,  15,
             16,  16,  16,  16,  16,  16,  16,  16,  17,  17,  17,  17,  17,  17,  17,  17,
             18,  18,  18,  18,  18,  18,  18,  18,  19,  19,  19,  19,  19,  19,  19,  19,
             20,  20,  20,  20,  20,  20,  20,  20,  20,  20,  20,  20,  20,  20,  20,  20,
             21,  21,  21,  21,  21,  21,  21,  21,  21,  21,  21,  21,  21,  21,  21,  21,
             22,  22,  22,  22,  22,  22,  22,  22,  22,  22,  22,  22,  22,  22,  22,  22,
             23,  23,  23,  23,  23,  23,  23,  23,  23,  23,  23,  23,  23,  23,  23,  23,
             24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,
             24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,  24,
             25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,
             25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,  25,
             26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,
             26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,  26,
             27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,
             27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  27,  28
        };
        private static readonly int[] ZDEF_aiBaseLength =              // each length code's first length - 3
        {
              0,   1,   2,   3,   4,   5,   6,   7,   8,  10,  12,  14,  16,  20,  24,  28,
             32,  40,  48,  56,  64,  80,  96, 112, 128, 160, 192, 224,   0
        };
        private static readonly int[] ZDEF_aiBaseDist =                // each distance code's first distance - 1
        {
              0,   1,   2,   3,   4,   6,   8,  12,  16,  24,  32,  48,  64,  96, 128, 192,
            256, 384, 512, 768, 1024, 1536, 2048, 3072, 4096, 6144, 8192, 12288, 16384, 24576
        };

        /*--------------------------------------------------------------------*/
        /* ZDEF_ResetState:                                                   */
        /*                                                                    */
        /* deflateInit2 then deflateReset for raw deflate at window 15 and    */
        /* memory level 8, the default strategy: the record made ready for a  */
        /* new stream over the caller's arrays.  Its small tree arrays are    */
        /* made the first time a record is reset and reused after; the        */
        /* caller's large arrays are only attached.                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo    : the record.                                       */
        /*     iLevel     : 1 to 9 (zlib's levels; 0, stored, is the          */
        /*                  wrapper's own and is refused here).               */
        /*     arrWindow  : ZDEF_WINDOW_BYTES or more.                        */
        /*     arrPrev    : ZDEF_PREV_ENTRIES or more.                        */
        /*     arrHead    : ZDEF_HEAD_ENTRIES or more.                        */
        /*     arrPending : ZDEF_PENDING_BYTES or more.                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when reset; false for a level outside 1 to 9.      */
        /*--------------------------------------------------------------------*/

        public static bool ZDEF_ResetState(ZDEF_clsState stateIo, int iLevel, byte[] arrWindow, ushort[] arrPrev,
                                           ushort[] arrHead, byte[] arrPending)
        {
            int iHashBits;

            if ((iLevel < 1) || (iLevel > 9))
            {   /* Not a level this transcode compresses at. */
                return(false);
            }

            /* The caller's storage. */
            stateIo.ZDEFS_arrWindow  = arrWindow;
            stateIo.ZDEFS_arrPrev    = arrPrev;
            stateIo.ZDEFS_arrHead    = arrHead;
            stateIo.ZDEFS_arrPending = arrPending;

            /* The record's own small arrays, made once and reused. */
            if (stateIo.ZDEFS_arrDynLtreeFc == null)
            {   /* A record never reset before. */
                stateIo.ZDEFS_arrDynLtreeFc = new ushort[ZDEF_HEAP_SIZE];
                stateIo.ZDEFS_arrDynLtreeDl = new ushort[ZDEF_HEAP_SIZE];
                stateIo.ZDEFS_arrDynDtreeFc = new ushort[2 * ZDEF_D_CODES + 1];
                stateIo.ZDEFS_arrDynDtreeDl = new ushort[2 * ZDEF_D_CODES + 1];
                stateIo.ZDEFS_arrBlTreeFc   = new ushort[2 * ZDEF_BL_CODES + 1];
                stateIo.ZDEFS_arrBlTreeDl   = new ushort[2 * ZDEF_BL_CODES + 1];
                stateIo.ZDEFS_arrBlCount    = new ushort[ZDEF_MAX_BITS + 1];
                stateIo.ZDEFS_arrNextCode   = new ushort[ZDEF_MAX_BITS + 1];
                stateIo.ZDEFS_aiHeap        = new int[2 * ZDEF_L_CODES + 1];
                stateIo.ZDEFS_arrDepth      = new byte[2 * ZDEF_L_CODES + 1];
                stateIo.ZDEFS_descL         = new ZDEF_clsTreeDesc();
                stateIo.ZDEFS_descD         = new ZDEF_clsTreeDesc();
                stateIo.ZDEFS_descBl        = new ZDEF_clsTreeDesc();
            }

            /* deflateInit2's sizes, for window bits 15 and memory level 8. */
            iHashBits = ZDEF_MEM_LEVEL + 7;
            stateIo.ZDEFS_iWSize      = 1 << ZDEF_WINDOW_BITS;
            stateIo.ZDEFS_iWMask      = stateIo.ZDEFS_iWSize - 1;
            stateIo.ZDEFS_iHashSize   = 1 << iHashBits;
            stateIo.ZDEFS_iHashMask   = stateIo.ZDEFS_iHashSize - 1;
            stateIo.ZDEFS_iHashShift  = (iHashBits + ZDEF_MIN_MATCH - 1) / ZDEF_MIN_MATCH;
            stateIo.ZDEFS_lHighWater  = 0;
            stateIo.ZDEFS_iLitBufsize = 1 << (ZDEF_MEM_LEVEL + 6);
            stateIo.ZDEFS_iSymBuf     = stateIo.ZDEFS_iLitBufsize;
            stateIo.ZDEFS_iSymEnd     = (stateIo.ZDEFS_iLitBufsize - 1) * 3;
            stateIo.ZDEFS_iLevel      = iLevel;

            /* deflateResetKeep: no pending output, the status INIT, the trees. */
            stateIo.ZDEFS_sMsg        = null;
            stateIo.ZDEFS_iPending    = 0;
            stateIo.ZDEFS_iPendingOut = 0;
            stateIo.ZDEFS_iStatus     = ZDEF_INIT_STATE;
            stateIo.ZDEFS_iLastFlush  = -2;
            Zdef_TrInit(stateIo);

            /* lm_init: the window, the hash heads cleared, the level's tuning. */
            stateIo.ZDEFS_iWindowSize = 2 * stateIo.ZDEFS_iWSize;
            Array.Clear(stateIo.ZDEFS_arrHead, 0, stateIo.ZDEFS_iHashSize);
            stateIo.ZDEFS_iMaxLazyMatch   = ZDEF_aiLazy[iLevel];
            stateIo.ZDEFS_iGoodMatch      = ZDEF_aiGood[iLevel];
            stateIo.ZDEFS_iNiceMatch      = ZDEF_aiNice[iLevel];
            stateIo.ZDEFS_iMaxChainLength = ZDEF_aiChain[iLevel];
            stateIo.ZDEFS_iStrStart       = 0;
            stateIo.ZDEFS_lBlockStart     = 0;
            stateIo.ZDEFS_iLookahead      = 0;
            stateIo.ZDEFS_iInsert         = 0;
            stateIo.ZDEFS_iMatchLength    = ZDEF_MIN_MATCH - 1;
            stateIo.ZDEFS_iPrevLength     = ZDEF_MIN_MATCH - 1;
            stateIo.ZDEFS_bMatchAvailable = false;
            stateIo.ZDEFS_iInsH           = 0;

            /* Ready. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* ZDEF_Deflate:                                                      */
        /*                                                                    */
        /* deflate() for a raw stream: compresses as much input as there is   */
        /* into as much output room as there is, resuming where the last call */
        /* stopped.  With bFinish the stream is ended once all input is       */
        /* taken; called again with more room until it answers STREAM_END.    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record, reset, its input and output set.         */
        /*     bFinish : zlib's Z_FINISH; false is Z_NO_FLUSH.                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : ZDEF_OK, ZDEF_STREAM_END, ZDEF_STREAM_ERROR or           */
        /*           ZDEF_BUF_ERROR, as zlib (ZDEFS_sMsg zlib's text for an   */
        /*           error).                                                  */
        /*--------------------------------------------------------------------*/

        public static int ZDEF_Deflate(ZDEF_clsState stateIo, bool bFinish)
        {
            int iFlush;
            int iOldFlush;
            int iBlockState;

            /* zlib's flush code, then its argument checks. */
            iFlush = ZDEF_NO_FLUSH;
            if (bFinish)
            {   /* Finish the stream. */
                iFlush = ZDEF_FINISH;
            }

            if ((stateIo.ZDEFS_arrOut == null) || ((stateIo.ZDEFS_iInAvail != 0) && (stateIo.ZDEFS_arrIn == null)) ||
                ((stateIo.ZDEFS_iStatus == ZDEF_FINISH_STATE) && (iFlush != ZDEF_FINISH)))
            {   /* A missing array, or more work after a finish. */
                stateIo.ZDEFS_sMsg = "stream error";
                return(ZDEF_STREAM_ERROR);
            }

            if (stateIo.ZDEFS_iOutAvail == 0)
            {   /* No room at all: nothing can be done. */
                stateIo.ZDEFS_sMsg = "buffer error";
                return(ZDEF_BUF_ERROR);
            }

            /* This call's flush remembered, the last one kept for the test below. */
            iOldFlush = stateIo.ZDEFS_iLastFlush;
            stateIo.ZDEFS_iLastFlush = iFlush;

            if (stateIo.ZDEFS_iPending != 0)
            {   /* Output left from before goes out first. */
                Zdef_FlushPending(stateIo);
                if (stateIo.ZDEFS_iOutAvail == 0)
                {   /* Still more pending than room: come back with more   */
                    /* room, and the next call must not answer BUF_ERROR   */
                    /* for having no input.                                */
                    stateIo.ZDEFS_iLastFlush = -1;
                    return(ZDEF_OK);
                }
            }
            else if ((stateIo.ZDEFS_iInAvail == 0) && (Zdef_Rank(iFlush) <= Zdef_Rank(iOldFlush)) &&
                     (iFlush != ZDEF_FINISH))
            {   /* Nothing to do and no stronger flush than last time. */
                stateIo.ZDEFS_sMsg = "buffer error";
                return(ZDEF_BUF_ERROR);
            }

            if ((stateIo.ZDEFS_iStatus == ZDEF_FINISH_STATE) && (stateIo.ZDEFS_iInAvail != 0))
            {   /* More input after the finish. */
                stateIo.ZDEFS_sMsg = "buffer error";
                return(ZDEF_BUF_ERROR);
            }

            if (stateIo.ZDEFS_iStatus == ZDEF_INIT_STATE)
            {   /* A raw stream has no header: straight to compressing. */
                stateIo.ZDEFS_iStatus = ZDEF_BUSY_STATE;
            }

            if ((stateIo.ZDEFS_iInAvail != 0) || (stateIo.ZDEFS_iLookahead != 0) ||
                ((iFlush != ZDEF_NO_FLUSH) && (stateIo.ZDEFS_iStatus != ZDEF_FINISH_STATE)))
            {   /* Input to take, bytes still in the window, or a finish to   */
                /* make: the level's compressor -- the fast one for 1 to 3,   */
                /* else the lazy one.                                         */
                if (stateIo.ZDEFS_iLevel <= 3)
                {   /* deflate_fast. */
                    iBlockState = Zdef_DeflateFast(stateIo, iFlush);
                }
                else
                {   /* deflate_slow. */
                    iBlockState = Zdef_DeflateSlow(stateIo, iFlush);
                }

                if ((iBlockState == ZDEF_FINISH_STARTED) || (iBlockState == ZDEF_FINISH_DONE))
                {   /* The final block is written (or being written). */
                    stateIo.ZDEFS_iStatus = ZDEF_FINISH_STATE;
                }

                if ((iBlockState == ZDEF_NEED_MORE) || (iBlockState == ZDEF_FINISH_STARTED))
                {   /* More input or room is needed; with no room left, the next   */
                    /* call must not answer BUF_ERROR.                             */
                    if (stateIo.ZDEFS_iOutAvail == 0)
                    {   /* The room ran out. */
                        stateIo.ZDEFS_iLastFlush = -1;
                    }

                    /* Not finished: the caller calls again. */
                    return(ZDEF_OK);
                }

                if (iBlockState == ZDEF_BLOCK_DONE)
                {   /* Only a partial, sync or full flush ends here -- none   */
                    /* of which this transcode offers -- so this only hands   */
                    /* out what is pending.                                   */
                    Zdef_FlushPending(stateIo);
                    if (stateIo.ZDEFS_iOutAvail == 0)
                    {   /* The room ran out. */
                        stateIo.ZDEFS_iLastFlush = -1;
                        return(ZDEF_OK);
                    }
                }
            }

            if (iFlush != ZDEF_FINISH)
            {   /* No finish asked: more input may follow. */
                return(ZDEF_OK);
            }

            /* A raw stream has no trailer: finished. */
            return(ZDEF_STREAM_END);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_Rank:                                                         */
        /*                                                                    */
        /* deflate.c's RANK: orders the flush codes (Z_BLOCK between none and */
        /* partial); only none (0) and finish (4) occur here.                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iFlush : a flush code, or -1 / -2 as ZDEFS_iLastFlush holds.   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : its rank.                                                */
        /*--------------------------------------------------------------------*/

        private static int Zdef_Rank(int iFlush)
        {
            if (iFlush > 4)
            {   /* Above finish (Z_BLOCK's 5): placed between none and partial. */
                return((iFlush * 2) - 9);
            }

            /* Every other code: twice its value. */
            return(iFlush * 2);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_FlushPending:                                                 */
        /*                                                                    */
        /* flush_pending: the bit buffer's whole bytes into the pending       */
        /* buffer, then as much pending output as there is room for into the  */
        /* caller's output.                                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the output and the pending counters are moved on.       */
        /*--------------------------------------------------------------------*/

        private static void Zdef_FlushPending(ZDEF_clsState stateIo)
        {
            int iLen;

            /* At most seven bits stay behind in the bit buffer. */
            Zdef_BiFlush(stateIo);

            /* As much as fits. */
            iLen = stateIo.ZDEFS_iPending;
            if (iLen > stateIo.ZDEFS_iOutAvail)
            {   /* Less room than output: what fits. */
                iLen = stateIo.ZDEFS_iOutAvail;
            }

            if (iLen == 0)
            {   /* Nothing to move. */
                return;
            }

            /* Copied out; the pending buffer starts over once emptied. */
            Array.Copy(stateIo.ZDEFS_arrPending, stateIo.ZDEFS_iPendingOut, stateIo.ZDEFS_arrOut,
                       stateIo.ZDEFS_iOutNext, iLen);
            stateIo.ZDEFS_iOutNext    = stateIo.ZDEFS_iOutNext + iLen;
            stateIo.ZDEFS_iPendingOut = stateIo.ZDEFS_iPendingOut + iLen;
            stateIo.ZDEFS_iOutAvail   = stateIo.ZDEFS_iOutAvail - iLen;
            stateIo.ZDEFS_iPending    = stateIo.ZDEFS_iPending - iLen;
            if (stateIo.ZDEFS_iPending == 0)
            {   /* All handed out. */
                stateIo.ZDEFS_iPendingOut = 0;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_ReadBuf:                                                      */
        /*                                                                    */
        /* read_buf: up to iSize input bytes into the window at iDest (a raw  */
        /* stream keeps no checksum here -- the wrapper sums the input).      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iDest   : where in the window.                                 */
        /*     iSize   : the most to take.                                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the bytes taken.                                         */
        /*--------------------------------------------------------------------*/

        private static int Zdef_ReadBuf(ZDEF_clsState stateIo, int iDest, int iSize)
        {
            int iLen;

            /* What there is, up to iSize. */
            iLen = stateIo.ZDEFS_iInAvail;
            if (iLen > iSize)
            {   /* More than room: what fits. */
                iLen = iSize;
            }

            if (iLen == 0)
            {   /* No input. */
                return(0);
            }

            /* Copied in, the input moved on. */
            stateIo.ZDEFS_iInAvail = stateIo.ZDEFS_iInAvail - iLen;
            Array.Copy(stateIo.ZDEFS_arrIn, stateIo.ZDEFS_iInNext, stateIo.ZDEFS_arrWindow, iDest, iLen);
            stateIo.ZDEFS_iInNext = stateIo.ZDEFS_iInNext + iLen;

            /* The count taken. */
            return(iLen);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_SlideHash:                                                    */
        /*                                                                    */
        /* slide_hash: after the window's upper half moves down, every hash   */
        /* entry moves down a window size; one that falls below 0 becomes NIL */
        /* (0).  A prev entry off every chain becomes garbage, never used.    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : head and prev are adjusted.                             */
        /*--------------------------------------------------------------------*/

        private static void Zdef_SlideHash(ZDEF_clsState stateIo)
        {
            ushort[] arrHead;
            ushort[] arrPrev;
            int      iWSize;
            int      iM;
            int      n;

            /* The two hash arrays and the window size, in locals for the walks. */
            arrHead = stateIo.ZDEFS_arrHead;
            arrPrev = stateIo.ZDEFS_arrPrev;
            iWSize  = stateIo.ZDEFS_iWSize;

            /* The heads, last to first as zlib walks them. */
            for (n = stateIo.ZDEFS_iHashSize - 1; n >= 0; n--)
            {   /* One hash head per iteration. */
                iM = arrHead[n];
                if (iM >= iWSize)
                {   /* Still in the window: down a window size. */
                    arrHead[n] = (ushort)(iM - iWSize);
                }
                else
                {   /* Slid out: no entry. */
                    arrHead[n] = 0;
                }
            }

            /* The chain links likewise. */
            for (n = iWSize - 1; n >= 0; n--)
            {   /* One window position per iteration. */
                iM = arrPrev[n];
                if (iM >= iWSize)
                {   /* Still in the window. */
                    arrPrev[n] = (ushort)(iM - iWSize);
                }
                else
                {   /* Slid out. */
                    arrPrev[n] = 0;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_UpdateHash:                                                   */
        /*                                                                    */
        /* UPDATE_HASH: the running hash with one more byte.                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record (ZDEFS_iInsH is updated).                 */
        /*     iC      : the byte.                                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : ZDEFS_iInsH holds the new hash.                         */
        /*--------------------------------------------------------------------*/

        private static void Zdef_UpdateHash(ZDEF_clsState stateIo, int iC)
        {
            /* Shift, mix the byte in, keep the hash's bits. */
            stateIo.ZDEFS_iInsH = ((stateIo.ZDEFS_iInsH << stateIo.ZDEFS_iHashShift) ^ iC) & stateIo.ZDEFS_iHashMask;
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_InsertString:                                                 */
        /*                                                                    */
        /* INSERT_STRING: the string at iStr into the hash -- its chain link  */
        /* set to the hash's previous head, the head set to it.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iStr    : the string's window position.                        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the previous head of its chain (0 for none).             */
        /*--------------------------------------------------------------------*/

        private static int Zdef_InsertString(ZDEF_clsState stateIo, int iStr)
        {
            int iMatchHead;

            /* The hash over the string's third byte, then the links. */
            Zdef_UpdateHash(stateIo, stateIo.ZDEFS_arrWindow[iStr + (ZDEF_MIN_MATCH - 1)]);
            iMatchHead = stateIo.ZDEFS_arrHead[stateIo.ZDEFS_iInsH];
            stateIo.ZDEFS_arrPrev[iStr & stateIo.ZDEFS_iWMask] = (ushort)iMatchHead;
            stateIo.ZDEFS_arrHead[stateIo.ZDEFS_iInsH] = (ushort)iStr;

            /* The chain's previous head. */
            return(iMatchHead);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_FillWindow:                                                   */
        /*                                                                    */
        /* fill_window: when the lookahead runs short, slides the window down */
        /* if it is nearly full, reads more input, starts the hash over the   */
        /* first bytes, and zeroes up to WIN_INIT bytes past the data (the    */
        /* match search may read there; it never decides on them).            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the lookahead and the window are updated.               */
        /*--------------------------------------------------------------------*/

        private static void Zdef_FillWindow(ZDEF_clsState stateIo)
        {
            byte[] arrWindow;
            int    iWSize;
            int    iMore;
            int    iN;
            int    iStr;
            long   lCurr;
            long   lInit;

            /* The window and its size, in locals. */
            arrWindow = stateIo.ZDEFS_arrWindow;
            iWSize    = stateIo.ZDEFS_iWSize;

            do
            {   /* One slide-and-read per iteration, while lookahead is short and input remains. */
                iMore = stateIo.ZDEFS_iWindowSize - stateIo.ZDEFS_iLookahead - stateIo.ZDEFS_iStrStart;

                if (stateIo.ZDEFS_iStrStart >= iWSize + (iWSize - ZDEF_MIN_LOOKAHEAD))
                {   /* The window is nearly full: its upper half moves down, and   */
                    /* every position and the hash with it.                        */
                    Array.Copy(arrWindow, iWSize, arrWindow, 0, iWSize - iMore);
                    stateIo.ZDEFS_iMatchStart = stateIo.ZDEFS_iMatchStart - iWSize;
                    stateIo.ZDEFS_iStrStart   = stateIo.ZDEFS_iStrStart - iWSize;
                    stateIo.ZDEFS_lBlockStart = stateIo.ZDEFS_lBlockStart - iWSize;
                    if (stateIo.ZDEFS_iInsert > stateIo.ZDEFS_iStrStart)
                    {   /* Uninserted bytes cannot start before the window. */
                        stateIo.ZDEFS_iInsert = stateIo.ZDEFS_iStrStart;
                    }

                    /* The hash entries slid with it; the room grows by a window. */
                    Zdef_SlideHash(stateIo);
                    iMore = iMore + iWSize;
                }

                if (stateIo.ZDEFS_iInAvail == 0)
                {   /* No input left to read. */
                    break;
                }

                /* As much input as fits behind the lookahead. */
                iN = Zdef_ReadBuf(stateIo, stateIo.ZDEFS_iStrStart + stateIo.ZDEFS_iLookahead, iMore);
                stateIo.ZDEFS_iLookahead = stateIo.ZDEFS_iLookahead + iN;

                if (stateIo.ZDEFS_iLookahead + stateIo.ZDEFS_iInsert >= ZDEF_MIN_MATCH)
                {   /* Enough bytes to hash: the hash started over the bytes not   */
                    /* yet inserted, and each of them inserted.                    */
                    iStr = stateIo.ZDEFS_iStrStart - stateIo.ZDEFS_iInsert;
                    stateIo.ZDEFS_iInsH = arrWindow[iStr];
                    Zdef_UpdateHash(stateIo, arrWindow[iStr + 1]);
                    while (stateIo.ZDEFS_iInsert != 0)
                    {   /* One waiting byte per iteration. */
                        Zdef_UpdateHash(stateIo, arrWindow[iStr + ZDEF_MIN_MATCH - 1]);
                        stateIo.ZDEFS_arrPrev[iStr & stateIo.ZDEFS_iWMask] = stateIo.ZDEFS_arrHead[stateIo.ZDEFS_iInsH];
                        stateIo.ZDEFS_arrHead[stateIo.ZDEFS_iInsH] = (ushort)iStr;
                        iStr++;
                        stateIo.ZDEFS_iInsert--;
                        if (stateIo.ZDEFS_iLookahead + stateIo.ZDEFS_iInsert < ZDEF_MIN_MATCH)
                        {   /* Too few bytes left to hash the next. */
                            break;
                        }
                    }
                }
            }
            while ((stateIo.ZDEFS_iLookahead < ZDEF_MIN_LOOKAHEAD) && (stateIo.ZDEFS_iInAvail != 0));

            /* The bytes past the data the search may read, zeroed once. */
            if (stateIo.ZDEFS_lHighWater < stateIo.ZDEFS_iWindowSize)
            {   /* Not all of the window has been written yet. */
                lCurr = (long)stateIo.ZDEFS_iStrStart + stateIo.ZDEFS_iLookahead;
                if (stateIo.ZDEFS_lHighWater < lCurr)
                {   /* The mark is below the data: WIN_INIT bytes after   */
                    /* it zeroed, or to the window's end.                 */
                    lInit = stateIo.ZDEFS_iWindowSize - lCurr;
                    if (lInit > ZDEF_WIN_INIT)
                    {   /* At most WIN_INIT. */
                        lInit = ZDEF_WIN_INIT;
                    }

                    /* Those bytes zeroed, the mark just past them. */
                    Array.Clear(arrWindow, (int)lCurr, (int)lInit);
                    stateIo.ZDEFS_lHighWater = lCurr + lInit;
                }
                else if (stateIo.ZDEFS_lHighWater < lCurr + ZDEF_WIN_INIT)
                {   /* The mark is inside the WIN_INIT bytes: zeroed up to them. */
                    lInit = lCurr + ZDEF_WIN_INIT - stateIo.ZDEFS_lHighWater;
                    if (lInit > stateIo.ZDEFS_iWindowSize - stateIo.ZDEFS_lHighWater)
                    {   /* Not past the window. */
                        lInit = stateIo.ZDEFS_iWindowSize - stateIo.ZDEFS_lHighWater;
                    }

                    /* Those bytes zeroed, the mark moved on by them. */
                    Array.Clear(arrWindow, (int)stateIo.ZDEFS_lHighWater, (int)lInit);
                    stateIo.ZDEFS_lHighWater = stateIo.ZDEFS_lHighWater + lInit;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_LongestMatch:                                                 */
        /*                                                                    */
        /* longest_match (the byte-at-a-time form): walks the hash chain from */
        /* iCurMatch for the longest earlier string equal to the one at       */
        /* ZDEFS_iStrStart, within the window's reach, setting                */
        /* ZDEFS_iMatchStart.  Matches no longer than the previous length are */
        /* discarded; the answer never exceeds the lookahead.                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo   : the record.                                        */
        /*     iCurMatch : the chain's head for the current string.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the best length (ZDEFS_iPrevLength when none is longer). */
        /*--------------------------------------------------------------------*/

        private static int Zdef_LongestMatch(ZDEF_clsState stateIo, int iCurMatch)
        {
            byte[]   arrWindow;
            ushort[] arrPrev;
            int      iChainLength;
            int      iScan;
            int      iMatch;
            int      iLen;
            int      iBestLen;
            int      iNiceMatch;
            int      iLimit;
            int      iWMask;
            int      iStrEnd;
            byte     bScanEnd1;
            byte     bScanEnd;

            /* The record's fields the search reads, in locals. */
            arrWindow    = stateIo.ZDEFS_arrWindow;
            arrPrev      = stateIo.ZDEFS_arrPrev;
            iChainLength = stateIo.ZDEFS_iMaxChainLength;
            iScan        = stateIo.ZDEFS_iStrStart;
            iBestLen     = stateIo.ZDEFS_iPrevLength;
            iNiceMatch   = stateIo.ZDEFS_iNiceMatch;
            iWMask       = stateIo.ZDEFS_iWMask;

            /* The chain is followed no farther back than the window allows;   */
            /* position 0 is never a match.                                    */
            iLimit = 0;
            if (stateIo.ZDEFS_iStrStart > stateIo.ZDEFS_iWSize - ZDEF_MIN_LOOKAHEAD)
            {   /* Far enough in: the reach's start. */
                iLimit = stateIo.ZDEFS_iStrStart - (stateIo.ZDEFS_iWSize - ZDEF_MIN_LOOKAHEAD);
            }

            /* The scan's end and the two bytes a longer match must equal. */
            iStrEnd   = stateIo.ZDEFS_iStrStart + ZDEF_MAX_MATCH;
            bScanEnd1 = arrWindow[iScan + iBestLen - 1];
            bScanEnd  = arrWindow[iScan + iBestLen];

            if (stateIo.ZDEFS_iPrevLength >= stateIo.ZDEFS_iGoodMatch)
            {   /* Already a good match: a quarter of the search. */
                iChainLength = iChainLength >> 2;
            }

            if (iNiceMatch > stateIo.ZDEFS_iLookahead)
            {   /* Never look for a match past the input's end. */
                iNiceMatch = stateIo.ZDEFS_iLookahead;
            }

            do
            {   /* One chain entry per iteration. */
                iMatch = iCurMatch;

                /* Skipped unless the match could be longer: its last bytes,   */
                /* then its first two, must equal the scan's.                  */
                if ((arrWindow[iMatch + iBestLen] != bScanEnd) || (arrWindow[iMatch + iBestLen - 1] != bScanEnd1) ||
                    (arrWindow[iMatch] != arrWindow[iScan]))
                {   /* Cannot beat the best: the next entry. */
                    continue;
                }

                /* The first bytes equal: the second bytes next. */
                iMatch++;
                if (arrWindow[iMatch] != arrWindow[iScan + 1])
                {   /* The second bytes differ. */
                    continue;
                }

                /* The third bytes are equal by the hash; compared from the    */
                /* fourth on, eight at a time, the end checked every eighth.   */
                iScan  = iScan + 2;
                iMatch = iMatch + 1;
                while (true)
                {   /* Eight byte comparisons per iteration. */
                    if ((arrWindow[++iScan] != arrWindow[++iMatch]) || (arrWindow[++iScan] != arrWindow[++iMatch]) ||
                        (arrWindow[++iScan] != arrWindow[++iMatch]) || (arrWindow[++iScan] != arrWindow[++iMatch]) ||
                        (arrWindow[++iScan] != arrWindow[++iMatch]) || (arrWindow[++iScan] != arrWindow[++iMatch]) ||
                        (arrWindow[++iScan] != arrWindow[++iMatch]) || (arrWindow[++iScan] != arrWindow[++iMatch]))
                    {   /* A byte differs. */
                        break;
                    }

                    if (iScan >= iStrEnd)
                    {   /* MAX_MATCH reached. */
                        break;
                    }
                }

                /* The length found; the scan back to the string's start. */
                iLen  = ZDEF_MAX_MATCH - (iStrEnd - iScan);
                iScan = iStrEnd - ZDEF_MAX_MATCH;

                if (iLen > iBestLen)
                {   /* Longer: kept, and the search stops if it is long enough. */
                    stateIo.ZDEFS_iMatchStart = iCurMatch;
                    iBestLen = iLen;
                    if (iLen >= iNiceMatch)
                    {   /* Good enough. */
                        break;
                    }

                    /* Not yet: the new best's last two bytes to test against. */
                    bScanEnd1 = arrWindow[iScan + iBestLen - 1];
                    bScanEnd  = arrWindow[iScan + iBestLen];
                }
            }
            while (((iCurMatch = arrPrev[iCurMatch & iWMask]) > iLimit) && (--iChainLength != 0));

            if (iBestLen <= stateIo.ZDEFS_iLookahead)
            {   /* Within the input. */
                return(iBestLen);
            }

            /* Cut to the input's end. */
            return(stateIo.ZDEFS_iLookahead);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_TallyLit:                                                     */
        /*                                                                    */
        /* _tr_tally_lit: a literal into the symbol buffer (distance 0) and   */
        /* its frequency counted.                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iC      : the byte.                                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the block is full and must be flushed.        */
        /*--------------------------------------------------------------------*/

        private static bool Zdef_TallyLit(ZDEF_clsState stateIo, int iC)
        {
            int iAt;

            /* Two distance bytes of 0, then the byte. */
            iAt = stateIo.ZDEFS_iSymBuf + stateIo.ZDEFS_iSymNext;
            stateIo.ZDEFS_arrPending[iAt]     = 0;
            stateIo.ZDEFS_arrPending[iAt + 1] = 0;
            stateIo.ZDEFS_arrPending[iAt + 2] = (byte)iC;
            stateIo.ZDEFS_iSymNext = stateIo.ZDEFS_iSymNext + 3;
            stateIo.ZDEFS_arrDynLtreeFc[iC]++;

            /* Full at the end mark. */
            return(stateIo.ZDEFS_iSymNext == stateIo.ZDEFS_iSymEnd);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_TallyDist:                                                    */
        /*                                                                    */
        /* _tr_tally_dist: a match into the symbol buffer and its length and  */
        /* distance codes' frequencies counted.                               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo   : the record.                                        */
        /*     iDistance : the match's distance.                              */
        /*     iLength   : its length - MIN_MATCH.                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the block is full and must be flushed.        */
        /*--------------------------------------------------------------------*/

        private static bool Zdef_TallyDist(ZDEF_clsState stateIo, int iDistance, int iLength)
        {
            int iAt;
            int iLen;
            int iDist;

            /* As zlib narrows them: the length a byte, the distance 16 bits. */
            iLen  = iLength & 0xFF;
            iDist = iDistance & 0xFFFF;

            /* The distance low byte first, then its high byte, then the length. */
            iAt = stateIo.ZDEFS_iSymBuf + stateIo.ZDEFS_iSymNext;
            stateIo.ZDEFS_arrPending[iAt]     = (byte)iDist;
            stateIo.ZDEFS_arrPending[iAt + 1] = (byte)(iDist >> 8);
            stateIo.ZDEFS_arrPending[iAt + 2] = (byte)iLen;
            stateIo.ZDEFS_iSymNext = stateIo.ZDEFS_iSymNext + 3;

            /* The codes counted, the distance taken less one as d_code wants. */
            iDist--;
            stateIo.ZDEFS_arrDynLtreeFc[ZDEF_arrLengthCode[iLen] + ZDEF_LITERALS + 1]++;
            stateIo.ZDEFS_arrDynDtreeFc[Zdef_DCode(iDist)]++;

            /* Full at the end mark. */
            return(stateIo.ZDEFS_iSymNext == stateIo.ZDEFS_iSymEnd);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_DCode:                                                        */
        /*                                                                    */
        /* d_code: a distance - 1 to its distance code.                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iDist : the distance - 1.                                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the code.                                                */
        /*--------------------------------------------------------------------*/

        private static int Zdef_DCode(int iDist)
        {
            if (iDist < 256)
            {   /* Short distances map directly. */
                return(ZDEF_arrDistCode[iDist]);
            }

            /* Long ones by their top bits. */
            return(ZDEF_arrDistCode[256 + (iDist >> 7)]);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_FlushBlockOnly:                                               */
        /*                                                                    */
        /* FLUSH_BLOCK_ONLY: the block from ZDEFS_lBlockStart to the current  */
        /* string written (the window's bytes passed for a stored block when  */
        /* the block still starts inside the window), then pending output     */
        /* handed out.                                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     bLast   : true for the stream's last block.                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the block is written and flushed as far as room allows. */
        /*--------------------------------------------------------------------*/

        private static void Zdef_FlushBlockOnly(ZDEF_clsState stateIo, bool bLast)
        {
            int iBuf;

            /* The block's bytes, when still in the window (else none). */
            iBuf = -1;
            if (stateIo.ZDEFS_lBlockStart >= 0)
            {   /* Still in the window. */
                iBuf = (int)stateIo.ZDEFS_lBlockStart;
            }

            /* Written, the next block begun, the output moved. */
            Zdef_TrFlushBlock(stateIo, iBuf, (ulong)((long)stateIo.ZDEFS_iStrStart - stateIo.ZDEFS_lBlockStart), bLast);
            stateIo.ZDEFS_lBlockStart = stateIo.ZDEFS_iStrStart;
            Zdef_FlushPending(stateIo);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_SetInsert:                                                    */
        /*                                                                    */
        /* The bytes at the window's end left uninserted when a compressor    */
        /* stops: the current position, at most MIN_MATCH - 1.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : ZDEFS_iInsert is set.                                   */
        /*--------------------------------------------------------------------*/

        private static void Zdef_SetInsert(ZDEF_clsState stateIo)
        {
            if (stateIo.ZDEFS_iStrStart < ZDEF_MIN_MATCH - 1)
            {   /* Near the start: that many. */
                stateIo.ZDEFS_iInsert = stateIo.ZDEFS_iStrStart;
            }
            else
            {   /* Otherwise MIN_MATCH - 1. */
                stateIo.ZDEFS_iInsert = ZDEF_MIN_MATCH - 1;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_DeflateFast:                                                  */
        /*                                                                    */
        /* deflate_fast: compression with no lazy matching -- each string is  */
        /* matched at once and, for short matches, every string it covers is  */
        /* inserted in the hash (the levels 1 to 3).                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iFlush  : none or finish.                                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the block state (need more, finish started / done).      */
        /*--------------------------------------------------------------------*/

        private static int Zdef_DeflateFast(ZDEF_clsState stateIo, int iFlush)
        {
            byte[] arrWindow;
            int    iHashHead;
            bool   bFlush;

            /* The window, in a local. */
            arrWindow = stateIo.ZDEFS_arrWindow;

            while (true)
            {   /* One literal or match per iteration. */

                if (stateIo.ZDEFS_iLookahead < ZDEF_MIN_LOOKAHEAD)
                {   /* Enough lookahead for a match and the string after it,   */
                    /* except at the input's end.                              */
                    Zdef_FillWindow(stateIo);
                    if ((stateIo.ZDEFS_iLookahead < ZDEF_MIN_LOOKAHEAD) && (iFlush == ZDEF_NO_FLUSH))
                    {   /* More input is needed. */
                        return(ZDEF_NEED_MORE);
                    }

                    if (stateIo.ZDEFS_iLookahead == 0)
                    {   /* Nothing left: the block is flushed below. */
                        break;
                    }
                }

                /* The current string into the hash, its chain's head kept. */
                iHashHead = 0;
                if (stateIo.ZDEFS_iLookahead >= ZDEF_MIN_MATCH)
                {   /* Three bytes to hash. */
                    iHashHead = Zdef_InsertString(stateIo, stateIo.ZDEFS_iStrStart);
                }

                if ((iHashHead != 0) && (stateIo.ZDEFS_iStrStart - iHashHead <= stateIo.ZDEFS_iWSize - ZDEF_MIN_LOOKAHEAD))
                {   /* An earlier string within reach: the longest match. */
                    stateIo.ZDEFS_iMatchLength = Zdef_LongestMatch(stateIo, iHashHead);
                }

                if (stateIo.ZDEFS_iMatchLength >= ZDEF_MIN_MATCH)
                {   /* A match: tallied, and the lookahead moved past it. */
                    bFlush = Zdef_TallyDist(stateIo, stateIo.ZDEFS_iStrStart - stateIo.ZDEFS_iMatchStart,
                                            stateIo.ZDEFS_iMatchLength - ZDEF_MIN_MATCH);
                    stateIo.ZDEFS_iLookahead = stateIo.ZDEFS_iLookahead - stateIo.ZDEFS_iMatchLength;

                    if ((stateIo.ZDEFS_iMatchLength <= stateIo.ZDEFS_iMaxLazyMatch) &&
                        (stateIo.ZDEFS_iLookahead >= ZDEF_MIN_MATCH))
                    {   /* A short match: each string it covers is inserted (the   */
                        /* first already is).                                      */
                        stateIo.ZDEFS_iMatchLength--;
                        do
                        {   /* One covered string per iteration. */
                            stateIo.ZDEFS_iStrStart++;
                            Zdef_InsertString(stateIo, stateIo.ZDEFS_iStrStart);
                        }
                        while (--stateIo.ZDEFS_iMatchLength != 0);

                        /* Past the match's last string. */
                        stateIo.ZDEFS_iStrStart++;
                    }
                    else
                    {   /* A long match: skipped over, the hash started afresh    */
                        /* (garbage when fewer than three bytes remain -- it is   */
                        /* recomputed before use).                                */
                        stateIo.ZDEFS_iStrStart    = stateIo.ZDEFS_iStrStart + stateIo.ZDEFS_iMatchLength;
                        stateIo.ZDEFS_iMatchLength = 0;
                        stateIo.ZDEFS_iInsH = arrWindow[stateIo.ZDEFS_iStrStart];
                        Zdef_UpdateHash(stateIo, arrWindow[stateIo.ZDEFS_iStrStart + 1]);
                    }
                }
                else
                {   /* No match: one literal. */
                    bFlush = Zdef_TallyLit(stateIo, arrWindow[stateIo.ZDEFS_iStrStart]);
                    stateIo.ZDEFS_iLookahead--;
                    stateIo.ZDEFS_iStrStart++;
                }

                if (bFlush)
                {   /* The block is full: written, leaving if the room ran out. */
                    Zdef_FlushBlockOnly(stateIo, false);
                    if (stateIo.ZDEFS_iOutAvail == 0)
                    {   /* Come back with more room. */
                        return(ZDEF_NEED_MORE);
                    }
                }
            }

            /* The input is used up: the bytes left uninserted counted, and   */
            /* at a finish the last block written.                            */
            Zdef_SetInsert(stateIo);
            if (iFlush == ZDEF_FINISH)
            {   /* The last block. */
                Zdef_FlushBlockOnly(stateIo, true);
                if (stateIo.ZDEFS_iOutAvail == 0)
                {   /* Room ran out: finish begun. */
                    return(ZDEF_FINISH_STARTED);
                }

                /* The last block is out: finished. */
                return(ZDEF_FINISH_DONE);
            }

            if (stateIo.ZDEFS_iSymNext != 0)
            {   /* Symbols waiting: a block. */
                Zdef_FlushBlockOnly(stateIo, false);
                if (stateIo.ZDEFS_iOutAvail == 0)
                {   /* Room ran out. */
                    return(ZDEF_NEED_MORE);
                }
            }

            /* A block flush done (only reachable with flushes not offered here). */
            return(ZDEF_BLOCK_DONE);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_DeflateSlow:                                                  */
        /*                                                                    */
        /* deflate_slow: compression with lazy matching -- a match is taken   */
        /* only if the next position offers none longer (the levels 4 to 9).  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iFlush  : none or finish.                                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the block state.                                         */
        /*--------------------------------------------------------------------*/

        private static int Zdef_DeflateSlow(ZDEF_clsState stateIo, int iFlush)
        {
            byte[] arrWindow;
            int    iHashHead;
            int    iMaxInsert;
            bool   bFlush;

            /* The window, in a local. */
            arrWindow = stateIo.ZDEFS_arrWindow;

            while (true)
            {   /* One step of the lazy decision per iteration. */

                if (stateIo.ZDEFS_iLookahead < ZDEF_MIN_LOOKAHEAD)
                {   /* Enough lookahead, except at the input's end. */
                    Zdef_FillWindow(stateIo);
                    if ((stateIo.ZDEFS_iLookahead < ZDEF_MIN_LOOKAHEAD) && (iFlush == ZDEF_NO_FLUSH))
                    {   /* More input is needed. */
                        return(ZDEF_NEED_MORE);
                    }

                    if (stateIo.ZDEFS_iLookahead == 0)
                    {   /* Nothing left. */
                        break;
                    }
                }

                /* The current string into the hash. */
                iHashHead = 0;
                if (stateIo.ZDEFS_iLookahead >= ZDEF_MIN_MATCH)
                {   /* Three bytes to hash. */
                    iHashHead = Zdef_InsertString(stateIo, stateIo.ZDEFS_iStrStart);
                }

                /* The previous step's match kept; this position's searched. */
                stateIo.ZDEFS_iPrevLength  = stateIo.ZDEFS_iMatchLength;
                stateIo.ZDEFS_iPrevMatch   = stateIo.ZDEFS_iMatchStart;
                stateIo.ZDEFS_iMatchLength = ZDEF_MIN_MATCH - 1;

                if ((iHashHead != 0) && (stateIo.ZDEFS_iPrevLength < stateIo.ZDEFS_iMaxLazyMatch) &&
                    (stateIo.ZDEFS_iStrStart - iHashHead <= stateIo.ZDEFS_iWSize - ZDEF_MIN_LOOKAHEAD))
                {   /* A string within reach and the last match short enough to   */
                    /* be worth bettering: the longest match.                     */
                    stateIo.ZDEFS_iMatchLength = Zdef_LongestMatch(stateIo, iHashHead);

                    if ((stateIo.ZDEFS_iMatchLength <= 5) && (stateIo.ZDEFS_iMatchLength == ZDEF_MIN_MATCH) &&
                        (stateIo.ZDEFS_iStrStart - stateIo.ZDEFS_iMatchStart > ZDEF_TOO_FAR))
                    {   /* A length-3 match too far away costs more than literals. */
                        stateIo.ZDEFS_iMatchLength = ZDEF_MIN_MATCH - 1;
                    }
                }

                if ((stateIo.ZDEFS_iPrevLength >= ZDEF_MIN_MATCH) && (stateIo.ZDEFS_iMatchLength <= stateIo.ZDEFS_iPrevLength))
                {   /* The previous match is no worse: it is taken, and every   */
                    /* string up to its end inserted (the last two only with    */
                    /* enough lookahead).                                       */
                    iMaxInsert = stateIo.ZDEFS_iStrStart + stateIo.ZDEFS_iLookahead - ZDEF_MIN_MATCH;
                    bFlush = Zdef_TallyDist(stateIo, stateIo.ZDEFS_iStrStart - 1 - stateIo.ZDEFS_iPrevMatch,
                                            stateIo.ZDEFS_iPrevLength - ZDEF_MIN_MATCH);
                    stateIo.ZDEFS_iLookahead  = stateIo.ZDEFS_iLookahead - (stateIo.ZDEFS_iPrevLength - 1);
                    stateIo.ZDEFS_iPrevLength = stateIo.ZDEFS_iPrevLength - 2;
                    do
                    {   /* One covered string per iteration. */
                        if (++stateIo.ZDEFS_iStrStart <= iMaxInsert)
                        {   /* Within the insert limit. */
                            Zdef_InsertString(stateIo, stateIo.ZDEFS_iStrStart);
                        }
                    }
                    while (--stateIo.ZDEFS_iPrevLength != 0);

                    /* No byte waits now; the next string starts after the match. */
                    stateIo.ZDEFS_bMatchAvailable = false;
                    stateIo.ZDEFS_iMatchLength    = ZDEF_MIN_MATCH - 1;
                    stateIo.ZDEFS_iStrStart++;

                    if (bFlush)
                    {   /* The block is full: written, leaving if the room ran out. */
                        Zdef_FlushBlockOnly(stateIo, false);
                        if (stateIo.ZDEFS_iOutAvail == 0)
                        {   /* Come back with more room. */
                            return(ZDEF_NEED_MORE);
                        }
                    }
                }
                else if (stateIo.ZDEFS_bMatchAvailable)
                {   /* No previous match, or this one is longer: the previous   */
                    /* byte goes out as a literal.                              */
                    bFlush = Zdef_TallyLit(stateIo, arrWindow[stateIo.ZDEFS_iStrStart - 1]);
                    if (bFlush)
                    {   /* The block is full: written. */
                        Zdef_FlushBlockOnly(stateIo, false);
                    }

                    /* One position on, leaving if the room ran out. */
                    stateIo.ZDEFS_iStrStart++;
                    stateIo.ZDEFS_iLookahead--;
                    if (stateIo.ZDEFS_iOutAvail == 0)
                    {   /* The room ran out. */
                        return(ZDEF_NEED_MORE);
                    }
                }
                else
                {   /* Nothing to compare with yet: decide at the next step. */
                    stateIo.ZDEFS_bMatchAvailable = true;
                    stateIo.ZDEFS_iStrStart++;
                    stateIo.ZDEFS_iLookahead--;
                }
            }

            /* The input is used up: a waiting byte goes out as a literal. */
            if (stateIo.ZDEFS_bMatchAvailable)
            {   /* One byte waits. */
                Zdef_TallyLit(stateIo, arrWindow[stateIo.ZDEFS_iStrStart - 1]);
                stateIo.ZDEFS_bMatchAvailable = false;
            }

            /* The bytes left uninserted counted, and at a finish the last   */
            /* block written.                                                */
            Zdef_SetInsert(stateIo);
            if (iFlush == ZDEF_FINISH)
            {   /* The last block. */
                Zdef_FlushBlockOnly(stateIo, true);
                if (stateIo.ZDEFS_iOutAvail == 0)
                {   /* Room ran out: finish begun. */
                    return(ZDEF_FINISH_STARTED);
                }

                /* The last block is out: finished. */
                return(ZDEF_FINISH_DONE);
            }

            if (stateIo.ZDEFS_iSymNext != 0)
            {   /* Symbols waiting: a block. */
                Zdef_FlushBlockOnly(stateIo, false);
                if (stateIo.ZDEFS_iOutAvail == 0)
                {   /* Room ran out. */
                    return(ZDEF_NEED_MORE);
                }
            }

            /* A block flush done (only reachable with flushes not offered here). */
            return(ZDEF_BLOCK_DONE);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_PutByte:                                                      */
        /*                                                                    */
        /* put_byte: one byte onto the pending output.                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iC      : the byte.                                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the byte is pending.                                    */
        /*--------------------------------------------------------------------*/

        private static void Zdef_PutByte(ZDEF_clsState stateIo, int iC)
        {
            /* At the pending count, which then moves on. */
            stateIo.ZDEFS_arrPending[stateIo.ZDEFS_iPending] = (byte)iC;
            stateIo.ZDEFS_iPending++;
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_PutShort:                                                     */
        /*                                                                    */
        /* put_short: sixteen bits onto the pending output, low byte first.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iW      : the value.                                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : two bytes are pending.                                  */
        /*--------------------------------------------------------------------*/

        private static void Zdef_PutShort(ZDEF_clsState stateIo, int iW)
        {
            /* Low byte, then high byte. */
            Zdef_PutByte(stateIo, iW & 0xFF);
            Zdef_PutByte(stateIo, (iW >> 8) & 0xFF);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_SendBits:                                                     */
        /*                                                                    */
        /* send_bits: a value of iLength bits (at most 16) into the bit       */
        /* buffer, sixteen bits written out whenever it would overflow.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     iValue  : the bits.                                            */
        /*     iLength : how many.                                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the bits are buffered or written.                       */
        /*--------------------------------------------------------------------*/

        private static void Zdef_SendBits(ZDEF_clsState stateIo, int iValue, int iLength)
        {
            int iVal;

            /* The value as zlib's ush cast sees it. */
            iVal = iValue & 0xFFFF;
            if (stateIo.ZDEFS_iBiValid > ZDEF_BUF_SIZE - iLength)
            {   /* Not enough room: the buffer filled from the value, written,   */
                /* and the value's rest kept.                                    */
                stateIo.ZDEFS_iBiBuf = (stateIo.ZDEFS_iBiBuf | (iVal << stateIo.ZDEFS_iBiValid)) & 0xFFFF;
                Zdef_PutShort(stateIo, stateIo.ZDEFS_iBiBuf);
                stateIo.ZDEFS_iBiBuf   = (iVal >> (ZDEF_BUF_SIZE - stateIo.ZDEFS_iBiValid)) & 0xFFFF;
                stateIo.ZDEFS_iBiValid = stateIo.ZDEFS_iBiValid + iLength - ZDEF_BUF_SIZE;
            }
            else
            {   /* Room enough: added above the bits held. */
                stateIo.ZDEFS_iBiBuf   = (stateIo.ZDEFS_iBiBuf | (iVal << stateIo.ZDEFS_iBiValid)) & 0xFFFF;
                stateIo.ZDEFS_iBiValid = stateIo.ZDEFS_iBiValid + iLength;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_BiFlush:                                                      */
        /*                                                                    */
        /* bi_flush: whole bytes out of the bit buffer, at most seven bits    */
        /* left in it.                                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the bytes are pending.                                  */
        /*--------------------------------------------------------------------*/

        private static void Zdef_BiFlush(ZDEF_clsState stateIo)
        {
            if (stateIo.ZDEFS_iBiValid == 16)
            {   /* Full: both bytes. */
                Zdef_PutShort(stateIo, stateIo.ZDEFS_iBiBuf);
                stateIo.ZDEFS_iBiBuf   = 0;
                stateIo.ZDEFS_iBiValid = 0;
            }
            else if (stateIo.ZDEFS_iBiValid >= 8)
            {   /* A whole byte. */
                Zdef_PutByte(stateIo, stateIo.ZDEFS_iBiBuf & 0xFF);
                stateIo.ZDEFS_iBiBuf   = stateIo.ZDEFS_iBiBuf >> 8;
                stateIo.ZDEFS_iBiValid = stateIo.ZDEFS_iBiValid - 8;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_BiWindup:                                                     */
        /*                                                                    */
        /* bi_windup: everything in the bit buffer out, the output then on a  */
        /* byte boundary.                                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the buffer is empty.                                    */
        /*--------------------------------------------------------------------*/

        private static void Zdef_BiWindup(ZDEF_clsState stateIo)
        {
            if (stateIo.ZDEFS_iBiValid > 8)
            {   /* More than a byte: both. */
                Zdef_PutShort(stateIo, stateIo.ZDEFS_iBiBuf);
            }
            else if (stateIo.ZDEFS_iBiValid > 0)
            {   /* Up to a byte: one. */
                Zdef_PutByte(stateIo, stateIo.ZDEFS_iBiBuf & 0xFF);
            }

            /* The buffer empty again. */
            stateIo.ZDEFS_iBiBuf   = 0;
            stateIo.ZDEFS_iBiValid = 0;
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_BiReverse:                                                    */
        /*                                                                    */
        /* bi_reverse: the first iLen bits of a code, reversed (deflate sends */
        /* Huffman codes most significant bit first into an LSB-first         */
        /* stream).                                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iCode : the code.                                              */
        /*     iLen  : its length, 1 to 15.                                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the reversed bits.                                       */
        /*--------------------------------------------------------------------*/

        private static int Zdef_BiReverse(int iCode, int iLen)
        {
            int iRes;

            /* One bit per pass, shifted across. */
            iRes = 0;
            do
            {   /* One bit per iteration. */
                iRes  = iRes | (iCode & 1);
                iCode = iCode >> 1;
                iRes  = iRes << 1;
            }
            while (--iLen > 0);

            /* The last shift undone. */
            return(iRes >> 1);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_TrInit:                                                       */
        /*                                                                    */
        /* _tr_init: the three trees' descriptions pointed at their arrays    */
        /* and static data, the bit buffer emptied, the first block begun.    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record (its tree arrays made).                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the trees are ready.                                    */
        /*--------------------------------------------------------------------*/

        private static void Zdef_TrInit(ZDEF_clsState stateIo)
        {
            /* The literal / length tree: static_l_desc. */
            stateIo.ZDEFS_descL.ZDEFT_arrFc        = stateIo.ZDEFS_arrDynLtreeFc;
            stateIo.ZDEFS_descL.ZDEFT_arrDl        = stateIo.ZDEFS_arrDynLtreeDl;
            stateIo.ZDEFS_descL.ZDEFT_arrStaticLen = ZDEF_arrStaticLtreeLen;
            stateIo.ZDEFS_descL.ZDEFT_aiExtraBits  = ZDEF_aiExtraLBits;
            stateIo.ZDEFS_descL.ZDEFT_iExtraBase   = ZDEF_LITERALS + 1;
            stateIo.ZDEFS_descL.ZDEFT_iElems       = ZDEF_L_CODES;
            stateIo.ZDEFS_descL.ZDEFT_iMaxLength   = ZDEF_MAX_BITS;

            /* The distance tree: static_d_desc. */
            stateIo.ZDEFS_descD.ZDEFT_arrFc        = stateIo.ZDEFS_arrDynDtreeFc;
            stateIo.ZDEFS_descD.ZDEFT_arrDl        = stateIo.ZDEFS_arrDynDtreeDl;
            stateIo.ZDEFS_descD.ZDEFT_arrStaticLen = ZDEF_arrStaticDtreeLen;
            stateIo.ZDEFS_descD.ZDEFT_aiExtraBits  = ZDEF_aiExtraDBits;
            stateIo.ZDEFS_descD.ZDEFT_iExtraBase   = 0;
            stateIo.ZDEFS_descD.ZDEFT_iElems       = ZDEF_D_CODES;
            stateIo.ZDEFS_descD.ZDEFT_iMaxLength   = ZDEF_MAX_BITS;

            /* The bit-length tree: static_bl_desc, no static tree. */
            stateIo.ZDEFS_descBl.ZDEFT_arrFc        = stateIo.ZDEFS_arrBlTreeFc;
            stateIo.ZDEFS_descBl.ZDEFT_arrDl        = stateIo.ZDEFS_arrBlTreeDl;
            stateIo.ZDEFS_descBl.ZDEFT_arrStaticLen = null;
            stateIo.ZDEFS_descBl.ZDEFT_aiExtraBits  = ZDEF_aiExtraBlBits;
            stateIo.ZDEFS_descBl.ZDEFT_iExtraBase   = 0;
            stateIo.ZDEFS_descBl.ZDEFT_iElems       = ZDEF_BL_CODES;
            stateIo.ZDEFS_descBl.ZDEFT_iMaxLength   = ZDEF_MAX_BL_BITS;

            /* An empty bit buffer and a first block. */
            stateIo.ZDEFS_iBiBuf   = 0;
            stateIo.ZDEFS_iBiValid = 0;
            Zdef_InitBlock(stateIo);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_InitBlock:                                                    */
        /*                                                                    */
        /* init_block: every frequency cleared (the end-of-block code's set   */
        /* to 1), the lengths and the symbol buffer reset.                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : a new block is begun.                                   */
        /*--------------------------------------------------------------------*/

        private static void Zdef_InitBlock(ZDEF_clsState stateIo)
        {
            /* The frequencies of the codes each tree uses. */
            Array.Clear(stateIo.ZDEFS_arrDynLtreeFc, 0, ZDEF_L_CODES);
            Array.Clear(stateIo.ZDEFS_arrDynDtreeFc, 0, ZDEF_D_CODES);
            Array.Clear(stateIo.ZDEFS_arrBlTreeFc, 0, ZDEF_BL_CODES);

            /* Every block ends with END_BLOCK; nothing tallied yet. */
            stateIo.ZDEFS_arrDynLtreeFc[ZDEF_END_BLOCK] = 1;
            stateIo.ZDEFS_ulOptLen    = 0;
            stateIo.ZDEFS_ulStaticLen = 0;
            stateIo.ZDEFS_iSymNext    = 0;
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_Smaller:                                                      */
        /*                                                                    */
        /* smaller: whether node n sorts before node m -- by frequency, the   */
        /* depth breaking ties (which minimises the worst-case length).       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrFc    : the tree's frequencies.                             */
        /*     iN       : one node.                                           */
        /*     iM       : the other.                                          */
        /*     arrDepth : the subtree depths.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when n comes first.                                */
        /*--------------------------------------------------------------------*/

        private static bool Zdef_Smaller(ushort[] arrFc, int iN, int iM, byte[] arrDepth)
        {
            if (arrFc[iN] < arrFc[iM])
            {   /* Less frequent. */
                return(true);
            }

            /* Equally frequent and no deeper. */
            return((arrFc[iN] == arrFc[iM]) && (arrDepth[iN] <= arrDepth[iM]));
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_PqDownHeap:                                                   */
        /*                                                                    */
        /* pqdownheap: the heap property restored from node k down, a node    */
        /* exchanged with the smaller of its sons until each father is the    */
        /* smaller.                                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record (its heap).                               */
        /*     arrFc   : the tree's frequencies.                              */
        /*     iK      : the node to sift down.                               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the heap is ordered again.                              */
        /*--------------------------------------------------------------------*/

        private static void Zdef_PqDownHeap(ZDEF_clsState stateIo, ushort[] arrFc, int iK)
        {
            int[]  aiHeap;
            byte[] arrDepth;
            int    iV;
            int    iJ;

            /* The heap and the depths in locals; the node to sift down, v,   */
            /* and its left son.                                              */
            aiHeap   = stateIo.ZDEFS_aiHeap;
            arrDepth = stateIo.ZDEFS_arrDepth;
            iV = aiHeap[iK];
            iJ = iK << 1;
            while (iJ <= stateIo.ZDEFS_iHeapLen)
            {   /* One level down per iteration. */
                if ((iJ < stateIo.ZDEFS_iHeapLen) && Zdef_Smaller(arrFc, aiHeap[iJ + 1], aiHeap[iJ], arrDepth))
                {   /* The right son is the smaller. */
                    iJ++;
                }

                if (Zdef_Smaller(arrFc, iV, aiHeap[iJ], arrDepth))
                {   /* v is smaller than both sons: its place. */
                    break;
                }

                /* The smaller son up, and on down from there. */
                aiHeap[iK] = aiHeap[iJ];
                iK = iJ;
                iJ = iJ << 1;
            }

            /* v in its place. */
            aiHeap[iK] = iV;
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_GenBitLen:                                                    */
        /*                                                                    */
        /* gen_bitlen: the optimal bit length of every leaf from its depth in */
        /* the tree, overlong lengths pushed back to the limit (the bit       */
        /* counts rebalanced, the lengths then reassigned by frequency), and  */
        /* the block's dynamic and static bit lengths added up.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     descIn  : the tree, built by Zdef_BuildTree.                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the lengths, the bit counts and the totals are set.     */
        /*--------------------------------------------------------------------*/

        private static void Zdef_GenBitLen(ZDEF_clsState stateIo, ZDEF_clsTreeDesc descIn)
        {
            ushort[] arrFc;
            ushort[] arrDl;
            ushort[] arrStaticLen;
            ushort[] arrBlCount;
            int[]    aiHeap;
            int[]    aiExtra;
            int      iMaxCode;
            int      iBase;
            int      iMaxLength;
            int      iH;
            int      iN;
            int      iM;
            int      iBits;
            int      iXBits;
            int      iF;
            int      iOverflow;

            /* The tree's description and the record's arrays, in locals;   */
            /* no overflow yet.                                             */
            arrFc        = descIn.ZDEFT_arrFc;
            arrDl        = descIn.ZDEFT_arrDl;
            arrStaticLen = descIn.ZDEFT_arrStaticLen;
            aiExtra      = descIn.ZDEFT_aiExtraBits;
            iMaxCode     = descIn.ZDEFT_iMaxCode;
            iBase        = descIn.ZDEFT_iExtraBase;
            iMaxLength   = descIn.ZDEFT_iMaxLength;
            arrBlCount   = stateIo.ZDEFS_arrBlCount;
            aiHeap       = stateIo.ZDEFS_aiHeap;
            iOverflow    = 0;

            /* No lengths counted yet. */
            Array.Clear(arrBlCount, 0, ZDEF_MAX_BITS + 1);

            /* First pass: each node one deeper than its father (the root 0),   */
            /* capped at the limit with the overflow counted.                   */
            arrDl[aiHeap[stateIo.ZDEFS_iHeapMax]] = 0;
            for (iH = stateIo.ZDEFS_iHeapMax + 1; iH < ZDEF_HEAP_SIZE; iH++)
            {   /* One node per iteration, most frequent first. */
                iN = aiHeap[iH];
                iBits = arrDl[arrDl[iN]] + 1;
                if (iBits > iMaxLength)
                {   /* Too long: capped, counted. */
                    iBits = iMaxLength;
                    iOverflow++;
                }

                /* The node's length set. */
                arrDl[iN] = (ushort)iBits;

                if (iN > iMaxCode)
                {   /* An internal node: no code. */
                    continue;
                }

                /* A leaf: its length counted and its bits added to the totals. */
                arrBlCount[iBits]++;
                iXBits = 0;
                if (iN >= iBase)
                {   /* A code with extra bits. */
                    iXBits = aiExtra[iN - iBase];
                }

                /* The leaf's bits, times its frequency, into both totals. */
                iF = arrFc[iN];
                stateIo.ZDEFS_ulOptLen = unchecked(stateIo.ZDEFS_ulOptLen + (ulong)iF * (ulong)(iBits + iXBits));
                if (arrStaticLen != null)
                {   /* A tree with a static twin: its length too. */
                    stateIo.ZDEFS_ulStaticLen = unchecked(stateIo.ZDEFS_ulStaticLen +
                                                          (ulong)iF * (ulong)(arrStaticLen[iN] + iXBits));
                }
            }

            if (iOverflow == 0)
            {   /* Nothing overlong. */
                return;
            }

            /* Overlong codes: a leaf moved down for each pair, until none is over. */
            do
            {   /* One rebalance per iteration. */
                iBits = iMaxLength - 1;
                while (arrBlCount[iBits] == 0)
                {   /* The first length that could grow. */
                    iBits--;
                }

                /* A leaf moved down from there (two at the next length,   */
                /* one fewer at the limit): the overflow down by two.      */
                arrBlCount[iBits]--;
                arrBlCount[iBits + 1] = (ushort)(arrBlCount[iBits + 1] + 2);
                arrBlCount[iMaxLength]--;
                iOverflow = iOverflow - 2;
            }
            while (iOverflow > 0);

            /* Every length reassigned from the counts, least frequent leaves   */
            /* longest; iH starts at HEAP_SIZE.                                 */
            for (iBits = iMaxLength; iBits != 0; iBits--)
            {   /* One length per iteration. */
                iN = arrBlCount[iBits];
                while (iN != 0)
                {   /* One leaf per iteration. */
                    iM = aiHeap[--iH];
                    if (iM > iMaxCode)
                    {   /* An internal node. */
                        continue;
                    }

                    if (arrDl[iM] != iBits)
                    {   /* Its length changes: the total with it. */
                        stateIo.ZDEFS_ulOptLen = unchecked(stateIo.ZDEFS_ulOptLen +
                                                           ((ulong)iBits - arrDl[iM]) * arrFc[iM]);
                        arrDl[iM] = (ushort)iBits;
                    }

                    /* One leaf of this length placed. */
                    iN--;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_GenCodes:                                                     */
        /*                                                                    */
        /* gen_codes: each code with a length given its canonical value,      */
        /* bit-reversed, from the counts of each length.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : the record (its next-code array).                   */
        /*     arrFc    : where the codes go (the freq / code words).         */
        /*     arrDl    : the lengths.                                        */
        /*     iMaxCode : the largest code to assign.                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the codes are set.                                      */
        /*--------------------------------------------------------------------*/

        private static void Zdef_GenCodes(ZDEF_clsState stateIo, ushort[] arrFc, ushort[] arrDl, int iMaxCode)
        {
            ushort[] arrNextCode;
            ushort[] arrBlCount;
            int      iCode;
            int      iBits;
            int      iLen;
            int      n;

            /* The next-code and count arrays, in locals. */
            arrNextCode = stateIo.ZDEFS_arrNextCode;
            arrBlCount  = stateIo.ZDEFS_arrBlCount;

            /* The first code of each length. */
            iCode = 0;
            for (iBits = 1; iBits <= ZDEF_MAX_BITS; iBits++)
            {   /* One length per iteration. */
                iCode = (iCode + arrBlCount[iBits - 1]) << 1;
                arrNextCode[iBits] = (ushort)iCode;
            }

            /* Each code in turn, reversed. */
            for (n = 0; n <= iMaxCode; n++)
            {   /* One code per iteration. */
                iLen = arrDl[n];
                if (iLen == 0)
                {   /* Unused. */
                    continue;
                }

                /* Its code: its length's next, reversed; that next moves on. */
                arrFc[n] = (ushort)Zdef_BiReverse(arrNextCode[iLen], iLen);
                arrNextCode[iLen]++;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_BuildTree:                                                    */
        /*                                                                    */
        /* build_tree: one Huffman tree -- the used codes heaped (two forced  */
        /* when fewer are used, as the format needs), the two least frequent  */
        /* combined until one remains, then the lengths and the codes.        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*     descIo  : the tree; ZDEFT_iMaxCode is set.                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : lengths and codes are set, the totals updated.          */
        /*--------------------------------------------------------------------*/

        private static void Zdef_BuildTree(ZDEF_clsState stateIo, ZDEF_clsTreeDesc descIo)
        {
            ushort[] arrFc;
            ushort[] arrDl;
            ushort[] arrStaticLen;
            int[]    aiHeap;
            byte[]   arrDepth;
            int      iElems;
            int      iN;
            int      iM;
            int      iMaxCode;
            int      iNode;

            /* The description and the record's arrays, in locals; no code   */
            /* used yet.                                                     */
            arrFc        = descIo.ZDEFT_arrFc;
            arrDl        = descIo.ZDEFT_arrDl;
            arrStaticLen = descIo.ZDEFT_arrStaticLen;
            iElems       = descIo.ZDEFT_iElems;
            aiHeap       = stateIo.ZDEFS_aiHeap;
            arrDepth     = stateIo.ZDEFS_arrDepth;
            iMaxCode     = -1;

            /* The used codes into the heap; the unused get length 0. */
            stateIo.ZDEFS_iHeapLen = 0;
            stateIo.ZDEFS_iHeapMax = ZDEF_HEAP_SIZE;
            for (iN = 0; iN < iElems; iN++)
            {   /* One code per iteration. */
                if (arrFc[iN] != 0)
                {   /* Used. */
                    stateIo.ZDEFS_iHeapLen++;
                    aiHeap[stateIo.ZDEFS_iHeapLen] = iN;
                    iMaxCode = iN;
                    arrDepth[iN] = 0;
                }
                else
                {   /* Unused. */
                    arrDl[iN] = 0;
                }
            }

            /* At least two codes, as the format needs: 0 or 1 forced in. */
            while (stateIo.ZDEFS_iHeapLen < 2)
            {   /* One forced code per iteration. */
                if (iMaxCode < 2)
                {   /* The next of 0 and 1. */
                    iMaxCode++;
                    iNode = iMaxCode;
                }
                else
                {   /* Code 0. */
                    iNode = 0;
                }

                /* The forced code heaped at frequency 1, its cost taken off. */
                stateIo.ZDEFS_iHeapLen++;
                aiHeap[stateIo.ZDEFS_iHeapLen] = iNode;
                arrFc[iNode] = 1;
                arrDepth[iNode] = 0;
                stateIo.ZDEFS_ulOptLen = unchecked(stateIo.ZDEFS_ulOptLen - 1);
                if (arrStaticLen != null)
                {   /* Its static length taken off too. */
                    stateIo.ZDEFS_ulStaticLen = unchecked(stateIo.ZDEFS_ulStaticLen - arrStaticLen[iNode]);
                }
            }

            /* The largest code in use, for the senders. */
            descIo.ZDEFT_iMaxCode = iMaxCode;

            /* The leaves' sub-heaps established. */
            for (iN = stateIo.ZDEFS_iHeapLen / 2; iN >= 1; iN--)
            {   /* One sub-heap per iteration. */
                Zdef_PqDownHeap(stateIo, arrFc, iN);
            }

            /* The two least frequent combined, repeatedly. */
            iNode = iElems;
            do
            {   /* One new internal node per iteration. */

                /* The least frequent node taken off the heap; the next   */
                /* least frequent read where it rises to.                 */
                iN = aiHeap[ZDEF_SMALLEST];
                aiHeap[ZDEF_SMALLEST] = aiHeap[stateIo.ZDEFS_iHeapLen];
                stateIo.ZDEFS_iHeapLen--;
                Zdef_PqDownHeap(stateIo, arrFc, ZDEF_SMALLEST);
                iM = aiHeap[ZDEF_SMALLEST];

                /* Both kept in frequency order at the heap's top. */
                stateIo.ZDEFS_iHeapMax--;
                aiHeap[stateIo.ZDEFS_iHeapMax] = iN;
                stateIo.ZDEFS_iHeapMax--;
                aiHeap[stateIo.ZDEFS_iHeapMax] = iM;

                /* Their father: the summed frequency, one deeper. */
                arrFc[iNode] = (ushort)(arrFc[iN] + arrFc[iM]);
                if (arrDepth[iN] >= arrDepth[iM])
                {   /* n is the deeper. */
                    arrDepth[iNode] = (byte)(arrDepth[iN] + 1);
                }
                else
                {   /* m is. */
                    arrDepth[iNode] = (byte)(arrDepth[iM] + 1);
                }

                /* Both sons point at their father. */
                arrDl[iN] = (ushort)iNode;
                arrDl[iM] = (ushort)iNode;

                /* The father into the heap. */
                aiHeap[ZDEF_SMALLEST] = iNode;
                iNode++;
                Zdef_PqDownHeap(stateIo, arrFc, ZDEF_SMALLEST);
            }
            while (stateIo.ZDEFS_iHeapLen >= 2);

            /* The root last; then the lengths and the codes. */
            stateIo.ZDEFS_iHeapMax--;
            aiHeap[stateIo.ZDEFS_iHeapMax] = aiHeap[ZDEF_SMALLEST];
            Zdef_GenBitLen(stateIo, descIo);
            Zdef_GenCodes(stateIo, arrFc, arrDl, iMaxCode);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_ScanTree:                                                     */
        /*                                                                    */
        /* scan_tree: a tree's lengths read as runs, counting in the          */
        /* bit-length tree how often each length and repeat code would be     */
        /* sent.                                                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : the record.                                         */
        /*     arrDl    : the tree's lengths (a guard written past iMaxCode). */
        /*     iMaxCode : its largest code.                                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the bit-length frequencies are counted.                 */
        /*--------------------------------------------------------------------*/

        private static void Zdef_ScanTree(ZDEF_clsState stateIo, ushort[] arrDl, int iMaxCode)
        {
            ushort[] arrBlFc;
            int      n;
            int      iPrevLen;
            int      iCurLen;
            int      iNextLen;
            int      iCount;
            int      iMaxCount;
            int      iMinCount;

            /* The bit-length frequencies in a local; the first run's state,   */
            /* its limits by the first length.                                 */
            arrBlFc   = stateIo.ZDEFS_arrBlTreeFc;
            iPrevLen  = -1;
            iNextLen  = arrDl[0];
            iCount    = 0;
            iMaxCount = 7;
            iMinCount = 4;
            if (iNextLen == 0)
            {   /* A zero run allows longer repeats. */
                iMaxCount = 138;
                iMinCount = 3;
            }

            /* A guard ends the last run. */
            arrDl[iMaxCode + 1] = 0xFFFF;

            for (n = 0; n <= iMaxCode; n++)
            {   /* One code per iteration. */
                iCurLen  = iNextLen;
                iNextLen = arrDl[n + 1];
                if ((++iCount < iMaxCount) && (iCurLen == iNextLen))
                {   /* The run goes on. */
                    continue;
                }
                else if (iCount < iMinCount)
                {   /* Too short to repeat: each length sent. */
                    arrBlFc[iCurLen] = (ushort)(arrBlFc[iCurLen] + iCount);
                }
                else if (iCurLen != 0)
                {   /* A non-zero run: the length once (if new), then a repeat. */
                    if (iCurLen != iPrevLen)
                    {   /* A new length. */
                        arrBlFc[iCurLen]++;
                    }

                    /* Then the repeat. */
                    arrBlFc[ZDEF_REP_3_6]++;
                }
                else if (iCount <= 10)
                {   /* A short zero run. */
                    arrBlFc[ZDEF_REPZ_3_10]++;
                }
                else
                {   /* A long zero run. */
                    arrBlFc[ZDEF_REPZ_11_138]++;
                }

                /* The next run's limits by what follows. */
                iCount   = 0;
                iPrevLen = iCurLen;
                if (iNextLen == 0)
                {   /* Zeros next. */
                    iMaxCount = 138;
                    iMinCount = 3;
                }
                else if (iCurLen == iNextLen)
                {   /* The same length next. */
                    iMaxCount = 6;
                    iMinCount = 3;
                }
                else
                {   /* A different length next. */
                    iMaxCount = 7;
                    iMinCount = 4;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_SendTree:                                                     */
        /*                                                                    */
        /* send_tree: a tree's lengths sent as runs through the bit-length    */
        /* tree's codes -- the same walk as Zdef_ScanTree, writing instead of */
        /* counting.                                                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : the record.                                         */
        /*     arrDl    : the tree's lengths (the guard already set).         */
        /*     iMaxCode : its largest code.                                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the lengths are written.                                */
        /*--------------------------------------------------------------------*/

        private static void Zdef_SendTree(ZDEF_clsState stateIo, ushort[] arrDl, int iMaxCode)
        {
            ushort[] arrBlCode;
            ushort[] arrBlLen;
            int      n;
            int      iPrevLen;
            int      iCurLen;
            int      iNextLen;
            int      iCount;
            int      iMaxCount;
            int      iMinCount;

            /* The bit-length codes and lengths in locals; the first run's   */
            /* state, its limits by the first length.                        */
            arrBlCode = stateIo.ZDEFS_arrBlTreeFc;
            arrBlLen  = stateIo.ZDEFS_arrBlTreeDl;
            iPrevLen  = -1;
            iNextLen  = arrDl[0];
            iCount    = 0;
            iMaxCount = 7;
            iMinCount = 4;
            if (iNextLen == 0)
            {   /* A zero run allows longer repeats. */
                iMaxCount = 138;
                iMinCount = 3;
            }

            for (n = 0; n <= iMaxCode; n++)
            {   /* One code per iteration. */
                iCurLen  = iNextLen;
                iNextLen = arrDl[n + 1];
                if ((++iCount < iMaxCount) && (iCurLen == iNextLen))
                {   /* The run goes on. */
                    continue;
                }
                else if (iCount < iMinCount)
                {   /* Too short to repeat: each length sent. */
                    do
                    {   /* One length per iteration. */
                        Zdef_SendBits(stateIo, arrBlCode[iCurLen], arrBlLen[iCurLen]);
                    }
                    while (--iCount != 0);
                }
                else if (iCurLen != 0)
                {   /* A non-zero run: the length once (if new), then a repeat. */
                    if (iCurLen != iPrevLen)
                    {   /* A new length. */
                        Zdef_SendBits(stateIo, arrBlCode[iCurLen], arrBlLen[iCurLen]);
                        iCount--;
                    }

                    /* Then the repeat code and its count. */
                    Zdef_SendBits(stateIo, arrBlCode[ZDEF_REP_3_6], arrBlLen[ZDEF_REP_3_6]);
                    Zdef_SendBits(stateIo, iCount - 3, 2);
                }
                else if (iCount <= 10)
                {   /* A short zero run. */
                    Zdef_SendBits(stateIo, arrBlCode[ZDEF_REPZ_3_10], arrBlLen[ZDEF_REPZ_3_10]);
                    Zdef_SendBits(stateIo, iCount - 3, 3);
                }
                else
                {   /* A long zero run. */
                    Zdef_SendBits(stateIo, arrBlCode[ZDEF_REPZ_11_138], arrBlLen[ZDEF_REPZ_11_138]);
                    Zdef_SendBits(stateIo, iCount - 11, 7);
                }

                /* The next run's limits by what follows. */
                iCount   = 0;
                iPrevLen = iCurLen;
                if (iNextLen == 0)
                {   /* Zeros next. */
                    iMaxCount = 138;
                    iMinCount = 3;
                }
                else if (iCurLen == iNextLen)
                {   /* The same length next. */
                    iMaxCount = 6;
                    iMinCount = 3;
                }
                else
                {   /* A different length next. */
                    iMaxCount = 7;
                    iMinCount = 4;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_BuildBlTree:                                                  */
        /*                                                                    */
        /* build_bl_tree: the bit-length tree built from the two trees' runs, */
        /* and how many of its code lengths must be sent (at least four).     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : the record.                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : the index in the send order of the last length to send.  */
        /*--------------------------------------------------------------------*/

        private static int Zdef_BuildBlTree(ZDEF_clsState stateIo)
        {
            int iMaxBlIndex;

            /* The two trees' runs counted, then the tree built. */
            Zdef_ScanTree(stateIo, stateIo.ZDEFS_arrDynLtreeDl, stateIo.ZDEFS_descL.ZDEFT_iMaxCode);
            Zdef_ScanTree(stateIo, stateIo.ZDEFS_arrDynDtreeDl, stateIo.ZDEFS_descD.ZDEFT_iMaxCode);
            Zdef_BuildTree(stateIo, stateIo.ZDEFS_descBl);

            /* The last non-zero length in send order, no fewer than four sent. */
            for (iMaxBlIndex = ZDEF_BL_CODES - 1; iMaxBlIndex >= 3; iMaxBlIndex--)
            {   /* One send position per iteration, from the end. */
                if (stateIo.ZDEFS_arrBlTreeDl[ZDEF_arrBlOrder[iMaxBlIndex]] != 0)
                {   /* The last one used. */
                    break;
                }
            }

            /* The lengths and the three counts into the dynamic total. */
            stateIo.ZDEFS_ulOptLen = unchecked(stateIo.ZDEFS_ulOptLen + 3 * ((ulong)iMaxBlIndex + 1) + 5 + 5 + 4);

            /* The index. */
            return(iMaxBlIndex);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_SendAllTrees:                                                 */
        /*                                                                    */
        /* send_all_trees: a dynamic block's header -- the three counts, the  */
        /* bit-length code lengths in their order, then both trees.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : the record.                                         */
        /*     iLCodes  : literal / length codes to send (257 or more).       */
        /*     iDCodes  : distance codes (1 or more).                         */
        /*     iBlCodes : bit-length codes (4 or more).                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the header is written.                                  */
        /*--------------------------------------------------------------------*/

        private static void Zdef_SendAllTrees(ZDEF_clsState stateIo, int iLCodes, int iDCodes, int iBlCodes)
        {
            int iRank;

            /* The counts, as the format stores them. */
            Zdef_SendBits(stateIo, iLCodes - 257, 5);
            Zdef_SendBits(stateIo, iDCodes - 1, 5);
            Zdef_SendBits(stateIo, iBlCodes - 4, 4);

            /* The bit-length codes' lengths, three bits each. */
            for (iRank = 0; iRank < iBlCodes; iRank++)
            {   /* One code per iteration. */
                Zdef_SendBits(stateIo, stateIo.ZDEFS_arrBlTreeDl[ZDEF_arrBlOrder[iRank]], 3);
            }

            /* The literal tree, then the distance tree. */
            Zdef_SendTree(stateIo, stateIo.ZDEFS_arrDynLtreeDl, iLCodes - 1);
            Zdef_SendTree(stateIo, stateIo.ZDEFS_arrDynDtreeDl, iDCodes - 1);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_TrStoredBlock:                                                */
        /*                                                                    */
        /* _tr_stored_block: a stored block -- its type, the byte alignment,  */
        /* the length and its complement, then the bytes.                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo    : the record.                                       */
        /*     iBuf       : the bytes' start in the window.                   */
        /*     iStoredLen : how many.                                         */
        /*     bLast      : true for the last block.                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the block is pending.                                   */
        /*--------------------------------------------------------------------*/

        private static void Zdef_TrStoredBlock(ZDEF_clsState stateIo, int iBuf, int iStoredLen, bool bLast)
        {
            int iLast;

            /* The type with its last-block bit, then alignment. */
            iLast = 0;
            if (bLast)
            {   /* The last block. */
                iLast = 1;
            }

            /* Sent, then the output brought to a byte boundary. */
            Zdef_SendBits(stateIo, (ZDEF_STORED_BLOCK << 1) + iLast, 3);
            Zdef_BiWindup(stateIo);

            /* LEN and NLEN, then the bytes themselves. */
            Zdef_PutShort(stateIo, iStoredLen & 0xFFFF);
            Zdef_PutShort(stateIo, (~iStoredLen) & 0xFFFF);
            if (iStoredLen != 0)
            {   /* Bytes to copy. */
                Array.Copy(stateIo.ZDEFS_arrWindow, iBuf, stateIo.ZDEFS_arrPending, stateIo.ZDEFS_iPending, iStoredLen);
            }

            /* The bytes counted as pending. */
            stateIo.ZDEFS_iPending = stateIo.ZDEFS_iPending + iStoredLen;
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_CompressBlock:                                                */
        /*                                                                    */
        /* compress_block: the block's symbols sent through the given trees   */
        /* -- each literal, or each match's length and distance codes with    */
        /* their extra bits -- then the end-of-block code.                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo    : the record.                                       */
        /*     arrLCode   : the literal / length codes.                       */
        /*     arrLLen    : their lengths.                                    */
        /*     arrDCode   : the distance codes.                               */
        /*     arrDLen    : their lengths.                                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the block's data is written.                            */
        /*--------------------------------------------------------------------*/

        private static void Zdef_CompressBlock(ZDEF_clsState stateIo, ushort[] arrLCode, ushort[] arrLLen,
                                               ushort[] arrDCode, ushort[] arrDLen)
        {
            byte[] arrPending;
            int    iSx;
            int    iDist;
            int    iLc;
            int    iCode;
            int    iExtra;

            /* The pending array in a local; the first symbol. */
            arrPending = stateIo.ZDEFS_arrPending;
            iSx = 0;

            if (stateIo.ZDEFS_iSymNext != 0)
            {   /* Symbols to send. */
                do
                {   /* One symbol per iteration: its distance, then its byte. */
                    iDist = arrPending[stateIo.ZDEFS_iSymBuf + iSx];
                    iDist = iDist + (arrPending[stateIo.ZDEFS_iSymBuf + iSx + 1] << 8);
                    iLc   = arrPending[stateIo.ZDEFS_iSymBuf + iSx + 2];
                    iSx   = iSx + 3;

                    if (iDist == 0)
                    {   /* A literal byte. */
                        Zdef_SendBits(stateIo, arrLCode[iLc], arrLLen[iLc]);
                    }
                    else
                    {   /* A match: iLc is its length - MIN_MATCH. */
                        iCode = ZDEF_arrLengthCode[iLc];
                        Zdef_SendBits(stateIo, arrLCode[iCode + ZDEF_LITERALS + 1], arrLLen[iCode + ZDEF_LITERALS + 1]);
                        iExtra = ZDEF_aiExtraLBits[iCode];
                        if (iExtra != 0)
                        {   /* The length's extra bits. */
                            iLc = iLc - ZDEF_aiBaseLength[iCode];
                            Zdef_SendBits(stateIo, iLc, iExtra);
                        }

                        /* The distance - 1, its code, its extra bits. */
                        iDist--;
                        iCode = Zdef_DCode(iDist);
                        Zdef_SendBits(stateIo, arrDCode[iCode], arrDLen[iCode]);
                        iExtra = ZDEF_aiExtraDBits[iCode];
                        if (iExtra != 0)
                        {   /* The distance's extra bits. */
                            iDist = iDist - ZDEF_aiBaseDist[iCode];
                            Zdef_SendBits(stateIo, iDist, iExtra);
                        }
                    }
                }
                while (iSx < stateIo.ZDEFS_iSymNext);
            }

            /* The block's end. */
            Zdef_SendBits(stateIo, arrLCode[ZDEF_END_BLOCK], arrLLen[ZDEF_END_BLOCK]);
        }

        /*--------------------------------------------------------------------*/
        /* Zdef_TrFlushBlock:                                                 */
        /*                                                                    */
        /* _tr_flush_block: the block written in its cheapest form -- stored  */
        /* (when the bytes are still in the window and that is no longer),    */
        /* the static codes, or dynamic codes -- then a new block begun, the  */
        /* output aligned after the last.                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo     : the record.                                      */
        /*     iBuf        : the block's bytes in the window, -1 when gone.   */
        /*     ulStoredLen : the block's length in bytes.                     */
        /*     bLast       : true for the last block.                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the block is pending.                                   */
        /*--------------------------------------------------------------------*/

        private static void Zdef_TrFlushBlock(ZDEF_clsState stateIo, int iBuf, ulong ulStoredLen, bool bLast)
        {
            ulong ulOptLenb;
            ulong ulStaticLenb;
            int   iMaxBlIndex;
            int   iLast;

            /* The two trees, then the bit-length tree. */
            Zdef_BuildTree(stateIo, stateIo.ZDEFS_descL);
            Zdef_BuildTree(stateIo, stateIo.ZDEFS_descD);
            iMaxBlIndex = Zdef_BuildBlTree(stateIo);

            /* Each form's size in bytes; the static wins ties. */
            ulOptLenb    = unchecked(stateIo.ZDEFS_ulOptLen + 3 + 7) >> 3;
            ulStaticLenb = unchecked(stateIo.ZDEFS_ulStaticLen + 3 + 7) >> 3;
            if (ulStaticLenb <= ulOptLenb)
            {   /* The static codes are no bigger. */
                ulOptLenb = ulStaticLenb;
            }

            /* The block-type field's last-block bit. */
            iLast = 0;
            if (bLast)
            {   /* The last block. */
                iLast = 1;
            }

            if ((ulStoredLen + 4 <= ulOptLenb) && (iBuf >= 0))
            {   /* Storing is no bigger (its 4 is the two length words), and   */
                /* the bytes are still there.                                  */
                Zdef_TrStoredBlock(stateIo, iBuf, (int)ulStoredLen, bLast);
            }
            else if (ulStaticLenb == ulOptLenb)
            {   /* The static codes. */
                Zdef_SendBits(stateIo, (ZDEF_STATIC_TREES << 1) + iLast, 3);
                Zdef_CompressBlock(stateIo, ZDEF_arrStaticLtreeCode, ZDEF_arrStaticLtreeLen,
                                   ZDEF_arrStaticDtreeCode, ZDEF_arrStaticDtreeLen);
            }
            else
            {   /* Dynamic codes: the header, then the data. */
                Zdef_SendBits(stateIo, (ZDEF_DYN_TREES << 1) + iLast, 3);
                Zdef_SendAllTrees(stateIo, stateIo.ZDEFS_descL.ZDEFT_iMaxCode + 1, stateIo.ZDEFS_descD.ZDEFT_iMaxCode + 1,
                                  iMaxBlIndex + 1);
                Zdef_CompressBlock(stateIo, stateIo.ZDEFS_arrDynLtreeFc, stateIo.ZDEFS_arrDynLtreeDl,
                                   stateIo.ZDEFS_arrDynDtreeFc, stateIo.ZDEFS_arrDynDtreeDl);
            }

            /* A fresh block; after the last, the output on a byte boundary. */
            Zdef_InitBlock(stateIo);
            if (bLast)
            {   /* The stream ends here. */
                Zdef_BiWindup(stateIo);
            }
        }
    }
}
