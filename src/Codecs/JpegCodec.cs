/*-----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                            */
/* Copyright (c) 2026 B. C. Services                                           */
/*                                                                             */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for   */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.         */
/*-----------------------------------------------------------------------------*/
/* JpegCodec.cs -- JPEG decode and encode                          (JPEG_)     */
/*-----------------------------------------------------------------------------*/
/* Transcoded from stb_image.h v2.30 (nothings/stb, commit 2c980bb5), the      */
/* JPEG decode path at lines 1914 to 4090.  Structure and variable roles are   */
/* kept so this file can be diffed against its source when it misbehaves;      */
/* naming and commentary are this library's own.                               */
/*                                                                             */
/* stb is dual-licensed MIT / public domain, either of which permits its use   */
/* under this file's MIT OR GPL-2.0-or-later.                                  */
/*-----------------------------------------------------------------------------*/
/* FOUR DELIBERATE DEVIATIONS FROM stb ARE NUMBERED HERE: THE FIRST TWO ARE    */
/* libjpeg-turbo's, THE THIRD IS ADOBE's AND, BUT FOR ONE CODE,                */
/* libjpeg-turbo's, AND THE FOURTH MENDS A COLLISION IN stb's OWN TABLE.       */
/* Smaller departures -- in the entropy reader's checks, the error handling    */
/* and the saturation -- are stated where they occur.                          */
/*                                                                             */
/*   1. THE LAST COLUMN OF JPEG_ResampleRowH2.  stb's horizontal chroma        */
/*      upsampler ends its row with                                            */
/*                                                                             */
/*          out[2*(w-1)] = (3 * in[w-2] + in[w-1] + 2) >> 2                    */
/*                                                                             */
/*      weighting the FARTHER of the two samples by three.  Every other        */
/*      output in the same function -- the first column and both halves of     */
/*      every interior pair -- weights the NEARER one, so the file             */
/*      contradicts itself at exactly one place.  This library writes          */
/*                                                                             */
/*          out[2*(w-1)] = (3 * in[w-1] + in[w-2] + 1) >> 2                    */
/*                                                                             */
/*      which is libjpeg-turbo 3.1.4's h2v1_fancy_upsample (src/jdsample.c).   */
/*                                                                             */
/* IT IS WRONG RATHER THAN MERELY DIFFERENT, by this file's judgement.  A      */
/* chroma filter is not prescribed by T.81, so two decoders may legitimately   */
/* disagree -- but stb's form flattens a steadily rising input where it        */
/* should keep rising, weighting the wrong neighbour at the row's end.  On     */
/* {0, 100, 200} it yields                                                     */
/*                                                                             */
/*      0, 25, 75, 125, 125, 200      stb -- the fifth sample stalls at 125    */
/*      0, 25, 75, 125, 175, 200      libjpeg, and this file                   */
/*                                                                             */
/* row_hv_2 (the 4:2:0 path) has no such slip: it copies each end's vertical   */
/* blend rather than using a special formula.                                  */
/*                                                                             */
/*   2. THE INTERIOR ROUNDING BIAS.  libjpeg adds 1 to the LEFT output of      */
/*      each interpolated pair and 2 to the RIGHT, so a value landing exactly  */
/*      halfway rounds DOWN at even output positions and UP at odd ones --     */
/*      its own comment calls that "a simple ordered dither pattern".  stb     */
/*      adds 2 to both.                                                        */
/*                                                                             */
/* THE SECOND ONE WAS SETTLED BY COMPARISON, NOT BY LINEAGE.  Against 30 4:2:2 */
/* reference images, the worst single sample against GDI+ came to (as found;   */
/* not re-run here):                                                           */
/*                                                                             */
/*      stb, uniform +2               4 photographs    3 synthetics            */
/*      libjpeg, +1 even / +2 odd     3 photographs    1 synthetic             */
/*                                                                             */
/*   3. FOUR COMPONENTS ARE READ AS ADOBE's NOTE HAS THEM.  T.81 leaves color  */
/*      to the file format and JFIF covers one and three components only, so   */
/*      a four-component file's colors come from Adobe's APPE (APP14) marker,  */
/*      which records the color transform its encoder applied (Adobe           */
/*      Technical Note #5116, "Supporting the DCT Filters in PostScript Level  */
/*      2", 24 Nov 92, section 18).  Transform 2 is YCCK: the note's CMYK-to-  */
/*      YCCK is its RGB-to-YCC run on 255-C, 255-M and 255-Y with K passed     */
/*      through (section 13.1), so undoing the YCbCr step gives each channel's */
/*      complement back.  Transform 0 and an absent marker are read as CMYK    */
/*      here, applying no YCCK transform unless told to; section 13 is the     */
/*      recorded reference for that reading (as found).                        */
/*      stb reads every four-component file but transform 0 or 2 as YCbCr and  */
/*      drops the fourth channel.  ONE CODE PARTS FROM libjpeg-turbo: any      */
/*      other transform -- 1, or a code the note does not define -- is read    */
/*      as CMYK here, this codec's choice, where libjpeg-turbo warns and       */
/*      assumes YCCK (src/jdapimin.c, default_decompression_parms); the note   */
/*      says only that a decoder could refuse a code it cannot interpret       */
/*      (section 18).                                                          */
/*                                                                             */
/*   4. THE FAST HUFFMAN TABLE'S ENTRIES ARE SIXTEEN BITS, where stb's are     */
/*      eight with 255 as its "not accelerated" flag.  A table may define all  */
/*      256 symbols, and in stb the 256th, given a code short enough for the   */
/*      fast table, is stored as that flag and decodes as another symbol.      */
/*      Here the flag is 256, past every symbol index                          */
/*      (JPEG_HUFFMAN_NOT_FAST), so every symbol is stored as itself.          */
/*                                                                             */
/* A TRANSCRIBED FILE KEEPS ITS SOURCE'S STRUCTURE so it can be diffed         */
/* against that source when it misbehaves, so a deliberate divergence from     */
/* the declared lineage is recorded here rather than absorbed quietly.  The    */
/* authority for the first two is libjpeg-turbo tag 3.1.4, commit e352b02f,    */
/* its src/jdsample.c; for the third, the note above and the same tag's        */
/* src/jdapimin.c and src/jdcolor.c (ycck_cmyk_convert, whose C = 255 - R and  */
/* K passed through are the note's) -- each read as a reference, never copied  */
/* from; for the fourth, stb's own stbi__build_huffman and its fast table.     */
/*-----------------------------------------------------------------------------*/
/* WHAT THIS FILE DOES: JPEG IN BOTH DIRECTIONS, WITHIN STATED LIMITS --       */
/* 8-bit precision and Huffman-coded DCT frames only, with the component       */
/* counts and whole-number sampling ratios below; an arithmetic-coded,         */
/* lossless or other-precision file is refused by name.                        */
/*                                                                             */
/* Decode reads baseline and progressive, grayscale and color, 4:4:4, 4:2:2,   */
/* 4:2:0 and 4:1:1, plus the four-component corners -- CMYK and YCCK behind    */
/* an Adobe APP14, and the raw-RGB case where the component ids are 'R', 'G'   */
/* and 'B'.  Encode writes baseline grayscale and color at 4:4:4, 4:2:2 and    */
/* 4:2:0.                                                                      */
/*                                                                             */
/* THE CONTAINER LAYER IS THE SPINE OF THE FILE: markers, segment framing,     */
/* the frame header (SOF), the quantisation tables (DQT), the Huffman tables   */
/* (DHT, built into decode tables), the restart interval (DRI), and skipping   */
/* the application and comment segments.  It reports what a file CLAIMS to be  */
/* and refuses files whose claims are impossible, before a single pixel is     */
/* produced.                                                                   */
/*-----------------------------------------------------------------------------*/
/* HOW A JPEG IS LAID OUT, because the rest of this file assumes it.           */
/*                                                                             */
/* A JPEG is a sequence of MARKERS.  A marker is 0xFF followed by a byte that  */
/* is neither 0x00 nor 0xFF; the value names what follows.  Most markers       */
/* introduce a SEGMENT, whose first two bytes are a big-endian length that     */
/* INCLUDES THOSE TWO BYTES and excludes the marker itself -- so a segment     */
/* carrying N bytes of payload declares N+2.  Getting that inclusive length    */
/* wrong by two is the classic JPEG parsing bug and it desynchronises          */
/* everything after it.                                                        */
/*                                                                             */
/* Eleven markers carry no length at all: SOI, EOI, TEM and the eight RSTn     */
/* restart markers.  They are two bytes and nothing more.                      */
/*                                                                             */
/* A run of 0xFF bytes before a marker is legal FILL and is skipped.  That is  */
/* why JPEG_TryReadMarker loops rather than reading exactly two bytes.         */
/*-----------------------------------------------------------------------------*/

/* The framework: the exceptions this file throws or catches                  */
/* (ArgumentNullException for a caller's own bug, InvalidOperationException   */
/* from a full output window, OutOfMemoryException), Array.Clear,             */
/* Buffer.BlockCopy and the base types.                                       */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* JPEGC_clsComponent:                                                    */
    /* One color component as the frame header declares it.  A grayscale      */
    /* image has one, a color image three, and a CMYK or YCCK image four.     */
    /*                                                                        */
    /* THE SAMPLING FACTORS ARE THE WHOLE REASON THIS TYPE EXISTS.  Every     */
    /* component may be stored at a different resolution -- that is what      */
    /* chroma subsampling IS -- and the factors are RELATIVE, not absolute.   */
    /* A 4:2:0 image has luma at h=2,v=2 and both chroma at h=1,v=1, which    */
    /* means chroma is stored at half width and half height.  Nothing in the  */
    /* file states "4:2:0"; that name is a reading of these four numbers.     */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGC_clsComponent
    {
        public int JPEGC_iId;                            // component identifier byte from SOF; 1,2,3 by convention but not by rule
        public int JPEGC_iHorizontalFactor;              // 1 to 4; relative horizontal sampling
        public int JPEGC_iVerticalFactor;                // 1 to 4; relative vertical sampling
        public int JPEGC_iQuantTable;                    // 0 to 3; which DQT table dequantises this component
    }

    /*------------------------------------------------------------------------*/
    /* JPEGH_clsHeader:                                                       */
    /* Everything the container layer learns about a file, which is           */
    /* everything needed to decide whether to decode it and how much memory   */
    /* that would take.                                                       */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGH_clsHeader
    {
        /*--------------------------------------------------------------------*/
        /* Straight from the frame header (SOF).                              */
        /*--------------------------------------------------------------------*/

        public int  JPEGH_iWidth;                        // pixels across, at least 1
        public int  JPEGH_iHeight;                       // pixel rows, at least 1
        public int  JPEGH_iPrecision;                    // bits per sample; only 8 is supported
        public int  JPEGH_iComponentCount;               // 1 grayscale, 3 color, 4 CMYK or YCCK
        public bool JPEGH_bProgressive;                  // true when the frame marker was SOF2

        public JPEGC_clsComponent[] JPEGH_arrComponents;      // exactly JPEGH_iComponentCount entries

        /*--------------------------------------------------------------------*/
        /* Derived from the sampling factors.  Pure header arithmetic, kept   */
        /* here because every later stage needs it and the derivation is a    */
        /* small thing that is easy to get subtly wrong.                      */
        /*--------------------------------------------------------------------*/

        public int JPEGH_iMaxHorizontalFactor;           // largest h across the components
        public int JPEGH_iMaxVerticalFactor;             // largest v across the components
        public int JPEGH_iMcuWidth;                      // pixels across one MCU: max h times 8
        public int JPEGH_iMcuHeight;                     // pixel rows in one MCU: max v times 8
        public int JPEGH_iMcuCountX;                     // MCUs across the image, rounded up
        public int JPEGH_iMcuCountY;                     // MCU rows in the image, rounded up

        /*--------------------------------------------------------------------*/
        /* Gathered from the other header segments.                           */
        /*--------------------------------------------------------------------*/

        public int  JPEGH_iRestartInterval;              // MCUs between RSTn markers; 0 means none (no DRI)
        public bool JPEGH_bHasJfif;                      // an APP0 segment tagged "JFIF\0" was seen
        public int  JPEGH_iAdobeTransform;               // Adobe APP14 color transform: -1 none, else its byte as read (0, 1 and 2 the codes in use)
        public int  JPEGH_iRgbComponentIds;              // of a 3-component frame, how many components are named 'R', 'G', 'B' in that order
    }

    /*-----------------------------------------------------------------------------*/
    /* JPEGS_clsScanHeader:                                                        */
    /* What one SOS segment says: which components this scan carries, which        */
    /* Huffman tables each of them uses, and which coefficients it covers.         */
    /*                                                                             */
    /* WHY THIS IS SEPARATE FROM JPEGH_clsHeader, which is the thing to understand */
    /* before using either.  A frame header describes the IMAGE and there is       */
    /* one of them.  A scan header describes ONE PASS over some of that            */
    /* image's components, and a file may contain many -- a progressive JPEG       */
    /* is nothing but a stack of scans over the same coefficients.  So the         */
    /* per-component quantisation table lives on JPEGC_clsComponent, where it      */
    /* belongs to the frame, while the DC and AC HUFFMAN table indices live        */
    /* here, because a later scan may legitimately use different ones for the      */
    /* same component.  Putting the Huffman indices on JPEGC_clsComponent would    */
    /* work for every baseline file, where each component sits in one scan, and    */
    /* quietly break on a progressive one that gives a component different tables  */
    /* in different scans.                                                         */
    /*                                                                             */
    /* JPEGS_arrComponentIndex IS AN INDIRECTION AND NOT A COMPONENT ID.  SOS      */
    /* names components by the id byte SOF gave them, which is conventionally      */
    /* 1, 2, 3 but is not required to be; this array holds the INDEX into          */
    /* JPEGH_clsHeader.JPEGH_arrComponents that each id resolved to, in the order  */
    /* the scan interleaves them.  Confusing the id with the index is the          */
    /* classic way to decode a file whose components are numbered oddly into       */
    /* color-swapped rubbish.                                                      */
    /*-----------------------------------------------------------------------------*/

    public sealed class JPEGS_clsScanHeader
    {
        public int   JPEGS_iComponentCount;              // 1 to 4; how many components this scan carries
        public int[] JPEGS_arrComponentIndex;            // per scanned component: index into JPEGH_arrComponents, in interleave order
        public int[] JPEGS_arrDcTable;                   // per scanned component: which of the four DC Huffman tables it uses
        public int[] JPEGS_arrAcTable;                   // per scanned component: which of the four AC Huffman tables it uses

        /*--------------------------------------------------------------------*/
        /* The spectral selection and successive approximation, which are     */
        /* meaningful only for progressive scans.  A baseline scan must give  */
        /* Ss 0 and Ah and Al 0, and is refused otherwise; its Se is          */
        /* tolerated at any value and forced to 63, as stb forces it.  Those  */
        /* three bytes -- Ss, Se, and Ah and Al packed into one -- are where  */
        /* a progressive file wearing a baseline frame marker gives itself    */
        /* away, so they are validated rather than skipped.                   */
        /*--------------------------------------------------------------------*/

        public int JPEGS_iSpectralStart;                 // Ss: first coefficient in zig-zag order this scan codes
        public int JPEGS_iSpectralEnd;                   // Se: last one; 63 for a baseline scan
        public int JPEGS_iApproxHigh;                    // Ah: the bit position the previous scan for these coefficients stopped at
        public int JPEGS_iApproxLow;                     // Al: the bit position this scan codes down to
    }

    /*------------------------------------------------------------------------*/
    /* JPEGPG_clsProgressiveState:                                            */
    /* The coefficients of a whole progressive frame, plus the one piece of   */
    /* entropy state that outlives a single block.                            */
    /*                                                                        */
    /* WHY THIS EXISTS AT ALL, AND IT IS THE WHOLE OF WHAT MAKES PROGRESSIVE  */
    /* DIFFERENT.  A baseline scan codes every block once and completely, so  */
    /* the coefficients can be a local that dies with the block.  A           */
    /* progressive frame spreads the SAME coefficients over several scans --  */
    /* one carries the DC, often at reduced precision, later ones add bands   */
    /* of AC and extra low-order bits -- so the buffer has to belong to the   */
    /* FRAME and every scan refines what the previous ones left.  That is the */
    /* structural change; the block decoders themselves are small.  Two forms */
    /* are kept: the jagged arrays and the per-component stores, either one   */
    /* used by a given state.                                                 */
    /*                                                                        */
    /* THE COEFFICIENTS HERE ARE RAW, NOT DEQUANTISED, which is the opposite  */
    /* of the baseline path.  JPEG_TryDecodeBlock multiplies by the           */
    /* quantisation table as it scatters, because it sees the block once and  */
    /* is finished with it.  A progressive block is revisited, and            */
    /* multiplying on the first visit would then have every later refinement  */
    /* adding un-scaled bits to scaled ones.  So dequantisation moves to the  */
    /* end, in Jpeg_DequantizeStores, once no scan can touch the block        */
    /* again.  They ARE already in natural order -- the scatter through the   */
    /* dezigzag table happens per coefficient as it is decoded, exactly as    */
    /* baseline does it.                                                      */
    /*                                                                        */
    /* JPEGPG_arrBlocksX IS MCU-ALIGNED FOR EVERY COMPONENT, EVEN THOUGH A    */
    /* NON-INTERLEAVED SCAN MAY WALK FEWER BLOCKS THAN THAT.  A progressive   */
    /* file can mix the two interleave modes over one buffer: a DC scan may   */
    /* interleave its components, MCU-aligned, or not, while every AC scan    */
    /* is per-component.  One buffer cannot have two shapes, so it            */
    /* takes the larger, and a non-interleaved scan walks its own smaller     */
    /* extent while indexing at the MCU-aligned STRIDE.  Walking and striding */
    /* by the same number is the classic way to decode a progressive file     */
    /* into a picture that shears progressively further right the further     */
    /* down it goes.                                                          */
    /*                                                                        */
    /* JPEGPG_iEobRun IS A COUNT OF BLOCKS, NOT OF COEFFICIENTS.  An          */
    /* end-of-band run says "this band is empty in the next N blocks too",    */
    /* so it is consumed one whole block at a time and legitimately spans     */
    /* many of them.  It does NOT survive a restart marker or a scan          */
    /* boundary -- both reset it, and forgetting that silently swallows the   */
    /* first blocks after every restart.                                      */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGPG_clsProgressiveState
    {
        public short[][][]                  JPEGPG_arrCoefficients; // per component, per block, 64 raw coefficients in natural order -- the jagged form, read and written by JPEG_TryDecodeScanProgressive and returned by JPEG_TryDecodeProgressiveFrame
        public int[]                        JPEGPG_arrBlocksX;      // per component: MCU-aligned block columns, and the buffer's stride (the jagged form)
        public int[]                        JPEGPG_arrBlocksY;      // per component: MCU-aligned block rows (the jagged form)
        public int                          JPEGPG_iEobRun;         // blocks still covered by the current end-of-band run; 0 when none
        public JPEGCS_clsCoefficientStore[] JPEGPG_arrStores;       // per component, the store form: MCU-aligned, every block decoded -- what JPEG_TryDecodeScanProgressiveInto refines; null for a state used only in the jagged form
    }

    /*------------------------------------------------------------------------*/
    /* JPEGCS_clsCoefficientStore:                                            */
    /* One component's coefficients for a whole frame: every 8x8 block's 64   */
    /* samples in one run of an array, and one byte per block saying whether  */
    /* a scan has decoded it -- the representation every store-based          */
    /* ("Into") coefficient                                                   */
    /* function of this file decodes into.                                    */
    /*                                                                        */
    /* THE DECODED BYTE IS THE WHOLE REASON THIS IS MORE THAN AN ARRAY.  A    */
    /* baseline file cut short, or a component's grid wider than the scans    */
    /* that reached it, leaves blocks no scan ever coded, and such a block    */
    /* must leave its rectangle of the plane at 0.  An all-zero coefficient   */
    /* block is NOT the same thing: its inverse transform is mid-grey (128).  */
    /* So the plane builder transforms only the blocks whose byte is set.  A  */
    /* progressive frame decodes every block (a block no scan wrote holds     */
    /* real, zero coefficients), so its store has every byte set.             */
    /*                                                                        */
    /* THE ROOM IS MCU-ALIGNED, THE GRID IS THE SCAN's.  The run holds the    */
    /* component's MCU-aligned blocks -- the MCU count across times its h,    */
    /* and down times its v -- the larger of the two shapes a scan can give   */
    /* it.  JPEGCS_iBlocksX / _iBlocksY are the grid of the scan              */
    /* that supplied the component: an interleaved scan walks the MCU-aligned */
    /* grid, a non-interleaved one the component's own (smaller) grid.        */
    /*                                                                        */
    /* THE BASES.  A C# array cannot be viewed from its middle, so every      */
    /* component's run of the caller's one coefficient array and one decoded  */
    /* array is named by a base index: block (x, y) lives at                  */
    /* JPEGCS_iCoefficientsBase + ((y * JPEGCS_iBlocksX) + x) * 64, its byte  */
    /* at JPEGCS_iDecodedBase + (y * JPEGCS_iBlocksX) + x.  Nothing is        */
    /* copied: the arrays are the caller's, used in place, and the runtime    */
    /* frees what is made.                                                    */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGCS_clsCoefficientStore
    {
        public short[] JPEGCS_arrCoefficients;           // the array holding this component's run of blocks, 64 samples each in natural order
        public int     JPEGCS_iCoefficientsBase;         // index of the run's first sample in JPEGCS_arrCoefficients
        public int     JPEGCS_iCoefficientsLength;       // samples the run holds (at least the MCU-aligned blocks x 64)
        public byte[]  JPEGCS_arrDecoded;                // the array holding this component's decoded bytes, one per block slot
        public int     JPEGCS_iDecodedBase;              // index of the run's first byte in JPEGCS_arrDecoded
        public int     JPEGCS_iDecodedLength;            // bytes the run holds (at least the MCU-aligned block count)
        public int     JPEGCS_iBlocksX;                  // block columns of the supplying scan's grid, and the grid's stride; 0 until supplied
        public int     JPEGCS_iBlocksY;                  // block rows of the supplying scan's grid; 0 until supplied
        public bool    JPEGCS_bHave;                     // true once a scan has supplied this component; later scans of it are decoded and discarded
    }

    /*------------------------------------------------------------------------*/
    /* JPEGRS_clsResamplerState:                                              */
    /* Everything one component needs while its rows are being upsampled to   */
    /* the image's full size.                                                 */
    /*                                                                        */
    /* WHY THIS IS STATE AND NOT ARGUMENTS.  Upsampling is not a per-row      */
    /* function of the row: producing output row j needs to know WHICH source */
    /* rows straddle it and WHICH of the two is nearer, and that walks        */
    /* forward at a different rate for every component -- a 4:2:0 chroma      */
    /* plane advances one source row for every two output rows, while luma    */
    /* advances one for one.  The counters below are that walk.               */
    /*                                                                        */
    /* JPEGRS_iYStep IS A PHASE, NOT A POSITION.  It counts 0, 1, ... up to   */
    /* JPEGRS_iVs-1 and then wraps, and its value decides which of the two    */
    /* source rows is the near one.  Starting it at vs >> 1 rather than at    */
    /* zero is deliberate and is stb's choice: it centres the output          */
    /* rows between the source rows instead of aligning them to the top,      */
    /* which is what stops a subsampled image drifting half a chroma row      */
    /* upward against its luma.                                               */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGRS_clsResamplerState
    {
        public int    JPEGRS_iHs;                        // horizontal expansion: h_max / this component's h
        public int    JPEGRS_iVs;                        // vertical expansion: v_max / this component's v
        public int    JPEGRS_iYStep;                     // phase within the vertical expansion, 0 to Vs-1
        public int    JPEGRS_iYPos;                      // the source row line1 points at; it counts on past the last row, where line1 stays
        public int    JPEGRS_iLine0;                     // offset of the first of the two straddling source rows
        public int    JPEGRS_iLine1;                     // offset of the second
        public int    JPEGRS_iWidthLores;                // this component's own width in samples, before expansion
        public int    JPEGRS_iHeightLores;               // and its own height, which bounds the row walk
        public int    JPEGRS_iStride;                    // samples per row of the component's plane
        public int    JPEGRS_iKind;                      // which resampler: one of JPEG_RESAMPLE_*
        public byte[] JPEGRS_arrLineBuffer;              // scratch for one expanded row
        public int    JPEGRS_iLineBase;                  // index in JPEGRS_arrLineBuffer where that row's run starts: 0 for a buffer of its own, a run's base when the row is lent from a caller's line buffer
    }

    /*--------------------------------------------------------------------------*/
    /* JPEGHT_clsHuffmanTable:                                                  */
    /* One Huffman table, in the decode-ready form stb builds rather than in    */
    /* the form DHT stores.                                                     */
    /*                                                                          */
    /* DHT STORES A HISTOGRAM, NOT A TREE, and that is the thing to             */
    /* understand about this type.  The segment gives sixteen counts -- how     */
    /* many codes are one bit long, how many are two bits long, and so on --    */
    /* followed by the symbol values in code order.  The CODES THEMSELVES       */
    /* ARE NOT STORED because they are completely determined by the counts:     */
    /* the specification's algorithm assigns them canonically, shortest         */
    /* first, incrementing and shifting left at each length.  So the table      */
    /* has to be RECONSTRUCTED on load, which is what                           */
    /* Jpeg_TryBuildHuffmanTable does.                                          */
    /*                                                                          */
    /* JPEGHT_arrFastAc IS A SECOND ACCELERATOR AND IT IS NOT THE SAME THING    */
    /* AS JPEGHT_arrFast.  The plain fast table turns a peek at the next nine   */
    /* bits into a SYMBOL INDEX; the values array supplies the symbol.  In an   */
    /* AC scan a symbol is only half the work: the                              */
    /* symbol names a run length and a magnitude WIDTH, and the coefficient     */
    /* itself is the next few bits after the code.  The fast-AC table folds     */
    /* both halves into one lookup, so the common case -- a short code with a   */
    /* small coefficient -- costs one array read and no bit-by-bit walking at   */
    /* all.  Each entry packs three things, or is zero when the pair does not   */
    /* fit in nine bits and the slow path must run:                             */
    /*                                                                          */
    /*     bits 15..8  the signed coefficient, already sign-extended, -128..127 */
    /*     bits  7..4  the run of zero coefficients that precedes it, 0..15     */
    /*     bits  3..0  total bits to consume: code length plus magnitude bits   */
    /*                                                                          */
    /* Built only for AC tables, so it is NULL on a DC table and a decoder      */
    /* that consults it on one has confused its table classes.                  */
    /*--------------------------------------------------------------------------*/

    public sealed class JPEGHT_clsHuffmanTable
    {
        public short[] JPEGHT_arrFast;                   // JPEG_HUFFMAN_FAST_SIZE entries: symbol index 0..255, or JPEG_HUFFMAN_NOT_FAST (256) for "not accelerated"
        public int[]  JPEGHT_arrCode;                    // the canonical code for each symbol, in DHT order
        public byte[] JPEGHT_arrValues;                  // the symbol values, straight from DHT
        public byte[] JPEGHT_arrSize;                    // code length in bits for each symbol; a 0 terminator follows the last
        public uint[] JPEGHT_arrMaxCode;                 // per length 1..16: first code too large for that length, pre-shifted to bit 16
        public int[]  JPEGHT_arrDelta;                   // per length 1..16: add to a code to get its symbol index
        public int    JPEGHT_iSymbolCount;               // how many symbols the table defines, 0 to 256
        public short[] JPEGHT_arrFastAc;                 // AC TABLES ONLY: see the note above.  Null on a DC table.
    }

    /*------------------------------------------------------------------------*/
    /* JPEGTS_clsTableStore:                                                  */
    /* A reusable home for the tables a JPEG decode builds from the file, as  */
    /* a class (a C# array cannot be viewed from its middle, so one buffer    */
    /* cannot back the Huffman records' public arrays; GIF encode's tables    */
    /* object is the precedent).                                              */
    /* Made once by JPEGTS_Create, it holds four quantisation rows and eight  */
    /* Huffman records, DC then AC, every array already made, so a decode     */
    /* that is handed it allocates no table storage.                          */
    /*                                                                        */
    /* A DQT slot stays null until a DQT defines it, then points at its row   */
    /* here, so a scan needing a table the file never defined is still        */
    /* refused by name.  A DHT rebuilds its slot's record in place, over its  */
    /* own arrays, and the slot then points at that record.  It holds no      */
    /* frame or scan header: those are objects made on each parse.            */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGTS_clsTableStore
    {
        public int[][]                  JPEGTS_arrQuant;   // four rows of 64 ints, one per DQT table number, lent to the slots as DQTs define them
        public JPEGHT_clsHuffmanTable[] JPEGTS_arrHuffman; // eight records, DC tables 0-3 then AC tables 0-3, each with its arrays (the AC ones with a fast-AC array too)

        /*--------------------------------------------------------------------*/
        /* JPEGTS_Create:                                                     */
        /*                                                                    */
        /* Makes a tables object with every row, record and array in place,   */
        /* each array the size the parsers build: the fast and fast-AC        */
        /* lookups, the codes, values and sizes, and the per-length bounds    */
        /* and offsets.                                                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     JPEGTS_clsTableStore : the new object.                         */
        /*--------------------------------------------------------------------*/
        public static JPEGTS_clsTableStore JPEGTS_Create()
        {
            JPEGTS_clsTableStore   tsNew;
            JPEGHT_clsHuffmanTable tblNew;
            int                    i;

            /* The object and its two lists. */
            tsNew                   = new JPEGTS_clsTableStore();
            tsNew.JPEGTS_arrQuant   = new int[JPEG_clsCodec.JPEG_DECODE_QUANT_TABLES][];
            tsNew.JPEGTS_arrHuffman = new JPEGHT_clsHuffmanTable[JPEG_clsCodec.JPEG_DECODE_HUFF_TABLES];

            for (i = 0; i < JPEG_clsCodec.JPEG_DECODE_QUANT_TABLES; i++)
            {   /* One quantisation row per iteration: a table's 64 ints. */
                tsNew.JPEGTS_arrQuant[i] = new int[JPEG_clsCodec.JPEG_DECODE_QUANT_INTS /
                                                   JPEG_clsCodec.JPEG_DECODE_QUANT_TABLES];
            }

            for (i = 0; i < JPEG_clsCodec.JPEG_DECODE_HUFF_TABLES; i++)
            {   /* One Huffman record per iteration, each array a table's     */
                /* share of the decode sizes (the builder's own sizes); the   */
                /* AC half (slots 4-7) gains its fast-AC array.               */
                tblNew                   = new JPEGHT_clsHuffmanTable();
                tblNew.JPEGHT_arrFast    = new short[JPEG_clsCodec.JPEG_HUFFMAN_FAST_SIZE];
                tblNew.JPEGHT_arrCode    = new int[JPEG_clsCodec.JPEG_DECODE_CODE_INTS /
                                                   JPEG_clsCodec.JPEG_DECODE_HUFF_TABLES];
                tblNew.JPEGHT_arrValues  = new byte[JPEG_clsCodec.JPEG_DECODE_VALUE_BYTES /
                                                    JPEG_clsCodec.JPEG_DECODE_HUFF_TABLES];
                tblNew.JPEGHT_arrSize    = new byte[JPEG_clsCodec.JPEG_DECODE_SIZE_BYTES /
                                                    JPEG_clsCodec.JPEG_DECODE_HUFF_TABLES];
                tblNew.JPEGHT_arrMaxCode = new uint[JPEG_clsCodec.JPEG_DECODE_MAXCODE_WORDS /
                                                    JPEG_clsCodec.JPEG_DECODE_HUFF_TABLES];
                tblNew.JPEGHT_arrDelta   = new int[JPEG_clsCodec.JPEG_DECODE_DELTA_INTS /
                                                   JPEG_clsCodec.JPEG_DECODE_HUFF_TABLES];

                if (i >= JPEG_clsCodec.JPEG_DECODE_HUFF_TABLES / 2)
                {   /* An AC slot: its fast-AC accelerator too. */
                    tblNew.JPEGHT_arrFastAc = new short[JPEG_clsCodec.JPEG_HUFFMAN_FAST_SIZE];
                }

                /* The record in its slot. */
                tsNew.JPEGTS_arrHuffman[i] = tblNew;
            }

            /* Ready to lend. */
            return(tsNew);
        }
    }

    /*------------------------------------------------------------------------*/
    /* JPEGBR_clsBitReader:                                                   */
    /* The entropy-coded bit stream: a sliding 32-bit window over the bytes   */
    /* between SOS and the next marker, and the four ways a JPEG decoder      */
    /* takes bits out of it.                                                  */
    /*                                                                        */
    /* Transcoded from stb_image.h v2.30 (commit 2c980bb5): the buffer refill */
    /* from stbi__grow_buffer_unsafe, the Huffman walk from                   */
    /* stbi__jpeg_huff_decode, and the three bit-taking calls from            */
    /* stbi__extend_receive, stbi__jpeg_get_bits and stbi__jpeg_get_bit.      */
    /*                                                                        */
    /* WHY THE WINDOW IS LEFT-ALIGNED, because nothing else here makes sense  */
    /* until that is clear.  Incoming bytes are packed into the TOP of a      */
    /* 32-bit register and consumed from the top downward, so the next bit to */
    /* be read is always bit 31.  That is what lets a Huffman code of unknown */
    /* length be compared against a table without shifting first -- the       */
    /* comparison value is pre-shifted to match instead, once, when the table */
    /* is built.  A right-aligned buffer would need a shift per candidate     */
    /* length on every symbol.                                                */
    /*                                                                        */
    /* TWO BYTES ARE NOT DATA, AND BOTH MATTER:                               */
    /*                                                                        */
    /*   0xFF 0x00  a STUFFED literal.  Entropy data can produce a 0xFF byte, */
    /*              which would otherwise look like the start of a marker, so */
    /*              the encoder writes a zero after it.  The 0xFF is data;    */
    /*              the 0x00 is not and is dropped.                           */
    /*   0xFF <m>   a real MARKER, where m is neither 0x00 nor 0xFF.  The     */
    /*              entropy stream has ended.  Both bytes are taken from the  */
    /*              source, the value is REMEMBERED in JPEGBR_iMarker for the */
    /*              caller, and the reader stalls: future refill bytes are    */
    /*              zero until a reset, and buffered real bits remain         */
    /*              readable.                                                 */
    /*                                                                        */
    /* THE STALL IS NOT AN ERROR AND MUST NOT BE MADE ONE.  A JPEG's last     */
    /* entropy byte is padded with one-bits and the marker follows            */
    /* immediately, so the final MCU of a perfectly good file routinely asks  */
    /* for bits that are not there.  Refusing at that point would reject      */
    /* files that stb reads, so a read past a marker -- a lookahead or a      */
    /* consuming read alike -- takes zero bits, as stb's does; a scan cut     */
    /* short at a marker therefore decodes its remaining reads as zeroes.     */
    /* What IS an error is running out of                                     */
    /* BYTES without ever meeting a marker, which means the file was cut      */
    /* short -- and the two are distinguished here, which stb does not do.    */
    /*                                                                        */
    /* The reader is the instance and each output an out argument, neither    */
    /* with a null case, and a null source makes the constructor throw.       */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGBR_clsBitReader
    {
        /*----------------------------------------------------------------------*/
        /* State.  Public fields rather than properties, matching IMG_clsBuffer */
        /* and the rest of this library.                                        */
        /*----------------------------------------------------------------------*/

        public BYTER_clsReader JPEGBR_brSource;               // the bytes of the entropy segment
        public uint            JPEGBR_uCodeBuffer;            // the window; next bit to read is bit 31
        public int             JPEGBR_iCodeBits;              // how many of the window's bits are loaded, real or padding
        public int             JPEGBR_iRealBits;              // how many of those came from actual file bytes
        public int             JPEGBR_iMarker;                // the marker that ended the stream, or JPEG_MARKER_NONE
        public bool            JPEGBR_bStalled;               // true after a marker or byte exhaustion; future refill bytes are zero
        public bool            JPEGBR_bTruncated;             // true if the BYTES ran out with no marker -- a broken file

        /*--------------------------------------------------------------------*/
        /* WHY THERE ARE TWO BIT COUNTS, which is not in the source.          */
        /*                                                                    */
        /* On byte exhaustion the refill tops the window up past 24 bits,     */
        /* padding with zeroes.  That means a read never SEES the shortage -- */
        /* it asks for eight bits, the window has thirty-two, and it is       */
        /* handed padding as though it were data.  stb's refill does not tell */
        /* the cases apart: its byte source returns zeroes past the end, and  */
        /* the refill takes them as data.                                     */
        /*                                                                    */
        /* Counting the REAL bits separately makes them distinguishable: a    */
        /* request that reaches past them, in a stream that never met a       */
        /* marker, is reading a file that was cut short and says so. In a     */
        /* stream that DID meet a marker the same request is read as the      */
        /* encoder's padding, as stb reads it -- usually that is what it is,  */
        /* though the reader cannot prove it, and a scan cut short just       */
        /* before a marker reads on as zero bits too -- which is why the      */
        /* refusal is conditioned on truncation and not on the shortfall.     */
        /*--------------------------------------------------------------------*/

        /*--------------------------------------------------------------------*/
        /* THE REFILL THRESHOLD.  grow keeps pulling until more than 24 bits  */
        /* are buffered -- at least 25 and at most 32 -- unless a marker ends */
        /* refill early and leaves fewer.  Why 24 and not 32: a byte is added */
        /* at bit position (24 - code_bits), so code_bits must stay at or     */
        /* below 24 for the shift to be in range.  The loop condition is      */
        /* therefore the same number as the shift, and changing one without   */
        /* the other silently corrupts the window.                            */
        /*--------------------------------------------------------------------*/

        private const int JPEGBR_REFILL_CEILING = 24;    // highest pre-refill bit count; one added byte still fits
        private const int JPEGBR_WINDOW_BITS    = 32;    // width of the left-aligned unsigned entropy window
        private const int JPEGBR_MAX_CODE_BITS  = 16;    // longest Huffman code, what the peek tops up to, and the most bits one spend may take

        /*--------------------------------------------------------------------*/
        /* Masks of n low bits, indexed by n: stb's own table, whose comment  */
        /* says only that an entry is (1 << n) - 1.  Why a table rather than  */
        /* the expression is not stated there, so it is not established here. */
        /*--------------------------------------------------------------------*/

        private static readonly uint[] JPEGBR_arrBitMask = new uint[]
        {
            0, 1, 3, 7, 15, 31, 63, 127, 255, 511, 1023, 2047, 4095, 8191,
            16383, 32767, 65535
        };

        /*---------------------------------------------------------------------*/
        /* THE SIGN BIAS, and it is the subtlest table in the JPEG decoder.    */
        /*                                                                     */
        /* A coefficient is stored as a LENGTH and then that many raw bits.    */
        /* The specification's EXTEND procedure turns those raw bits into a    */
        /* signed value by a rule that is not two's complement: if the TOP bit */
        /* of the raw value is SET the value is positive and is itself; if the */
        /* top bit is CLEAR the value is negative and is v - 2^n + 1.          */
        /*                                                                     */
        /* So bias[n] is (-1 << n) + 1, added only when the top bit is clear.  */
        /* At n = 1 the two possible values are -1 and 1; there is no zero,    */
        /* because a zero coefficient is coded as a length of zero and never   */
        /* reaches here.                                                       */
        /*                                                                     */
        /* NOTE FOR ANYONE DIFFING THIS AGAINST stb: ITS COMMENT ON THIS IS    */
        /* BACKWARDS.  The line reads "0 if MSB clear (positive), 1 if MSB set */
        /* (negative)", and the code beneath it does the opposite -- and the   */
        /* code is right.  A transcription that trusted the comment would      */
        /* invert the sign of every negative coefficient in every image, which */
        /* is a solid-looking picture with its contrast inside out.            */
        /*---------------------------------------------------------------------*/

        private static readonly int[] JPEGBR_arrSignBias = new int[]
        {
            0, -1, -3, -7, -15, -31, -63, -127, -255, -511, -1023, -2047,
            -4095, -8191, -16383, -32767
        };

        /*--------------------------------------------------------------------*/
        /* JPEGBR_clsBitReader:                                               */
        /*                                                                    */
        /* Starts a bit reader over the entropy data beginning at the source  */
        /* reader's current position.                                         */
        /*                                                                    */
        /* THE SOURCE IS SHARED, NOT COPIED.  The caller's BYTER_clsReader is */
        /* advanced as bits are consumed, so when the stream stalls on a      */
        /* marker the caller can carry on parsing from where the entropy data */
        /* stopped.  That is how a multi-scan progressive file works,         */
        /* and it is why this takes the reader rather than a byte array.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brSource  : Reader positioned at the first entropy byte, which */
        /*                 is immediately after the SOS segment.  A null one  */
        /*                 throws ArgumentNullException.                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     Nothing; the instance is ready to read bits.                   */
        /*--------------------------------------------------------------------*/

        public JPEGBR_clsBitReader(BYTER_clsReader brSource)
        {
            if (brSource == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("brSource");
            }

            /* An empty window on the shared source, nothing stalled or cut. */
            JPEGBR_brSource    = brSource;
            JPEGBR_uCodeBuffer = 0u;
            JPEGBR_iCodeBits   = 0;
            JPEGBR_iRealBits   = 0;
            JPEGBR_iMarker     = JPEG_clsCodec.JPEG_MARKER_NONE;
            JPEGBR_bStalled    = false;
            JPEGBR_bTruncated  = false;
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_Reset:                                                      */
        /*                                                                    */
        /* Throws away the buffered bits and clears the stall, which is what  */
        /* a restart marker requires.                                         */
        /*                                                                    */
        /* RSTn MARKERS EXIST TO LET A DECODER RESYNCHRONISE, and the price   */
        /* is that everything in flight is abandoned at one: partially        */
        /* buffered bits are discarded rather than carried across, because    */
        /* the encoder padded to a byte boundary before writing the marker    */
        /* and those pad bits are not data. The DC predictors reset too, but  */
        /* those belong to the block decoder and are not this                 */
        /* type's business.                                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void  : The reader is ready to read from the next byte.        */
        /*--------------------------------------------------------------------*/

        public void JPEGBR_Reset()
        {
            /* The window emptied and the stall cleared.  JPEGBR_bTruncated   */
            /* stays, as a file cut short stays cut short.                    */
            JPEGBR_uCodeBuffer = 0u;
            JPEGBR_iCodeBits   = 0;
            JPEGBR_iRealBits   = 0;
            JPEGBR_iMarker     = JPEG_clsCodec.JPEG_MARKER_NONE;
            JPEGBR_bStalled    = false;
        }

        /*------------------------------------------------------------------------*/
        /* JPEGBR_GrowBuffer:                                                     */
        /*                                                                        */
        /* Pulls bytes from the source until more than 24 bits are buffered,      */
        /* handling byte stuffing and stopping at a marker.                       */
        /*                                                                        */
        /* Transcoded from stbi__grow_buffer_unsafe, which does no bounds         */
        /* checking of its own: stb's byte reader returns 0 past the end of the   */
        /* data and the function takes what it gets.  Ours cannot, since          */
        /* BYTER_clsReader refuses a read past its window, so the exhausted case  */
        /* is detected and recorded here, which is the one deliberate difference. */
        /*                                                                        */
        /* Arguments:                                                             */
        /*     None.                                                              */
        /*                                                                        */
        /* Returns:                                                               */
        /*     void  : The window holds 25 to 32 buffered bits (possibly          */
        /*             padding), or a marker has ended refill with a shorter      */
        /*             window.                                                    */
        /*------------------------------------------------------------------------*/

        private void JPEGBR_GrowBuffer()
        {
            int  iByte;
            int  iNext;
            bool bReal;

            do
            {   /* One byte per iteration until the window is full enough;   */
                /* it counts as real data unless a branch below says not.    */
                bReal = true;

                if (JPEGBR_bStalled)
                {   /* Past a marker or byte exhaustion: refill contributes   */
                    /* zero bytes for as long as anyone keeps asking.         */
                    /* Buffered real bits remain.                             */
                    iByte = 0;
                    bReal = false;
                }
                else if (!JPEGBR_brSource.BYTER_TryReadU8(out iByte))
                {   /* The DATA ran out and no marker was ever seen, which      */
                    /* means the file was cut short. Recorded rather than       */
                    /* silently zero-filled, which is where this differs from   */
                    /* the source.                                              */
                    JPEGBR_bTruncated = true;
                    JPEGBR_bStalled   = true;
                    iByte             = 0;
                    bReal             = false;
                }
                else if (iByte == 0xFF)
                {   /* Either a stuffed literal or the end of the stream. */
                    if (!JPEGBR_brSource.BYTER_TryReadU8(out iNext))
                    {   /* A trailing 0xFF with nothing after it. */
                        JPEGBR_bTruncated = true;
                        JPEGBR_bStalled   = true;
                        iByte             = 0;
                        bReal             = false;
                    }
                    else
                    {   /* A byte followed: fill, a stuffed zero, or a marker. */
                        while (iNext == 0xFF)
                        {   /* A run of 0xFF before a marker is legal fill. */
                            if (!JPEGBR_brSource.BYTER_TryReadU8(out iNext))
                            {   /* Fill that never reaches a marker. */
                                JPEGBR_bTruncated = true;
                                iNext             = 0;
                                break;
                            }
                        }

                        if (JPEGBR_bTruncated)
                        {   /* Fell out of the fill loop at the end of data. */
                            JPEGBR_bStalled = true;
                            iByte           = 0;
                            bReal           = false;
                        }
                        else if (iNext != 0x00)
                        {   /* A real marker. The entropy stream ends HERE:   */
                            /* the marker is remembered for the caller and    */
                            /* the 0xFF is NOT data, so nothing is added to   */
                            /* the window and the loop ends immediately --    */
                            /* leaving the window short on purpose.           */
                            JPEGBR_iMarker  = iNext;
                            JPEGBR_bStalled = true;
                            return;
                        }

                        /* Otherwise 0xFF 0x00: the 0xFF IS data and the zero   */
                        /* is dropped. iByte is already 0xFF.                   */
                    }
                }

                /* Pack the byte into the top of the window, just below   */
                /* whatever is already there.                             */
                JPEGBR_uCodeBuffer = JPEGBR_uCodeBuffer |
                                     ((uint)iByte << (JPEGBR_REFILL_CEILING - JPEGBR_iCodeBits));
                JPEGBR_iCodeBits   = JPEGBR_iCodeBits + 8;

                if (bReal)
                {   /* Only bytes that genuinely came out of the file count   */
                    /* toward the real-bit tally; padding does not.           */
                    JPEGBR_iRealBits = JPEGBR_iRealBits + 8;
                }
            }
            while (JPEGBR_iCodeBits <= JPEGBR_REFILL_CEILING);
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_TryDecodeHuffman:                                           */
        /*                                                                    */
        /* Reads one Huffman-coded symbol.                                    */
        /*                                                                    */
        /* Transcoded from stbi__jpeg_huff_decode. TWO PATHS, and the fast    */
        /* one carries almost all the traffic:                                */
        /*                                                                    */
        /*   THE FAST PATH takes the top nine bits of the window as an index  */
        /*   into a table built at DHT time, which names the symbol outright  */
        /*   for any code of nine bits or fewer. One indexed read, no loop.   */
        /*                                                                    */
        /*   THE SLOW PATH runs only for longer codes. It walks lengths from  */
        /*   ten upward comparing the window's top sixteen bits against       */
        /*   maxcode[k] -- the first code too large to be k bits, PRE-SHIFTED */
        /*   when the table was built so no shifting happens here. The first  */
        /*   length whose maxcode exceeds the window is the code's length.    */
        /*                                                                    */
        /* A CODE THAT MATCHES NOTHING IS A CORRUPT FILE, not a stall, and is */
        /* refused. stb returns -1 and lets the caller decide; this library's */
        /* contract is a bool and a reason, which also removes the trap of a  */
        /* caller forgetting that -1 is not a symbol.                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     tblIn        : The table to decode against, from DHT; null is  */
        /*                    a table the file never defined, refused with a  */
        /*                    reason.                                         */
        /*     iSymbolOut   : Receives the symbol value, 0 to 255.            */
        /*     sReason      : Receives "" or why the code was rejected.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when a symbol was decoded, or when the     */
        /*                    stream stalled at a marker short of the code -- */
        /*                    the symbol is then 0 (JPEGBR_TryReportStarved); */
        /*                    false when the table or the code is refused, or */
        /*                    the file is truncated.                          */
        /*--------------------------------------------------------------------*/

        public bool JPEGBR_TryDecodeHuffman(JPEGHT_clsHuffmanTable tblIn, out int iSymbolOut,
                                            out string sReason)
        {
            uint uTop;
            int  iFastIndex;
            int  iEntry;
            int  iLength;
            int  iSymbolIndex;

            /* No symbol and no reason, until something below says otherwise. */
            iSymbolOut = 0;
            sReason    = "";

            if (tblIn == null)
            {   /* A scan naming a Huffman table the file never defined. That   */
                /* is a malformed file rather than a caller bug, so it is a     */
                /* reason and not an exception.                                 */
                sReason = "JPEG: the scan uses a Huffman table that was never defined";
                return(false);
            }

            if (JPEGBR_iCodeBits < 16)
            {   /* Top up toward a full-length code.  At a marker the       */
                /* refill stops and the rest reads as zero bits, so the     */
                /* code may be cut short (the bit reader's box says why).   */
                JPEGBR_GrowBuffer();
            }

            /* The fast table is indexed by the top JPEG_HUFFMAN_FAST_BITS   */
            /* bits of the window.                                           */
            iFastIndex = (int)((JPEGBR_uCodeBuffer >> (JPEGBR_WINDOW_BITS -
                                                       JPEG_clsCodec.JPEG_HUFFMAN_FAST_BITS)) &
                               (uint)(JPEG_clsCodec.JPEG_HUFFMAN_FAST_SIZE - 1));
            iEntry     = (int)tblIn.JPEGHT_arrFast[iFastIndex];

            if (iEntry < JPEG_clsCodec.JPEG_HUFFMAN_NOT_FAST)
            {   /* Resolved in one lookup. */
                iLength = (int)tblIn.JPEGHT_arrSize[iEntry];

                if (!JPEGBR_TryCheckRealBits(iLength, "a Huffman code", out sReason))
                {   /* The code would be read out of a truncated file's   */
                    /* padding.                                           */
                    return(false);
                }

                if (iLength > JPEGBR_iCodeBits)
                {   /* The window does not actually hold this whole code,   */
                    /* which can only happen at the very end of a stalled   */
                    /* stream, whose remaining bits are usually the         */
                    /* encoder's padding.                                   */
                    return(JPEGBR_TryReportStarved("a Huffman code", out sReason));
                }

                /* The code is spent from the window, then its symbol looked up. */
                JPEGBR_uCodeBuffer = JPEGBR_uCodeBuffer << iLength;
                JPEGBR_iCodeBits   = JPEGBR_iCodeBits - iLength;
                JPEGBR_SpendRealBits(iLength);

                /* The symbol the fast entry indexes, from the values array. */
                iSymbolOut = (int)tblIn.JPEGHT_arrValues[iEntry];

                /* The common case, and the reason the table exists. */
                return(true);
            }

            /*----------------------------------------------------------------*/
            /* The slow path: a code longer than the fast table covers.       */
            /*----------------------------------------------------------------*/

            /* The window's top sixteen bits, the width maxcode is shifted to. */
            uTop = JPEGBR_uCodeBuffer >> 16;

            for (iLength = JPEG_clsCodec.JPEG_HUFFMAN_FAST_BITS + 1; ; iLength++)
            {   /* The first length whose maxcode exceeds the window is the   */
                /* code's length.  Index 17 holds 0xFFFFFFFF, past any        */
                /* sixteen-bit window, so this always terminates -- at 17     */
                /* when the bits match no code.                               */
                if (uTop < tblIn.JPEGHT_arrMaxCode[iLength])
                {   /* Found it. */
                    break;
                }
            }

            if (iLength == 17)
            {   /* Past every real length: the bits match no code in the       */
                /* table at all.  stb takes sixteen off its bit count and      */
                /* returns -1, its comment saying only "error! code not        */
                /* found"; this refuses, so nothing can act on a non-symbol.   */
                sReason = "JPEG: the entropy stream holds a bit pattern that matches no code " +
                          "in the Huffman table, at byte " +
                          JPEGBR_brSource.BYTER_Position().ToString();
                return(false);
            }

            if (!JPEGBR_TryCheckRealBits(iLength, "a long Huffman code", out sReason))
            {   /* The code would be read out of a truncated file's padding. */
                return(false);
            }

            if (iLength > JPEGBR_iCodeBits)
            {   /* As above: only at the very end of a stalled stream. */
                return(JPEGBR_TryReportStarved("a long Huffman code", out sReason));
            }

            /* The code's numeric value plus the table's per-length offset is   */
            /* the symbol's index. An addition instead of a search, which is    */
            /* the whole purpose of the delta table.                            */
            iSymbolIndex = (int)((JPEGBR_uCodeBuffer >> (JPEGBR_WINDOW_BITS - iLength)) &
                                 JPEGBR_arrBitMask[iLength]) +
                           tblIn.JPEGHT_arrDelta[iLength];

            if (iSymbolIndex < 0 || iSymbolIndex >= tblIn.JPEGHT_iSymbolCount)
            {   /* The arithmetic landed outside the symbols this table       */
                /* actually defines. stb bounds-checks against a fixed 256;   */
                /* checking against the REAL count is tighter and catches a   */
                /* corrupt stream that stb would resolve to an undefined      */
                /* entry.                                                     */
                sReason = "JPEG: a Huffman code resolved to symbol index " +
                          iSymbolIndex.ToString() + ", but the table defines only " +
                          tblIn.JPEGHT_iSymbolCount.ToString() + " symbols";
                return(false);
            }

            /* The code is spent from the window, then its symbol looked up. */
            JPEGBR_iCodeBits   = JPEGBR_iCodeBits - iLength;
            JPEGBR_uCodeBuffer = JPEGBR_uCodeBuffer << iLength;
            JPEGBR_SpendRealBits(iLength);

            /* The symbol at that index, from the values array. */
            iSymbolOut = (int)tblIn.JPEGHT_arrValues[iSymbolIndex];

            /* A code longer than the fast table, resolved by the walk. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_TryReceiveExtend:                                           */
        /*                                                                    */
        /* Reads n raw bits and turns them into a signed coefficient by the   */
        /* specification's EXTEND rule.                                       */
        /*                                                                    */
        /* Transcoded from stbi__extend_receive, which fuses the              */
        /* specification's separate RECEIVE and EXTEND steps because baseline */
        /* JPEG always does both together.                                    */
        /*                                                                    */
        /* THE RULE IS NOT TWO'S COMPLEMENT and that is the thing to hold on  */
        /* to. With n bits read as a plain unsigned value v: if the TOP bit   */
        /* of v is set the coefficient is v; if it is clear the coefficient   */
        /* is v - 2^n + 1, a negative number. So n = 3 covers -7..-4 and      */
        /* 4..7, with nothing in between -- the small values live at smaller  */
        /* n, and zero is never coded at all.                                 */
        /*                                                                    */
        /* See JPEGBR_arrSignBias for the note about stb's comment on this    */
        /* being inverted relative to its own code.                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBits      : How many bits the coefficient occupies, 0 to 15:  */
        /*                  the sign table has an entry for each, and no      */
        /*                  coefficient of 8-bit data needs more; another is  */
        /*                  refused.                                          */
        /*     iValueOut  : Receives the signed coefficient.                  */
        /*     sReason    : Receives "" or why the read failed.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when a value was produced.                   */
        /*--------------------------------------------------------------------*/

        public bool JPEGBR_TryReceiveExtend(int iBits, out int iValueOut, out string sReason)
        {
            uint uRotated;
            int  iSignBit;
            int  iRaw;

            /* No value and no reason, until something below says otherwise. */
            iValueOut = 0;
            sReason   = "";

            if (iBits < 0 || iBits > 15)
            {   /* A length no coefficient can have, and one past the sign      */
                /* table's sixteen entries (0 to 15), which a width of 16       */
                /* would index beyond.  In a decode it is reached only from a   */
                /* corrupt Huffman symbol, so it is data rather than a caller   */
                /* bug; a direct caller outside the documented range reaches    */
                /* it too.                                                      */
                sReason = "JPEG: a coefficient claims to occupy " + iBits.ToString() +
                          " bits, which is outside 0 to 15";
                return(false);
            }

            if (iBits == 0)
            {   /* Zero bits is a zero coefficient and consumes nothing. The   */
                /* rotate below would be a no-op anyway, but saying so here    */
                /* keeps the shift arithmetic away from the zero case, where   */
                /* C#'s shift-count masking would make a 32-bit shift behave   */
                /* as a 0-bit one.                                             */
                return(true);
            }

            if (JPEGBR_iCodeBits < iBits)
            {   /* Top up. */
                JPEGBR_GrowBuffer();
            }

            if (!JPEGBR_TryCheckRealBits(iBits, "a coefficient", out sReason))
            {   /* Reading past the real data of a truncated file. */
                return(false);
            }

            if (JPEGBR_iCodeBits < iBits)
            {   /* Still short: the stream has ended under us. */
                return(JPEGBR_TryReportStarved("a coefficient", out sReason));
            }

            /* The sign is decided by the FIRST of the n bits, which is bit   */
            /* 31 of the left-aligned window.                                 */
            iSignBit = (int)(JPEGBR_uCodeBuffer >> 31);

            /* Rotating left by n brings those n bits down to the bottom and   */
            /* carries the rest of the window round behind them, so one        */
            /* operation both extracts and consumes.                           */
            uRotated = (JPEGBR_uCodeBuffer << iBits) |
                       (JPEGBR_uCodeBuffer >> (JPEGBR_WINDOW_BITS - iBits));

            /* The low n bits are the value, and clearing them leaves the   */
            /* window left-aligned on what is still unread.                 */
            JPEGBR_uCodeBuffer = uRotated & ~JPEGBR_arrBitMask[iBits];
            iRaw               = (int)(uRotated & JPEGBR_arrBitMask[iBits]);
            JPEGBR_iCodeBits   = JPEGBR_iCodeBits - iBits;
            JPEGBR_SpendRealBits(iBits);

            if (iSignBit != 0)
            {   /* Top bit set: the value is positive and stands as it is. */
                iValueOut = iRaw;
            }
            else
            {   /* Top bit clear: the value is negative and the bias applies. */
                iValueOut = iRaw + JPEGBR_arrSignBias[iBits];
            }

            /* A signed coefficient, ready for dequantisation. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_TryGetBits:                                                 */
        /*                                                                    */
        /* Reads n raw bits as an unsigned value, with no sign rule applied.  */
        /*                                                                    */
        /* Used by progressive decoding, where successive                     */
        /* approximation reads correction bits that mean exactly what they    */
        /* say. Baseline never calls it.                                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBits      : How many bits to take, 0 to 16; another is        */
        /*                  refused.                                          */
        /*     iValueOut  : Receives the unsigned value.                      */
        /*     sReason    : Receives "" or why the read failed.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when a value was produced.                   */
        /*--------------------------------------------------------------------*/

        public bool JPEGBR_TryGetBits(int iBits, out int iValueOut, out string sReason)
        {
            uint uRotated;

            /* No value and no reason, until something below says otherwise. */
            iValueOut = 0;
            sReason   = "";

            if (iBits < 0 || iBits > 16)
            {   /* Outside what any JPEG field asks for. */
                sReason = "JPEG: a raw bit read of " + iBits.ToString() +
                          " bits is outside 0 to 16";
                return(false);
            }

            if (iBits == 0)
            {   /* Nothing to read, and the rotate is skipped for the reason   */
                /* given in JPEGBR_TryReceiveExtend.                           */
                return(true);
            }

            if (JPEGBR_iCodeBits < iBits)
            {   /* Top up. */
                JPEGBR_GrowBuffer();
            }

            if (!JPEGBR_TryCheckRealBits(iBits, "raw bits", out sReason))
            {   /* Reading past the real data of a truncated file. */
                return(false);
            }

            if (JPEGBR_iCodeBits < iBits)
            {   /* Still short: the stream has ended under us. */
                return(JPEGBR_TryReportStarved("raw bits", out sReason));
            }

            /* The same rotate as JPEGBR_TryReceiveExtend, with no sign rule. */
            uRotated = (JPEGBR_uCodeBuffer << iBits) |
                       (JPEGBR_uCodeBuffer >> (JPEGBR_WINDOW_BITS - iBits));

            /* The low n bits are the value; clearing them re-aligns the rest. */
            JPEGBR_uCodeBuffer = uRotated & ~JPEGBR_arrBitMask[iBits];
            iValueOut          = (int)(uRotated & JPEGBR_arrBitMask[iBits]);
            JPEGBR_iCodeBits   = JPEGBR_iCodeBits - iBits;
            JPEGBR_SpendRealBits(iBits);

            /* n bits, unsigned, exactly as they appear. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_TryGetBit:                                                  */
        /*                                                                    */
        /* Reads one bit.                                                     */
        /*                                                                    */
        /* RETURNS A bool WHERE stb RETURNS AN int, and the difference is     */
        /* worth stating. Its version hands back the masked sign bit --       */
        /* 0x80000000 or 0 -- which every caller then uses as a truth value.  */
        /* In C# that value does not fit an int as a positive number, so a    */
        /* faithful transcription would return a large negative number for    */
        /* "one" and invite exactly the arithmetic mistake stb's C never      */
        /* quite makes.                                                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bValueOut  : Receives the bit as true or false.                */
        /*     sReason    : Receives "" or why the read failed.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when a bit was read, or when the stream      */
        /*                  stalled at a marker -- the bit is then false      */
        /*                  (JPEGBR_TryReportStarved); false when the file is */
        /*                  truncated.                                        */
        /*--------------------------------------------------------------------*/

        public bool JPEGBR_TryGetBit(out bool bValueOut, out string sReason)
        {
            uint uBefore;

            /* No bit and no reason, until something below says otherwise. */
            bValueOut = false;
            sReason   = "";

            if (JPEGBR_iCodeBits < 1)
            {   /* Top up. */
                JPEGBR_GrowBuffer();
            }

            if (!JPEGBR_TryCheckRealBits(1, "a bit", out sReason))
            {   /* Reading past the real data of a truncated file. */
                return(false);
            }

            if (JPEGBR_iCodeBits < 1)
            {   /* Still short: the stream has ended under us. */
                return(JPEGBR_TryReportStarved("a bit", out sReason));
            }

            /* The window kept as it was, then one bit spent from it. */
            uBefore            = JPEGBR_uCodeBuffer;
            JPEGBR_uCodeBuffer = JPEGBR_uCodeBuffer << 1;
            JPEGBR_iCodeBits   = JPEGBR_iCodeBits - 1;
            JPEGBR_SpendRealBits(1);

            /* The next bit is always bit 31 of the left-aligned window. */
            bValueOut = ((uBefore & 0x80000000u) != 0u);

            /* One bit off the top of the window. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_PeekFast:                                                   */
        /*                                                                    */
        /* Returns the next JPEG_HUFFMAN_FAST_BITS bits WITHOUT consuming     */
        /* them, as an index into a fast or fast-AC table.                    */
        /*                                                                    */
        /* NOT a Try function, and the reason is the whole point of a peek:   */
        /* it spends no entropy bits, so any shortage is recorded during      */
        /* refill for a later consuming read.  A stalled or truncated reader  */
        /* yields what                                                        */
        /* it holds -- any real bits still in the window, then zero padding   */
        /* -- which indexes whatever entry those bits name, entry 0 only when */
        /* none are left.  That entry may be a packed pair or the slow-path   */
        /* zero, depending on the table, and either way the caller goes on to */
        /* a read that DOES check: JPEGBR_TrySpendBits or                     */
        /* JPEGBR_TryDecodeHuffman.                                           */
        /* Checking nine bits here as well would refuse a file that stops     */
        /* with no marker just after a code shorter than nine bits.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iPrefixOut : Receives the nine-bit lookahead, 0 to 511.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void       : Entropy bits are not spent; refill may advance    */
        /*                  source bytes.                                     */
        /*--------------------------------------------------------------------*/

        public void JPEGBR_PeekFast(out int iPrefixOut)
        {
            if (JPEGBR_iCodeBits < JPEGBR_MAX_CODE_BITS)
            {   /* Top up the lookahead; a marker may still end the refill   */
                /* early.                                                    */
                JPEGBR_GrowBuffer();
            }

            /* The window's top nine bits, read and left in place. */
            iPrefixOut = (int)((JPEGBR_uCodeBuffer >>
                                (JPEGBR_WINDOW_BITS - JPEG_clsCodec.JPEG_HUFFMAN_FAST_BITS)) &
                               (uint)(JPEG_clsCodec.JPEG_HUFFMAN_FAST_SIZE - 1));
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_TopUp:                                                      */
        /*                                                                    */
        /* Fills the window if it has fallen below the refill ceiling, purely */
        /* so that a marker sitting just past the current position gets       */
        /* LATCHED into JPEGBR_iMarker where a caller can see it.             */
        /*                                                                    */
        /* THIS EXISTS FOR THE RESTART CHECK AND FOR NOTHING ELSE.  At the    */
        /* end of a restart interval the decoder has to ask "is the next      */
        /* thing an RSTn?", and it cannot ask until the reader has actually   */
        /* walked far enough to meet it -- the marker is discovered by the    */
        /* refill, not by looking ahead in the source.  Without this the      */
        /* marker is still sitting unread and the check reports "no restart   */
        /* here" on a perfectly good file.                                    */
        /*                                                                    */
        /* Not a Try function: it spends no entropy bit -- the window's bits  */
        /* stay unread -- though the refill advances the byte reader beneath  */
        /* it and may latch a marker or reach the end of the data, which      */
        /* JPEGBR_bTruncated and the stall state record.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void      : The window may be fuller, JPEGBR_iMarker may now   */
        /*                 be set, and the byte reader and the end-of-data    */
        /*                 state may have moved; no entropy bit is spent.     */
        /*--------------------------------------------------------------------*/

        public void JPEGBR_TopUp()
        {
            if (JPEGBR_iCodeBits < JPEGBR_REFILL_CEILING)
            {   /* Below the ceiling, so a pending marker may not have been   */
                /* met yet. Growing is what discovers it.                     */
                JPEGBR_GrowBuffer();
            }
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_TrySpendBits:                                               */
        /*                                                                    */
        /* Advances the window by a count the caller already knows, throwing  */
        /* the bits away.                                                     */
        /*                                                                    */
        /* This is the consuming half of the fast-AC path: the table lookup   */
        /* has already produced the run and the coefficient, so the bits      */
        /* themselves carry no further information and only the ADVANCE is    */
        /* needed.  Reading them with JPEGBR_TryGetBits would work and would  */
        /* waste the mask-and-rotate the fast path exists to avoid.           */
        /*                                                                    */
        /* It still refuses a truncated stream, because unlike a peek this    */
        /* does consume, and a fast-AC hit resolved out of pure padding would */
        /* be a coefficient invented from nothing.                            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBits    : How many bits to discard, 1 to 16; another is       */
        /*                refused.                                            */
        /*     sReason  : Receives "" or why the advance was refused.         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the window advanced by iBits, or when the */
        /*                stream stalled at a marker short of them -- the     */
        /*                shortfall tolerated, the window left as it was      */
        /*                (JPEGBR_TryReportStarved); false when the count is  */
        /*                refused or the file is truncated.                   */
        /*--------------------------------------------------------------------*/

        public bool JPEGBR_TrySpendBits(int iBits, out string sReason)
        {
            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (iBits < 1 || iBits > JPEGBR_MAX_CODE_BITS)
            {   /* From the fast-AC path a length outside this range means the   */
                /* table was built wrong -- a defect rather than bad data; a     */
                /* direct caller asking for one is refused the same way.         */
                sReason = "JPEG: cannot spend " + iBits.ToString() +
                          " bits; the fast-AC length is out of range";
                return(false);
            }

            if (!JPEGBR_TryCheckRealBits(iBits, "fast AC bits", out sReason))
            {   /* Reaching past the real data of a truncated file. */
                return(false);
            }

            if (JPEGBR_iCodeBits < iBits)
            {   /* Short of iBits: the peek that produced the length can have   */
                /* run into a marker that left the window short.  What that     */
                /* means is JPEGBR_TryReportStarved's to decide.                */
                return(JPEGBR_TryReportStarved("fast AC bits", out sReason));
            }

            /* The bits spent, with nothing kept from them. */
            JPEGBR_uCodeBuffer = JPEGBR_uCodeBuffer << iBits;
            JPEGBR_iCodeBits   = JPEGBR_iCodeBits - iBits;
            JPEGBR_SpendRealBits(iBits);

            /* The window now starts at the coefficient after this pair. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_TryCheckRealBits:                                           */
        /*                                                                    */
        /* Decides whether a request reaches past the data the file actually  */
        /* contained.                                                         */
        /*                                                                    */
        /* THIS IS THE ONE PLACE THIS READER IS STRICTER THAN ITS SOURCE, and */
        /* it is a real distinction rather than a preference:                 */
        /*                                                                    */
        /*   A MARKER WAS REACHED -- the entropy stream ended at a marker,    */
        /*   usually where it was supposed to. The last MCU of a valid file   */
        /*   routinely reads into the encoder's padding, so this passes and   */
        /*   the padding is used, exactly as stb does -- and so does a scan   */
        /*   cut short at a marker, whose remaining reads take zero bits.     */
        /*   Refusing here would reject good files.                           */
        /*                                                                    */
        /*   THE BYTES RAN OUT -- no marker was ever seen, so the file is cut */
        /*   short.  stb does not distinguish these in its refill: its byte   */
        /*   reader returns zeroes past the end; ours refuses the read, so    */
        /*   the difference is knowable and is reported.                      */
        /*                                                                    */
        /* IT MUST BE CALLED BEFORE THE SHORTFALL DISAPPEARS.  On byte        */
        /* exhaustion the refill pads the window up past 24 bits, so by the   */
        /* time a read looks at JPEGBR_iCodeBits the padding has already made */
        /* the window look healthy.  Only the real-bit tally still knows.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBits     : How many bits the caller is about to take.         */
        /*     sWanted   : What was being read, for the reason text.          */
        /*     sReason   : Receives "" when the read may proceed, or the      */
        /*                 truncation message.                                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when the caller may proceed; false when the   */
        /*                 request reaches past a truncated file's real data. */
        /*--------------------------------------------------------------------*/

        private bool JPEGBR_TryCheckRealBits(int iBits, string sWanted, out string sReason)
        {
            /* Stays "" unless the refusal below replaces it. */
            sReason = "";

            if (JPEGBR_bTruncated && iBits > JPEGBR_iRealBits)
            {   /* The request reaches past the last byte the file actually    */
                /* held, in a stream that never met a marker. The refill has   */
                /* already padded the window with zeroes, so without this      */
                /* check the read would quietly succeed and hand back          */
                /* padding as data -- which is precisely how a truncated       */
                /* JPEG decodes to a half-image with no complaint anywhere.    */
                sReason = "JPEG: the entropy data ended while reading " + sWanted +
                          ", with no marker to end it; the file is truncated";
                return(false);
            }

            /* Either the bits are real, or a marker ended the stream legally   */
            /* and padding is the correct answer.                               */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_SpendRealBits:                                              */
        /*                                                                    */
        /* Debits the real-bit tally when bits are consumed.                  */
        /*                                                                    */
        /* Floors at zero rather than going negative, because once the window */
        /* is into its padding every further read is spending nothing real,   */
        /* and the tally is kept a count of real bits left.  A negative count */
        /* would not change the truncation test above -- a request of any     */
        /* bits already exceeds zero, so it is refused either way -- but it   */
        /* would stop meaning anything.                                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBits  : How many bits were just taken from the window.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void   : The tally is reduced.                                 */
        /*--------------------------------------------------------------------*/

        private void JPEGBR_SpendRealBits(int iBits)
        {
            if (JPEGBR_iRealBits > iBits)
            {   /* Still some real data left in the window. */
                JPEGBR_iRealBits = JPEGBR_iRealBits - iBits;
            }
            else
            {   /* Spent everything real that was buffered. */
                JPEGBR_iRealBits = 0;
            }
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBR_TryReportStarved:                                           */
        /*                                                                    */
        /* Decides what a request the window cannot satisfy AT ALL means.     */
        /*                                                                    */
        /* Reached only when the refill could not bring the window up to the  */
        /* requested width, which after a successful refill means the stream  */
        /* has stalled on a marker and the caller is reading past it, which   */
        /* this reader takes for the encoder's padding (the class's WHY THERE */
        /* ARE TWO BIT COUNTS box says this cannot be proved).  The truncated */
        /* case is caught earlier, by JPEGBR_TryCheckRealBits, because it has */
        /* to be checked BEFORE the padding makes the shortfall invisible.    */
        /*                                                                    */
        /* A scan whose data stops at a marker early -- at once, even, with   */
        /* no entropy bytes at all -- therefore reads on as zero bits, and    */
        /* such a file decodes.  That is stb's behaviour, inherited:          */
        /* stbi__grow_buffer_unsafe sets its no-more flag at a marker and     */
        /* shifts in zeroes from then on.                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     sWanted   : What was being read, for the reason text.          */
        /*     sReason   : Receives "" when the stall is tolerated, or the    */
        /*                 truncation message.                                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when the caller should carry on with zeroes;  */
        /*                 false when the file is truncated.                  */
        /*--------------------------------------------------------------------*/

        private bool JPEGBR_TryReportStarved(string sWanted, out string sReason)
        {
            /* Stays "" unless the refusal below replaces it. */
            sReason = "";

            if (JPEGBR_bTruncated)
            {   /* The data ended without a marker: the file is incomplete. */
                sReason = "JPEG: the entropy data ended while reading " + sWanted +
                          ", with no marker to end it; the file is truncated";
                return(false);
            }

            /* A marker ended the stream: the shortfall is tolerated as the    */
            /* encoder's padding, and the out values the callers already set   */
            /* are already zero.                                               */
            return(true);
        }
    }

    /*------------------------------------------------------------------------*/
    /* JPEGOPT_clsEncodeOptions:                                              */
    /* What a caller may ask of JPEG_TryEncode.  A null options argument is   */
    /* legal and means the defaults, as this library has no overloads to      */
    /* carry optional arguments.                                              */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGOPT_clsEncodeOptions
    {
        public int JPEGOPT_iQuality;                     // 1 to 100 on libjpeg's scale for Annex K tables; 0 means the default
        public int JPEGOPT_iSubsampling;                 // JPEG_SUBSAMPLE_444 / _422 / _420
    }

    /*------------------------------------------------------------------------*/
    /* JPEGET_clsEncoderTables:                                               */
    /* One component class's expanded Huffman codes -- DC and AC, code and    */
    /* length per symbol.                                                     */
    /*                                                                        */
    /* WHY A TYPE RATHER THAN FOUR ARGUMENTS OR A BOOLEAN.  The block coder   */
    /* needs four parallel arrays and they are only ever used as a set, so    */
    /* passing them individually is four chances to hand it a luma DC table   */
    /* beside a chroma AC one -- a file that decodes to plausible rubbish in  */
    /* the color planes alone.  A boolean `bChroma` would be worse still:     */
    /* it hides a lookup inside the callee and makes the call site say        */
    /* nothing about which tables are in play.  A named pair says it at the   */
    /* call site, so a mismatch would have to be written there to happen.     */
    /*------------------------------------------------------------------------*/

    public sealed class JPEGET_clsEncoderTables
    {
        public int[] JPEGET_arrDcCode;                   // DC symbol -> code bits
        public int[] JPEGET_arrDcSize;                   // DC symbol -> code length; 0 means the table defines none
        public int[] JPEGET_arrAcCode;                   // AC symbol -> code bits
        public int[] JPEGET_arrAcSize;                   // AC symbol -> code length; 0 means the table defines none
    }

    /*-----------------------------------------------------------------------------*/
    /* JPEGBW_clsBitWriter:                                                        */
    /* The entropy stream's bit sink: packs codes MSB first and stuffs the         */
    /* zero byte that a literal 0xFF requires.                                     */
    /*                                                                             */
    /* IT IS THE MIRROR OF JPEGBR_clsBitReader AND IS DELIBERATELY NOT ITS INVERSE */
    /* IN CODE.  The reader keeps a left-aligned 32-bit window so a code of        */
    /* unknown length can be compared without shifting; a writer always KNOWS      */
    /* the length it is emitting, so it needs no window at all -- just an          */
    /* accumulator and a count.                                                    */
    /*                                                                             */
    /* BYTE STUFFING IS THE PART THAT MUST NOT BE FORGOTTEN.  Any 0xFF that        */
    /* falls out of the entropy stream has to be followed by a literal 0x00,       */
    /* because 0xFF begins a marker everywhere else in the format.  Omitting       */
    /* it produces a file that decodes correctly right up to the first 0xFF        */
    /* byte.                                                                       */
    /*                                                                             */
    /* THE FLUSH PADS WITH ONE-BITS, not zeroes.  The standard assigns no symbol   */
    /* a code word of all one-bits, so a segment's padding of ones cannot be read  */
    /* as a valid code -- as libjpeg-turbo's jchuff.c states it; T.81 itself is    */
    /* not opened here.                                                            */
    /*                                                                             */
    /* WHOLE CODES AT A TIME, AND BYTES IN RUNS.  A code goes into the             */
    /* accumulator in one shift, not a bit at a time, and the bytes it completes   */
    /* gather in a small stage of the writer's own; the stage goes to the sink in  */
    /* ONE write when it nears full, and at the flush.  So the sink's room is      */
    /* checked once a run of a few hundred bytes rather than once a byte -- the    */
    /* entropy coder calls this for every code and every coefficient's bits, so    */
    /* the per-bit loop and the per-byte write were its largest cost after the     */
    /* arithmetic.  The bytes are the same either way; only WHEN they reach the    */
    /* sink changes, which is why the flush is the one point at which the sink     */
    /* holds them all.                                                             */
    /*-----------------------------------------------------------------------------*/

    public sealed class JPEGBW_clsBitWriter
    {
        /*--------------------------------------------------------------------*/
        /* The stage's size and its headroom -- documentation table.  One     */
        /* JPEGBW_WriteBits takes at most JPEGBW_MAX_BITS bits, which with    */
        /* the seven a byte can leave pending complete at most four bytes,    */
        /* each of which can be 0xFF and carry its stuffed zero: eight.       */
        /*--------------------------------------------------------------------*/

        private const int JPEGBW_STAGE_BYTES    = 512;        // bytes gathered before they go to the sink in one write
        private const int JPEGBW_STAGE_HEADROOM = 8;          // the most bytes one JPEGBW_WriteBits can add to the stage
        private const int JPEGBW_MAX_BITS       = 32;         // the longest value one JPEGBW_WriteBits takes
        private const int JPEGBW_CHUNK_BITS     = 16;         // taken into the accumulator at most this many at a time, so pending bits plus a chunk fit 32

        private BYTEW_clsWriter JPEGBW_bwSink;                // where finished bytes go
        private uint            JPEGBW_uAccumulator;          // the bits not yet whole, right-aligned; fewer than eight between calls
        private int             JPEGBW_iBitCount;             // how many of them there are
        private byte[]          JPEGBW_arrStage;              // finished bytes, stuffing included, not yet in the sink; JPEGBW_STAGE_BYTES long
        private int             JPEGBW_iStageCount;           // how many of them there are

        /*--------------------------------------------------------------------*/
        /* JPEGBW_clsBitWriter (constructor):                                 */
        /*                                                                    */
        /* Binds the writer to the byte sink the finished stream goes into.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwSink : the writer that receives the stuffed bytes.  Not      */
        /*              checked here; a null one throws at the first run      */
        /*              handed to it.                                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     JPEGBW_clsBitWriter : ready to accept bits.                    */
        /*--------------------------------------------------------------------*/

        public JPEGBW_clsBitWriter(BYTEW_clsWriter bwSink)
        {
            /* The sink, an empty accumulator, and an empty stage -- made once   */
            /* per writer, which is once per encode, and small.                  */
            JPEGBW_bwSink       = bwSink;
            JPEGBW_uAccumulator = 0;
            JPEGBW_iBitCount    = 0;
            JPEGBW_arrStage     = new byte[JPEGBW_STAGE_BYTES];
            JPEGBW_iStageCount  = 0;
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBW_WriteBits:                                                  */
        /*                                                                    */
        /* Appends the low iCount bits of iValue, most significant first.     */
        /* Whole bytes go to the writer's stage as they form, each 0xFF with  */
        /* its stuffed zero, and the stage to the sink when it nears full.    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iValue : the bits, in the low iCount positions; any above them */
        /*              are ignored.                                          */
        /*     iCount : how many to take, up to JPEGBW_MAX_BITS; zero or      */
        /*              fewer does nothing (the DC coder writes no magnitude  */
        /*              bits at category zero at all, so it does not depend   */
        /*              on that), and more is taken as JPEGBW_MAX_BITS.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void   : the bits are taken; a stage that went to the sink can */
        /*              throw where the sink refuses (a fixed writer full).   */
        /*--------------------------------------------------------------------*/

        public void JPEGBW_WriteBits(int iValue, int iCount)
        {
            uint uChunk;
            int  iTake;
            int  iByte;

            if (iCount <= 0)
            {   /* Nothing to take. */
                return;
            }

            if (iCount > JPEGBW_MAX_BITS)
            {   /* More than an int holds: taken as the whole int. */
                iCount = JPEGBW_MAX_BITS;
            }

            if (JPEGBW_iStageCount > JPEGBW_STAGE_BYTES - JPEGBW_STAGE_HEADROOM)
            {   /* The stage might not hold what this call completes: it goes   */
                /* to the sink first, so the stores below never need a check.   */
                Jpegbw_Commit();
            }

            while (iCount > 0)
            {   /* One chunk of up to JPEGBW_CHUNK_BITS bits per iteration,   */
                /* the highest first -- once, for every code JPEG writes.     */
                /* The chunk keeps pending bits plus new ones within 32, so   */
                /* the shift below cannot lose a bit off the top.             */
                iTake = iCount;

                if (iTake > JPEGBW_CHUNK_BITS)
                {   /* A value longer than one chunk: its top part first. */
                    iTake = JPEGBW_CHUNK_BITS;
                }

                /* The chunk's bits, taken from just below those still to come   */
                /* and masked to their width, then shifted in under the          */
                /* pending ones.                                                 */
                iCount = iCount - iTake;
                uChunk = ((uint)iValue >> iCount) & ((1u << iTake) - 1u);
                JPEGBW_uAccumulator = (JPEGBW_uAccumulator << iTake) | uChunk;
                JPEGBW_iBitCount    = JPEGBW_iBitCount + iTake;

                while (JPEGBW_iBitCount >= 8)
                {   /* One whole byte per iteration, the oldest bits first:   */
                    /* the eight just below the newer pending ones.           */
                    JPEGBW_iBitCount = JPEGBW_iBitCount - 8;
                    iByte = (int)((JPEGBW_uAccumulator >> JPEGBW_iBitCount) & 0xFFu);
                    JPEGBW_arrStage[JPEGBW_iStageCount] = (byte)iByte;
                    JPEGBW_iStageCount = JPEGBW_iStageCount + 1;

                    if (iByte == 0xFF)
                    {   /* A literal 0xFF must be followed by a zero, or the   */
                        /* decoder reads it as the start of a marker.          */
                        JPEGBW_arrStage[JPEGBW_iStageCount] = 0x00;
                        JPEGBW_iStageCount = JPEGBW_iStageCount + 1;
                    }
                }

                /* Only the pending bits stay: the whole bytes above them are   */
                /* in the stage, and clearing them keeps the next shift from    */
                /* carrying them off the top.                                   */
                JPEGBW_uAccumulator = JPEGBW_uAccumulator & ((1u << JPEGBW_iBitCount) - 1u);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpegbw_Commit:                                                     */
        /*                                                                    */
        /* Hands the stage's bytes to the sink in one write and empties it.   */
        /* The sink checks its room once for the whole run -- the point of    */
        /* the stage -- and a fixed sink too full to take it throws           */
        /* (BYTEW_Reserve's InvalidOperationException) before any byte of the */
        /* run is placed, which the encoder answers as an output buffer too   */
        /* small.                                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the stage is empty and its bytes are in the sink.       */
        /*--------------------------------------------------------------------*/

        private void Jpegbw_Commit()
        {
            /* The run in one write (an empty one writes nothing), then the   */
            /* stage starts again from its beginning.                         */
            JPEGBW_bwSink.BYTEW_WriteBytes(JPEGBW_arrStage, 0, JPEGBW_iStageCount);
            JPEGBW_iStageCount = 0;
        }

        /*--------------------------------------------------------------------*/
        /* JPEGBW_Flush:                                                      */
        /*                                                                    */
        /* Pads the final partial byte with one-bits, then hands everything   */
        /* still staged to the sink.                                          */
        /*                                                                    */
        /* CALLING THIS IS NOT OPTIONAL.  Up to seven coded bits can be       */
        /* sitting in the accumulator when the last block finishes, and they  */
        /* are real data -- losing them truncates the last MCU of every image */
        /* whose bit count is not a multiple of eight, which is nearly all of */
        /* them.  And the stage can hold hundreds of finished bytes the sink  */
        /* has not yet seen: until the flush, the sink is not the stream.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the sink holds every coded bit; a fixed sink too full   */
        /*            to take the last run throws, as Jpegbw_Commit says.     */
        /*--------------------------------------------------------------------*/

        public void JPEGBW_Flush()
        {
            if (JPEGBW_iBitCount > 0)
            {   /* A part-formed byte: padded with ones, as the type's comment   */
                /* says, up to the byte's end; WriteBits then stages it and      */
                /* stuffs it if it became 0xFF.                                  */
                JPEGBW_WriteBits((1 << (8 - JPEGBW_iBitCount)) - 1,
                                 8 - JPEGBW_iBitCount);
            }

            /* Every staged byte to the sink. */
            Jpegbw_Commit();
        }
    }

    /*------------------------------------------------------------------------*/
    /* JPEG_clsCodec:                                                         */
    /* Static-only.  The marker layer, the header reader, and every pixel     */
    /* path above them: entropy decode, the IDCT, color and upsampling.       */
    /*------------------------------------------------------------------------*/

    public static class JPEG_clsCodec
    {
        /* The store-based scan walks' discard block: 64 samples a component   */
        /* already supplied is decoded into and dropped -- one per thread,     */
        /* made at its first use, so no walk allocates it per call.            */
        [ThreadStatic]
        private static short[] Jpeg_arrDiscardBlock;   // JPEG_BLOCK_SAMPLES coefficients, contents never read

        [ThreadStatic]
        private static int[] Jpeg_aiIdctWork;          // JPEG_BLOCK_SAMPLES ints: the IDCT's first-pass output, every element written before it is read; made once per thread

        [ThreadStatic]
        private static JPEGTS_clsTableStore Jpeg_tsDecodeTables; // the decode's tables object when its caller passes none; made once per thread by JPEGTS_Create

        /*--------------------------------------------------------------------*/
        /* MARKERS.  Only the second byte is given; every one of these is     */
        /* preceded by 0xFF in the file.                                      */
        /*                                                                    */
        /* THE VALUES ARE NOT ARBITRARY and the groupings matter more than    */
        /* the individual numbers.  0xC0 to 0xCF are the frame and table      */
        /* markers, with 0xC4 (DHT), 0xC8 (reserved) and 0xCC (DAC) carved    */
        /* out of the run; everything else in that range is a START OF FRAME  */
        /* whose low bits say which compression the frame uses.  That is why  */
        /* JPEG_IsUnsupportedFrame tests a range rather than a list (where    */
        /* JPEG_IsStartOfFrame names the three frames it takes), and why the  */
        /* refusals below can name the exact coding a file asked for.         */
        /*--------------------------------------------------------------------*/

        public const int JPEG_MARKER_SOI  = 0xD8;        // start of image; two bytes, no segment
        public const int JPEG_MARKER_EOI  = 0xD9;        // end of image; two bytes, no segment
        public const int JPEG_MARKER_SOS  = 0xDA;        // start of scan; entropy-coded data follows the segment
        public const int JPEG_MARKER_DQT  = 0xDB;        // define quantisation table(s)
        public const int JPEG_MARKER_DNL  = 0xDC;        // define number of lines; the deferred-height form
        public const int JPEG_MARKER_DRI  = 0xDD;        // define restart interval
        public const int JPEG_MARKER_DHT  = 0xC4;        // define Huffman table(s)
        public const int JPEG_MARKER_DAC  = 0xCC;        // define arithmetic coding conditioning -- not supported
        public const int JPEG_MARKER_COM  = 0xFE;        // comment
        public const int JPEG_MARKER_TEM  = 0x01;        // temporary private use; two bytes, no segment

        public const int JPEG_MARKER_SOF0 = 0xC0;        // baseline DCT, Huffman
        public const int JPEG_MARKER_SOF1 = 0xC1;        // extended sequential DCT, Huffman
        public const int JPEG_MARKER_SOF2 = 0xC2;        // progressive DCT, Huffman

        public const int JPEG_MARKER_APP0  = 0xE0;       // first of the sixteen application segments
        public const int JPEG_MARKER_APP14 = 0xEE;       // the Adobe one, which carries the color transform
        public const int JPEG_MARKER_APP15 = 0xEF;       // last of the sixteen

        public const int JPEG_MARKER_RST0 = 0xD0;        // first of the eight restart markers; two bytes, no segment
        public const int JPEG_MARKER_RST7 = 0xD7;        // last of the eight

        /*--------------------------------------------------------------------*/
        /* The two bytes that are never markers.                              */
        /*                                                                    */
        /* 0xFF00 is a STUFFED BYTE -- inside entropy-coded data a literal    */
        /* 0xFF is written as 0xFF 0x00 so it cannot be mistaken for a        */
        /* marker -- and 0xFFFF is fill.  Neither ends a marker scan.         */
        /*--------------------------------------------------------------------*/

        public const int JPEG_MARKER_STUFF = 0x00;       // 0xFF 0x00 is a literal 0xFF in entropy data
        public const int JPEG_MARKER_FILL  = 0xFF;       // a run of 0xFF before a marker is legal padding
        public const int JPEG_MARKER_NONE  = -1;         // no marker found; not a value the file can hold

        /*--------------------------------------------------------------------*/
        /* Structural sizes.                                                  */
        /*--------------------------------------------------------------------*/

        private const int JPEG_SEGMENT_LENGTH_BYTES = 2;  // the big-endian length that opens a segment, and includes itself
        private const int JPEG_BLOCK_SAMPLES        = 64; // an 8x8 DCT block
        private const int JPEG_HUFFMAN_LENGTHS      = 16; // codes are 1 to 16 bits long, so DHT gives sixteen counts
        private const int JPEG_MAX_SYMBOLS          = 256;// a Huffman table defines at most this many symbols

        private const int JPEG_MAX_QUANT_TABLES = 4;     // Tq is two bits wide
        private const int JPEG_MAX_HUFF_TABLES  = 4;     // Th is two bits wide
        private const int JPEG_MAX_COMPONENTS   = 4;     // the format allows more; this decoder accepts only 1, 3 or 4

        private const int JPEG_HUFFMAN_CLASS_DC = 0;     // Tc = 0: the table codes DC magnitude widths
        private const int JPEG_HUFFMAN_CLASS_AC = 1;     // Tc = 1: the table codes AC run/width pairs, and gets a fast-AC accelerator

        private const int JPEG_SOS_FIXED_BYTES = 4;      // SOS payload beyond its per-component pairs: the count byte plus Ss, Se and AhAl
        private const int JPEG_MAX_SPECTRAL    = 63;     // last coefficient index in a block, so the largest legal Ss or Se
        private const int JPEG_MAX_APPROX      = 13;     // largest Ah or Al accepted, stb's own cap in stbi__process_scan_header

        private const int JPEG_MIN_SOF_LENGTH = 11;          // 8 fixed bytes plus one three-byte component
        private const int JPEG_SOF_FIXED_BYTES = 8;          // length, precision, height, width, component count
        private const int JPEG_SOF_BYTES_PER_COMPONENT = 3;  // component id, packed H/V factors, quantisation selector

        private const int JPEG_SUPPORTED_PRECISION = 8;  // 12-bit is legal and is not supported here; see Jpeg_TryParseSof

        private const int JPEG_SOF_MAX_SIDE = 65535;     // SOF's height and width are 16-bit fields, so the encoder refuses a side past this

        private const int JPEG_MAX_SAMPLING_FACTOR = 4;  // H and V are four bits but the specification caps them at 4

        private const int JPEG_RGB_COMPONENT_COUNT = 3;  // raw-RGB detection applies only to a three-component frame
        private const int JPEG_CMYK_COMPONENT_COUNT = 4; // CMYK and YCCK both carry four

        private const int JPEG_ADOBE_TRANSFORM_NONE  = 0; // APP14 transform 0: no transform -- RGB, or CMYK when four components
        private const int JPEG_ADOBE_TRANSFORM_YCCK  = 2; // APP14 transform 2: YCCK, which is YCbCr plus a K channel

        /*--------------------------------------------------------------------*/
        /* The component ids that mark a frame as carrying RGB directly       */
        /* rather than YCbCr, stb's test, in place of the conventional 1, 2,  */
        /* 3.  Which writers use them is not established here.                */
        /*--------------------------------------------------------------------*/

        private static readonly int[] JPEG_arrRgbComponentIds = new int[]
        {
            0x52,                                        // 'R'
            0x47,                                        // 'G'
            0x42                                         // 'B'
        };

        /*--------------------------------------------------------------------*/
        /* THE FAST HUFFMAN TABLE'S WIDTH.                                    */
        /*                                                                    */
        /* Transcoded from stb's FAST_BITS.  The idea is that most Huffman    */
        /* codes in a real JPEG are short, so a direct-mapped table indexed   */
        /* by the next nine bits resolves them in one lookup and only the     */
        /* long codes need the bit-by-bit walk.  Nine is stb's figure.        */
        /*                                                                    */
        /* THE ENTRIES ARE SIXTEEN BITS, NOT stb's EIGHT, so the              */
        /* not-accelerated flag can sit outside every symbol index.  A table  */
        /* defines up to 256 symbols, indices 0 to 255, so an eight-bit entry */
        /* has no value left for the flag.  stb uses 255, so in stb a table   */
        /* of all 256 symbols whose last one has a short code -- legal, if no */
        /* encoder writes it -- stores that symbol as the flag, and the slow  */
        /* walk, which starts past the fast width, never meets its code: the  */
        /* symbol decodes as another.  With the flag at 256 every symbol is   */
        /* stored as itself.  The table is 1 KiB per Huffman table.           */
        /*                                                                    */
        /* THIS TABLE IS BUILT AT DHT TIME, not when the bit reader first     */
        /* needs it, because it is a pure function of that segment.           */
        /*                                                                    */
        /* PUBLIC because JPEGBR_clsBitReader indexes the fast table and      */
        /* compares against the not-accelerated flag.                         */
        /*--------------------------------------------------------------------*/

        public const int JPEG_HUFFMAN_FAST_BITS = 9;                            // number of leading entropy bits selecting a fast-table entry
        public const int JPEG_HUFFMAN_FAST_SIZE = 1 << JPEG_HUFFMAN_FAST_BITS;  // one entry per fast prefix
        public const int JPEG_HUFFMAN_NOT_FAST  = 256;                          // the "walk it the slow way" flag in the fast table, one past the last symbol index

        /* The decode's table storage sizes: a JPEGTS_clsTableStore holds   */
        /* exactly this much, one row or record per table.                  */
        public const int JPEG_DECODE_QUANT_TABLES  = 4;                                                 // DQT's Tq is two bits: four quantisation tables
        public const int JPEG_DECODE_HUFF_TABLES   = 8;                                                 // four DC and four AC Huffman tables
        public const int JPEG_DECODE_QUANT_INTS    = JPEG_DECODE_QUANT_TABLES * 64;                     // every quantisation table's 64 ints
        public const int JPEG_DECODE_FAST_ENTRIES  = JPEG_DECODE_HUFF_TABLES * JPEG_HUFFMAN_FAST_SIZE;  // every table's fast lookup (and an AC table's fast-AC)
        public const int JPEG_DECODE_CODE_INTS     = JPEG_DECODE_HUFF_TABLES * 256;                     // every table's 256 canonical codes
        public const int JPEG_DECODE_VALUE_BYTES   = JPEG_DECODE_HUFF_TABLES * 256;                     // every table's 256 symbol values
        public const int JPEG_DECODE_SIZE_BYTES    = JPEG_DECODE_HUFF_TABLES * 257;                     // every table's 256 code lengths and terminator
        public const int JPEG_DECODE_MAXCODE_WORDS = JPEG_DECODE_HUFF_TABLES * 18;                      // every table's 18 per-length bounds (sixteen lengths plus two)
        public const int JPEG_DECODE_DELTA_INTS    = JPEG_DECODE_HUFF_TABLES * 17;                      // every table's 17 per-length offsets (sixteen lengths plus one)

        /*--------------------------------------------------------------------*/
        /* THE ZIG-ZAG ORDER, and it runs the direction people expect least.  */
        /*                                                                    */
        /* A DCT block is stored as 64 coefficients in zig-zag sequence --    */
        /* diagonally from the top-left corner -- because that puts the low   */
        /* frequencies first and the long run of zeroes last, which is what   */
        /* makes the entropy coding pay.  This table maps a ZIG-ZAG INDEX to  */
        /* a ROW-MAJOR INDEX: the decoder uses it to SCATTER incoming         */
        /* coefficients into a natural-order block, and the encoder's         */
        /* Jpeg_QuantizeToZigzag to gather them back out in zig-zag order.    */
        /*                                                                    */
        /* THE FIFTEEN TRAILING 63s ARE DELIBERATE and are stb's, not a       */
        /* transcription slip.  A corrupt file can run the coefficient index  */
        /* past 63 by up to fifteen; every one of those reads lands on the    */
        /* last coefficient instead of outside the array, so damaged input    */
        /* produces a wrong block rather than an exception.  This is the ONLY */
        /* line of defense: the block decoders test k between pairs and never */
        /* before the scatter, so shortening this table throws.               */
        /*--------------------------------------------------------------------*/

        private static readonly byte[] JPEG_arrDezigzag = new byte[]
        {
             0,  1,  8, 16,  9,  2,  3, 10,
            17, 24, 32, 25, 18, 11,  4,  5,
            12, 19, 26, 33, 40, 48, 41, 34,
            27, 20, 13,  6,  7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36,
            29, 22, 15, 23, 30, 37, 44, 51,
            58, 59, 52, 45, 38, 31, 39, 46,
            53, 60, 61, 54, 47, 55, 62, 63,
            63, 63, 63, 63, 63, 63, 63, 63,
            63, 63, 63, 63, 63, 63, 63
        };

        /* The inverse DCT's fixed-point scales and the level shift it undoes,   */
        /* then its twelve multipliers as constants; THE INVERSE DCT AND ITS     */
        /* CONSTANTS, below, says how each value follows from stb's decimal.     */
        private const int JPEG_IDCT_SCALE_BITS = 12;     // the constants are scaled by 1 << 12
        private const int JPEG_IDCT_PASS1_BITS = 10;     // first pass keeps 2 extra bits of precision, so shifts 12 - 2
        private const int JPEG_IDCT_PASS2_BITS = 17;     // second pass removes 12 + 2 from pass 1 + 3 from the two sqrt(8) scalings
        private const int JPEG_LEVEL_SHIFT     = 128;    // samples are coded centred on zero and stored centred on 128

        /* The forward DCT's fixed-point arithmetic -- the integer "slow but   */
        /* accurate" transform of the Independent JPEG Group's jfdctint.c --   */
        /* documentation table.  Each multiplier is its cosine product times   */
        /* 1 << JPEG_FDCT_CONST_BITS, rounded; the transform's output is the   */
        /* true DCT scaled up by 8, which the quantiser divides back out.      */
        private const int JPEG_FDCT_CONST_BITS = 13;     // the multipliers' fixed-point scale, 1 << 13
        private const int JPEG_FDCT_PASS1_BITS = 2;      // extra bits of precision the row pass keeps for the column pass
        private const int JPEG_FDCT_SCALE_OUT  = 3;      // the output's scale, 1 << 3 = 8, folded into each quantiser divisor
        private const int JPEG_FDCT_0_298631336 = 2446;  // FIX(0.298631336)
        private const int JPEG_FDCT_0_390180644 = 3196;  // FIX(0.390180644)
        private const int JPEG_FDCT_0_541196100 = 4433;  // FIX(0.541196100)
        private const int JPEG_FDCT_0_765366865 = 6270;  // FIX(0.765366865)
        private const int JPEG_FDCT_0_899976223 = 7373;  // FIX(0.899976223)
        private const int JPEG_FDCT_1_175875602 = 9633;  // FIX(1.175875602)
        private const int JPEG_FDCT_1_501321110 = 12299; // FIX(1.501321110)
        private const int JPEG_FDCT_1_847759065 = 15137; // FIX(1.847759065)
        private const int JPEG_FDCT_1_961570560 = 16069; // FIX(1.961570560)
        private const int JPEG_FDCT_2_053119869 = 16819; // FIX(2.053119869)
        private const int JPEG_FDCT_2_562915447 = 20995; // FIX(2.562915447)
        private const int JPEG_FDCT_3_072711026 = 25172; // FIX(3.072711026)

        /* The butterfly's twelve multipliers, each stb's decimal at 4096 times:   */
        /* stbi__f2f's (int)(x * 4096 + 0.5), the truncation toward zero, so a     */
        /* negative one is one above the nearest integer.                          */
        private const int JPEG_IDCT_C_0_541196  = 2217;    // f2f(0.5411961); even part: shared by inputs 2 and 6
        private const int JPEG_IDCT_C_N1_847759 = -7567;   // f2f(-1.847759065); even part: input 6's own term
        private const int JPEG_IDCT_C_0_765367  = 3135;    // f2f(0.765366865); even part: input 2's own term
        private const int JPEG_IDCT_C_1_175876  = 4816;    // f2f(1.175875602); odd part: shared by the two summed pairs
        private const int JPEG_IDCT_C_0_298631  = 1223;    // f2f(0.298631336); odd part: input 7
        private const int JPEG_IDCT_C_2_053120  = 8410;    // f2f(2.053119869); odd part: input 5
        private const int JPEG_IDCT_C_3_072711  = 12586;   // f2f(3.072711026); odd part: input 3
        private const int JPEG_IDCT_C_1_501321  = 6149;    // f2f(1.501321110); odd part: input 1
        private const int JPEG_IDCT_C_N0_899976 = -3685;   // f2f(-0.899976223); odd part: inputs 7 + 1
        private const int JPEG_IDCT_C_N2_562915 = -10497;  // f2f(-2.562915447); odd part: inputs 5 + 3
        private const int JPEG_IDCT_C_N1_961571 = -8034;   // f2f(-1.961570560); odd part: inputs 7 + 3
        private const int JPEG_IDCT_C_N0_390181 = -1597;   // f2f(-0.390180644); odd part: inputs 5 + 1

        /*--------------------------------------------------------------------*/
        /* Which resampler a component uses, chosen from its expansion        */
        /* factors.  An IDENTIFIER AND A SWITCH rather than a function        */
        /* pointer, which is what the source uses: this library prefers an    */
        /* explicit dispatch to a runtime-resolved one, and a                 */
        /* switch also keeps every call site's arguments visible at the point */
        /* they are passed.                                                   */
        /*--------------------------------------------------------------------*/

        private const int JPEG_RESAMPLE_ROW1    = 0;  // hs 1, vs 1: nothing to do
        private const int JPEG_RESAMPLE_ROW_V2  = 1;  // hs 1, vs 2: vertical only
        private const int JPEG_RESAMPLE_ROW_H2  = 2;  // hs 2, vs 1: horizontal only, the 4:2:2 chroma case
        private const int JPEG_RESAMPLE_ROW_HV2 = 3;  // hs 2, vs 2: both, the 4:2:0 chroma case
        private const int JPEG_RESAMPLE_GENERIC = 4;  // any other ratio: nearest neighbour

        private const int JPEG_LINE_BUFFER_SLACK = 3;    // a factor-four filter can write up to three samples past the visible width

        /* The color transform's fixed-point scale and chroma centre, then its    */
        /* four coefficients as constants -- each stb's decimal scaled as         */
        /* stbi__float2fixed does, (int)(x * 4096 + 0.5) shifted up eight bits,   */
        /* 20 fractional bits; THE COLOR TRANSFORM, below, gives the equations.   */
        private const int JPEG_YCBCR_FRACTION_BITS = 20;    // the working scale; results are shifted back down by this
        private const int JPEG_CHROMA_CENTRE       = 128;   // Cb and Cr are stored offset by half the range

        private const int JPEG_YCBCR_C_1_40200 = 1470208;   // float2fixed(1.40200): red's share of Cr
        private const int JPEG_YCBCR_C_0_71414 = 748800;    // float2fixed(0.71414): green's share of Cr, subtracted
        private const int JPEG_YCBCR_C_0_34414 = 360960;    // float2fixed(0.34414): green's share of Cb, subtracted
        private const int JPEG_YCBCR_C_1_77200 = 1858048;   // float2fixed(1.77200): blue's share of Cb

        /* The encoder's quality limits, its chroma subsampling modes, and the   */
        /* limits Annex K's tables set; THE ENCODER, FROM HERE DOWN, below,      */
        /* gives that half's lineage.                                            */
        public const int JPEG_QUALITY_MIN     = 1;         // heaviest quantisation the scaler will produce
        public const int JPEG_QUALITY_MAX     = 100;       // no quantisation beyond rounding
        public const int JPEG_QUALITY_DEFAULT = 90;        // what JPEG_DefaultEncodeOptions returns
        public const int JPEG_ENCODE_BLOCK_BOUND = 432;    // bytes an 8x8 block can code to at most: 64 x (16 + 11) bits, doubled for 0xFF stuffing
        public const int JPEG_ENCODE_HEADER_BOUND = 1024;  // bytes the markers and tables take at most (about 625 for color), with headroom

        public const int JPEG_SUBSAMPLE_444 = 0;         // no chroma subsampling; chroma planes are full size
        public const int JPEG_SUBSAMPLE_422 = 1;         // chroma halved horizontally
        public const int JPEG_SUBSAMPLE_420 = 2;         // chroma halved both ways

        private const int JPEG_QUALITY_PIVOT     = 50;   // the quality the Annex K table is stated at
        private const int JPEG_QUANT_ENTRY_MAX   = 255;  // an 8-bit DQT entry cannot exceed this
        private const int JPEG_DC_CATEGORY_MAX   = 11;   // Annex K's DC table defines categories 0 to 11
        private const int JPEG_AC_SYMBOL_EOB     = 0x00; // end of block: every remaining coefficient is zero
        private const int JPEG_AC_SYMBOL_ZRL     = 0xF0; // sixteen zeroes, named as one symbol
        private const int JPEG_MAX_ZERO_RUN      = 16;   // the run a ZRL stands for

        /*--------------------------------------------------------------------*/
        /* Annex K.1: the luminance quantisation table, NATURAL (row-major)   */
        /* order, stated at quality 50.  Jpeg_ScaleQuantTable derives every   */
        /* other quality from it.                                             */
        /*                                                                    */
        /* NATURAL ORDER, NOT ZIG-ZAG, and the distinction matters twice: the */
        /* quantise step indexes it by natural position, and the DQT segment  */
        /* must WRITE it in zig-zag order.  Storing it one way and converting */
        /* at the one place that needs the other is what stops the two uses   */
        /* disagreeing.                                                       */
        /*--------------------------------------------------------------------*/

        private static readonly int[] JPEG_arrQuantLumaBase = new int[]
        {
            16, 11, 10, 16,  24,  40,  51,  61,           // the top row: vertical frequency 0, horizontal rising to the right
            12, 12, 14, 19,  26,  58,  60,  55,
            14, 13, 16, 24,  40,  57,  69,  56,
            14, 17, 22, 29,  51,  87,  80,  62,
            18, 22, 37, 56,  68, 109, 103,  77,
            24, 35, 55, 64,  81, 104, 113,  92,
            49, 64, 78, 87, 103, 121, 120, 101,
            72, 92, 95, 98, 112, 100, 103,  99            // the bottom row: the highest vertical frequency
        };

        /*--------------------------------------------------------------------*/
        /* Annex K.3 and K.5: the specification's luminance Huffman tables.   */
        /* BITS[i] is how many codes have length i+1; VALS lists the symbols  */
        /* in increasing code order.  These two arrays ARE the DHT segment's  */
        /* payload, so they are written to the file verbatim as well as being */
        /* expanded into per-symbol codes.                                    */
        /*--------------------------------------------------------------------*/

        private static readonly byte[] JPEG_arrDcLumaBits = new byte[]
        {
            0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0
        };

        private static readonly byte[] JPEG_arrDcLumaVals = new byte[]
        {
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11          // DC categories, in code order
        };

        private static readonly byte[] JPEG_arrAcLumaBits = new byte[]
        {
            0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 0x7D
        };

        private static readonly byte[] JPEG_arrAcLumaVals = new byte[]
        {
            0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12,
            0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
            0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08,
            0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0,
            0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16,
            0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
            0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39,
            0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
            0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
            0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
            0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79,
            0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
            0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98,
            0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
            0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6,
            0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5,
            0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4,
            0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
            0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA,
            0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
            0xF9, 0xFA
        };

        /*--------------------------------------------------------------------*/
        /* Annex K.2, K.4 and K.6: the CHROMINANCE tables.                    */
        /*                                                                    */
        /* THESE AND THE LUMINANCE ONES ABOVE MATCH stb_image_write.h's       */
        /* tables (2c980bb5, lines 1400 to 1466); Annex K itself was not      */
        /* opened.  Note stb's BITS arrays carry a LEADING ZERO BYTE, whose   */
        /* reason its source does not give; it writes them to the file as     */
        /* `nrcodes + 1`, past that byte.  The arrays here are the sixteen    */
        /* real counts, so the leading byte is dropped.                       */
        /* Copying stb's arrays verbatim would put a spurious zero at the     */
        /* front and shift every code length by one -- with these sixteen-    */
        /* count writes an AC table would also lose its last count while      */
        /* still writing every symbol, so its DHT would no longer agree with  */
        /* itself; either way the file would not decode as written.           */
        /*                                                                    */
        /* THE CHROMA QUANTISATION TABLE IS COARSER THAN LUMA'S over most of  */
        /* the block, and that is the point of it rather than an accident:    */
        /* the eye resolves brightness far better than color, so most of its  */
        /* entries sit at 99 and the whole lower-right quadrant is flat,      */
        /* where luma's climb more gradually -- though a few of luma's, up to */
        /* 121, are coarser still.  A file that used the luma table for       */
        /* chroma would be correct and, for most pictures, larger and no      */
        /* better to look at; what it costs depends on the picture.           */
        /*--------------------------------------------------------------------*/

        private static readonly int[] JPEG_arrQuantChromaBase = new int[]
        {
            17, 18, 24, 47, 99, 99, 99, 99,
            18, 21, 26, 66, 99, 99, 99, 99,
            24, 26, 56, 99, 99, 99, 99, 99,
            47, 66, 99, 99, 99, 99, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99,
            99, 99, 99, 99, 99, 99, 99, 99
        };

        private static readonly byte[] JPEG_arrDcChromaBits = new byte[]
        {
            0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0
        };

        private static readonly byte[] JPEG_arrDcChromaVals = new byte[]
        {
            0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11
        };

        private static readonly byte[] JPEG_arrAcChromaBits = new byte[]
        {
            0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 0x77
        };

        private static readonly byte[] JPEG_arrAcChromaVals = new byte[]
        {
            0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21,
            0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
            0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
            0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0,
            0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34,
            0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
            0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38,
            0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
            0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
            0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
            0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78,
            0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
            0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96,
            0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5,
            0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4,
            0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3,
            0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2,
            0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
            0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9,
            0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
            0xF9, 0xFA
        };

        /*--------------------------------------------------------------------*/
        /* THE FORWARD COLOR TRANSFORM'S COEFFICIENTS.                        */
        /*                                                                    */
        /* WRITTEN AS THE TRANSFORM'S OWN DECIMALS.  The IDCT's twelve        */
        /* constants and the forward transform's cosine factors, above, are   */
        /* DERIVED -- a real number scaled by a power of two and truncated -- */
        /* so each is written as its integer beside the decimal it came from. */
        /* These nine are not derived from anything here: they are the        */
        /* transform's own numbers, as stb_image_write.h's forward transform  */
        /* prints them (2c980bb5, lines 1545 to 1547).                        */
        /*                                                                    */
        /* THE DECODER'S INVERSE IS NOT THEIR EXACT MATHEMATICAL INVERSE and  */
        /* that is expected: it works in 20-bit fixed point and truncates the */
        /* green Cb term (Jpeg_YCbCrToRgbRowAt's header).  So a round trip    */
        /* through both loses a little.                                       */
        /*--------------------------------------------------------------------*/

        private const double JPEG_RGB_TO_Y_RED    =  0.29900;       // red's share of Y
        private const double JPEG_RGB_TO_Y_GREEN  =  0.58700;       // green's share of Y
        private const double JPEG_RGB_TO_Y_BLUE   =  0.11400;       // blue's share of Y
        private const double JPEG_RGB_TO_CB_RED   = -0.16874;       // red's share of Cb
        private const double JPEG_RGB_TO_CB_GREEN = -0.33126;       // green's share of Cb
        private const double JPEG_RGB_TO_CB_BLUE  =  0.50000;       // blue's share of Cb
        private const double JPEG_RGB_TO_CR_RED   =  0.50000;       // red's share of Cr
        private const double JPEG_RGB_TO_CR_GREEN = -0.41869;       // green's share of Cr
        private const double JPEG_RGB_TO_CR_BLUE  = -0.08131;       // blue's share of Cr

        /* The same nine shares in FIXED POINT, as the encoder's color         */
        /* conversion uses them (the IJG's jccolor.c): each share times        */
        /* 1 << JPEG_RGB_FIX_BITS, rounded; the double shares above are what   */
        /* they were made from, and nothing else reads those now --            */
        /* documentation table.                                                */
        private const int JPEG_RGB_FIX_BITS      = 16;      // the fixed-point scale, 1 << 16
        private const int JPEG_RGB_FIX_HALF      = 32768;   // a half at that scale, for rounding
        private const int JPEG_RGB_FIX_Y_RED     = 19595;   // FIX(0.29900)
        private const int JPEG_RGB_FIX_Y_GREEN   = 38470;   // FIX(0.58700)
        private const int JPEG_RGB_FIX_Y_BLUE    = 7471;    // FIX(0.11400)
        private const int JPEG_RGB_FIX_CB_RED    = 11059;   // FIX(0.16874), subtracted
        private const int JPEG_RGB_FIX_CB_GREEN  = 21709;   // FIX(0.33126), subtracted
        private const int JPEG_RGB_FIX_HALF_SHARE = 32768;  // FIX(0.50000): blue's share of Cb, red's of Cr
        private const int JPEG_RGB_FIX_CR_GREEN  = 27439;   // FIX(0.41869), subtracted
        private const int JPEG_RGB_FIX_CR_BLUE   = 5329;    // FIX(0.08131), subtracted

        /*--------------------------------------------------------------------*/
        /* Per-symbol code and length -- the tables above in the per-symbol   */
        /* form the entropy coder looks up, written out as data below.        */
        /* Index is the SYMBOL; a length of zero means the table defines no   */
        /* code for it, which the encoder treats as a fault rather than       */
        /* emitting nothing.  (No forward cosine table: the forward DCT is    */
        /* integer, Jpeg_ForwardDct, its multipliers the JPEG_FDCT_* above.)  */
        /*--------------------------------------------------------------------*/

        /* The encoder's per-symbol codes and lengths -- documentation table.   */
        /* THE ENCODE CODES AND LENGTHS ARE DATA, NEVER BUILT AT RUN TIME:      */
        /* each is the Annex K table above expanded per symbol by the           */
        /* canonical assignment of T.81 Annex C (codes counted up within a      */
        /* length, doubled between lengths), generated once outside the         */
        /* program -- and every                                                 */
        /* one of the 256 symbols written, a length of 0 marking a symbol the   */
        /* table does not code.  Nothing writes them.                           */
        private static readonly int[] JPEG_aiEncodeLumaDcCode =  // Luma DC codes, symbols 0-11, all 256 symbols
        {
            0x0000, 0x0002, 0x0003, 0x0004, 0x0005, 0x0006, 0x000E, 0x001E, 0x003E, 0x007E, 0x00FE, 0x01FE,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000
        };
        private static readonly int[] JPEG_aiEncodeLumaDcSize =  // Luma DC code lengths, symbols 0-11, all 256 symbols
        {
            2, 3, 3, 3, 3, 3, 4, 5, 6, 7, 8, 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
        };
        private static readonly int[] JPEG_aiEncodeLumaAcCode =  // Luma AC codes, symbols 0x00-0xFA, all 256 symbols
        {
            0x000A, 0x0000, 0x0001, 0x0004, 0x000B, 0x001A, 0x0078, 0x00F8, 0x03F6, 0xFF82, 0xFF83, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x000C, 0x001B, 0x0079, 0x01F6, 0x07F6, 0xFF84, 0xFF85,
            0xFF86, 0xFF87, 0xFF88, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x001C, 0x00F9, 0x03F7,
            0x0FF4, 0xFF89, 0xFF8A, 0xFF8B, 0xFF8C, 0xFF8D, 0xFF8E, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x003A, 0x01F7, 0x0FF5, 0xFF8F, 0xFF90, 0xFF91, 0xFF92, 0xFF93, 0xFF94, 0xFF95, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x003B, 0x03F8, 0xFF96, 0xFF97, 0xFF98, 0xFF99, 0xFF9A,
            0xFF9B, 0xFF9C, 0xFF9D, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x007A, 0x07F7, 0xFF9E,
            0xFF9F, 0xFFA0, 0xFFA1, 0xFFA2, 0xFFA3, 0xFFA4, 0xFFA5, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x007B, 0x0FF6, 0xFFA6, 0xFFA7, 0xFFA8, 0xFFA9, 0xFFAA, 0xFFAB, 0xFFAC, 0xFFAD, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x00FA, 0x0FF7, 0xFFAE, 0xFFAF, 0xFFB0, 0xFFB1, 0xFFB2,
            0xFFB3, 0xFFB4, 0xFFB5, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x01F8, 0x7FC0, 0xFFB6,
            0xFFB7, 0xFFB8, 0xFFB9, 0xFFBA, 0xFFBB, 0xFFBC, 0xFFBD, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x01F9, 0xFFBE, 0xFFBF, 0xFFC0, 0xFFC1, 0xFFC2, 0xFFC3, 0xFFC4, 0xFFC5, 0xFFC6, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x01FA, 0xFFC7, 0xFFC8, 0xFFC9, 0xFFCA, 0xFFCB, 0xFFCC,
            0xFFCD, 0xFFCE, 0xFFCF, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x03F9, 0xFFD0, 0xFFD1,
            0xFFD2, 0xFFD3, 0xFFD4, 0xFFD5, 0xFFD6, 0xFFD7, 0xFFD8, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x03FA, 0xFFD9, 0xFFDA, 0xFFDB, 0xFFDC, 0xFFDD, 0xFFDE, 0xFFDF, 0xFFE0, 0xFFE1, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x07F8, 0xFFE2, 0xFFE3, 0xFFE4, 0xFFE5, 0xFFE6, 0xFFE7,
            0xFFE8, 0xFFE9, 0xFFEA, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0xFFEB, 0xFFEC, 0xFFED,
            0xFFEE, 0xFFEF, 0xFFF0, 0xFFF1, 0xFFF2, 0xFFF3, 0xFFF4, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x07F9, 0xFFF5, 0xFFF6, 0xFFF7, 0xFFF8, 0xFFF9, 0xFFFA, 0xFFFB, 0xFFFC, 0xFFFD, 0xFFFE, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000
        };
        private static readonly int[] JPEG_aiEncodeLumaAcSize =  // Luma AC code lengths, symbols 0x00-0xFA, all 256 symbols
        {
            4, 2, 2, 3, 4, 5, 7, 8, 10, 16, 16, 0, 0, 0, 0, 0, 0, 4, 5, 7, 9, 11, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 5, 8, 10, 12, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            0, 6, 9, 12, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0, 0, 6, 10, 16, 16, 16, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 7, 11, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            0, 7, 12, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0, 0, 8, 12, 16, 16, 16, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 9, 15, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            0, 9, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0, 0, 9, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 10, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            0, 10, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0, 0, 11, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            11, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0
        };
        private static readonly int[] JPEG_aiEncodeChromaDcCode =  // Chroma DC codes, symbols 0-11, all 256 symbols
        {
            0x0000, 0x0001, 0x0002, 0x0006, 0x000E, 0x001E, 0x003E, 0x007E, 0x00FE, 0x01FE, 0x03FE, 0x07FE,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000
        };
        private static readonly int[] JPEG_aiEncodeChromaDcSize =  // Chroma DC code lengths, symbols 0-11, all 256 symbols
        {
            2, 2, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
        };
        private static readonly int[] JPEG_aiEncodeChromaAcCode =  // Chroma AC codes, symbols 0x00-0xFA, all 256 symbols
        {
            0x0000, 0x0001, 0x0004, 0x000A, 0x0018, 0x0019, 0x0038, 0x0078, 0x01F4, 0x03F6, 0x0FF4, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x000B, 0x0039, 0x00F6, 0x01F5, 0x07F6, 0x0FF5, 0xFF88,
            0xFF89, 0xFF8A, 0xFF8B, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x001A, 0x00F7, 0x03F7,
            0x0FF6, 0x7FC2, 0xFF8C, 0xFF8D, 0xFF8E, 0xFF8F, 0xFF90, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x001B, 0x00F8, 0x03F8, 0x0FF7, 0xFF91, 0xFF92, 0xFF93, 0xFF94, 0xFF95, 0xFF96, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x003A, 0x01F6, 0xFF97, 0xFF98, 0xFF99, 0xFF9A, 0xFF9B,
            0xFF9C, 0xFF9D, 0xFF9E, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x003B, 0x03F9, 0xFF9F,
            0xFFA0, 0xFFA1, 0xFFA2, 0xFFA3, 0xFFA4, 0xFFA5, 0xFFA6, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x0079, 0x07F7, 0xFFA7, 0xFFA8, 0xFFA9, 0xFFAA, 0xFFAB, 0xFFAC, 0xFFAD, 0xFFAE, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x007A, 0x07F8, 0xFFAF, 0xFFB0, 0xFFB1, 0xFFB2, 0xFFB3,
            0xFFB4, 0xFFB5, 0xFFB6, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x00F9, 0xFFB7, 0xFFB8,
            0xFFB9, 0xFFBA, 0xFFBB, 0xFFBC, 0xFFBD, 0xFFBE, 0xFFBF, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x01F7, 0xFFC0, 0xFFC1, 0xFFC2, 0xFFC3, 0xFFC4, 0xFFC5, 0xFFC6, 0xFFC7, 0xFFC8, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x01F8, 0xFFC9, 0xFFCA, 0xFFCB, 0xFFCC, 0xFFCD, 0xFFCE,
            0xFFCF, 0xFFD0, 0xFFD1, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x01F9, 0xFFD2, 0xFFD3,
            0xFFD4, 0xFFD5, 0xFFD6, 0xFFD7, 0xFFD8, 0xFFD9, 0xFFDA, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x0000, 0x01FA, 0xFFDB, 0xFFDC, 0xFFDD, 0xFFDE, 0xFFDF, 0xFFE0, 0xFFE1, 0xFFE2, 0xFFE3, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x07F9, 0xFFE4, 0xFFE5, 0xFFE6, 0xFFE7, 0xFFE8, 0xFFE9,
            0xFFEA, 0xFFEB, 0xFFEC, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x3FE0, 0xFFED, 0xFFEE,
            0xFFEF, 0xFFF0, 0xFFF1, 0xFFF2, 0xFFF3, 0xFFF4, 0xFFF5, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000,
            0x03FA, 0x7FC3, 0xFFF6, 0xFFF7, 0xFFF8, 0xFFF9, 0xFFFA, 0xFFFB, 0xFFFC, 0xFFFD, 0xFFFE, 0x0000,
            0x0000, 0x0000, 0x0000, 0x0000
        };
        private static readonly int[] JPEG_aiEncodeChromaAcSize =  // Chroma AC code lengths, symbols 0x00-0xFA, all 256 symbols
        {
            2, 2, 3, 4, 5, 5, 6, 7, 9, 10, 12, 0, 0, 0, 0, 0, 0, 4, 6, 8, 9, 11, 12, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 5, 8, 10, 12, 15, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            0, 5, 8, 10, 12, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0, 0, 6, 9, 16, 16, 16, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 6, 10, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            0, 7, 11, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0, 0, 7, 11, 16, 16, 16, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 8, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            0, 9, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0, 0, 9, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 9, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            0, 9, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0, 0, 11, 16, 16, 16, 16, 16, 16,
            16, 16, 16, 0, 0, 0, 0, 0, 0, 14, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0,
            10, 15, 16, 16, 16, 16, 16, 16, 16, 16, 16, 0, 0, 0, 0, 0
        };

        /* The two classes' code tables, records over the arrays above.  THEY   */
        /* MUST FOLLOW THE ARRAYS IN THE FILE: static fields are initialized    */
        /* in the order they are written, so a record made before its arrays    */
        /* would hold nulls.  Set once here and never written.                  */
        private static readonly JPEGET_clsEncoderTables JPEG_tblEncodeLuma =     // the luminance DC and AC codes
            Jpeg_NewEncoderTables(JPEG_aiEncodeLumaDcCode, JPEG_aiEncodeLumaDcSize,
                                  JPEG_aiEncodeLumaAcCode, JPEG_aiEncodeLumaAcSize);
        private static readonly JPEGET_clsEncoderTables JPEG_tblEncodeChroma =   // the chrominance DC and AC codes
            Jpeg_NewEncoderTables(JPEG_aiEncodeChromaDcCode, JPEG_aiEncodeChromaDcSize,
                                  JPEG_aiEncodeChromaAcCode, JPEG_aiEncodeChromaAcSize);

        /*--------------------------------------------------------------------*/
        /* JPEG_TryReadHeader:                                                */
        /*                                                                    */
        /* Reads a JPEG's markers up to and including its frame header and    */
        /* stops, without touching a single pixel.                            */
        /*                                                                    */
        /* The sibling of PNG_TryReadHeader: a caller can choose an image by  */
        /* its dimensions before deciding to decode it, for the work of       */
        /* reading the front of the file instead of a full entropy decode.    */
        /*                                                                    */
        /* HOW FAR IT ACTUALLY READS.  The frame header may sit behind any    */
        /* number of table and application segments, so this walks them all,  */
        /* parsing what it understands and skipping what it does not, and     */
        /* returns the moment a start-of-frame marker has been parsed.  On a  */
        /* typical file that is a few hundred bytes; on a file with a large   */
        /* embedded color profile it may be more, and there is no shortcut    */
        /* because the format allows the segments in any order.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer holding the file.  A null one throws         */
        /*                ArgumentNullException.                              */
        /*     iOffset  : Index of the first byte of the JPEG.                */
        /*     iLength  : How many bytes of arrData belong to it.             */
        /*     hdrOut   : Receives the header; null on failure.               */
        /*     sReason  : Receives "" on success, or why it was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when hdrOut describes a JPEG this library      */
        /*                could go on to decode.                              */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryReadHeader(byte[] arrData, int iOffset, int iLength,
                                              out JPEGH_clsHeader hdrOut, out string sReason)
        {
            BYTER_clsReader brIn;

            /* Fail closed: no header unless the walk below finds one. */
            hdrOut  = null;
            sReason = "";

            if (arrData == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength,
                                                               out sReason))
            {   /* A window that does not lie inside the array. */
                return(false);
            }

            /* A reader over the window, offsets counting from the file's start. */
            brIn = new BYTER_clsReader(arrData, iOffset, iLength);

            /* The walk stops at the frame header rather than running to the    */
            /* end of the file, which is the whole point of this entry point.   */
            return(JPEG_TryWalkToFrameHeader(brIn, null, null, out hdrOut, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryWalkToFrameHeader:                                         */
        /*                                                                    */
        /* The marker walk: reads segments from the current position until a  */
        /* start-of-frame has been parsed, gathering the tables on the way.   */
        /*                                                                    */
        /* THE TABLE ARRAYS ARE OPTIONAL, and that is what lets one walker    */
        /* serve both callers.  JPEG_TryReadHeader wants geometry and passes  */
        /* null for both, so the DQT and DHT segments are parsed for          */
        /* VALIDITY -- a malformed table still refuses the file -- and their  */
        /* contents are then discarded.  The full decoder passes real         */
        /* arrays and keeps them.  Parsing but discarding is deliberate: a    */
        /* header reader that skipped the table checks could report a size    */
        /* for an image the full decoder would refuse.  The checks are the    */
        /* parsers' own, not a complete test of a table's legality.           */
        /*                                                                    */
        /* WHY IT STOPS AT SOF RATHER THAN AT SOS.  The frame header is the   */
        /* last thing this read needs about the IMAGE -- its size and its     */
        /* components; the tables and markers after it serve the scans that   */
        /* encode it, though an APP14 there can still change how its colors   */
        /* are read at decode.  Stopping here is what makes the header        */
        /* read cheap, and it is where stb's own stbi__decode_jpeg_header     */
        /* stops for the same reason.                                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo         : Reader positioned at the start of the file.     */
        /*                    Not tested: a null reader throws.               */
        /*     arrQuantIo   : Receives the dequantisation tables, four rows   */
        /*                    of 64 in NATURAL order; null to discard them.   */
        /*     arrHuffIo    : Receives the Huffman tables, DC 0 to 3 then AC  */
        /*                    0 to 3; null to discard them.                   */
        /*     hdrOut       : Receives the header; null on failure.           */
        /*     sReason      : Receives "" or why the file was refused.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when a frame header was reached and        */
        /*                    parsed.  No tables object is passed: this calls */
        /*                    Jpeg_TryWalkToFrameHeaderWith with none.        */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryWalkToFrameHeader(BYTER_clsReader brIo, int[][] arrQuantIo,
                                                     JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                     out JPEGH_clsHeader hdrOut, out string sReason)
        {
            /* The walk with no tables object: tables made as they come. */
            return(Jpeg_TryWalkToFrameHeaderWith(brIo, arrQuantIo, arrHuffIo, null, out hdrOut,
                                                 out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryWalkToFrameHeaderWith:                                     */
        /*                                                                    */
        /* JPEG_TryWalkToFrameHeader's whole walk, with a tables object the   */
        /* DQT and DHT segments met on the way build into -- what             */
        /* JPEG_TryDecodeInto calls, so the file's first tables need no       */
        /* storage of their own.  The frame header is made as an object.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : as JPEG_TryWalkToFrameHeader.                     */
        /*     arrQuantIo : as JPEG_TryWalkToFrameHeader.                     */
        /*     arrHuffIo  : as JPEG_TryWalkToFrameHeader.                     */
        /*     tsIo       : The tables object, or null.                       */
        /*     hdrOut     : as JPEG_TryWalkToFrameHeader.                     */
        /*     sReason    : as JPEG_TryWalkToFrameHeader.                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : as JPEG_TryWalkToFrameHeader.                           */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryWalkToFrameHeaderWith(BYTER_clsReader brIo, int[][] arrQuantIo,
                                                          JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                          JPEGTS_clsTableStore tsIo,
                                                          out JPEGH_clsHeader hdrOut, out string sReason)
        {
            JPEGH_clsHeader hdrNew;
            int             iMarker;
            int             iByte;

            /* Fail closed, and the header fills in as the segments pass. */
            hdrOut  = null;
            sReason = "";

            hdrNew = new JPEGH_clsHeader();

            /* Defaults for the fields the optional segments fill in. A file   */
            /* with no DRI has no restart interval, and -1 is the "no Adobe    */
            /* segment was seen" value stb uses, chosen because 0, 1 and 2     */
            /* are all real transforms.                                        */
            hdrNew.JPEGH_iRestartInterval = 0;
            hdrNew.JPEGH_bHasJfif         = false;
            hdrNew.JPEGH_iAdobeTransform  = -1;

            if (!JPEG_TryReadMarker(brIo, out iMarker, out sReason))
            {   /* No marker at all where the file starts.  The marker           */
                /* reader's own message is accurate but low-level -- it          */
                /* reports the byte it                                           */
                /* found -- and the useful thing to tell a caller here is that   */
                /* THIS IS NOT A JPEG, which is overwhelmingly the reason a      */
                /* file fails at its very first byte. The precise finding is     */
                /* kept after the colon rather than replaced.                    */
                sReason = "JPEG: the data does not begin with an SOI marker, so it is not a " +
                          "JPEG: " + sReason;
                return(false);
            }

            if (iMarker != JPEG_MARKER_SOI)
            {   /* A marker, but the wrong one. Distinguished from the case   */
                /* above because a file that starts with a real marker is     */
                /* damaged or truncated rather than a different format        */
                /* altogether, and those want different investigations.       */
                sReason = "JPEG: expected SOI, found " + JPEG_MarkerToText(iMarker);
                return(false);
            }

            for (;;)
            {   /* One marker per iteration, until the frame header or an   */
                /* error ends it.                                           */

                /* PADDING BETWEEN SEGMENTS IS SCANNED PAST, as stb's header     */
                /* walk scans past it ("some files have extra padding after      */
                /* their blocks"): a byte that is not 0xFF opens no marker, so   */
                /* it is skipped, one at a time, up to the next 0xFF or the      */
                /* end of the data.  Only this walk does so -- after the frame   */
                /* header, stb refuses such a byte, and so does this library.    */
                while (brIo.BYTER_TryPeekU8(out iByte) && iByte != 0xFF)
                {   /* One padding byte per iteration, passed over. */
                    brIo.BYTER_TrySkip(1);
                }

                if (!JPEG_TryReadMarker(brIo, out iMarker, out sReason))
                {   /* No marker where one was due, with the padding passed. */
                    if (brIo.BYTER_Remaining() == 0)
                    {   /* The data ended -- at once, or after a lone   */
                        /* 0xFF or a stuffed pair at its very end --    */
                        /* with no frame header.                        */
                        sReason = "JPEG: no frame header before the end of the data";
                    }
                    else
                    {   /* Data remains, so the reader met a stuffed      */
                        /* 0xFF00, which names no marker (stb refuses     */
                        /* it too); its own reason, with the offset, is   */
                        /* kept behind this walk's.                       */
                        sReason = "JPEG: no frame header: " + sReason;
                    }

                    return(false);
                }

                if (JPEG_IsStartOfFrame(iMarker))
                {   /* The thing we came for. Everything else in the loop is   */
                    /* preamble to it.                                         */
                    hdrNew.JPEGH_bProgressive = (iMarker == JPEG_MARKER_SOF2);

                    if (!Jpeg_TryParseSof(brIo, hdrNew, out sReason))
                    {   /* A frame header that contradicts itself. */
                        return(false);
                    }

                    /* Handed to the caller only now that the frame header has parsed. */
                    hdrOut = hdrNew;

                    /* The frame header parsed, every segment before it accepted. */
                    return(true);
                }

                if (!Jpeg_TryProcessSegment(brIo, iMarker, hdrNew, arrQuantIo, arrHuffIo, tsIo,
                                            out sReason))
                {   /* A segment that is malformed, or a coding this library   */
                    /* does not implement.                                     */
                    return(false);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryReadMarker:                                                */
        /*                                                                    */
        /* Reads the next marker, skipping any fill bytes before it.          */
        /*                                                                    */
        /* A MARKER IS 0xFF FOLLOWED BY SOMETHING THAT IS NEITHER 0x00 NOR    */
        /* 0xFF.  Repeated 0xFF bytes are legal padding, so the second byte   */
        /* is read in a loop; 0xFF 0x00 is a stuffed literal that only        */
        /* appears inside entropy-coded data and is not a marker at all.      */
        /*                                                                    */
        /* Transcoded from stb's stbi__get_marker, with one deviation stated  */
        /* here: STB RETURNS A SENTINEL WHERE THIS RETURNS FALSE.  Its        */
        /* function hands back 0xFF for "no marker" and leaves the caller to  */
        /* notice; this library's contract is a bool and a reason.            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo        : Reader positioned where a marker is expected.    */
        /*                   Not tested: a null reader throws.                */
        /*     iMarkerOut  : Receives the marker's second byte;               */
        /*                   JPEG_MARKER_NONE on failure.                     */
        /*     sReason     : Receives "" or why no marker was found.          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when a marker was read.                     */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryReadMarker(BYTER_clsReader brIo, out int iMarkerOut,
                                              out string sReason)
        {
            int iByte;

            /* Fail closed: no marker until the end says so. */
            iMarkerOut = JPEG_MARKER_NONE;
            sReason    = "";

            if (!brIo.BYTER_TryReadU8(out iByte))
            {   /* No bytes left at all. */
                sReason = "JPEG: expected a marker at offset " +
                          brIo.BYTER_Position().ToString() + " but the data ended";
                return(false);
            }

            if (iByte != 0xFF)
            {   /* Whatever this is, it is not the start of a marker. Naming   */
                /* the byte and the offset is what makes a desynchronised      */
                /* parse diagnosable rather than merely failed.                */
                sReason = "JPEG: expected 0xFF to open a marker at offset " +
                          (brIo.BYTER_Position() - 1).ToString() + " but found 0x" +
                          iByte.ToString("X2");
                return(false);
            }

            for (;;)
            {   /* Consume the run of fill bytes, if there is one. */
                if (!brIo.BYTER_TryReadU8(out iByte))
                {   /* A 0xFF at the very end of the data names nothing. */
                    sReason = "JPEG: the data ends with an unterminated marker at offset " +
                              brIo.BYTER_Position().ToString();
                    return(false);
                }

                if (iByte != JPEG_MARKER_FILL)
                {   /* The first byte after the fill run is the marker. */
                    break;
                }
            }

            if (iByte == JPEG_MARKER_STUFF)
            {   /* 0xFF 0x00 is a stuffed literal inside entropy data, never   */
                /* a marker. Reaching one here can mean the parse has walked   */
                /* into a scan, or the file has malformed marker bytes.        */
                sReason = "JPEG: found a stuffed 0xFF00 where a marker was expected, at offset " +
                          (brIo.BYTER_Position() - 2).ToString();
                return(false);
            }

            /* Past the fill and not a stuffed zero, so this is the marker. */
            iMarkerOut = iByte;

            /* A real marker, with any fill before it consumed. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryProcessSegment:                                            */
        /*                                                                    */
        /* Handles one non-frame marker: parses it when this library          */
        /* understands it, skips it when it is harmless, refuses it when it   */
        /* names a coding that is not implemented.                            */
        /*                                                                    */
        /* THE THREE OUTCOMES ARE DELIBERATELY DIFFERENT and the difference   */
        /* is the same one PNG draws between critical and ancillary chunks.   */
        /* A table segment is parsed because the pixels depend on it.  An     */
        /* application segment is read only for the two that decide how its   */
        /* colors are taken -- APP0's JFIF identity and APP14's Adobe         */
        /* transform -- and skipped otherwise, like a comment, because        */
        /* nothing else in the image depends on it and refusing a file over a */
        /* comment we do not recognize would reject files every other decoder */
        /* displays.  An arithmetic-coded or lossless frame is refused        */
        /* because decoding it wrongly would produce confident wrong output,  */
        /* which is the failure this whole layer exists to prevent.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo        : Reader positioned just past the marker.          */
        /*     iMarker     : The marker's second byte.                        */
        /*     hdrIo       : Header being filled in; DRI and APP14 land here. */
        /*     arrQuantIo  : Dequantisation tables, or null to discard.       */
        /*     arrHuffIo   : Huffman tables, or null to discard.              */
        /*     tsIo        : A tables object whose rows and records the DQT   */
        /*                   and DHT parsers build into, or null to make      */
        /*                   them as they go.                                 */
        /*     sReason     : Receives "" or why the segment was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when the segment was handled and the        */
        /*                   reader sits at the next marker.                  */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryProcessSegment(BYTER_clsReader brIo, int iMarker, JPEGH_clsHeader hdrIo,
                                                   int[][] arrQuantIo,
                                                   JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                   JPEGTS_clsTableStore tsIo,
                                                   out string sReason)
        {
            int iLength;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (iMarker == JPEG_MARKER_SOI)
            {   /* A second SOI, before the frame header or between scans --   */
                /* this is called from both, so the message names no place.    */
                /* The format has no nesting, so this is a damaged or          */
                /* concatenated file.                                          */
                sReason = "JPEG: a second SOI appeared inside the file";
                return(false);
            }

            if (iMarker == JPEG_MARKER_EOI)
            {   /* The file ended without ever describing an image. */
                sReason = "JPEG: EOI reached before any frame header";
                return(false);
            }

            if (iMarker == JPEG_MARKER_SOS)
            {   /* A scan cannot precede the frame it belongs to; without the   */
                /* frame header there is nothing to say how to read it.         */
                sReason = "JPEG: SOS appeared before the frame header";
                return(false);
            }

            if (JPEG_IsRestart(iMarker) || iMarker == JPEG_MARKER_TEM)
            {   /* Standalone markers carrying no segment.  They have no     */
                /* business here -- restarts belong inside a scan -- and,    */
                /* with no length, they must not reach the segment reading   */
                /* below; they are refused, as stb's stbi__process_marker    */
                /* refuses a marker it does not know.  Reached before the    */
                /* frame header and between scans alike, so the message      */
                /* names no place.                                           */
                sReason = "JPEG: unexpected standalone marker " + JPEG_MarkerToText(iMarker) +
                          " outside a scan";
                return(false);
            }

            if (JPEG_IsUnsupportedFrame(iMarker))
            {   /* A frame this library will not decode. Named exactly,         */
                /* because "unsupported" alone sends the reader looking for a   */
                /* corrupt file when what they have is a legal one of a kind    */
                /* nothing here reads.                                          */
                sReason = "JPEG: " + JPEG_MarkerToText(iMarker) +
                          " frames are not supported; only baseline, extended sequential " +
                          "and progressive Huffman frames are";
                return(false);
            }

            if (iMarker == JPEG_MARKER_DAC)
            {   /* Arithmetic coding, which stb's own header lists as not   */
                /* supported, as here.                                      */
                sReason = "JPEG: arithmetic coding is not supported";
                return(false);
            }

            /*----------------------------------------------------------------*/
            /* Everything from here carries a segment, so read its length.    */
            /*----------------------------------------------------------------*/

            if (!Jpeg_TryReadSegmentLength(brIo, iMarker, out iLength, out sReason))
            {   /* A length that is absent, too small to include itself, or   */
                /* longer than the data that follows it.                      */
                return(false);
            }

            if (iMarker == JPEG_MARKER_DQT)
            {   /* Quantisation tables. */
                return(Jpeg_TryParseDqt(brIo, iLength, arrQuantIo, tsIo, out sReason));
            }

            if (iMarker == JPEG_MARKER_DHT)
            {   /* Huffman tables. */
                return(Jpeg_TryParseDht(brIo, iLength, arrHuffIo, tsIo, out sReason));
            }

            if (iMarker == JPEG_MARKER_DRI)
            {   /* Restart interval. */
                return(Jpeg_TryParseDri(brIo, iLength, hdrIo, out sReason));
            }

            if (iMarker >= JPEG_MARKER_APP0 && iMarker <= JPEG_MARKER_APP15)
            {   /* An application segment. Two of the sixteen say something   */
                /* this library cares about; the rest are skipped whole.      */
                return(Jpeg_TryParseApp(brIo, iMarker, iLength, hdrIo, out sReason));
            }

            if (iMarker == JPEG_MARKER_COM)
            {   /* A comment. Nothing in the image depends on it. */
                return(Jpeg_TrySkipSegmentBody(brIo, iLength, iMarker, out sReason));
            }

            if (iMarker == JPEG_MARKER_DNL)
            {   /* Define number of lines: the deferred-height form, where    */
                /* SOF declares height 0 and this segment supplies it after   */
                /* the first scan. Legal, and refused: a header reader that   */
                /* reported height 0 would be worse than one that says it     */
                /* cannot tell.                                               */
                sReason = "JPEG: deferred height (DNL) is not supported";
                return(false);
            }

            /*-----------------------------------------------------------------*/
            /* Anything else with a length is skipped, on the reading that a   */
            /* marker this file does not know says nothing about the pixels:   */
            /* the call PNG makes for an ancillary chunk.  This is a departure */
            /* from the source, whose stbi__process_marker refuses one as an   */
            /* "unknown marker".                                               */
            /*-----------------------------------------------------------------*/

            return(Jpeg_TrySkipSegmentBody(brIo, iLength, iMarker, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryReadSegmentLength:                                         */
        /*                                                                    */
        /* Reads a segment's two-byte length and converts it to a PAYLOAD     */
        /* length.                                                            */
        /*                                                                    */
        /* THE DECLARED LENGTH INCLUDES ITS OWN TWO BYTES.  A segment with    */
        /* four bytes of payload declares six.  This function subtracts the   */
        /* two so that every caller works in payload bytes and none of them   */
        /* has to remember -- which is the entire reason it exists as a       */
        /* function rather than two lines repeated at each call site.         */
        /*                                                                    */
        /* A DECLARED LENGTH BELOW TWO IS REFUSED because it would make the   */
        /* payload negative, and a length longer than the remaining data is   */
        /* refused here rather than discovered halfway through parsing the    */
        /* segment's contents.                                                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo        : Reader positioned at the length field.           */
        /*     iMarker     : The owning marker, for the reason text.          */
        /*     iLengthOut  : Receives the PAYLOAD length in bytes; 0 on       */
        /*                   failure.                                         */
        /*     sReason     : Receives "" or why the length is impossible.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when a usable payload length was read.      */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryReadSegmentLength(BYTER_clsReader brIo, int iMarker,
                                                      out int iLengthOut, out string sReason)
        {
            int iDeclared;

            /* No length and no reason, until something below says otherwise. */
            iLengthOut = 0;
            sReason    = "";

            if (!brIo.BYTER_TryReadU16BE(out iDeclared))
            {   /* The segment claims to exist but its length is off the end. */
                sReason = "JPEG: " + JPEG_MarkerToText(iMarker) +
                          " has no length field; the data ends at offset " +
                          brIo.BYTER_Position().ToString();
                return(false);
            }

            if (iDeclared < JPEG_SEGMENT_LENGTH_BYTES)
            {   /* The length counts itself, so it can never be below two. */
                sReason = "JPEG: " + JPEG_MarkerToText(iMarker) + " declares a length of " +
                          iDeclared.ToString() + ", which is less than the two bytes the " +
                          "length field itself occupies";
                return(false);
            }

            /* The payload: everything after the length field itself. */
            iLengthOut = iDeclared - JPEG_SEGMENT_LENGTH_BYTES;

            if (iLengthOut > brIo.BYTER_Remaining())
            {   /* Declared longer than the file has left. Caught here so the   */
                /* reason names the segment rather than whichever field         */
                /* happened to run off the end while parsing it.                */
                sReason = "JPEG: " + JPEG_MarkerToText(iMarker) + " declares " +
                          iLengthOut.ToString() + " bytes of payload but only " +
                          brIo.BYTER_Remaining().ToString() + " remain";
                iLengthOut = 0;
                return(false);
            }

            /* A payload length that fits inside the data. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TrySkipSegmentBody:                                           */
        /*                                                                    */
        /* Steps over a segment's payload without looking at it.              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo      : Reader positioned at the payload.                  */
        /*     iLength   : Payload length in bytes.                           */
        /*     iMarker   : The owning marker, for the reason text.            */
        /*     sReason   : Receives "" or why the skip failed.                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when the reader now sits at the next marker.  */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TrySkipSegmentBody(BYTER_clsReader brIo, int iLength, int iMarker,
                                                    out string sReason)
        {
            /* Stays "" unless the refusal below replaces it. */
            sReason = "";

            if (!brIo.BYTER_TrySkip(iLength))
            {   /* The length was checked against the remaining data before   */
                /* this call, so reaching here means the reader and the       */
                /* length disagree -- stated rather than assumed away.        */
                sReason = "JPEG: could not skip the " + iLength.ToString() +
                          " byte payload of " + JPEG_MarkerToText(iMarker);
                return(false);
            }

            /* Positioned at whatever follows. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryParseSof:                                                  */
        /*                                                                    */
        /* Parses a start-of-frame segment: precision, dimensions, and one    */
        /* descriptor per component.                                          */
        /*                                                                    */
        /* Transcoded from stb's stbi__process_frame_header, taking its       */
        /* validation and its derived MCU arithmetic and leaving its buffer   */
        /* allocation to the decode path, which is where they are used.       */
        /*                                                                    */
        /* THE HEIGHT COMES BEFORE THE WIDTH.  Every other format in this     */
        /* library writes width first and so does ordinary intuition; JPEG    */
        /* does not.  A transposed read produces a perfectly plausible        */
        /* header for a rotated image and is invisible on a square image.     */
        /*                                                                    */
        /* WHY ONLY 8-BIT PRECISION.  12-bit JPEG is legal and is refused     */
        /* here, as stb refuses it ("only 8-bit"): every coefficient path     */
        /* here assumes 8-bit samples, and a wrong guess would decode to      */
        /* noise rather than to an obvious failure.                           */
        /*                                                                    */
        /* THE SUBSAMPLING RATIOS MUST DIVIDE EVENLY, which is stb's rule and */
        /* is kept.  A component whose factor does not divide the maximum     */
        /* would need a fractional resampler, which this library does not     */
        /* have.                                                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo     : Reader positioned at the segment length.            */
        /*     hdrIo    : Header to fill in; its component records are made   */
        /*                here as objects.                                    */
        /*     sReason  : Receives "" or which field was impossible.          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the frame header is self-consistent.      */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryParseSof(BYTER_clsReader brIo, JPEGH_clsHeader hdrIo, out string sReason)
        {
            JPEGC_clsComponent[] arrComponents;
            JPEGC_clsComponent   cmpNew;
            int                  iLength;
            int                  iPrecision;
            int                  iWidth;
            int                  iHeight;
            int                  iCount;
            int                  iSampling;
            int                  iMaxH;
            int                  iMaxV;
            int                  iRgbIds;
            int                  i;

            /* Stays "" unless a refusal below replaces it.  SOF0 names the    */
            /* marker only for a length error's text, whichever SOF this is.   */
            sReason = "";

            if (!Jpeg_TryReadSegmentLength(brIo, JPEG_MARKER_SOF0, out iLength, out sReason))
            {   /* No length, or one that does not fit. */
                return(false);
            }

            if (iLength < (JPEG_MIN_SOF_LENGTH - JPEG_SEGMENT_LENGTH_BYTES))
            {   /* Too short to hold even one component descriptor. */
                sReason = "JPEG: the frame header payload is " + iLength.ToString() +
                          " bytes, too short to describe even one component";
                return(false);
            }

            if (!brIo.BYTER_TryReadU8(out iPrecision) ||
                !brIo.BYTER_TryReadU16BE(out iHeight) ||
                !brIo.BYTER_TryReadU16BE(out iWidth) ||
                !brIo.BYTER_TryReadU8(out iCount))
            {   /* The length said these bytes were there and they are not. */
                sReason = "JPEG: the frame header ended inside its fixed fields";
                return(false);
            }

            if (iPrecision != JPEG_SUPPORTED_PRECISION)
            {   /* Any precision but eight, refused as stb refuses it; a      */
                /* 12-bit frame is one libjpeg-turbo reads, so not corrupt.   */
                sReason = "JPEG: a sample precision of " + iPrecision.ToString() +
                          " bits is not supported; only 8-bit samples are";
                return(false);
            }

            if (iHeight < 1)
            {   /* Height 0 is the deferred-height form, which DNL would      */
                /* supply later and which this library refuses; see the DNL   */
                /* branch in Jpeg_TryProcessSegment.                          */
                sReason = "JPEG: the frame header declares height 0, which means the height " +
                          "is deferred to a DNL segment; that form is not supported";
                return(false);
            }

            if (iWidth < 1)
            {   /* Width 0 is not legal at all, deferred or otherwise. */
                sReason = "JPEG: the frame header declares a width of 0";
                return(false);
            }

            if (iWidth > IMG_clsBuffer.IMG_MAX_DIMENSION || iHeight > IMG_clsBuffer.IMG_MAX_DIMENSION)
            {   /* The same cap every other codec here applies, kept so a       */
                /* corrupt dimension would fail the same way whatever format    */
                /* carried it.  SOF's sides are 16-bit, at most 65535, so for   */
                /* JPEG this is a guard that cannot fire.                       */
                sReason = "JPEG: " + iWidth.ToString() + "x" + iHeight.ToString() +
                          " exceeds the " + IMG_clsBuffer.IMG_MAX_DIMENSION.ToString() +
                          " pixel limit on a side";
                return(false);
            }

            if (iCount != 1 && iCount != 3 && iCount != JPEG_MAX_COMPONENTS)
            {   /* One grayscale, three color, four CMYK or YCCK.  Any other   */
                /* count has no color meaning this decoder can apply.          */
                sReason = "JPEG: a component count of " + iCount.ToString() +
                          " is not 1, 3 or 4";
                return(false);
            }

            if (iLength != (JPEG_SOF_FIXED_BYTES - JPEG_SEGMENT_LENGTH_BYTES) +
                           (JPEG_SOF_BYTES_PER_COMPONENT * iCount))
            {   /* The declared length and the component count contradict      */
                /* each other. Checked AFTER the count is known, because the   */
                /* count is what makes the expected length computable.         */
                sReason = "JPEG: the frame header payload is " + iLength.ToString() +
                          " bytes but " + iCount.ToString() + " components need " +
                          ((JPEG_SOF_FIXED_BYTES - JPEG_SEGMENT_LENGTH_BYTES) +
                           (JPEG_SOF_BYTES_PER_COMPONENT * iCount)).ToString();
                return(false);
            }

            /* The descriptors, and the maxima start at the smallest factor. */
            arrComponents = new JPEGC_clsComponent[iCount];
            iMaxH         = 1;
            iMaxV         = 1;
            iRgbIds       = 0;

            for (i = 0; i < iCount; i++)
            {   /* One three-byte descriptor per iteration. */
                cmpNew = new JPEGC_clsComponent();

                if (!brIo.BYTER_TryReadU8(out cmpNew.JPEGC_iId) ||
                    !brIo.BYTER_TryReadU8(out iSampling) ||
                    !brIo.BYTER_TryReadU8(out cmpNew.JPEGC_iQuantTable))
                {   /* The length check above should make this unreachable;   */
                    /* reported rather than assumed away.                     */
                    sReason = "JPEG: the frame header ended inside component " + i.ToString();
                    return(false);
                }

                /* RAW-RGB DETECTION, counted here because this is the only    */
                /* place the ids are read.  A three-component frame whose      */
                /* components are literally named 'R', 'G' and 'B' in that     */
                /* order carries RGB samples directly and must NOT have the    */
                /* YCbCr transform applied to it -- doing so produces a        */
                /* sharp, correctly sized picture in badly wrong colors.       */
                /* Counting rather than flagging keeps the test honest: two    */
                /* of three matching is not RGB, and a coincidental 'R' in a   */
                /* YCbCr file's first component means nothing on its own.      */
                if (iCount == JPEG_RGB_COMPONENT_COUNT &&
                    cmpNew.JPEGC_iId == JPEG_arrRgbComponentIds[i])
                {   /* This component is named for its color, in position. */
                    iRgbIds = iRgbIds + 1;
                }

                /* One byte carries both factors, horizontal in the high   */
                /* nibble. Splitting them is the only place the packing    */
                /* matters, so it is done once and stored apart.           */
                cmpNew.JPEGC_iHorizontalFactor = (iSampling >> 4) & 0x0F;
                cmpNew.JPEGC_iVerticalFactor   = iSampling & 0x0F;

                if (cmpNew.JPEGC_iHorizontalFactor < 1 ||
                    cmpNew.JPEGC_iHorizontalFactor > JPEG_MAX_SAMPLING_FACTOR)
                {   /* Zero would mean a component with no samples; above   */
                    /* four stb refuses too, and libjpeg-turbo's            */
                    /* MAX_SAMP_FACTOR calls four the JPEG limit.           */
                    sReason = "JPEG: component " + i.ToString() +
                              " has a horizontal sampling factor of " +
                              cmpNew.JPEGC_iHorizontalFactor.ToString() + ", not 1 to 4";
                    return(false);
                }

                if (cmpNew.JPEGC_iVerticalFactor < 1 ||
                    cmpNew.JPEGC_iVerticalFactor > JPEG_MAX_SAMPLING_FACTOR)
                {   /* Likewise on the other axis. */
                    sReason = "JPEG: component " + i.ToString() +
                              " has a vertical sampling factor of " +
                              cmpNew.JPEGC_iVerticalFactor.ToString() + ", not 1 to 4";
                    return(false);
                }

                if (cmpNew.JPEGC_iQuantTable >= JPEG_MAX_QUANT_TABLES)
                {   /* Tq is two bits of meaning in a whole byte. */
                    sReason = "JPEG: component " + i.ToString() +
                              " names quantisation table " +
                              cmpNew.JPEGC_iQuantTable.ToString() + ", but only 0 to 3 exist";
                    return(false);
                }

                if (cmpNew.JPEGC_iHorizontalFactor > iMaxH)
                {   /* A new widest component. */
                    iMaxH = cmpNew.JPEGC_iHorizontalFactor;
                }

                if (cmpNew.JPEGC_iVerticalFactor > iMaxV)
                {   /* A new tallest component. */
                    iMaxV = cmpNew.JPEGC_iVerticalFactor;
                }

                /* This component passed every test. */
                arrComponents[i] = cmpNew;
            }

            for (i = 0; i < iCount; i++)
            {   /* One component per iteration: its factors must divide the   */
                /* maxima evenly.                                             */
                if ((iMaxH % arrComponents[i].JPEGC_iHorizontalFactor) != 0 ||
                    (iMaxV % arrComponents[i].JPEGC_iVerticalFactor) != 0)
                {   /* A fractional ratio, which needs a resampler this   */
                    /* library does not have.                             */
                    sReason = "JPEG: component " + i.ToString() + " samples at " +
                              arrComponents[i].JPEGC_iHorizontalFactor.ToString() + "x" +
                              arrComponents[i].JPEGC_iVerticalFactor.ToString() +
                              ", which does not divide the frame's " + iMaxH.ToString() + "x" +
                              iMaxV.ToString() + " evenly";
                    return(false);
                }
            }

            /* The header takes everything only now that all of it has passed. */
            hdrIo.JPEGH_iPrecision           = iPrecision;
            hdrIo.JPEGH_iWidth               = iWidth;
            hdrIo.JPEGH_iHeight              = iHeight;
            hdrIo.JPEGH_iComponentCount      = iCount;
            hdrIo.JPEGH_arrComponents        = arrComponents;
            hdrIo.JPEGH_iMaxHorizontalFactor = iMaxH;
            hdrIo.JPEGH_iMaxVerticalFactor   = iMaxV;
            hdrIo.JPEGH_iRgbComponentIds     = iRgbIds;

            /* An interleaved MCU holds h by v blocks of each component -- one   */
            /* block of a component sampled 1x1, four of one sampled 2x2 --      */
            /* so it covers max-h by max-v blocks of eight pixels each. The      */
            /* counts round UP: a partial MCU at the right or bottom edge is     */
            /* still stored whole and its surplus pixels are discarded on        */
            /* output.                                                           */
            hdrIo.JPEGH_iMcuWidth  = iMaxH * 8;
            hdrIo.JPEGH_iMcuHeight = iMaxV * 8;
            hdrIo.JPEGH_iMcuCountX = (iWidth + hdrIo.JPEGH_iMcuWidth - 1) / hdrIo.JPEGH_iMcuWidth;
            hdrIo.JPEGH_iMcuCountY = (iHeight + hdrIo.JPEGH_iMcuHeight - 1) /
                                     hdrIo.JPEGH_iMcuHeight;

            /* A frame header whose every field agrees with every other. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryParseDqt:                                                  */
        /*                                                                    */
        /* Parses a DQT segment, which may define more than one table.        */
        /*                                                                    */
        /* Transcoded from the 0xDB case of stb's stbi__process_marker.       */
        /*                                                                    */
        /* THE TABLE IS STORED IN ZIG-ZAG ORDER AND UNPACKED ON THE WAY IN,   */
        /* using JPEG_arrDezigzag as a SCATTER.  Every later stage wants the  */
        /* dequantisation factor for a natural-order coefficient, so undoing  */
        /* the ordering once here beats undoing it per block for the life of  */
        /* the decode.                                                        */
        /*                                                                    */
        /* THE PRECISION BIT IS PER TABLE, NOT PER FILE.  The high nibble of  */
        /* each table's first byte says whether its 64 values are one byte or */
        /* two, so one segment may hold an 8-bit table and a 16-bit one.      */
        /* They are parsed rather than refused whatever the frame turns out   */
        /* to be; the frame header is what refuses a precision.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo        : Reader positioned at the payload.                */
        /*     iLength     : Payload length in bytes.                         */
        /*     arrQuantIo  : Four rows of 64 to fill in, or null to discard.  */
        /*     tsIo        : A tables object whose row a newly defined slot   */
        /*                   takes, or null to make the row here.             */
        /*     sReason     : Receives "" or what was malformed.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when every table in the segment parsed.     */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryParseDqt(BYTER_clsReader brIo, int iLength, int[][] arrQuantIo,
                                             JPEGTS_clsTableStore tsIo, out string sReason)
        {
            int  iLeft;
            int  iSpec;
            int  iPrecision;
            int  iTable;
            int  iValue;
            bool bSixteen;
            int  i;

            /* The whole payload is still to read. */
            sReason = "";
            iLeft   = iLength;

            while (iLeft > 0)
            {   /* One table per iteration; a segment may carry several. */
                if (!brIo.BYTER_TryReadU8(out iSpec))
                {   /* The payload ended where a table specifier belongs. */
                    sReason = "JPEG: DQT ended where a table specifier was expected";
                    return(false);
                }

                /* The specifier packs precision high, the table's number low. */
                iPrecision = (iSpec >> 4) & 0x0F;
                iTable     = iSpec & 0x0F;
                bSixteen   = (iPrecision != 0);

                if (iPrecision != 0 && iPrecision != 1)
                {   /* Only two precisions are defined. */
                    sReason = "JPEG: DQT declares precision " + iPrecision.ToString() +
                              ", which is neither 0 (8-bit) nor 1 (16-bit)";
                    return(false);
                }

                if (iTable >= JPEG_MAX_QUANT_TABLES)
                {   /* Tq is two bits of meaning. */
                    sReason = "JPEG: DQT defines table " + iTable.ToString() +
                              ", but only 0 to 3 exist";
                    return(false);
                }

                /* One byte of specifier plus 64 values at one or two bytes:   */
                /* the specifier first, then the values at their width.        */
                iLeft = iLeft - 1;

                if (bSixteen)
                {   /* Pq 1: each value is two bytes. */
                    iLeft = iLeft - JPEG_BLOCK_SAMPLES * 2;
                }
                else
                {   /* Pq 0: each value is one byte. */
                    iLeft = iLeft - JPEG_BLOCK_SAMPLES;
                }

                if (iLeft < 0)
                {   /* The segment is shorter than the tables it declares. */
                    sReason = "JPEG: DQT table " + iTable.ToString() +
                              " runs past the end of its segment";
                    return(false);
                }

                if (arrQuantIo != null && arrQuantIo[iTable] == null)
                {   /* This slot's first table: its storage made now, so a     */
                    /* slot no DQT ever fills stays null and a scan that       */
                    /* needs it is refused by name rather than decoded flat.   */
                    if (tsIo != null)
                    {   /* The tables object's row for this number, held by   */
                        /* the slot and never copied.                         */
                        arrQuantIo[iTable] = tsIo.JPEGTS_arrQuant[iTable];
                    }
                    else
                    {   /* No tables object: a row of its own. */
                        arrQuantIo[iTable] = new int[JPEG_BLOCK_SAMPLES];
                    }
                }

                /* A ZERO ENTRY IS STORED AS IT IS, and a 16-bit table is taken   */
                /* in a frame of 8-bit samples, though T.81 (B.2.4.1) forbids     */
                /* both: stb tests only the precision code and the table          */
                /* number, as above, and stores the entries the same way.  A      */
                /* zero entry dequantises its coefficient to nothing.             */
                for (i = 0; i < JPEG_BLOCK_SAMPLES; i++)
                {   /* One coefficient per iteration, scattered out of   */
                    /* zig-zag order as it arrives.                      */
                    if (bSixteen)
                    {   /* Two bytes, big-endian like everything else here. */
                        if (!brIo.BYTER_TryReadU16BE(out iValue))
                        {   /* The length arithmetic above should prevent   */
                            /* this; reported rather than assumed away.     */
                            sReason = "JPEG: DQT table " + iTable.ToString() +
                                      " ended at value " + i.ToString();
                            return(false);
                        }
                    }
                    else if (!brIo.BYTER_TryReadU8(out iValue))
                    {   /* Likewise for the one-byte form. */
                        sReason = "JPEG: DQT table " + iTable.ToString() + " ended at value " +
                                  i.ToString();
                        return(false);
                    }

                    if (arrQuantIo != null)
                    {   /* The decoder wants these; the header reader does    */
                        /* not and passed null, the table read only for the   */
                        /* checks above.                                      */
                        arrQuantIo[iTable][JPEG_arrDezigzag[i]] = iValue;
                    }
                }
            }

            if (iLeft != 0)
            {   /* A guard only: the loop ends at zero or below, and below   */
                /* zero has already refused, so this cannot fire.            */
                sReason = "JPEG: DQT has " + (-iLeft).ToString() +
                          " bytes left over after its tables";
                return(false);
            }

            /* Every table in the segment read cleanly. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryParseDht:                                                  */
        /*                                                                    */
        /* Parses a DHT segment, which may define more than one table, and    */
        /* builds each one into decode-ready form.                            */
        /*                                                                    */
        /* Transcoded from the 0xC4 case of stb's stbi__process_marker.       */
        /*                                                                    */
        /* THE CLASS BIT SELECTS DC OR AC, and the two are separate table     */
        /* sets sharing one numbering.  DC table 0 and AC table 0 are         */
        /* different tables; a component names one of each.  stb keeps them   */
        /* in two arrays; this file keeps one with the AC set offset by four, */
        /* so the component's two table indices are two additions rather than */
        /* two branches.                                                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : Reader positioned at the payload.                 */
        /*     iLength    : Payload length in bytes.                          */
        /*     arrHuffIo  : Eight slots -- DC 0 to 3 then AC 0 to 3 -- to     */
        /*                  fill in, or null to discard.                      */
        /*     tsIo       : A tables object whose record for the slot is      */
        /*                  rebuilt in place, or null for a new record.       */
        /*     sReason    : Receives "" or what was malformed.                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when every table in the segment built.       */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryParseDht(BYTER_clsReader brIo, int iLength,
                                             JPEGHT_clsHuffmanTable[] arrHuffIo,
                                             JPEGTS_clsTableStore tsIo, out string sReason)
        {
            JPEGHT_clsHuffmanTable tblNew;
            int[]                  arrCounts;
            int                    iLeft;
            int                    iSpec;
            int                    iClass;
            int                    iTable;
            int                    iTotal;
            int                    iSlot;
            int                    i;

            /* The whole payload is still to read, and the histogram's array   */
            /* is reused for every table in the segment.                       */
            sReason   = "";
            iLeft     = iLength;
            arrCounts = new int[JPEG_HUFFMAN_LENGTHS];

            while (iLeft > 0)
            {   /* One table per iteration; a segment may carry several. */
                if (!brIo.BYTER_TryReadU8(out iSpec))
                {   /* The payload ended where a table specifier belongs. */
                    sReason = "JPEG: DHT ended where a table specifier was expected";
                    return(false);
                }

                /* The specifier packs the class high, the table's number low. */
                iClass = (iSpec >> 4) & 0x0F;
                iTable = iSpec & 0x0F;

                if (iClass > 1)
                {   /* Class is 0 for DC and 1 for AC; there is no third. */
                    sReason = "JPEG: DHT declares table class " + iClass.ToString() +
                              ", which is neither 0 (DC) nor 1 (AC)";
                    return(false);
                }

                if (iTable >= JPEG_MAX_HUFF_TABLES)
                {   /* Th is two bits of meaning. */
                    sReason = "JPEG: DHT defines table " + iTable.ToString() +
                              ", but only 0 to 3 exist";
                    return(false);
                }

                /* The histogram's total is how many symbols follow it. */
                iTotal = 0;

                for (i = 0; i < JPEG_HUFFMAN_LENGTHS; i++)
                {   /* One count per iteration: how many codes are i+1 bits long. */
                    if (!brIo.BYTER_TryReadU8(out arrCounts[i]))
                    {   /* The segment ended inside the histogram. */
                        sReason = "JPEG: DHT ended inside the code-length counts of table " +
                                  iTable.ToString();
                        return(false);
                    }

                    iTotal = iTotal + arrCounts[i];
                }

                if (iTotal > JPEG_MAX_SYMBOLS)
                {   /* More symbols than a byte can name. stb notes this     */
                    /* explicitly as a write-past-the-end guard, and it is   */
                    /* the check that stops a damaged DHT overrunning the    */
                    /* value array below.                                    */
                    sReason = "JPEG: DHT table " + iTable.ToString() + " declares " +
                              iTotal.ToString() + " symbols, more than the " +
                              JPEG_MAX_SYMBOLS.ToString() + " a byte can name";
                    return(false);
                }

                /* One specifier byte plus sixteen counts plus the symbols. */
                iLeft = iLeft - 1 - JPEG_HUFFMAN_LENGTHS - iTotal;

                if (iLeft < 0)
                {   /* The segment is shorter than the tables it declares. */
                    sReason = "JPEG: DHT table " + iTable.ToString() +
                              " runs past the end of its segment";
                    return(false);
                }

                /* A new table each time, built whether or not it is kept, so     */
                /* the header reader's null arrays still validate the counts --   */
                /* or, with a tables object and somewhere to keep it, the         */
                /* object's own record for this slot, rebuilt in place.           */
                if (tsIo != null && arrHuffIo != null)
                {   /* The tables object's record for the slot, its arrays   */
                    /* reused.                                               */
                    tblNew = tsIo.JPEGTS_arrHuffman[(iClass * JPEG_MAX_HUFF_TABLES) + iTable];
                }
                else
                {   /* No tables object, or the table is not kept: new. */
                    tblNew = new JPEGHT_clsHuffmanTable();
                }

                if (!Jpeg_TryBuildHuffmanTable(arrCounts, tblNew, out sReason))
                {   /* Code lengths that describe no valid Huffman code. */
                    sReason = "JPEG: DHT table " + iTable.ToString() + ": " + sReason;
                    return(false);
                }

                for (i = 0; i < iTotal; i++)
                {   /* One symbol value per iteration, in code order. */
                    if (!brIo.BYTER_TryReadU8(out iSpec))
                    {   /* A guard: the segment's length was tested against the   */
                        /* data, and iLeft above covers these bytes.              */
                        sReason = "JPEG: DHT table " + iTable.ToString() +
                                  " ended at symbol " + i.ToString();
                        return(false);
                    }

                    tblNew.JPEGHT_arrValues[i] = (byte)iSpec;
                }

                if (iClass == JPEG_HUFFMAN_CLASS_AC)
                {   /* An AC table also gets the fast-AC accelerator, built    */
                    /* here rather than at first use because it depends only   */
                    /* on the table and the table is now complete.  This is    */
                    /* where the source builds it too.  A DC table leaves      */
                    /* JPEGHT_arrFastAc null, which is what makes a            */
                    /* class mix-up fail loudly instead of decoding noise.     */
                    Jpeg_BuildFastAc(tblNew);
                }

                if (arrHuffIo != null)
                {   /* DC tables occupy the first four slots, AC the next    */
                    /* four, so a component's two indices are one addition   */
                    /* each rather than a branch.                            */
                    iSlot = (iClass * JPEG_MAX_HUFF_TABLES) + iTable;
                    arrHuffIo[iSlot] = tblNew;
                }
            }

            if (iLeft != 0)
            {   /* A guard only: the loop ends at zero or below, and below   */
                /* zero has already refused, so this cannot fire.            */
                sReason = "JPEG: DHT has " + (-iLeft).ToString() +
                          " bytes left over after its tables";
                return(false);
            }

            /* Every table in the segment built cleanly. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryBuildHuffmanTable:                                         */
        /*                                                                    */
        /* Turns the sixteen code-length counts a DHT segment carries into    */
        /* the tables the bit reader walks.                                   */
        /*                                                                    */
        /* Transcoded from stb's stbi__build_huffman, whose comments call its */
        /* size list and its symbols "from JPEG spec" and its acceleration    */
        /* table "non-spec".  The canonical assignment is T.81 Annex C's      */
        /* Figures C.1 and C.2, as libjpeg-turbo's jdhuff.c cites them; T.81  */
        /* itself is not opened here.                                         */
        /*                                                                    */
        /* THE CODES ARE NOT IN THE FILE.  This is the part worth             */
        /* understanding before reading the loops.  DHT gives only a          */
        /* histogram of code LENGTHS and the symbol values in order; the      */
        /* codes themselves are reconstructed by a rule both ends agree on -- */
        /* start at zero, hand out consecutive codes to every symbol of the   */
        /* current length, then shift left by one and move to the next        */
        /* length.  That canonical assignment is why a JPEG's Huffman tables  */
        /* cost seventeen bytes plus the symbols instead of a code per        */
        /* symbol.                                                            */
        /*                                                                    */
        /* THE THREE OUTPUTS SERVE ONE LOOKUP EACH:                           */
        /*                                                                    */
        /*   arrMaxCode[n]  the first code too large to be n bits, shifted up */
        /*                  to bit 16 so the reader can compare it against    */
        /*                  its bit buffer without shifting the buffer;       */
        /*   arrDelta[n]    what to add to an n-bit code to get the index of  */
        /*                  its symbol, which turns a search into an add;     */
        /*   arrFast[]      a direct-mapped table over the next nine bits,    */
        /*                  resolving the short codes -- almost all of them   */
        /*                  in practice -- in a single indexed read.          */
        /*                                                                    */
        /* THE OVERLONG-CODE CHECK IS NOT COSMETIC.  If the counts describe   */
        /* more codes of some length than that length can express, the        */
        /* canonical assignment overflows and every code after it is wrong.   */
        /* stb catches it with the code-1 test kept here; without it a        */
        /* damaged table decodes to plausible garbage.                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrCounts  : Sixteen counts, one per code length 1 to 16.      */
        /*     tblIo      : Table to fill in; its arrays are allocated here,  */
        /*                  unless they are a tables object's, when they are  */
        /*                  cleared.                                          */
        /*     sReason    : Receives "" or why the counts are not a code.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when the counts describe a valid code.       */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryBuildHuffmanTable(int[] arrCounts, JPEGHT_clsHuffmanTable tblIo,
                                                      out string sReason)
        {
            uint uCode;
            int  iSymbol;
            int  iFirst;
            int  iSpan;
            int  iLength;
            int  i;
            int  j;

            /* The table's arrays: the size list has room for its terminator,   */
            /* and the two per-length arrays index from 1, maxcode to 17.       */
            sReason = "";

            if (tblIo.JPEGHT_arrFast != null)
            {   /* A tables object's record (JPEGTS_clsTableStore): its   */
                /* own arrays, cleared, so the build below sees what a    */
                /* fresh array would give it and nothing is allocated.    */
                Array.Clear(tblIo.JPEGHT_arrFast, 0, JPEG_HUFFMAN_FAST_SIZE);
                Array.Clear(tblIo.JPEGHT_arrCode, 0, JPEG_MAX_SYMBOLS);
                Array.Clear(tblIo.JPEGHT_arrValues, 0, JPEG_MAX_SYMBOLS);
                Array.Clear(tblIo.JPEGHT_arrSize, 0, JPEG_MAX_SYMBOLS + 1);
                Array.Clear(tblIo.JPEGHT_arrMaxCode, 0, JPEG_HUFFMAN_LENGTHS + 2);
                Array.Clear(tblIo.JPEGHT_arrDelta, 0, JPEG_HUFFMAN_LENGTHS + 1);
            }
            else
            {   /* A fresh record: its arrays made here. */
                tblIo.JPEGHT_arrFast    = new short[JPEG_HUFFMAN_FAST_SIZE];
                tblIo.JPEGHT_arrCode    = new int[JPEG_MAX_SYMBOLS];
                tblIo.JPEGHT_arrValues  = new byte[JPEG_MAX_SYMBOLS];
                tblIo.JPEGHT_arrSize    = new byte[JPEG_MAX_SYMBOLS + 1];
                tblIo.JPEGHT_arrMaxCode = new uint[JPEG_HUFFMAN_LENGTHS + 2];
                tblIo.JPEGHT_arrDelta   = new int[JPEG_HUFFMAN_LENGTHS + 1];
            }

            /*----------------------------------------------------------------*/
            /* Expand the histogram into a per-symbol length list. Symbol k   */
            /* is arrSize[k] bits long, and the list is terminated by a zero  */
            /* so the assignment loop below can test for the end without      */
            /* carrying the count.                                            */
            /*----------------------------------------------------------------*/

            iSymbol = 0;

            for (i = 0; i < JPEG_HUFFMAN_LENGTHS; i++)
            {   /* One code length per iteration. */
                for (j = 0; j < arrCounts[i]; j++)
                {   /* One symbol of that length per iteration. */
                    if (iSymbol >= JPEG_MAX_SYMBOLS)
                    {   /* The caller checked the total, so this is a second   */
                        /* line rather than the only one -- and it is here     */
                        /* because the array write below is what it guards.    */
                        sReason = "the code-length counts describe more than " +
                                  JPEG_MAX_SYMBOLS.ToString() + " symbols";
                        return(false);
                    }

                    /* This symbol's length, and on to the next symbol. */
                    tblIo.JPEGHT_arrSize[iSymbol] = (byte)(i + 1);
                    iSymbol = iSymbol + 1;
                }
            }

            /* The terminator the assignment loop stops on, and the count. */
            tblIo.JPEGHT_arrSize[iSymbol] = 0;
            tblIo.JPEGHT_iSymbolCount = iSymbol;

            /*----------------------------------------------------------------*/
            /* Assign the canonical codes, shortest length first.             */
            /*----------------------------------------------------------------*/

            uCode   = 0u;
            iSymbol = 0;

            for (iLength = 1; iLength <= JPEG_HUFFMAN_LENGTHS; iLength++)
            {   /* One code length per iteration.                               */
                /* What to add to a code of this length to reach its symbol's   */
                /* index. Computed before the codes are handed out, because     */
                /* it is the difference between where this length's codes       */
                /* START and where its symbols start.                           */
                tblIo.JPEGHT_arrDelta[iLength] = iSymbol - (int)uCode;

                if (tblIo.JPEGHT_arrSize[iSymbol] == iLength)
                {   /* This length has at least one symbol. */
                    while (tblIo.JPEGHT_arrSize[iSymbol] == iLength)
                    {   /* Consecutive codes to consecutive symbols. */
                        tblIo.JPEGHT_arrCode[iSymbol] = (int)uCode;
                        uCode   = uCode + 1u;
                        iSymbol = iSymbol + 1;
                    }

                    /* The test is stb's, and so is what it lets through: it      */
                    /* refuses only a last code that does not fit its length,     */
                    /* so a length whose last code is all one bits -- two         */
                    /* one-bit codes, 0 and 1, for one -- is built.               */
                    /* libjpeg-turbo 3.1.4 tests one code further and refuses     */
                    /* such a table ("no code is allowed to be all ones", its     */
                    /* comment says); this decoder keeps stb's acceptance, and    */
                    /* decodes the symbols the scan's bits name under the table   */
                    /* the file declared.                                         */
                    if ((uCode - 1u) >= (1u << iLength))
                    {   /* More codes of this length than the length can       */
                        /* express. Everything after this point would be       */
                        /* wrong, so the table is refused rather than built.   */
                        sReason = "the code-length counts overflow at length " +
                                  iLength.ToString() + ", which cannot express " +
                                  "that many codes";
                        return(false);
                    }
                }

                /* The first code too large to be this length, pre-shifted so   */
                /* the bit reader compares it against a left-aligned window     */
                /* without shifting anything at run time.                       */
                tblIo.JPEGHT_arrMaxCode[iLength] = uCode << (16 - iLength);

                /* The canonical rule's step between lengths: the next length's   */
                /* first code is this one's next code, one bit longer.            */
                uCode = uCode << 1;
            }

            /* One past the longest length: no sixteen-bit window reaches this,   */
            /* so the reader's search stops here when the bits match no code of   */
            /* any length -- the case it then refuses.                            */
            tblIo.JPEGHT_arrMaxCode[JPEG_HUFFMAN_LENGTHS + 1] = 0xFFFFFFFFu;

            /*-----------------------------------------------------------------*/
            /* The acceleration table. Every entry starts as "not accelerated" */
            /* and the short codes then claim their spans.                     */
            /*-----------------------------------------------------------------*/

            for (i = 0; i < JPEG_HUFFMAN_FAST_SIZE; i++)
            {   /* Not accelerated until a short code claims it. */
                tblIo.JPEGHT_arrFast[i] = (short)JPEG_HUFFMAN_NOT_FAST;
            }

            for (i = 0; i < iSymbol; i++)
            {   /* One symbol per iteration. */
                iLength = (int)tblIo.JPEGHT_arrSize[i];

                if (iLength <= JPEG_HUFFMAN_FAST_BITS)
                {   /* A code short enough to resolve in one lookup. It       */
                    /* occupies every fast-table slot whose leading bits      */
                    /* match it, which is 2^(FAST_BITS - length) of them.     */
                    /* Every index, 255 included, is stored as itself: the    */
                    /* flag lies past the last one (JPEG_HUFFMAN_NOT_FAST's   */
                    /* comment).                                              */
                    iFirst = tblIo.JPEGHT_arrCode[i] << (JPEG_HUFFMAN_FAST_BITS - iLength);
                    iSpan  = 1 << (JPEG_HUFFMAN_FAST_BITS - iLength);

                    for (j = 0; j < iSpan; j++)
                    {   /* Every slot the code covers names this symbol. */
                        tblIo.JPEGHT_arrFast[iFirst + j] = (short)i;
                    }
                }
            }

            /* A table the bit reader can walk. */
            return(true);
        }

        /*------------------------------------------------------------------------*/
        /* Jpeg_BuildFastAc:                                                      */
        /*                                                                        */
        /* Fills an AC table's fast-AC accelerator from its already-built         */
        /* plain fast table.  See the note on JPEGHT_clsHuffmanTable for what the */
        /* packed entries mean and why the accelerator exists.                    */
        /*                                                                        */
        /* This is NOT a Try function because no input can be refused.  Every     */
        /* input it reads has already been validated by                           */
        /* Jpeg_TryBuildHuffmanTable, and an entry that will not fit the packing  */
        /* is simply left at zero, which is the defined "use the slow path" value */
        /* rather than an error: the fallback is correct, only slower.  Its one   */
        /* allocation, the accelerator of JPEG_HUFFMAN_FAST_SIZE entries, is      */
        /* small, and its out-of-memory is the runtime's.                         */
        /*                                                                        */
        /* WHY THE WHOLE THING IS PRECOMPUTED rather than derived per symbol      */
        /* at decode time: the table has 512 entries and is built once per AC     */
        /* table, while the lookup it replaces runs once per non-zero             */
        /* coefficient.                                                           */
        /*                                                                        */
        /* Arguments:                                                             */
        /*     tblIo  : The AC table to fill.  Its JPEGHT_arrFast,                */
        /*              JPEGHT_arrValues and JPEGHT_arrSize must already be       */
        /*              built; JPEGHT_arrFastAc is allocated here unless it is a  */
        /*              tables object's, and overwritten in full, so the caller   */
        /*              need not clear it.                                        */
        /*                                                                        */
        /* Returns:                                                               */
        /*     void   : The table is filled in place.                             */
        /*------------------------------------------------------------------------*/

        private static void Jpeg_BuildFastAc(JPEGHT_clsHuffmanTable tblIo)
        {
            short[] arrFastAc;
            int     iFastSlot;
            int     iSymbol;
            int     iRun;
            int     iMagBits;
            int     iLength;
            int     iValue;
            int     iHalf;
            int     i;

            /* One entry per nine-bit prefix, each starting as "slow path":      */
            /* a tables object's record's own array cleared, else a fresh one.   */
            if (tblIo.JPEGHT_arrFastAc != null)
            {   /* A tables object's array: reused, nothing allocated. */
                arrFastAc = tblIo.JPEGHT_arrFastAc;
                Array.Clear(arrFastAc, 0, JPEG_HUFFMAN_FAST_SIZE);
            }
            else
            {   /* A fresh record's accelerator. */
                arrFastAc = new short[JPEG_HUFFMAN_FAST_SIZE];
            }

            for (i = 0; i < JPEG_HUFFMAN_FAST_SIZE; i++)
            {   /* One candidate nine-bit prefix per iteration. */
                arrFastAc[i] = 0;
                iFastSlot   = (int)tblIo.JPEGHT_arrFast[i];

                if (iFastSlot == JPEG_HUFFMAN_NOT_FAST)
                {   /* No code short enough starts with these nine bits, so     */
                    /* the slow walk has to run and there is nothing to pack.   */
                    continue;
                }

                /* The symbol byte splits into a zero-run and a magnitude     */
                /* width, which is the AC coding the specification defines:   */
                /* high nibble is how many zero coefficients to skip, low     */
                /* nibble is how many bits the coefficient itself occupies.   */
                iSymbol  = (int)tblIo.JPEGHT_arrValues[iFastSlot];
                iRun     = (iSymbol >> 4) & 0x0F;
                iMagBits = iSymbol & 0x0F;
                iLength  = (int)tblIo.JPEGHT_arrSize[iFastSlot];

                if (iMagBits == 0 || (iLength + iMagBits) > JPEG_HUFFMAN_FAST_BITS)
                {   /* Either the symbol carries no coefficient at all (EOB     */
                    /* and ZRL live here) or the code plus its magnitude bits   */
                    /* run past the nine we peeked at, so the combined form     */
                    /* cannot be resolved from this lookup.  Leave it zero.     */
                    continue;
                }

                /* Pull the magnitude bits out of the prefix.  Shifting left    */
                /* by the code length discards the code itself and leaves the   */
                /* magnitude at the top of the nine-bit field; shifting right   */
                /* then brings it down to its own width.                        */
                iValue = ((i << iLength) & (JPEG_HUFFMAN_FAST_SIZE - 1)) >>
                         (JPEG_HUFFMAN_FAST_BITS - iMagBits);

                /* The EXTEND rule, and it is not two's complement.  A raw      */
                /* value in the top half of the range is already positive; a    */
                /* value in the bottom half is negative and is biased down by   */
                /* one less than twice the half.  This is the same rule         */
                /* JPEGBR_TryReceiveExtend applies, written out here because    */
                /* the fast path never calls it -- and BOTH must agree.         */
                iHalf = 1 << (iMagBits - 1);

                if (iValue < iHalf)
                {   /* Bottom half: negative, so bias it down. */
                    iValue = iValue + (int)(~0u << iMagBits) + 1;
                }

                if (iValue >= -128 && iValue <= 127)
                {   /* Fits the signed byte the packing reserves for it, so   */
                    /* this prefix can be resolved in one lookup.  A          */
                    /* coefficient outside that range is rare and falls to    */
                    /* the slow path, which handles any width.                */
                    arrFastAc[i] = (short)((iValue * 256) + (iRun * 16) +
                                           (iLength + iMagBits));
                }
            }

            /* Only an AC table reaches here; a DC table's stays null. */
            tblIo.JPEGHT_arrFastAc = arrFastAc;
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_AddIntsValid:                                                 */
        /*                                                                    */
        /* Reports whether two ints can be added without overflowing an int.  */
        /* Used on the DC predictor chain, where a corrupt file can otherwise */
        /* drive the running total past the type's range.                     */
        /*                                                                    */
        /* WHY THIS EXISTS AT ALL, since C# integer overflow is defined to    */
        /* wrap rather than to trap: a wrapped DC predictor is not a crash,   */
        /* it is a SILENTLY WRONG IMAGE -- the block where it wraps and every */
        /* block after it decode to the wrong brightness, because the         */
        /* predictor is a running sum that never resets except at a restart.  */
        /* Refusing is the honest answer and matches this library's contract  */
        /* that malformed input is reported, not guessed at.                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iA     : First addend, the running DC predictor.               */
        /*     iB     : Second addend, this block's decoded DC difference.    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool   : true when iA + iB is representable, false when the    */
        /*              sum would overflow in either direction.               */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_AddIntsValid(int iA, int iB)
        {
            if ((iA >= 0) != (iB >= 0))
            {   /* Opposite signs, so the sum lies between them and cannot   */
                /* leave the range whichever way it goes.                    */
                return(true);
            }

            if (iA < 0 && iB < 0)
            {   /* Both negative: the sum is safe while it stays at or above   */
                /* the minimum.  Written as a subtraction from the minimum     */
                /* rather than as an addition, because the addition is the     */
                /* very thing being tested; iB is negative here, so the        */
                /* subtraction itself cannot overflow.                         */
                return(iA >= (int.MinValue - iB));
            }

            /* Both non-negative: mirror image of the case above. */
            return(iA <= (int.MaxValue - iB));
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_Mul2ShortsValid:                                              */
        /*                                                                    */
        /* Reports whether a coefficient times a quantisation factor still    */
        /* fits in a short, which is the width the coefficient block uses.    */
        /*                                                                    */
        /* Transcoded from stbi__mul2shorts_valid.  A product that does not   */
        /* fit is taken to mean damaged data; that T.81's ranges guarantee    */
        /* the fit for every legal encoder's file is not established here.    */
        /* The alternative is a truncated coefficient that produces           */
        /* a plausible block with the wrong contents.  iB is never negative   */
        /* here: a DQT entry is read unsigned, and the other caller passes a  */
        /* power of two.                                                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iA     : The coefficient as decoded, before dequantisation.    */
        /*     iB     : The quantisation table entry it is multiplied by.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool   : true when the product fits a short, false otherwise.  */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_Mul2ShortsValid(int iA, int iB)
        {
            if (iB == 0 || iB == -1)
            {   /* Zero always fits.  Minus one is stb's own exclusion, whose   */
                /* comment fears SHRT_MIN / b overflowing; in int               */
                /* arithmetic it cannot, and no such iB reaches here.           */
                return(true);
            }

            if ((iA >= 0) == (iB >= 0))
            {   /* Same signs, so the product is nonnegative and only the upper   */
                /* bound can be crossed.  With both negative this test would      */
                /* answer wrongly, as stb's does, and no caller gets there.       */
                return(iA <= (short.MaxValue / iB));
            }

            if (iB < 0)
            {   /* Mixed signs with a negative multiplier: a guard only. */
                return(iA <= (short.MinValue / iB));
            }

            /* Mixed signs with a positive multiplier. */
            return(iA >= (short.MinValue / iB));
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryDecodeBlock:                                               */
        /*                                                                    */
        /* Decodes one 8x8 block of an entropy-coded baseline scan into       */
        /* DEQUANTISED coefficients in NATURAL order.  This is the heart of   */
        /* JPEG decoding and everything above it is framing.                  */
        /*                                                                    */
        /* THE BLOCK IS NOT STORED AS SIXTY-FOUR NUMBERS.  It is stored as a  */
        /* DC term coded as a DIFFERENCE from the previous block's DC, then a */
        /* series of (run, value) pairs naming only the non-zero AC           */
        /* coefficients, in zig-zag order, ending at an end-of-block symbol   */
        /* the moment nothing but zeroes remains.  Three consequences follow  */
        /* and each is a place this function can go wrong invisibly:          */
        /*                                                                    */
        /*   1. THE DC IS A RUNNING TOTAL across the whole scan, per          */
        /*      component, reset only at a restart marker.  Lose one block's  */
        /*      difference and every later block in that component is wrong,  */
        /*      not just the one -- which is why a bad block is refused here  */
        /*      rather than skipped.                                          */
        /*   2. THE ZIG-ZAG IS A SCATTER, not a reordering afterwards.  The   */
        /*      k-th coefficient in the stream belongs at                     */
        /*      JPEG_arrDezigzag[k] in the block, and writing it at k instead */
        /*      produces a picture that is recognisable but wrong everywhere, */
        /*      which is exactly the kind of error a tolerance absorbs.       */
        /*   3. DEQUANTISATION HAPPENS HERE, not later, because the           */
        /*      quantisation table is already in natural order and the        */
        /*      scatter has the index in hand.  One multiply, no second pass. */
        /*                                                                    */
        /* Transcoded from stbi__jpeg_decode_block, including its two         */
        /* overflow guards, on the predictor and the DC product, and its      */
        /* fast-AC path.  The AC range tests, on the slow path and the fast,  */
        /* are this file's own: stb stores both products unchecked.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brdIo        : The entropy bit reader, advanced past this      */
        /*                    block's bits.  Its stall and truncation state   */
        /*                    is what distinguishes a finished scan from a    */
        /*                    broken file.                                    */
        /*     tblDc        : Huffman table for this component's DC symbols.  */
        /*     tblAc        : Huffman table for its AC symbols.  Must be an   */
        /*                    AC table -- its JPEGHT_arrFastAc is consulted.  */
        /*     arrDequant   : The 64-entry quantisation table, ALREADY in     */
        /*                    natural order (Jpeg_TryParseDqt de-zigzags it   */
        /*                    on load, so no second de-zigzag happens here).  */
        /*     arrDcPredIo  : Per-component running DC predictors.  Read and  */
        /*                    updated at iComponent.                          */
        /*     iComponent   : Which predictor this block belongs to.          */
        /*     arrBlockOut  : Caller-owned 64-entry destination, overwritten  */
        /*                    in full including the zeroes, so the caller may */
        /*                    and should reuse one buffer for the whole scan. */
        /*     sReason      : Set to the cause when the return is false.      */
        /*                                                                    */
        /*     None is checked here: a null throws, and a short one throws if */
        /*     the decode reaches past its end.                               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when the block was decoded (a stall at the */
        /*                    scan's end read as zero bits); false on a       */
        /*                    corrupt code, an out-of-range DC symbol, an     */
        /*                    overflow, or a bit reader that refused.         */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeBlock(JPEGBR_clsBitReader brdIo,
                                               JPEGHT_clsHuffmanTable tblDc,
                                               JPEGHT_clsHuffmanTable tblAc,
                                               int[] arrDequant, int[] arrDcPredIo,
                                               int iComponent, short[] arrBlockOut,
                                               out string sReason)
        {
            /* The block at the array's start: the base-offset twin with 0. */
            return(Jpeg_TryDecodeBlockAt(brdIo, tblDc, tblAc, arrDequant, arrDcPredIo,
                                         iComponent, arrBlockOut, 0, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryDecodeBlockAt:                                             */
        /*                                                                    */
        /* JPEG_TryDecodeBlock's body, writing its 64 coefficients at a base  */
        /* index in the destination rather than at its start, so a store-     */
        /* based walk decodes each block straight into its place in a         */
        /* component's run of a shared array, with no per-block buffer and no */
        /* copy (a C# array cannot be passed from its middle).                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brdIo        : The entropy bit reader.                         */
        /*     tblDc        : Huffman table for this component's DC symbols.  */
        /*     tblAc        : Huffman table for its AC symbols.               */
        /*     arrDequant   : The 64-entry quantisation table, natural order. */
        /*     arrDcPredIo  : Per-component running DC predictors.            */
        /*     iComponent   : Which predictor this block belongs to.          */
        /*     arrBlockOut  : The destination array.                          */
        /*     iBase        : Index of the block's first coefficient in it;   */
        /*                    the 64 from there are overwritten in full.      */
        /*     sReason      : Set to the cause when the return is false.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : as JPEG_TryDecodeBlock.                         */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryDecodeBlockAt(JPEGBR_clsBitReader brdIo,
                                                  JPEGHT_clsHuffmanTable tblDc,
                                                  JPEGHT_clsHuffmanTable tblAc,
                                                  int[] arrDequant, int[] arrDcPredIo,
                                                  int iComponent, short[] arrBlockOut,
                                                  int iBase, out string sReason)
        {
            int iSymbol;
            int iDiff;
            int iDc;
            int iPacked;
            int iPrefix;
            int iRun;
            int iMagBits;
            int iZig;
            int iValue;
            int k;
            int i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (!brdIo.JPEGBR_TryDecodeHuffman(tblDc, out iSymbol, out sReason))
            {   /* The DC code itself is unreadable, so nothing about this   */
                /* block can be trusted.                                     */
                return(false);
            }

            /* The DC symbol is a magnitude width, refused above 15 as stb's     */
            /* baseline decoder and this file's progressive path refuse it:      */
            /* the sign table JPEGBR_TryReceiveExtend reads has entries 0 to     */
            /* 15.  A width of 12 to 15 is more than 8-bit data can need --      */
            /* its DC values run from -1024 to 1016, so two differ by at most    */
            /* 2040, eleven bits -- and is decoded as given, as stb and          */
            /* libjpeg-turbo 3.1.4 decode it, the latter bounding a DC table's   */
            /* symbols at 15 too.                                                */
            if (iSymbol < 0 || iSymbol > 15)
            {   /* A DC symbol is a MAGNITUDE WIDTH, so a value above fifteen   */
                /* means the table and the stream disagree.                     */
                sReason = "JPEG: DC magnitude width " + iSymbol.ToString() +
                          " is out of range for component " + iComponent.ToString();
                return(false);
            }

            /* Clear the whole block before anything is scattered into it.      */
            /* The stream names only non-zero coefficients, so every position   */
            /* it does NOT name has to be zero already -- and the block is a    */
            /* reused buffer, so last block's values are sitting in it.         */
            for (i = 0; i < JPEG_BLOCK_SAMPLES; i++)
            {   /* One coefficient slot per iteration. */
                arrBlockOut[iBase + i] = 0;
            }

            if (iSymbol == 0)
            {   /* Width zero is the DC unchanged from the previous block.   */
                /* It consumes no further bits, which is a real case worth   */
                /* getting right -- a flat region codes every DC this way.   */
                iDiff = 0;
            }
            else
            {   /* A width of n means n bits follow, EXTEND-decoded. */
                if (!brdIo.JPEGBR_TryReceiveExtend(iSymbol, out iDiff, out sReason))
                {   /* The magnitude bits ran out or the reader refused. */
                    return(false);
                }
            }

            if (!Jpeg_AddIntsValid(arrDcPredIo[iComponent], iDiff))
            {   /* The running predictor would overflow, so the file is     */
                /* damaged; see Jpeg_AddIntsValid for why this is refused   */
                /* rather than wrapped.                                     */
                sReason = "JPEG: DC predictor overflow on component " +
                          iComponent.ToString();
                return(false);
            }

            /* The running total moves on, for this block and the next. */
            iDc                     = arrDcPredIo[iComponent] + iDiff;
            arrDcPredIo[iComponent] = iDc;

            if (!Jpeg_Mul2ShortsValid(iDc, arrDequant[0]))
            {   /* The dequantised DC would not fit the block's element type. */
                sReason = "JPEG: dequantised DC out of range on component " +
                          iComponent.ToString();
                return(false);
            }

            /* The DC always lands at index 0, which is where the zig-zag   */
            /* starts, so it needs no scatter.                              */
            arrBlockOut[iBase] = (short)(iDc * arrDequant[0]);

            /* AC coefficients, from position 1 up to at most 63.  A do-while   */
            /* rather than a for, matching the source: the end-of-block         */
            /* symbol breaks out from the middle, and position 63 is a legal    */
            /* place to land as well as a legal place to stop.                  */
            k = 1;

            do
            {   /* One (run, value) pair per iteration, or one fast-AC hit.   */
                /* A peek, not a read: it tops the window up and consumes     */
                /* nothing, so it cannot fail.  A stalled reader hands back   */
                /* padding, and whichever path that selects does its own      */
                /* check before spending anything.                            */
                brdIo.JPEGBR_PeekFast(out iPrefix);

                /* Zero in the table means the pair did not fit its packing. */
                iPacked = (int)tblAc.JPEGHT_arrFastAc[iPrefix];

                if (iPacked != 0)
                {   /* FAST PATH: this prefix resolves a whole (run, value)   */
                    /* pair, so the run, the coefficient and the exact bit    */
                    /* cost all come out of one table read.                   */
                    k = k + ((iPacked >> 4) & 15);

                    if (!brdIo.JPEGBR_TrySpendBits(iPacked & 15, out sReason))
                    {   /* The reader refused: the file is truncated inside   */
                        /* this code, a shortfall the window's padding hid    */
                        /* from the peek.                                     */
                        return(false);
                    }

                    /* The scatter.  k is post-incremented so the next pair    */
                    /* starts after this coefficient's slot.  The arithmetic   */
                    /* shift keeps the packed value's sign.                    */
                    iZig = (int)JPEG_arrDezigzag[k];
                    k    = k + 1;

                    if (!Jpeg_Mul2ShortsValid(iPacked >> 8, arrDequant[iZig]))
                    {   /* Dequantising would not fit a short: refused, as the   */
                        /* slow path refuses the same product, so whether a      */
                        /* damaged value fails does not depend on which table    */
                        /* form its code took.  k has moved past it, so its      */
                        /* own zig-zag position is k - 1.                        */
                        sReason = "JPEG: dequantised AC coefficient at zig-zag " +
                                  (k - 1).ToString() + " is out of range";
                        return(false);
                    }

                    /* Dequantised on the way into the block. */
                    arrBlockOut[iBase + iZig] = (short)((iPacked >> 8) * arrDequant[iZig]);
                }
                else
                {   /* SLOW PATH: the code is longer than the fast table        */
                    /* covers, or its coefficient is too wide to pack, so the   */
                    /* symbol and the magnitude are read separately.            */
                    if (!brdIo.JPEGBR_TryDecodeHuffman(tblAc, out iSymbol, out sReason))
                    {   /* An AC code the table does not contain. */
                        return(false);
                    }

                    /* The symbol packs the zero run high, the width low.  A   */
                    /* width up to 15 is decoded as given, as stb and          */
                    /* libjpeg-turbo 3.1.4 decode it.                          */
                    iMagBits = iSymbol & 0x0F;
                    iRun     = iSymbol >> 4;

                    if (iMagBits == 0)
                    {   /* No magnitude bits: the symbol is taken as             */
                        /* structural -- ZRL or an end of block -- rather        */
                        /* than as a coefficient.                                */
                        /* Every zero-width symbol but ZRL ends the block, its   */
                        /* run nibble untested: 0x00, end-of-block, and the      */
                        /* fourteen with a run of 1 to 14 alike, as stb and      */
                        /* libjpeg-turbo 3.1.4 end them (the latter accepting    */
                        /* any byte as an AC table's symbol).                    */
                        if (iRun != 15)
                        {   /* END OF BLOCK.  Everything from here to 63 is   */
                            /* zero and is already zero, so stop.             */
                            break;
                        }

                        /* ZRL: sixteen zeroes in a row, named as one symbol   */
                        /* because a run nibble only reaches fifteen.  It      */
                        /* writes nothing -- it only advances the position.    */
                        k = k + 16;
                    }
                    else
                    {   /* A real coefficient, preceded by iRun zeroes. */
                        k = k + iRun;

                        /* The scatter; the table's padding takes a run past 63. */
                        iZig = (int)JPEG_arrDezigzag[k];
                        k    = k + 1;

                        if (!brdIo.JPEGBR_TryReceiveExtend(iMagBits, out iValue, out sReason))
                        {   /* The magnitude bits ran out mid-coefficient. */
                            return(false);
                        }

                        if (!Jpeg_Mul2ShortsValid(iValue, arrDequant[iZig]))
                        {   /* Dequantising would not fit a short.  k has    */
                            /* already moved past this coefficient, so its   */
                            /* own zig-zag position is k - 1.                */
                            sReason = "JPEG: dequantised AC coefficient at zig-zag " +
                                      (k - 1).ToString() + " is out of range";
                            return(false);
                        }

                        /* Dequantised on the way into the block. */
                        arrBlockOut[iBase + iZig] = (short)(iValue * arrDequant[iZig]);
                    }
                }
            }
            while (k < JPEG_BLOCK_SAMPLES);

            /* A complete block: DC plus every AC the stream named, all   */
            /* dequantised and all in natural order.                      */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* JPEG_TryDecodeBlockProgDc:                                          */
        /*                                                                     */
        /* Decodes one block's DC contribution from a PROGRESSIVE scan, which  */
        /* is either the first approximation of the value or one more bit of   */
        /* an approximation an earlier scan started.                           */
        /*                                                                     */
        /* Transcoded from stbi__jpeg_decode_block_prog_dc.                    */
        /*                                                                     */
        /* THE TWO CASES ARE DISTINGUISHED BY Ah, AND THEY ARE NOT VARIATIONS  */
        /* OF ONE ANOTHER.  With Ah zero this is the first scan to touch the   */
        /* DC, so it clears the whole block and runs the ordinary difference   */
        /* chain, shifted up by Al to leave room for the bits later scans      */
        /* will add underneath.  With Ah non-zero the value already exists     */
        /* and the scan carries exactly ONE raw bit per block, whose value is  */
        /* added at position Al -- no Huffman code, no predictor, no clearing. */
        /* Clearing the block in the refinement case would erase every AC      */
        /* coefficient decoded so far, which is the single most destructive    */
        /* mistake available in this function and produces an image that is    */
        /* recognisable but flat.                                              */
        /*                                                                     */
        /* Se MUST BE ZERO HERE.  A scan carrying the DC may carry nothing     */
        /* else, and one that claims to do both is malformed rather than       */
        /* merely unusual -- the two use different code tables and different   */
        /* refinement rules, so there is no sensible way to serve both.        */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     brdIo       : The entropy reader, positioned at this block.     */
        /*     tblDc       : The DC Huffman table this scan selected.  Unused  */
        /*                   in the refinement case, which reads raw bits.     */
        /*     arrDcPredIo : Per-component DC predictors, updated here.        */
        /*     iComponent  : Index of the component this block belongs to,     */
        /*                   used to pick the predictor and to name faults.    */
        /*     schIn       : The scan header, for Se, Ah and Al.               */
        /*     arrBlockIo  : The block's 64 raw coefficients, natural order,   */
        /*                   carried over from earlier scans and refined in    */
        /*                   place.                                            */
        /*     sReason     : Receives the cause when the return is false.      */
        /*                                                                     */
        /*     None is checked here: a null throws, and a short one throws if  */
        /*     the decode reaches past its end.                                */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool        : true when the block's DC contribution was read;   */
        /*                   false when the stream is malformed.               */
        /*---------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeBlockProgDc(JPEGBR_clsBitReader brdIo,
                                                     JPEGHT_clsHuffmanTable tblDc,
                                                     int[] arrDcPredIo, int iComponent,
                                                     JPEGS_clsScanHeader schIn,
                                                     short[] arrBlockIo,
                                                     out string sReason)
        {
            /* The block is the whole array, from index 0. */
            return(Jpeg_TryDecodeBlockProgDcAt(brdIo, tblDc, arrDcPredIo, iComponent, schIn,
                                               arrBlockIo, 0, out sReason));
        }

        /*---------------------------------------------------------------------*/
        /* Jpeg_TryDecodeBlockProgDcAt:                                        */
        /*                                                                     */
        /* JPEG_TryDecodeBlockProgDc's whole work, for a block that sits at a  */
        /* base index inside a larger array -- one component's run of a        */
        /* coefficient store -- so the store-based progressive walk refines    */
        /* each block where it lies rather than copying it out and back.       */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     brdIo       : The entropy reader, positioned at this block.     */
        /*     tblDc       : The DC Huffman table this scan selected.  Unused  */
        /*                   in the refinement case, which reads raw bits.     */
        /*     arrDcPredIo : Per-component DC predictors, updated here.        */
        /*     iComponent  : Index of the component this block belongs to,     */
        /*                   used to pick the predictor and to name faults.    */
        /*     schIn       : The scan header, for Se, Ah and Al.               */
        /*     arrBlockIo  : The array holding the block's 64 raw              */
        /*                   coefficients, natural order, refined in place.    */
        /*     iBase       : Index in arrBlockIo of the block's first          */
        /*                   coefficient (its DC).                             */
        /*     sReason     : Receives the cause when the return is false.      */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool        : true when the block's DC contribution was read;   */
        /*                   false when the stream is malformed.               */
        /*---------------------------------------------------------------------*/

        private static bool Jpeg_TryDecodeBlockProgDcAt(JPEGBR_clsBitReader brdIo,
                                                        JPEGHT_clsHuffmanTable tblDc,
                                                        int[] arrDcPredIo, int iComponent,
                                                        JPEGS_clsScanHeader schIn,
                                                        short[] arrBlockIo, int iBase,
                                                        out string sReason)
        {
            bool bBit;
            int  iSymbol;
            int  iDiff;
            int  iDc;
            int  iScale;
            int  i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (schIn.JPEGS_iSpectralEnd != 0)
            {   /* A DC scan that also claims a spectral band. See the header   */
                /* for why this cannot be served rather than merely being       */
                /* unusual.                                                     */
                sReason = "JPEG: a progressive DC scan may not also carry AC " +
                          "coefficients (Se is " +
                          schIn.JPEGS_iSpectralEnd.ToString() + ", must be 0)";
                return(false);
            }

            if (schIn.JPEGS_iApproxHigh == 0)
            {   /* FIRST DC SCAN for these blocks: the ordinary difference    */
                /* chain, then a shift to leave room for later refinements.   */
                for (i = 0; i < JPEG_BLOCK_SAMPLES; i++)
                {   /* Every AC slot starts empty; later scans fill them in. */
                    arrBlockIo[iBase + i] = 0;
                }

                if (!brdIo.JPEGBR_TryDecodeHuffman(tblDc, out iSymbol, out sReason))
                {   /* The DC code is unreadable. */
                    return(false);
                }

                if (iSymbol < 0 || iSymbol > 15)
                {   /* A DC symbol is a magnitude WIDTH, and stb caps it at 15   */
                    /* on this path as on the baseline one, which                */
                    /* JPEG_TryDecodeBlock's test does too.                      */
                    sReason = "JPEG: progressive DC magnitude width " +
                              iSymbol.ToString() + " is out of range for component " +
                              iComponent.ToString();
                    return(false);
                }

                if (iSymbol == 0)
                {   /* Width zero: the DC is unchanged from the last block. */
                    iDiff = 0;
                }
                else
                {   /* A width of n means n bits follow, EXTEND-decoded. */
                    if (!brdIo.JPEGBR_TryReceiveExtend(iSymbol, out iDiff, out sReason))
                    {   /* The magnitude bits ran out. */
                        return(false);
                    }
                }

                if (!Jpeg_AddIntsValid(arrDcPredIo[iComponent], iDiff))
                {   /* The running predictor would overflow. */
                    sReason = "JPEG: progressive DC predictor overflow on component " +
                              iComponent.ToString();
                    return(false);
                }

                /* The running total moves on, for this block and the next. */
                iDc                     = arrDcPredIo[iComponent] + iDiff;
                arrDcPredIo[iComponent] = iDc;

                /* The shift is written as a multiply by a power of two,        */
                /* matching the source, because that is the form the overflow   */
                /* guard below takes and the two must agree about the value     */
                /* being checked.                                               */
                iScale = 1 << schIn.JPEGS_iApproxLow;

                if (!Jpeg_Mul2ShortsValid(iDc, iScale))
                {   /* The shifted DC would not fit the block's element type. */
                    sReason = "JPEG: progressive DC out of range on component " +
                              iComponent.ToString();
                    return(false);
                }

                /* Stored raw: dequantisation waits for the frame's end. */
                arrBlockIo[iBase] = (short)(iDc * iScale);
            }
            else
            {   /* REFINEMENT: exactly one raw bit, added in at position Al,      */
                /* as stb's += does.  In a well-formed progression the earlier    */
                /* scans left that position clear; one whose Al does not step     */
                /* down a bit at a time has the bit added into what is there,     */
                /* as stb adds it.  No table, no predictor, and emphatically no   */
                /* clearing.                                                      */
                if (!brdIo.JPEGBR_TryGetBit(out bBit, out sReason))
                {   /* The file is truncated at the refinement bit. */
                    return(false);
                }

                if (bBit)
                {   /* The bit is set, so this power of two joins the value. */
                    arrBlockIo[iBase] = (short)(arrBlockIo[iBase] +
                                                (short)(1 << schIn.JPEGS_iApproxLow));
                }
            }

            /* This scan's contribution to the block's DC is in place. */
            return(true);
        }

        /*-----------------------------------------------------------------------*/
        /* JPEG_TryDecodeBlockProgAc:                                            */
        /*                                                                       */
        /* Decodes one block's contribution to a band of AC coefficients from    */
        /* a PROGRESSIVE scan -- either the band's first approximation or one    */
        /* more bit of every value already in it.                                */
        /*                                                                       */
        /* Transcoded from stbi__jpeg_decode_block_prog_ac.  This is the         */
        /* hardest function in the JPEG decoder and the two halves below have    */
        /* almost nothing in common beyond their vocabulary.                     */
        /*                                                                       */
        /* THE FIRST-PASS HALF (Ah zero) reads like the baseline AC loop with    */
        /* two differences: values are shifted up by Al, and the end-of-block    */
        /* symbol is replaced by an END-OF-BAND RUN.  A baseline EOB says        */
        /* "the rest of this block is zero"; a progressive EOB run says "this    */
        /* band is empty in this block AND in the next N blocks", so it is       */
        /* state that outlives the call and lives on JPEGPG_clsProgressiveState. */
        /* The run length is 1 << r plus r further raw bits, minus the block     */
        /* being finished now.                                                   */
        /*                                                                       */
        /* THE REFINEMENT HALF (Ah non-zero) is a different algorithm            */
        /* wearing similar clothes, and the thing to understand is that it       */
        /* reads bits for coefficients it is NOT introducing.  Every value       */
        /* already non-zero in the band consumes one correction bit, in          */
        /* order, whether or not this scan has anything else to say -- so the    */
        /* run length r counts only ZERO positions, and the walk past            */
        /* non-zero ones is not optional bookkeeping but literally where         */
        /* those bits are spent.  A refinement that skipped them would           */
        /* desynchronise the stream within one block.                            */
        /*                                                                       */
        /* THE CORRECTION IS A MAGNITUDE STEP, NOT AN OR.  A set bit adds one    */
        /* unit of 1 << Al AWAY FROM ZERO -- upward for a positive value and     */
        /* downward for a negative one -- and only when that bit is not          */
        /* already present. Treating it as a plain OR is correct for positive    */
        /* coefficients and wrong for negative ones, which is the kind of        */
        /* fault that leaves an image very slightly and unevenly wrong.          */
        /*                                                                       */
        /* THE r == 15, s == 0 CASE WRITES SIXTEEN ZEROES AND IS DELIBERATELY    */
        /* NOT SPECIAL-CASED, matching the source.  The advance-by-r walk        */
        /* below skips fifteen zero positions and then "writes" s, which is      */
        /* zero, into the sixteenth -- so the ordinary path already does what    */
        /* ZRL means and a branch for it would only be a chance to differ.       */
        /*                                                                       */
        /* Arguments:                                                            */
        /*     brdIo      : The entropy reader, positioned at this block.        */
        /*     tblAc      : The AC Huffman table this scan selected.             */
        /*     schIn      : The scan header, for Ss, Se, Ah and Al.              */
        /*     pgIo       : Frame-wide progressive state; its end-of-band run    */
        /*                  is read and written here.                            */
        /*     arrBlockIo : The block's 64 raw coefficients, natural order,      */
        /*                  refined in place.                                    */
        /*     sReason    : Receives the cause when the return is false.         */
        /*                                                                       */
        /*     None is checked here: a null throws (a null pgIo at once), and a  */
        /*     short block throws if the decode reaches past its end.            */
        /*                                                                       */
        /* Returns:                                                              */
        /*     bool       : true when this scan's contribution was read;         */
        /*                  false when the stream is malformed.                  */
        /*-----------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeBlockProgAc(JPEGBR_clsBitReader brdIo,
                                                     JPEGHT_clsHuffmanTable tblAc,
                                                     JPEGS_clsScanHeader schIn,
                                                     JPEGPG_clsProgressiveState pgIo,
                                                     short[] arrBlockIo,
                                                     out string sReason)
        {
            /* The block is the whole array, from index 0, and the run is the   */
            /* progressive state's own field, read and written in place.        */
            return(Jpeg_TryDecodeBlockProgAcAt(brdIo, tblAc, schIn, ref pgIo.JPEGPG_iEobRun,
                                               arrBlockIo, 0, out sReason));
        }

        /*------------------------------------------------------------------------*/
        /* Jpeg_TryDecodeBlockProgAcAt:                                           */
        /*                                                                        */
        /* JPEG_TryDecodeBlockProgAc's whole work, for a block that sits at a     */
        /* base index inside a larger array -- one component's run of a           */
        /* coefficient store -- so the store-based progressive walk refines       */
        /* each block where it lies rather than copying it out and back.          */
        /*                                                                        */
        /* The end-of-band run is passed by reference rather than inside the      */
        /* progressive state, because the store-based walk keeps the run as a     */
        /* local of the scan (a run never outlives its scan or a restart).        */
        /*                                                                        */
        /* Arguments:                                                             */
        /*     brdIo      : The entropy reader, positioned at this block.         */
        /*     tblAc      : The AC Huffman table this scan selected.              */
        /*     schIn      : The scan header, for Ss, Se, Ah and Al.               */
        /*     iEobRunIo  : The scan's end-of-band run, in blocks; read and       */
        /*                  written here.                                         */
        /*     arrBlockIo : The array holding the block's 64 raw coefficients,    */
        /*                  natural order, refined in place.                      */
        /*     iBase      : Index in arrBlockIo of the block's first coefficient. */
        /*     sReason    : Receives the cause when the return is false.          */
        /*                                                                        */
        /* Returns:                                                               */
        /*     bool       : true when this scan's contribution was read;          */
        /*                  false when the stream is malformed.                   */
        /*------------------------------------------------------------------------*/

        private static bool Jpeg_TryDecodeBlockProgAcAt(JPEGBR_clsBitReader brdIo,
                                                        JPEGHT_clsHuffmanTable tblAc,
                                                        JPEGS_clsScanHeader schIn,
                                                        ref int iEobRunIo,
                                                        short[] arrBlockIo, int iBase,
                                                        out string sReason)
        {
            bool bBit;
            int  iShift;
            int  iBitValue;
            int  iPrefix;
            int  iPacked;
            int  iSymbol;
            int  iRun;
            int  iMagBits;
            int  iValue;
            int  iNewValue;
            int  iExtra;
            int  iZig;
            int  k;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (schIn.JPEGS_iSpectralStart == 0)
            {   /* An AC scan that claims to start at the DC. The two are   */
                /* coded by different rules and cannot share a scan.        */
                sReason = "JPEG: a progressive AC scan may not start at " +
                          "coefficient 0, which is the DC";
                return(false);
            }

            if (schIn.JPEGS_iApproxHigh == 0)
            {   /* FIRST PASS over this band: values arrive whole, shifted up   */
                /* by Al so later refinements have room underneath.             */
                iShift = schIn.JPEGS_iApproxLow;

                if (iEobRunIo > 0)
                {   /* A previous block's end-of-band run still covers this   */
                    /* block, so NOTHING is read and the band stays           */
                    /* untouched.  In a valid first-pass progression those    */
                    /* coefficients are still zero.                           */
                    iEobRunIo = iEobRunIo - 1;

                    /* Covered by the run, and correctly left untouched. */
                    return(true);
                }

                /* The walk covers this scan's band, not the whole block. */
                k = schIn.JPEGS_iSpectralStart;

                do
                {   /* One (run, value) pair per iteration, or one fast hit. */
                    brdIo.JPEGBR_PeekFast(out iPrefix);

                    /* Zero in the table means the pair did not fit its packing. */
                    iPacked = (int)tblAc.JPEGHT_arrFastAc[iPrefix];

                    if (iPacked != 0)
                    {   /* FAST PATH: run, coefficient and bit cost in one     */
                        /* table read, exactly as the baseline loop does it.   */
                        k = k + ((iPacked >> 4) & 15);

                        if (!brdIo.JPEGBR_TrySpendBits(iPacked & 15, out sReason))
                        {   /* The reader refused: the file is truncated    */
                            /* inside this code, a shortfall the window's   */
                            /* padding hid from the peek.                   */
                            return(false);
                        }

                        /* The scatter, the value raised to its bit position;   */
                        /* the slot is offset by the block's base.              */
                        iZig = iBase + (int)JPEG_arrDezigzag[k];
                        k    = k + 1;

                        if (!Jpeg_Mul2ShortsValid(iPacked >> 8, 1 << iShift))
                        {   /* Raised, it would not fit a short: refused, as   */
                            /* the baseline path refuses its products.         */
                            sReason = "JPEG: progressive AC coefficient at zig-zag " +
                                      (k - 1).ToString() + " is out of range";
                            return(false);
                        }

                        /* Raised to its bit position. */
                        arrBlockIo[iZig] = (short)((iPacked >> 8) * (1 << iShift));
                    }
                    else
                    {   /* SLOW PATH: the symbol and magnitude read apart. */
                        if (!brdIo.JPEGBR_TryDecodeHuffman(tblAc, out iSymbol,
                                                           out sReason))
                        {   /* An AC code the table does not contain. */
                            return(false);
                        }

                        /* The symbol packs the zero run high, the width low. */
                        iMagBits = iSymbol & 0x0F;
                        iRun     = iSymbol >> 4;

                        if (iMagBits == 0)
                        {   /* No magnitude bits: a structural symbol. */
                            if (iRun < 15)
                            {   /* END-OF-BAND RUN. The band is empty in this   */
                                /* block and in the next (1 << r) - 1 blocks,   */
                                /* with r further bits refining the count.      */
                                iEobRunIo = 1 << iRun;

                                if (iRun > 0)
                                {   /* A longer run carries its extra length. */
                                    if (!brdIo.JPEGBR_TryGetBits(iRun, out iExtra,
                                                                 out sReason))
                                    {   /* The run length ran off the end. */
                                        return(false);
                                    }

                                    /* The extra bits lengthen the run's count. */
                                    iEobRunIo = iEobRunIo + iExtra;
                                }

                                /* This block is the first the run covers, so   */
                                /* it is spent here and the rest carry over.    */
                                iEobRunIo = iEobRunIo - 1;
                                break;
                            }

                            /* ZRL: sixteen zeroes, position only. */
                            k = k + 16;
                        }
                        else
                        {   /* A real coefficient after iRun zeroes. */
                            k = k + iRun;

                            /* The scatter; the padding takes a run past 63,   */
                            /* and the slot is offset by the block's base.     */
                            iZig = iBase + (int)JPEG_arrDezigzag[k];
                            k    = k + 1;

                            if (!brdIo.JPEGBR_TryReceiveExtend(iMagBits, out iValue,
                                                               out sReason))
                            {   /* The magnitude bits ran out. */
                                return(false);
                            }

                            if (!Jpeg_Mul2ShortsValid(iValue, 1 << iShift))
                            {   /* Raised, it would not fit a short: refused,   */
                                /* as the fast path above refuses it.           */
                                sReason = "JPEG: progressive AC coefficient at zig-zag " +
                                          (k - 1).ToString() + " is out of range";
                                return(false);
                            }

                            /* Raised to its bit position. */
                            arrBlockIo[iZig] = (short)(iValue * (1 << iShift));
                        }
                    }
                }
                while (k <= schIn.JPEGS_iSpectralEnd);
            }
            else
            {   /* REFINEMENT PASS: one more bit for everything already here,   */
                /* and possibly one newly introduced coefficient.               */
                iBitValue = 1 << schIn.JPEGS_iApproxLow;

                if (iEobRunIo > 0)
                {   /* The band introduces nothing new in this block -- but   */
                    /* every coefficient ALREADY in it still spends its       */
                    /* correction bit, so this is emphatically not a skip.    */
                    iEobRunIo = iEobRunIo - 1;

                    for (k = schIn.JPEGS_iSpectralStart;
                         k <= schIn.JPEGS_iSpectralEnd; k++)
                    {   /* One band position per iteration: its slot, offset   */
                        /* by the block's base.                                */
                        iZig = iBase + (int)JPEG_arrDezigzag[k];

                        if (arrBlockIo[iZig] != 0)
                        {   /* A live coefficient, so a bit is waiting. */
                            if (!brdIo.JPEGBR_TryGetBit(out bBit, out sReason))
                            {   /* The file is truncated at a correction bit. */
                                return(false);
                            }

                            /* The rule the other refinement walk shares. */
                            Jpeg_ApplyRefinementBit(arrBlockIo, iZig, bBit, iBitValue);
                        }
                    }
                }
                else
                {   /* The ordinary refinement walk: symbols name runs of      */
                    /* ZERO positions and introduce at most one coefficient.   */
                    k = schIn.JPEGS_iSpectralStart;

                    do
                    {   /* One symbol, then the advance it describes. */
                        if (!brdIo.JPEGBR_TryDecodeHuffman(tblAc, out iSymbol,
                                                           out sReason))
                        {   /* An AC code the table does not contain. */
                            return(false);
                        }

                        /* The symbol's two nibbles, and no new value so far. */
                        iMagBits  = iSymbol & 0x0F;
                        iRun      = iSymbol >> 4;
                        iNewValue = 0;

                        if (iMagBits == 0)
                        {   /* Structural: an end-of-band run, or a ZRL. */
                            if (iRun < 15)
                            {   /* END-OF-BAND RUN, one shorter than the       */
                                /* first-pass form because this block is       */
                                /* finished by the advance below rather than   */
                                /* by breaking out.                            */
                                iEobRunIo = (1 << iRun) - 1;

                                if (iRun > 0)
                                {   /* Extra length bits, as in the first pass. */
                                    if (!brdIo.JPEGBR_TryGetBits(iRun, out iExtra,
                                                                 out sReason))
                                    {   /* The run length ran off the end. */
                                        return(false);
                                    }

                                    /* The extra bits lengthen the run's count. */
                                    iEobRunIo = iEobRunIo + iExtra;
                                }

                                /* Force the advance to run to the end of the   */
                                /* band, spending every correction bit on the   */
                                /* way, and introduce nothing.                  */
                                iRun = JPEG_BLOCK_SAMPLES;
                            }

                            /* r == 15 with s == 0 needs no branch: see the   */
                            /* function header.                               */
                        }
                        else
                        {   /* A coefficient is being introduced. */
                            if (iMagBits != 1)
                            {   /* A refinement can only ever ADD one unit at   */
                                /* position Al, so the only legal magnitude     */
                                /* width is 1. Anything else means the stream   */
                                /* and the table disagree.                      */
                                sReason = "JPEG: progressive AC refinement " +
                                          "magnitude width " + iMagBits.ToString() +
                                          " is illegal; only 1 is defined";
                                return(false);
                            }

                            if (!brdIo.JPEGBR_TryGetBit(out bBit, out sReason))
                            {   /* The file is truncated at the sign bit. */
                                return(false);
                            }

                            if (bBit)
                            {   /* Sign bit set: the new coefficient is   */
                                /* positive.                              */
                                iNewValue = iBitValue;
                            }
                            else
                            {   /* Clear: negative. */
                                iNewValue = -iBitValue;
                            }
                        }

                        /* ADVANCE BY iRun, spending a correction bit at every    */
                        /* live coefficient passed and counting down only the     */
                        /* zero ones, then plant the new value in the zero slot   */
                        /* the run lands on.                                      */
                        while (k <= schIn.JPEGS_iSpectralEnd)
                        {   /* One band position per iteration: its slot, offset   */
                            /* by the block's base.                                */
                            iZig = iBase + (int)JPEG_arrDezigzag[k];
                            k    = k + 1;

                            if (arrBlockIo[iZig] != 0)
                            {   /* Live: this position owes a correction bit   */
                                /* and does NOT count against the run.         */
                                if (!brdIo.JPEGBR_TryGetBit(out bBit, out sReason))
                                {   /* The file is truncated at a correction bit. */
                                    return(false);
                                }

                                /* The rule the end-of-band walk shares. */
                                Jpeg_ApplyRefinementBit(arrBlockIo, iZig, bBit,
                                                        iBitValue);
                            }
                            else
                            {   /* A zero position, which is what the run   */
                                /* counts.                                  */
                                if (iRun == 0)
                                {   /* The run is spent, so this slot is where   */
                                    /* the new coefficient goes -- and writing   */
                                    /* a zero here, the ZRL case, is a correct   */
                                    /* no-op.                                    */
                                    arrBlockIo[iZig] = (short)iNewValue;
                                    break;
                                }

                                /* One more zero position of the run passed. */
                                iRun = iRun - 1;
                            }
                        }
                    }
                    while (k <= schIn.JPEGS_iSpectralEnd);
                }
            }

            /* This scan's contribution to the block's band is in place. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_ApplyRefinementBit:                                           */
        /*                                                                    */
        /* Applies one successive-approximation correction bit to a           */
        /* coefficient that is already non-zero.                              */
        /*                                                                    */
        /* FACTORED OUT BECAUSE THE REFINEMENT PASS DOES THIS IN TWO PLACES   */
        /* -- once inside an end-of-band run and once during the ordinary     */
        /* advance -- and the two must agree exactly.  The rule is easy to    */
        /* state and easy to get subtly wrong: the bit moves the magnitude    */
        /* AWAY FROM ZERO by one unit, so a positive coefficient rises and a  */
        /* negative one falls, and nothing happens at all when that unit is   */
        /* already present.  Two copies would be two chances to write the     */
        /* positive case correctly and the negative case as an OR.            */
        /*                                                                    */
        /* Not a Try function: it cannot fail.  The caller has already read   */
        /* the bit and established that the coefficient is non-zero, so there */
        /* is no input left that could be rejected.                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrBlockIo : The block being refined, in natural order.        */
        /*     iZig       : Index in arrBlockIo of the coefficient to touch:  */
        /*                  its natural-order position plus the block's       */
        /*                  base in the array.                                */
        /*     bBitSet    : The correction bit just read from the stream.     */
        /*     iBitValue  : The magnitude one unit represents, 1 << Al.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void       : The coefficient is updated in place.              */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_ApplyRefinementBit(short[] arrBlockIo, int iZig,
                                                    bool bBitSet, int iBitValue)
        {
            if (!bBitSet)
            {   /* A clear bit says this coefficient is already as precise as   */
                /* this scan can make it.                                       */
                return;
            }

            if ((arrBlockIo[iZig] & iBitValue) != 0)
            {   /* The unit's bit is already set in the value: nothing is   */
                /* added, as in stb.  Its source gives no reason for the    */
                /* test, so none is claimed here.                           */
                return;
            }

            if (arrBlockIo[iZig] > 0)
            {   /* Positive: away from zero is upward. */
                arrBlockIo[iZig] = (short)(arrBlockIo[iZig] + iBitValue);
            }
            else
            {   /* Negative: away from zero is downward. */
                arrBlockIo[iZig] = (short)(arrBlockIo[iZig] - iBitValue);
            }
        }

        /*----------------------------------------------------------------------*/
        /* Jpeg_TryParseSos:                                                    */
        /*                                                                      */
        /* Parses an SOS segment into a JPEGS_clsScanHeader.  The entropy-coded */
        /* bytes begin immediately after it, with no length and no marker to    */
        /* announce them, which is why this is the one segment whose parse      */
        /* has to leave the reader exactly where it stopped.                    */
        /*                                                                      */
        /* Transcoded from stbi__process_scan_header.                           */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     brIo     : Positioned on the segment length.  Left immediately   */
        /*                after the segment, on the first entropy byte.         */
        /*     hdrIn    : The frame header, needed to resolve component ids     */
        /*                and to know whether progressive rules apply.          */
        /*     schOut   : Receives the parsed scan header; null on failure.  A  */
        /*                new record every scan.                                */
        /*     sReason  : Set to the cause when the return is false.            */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool     : true when the scan header is valid and consistent     */
        /*                with the frame; false when it is refused, sReason     */
        /*                saying why.                                           */
        /*----------------------------------------------------------------------*/

        private static bool Jpeg_TryParseSos(BYTER_clsReader brIo, JPEGH_clsHeader hdrIn,
                                             out JPEGS_clsScanHeader schOut, out string sReason)
        {
            JPEGS_clsScanHeader schNew;
            int                 iLength;
            int                 iCount;
            int                 iId;
            int                 iTables;
            int                 iApprox;
            int                 iWhich;
            int                 i;

            /* Fail closed: no scan header unless every test below passes. */
            schOut  = null;
            sReason = "";

            if (!Jpeg_TryReadSegmentLength(brIo, JPEG_MARKER_SOS, out iLength, out sReason))
            {   /* No length where the segment must start. */
                return(false);
            }

            if (!brIo.BYTER_TryReadU8(out iCount))
            {   /* The payload ended before the component count. */
                sReason = "JPEG: SOS ended where its component count belongs";
                return(false);
            }

            if (iCount < 1 || iCount > JPEG_MAX_COMPONENTS ||
                iCount > hdrIn.JPEGH_iComponentCount)
            {   /* A scan cannot carry more components than the frame has,   */
                /* and cannot carry none.                                    */
                sReason = "JPEG: SOS names " + iCount.ToString() +
                          " components but the frame has " +
                          hdrIn.JPEGH_iComponentCount.ToString();
                return(false);
            }

            /* The payload is fixed by the component count: one byte of count,   */
            /* two per component, then the three spectral bytes.  The two the    */
            /* length field counts for itself are already gone from iLength.     */
            /* Checking it here means a damaged count is caught before it        */
            /* drives the loop below.                                            */
            if (iLength != (JPEG_SOS_FIXED_BYTES + (2 * iCount)))
            {   /* The declared length contradicts the component count. */
                sReason = "JPEG: SOS length " +
                          (iLength + JPEG_SEGMENT_LENGTH_BYTES).ToString() +
                          " does not match its " + iCount.ToString() +
                          " components";
                return(false);
            }

            /* One entry per scanned component in each of the three arrays. */
            schNew                         = new JPEGS_clsScanHeader();
            schNew.JPEGS_iComponentCount   = iCount;
            schNew.JPEGS_arrComponentIndex = new int[iCount];
            schNew.JPEGS_arrDcTable        = new int[iCount];
            schNew.JPEGS_arrAcTable        = new int[iCount];

            for (i = 0; i < iCount; i++)
            {   /* One scanned component per iteration. */
                if (!brIo.BYTER_TryReadU8(out iId))
                {   /* Ran out inside the component list. */
                    sReason = "JPEG: SOS ended at component " + i.ToString();
                    return(false);
                }

                if (!brIo.BYTER_TryReadU8(out iTables))
                {   /* The id arrived but not its table selectors. */
                    sReason = "JPEG: SOS component " + i.ToString() +
                              " has no table selector byte";
                    return(false);
                }

                /* Resolve the id to a frame component. A linear search over    */
                /* at most four entries, which is what the format's own         */
                /* structure invites -- ids are arbitrary bytes, not indices.   */
                for (iWhich = 0; iWhich < hdrIn.JPEGH_iComponentCount; iWhich++)
                {   /* Compare against each frame component's declared id. */
                    if (hdrIn.JPEGH_arrComponents[iWhich].JPEGC_iId == iId)
                    {   /* Found the component this scan entry refers to. */
                        break;
                    }
                }

                if (iWhich == hdrIn.JPEGH_iComponentCount)
                {   /* An id the frame never declared. Refused rather than   */
                    /* guessed at, because guessing produces a decode that   */
                    /* looks right and assigns the wrong plane.              */
                    sReason = "JPEG: SOS names component id " + iId.ToString() +
                              ", which the frame header does not declare";
                    return(false);
                }

                /* The selector byte packs Td high and Ta low. */
                schNew.JPEGS_arrDcTable[i] = iTables >> 4;
                schNew.JPEGS_arrAcTable[i] = iTables & 0x0F;

                if (schNew.JPEGS_arrDcTable[i] >= JPEG_MAX_HUFF_TABLES)
                {   /* Td is four bits wide but only four tables exist. */
                    sReason = "JPEG: SOS component " + i.ToString() +
                              " selects DC Huffman table " +
                              schNew.JPEGS_arrDcTable[i].ToString() +
                              ", which is out of range";
                    return(false);
                }

                if (schNew.JPEGS_arrAcTable[i] >= JPEG_MAX_HUFF_TABLES)
                {   /* Ta, same reasoning. */
                    sReason = "JPEG: SOS component " + i.ToString() +
                              " selects AC Huffman table " +
                              schNew.JPEGS_arrAcTable[i].ToString() +
                              ", which is out of range";
                    return(false);
                }

                /* The frame's index for the id, which is what the scan uses. */
                schNew.JPEGS_arrComponentIndex[i] = iWhich;
            }

            if (!brIo.BYTER_TryReadU8(out schNew.JPEGS_iSpectralStart) ||
                !brIo.BYTER_TryReadU8(out schNew.JPEGS_iSpectralEnd) ||
                !brIo.BYTER_TryReadU8(out iApprox))
            {   /* The three bytes that close every SOS. */
                sReason = "JPEG: SOS ended before its spectral selection bytes";
                return(false);
            }

            /* The last byte packs Ah high and Al low. */
            schNew.JPEGS_iApproxHigh = iApprox >> 4;
            schNew.JPEGS_iApproxLow  = iApprox & 0x0F;

            if (hdrIn.JPEGH_bProgressive)
            {   /* A progressive scan codes a band of coefficients at a band       */
                /* of bit positions, so all four values -- Ss, Se, and Ah and      */
                /* Al sharing a byte -- carry real meaning, and their ranges are   */
                /* what is checked here; the progressive scan walk adds one more   */
                /* refusal, an AC scan naming more than one component.             */
                /* Only the ranges, as stb checks them: a refinement scan's Al     */
                /* need not be one below its Ah, and no scan is held to the        */
                /* scans before it -- a DC first pass ahead of the AC bands,       */
                /* each band refined a bit at a time.  libjpeg-turbo 3.1.4         */
                /* refuses the first and only warns of the second; here each       */
                /* scan's bits go where its own header puts them.                  */
                if (schNew.JPEGS_iSpectralStart > JPEG_MAX_SPECTRAL ||
                    schNew.JPEGS_iSpectralEnd > JPEG_MAX_SPECTRAL ||
                    schNew.JPEGS_iSpectralStart > schNew.JPEGS_iSpectralEnd ||
                    schNew.JPEGS_iApproxHigh > JPEG_MAX_APPROX ||
                    schNew.JPEGS_iApproxLow > JPEG_MAX_APPROX)
                {   /* A band that does not exist or runs backwards. */
                    sReason = "JPEG: progressive SOS has an impossible spectral " +
                              "selection: Ss=" + schNew.JPEGS_iSpectralStart.ToString() +
                              " Se=" + schNew.JPEGS_iSpectralEnd.ToString() +
                              " Ah=" + schNew.JPEGS_iApproxHigh.ToString() +
                              " Al=" + schNew.JPEGS_iApproxLow.ToString();
                    return(false);
                }
            }
            else
            {   /* A baseline scan codes the whole block at full precision,   */
                /* so Ss and the Ah / Al pair each have one legal value, 0,   */
                /* checked here; Se is tolerated and forced below.  The       */
                /* checks help catch a progressive file carrying a baseline   */
                /* frame marker -- most of its scans start past the DC or     */
                /* refine bits -- before its bytes decode to noise as         */
                /* baseline coefficients.                                     */
                if (schNew.JPEGS_iSpectralStart != 0)
                {   /* A baseline scan that claims not to start at the DC. */
                    sReason = "JPEG: baseline SOS must start at coefficient 0, not " +
                              schNew.JPEGS_iSpectralStart.ToString();
                    return(false);
                }

                if (schNew.JPEGS_iApproxHigh != 0 || schNew.JPEGS_iApproxLow != 0)
                {   /* Successive approximation in a baseline scan. */
                    sReason = "JPEG: baseline SOS must not use successive " +
                              "approximation, but declares Ah=" +
                              schNew.JPEGS_iApproxHigh.ToString() + " Al=" +
                              schNew.JPEGS_iApproxLow.ToString();
                    return(false);
                }

                /* Se is tolerated at any value and forced, exactly as the       */
                /* source does, whose comment says it "should be 63, but might   */
                /* be 0": the baseline walk covers the whole block whatever      */
                /* the byte says, so it carries nothing to preserve.             */
                schNew.JPEGS_iSpectralEnd = JPEG_MAX_SPECTRAL;
            }

            /* Handed to the caller only now that all of it has passed. */
            schOut = schNew;

            /* A scan header consistent with its frame, and the reader is now   */
            /* sitting on the first entropy-coded byte.                         */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryWalkToScan:                                                */
        /*                                                                    */
        /* Continues a walk that has already reached the frame header, past   */
        /* any further table segments, and stops having parsed the first SOS. */
        /*                                                                    */
        /* WHY THIS IS A SEPARATE WALK RATHER THAN AN EXTENSION OF            */
        /* JPEG_TryWalkToFrameHeader, which is the thing not to "tidy up"     */
        /* later: that function is also the body of JPEG_TryReadHeader, the   */
        /* cheap header-only entry point.  It stops at SOF ON PURPOSE,        */
        /* because that is the last byte it needs, and reading on to the      */
        /* first SOS would make a header probe parse every table segment as   */
        /* well.  Decoding needs more, so decoding calls this afterwards.     */
        /*                                                                    */
        /* This form builds the tables as they come; Jpeg_TryWalkToScanWith   */
        /* takes a tables object.  brIo and hdrIo must not be null (a null    */
        /* one throws once used).                                             */
        /*                                                                    */
        /* Jpeg_WriteMarkerSegments itself puts DHT after SOF, so a decoder   */
        /* that skipped this walk would find no Huffman tables even in this   */
        /* library's own files.                                               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : Positioned immediately after the frame header.    */
        /*                  Left on the first entropy-coded byte.             */
        /*     hdrIo      : The frame header. A DRI met here updates its      */
        /*                  restart interval, which is why it is in/out.      */
        /*     arrQuantIo : The four 64-entry quantisation tables, in natural */
        /*                  order. Filled by any DQT met here.                */
        /*     arrHuffIo  : The eight Huffman table slots. Filled by any DHT. */
        /*     schOut     : Receives the parsed scan header; null on failure. */
        /*     sReason    : Set to the cause when the return is false.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when an SOS was reached and parsed; false    */
        /*                  when the walk or the scan header is refused,      */
        /*                  sReason saying why.                               */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryWalkToScan(BYTER_clsReader brIo, JPEGH_clsHeader hdrIo,
                                              int[][] arrQuantIo,
                                              JPEGHT_clsHuffmanTable[] arrHuffIo,
                                              out JPEGS_clsScanHeader schOut,
                                              out string sReason)
        {
            /* The walk with no tables object: tables made as they come. */
            return(Jpeg_TryWalkToScanWith(brIo, hdrIo, arrQuantIo, arrHuffIo, null, out schOut,
                                          out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryWalkToScanWith:                                            */
        /*                                                                    */
        /* JPEG_TryWalkToScan's whole walk, with a tables object the DQT and  */
        /* DHT segments before the first scan build into -- what              */
        /* JPEG_TryDecodeInto calls.                                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : as JPEG_TryWalkToScan.                            */
        /*     hdrIo      : as JPEG_TryWalkToScan.                            */
        /*     arrQuantIo : as JPEG_TryWalkToScan.                            */
        /*     arrHuffIo  : as JPEG_TryWalkToScan.                            */
        /*     tsIo       : The tables object, or null.                       */
        /*     schOut     : as JPEG_TryWalkToScan.                            */
        /*     sReason    : as JPEG_TryWalkToScan.                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : as JPEG_TryWalkToScan.                                  */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryWalkToScanWith(BYTER_clsReader brIo, JPEGH_clsHeader hdrIo,
                                                   int[][] arrQuantIo,
                                                   JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                   JPEGTS_clsTableStore tsIo,
                                                   out JPEGS_clsScanHeader schOut,
                                                   out string sReason)
        {
            int iMarker;

            /* Fail closed: no scan header unless an SOS parses below. */
            schOut  = null;
            sReason = "";

            for (;;)
            {   /* One marker per iteration until SOS or an error ends it. */
                if (!JPEG_TryReadMarker(brIo, out iMarker, out sReason))
                {   /* The file ended with no scan in it, so it declares an   */
                    /* image and then never codes one.                        */
                    sReason = "JPEG: no scan (SOS) before the end of the data";
                    return(false);
                }

                if (iMarker == JPEG_MARKER_SOS)
                {   /* The thing we came for. */
                    return(Jpeg_TryParseSos(brIo, hdrIo, out schOut, out sReason));
                }

                if (iMarker == JPEG_MARKER_EOI)
                {   /* EOI appeared without any scan. This distinguishes an     */
                    /* explicit end marker from running out of bytes; it does   */
                    /* not establish why the scan is missing.                   */
                    sReason = "JPEG: reached EOI without finding a scan";
                    return(false);
                }

                if (JPEG_IsStartOfFrame(iMarker))
                {   /* A second frame header. Multi-frame JPEG is not a thing   */
                    /* this library decodes, and silently taking the first      */
                    /* would be a guess about which one the data belongs to.    */
                    sReason = "JPEG: a second frame header (" +
                              JPEG_MarkerToText(iMarker) +
                              ") appeared before any scan";
                    return(false);
                }

                if (!Jpeg_TryProcessSegment(brIo, iMarker, hdrIo, arrQuantIo, arrHuffIo, tsIo,
                                            out sReason))
                {   /* A malformed segment, or one this library does not   */
                    /* support.  The message already names which.          */
                    return(false);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_ComponentBlockCounts:                                         */
        /*                                                                    */
        /* Works out how many 8x8 blocks one component occupies, across and   */
        /* down, in a NON-INTERLEAVED scan.                                   */
        /*                                                                    */
        /* THESE ARE NOT THE FRAME's MCU COUNTS, AND THE DIFFERENCE MATTERS.  */
        /* An interleaved scan is walked in MCUs, and a component's blocks    */
        /* inside one are fixed by its sampling factors.  A non-interleaved   */
        /* scan's MCU is one block of its component: the scan is that         */
        /* component's own blocks in raster order, and how many there are     */
        /* depends only on the component's own effective size.  The frame's   */
        /* MCU counts can differ from it: at a width of 17 with luma sampled  */
        /* 2 and chroma 1, the frame has two MCUs across and luma three       */
        /* blocks, so using them here would decode too FEW of a               */
        /* full-resolution component's blocks.                                */
        /*                                                                    */
        /* The effective size is the image size scaled by this component's    */
        /* sampling factors against the maxima, rounded UP -- a chroma plane  */
        /* at half resolution still needs a whole final block for an odd      */
        /* remainder.                                                         */
        /*                                                                    */
        /* Not a Try function: every input has already been validated by      */
        /* Jpeg_TryParseSof, which rejects a zero factor and a zero           */
        /* dimension, so there is no failure left to report.                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     hdrIn        : The frame header, for the image size and the    */
        /*                    sampling maxima.                                */
        /*     iComponent   : Index into hdrIn.JPEGH_arrComponents.           */
        /*     iBlocksXOut  : Receives the block count across.                */
        /*     iBlocksYOut  : Receives the block count down.                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void         : Both counts are at least 1.                     */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_ComponentBlockCounts(JPEGH_clsHeader hdrIn, int iComponent,
                                                      out int iBlocksXOut,
                                                      out int iBlocksYOut)
        {
            JPEGC_clsComponent cmpUse;
            int                iEffectiveWidth;
            int                iEffectiveHeight;

            /* The component whose factors scale the image size below. */
            cmpUse = hdrIn.JPEGH_arrComponents[iComponent];

            /* Scale by this component's factors against the frame's maxima,   */
            /* rounding up so a partial sample still gets covered.             */
            iEffectiveWidth = ((hdrIn.JPEGH_iWidth * cmpUse.JPEGC_iHorizontalFactor) +
                               hdrIn.JPEGH_iMaxHorizontalFactor - 1) /
                              hdrIn.JPEGH_iMaxHorizontalFactor;

            iEffectiveHeight = ((hdrIn.JPEGH_iHeight * cmpUse.JPEGC_iVerticalFactor) +
                                hdrIn.JPEGH_iMaxVerticalFactor - 1) /
                               hdrIn.JPEGH_iMaxVerticalFactor;

            /* Then round each up to whole blocks. */
            iBlocksXOut = (iEffectiveWidth + 7) / 8;
            iBlocksYOut = (iEffectiveHeight + 7) / 8;
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryDecodeScanBlocks:                                          */
        /*                                                                    */
        /* Decodes a whole baseline scan into coefficient blocks, handling    */
        /* restart markers: one component's blocks in raster order, or        */
        /* several components taking turns inside each MCU.  Every block      */
        /* comes out dequantised and in natural order.                        */
        /*                                                                    */
        /* HOW RESTARTS WORK, because the countdown is easy to get subtly     */
        /* wrong.  In a non-interleaved scan every BLOCK is one MCU, so the   */
        /* interval counts blocks; in an interleaved scan it counts MCUs.     */
        /* Between continuing intervals the encoder writes an RSTn marker,    */
        /* flushes to a byte boundary and resets its own DC predictor; the    */
        /* decoder must discard its partial byte, clear the predictor and     */
        /* carry on, which Jpeg_TryHandleRestart does.  If what is waiting is */
        /* NOT a restart marker the scan simply ENDS -- that is the source's  */
        /* behaviour, and it yields the blocks decoded so far rather than     */
        /* nothing at all.                                                    */
        /* The positions never reached, and a component the scan does not     */
        /* name, stay null, which the caller has to handle.                   */
        /*                                                                    */
        /* Transcoded from the baseline half of                               */
        /* stbi__parse_entropy_coded_data, minus the IDCT call, which this    */
        /* function deliberately leaves to its caller.                        */
        /*                                                                    */
        /* The block grid is sized by the frame -- each component's slots,    */
        /* and its blocks, small one by one but the frame's coefficients      */
        /* together -- so no memory for any of it is answered false with the  */
        /* component named; the per-scan tables and the bit reader are small, */
        /* the runtime's.                                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo          : Positioned on the first entropy-coded byte.    */
        /*     hdrIn         : The frame header.                              */
        /*     schIn         : The scan header from Jpeg_TryParseSos.         */
        /*     arrQuantIn    : The four quantisation tables, natural order.   */
        /*     arrHuffIn     : The eight Huffman table slots.                 */
        /*     arrBlocksOut  : Receives, per frame component, one 64-entry    */
        /*                     block per position in raster order, or null.   */
        /*     arrBlocksXOut : Receives each component's block count across,  */
        /*                     so the caller can index the array above.       */
        /*     arrBlocksYOut : Receives each component's block count down.    */
        /*     iMarkerOut    : Receives the marker that ended the scan, or    */
        /*                     JPEG_MARKER_NONE when the scan ended before    */
        /*                     the reader met one -- the caller then scans    */
        /*                     for it.                                        */
        /*     sReason       : Set to the cause when the return is false.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when the scan was read, to its end or to  */
        /*                     a stop where a restart was due; false on a     */
        /*                     missing table, a corrupt block or no memory.   */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeScanBlocks(BYTER_clsReader brIo, JPEGH_clsHeader hdrIn,
                                                    JPEGS_clsScanHeader schIn,
                                                    int[][] arrQuantIn,
                                                    JPEGHT_clsHuffmanTable[] arrHuffIn,
                                                    out short[][][] arrBlocksOut,
                                                    out int[] arrBlocksXOut,
                                                    out int[] arrBlocksYOut,
                                                    out int iMarkerOut,
                                                    out string sReason)
        {
            JPEGCS_clsCoefficientStore[] arrStores;
            JPEGCS_clsCoefficientStore   storeUse;
            short[][][]                  arrBlocks;
            short[]                      arrBlock;
            int[]                        arrBlocksX;
            int[]                        arrBlocksY;
            int                          iSlots;
            int                          c;
            int                          s;

            /* THE COVER of JPEG_TryDecodeScanBlocksInto: fail closed, then a   */
            /* fresh store per frame component with no arrays -- the walk       */
            /* gives each scanned one its own, and none is already supplied.    */
            arrBlocksOut  = null;
            arrBlocksXOut = null;
            arrBlocksYOut = null;
            arrStores     = new JPEGCS_clsCoefficientStore[hdrIn.JPEGH_iComponentCount];

            for (c = 0; c < arrStores.Length; c++)
            {   /* One empty store per frame component. */
                arrStores[c] = new JPEGCS_clsCoefficientStore();
            }

            if (!JPEG_TryDecodeScanBlocksInto(brIo, hdrIn, schIn, arrQuantIn, arrHuffIn,
                                              arrStores, out iMarkerOut, out sReason))
            {   /* Refused: the walk's reason, as it gave it. */
                return(false);
            }

            /* The cover's jagged shape: per frame component its scan grid's    */
            /* sizes and blocks, a 64-sample array per decoded block and null   */
            /* where the scan ended first; a component the scan did not carry   */
            /* stays null with sizes 0.                                         */
            arrBlocks  = new short[hdrIn.JPEGH_iComponentCount][][];
            arrBlocksX = new int[hdrIn.JPEGH_iComponentCount];
            arrBlocksY = new int[hdrIn.JPEGH_iComponentCount];

            for (c = 0; c < arrStores.Length; c++)
            {   /* One frame component per iteration. */
                storeUse = arrStores[c];

                if (!storeUse.JPEGCS_bHave)
                {   /* Not in this scan: left null, its sizes 0. */
                    continue;
                }

                /* The scan's grid, and its slot array. */
                arrBlocksX[c] = storeUse.JPEGCS_iBlocksX;
                arrBlocksY[c] = storeUse.JPEGCS_iBlocksY;
                iSlots        = storeUse.JPEGCS_iBlocksX * storeUse.JPEGCS_iBlocksY;

                try
                {   /* One slot per block of the scan's grid. */
                    arrBlocks[c] = new short[iSlots][];
                }
                catch (OutOfMemoryException)
                {   /* No memory for the grid: refused, the component and its   */
                    /* grid named.                                              */
                    sReason = "JPEG: no memory for component " + c.ToString() + "'s " +
                              arrBlocksX[c].ToString() + "x" + arrBlocksY[c].ToString() + " block grid";
                    return(false);
                }

                for (s = 0; s < iSlots; s++)
                {   /* One block slot per iteration: copied out when decoded. */
                    if (storeUse.JPEGCS_arrDecoded[storeUse.JPEGCS_iDecodedBase + s] == 0)
                    {   /* Never decoded: left null. */
                        continue;
                    }

                    try
                    {   /* The block's own 64-sample array. */
                        arrBlock = new short[JPEG_BLOCK_SAMPLES];
                    }
                    catch (OutOfMemoryException)
                    {   /* No memory for the coefficients: refused, the   */
                        /* component named.                               */
                        sReason = "JPEG: no memory for component " + c.ToString() + "'s coefficients";
                        return(false);
                    }

                    /* Its 64 samples from the store's run. */
                    Array.Copy(storeUse.JPEGCS_arrCoefficients,
                               storeUse.JPEGCS_iCoefficientsBase + (s * JPEG_BLOCK_SAMPLES),
                               arrBlock, 0, JPEG_BLOCK_SAMPLES);
                    arrBlocks[c][s] = arrBlock;
                }
            }

            /* Handed to the caller only now that every component is converted. */
            arrBlocksOut  = arrBlocks;
            arrBlocksXOut = arrBlocksX;
            arrBlocksYOut = arrBlocksY;

            /* The scan decoded as far as it goes, in the cover's jagged shape. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryDecodeScanBlocksInto:                                      */
        /*                                                                    */
        /* The store-based baseline scan walk, decoding one sequential scan   */
        /* straight                                                           */
        /* into the frame's component stores: each block at its place in its  */
        /* component's run, its decoded byte set.  JPEG_TryDecodeScanBlocks   */
        /* is its cover, converting the stores to its old jagged shape.       */
        /*                                                                    */
        /* A COMPONENT ALREADY SUPPLIED IS DECODED AND DISCARDED.  Its blocks */
        /* still have to be read -- they share one bit stream with the        */
        /* others -- so they go to a 64-sample block of this thread's own,    */
        /* and the store keeps the first scan's blocks.  This is what lets    */
        /* the later-scan walk decode straight into the same stores.          */
        /*                                                                    */
        /* A store with no arrays is given them here, sized to the            */
        /* component's MCU-aligned blocks; one with arrays must hold that     */
        /* many from its bases.  The scan's grid is the store's: MCU-aligned  */
        /* when interleaved, the component's own when not.  A scan that ends  */
        /* early (no restart where one belongs) yields what was decoded, the  */
        /* undecoded blocks' bytes left 0.  The arguments are not checked: a  */
        /* null one throws.                                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo        : Positioned on the scan's first entropy byte.     */
        /*     hdrIn       : The frame header.                                */
        /*     schIn       : The scan header.                                 */
        /*     arrQuantIn  : The four quantisation tables, natural order.     */
        /*     arrHuffIn   : The eight Huffman slots.                         */
        /*     arrStoresIo : One store per frame component.  Each component   */
        /*                   this scan supplies first is readied              */
        /*                   (Jpeg_TryPrepareStore: arrays made when absent,  */
        /*                   the scan's grid recorded) and its blocks decoded */
        /*                   into it.                                         */
        /*     iMarkerOut  : Receives the marker that ended the scan, or      */
        /*                   JPEG_MARKER_NONE when the scan ended before the  */
        /*                   reader met one -- the caller then scans for it.  */
        /*     sReason     : Set to the cause when the return is false.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when the scan was decoded as far as it      */
        /*                   goes; false on a missing table, a store too      */
        /*                   small, no memory, or a corrupt block.            */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeScanBlocksInto(BYTER_clsReader brIo, JPEGH_clsHeader hdrIn,
                                                        JPEGS_clsScanHeader schIn,
                                                        int[][] arrQuantIn,
                                                        JPEGHT_clsHuffmanTable[] arrHuffIn,
                                                        JPEGCS_clsCoefficientStore[] arrStoresIo,
                                                        out int iMarkerOut,
                                                        out string sReason)
        {
            JPEGBR_clsBitReader         brdEntropy;
            JPEGC_clsComponent          cmpUse;
            JPEGCS_clsCoefficientStore  storeUse;
            JPEGHT_clsHuffmanTable[]    arrScanDc;
            JPEGHT_clsHuffmanTable[]    arrScanAc;
            int[][]                     arrScanQuant;
            int[]                       arrScanIndex;
            bool[]                      arrDiscard;
            int[]                       arrDcPred;
            short[]                     arrTarget;
            int                         iTargetBase;
            int                         iComponent;
            int                         iToGo;
            int                         iInterval;
            int                         iSlot;
            int                         iBlockX;
            int                         iBlockY;
            int                         iSlotIndex;
            int                         k;
            int                         i;
            int                         j;
            int                         x;
            int                         y;

            /* Nothing met yet. */
            iMarkerOut = JPEG_MARKER_NONE;
            sReason    = "";

            /* Per SCANNED component, in the scan's own order. */
            arrScanIndex = new int[schIn.JPEGS_iComponentCount];
            arrScanQuant = new int[schIn.JPEGS_iComponentCount][];
            arrScanDc    = new JPEGHT_clsHuffmanTable[schIn.JPEGS_iComponentCount];
            arrScanAc    = new JPEGHT_clsHuffmanTable[schIn.JPEGS_iComponentCount];
            arrDiscard   = new bool[schIn.JPEGS_iComponentCount];

            /* The thread's discard block, made once. */
            if (Jpeg_arrDiscardBlock == null)
            {   /* This thread's first store-based scan. */
                Jpeg_arrDiscardBlock = new short[JPEG_BLOCK_SAMPLES];
            }

            /* RESOLVE EVERY SCANNED COMPONENT BEFORE DECODING ANYTHING.        */
            /* A table this scan needs but the file never defined is a fault    */
            /* in the FILE, and finding all of them up front means the reason   */
            /* names the missing table rather than reporting a corrupt block    */
            /* three hundred blocks later.                                      */
            for (k = 0; k < schIn.JPEGS_iComponentCount; k++)
            {   /* One scanned component per iteration, in interleave order. */
                iComponent      = schIn.JPEGS_arrComponentIndex[k];
                arrScanIndex[k] = iComponent;
                cmpUse          = hdrIn.JPEGH_arrComponents[iComponent];

                /* The frame, not the scan, says which DQT slot this one uses. */
                arrScanQuant[k] = arrQuantIn[cmpUse.JPEGC_iQuantTable];

                if (arrScanQuant[k] == null)
                {   /* A slot no DQT filled: the file names a table it never   */
                    /* defined, refused by name rather than decoded flat.      */
                    sReason = "JPEG: component " + iComponent.ToString() +
                              " needs quantisation table " +
                              cmpUse.JPEGC_iQuantTable.ToString() +
                              ", which the file never defined";
                    return(false);
                }

                /* The scan's DC selector, in the DC half of the eight slots. */
                iSlot        = (JPEG_HUFFMAN_CLASS_DC * JPEG_MAX_HUFF_TABLES) +
                               schIn.JPEGS_arrDcTable[k];
                arrScanDc[k] = arrHuffIn[iSlot];

                if (arrScanDc[k] == null)
                {   /* A scan selecting a DC table no DHT defined. */
                    sReason = "JPEG: the scan needs DC Huffman table " +
                              schIn.JPEGS_arrDcTable[k].ToString() +
                              ", which the file never defined";
                    return(false);
                }

                /* And its AC selector, in the AC half. */
                iSlot        = (JPEG_HUFFMAN_CLASS_AC * JPEG_MAX_HUFF_TABLES) +
                               schIn.JPEGS_arrAcTable[k];
                arrScanAc[k] = arrHuffIn[iSlot];

                if (arrScanAc[k] == null)
                {   /* Same for AC. Checked separately so the reason names   */
                    /* which of the two is missing.                          */
                    sReason = "JPEG: the scan needs AC Huffman table " +
                              schIn.JPEGS_arrAcTable[k].ToString() +
                              ", which the file never defined";
                    return(false);
                }

                /* THE TWO INTERLEAVE MODES SIZE THEIR GRIDS DIFFERENTLY, and   */
                /* this is the single most important difference between them.   */
                /* A non-interleaved scan holds exactly the blocks the          */
                /* component's own size needs.  An interleaved one is walked    */
                /* in whole MCUs, so the last MCU of a row or column is         */
                /* decoded in full even where it hangs off the edge -- the      */
                /* grid is MCU-ALIGNED and can be larger, and the surplus is    */
                /* dropped only at color conversion.                            */
                if (schIn.JPEGS_iComponentCount == 1)
                {   /* Non-interleaved: the component's own blocks. */
                    Jpeg_ComponentBlockCounts(hdrIn, iComponent, out iBlockX, out iBlockY);
                }
                else
                {   /* Interleaved: MCU-aligned, so a whole number of MCUs. */
                    iBlockX = hdrIn.JPEGH_iMcuCountX * cmpUse.JPEGC_iHorizontalFactor;
                    iBlockY = hdrIn.JPEGH_iMcuCountY * cmpUse.JPEGC_iVerticalFactor;
                }

                /* A component already supplied keeps its blocks: this scan's    */
                /* go to the discard block.  Any other is readied at this grid   */
                /* (a scan naming one component twice discards the second).      */
                storeUse = arrStoresIo[iComponent];

                if (storeUse.JPEGCS_bHave)
                {   /* Already supplied: discarded. */
                    arrDiscard[k] = true;
                }
                else if (!Jpeg_TryPrepareStore(hdrIn, iComponent, storeUse, iBlockX, iBlockY, false,
                                               out sReason))
                {   /* No memory for its run, or a caller's store too small. */
                    return(false);
                }
            }

            /* The predictors start at zero, and the reader over the entropy data. */
            arrDcPred  = new int[JPEG_MAX_COMPONENTS];
            brdEntropy = new JPEGBR_clsBitReader(brIo);

            /* A restart interval of zero means "no restarts", expressed as a   */
            /* countdown that cannot reach zero within any real image rather    */
            /* than as a flag tested in the inner loop. That is the source's    */
            /* trick and it keeps the hot path branch-free of the question.     */
            if (hdrIn.JPEGH_iRestartInterval > 0)
            {   /* DRI gave a real interval. */
                iInterval = hdrIn.JPEGH_iRestartInterval;
            }
            else
            {   /* No DRI, so nothing will ever restart. */
                iInterval = int.MaxValue;
            }

            /* The countdown starts full. */
            iToGo = iInterval;

            if (schIn.JPEGS_iComponentCount == 1)
            {   /* NON-INTERLEAVED: one component, its own blocks in raster   */
                /* order, every BLOCK one MCU for restarts.                   */
                iComponent = arrScanIndex[0];
                storeUse   = arrStoresIo[iComponent];
                Jpeg_ComponentBlockCounts(hdrIn, iComponent, out iBlockX, out iBlockY);

                for (y = 0; y < iBlockY; y++)
                {   /* One row of blocks per iteration. */
                    for (x = 0; x < iBlockX; x++)
                    {   /* One block per iteration: into its store slot, or the discard block. */
                        iSlotIndex = (y * iBlockX) + x;

                        if (arrDiscard[0])
                        {   /* Already supplied: read and dropped. */
                            arrTarget   = Jpeg_arrDiscardBlock;
                            iTargetBase = 0;
                        }
                        else
                        {   /* Its place in the component's run. */
                            arrTarget   = storeUse.JPEGCS_arrCoefficients;
                            iTargetBase = storeUse.JPEGCS_iCoefficientsBase + (iSlotIndex * JPEG_BLOCK_SAMPLES);
                        }

                        if (!Jpeg_TryDecodeBlockAt(brdEntropy, arrScanDc[0], arrScanAc[0],
                                                   arrScanQuant[0], arrDcPred, iComponent,
                                                   arrTarget, iTargetBase, out sReason))
                        {   /* A corrupt block. Refused rather than skipped:    */
                            /* the DC predictor is a running total, so every    */
                            /* later block would be wrong too and the damage    */
                            /* would look like a decoder fault, not bad data.   */
                            sReason = "JPEG: block (" + x.ToString() + "," +
                                      y.ToString() + "): " + sReason;
                            return(false);
                        }

                        if (!arrDiscard[0])
                        {   /* Decoded: its byte set. */
                            storeUse.JPEGCS_arrDecoded[storeUse.JPEGCS_iDecodedBase + iSlotIndex] = 1;
                        }

                        /* One block done against the restart interval. */
                        iToGo = iToGo - 1;

                        if (iToGo <= 0)
                        {   /* The interval expired; a continuing scan needs an RSTn here. */
                            if (!Jpeg_TryHandleRestart(brdEntropy, arrDcPred, null))
                            {   /* Not a restart: stop at this boundary,    */
                                /* which can also be the normal scan        */
                                /* end.  Keep the blocks already decoded.   */
                                iMarkerOut = brdEntropy.JPEGBR_iMarker;
                                return(true);
                            }

                            /* Resynchronised: a full interval again. */
                            iToGo = iInterval;
                        }
                    }
                }
            }
            else
            {   /* INTERLEAVED: the components take turns INSIDE each MCU,    */
                /* each contributing h x v blocks, and the whole MCU counts   */
                /* as one unit for restarts.  The order is the SCAN's, not    */
                /* the frame's, which is why arrScanIndex exists.             */
                for (j = 0; j < hdrIn.JPEGH_iMcuCountY; j++)
                {   /* One row of MCUs per iteration. */
                    for (i = 0; i < hdrIn.JPEGH_iMcuCountX; i++)
                    {   /* One MCU per iteration. */
                        for (k = 0; k < schIn.JPEGS_iComponentCount; k++)
                        {   /* One scanned component's blocks of this MCU per iteration. */
                            iComponent = arrScanIndex[k];
                            cmpUse     = hdrIn.JPEGH_arrComponents[iComponent];
                            storeUse   = arrStoresIo[iComponent];

                            for (y = 0; y < cmpUse.JPEGC_iVerticalFactor; y++)
                            {   /* One block row of the component within the MCU. */
                                for (x = 0; x < cmpUse.JPEGC_iHorizontalFactor; x++)
                                {   /* One block per iteration, at its grid position. */
                                    iBlockX = (i * cmpUse.JPEGC_iHorizontalFactor) + x;
                                    iBlockY = (j * cmpUse.JPEGC_iVerticalFactor) + y;

                                    if (arrDiscard[k])
                                    {   /* Already supplied: read and dropped. */
                                        arrTarget   = Jpeg_arrDiscardBlock;
                                        iTargetBase = 0;
                                        iSlotIndex  = 0;
                                    }
                                    else
                                    {   /* Its place in the MCU-aligned grid of the run. */
                                        iSlotIndex  = (iBlockY * storeUse.JPEGCS_iBlocksX) + iBlockX;
                                        arrTarget   = storeUse.JPEGCS_arrCoefficients;
                                        iTargetBase = storeUse.JPEGCS_iCoefficientsBase + (iSlotIndex * JPEG_BLOCK_SAMPLES);
                                    }

                                    if (!Jpeg_TryDecodeBlockAt(brdEntropy, arrScanDc[k],
                                                               arrScanAc[k], arrScanQuant[k],
                                                               arrDcPred, iComponent,
                                                               arrTarget, iTargetBase, out sReason))
                                    {   /* A corrupt block anywhere derails    */
                                        /* every component after it, because   */
                                        /* they share one bit stream.          */
                                        sReason = "JPEG: MCU (" + i.ToString() + "," +
                                                  j.ToString() + ") component " +
                                                  iComponent.ToString() + ": " + sReason;
                                        return(false);
                                    }

                                    if (!arrDiscard[k])
                                    {   /* Decoded: its byte set. */
                                        storeUse.JPEGCS_arrDecoded[storeUse.JPEGCS_iDecodedBase + iSlotIndex] = 1;
                                    }
                                }
                            }
                        }

                        /* THE COUNTDOWN IS PER MCU, NOT PER BLOCK, here.       */
                        /* A restart interval counts MCUs, and an interleaved   */
                        /* MCU holds several blocks -- decrementing per block   */
                        /* would look for a marker in the middle of one.        */
                        iToGo = iToGo - 1;

                        if (iToGo <= 0)
                        {   /* The interval expired between MCUs. */
                            if (!Jpeg_TryHandleRestart(brdEntropy, arrDcPred, null))
                            {   /* Not a restart: stop at this boundary,    */
                                /* which can also be the normal scan        */
                                /* end.  Keep the blocks already decoded.   */
                                iMarkerOut = brdEntropy.JPEGBR_iMarker;
                                return(true);
                            }

                            /* Resynchronised: a full interval again. */
                            iToGo = iInterval;
                        }
                    }
                }
            }

            /* The whole walk finished: the marker the reader met, if it met one   */
            /* before the last block.                                              */
            iMarkerOut = brdEntropy.JPEGBR_iMarker;

            /* Every block position in every scanned component was decoded. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryPrepareStore:                                              */
        /*                                                                    */
        /* Readies one component's store for the scan that supplies it: gives */
        /* a store with no arrays its own, sized to the component's MCU-      */
        /* aligned blocks (the larger of a scan's two grids), checks one with */
        /* arrays holds that many from its bases, and takes the scan's grid.  */
        /* Its two out-of-memory refusals name the component's grid and its   */
        /* coefficients.  A room of more samples than an array holds is       */
        /* refused first.                                                     */
        /*                                                                    */
        /* BASELINE AND PROGRESSIVE DIFFER IN WHAT IS CLEARED.                */
        /* A baseline block is cleared by its decoder before it is            */
        /* filled, and one no scan reaches must stay out of the plane, so the */
        /* decoded bytes start at zero and the coefficients are left as they  */
        /* are.  A progressive scan ADDS to what earlier scans left, and a    */
        /* block no scan writes still holds real, zero coefficients, so the   */
        /* coefficients start at zero and every decoded byte at one -- the    */
        /* same as allocating every block zero-filled up front.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     hdrIn        : The frame header.                               */
        /*     iComponent   : The frame component.                            */
        /*     storeIo      : Its store, its arrays made here when it has     */
        /*                    none.                                           */
        /*     iBlockX      : The scan's block columns for it, and the        */
        /*                    stride.                                         */
        /*     iBlockY      : The scan's block rows.                          */
        /*     bProgressive : true for a progressive frame's store            */
        /*                    (coefficients zeroed, every block decoded),     */
        /*                    false for a baseline scan's (no block decoded   */
        /*                    yet).                                           */
        /*     sReason      : Set to the cause when the return is false.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when the store is ready; false when the    */
        /*                    room passes an array's limit, or its arrays     */
        /*                    could not be made or are smaller than the       */
        /*                    component's room.                               */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryPrepareStore(JPEGH_clsHeader hdrIn, int iComponent,
                                                 JPEGCS_clsCoefficientStore storeIo,
                                                 int iBlockX, int iBlockY, bool bProgressive,
                                                 out string sReason)
        {
            JPEGC_clsComponent cmpUse;
            long               lBlocks;
            int                i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            /* The component's MCU-aligned blocks: the room any scan's grid fits. */
            cmpUse  = hdrIn.JPEGH_arrComponents[iComponent];
            lBlocks = (long)(hdrIn.JPEGH_iMcuCountX * cmpUse.JPEGC_iHorizontalFactor) *
                      (long)(hdrIn.JPEGH_iMcuCountY * cmpUse.JPEGC_iVerticalFactor);

            if (lBlocks * JPEG_BLOCK_SAMPLES > (long)int.MaxValue)
            {   /* More samples than an array can hold (a frame's sides reach   */
                /* 65535): refused before either allocation, rather than left   */
                /* to an allocation that would throw.                           */
                sReason = "JPEG: could not allocate coefficient block";
                return(false);
            }

            if (storeIo.JPEGCS_arrCoefficients == null || storeIo.JPEGCS_arrDecoded == null)
            {   /* No arrays: this store's own, made here. */
                try
                {   /* The decoded bytes first, then the coefficients. */
                    storeIo.JPEGCS_arrDecoded = new byte[lBlocks];
                }
                catch (OutOfMemoryException)
                {   /* No memory for the grid: refused, the component and its   */
                    /* grid named.                                              */
                    sReason = "JPEG: no memory for component " + iComponent.ToString() + "'s " +
                              iBlockX.ToString() + "x" + iBlockY.ToString() + " block grid";
                    return(false);
                }

                /* The coefficients, their count tested above to fit an array. */
                try
                {   /* Then the coefficients. */
                    storeIo.JPEGCS_arrCoefficients = new short[lBlocks * JPEG_BLOCK_SAMPLES];
                }
                catch (OutOfMemoryException)
                {   /* No memory for the coefficients: refused, the component   */
                    /* named.                                                   */
                    sReason = "JPEG: no memory for component " + iComponent.ToString() +
                              "'s coefficients";
                    return(false);
                }

                /* The runs are the whole arrays. */
                storeIo.JPEGCS_iCoefficientsBase   = 0;
                storeIo.JPEGCS_iCoefficientsLength = (int)(lBlocks * JPEG_BLOCK_SAMPLES);
                storeIo.JPEGCS_iDecodedBase        = 0;
                storeIo.JPEGCS_iDecodedLength      = (int)lBlocks;
            }
            else if ((long)storeIo.JPEGCS_iCoefficientsLength < lBlocks * JPEG_BLOCK_SAMPLES ||
                     (long)storeIo.JPEGCS_iDecodedLength < lBlocks)
            {   /* A caller's store too small for the component. */
                sReason = "JPEG: component " + iComponent.ToString() + "'s store holds " +
                          storeIo.JPEGCS_iCoefficientsLength.ToString() + " samples and " +
                          storeIo.JPEGCS_iDecodedLength.ToString() + " decoded bytes; it needs " +
                          (lBlocks * JPEG_BLOCK_SAMPLES).ToString() + " and " + lBlocks.ToString();
                return(false);
            }

            if (bProgressive)
            {   /* Progressive: every coefficient zero and every block   */
                /* decoded, so the scans refine real zero blocks and a   */
                /* block none of them writes is still transformed.       */
                Array.Clear(storeIo.JPEGCS_arrCoefficients, storeIo.JPEGCS_iCoefficientsBase,
                            (int)(lBlocks * JPEG_BLOCK_SAMPLES));

                for (i = 0; i < (int)lBlocks; i++)
                {   /* One block slot per iteration, marked decoded. */
                    storeIo.JPEGCS_arrDecoded[storeIo.JPEGCS_iDecodedBase + i] = 1;
                }
            }
            else
            {   /* Baseline: no block decoded yet; the block decoder clears   */
                /* each block it fills.                                       */
                Array.Clear(storeIo.JPEGCS_arrDecoded, storeIo.JPEGCS_iDecodedBase, (int)lBlocks);
            }

            /* The supplying grid, which is also the stride, and the component   */
            /* counted as supplied so a later scan of it is discarded.           */
            storeIo.JPEGCS_iBlocksX = iBlockX;
            storeIo.JPEGCS_iBlocksY = iBlockY;
            storeIo.JPEGCS_bHave    = true;

            /* Ready for the scan. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* JPEG_TryReadLaterScans:                                             */
        /*                                                                     */
        /* A sequential frame's scans after its first, read until every        */
        /* component has its blocks.  A sequential file may carry its          */
        /* components in several scans -- one per component, say, each         */
        /* non-interleaved -- and stb_image reads every scan whatever the      */
        /* frame, so a component the first scan did not carry is filled from   */
        /* the scan that does.  A component already filled keeps its first     */
        /* blocks.  Tables between the scans are read as the progressive       */
        /* walk reads them.  The frame ending first is no failure here: a      */
        /* component still without blocks is the caller's refusal.             */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     brIo         : Positioned where the last scan's decode left it. */
        /*     hdrIn        : The frame header.                                */
        /*     arrQuantIo   : The four quantisation tables; a DQT between      */
        /*                    scans replaces one.                              */
        /*     arrHuffIo    : The eight Huffman slots; likewise for a DHT.     */
        /*     iMarkerIn    : The marker that ended the last scan, or          */
        /*                    JPEG_MARKER_NONE when it ended before one.       */
        /*     arrBlocksIo  : Per frame component, its blocks or null; a       */
        /*                    later scan fills a null one.                     */
        /*     arrBlocksXIo : Each component's block count across, filled      */
        /*                    with its blocks.                                 */
        /*     arrBlocksYIo : Each component's block count down, likewise.     */
        /*     sReason      : Set to the cause when the return is false.       */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool         : true when every component has its blocks or the  */
        /*                    frame ended; false on a malformed scan, scan     */
        /*                    header or segment, or a second frame header.     */
        /*---------------------------------------------------------------------*/

        public static bool JPEG_TryReadLaterScans(BYTER_clsReader brIo, JPEGH_clsHeader hdrIn,
                                                  int[][] arrQuantIo,
                                                  JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                  int iMarkerIn,
                                                  short[][][] arrBlocksIo,
                                                  int[] arrBlocksXIo,
                                                  int[] arrBlocksYIo,
                                                  out string sReason)
        {
            JPEGCS_clsCoefficientStore[] arrStores;
            JPEGCS_clsCoefficientStore   storeUse;
            short[]                      arrBlock;
            int                          iSlots;
            int                          c;
            int                          s;

            /* THE COVER of JPEG_TryReadLaterScansInto: a store per frame    */
            /* component, marked supplied (no arrays: never written, its     */
            /* scans discarded) where the caller already holds its blocks.   */
            arrStores = new JPEGCS_clsCoefficientStore[hdrIn.JPEGH_iComponentCount];

            for (c = 0; c < arrStores.Length; c++)
            {   /* One store per frame component. */
                arrStores[c] = new JPEGCS_clsCoefficientStore();
                arrStores[c].JPEGCS_bHave = (arrBlocksIo[c] != null);
            }

            if (!JPEG_TryReadLaterScansInto(brIo, hdrIn, arrQuantIo, arrHuffIo, null, iMarkerIn,
                                            arrStores, out sReason))
            {   /* Refused: the walk's reason, as it gave it. */
                return(false);
            }

            /* Each component newly supplied, in the cover's jagged shape: its   */
            /* grid and a 64-sample array per decoded block, null where none     */
            /* was.                                                              */
            for (c = 0; c < arrStores.Length; c++)
            {   /* One frame component per iteration. */
                storeUse = arrStores[c];

                if (arrBlocksIo[c] != null || !storeUse.JPEGCS_bHave)
                {   /* Already the caller's, or still unsupplied: left as it is. */
                    continue;
                }

                /* Its grid and slot array. */
                iSlots = storeUse.JPEGCS_iBlocksX * storeUse.JPEGCS_iBlocksY;

                try
                {   /* One slot per block. */
                    arrBlocksIo[c] = new short[iSlots][];
                }
                catch (OutOfMemoryException)
                {   /* No memory for the grid: refused, the component and its   */
                    /* grid named.                                              */
                    sReason = "JPEG: no memory for component " + c.ToString() + "'s " +
                              storeUse.JPEGCS_iBlocksX.ToString() + "x" +
                              storeUse.JPEGCS_iBlocksY.ToString() + " block grid";
                    return(false);
                }

                /* The grid's sizes, for the caller to index the slots by. */
                arrBlocksXIo[c] = storeUse.JPEGCS_iBlocksX;
                arrBlocksYIo[c] = storeUse.JPEGCS_iBlocksY;

                for (s = 0; s < iSlots; s++)
                {   /* One block slot per iteration: copied out when decoded. */
                    if (storeUse.JPEGCS_arrDecoded[storeUse.JPEGCS_iDecodedBase + s] == 0)
                    {   /* Never decoded: null. */
                        continue;
                    }

                    try
                    {   /* The block's own 64-sample array. */
                        arrBlock = new short[JPEG_BLOCK_SAMPLES];
                    }
                    catch (OutOfMemoryException)
                    {   /* No memory for the coefficients: refused, the   */
                        /* component named.                               */
                        sReason = "JPEG: no memory for component " + c.ToString() + "'s coefficients";
                        return(false);
                    }

                    /* Its 64 samples from the store's run. */
                    Array.Copy(storeUse.JPEGCS_arrCoefficients,
                               storeUse.JPEGCS_iCoefficientsBase + (s * JPEG_BLOCK_SAMPLES),
                               arrBlock, 0, JPEG_BLOCK_SAMPLES);
                    arrBlocksIo[c][s] = arrBlock;
                }
            }

            /* Every component supplied, or the frame ended. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryReadLaterScansInto:                                        */
        /*                                                                    */
        /* The store-based later-scan walk: a sequential frame's scans after  */
        /* its                                                                */
        /* first, read until every component's store is supplied or the       */
        /* frame ends, each scan decoded by JPEG_TryDecodeScanBlocksInto      */
        /* straight into the same stores (a component already supplied        */
        /* keeps its first blocks, the later ones discarded).  Tables between */
        /* the scans are read; the frame ending first is no failure -- a      */
        /* store still unsupplied is the caller's refusal.  Its refusals are  */
        /* JPEG_TryReadLaterScans's, in its words.  The arguments are not     */
        /* checked: a null one throws.                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo        : Positioned where the last scan's decode left it. */
        /*     hdrIn       : The frame header.                                */
        /*     arrQuantIo  : The four quantisation tables; a DQT between      */
        /*                   scans replaces one.                              */
        /*     arrHuffIo   : The eight Huffman slots; likewise for a DHT.     */
        /*     tsIo        : A tables object a DQT or DHT between scans       */
        /*                   builds into, or null to make tables as they go.  */
        /*     iMarkerIn   : The marker that ended the last scan, or          */
        /*                   JPEG_MARKER_NONE when it ended before one.       */
        /*     arrStoresIo : One store per frame component; a later scan      */
        /*                   fills a store no scan has supplied yet, and its  */
        /*                   blocks of a store already supplied are           */
        /*                   discarded.                                       */
        /*     sReason     : Set to the cause when the return is false.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when every store is supplied or the frame   */
        /*                   ended; false on a malformed scan, scan header or */
        /*                   segment, a second frame header, or no memory.    */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryReadLaterScansInto(BYTER_clsReader brIo, JPEGH_clsHeader hdrIn,
                                                      int[][] arrQuantIo,
                                                      JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                      JPEGTS_clsTableStore tsIo,
                                                      int iMarkerIn,
                                                      JPEGCS_clsCoefficientStore[] arrStoresIo,
                                                      out string sReason)
        {
            JPEGS_clsScanHeader schNext;
            int                 iMarker;
            int                 i;
            bool                bMissing;

            /* No reason yet; the walk starts at the last scan's marker. */
            sReason = "";
            iMarker = iMarkerIn;

            for (;;)
            {   /* One later scan per iteration, until nothing is missing or   */
                /* the frame ends.                                             */

                /* Whether any store is still unsupplied. */
                bMissing = false;

                for (i = 0; i < hdrIn.JPEGH_iComponentCount; i++)
                {   /* One frame component per iteration. */
                    if (!arrStoresIo[i].JPEGCS_bHave)
                    {   /* Still unsupplied: a later scan must carry it. */
                        bMissing = true;
                    }
                }

                if (!bMissing)
                {   /* Every store supplied: whatever follows is not read,   */
                    /* as a one-scan file's tail never was.                  */
                    return(true);
                }

                if (iMarker == JPEG_MARKER_NONE)
                {   /* The last scan stopped short of its marker: find it. */
                    if (!Jpeg_TryScanForMarker(brIo, out iMarker, out sReason))
                    {   /* No marker and no more data: the frame ends here,   */
                        /* and the caller refuses what is still missing.      */
                        sReason = "";
                        return(true);
                    }
                }

                while (iMarker != JPEG_MARKER_SOS)
                {   /* One marker per iteration until the next scan starts. */
                    if (iMarker == JPEG_MARKER_EOI)
                    {   /* The frame is complete, a store still unsupplied:   */
                        /* the caller's refusal names it.                     */
                        return(true);
                    }

                    if (JPEG_IsStartOfFrame(iMarker))
                    {   /* A second frame header mid-file. */
                        sReason = "JPEG: a second frame header (" + JPEG_MarkerToText(iMarker) +
                                  ") appeared between sequential scans";
                        return(false);
                    }

                    if (!JPEG_IsRestart(iMarker))
                    {   /* A table or metadata segment between the scans, read   */
                        /* into the tables the next scan uses.                   */
                        if (!Jpeg_TryProcessSegment(brIo, iMarker, hdrIn, arrQuantIo, arrHuffIo, tsIo,
                                                    out sReason))
                        {   /* A malformed segment, refused. */
                            return(false);
                        }
                    }

                    /* The next marker; a stray restart marker needs nothing   */
                    /* but this step over it.                                  */
                    if (!JPEG_TryReadMarker(brIo, out iMarker, out sReason))
                    {   /* No marker next: the data ends here, tolerated, and   */
                        /* the caller refuses what is still missing.            */
                        sReason = "";
                        return(true);
                    }
                }

                /* The next scan's header, then its blocks. */
                if (!Jpeg_TryParseSos(brIo, hdrIn, out schNext, out sReason))
                {   /* A malformed scan header. */
                    return(false);
                }

                /* The scan decoded straight into the stores: a component no       */
                /* earlier scan carried is taken from this one, at the grid this   */
                /* scan gives it (a non-interleaved scan sizes it to the           */
                /* component itself), and a component already carried keeps its    */
                /* first blocks, this scan's being discarded.                      */
                if (!JPEG_TryDecodeScanBlocksInto(brIo, hdrIn, schNext, arrQuantIo, arrHuffIo,
                                                  arrStoresIo, out iMarker, out sReason))
                {   /* The scan's entropy-coded data was refused. */
                    return(false);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryHandleRestart:                                             */
        /*                                                                    */
        /* Consumes a restart marker if one is waiting, and resets the state  */
        /* a restart is defined to reset.                                     */
        /*                                                                    */
        /* FACTORED OUT BECAUSE BOTH INTERLEAVE MODES DO IT IDENTICALLY, and  */
        /* because the half that gets forgotten is the DC predictors rather   */
        /* than the marker.  Forgetting the predictors still decodes the      */
        /* first interval perfectly and produces a brightness that drifts     */
        /* from there on -- a fault that looks like a bad file.  One copy is  */
        /* one place to get it right.                                         */
        /*                                                                    */
        /* THE END-OF-BAND RUN IS RESET TOO, and that half is progressive-    */
        /* only and easy to miss.  A restart resynchronises the entropy       */
        /* stream completely, so a run still counting down across blocks does */
        /* not continue past the marker.  Letting it survive silently         */
        /* swallows the first blocks of the next interval -- they are treated */
        /* as empty rather than decoded -- which reads as patches of missing  */
        /* detail rather than as a fault.                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brdIo       : The entropy reader; this helper tops it up so a  */
        /*                   pending marker can be latched.                   */
        /*     arrDcPredIo : Per-component DC predictors, zeroed on a real    */
        /*                   restart and left alone otherwise.                */
        /*     pgIo        : Progressive state whose end-of-band run is       */
        /*                   cleared, or null on the baseline path, which has */
        /*                   no such run to clear.                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when a restart was consumed and the caller  */
        /*                   should continue; false when what is waiting is   */
        /*                   NOT a restart, which ends the scan.              */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryHandleRestart(JPEGBR_clsBitReader brdIo, int[] arrDcPredIo,
                                                  JPEGPG_clsProgressiveState pgIo)
        {
            int i;

            /* The marker is discovered by the refill, not by looking ahead,   */
            /* so the reader has to be walked far enough to meet it first.     */
            brdIo.JPEGBR_TopUp();

            /* Any of the eight restart markers is taken, in any order, as       */
            /* stb takes them: the number a marker carries is not checked        */
            /* against the interval it should close.  The data between markers   */
            /* is decoded in file order either way, so a well-formed file is     */
            /* unaffected; a file that lost an interval has its later ones       */
            /* placed early, where libjpeg-turbo 3.1.4 tracks the expected       */
            /* number and hands a mismatch to its resynchronisation.             */
            if (!JPEG_IsRestart(brdIo.JPEGBR_iMarker))
            {   /* Whatever is here, it is not a restart, so the scan ends. */
                return(false);
            }

            /* The reader drops its partial byte and clears the stall. */
            brdIo.JPEGBR_Reset();

            for (i = 0; i < JPEG_MAX_COMPONENTS; i++)
            {   /* Every component's running DC returns to zero. */
                arrDcPredIo[i] = 0;
            }

            if (pgIo != null)
            {   /* A progressive scan: the band run stops at the marker. */
                pgIo.JPEGPG_iEobRun = 0;
            }

            /* Resynchronised, and the caller may carry on. */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* Jpeg_TryPrepareProgressive:                                          */
        /*                                                                      */
        /* Readies every component's store for a progressive frame, before any  */
        /* scan is read.                                                        */
        /*                                                                      */
        /* EVERY BLOCK IS READY UP FRONT, the opposite of a baseline scan's     */
        /* block-by-block decode.  A progressive scan does not necessarily      */
        /* visit every block -- an end-of-band run skips whole stretches, and a */
        /* band scan touches only part of each block -- so a block that no scan */
        /* ever wrote is still a real block whose coefficients are all          */
        /* legitimately zero.                                                   */
        /*                                                                      */
        /* THE GRID IS MCU-ALIGNED FOR EVERY COMPONENT.  See the note on        */
        /* JPEGPG_clsProgressiveState: one store serves a DC scan that may      */
        /* interleave its components and the per-component AC scans, so it      */
        /* takes the larger shape, and the non-interleaved walk uses the        */
        /* component's own extent -- never larger -- at that stride.            */
        /*                                                                      */
        /* Every dimension it uses was validated by Jpeg_TryParseSof, which     */
        /* lets a header alone size all of this before any scan is read.  A     */
        /* failure leaves the stores readied so far as they are.                */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     hdrIn       : The frame header, for the component list and the   */
        /*                   MCU counts.                                        */
        /*     arrStoresIo : One store per frame component, readied here.       */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool : true when every store is ready, all coefficients zero;    */
        /*            false when one could not be made or a caller's store is   */
        /*            too small -- its caller answers every failure here in the */
        /*            frame's one sentence.                                     */
        /*----------------------------------------------------------------------*/

        private static bool Jpeg_TryPrepareProgressive(JPEGH_clsHeader hdrIn,
                                                       JPEGCS_clsCoefficientStore[] arrStoresIo)
        {
            JPEGC_clsComponent cmpUse;
            string             sIgnored;
            int                i;

            for (i = 0; i < hdrIn.JPEGH_iComponentCount; i++)
            {   /* One component per iteration: its store at the MCU-aligned   */
                /* shape.  The helper's own reason is not used -- the caller   */
                /* answers every failure here in the frame's one sentence.     */
                cmpUse = hdrIn.JPEGH_arrComponents[i];

                if (!Jpeg_TryPrepareStore(hdrIn, i, arrStoresIo[i],
                                          hdrIn.JPEGH_iMcuCountX * cmpUse.JPEGC_iHorizontalFactor,
                                          hdrIn.JPEGH_iMcuCountY * cmpUse.JPEGC_iVerticalFactor,
                                          true, out sIgnored))
                {   /* Not enough memory, or a caller's store too small: the frame is refused. */
                    return(false);
                }
            }

            /* Ready for the first scan to start refining. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryDecodeScanProgressive:                                     */
        /*                                                                    */
        /* Walks one progressive scan's entropy data, refining the frame's    */
        /* coefficient buffers in place.                                      */
        /*                                                                    */
        /* Transcoded from the progressive half of                            */
        /* stbi__parse_entropy_coded_data.                                    */
        /*                                                                    */
        /* THE INTERLEAVE RULE IS NOT THE BASELINE ONE, and this is the trap  */
        /* the function exists to get right.  A progressive DC scan may       */
        /* interleave several components and is walked in MCUs; a progressive */
        /* AC scan is ALWAYS single-component and is walked in that           */
        /* component's own blocks, because a band of one component cannot be  */
        /* interleaved with a band of another.  So the mode is chosen by the  */
        /* scan's component COUNT exactly as in baseline, but the two arms    */
        /* call different block decoders and the non-interleaved arm indexes  */
        /* at a stride it does not walk.                                      */
        /*                                                                    */
        /* A SHORT SCAN IS NOT AN ERROR, matching the baseline walk: when the */
        /* restart check finds something that is not a restart, what has been */
        /* decoded so far stands and the caller moves on to the next marker.  */
        /* A progressive file that loses its last scans is still a decodable  */
        /* picture, merely a less refined one -- which is the entire premise  */
        /* of progressive coding.                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo      : The byte reader, positioned at the entropy data.   */
        /*     hdrIn     : The frame header.                                  */
        /*     schIn     : This scan's header.                                */
        /*     arrHuffIn : All defined Huffman tables, DC then AC.            */
        /*     pgIo      : The frame's coefficients, refined in place.        */
        /*     iMarkerOut: Receives the marker that ended the entropy data if */
        /*                 the reader happened to run into one, or            */
        /*                 JPEG_MARKER_NONE if it stopped before reaching it. */
        /*                 BOTH ARE NORMAL -- see below.                      */
        /*     sReason   : Receives the cause when the return is false.       */
        /*                                                                    */
        /* WHY THE MARKER COMES BACK OUT.  The bit reader looks ahead, so by  */
        /* the time the last block is decoded it has usually already met the  */
        /* next marker, CONSUMED its two bytes and latched it.  A caller that */
        /* then went looking for a marker at the byte cursor would be two     */
        /* bytes past it.  But the look-ahead is only a few bytes deep, so    */
        /* the reader can equally stop short of the marker -- which is why    */
        /* the caller must handle both and cannot simply assume either.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when the scan was consumed; false when the    */
        /*                 file is malformed or there is no memory for the    */
        /*                 copies.                                            */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeScanProgressive(BYTER_clsReader brIo,
                                                         JPEGH_clsHeader hdrIn,
                                                         JPEGS_clsScanHeader schIn,
                                                         JPEGHT_clsHuffmanTable[] arrHuffIn,
                                                         JPEGPG_clsProgressiveState pgIo,
                                                         out int iMarkerOut,
                                                         out string sReason)
        {
            JPEGCS_clsCoefficientStore[] arrStoresKept;
            JPEGCS_clsCoefficientStore[] arrStores;
            JPEGCS_clsCoefficientStore   storeUse;
            short[][]                    arrBlocks;
            bool                         bOk;
            int                          iComponent;
            int                          iBlocks;
            int                          k;
            int                          b;

            /* No marker and no reason, until something below says otherwise. */
            iMarkerOut = JPEG_MARKER_NONE;
            sReason    = "";

            /* THIS IS THE COVER of JPEG_TryDecodeScanProgressiveInto, which   */
            /* refines stores.  The jagged blocks of every component this      */
            /* scan names are copied into a store of their own (the others     */
            /* are not touched by the scan and stay null), the store walk      */
            /* runs, and the blocks are copied back -- whatever the walk's     */
            /* verdict, since this cover's callers expect their blocks         */
            /* refined in place up to the point the walk stopped.  A null      */
            /* block is read as zeros and left null.  The copies are this      */
            /* cover's only cost.                                              */
            arrStores = new JPEGCS_clsCoefficientStore[pgIo.JPEGPG_arrCoefficients.Length];

            try
            {   /* Each scanned component's store, sized by the caller's grid. */
                for (k = 0; k < schIn.JPEGS_iComponentCount; k++)
                {   /* One scanned component per iteration. */
                    iComponent = schIn.JPEGS_arrComponentIndex[k];

                    if (arrStores[iComponent] != null)
                    {   /* Named twice in one scan: one store serves both. */
                        continue;
                    }

                    /* The store over arrays of its own, at the caller's grid. */
                    arrBlocks = pgIo.JPEGPG_arrCoefficients[iComponent];
                    iBlocks   = pgIo.JPEGPG_arrBlocksX[iComponent] * pgIo.JPEGPG_arrBlocksY[iComponent];
                    storeUse  = new JPEGCS_clsCoefficientStore();
                    storeUse.JPEGCS_arrCoefficients     = new short[iBlocks * JPEG_BLOCK_SAMPLES];
                    storeUse.JPEGCS_iCoefficientsBase   = 0;
                    storeUse.JPEGCS_iCoefficientsLength = iBlocks * JPEG_BLOCK_SAMPLES;
                    storeUse.JPEGCS_iBlocksX            = pgIo.JPEGPG_arrBlocksX[iComponent];
                    storeUse.JPEGCS_iBlocksY            = pgIo.JPEGPG_arrBlocksY[iComponent];
                    storeUse.JPEGCS_bHave               = true;

                    for (b = 0; b < iBlocks; b++)
                    {   /* One block per iteration, copied in where it has one. */
                        if (arrBlocks[b] != null)
                        {   /* A block of the caller's: its 64 coefficients. */
                            Array.Copy(arrBlocks[b], 0, storeUse.JPEGCS_arrCoefficients,
                                       b * JPEG_BLOCK_SAMPLES, JPEG_BLOCK_SAMPLES);
                        }
                    }

                    /* Ready for the walk. */
                    arrStores[iComponent] = storeUse;
                }
            }
            catch (OutOfMemoryException)
            {   /* No memory for the copies: the frame's own sentence. */
                sReason = "JPEG: a progressive frame of " + hdrIn.JPEGH_iWidth.ToString() + "x" +
                          hdrIn.JPEGH_iHeight.ToString() + " needs more memory than is available";
                return(false);
            }

            /* The walk over the stores, the caller's state carrying them for   */
            /* the call (its end-of-band run is the walk's), then its own       */
            /* stores put back.                                                 */
            arrStoresKept         = pgIo.JPEGPG_arrStores;
            pgIo.JPEGPG_arrStores = arrStores;
            bOk = JPEG_TryDecodeScanProgressiveInto(brIo, hdrIn, schIn, arrHuffIn, pgIo,
                                                    out iMarkerOut, out sReason);
            pgIo.JPEGPG_arrStores = arrStoresKept;

            for (iComponent = 0; iComponent < arrStores.Length; iComponent++)
            {   /* One component per iteration: a scanned one's blocks back. */
                if (arrStores[iComponent] == null)
                {   /* Not in this scan: untouched. */
                    continue;
                }

                /* Every block the caller holds receives its refined values. */
                arrBlocks = pgIo.JPEGPG_arrCoefficients[iComponent];

                for (b = 0; b < arrBlocks.Length; b++)
                {   /* One block per iteration. */
                    if (arrBlocks[b] != null)
                    {   /* The caller's block, refined. */
                        Array.Copy(arrStores[iComponent].JPEGCS_arrCoefficients, b * JPEG_BLOCK_SAMPLES,
                                   arrBlocks[b], 0, JPEG_BLOCK_SAMPLES);
                    }
                }
            }

            /* The walk's verdict, its marker and its reason. */
            return(bOk);
        }

        /*---------------------------------------------------------------------*/
        /* JPEG_TryDecodeScanProgressiveInto:                                  */
        /*                                                                     */
        /* JPEG_TryDecodeScanProgressive's walk over the store form: one       */
        /* progressive scan's entropy data refining the stores the state       */
        /* carries in JPEGPG_arrStores, each block in place at its base in     */
        /* its store's array.                                                  */
        /* Everything JPEG_TryDecodeScanProgressive's header says of the       */
        /* interleave rule, the short scan and the marker holds here.  The     */
        /* arguments are not checked: a null one throws.                       */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     brIo      : The byte reader, positioned at the entropy data.    */
        /*     hdrIn     : The frame header.                                   */
        /*     schIn     : This scan's header.                                 */
        /*     arrHuffIn : All defined Huffman tables, DC then AC.             */
        /*     pgIo      : The progressive state: its stores (one per frame    */
        /*                 component, MCU-aligned; each component this scan    */
        /*                 names must have one) refined in place, its          */
        /*                 end-of-band run reset and used for the scan.        */
        /*     iMarkerOut: Receives the marker that ended the entropy data,    */
        /*                 or JPEG_MARKER_NONE.                                */
        /*     sReason   : Receives the cause when the return is false.        */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool      : true when the scan was consumed; false when the     */
        /*                 file is malformed.                                  */
        /*---------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeScanProgressiveInto(BYTER_clsReader brIo,
                                                             JPEGH_clsHeader hdrIn,
                                                             JPEGS_clsScanHeader schIn,
                                                             JPEGHT_clsHuffmanTable[] arrHuffIn,
                                                             JPEGPG_clsProgressiveState pgIo,
                                                             out int iMarkerOut,
                                                             out string sReason)
        {
            JPEGBR_clsBitReader        brdEntropy;
            JPEGC_clsComponent         cmpUse;
            JPEGHT_clsHuffmanTable     tblUse;
            JPEGHT_clsHuffmanTable[]   arrScanDc;
            JPEGHT_clsHuffmanTable[]   arrScanAc;
            JPEGCS_clsCoefficientStore storeUse;
            int[]                      arrScanIndex;
            int[]                      arrDcPred;
            int                        iComponent;
            int                        iStride;
            int                        iWalkX;
            int                        iWalkY;
            int                        iToGo;
            int                        iInterval;
            int                        iSlot;
            int                        iBlockX;
            int                        iBlockY;
            int                        k;
            int                        i;
            int                        j;
            int                        x;
            int                        y;

            /* No marker and no reason, until something below says otherwise. */
            iMarkerOut = JPEG_MARKER_NONE;
            sReason    = "";

            /* Per SCANNED component, in the scan's own order. */
            arrScanIndex = new int[schIn.JPEGS_iComponentCount];
            arrScanDc    = new JPEGHT_clsHuffmanTable[schIn.JPEGS_iComponentCount];
            arrScanAc    = new JPEGHT_clsHuffmanTable[schIn.JPEGS_iComponentCount];

            /* RESOLVE EVERY TABLE THIS SCAN NEEDS BEFORE DECODING ANYTHING,    */
            /* the same discipline the baseline walk uses and for the same      */
            /* reason: a missing table named up front beats a corrupt block     */
            /* reported three hundred blocks later.                             */
            /*                                                                  */
            /* ONLY THE TABLES THE SCAN ACTUALLY USES ARE REQUIRED, which is    */
            /* the one difference from baseline.  A DC walk reads no AC table   */
            /* and an AC walk no DC table, so the unused selector may point     */
            /* at a slot no DHT ever filled.  Demanding both would refuse a     */
            /* file for a table nothing reads.                                  */
            for (k = 0; k < schIn.JPEGS_iComponentCount; k++)
            {   /* One scanned component per iteration, in interleave order. */
                iComponent      = schIn.JPEGS_arrComponentIndex[k];
                arrScanIndex[k] = iComponent;

                if (schIn.JPEGS_iSpectralStart == 0)
                {   /* A DC scan: its first pass decodes through a DC table,     */
                    /* which must exist; a refinement pass (Ah not zero) reads   */
                    /* one bit per block and no table, so its selector is not    */
                    /* held against it, as stb's walk does not.                  */
                    iSlot  = (JPEG_HUFFMAN_CLASS_DC * JPEG_MAX_HUFF_TABLES) +
                             schIn.JPEGS_arrDcTable[k];
                    tblUse = arrHuffIn[iSlot];

                    if (tblUse == null && schIn.JPEGS_iApproxHigh == 0)
                    {   /* A first DC pass naming a table no DHT built. */
                        sReason = "JPEG: the progressive DC scan needs Huffman " +
                                  "table " + schIn.JPEGS_arrDcTable[k].ToString() +
                                  ", which the file never defined";
                        return(false);
                    }

                    /* The table this component's DC walk will use. */
                    arrScanDc[k] = tblUse;
                }
                else
                {   /* An AC scan, so an AC table must exist instead. */
                    iSlot  = (JPEG_HUFFMAN_CLASS_AC * JPEG_MAX_HUFF_TABLES) +
                             schIn.JPEGS_arrAcTable[k];
                    tblUse = arrHuffIn[iSlot];

                    if (tblUse == null)
                    {   /* A progressive AC scan naming a table no DHT built. */
                        sReason = "JPEG: the progressive AC scan needs Huffman " +
                                  "table " + schIn.JPEGS_arrAcTable[k].ToString() +
                                  ", which the file never defined";
                        return(false);
                    }

                    /* The table this component's AC walk will use. */
                    arrScanAc[k] = tblUse;
                }
            }

            /* Predictors at zero for this scan, and a reader over its data. */
            arrDcPred  = new int[JPEG_MAX_COMPONENTS];
            brdEntropy = new JPEGBR_clsBitReader(brIo);

            /* THE BAND RUN STARTS IDLE AT EVERY SCAN, not merely at every    */
            /* restart. stbi__jpeg_reset is called at the head of each scan   */
            /* and clears it there too; a run left over from the previous     */
            /* scan would swallow the first blocks of this one.               */
            pgIo.JPEGPG_iEobRun = 0;

            if (hdrIn.JPEGH_iRestartInterval > 0)
            {   /* DRI gave a real interval. */
                iInterval = hdrIn.JPEGH_iRestartInterval;
            }
            else
            {   /* No DRI, so nothing will ever restart. */
                iInterval = int.MaxValue;
            }

            /* The countdown starts full. */
            iToGo = iInterval;

            if (schIn.JPEGS_iComponentCount == 1)
            {   /* NON-INTERLEAVED: this component's own blocks in raster   */
                /* order, every block counting as one MCU for restarts.     */
                iComponent = arrScanIndex[0];
                storeUse   = pgIo.JPEGPG_arrStores[iComponent];
                iStride    = storeUse.JPEGCS_iBlocksX;

                /* THE WALK AND THE STRIDE CAN BE DIFFERENT NUMBERS HERE. The   */
                /* extent comes from the component's own size; the index        */
                /* multiplier is the MCU-aligned width the store was readied    */
                /* at. Using one for both shears the image.                     */
                Jpeg_ComponentBlockCounts(hdrIn, iComponent, out iWalkX, out iWalkY);

                for (y = 0; y < iWalkY; y++)
                {   /* One row of blocks per iteration. */
                    for (x = 0; x < iWalkX; x++)
                    {   /* One block per iteration. */
                        if (schIn.JPEGS_iSpectralStart == 0)
                        {   /* A DC scan that happens to name one component:   */
                            /* the block refined where it lies in the store.   */
                            if (!Jpeg_TryDecodeBlockProgDcAt(brdEntropy, arrScanDc[0],
                                                             arrDcPred, iComponent, schIn,
                                                             storeUse.JPEGCS_arrCoefficients,
                                                             storeUse.JPEGCS_iCoefficientsBase +
                                                             (((y * iStride) + x) *
                                                              JPEG_BLOCK_SAMPLES),
                                                             out sReason))
                            {   /* A corrupt block derails everything after. */
                                sReason = "JPEG: progressive DC block (" +
                                          x.ToString() + "," + y.ToString() +
                                          "): " + sReason;
                                return(false);
                            }
                        }
                        else
                        {   /* The ordinary case: a band of one component,   */
                            /* refined in place, the scan's run passed on.   */
                            if (!Jpeg_TryDecodeBlockProgAcAt(brdEntropy, arrScanAc[0], schIn,
                                                             ref pgIo.JPEGPG_iEobRun,
                                                             storeUse.JPEGCS_arrCoefficients,
                                                             storeUse.JPEGCS_iCoefficientsBase +
                                                             (((y * iStride) + x) *
                                                              JPEG_BLOCK_SAMPLES),
                                                             out sReason))
                            {   /* A corrupt block derails everything after. */
                                sReason = "JPEG: progressive AC block (" +
                                          x.ToString() + "," + y.ToString() +
                                          "): " + sReason;
                                return(false);
                            }
                        }

                        /* One block done against the restart interval. */
                        iToGo = iToGo - 1;

                        if (iToGo <= 0)
                        {   /* The interval expired, so an RSTn ought to be   */
                            /* sitting here -- unless this was the scan's     */
                            /* last block, where the next marker ends it.     */
                            if (!Jpeg_TryHandleRestart(brdEntropy, arrDcPred, pgIo))
                            {   /* Not a restart: stop this scan at the     */
                                /* boundary, which can also be its normal   */
                                /* end.  Keep its accepted refinements.     */
                                iMarkerOut = brdEntropy.JPEGBR_iMarker;

                                /* True: the accepted refinements kept up   */
                                /* to this scan boundary.                   */
                                return(true);
                            }

                            /* Resynchronised: a full interval again. */
                            iToGo = iInterval;
                        }
                    }
                }
            }
            else
            {   /* INTERLEAVED: only a DC scan can be, and it is walked in    */
                /* whole MCUs with the components taking turns inside each.   */
                if (schIn.JPEGS_iSpectralStart != 0)
                {   /* An AC scan naming several components: malformed, as       */
                    /* libjpeg-turbo's jdphuff.c holds too ("AC scans may have   */
                    /* only one component").  stb has no such test: its          */
                    /* interleaved walk just calls the DC decoder.               */
                    sReason = "JPEG: a progressive AC scan must name exactly " +
                              "one component, but this one names " +
                              schIn.JPEGS_iComponentCount.ToString();
                    return(false);
                }

                for (j = 0; j < hdrIn.JPEGH_iMcuCountY; j++)
                {   /* One MCU row per iteration. */
                    for (i = 0; i < hdrIn.JPEGH_iMcuCountX; i++)
                    {   /* One MCU per iteration. */
                        for (k = 0; k < schIn.JPEGS_iComponentCount; k++)
                        {   /* One component's turn within this MCU. */
                            iComponent = arrScanIndex[k];
                            cmpUse     = hdrIn.JPEGH_arrComponents[iComponent];
                            storeUse   = pgIo.JPEGPG_arrStores[iComponent];
                            iStride    = storeUse.JPEGCS_iBlocksX;

                            for (y = 0; y < cmpUse.JPEGC_iVerticalFactor; y++)
                            {   /* This component's block rows in the MCU. */
                                for (x = 0; x < cmpUse.JPEGC_iHorizontalFactor; x++)
                                {   /* One block per iteration: where it sits in   */
                                    /* this component's MCU-aligned grid.          */
                                    iBlockX = (i * cmpUse.JPEGC_iHorizontalFactor) + x;
                                    iBlockY = (j * cmpUse.JPEGC_iVerticalFactor) + y;

                                    if (!Jpeg_TryDecodeBlockProgDcAt(brdEntropy, arrScanDc[k],
                                                                     arrDcPred, iComponent, schIn,
                                                                     storeUse.JPEGCS_arrCoefficients,
                                                                     storeUse.JPEGCS_iCoefficientsBase +
                                                                     (((iBlockY * iStride) + iBlockX) *
                                                                      JPEG_BLOCK_SAMPLES),
                                                                     out sReason))
                                    {   /* One corrupt block derails every     */
                                        /* component after it in the stream.   */
                                        sReason = "JPEG: progressive MCU (" +
                                                  i.ToString() + "," + j.ToString() +
                                                  ") component " +
                                                  iComponent.ToString() + ": " +
                                                  sReason;
                                        return(false);
                                    }
                                }
                            }
                        }

                        /* The countdown is per MCU, not per block, exactly   */
                        /* as in the baseline interleaved walk.               */
                        iToGo = iToGo - 1;

                        if (iToGo <= 0)
                        {   /* The interval expired between MCUs. */
                            if (!Jpeg_TryHandleRestart(brdEntropy, arrDcPred, pgIo))
                            {   /* Not a restart: stop at this boundary,   */
                                /* which can also be the normal scan       */
                                /* end.  Keep the accepted refinements.    */
                                iMarkerOut = brdEntropy.JPEGBR_iMarker;

                                /* True: the accepted refinements kept up   */
                                /* to this scan boundary.                   */
                                return(true);
                            }

                            /* Resynchronised: a full interval again. */
                            iToGo = iInterval;
                        }
                    }
                }
            }

            /* The reader has usually met the next marker on its look-ahead   */
            /* by now; when it has not, this stays JPEG_MARKER_NONE and the   */
            /* caller scans forward for it instead.                           */
            iMarkerOut = brdEntropy.JPEGBR_iMarker;

            /* Every block this scan was responsible for has been refined. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* Jpeg_DequantizeStores:                                              */
        /*                                                                     */
        /* Multiplies every coefficient of every block of a progressive        */
        /* frame's stores by its quantisation table, once the last scan has    */
        /* been read.                                                          */
        /*                                                                     */
        /* THIS IS THE STEP THE BASELINE PATH DOES INSIDE THE BLOCK DECODER,   */
        /* moved to the end because a progressive block is revisited.  See     */
        /* the note on JPEGPG_clsProgressiveState: scaling on the first visit  */
        /* would leave every later refinement adding un-scaled units to scaled */
        /* ones, which produces an image that is right in its low frequencies  */
        /* and increasingly wrong in its detail -- plausible enough to pass a  */
        /* casual look.                                                        */
        /*                                                                     */
        /* Both sides are already in NATURAL order -- the coefficients were    */
        /* scattered through the dezigzag table as they were decoded, and      */
        /* Jpeg_TryParseDqt de-zigzags the tables as it reads them -- so this  */
        /* is a straight element-wise multiply with no reordering.             */
        /*                                                                     */
        /* Not a Try function: every table a component names is defined, the   */
        /* caller having refused a frame that names one that is not, and a     */
        /* product that will not fit a short is saturated rather than          */
        /* refused.  See the note on the clamp below.                          */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrStoresIo : The frame's stores, one per component, every      */
        /*                   block scaled in place.                            */
        /*     hdrIn       : The frame header, for the per-component table     */
        /*                   selection.                                        */
        /*     arrQuantIn  : The four quantisation tables, natural order;      */
        /*                   every one a component names is defined, its       */
        /*                   caller having refused a frame that names one      */
        /*                   that is not.                                      */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void        : Every coefficient is dequantised.                 */
        /*---------------------------------------------------------------------*/

        private static void Jpeg_DequantizeStores(JPEGCS_clsCoefficientStore[] arrStoresIo,
                                                  JPEGH_clsHeader hdrIn,
                                                  int[][] arrQuantIn)
        {
            short[] arrBlocks;
            int[]   arrTable;
            int     iProduct;
            int     iComponent;
            int     iBlocks;
            int     iBase;
            int     b;
            int     i;

            for (iComponent = 0; iComponent < hdrIn.JPEGH_iComponentCount; iComponent++)
            {   /* One component per iteration: its store's array, its       */
                /* blocks (the MCU-aligned grid it was readied at) and the   */
                /* table its frame entry names.                              */
                arrBlocks = arrStoresIo[iComponent].JPEGCS_arrCoefficients;
                iBlocks   = arrStoresIo[iComponent].JPEGCS_iBlocksX *
                            arrStoresIo[iComponent].JPEGCS_iBlocksY;
                arrTable  = arrQuantIn[
                    hdrIn.JPEGH_arrComponents[iComponent].JPEGC_iQuantTable];

                for (b = 0; b < iBlocks; b++)
                {   /* One block per iteration, at its base in the array. */
                    iBase = arrStoresIo[iComponent].JPEGCS_iCoefficientsBase +
                            (b * JPEG_BLOCK_SAMPLES);

                    for (i = 0; i < JPEG_BLOCK_SAMPLES; i++)
                    {   /* One coefficient per iteration: an int, so the   */
                        /* multiply itself cannot overflow.                */
                        iProduct = arrBlocks[iBase + i] * arrTable[i];

                        /* SATURATED RATHER THAN REFUSED, a departure both from    */
                        /* the baseline decoder's Jpeg_Mul2ShortsValid check       */
                        /* and from the source: stb multiplies into a short and    */
                        /* lets it wrap.  A wrap can turn an extreme coefficient   */
                        /* into an opposite-sign value, while a clamp only loses   */
                        /* the excess.  Why refusing was passed over is not        */
                        /* recorded; by here every scan has already been read.     */
                        if (iProduct > short.MaxValue)
                        {   /* Above the range a short can hold. */
                            iProduct = short.MaxValue;
                        }
                        else if (iProduct < short.MinValue)
                        {   /* Below it. */
                            iProduct = short.MinValue;
                        }

                        /* Safe now, and the block is its own destination. */
                        arrBlocks[iBase + i] = (short)iProduct;
                    }
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryScanForMarker:                                             */
        /*                                                                    */
        /* Walks forward through the data until it finds the next real        */
        /* marker, skipping anything that is not one.                         */
        /*                                                                    */
        /* WHY THIS IS NOT JPEG_TryReadMarker.  That function demands a 0xFF  */
        /* at the cursor and reports a fault when it does not find one, which */
        /* is exactly right between segments, where the position is known     */
        /* precisely.  After a scan's entropy data the position is NOT known  */
        /* precisely: the encoder pads to a byte boundary, the bit reader     */
        /* stops when its window is full rather than when the data runs out,  */
        /* and some encoders leave junk before the next marker.  Demanding    */
        /* the marker be the very next byte would refuse ordinary files.      */
        /*                                                                    */
        /* A STUFFED 0xFF00 IS SKIPPED RATHER THAN REPORTED, for the same     */
        /* reason: it means the walk is still inside entropy data that the    */
        /* bit reader did not consume, which is normal here and a fault only  */
        /* where the position was supposed to be exact.                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : The byte reader, advanced past the marker found.  */
        /*     iMarkerOut : Receives the marker's second byte.                */
        /*     sReason    : Receives the cause when the return is false.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when a marker was found; false when the data */
        /*                  ran out first (or ended in a lone 0xFF), which    */
        /*                  for a progressive file is the end of the work     */
        /*                  rather than an error.                             */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryScanForMarker(BYTER_clsReader brIo, out int iMarkerOut,
                                                  out string sReason)
        {
            int iByte;
            int iNext;

            /* No marker and no reason, until something below says otherwise. */
            iMarkerOut = JPEG_MARKER_NONE;
            sReason    = "";

            for (;;)
            {   /* One byte per iteration until a marker turns up. */
                if (!brIo.BYTER_TryReadU8(out iByte))
                {   /* The data ended with no further marker in it. */
                    sReason = "JPEG: the data ended while looking for the marker " +
                              "after a scan";
                    return(false);
                }

                if (iByte != 0xFF)
                {   /* Padding, or entropy data the bit reader left behind. */
                    continue;
                }

                for (;;)
                {   /* Consume a run of fill bytes, if there is one. */
                    if (!brIo.BYTER_TryReadU8(out iNext))
                    {   /* A trailing 0xFF that names nothing. */
                        sReason = "JPEG: the data ends with an unterminated " +
                                  "marker after a scan";
                        return(false);
                    }

                    if (iNext != JPEG_MARKER_FILL)
                    {   /* The first byte after the fill run. */
                        break;
                    }
                }

                if (iNext == JPEG_MARKER_STUFF)
                {   /* A stuffed literal, so this 0xFF was data. Keep going. */
                    continue;
                }

                /* Past the fill and not stuffed, so this is the marker. */
                iMarkerOut = iNext;

                /* A real marker, with any fill before it consumed. */
                return(true);
            }
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryDecodeProgressiveFrame:                                    */
        /*                                                                    */
        /* Decodes the reached scans of a progressive frame into one          */
        /* coefficient buffer and dequantises the result.                     */
        /*                                                                    */
        /* Transcoded from the scan loop of stbi__decode_jpeg_image plus      */
        /* stbi__jpeg_finish.                                                 */
        /*                                                                    */
        /* THE SEGMENTS BETWEEN SCANS ARE NOT DECORATION.  A progressive file */
        /* may define NEW HUFFMAN TABLES between one scan and the next, as    */
        /* stb's scan loop allows for.  A driver that looked only for the     */
        /* next SOS and skipped the segments would decode the first scan and  */
        /* then fail on a table the file did define and it did not read.      */
        /*                                                                    */
        /* A MISSING EOI IS TOLERATED, and so is a scan that ends early.      */
        /* Progressive coding exists so that a partial file is a viewable     */
        /* picture, and refusing one because its last refinement is missing   */
        /* would throw that picture away.  What is decoded stands, and the    */
        /* caller gets it.  sReason may then hold why the walk stopped, on a  */
        /* true return; only a false return makes it the result.              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : The byte reader, positioned at the first scan's   */
        /*                  entropy data.                                     */
        /*     hdrIn      : The frame header.                                 */
        /*     schFirst   : The first scan's header, already parsed by        */
        /*                  JPEG_TryWalkToScan.                               */
        /*     arrQuantIo : The quantisation tables; a later DQT may add to   */
        /*                  them, which is why this is not read-only.         */
        /*     arrHuffIo  : The Huffman tables, likewise added to by a later  */
        /*                  DHT.                                              */
        /*     pgOut      : Receives the finished, dequantised coefficients.  */
        /*     sReason    : Receives the cause when the return is false.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when the frame was decoded; false when the   */
        /*                  file is malformed or memory ran out.              */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeProgressiveFrame(BYTER_clsReader brIo,
                                                          JPEGH_clsHeader hdrIn,
                                                          JPEGS_clsScanHeader schFirst,
                                                          int[][] arrQuantIo,
                                                          JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                          out JPEGPG_clsProgressiveState pgOut,
                                                          out string sReason)
        {
            JPEGPG_clsProgressiveState pgNew;
            JPEGCS_clsCoefficientStore storeUse;
            int                        iBlocks;
            int                        i;
            int                        b;

            /* Fail closed: no coefficients unless the walk below finishes. */
            pgOut   = null;
            sReason = "";

            /* THIS IS THE COVER of the store walk.  A state with one store   */
            /* per component and no arrays, so the walk makes each its own    */
            /* at the MCU-aligned shape.                                      */
            pgNew                  = new JPEGPG_clsProgressiveState();
            pgNew.JPEGPG_arrStores = new JPEGCS_clsCoefficientStore[hdrIn.JPEGH_iComponentCount];

            for (i = 0; i < hdrIn.JPEGH_iComponentCount; i++)
            {   /* One component per iteration: an empty store. */
                pgNew.JPEGPG_arrStores[i] = new JPEGCS_clsCoefficientStore();
            }

            if (!Jpeg_TryDecodeProgressiveFrameOn(brIo, hdrIn, schFirst, arrQuantIo, arrHuffIo,
                                                  null, pgNew, out sReason))
            {   /* Refused by the walk, in its words. */
                return(false);
            }

            try
            {   /* THE COVER's JAGGED SHAPE, copied out: per component a      */
                /* block array of 64 coefficients each, the grid the store    */
                /* was readied at.                                            */
                /* sReason keeps whatever the walk left on its true return.   */
                pgNew.JPEGPG_arrCoefficients = new short[hdrIn.JPEGH_iComponentCount][][];
                pgNew.JPEGPG_arrBlocksX      = new int[hdrIn.JPEGH_iComponentCount];
                pgNew.JPEGPG_arrBlocksY      = new int[hdrIn.JPEGH_iComponentCount];

                for (i = 0; i < hdrIn.JPEGH_iComponentCount; i++)
                {   /* One component per iteration: its grid and its blocks. */
                    storeUse                        = pgNew.JPEGPG_arrStores[i];
                    iBlocks                         = storeUse.JPEGCS_iBlocksX * storeUse.JPEGCS_iBlocksY;
                    pgNew.JPEGPG_arrBlocksX[i]      = storeUse.JPEGCS_iBlocksX;
                    pgNew.JPEGPG_arrBlocksY[i]      = storeUse.JPEGCS_iBlocksY;
                    pgNew.JPEGPG_arrCoefficients[i] = new short[iBlocks][];

                    for (b = 0; b < iBlocks; b++)
                    {   /* One block per iteration, copied from its base. */
                        pgNew.JPEGPG_arrCoefficients[i][b] = new short[JPEG_BLOCK_SAMPLES];
                        Array.Copy(storeUse.JPEGCS_arrCoefficients,
                                   storeUse.JPEGCS_iCoefficientsBase + (b * JPEG_BLOCK_SAMPLES),
                                   pgNew.JPEGPG_arrCoefficients[i][b], 0, JPEG_BLOCK_SAMPLES);
                    }
                }
            }
            catch (OutOfMemoryException)
            {   /* Not enough memory for the jagged shape: refused in the   */
                /* frame's one sentence.                                    */
                sReason = "JPEG: a progressive frame of " + hdrIn.JPEGH_iWidth.ToString() + "x" +
                          hdrIn.JPEGH_iHeight.ToString() + " needs more memory than is available";
                return(false);
            }

            /* The jagged form alone is handed back; the stores go. */
            pgNew.JPEGPG_arrStores = null;
            pgOut                  = pgNew;

            /* The frame, decoded and dequantised, in the cover's jagged shape. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryDecodeProgressiveFrameInto:                                */
        /*                                                                    */
        /* JPEG_TryDecodeProgressiveFrame into the caller's coefficient       */
        /* stores.  Every                                                     */
        /* scan of the frame refines one store per component (MCU-aligned,    */
        /* every block decoded), and the result is dequantised in place.      */
        /* A store with no arrays is given its own; one with arrays must hold */
        /* the component's MCU-aligned blocks from its bases.  Everything     */
        /* JPEG_TryDecodeProgressiveFrame's header says of the segments       */
        /* between scans and of a missing EOI holds here.                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo        : The byte reader, positioned at the first scan's  */
        /*                   entropy data.                                    */
        /*     hdrIn       : The frame header.                                */
        /*     schFirst    : The first scan's header.                         */
        /*     arrQuantIo  : The quantisation tables; a later DQT may add to  */
        /*                   them.                                            */
        /*     arrHuffIo   : The Huffman tables, likewise added to by a later */
        /*                   DHT.                                             */
        /*     tsIo        : A tables object a later DQT or DHT builds into,  */
        /*                   or null to make tables as they go.               */
        /*     arrStoresIo : One store per frame component (null throws),     */
        /*                   filled with the frame's dequantised              */
        /*                   coefficients.                                    */
        /*     sReason     : Receives the cause when the return is false.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when the frame was decoded; false when the  */
        /*                   file is malformed, a store is missing or too     */
        /*                   small, or memory ran out.                        */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeProgressiveFrameInto(BYTER_clsReader brIo,
                                                              JPEGH_clsHeader hdrIn,
                                                              JPEGS_clsScanHeader schFirst,
                                                              int[][] arrQuantIo,
                                                              JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                              JPEGTS_clsTableStore tsIo,
                                                              JPEGCS_clsCoefficientStore[] arrStoresIo,
                                                              out string sReason)
        {
            JPEGPG_clsProgressiveState pgFrame;
            int                        i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (arrStoresIo == null)
            {   /* No store array: a caller's bug, thrown. */
                throw new ArgumentNullException("arrStoresIo");
            }

            for (i = 0; i < hdrIn.JPEGH_iComponentCount; i++)
            {   /* One frame component per iteration: its store must exist. */
                if (i >= arrStoresIo.Length || arrStoresIo[i] == null)
                {   /* The caller gave too few stores. */
                    sReason = "JPEG: the progressive frame needs " +
                              hdrIn.JPEGH_iComponentCount.ToString() +
                              " coefficient stores, one per component; store " +
                              i.ToString() + " is missing";
                    return(false);
                }
            }

            /* A small record carrying the stores and the scans' end-of-band   */
            /* run for the walk.                                               */
            pgFrame                  = new JPEGPG_clsProgressiveState();
            pgFrame.JPEGPG_arrStores = arrStoresIo;

            /* The walk's verdict and reason. */
            return(Jpeg_TryDecodeProgressiveFrameOn(brIo, hdrIn, schFirst, arrQuantIo, arrHuffIo,
                                                    tsIo, pgFrame, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryDecodeProgressiveFrameOn:                                  */
        /*                                                                    */
        /* The progressive frame's one walk, over the stores a progressive    */
        /* state carries: readies them, decodes every scan into them (the     */
        /* segments between scans read on the way), checks every component's  */
        /* quantisation table is defined and dequantises.  Shared by          */
        /* JPEG_TryDecodeProgressiveFrameInto and the jagged-shape cover,     */
        /* which reads the state's end-of-band run and stores afterwards.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : The byte reader, positioned at the first scan's   */
        /*                  entropy data.                                     */
        /*     hdrIn      : The frame header.                                 */
        /*     schFirst   : The first scan's header.                          */
        /*     arrQuantIo : The quantisation tables, added to by a later DQT. */
        /*     arrHuffIo  : The Huffman tables, added to by a later DHT.      */
        /*     tsIo       : A tables object a later DQT or DHT builds into,   */
        /*                  or null to make tables as they go.                */
        /*     pgIo       : The state: its stores (one per component) readied */
        /*                  and filled; its run used by every scan.           */
        /*     sReason    : Receives the cause when the return is false, and  */
        /*                  possibly why the walk stopped on a true return.   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when the frame was decoded; false when the   */
        /*                  file is malformed or the stores could not be      */
        /*                  readied.                                          */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryDecodeProgressiveFrameOn(BYTER_clsReader brIo,
                                                             JPEGH_clsHeader hdrIn,
                                                             JPEGS_clsScanHeader schFirst,
                                                             int[][] arrQuantIo,
                                                             JPEGHT_clsHuffmanTable[] arrHuffIo,
                                                             JPEGTS_clsTableStore tsIo,
                                                             JPEGPG_clsProgressiveState pgIo,
                                                             out string sReason)
        {
            JPEGS_clsScanHeader schUse;
            bool                bDone;
            bool                bFoundScan;
            int                 iMarker;
            int                 iScans;
            int                 i;

            /* Stays "" unless something below replaces it. */
            sReason = "";

            if (!Jpeg_TryPrepareProgressive(hdrIn, pgIo.JPEGPG_arrStores))
            {   /* The frame's stores, every block sized by the header alone    */
                /* before any scan is read -- so a damaged header can ask for   */
                /* more than the machine has, and that (or a caller's store     */
                /* too small) is a refusal in the frame's one sentence.         */
                sReason = "JPEG: a progressive frame of " + hdrIn.JPEGH_iWidth.ToString() + "x" +
                          hdrIn.JPEGH_iHeight.ToString() + " needs more memory than is available";
                return(false);
            }

            /* The band run idle, as a fresh state's was. */
            pgIo.JPEGPG_iEobRun = 0;

            /* The walk starts on the scan in hand. */
            schUse = schFirst;
            bDone  = false;
            iScans = 0;

            while (!bDone)
            {   /* One scan, then whatever segments precede the next one. */
                if (!JPEG_TryDecodeScanProgressiveInto(brIo, hdrIn, schUse, arrHuffIo,
                                                       pgIo, out iMarker, out sReason))
                {   /* A malformed scan. Refused rather than salvaged: unlike   */
                    /* a scan that merely ends early, its header or its data    */
                    /* is wrong, and a later scan would refine coefficients     */
                    /* from a stream no longer known to be in step.             */
                    return(false);
                }

                /* One more scan is folded in. */
                iScans = iScans + 1;

                if (iMarker == JPEG_MARKER_NONE)
                {   /* The reader stopped before reaching the next marker, so   */
                    /* walk forward and find it.                                */
                    if (!Jpeg_TryScanForMarker(brIo, out iMarker, out sReason))
                    {   /* No marker and no more data: the file simply ends    */
                        /* here, which is tolerated. What is decoded stands.   */
                        break;
                    }
                }

                /* The marker in hand starts the walk to the next scan. */
                bFoundScan = false;

                while (!bFoundScan)
                {   /* One marker per iteration until the next scan starts,   */
                    /* the file ends, or something is wrong.                  */
                    if (iMarker == JPEG_MARKER_EOI)
                    {   /* The frame is complete. */
                        bDone = true;
                        break;
                    }

                    if (iMarker == JPEG_MARKER_SOS)
                    {   /* The next scan. Parsing it also validates Ss, Se,   */
                        /* Ah and Al against the progressive rules.           */
                        if (!Jpeg_TryParseSos(brIo, hdrIn, out schUse, out sReason))
                        {   /* A malformed scan header. */
                            return(false);
                        }

                        /* Ends this inner walk; the outer loop decodes it. */
                        bFoundScan = true;
                        break;
                    }

                    if (JPEG_IsStartOfFrame(iMarker))
                    {   /* A second frame header mid-file. */
                        sReason = "JPEG: a second frame header (" +
                                  JPEG_MarkerToText(iMarker) +
                                  ") appeared between progressive scans";
                        return(false);
                    }

                    if (!JPEG_IsRestart(iMarker))
                    {   /* A table or metadata segment. THIS is where the new   */
                        /* Huffman tables between scans are read.               */
                        if (!Jpeg_TryProcessSegment(brIo, iMarker, hdrIn, arrQuantIo,
                                                    arrHuffIo, tsIo, out sReason))
                        {   /* A malformed segment, refused, where stb's loop   */
                            /* keeps what it has and returns success.           */
                            return(false);
                        }
                    }

                    /* A stray restart marker between scans carries no          */
                    /* payload and needs nothing but stepping over, which the   */
                    /* branch above deliberately does not do for it.            */
                    if (!JPEG_TryReadMarker(brIo, out iMarker, out sReason))
                    {   /* No marker next: the data ended with no EOI, or what   */
                        /* follows is not a marker.  Both stop the walk here,    */
                        /* tolerated, and what is decoded stands.                */
                        bDone = true;
                        break;
                    }
                }
            }

            if (iScans == 0)
            {   /* Defensive: the loop always runs once, so this cannot be      */
                /* reached today. Stated anyway because a zero-scan frame       */
                /* would silently produce a mid-grey image, and a future edit   */
                /* to the loop shape is exactly how that would happen.          */
                sReason = "JPEG: the progressive frame carried no scans";
                return(false);
            }

            for (i = 0; i < hdrIn.JPEGH_iComponentCount; i++)
            {   /* One component per iteration: its table must have been       */
                /* defined, or the frame is refused by name, not dequantised   */
                /* flat.                                                       */
                if (arrQuantIo[hdrIn.JPEGH_arrComponents[i].JPEGC_iQuantTable] == null)
                {   /* A table the file never defined. */
                    sReason = "JPEG: component " + i.ToString() + " needs quantisation table " +
                              hdrIn.JPEGH_arrComponents[i].JPEGC_iQuantTable.ToString() +
                              ", which the file never defined";
                    return(false);
                }
            }

            /* Nothing can touch the coefficients again, so this is the   */
            /* moment the quantisation tables apply.                      */
            Jpeg_DequantizeStores(pgIo.JPEGPG_arrStores, hdrIn, arrQuantIo);

            /* Every scan the walk read has been folded into the stores --   */
            /* all the file carried, unless the walk stopped early, which    */
            /* this function's header says is tolerated.                     */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* THE INVERSE DCT AND ITS CONSTANTS                                  */
        /*                                                                    */
        /* Transcoded from stbi__idct_block and its STBI__IDCT_1D macro,      */
        /* which stb in turn derived from the Independent JPEG Group's        */
        /* jidctint.c "slow" integer IDCT -- the accurate one, not the fast   */
        /* approximation.                                                     */
        /*                                                                    */
        /* THE COEFFICIENTS ARE CONSTANTS, each the integer stb's macro       */
        /* gives.  stb writes them as stbi__f2f(0.5411961f) and friends:      */
        /* scale a real number by 4096, add a half, truncate.  THE            */
        /* TRUNCATION IS TOWARD ZERO ON BOTH SIDES, which matters because     */
        /* five of the twelve coefficients are negative: adding 0.5 rounds a  */
        /* positive number to nearest, but -1.6 becomes -1.1 and truncates to */
        /* -1, not -2, so f2f(-1.847759065) is -7567.  The twelve integers    */
        /* (their definitions, each beside its decimal) were generated once   */
        /* outside the program by that very formula, not transcribed by hand  */
        /* -- a single wrong constant would give an image that is almost      */
        /* right, slightly soft or faintly ringing, the hardest kind of error */
        /* to see.                                                            */
        /*--------------------------------------------------------------------*/

        /*--------------------------------------------------------------------*/
        /* Jpeg_Clamp:                                                        */
        /*                                                                    */
        /* Saturates an int into a byte, which is what turns a mathematically */
        /* correct but out-of-range IDCT result into a displayable sample.    */
        /*                                                                    */
        /* OUT OF RANGE IS NORMAL, not a sign of damage: the IDCT of a real   */
        /* block routinely overshoots slightly at a sharp edge, which is      */
        /* ringing, and the format expects the decoder to clip it.  Treating  */
        /* an overshoot as corruption would reject ordinary photographs.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iValue  : The IDCT output, already level-shifted.              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte    : iValue clipped to 0 to 255.                          */
        /*--------------------------------------------------------------------*/

        private static byte Jpeg_Clamp(int iValue)
        {
            if (iValue < 0)
            {   /* Undershoot, which a dark edge produces. */
                return(0);
            }

            if (iValue > 255)
            {   /* Overshoot, which a bright edge produces. */
                return(255);
            }

            /* Already in range, which is the overwhelmingly common case. */
            return((byte)iValue);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_Idct1D:                                                       */
        /*                                                                    */
        /* One dimension of the inverse DCT over eight samples, leaving its   */
        /* results in the eight outputs the caller then combines.             */
        /*                                                                    */
        /* WHY THIS IS A FUNCTION WITH SIXTEEN PARAMETERS rather than         */
        /* something tidier.  In the source it is a MACRO, textually pasted   */
        /* into both passes, and it deliberately leaves eight named           */
        /* intermediates in the caller's scope because the two passes combine */
        /* them DIFFERENTLY -- the first pass shifts by 10 and stores, the    */
        /* second adds the level shift, shifts by 17 and clamps.  C# has no   */
        /* macro, and the two honest transcriptions are this or writing the   */
        /* body out twice.  A function keeps the arithmetic in ONE place,     */
        /* which is what matters: a discrepancy between two copies of a       */
        /* thirty-line butterfly would be nearly impossible to spot and would */
        /* show up only as a subtly wrong image.                              */
        /*                                                                    */
        /* THE OUTPUTS ARE NOT SAMPLES.  iEven0 to iEven3 and iOdd0 to iOdd3  */
        /* are the butterfly's halves; a sample is a sum or difference of one */
        /* from each, which is why the caller does the combining.             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iIn0   : First natural-order input.                            */
        /*     iIn1   : Second natural-order input.                           */
        /*     iIn2   : Third natural-order input.                            */
        /*     iIn3   : Fourth natural-order input.                           */
        /*     iIn4   : Fifth natural-order input.                            */
        /*     iIn5   : Sixth natural-order input.                            */
        /*     iIn6   : Seventh natural-order input.                          */
        /*     iIn7   : Eighth natural-order input.                           */
        /*     iEven0 : Receives even-part result zero.                       */
        /*     iEven1 : Receives even-part result one.                        */
        /*     iEven2 : Receives even-part result two.                        */
        /*     iEven3 : Receives even-part result three.                      */
        /*     iOdd0  : Receives odd-part result zero.                        */
        /*     iOdd1  : Receives odd-part result one.                         */
        /*     iOdd2  : Receives odd-part result two.                         */
        /*     iOdd3  : Receives odd-part result three.                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void   : Results are in the eight out parameters.              */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_Idct1D(int iIn0, int iIn1, int iIn2, int iIn3,
                                        int iIn4, int iIn5, int iIn6, int iIn7,
                                        out int iEven0, out int iEven1, out int iEven2, out int iEven3,
                                        out int iOdd0, out int iOdd1, out int iOdd2, out int iOdd3)
        {
            int iTerm1;
            int iTerm2;
            int iTerm3;
            int iTerm4;
            int iTerm5;

            /* THE EVEN PART, from coefficients 2 and 6. One multiply is        */
            /* shared between the two outputs, which is the whole reason this   */
            /* form is faster than the definition.  iOdd0 to iOdd3 serve here   */
            /* only as this part's scratch; the odd part below reassigns all    */
            /* four before they mean what their names say.                      */
            iTerm2 = iIn2;
            iTerm3 = iIn6;
            iTerm1 = (iTerm2 + iTerm3) * JPEG_IDCT_C_0_541196;
            iOdd2  = iTerm1 + (iTerm3 * JPEG_IDCT_C_N1_847759);
            iOdd3  = iTerm1 + (iTerm2 * JPEG_IDCT_C_0_765367);

            /* Coefficients 0 and 4 need no multiply at all -- their weights   */
            /* are 1, so they are only scaled up to match the others.          */
            iTerm2 = iIn0;
            iTerm3 = iIn4;
            iOdd0  = (iTerm2 + iTerm3) << JPEG_IDCT_SCALE_BITS;
            iOdd1  = (iTerm2 - iTerm3) << JPEG_IDCT_SCALE_BITS;

            /* The even part's four results, from those two pairs. */
            iEven0 = iOdd0 + iOdd3;
            iEven3 = iOdd0 - iOdd3;
            iEven1 = iOdd1 + iOdd2;
            iEven2 = iOdd1 - iOdd2;

            /* THE ODD PART, from coefficients 1, 3, 5 and 7. */
            iOdd0 = iIn7;
            iOdd1 = iIn5;
            iOdd2 = iIn3;
            iOdd3 = iIn1;

            /* The pair sums, and the one multiply all four outputs share. */
            iTerm3 = iOdd0 + iOdd2;
            iTerm4 = iOdd1 + iOdd3;
            iTerm1 = iOdd0 + iOdd3;
            iTerm2 = iOdd1 + iOdd2;
            iTerm5 = (iTerm3 + iTerm4) * JPEG_IDCT_C_1_175876;

            /* Each input's own multiplier. */
            iOdd0 = iOdd0 * JPEG_IDCT_C_0_298631;
            iOdd1 = iOdd1 * JPEG_IDCT_C_2_053120;
            iOdd2 = iOdd2 * JPEG_IDCT_C_3_072711;
            iOdd3 = iOdd3 * JPEG_IDCT_C_1_501321;

            /* Each pair's multiplier, the shared term in the first two. */
            iTerm1 = iTerm5 + (iTerm1 * JPEG_IDCT_C_N0_899976);
            iTerm2 = iTerm5 + (iTerm2 * JPEG_IDCT_C_N2_562915);
            iTerm3 = iTerm3 * JPEG_IDCT_C_N1_961571;
            iTerm4 = iTerm4 * JPEG_IDCT_C_N0_390181;

            /* The four odd outputs, each the sum of its three terms. */
            iOdd3 = iOdd3 + iTerm1 + iTerm4;
            iOdd2 = iOdd2 + iTerm2 + iTerm3;
            iOdd1 = iOdd1 + iTerm2 + iTerm4;
            iOdd0 = iOdd0 + iTerm1 + iTerm3;
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_IdctBlock:                                                    */
        /*                                                                    */
        /* Turns one 8x8 block of dequantised coefficients into 64 samples,   */
        /* level-shifted and clamped, written into a caller's plane.          */
        /*                                                                    */
        /* TWO PASSES, COLUMNS THEN ROWS, because a 2-D DCT is separable --   */
        /* eight one-dimensional transforms down, then eight across, is the   */
        /* same answer as the two-dimensional definition and costs vastly     */
        /* less.  The intermediate keeps TWO EXTRA BITS of precision (the     */
        /* first pass shifts by 10 rather than 12) so the rounding of the     */
        /* first pass does not accumulate visibly into the second.            */
        /*                                                                    */
        /* THE ALL-ZERO COLUMN SHORTCUT IS NOT AN OPTIMISATION ONLY.  When    */
        /* every AC coefficient in a column is zero the transform of that     */
        /* column is a constant, and computing it directly as d[0] * 4 avoids */
        /* the butterfly's multiplies AND is exactly what the general path    */
        /* gives: (d[0] << 12) + 512, shifted right by 10, is d[0] * 4.       */
        /*                                                                    */
        /* THE LEVEL SHIFT AND THE ROUNDING RIDE ALONG WITH THE SECOND PASS.  */
        /* JPEG codes samples centred on zero, so 128 has to be added back;   */
        /* adding it BEFORE the final shift, pre-scaled by 1 << 17, costs     */
        /* nothing, and the 65536 beside it is the half-bit that turns a      */
        /* truncating shift into a rounding one.                              */
        /*                                                                    */
        /* NOTHING IN THIS LIBRARY CALLS THIS: the decoder calls              */
        /* Jpeg_IdctBlockAt directly.  It is public so a caller can drive the */
        /* transform with arbitrary coefficients, which a whole-file path     */
        /* cannot reach.  Its arguments are not checked: a block or plane too */
        /* short throws.                                                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrBlockIn  : 64 dequantised coefficients in NATURAL order.    */
        /*     arrPlaneIo  : Destination plane, one byte per sample.          */
        /*     iOffset     : Index in arrPlaneIo of this block's top-left.    */
        /*     iStride     : Samples per plane row.                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void        : 64 samples are written into the plane.           */
        /*--------------------------------------------------------------------*/

        public static void JPEG_IdctBlock(short[] arrBlockIn, byte[] arrPlaneIo,
                                          int iOffset, int iStride)
        {
            /* The block is the whole array, from index 0. */
            Jpeg_IdctBlockAt(arrBlockIn, 0, arrPlaneIo, iOffset, iStride);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_IdctBlockAt:                                                  */
        /*                                                                    */
        /* JPEG_IdctBlock's whole work, for a block that sits at a base index */
        /* inside a larger array -- one component's run of a coefficient      */
        /* store -- so the store-based plane builder transforms each block    */
        /* where it lies.  Its first pass's work array is made once per       */
        /* thread and reused, every element written before it is read, so a   */
        /* block costs no allocation.                                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrBlockIn  : The array holding the 64 dequantised             */
        /*                   coefficients, NATURAL order.                     */
        /*     iBase       : Index in arrBlockIn of the block's first         */
        /*                   coefficient.                                     */
        /*     arrPlaneIo  : Destination plane, one byte per sample.          */
        /*     iOffset     : Index in arrPlaneIo of this block's top-left.    */
        /*     iStride     : Samples per plane row.                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void        : 64 samples are written into the plane.           */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_IdctBlockAt(short[] arrBlockIn, int iBase, byte[] arrPlaneIo,
                                             int iOffset, int iStride)
        {
            int[] arrWork;
            int   iCol;
            int   iDcTerm;
            int   iRowBase;
            int   iEven0;
            int   iEven1;
            int   iEven2;
            int   iEven3;
            int   iOdd0;
            int   iOdd1;
            int   iOdd2;
            int   iOdd3;
            int   i;

            /* The first pass's output, wider than a short for its two extra   */
            /* bits: the thread's own array, made at its first block.          */
            if (Jpeg_aiIdctWork == null)
            {   /* This thread's first transform. */
                Jpeg_aiIdctWork = new int[JPEG_BLOCK_SAMPLES];
            }

            /* Reused: the pass below writes all 64 before the second reads. */
            arrWork = Jpeg_aiIdctWork;

            for (i = 0; i < 8; i++)
            {   /* One COLUMN per iteration; the stride through the block is   */
                /* eight because the block is stored row-major, and the        */
                /* column's top coefficient sits at the block's base plus i.   */
                iCol = iBase + i;

                if (arrBlockIn[iCol + 8] == 0 && arrBlockIn[iCol + 16] == 0 &&
                    arrBlockIn[iCol + 24] == 0 && arrBlockIn[iCol + 32] == 0 &&
                    arrBlockIn[iCol + 40] == 0 && arrBlockIn[iCol + 48] == 0 &&
                    arrBlockIn[iCol + 56] == 0)
                {   /* Every AC in this column is zero, so the column        */
                    /* transforms to a constant. Times four because the      */
                    /* general path would leave the same two extra bits of   */
                    /* precision the next pass expects.                      */
                    iDcTerm = arrBlockIn[iCol] * 4;

                    /* The same value down all eight rows of the column. */
                    arrWork[i]      = iDcTerm;
                    arrWork[i + 8]  = iDcTerm;
                    arrWork[i + 16] = iDcTerm;
                    arrWork[i + 24] = iDcTerm;
                    arrWork[i + 32] = iDcTerm;
                    arrWork[i + 40] = iDcTerm;
                    arrWork[i + 48] = iDcTerm;
                    arrWork[i + 56] = iDcTerm;
                }
                else
                {   /* A column with real content, so the full butterfly. */
                    Jpeg_Idct1D((int)arrBlockIn[iCol], (int)arrBlockIn[iCol + 8],
                                (int)arrBlockIn[iCol + 16], (int)arrBlockIn[iCol + 24],
                                (int)arrBlockIn[iCol + 32], (int)arrBlockIn[iCol + 40],
                                (int)arrBlockIn[iCol + 48], (int)arrBlockIn[iCol + 56],
                                out iEven0, out iEven1, out iEven2, out iEven3,
                                out iOdd0, out iOdd1, out iOdd2, out iOdd3);

                    /* Round rather than truncate, keeping two extra bits. */
                    iEven0 = iEven0 + 512;
                    iEven1 = iEven1 + 512;
                    iEven2 = iEven2 + 512;
                    iEven3 = iEven3 + 512;

                    /* Sum and difference of a pair give a mirrored row pair. */
                    arrWork[i]      = (iEven0 + iOdd3) >> JPEG_IDCT_PASS1_BITS;
                    arrWork[i + 56] = (iEven0 - iOdd3) >> JPEG_IDCT_PASS1_BITS;
                    arrWork[i + 8]  = (iEven1 + iOdd2) >> JPEG_IDCT_PASS1_BITS;
                    arrWork[i + 48] = (iEven1 - iOdd2) >> JPEG_IDCT_PASS1_BITS;
                    arrWork[i + 16] = (iEven2 + iOdd1) >> JPEG_IDCT_PASS1_BITS;
                    arrWork[i + 40] = (iEven2 - iOdd1) >> JPEG_IDCT_PASS1_BITS;
                    arrWork[i + 24] = (iEven3 + iOdd0) >> JPEG_IDCT_PASS1_BITS;
                    arrWork[i + 32] = (iEven3 - iOdd0) >> JPEG_IDCT_PASS1_BITS;
                }
            }

            for (i = 0; i < 8; i++)
            {   /* One ROW per iteration. No all-zero shortcut here: the       */
                /* first pass spread each column's content across every row,   */
                /* so a row of zeroes is no longer likely.                     */
                iRowBase = i * 8;

                Jpeg_Idct1D(arrWork[iRowBase], arrWork[iRowBase + 1],
                            arrWork[iRowBase + 2], arrWork[iRowBase + 3],
                            arrWork[iRowBase + 4], arrWork[iRowBase + 5],
                            arrWork[iRowBase + 6], arrWork[iRowBase + 7],
                            out iEven0, out iEven1, out iEven2, out iEven3,
                            out iOdd0, out iOdd1, out iOdd2, out iOdd3);

                /* The half-bit for rounding, plus the level shift pre-scaled   */
                /* so it survives the shift below.                              */
                iEven0 = iEven0 + 65536 + (JPEG_LEVEL_SHIFT << JPEG_IDCT_PASS2_BITS);
                iEven1 = iEven1 + 65536 + (JPEG_LEVEL_SHIFT << JPEG_IDCT_PASS2_BITS);
                iEven2 = iEven2 + 65536 + (JPEG_LEVEL_SHIFT << JPEG_IDCT_PASS2_BITS);
                iEven3 = iEven3 + 65536 + (JPEG_LEVEL_SHIFT << JPEG_IDCT_PASS2_BITS);

                /* Sum and difference of a pair give a mirrored column pair,      */
                /* clamped because an IDCT result may overshoot the byte range.   */
                arrPlaneIo[iOffset + (i * iStride)]     = Jpeg_Clamp((iEven0 + iOdd3) >> JPEG_IDCT_PASS2_BITS);
                arrPlaneIo[iOffset + (i * iStride) + 7] = Jpeg_Clamp((iEven0 - iOdd3) >> JPEG_IDCT_PASS2_BITS);
                arrPlaneIo[iOffset + (i * iStride) + 1] = Jpeg_Clamp((iEven1 + iOdd2) >> JPEG_IDCT_PASS2_BITS);
                arrPlaneIo[iOffset + (i * iStride) + 6] = Jpeg_Clamp((iEven1 - iOdd2) >> JPEG_IDCT_PASS2_BITS);
                arrPlaneIo[iOffset + (i * iStride) + 2] = Jpeg_Clamp((iEven2 + iOdd1) >> JPEG_IDCT_PASS2_BITS);
                arrPlaneIo[iOffset + (i * iStride) + 5] = Jpeg_Clamp((iEven2 - iOdd1) >> JPEG_IDCT_PASS2_BITS);
                arrPlaneIo[iOffset + (i * iStride) + 3] = Jpeg_Clamp((iEven3 + iOdd0) >> JPEG_IDCT_PASS2_BITS);
                arrPlaneIo[iOffset + (i * iStride) + 4] = Jpeg_Clamp((iEven3 - iOdd0) >> JPEG_IDCT_PASS2_BITS);
            }
        }

        /*--------------------------------------------------------------------*/
        /* THE CHROMA RESAMPLERS                                              */
        /*                                                                    */
        /* A subsampled JPEG stores its chroma planes SMALLER than its luma   */
        /* plane, and these five functions put them back to full size, one    */
        /* row at a time.  Which one a component uses follows from its        */
        /* sampling factors against the frame's maxima: hs = h_max / h and    */
        /* vs = v_max / v, so 4:2:0 chroma is hs 2 and vs 2, 4:2:2 chroma is  */
        /* hs 2 and vs 1, and anything already full size is hs 1 and vs 1.    */
        /*                                                                    */
        /* THEY ARE NOT DUPLICATION.  The obvious implementation of "make     */
        /* this row twice as wide" is to emit every sample twice, and it is   */
        /* WRONG FOR THE FILTER CHOSEN HERE: the 2x filters interpolate,      */
        /* weighting the nearer source sample three to one against its        */
        /* neighbour, and they treat the first and last sample of a row as    */
        /* special cases with no neighbour on one                             */
        /* side.  Plain duplication is correct at every interior sample of a  */
        /* FLAT region and wrong only on gradients and at edges -- which is   */
        /* to say, wrong exactly where a tolerance-based image comparison is  */
        /* least likely to notice.                                            */
        /*                                                                    */
        /* ALL FIVE SHARE ONE SIGNATURE so a caller can choose between them   */
        /* on the component's factors without special-casing the call.  stb   */
        /* uses a function pointer for that; this library uses a switch on an */
        /* identifier instead, because an explicit dispatch keeps every name  */
        /* greppable where a runtime-resolved one does not.                   */
        /*                                                                    */
        /* THE RETURN VALUE IS THE BUFFER THAT HOLDS THE RESULT, and it is    */
        /* not always arrOutIo.  JPEG_ResampleRow1 has nothing to do and      */
        /* hands back the INPUT buffer untouched, exactly as the source does. */
        /* That is not a micro-optimisation to be tidied away: in a 4:2:0     */
        /* image the LUMA plane -- the largest of the three -- uses that      */
        /* resampler on every row, so copying instead would add a full-frame  */
        /* memory copy per image for no benefit whatsoever.  Callers must     */
        /* use the returned array and offset rather than assuming arrOutIo.   */
        /*                                                                    */
        /* Transcoded from resample_row_1, stbi__resample_row_v_2,            */
        /* stbi__resample_row_h_2, stbi__resample_row_hv_2 and                */
        /* stbi__resample_row_generic.  stb's SIMD variant of hv_2 is not     */
        /* transcoded.                                                        */
        /*--------------------------------------------------------------------*/

        /*--------------------------------------------------------------------*/
        /* JPEG_ResampleRow1:                                                 */
        /*                                                                    */
        /* The no-op resampler, for a component already at full resolution.   */
        /*                                                                    */
        /* Returns the INPUT buffer rather than writing anything -- see the   */
        /* note above for why that is deliberate and must not be "fixed".     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrOutIo      : Ignored; present so all five share a shape.    */
        /*     iOutOffset    : Ignored.                                       */
        /*     arrNear       : The row itself.                                */
        /*     iNearOffset   : Where that row starts.                         */
        /*     arrFar        : Ignored; there is nothing to interpolate with. */
        /*     iFarOffset    : Ignored.                                       */
        /*     iWidth        : Ignored.                                       */
        /*     iStep         : Ignored.                                       */
        /*     iResultOffset : Receives iNearOffset.                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]        : arrNear, unchanged.                            */
        /*--------------------------------------------------------------------*/

        public static byte[] JPEG_ResampleRow1(byte[] arrOutIo, int iOutOffset,
                                               byte[] arrNear, int iNearOffset,
                                               byte[] arrFar, int iFarOffset,
                                               int iWidth, int iStep,
                                               out int iResultOffset)
        {
            /* The row starts where the input row does: the input is handed back. */
            iResultOffset = iNearOffset;

            /* Nothing to resample: the caller already has the row it wants. */
            return(arrNear);
        }

        /*---------------------------------------------------------------------*/
        /* JPEG_ResampleRowV2:                                                 */
        /*                                                                     */
        /* Doubles a component VERTICALLY: one output row interpolated         */
        /* between the nearer source row and the one beyond it.                */
        /*                                                                     */
        /* THE 3:1 WEIGHTING IS THE INTERPOLATION.  An output row sits one     */
        /* quarter of the way between two source rows, not halfway, because    */
        /* doubling produces TWO output rows per source row and each is        */
        /* nearer to one source than the other.  The caller supplies whichever */
        /* neighbour is correct for the row being produced, which is why       */
        /* this function does not know or care which of the two it is making.  */
        /*                                                                     */
        /* The +2 before the shift is rounding: it turns a truncating divide   */
        /* by four into a rounding one.                                        */
        /*                                                                     */
        /* Its arguments are not checked: a row too short throws, and a width  */
        /* below one writes nothing.                                           */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrOutIo      : Receives iWidth samples.                        */
        /*     iOutOffset    : Where to write them.                            */
        /*     arrNear       : The nearer source row.                          */
        /*     iNearOffset   : Where it starts.                                */
        /*     arrFar        : The further source row.                         */
        /*     iFarOffset    : Where it starts.                                */
        /*     iWidth        : Samples in a source row.                        */
        /*     iStep         : Ignored; vertical doubling does not widen.      */
        /*     iResultOffset : Receives iOutOffset.                            */
        /*                                                                     */
        /* Returns:                                                            */
        /*     byte[]        : arrOutIo.                                       */
        /*---------------------------------------------------------------------*/

        public static byte[] JPEG_ResampleRowV2(byte[] arrOutIo, int iOutOffset,
                                                byte[] arrNear, int iNearOffset,
                                                byte[] arrFar, int iFarOffset,
                                                int iWidth, int iStep,
                                                out int iResultOffset)
        {
            int i;

            for (i = 0; i < iWidth; i++)
            {   /* Three parts the near row, one part the far one. */
                arrOutIo[iOutOffset + i] =
                    (byte)(((3 * (int)arrNear[iNearOffset + i]) +
                            (int)arrFar[iFarOffset + i] + 2) >> 2);
            }

            /* The result starts where the caller asked it written. */
            iResultOffset = iOutOffset;

            /* One row, same width, interpolated between two source rows. */
            return(arrOutIo);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_ResampleRowH2:                                                */
        /*                                                                    */
        /* Doubles a row HORIZONTALLY, producing 2 * iWidth samples.          */
        /*                                                                    */
        /* THE TWO END SAMPLES ARE COPIED, NOT INTERPOLATED, and that is the  */
        /* detail most easily got wrong.  The first output sample has no      */
        /* source sample to its left and the last has none to its right, so   */
        /* each simply takes the value it sits on.  Interpolating them        */
        /* against a phantom neighbour -- or against the wrong one -- can     */
        /* change the edge samples and put a visible seam down an image edge. */
        /* Its arguments are not checked: a row too short throws.             */
        /*                                                                    */
        /* A ONE-SAMPLE ROW IS ITS OWN CASE.  There is no neighbour in either */
        /* direction, so both outputs are the input.  Not a theoretical       */
        /* corner: a chroma plane of a very narrow image really is one sample */
        /* wide, and the general loop below would read past the row's end.    */
        /*                                                                    */
        /* THIS FUNCTION CARRIES THE FILE HEADER'S FIRST TWO DEVIATIONS, each */
        /* taken from libjpeg-turbo 3.1.4's h2v1_fancy_upsample.  FIRST, stb  */
        /* swaps the two operands of the LAST interpolated output, weighting  */
        /* the farther sample by three where every other output weights the   */
        /* nearer one -- taken here for a slip in stb, not a different filter */
        /* (the file header's first deviation).  SECOND, the                  */
        /* interior's rounding bias alternates +1 / +2 by output parity,      */
        /* which is libjpeg's ordered dither and came out closer to GDI+      */
        /* than stb's uniform +2 (as found).  Do not restore either.          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrOutIo      : Receives 2 * iWidth samples.                   */
        /*     iOutOffset    : Where to write them.                           */
        /*     arrNear       : The source row.                                */
        /*     iNearOffset   : Where it starts.                               */
        /*     arrFar        : Ignored; horizontal doubling uses one row.     */
        /*     iFarOffset    : Ignored.                                       */
        /*     iWidth        : Samples in the source row, at least 1.         */
        /*     iStep         : Ignored.                                       */
        /*     iResultOffset : Receives iOutOffset.                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]        : arrOutIo.                                      */
        /*--------------------------------------------------------------------*/

        public static byte[] JPEG_ResampleRowH2(byte[] arrOutIo, int iOutOffset,
                                                byte[] arrNear, int iNearOffset,
                                                byte[] arrFar, int iFarOffset,
                                                int iWidth, int iStep,
                                                out int iResultOffset)
        {
            int iBlend;
            int i;

            /* The result starts where the caller asked it written. */
            iResultOffset = iOutOffset;

            if (iWidth == 1)
            {   /* One sample and no neighbour either side, so there is   */
                /* nothing to interpolate and both outputs take it.       */
                arrOutIo[iOutOffset]     = arrNear[iNearOffset];
                arrOutIo[iOutOffset + 1] = arrNear[iNearOffset];

                /* A two-sample row, both the same. */
                return(arrOutIo);
            }

            /* The first output sample has no left neighbour: it is a copy. */
            arrOutIo[iOutOffset] = arrNear[iNearOffset];

            /* The second leans three to one toward the sample it sits on. */
            arrOutIo[iOutOffset + 1] =
                (byte)((((int)arrNear[iNearOffset] * 3) +
                        (int)arrNear[iNearOffset + 1] + 2) >> 2);

            for (i = 1; i < (iWidth - 1); i++)
            {   /* Every interior sample produces two outputs, each leaning   */
                /* three to one toward it and one part toward the neighbour   */
                /* on that side.  The rounding bias is deliberately NOT       */
                /* hoisted with the triple: the two outputs round apart.      */
                iBlend = 3 * (int)arrNear[iNearOffset + i];

                /* THE EVEN OUTPUT ROUNDS WITH +1 AND THE ODD ONE WITH +2.        */
                /* That asymmetry is libjpeg's ordered dither, not a typo.        */
                /* A sample landing exactly halfway rounds DOWN at an even        */
                /* output position and UP at an odd one, so a run of halfway      */
                /* cases alternates rather than drifting the whole row one        */
                /* way.  stb biases both by +2; deviation 2 in the file header    */
                /* carries the comparison against GDI+ behind libjpeg's scheme.   */
                arrOutIo[iOutOffset + (i * 2)] =
                    (byte)((iBlend + (int)arrNear[iNearOffset + i - 1] + 1) >> 2);
                arrOutIo[iOutOffset + (i * 2) + 1] =
                    (byte)((iBlend + (int)arrNear[iNearOffset + i + 1] + 2) >> 2);
            }

            /* THE LAST INTERPOLATED OUTPUT, AND A DELIBERATE DEVIATION FROM     */
            /* stb.  It leans three to one toward the sample it SITS ON --       */
            /* the last one -- mirroring what the first column does.  stb        */
            /* has these two operands the other way round, weighting the         */
            /* last-but-one sample, which flattens a steadily rising input       */
            /* at the row's end.  DEVIATION 1 in this file's header has the      */
            /* example and why this file takes it for a slip in stb rather       */
            /* than a different filter.  Its +1 is NOT a special case: this is   */
            /* an EVEN output position, so the ordered dither above gives it     */
            /* +1 exactly like every other even output.                          */
            arrOutIo[iOutOffset + (i * 2)] =
                (byte)((((int)arrNear[iNearOffset + iWidth - 1] * 3) +
                        (int)arrNear[iNearOffset + iWidth - 2] + 1) >> 2);

            /* And the last has no right neighbour: another copy. */
            arrOutIo[iOutOffset + (i * 2) + 1] = arrNear[iNearOffset + iWidth - 1];

            /* Twice as many samples, interpolated except at the two ends. */
            return(arrOutIo);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_ResampleRowHV2:                                               */
        /*                                                                    */
        /* Doubles a row in BOTH directions at once: 2 * iWidth samples,      */
        /* each interpolated vertically between two source rows and           */
        /* horizontally between two source columns.                           */
        /*                                                                    */
        /* THIS IS THE 4:2:0 CASE.                                            */
        /*                                                                    */
        /* IT IS NOT TWO PASSES.  Doing the vertical blend and then the       */
        /* horizontal one would round twice and cost a temporary row; instead */
        /* each source column's vertical blend is computed ONCE, kept in      */
        /* iThisColumn, carried into the next iteration as iPrevColumn, and   */
        /* the two horizontal outputs are formed from that pair.  The divisor */
        /* is sixteen rather than four because the values being combined are  */
        /* themselves already scaled by four -- 3*near + far, not             */
        /* (3*near + far)/4.                                                  */
        /*                                                                    */
        /* THE ENDS ARE VERTICAL-ONLY.  The first and last output samples     */
        /* have no horizontal neighbour, so they take their column's vertical */
        /* blend directly, divided by four rather than sixteen.               */
        /*                                                                    */
        /* Its arguments are not checked: a row too short throws.             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrOutIo      : Receives 2 * iWidth samples.                   */
        /*     iOutOffset    : Where to write them.                           */
        /*     arrNear       : The nearer source row.                         */
        /*     iNearOffset   : Where it starts.                               */
        /*     arrFar        : The further source row.                        */
        /*     iFarOffset    : Where it starts.                               */
        /*     iWidth        : Samples in a source row, at least 1.           */
        /*     iStep         : Ignored.                                       */
        /*     iResultOffset : Receives iOutOffset.                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]        : arrOutIo.                                      */
        /*--------------------------------------------------------------------*/

        public static byte[] JPEG_ResampleRowHV2(byte[] arrOutIo, int iOutOffset,
                                                 byte[] arrNear, int iNearOffset,
                                                 byte[] arrFar, int iFarOffset,
                                                 int iWidth, int iStep,
                                                 out int iResultOffset)
        {
            int iPrevColumn;
            int iThisColumn;
            int i;

            /* The result starts where the caller asked it written. */
            iResultOffset = iOutOffset;

            if (iWidth == 1)
            {   /* One column, so no horizontal interpolation is possible and   */
                /* both outputs are the vertical blend of that column.          */
                arrOutIo[iOutOffset] =
                    (byte)(((3 * (int)arrNear[iNearOffset]) +
                            (int)arrFar[iFarOffset] + 2) >> 2);
                arrOutIo[iOutOffset + 1] = arrOutIo[iOutOffset];

                /* Two samples, both the same vertical blend. */
                return(arrOutIo);
            }

            /* The vertical blend of the first column, kept UNSCALED so the   */
            /* horizontal step below can combine two of them at full          */
            /* precision.                                                     */
            iThisColumn = (3 * (int)arrNear[iNearOffset]) + (int)arrFar[iFarOffset];

            /* The first output has no left neighbour: vertical blend only. */
            arrOutIo[iOutOffset] = (byte)((iThisColumn + 2) >> 2);

            for (i = 1; i < iWidth; i++)
            {   /* One source column per iteration, producing the two outputs   */
                /* that straddle the gap between it and the previous column.    */
                iPrevColumn = iThisColumn;
                iThisColumn = (3 * (int)arrNear[iNearOffset + i]) +
                              (int)arrFar[iFarOffset + i];

                /* Each output leans three to one toward its nearer column. */
                arrOutIo[iOutOffset + (i * 2) - 1] =
                    (byte)(((3 * iPrevColumn) + iThisColumn + 8) >> 4);
                arrOutIo[iOutOffset + (i * 2)] =
                    (byte)(((3 * iThisColumn) + iPrevColumn + 8) >> 4);
            }

            /* The last output has no right neighbour: vertical blend only. */
            arrOutIo[iOutOffset + (iWidth * 2) - 1] = (byte)((iThisColumn + 2) >> 2);

            /* Twice as wide, and vertically blended throughout. */
            return(arrOutIo);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_ResampleRowGeneric:                                           */
        /*                                                                    */
        /* Widens a row by any whole factor, by NEAREST NEIGHBOUR -- every    */
        /* input sample repeated iStep times.                                 */
        /*                                                                    */
        /* THE FALLBACK, AND IT IS DELIBERATELY CRUDE.  Jpeg_TryParseSof      */
        /* allows sampling factors up to four, so ratios of 3 and 4 reach     */
        /* here.  The source does not interpolate them and neither does this, */
        /* so a file using one decodes with blockier chroma than a dedicated  */
        /* filter would give.  This is the one resampler for which plain      */
        /* duplication IS the design.                                         */
        /*                                                                    */
        /* Its arguments are not checked: a row too short throws, and a width */
        /* or step below one writes nothing.                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrOutIo      : Receives iWidth * iStep samples.               */
        /*     iOutOffset    : Where to write them.                           */
        /*     arrNear       : The source row.                                */
        /*     iNearOffset   : Where it starts.                               */
        /*     arrFar        : Ignored.                                       */
        /*     iFarOffset    : Ignored.                                       */
        /*     iWidth        : Samples in the source row.                     */
        /*     iStep         : How many times to repeat each, at least 1.     */
        /*     iResultOffset : Receives iOutOffset.                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]        : arrOutIo.                                      */
        /*--------------------------------------------------------------------*/

        public static byte[] JPEG_ResampleRowGeneric(byte[] arrOutIo, int iOutOffset,
                                                     byte[] arrNear, int iNearOffset,
                                                     byte[] arrFar, int iFarOffset,
                                                     int iWidth, int iStep,
                                                     out int iResultOffset)
        {
            int i;
            int j;

            for (i = 0; i < iWidth; i++)
            {   /* One source sample per iteration. */
                for (j = 0; j < iStep; j++)
                {   /* Repeated iStep times, with no blending at all. */
                    arrOutIo[iOutOffset + (i * iStep) + j] = arrNear[iNearOffset + i];
                }
            }

            /* The result starts where the caller asked it written. */
            iResultOffset = iOutOffset;

            /* iStep times as many samples, each a copy. */
            return(arrOutIo);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_ResamplerKindFor:                                             */
        /*                                                                    */
        /* Picks the resampler for one pair of expansion factors.             */
        /*                                                                    */
        /* THE FALLBACK IS NOT DEAD CODE.  Jpeg_TryParseSof lets sampling     */
        /* factors up to four through, so ratios of 3 and 4 can occur; the    */
        /* source has no dedicated filter for them, and neither does this.    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iHs   : Horizontal expansion, at least 1.                      */
        /*     iVs   : Vertical expansion, at least 1.                        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int   : One of the JPEG_RESAMPLE_* identifiers.                */
        /*--------------------------------------------------------------------*/

        private static int Jpeg_ResamplerKindFor(int iHs, int iVs)
        {
            if (iHs == 1 && iVs == 1)
            {   /* Already full size. */
                return(JPEG_RESAMPLE_ROW1);
            }

            if (iHs == 1 && iVs == 2)
            {   /* Half height only. */
                return(JPEG_RESAMPLE_ROW_V2);
            }

            if (iHs == 2 && iVs == 1)
            {   /* Half width only -- 4:2:2 chroma. */
                return(JPEG_RESAMPLE_ROW_H2);
            }

            if (iHs == 2 && iVs == 2)
            {   /* Half in both -- 4:2:0 chroma, the common case. */
                return(JPEG_RESAMPLE_ROW_HV2);
            }

            /* Some other legal but unusual ratio. */
            return(JPEG_RESAMPLE_GENERIC);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_ResampleOneRow:                                               */
        /*                                                                    */
        /* Runs one component's chosen resampler over the two source rows its */
        /* state currently straddles, then advances that state by one output  */
        /* row.                                                               */
        /*                                                                    */
        /* WHICH SOURCE ROW IS "NEAR" FLIPS HALFWAY THROUGH THE PHASE, and    */
        /* that is the subtlest thing here.  When a chroma row is expanded to */
        /* two output rows, the first output sits nearer the PREVIOUS source  */
        /* row and the second nearer the NEXT one, so the pair handed to the  */
        /* filter swaps over.  Get it wrong and the image is not obviously    */
        /* broken -- it is shifted half a chroma row, which reads as slightly */
        /* soft color rather than as a fault.                                 */
        /*                                                                    */
        /* THE ADVANCE STOPS AT THE COMPONENT'S LAST ROW.  line1 is only      */
        /* moved on while there is another source row to move to; at the      */
        /* bottom edge both pointers settle on the final row and the filter   */
        /* blends it with itself, which is the correct edge behaviour and     */
        /* also what stops the walk reading past the plane.                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     rsIo       : The component's walk state, advanced by one row.  */
        /*     arrPlaneIn : The component's block-aligned sample plane.       */
        /*     iOffsetOut : Receives where the expanded row starts.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]     : The buffer holding the expanded row, which may be */
        /*                  the PLANE itself when nothing had to be done.  A  */
        /*                  resampler handed spans it cannot take throws.     */
        /*--------------------------------------------------------------------*/

        private static byte[] Jpeg_ResampleOneRow(JPEGRS_clsResamplerState rsIo,
                                                  byte[] arrPlaneIn,
                                                  out int iOffsetOut)
        {
            byte[] arrRow;
            int    iNear;
            int    iFar;
            bool   bSecondHalf;

            /* Past the halfway point of the phase the NEXT source row is the   */
            /* nearer one, so the pair swaps over.                              */
            bSecondHalf = (rsIo.JPEGRS_iYStep >= (rsIo.JPEGRS_iVs >> 1));

            if (bSecondHalf)
            {   /* Nearer the later row. */
                iNear = rsIo.JPEGRS_iLine1;
                iFar  = rsIo.JPEGRS_iLine0;
            }
            else
            {   /* Nearer the earlier row. */
                iNear = rsIo.JPEGRS_iLine0;
                iFar  = rsIo.JPEGRS_iLine1;
            }

            if (rsIo.JPEGRS_iKind == JPEG_RESAMPLE_ROW1)
            {   /* Nothing to do; the plane row IS the output row. */
                arrRow = JPEG_ResampleRow1(rsIo.JPEGRS_arrLineBuffer, rsIo.JPEGRS_iLineBase,
                                           arrPlaneIn, iNear, arrPlaneIn, iFar,
                                           rsIo.JPEGRS_iWidthLores, rsIo.JPEGRS_iHs,
                                           out iOffsetOut);
            }
            else if (rsIo.JPEGRS_iKind == JPEG_RESAMPLE_ROW_V2)
            {   /* Vertical doubling. */
                arrRow = JPEG_ResampleRowV2(rsIo.JPEGRS_arrLineBuffer, rsIo.JPEGRS_iLineBase,
                                            arrPlaneIn, iNear, arrPlaneIn, iFar,
                                            rsIo.JPEGRS_iWidthLores, rsIo.JPEGRS_iHs,
                                            out iOffsetOut);
            }
            else if (rsIo.JPEGRS_iKind == JPEG_RESAMPLE_ROW_H2)
            {   /* Horizontal doubling. */
                arrRow = JPEG_ResampleRowH2(rsIo.JPEGRS_arrLineBuffer, rsIo.JPEGRS_iLineBase,
                                            arrPlaneIn, iNear, arrPlaneIn, iFar,
                                            rsIo.JPEGRS_iWidthLores, rsIo.JPEGRS_iHs,
                                            out iOffsetOut);
            }
            else if (rsIo.JPEGRS_iKind == JPEG_RESAMPLE_ROW_HV2)
            {   /* Both directions -- the 4:2:0 case. */
                arrRow = JPEG_ResampleRowHV2(rsIo.JPEGRS_arrLineBuffer, rsIo.JPEGRS_iLineBase,
                                             arrPlaneIn, iNear, arrPlaneIn, iFar,
                                             rsIo.JPEGRS_iWidthLores, rsIo.JPEGRS_iHs,
                                             out iOffsetOut);
            }
            else
            {   /* Some other legal ratio: nearest neighbour. */
                arrRow = JPEG_ResampleRowGeneric(rsIo.JPEGRS_arrLineBuffer, rsIo.JPEGRS_iLineBase,
                                                 arrPlaneIn, iNear, arrPlaneIn, iFar,
                                                 rsIo.JPEGRS_iWidthLores,
                                                 rsIo.JPEGRS_iHs, out iOffsetOut);
            }

            /* Advance the phase, and the source rows with it when it wraps. */
            rsIo.JPEGRS_iYStep = rsIo.JPEGRS_iYStep + 1;

            if (rsIo.JPEGRS_iYStep >= rsIo.JPEGRS_iVs)
            {   /* This source row is spent; step to the next pair. */
                rsIo.JPEGRS_iYStep = 0;
                rsIo.JPEGRS_iLine0 = rsIo.JPEGRS_iLine1;
                rsIo.JPEGRS_iYPos  = rsIo.JPEGRS_iYPos + 1;

                if (rsIo.JPEGRS_iYPos < rsIo.JPEGRS_iHeightLores)
                {   /* There is another source row, so line1 moves on. At the   */
                    /* bottom edge it does NOT, leaving both pointers on the    */
                    /* last row so the filter blends it with itself.            */
                    rsIo.JPEGRS_iLine1 = rsIo.JPEGRS_iLine1 + rsIo.JPEGRS_iStride;
                }
            }

            /* One row at the image's full width. */
            return(arrRow);
        }

        /*--------------------------------------------------------------------*/
        /* THE COLOR TRANSFORM                                                */
        /*                                                                    */
        /* A color JPEG usually stores LUMA and two CHROMA DIFFERENCES rather */
        /* than red, green and blue -- a raw-RGB file (components named 'R',  */
        /* 'G' and 'B') and the four-component forms are the exceptions this  */
        /* file reads elsewhere -- because the eye is far more sensitive to   */
        /* brightness than to color and that is what makes chroma             */
        /* subsampling nearly free.  Undoing it is the last step of a color   */
        /* decode:                                                            */
        /*                                                                    */
        /*     R = Y                 + 1.40200 * (Cr - 128)                   */
        /*     G = Y - 0.34414 * (Cb - 128) - 0.71414 * (Cr - 128)            */
        /*     B = Y + 1.77200 * (Cb - 128)                                   */
        /*                                                                    */
        /* Transcoded from stbi__YCbCr_to_RGB_row, in fixed point, with the   */
        /* four constants generated by stb's stbi__float2fixed formula, as    */
        /* the IDCT's are -- a mistyped digit here would tint the whole       */
        /* image, which reads as a plausible photograph taken under odd light */
        /* rather than as a bug.  NOT THE IDCT's SCALE: these are scaled by   */
        /* 4096 and then shifted up a further 8, 20 fractional bits           */
        /* (JPEG_YCBCR_FRACTION_BITS), because the conversion works at 20     */
        /* bits while the transform works at 12.                              */
        /*--------------------------------------------------------------------*/

        /*---------------------------------------------------------------------*/
        /* Jpeg_Blinn8x8:                                                      */
        /*                                                                     */
        /* Multiplies two 0..255 values as though they were fractions of one,  */
        /* rounding correctly, without a divide.                               */
        /*                                                                     */
        /* Transcoded from stbi__blinn_8x8, whose comment calls it a fast      */
        /* rounded multiplication and does not explain its name.  The naive    */
        /* form is (x * y) / 255, and the divide is both slow and, as a shift, */
        /* wrong: (x * y) >> 8 divides by 256 and so drifts products           */
        /* slightly toward zero -- 255 times 255 comes out 254 instead of      */
        /* 255, so an un-inked CMYK white would turn very faintly grey.        */
        /* Adding the high byte back in corrects that, and the + 128 rounds    */
        /* instead of truncating.                                              */
        /*                                                                     */
        /* Not a Try function: every input is a byte and every output is a     */
        /* byte, so there is nothing that can fail.                            */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     iX  : One factor, 0 to 255.                                     */
        /*     iY  : The other, 0 to 255.                                      */
        /*                                                                     */
        /* Returns:                                                            */
        /*     byte : The rounded product, 0 to 255.                           */
        /*---------------------------------------------------------------------*/

        private static byte Jpeg_Blinn8x8(int iX, int iY)
        {
            int iProduct;

            /* The product with its rounding half already in it. */
            iProduct = (iX * iY) + 128;

            /* The high byte added back is what makes this a divide by 255   */
            /* rather than by 256.                                           */
            return((byte)((iProduct + (iProduct >> 8)) >> 8));
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_IsRawRgb:                                                     */
        /*                                                                    */
        /* Says whether a three-component frame carries RGB samples directly  */
        /* rather than YCbCr.                                                 */
        /*                                                                    */
        /* TWO INDEPENDENT SIGNALS, EITHER OF WHICH IS ENOUGH, transcoded     */
        /* from stb's is_rgb test.  The first is explicit: the components are */
        /* named 'R', 'G' and 'B' rather than 1, 2 and 3.  The second is      */
        /* circumstantial and is the one worth explaining -- an Adobe APP14   */
        /* saying "transform 0" means no color transform was applied, but     */
        /* ONLY when the file is not also a JFIF: stb resolves a file         */
        /* claiming both in favour of JFIF and YCbCr, and this follows it.    */
        /*                                                                    */
        /* GETTING THIS WRONG IS INVISIBLE TO EVERY GEOMETRY CHECK.  Applying */
        /* the YCbCr transform to RGB data, or failing to apply it to YCbCr   */
        /* data, yields a sharp, correctly sized, entirely plausible picture  */
        /* in the wrong colors -- which only an oracle notices.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     hdrIn : The frame header, already parsed.                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool  : true when the three planes are already R, G and B.     */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_IsRawRgb(JPEGH_clsHeader hdrIn)
        {
            if (hdrIn.JPEGH_iComponentCount != JPEG_RGB_COMPONENT_COUNT)
            {   /* Only a three-component frame can be raw RGB. */
                return(false);
            }

            if (hdrIn.JPEGH_iRgbComponentIds == JPEG_RGB_COMPONENT_COUNT)
            {   /* All three components are named for their color. */
                return(true);
            }

            if (hdrIn.JPEGH_iAdobeTransform == JPEG_ADOBE_TRANSFORM_NONE &&
                !hdrIn.JPEGH_bHasJfif)
            {   /* Adobe says no transform was applied and no JFIF contradicts   */
                /* it.                                                           */
                return(true);
            }

            /* Nothing says otherwise, so the ordinary YCbCr reading stands. */
            return(false);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_YCbCrToRgbRowAt:                                              */
        /*                                                                    */
        /* Converts one row of Y, Cb and Cr samples into RGB, writing three   */
        /* bytes per pixel into a caller's buffer.                            */
        /*                                                                    */
        /* THE ODD-LOOKING MASK ON THE GREEN TERM IS DELIBERATE AND IS COPIED */
        /* FROM THE SOURCE.  stb writes                                       */
        /*                                                                    */
        /*     ((cb * -stbi__float2fixed(0.34414f)) & 0xffff0000)             */
        /*                                                                    */
        /* which throws away the low sixteen bits of that one product.  stb's */
        /* comment calls its form "a reduced-precision calculation" that      */
        /* gives the same results in SIMD and scalar code.  This file has no  */
        /* SIMD path, and the mask is kept so it agrees with stb on every     */
        /* pixel; it is flagged here so the next reader does not take it for  */
        /* a typo.                                                            */
        /*                                                                    */
        /* EACH PLANE GETS ITS OWN OFFSET, and that is not over-generality.   */
        /* After resampling the three rows may sit in three different         */
        /* buffers at three different places: a component that needed no      */
        /* expansion hands back a row of its own PLANE, while one that was    */
        /* upsampled hands back its scratch line buffer.  A single shared     */
        /* base would silently read the wrong bytes for two of the three.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrY        : Buffer holding the luma row.                     */
        /*     iYBase      : Where that row starts.                           */
        /*     arrCb       : Buffer holding the blue-difference row.          */
        /*     iCbBase     : Where that row starts.                           */
        /*     arrCr       : Buffer holding the red-difference row.           */
        /*     iCrBase     : Where that row starts.                           */
        /*     arrOutIo    : Destination, three bytes per pixel.              */
        /*     iOutBase    : Index of the row's first output byte.            */
        /*     iCount      : How many pixels to convert.  This is the IMAGE's */
        /*                   width, which is how the surplus the expansion    */
        /*                   produced gets cropped away here rather than in   */
        /*                   a separate pass.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void        : iCount * 3 bytes are written.                    */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_YCbCrToRgbRowAt(byte[] arrY, int iYBase,
                                                 byte[] arrCb, int iCbBase,
                                                 byte[] arrCr, int iCrBase,
                                                 byte[] arrOutIo, int iOutBase,
                                                 int iCount)
        {
            int iYFixed;
            int iCb;
            int iCr;
            int iRed;
            int iGreen;
            int iBlue;
            int i;

            for (i = 0; i < iCount; i++)
            {   /* One pixel per iteration. */

                /* The half added here is the rounding bit for the shift at   */
                /* the end, folded in once rather than three times.           */
                iYFixed = ((int)arrY[iYBase + i] << JPEG_YCBCR_FRACTION_BITS) +
                          (1 << (JPEG_YCBCR_FRACTION_BITS - 1));

                /* The chroma differences, centred back on zero. */
                iCb = (int)arrCb[iCbBase + i] - JPEG_CHROMA_CENTRE;
                iCr = (int)arrCr[iCrBase + i] - JPEG_CHROMA_CENTRE;

                /* The transform in fixed point; the mask is the header's. */
                iRed   = iYFixed + (iCr * JPEG_YCBCR_C_1_40200);
                iGreen = iYFixed + (iCr * -JPEG_YCBCR_C_0_71414) +
                         ((iCb * -JPEG_YCBCR_C_0_34414) & ~0xFFFF);
                iBlue  = iYFixed + (iCb * JPEG_YCBCR_C_1_77200);

                /* Back to whole samples, clamped as the transform can overshoot. */
                arrOutIo[iOutBase + (i * 3)]     =
                    Jpeg_Clamp(iRed >> JPEG_YCBCR_FRACTION_BITS);
                arrOutIo[iOutBase + (i * 3) + 1] =
                    Jpeg_Clamp(iGreen >> JPEG_YCBCR_FRACTION_BITS);
                arrOutIo[iOutBase + (i * 3) + 2] =
                    Jpeg_Clamp(iBlue >> JPEG_YCBCR_FRACTION_BITS);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_CopyRgbRowAt:                                                 */
        /*                                                                    */
        /* Interleaves three already-RGB planes into the output row, applying */
        /* no color transform at all.                                         */
        /*                                                                    */
        /* THE WHOLE POINT IS THAT IT DOES NOTHING CLEVER.  A raw-RGB JPEG's  */
        /* three planes already hold red, green and blue, so the only work is */
        /* interleaving them and cropping to the image width.  Running the    */
        /* YCbCr transform over them instead is the failure this exists to    */
        /* prevent, and it produces a plausible picture in wrong colors.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrR      : Expanded red plane row.                            */
        /*     iRBase    : Offset of the red row's first sample.              */
        /*     arrG      : Expanded green plane row.                          */
        /*     iGBase    : Offset of the green row's first sample.            */
        /*     arrB      : Expanded blue plane row.                           */
        /*     iBBase    : Offset of the blue row's first sample.             */
        /*     arrOutIo  : Interleaved destination.                           */
        /*     iOutBase  : Offset of this row within it.                      */
        /*     iWidth    : Pixels to write, the IMAGE's width, which crops.   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void      : iWidth pixels are written.                         */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_CopyRgbRowAt(byte[] arrR, int iRBase,
                                              byte[] arrG, int iGBase,
                                              byte[] arrB, int iBBase,
                                              byte[] arrOutIo, int iOutBase,
                                              int iWidth)
        {
            int i;

            for (i = 0; i < iWidth; i++)
            {   /* One pixel per iteration. */
                arrOutIo[iOutBase + (i * 3)]     = arrR[iRBase + i];
                arrOutIo[iOutBase + (i * 3) + 1] = arrG[iGBase + i];
                arrOutIo[iOutBase + (i * 3) + 2] = arrB[iBBase + i];
            }
        }

        /*----------------------------------------------------------------------*/
        /* Jpeg_CmykToRgbRowAt:                                                 */
        /*                                                                      */
        /* Converts a row of four-component CMYK samples to RGB.                */
        /*                                                                      */
        /* THE CHANNELS ARE TAKEN AS INVERTED, as stb takes them, and that is   */
        /* why this looks like a multiply rather than the subtraction the       */
        /* CMYK model describes: 255 for "no ink" and 0 for "full ink", so      */
        /* the stored value is already (255 - ink) -- which IS the light that   */
        /* survives that channel.  Red is therefore the surviving cyan light    */
        /* scaled by the surviving black, and so on, which is exactly one Blinn */
        /* multiply per channel.  Writing the textbook 255-(c+k) form instead   */
        /* treats these inverted samples as ink amounts and can produce badly   */
        /* wrong colors.                                                        */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     arrC      : Expanded cyan plane row.                             */
        /*     iCBase    : Offset of the cyan row's first sample.               */
        /*     arrM      : Expanded magenta plane row.                          */
        /*     iMBase    : Offset of the magenta row's first sample.            */
        /*     arrY      : Expanded yellow plane row.                           */
        /*     iYBase    : Offset of the yellow row's first sample.             */
        /*     arrK      : Expanded black plane row.                            */
        /*     iKBase    : Offset of the black row's first sample.              */
        /*     arrOutIo  : Interleaved RGB destination.                         */
        /*     iOutBase  : Offset of this row within it.                        */
        /*     iWidth    : Pixels to write, which crops.                        */
        /*                                                                      */
        /* Returns:                                                             */
        /*     void      : iWidth RGB pixels are written.                       */
        /*----------------------------------------------------------------------*/

        private static void Jpeg_CmykToRgbRowAt(byte[] arrC, int iCBase,
                                                byte[] arrM, int iMBase,
                                                byte[] arrY, int iYBase,
                                                byte[] arrK, int iKBase,
                                                byte[] arrOutIo, int iOutBase,
                                                int iWidth)
        {
            int iBlack;
            int i;

            for (i = 0; i < iWidth; i++)
            {   /* One pixel per iteration. */

                /* The black sample, which scales all three channels. */
                iBlack = arrK[iKBase + i];

                /* One Blinn multiply per channel; there is no fourth output. */
                arrOutIo[iOutBase + (i * 3)]     =
                    Jpeg_Blinn8x8(arrC[iCBase + i], iBlack);
                arrOutIo[iOutBase + (i * 3) + 1] =
                    Jpeg_Blinn8x8(arrM[iMBase + i], iBlack);
                arrOutIo[iOutBase + (i * 3) + 2] =
                    Jpeg_Blinn8x8(arrY[iYBase + i], iBlack);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_YcckToRgbRowAt:                                               */
        /*                                                                    */
        /* Converts a row of four-component YCCK samples to RGB.              */
        /*                                                                    */
        /* YCCK IS CMYK WITH ITS FIRST THREE CHANNELS PUT THROUGH THE YCbCr   */
        /* TRANSFORM, so undoing it is two steps in order: run the ordinary   */
        /* YCbCr-to-RGB conversion to recover the CMY channels, then invert   */
        /* each and apply the black exactly as the CMYK path does.  The       */
        /* inversion is what distinguishes it -- the YCbCr step hands back    */
        /* ink amounts where the CMYK path expects surviving light.           */
        /*                                                                    */
        /* IT WRITES THE OUTPUT TWICE ON PURPOSE, transcoding stb's           */
        /* shape rather than fusing the two steps.  The first pass leaves     */
        /* intermediate values in the destination and the second corrects     */
        /* them in place, which keeps the shared YCbCr conversion a single    */
        /* function used by both color paths instead of a second copy that    */
        /* could drift from the first.                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrY      : Expanded luma plane row.                           */
        /*     iYBase    : Offset of the luma row's first sample.             */
        /*     arrCb     : Expanded blue-difference (Cb) plane row.           */
        /*     iCbBase   : Offset of the blue-difference row's first sample.  */
        /*     arrCr     : Expanded red-difference (Cr) plane row.            */
        /*     iCrBase   : Offset of the red-difference row's first sample.   */
        /*     arrK      : Expanded black plane row.                          */
        /*     iKBase    : Offset of the black row's first sample.            */
        /*     arrOutIo  : Interleaved RGB destination.                       */
        /*     iOutBase  : Offset of this row within it.                      */
        /*     iWidth    : Pixels to write, which crops.                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void      : iWidth RGB pixels are written.                     */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_YcckToRgbRowAt(byte[] arrY, int iYBase,
                                                byte[] arrCb, int iCbBase,
                                                byte[] arrCr, int iCrBase,
                                                byte[] arrK, int iKBase,
                                                byte[] arrOutIo, int iOutBase,
                                                int iWidth)
        {
            int iBlack;
            int i;

            /* Step one: recover the CMY channels through the shared   */
            /* transform, leaving them in the destination.             */
            Jpeg_YCbCrToRgbRowAt(arrY, iYBase, arrCb, iCbBase, arrCr, iCrBase,
                                 arrOutIo, iOutBase, iWidth);

            for (i = 0; i < iWidth; i++)
            {   /* Step two, one pixel per iteration: invert, apply the black. */

                /* The black sample, which scales all three channels. */
                iBlack = arrK[iKBase + i];

                /* Each channel inverted in place, then scaled by the black. */
                arrOutIo[iOutBase + (i * 3)]     =
                    Jpeg_Blinn8x8(255 - arrOutIo[iOutBase + (i * 3)], iBlack);
                arrOutIo[iOutBase + (i * 3) + 1] =
                    Jpeg_Blinn8x8(255 - arrOutIo[iOutBase + (i * 3) + 1], iBlack);
                arrOutIo[iOutBase + (i * 3) + 2] =
                    Jpeg_Blinn8x8(255 - arrOutIo[iOutBase + (i * 3) + 2], iBlack);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_BuildComponentPlaneFromStore:                                 */
        /*                                                                    */
        /* Runs the inverse transform over every DECODED block of one         */
        /* component's coefficient store and assembles them into its          */
        /* block-aligned sample plane -- a run of the caller's plane buffer   */
        /* starting at a base -- each block transformed where it lies.        */
        /*                                                                    */
        /* THE PLANE IS BLOCK-ALIGNED AND THE IMAGE IS NOT, which is the      */
        /* whole reason this is a separate step.  A block is eight samples    */
        /* square whatever the image's size, and an interleaved scan is       */
        /* decoded in whole MCUs, so the plane can overhang the image on two  */
        /* sides.  Building it oversized and cropping later means the         */
        /* transform never has to bounds-check its 64 writes.                 */
        /*                                                                    */
        /* A BLOCK WHOSE DECODED BYTE IS 0 WAS NEVER CODED and is skipped,    */
        /* leaving its rectangle as the caller cleared it (0) -- zero         */
        /* samples, not mid-grey, because no level shift has been applied     */
        /* (an all-zero coefficient block would transform to mid-grey, which  */
        /* is not what an uncoded block means).  In grayscale that is black;  */
        /* a missing color component does not necessarily give black RGB      */
        /* pixels.  That case arises only when a scan ended early; a          */
        /* component no scan carried at all is refused by the decode.         */
        /*                                                                    */
        /* Nothing is checked here: a short plane array throws as the         */
        /* transform runs off it.                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     storeIn      : The component's store, its grid and decoded     */
        /*                    bytes set by the scan that supplied it.         */
        /*     arrPlanesOut : The array holding the plane.                    */
        /*     iPlaneBase   : Index in arrPlanesOut of the plane's first      */
        /*                    sample; the plane is (iBlocksX x 8) x           */
        /*                    (iBlocksY x 8) samples from there.              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void         : every decoded block's samples are written.      */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_BuildComponentPlaneFromStore(JPEGCS_clsCoefficientStore storeIn,
                                                              byte[] arrPlanesOut, int iPlaneBase)
        {
            int iPlaneWidth;
            int iSlot;
            int x;
            int y;

            /* A plane row holds eight samples per block across. */
            iPlaneWidth = storeIn.JPEGCS_iBlocksX * 8;

            for (y = 0; y < storeIn.JPEGCS_iBlocksY; y++)
            {   /* One row of blocks per iteration. */
                for (x = 0; x < storeIn.JPEGCS_iBlocksX; x++)
                {   /* One block per iteration: its slot in the grid. */
                    iSlot = (y * storeIn.JPEGCS_iBlocksX) + x;

                    if (storeIn.JPEGCS_arrDecoded[storeIn.JPEGCS_iDecodedBase + iSlot] == 0)
                    {   /* Never decoded: its rectangle stays 0. */
                        continue;
                    }

                    /* Transformed where it lies, written at its top-left. */
                    Jpeg_IdctBlockAt(storeIn.JPEGCS_arrCoefficients,
                                     storeIn.JPEGCS_iCoefficientsBase + (iSlot * JPEG_BLOCK_SAMPLES),
                                     arrPlanesOut,
                                     iPlaneBase + (y * 8 * iPlaneWidth) + (x * 8), iPlaneWidth);
                }
            }
        }

        /*---------------------------------------------------------------------*/
        /* JPEG_TryMeasureDecode:                                              */
        /*                                                                     */
        /* The decode's buffer form, first half: from the frame header alone,  */
        /* the picture's                                                       */
        /* shape and the size of every working buffer JPEG_TryDecodeInto       */
        /* takes, so a caller can make them once and reuse them.               */
        /*                                                                     */
        /* THE SIZES ARE THE MCU-ALIGNED ROOM, summed over the components in   */
        /* frame order: every component's store holds its MCU-aligned blocks   */
        /* (the larger of the two grids a scan can give it), 64 coefficients   */
        /* and one decoded byte a block; its plane needs at most a byte per    */
        /* coefficient; and each component's expanded row needs the image's    */
        /* width plus the resamplers' slack.  The Into lays its runs out in    */
        /* exactly this order, so these totals are what it checks.             */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrData          : The file's bytes (null throws).              */
        /*     iOffset          : Index of the JPEG's first byte.              */
        /*     iLength          : How many bytes the JPEG occupies.            */
        /*     iWidthOut        : Receives the picture's width.                */
        /*     iHeightOut       : Receives its height.                         */
        /*     iChannelsOut     : Receives 1 (grayscale) or 3 (color).         */
        /*     iCoefficientsOut : Receives the coefficient buffer's shorts.    */
        /*     iDecodedOut      : Receives the decoded buffer's bytes.         */
        /*     iPlaneBytesOut   : Receives the plane buffer's bytes.           */
        /*     iLineBytesOut    : Receives the line buffer's bytes.            */
        /*     sReason          : Receives the cause when the return is false. */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool : true when the frame header was read and every size       */
        /*            fits an array; false otherwise, every output then 0.     */
        /*---------------------------------------------------------------------*/

        public static bool JPEG_TryMeasureDecode(byte[] arrData, int iOffset, int iLength,
                                                 out int iWidthOut, out int iHeightOut,
                                                 out int iChannelsOut, out int iCoefficientsOut,
                                                 out int iDecodedOut, out int iPlaneBytesOut,
                                                 out int iLineBytesOut, out string sReason)
        {
            JPEGH_clsHeader          hdrFrame;
            JPEGC_clsComponent       cmpUse;
            JPEGHT_clsHuffmanTable[] arrHuff;
            BYTER_clsReader          brIn;
            int[][]                  arrQuant;
            long                     lBlocks;
            long                     lCoefficients;
            long                     lDecoded;
            long                     lLines;
            int                      i;

            /* Fail closed: nothing measured unless the walk below finishes. */
            iWidthOut        = 0;
            iHeightOut       = 0;
            iChannelsOut     = 0;
            iCoefficientsOut = 0;
            iDecodedOut      = 0;
            iPlaneBytesOut   = 0;
            iLineBytesOut    = 0;
            sReason          = "";

            if (arrData == null)
            {   /* A null buffer is a caller bug: it throws, as the decode does. */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength,
                                                               out sReason))
            {   /* An offset or length that does not describe a real window. */
                return(false);
            }

            /* The frame header, by the decode's own walk, its tables in small   */
            /* per-call slots (a DHT met on the way is still checked).           */
            arrQuant = new int[JPEG_MAX_HUFF_TABLES][];
            arrHuff  = new JPEGHT_clsHuffmanTable[JPEG_MAX_HUFF_TABLES * 2];
            brIn     = new BYTER_clsReader(arrData, iOffset, iLength);

            if (!JPEG_TryWalkToFrameHeader(brIn, arrQuant, arrHuff, out hdrFrame, out sReason))
            {   /* Not a JPEG, or a frame header that contradicts itself. */
                return(false);
            }

            if (hdrFrame.JPEGH_iComponentCount != 1 &&
                hdrFrame.JPEGH_iComponentCount != JPEG_CMYK_COMPONENT_COUNT &&
                hdrFrame.JPEGH_iComponentCount != 3)
            {   /* A guard only, in the decode's words: Jpeg_TryParseSof has   */
                /* refused every other count already.                          */
                sReason = "JPEG: this file has " +
                          hdrFrame.JPEGH_iComponentCount.ToString() +
                          " components; only 1 (grayscale), 3 (color) and 4 " +
                          "(CMYK or YCCK) describe an image";
                return(false);
            }

            /* Every component's MCU-aligned blocks, in long arithmetic: the   */
            /* frame's sixteen-bit sides can pass an int's range.              */
            lCoefficients = 0;
            lDecoded      = 0;

            for (i = 0; i < hdrFrame.JPEGH_iComponentCount; i++)
            {   /* One component per iteration: its room. */
                cmpUse        = hdrFrame.JPEGH_arrComponents[i];
                lBlocks       = (long)(hdrFrame.JPEGH_iMcuCountX * cmpUse.JPEGC_iHorizontalFactor) *
                                (long)(hdrFrame.JPEGH_iMcuCountY * cmpUse.JPEGC_iVerticalFactor);
                lCoefficients = lCoefficients + (lBlocks * JPEG_BLOCK_SAMPLES);
                lDecoded      = lDecoded + lBlocks;
            }

            /* One expanded row per component, the image's width plus slack. */
            lLines = (long)hdrFrame.JPEGH_iComponentCount *
                     (long)(hdrFrame.JPEGH_iWidth + JPEG_LINE_BUFFER_SLACK);

            if (lCoefficients > (long)int.MaxValue)
            {   /* The stores, or the planes of the same sample count, would   */
                /* pass int.MaxValue, more than an array can hold.             */
                sReason = "JPEG: a frame of " + hdrFrame.JPEGH_iWidth.ToString() + "x" +
                          hdrFrame.JPEGH_iHeight.ToString() + " needs " + lCoefficients.ToString() +
                          " coefficients, which exceeds the maximum array length";
                return(false);
            }

            /* The shape and the four sizes. */
            iWidthOut        = hdrFrame.JPEGH_iWidth;
            iHeightOut       = hdrFrame.JPEGH_iHeight;
            iCoefficientsOut = (int)lCoefficients;
            iDecodedOut      = (int)lDecoded;
            iPlaneBytesOut   = (int)lCoefficients;
            iLineBytesOut    = (int)lLines;

            if (hdrFrame.JPEGH_iComponentCount == 1)
            {   /* Grayscale: one channel out. */
                iChannelsOut = 1;
            }
            else
            {   /* Color, CMYK and YCCK alike: three. */
                iChannelsOut = 3;
            }

            /* Every size set. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryDecodeInto:                                                */
        /*                                                                    */
        /* The decode's buffer form, second half: decodes a JPEG into the     */
        /* caller's picture,                                                  */
        /* every image-sized working buffer the caller's, as                  */
        /* JPEG_TryMeasureDecode sizes them.  Everything JPEG_TryDecode's     */
        /* header says of what is decoded, refused or tolerated holds here.   */
        /*                                                                    */
        /* THE CALLER's BUFFERS ARE LAID OUT IN FRAME ORDER: component i's    */
        /* coefficients, decoded bytes and plane are runs of the three arrays */
        /* after component i-1's MCU-aligned room, and its expanded row the   */
        /* i-th run of width-plus-slack bytes of arrLines.  Each buffer may   */
        /* be longer than measured (a reused one); only the measured runs     */
        /* are touched, and the picture's samples beyond its geometry are     */
        /* left as they are.  The quantisation and Huffman tables, the        */
        /* headers and the resampler records are small and made per call.     */
        /*                                                                    */
        /* The tables are a JPEGTS object, and a null argument throws.        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData         : The file's bytes (null throws).              */
        /*     iOffset         : Index of the JPEG's first byte.              */
        /*     iLength         : How many bytes the JPEG occupies.            */
        /*     imgIo           : The picture to fill (null throws): exactly   */
        /*                       the measured width, height and channels at   */
        /*                       8 bits, its array at least that long.        */
        /*     arrCoefficients : At least the measured coefficients.          */
        /*     arrDecoded      : At least the measured decoded bytes.         */
        /*     arrPlanes       : At least the measured plane bytes.           */
        /*     arrLines        : At least the measured line bytes.            */
        /*     tblsIo          : A tables object (JPEGTS_Create) the file's   */
        /*                       DQT and DHT tables are built into, reused    */
        /*                       call after call; null for this thread's own. */
        /*     sReason         : Receives the cause when the return is false. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the picture was filled; false when the file   */
        /*            is refused or a buffer is the wrong shape or too short. */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryDecodeInto(byte[] arrData, int iOffset, int iLength,
                                              IMG_clsBuffer imgIo, short[] arrCoefficients,
                                              byte[] arrDecoded, byte[] arrPlanes, byte[] arrLines,
                                              JPEGTS_clsTableStore tblsIo, out string sReason)
        {
            JPEGTS_clsTableStore         tblsUse;
            JPEGH_clsHeader              hdrFrame;
            JPEGS_clsScanHeader          schScan;
            JPEGC_clsComponent           cmpUse;
            JPEGHT_clsHuffmanTable[]     arrHuff;
            JPEGCS_clsCoefficientStore[] arrStores;
            JPEGRS_clsResamplerState[]   arrResamplers;
            JPEGRS_clsResamplerState     rsNew;
            BYTER_clsReader              brIn;
            bool                         bRawRgb;
            byte[][]                     arrRows;
            int[][]                      arrQuant;
            int[]                        arrRowOffsets;
            int[]                        arrPlaneBases;
            long                         lBlocks;
            long                         lCoefficientsNeed;
            long                         lDecodedNeed;
            long                         lLinesNeed;
            int                          iChannels;
            int                          iLineRun;
            int                          iMarker;
            int                          iSourceIndex;
            int                          iTargetIndex;
            int                          x;
            int                          y;
            int                          i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (arrData == null || imgIo == null || arrCoefficients == null || arrDecoded == null ||
                arrPlanes == null || arrLines == null)
            {   /* A null argument is a caller bug and throws; the first one   */
                /* missing is named.                                           */
                if (arrData == null)
                {   /* The file. */
                    throw new ArgumentNullException("arrData");
                }

                if (imgIo == null)
                {   /* The picture. */
                    throw new ArgumentNullException("imgIo");
                }

                if (arrCoefficients == null)
                {   /* The coefficients. */
                    throw new ArgumentNullException("arrCoefficients");
                }

                if (arrDecoded == null)
                {   /* The decoded bytes. */
                    throw new ArgumentNullException("arrDecoded");
                }

                if (arrPlanes == null)
                {   /* The planes. */
                    throw new ArgumentNullException("arrPlanes");
                }

                /* Only the line buffer is left. */
                throw new ArgumentNullException("arrLines");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength,
                                                               out sReason))
            {   /* An offset or length that does not describe a real window. */
                return(false);
            }

            /* The tables object: the caller's, or this thread's own, made   */
            /* once, so a decode builds its tables into storage it reuses.   */
            if (tblsIo != null)
            {   /* The caller's. */
                tblsUse = tblsIo;
            }
            else
            {   /* This thread's, made at its first decode. */
                if (Jpeg_tsDecodeTables == null)
                {   /* The first: every row and record made now. */
                    Jpeg_tsDecodeTables = JPEGTS_clsTableStore.JPEGTS_Create();
                }

                /* Reused from then on. */
                tblsUse = Jpeg_tsDecodeTables;
            }

            /* Four DQT slots and eight Huffman slots, DC then AC, filled by    */
            /* the walks below, as the decode's are -- into the object's rows   */
            /* and records as the segments define them.                         */
            arrQuant = new int[JPEG_MAX_HUFF_TABLES][];
            arrHuff  = new JPEGHT_clsHuffmanTable[JPEG_MAX_HUFF_TABLES * 2];
            brIn     = new BYTER_clsReader(arrData, iOffset, iLength);

            if (!Jpeg_TryWalkToFrameHeaderWith(brIn, arrQuant, arrHuff, tblsUse, out hdrFrame,
                                               out sReason))
            {   /* Not a JPEG, or a frame header that contradicts itself. */
                return(false);
            }

            if (hdrFrame.JPEGH_iComponentCount != 1 &&
                hdrFrame.JPEGH_iComponentCount != JPEG_CMYK_COMPONENT_COUNT &&
                hdrFrame.JPEGH_iComponentCount != 3)
            {   /* A guard only, in the decode's words: Jpeg_TryParseSof has   */
                /* refused every other count already.                          */
                sReason = "JPEG: this file has " +
                          hdrFrame.JPEGH_iComponentCount.ToString() +
                          " components; only 1 (grayscale), 3 (color) and 4 " +
                          "(CMYK or YCCK) describe an image";
                return(false);
            }

            /* THE PICTURE's SHAPE IS EXACT: the frame's width and height,      */
            /* one channel for grayscale and three otherwise, eight bits; its   */
            /* array is checked by the buffer type's own validation.            */
            if (hdrFrame.JPEGH_iComponentCount == 1)
            {   /* Grayscale. */
                iChannels = 1;
            }
            else
            {   /* Color, CMYK and YCCK alike. */
                iChannels = 3;
            }

            if (imgIo.IMG_iWidth != hdrFrame.JPEGH_iWidth || imgIo.IMG_iHeight != hdrFrame.JPEGH_iHeight ||
                imgIo.IMG_iChannels != iChannels || imgIo.IMG_iBitsPerSample != 8)
            {   /* The wrong picture for this file: refused, naming both shapes. */
                sReason = "JPEG: the output picture is " + imgIo.IMG_iWidth.ToString() + "x" +
                          imgIo.IMG_iHeight.ToString() + ", " + imgIo.IMG_iChannels.ToString() +
                          " channels, " + imgIo.IMG_iBitsPerSample.ToString() + "-bit; the file needs " +
                          hdrFrame.JPEGH_iWidth.ToString() + "x" + hdrFrame.JPEGH_iHeight.ToString() +
                          ", " + iChannels.ToString() + " channels, 8-bit";
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgIo, out sReason))
            {   /* The right shape, but an array too short for it. */
                return(false);
            }

            /* THE RUNS, in frame order, exactly as JPEG_TryMeasureDecode sums   */
            /* them; each store lent its runs of the caller's two arrays, each   */
            /* plane its run's base.                                             */
            arrStores         = new JPEGCS_clsCoefficientStore[hdrFrame.JPEGH_iComponentCount];
            arrPlaneBases     = new int[hdrFrame.JPEGH_iComponentCount];
            lCoefficientsNeed = 0;
            lDecodedNeed      = 0;

            for (i = 0; i < hdrFrame.JPEGH_iComponentCount; i++)
            {   /* One component per iteration: its MCU-aligned room. */
                cmpUse  = hdrFrame.JPEGH_arrComponents[i];
                lBlocks = (long)(hdrFrame.JPEGH_iMcuCountX * cmpUse.JPEGC_iHorizontalFactor) *
                          (long)(hdrFrame.JPEGH_iMcuCountY * cmpUse.JPEGC_iVerticalFactor);

                /* The store over the next runs; filled in only once every   */
                /* run is known to fit (the sums are checked below first).   */
                arrStores[i]                            = new JPEGCS_clsCoefficientStore();
                arrStores[i].JPEGCS_arrCoefficients     = arrCoefficients;
                arrStores[i].JPEGCS_iCoefficientsBase   = (int)Math.Min(lCoefficientsNeed, (long)int.MaxValue);
                arrStores[i].JPEGCS_iCoefficientsLength = (int)Math.Min(lBlocks * JPEG_BLOCK_SAMPLES, (long)int.MaxValue);
                arrStores[i].JPEGCS_arrDecoded          = arrDecoded;
                arrStores[i].JPEGCS_iDecodedBase        = (int)Math.Min(lDecodedNeed, (long)int.MaxValue);
                arrStores[i].JPEGCS_iDecodedLength      = (int)Math.Min(lBlocks, (long)int.MaxValue);

                /* The plane's run starts where its coefficients' does. */
                arrPlaneBases[i] = arrStores[i].JPEGCS_iCoefficientsBase;

                /* Past this component's room. */
                lCoefficientsNeed = lCoefficientsNeed + (lBlocks * JPEG_BLOCK_SAMPLES);
                lDecodedNeed      = lDecodedNeed + lBlocks;
            }

            /* One expanded row per component. */
            iLineRun   = hdrFrame.JPEGH_iWidth + JPEG_LINE_BUFFER_SLACK;
            lLinesNeed = (long)hdrFrame.JPEGH_iComponentCount * (long)iLineRun;

            if (lCoefficientsNeed > (long)arrCoefficients.Length || lDecodedNeed > (long)arrDecoded.Length ||
                lCoefficientsNeed > (long)arrPlanes.Length || lLinesNeed > (long)arrLines.Length)
            {   /* A buffer shorter than the frame needs: refused, naming the four counts. */
                sReason = "JPEG: the working buffers need " + lCoefficientsNeed.ToString() +
                          " coefficients, " + lDecodedNeed.ToString() + " decoded bytes, " +
                          lCoefficientsNeed.ToString() + " plane bytes and " + lLinesNeed.ToString() +
                          " row bytes";
                return(false);
            }

            if (!Jpeg_TryWalkToScanWith(brIn, hdrFrame, arrQuant, arrHuff, tblsUse, out schScan,
                                        out sReason))
            {   /* No usable scan header. */
                return(false);
            }

            if (hdrFrame.JPEGH_bProgressive)
            {   /* PROGRESSIVE: every scan refines the stores, dequantised at   */
                /* the end.                                                     */
                if (!JPEG_TryDecodeProgressiveFrameInto(brIn, hdrFrame, schScan, arrQuant, arrHuff,
                                                        tblsUse, arrStores, out sReason))
                {   /* The scans were refused. */
                    return(false);
                }
            }
            else
            {   /* BASELINE: the first scan, then any later ones a component   */
                /* still needs, each block dequantised as it is decoded.       */
                if (!JPEG_TryDecodeScanBlocksInto(brIn, hdrFrame, schScan, arrQuant, arrHuff,
                                                  arrStores, out iMarker, out sReason))
                {   /* The entropy-coded data was refused. */
                    return(false);
                }

                if (!JPEG_TryReadLaterScansInto(brIn, hdrFrame, arrQuant, arrHuff, tblsUse, iMarker,
                                                arrStores, out sReason))
                {   /* A later scan, or a segment between scans, was refused. */
                    return(false);
                }
            }

            for (i = 0; i < hdrFrame.JPEGH_iComponentCount; i++)
            {   /* One component per iteration: its plane. */
                if (!arrStores[i].JPEGCS_bHave)
                {   /* A component no scan of the file carried. */
                    sReason = "JPEG: component " + i.ToString() + " was never coded by any scan";
                    return(false);
                }

                /* Cleared first: a block no scan decoded leaves its       */
                /* rectangle at zero, and the caller's run may hold an     */
                /* earlier picture; then every decoded block transformed   */
                /* into it.                                                */
                Array.Clear(arrPlanes, arrPlaneBases[i],
                            (arrStores[i].JPEGCS_iBlocksX * 8) * (arrStores[i].JPEGCS_iBlocksY * 8));
                Jpeg_BuildComponentPlaneFromStore(arrStores[i], arrPlanes, arrPlaneBases[i]);
            }

            /* ONE RESAMPLER WALK PER COMPONENT, as the decode sets them up:   */
            /* the plane read from its run's base (the line offsets start      */
            /* there), the expanded row written into its run of arrLines.      */
            arrResamplers = new JPEGRS_clsResamplerState[hdrFrame.JPEGH_iComponentCount];

            for (i = 0; i < hdrFrame.JPEGH_iComponentCount; i++)
            {   /* One component per iteration. */
                cmpUse = hdrFrame.JPEGH_arrComponents[i];
                rsNew  = new JPEGRS_clsResamplerState();

                /* The expansion factors, the component's own size rounded up,   */
                /* the plane's row width and the filter for the ratios.          */
                rsNew.JPEGRS_iHs          = hdrFrame.JPEGH_iMaxHorizontalFactor / cmpUse.JPEGC_iHorizontalFactor;
                rsNew.JPEGRS_iVs          = hdrFrame.JPEGH_iMaxVerticalFactor / cmpUse.JPEGC_iVerticalFactor;
                rsNew.JPEGRS_iWidthLores  = (hdrFrame.JPEGH_iWidth + rsNew.JPEGRS_iHs - 1) / rsNew.JPEGRS_iHs;
                rsNew.JPEGRS_iHeightLores = (hdrFrame.JPEGH_iHeight + rsNew.JPEGRS_iVs - 1) / rsNew.JPEGRS_iVs;
                rsNew.JPEGRS_iStride      = arrStores[i].JPEGCS_iBlocksX * 8;
                rsNew.JPEGRS_iKind        = Jpeg_ResamplerKindFor(rsNew.JPEGRS_iHs, rsNew.JPEGRS_iVs);

                /* The phase starts halfway (see JPEGRS_clsResamplerState); the   */
                /* two straddling rows start at the plane's base.                 */
                rsNew.JPEGRS_iYStep = rsNew.JPEGRS_iVs >> 1;
                rsNew.JPEGRS_iYPos  = 0;
                rsNew.JPEGRS_iLine0 = arrPlaneBases[i];
                rsNew.JPEGRS_iLine1 = arrPlaneBases[i];

                /* The expanded row: this component's run of the line buffer. */
                rsNew.JPEGRS_arrLineBuffer = arrLines;
                rsNew.JPEGRS_iLineBase     = i * iLineRun;

                /* This component's walk is ready. */
                arrResamplers[i] = rsNew;
            }

            /* Settled once, before the row loop: it depends only on the   */
            /* frame header.                                               */
            bRawRgb = Jpeg_IsRawRgb(hdrFrame);

            /* One current row and its offset per component, reused per row. */
            arrRows       = new byte[hdrFrame.JPEGH_iComponentCount][];
            arrRowOffsets = new int[hdrFrame.JPEGH_iComponentCount];

            for (y = 0; y < hdrFrame.JPEGH_iHeight; y++)
            {   /* One OUTPUT row per iteration. */
                for (i = 0; i < hdrFrame.JPEGH_iComponentCount; i++)
                {   /* Expand each component's contribution to this row. */
                    arrRows[i] = Jpeg_ResampleOneRow(arrResamplers[i], arrPlanes, out arrRowOffsets[i]);
                }

                if (hdrFrame.JPEGH_iComponentCount == 1)
                {   /* Grayscale: the expanded row, cropped to the width. */
                    iSourceIndex = arrRowOffsets[0];
                    iTargetIndex = y * hdrFrame.JPEGH_iWidth;

                    for (x = 0; x < hdrFrame.JPEGH_iWidth; x++)
                    {   /* One sample per iteration. */
                        imgIo.IMG_arrSamples8[iTargetIndex + x] = arrRows[0][iSourceIndex + x];
                    }
                }
                else if (hdrFrame.JPEGH_iComponentCount == JPEG_CMYK_COMPONENT_COUNT)
                {   /* Four components: CMYK or YCCK by the Adobe transform, as   */
                    /* the decode tells them apart.                               */
                    if (hdrFrame.JPEGH_iAdobeTransform == JPEG_ADOBE_TRANSFORM_YCCK)
                    {   /* YCCK: undo the YCbCr step, then the ink. */
                        Jpeg_YcckToRgbRowAt(arrRows[0], arrRowOffsets[0], arrRows[1], arrRowOffsets[1],
                                            arrRows[2], arrRowOffsets[2], arrRows[3], arrRowOffsets[3],
                                            imgIo.IMG_arrSamples8, y * hdrFrame.JPEGH_iWidth * 3,
                                            hdrFrame.JPEGH_iWidth);
                    }
                    else
                    {   /* CMYK: transform 0, an absent APP14, any other code. */
                        Jpeg_CmykToRgbRowAt(arrRows[0], arrRowOffsets[0], arrRows[1], arrRowOffsets[1],
                                            arrRows[2], arrRowOffsets[2], arrRows[3], arrRowOffsets[3],
                                            imgIo.IMG_arrSamples8, y * hdrFrame.JPEGH_iWidth * 3,
                                            hdrFrame.JPEGH_iWidth);
                    }
                }
                else if (bRawRgb)
                {   /* Three components already RGB: interleave and crop. */
                    Jpeg_CopyRgbRowAt(arrRows[0], arrRowOffsets[0], arrRows[1], arrRowOffsets[1],
                                      arrRows[2], arrRowOffsets[2], imgIo.IMG_arrSamples8,
                                      y * hdrFrame.JPEGH_iWidth * 3, hdrFrame.JPEGH_iWidth);
                }
                else
                {   /* YCbCr: converted to RGB and cropped in one pass. */
                    Jpeg_YCbCrToRgbRowAt(arrRows[0], arrRowOffsets[0], arrRows[1], arrRowOffsets[1],
                                         arrRows[2], arrRowOffsets[2], imgIo.IMG_arrSamples8,
                                         y * hdrFrame.JPEGH_iWidth * 3, hdrFrame.JPEGH_iWidth);
                }
            }

            /* The picture is filled, cropped to the frame's declared size. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryDecode:                                                    */
        /*                                                                    */
        /* THE PUBLIC DECODE ENTRY POINT.                                     */
        /* Decodes a JPEG into an IMG_clsBuffer: baseline or progressive,     */
        /* grayscale or color, 4:4:4, 4:2:2, 4:2:0 and 4:1:1, plus the        */
        /* four-component corners -- CMYK and YCCK behind an Adobe APP14, and */
        /* the raw-RGB case whose component ids are 'R', 'G' and 'B'.         */
        /*                                                                    */
        /* A FILE IT CANNOT HANDLE IS REFUSED with a reason saying so, never  */
        /* decoded approximately -- a half-supported color transform          */
        /* produces a plausible picture in the wrong colors, which is worse   */
        /* than an honest refusal.  A file it can handle that simply stops    */
        /* early -- a progressive one short of its last scans, or a scan cut  */
        /* short at a marker -- decodes as far as it goes, so its picture can */
        /* hold zero or unrefined samples.  A baseline file's components may  */
        /* come in several scans, which are read until every component has    */
        /* its blocks; the rest of the file is not inspected.  Four           */
        /* components are read as CMYK unless the Adobe marker says transform */
        /* 2 (YCCK), as Adobe's note has them, where stb reads an absent      */
        /* marker and any code but 0 and 2 as YCbCr (the file header's third  */
        /* deviation).                                                        */
        /*                                                                    */
        /* THE ALLOCATING FORM: the cover of JPEG_TryMeasureDecode and        */
        /* JPEG_TryDecodeInto.  It measures the frame, makes the four working */
        /* buffers and the picture at the measured sizes -- before any scan   */
        /* is read -- and decodes into them; every one of those allocations   */
        /* answers out-of-memory false in its own words (the coefficients'    */
        /* and the planes' naming component 0, the planes' the total too, the */
        /* picture's IMG_TryAllocate's).  The headers, tables and small       */
        /* records are the Into's own, and their out-of-memory is the         */
        /* runtime's.                                                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : The file's bytes (null throws).                     */
        /*     iOffset  : Index of the first byte of the JPEG.                */
        /*     iLength  : How many bytes the JPEG occupies.                   */
        /*     imgOut   : Receives the decoded image; null on failure.        */
        /*     sReason  : "" on success, else why the decode was refused.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when an image was produced.                    */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_TryDecode(byte[] arrData, int iOffset, int iLength,
                                          out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer imgNew;
            short[]       arrCoefficients;
            byte[]        arrDecoded;
            byte[]        arrPlanes;
            byte[]        arrLines;
            int           iWidth;
            int           iHeight;
            int           iChannels;
            int           iCoefficients;
            int           iDecoded;
            int           iPlaneBytes;
            int           iLineBytes;

            /* Fail closed: no image unless the decode below reaches its end. */
            imgOut  = null;
            sReason = "";

            if (arrData == null)
            {   /* A null buffer is a CALLER bug, not malformed image data,   */
                /* so it throws rather than returning a reason string. Bad    */
                /* DATA earns a reason; a missing argument is a bug.          */
                throw new ArgumentNullException("arrData");
            }

            if (!JPEG_TryMeasureDecode(arrData, iOffset, iLength, out iWidth, out iHeight, out iChannels,
                                       out iCoefficients, out iDecoded, out iPlaneBytes, out iLineBytes,
                                       out sReason))
            {   /* Not a JPEG, a bad window, or a frame no array can hold. */
                return(false);
            }

            try
            {   /* The coefficients, every component's MCU-aligned room. */
                arrCoefficients = new short[iCoefficients];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the coefficients: refused, naming component 0. */
                sReason = "JPEG: no memory for component 0's coefficients";
                return(false);
            }

            try
            {   /* A decoded byte per block slot. */
                arrDecoded = new byte[iDecoded];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the block grids. */
                sReason = "JPEG: could not allocate component block grid";
                return(false);
            }

            try
            {   /* Every component's plane, one buffer. */
                arrPlanes = new byte[iPlaneBytes];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the planes: refused, naming component 0 and the   */
                /* total.                                                          */
                sReason = "JPEG: component 0's plane needs " + iPlaneBytes.ToString() +
                          " samples, more memory than is available";
                return(false);
            }

            try
            {   /* One expanded row per component. */
                arrLines = new byte[iLineBytes];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the rows. */
                sReason = "JPEG: could not allocate expanded row scratch";
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryAllocate(iWidth, iHeight, iChannels, 8, out imgNew, out sReason))
            {   /* A geometry the buffer type refuses, in its own words. */
                return(false);
            }

            if (!JPEG_TryDecodeInto(arrData, iOffset, iLength, imgNew, arrCoefficients, arrDecoded,
                                    arrPlanes, arrLines, null, out sReason))
            {   /* The file was refused, in the Into's words. */
                return(false);
            }

            /* Handed to the caller only now that every row is written. */
            imgOut = imgNew;

            /* An image cropped to the size the frame header declared. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryParseDri:                                                  */
        /*                                                                    */
        /* Parses a DRI segment: how many MCUs pass between restart markers.  */
        /*                                                                    */
        /* A restart interval gives a decoder a place to resynchronise, at    */
        /* the cost of a two-byte marker every N MCUs.  Zero means the        */
        /* mechanism is off, which is also what a file with no DRI at all     */
        /* means.                                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo     : Reader positioned at the payload.                   */
        /*     iLength  : Payload length in bytes; must be exactly 2.         */
        /*     hdrIo    : Header to record the interval in.                   */
        /*     sReason  : Receives "" or what was malformed.                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the interval was read; false when the     */
        /*                payload is not exactly 2 bytes or ends early.       */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryParseDri(BYTER_clsReader brIo, int iLength, JPEGH_clsHeader hdrIo,
                                             out string sReason)
        {
            int iInterval;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (iLength != 2)
            {   /* DRI's payload is one 16-bit count and nothing else. */
                sReason = "JPEG: DRI has a " + iLength.ToString() +
                          " byte payload, but the restart interval is exactly 2 bytes";
                return(false);
            }

            if (!brIo.BYTER_TryReadU16BE(out iInterval))
            {   /* The length said it was there. */
                sReason = "JPEG: DRI ended before its interval";
                return(false);
            }

            /* A later DRI simply replaces an earlier one. */
            hdrIo.JPEGH_iRestartInterval = iInterval;

            /* Recorded; the entropy decoder is what acts on it. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* Jpeg_TryParseApp:                                                   */
        /*                                                                     */
        /* Handles one application segment: notes the two this library cares   */
        /* about and skips the rest whole.                                     */
        /*                                                                     */
        /* APP0 "JFIF" AND APP14 "Adobe" ARE THE TWO USED FOR COLOR SELECTION, */
        /* and between them they answer one question: what do the three        */
        /* components MEAN?  A JFIF file is read as YCbCr unless its           */
        /* components are named R, G and B, as stb reads it.  An Adobe file    */
        /* says so explicitly in its transform byte, and Jpeg_IsRawRgb acts    */
        /* on the two together.  The color paths act on this; the header       */
        /* reader only records it.                                             */
        /*                                                                     */
        /* THE TAG IS CHECKED, NOT ASSUMED, as treating any APP0 as JFIF       */
        /* would mislabel the color space of a file using it for something     */
        /* else.                                                               */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     brIo     : Reader positioned at the payload.                    */
        /*     iMarker  : Which APPn this is.                                  */
        /*     iLength  : Payload length in bytes.                             */
        /*     hdrIo    : Header to record the findings in.                    */
        /*     sReason  : Receives "" or what was malformed.                   */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool     : true when the segment was consumed; false when it    */
        /*                ends early.                                          */
        /*---------------------------------------------------------------------*/

        private static bool Jpeg_TryParseApp(BYTER_clsReader brIo, int iMarker, int iLength,
                                             JPEGH_clsHeader hdrIo, out string sReason)
        {
            byte[] arrTag;
            int    iLeft;
            int    iValue;

            /* The whole payload is still to read. */
            sReason = "";
            iLeft   = iLength;

            if (iMarker == JPEG_MARKER_APP0 && iLeft >= 5)
            {   /* Possibly JFIF. Five bytes: 'J' 'F' 'I' 'F' and a NUL. */
                if (!brIo.BYTER_TryReadBytes(5, out arrTag))
                {   /* The length said they were there. */
                    sReason = "JPEG: APP0 ended inside its identifier";
                    return(false);
                }

                /* Those five are spent whatever they turn out to say. */
                iLeft = iLeft - 5;

                if (arrTag[0] == (byte)'J' && arrTag[1] == (byte)'F' &&
                    arrTag[2] == (byte)'I' && arrTag[3] == (byte)'F' && arrTag[4] == 0)
                {   /* A real JFIF header, which makes a three-component file   */
                    /* YCbCr unless its components are literally named 'R',     */
                    /* 'G' and 'B' (the color section says which wins).         */
                    hdrIo.JPEGH_bHasJfif = true;
                }
            }
            else if (iMarker == JPEG_MARKER_APP14 && iLeft >= 12)
            {   /* Possibly Adobe, twelve bytes: the five-byte identifier and    */
                /* the version's high byte, which must be zero here (stb reads   */
                /* those six as one tag ending in a zero); then the version's    */
                /* low byte, the two flag words and the transform.               */
                if (!brIo.BYTER_TryReadBytes(6, out arrTag))
                {   /* The length said they were there. */
                    sReason = "JPEG: APP14 ended inside its identifier";
                    return(false);
                }

                /* Those six are spent whatever they turn out to say. */
                iLeft = iLeft - 6;

                if (arrTag[0] == (byte)'A' && arrTag[1] == (byte)'d' &&
                    arrTag[2] == (byte)'o' && arrTag[3] == (byte)'b' &&
                    arrTag[4] == (byte)'e' && arrTag[5] == 0)
                {   /* A real Adobe marker. Step over the remaining version   */
                    /* byte and the two flag words to reach the transform.    */
                    if (!brIo.BYTER_TrySkip(5) || !brIo.BYTER_TryReadU8(out iValue))
                    {   /* The length said they were there. */
                        sReason = "JPEG: APP14 ended inside its Adobe payload";
                        return(false);
                    }

                    /* The five skipped and the transform byte, which is kept. */
                    iLeft = iLeft - 6;
                    hdrIo.JPEGH_iAdobeTransform = iValue;
                }
            }

            /* Whatever the segment still holds is of no interest. */
            return(Jpeg_TrySkipSegmentBody(brIo, iLeft, iMarker, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_IsStartOfFrame:                                               */
        /*                                                                    */
        /* Whether a marker opens a frame this library can decode.            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iMarker  : A marker's second byte.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true for SOF0, SOF1 and SOF2.                       */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_IsStartOfFrame(int iMarker)
        {
            /* The three Huffman-coded DCT frames: baseline, extended           */
            /* sequential and progressive.  stb treats extended sequential as   */
            /* it treats baseline, and so does this; Jpeg_TryParseSof refuses   */
            /* any precision but 8.                                             */
            return(iMarker == JPEG_MARKER_SOF0 || iMarker == JPEG_MARKER_SOF1 ||
                   iMarker == JPEG_MARKER_SOF2);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_IsUnsupportedFrame:                                           */
        /*                                                                    */
        /* Whether a marker opens a frame this library will NOT decode.       */
        /*                                                                    */
        /* THE RANGE IS THE POINT.  Markers 0xC0 to 0xCF are frame markers    */
        /* except for three carve-outs -- DHT at 0xC4, a reserved value at    */
        /* 0xC8, and DAC at 0xCC -- so anything else in that range that is    */
        /* not one of the three supported frames is a frame using lossless,   */
        /* differential or arithmetic coding.  Testing the range rather than  */
        /* listing ten values means a frame type nobody here has heard of     */
        /* is still refused as a frame rather than skipped as an unknown      */
        /* segment, which is the safe direction to be wrong in.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iMarker  : A marker's second byte.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true for a frame marker this library refuses.       */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_IsUnsupportedFrame(int iMarker)
        {
            if (iMarker < 0xC0 || iMarker > 0xCF)
            {   /* Outside the frame-marker range entirely. */
                return(false);
            }

            if (JPEG_IsStartOfFrame(iMarker))
            {   /* One of the three this library reads. */
                return(false);
            }

            if (iMarker == JPEG_MARKER_DHT || iMarker == JPEG_MARKER_DAC || iMarker == 0xC8)
            {   /* The three carve-outs in the range. DAC is refused, but by   */
                /* its own branch and with its own reason, because "an         */
                /* unsupported frame" would be a lie about what it is.         */
                return(false);
            }

            /* A lossless, differential or arithmetic frame. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_IsRestart:                                                    */
        /*                                                                    */
        /* Whether a marker is one of the eight restart markers.              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iMarker  : A marker's second byte.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true for RST0 through RST7.                         */
        /*--------------------------------------------------------------------*/

        public static bool JPEG_IsRestart(int iMarker)
        {
            /* Eight consecutive values, and the low three bits are the   */
            /* restart's sequence number modulo eight.                    */
            return(iMarker >= JPEG_MARKER_RST0 && iMarker <= JPEG_MARKER_RST7);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_MarkerToText:                                                 */
        /*                                                                    */
        /* A marker's conventional name, for a reason string.                 */
        /*                                                                    */
        /* A REFUSAL NAMING A MARKER GOES THROUGH HERE, because "marker 0xC3  */
        /* is not supported" sends the reader to a table and "SOF3 (lossless) */
        /* frames are not supported" does not.  The hex is what a value with  */
        /* no name gets.  A new string is returned.                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iMarker  : A marker's second byte, or JPEG_MARKER_NONE.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     string   : A short name, always non-empty.                     */
        /*--------------------------------------------------------------------*/

        public static string JPEG_MarkerToText(int iMarker)
        {
            if (iMarker == JPEG_MARKER_NONE)
            {   /* Not a marker at all. */
                return("no marker");
            }

            if (iMarker == JPEG_MARKER_SOI)
            {   /* Start of image. */
                return("SOI");
            }

            if (iMarker == JPEG_MARKER_EOI)
            {   /* End of image. */
                return("EOI");
            }

            if (iMarker == JPEG_MARKER_SOS)
            {   /* Start of scan. */
                return("SOS");
            }

            if (iMarker == JPEG_MARKER_DQT)
            {   /* Quantisation tables. */
                return("DQT");
            }

            if (iMarker == JPEG_MARKER_DHT)
            {   /* Huffman tables. */
                return("DHT");
            }

            if (iMarker == JPEG_MARKER_DRI)
            {   /* Restart interval. */
                return("DRI");
            }

            if (iMarker == JPEG_MARKER_DNL)
            {   /* Deferred height. */
                return("DNL");
            }

            if (iMarker == JPEG_MARKER_DAC)
            {   /* Arithmetic conditioning, which is why the name says so. */
                return("DAC (arithmetic coding)");
            }

            if (iMarker == JPEG_MARKER_COM)
            {   /* Comment. */
                return("COM");
            }

            if (iMarker == JPEG_MARKER_TEM)
            {   /* Temporary private use. */
                return("TEM");
            }

            if (iMarker == JPEG_MARKER_SOF0)
            {   /* A frame this library reads. */
                return("SOF0 (baseline)");
            }

            if (iMarker == JPEG_MARKER_SOF1)
            {   /* A frame this library reads. */
                return("SOF1 (extended sequential)");
            }

            if (iMarker == JPEG_MARKER_SOF2)
            {   /* A frame this library reads. */
                return("SOF2 (progressive)");
            }

            if (JPEG_IsRestart(iMarker))
            {   /* One of eight; the low bits give which. */
                return("RST" + (iMarker - JPEG_MARKER_RST0).ToString());
            }

            if (iMarker >= JPEG_MARKER_APP0 && iMarker <= JPEG_MARKER_APP15)
            {   /* One of sixteen. */
                return("APP" + (iMarker - JPEG_MARKER_APP0).ToString());
            }

            if (iMarker == 0xC3)
            {   /* A frame JPEG_IsUnsupportedFrame refuses, as all ten here are. */
                return("SOF3 (lossless)");
            }

            if (iMarker == 0xC5)
            {   /* Differential, sequential. */
                return("SOF5 (differential sequential)");
            }

            if (iMarker == 0xC6)
            {   /* Differential, progressive. */
                return("SOF6 (differential progressive)");
            }

            if (iMarker == 0xC7)
            {   /* Differential, lossless. */
                return("SOF7 (differential lossless)");
            }

            if (iMarker == 0xC9)
            {   /* Arithmetic, sequential. */
                return("SOF9 (arithmetic sequential)");
            }

            if (iMarker == 0xCA)
            {   /* Arithmetic, progressive. */
                return("SOF10 (arithmetic progressive)");
            }

            if (iMarker == 0xCB)
            {   /* Arithmetic, lossless. */
                return("SOF11 (arithmetic lossless)");
            }

            if (iMarker == 0xCD)
            {   /* Differential arithmetic, sequential. */
                return("SOF13 (differential arithmetic sequential)");
            }

            if (iMarker == 0xCE)
            {   /* Differential arithmetic, progressive. */
                return("SOF14 (differential arithmetic progressive)");
            }

            if (iMarker == 0xCF)
            {   /* Differential arithmetic, lossless. */
                return("SOF15 (differential arithmetic lossless)");
            }

            /* Anything else: the number is all there is to say. */
            return("marker 0x" + iMarker.ToString("X2"));
        }

        /*--------------------------------------------------------------------*/
        /* THE ENCODER, FROM HERE DOWN.                                       */
        /*                                                                    */
        /* LINEAGE IS DIFFERENT ON THIS HALF OF THE FILE and it is stated     */
        /* here rather than only in the file header.  The decoder above is    */
        /* transcoded from stb_image.h; the encoder below is adapted from a   */
        /* 1034-line baseline JPEG encoder written from ITU-T T.81 by this    */
        /* library's own author -- Annexes A, B, C, F and K, one component    */
        /* and no subsampling -- and extended here with color, chroma         */
        /* subsampling and this library's naming.  Both halves are therefore  */
        /* covered by this file's own licence.                                */
        /*                                                                    */
        /* WHAT WAS RECONCILED RATHER THAN DUPLICATED.  The source carries    */
        /* its own zig-zag table, and the decoder above already has one; a    */
        /* second copy would be a second thing to keep right, so the encoder  */
        /* uses JPEG_arrDezigzag -- which maps a zig-zag POSITION to a        */
        /* natural INDEX, exactly what the encoder's gather needs, read in    */
        /* the same direction.  The canonical-Huffman construction is NOT     */
        /* shared: the decoder builds lookup tables at run time, while the    */
        /* encoder's codes per symbol are the same assignment over the Annex  */
        /* K tables, written out as data (JPEG_aiEncode*).  The               */
        /* Annex K quantisation and Huffman specification tables ARE new      */
        /* here, because the decoder never needs them: a decoder reads        */
        /* whatever tables the file carries.                                  */
        /*--------------------------------------------------------------------*/

        /*--------------------------------------------------------------------*/
        /* Jpeg_NewEncoderTables:                                             */
        /*                                                                    */
        /* One component class's encoder record over its four per-symbol      */
        /* arrays, so the block coder is handed DC and AC as a set (see       */
        /* JPEGET_clsEncoderTables for why a set).  The arrays are the        */
        /* constant data above, BORROWED, not copied: the record is only a    */
        /* name for the four, made once when the codec's static fields are    */
        /* set and never written after.                                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     aiDcCode : the DC codes, indexed by symbol.                    */
        /*     aiDcSize : the DC code lengths, indexed by symbol.             */
        /*     aiAcCode : the AC codes, indexed by symbol.                    */
        /*     aiAcSize : the AC code lengths, indexed by symbol.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     JPEGET_clsEncoderTables : the record over the four arrays.     */
        /*--------------------------------------------------------------------*/

        private static JPEGET_clsEncoderTables Jpeg_NewEncoderTables(int[] aiDcCode, int[] aiDcSize,
                                                                     int[] aiAcCode, int[] aiAcSize)
        {
            JPEGET_clsEncoderTables tblNew;

            /* The record, its four fields pointed at the caller's arrays. */
            tblNew = new JPEGET_clsEncoderTables();
            tblNew.JPEGET_arrDcCode = aiDcCode;
            tblNew.JPEGET_arrDcSize = aiDcSize;
            tblNew.JPEGET_arrAcCode = aiAcCode;
            tblNew.JPEGET_arrAcSize = aiAcSize;

            /* A matched DC and AC set for one component class. */
            return(tblNew);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_ScaleQuantTable:                                              */
        /*                                                                    */
        /* Derives a quantisation table for a given quality from the Annex K  */
        /* table, used unchanged at quality 50 on libjpeg's scale.            */
        /*                                                                    */
        /* THE TWO-BRANCH SCALE IS libjpeg's (jcparam.c, jpeg_quality_scaling */
        /* and jpeg_add_quant_table), and it is not linear.  Below 50 the     */
        /* scale grows as 5000/q, so quality 1 multiplies the table by fifty; */
        /* above 50 it shrinks as 200 - 2q, reaching zero at 100 and so       */
        /* clamping every entry to one, removing quantisation scaling beyond  */
        /* rounding.  Color conversion, transform rounding and optional       */
        /* subsampling can still lose information.                            */
        /*                                                                    */
        /* EVERY ENTRY IS CLAMPED TO 1..255.  A zero would be a divide by     */
        /* zero at quantise time; above 255 will not fit the 8-bit DQT the    */
        /* baseline format defines, and writing a truncated value there would */
        /* make the decoder dequantise by a different number than the encoder */
        /* quantised by -- silently, and only on the coarsest tables.         */
        /*                                                                    */
        /* Not a Try function: the quality is clamped rather than rejected,   */
        /* because a caller asking for 0 or 200 has expressed an intent the   */
        /* endpoints serve perfectly well.                                    */
        /*                                                                    */
        /* IT TAKES THE BASE TABLE AS AN ARGUMENT rather than reading the     */
        /* luma one directly, because luma and chroma are scaled by the SAME  */
        /* rule from DIFFERENT tables.  Two copies of this arithmetic would   */
        /* be two places for the 5000/q branch to drift.                      */
        /*                                                                    */
        /* A new table is returned.                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrBaseIn : the Annex K table to scale, NATURAL order.         */
        /*     iQuality  : 1 to 100; anything outside is clamped.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int[]     : 64 entries in NATURAL order, every one 1 to 255.   */
        /*--------------------------------------------------------------------*/

        private static int[] Jpeg_ScaleQuantTable(int[] arrBaseIn, int iQuality)
        {
            int[] arrTable;
            int   iScale;
            int   iValue;
            int   i;

            if (iQuality < JPEG_QUALITY_MIN)
            {   /* Below the range: the heaviest quantisation on offer. */
                iQuality = JPEG_QUALITY_MIN;
            }

            if (iQuality > JPEG_QUALITY_MAX)
            {   /* Above it: the lightest. */
                iQuality = JPEG_QUALITY_MAX;
            }

            if (iQuality < JPEG_QUALITY_PIVOT)
            {   /* Coarser than the base table. */
                iScale = 5000 / iQuality;
            }
            else
            {   /* Finer than it; 100 gives a scale of zero, so every entry   */
                /* clamps to one.                                             */
                iScale = 200 - (2 * iQuality);
            }

            /* A new table, as the base is shared and stays at quality 50. */
            arrTable = new int[JPEG_BLOCK_SAMPLES];

            for (i = 0; i < JPEG_BLOCK_SAMPLES; i++)
            {   /* One entry per iteration.                             */
                /* The + 50 rounds to nearest rather than truncating.   */
                iValue = ((arrBaseIn[i] * iScale) + 50) / 100;

                if (iValue < 1)
                {   /* A divisor of zero is meaningless. */
                    iValue = 1;
                }

                if (iValue > JPEG_QUANT_ENTRY_MAX)
                {   /* An 8-bit DQT entry cannot hold more. */
                    iValue = JPEG_QUANT_ENTRY_MAX;
                }

                /* Inside 1 to 255 now. */
                arrTable[i] = iValue;
            }

            /* A table the DQT segment can carry and the quantiser can use. */
            return(arrTable);
        }

        /*---------------------------------------------------------------------*/
        /* Jpeg_LoadBlockForEncode:                                            */
        /*                                                                     */
        /* Copies one 8x8 block out of a sample plane, level-shifted, with     */
        /* the edges replicated where the block hangs off the image.           */
        /*                                                                     */
        /* THE EDGE IS REPLICATED, NOT ZERO-FILLED, and the difference is      */
        /* visible in the output.  An image whose width is not a multiple of   */
        /* eight still has to be coded in whole blocks, and the samples past   */
        /* the edge are the encoder's free choice because the decoder crops    */
        /* them away.  Filling with zero can put a hard black edge inside the  */
        /* last block, and the DCT would spend real coefficients coding that   */
        /* edge -- potentially enlarging the file and ringing the visible      */
        /* pixels next to it.  Repeating the last row and column costs nothing */
        /* to compute and adds no edge of its own where the picture ends.      */
        /*                                                                     */
        /* THE LEVEL SHIFT IS PART OF LOADING, matching the encoder this half  */
        /* is adapted from and mirroring the decoder, which folds the inverse  */
        /* shift into its own final pass.  Samples are centred on zero for the */
        /* transform.                                                          */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrPlane    : the sample plane, row-major, one byte per sample. */
        /*     iWidth      : the plane's width in samples.                     */
        /*     iHeight     : its height.                                       */
        /*     iBlockX     : block column, so samples start at iBlockX * 8.    */
        /*     iBlockY     : block row.                                        */
        /*     arrBlockOut : receives 64 level-shifted samples, natural order. */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void        : the block is filled.                              */
        /*---------------------------------------------------------------------*/

        private static void Jpeg_LoadBlockForEncode(byte[] arrPlane, int iWidth,
                                                    int iHeight, int iBlockX,
                                                    int iBlockY, int[] arrBlockOut)
        {
            int iSourceX;
            int iSourceY;
            int x;
            int y;

            for (y = 0; y < 8; y++)
            {   /* One block row per iteration. */
                iSourceY = (iBlockY * 8) + y;

                if (iSourceY >= iHeight)
                {   /* Below the picture: repeat its last row. */
                    iSourceY = iHeight - 1;
                }

                for (x = 0; x < 8; x++)
                {   /* One sample per iteration. */
                    iSourceX = (iBlockX * 8) + x;

                    if (iSourceX >= iWidth)
                    {   /* Right of the picture: repeat its last column. */
                        iSourceX = iWidth - 1;
                    }

                    /* The sample, centred on zero for the integer transform. */
                    arrBlockOut[(y * 8) + x] =
                        (int)arrPlane[(iSourceY * iWidth) + iSourceX] - JPEG_LEVEL_SHIFT;
                }
            }
        }

        /*----------------------------------------------------------------------*/
        /* Jpeg_ForwardDct:                                                     */
        /*                                                                      */
        /* The two-dimensional forward DCT of Annex A.3.3 in INTEGER            */
        /* arithmetic: the Independent JPEG Group's accurate integer            */
        /* transform (jfdctint.c, the Loeffler-Ligtenberg-Moschytz              */
        /* factorisation), done separably, rows then columns, in place.  Its    */
        /* output is the true DCT scaled up by 8 (JPEG_FDCT_SCALE_OUT), which   */
        /* Jpeg_QuantizeToZigzag divides back out with the quantiser.           */
        /*                                                                      */
        /* WHY INTEGER: the textbook product it replaces made 1024 double       */
        /* multiply-adds per block, which on a small ARM core without double    */
        /* SIMD cost about a tenth of a second per screen-sized frame; this     */
        /* needs 12 integer multiplies per row or column.  The "accurate"       */
        /* variant is chosen over the faster AAN one so the coefficients stay   */
        /* within a count or so of the exact transform.                         */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     arrBlockIo : 64 level-shifted samples in, 64 coefficients out    */
        /*                  (scaled by 8), natural order, transformed IN PLACE. */
        /*                                                                      */
        /* Returns:                                                             */
        /*     void       : the block is transformed.                           */
        /*----------------------------------------------------------------------*/

        private static void Jpeg_ForwardDct(int[] arrBlockIo)
        {
            int iTmp0;
            int iTmp1;
            int iTmp2;
            int iTmp3;
            int iTmp4;
            int iTmp5;
            int iTmp6;
            int iTmp7;
            int iTmp10;
            int iTmp11;
            int iTmp12;
            int iTmp13;
            int iZ1;
            int iZ2;
            int iZ3;
            int iZ4;
            int iZ5;
            int iBase;
            int iOddShift;
            int iOddHalf;
            int iEvenHalf;
            int i;

            /* PASS ONE, the rows.  Results keep JPEG_FDCT_PASS1_BITS extra     */
            /* bits for the column pass: the even outputs shifted up by them,   */
            /* the odd ones rounded down from the multipliers' scale to them.   */
            iOddShift = JPEG_FDCT_CONST_BITS - JPEG_FDCT_PASS1_BITS;
            iOddHalf = 1 << (iOddShift - 1);

            for (i = 0; i < 8; i++)
            {   /* One row per iteration, its eight samples at iBase onward. */
                iBase = i * 8;

                /* The butterfly's first stage: sums and differences of the    */
                /* mirrored pairs, the sums feeding the even outputs and the   */
                /* differences the odd ones.                                   */
                iTmp0 = arrBlockIo[iBase] + arrBlockIo[iBase + 7];
                iTmp7 = arrBlockIo[iBase] - arrBlockIo[iBase + 7];
                iTmp1 = arrBlockIo[iBase + 1] + arrBlockIo[iBase + 6];
                iTmp6 = arrBlockIo[iBase + 1] - arrBlockIo[iBase + 6];
                iTmp2 = arrBlockIo[iBase + 2] + arrBlockIo[iBase + 5];
                iTmp5 = arrBlockIo[iBase + 2] - arrBlockIo[iBase + 5];
                iTmp3 = arrBlockIo[iBase + 3] + arrBlockIo[iBase + 4];
                iTmp4 = arrBlockIo[iBase + 3] - arrBlockIo[iBase + 4];

                /* The even part: outputs 0 and 4 exactly, 2 and 6 through a   */
                /* shared rotation, rounded to the pass's scale.               */
                iTmp10 = iTmp0 + iTmp3;
                iTmp13 = iTmp0 - iTmp3;
                iTmp11 = iTmp1 + iTmp2;
                iTmp12 = iTmp1 - iTmp2;
                arrBlockIo[iBase] = (iTmp10 + iTmp11) << JPEG_FDCT_PASS1_BITS;
                arrBlockIo[iBase + 4] = (iTmp10 - iTmp11) << JPEG_FDCT_PASS1_BITS;
                iZ1 = (iTmp12 + iTmp13) * JPEG_FDCT_0_541196100;
                arrBlockIo[iBase + 2] = (iZ1 + (iTmp13 * JPEG_FDCT_0_765366865) + iOddHalf) >> iOddShift;
                arrBlockIo[iBase + 6] = (iZ1 - (iTmp12 * JPEG_FDCT_1_847759065) + iOddHalf) >> iOddShift;

                /* The odd part: outputs 1, 3, 5 and 7 from the differences,   */
                /* through the factorisation's shared products.                */
                iZ1 = iTmp4 + iTmp7;
                iZ2 = iTmp5 + iTmp6;
                iZ3 = iTmp4 + iTmp6;
                iZ4 = iTmp5 + iTmp7;
                iZ5 = (iZ3 + iZ4) * JPEG_FDCT_1_175875602;
                iTmp4 = iTmp4 * JPEG_FDCT_0_298631336;
                iTmp5 = iTmp5 * JPEG_FDCT_2_053119869;
                iTmp6 = iTmp6 * JPEG_FDCT_3_072711026;
                iTmp7 = iTmp7 * JPEG_FDCT_1_501321110;
                iZ1 = -iZ1 * JPEG_FDCT_0_899976223;
                iZ2 = -iZ2 * JPEG_FDCT_2_562915447;
                iZ3 = (-iZ3 * JPEG_FDCT_1_961570560) + iZ5;
                iZ4 = (-iZ4 * JPEG_FDCT_0_390180644) + iZ5;
                arrBlockIo[iBase + 7] = (iTmp4 + iZ1 + iZ3 + iOddHalf) >> iOddShift;
                arrBlockIo[iBase + 5] = (iTmp5 + iZ2 + iZ4 + iOddHalf) >> iOddShift;
                arrBlockIo[iBase + 3] = (iTmp6 + iZ2 + iZ3 + iOddHalf) >> iOddShift;
                arrBlockIo[iBase + 1] = (iTmp7 + iZ1 + iZ4 + iOddHalf) >> iOddShift;
            }

            /* PASS TWO, the columns.  The extra bits come off now: the even   */
            /* outputs round them away, the odd ones the multipliers' scale    */
            /* and them together, leaving the DCT scaled by 8.                 */
            iEvenHalf = 1 << (JPEG_FDCT_PASS1_BITS - 1);
            iOddShift = JPEG_FDCT_CONST_BITS + JPEG_FDCT_PASS1_BITS;
            iOddHalf = 1 << (iOddShift - 1);

            for (i = 0; i < 8; i++)
            {   /* One column per iteration, its eight values 8 apart from i. */
                iBase = i;

                /* The same first stage, down the column. */
                iTmp0 = arrBlockIo[iBase] + arrBlockIo[iBase + 56];
                iTmp7 = arrBlockIo[iBase] - arrBlockIo[iBase + 56];
                iTmp1 = arrBlockIo[iBase + 8] + arrBlockIo[iBase + 48];
                iTmp6 = arrBlockIo[iBase + 8] - arrBlockIo[iBase + 48];
                iTmp2 = arrBlockIo[iBase + 16] + arrBlockIo[iBase + 40];
                iTmp5 = arrBlockIo[iBase + 16] - arrBlockIo[iBase + 40];
                iTmp3 = arrBlockIo[iBase + 24] + arrBlockIo[iBase + 32];
                iTmp4 = arrBlockIo[iBase + 24] - arrBlockIo[iBase + 32];

                /* The even part, rounded off the pass-one bits. */
                iTmp10 = iTmp0 + iTmp3;
                iTmp13 = iTmp0 - iTmp3;
                iTmp11 = iTmp1 + iTmp2;
                iTmp12 = iTmp1 - iTmp2;
                arrBlockIo[iBase] = (iTmp10 + iTmp11 + iEvenHalf) >> JPEG_FDCT_PASS1_BITS;
                arrBlockIo[iBase + 32] = (iTmp10 - iTmp11 + iEvenHalf) >> JPEG_FDCT_PASS1_BITS;
                iZ1 = (iTmp12 + iTmp13) * JPEG_FDCT_0_541196100;
                arrBlockIo[iBase + 16] = (iZ1 + (iTmp13 * JPEG_FDCT_0_765366865) + iOddHalf) >> iOddShift;
                arrBlockIo[iBase + 48] = (iZ1 - (iTmp12 * JPEG_FDCT_1_847759065) + iOddHalf) >> iOddShift;

                /* The odd part, as in the rows, rounded to the final scale. */
                iZ1 = iTmp4 + iTmp7;
                iZ2 = iTmp5 + iTmp6;
                iZ3 = iTmp4 + iTmp6;
                iZ4 = iTmp5 + iTmp7;
                iZ5 = (iZ3 + iZ4) * JPEG_FDCT_1_175875602;
                iTmp4 = iTmp4 * JPEG_FDCT_0_298631336;
                iTmp5 = iTmp5 * JPEG_FDCT_2_053119869;
                iTmp6 = iTmp6 * JPEG_FDCT_3_072711026;
                iTmp7 = iTmp7 * JPEG_FDCT_1_501321110;
                iZ1 = -iZ1 * JPEG_FDCT_0_899976223;
                iZ2 = -iZ2 * JPEG_FDCT_2_562915447;
                iZ3 = (-iZ3 * JPEG_FDCT_1_961570560) + iZ5;
                iZ4 = (-iZ4 * JPEG_FDCT_0_390180644) + iZ5;
                arrBlockIo[iBase + 56] = (iTmp4 + iZ1 + iZ3 + iOddHalf) >> iOddShift;
                arrBlockIo[iBase + 40] = (iTmp5 + iZ2 + iZ4 + iOddHalf) >> iOddShift;
                arrBlockIo[iBase + 24] = (iTmp6 + iZ2 + iZ3 + iOddHalf) >> iOddShift;
                arrBlockIo[iBase + 8] = (iTmp7 + iZ1 + iZ4 + iOddHalf) >> iOddShift;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_QuantizeToZigzag:                                             */
        /*                                                                    */
        /* Divides each coefficient by its quantisation entry, rounds to      */
        /* nearest, and writes the result out in ZIG-ZAG order.               */
        /*                                                                    */
        /* THE TWO STEPS ARE FUSED ON PURPOSE, a small departure from the     */
        /* separate Quantize and ToZigzag of the encoder this half is adapted */
        /* from.  Both walk all 64 positions and the intermediate             */
        /* natural-order array is used by nothing else, so fusing them        */
        /* removes a buffer and, more usefully, removes the chance of         */
        /* quantising in one order and reordering in the other -- which       */
        /* produces a valid file of a scrambled picture.                      */
        /*                                                                    */
        /* THE ROUNDING IS AWAY FROM ZERO AT THE HALFWAY POINT.  Which way a  */
        /* midpoint goes shifts individual coefficients by one and changes no */
        /* structure, but it must be STATED, because a decoder comparison     */
        /* that expected banker's rounding would see a scatter of one-count   */
        /* differences and read them as a transform fault.                    */
        /*                                                                    */
        /* INTEGER, like the transform before it: each coefficient arrives    */
        /* scaled by 8 (JPEG_FDCT_SCALE_OUT), so the divisor is the table's   */
        /* entry scaled the same, and the rounding is done on the magnitude   */
        /* -- half the divisor added, then the division -- with the sign put  */
        /* back after, which is the same half-away-from-zero rule.            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrBlockIn  : 64 coefficients (scaled by 8), natural order.    */
        /*     arrQuantIn  : 64 divisors, natural order.                      */
        /*     arrZigzagOut: receives 64 quantised coefficients, zig-zag.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void        : the output is filled.                            */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_QuantizeToZigzag(int[] arrBlockIn, int[] arrQuantIn,
                                                  int[] arrZigzagOut)
        {
            int iNatural;
            int iDivisor;
            int iValue;
            int i;

            for (i = 0; i < JPEG_BLOCK_SAMPLES; i++)
            {   /* One zig-zag position per iteration.                          */
                /* JPEG_arrDezigzag maps a zig-zag POSITION to the NATURAL      */
                /* index, which is the direction this needs: the decoder uses   */
                /* the same table to scatter, and this gathers through it.      */
                iNatural = (int)JPEG_arrDezigzag[i];

                /* Coefficient and divisor both taken at the natural index,   */
                /* the divisor scaled to the coefficient's scale.             */
                iDivisor = arrQuantIn[iNatural] << JPEG_FDCT_SCALE_OUT;
                iValue = arrBlockIn[iNatural];

                if (iValue < 0)
                {   /* Negative: rounded on the magnitude, the sign put back. */
                    arrZigzagOut[i] = -((-iValue + (iDivisor >> 1)) / iDivisor);
                }
                else
                {   /* Zero or positive: half the divisor added, then divided. */
                    arrZigzagOut[i] = (iValue + (iDivisor >> 1)) / iDivisor;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_MagnitudeCategory:                                            */
        /*                                                                    */
        /* The number of bits a value's magnitude needs, which Annex F.1.2.1  */
        /* calls its category: 0 for zero, 1 for plus or minus one, 2 for 2   */
        /* to 3, 3 for 4 to 7, and so on.                                     */
        /*                                                                    */
        /* THIS IS THE ENCODER'S HALF OF THE RULE THE DECODER'S EXTEND        */
        /* IMPLEMENTS, and the two must agree exactly or every coefficient    */
        /* comes back a different number.                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iValue : a coefficient or a DC difference, either sign.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int    : the category; Jpeg_TryEncodeBlockEntropy refuses one  */
        /*              its table cannot code.                                */
        /*--------------------------------------------------------------------*/

        private static int Jpeg_MagnitudeCategory(int iValue)
        {
            int iMagnitude;
            int iBits;

            if (iValue < 0)
            {   /* Only the magnitude decides the category. */
                iMagnitude = -iValue;
            }
            else
            {   /* Already non-negative. */
                iMagnitude = iValue;
            }

            /* Zero has no significant bits, which is category zero. */
            iBits = 0;

            while (iMagnitude > 0)
            {   /* One significant bit per iteration. */
                iBits      = iBits + 1;
                iMagnitude = iMagnitude >> 1;
            }

            /* The count of significant bits IS the category. */
            return(iBits);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_MagnitudeBitsFor:                                             */
        /*                                                                    */
        /* The bits that follow a category symbol, for a value of that        */
        /* category.                                                          */
        /*                                                                    */
        /* THE NEGATIVE CASE IS THE WHOLE OF THIS FUNCTION.  A positive value */
        /* is sent as itself; a negative one is sent as value - 1 in the low  */
        /* bits, which is what makes the top bit distinguish the two signs    */
        /* and is exactly the rule the decoder's EXTEND undoes.  stb's        */
        /* comment on that rule is inverted against its own code, as the note */
        /* on JPEGBR_arrSignBias says.                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iValue    : the value being coded; must not be zero.           */
        /*     iCategory : its category, from Jpeg_MagnitudeCategory.         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int       : the iCategory low bits to append.                  */
        /*--------------------------------------------------------------------*/

        private static int Jpeg_MagnitudeBitsFor(int iValue, int iCategory)
        {
            if (iValue < 0)
            {   /* Negative: one less than the value, so the leading bit is   */
                /* clear and the decoder can tell the sign from it alone.     */
                return((iValue - 1) & ((1 << iCategory) - 1));
            }

            /* Positive: the value itself, whose leading bit is set. */
            return(iValue & ((1 << iCategory) - 1));
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryEncodeBlockEntropy:                                        */
        /*                                                                    */
        /* Entropy-codes one zig-zag block: the DC as a difference from the   */
        /* previous block's, then the non-zero ACs as (run, category) pairs.  */
        /*                                                                    */
        /* Annex F.1.2, and the counterpart of JPEG_TryDecodeBlock above:     */
        /* what this writes, that reads back -- though the decoder also takes */
        /* forms this never writes.                                           */
        /*                                                                    */
        /* THE DC IS A DIFFERENCE AND THE PREDICTOR IS CARRIED BY REFERENCE.  */
        /* Every block's DC is coded relative to the previous block of the    */
        /* SAME COMPONENT, which is why the predictor is a caller's variable  */
        /* rather than a local: in a color file there is one per component    */
        /* and they interleave.  A shared predictor can go wrong on the first */
        /* change of component, even within the first MCU.                    */
        /*                                                                    */
        /* A RUN OF MORE THAN FIFTEEN ZEROES NEEDS ZRL, because the run       */
        /* nibble only reaches fifteen.  Emitting a longer run without        */
        /* breaking it up writes a symbol the table does not define, and the  */
        /* stream desynchronises from that block onward.                      */
        /*                                                                    */
        /* IT IS A Try FUNCTION, unlike the encoder this half is adapted      */
        /* from, and the reason is the table lookup.  A symbol with no code   */
        /* in the Annex K table would be written as zero bits of nothing,     */
        /* which can leave the stream wrong from that block on, seen by no    */
        /* check of the file's structure; refusing names the symbol instead.  */
        /* The case is unreachable with the standard tables and a correct     */
        /* quantiser, which is precisely why it is worth a check rather than  */
        /* an assumption.                                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwIo        : the bit sink.                                    */
        /*     arrZigzagIn : 64 quantised coefficients in zig-zag order.      */
        /*     arrDcPredIo : the caller's DC predictor array.                 */
        /*     iComponent  : which predictor this block uses.                 */
        /*     tblIn       : the DC and AC codes for this component's class.  */
        /*     sReason     : receives the cause when the return is false.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when the block was coded; false when a      */
        /*                   symbol has no code.  Its writes return nothing:  */
        /*                   a full window throws InvalidOperationException,  */
        /*                   caught by the encode as its overflow.            */
        /*--------------------------------------------------------------------*/
        private static bool Jpeg_TryEncodeBlockEntropy(JPEGBW_clsBitWriter bwIo,
                                                       int[] arrZigzagIn,
                                                       int[] arrDcPredIo,
                                                       int iComponent,
                                                       JPEGET_clsEncoderTables tblIn,
                                                       out string sReason)
        {
            int iDiff;
            int iCategory;
            int iRun;
            int iSymbol;
            int iLast;
            int k;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            /* The DC, as a difference from this component's previous. */
            iDiff                   = arrZigzagIn[0] - arrDcPredIo[iComponent];
            arrDcPredIo[iComponent] = arrZigzagIn[0];

            /* The symbol the DC table codes is the difference's bit count. */
            iCategory = Jpeg_MagnitudeCategory(iDiff);

            if (iCategory > JPEG_DC_CATEGORY_MAX)
            {   /* Beyond what Annex K's DC table defines.  Not reachable       */
                /* from 8-bit samples: their DC values run -1024 to 1016, so    */
                /* two differ by at most 2040, category 11, even at a divisor   */
                /* of 1.  A guard, kept because a silent bad symbol is worse    */
                /* than a named refusal.                                        */
                sReason = "JPEG: a DC difference of " + iDiff.ToString() +
                          " needs category " + iCategory.ToString() +
                          ", beyond the " + JPEG_DC_CATEGORY_MAX.ToString() +
                          " the standard table defines";
                return(false);
            }

            if (tblIn.JPEGET_arrDcSize[iCategory] == 0)
            {   /* The table defines no code for that category. */
                sReason = "JPEG: the DC Huffman table has no code for category " +
                          iCategory.ToString();
                return(false);
            }

            /* The category's code, ahead of any magnitude bits. */
            bwIo.JPEGBW_WriteBits(tblIn.JPEGET_arrDcCode[iCategory],
                                  tblIn.JPEGET_arrDcSize[iCategory]);

            if (iCategory > 0)
            {   /* Category zero means the DC is unchanged and carries no    */
                /* magnitude bits at all, which is a real and common case.   */
                bwIo.JPEGBW_WriteBits(Jpeg_MagnitudeBitsFor(iDiff, iCategory),
                                      iCategory);
            }

            /* The ACs.  Find the last non-zero first, so the loop knows where   */
            /* end-of-block belongs without looking ahead each step.             */
            iLast = 0;

            for (k = 1; k < JPEG_BLOCK_SAMPLES; k++)
            {   /* One coefficient per iteration. */
                if (arrZigzagIn[k] != 0)
                {   /* A live coefficient, so the block runs at least here. */
                    iLast = k;
                }
            }

            /* No zeroes are waiting to be counted yet. */
            iRun = 0;

            for (k = 1; k <= iLast; k++)
            {   /* One coefficient per iteration, up to the last live one. */
                if (arrZigzagIn[k] == 0)
                {   /* A zero: it joins the run rather than being coded. */
                    iRun = iRun + 1;
                    continue;
                }

                while (iRun >= JPEG_MAX_ZERO_RUN)
                {   /* A run longer than the nibble can name is emitted as   */
                    /* one or more ZRLs first.                               */
                    if (tblIn.JPEGET_arrAcSize[JPEG_AC_SYMBOL_ZRL] == 0)
                    {   /* No ZRL in the table. */
                        sReason = "JPEG: the AC Huffman table has no ZRL symbol";
                        return(false);
                    }

                    /* One ZRL pays off sixteen of the run's zeroes. */
                    bwIo.JPEGBW_WriteBits(tblIn.JPEGET_arrAcCode[JPEG_AC_SYMBOL_ZRL],
                                          tblIn.JPEGET_arrAcSize[JPEG_AC_SYMBOL_ZRL]);

                    iRun = iRun - JPEG_MAX_ZERO_RUN;
                }

                /* The symbol: the zeroes before this value, and its width. */
                iCategory = Jpeg_MagnitudeCategory(arrZigzagIn[k]);
                iSymbol   = (iRun << 4) | iCategory;

                if (iCategory > 15 || tblIn.JPEGET_arrAcSize[iSymbol] == 0)
                {   /* A symbol the standard table does not define. */
                    sReason = "JPEG: the AC Huffman table has no code for run " +
                              iRun.ToString() + " category " + iCategory.ToString();
                    return(false);
                }

                /* The symbol's code, then the value's own bits. */
                bwIo.JPEGBW_WriteBits(tblIn.JPEGET_arrAcCode[iSymbol],
                                      tblIn.JPEGET_arrAcSize[iSymbol]);
                bwIo.JPEGBW_WriteBits(
                    Jpeg_MagnitudeBitsFor(arrZigzagIn[k], iCategory), iCategory);

                /* The value ended the run. */
                iRun = 0;
            }

            if (iLast < JPEG_BLOCK_SAMPLES - 1)
            {   /* Everything past the last live coefficient is zero, and    */
                /* end-of-block says so in one symbol.  A block whose LAST   */
                /* zig-zag position is live needs no EOB, because there is   */
                /* nothing left for it to cover.                             */
                if (tblIn.JPEGET_arrAcSize[JPEG_AC_SYMBOL_EOB] == 0)
                {   /* No EOB in the table. */
                    sReason = "JPEG: the AC Huffman table has no EOB symbol";
                    return(false);
                }

                bwIo.JPEGBW_WriteBits(tblIn.JPEGET_arrAcCode[JPEG_AC_SYMBOL_EOB],
                                      tblIn.JPEGET_arrAcSize[JPEG_AC_SYMBOL_EOB]);
            }

            /* The block is on the wire. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_BuildYCbCrPlanes:                                             */
        /*                                                                    */
        /* Converts an RGB image into three separate sample planes: luma,     */
        /* then the two chroma differences.                                   */
        /*                                                                    */
        /* SEPARATE PLANES RATHER THAN INTERLEAVED SAMPLES, because that is   */
        /* what the rest of the encoder wants.  Blocks are gathered one       */
        /* component at a time, and Jpeg_LoadBlockForEncode already reads a   */
        /* plane -- so producing planes here means the grayscale path's block */
        /* loader, transform, quantiser and entropy coder are all reused      */
        /* unchanged for color.  Interleaving would have forced a second      */
        /* loader that strides by three.                                      */
        /*                                                                    */
        /* CHROMA IS STORED OFFSET BY 128, NOT CENTRED ON ZERO.  The maths    */
        /* produces a difference around zero, and the format stores it with   */
        /* 128 added so it fits an unsigned byte like every other sample.     */
        /* That matters because Jpeg_LoadBlockForEncode then subtracts 128    */
        /* from EVERY plane as its level shift -- so chroma arrives at the    */
        /* transform centred on zero again, which is where it belongs.        */
        /* Storing it centred here would double-shift it and turn a neutral   */
        /* grey into a strong color cast.                                     */
        /*                                                                    */
        /* NOTHING IS CLAMPED: the fixed-point arithmetic keeps every result  */
        /* inside 0..255 (the chroma's centre is added with a half less one,  */
        /* so a full-scale blue gives exactly 255).  A result past 255 would  */
        /* wrap to 0 -- a severe color error in the most saturated part of    */
        /* the picture -- which is why that bias is exact rather than a round */
        /* 128.5.                                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn      : an RGB image, three channels, 8-bit.              */
        /*     arrYOut    : receives width * height luma samples.             */
        /*     arrCbOut   : receives the same count of Cb samples.            */
        /*     arrCrOut   : and of Cr.                                        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void       : the three planes are filled.                      */
        /*--------------------------------------------------------------------*/

        private static void Jpeg_BuildYCbCrPlanes(IMG_clsBuffer imgIn, byte[] arrYOut,
                                                  byte[] arrCbOut, byte[] arrCrOut)
        {
            int iRed;
            int iGreen;
            int iBlue;
            int iChromaBias;
            int iCount;
            int iBase;
            int i;

            /* The buffer is tightly packed, so one index walks all of it. */
            iCount = imgIn.IMG_iWidth * imgIn.IMG_iHeight;

            /* FIXED POINT, as the IJG's jccolor.c: each share scaled by 1 <<   */
            /* JPEG_RGB_FIX_BITS, the sum shifted back.  The chroma's centre    */
            /* is added at the same scale with a half less one, which rounds    */
            /* and keeps every result inside 0..255 (a full-scale blue gives    */
            /* exactly 255), so no clamp is needed -- integer arithmetic in     */
            /* place of three double sums a pixel, the encoder's other large    */
            /* cost after the transform on a core without double SIMD.          */
            iChromaBias = (JPEG_CHROMA_CENTRE << JPEG_RGB_FIX_BITS) + JPEG_RGB_FIX_HALF - 1;

            for (i = 0; i < iCount; i++)
            {   /* One pixel per iteration: its three interleaved samples. */
                iBase = i * 3;
                iRed   = imgIn.IMG_arrSamples8[iBase];
                iGreen = imgIn.IMG_arrSamples8[iBase + 1];
                iBlue  = imgIn.IMG_arrSamples8[iBase + 2];

                /* Luma, which needs no centre added, rounded by a half. */
                arrYOut[i] = (byte)(((JPEG_RGB_FIX_Y_RED * iRed) + (JPEG_RGB_FIX_Y_GREEN * iGreen)
                                     + (JPEG_RGB_FIX_Y_BLUE * iBlue) + JPEG_RGB_FIX_HALF) >> JPEG_RGB_FIX_BITS);

                /* The chroma centre is added here and taken away again by   */
                /* the block loader's level shift.                           */
                arrCbOut[i] = (byte)(((JPEG_RGB_FIX_HALF_SHARE * iBlue) - (JPEG_RGB_FIX_CB_RED * iRed)
                                      - (JPEG_RGB_FIX_CB_GREEN * iGreen) + iChromaBias) >> JPEG_RGB_FIX_BITS);

                /* The other difference, centred the same way. */
                arrCrOut[i] = (byte)(((JPEG_RGB_FIX_HALF_SHARE * iRed) - (JPEG_RGB_FIX_CR_GREEN * iGreen)
                                      - (JPEG_RGB_FIX_CR_BLUE * iBlue) + iChromaBias) >> JPEG_RGB_FIX_BITS);
            }
        }

        /*---------------------------------------------------------------------*/
        /* JPEG_DefaultEncodeOptions:                                          */
        /*                                                                     */
        /* Builds a JPEGOPT_clsEncodeOptions carrying the documented defaults. */
        /*                                                                     */
        /* A null options argument already means the defaults, but a caller    */
        /* who wants to START from the defaults and change ONE field needs a   */
        /* way to ask what they are, rather than hard-coding them at the call  */
        /* site.                                                               */
        /*                                                                     */
        /* Not a Try function: nothing in it can be refused.  The options      */
        /* object is small, and its out-of-memory is the runtime's.            */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     None.                                                           */
        /*                                                                     */
        /* Returns:                                                            */
        /*     JPEGOPT_clsEncodeOptions : quality JPEG_QUALITY_DEFAULT, no     */
        /*                                chroma subsampling                   */
        /*                                (JPEG_SUBSAMPLE_444).                */
        /*---------------------------------------------------------------------*/

        public static JPEGOPT_clsEncodeOptions JPEG_DefaultEncodeOptions()
        {
            JPEGOPT_clsEncodeOptions optNew;

            /* A new object each time, so a caller's change stays its own. */
            optNew = new JPEGOPT_clsEncodeOptions();

            /* The documented defaults. */
            optNew.JPEGOPT_iQuality     = JPEG_QUALITY_DEFAULT;
            optNew.JPEGOPT_iSubsampling = JPEG_SUBSAMPLE_444;

            /* The same settings a null options argument selects. */
            return(optNew);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_TryResolveSamplingFactors:                                    */
        /*                                                                    */
        /* Turns a requested subsampling mode into the per-component          */
        /* horizontal and vertical sampling factors the frame header carries. */
        /*                                                                    */
        /* THE FACTORS ARE RELATIVE, NOT ABSOLUTE, which is the thing about   */
        /* this corner of the format most easily got backwards.  Luma is      */
        /* given the LARGER factor and chroma 1x1; the ratio between them is  */
        /* what says the chroma planes are smaller.  4:2:0 is luma 2x2, not   */
        /* chroma 0.5 -- there is no way to express a fraction, so the        */
        /* reduction is written as luma being sampled more often.  Inverting  */
        /* this produces a file whose chroma is sampled MORE often than its   */
        /* luma -- legal, but the opposite of what was asked.                 */
        /*                                                                    */
        /* A GRAYSCALE IMAGE CANNOT BE SUBSAMPLED and asking is refused       */
        /* rather than ignored.  There is no chroma to reduce, so honouring   */
        /* the request would mean writing a 2x2 luma factor with no second    */
        /* component to be larger THAN -- a factor that says nothing, since a */
        /* lone component's scan is walked one block at a time whatever its   */
        /* factor.  Refusing names the contradiction instead of silently      */
        /* producing it.                                                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iSubsampling : JPEG_SUBSAMPLE_444, _422 or _420.               */
        /*     iComponents  : 1 or 3.                                         */
        /*     arrHOut      : receives one horizontal factor per component.   */
        /*     arrVOut      : and one vertical.                               */
        /*     sReason      : receives the cause when the return is false.    */
        /*                                                                    */
        /* Two new arrays are handed back.                                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when the request is coherent; false for an */
        /*                    unknown mode or a grayscale image asked to      */
        /*                    subsample, both arrays then null.               */
        /*--------------------------------------------------------------------*/

        private static bool Jpeg_TryResolveSamplingFactors(int iSubsampling,
                                                           int iComponents,
                                                           out int[] arrHOut,
                                                           out int[] arrVOut,
                                                           out string sReason)
        {
            int iLumaH;
            int iLumaV;
            int c;

            /* Fail closed: no factors unless the request passes below. */
            arrHOut = null;
            arrVOut = null;
            sReason = "";

            if (iSubsampling == JPEG_SUBSAMPLE_444)
            {   /* Every component sampled equally. */
                iLumaH = 1;
                iLumaV = 1;
            }
            else if (iSubsampling == JPEG_SUBSAMPLE_422)
            {   /* Chroma halved horizontally only. */
                iLumaH = 2;
                iLumaV = 1;
            }
            else if (iSubsampling == JPEG_SUBSAMPLE_420)
            {   /* Chroma halved on both axes. */
                iLumaH = 2;
                iLumaV = 2;
            }
            else
            {   /* A mode this library does not define. */
                sReason = "JPEG: subsampling mode " + iSubsampling.ToString() +
                          " is not one of JPEG_SUBSAMPLE_444, _422 or _420";
                return(false);
            }

            if (iComponents == 1 && iSubsampling != JPEG_SUBSAMPLE_444)
            {   /* A grayscale image asked to subsample: refused, as it has no   */
                /* chroma to reduce.                                             */
                sReason = "JPEG: a grayscale image has no chroma to subsample, " +
                          "so only JPEG_SUBSAMPLE_444 is meaningful for it";
                return(false);
            }

            /* One factor pair per component. */
            arrHOut = new int[iComponents];
            arrVOut = new int[iComponents];

            /* Component 0 is luma and carries the larger factor; every   */
            /* chroma component is 1x1 against it.                        */
            arrHOut[0] = iLumaH;
            arrVOut[0] = iLumaV;

            for (c = 1; c < iComponents; c++)
            {   /* One chroma component per iteration. */
                arrHOut[c] = 1;
                arrVOut[c] = 1;
            }

            /* Factors a frame header can carry and an MCU walk can use. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* Jpeg_DownsamplePlane:                                               */
        /*                                                                     */
        /* Reduces a full-resolution plane by averaging each iHs by iVs group  */
        /* of samples into one.                                                */
        /*                                                                     */
        /* AVERAGING, NOT POINT SAMPLING, and that is the whole substance of   */
        /* this function.  Taking every other sample is a one-line             */
        /* alternative that keeps one sample of each group rather than folding */
        /* the group in, so chroma edges can alias -- a red-to-blue boundary   */
        /* can pick up a staircase that was never in the source.               */
        /* libjpeg-turbo's jcsample.c averages too (h2v2_downsample), with an  */
        /* alternating rounding bias where this adds half the divisor.         */
        /*                                                                     */
        /* THE SOURCE COORDINATES ARE CLAMPED, not skipped, for the group      */
        /* that hangs off the right or bottom edge.  An odd-width image at     */
        /* 4:2:0 has a final chroma column whose group is half outside the     */
        /* picture; clamping repeats the last real sample, which is the same   */
        /* choice Jpeg_LoadBlockForEncode makes for the same reason.           */
        /* Averaging in a zero instead would pull chroma toward its            */
        /* zero-coded extreme at a partial edge -- an effect invisible on the  */
        /* even sizes a casual test uses.                                      */
        /*                                                                     */
        /* THE ROUNDING ADDS HALF THE DIVISOR before dividing, so a group      */
        /* averaging 127.5 becomes 128 rather than 127.  Truncating instead    */
        /* would bias every sample downward, by up to (iDivisor-1)/iDivisor of */
        /* a count -- three quarters for a 2x2 group (a sum of 511 gives 127   */
        /* where 127.75 was wanted) -- which across a plane can be a faint     */
        /* color cast.                                                         */
        /*                                                                     */
        /* Not a Try function: every dimension is derived from the frame       */
        /* geometry, which was validated before any of this ran.               */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrFullIn : the full-resolution plane.                          */
        /*     iFullW    : its width in samples.                               */
        /*     iFullH    : its height.                                         */
        /*     iHs       : how many source columns make one output column.     */
        /*     iVs       : how many source rows make one output row.           */
        /*     arrOut    : receives iOutW by iOutH samples.                    */
        /*     iOutW     : the reduced width.                                  */
        /*     iOutH     : the reduced height.                                 */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void      : the reduced plane is filled.                        */
        /*---------------------------------------------------------------------*/

        private static void Jpeg_DownsamplePlane(byte[] arrFullIn, int iFullW,
                                                 int iFullH, int iHs, int iVs,
                                                 byte[] arrOut, int iOutW,
                                                 int iOutH)
        {
            int iSum;
            int iDivisor;
            int iSourceX;
            int iSourceY;
            int x;
            int y;
            int iDx;
            int iDy;

            /* A group always counts this many samples, clamped ones included. */
            iDivisor = iHs * iVs;

            for (y = 0; y < iOutH; y++)
            {   /* One output row per iteration. */
                for (x = 0; x < iOutW; x++)
                {   /* One output sample per iteration: its group's sum. */
                    iSum = 0;

                    for (iDy = 0; iDy < iVs; iDy++)
                    {   /* One source row of the group. */
                        iSourceY = (y * iVs) + iDy;

                        if (iSourceY >= iFullH)
                        {   /* Past the bottom: repeat the last real row. */
                            iSourceY = iFullH - 1;
                        }

                        for (iDx = 0; iDx < iHs; iDx++)
                        {   /* One source column of the group. */
                            iSourceX = (x * iHs) + iDx;

                            if (iSourceX >= iFullW)
                            {   /* Past the right: repeat the last column. */
                                iSourceX = iFullW - 1;
                            }

                            /* This sample joins the group's sum. */
                            iSum = iSum +
                                   (int)arrFullIn[(iSourceY * iFullW) + iSourceX];
                        }
                    }

                    /* Half the divisor rounds to nearest instead of down. */
                    arrOut[(y * iOutW) + x] =
                        (byte)((iSum + (iDivisor / 2)) / iDivisor);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_WriteMarkerSegments:                                          */
        /*                                                                    */
        /* Writes everything before the entropy data: SOI, a JFIF APP0, the   */
        /* quantisation tables (one for gray, two for color), the frame       */
        /* header, the Huffman tables (luma's DC and AC, and chroma's two     */
        /* more for color) and the scan header.                               */
        /*                                                                    */
        /* THE DQT IS WRITTEN IN ZIG-ZAG ORDER while the table is HELD in     */
        /* natural order, and that conversion happens here and nowhere else.  */
        /* The format defines the segment's 64 bytes as the zig-zag sequence; */
        /* the quantiser wants natural indexing.  Getting this backwards      */
        /* produces a file whose own decoder undoes the wrong divisor per     */
        /* coefficient -- an image that is recognisable and wrong in a way    */
        /* that looks like a transform bug.  A correctly scattering decoder   */
        /* does not cancel a wrong write permutation, so this library's own   */
        /* round trip can expose it too.                                      */
        /*                                                                    */
        /* A SEGMENT'S DECLARED LENGTH INCLUDES ITS OWN TWO BYTES, the same   */
        /* trap the decoder above documents from the other side.              */
        /*                                                                    */
        /* ONE COMPONENT OR THREE, and the shape follows from that alone.     */
        /* A grayscale file carries one DQT, two DHTs and a one-component     */
        /* SOF and SOS; a color one carries two DQTs, four DHTs and three     */
        /* components, with the sampling factors the caller asked for.        */
        /* Everything else is identical, which is why this is one             */
        /* function with a count rather than two that would drift.            */
        /*                                                                    */
        /* THE COMPONENT IDS ARE 1, 2, 3.  The decoder treats ids 'R', 'G',   */
        /* 'B' as meaning raw RGB (Jpeg_IsRawRgb), so writing those here      */
        /* would make our own reader skip the color transform on our own      */
        /* file.                                                              */
        /*                                                                    */
        /* THE SAMPLING FACTORS ARE PASSED IN rather than assumed to be 1x1.  */
        /* They are the ONLY thing in the header that tells a decoder the     */
        /* chroma planes are smaller than the image, so a file whose factors  */
        /* say 1x1 while its scan carries subsampled data is decoded with     */
        /* the wrong block layout: a decoder reads one block per component    */
        /* per MCU where the file wrote more.  The result can be scrambled    */
        /* or incomplete; its exact appearance is not fixed.                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut          : the file under construction.                  */
        /*     iWidth         : image width in pixels.                        */
        /*     iHeight        : image height.                                 */
        /*     iComponents    : 1 for grayscale, 3 for color.                 */
        /*     arrQuantLuma   : the luma quantisation table, NATURAL order.   */
        /*     arrQuantChroma : the chroma one, or null when grayscale.       */
        /*     arrH           : per-component horizontal sampling factor.     */
        /*     arrV           : per-component vertical sampling factor.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the segments are written.  A full fixed writer throws   */
        /*            InvalidOperationException from the write it cannot      */
        /*            take.                                                   */
        /*--------------------------------------------------------------------*/
        private static void Jpeg_WriteMarkerSegments(BYTEW_clsWriter bwOut, int iWidth,
                                                     int iHeight, int iComponents,
                                                     int[] arrQuantLuma,
                                                     int[] arrQuantChroma,
                                                     int[] arrH, int[] arrV)
        {
            int iTable;
            int c;

            /* SOI. */
            bwOut.BYTEW_WriteU8(0xFF);
            bwOut.BYTEW_WriteU8(JPEG_MARKER_SOI);

            /* APP0, the JFIF identity, so a reader takes the file as YCbCr    */
            /* (Jpeg_IsRawRgb's own test).  Its 16 declared bytes, in order:   */
            /* the length, the tag "JFIF" with its terminator, version 1.1,    */
            /* density units 0 so the 1:1 ratio is all that is meant, and a    */
            /* thumbnail of 0 by 0.                                            */
            bwOut.BYTEW_WriteU8(0xFF);
            bwOut.BYTEW_WriteU8(JPEG_MARKER_APP0);
            bwOut.BYTEW_WriteU16BE(16);
            bwOut.BYTEW_WriteU8(0x4A);
            bwOut.BYTEW_WriteU8(0x46);
            bwOut.BYTEW_WriteU8(0x49);
            bwOut.BYTEW_WriteU8(0x46);
            bwOut.BYTEW_WriteU8(0x00);
            bwOut.BYTEW_WriteU8(1);
            bwOut.BYTEW_WriteU8(1);
            bwOut.BYTEW_WriteU8(0);
            bwOut.BYTEW_WriteU16BE(1);
            bwOut.BYTEW_WriteU16BE(1);
            bwOut.BYTEW_WriteU8(0);
            bwOut.BYTEW_WriteU8(0);

            /* DQT: one table for grayscale, two for color. */
            Jpeg_WriteDqtSegment(bwOut, 0, arrQuantLuma);

            if (iComponents == 3)
            {   /* Chroma gets its own, much coarser table. */
                Jpeg_WriteDqtSegment(bwOut, 1, arrQuantChroma);
            }

            /* SOF0: baseline, 8-bit, whatever the sampling factors say. */
            bwOut.BYTEW_WriteU8(0xFF);
            bwOut.BYTEW_WriteU8(JPEG_MARKER_SOF0);
            bwOut.BYTEW_WriteU16BE(2 + 1 + 2 + 2 + 1 + (3 * iComponents));
            bwOut.BYTEW_WriteU8(JPEG_SUPPORTED_PRECISION);

            /* HEIGHT BEFORE WIDTH.  The only field order in this library    */
            /* that is not width-first, and invisible on a square image.     */
            /* Each fits its 16 bits: every encode entry refuses a side      */
            /* past JPEG_SOF_MAX_SIDE (Jpeg_TryPlanEncode) before anything   */
            /* is written.                                                   */
            bwOut.BYTEW_WriteU16BE(iHeight);
            bwOut.BYTEW_WriteU16BE(iWidth);

            /* How many descriptors follow. */
            bwOut.BYTEW_WriteU8(iComponents);

            for (c = 0; c < iComponents; c++)
            {   /* One three-byte descriptor per component. */
                if (c == 0)
                {   /* Luma uses quantisation table 0. */
                    iTable = 0;
                }
                else
                {   /* Both chroma planes share table 1. */
                    iTable = 1;
                }

                /* The id: 1, 2, 3 by position. */
                bwOut.BYTEW_WriteU8(c + 1);

                /* Horizontal factor in the high nibble, vertical in the low. */
                bwOut.BYTEW_WriteU8(((arrH[c] & 0x0F) << 4) | (arrV[c] & 0x0F));

                /* The quantisation table chosen above. */
                bwOut.BYTEW_WriteU8(iTable);
            }

            /* The Huffman tables, written from the same arrays the encoder's   */
            /* own codes were expanded from -- so the file and the encoder      */
            /* cannot disagree about them.                                      */
            Jpeg_WriteDhtSegment(bwOut, 0x00, JPEG_arrDcLumaBits,
                                 JPEG_arrDcLumaVals);
            Jpeg_WriteDhtSegment(bwOut, 0x10, JPEG_arrAcLumaBits,
                                 JPEG_arrAcLumaVals);

            if (iComponents == 3)
            {   /* Chroma's own pair, at table id 1 in each class. */
                Jpeg_WriteDhtSegment(bwOut, 0x01, JPEG_arrDcChromaBits,
                                     JPEG_arrDcChromaVals);
                Jpeg_WriteDhtSegment(bwOut, 0x11, JPEG_arrAcChromaBits,
                                     JPEG_arrAcChromaVals);
            }

            /* SOS: every component, then the three baseline bytes 0, 63, 0   */
            /* that say "every coefficient, no successive approximation".     */
            bwOut.BYTEW_WriteU8(0xFF);
            bwOut.BYTEW_WriteU8(JPEG_MARKER_SOS);
            bwOut.BYTEW_WriteU16BE(2 + 1 + (2 * iComponents) + 3);
            bwOut.BYTEW_WriteU8(iComponents);

            for (c = 0; c < iComponents; c++)
            {   /* One two-byte selector pair per component. */
                if (c == 0)
                {   /* Luma selects id 0 in both classes. */
                    iTable = 0x00;
                }
                else
                {   /* Chroma selects id 1 in both: DC high nibble, AC low. */
                    iTable = 0x11;
                }

                /* The id, matching SOF, and the selector byte. */
                bwOut.BYTEW_WriteU8(c + 1);
                bwOut.BYTEW_WriteU8(iTable);
            }

            /* Ss 0, Se 63, and one byte holding Ah and Al, both zero. */
            bwOut.BYTEW_WriteU8(0);
            bwOut.BYTEW_WriteU8(JPEG_MAX_SPECTRAL);
            bwOut.BYTEW_WriteU8(0);
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_WriteDqtSegment:                                              */
        /*                                                                    */
        /* Writes one quantisation table, converting it from the natural      */
        /* order the encoder holds into the zig-zag order the format defines. */
        /*                                                                    */
        /* ONE FUNCTION FOR BOTH TABLES, because a second inline copy of the  */
        /* zig-zag conversion is exactly the duplication that eventually      */
        /* disagrees with itself.  A copy that drifted would write divisors   */
        /* into the wrong slots, and any decoder -- this library's own among  */
        /* them -- reading them in the format's order would dequantise with   */
        /* divisors the encoder never used.                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut      : the file under construction.                      */
        /*     iTableId   : 0 for luma, 1 for chroma.                         */
        /*     arrQuantIn : the table, NATURAL order.                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the segment is written.  A full fixed writer throws     */
        /*            InvalidOperationException from the write it cannot      */
        /*            take.                                                   */
        /*--------------------------------------------------------------------*/
        private static void Jpeg_WriteDqtSegment(BYTEW_clsWriter bwOut, int iTableId,
                                                 int[] arrQuantIn)
        {
            int i;

            /* The marker, and a length of itself, the spec byte and 64 entries. */
            bwOut.BYTEW_WriteU8(0xFF);
            bwOut.BYTEW_WriteU8(JPEG_MARKER_DQT);
            bwOut.BYTEW_WriteU16BE(2 + 1 + JPEG_BLOCK_SAMPLES);

            /* Precision 0 means 8-bit entries; the id is the low nibble. */
            bwOut.BYTEW_WriteU8(iTableId & 0x0F);

            for (i = 0; i < JPEG_BLOCK_SAMPLES; i++)
            {   /* The segment carries the table in ZIG-ZAG order. */
                bwOut.BYTEW_WriteU8(arrQuantIn[(int)JPEG_arrDezigzag[i]]);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Jpeg_WriteDhtSegment:                                              */
        /*                                                                    */
        /* Writes one DHT segment from a BITS / VALS specification table.     */
        /*                                                                    */
        /* THE SEGMENT CARRIES THE SPECIFICATION TABLE, NOT THE EXPANDED      */
        /* CODES, and that is the format's design rather than an economy: a   */
        /* decoder rebuilds the codes canonically from the counts, which is   */
        /* the trap the decoder above documents on the reading side.  So      */
        /* the bytes written here are literally the Annex K arrays.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut    : the file under construction.                        */
        /*     iTcTh    : class in the high nibble, table id in the low.      */
        /*     arrBits  : sixteen counts.                                     */
        /*     arrVals  : the symbols, in code order; the symbol count is     */
        /*                the array's own length.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the segment is written.  A full fixed writer throws     */
        /*            InvalidOperationException from the write it cannot      */
        /*            take.                                                   */
        /*--------------------------------------------------------------------*/
        private static void Jpeg_WriteDhtSegment(BYTEW_clsWriter bwOut, int iTcTh,
                                                 byte[] arrBits, byte[] arrVals)
        {
            int i;

            /* The marker, the length counting itself, and the class and id. */
            bwOut.BYTEW_WriteU8(0xFF);
            bwOut.BYTEW_WriteU8(JPEG_MARKER_DHT);
            bwOut.BYTEW_WriteU16BE(2 + 1 + JPEG_HUFFMAN_LENGTHS + arrVals.Length);
            bwOut.BYTEW_WriteU8(iTcTh);

            for (i = 0; i < JPEG_HUFFMAN_LENGTHS; i++)
            {   /* The sixteen length counts. */
                bwOut.BYTEW_WriteU8((int)arrBits[i]);
            }

            for (i = 0; i < arrVals.Length; i++)
            {   /* Then the symbols they name. */
                bwOut.BYTEW_WriteU8((int)arrVals[i]);
            }
        }

        /*---------------------------------------------------------------------*/
        /* Jpeg_TryPlanEncode:                                                 */
        /*                                                                     */
        /* The checks and the geometry an encode needs, shared by the sizing   */
        /* function and the buffer form -- and through them by JPEG_TryEncode, */
        /* their cover -- so none can disagree: the request validated (each    */
        /* refusal worded for what it refuses), the quality and sampling       */
        /* factors resolved, the MCU grid counted and a reduced chroma plane's */
        /* size worked out (0 when there is none: grayscale, or 4:4:4, where   */
        /* the full planes are used as they stand).                            */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn         : the image; null throws: a caller bug.           */
        /*     optIn         : encode options, or null for the defaults.       */
        /*     iQuality      : the resolved quality.                           */
        /*     arrH          : each component's horizontal factor.             */
        /*     arrV          : each component's vertical factor.               */
        /*     iMcuCountX    : MCUs across, the last partial one counted.      */
        /*     iMcuCountY    : MCUs down, likewise.                            */
        /*     iChromaWidth  : a reduced chroma plane's width, or 0.           */
        /*     iChromaHeight : its height, or 0.                               */
        /*     sReason       : the cause when the return is false.             */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool : true when the request can be encoded; false with the     */
        /*            reason set when it cannot.  A null image throws          */
        /*            ArgumentNullException.                                   */
        /*---------------------------------------------------------------------*/
        private static bool Jpeg_TryPlanEncode(IMG_clsBuffer imgIn, JPEGOPT_clsEncodeOptions optIn,
                                               out int iQuality, out int[] arrH, out int[] arrV,
                                               out int iMcuCountX, out int iMcuCountY,
                                               out int iChromaWidth, out int iChromaHeight,
                                               out string sReason)
        {
            int iSubsampling;

            /* Nothing planned until every check passes. */
            iQuality      = JPEG_QUALITY_DEFAULT;
            arrH          = null;
            arrV          = null;
            iMcuCountX    = 0;
            iMcuCountY    = 0;
            iChromaWidth  = 0;
            iChromaHeight = 0;

            if (imgIn == null)
            {   /* A null image is a CALLER bug, not malformed data, so it   */
                /* throws rather than returning a reason string.             */
                throw new ArgumentNullException("imgIn");
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgIn, out sReason))
            {   /* A buffer whose fields contradict each other. */
                return(false);
            }

            if (imgIn.IMG_iBitsPerSample != 8)
            {   /* Baseline JPEG is an 8-bit format: this encoder writes an   */
                /* 8-bit SOF0, and narrowing 16-bit samples silently would    */
                /* lose the caller's data, so that conversion is theirs to    */
                /* ask for.                                                   */
                sReason = "JPEG: encoding needs 8-bit samples, but this buffer " +
                          "holds " + imgIn.IMG_iBitsPerSample.ToString() +
                          "-bit; convert it first";
                return(false);
            }

            if (imgIn.IMG_iChannels != 1 && imgIn.IMG_iChannels != 3)
            {   /* Two channels is grey-plus-alpha and four is RGBA, and this   */
                /* encoder writes no alpha.  Dropping it silently would be a    */
                /* lossy narrowing; a caller who wants it says so with          */
                /* IMG_TryConvertChannels.                                      */
                sReason = "JPEG: encoding needs 1 channel (grayscale) or 3 " +
                          "(color), but this buffer has " +
                          imgIn.IMG_iChannels.ToString() +
                          "; JPEG cannot carry an alpha channel";
                return(false);
            }

            if (imgIn.IMG_iWidth > JPEG_SOF_MAX_SIDE || imgIn.IMG_iHeight > JPEG_SOF_MAX_SIDE)
            {   /* A side SOF's 16-bit height and width cannot hold.  The      */
                /* buffer allows far larger, and writing it would keep only    */
                /* the low 16 bits: a header naming another size over data     */
                /* coded for this one, which decodes wrong and says nothing.   */
                sReason = "JPEG: the image is " + imgIn.IMG_iWidth.ToString() + " x " +
                          imgIn.IMG_iHeight.ToString() + ", but a JPEG side can be at most " +
                          JPEG_SOF_MAX_SIDE.ToString() + " pixels";
                return(false);
            }

            /* The quality: an explicit one, else the default.  Null options   */
            /* or an unset field keep the default set above, so a caller can   */
            /* build the options for its other field alone.                    */
            if (optIn != null && optIn.JPEGOPT_iQuality != 0)
            {   /* An explicit quality, clamped inside the scaler. */
                iQuality = optIn.JPEGOPT_iQuality;
            }

            /* The subsampling: none without options -- the one mode that      */
            /* adds no chroma-reduction loss -- else the caller's, validated   */
            /* next.                                                           */
            iSubsampling = JPEG_SUBSAMPLE_444;

            if (optIn != null)
            {   /* Whatever the caller named. */
                iSubsampling = optIn.JPEGOPT_iSubsampling;
            }

            if (!Jpeg_TryResolveSamplingFactors(iSubsampling, imgIn.IMG_iChannels, out arrH, out arrV, out sReason))
            {   /* A subsampling mode that does not exist, or one asked of a   */
                /* grayscale image.                                            */
                return(false);
            }

            /* The MCU grid, sized by the maxima (the first component's   */
            /* factors) and rounded up so the last partial MCU is still   */
            /* coded.                                                     */
            iMcuCountX = (imgIn.IMG_iWidth + (8 * arrH[0]) - 1) / (8 * arrH[0]);
            iMcuCountY = (imgIn.IMG_iHeight + (8 * arrV[0]) - 1) / (8 * arrV[0]);

            if (imgIn.IMG_iChannels == 3 && (arrH[1] != arrH[0] || arrV[1] != arrV[0]))
            {   /* Reduced chroma: the plane scaled by the factors' ratio,    */
                /* rounded UP, since a half-resolution plane of an odd side   */
                /* still needs the odd sample.                                */
                iChromaWidth  = ((imgIn.IMG_iWidth * arrH[1]) + arrH[0] - 1) / arrH[0];
                iChromaHeight = ((imgIn.IMG_iHeight * arrV[1]) + arrV[0] - 1) / arrV[0];
            }

            /* The request can be encoded. */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* JPEG_TryEncodeSizes:                                                 */
        /*                                                                      */
        /* The sizes JPEG_TryEncodeInto's buffers must have for an image and    */
        /* options -- allocate at least the plane sizes.  The output's is a     */
        /* PROVABLE bound, not an estimate: an 8 x 8 block codes at most 64     */
        /* symbols of at most 16 code bits and 11 magnitude bits, 216 bytes,    */
        /* doubled for the zero byte stuffed after every 0xFF, so               */
        /* JPEG_ENCODE_BLOCK_BOUND bytes a block, plus JPEG_ENCODE_HEADER_BOUND */
        /* for the markers and tables.                                          */
        /* An output buffer that size always holds the file; a smaller one      */
        /* may be passed and holds it when the file fits (JPEG_TryEncodeInto).  */
        /* A bound past the largest array is refused, though a compressible     */
        /* image might fit one: no buffer could be promised to hold it.         */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     imgIn        : the image; null throws ArgumentNullException.     */
        /*     optIn        : encode options, or null for the defaults.         */
        /*     iPlaneBytes  : each full color plane's size; 0 for grayscale.    */
        /*     iChromaBytes : each reduced chroma plane's size; 0 for none.     */
        /*     iOutputBytes : an output buffer size that always suffices.       */
        /*     sReason      : the cause when the return is false.               */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool : true when the image can be encoded and the sizes are      */
        /*            set; false, the sizes 0, with the reason set.             */
        /*----------------------------------------------------------------------*/
        public static bool JPEG_TryEncodeSizes(IMG_clsBuffer imgIn, JPEGOPT_clsEncodeOptions optIn,
                                               out int iPlaneBytes, out int iChromaBytes,
                                               out int iOutputBytes, out string sReason)
        {
            int[] arrH;
            int[] arrV;
            int   iQuality;
            int   iMcuCountX;
            int   iMcuCountY;
            int   iChromaWidth;
            int   iChromaHeight;
            long  lBlocks;
            long  lOutput;
            int   c;

            /* Nothing sized until the plan holds. */
            iPlaneBytes  = 0;
            iChromaBytes = 0;
            iOutputBytes = 0;

            if (!Jpeg_TryPlanEncode(imgIn, optIn, out iQuality, out arrH, out arrV, out iMcuCountX, out iMcuCountY,
                                    out iChromaWidth, out iChromaHeight, out sReason))
            {   /* A request the encoder refuses. */
                return(false);
            }

            /* The blocks every MCU carries, over the whole grid, in a long. */
            lBlocks = 0;

            for (c = 0; c < imgIn.IMG_iChannels; c++)
            {   /* One component per iteration: its h x v blocks per MCU. */
                lBlocks = lBlocks + (long)arrH[c] * (long)arrV[c];
            }

            lBlocks = lBlocks * (long)iMcuCountX * (long)iMcuCountY;
            lOutput = (long)JPEG_ENCODE_HEADER_BOUND + lBlocks * (long)JPEG_ENCODE_BLOCK_BOUND;

            if (lOutput > (long)int.MaxValue)
            {   /* A bound past any array: too large to promise a buffer for. */
                sReason = "JPEG: the encoded data of this image could pass the largest array";
                return(false);
            }

            /* The plane sizes, for color only. */
            if (imgIn.IMG_iChannels == 3)
            {   /* Color: three full planes (validated images keep width x   */
                /* height in range); reduced chroma when subsampled.         */
                iPlaneBytes  = imgIn.IMG_iWidth * imgIn.IMG_iHeight;
                iChromaBytes = iChromaWidth * iChromaHeight;
            }

            /* The output figure. */
            iOutputBytes = (int)lOutput;

            /* The buffers' sizes are set. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* JPEG_TryEncodeIntoWindow:                                           */
        /*                                                                     */
        /* JPEG_TryEncode's work into the CALLER's buffers, so a hot path      */
        /* (a screen camera encoding every changed frame) allocates nothing    */
        /* sized by the image.  Each plane buffer is the size                  */
        /* JPEG_TryEncodeSizes states OR LARGER; a shorter one is refused.     */
        /* For a grayscale image the plane buffers are not used (its samples   */
        /* are its luma plane), and at 4:4:4 the reduced chroma buffers are    */
        /* not used; those may be null.  The OUTPUT's size cannot be known     */
        /* before the encode, so any output buffer is taken: one of the stated */
        /* bound always holds the file, and a smaller one holds it when it     */
        /* fits; when it does not, the encode is refused with bOverflow set,   */
        /* so a caller can retry with a larger buffer (the cover does).  The   */
        /* output goes into the caller's WINDOW of arrOut -- iOutCapacity      */
        /* bytes from iOutOffset -- through a                                  */
        /* writer that never grows (BYTEW_OverWindow), so nothing outside the  */
        /* window is touched.  The scaled tables and the block's three small   */
        /* work arrays are still made here: a few hundred bytes, not sized by  */
        /* the image.  JPEG_TryEncodeInto is the cover below, which keeps the  */
        /* signature without a window and encodes over the whole of arrOut.    */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn        : the image to encode; null throws                 */
        /*                    ArgumentNullException.                           */
        /*     optIn        : encode options, or null for the defaults.        */
        /*     arrFullY     : the luma plane's buffer (color only).            */
        /*     arrFullCb    : the full Cb plane's buffer (color only).         */
        /*     arrFullCr    : the full Cr plane's buffer (color only).         */
        /*     arrCb        : the reduced Cb plane's buffer (subsampled only). */
        /*     arrCr        : the reduced Cr plane's buffer (subsampled only). */
        /*     arrOut       : the output buffer; null is refused.              */
        /*     iOutOffset   : where in it the file starts.                     */
        /*     iOutCapacity : how many bytes from there it may use, any        */
        /*                    number; the window must lie inside arrOut.       */
        /*     iOutLength   : the JPEG's length from iOutOffset; 0 on failure. */
        /*     bOverflow    : true when the refusal is only that the file did  */
        /*                    not fit the window.                              */
        /*     sReason      : the cause when the return is false.              */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool : true when a complete JPEG is in the window; false with   */
        /*            the reason, and bOverflow true when the window was too   */
        /*            small (a write past it throws inside and is caught).     */
        /*---------------------------------------------------------------------*/
        public static bool JPEG_TryEncodeIntoWindow(IMG_clsBuffer imgIn, JPEGOPT_clsEncodeOptions optIn,
                                                    byte[] arrFullY, byte[] arrFullCb, byte[] arrFullCr,
                                                    byte[] arrCb, byte[] arrCr, byte[] arrOut, int iOutOffset,
                                                    int iOutCapacity, out int iOutLength, out bool bOverflow,
                                                    out string sReason)
        {
            BYTEW_clsWriter         bwOut;
            JPEGBW_clsBitWriter     bwBits;
            JPEGET_clsEncoderTables tblUse;
            byte[][]                arrPlanes;
            byte[]                  arrFullUse;
            byte[]                  arrReducedUse;
            int[]                   arrBlock;
            int[]                   arrZigzag;
            int[]                   arrQuant;
            int[]                   arrQuantChroma;
            int[]                   arrQuantUse;
            int[]                   arrDcPred;
            int[]                   arrH;
            int[]                   arrV;
            int[]                   arrPlaneWidth;
            int[]                   arrPlaneHeight;
            int                     iPlaneBytes;
            int                     iChromaBytes;
            int                     iOutputBytes;
            int                     iQuality;
            int                     iMcuCountX;
            int                     iMcuCountY;
            int                     iChromaWidth;
            int                     iChromaHeight;
            int                     iComponents;
            int                     iBlockX;
            int                     iBlockY;
            int                     c;
            int                     x;
            int                     y;

            /* Fail closed: no length unless the encode reaches its end, and no   */
            /* overflow unless the output is what stops it.                       */
            iOutLength = 0;
            bOverflow  = false;

            if (!JPEG_TryEncodeSizes(imgIn, optIn, out iPlaneBytes, out iChromaBytes, out iOutputBytes, out sReason))
            {   /* A request the encoder refuses. */
                return(false);
            }

            if (arrOut == null)
            {   /* No output buffer at all: a caller bug, refused before any work. */
                sReason = "JPEG: no output buffer (up to " + iOutputBytes.ToString() + " bytes may be needed)";
                return(false);
            }

            /* The window inside the array, its end summed in long so a large   */
            /* offset and capacity cannot wrap past int and pass as small.      */
            if (iOutOffset < 0 || iOutCapacity < 0 ||
                ((long)iOutOffset + (long)iOutCapacity) > (long)arrOut.Length)
            {   /* The output window is not inside the caller's array: refused. */
                sReason = "JPEG: the output window does not lie inside its buffer";
                return(false);
            }

            if ((iPlaneBytes > 0 && (arrFullY == null || arrFullY.Length < iPlaneBytes || arrFullCb == null
                    || arrFullCb.Length < iPlaneBytes || arrFullCr == null || arrFullCr.Length < iPlaneBytes))
                || (iChromaBytes > 0 && (arrCb == null || arrCb.Length < iChromaBytes || arrCr == null
                    || arrCr.Length < iChromaBytes)))
            {   /* A plane buffer shorter than JPEG_TryEncodeSizes says: refused, the sizes named. */
                sReason = "JPEG: a plane buffer is too small (planes " + iPlaneBytes.ToString() +
                          ", chroma " + iChromaBytes.ToString() + " bytes needed)";
                return(false);
            }

            /* The plan again for its geometry.  The sizing passed it and it    */
            /* allocates nothing, so it cannot refuse here; its answer is not   */
            /* tested, and the components follow.                               */
            Jpeg_TryPlanEncode(imgIn, optIn, out iQuality, out arrH, out arrV, out iMcuCountX, out iMcuCountY,
                               out iChromaWidth, out iChromaHeight, out sReason);
            iComponents = imgIn.IMG_iChannels;

            /* The tables, small and not sized by the image. */
            arrQuant       = Jpeg_ScaleQuantTable(JPEG_arrQuantLumaBase, iQuality);
            arrQuantChroma = null;

            if (iComponents == 3)
            {   /* Color needs the chroma table as well. */
                arrQuantChroma = Jpeg_ScaleQuantTable(JPEG_arrQuantChromaBase, iQuality);
            }

            /* The planes, each at ITS OWN size, in the caller's buffers.  A      */
            /* subsampled chroma plane is genuinely smaller than the image --     */
            /* that is the point of subsampling -- its sides the image's scaled   */
            /* by the factors' ratio and rounded UP (the plan did it), since a    */
            /* half-resolution plane of an odd-width image still needs the odd    */
            /* sample.                                                            */
            arrPlanes      = new byte[iComponents][];
            arrPlaneWidth  = new int[iComponents];
            arrPlaneHeight = new int[iComponents];

            if (iComponents == 1)
            {   /* Grayscale: the image's samples ARE the luma plane. */
                arrPlanes[0]      = imgIn.IMG_arrSamples8;
                arrPlaneWidth[0]  = imgIn.IMG_iWidth;
                arrPlaneHeight[0] = imgIn.IMG_iHeight;
            }
            else
            {   /* Color: the full planes made in the caller's buffers, then the chroma pair reduced if asked. */
                Jpeg_BuildYCbCrPlanes(imgIn, arrFullY, arrFullCb, arrFullCr);
                arrPlanes[0]      = arrFullY;
                arrPlaneWidth[0]  = imgIn.IMG_iWidth;
                arrPlaneHeight[0] = imgIn.IMG_iHeight;

                for (c = 1; c < iComponents; c++)
                {   /* One chroma plane per iteration: the full one at 4:4:4, else reduced into the caller's. */
                    if (c == 1)
                    {   /* Cb: its full plane and its reduced buffer. */
                        arrFullUse    = arrFullCb;
                        arrReducedUse = arrCb;
                    }
                    else
                    {   /* Cr: likewise. */
                        arrFullUse    = arrFullCr;
                        arrReducedUse = arrCr;
                    }

                    if (iChromaBytes == 0)
                    {   /* 4:4:4: the full plane as it stands. */
                        arrPlaneWidth[c]  = imgIn.IMG_iWidth;
                        arrPlaneHeight[c] = imgIn.IMG_iHeight;
                        arrPlanes[c]      = arrFullUse;
                    }
                    else
                    {   /* Subsampled: reduced by the factors' ratio into the caller's buffer. */
                        arrPlaneWidth[c]  = iChromaWidth;
                        arrPlaneHeight[c] = iChromaHeight;
                        arrPlanes[c]      = arrReducedUse;
                        Jpeg_DownsamplePlane(arrFullUse, imgIn.IMG_iWidth, imgIn.IMG_iHeight,
                                             arrH[0] / arrH[c], arrV[0] / arrV[c],
                                             arrReducedUse, iChromaWidth, iChromaHeight);
                    }
                }
            }

            try
            {   /* The writer over the caller's window, which never grows:   */
                /* a write past its end throws InvalidOperationException,    */
                /* caught below as the overflow refusal.  A window of the    */
                /* stated bound never                                        */
                /* reaches it.                                               */
                bwOut = BYTEW_clsWriter.BYTEW_OverWindow(arrOut, iOutOffset, iOutCapacity);
                Jpeg_WriteMarkerSegments(bwOut, imgIn.IMG_iWidth, imgIn.IMG_iHeight,
                                         iComponents, arrQuant, arrQuantChroma, arrH, arrV);

                /* The bit sink, the block's work buffers, predictors at zero. */
                bwBits    = new JPEGBW_clsBitWriter(bwOut);
                arrBlock  = new int[JPEG_BLOCK_SAMPLES];
                arrZigzag = new int[JPEG_BLOCK_SAMPLES];
                arrDcPred = new int[JPEG_MAX_COMPONENTS];

                /* THE MCU IS SIZED BY THE MAXIMA, not by any one component   */
                /* (the plan counted the grid that way).  At 4:2:0 it is      */
                /* sixteen pixels square and carries four luma blocks         */
                /* against one of each chroma; at 4:4:4 it is eight square    */
                /* and carries one of each.  The loops below are written in   */
                /* terms of each component's factors so all three layouts     */
                /* are one code path.                                         */
                for (y = 0; y < iMcuCountY; y++)
                {   /* One MCU row per iteration. */
                    for (x = 0; x < iMcuCountX; x++)
                    {   /* One MCU per iteration. */
                        for (c = 0; c < iComponents; c++)
                        {   /* THE COMPONENTS INTERLEAVE INSIDE THE MCU: all of   */
                            /* component 0's blocks do NOT come first.  Writing   */
                            /* them plane by plane produces a file whose every    */
                            /* geometry check passes and whose colors are         */
                            /* scattered.  So one component per iteration: its    */
                            /* tables, then its h x v blocks.                     */
                            if (c == 0)
                            {   /* Luma: its own tables. */
                                arrQuantUse = arrQuant;
                                tblUse      = JPEG_tblEncodeLuma;
                            }
                            else
                            {   /* Both chroma planes share the other set. */
                                arrQuantUse = arrQuantChroma;
                                tblUse      = JPEG_tblEncodeChroma;
                            }

                            for (iBlockY = 0; iBlockY < arrV[c]; iBlockY++)
                            {   /* This component's block rows within the MCU. */
                                for (iBlockX = 0; iBlockX < arrH[c]; iBlockX++)
                                {   /* AND ITS COLUMNS: one block per        */
                                    /* iteration.  A component contributes   */
                                    /* h by v blocks to every MCU, one at    */
                                    /* 4:4:4 and four for luma at 4:2:0;     */
                                    /* coding one block per component        */
                                    /* regardless would leave three          */
                                    /* quarters of the luma unwritten.       */

                                    /* That block's samples (its position    */
                                    /* in its own plane, which a             */
                                    /* subsampled chroma plane makes         */
                                    /* smaller), its frequencies, then       */
                                    /* those quantised into zig-zag order.   */
                                    Jpeg_LoadBlockForEncode(arrPlanes[c], arrPlaneWidth[c], arrPlaneHeight[c],
                                                            (x * arrH[c]) + iBlockX, (y * arrV[c]) + iBlockY,
                                                            arrBlock);
                                    Jpeg_ForwardDct(arrBlock);
                                    Jpeg_QuantizeToZigzag(arrBlock, arrQuantUse, arrZigzag);

                                    /* The entropy coding.  THE DC           */
                                    /* PREDICTOR IS PER COMPONENT            */
                                    /* (arrDcPred indexed by c): one         */
                                    /* shared predictor would code each      */
                                    /* block's DC against another            */
                                    /* component's -- wrong from the first   */
                                    /* chroma block on -- and the image's    */
                                    /* colors would come out wrong across    */
                                    /* it.                                   */
                                    if (!Jpeg_TryEncodeBlockEntropy(bwBits, arrZigzag, arrDcPred, c, tblUse,
                                                                    out sReason))
                                    {   /* A symbol the tables cannot express: refused, the block named. */
                                        sReason = "JPEG: MCU (" + x.ToString() + "," + y.ToString() + ") component " +
                                                  c.ToString() + " block (" + iBlockX.ToString() + "," +
                                                  iBlockY.ToString() + "): " + sReason;
                                        return(false);
                                    }
                                }
                            }
                        }
                    }
                }

                /* The last partial byte, then EOI. */
                bwBits.JPEGBW_Flush();
                bwOut.BYTEW_WriteU8(0xFF);
                bwOut.BYTEW_WriteU8(JPEG_MARKER_EOI);
                iOutLength = bwOut.BYTEW_Length();
            }
            catch (InvalidOperationException)
            {   /* The file outgrew the caller's window: refused as an overflow,   */
                /* the window's capacity and the bound named so the retry knows    */
                /* what always suffices.                                           */
                iOutLength = 0;
                bOverflow  = true;
                sReason    = "JPEG: the output buffer of " + iOutCapacity.ToString() +
                             " bytes was too small (" + iOutputBytes.ToString() + " always suffice)";
                return(false);
            }

            /* A complete baseline JPEG in the caller's window. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* JPEG_TryEncodeInto:                                                */
        /*                                                                    */
        /* JPEG_TryEncodeIntoWindow over the WHOLE of arrOut -- the file from */
        /* index 0, the array's length its capacity -- for callers written    */
        /* against this signature, which takes no window (the windowed form   */
        /* is JPEG_TryEncodeIntoWindow, since one name cannot carry two       */
        /* signatures).  Its answers, refusal texts and exceptions are the    */
        /* windowed form's, word for word: a null arrOut is passed on with no */
        /* capacity, and the windowed form, which tests for a null array      */
        /* before the window, refuses it in its own null-array words.         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn      : the image to encode; null throws                  */
        /*                  ArgumentNullException, from the windowed form.    */
        /*     optIn      : encode options, or null for the defaults.         */
        /*     arrFullY   : the luma plane's buffer (color only).             */
        /*     arrFullCb  : the full Cb plane's buffer (color only).          */
        /*     arrFullCr  : the full Cr plane's buffer (color only).          */
        /*     arrCb      : the reduced Cb plane's buffer (subsampled only).  */
        /*     arrCr      : the reduced Cr plane's buffer (subsampled only).  */
        /*     arrOut     : the output buffer, the file from index 0; null is */
        /*                  refused.                                          */
        /*     iOutLength : the JPEG's length; 0 on failure.                  */
        /*     bOverflow  : true when the refusal is only that the file did   */
        /*                  not fit arrOut.                                   */
        /*     sReason    : the cause when the return is false.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when a complete JPEG is in arrOut; false with the  */
        /*            reason, and bOverflow true when arrOut was too small.   */
        /*--------------------------------------------------------------------*/
        public static bool JPEG_TryEncodeInto(IMG_clsBuffer imgIn, JPEGOPT_clsEncodeOptions optIn,
                                              byte[] arrFullY, byte[] arrFullCb, byte[] arrFullCr,
                                              byte[] arrCb, byte[] arrCr, byte[] arrOut,
                                              out int iOutLength, out bool bOverflow, out string sReason)
        {
            int iCapacity;

            if (arrOut == null)
            {   /* No output array: no capacity to give; the windowed form   */
                /* refuses the null array itself.                            */
                iCapacity = 0;
            }
            else
            {   /* The whole array is the window. */
                iCapacity = arrOut.Length;
            }

            /* The windowed form, over the whole array from index 0. */
            return(JPEG_TryEncodeIntoWindow(imgIn, optIn, arrFullY, arrFullCb, arrFullCr, arrCb, arrCr, arrOut,
                                            0, iCapacity, out iOutLength, out bOverflow, out sReason));
        }

        /*---------------------------------------------------------------------*/
        /* JPEG_TryEncode:                                                     */
        /*                                                                     */
        /* Encodes an IMG_clsBuffer as a baseline JPEG, allocating what it     */
        /* needs.                                                              */
        /*                                                                     */
        /* THE PUBLIC ENCODE ENTRY POINT for a caller that holds no buffers of */
        /* its own, and the COVER of the buffer form: it sizes the job with    */
        /* JPEG_TryEncodeSizes, allocates the planes and an output buffer,     */
        /* encodes with JPEG_TryEncodeIntoWindow and hands back a copy trimmed */
        /* to the file -- so its bytes are always the buffer form's.  A caller */
        /* on a hot path calls the buffer form itself and keeps its buffers.   */
        /*                                                                     */
        /* IT WRITES GRAYSCALE AND COLOR, at 4:4:4, 4:2:2 and 4:2:0.  Each     */
        /* refusal of the request is a statement about it -- an                */
        /* unrepresentable depth, an alpha channel JPEG cannot carry, a        */
        /* subsampling mode that does not exist, subsampling asked of an image */
        /* with no chroma, a side SOF's 16-bit fields cannot hold              */
        /* (JPEG_SOF_MAX_SIDE), or an image whose output bound passes the      */
        /* largest array.  An out-of-memory, answered false too (below), is    */
        /* the machine's, not the request's.                                   */
        /*                                                                     */
        /* SIXTEEN-BIT INPUT IS REFUSED.  This encoder writes an 8-bit SOF0,   */
        /* and this library's decoder refuses every other precision too, so    */
        /* accepting a 16-bit buffer would mean silently narrowing the         */
        /* caller's data; that conversion is theirs to ask for.                */
        /*                                                                     */
        /* EVERY ALLOCATION SIZED BY THE IMAGE ANSWERS OUT-OF-MEMORY FALSE:    */
        /* the three color planes and any reduced chroma pair, the output      */
        /* buffer, and the caller's copy (a grayscale image's samples are its  */
        /* luma plane as they stand).  The default options, the tables and the */
        /* block's work buffers are small, and their out-of-memory is the      */
        /* runtime's.                                                          */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn   : the image to encode; null throws                      */
        /*               ArgumentNullException.                                */
        /*     optIn   : encode options, or null for the defaults.             */
        /*     arrOut  : receives the JPEG bytes; null on failure.             */
        /*     sReason : receives the cause when the return is false.          */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool    : true when a file was produced; false with the reason  */
        /*               set.                                                  */
        /*---------------------------------------------------------------------*/
        public static bool JPEG_TryEncode(IMG_clsBuffer imgIn, JPEGOPT_clsEncodeOptions optIn,
                                          out byte[] arrOut, out string sReason)
        {
            byte[] arrFullY;
            byte[] arrFullCb;
            byte[] arrFullCr;
            byte[] arrCb;
            byte[] arrCr;
            byte[] arrEncoded;
            long   lBlocks;
            int    iFirstBytes;
            int    iPlaneBytes;
            int    iChromaBytes;
            int    iOutputBytes;
            int    iOutLength;
            bool   bOverflow;

            /* Fail closed: no bytes unless the encode below reaches its end. */
            arrOut = null;

            /* The request checked and sized by the buffer form's own sizing,   */
            /* so every refusal is worded as the buffer form's; a null image    */
            /* throws there, a caller bug.                                      */
            if (!JPEG_TryEncodeSizes(imgIn, optIn, out iPlaneBytes, out iChromaBytes, out iOutputBytes,
                                     out sReason))
            {   /* A request the encoder refuses. */
                return(false);
            }

            /* The plane buffers, each only where the encode uses it: none for   */
            /* grayscale (its samples are its luma plane), no reduced pair at    */
            /* 4:4:4 (the full planes are used as they stand).                   */
            arrFullY  = null;
            arrFullCb = null;
            arrFullCr = null;
            arrCb     = null;
            arrCr     = null;

            try
            {   /* Each sized by the image, so no memory for them is answered   */
                /* false, as the Try promises.                                  */
                if (iPlaneBytes > 0)
                {   /* Color: the three full planes. */
                    arrFullY  = new byte[iPlaneBytes];
                    arrFullCb = new byte[iPlaneBytes];
                    arrFullCr = new byte[iPlaneBytes];
                }

                if (iChromaBytes > 0)
                {   /* Subsampled: the reduced chroma pair as well. */
                    arrCb = new byte[iChromaBytes];
                    arrCr = new byte[iChromaBytes];
                }
            }
            catch (OutOfMemoryException)
            {   /* No memory for the planes: refused, the image named. */
                sReason = "JPEG encode: no memory for the color planes of a " +
                          imgIn.IMG_iWidth.ToString() + "x" + imgIn.IMG_iHeight.ToString() + " image";
                return(false);
            }

            /* THE OUTPUT IS TRIED SMALL FIRST.  The bound always holds the     */
            /* file but is JPEG_ENCODE_BLOCK_BOUND bytes a block against the    */
            /* few dozen a block usually codes to, so allocating it up front    */
            /* would hold several times the memory a typical encode needs.      */
            /* The first buffer is the header bound plus JPEG_BLOCK_SAMPLES     */
            /* bytes a block -- a block's raw samples -- and only a file that   */
            /* outgrows it is encoded again into a buffer                       */
            /* of the full bound, which cannot overflow.  The block count is    */
            /* recovered from the bound, so the two can never disagree.         */
            lBlocks     = ((long)iOutputBytes - (long)JPEG_ENCODE_HEADER_BOUND) / (long)JPEG_ENCODE_BLOCK_BOUND;
            iFirstBytes = (int)((long)JPEG_ENCODE_HEADER_BOUND + lBlocks * (long)JPEG_BLOCK_SAMPLES);

            try
            {   /* The first output buffer, sized by the image: no memory for it   */
                /* is answered false.                                              */
                arrEncoded = new byte[iFirstBytes];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the encoded data: refused, the image named. */
                sReason = "JPEG encode: no memory for the encoded data of a " +
                          imgIn.IMG_iWidth.ToString() + "x" + imgIn.IMG_iHeight.ToString() + " image";
                return(false);
            }

            /* The encode itself, into the buffers just made -- the whole   */
            /* output buffer as the window.                                 */
            if (!JPEG_TryEncodeIntoWindow(imgIn, optIn, arrFullY, arrFullCb, arrFullCr, arrCb, arrCr, arrEncoded,
                                          0, arrEncoded.Length, out iOutLength, out bOverflow, out sReason))
            {   /* Refused: an overflow is retried at the bound, anything else stands. */
                if (!bOverflow)
                {   /* A refusal that a larger buffer would not change. */
                    return(false);
                }

                /* The first buffer is let go before the larger is made, so the   */
                /* two are never both held.                                       */
                arrEncoded = null;

                try
                {   /* The full bound, sized by the image: no memory for it is   */
                    /* answered false.                                           */
                    arrEncoded = new byte[iOutputBytes];
                }
                catch (OutOfMemoryException)
                {   /* No memory for the encoded data: refused, the image named. */
                    sReason = "JPEG encode: no memory for the encoded data of a " +
                              imgIn.IMG_iWidth.ToString() + "x" + imgIn.IMG_iHeight.ToString() + " image";
                    return(false);
                }

                if (!JPEG_TryEncodeIntoWindow(imgIn, optIn, arrFullY, arrFullCb, arrFullCr, arrCb, arrCr, arrEncoded,
                                              0, arrEncoded.Length, out iOutLength, out bOverflow, out sReason))
                {   /* Refused even at the bound, which cannot overflow: the reason stands. */
                    return(false);
                }
            }

            try
            {   /* The caller's copy, trimmed to the file and sized by it: no   */
                /* memory for it is answered false.                             */
                arrOut = new byte[iOutLength];
                Buffer.BlockCopy(arrEncoded, 0, arrOut, 0, iOutLength);
            }
            catch (OutOfMemoryException)
            {   /* No memory for the copy: refused, nothing handed back. */
                arrOut  = null;
                sReason = "JPEG encode: no memory for the encoded data of a " +
                          imgIn.IMG_iWidth.ToString() + "x" + imgIn.IMG_iHeight.ToString() + " image";
                return(false);
            }

            /* A complete baseline JPEG, grayscale or color, and no reason. */
            sReason = "";
            return(true);
        }
    }
}
