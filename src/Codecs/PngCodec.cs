/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* The chunk layer in this file is written from the PNG specification         */
/* (W3C/ISO 15948) rather than transcoded, because the two candidate sources  */
/* both fold chunk handling into their own I/O abstractions and neither       */
/* transcodes cleanly on its own. The PIXEL paths that follow ARE             */
/* transcoded, and each names its own source:                                 */
/*                                                                            */
/*   DECODE  stb_image.h v2.30 (nothings/stb, commit 2c980bb5)                */
/*   ENCODE  lodepng.cpp (lvandeve/lodepng, version 20260119, ed6fe582)       */
/*                                                                            */
/* THE SOURCE SPLIT IS DELIBERATE AND WAS DECIDED ON THE CODE rather than on  */
/* either project's description of itself. stb's DECODER is complete -- every */
/* bit depth, every color type, tRNS, Adam7 -- and it is the lineage this     */
/* library already uses for BMP. But stb_image_write's PNG ENCODER writes     */
/* only 8-bit non-interlaced truecolor and grayscale: its color-type table    */
/* is literally `int ctype[5] = { -1, 0, 4, 2, 6 }`, indexed by channel       */
/* count, with no palette entry and no depth choice. It cannot write the      */
/* shapes this codec writes. lodepng is spec-complete in both directions AND  */
/* its zlib half is separable by design (LODEPNG_NO_COMPILE_ZLIB, and a       */
/* custom_zlib hook), which matters because this library already has          */
/* ZLIB_clsStreamCodec and does not want a second deflate implementation.     */
/*                                                                            */
/* Both licences -- stb dual MIT/public-domain, lodepng zlib -- permit their  */
/* use under this file's MIT OR GPL-2.0-or-later.                             */
/*----------------------------------------------------------------------------*/
/* PngCodec.cs -- Portable Network Graphics                           (PNG_)  */
/*----------------------------------------------------------------------------*/
/* WHAT IS BUILT: PNG IN BOTH DIRECTIONS, EVERY IMAGE SHAPE THE SPECIFICATION */
/* DEFINES; ITS ANCILLARY CHUNKS BUT tRNS ARE SKIPPED, NOT INTERPRETED.       */
/*                                                                            */
/*   THE CHUNK LAYER  signature, chunk framing with CRC verification, IHDR    */
/*                    parse and validation, IEND, and the                     */
/*                    critical-versus-ancillary rule.                         */
/*   DECODE           depths 1, 2, 4, 8 and 16; color types 0, 2, 3, 4 and    */
/*                    6; all five scanline filters; palette and sub-byte      */
/*                    grayscale; tRNS in both of its forms -- per-entry       */
/*                    palette alpha, and the single transparent color that    */
/*                    types 0 and 2 name; Adam7 interlacing.                  */
/*   ENCODE           every shape decode can read, which is the same list:    */
/*                    every depth and color type, palettised output with an   */
/*                    exact palette, tRNS, Adam7, and a per-scanline filter   */
/*                    heuristic.                                              */
/*                                                                            */
/* Every legal PNG within this library's size limits is decoded rather than   */
/* refused, and PNG_TryEncode writes every shape PNG_TryDecode reads --       */
/* the limits being the dimension ceiling, the memory available and an        */
/* array's length limit.                                                      */
/*                                                                            */
/* The refusals of a file are statements about the FILE -- a chunk            */
/* combination the specification forbids, a length that contradicts the       */
/* header, a CRC that does not match -- and each says what is wrong; running  */
/* out of memory is reported in words of its own.                             */
/*                                                                            */
/* THE FILE STRUCTURE:                                                        */
/*                                                                            */
/*   8-byte signature   89 50 4E 47 0D 0A 1A 0A                               */
/*   then chunks, each  length (4 bytes, big-endian, of the DATA only)        */
/*                      type   (4 bytes, ASCII)                               */
/*                      data   (length bytes)                                 */
/*                      CRC    (4 bytes, over TYPE AND DATA, not the length)  */
/*                                                                            */
/* THE CRC DOES NOT COVER THE LENGTH FIELD, which is why this file uses       */
/* CRC32_clsCrc32's incremental Begin/Update/Finish trio: the type and the    */
/* data are separate spans and concatenating them just to checksum would      */
/* copy every chunk.                                                          */
/*                                                                            */
/* THE SIGNATURE IS DESIGNED, NOT ARBITRARY. The high bit in 0x89 detects a   */
/* transport that stripped it; "PNG" is readable in a hex dump; the CR-LF     */
/* pair catches a transfer that converted line endings; 0x1A stops MS-DOS     */
/* TYPE from dumping the rest of the file; and the trailing LF catches the    */
/* reverse line-ending conversion. Every byte of it is a different failure    */
/* mode being tested for. That per-byte account is not in the third edition,  */
/* which says only that the signature tells a PNG from other data and allows  */
/* early detection of some transmission errors; it is not verified here.      */
/*                                                                            */
/* CRITICAL VERSUS ANCILLARY, which is the rule that makes PNG extensible:    */
/* bit 5 of a chunk type's FIRST byte -- equivalently, whether that letter is */
/* lower case -- says whether a decoder may ignore the chunk. An ancillary    */
/* chunk it does not understand is skipped.  On a CRITICAL one the            */
/* specification (W3C PNG, third edition, chunk naming) says a decoder shall  */
/* tell the user the image holds what it cannot safely interpret, and this    */
/* one does so by REFUSING THE FILE, as that chunk may change how the pixels  */
/* are to be read.                                                            */
/*                                                                            */
/* A null argument throws; running out of memory is the runtime's             */
/* OutOfMemoryException, which the Try forms catch and answer false; and      */
/* PNG_TryEncodeInto keeps its old signature, a cover over the whole array,   */
/* under the name callers already use, PNG_TryEncodeIntoWindow taking an      */
/* output window.                                                             */
/*                                                                            */
/* PORTABILITY: pure array and integer work, no platform surface.             */
/*----------------------------------------------------------------------------*/

/* The framework: the exceptions (those a caller's own bug raises, the          */
/* InvalidOperationException a fault in this file's own buffer sizing would     */
/* raise, and the out-of-memory one caught), the base types with Array's copy   */
/* and clear, and the generic Dictionary the palette builder keys its colors    */
/* in.                                                                          */
using System;
using System.Collections.Generic;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* PNGH_clsHeader:                                                        */
    /* Everything IHDR says about an image, plus three things derived from it */
    /* that every later stage needs and that are easy to get wrong when       */
    /* recomputed at each use.                                                */
    /*                                                                        */
    /* This type exists as public API in its own right, not only as decoder   */
    /* scaffolding: a consumer may need an image's dimensions WITHOUT         */
    /* decoding it, which is what PNG_TryReadHeader gives: it reads the       */
    /* signature and IHDR alone, with no pixel decode.                        */
    /*------------------------------------------------------------------------*/

    public sealed class PNGH_clsHeader
    {
        /*--------------------------------------------------------------------*/
        /* Straight from IHDR.                                                */
        /*--------------------------------------------------------------------*/

        public int PNGH_iWidth;                          // pixels across, at least 1
        public int PNGH_iHeight;                         // pixel rows, at least 1
        public int PNGH_iBitDepth;                       // 1, 2, 4, 8 or 16 -- bits per SAMPLE
        public int PNGH_iColorType;                      // 0, 2, 3, 4 or 6; see PNG_COLOR_*
        public int PNGH_iInterlace;                      // 0 none, 1 Adam7

        /*--------------------------------------------------------------------*/
        /* Derived, because every later stage needs them and the derivation   */
        /* is a small table that is easy to misremember.                      */
        /*--------------------------------------------------------------------*/

        public int PNGH_iSamplesPerPixel;                // 1, 2, 3 or 4 -- see PNG_SamplesForColorType
        public bool PNGH_bIsPalettised;                  // color type 3: samples are palette indices
        public bool PNGH_bHasAlpha;                      // color type 4 or 6 carry an alpha SAMPLE
    }

    /*------------------------------------------------------------------------*/
    /* PNGOPT_clsEncodeOptions:                                               */
    /* What a caller may ask of the encoder. This shape is part of the        */
    /* library's public contract: fields are added, never repurposed, and a   */
    /* null options argument means the defaults.                              */
    /*                                                                        */
    /* THE ZERO SENTINEL ON PNGOPT_iColorType LOOKS LIKE A COLLISION AND IS   */
    /* NOT ONE, which is worth writing down because the next reader will      */
    /* notice it and wonder. Zero means "match the source buffer", and zero   */
    /* is also PNG_COLOR_GRAY, so a caller cannot explicitly ask for          */
    /* grayscale output. The request that collides is "grayscale from a       */
    /* buffer that is not already grayscale" -- and that is a LOSSY           */
    /* narrowing, three channels collapsing into one, which this encoder      */
    /* refuses on principle exactly as BMP refuses to drop an alpha channel   */
    /* and as BMP's palettised encoder refuses to reduce colors. A caller     */
    /* who wants it says so by converting the buffer first with               */
    /* IMG_clsBuffer.IMG_TryConvertChannels, which makes the loss explicit at */
    /* the call site. So the only meaning the sentinel steals is one the      */
    /* encoder would have refused anyway.                                     */
    /*------------------------------------------------------------------------*/

    public sealed class PNGOPT_clsEncodeOptions
    {
        public int PNGOPT_iCompressionLevel;             // 0 stores; 1-2 the faster effort, 3-9 the normal one; default 6
        public bool PNGOPT_bInterlace;                   // true writes Adam7
        public int PNGOPT_iBitDepth;                     // 1, 2, 4, 8 or 16, as the color type allows; 0 matches the source buffer
        public int PNGOPT_iColorType;                    // PNG_COLOR_*; 0 matches the source buffer
    }

    /*------------------------------------------------------------------------*/
    /* PNG_clsCodec:                                                          */
    /* Static-only. The chunk layer, the header reader, and every pixel path  */
    /* above them: unfiltering, unpacking, palette expansion and encoding.    */
    /*------------------------------------------------------------------------*/

    public static class PNG_clsCodec
    {
        /*--------------------------------------------------------------------*/
        /* Color types. The values are the specification's own and the gaps   */
        /* are real -- 1 and 5 are not defined -- because the number is a sum */
        /* of bits: 1 means palette used, 2 means truecolor used, 4 means     */
        /* alpha used. That is why 3 is "palette + truecolor" and 6 is        */
        /* "truecolor + alpha"; 1 (palette alone) and 5 (palette with alpha)  */
        /* are not among the five the specification lists.                    */
        /*--------------------------------------------------------------------*/

        public const int PNG_COLOR_GRAY       = 0;       // one grayscale sample
        public const int PNG_COLOR_RGB        = 2;       // three samples
        public const int PNG_COLOR_PALETTE    = 3;       // one sample, an index into PLTE
        public const int PNG_COLOR_GRAY_ALPHA = 4;       // two samples
        public const int PNG_COLOR_RGBA       = 6;       // four samples

        /*--------------------------------------------------------------------*/
        /* Interlace methods. Only these two are defined.                     */
        /*--------------------------------------------------------------------*/

        public const int PNG_INTERLACE_NONE  = 0;        // rows in order, top to bottom
        public const int PNG_INTERLACE_ADAM7 = 1;        // seven interleaved passes

        /*--------------------------------------------------------------------*/
        /* Scanline filter types. EVERY scanline carries one of these in a    */
        /* byte of its own, ahead of its data, and the encoder picks it per   */
        /* row to make that row compress better.                              */
        /*                                                                    */
        /* THE FILTER IS NOT A PROPERTY OF THE IMAGE. Two encoders given the  */
        /* same pixels routinely choose different filters, the same encoder   */
        /* usually chooses differently for different rows of one image, and a */
        /* decoder must therefore handle all five on any row.                 */
        /*                                                                    */
        /* Each filter subtracts a PREDICTION from the true sample; decoding  */
        /* adds the same prediction back. The predictions use the byte to the */
        /* left (a), the byte above (b) and the byte above-left (c), where    */
        /* "to the left" means one whole PIXEL's bytes back -- and one byte   */
        /* back for a pixel narrower than a byte, at depths below 8.          */
        /*--------------------------------------------------------------------*/

        public const int PNG_FILTER_NONE    = 0;         // prediction 0: the bytes stand as they are
        public const int PNG_FILTER_SUB     = 1;         // prediction a: the byte one pixel to the left
        public const int PNG_FILTER_UP      = 2;         // prediction b: the byte in the row above
        public const int PNG_FILTER_AVERAGE = 3;         // prediction (a + b) >> 1
        public const int PNG_FILTER_PAETH   = 4;         // prediction: whichever of a, b, c is nearest a+b-c
        public const int PNG_FILTER_COUNT   = 5;         // how many filter types there are: the encoder tries each on every row

        /*--------------------------------------------------------------------*/
        /* Chunk types, packed into a uint so a comparison is one integer     */
        /* test rather than four byte tests or a string allocation per chunk. */
        /* The ASCII is spelled out beside each so the constants stay         */
        /* readable.                                                          */
        /*--------------------------------------------------------------------*/

        public const uint PNG_TYPE_IHDR = 0x49484452u;   // "IHDR" image header, always first
        public const uint PNG_TYPE_PLTE = 0x504C5445u;   // "PLTE" palette
        public const uint PNG_TYPE_IDAT = 0x49444154u;   // "IDAT" compressed pixel data
        public const uint PNG_TYPE_IEND = 0x49454E44u;   // "IEND" end marker, always last
        public const uint PNG_TYPE_TRNS = 0x74524E53u;   // "tRNS" transparency

        /*--------------------------------------------------------------------*/
        /* Structural sizes.                                                  */
        /*--------------------------------------------------------------------*/

        private const int PNG_SIGNATURE_SIZE = 8;        // the eight designed bytes
        private const int PNG_CHUNK_OVERHEAD = 12;       // 4 length + 4 type + 4 CRC
        private const int PNG_IHDR_DATA_SIZE = 13;       // IHDR's data is exactly this long

        /*--------------------------------------------------------------------*/
        /* Encoder constants.                                                 */
        /*--------------------------------------------------------------------*/

        private const int PNG_DEFAULT_DEFLATE_LEVEL = 6;  // the conventional zlib default effort
        private const int PNG_ENCODE_OVERHEAD       = 96; // signature plus IHDR and IEND, with room

        /*--------------------------------------------------------------------*/
        /* Palette limits. A PLTE chunk holds three bytes per entry -- red,   */
        /* green, blue, each 8 bits -- and no more than 256 entries, because  */
        /* 8 is the deepest an index may be.                                  */
        /*--------------------------------------------------------------------*/

        private const int PNG_PALETTE_ENTRY_BYTES = 3;   // red, green, blue; alpha comes from tRNS
        private const int PNG_PALETTE_MAX_ENTRIES = 256; // an 8-bit index cannot reach further
        private const int PNG_RGBA_ENTRY_BYTES    = 4;   // the working palette's stride, alpha included

        /*------------------------------------------------------------------------*/
        /* SUB-BYTE SAMPLE SCALING, indexed by bit depth.                         */
        /*                                                                        */
        /* A grayscale sample narrower than a byte has to be widened to fill      */
        /* 0 to 255, and the right widening is REPLICATION, not division. A       */
        /* 4-bit value of 15 must become 255, not 240; a 2-bit value of 3 must    */
        /* become 255, not 192. Multiplying by these figures does exactly         */
        /* that, because each one is the bit pattern repeated: 0x11 is 0001       */
        /* 0001, 0x55 is 01010101, 0xFF is 11111111. So value times multiplier    */
        /* copies the value into every field of the byte, which is the same       */
        /* answer as value divided by the maximum, times 255, and needs no        */
        /* division.                                                              */
        /*                                                                        */
        /* This is the same replication rule BMP_clsCodec's 16-bit path uses, and */
        /* it is worth recognising as one rule rather than two: a 5-bit BMP       */
        /* channel of 31 becomes 255 for the same reason.                         */
        /*                                                                        */
        /* THE ZERO ENTRIES ARE UNREACHABLE, not defaults. Depths 3, 5, 6 and     */
        /* 7 do not exist in PNG and IHDR validation refuses them long before     */
        /* this table is indexed. Index 0 is likewise unreachable.                */
        /*                                                                        */
        /* PALETTE INDICES ARE NEVER SCALED. An index is a number that names      */
        /* an entry, not a light level, so scaling one would look up the          */
        /* wrong color. That distinction is why the scale is chosen from the      */
        /* COLOR TYPE rather than from the depth alone.                           */
        /*------------------------------------------------------------------------*/

        private static readonly byte[] PNG_arrDepthScale =
            new byte[] { 0, 0xFF, 0x55, 0, 0x11, 0, 0, 0, 0x01 };  // multiplier per bit depth, 0 to 8

        /*--------------------------------------------------------------------*/
        /* ADAM7 INTERLACING -- the seven-pass layout, as four tables.        */
        /*                                                                    */
        /* An interlaced PNG is not one image with its rows shuffled. It is   */
        /* SEVEN COMPLETE SUB-IMAGES, each a sparse sample of the whole on    */
        /* its own grid, stored one after another in the same zlib stream.    */
        /* Each pass is filtered and packed entirely independently: its own   */
        /* width, its own scanline padding, its own filter byte on every row. */
        /*                                                                    */
        /* Pass p takes the pixels whose coordinates are                      */
        /*                                                                    */
        /*     x = PNG_arrAdam7Xorig[p] + (i * PNG_arrAdam7Xspacing[p])       */
        /*     y = PNG_arrAdam7Yorig[p] + (j * PNG_arrAdam7Yspacing[p])       */
        /*                                                                    */
        /* which is the familiar 8x8 tile pattern: pass 0 is one pixel in     */
        /* every 8x8 block, and each later pass fills in half the gaps left   */
        /* by its predecessors until pass 6 supplies every remaining row.     */
        /* The point of the arrangement is that a decoder reading the stream  */
        /* progressively can display a whole coarse image after pass 0 rather */
        /* than a correct top third, which mattered a great deal over a       */
        /* modem and is why the format carries it at all.                     */
        /*                                                                    */
        /* A PASS WHOSE WIDTH OR HEIGHT WORKS OUT TO ZERO IS ABSENT FROM THE  */
        /* STREAM ENTIRELY -- no rows, and not even a filter byte. This is    */
        /* the detail that breaks implementations, because narrow or short    */
        /* images have several such passes: a one-pixel-wide image has at     */
        /* least three, and consuming so much as one byte for any of them     */
        /* puts every later pass out of step.                                 */
        /*--------------------------------------------------------------------*/

        private static readonly int[] PNG_arrAdam7Xorig     = new int[] { 0, 4, 0, 2, 0, 1, 0 };  // pass's first column
        private static readonly int[] PNG_arrAdam7Yorig     = new int[] { 0, 0, 4, 0, 2, 0, 1 };  // pass's first row
        private static readonly int[] PNG_arrAdam7Xspacing  = new int[] { 8, 8, 4, 4, 2, 2, 1 };  // columns between its pixels
        private static readonly int[] PNG_arrAdam7Yspacing  = new int[] { 8, 8, 8, 4, 4, 2, 2 };  // rows between its pixels

        private const int PNG_ADAM7_PASSES = 7;          // fixed by the format; never varies

        /*--------------------------------------------------------------------*/
        /* Bit 5 of a chunk type's first byte. Set means the letter is lower  */
        /* case, which means the chunk is ANCILLARY and may be ignored by a   */
        /* decoder that does not understand it. Clear means CRITICAL.         */
        /*--------------------------------------------------------------------*/

        private const uint PNG_ANCILLARY_BIT = 0x20000000u;  // bit 5 of the first of the four packed bytes

        /*--------------------------------------------------------------------*/
        /* The signature. See the file header for what each byte is for.      */
        /*--------------------------------------------------------------------*/

        private static readonly byte[] PNG_arrSignature =
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };  // every file's first eight bytes

        /*--------------------------------------------------------------------*/
        /* PNG_TryReadHeader:                                                 */
        /*                                                                    */
        /* Reads and validates a PNG's signature and IHDR chunk, without      */
        /* decoding any pixels.                                               */
        /*                                                                    */
        /* Cheap by construction: it touches the first 33 bytes of the file   */
        /* and stops, without paying for a decode -- a caller wanting only    */
        /* the dimensions reads them here.                                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer holding the PNG file.  A null array throws   */
        /*                ArgumentNullException.                              */
        /*     iOffset  : Index of the first byte of the image.               */
        /*     iLength  : Bytes available from iOffset.                       */
        /*     hdrOut   : Receives the parsed header; null on failure.        */
        /*     sReason  : Receives "" on success, or why it was rejected.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when hdrOut holds a valid, self-consistent     */
        /*                IHDR.                                               */
        /*--------------------------------------------------------------------*/

        public static bool PNG_TryReadHeader(byte[] arrData, int iOffset, int iLength,
                                             out PNGH_clsHeader hdrOut, out string sReason)
        {
            BYTER_clsReader brIn;
            byte[] arrIhdr;
            uint uLength;
            uint uType;

            /* Fail closed: no header unless the checks below all pass. */
            hdrOut  = null;
            sReason = "";

            if (arrData == null)
            {   /* Missing argument, not malformed image data. */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength, out sReason))
            {   /* The window itself is unusable; pass its reason up. */
                return(false);
            }

            /* A reader over the window, offsets counting from its start. */
            brIn = new BYTER_clsReader(arrData, iOffset, iLength);

            if (!Png_TryReadSignature(brIn, out sReason))
            {   /* Not a PNG at all. */
                return(false);
            }

            if (!PNG_TryReadChunkHeader(brIn, out uLength, out uType, out sReason))
            {   /* No chunk header where IHDR must be. */
                return(false);
            }

            if (uType != PNG_TYPE_IHDR)
            {   /* The specification requires IHDR to be the very first         */
                /* chunk. A file that starts with anything else is malformed,   */
                /* not merely unusual.                                          */
                sReason = "PNG: first chunk is " + PNG_TypeToText(uType) + ", not IHDR";
                return(false);
            }

            if (uLength != (uint)PNG_IHDR_DATA_SIZE)
            {   /* IHDR is a fixed thirteen bytes; any other length means the   */
                /* file is damaged or was written by something confused.        */
                sReason = "PNG: IHDR is " + uLength.ToString() + " bytes, not 13";
                return(false);
            }

            if (!PNG_TryReadChunkBody(brIn, arrData, iOffset, uLength, uType,
                                      out arrIhdr, out sReason))
            {   /* Truncated, or the CRC did not match. */
                return(false);
            }

            /* Parse and validate the thirteen bytes. */
            return(Png_TryParseIhdr(arrIhdr, out hdrOut, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryReadSignature:                                              */
        /*                                                                    */
        /* Consumes and checks the eight-byte signature.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo     : Reader positioned at the file's first byte; left    */
        /*                positioned after the signature on success.          */
        /*     sReason  : Receives "" or what was wrong.                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the signature is present and correct.     */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryReadSignature(BYTER_clsReader brIo, out string sReason)
        {
            int iByte;
            int i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            for (i = 0; i < PNG_SIGNATURE_SIZE; i++)
            {   /* Compare byte by byte so the failure can name the position,   */
                /* which distinguishes "not a PNG" from "a PNG damaged in       */
                /* transit" -- byte 4 or 7 wrong suggests a line ending         */
                /* conversion, on the file header's account of those bytes.     */
                if (!brIo.BYTER_TryReadU8(out iByte))
                {   /* Fewer than eight bytes in the whole window. */
                    sReason = "PNG: file is too short to hold a signature";
                    return(false);
                }

                if (iByte != (int)PNG_arrSignature[i])
                {   /* Wrong byte; say which, for the reason above. */
                    sReason = "PNG: signature byte " + i.ToString() + " is 0x" +
                              iByte.ToString("X2") + ", expected 0x" +
                              PNG_arrSignature[i].ToString("X2");
                    return(false);
                }
            }

            /* All eight bytes matched. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* PNG_TryReadChunkHeader:                                             */
        /*                                                                     */
        /* Reads a chunk's length and type -- the eight bytes that precede     */
        /* its data.                                                           */
        /*                                                                     */
        /* THE LENGTH IS RANGE-CHECKED HERE rather than at the point of use.   */
        /* The field is an unsigned 32-bit value and the specification caps    */
        /* it at 2^31 - 1, but a corrupt file can hold 0xFFFFFFFF. Read into   */
        /* an int that becomes -1, and every later "is it too big" test        */
        /* passes. Keeping it unsigned to the check, and refusing anything     */
        /* above the cap, is what stops that.                                  */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     brIo        : Reader positioned at the chunk's first byte; a    */
        /*                   null reader throws.                               */
        /*     uLengthOut  : Receives the DATA length, excluding type and CRC. */
        /*     uTypeOut    : Receives the type as four packed ASCII bytes.     */
        /*     sReason     : Receives "" or what was wrong.                    */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool        : true when a plausible chunk header was read.      */
        /*---------------------------------------------------------------------*/

        public static bool PNG_TryReadChunkHeader(BYTER_clsReader brIo, out uint uLengthOut,
                                                  out uint uTypeOut, out string sReason)
        {
            /* Nothing read and no reason, until something below says otherwise. */
            uLengthOut = 0u;
            uTypeOut   = 0u;
            sReason    = "";

            if (!brIo.BYTER_TryReadU32BE(out uLengthOut))
            {   /* Fewer than four bytes left; there is no chunk here. */
                sReason = "PNG: truncated before a chunk length";
                return(false);
            }

            if (uLengthOut > 0x7FFFFFFFu)
            {   /* Beyond the specification's own cap, and beyond anything an   */
                /* int index could address. Refuse before it is narrowed.       */
                sReason = "PNG: chunk length " + uLengthOut.ToString() +
                          " exceeds the 2^31-1 maximum";
                return(false);
            }

            if (!brIo.BYTER_TryReadU32BE(out uTypeOut))
            {   /* Length present but no type after it. */
                sReason = "PNG: truncated before a chunk type";
                return(false);
            }

            /* Length and type both read; the caller decides what to do next. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* PNG_TryReadChunkBody:                                              */
        /*                                                                    */
        /* Reads a chunk's data into a new array of its own and verifies its  */
        /* CRC, having already consumed the length and type.  The allocating  */
        /* form, kept for its callers: it makes the array, after checking the */
        /* file really holds that much data (so a damaged length cannot make  */
        /* it allocate for bytes that are not there), and lets                */
        /* PNG_TryReadChunkBodyInto -- the one implementation -- fill it.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : Reader positioned at the chunk's data.            */
        /*     arrData    : The underlying buffer, for the CRC span.          */
        /*     iOffset    : Where the reader's window starts in arrData.      */
        /*     uLength    : Data length from the chunk header.                */
        /*     uType      : Chunk type from the chunk header.                 */
        /*     arrBodyOut : Receives the chunk's data; null on failure. An    */
        /*                  empty chunk yields a zero-length array, not null. */
        /*     sReason    : Receives "" or what was wrong.                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when the data was read and its CRC matched.  */
        /*--------------------------------------------------------------------*/

        public static bool PNG_TryReadChunkBody(BYTER_clsReader brIo, byte[] arrData, int iOffset,
                                                uint uLength, uint uType,
                                                out byte[] arrBodyOut, out string sReason)
        {
            byte[] arrBody;

            /* Fail closed: no body unless the CRC below matches. */
            arrBodyOut = null;
            sReason    = "";

            if ((long)uLength > (long)brIo.BYTER_Remaining())
            {   /* The chunk claims more data than the file holds: refused   */
                /* before anything is allocated for it.                      */
                sReason = "PNG: " + PNG_TypeToText(uType) + " chunk claims " +
                          uLength.ToString() + " bytes but the file is shorter";
                return(false);
            }

            try
            {   /* The data's own array.  It is sized by the chunk's length,   */
                /* so no memory for it is answered false with the size, as     */
                /* the Try promises.                                           */
                arrBody = new byte[(int)uLength];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the copy: refused, saying how large. */
                sReason = "PNG: no memory for a " + uLength.ToString() + "-byte " +
                          PNG_TypeToText(uType) + " chunk";
                return(false);
            }

            if (!PNG_TryReadChunkBodyInto(brIo, arrData, iOffset, uLength, uType, arrBody, 0, out sReason))
            {   /* Truncated before the CRC, or the CRC did not match. */
                return(false);
            }

            /* Handed back only now that the checksum has passed. */
            arrBodyOut = arrBody;

            /* Data read and verified against its own checksum. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* PNG_TryReadChunkBodyInto:                                          */
        /*                                                                    */
        /* Reads a chunk's data into a buffer the caller passes in and        */
        /* verifies its CRC, having already consumed the length and type --   */
        /* or, given no buffer, only verifies it and steps past it, which is  */
        /* how a walk counts a stream's size before the buffer for it exists. */
        /* It allocates nothing for the data: the CRC is taken over the bytes */
        /* where they lie in the file.                                        */
        /*                                                                    */
        /* THE CRC COVERS THE TYPE AND THE DATA, NOT THE LENGTH. That is the  */
        /* detail worth stating, because the length sits immediately before   */
        /* the type and including it produces a checksum that is wrong for    */
        /* every chunk in every file -- a mistake that fails loudly and       */
        /* immediately, which is the good kind, but only if you know to look  */
        /* for it.                                                            */
        /*                                                                    */
        /* The type bytes are re-derived from the packed value rather than    */
        /* re-read, so the reader never has to seek backwards.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : Reader positioned at the chunk's data.            */
        /*     arrData    : The underlying buffer, for the CRC span.          */
        /*     iOffset    : Where the reader's window starts in arrData.      */
        /*     uLength    : Data length from the chunk header.                */
        /*     uType      : Chunk type from the chunk header.                 */
        /*     arrOut     : The caller's buffer for the data, or null to      */
        /*                  verify and skip it without a copy.                */
        /*     iOutOffset : Where the data goes in arrOut; uLength bytes must */
        /*                  fit from there.  Ignored when arrOut is null.     */
        /*     sReason    : Receives "" or what was wrong.                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when the data was read (or skipped) and its  */
        /*                  CRC matched.                                      */
        /*--------------------------------------------------------------------*/

        public static bool PNG_TryReadChunkBodyInto(BYTER_clsReader brIo, byte[] arrData, int iOffset,
                                                    uint uLength, uint uType,
                                                    byte[] arrOut, int iOutOffset, out string sReason)
        {
            byte[] arrTypeBytes;
            uint uStoredCrc;
            uint uActualCrc;
            uint uRunning;
            int iDataStart;
            bool bRead;

            /* Clear until something below is wrong. */
            sReason = "";

            if (arrOut != null && (iOutOffset < 0 || (long)iOutOffset + (long)uLength > (long)arrOut.Length))
            {   /* The data would run past the caller's buffer: refused,   */
                /* nothing read.                                           */
                sReason = "PNG: a " + uLength.ToString() + "-byte " + PNG_TypeToText(uType) +
                          " chunk does not fit the buffer at offset " + iOutOffset.ToString();
                return(false);
            }

            /* Where the data begins in the underlying array, for the CRC. */
            iDataStart = iOffset + brIo.BYTER_Position();

            if (arrOut == null)
            {   /* Verify only: the reader steps past the data, which the   */
                /* CRC below reads where it lies.                           */
                bRead = brIo.BYTER_TrySkip((int)uLength);
            }
            else
            {   /* The data copied into the caller's buffer. */
                bRead = brIo.BYTER_TryReadInto(arrOut, iOutOffset, (int)uLength);
            }

            if (!bRead)
            {   /* The chunk claims more data than the file holds. */
                sReason = "PNG: " + PNG_TypeToText(uType) + " chunk claims " +
                          uLength.ToString() + " bytes but the file is shorter";
                return(false);
            }

            if (!brIo.BYTER_TryReadU32BE(out uStoredCrc))
            {   /* Data present but the four CRC bytes are missing. */
                sReason = "PNG: truncated before the " + PNG_TypeToText(uType) + " chunk CRC";
                return(false);
            }

            /* Rebuild the four type bytes from the packed value, in a four-   */
            /* byte array made per chunk.                                      */
            arrTypeBytes = new byte[4];
            arrTypeBytes[0] = (byte)((uType >> 24) & 0xFFu);
            arrTypeBytes[1] = (byte)((uType >> 16) & 0xFFu);
            arrTypeBytes[2] = (byte)((uType >> 8) & 0xFFu);
            arrTypeBytes[3] = (byte)(uType & 0xFFu);

            /* The CRC is taken over the data where it lies in the file, after   */
            /* the copy, so no separate copy is checksummed.  An output array    */
            /* that overlapped the file's data would change those bytes first,   */
            /* so the caller keeps the two apart.  Type first, then data, in     */
            /* one running CRC: exactly the case CRC32_clsCrc32's incremental    */
            /* form was built for.  The reader's window and the CRC's span are   */
            /* not re-checked: the reads above already prove them.               */
            uRunning   = CRC32_clsCrc32.CRC32_Begin();
            uRunning   = CRC32_clsCrc32.CRC32_Update(uRunning, arrTypeBytes, 0, 4);
            uRunning   = CRC32_clsCrc32.CRC32_Update(uRunning, arrData, iDataStart, (int)uLength);
            uActualCrc = CRC32_clsCrc32.CRC32_Finish(uRunning);

            if (uActualCrc != uStoredCrc)
            {   /* The chunk is damaged. Refusing is the whole point of the     */
                /* CRC being there; accepting it would mean decoding data the   */
                /* file itself says is wrong.                                   */
                sReason = "PNG: " + PNG_TypeToText(uType) + " chunk CRC is " +
                          uStoredCrc.ToString("X8") + " but the data gives " +
                          uActualCrc.ToString("X8");
                return(false);
            }

            /* Data read (or stepped over) and verified against its own checksum. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* PNG_TrySkipChunkBody:                                              */
        /*                                                                    */
        /* Steps over a chunk's data and CRC without reading or verifying     */
        /* either, for ancillary chunks this decoder does not use.            */
        /*                                                                    */
        /* THE CRC IS DELIBERATELY NOT CHECKED HERE. A damaged comment or     */
        /* timestamp chunk says nothing about whether the PIXELS are sound,   */
        /* and refusing a whole image because its tEXt chunk was corrupted in */
        /* transit would throw away a picture that is sound.                  */
        /* The chunks that matter -- IHDR, PLTE, IDAT, tRNS -- are read and   */
        /* checked by PNG_TryReadChunkBodyInto, the one implementation        */
        /* (PNG_TryReadChunkBody is its allocating cover).                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo     : Reader positioned at the chunk's data.              */
        /*     uLength  : Data length from the chunk header.                  */
        /*     uType    : Chunk type, for the failure text.                   */
        /*     sReason  : Receives "" or what was wrong.                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the data and CRC were skipped.            */
        /*--------------------------------------------------------------------*/

        public static bool PNG_TrySkipChunkBody(BYTER_clsReader brIo, uint uLength, uint uType,
                                                out string sReason)
        {
            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (!brIo.BYTER_TrySkip((int)uLength))
            {   /* The chunk claims more data than the file holds. */
                sReason = "PNG: " + PNG_TypeToText(uType) + " chunk claims " +
                          uLength.ToString() + " bytes but the file is shorter";
                return(false);
            }

            if (!brIo.BYTER_TrySkip(4))
            {   /* Data skipped but the CRC bytes are missing. */
                sReason = "PNG: truncated before the " + PNG_TypeToText(uType) + " chunk CRC";
                return(false);
            }

            /* Positioned at the next chunk's length field. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* PNG_IsAncillary:                                                   */
        /*                                                                    */
        /* Whether a chunk type may be ignored by a decoder that does not     */
        /* understand it.                                                     */
        /*                                                                    */
        /* The answer is one bit: bit 5 of the type's FIRST byte, which is    */
        /* the difference between an upper-case and a lower-case ASCII        */
        /* letter. Lower case means ancillary. The specification encodes      */
        /* three more properties in the other bytes' case bits -- private,    */
        /* reserved, and safe-to-copy -- none of which a decoder needs.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     uType  : Packed four-byte chunk type.                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool   : true when the chunk is ancillary and skippable.       */
        /*--------------------------------------------------------------------*/

        public static bool PNG_IsAncillary(uint uType)
        {
            /* Set bit means lower case means ancillary. */
            return((uType & PNG_ANCILLARY_BIT) != 0u);
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryParseIhdr:                                                  */
        /*                                                                    */
        /* Turns IHDR's thirteen bytes into a validated PNGH_clsHeader.       */
        /*                                                                    */
        /* THE DEPTH AND COLOR TYPE ARE NOT INDEPENDENT, and that is the      */
        /* validation worth doing properly. Each color type permits only      */
        /* certain depths:                                                    */
        /*                                                                    */
        /*   0  grayscale         1, 2, 4, 8, 16                              */
        /*   2  truecolor               8, 16                                 */
        /*   3  palette          1, 2, 4, 8                                   */
        /*   4  gray + alpha           8, 16                                  */
        /*   6  truecolor+alpha        8, 16                                  */
        /*                                                                    */
        /* The PNG depth/color-type table forbids 16-bit palette indices and  */
        /* 1-bit truecolor samples. Depth is per SAMPLE; these are format     */
        /* rules, not physical packing limits. Accepting either would put     */
        /* the scanline arithmetic into a state no later stage is written     */
        /* for.                                                               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIhdr  : IHDR's thirteen data bytes.                         */
        /*     hdrOut   : Receives the parsed header; null on failure.        */
        /*     sReason  : Receives "" or which field was rejected.            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when every field is valid and consistent.      */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryParseIhdr(byte[] arrIhdr, out PNGH_clsHeader hdrOut, out string sReason)
        {
            PNGH_clsHeader hdrNew;
            uint uWidth;
            uint uHeight;
            int iBitDepth;
            int iColorType;
            int iCompression;
            int iFilter;
            int iInterlace;

            /* Fail closed: no header unless every field below passes. */
            hdrOut  = null;
            sReason = "";

            /* The two sizes, big-endian and unsigned until the range test. */
            uWidth = ((uint)arrIhdr[0] << 24) | ((uint)arrIhdr[1] << 16) |
                     ((uint)arrIhdr[2] << 8) | (uint)arrIhdr[3];

            uHeight = ((uint)arrIhdr[4] << 24) | ((uint)arrIhdr[5] << 16) |
                      ((uint)arrIhdr[6] << 8) | (uint)arrIhdr[7];

            /* The five one-byte fields, in the specification's order. */
            iBitDepth    = (int)arrIhdr[8];
            iColorType   = (int)arrIhdr[9];
            iCompression = (int)arrIhdr[10];
            iFilter      = (int)arrIhdr[11];
            iInterlace   = (int)arrIhdr[12];

            if (uWidth == 0u || uHeight == 0u)
            {   /* The specification forbids a zero dimension outright. */
                sReason = "PNG: IHDR declares " + uWidth.ToString() + "x" + uHeight.ToString();
                return(false);
            }

            if (uWidth > (uint)IMG_clsBuffer.IMG_MAX_DIMENSION ||
                uHeight > (uint)IMG_clsBuffer.IMG_MAX_DIMENSION)
            {   /* Beyond what this library will allocate; treat as corruption. */
                sReason = "PNG: " + uWidth.ToString() + "x" + uHeight.ToString() +
                          " exceeds the maximum dimension";
                return(false);
            }

            if (iBitDepth != 1 && iBitDepth != 2 && iBitDepth != 4 &&
                iBitDepth != 8 && iBitDepth != 16)
            {   /* Only these five depths exist. */
                sReason = "PNG: bit depth " + iBitDepth.ToString() + " is not 1, 2, 4, 8 or 16";
                return(false);
            }

            if (iColorType != PNG_COLOR_GRAY && iColorType != PNG_COLOR_RGB &&
                iColorType != PNG_COLOR_PALETTE && iColorType != PNG_COLOR_GRAY_ALPHA &&
                iColorType != PNG_COLOR_RGBA)
            {   /* 1 and 5 are the gaps in the bit-field encoding; see the   */
                /* constants above.                                          */
                sReason = "PNG: color type " + iColorType.ToString() + " is not 0, 2, 3, 4 or 6";
                return(false);
            }

            if (!Png_IsDepthValidForColorType(iBitDepth, iColorType))
            {   /* A legal depth and a legal color type that cannot go   */
                /* together; the table is in this function's header.     */
                sReason = "PNG: bit depth " + iBitDepth.ToString() +
                          " is not allowed with color type " + iColorType.ToString();
                return(false);
            }

            if (iCompression != 0)
            {   /* Deflate is the only method the format has ever defined. */
                sReason = "PNG: compression method " + iCompression.ToString() + " is not 0";
                return(false);
            }

            if (iFilter != 0)
            {   /* Likewise the only filter method defined. Note this is the   */
                /* filter METHOD, not the per-scanline filter TYPE -- method   */
                /* 0 is what says each scanline carries one of five filter     */
                /* type bytes, which the unfilter stage implements.            */
                sReason = "PNG: filter method " + iFilter.ToString() + " is not 0";
                return(false);
            }

            if (iInterlace != PNG_INTERLACE_NONE && iInterlace != PNG_INTERLACE_ADAM7)
            {   /* Only none and Adam7 exist. */
                sReason = "PNG: interlace method " + iInterlace.ToString() + " is not 0 or 1";
                return(false);
            }

            /* Every test passed: the fields, and the derived three. */
            hdrNew                       = new PNGH_clsHeader();
            hdrNew.PNGH_iWidth           = (int)uWidth;
            hdrNew.PNGH_iHeight          = (int)uHeight;
            hdrNew.PNGH_iBitDepth        = iBitDepth;
            hdrNew.PNGH_iColorType       = iColorType;
            hdrNew.PNGH_iInterlace       = iInterlace;
            hdrNew.PNGH_iSamplesPerPixel = PNG_SamplesForColorType(iColorType);
            hdrNew.PNGH_bIsPalettised    = (iColorType == PNG_COLOR_PALETTE);
            hdrNew.PNGH_bHasAlpha        = (iColorType == PNG_COLOR_GRAY_ALPHA ||
                                            iColorType == PNG_COLOR_RGBA);

            /* Handed back only now that it is complete. */
            hdrOut = hdrNew;

            /* Every field valid, and the derived values filled in. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_IsDepthValidForColorType:                                      */
        /*                                                                    */
        /* Whether a bit depth is permitted with a color type. The table is   */
        /* written out in Png_TryParseIhdr's header.                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBitDepth   : 1, 2, 4, 8 or 16.                                */
        /*     iColorType  : 0, 2, 3, 4 or 6.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when the combination is legal.              */
        /*--------------------------------------------------------------------*/

        private static bool Png_IsDepthValidForColorType(int iBitDepth, int iColorType)
        {
            if (iColorType == PNG_COLOR_GRAY)
            {   /* Grayscale is the only type that permits every depth,       */
                /* because one channel can be packed as finely as you like.   */
                return(true);
            }

            if (iColorType == PNG_COLOR_PALETTE)
            {   /* PNG permits palette indices only at depths 1, 2, 4 and 8.       */
                /* The entry's channel width does not determine its index width.   */
                return(iBitDepth == 1 || iBitDepth == 2 || iBitDepth == 4 || iBitDepth == 8);
            }

            /* Truecolor, gray+alpha and truecolor+alpha all carry two or   */
            /* more channels; PNG defines them only at depths 8 and 16.     */
            return(iBitDepth == 8 || iBitDepth == 16);
        }

        /*--------------------------------------------------------------------*/
        /* PNG_SamplesForColorType:                                           */
        /*                                                                    */
        /* How many samples each pixel carries in the FILE, which is not the  */
        /* same as how many channels the decoded image will have.             */
        /*                                                                    */
        /* The distinction matters and is a standing source of confusion: a   */
        /* palettised image has ONE sample per pixel in the file -- an index  */
        /* -- and three or four channels after the palette is applied. This   */
        /* function answers the file question, which is what the scanline     */
        /* arithmetic needs.                                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iColorType  : 0, 2, 3, 4 or 6.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int         : Samples per pixel in the file: 1, 2, 3 or 4 (1   */
        /*                   for any other value, which IHDR validation has   */
        /*                   already refused).                                */
        /*--------------------------------------------------------------------*/

        public static int PNG_SamplesForColorType(int iColorType)
        {
            if (iColorType == PNG_COLOR_RGB)
            {   /* Red, green, blue. */
                return(3);
            }

            if (iColorType == PNG_COLOR_GRAY_ALPHA)
            {   /* Grey and alpha. */
                return(2);
            }

            if (iColorType == PNG_COLOR_RGBA)
            {   /* Red, green, blue, alpha. */
                return(4);
            }

            /* Grayscale and palette both store a single sample per pixel --   */
            /* a grey level in one case, an index in the other.                */
            return(1);
        }

        /*--------------------------------------------------------------------*/
        /* PNG_TypeToText:                                                    */
        /*                                                                    */
        /* Renders a packed chunk type as its four ASCII characters, for      */
        /* failure messages.                                                  */
        /*                                                                    */
        /* Non-printable bytes become a dot rather than being emitted raw, so */
        /* a corrupt type in a log line cannot carry control characters into  */
        /* whatever reads it.                                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     uType  : Packed four-byte chunk type.                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     string : Four characters, a new string.  Never null.           */
        /*--------------------------------------------------------------------*/

        public static string PNG_TypeToText(uint uType)
        {
            char[] arrChars;
            int iByte;
            int i;

            /* One character per byte of the packed type. */
            arrChars = new char[4];

            for (i = 0; i < 4; i++)
            {   /* Most significant byte is the first character. */
                iByte = (int)((uType >> (24 - (i * 8))) & 0xFFu);

                if (iByte < 0x20 || iByte > 0x7E)
                {   /* Not printable ASCII; show a placeholder instead. */
                    arrChars[i] = '.';
                }
                else
                {   /* An ordinary printable character. */
                    arrChars[i] = (char)iByte;
                }
            }

            /* A safe four-character rendering. */
            return(new string(arrChars));
        }

        /*-----------------------------------------------------------------------*/
        /* PNG_TryWalkChunks:                                                    */
        /*                                                                       */
        /* Walks a whole PNG's chunk sequence, verifying its structure           */
        /* without decoding pixels: IHDR first, IEND last, every critical        */
        /* chunk recognised, every ancillary chunk skipped but a tRNS, which     */
        /* this decoder knows and so reads and CRC-checks.                       */
        /*                                                                       */
        /* NOTHING IN THIS LIBRARY CALLS THIS: it is a public entry point        */
        /* answering "is this file structurally sound" for a                     */
        /* fraction of the cost of a decode. The decoder has its own walk of     */
        /* the same shape, Png_TryGatherChunksInto, which reads the bodies it    */
        /* cares about instead of counting them.                                 */
        /*                                                                       */
        /* AN UNRECOGNISED CRITICAL CHUNK IS FATAL: an ancillary chunk a         */
        /* decoder skips cannot change the pixels, and a critical chunk it       */
        /* does not know might.                                                  */
        /*                                                                       */
        /* THE CHUNK ORDERING TABLE IS TESTED FOR WHAT A DECODE TURNS ON: the    */
        /* IDATs consecutive, and PLTE and tRNS before the first of them.  It    */
        /* is not a full conformance test of every ancillary chunk's place.      */
        /* The decoder's own walk, Png_TryGatherChunksInto, refuses a tRNS after */
        /* the first IDAT too, but neither a broken run of IDATs nor a late      */
        /* PLTE (what stb does with them is not established here).               */
        /* The walk does not apply the decoder's palette / transparency scope    */
        /* checks; success here is not a complete PNG conformance verdict.       */
        /* A null array throws.  The walk holds PLTE and tRNS to their largest   */
        /* lengths, in the decoder's words.                                      */
        /*                                                                       */
        /* Arguments:                                                            */
        /*     arrData        : Buffer holding the PNG file.  A null array       */
        /*                      throws ArgumentNullException.                    */
        /*     iOffset        : Index of the first byte of the image.            */
        /*     iLength        : Bytes available from iOffset.                    */
        /*     hdrOut         : Receives the parsed IHDR; null on failure.       */
        /*     iIdatCountOut  : Receives how many IDAT chunks were found.        */
        /*     lIdatBytesOut  : Receives their total data length.                */
        /*     sReason        : Receives "" or the first structural problem.     */
        /*                                                                       */
        /* Returns:                                                              */
        /*     bool           : true when the file is structurally sound.        */
        /*-----------------------------------------------------------------------*/

        public static bool PNG_TryWalkChunks(byte[] arrData, int iOffset, int iLength,
                                             out PNGH_clsHeader hdrOut, out int iIdatCountOut,
                                             out long lIdatBytesOut, out string sReason)
        {
            BYTER_clsReader brIn;
            byte[] arrBody;
            uint uLength;
            uint uType;
            bool bSeenIhdr;
            bool bSeenIend;
            bool bSeenIdat;
            bool bIdatEnded;

            /* Fail closed: no header until the walk below finishes.  The   */
            /* IDAT counts are kept as the walk goes, so a refused walk     */
            /* leaves the counts it had reached.                            */
            hdrOut        = null;
            iIdatCountOut = 0;
            lIdatBytesOut = 0;
            sReason       = "";

            if (arrData == null)
            {   /* Missing argument, not malformed image data. */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength, out sReason))
            {   /* The window itself is unusable. */
                return(false);
            }

            /* A reader over the window, offsets counting from its start. */
            brIn = new BYTER_clsReader(arrData, iOffset, iLength);

            if (!Png_TryReadSignature(brIn, out sReason))
            {   /* Not a PNG at all. */
                return(false);
            }

            /* None of the three chunks the rules below turn on is seen yet,   */
            /* and no chunk has yet ended a run of IDATs.                      */
            bSeenIhdr  = false;
            bSeenIend  = false;
            bSeenIdat  = false;
            bIdatEnded = false;

            while (!bSeenIend)
            {   /* One chunk per iteration, until IEND or a failure. */
                if (brIn.BYTER_Remaining() < 1)
                {   /* Ran out before IEND, so the file is truncated. A PNG   */
                    /* without its end marker is incomplete by definition.    */
                    sReason = "PNG: file ended without an IEND chunk";
                    return(false);
                }

                if (!PNG_TryReadChunkHeader(brIn, out uLength, out uType, out sReason))
                {   /* Malformed chunk header; the reader says how. */
                    return(false);
                }

                if (!bSeenIhdr && uType != PNG_TYPE_IHDR)
                {   /* IHDR must come first. */
                    sReason = "PNG: first chunk is " + PNG_TypeToText(uType) + ", not IHDR";
                    return(false);
                }

                if (uType == PNG_TYPE_IHDR)
                {   /* The image header. Exactly one, and it must be first. */
                    if (bSeenIhdr)
                    {   /* A second IHDR is malformed. */
                        sReason = "PNG: more than one IHDR chunk";
                        return(false);
                    }

                    if (uLength != (uint)PNG_IHDR_DATA_SIZE)
                    {   /* Fixed length; anything else is damage. */
                        sReason = "PNG: IHDR is " + uLength.ToString() + " bytes, not 13";
                        return(false);
                    }

                    if (!PNG_TryReadChunkBody(brIn, arrData, iOffset, uLength, uType,
                                              out arrBody, out sReason))
                    {   /* Truncated or CRC mismatch. */
                        return(false);
                    }

                    if (!Png_TryParseIhdr(arrBody, out hdrOut, out sReason))
                    {   /* A field was invalid; the parser says which. */
                        return(false);
                    }

                    /* Only a validated IHDR enables interpretation of later chunks. */
                    bSeenIhdr = true;
                }
                else if (uType == PNG_TYPE_IEND)
                {   /* The end marker. Its data length must be zero. */
                    if (uLength != 0u)
                    {   /* IEND carries no data. */
                        sReason = "PNG: IEND carries " + uLength.ToString() + " bytes of data";
                        return(false);
                    }

                    if (!PNG_TryReadChunkBody(brIn, arrData, iOffset, uLength, uType,
                                              out arrBody, out sReason))
                    {   /* Even an empty chunk has a CRC to verify. */
                        return(false);
                    }

                    /* The verified empty IEND terminates this chunk walk. */
                    bSeenIend = true;
                }
                else if (uType == PNG_TYPE_IDAT)
                {   /* Pixel data. This walk counts and measures it rather   */
                    /* than decompressing it; the decoder inflates.          */
                    if (bIdatEnded)
                    {   /* Another chunk came between this IDAT and the last:    */
                        /* the specification's ordering table has the IDATs      */
                        /* consecutive, so the file is not structurally sound.   */
                        sReason = "PNG: an IDAT chunk follows other chunks after the image data; IDATs must be consecutive";
                        return(false);
                    }

                    if (!PNG_TryReadChunkBody(brIn, arrData, iOffset, uLength, uType,
                                              out arrBody, out sReason))
                    {   /* Truncated or CRC mismatch. */
                        return(false);
                    }

                    /* Count only complete IDAT bodies whose checksums passed. */
                    iIdatCountOut = iIdatCountOut + 1;
                    lIdatBytesOut = lIdatBytesOut + (long)uLength;
                    bSeenIdat     = true;
                }
                else if (uType == PNG_TYPE_PLTE || uType == PNG_TYPE_TRNS)
                {   /* Chunks this decoder KNOWS, so their bodies are read    */
                    /* and their CRCs verified. A corrupt palette or          */
                    /* transparency table is caught rather than passed on.    */
                    /*                                                        */
                    /* THIS TEST MUST COME BEFORE THE ANCILLARY TEST BELOW.   */
                    /* tRNS begins with a LOWER-CASE letter, so               */
                    /* PNG_IsAncillary says yes about it -- and that is       */
                    /* correct: the ancillary bit answers "may a decoder      */
                    /* that does NOT understand this chunk skip it?", and     */
                    /* for tRNS the answer is yes. But a decoder that DOES    */
                    /* understand it must not, and with the two branches      */
                    /* the other way round every tRNS chunk would fall into   */
                    /* the skip path and never be CRC-checked.                */
                    if (bSeenIdat)
                    {   /* After the image data: the ordering table puts PLTE   */
                        /* and tRNS before the first IDAT.                      */
                        sReason = "PNG: a " + PNG_TypeToText(uType) + " chunk follows the image data; it must precede the first IDAT";
                        return(false);
                    }

                    /* The declared length held to the specification's most   */
                    /* before the body is copied, as the decoder's own walk   */
                    /* does, so a damaged length cannot ask for a large       */
                    /* allocation: 256 three-byte palette entries, and one    */
                    /* tRNS alpha per entry.                                  */
                    if (uType == PNG_TYPE_PLTE && uLength > (uint)(PNG_PALETTE_MAX_ENTRIES * PNG_PALETTE_ENTRY_BYTES))
                    {   /* More than 256 entries can be: damage, not a palette. */
                        sReason = "PNG: PLTE is " + uLength.ToString() + " bytes, more than a palette can hold";
                        return(false);
                    }

                    if (uType == PNG_TYPE_TRNS && uLength > (uint)PNG_PALETTE_MAX_ENTRIES)
                    {   /* More alphas than a palette has entries: damage. */
                        sReason = "PNG: tRNS is " + uLength.ToString() + " bytes, more than any tRNS holds";
                        return(false);
                    }

                    if (!PNG_TryReadChunkBody(brIn, arrData, iOffset, uLength, uType,
                                              out arrBody, out sReason))
                    {   /* Truncated or CRC mismatch. */
                        return(false);
                    }
                }
                else if (PNG_IsAncillary(uType))
                {   /* Something optional this decoder does not use -- a      */
                    /* comment, a timestamp, a gamma value. Skip it without   */
                    /* checking its CRC; see PNG_TrySkipChunkBody.            */
                    if (!PNG_TrySkipChunkBody(brIn, uLength, uType, out sReason))
                    {   /* The chunk runs past the end of the file. */
                        return(false);
                    }

                    /* Once image data has been seen, any chunk here ends   */
                    /* the run of IDATs: one after it is refused above.     */
                    bIdatEnded = bSeenIdat;
                }
                else
                {   /* A CRITICAL chunk this decoder does not recognise, refused   */
                    /* as the file header says: it may change how the pixels       */
                    /* are to be read.                                             */
                    sReason = "PNG: unrecognised critical chunk " + PNG_TypeToText(uType);
                    return(false);
                }
            }

            if (!bSeenIdat)
            {   /* A PNG with no pixel data at all is not a usable image. */
                sReason = "PNG: no IDAT chunk";
                return(false);
            }

            /* Signature, IHDR, at least one IDAT, IEND, and every chunk   */
            /* between them either understood or safely skipped.           */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* PNG_TryDecode:                                                      */
        /*                                                                     */
        /* Decodes a PNG into a new IMG_clsBuffer.  The allocating form, kept  */
        /* for every existing caller: PNG_TryMeasureDecode says how large each */
        /* buffer must be, this makes them -- the joined compressed stream,    */
        /* the inflated stream, the staging array when the file needs one, and */
        /* the image (IMG_TryAllocate) -- and PNG_TryDecodeInto, the one       */
        /* implementation, fills them.  The file is therefore walked twice,    */
        /* each chunk's CRC checked both times; a caller decoding image after  */
        /* image measures and keeps its own buffers instead.                   */
        /*                                                                     */
        /* EVERY ALLOCATION SIZED BY THE FILE ANSWERS OUT-OF-MEMORY FALSE with */
        /* its size: the buffers here and each interlace pass's samples.  The  */
        /* reader, the header, the palette table and the two rows of unfilter  */
        /* scratch are small, and their out-of-memory is the runtime's.        */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrData  : Buffer holding the PNG file.  A null array throws    */
        /*                ArgumentNullException.                               */
        /*     iOffset  : Index of the first byte of the image.                */
        /*     iLength  : Bytes available from iOffset.                        */
        /*     imgOut   : Receives the decoded image; null on failure.         */
        /*     sReason  : Receives "" on success, or why it was refused.       */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool     : true when imgOut holds the decoded pixels.           */
        /*---------------------------------------------------------------------*/

        public static bool PNG_TryDecode(byte[] arrData, int iOffset, int iLength,
                                         out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer imgNew;
            byte[] arrIdat;
            byte[] arrRaw;
            byte[] arrStage8;
            ushort[] arrStage16;
            int iWidth;
            int iHeight;
            int iChannels;
            int iBitsPerSample;
            int iIdatBytes;
            int iRawBytes;
            int iStageSamples;

            /* Fail closed: no image unless the decode below reaches its end. */
            imgOut  = null;
            sReason = "";

            if (arrData == null)
            {   /* Missing argument, not malformed image data. */
                throw new ArgumentNullException("arrData");
            }

            /* Every size the decode needs, from a walk that copies nothing. */
            if (!PNG_TryMeasureDecode(arrData, iOffset, iLength, out iWidth, out iHeight,
                                      out iChannels, out iBitsPerSample, out iIdatBytes,
                                      out iRawBytes, out iStageSamples, out sReason))
            {   /* The file itself is refused; the walk's reason stands. */
                return(false);
            }

            try
            {   /* The two streams, each exactly the size the walk gave, so no   */
                /* memory for either is answered false, as the Try promises.     */
                arrIdat = new byte[iIdatBytes];
                arrRaw  = new byte[iRawBytes];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the streams: refused, their sizes named. */
                sReason = "PNG: no memory for " + iIdatBytes.ToString() + " bytes of image data and " +
                          iRawBytes.ToString() + " of scanlines";
                return(false);
            }

            /* The staging array, only when a palette or a transparent color   */
            /* has to be resolved, in the samples' own width.                  */
            arrStage8  = null;
            arrStage16 = null;

            if (iStageSamples > 0)
            {   /* The file's samples need a buffer of their own. */
                try
                {   /* As large as the file's samples, so no memory for it is   */
                    /* answered false, as the Try promises.                     */
                    if (iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                    {   /* Sixteen-bit samples: a ushort each. */
                        arrStage16 = new ushort[iStageSamples];
                    }
                    else
                    {   /* Eight bits or fewer, widened into a byte each. */
                        arrStage8 = new byte[iStageSamples];
                    }
                }
                catch (OutOfMemoryException)
                {   /* No memory for the staging: refused, the image named. */
                    sReason = "PNG: no memory to stage a " + iWidth.ToString() +
                              "x" + iHeight.ToString() + " image's samples";
                    return(false);
                }
            }

            if (!IMG_clsBuffer.IMG_TryAllocate(iWidth, iHeight, iChannels, iBitsPerSample,
                                               out imgNew, out sReason))
            {   /* IMG_TryAllocate refused (no memory, or a shape it declines);   */
                /* its reason stands.                                             */
                return(false);
            }

            /* The one implementation, into the buffers just made. */
            if (!PNG_TryDecodeInto(arrData, iOffset, iLength, arrIdat, arrRaw, arrStage8,
                                   arrStage16, imgNew, out sReason))
            {   /* A refusal of the file; its reason stands. */
                return(false);
            }

            /* Handed back only now that every stage has passed. */
            imgOut = imgNew;

            /* The decoded image, in arrays of its own. */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* PNG_TryMeasureDecode:                                                */
        /*                                                                      */
        /* Every size PNG_TryDecodeInto's buffers must have for this file,      */
        /* from a walk that verifies every chunk the decode reads but copies    */
        /* no image data: the image's shape (for the picture the caller         */
        /* supplies, whose shape must be exactly that), the joined compressed   */
        /* stream's length, the inflated stream's, and the staging array's      */
        /* sample count -- zero when the file's samples are the finished        */
        /* channels and no staging is needed.  A file this refuses,             */
        /* PNG_TryDecodeInto would refuse too, for the same reason.             */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     arrData        : Buffer holding the PNG file.  A null array      */
        /*                      throws ArgumentNullException.                   */
        /*     iOffset        : Index of the first byte of the image.           */
        /*     iLength        : Bytes available from iOffset.                   */
        /*     iWidth         : Receives the image's width.                     */
        /*     iHeight        : Receives its height.                            */
        /*     iChannels      : Receives the channels it decodes to (what the   */
        /*                      file means, Png_DecodedChannelCount).           */
        /*     iBitsPerSample : Receives IMG_BITS_8 or IMG_BITS_16.             */
        /*     iIdatBytes     : Receives the compressed stream's length.        */
        /*     iRawBytes      : Receives the inflated stream's length.          */
        /*     iStageSamples  : Receives the staging array's sample count, in   */
        /*                      the samples' width, or 0 for none.              */
        /*     sReason        : Receives "" on success, or why it was refused.  */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool           : true when every size was found; on false they   */
        /*                      are all 0.                                      */
        /*----------------------------------------------------------------------*/

        public static bool PNG_TryMeasureDecode(byte[] arrData, int iOffset, int iLength,
                                                out int iWidth, out int iHeight, out int iChannels,
                                                out int iBitsPerSample, out int iIdatBytes,
                                                out int iRawBytes, out int iStageSamples,
                                                out string sReason)
        {
            PNGH_clsHeader hdrIn;
            byte[] arrPlte;
            byte[] arrTrns;
            long lExpected;
            long lStage;
            int iPackedRowBytes;

            /* Fail closed: every size 0 unless the walk below succeeds. */
            iWidth         = 0;
            iHeight        = 0;
            iChannels      = 0;
            iBitsPerSample = 0;
            iIdatBytes     = 0;
            iRawBytes      = 0;
            iStageSamples  = 0;
            sReason        = "";

            if (arrData == null)
            {   /* Missing argument, not malformed image data. */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength, out sReason))
            {   /* The window itself is unusable; pass its reason up. */
                return(false);
            }

            /* The shared plan, counting the image data rather than copying it. */
            if (!Png_TryPlanDecode(arrData, iOffset, iLength, null, out hdrIn, out iIdatBytes,
                                   out arrPlte, out arrTrns, out iPackedRowBytes, out lExpected,
                                   out iChannels, out iBitsPerSample, out lStage, out sReason))
            {   /* The file is refused; what was counted is not handed back. */
                iIdatBytes     = 0;
                iChannels      = 0;
                iBitsPerSample = 0;
                return(false);
            }

            /* The sizes, each within an int (the plan refused anything larger). */
            iWidth        = hdrIn.PNGH_iWidth;
            iHeight       = hdrIn.PNGH_iHeight;
            iRawBytes     = (int)lExpected;
            iStageSamples = (int)lStage;

            /* Every buffer's size known. */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* Png_TryPlanDecode:                                                   */
        /*                                                                      */
        /* The decode's first stages, shared by PNG_TryMeasureDecode and        */
        /* PNG_TryDecodeInto so both reach the same verdict on a file: gather   */
        /* the chunks (into the caller's buffer, or counting only), decide      */
        /* whether they are legal together, and work out every size the rest    */
        /* of the decode needs.                                                 */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     arrData         : Buffer holding the PNG file.                   */
        /*     iOffset         : Index of the first byte of the image.          */
        /*     iLength         : Bytes available from iOffset.                  */
        /*     arrIdatBuf      : The caller's buffer for the compressed stream, */
        /*                       or null to count it only.                      */
        /*     hdrOut          : Receives the parsed IHDR.                      */
        /*     iIdatBytes      : Receives the compressed stream's length.       */
        /*     arrPlteOut      : Receives the PLTE body, or null.               */
        /*     arrTrnsOut      : Receives the tRNS body, or null.               */
        /*     iPackedRowBytes : Receives one packed scanline's bytes.          */
        /*     lExpected       : Receives the inflated stream's exact length.   */
        /*     iChannels       : Receives the channels it decodes to.           */
        /*     iBitsPerSample  : Receives IMG_BITS_8 or IMG_BITS_16.            */
        /*     lStageSamples   : Receives the staging array's sample count, or  */
        /*                       0 when the samples are the finished channels.  */
        /*     sReason         : Receives "" or why the file is refused.        */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool            : true when the file is sound and every size     */
        /*                       fits an int.                                   */
        /*----------------------------------------------------------------------*/

        private static bool Png_TryPlanDecode(byte[] arrData, int iOffset, int iLength,
                                              byte[] arrIdatBuf, out PNGH_clsHeader hdrOut,
                                              out int iIdatBytes, out byte[] arrPlteOut,
                                              out byte[] arrTrnsOut, out int iPackedRowBytes,
                                              out long lExpected, out int iChannels,
                                              out int iBitsPerSample, out long lStageSamples,
                                              out string sReason)
        {
            /* Fail closed: the sizes are defined before any test runs. */
            iPackedRowBytes = 0;
            lExpected       = 0L;
            iChannels       = 0;
            iBitsPerSample  = 0;
            lStageSamples   = 0L;

            if (!Png_TryGatherChunksInto(arrData, iOffset, iLength, arrIdatBuf, out hdrOut,
                                         out iIdatBytes, out arrPlteOut, out arrTrnsOut, out sReason))
            {   /* Bad signature, bad structure, a chunk failed its CRC, or   */
                /* the compressed stream does not fit the caller's buffer.    */
                return(false);
            }

            if (!Png_TryCheckDecodeScope(hdrOut, arrPlteOut, arrTrnsOut, out sReason))
            {   /* An illegal chunk combination or length; the reason says   */
                /* which.                                                    */
                return(false);
            }

            /*----------------------------------------------------------------*/
            /* PACKED SCANLINE WIDTH, which below a depth of 8 is not the     */
            /* pixel count times anything obvious.                            */
            /*                                                                */
            /* Samples are packed continuously across the row and each        */
            /* scanline restarts on a byte boundary, so the row's byte count  */
            /* is the total bit count ROUNDED UP. A 5-pixel 1-bit grayscale   */
            /* row is five bits, which is one byte with three bits of padding */
            /* -- and that padding is real, present in the file, and covered  */
            /* by the filters like any other byte. Computing this as anything */
            /* other than a round-up shears every sub-byte image whose width  */
            /* is not a multiple of the samples per byte.                     */
            /*----------------------------------------------------------------*/

            iPackedRowBytes = ((hdrOut.PNGH_iWidth * hdrOut.PNGH_iSamplesPerPixel *
                                hdrOut.PNGH_iBitDepth) + 7) / 8;

            /*-----------------------------------------------------------------*/
            /* HOW MANY BYTES THE STREAM MUST HOLD.                            */
            /*                                                                 */
            /* Each scanline is preceded by ONE filter byte, so the inflated   */
            /* stream is longer than the packed pixel data by exactly the row  */
            /* count. Computed in long: two dimensions times a channel count   */
            /* overflows an int a long way below the dimension cap that IHDR   */
            /* validation allows, and the overflow would give a small positive */
            /* expectation that every later check then passed.                 */
            /*                                                                 */
            /* AN INTERLACED FILE IS A SUM OVER ITS SEVEN PASSES, not one      */
            /* row-times-height product, because each pass has its own row     */
            /* width, its own padding and its own filter byte per row -- and   */
            /* because empty passes contribute nothing at all. Since this      */
            /* figure is the inflate CAP and the exact length required, not a  */
            /* hint, computing it the non-interlaced way for an interlaced     */
            /* file would refuse almost every such file -- all but the few     */
            /* small geometries whose passes happen to total the flat figure,  */
            /* as a 1x1 image's single pass does.                              */
            /*-----------------------------------------------------------------*/

            if (hdrOut.PNGH_iInterlace == PNG_INTERLACE_ADAM7)
            {   /* Seven passes, some of which may be absent. */
                lExpected = Png_Adam7RawLength(hdrOut);
            }
            else
            {   /* One image, one row width, one filter byte per row. */
                lExpected = ((long)iPackedRowBytes + 1L) * (long)hdrOut.PNGH_iHeight;
            }

            if (lExpected > (long)int.MaxValue)
            {   /* Legal by IHDR but larger than one array can hold. */
                sReason = "PNG: " + hdrOut.PNGH_iWidth.ToString() + "x" +
                          hdrOut.PNGH_iHeight.ToString() + " at depth " +
                          hdrOut.PNGH_iBitDepth.ToString() + " needs " +
                          lExpected.ToString() + " bytes of scanline data, which will not fit";
                return(false);
            }

            /* What the file means, which may be more than it stores. */
            iChannels = Png_DecodedChannelCount(hdrOut, arrTrnsOut != null);

            if (hdrOut.PNGH_iBitDepth == 16)
            {   /* Two bytes per sample on the wire, one ushort in memory. */
                iBitsPerSample = IMG_clsBuffer.IMG_BITS_16;
            }
            else
            {   /* Every depth from 1 to 8 widens into a byte. */
                iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
            }

            if (iChannels != hdrOut.PNGH_iSamplesPerPixel)
            {   /* A palette or a transparent color has to be resolved, so the   */
                /* file's samples need a staging array of their own, one         */
                /* sample per stored sample.  A palette cannot be 16-bit (IHDR   */
                /* validation refuses it), so at 16 the reason is tRNS alone.    */
                lStageSamples = (long)hdrOut.PNGH_iWidth * (long)hdrOut.PNGH_iHeight *
                                (long)hdrOut.PNGH_iSamplesPerPixel;

                if (lStageSamples > (long)int.MaxValue)
                {   /* Legal by IHDR, but the staging array would be larger   */
                    /* than one array can hold (a 1-bit palette image packs   */
                    /* eight samples to the byte, so its scanline data can    */
                    /* fit when this does not): refused here, so no caller    */
                    /* sizes a buffer from a count that will not narrow.      */
                    sReason = "PNG: " + hdrOut.PNGH_iWidth.ToString() + "x" +
                              hdrOut.PNGH_iHeight.ToString() + " needs " +
                              lStageSamples.ToString() + " staging samples, which will not fit";
                    return(false);
                }
            }

            /* The file is sound and every size is known. */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* PNG_TryDecodeIntoWork:                                               */
        /*                                                                      */
        /* Decodes a PNG into an IMG_clsBuffer: every depth from 1 to 16, every */
        /* color type including palette, tRNS in both of its forms, and         */
        /* Adam7 interlacing.  A refusal is a statement about the FILE, or      */
        /* that its size will not fit one array.                                */
        /*                                                                      */
        /* THE DECODED CHANNEL COUNT IS WHAT THE FILE MEANS, NOT WHAT IT        */
        /* STORES, and the two are not the same thing. A                        */
        /* palettised file stores ONE sample per pixel -- an index -- and       */
        /* means three channels, or four when tRNS gives its entries alpha. A   */
        /* grayscale file with a tRNS chunk stores one sample and means two.    */
        /* Png_DecodedChannelCount is the single place that mapping lives.      */
        /*                                                                      */
        /* Nothing beyond that is widened and nothing is dropped. A caller      */
        /* wanting a particular shape converts afterwards with                  */
        /* IMG_clsBuffer.IMG_TryConvertChannels; folding that into the          */
        /* decoder would give every codec in the library its own copy of the    */
        /* same conversion.                                                     */
        /*                                                                      */
        /* THE STAGES, and why they are separate functions: gather the          */
        /* chunks, decide whether the chunks are legal together, inflate,       */
        /* unfilter and unpack, then resolve the palette or the transparent     */
        /* color. Each fails for a different reason.                            */
        /*                                                                      */
        /* THE LAST STAGE NEEDS A STAGING BUFFER, AND ONLY SOMETIMES. When      */
        /* the file's samples ARE the finished channels -- truecolor or         */
        /* grayscale with no tRNS -- the unfilter writes straight into the      */
        /* image and there is no second pass at all. When a palette or a        */
        /* transparent color has to be resolved, the file samples are one       */
        /* thing and the output channels are another, so they cannot share a    */
        /* buffer. Allocating the staging array only in that case keeps the     */
        /* common path free of a whole-image copy.                              */
        /*                                                                      */
        /* IT ALLOCATES NO IMAGE-SIZED BUFFER: every one is the caller's --     */
        /* the unfilter's two-row workspace and, for an interlaced file, the    */
        /* pass buffer among them -- their sizes given by                       */
        /* PNG_TryMeasureDecodeWork.  A caller decoding image                   */
        /* after image keeps them.  EVERY BUFFER MAY BE LONGER THAN NEEDED --   */
        /* one large array reused for files of several sizes -- because every   */
        /* stage counts the image's own pixels and samples, never an array's    */
        /* length; a shorter one is refused.  The picture's SHAPE (width,       */
        /* height, channels, bits) must be exactly the file's, since it says    */
        /* what the samples mean.  What still allocates: small things -- the    */
        /* reader, the header, the PLTE and tRNS copies, the palette table,     */
        /* the inflater's working storage (made once per thread, then reused).  */
        /* PNG_TryDecodeInto, the old signature, is its cover: it makes the     */
        /* workspace and pass buffer itself and calls this.                     */
        /*                                                                      */
        /* A null arrData, arrIdat, arrRaw or imgOut throws                     */
        /* ArgumentNullException.                                               */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     arrData    : Buffer holding the PNG file.                        */
        /*     iOffset    : Index of the first byte of the image.               */
        /*     iLength    : Bytes available from iOffset.                       */
        /*     arrIdat    : The caller's buffer for the joined compressed       */
        /*                  stream, at least iIdatBytes long.                   */
        /*     arrRaw     : The caller's buffer for the inflated stream, at     */
        /*                  least iRawBytes long.                               */
        /*     arrStage8  : The 8-bit staging array, at least iStageSamples     */
        /*                  long, when the measure gave staging at 8 bits;      */
        /*                  else null (it is not looked at).                    */
        /*     arrStage16 : The 16-bit staging array, likewise at 16 bits.      */
        /*     arrWork    : The two-row workspace, at least the measured work   */
        /*                  bytes; a null or shorter one is refused.            */
        /*     arrPass8   : The pass buffer for an interlaced file of 1 to 8    */
        /*                  bits, at least the measured pass samples; else      */
        /*                  null (it is not looked at).                         */
        /*     arrPass16  : The same for an interlaced 16-bit file.  A needed   */
        /*                  pass buffer missing or short is refused.            */
        /*     imgOut     : The caller's picture, exactly the measured width,   */
        /*                  height, channels and bits, its sample array at      */
        /*                  least their count; filled in place.                 */
        /*     sReason    : Receives "" on success, or why it was refused.      */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool       : true when imgOut holds the decoded pixels; on       */
        /*                  false its samples and every buffer are undefined.   */
        /*----------------------------------------------------------------------*/

        public static bool PNG_TryDecodeIntoWork(byte[] arrData, int iOffset, int iLength,
                                                 byte[] arrIdat, byte[] arrRaw, byte[] arrStage8,
                                                 ushort[] arrStage16, byte[] arrWork, byte[] arrPass8,
                                                 ushort[] arrPass16, IMG_clsBuffer imgOut,
                                                 out string sReason)
        {
            PNGH_clsHeader hdrIn;
            byte[] arrPlte;
            byte[] arrTrns;
            byte[] arrStage;
            ushort[] arrStageWide;
            byte[] arrPassUse8;
            ushort[] arrPassUse16;
            byte[] arrPaletteRgba;
            int[] arrTransColor;
            long lExpected;
            long lStageSamples;
            int iPaletteCount;
            int iChannels;
            int iBitsPerSample;
            int iPackedRowBytes;
            int iIdatBytes;
            int iInflated;
            int iWorkBytes;
            int iPassSamples;
            int iLargestPass;
            bool bOverflow;

            /* Clear until something below is refused. */
            sReason = "";

            if (arrData == null || arrIdat == null || arrRaw == null || imgOut == null)
            {   /* A missing argument, not malformed image data. */
                throw new ArgumentNullException("arrData, arrIdat, arrRaw and imgOut must all be given");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength, out sReason))
            {   /* The window itself is unusable; pass its reason up. */
                return(false);
            }

            /* The shared plan: the chunks gathered into the caller's buffer,   */
            /* their legality, and every size the stages below need.            */
            if (!Png_TryPlanDecode(arrData, iOffset, iLength, arrIdat, out hdrIn, out iIdatBytes,
                                   out arrPlte, out arrTrns, out iPackedRowBytes, out lExpected,
                                   out iChannels, out iBitsPerSample, out lStageSamples, out sReason))
            {   /* The file is refused, or its image data does not fit arrIdat. */
                return(false);
            }

            if ((long)arrRaw.Length < lExpected)
            {   /* The inflated stream would not fit the caller's buffer. */
                sReason = "PNG: the scanline buffer holds " + arrRaw.Length.ToString() + " bytes but " +
                          lExpected.ToString() + " are needed";
                return(false);
            }

            /* The two working buffers, as PNG_TryMeasureDecodeWork names       */
            /* them: the two-row workspace always, and the pass buffer of the   */
            /* file's depth only for an interlaced file.                        */
            Png_DecodeWorkSizes(hdrIn, iPackedRowBytes, out iWorkBytes, out iPassSamples, out iLargestPass);

            if (arrWork == null || arrWork.Length < iWorkBytes)
            {   /* No workspace, or one shorter than two scanlines: refused. */
                sReason = "PNG: the row workspace must hold at least " + iWorkBytes.ToString() + " bytes";
                return(false);
            }

            if (iPassSamples > 0 && hdrIn.PNGH_iBitDepth == 16 &&
                (arrPass16 == null || arrPass16.Length < iPassSamples))
            {   /* An interlaced 16-bit file with no pass buffer, or a short one. */
                sReason = "PNG: the 16-bit pass buffer must hold at least " + iPassSamples.ToString() + " samples";
                return(false);
            }

            if (iPassSamples > 0 && hdrIn.PNGH_iBitDepth != 16 &&
                (arrPass8 == null || arrPass8.Length < iPassSamples))
            {   /* An interlaced file of 1 to 8 bits with no pass buffer, or a short one. */
                sReason = "PNG: the 8-bit pass buffer must hold at least " + iPassSamples.ToString() + " samples";
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgOut, out sReason))
            {   /* The caller's picture is not a consistent buffer at all. */
                sReason = "PNG: the picture given: " + sReason;
                return(false);
            }

            if (imgOut.IMG_iWidth != hdrIn.PNGH_iWidth || imgOut.IMG_iHeight != hdrIn.PNGH_iHeight ||
                imgOut.IMG_iChannels != iChannels || imgOut.IMG_iBitsPerSample != iBitsPerSample)
            {   /* The picture is not exactly this image's shape: refused,   */
                /* since filling it would put pixels where none belong.      */
                sReason = "PNG: the picture given is " + imgOut.IMG_iWidth.ToString() + "x" +
                          imgOut.IMG_iHeight.ToString() + ", " + imgOut.IMG_iChannels.ToString() +
                          " channels at " + imgOut.IMG_iBitsPerSample.ToString() + " bits; the file is " +
                          hdrIn.PNGH_iWidth.ToString() + "x" + hdrIn.PNGH_iHeight.ToString() + ", " +
                          iChannels.ToString() + " channels at " + iBitsPerSample.ToString() + " bits";
                return(false);
            }

            /*----------------------------------------------------------------*/
            /* THE EXPECTED SIZE IS PASSED AS THE INFLATE CAP, which turns    */
            /* ZLIB_clsStreamCodec's general output cap into an exact one.    */
            /* A PNG decoder is in the unusual position of knowing            */
            /* EXACTLY how many bytes the stream must produce -- IHDR says    */
            /* so -- and anything larger is malformed rather than merely      */
            /* suspicious.                                                    */
            /*                                                                */
            /* This IS stricter than the declared source. stb_image.h's       */
            /* stbi__create_png_image_raw tests only that there is enough     */
            /* data, not exactly enough, and so accepts a longer stream. A    */
            /* stream that inflates to more than the geometry needs -- an     */
            /* extra scanline, say -- is refused here where stb reads it.     */
            /* This cap bounds the INFLATED output only: bytes left over      */
            /* after the zlib stream's own end, inside the last IDAT, are a   */
            /* different matter that this cap does not see.                   */
            /*----------------------------------------------------------------*/

            if (!ZLIB_clsStreamCodec.ZLIB_TryInflateInto(arrIdat, 0, iIdatBytes, arrRaw, 0, (int)lExpected,
                                                         out iInflated, out bOverflow, out sReason))
            {   /* Not a zlib stream, a wrong Adler trailer, or more output   */
                /* than the declared geometry can account for.                */
                sReason = "PNG: IDAT " + sReason;
                return(false);
            }

            if ((long)iInflated < lExpected)
            {   /* Inflated cleanly but produced fewer bytes than the           */
                /* geometry needs, so at least one scanline is simply absent.   */
                sReason = "PNG: IDAT inflated to " + iInflated.ToString() +
                          " bytes but " + lExpected.ToString() + " are needed for " +
                          hdrIn.PNGH_iWidth.ToString() + "x" + hdrIn.PNGH_iHeight.ToString();
                return(false);
            }

            /*----------------------------------------------------------------*/
            /* Staging, in whichever width the samples are. Exactly one of    */
            /* the two staging references is non-null, and the unfilter pass  */
            /* is told both so it can write into the right one without the    */
            /* caller having to split into two loops.  Where the file's       */
            /* samples ARE the finished channels, the "staging" is the        */
            /* picture itself and there is no second pass; otherwise it is    */
            /* the caller's staging array, which must hold at least the       */
            /* file's sample count -- the unfilter, the palette and the       */
            /* transparent-color passes count the image's pixels, never the   */
            /* array's length, so a longer reused one is fine.                */
            /*----------------------------------------------------------------*/

            arrStage     = null;
            arrStageWide = null;

            if (lStageSamples == 0L)
            {   /* Nothing left to resolve; write straight into the picture. */
                if (iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                {   /* Sixteen-bit samples. */
                    arrStageWide = imgOut.IMG_arrSamples16;
                }
                else
                {   /* Eight bits or fewer. */
                    arrStage = imgOut.IMG_arrSamples8;
                }
            }
            else if (iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
            {   /* Sixteen-bit with tRNS (a palette cannot be 16-bit): the   */
                /* caller's 16-bit staging array, at least the size.         */
                if (arrStage16 == null || (long)arrStage16.Length < lStageSamples)
                {   /* Missing or shorter than the file's sample count: refused. */
                    sReason = "PNG: the 16-bit staging array must hold at least " +
                              lStageSamples.ToString() + " samples";
                    return(false);
                }

                /* The caller's 16-bit staging array, used in place. */
                arrStageWide = arrStage16;
            }
            else
            {   /* A palette or a transparent color at 8 bits or fewer: the   */
                /* caller's 8-bit staging array, at least the size.           */
                if (arrStage8 == null || (long)arrStage8.Length < lStageSamples)
                {   /* Missing or shorter than the file's sample count: refused. */
                    sReason = "PNG: the 8-bit staging array must hold at least " +
                              lStageSamples.ToString() + " samples";
                    return(false);
                }

                /* The caller's 8-bit staging array, used in place; only   */
                /* the image's samples are touched, however long it is.    */
                arrStage = arrStage8;
            }

            if (hdrIn.PNGH_iInterlace == PNG_INTERLACE_ADAM7)
            {   /* Seven sparse sub-images, each unfiltered on its own          */
                /* geometry and then scattered into place.                      */
                /* Only the pass buffer of the file's depth is handed on: the   */
                /* scatter reads whichever is non-null, so a caller's buffer    */
                /* of the other width must not reach it.                        */
                arrPassUse8  = null;
                arrPassUse16 = null;

                if (hdrIn.PNGH_iBitDepth == 16)
                {   /* Sixteen-bit samples: the wide pass buffer. */
                    arrPassUse16 = arrPass16;
                }
                else
                {   /* One to eight bits, widened into bytes. */
                    arrPassUse8 = arrPass8;
                }

                if (!Png_TryDeinterlace(arrRaw, hdrIn, arrWork, arrPassUse8, arrPassUse16, arrStage,
                                        arrStageWide, out sReason))
                {   /* A bad filter byte, or a pass that ran off the stream. */
                    return(false);
                }
            }
            else if (!Png_TryUnfilterImage(arrRaw, 0, hdrIn, hdrIn.PNGH_iWidth,
                                           hdrIn.PNGH_iHeight, iPackedRowBytes, arrWork,
                                           arrStage, arrStageWide, out sReason))
            {   /* Some scanline declared a filter type that does not exist. */
                return(false);
            }

            if (hdrIn.PNGH_bIsPalettised)
            {   /* Turn indices into real colors. The palette carries alpha     */
                /* whether or not tRNS supplied any, so one expansion handles   */
                /* both the three- and four-channel cases.                      */
                arrPaletteRgba = Png_BuildPaletteRgba(arrPlte, arrTrns, out iPaletteCount);

                if (!Png_TryExpandPalette(arrStage, hdrIn.PNGH_iWidth * hdrIn.PNGH_iHeight,
                                          arrPaletteRgba, iPaletteCount,
                                          iChannels, imgOut.IMG_arrSamples8, out sReason))
                {   /* An index naming an entry the palette does not have. */
                    return(false);
                }
            }
            else if (arrTrns != null)
            {   /* Color type 0 or 2 naming a single fully transparent        */
                /* color. Every pixel matching it becomes transparent and     */
                /* every other pixel opaque, which is why the output gained   */
                /* an alpha channel the file does not store.                  */
                arrTransColor = Png_ReadTransparentColor(hdrIn, arrTrns);

                if (iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                {   /* Same rule, wider samples, and an opaque alpha of   */
                    /* 0xFFFF rather than 0xFF.                           */
                    Png_ApplyTransparentColor16(arrStageWide, hdrIn.PNGH_iWidth * hdrIn.PNGH_iHeight,
                                                hdrIn.PNGH_iSamplesPerPixel,
                                                arrTransColor, imgOut.IMG_arrSamples16);
                }
                else
                {   /* Eight bits or fewer, already widened into bytes. */
                    Png_ApplyTransparentColor(arrStage, hdrIn.PNGH_iWidth * hdrIn.PNGH_iHeight,
                                              hdrIn.PNGH_iSamplesPerPixel,
                                              arrTransColor, imgOut.IMG_arrSamples8);
                }
            }

            /* Every scanline reconstructed, unpacked, and resolved through     */
            /* the palette or the transparent color where one applied, in the   */
            /* caller's picture.                                                */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* PNG_TryDecodeInto:                                                   */
        /*                                                                      */
        /* PNG_TryDecodeIntoWork under its old signature, kept for every        */
        /* existing caller: the streams, staging and picture are the caller's,  */
        /* as before, and the unfilter's two-row workspace and, for an          */
        /* interlaced file, the pass buffer are made here, at the sizes         */
        /* PNG_TryMeasureDecodeWork gives.  A caller that must not allocate     */
        /* calls the Work form.  A null arrData throws, as the Work form's      */
        /* does.                                                                */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     arrData    : Buffer holding the PNG file.                        */
        /*     iOffset    : Index of the first byte of the image.               */
        /*     iLength    : Bytes available from iOffset.                       */
        /*     arrIdat    : The caller's buffer for the joined compressed       */
        /*                  stream.                                             */
        /*     arrRaw     : The caller's buffer for the inflated stream.        */
        /*     arrStage8  : The 8-bit staging array, or null.                   */
        /*     arrStage16 : The 16-bit staging array, or null.                  */
        /*     imgOut     : The caller's picture, exactly the measured shape.   */
        /*     sReason    : Receives "" on success, or why it was refused.      */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool       : the Work form's answer; false too, with a reason,   */
        /*                  for no memory for the two buffers made here.        */
        /*----------------------------------------------------------------------*/

        public static bool PNG_TryDecodeInto(byte[] arrData, int iOffset, int iLength,
                                             byte[] arrIdat, byte[] arrRaw, byte[] arrStage8,
                                             ushort[] arrStage16, IMG_clsBuffer imgOut,
                                             out string sReason)
        {
            PNGH_clsHeader hdrIn;
            byte[] arrWork;
            byte[] arrPass8;
            ushort[] arrPass16;
            int iPackedRowBytes;
            int iWorkBytes;
            int iPassSamples;
            int iLargestPass;

            if (arrData == null)
            {   /* No file: the Work form's own exception, word for word. */
                throw new ArgumentNullException("arrData, arrIdat, arrRaw and imgOut must all be given");
            }

            /* The header, which sizes the two buffers.  A file it refuses is   */
            /* refused again by the Work form, so only its sizes are wanted.    */
            if (!PNG_TryReadHeader(arrData, iOffset, iLength, out hdrIn, out sReason))
            {   /* Not a PNG the header reader accepts: refused with its reason. */
                return(false);
            }

            /* The image's packed scanline, then the two buffers' sizes. */
            iPackedRowBytes = (int)((((long)hdrIn.PNGH_iWidth * (long)hdrIn.PNGH_iSamplesPerPixel *
                                      (long)hdrIn.PNGH_iBitDepth) + 7L) / 8L);
            Png_DecodeWorkSizes(hdrIn, iPackedRowBytes, out iWorkBytes, out iPassSamples, out iLargestPass);
            arrPass8  = null;
            arrPass16 = null;

            /* The two-row workspace, small beside the image: its       */
            /* out-of-memory is the runtime's, as the unfilter's was.   */
            arrWork = new byte[iWorkBytes];

            try
            {   /* An interlaced file: the pass buffer, in the file's width. */
                if (iPassSamples > 0 && hdrIn.PNGH_iBitDepth == 16)
                {   /* Sixteen-bit samples. */
                    arrPass16 = new ushort[iPassSamples];
                }
                else if (iPassSamples > 0)
                {   /* One to eight bits, widened into bytes. */
                    arrPass8 = new byte[iPassSamples];
                }
            }
            catch (OutOfMemoryException)
            {   /* No memory for it: refused, the largest pass and its size   */
                /* named, in the words the deinterlacer used for each pass.   */
                sReason = "PNG: interlace pass " + iLargestPass.ToString() + ": no memory for its " +
                          Png_Adam7PassWidth(hdrIn.PNGH_iWidth, iLargestPass).ToString() + "x" +
                          Png_Adam7PassHeight(hdrIn.PNGH_iHeight, iLargestPass).ToString() + " samples";
                return(false);
            }

            /* The one implementation, into the caller's buffers and these. */
            return(PNG_TryDecodeIntoWork(arrData, iOffset, iLength, arrIdat, arrRaw, arrStage8, arrStage16,
                                         arrWork, arrPass8, arrPass16, imgOut, out sReason));
        }

        /*----------------------------------------------------------------------*/
        /* PNG_TryMeasureDecodeWork:                                            */
        /*                                                                      */
        /* PNG_TryMeasureDecode's answers -- the shape and the stream and       */
        /* staging sizes -- and the two more PNG_TryDecodeIntoWork takes: the   */
        /* unfilter's two-row workspace in bytes, and for an interlaced file    */
        /* the pass buffer's samples (8- or 16-bit, by the depth; 0 for a file  */
        /* not interlaced).  It checks what PNG_TryMeasureDecode checks, joins  */
        /* nothing and allocates nothing.                                       */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     arrData ... iStageSamples : as PNG_TryMeasureDecode's.           */
        /*     iWorkBytes     : Receives the workspace's bytes.                 */
        /*     iPassSamples   : Receives the pass buffer's samples.             */
        /*     sReason        : Receives "" or why the file was refused.        */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool           : true with every figure set; false as            */
        /*                      PNG_TryMeasureDecode refuses.                   */
        /*----------------------------------------------------------------------*/

        public static bool PNG_TryMeasureDecodeWork(byte[] arrData, int iOffset, int iLength,
                                                    out int iWidth, out int iHeight, out int iChannels,
                                                    out int iBitsPerSample, out int iIdatBytes,
                                                    out int iRawBytes, out int iStageSamples,
                                                    out int iWorkBytes, out int iPassSamples,
                                                    out string sReason)
        {
            PNGH_clsHeader hdrIn;
            int iPackedRowBytes;
            int iLargestPass;

            /* Nothing to report until the measure accepts the file. */
            iWorkBytes   = 0;
            iPassSamples = 0;

            /* Everything PNG_TryMeasureDecode checks and answers. */
            if (!PNG_TryMeasureDecode(arrData, iOffset, iLength, out iWidth, out iHeight, out iChannels,
                                      out iBitsPerSample, out iIdatBytes, out iRawBytes, out iStageSamples,
                                      out sReason))
            {   /* The file is refused; its reason stands. */
                return(false);
            }

            /* The header, which the measure has accepted, for the two buffers. */
            if (!PNG_TryReadHeader(arrData, iOffset, iLength, out hdrIn, out sReason))
            {   /* A guard: the measure read this same header. */
                return(false);
            }

            /* The image's packed scanline, then the two buffers' sizes. */
            iPackedRowBytes = (int)((((long)hdrIn.PNGH_iWidth * (long)hdrIn.PNGH_iSamplesPerPixel *
                                      (long)hdrIn.PNGH_iBitDepth) + 7L) / 8L);
            Png_DecodeWorkSizes(hdrIn, iPackedRowBytes, out iWorkBytes, out iPassSamples, out iLargestPass);

            /* Every figure the Work form needs. */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* Png_TryGatherChunksInto:                                             */
        /*                                                                      */
        /* Walks the chunk sequence the way PNG_TryWalkChunks does, but         */
        /* KEEPS what it finds: the parsed IHDR, every IDAT body joined into    */
        /* the caller's buffer, and the PLTE and tRNS bodies when present.      */
        /* Given no buffer it joins nothing and only counts the IDAT bytes,     */
        /* each chunk still verified -- the measuring walk, so a caller can     */
        /* size the buffer for the real one.  The PLTE and tRNS bodies are      */
        /* small (a few hundred bytes at most) and are copied either way.       */
        /*                                                                      */
        /* THE IDAT BODIES ARE ONE ZLIB STREAM, NOT SEVERAL. A PNG may split    */
        /* its compressed data across any number of IDAT chunks and the split   */
        /* points are arbitrary -- they can fall in the middle of a deflate     */
        /* symbol. So the pieces must be concatenated and inflated once;        */
        /* inflating them individually cannot work and would fail in a way      */
        /* that looks like data corruption rather than like a decoder bug.      */
        /*                                                                      */
        /* This is a SECOND walk rather than an extension of                    */
        /* PNG_TryWalkChunks, which answers "is this file structurally sound"   */
        /* without a decode and has no use for the output parameters only a     */
        /* decoder wants.  Unlike that walk, it refuses neither a run of IDATs  */
        /* broken by another chunk nor a PLTE after the first IDAT: the IDATs   */
        /* are joined wherever they stand and the palette is taken as found,    */
        /* so such a file decodes where the structural walk calls it unsound.   */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     arrData       : Buffer holding the PNG file.                     */
        /*     iOffset       : Index of the first byte of the image.            */
        /*     iLength       : Bytes available from iOffset.                    */
        /*     arrIdatBuf    : The caller's buffer for the joined IDAT bodies,  */
        /*                     or null to count them only.                      */
        /*     hdrOut        : Receives the parsed IHDR; null on failure.       */
        /*     iIdatBytes    : Receives the joined IDAT bodies' length; 0 on    */
        /*                     failure.                                         */
        /*     arrPlteOut    : Receives the PLTE body, or null when absent.     */
        /*     arrTrnsOut    : Receives the tRNS body, or null when absent.     */
        /*     sReason       : Receives "" or the first structural problem.     */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool          : true when the file is sound and, given a         */
        /*                     buffer, it holds the complete compressed         */
        /*                     stream from its start; false when the file is    */
        /*                     not sound or the stream does not fit the buffer. */
        /*----------------------------------------------------------------------*/

        private static bool Png_TryGatherChunksInto(byte[] arrData, int iOffset, int iLength,
                                                    byte[] arrIdatBuf, out PNGH_clsHeader hdrOut,
                                                    out int iIdatBytes, out byte[] arrPlteOut,
                                                    out byte[] arrTrnsOut, out string sReason)
        {
            BYTER_clsReader brIn;
            byte[] arrBody;
            long lIdat;
            uint uLength;
            uint uType;
            bool bSeenIhdr;
            bool bSeenIend;
            bool bSeenIdat;

            /* Fail closed: nothing comes back unless the walk finishes. */
            hdrOut     = null;
            iIdatBytes = 0;
            arrPlteOut = null;
            arrTrnsOut = null;
            sReason    = "";

            /* A reader over the window, offsets counting from its start. */
            brIn = new BYTER_clsReader(arrData, iOffset, iLength);

            if (!Png_TryReadSignature(brIn, out sReason))
            {   /* Not a PNG at all. */
                return(false);
            }

            /* No IDAT bytes yet, and none of the three rule chunks seen. */
            lIdat     = 0L;
            bSeenIhdr = false;
            bSeenIend = false;
            bSeenIdat = false;

            while (!bSeenIend)
            {   /* One chunk per iteration, until IEND or a failure. */
                if (brIn.BYTER_Remaining() < 1)
                {   /* Ran out before IEND; the file is incomplete. */
                    sReason = "PNG: file ended without an IEND chunk";
                    return(false);
                }

                if (!PNG_TryReadChunkHeader(brIn, out uLength, out uType, out sReason))
                {   /* Malformed chunk header; the reader says how. */
                    return(false);
                }

                if (!bSeenIhdr && uType != PNG_TYPE_IHDR)
                {   /* IHDR must come first. */
                    sReason = "PNG: first chunk is " + PNG_TypeToText(uType) + ", not IHDR";
                    return(false);
                }

                if (uType == PNG_TYPE_IHDR)
                {   /* The image header. Exactly one, and it must be first. */
                    if (bSeenIhdr)
                    {   /* A second IHDR is malformed. */
                        sReason = "PNG: more than one IHDR chunk";
                        return(false);
                    }

                    if (uLength != (uint)PNG_IHDR_DATA_SIZE)
                    {   /* Fixed length; anything else is damage. */
                        sReason = "PNG: IHDR is " + uLength.ToString() + " bytes, not 13";
                        return(false);
                    }

                    if (!PNG_TryReadChunkBody(brIn, arrData, iOffset, uLength, uType,
                                              out arrBody, out sReason))
                    {   /* Truncated or CRC mismatch. */
                        return(false);
                    }

                    if (!Png_TryParseIhdr(arrBody, out hdrOut, out sReason))
                    {   /* A field was invalid; the parser says which. */
                        return(false);
                    }

                    /* Only a validated IHDR enables interpretation of later chunks. */
                    bSeenIhdr = true;
                }
                else if (uType == PNG_TYPE_IEND)
                {   /* The end marker. Its data length must be zero. */
                    if (uLength != 0u)
                    {   /* IEND carries no data. */
                        sReason = "PNG: IEND carries " + uLength.ToString() + " bytes of data";
                        return(false);
                    }

                    if (!PNG_TryReadChunkBody(brIn, arrData, iOffset, uLength, uType,
                                              out arrBody, out sReason))
                    {   /* Even an empty chunk has a CRC to verify. */
                        return(false);
                    }

                    /* The verified empty IEND terminates this chunk walk. */
                    bSeenIend = true;
                }
                else if (uType == PNG_TYPE_IDAT)
                {   /* Pixel data, appended to what came before; see this   */
                    /* function's header for why the pieces cannot be       */
                    /* inflated one at a time.                              */
                    if (lIdat + (long)uLength > (long)int.MaxValue)
                    {   /* The joined stream would pass what one array can hold. */
                        sReason = "PNG: the image data passes " + int.MaxValue.ToString() + " bytes";
                        return(false);
                    }

                    if (arrIdatBuf != null && lIdat + (long)uLength > (long)arrIdatBuf.Length)
                    {   /* More image data than the caller's buffer holds. */
                        sReason = "PNG: the image data passes the " + arrIdatBuf.Length.ToString() +
                                  "-byte buffer";
                        return(false);
                    }

                    /* Verified, and copied straight to its place in the   */
                    /* caller's buffer, or only verified when counting.    */
                    if (!PNG_TryReadChunkBodyInto(brIn, arrData, iOffset, uLength, uType,
                                                  arrIdatBuf, (int)lIdat, out sReason))
                    {   /* Truncated or CRC mismatch. */
                        return(false);
                    }

                    /* Counted, whether copied or not. */
                    lIdat     = lIdat + (long)uLength;
                    bSeenIdat = true;
                }
                else if (uType == PNG_TYPE_PLTE || uType == PNG_TYPE_TRNS)
                {   /* The palette and transparency chunks. Their bodies are   */
                    /* verified here so a corrupt palette is caught, and       */
                    /* kept, because the later stages read them.               */
                    /*                                                         */
                    /* THE ORDER OF THIS TEST AGAINST THE ANCILLARY ONE        */
                    /* BELOW IS LOAD-BEARING. tRNS is ANCILLARY by the case    */
                    /* rule -- lower-case 't' -- so with the branches the      */
                    /* other way round it would be skipped before ever         */
                    /* reaching here, and a truecolor image carrying a         */
                    /* transparent color would decode as fully opaque with     */
                    /* no complaint.                                           */
                    /*                                                         */
                    /* The declared length is held to the specification's      */
                    /* most BEFORE the body is copied, so a damaged length     */
                    /* cannot ask for a large allocation, even when only       */
                    /* measuring: a palette of 256 three-byte entries, and a   */
                    /* tRNS of one alpha per entry (a gray or truecolor tRNS   */
                    /* is smaller still).                                      */
                    if (uType == PNG_TYPE_PLTE && uLength > (uint)(PNG_PALETTE_MAX_ENTRIES * PNG_PALETTE_ENTRY_BYTES))
                    {   /* More than 256 entries can be: damage, not a palette. */
                        sReason = "PNG: PLTE is " + uLength.ToString() + " bytes, more than a palette can hold";
                        return(false);
                    }

                    if (uType == PNG_TYPE_TRNS && uLength > (uint)PNG_PALETTE_MAX_ENTRIES)
                    {   /* More alphas than a palette has entries: damage. */
                        sReason = "PNG: tRNS is " + uLength.ToString() + " bytes, more than any tRNS holds";
                        return(false);
                    }

                    if (!PNG_TryReadChunkBody(brIn, arrData, iOffset, uLength, uType,
                                              out arrBody, out sReason))
                    {   /* Truncated or CRC mismatch. */
                        return(false);
                    }

                    if (uType == PNG_TYPE_PLTE)
                    {   /* A palette, whether or not the color type uses one. */
                        if (arrPlteOut != null)
                        {   /* The specification allows at most one PLTE, and   */
                            /* two would leave which one wins undefined.        */
                            sReason = "PNG: more than one PLTE chunk";
                            return(false);
                        }

                        /* Kept for the scope check and the expansion. */
                        arrPlteOut = arrBody;
                    }
                    else
                    {   /* tRNS, whose two placement rules both matter. */
                        if (arrTrnsOut != null)
                        {   /* At most one, for the same reason as PLTE. */
                            sReason = "PNG: more than one tRNS chunk";
                            return(false);
                        }

                        if (bSeenIdat)
                        {   /* tRNS must precede the pixel data. A decoder     */
                            /* that streams IDAT as it arrives would already   */
                            /* have committed the pixels before learning       */
                            /* which color was meant to be transparent, so     */
                            /* the specification puts the chunk first and a    */
                            /* file that does not is malformed.                */
                            sReason = "PNG: tRNS appears after IDAT";
                            return(false);
                        }

                        if (hdrOut.PNGH_bIsPalettised && arrPlteOut == null)
                        {   /* For a palettised image tRNS lists one alpha     */
                            /* per PALETTE ENTRY, so it cannot be read -- or   */
                            /* even length-checked -- before the palette it    */
                            /* annotates has been seen. The specification      */
                            /* requires that order and this enforces it,       */
                            /* rather than deferring and guessing later.       */
                            sReason = "PNG: tRNS appears before PLTE on a palettised image";
                            return(false);
                        }

                        /* Kept; Png_TryCheckDecodeScope tests its length. */
                        arrTrnsOut = arrBody;
                    }
                }
                else if (PNG_IsAncillary(uType))
                {   /* Something optional this decoder does not use -- a      */
                    /* comment, a timestamp, a gamma value. Skipped without   */
                    /* checking its CRC; see PNG_TrySkipChunkBody.            */
                    if (!PNG_TrySkipChunkBody(brIn, uLength, uType, out sReason))
                    {   /* The chunk runs past the end of the file. */
                        return(false);
                    }
                }
                else
                {   /* A CRITICAL chunk this decoder does not recognise, refused   */
                    /* as the file header says: it may change how the pixels       */
                    /* are to be read.                                             */
                    sReason = "PNG: unrecognised critical chunk " + PNG_TypeToText(uType);
                    return(false);
                }
            }

            if (!bSeenIdat)
            {   /* No compressed data at all, so there is nothing to decode. */
                sReason = "PNG: no IDAT chunk";
                return(false);
            }

            /* The joined stream's length, which the walk kept within an int. */
            iIdatBytes = (int)lIdat;

            /* A sound container, its whole compressed stream joined or counted. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryCheckDecodeScope:                                           */
        /*                                                                    */
        /* Decides whether the chunks the walk gathered are legal together.   */
        /* Every check here says the FILE is wrong, whatever the name's       */
        /* "scope" suggests.                                                  */
        /*                                                                    */
        /* THE LEGALITY RULES, and what each one is actually about:           */
        /*                                                                    */
        /*   tRNS with color type 4 or 6    Those carry a real alpha sample   */
        /*                                  per pixel already, so a second,   */
        /*                                  contradictory transparency        */
        /*                                  statement has no defined meaning. */
        /*   PLTE with color type 0 or 4    Grayscale has no indices, so      */
        /*                                  there is nothing to look up.      */
        /*   PLTE with color type 2 or 6    LEGAL, and ignored. It is a       */
        /*                                  suggested palette for a display   */
        /*                                  that cannot manage truecolor and  */
        /*                                  says nothing about the pixels.    */
        /*   No PLTE with color type 3      Every sample is an index into a   */
        /*                                  table that is not there.          */
        /*                                                                    */
        /* THE LENGTH RULES ARE CHECKED HERE TOO, before anything is decoded, */
        /* because a tRNS of the wrong length is not a transparency the       */
        /* decoder can partly honour -- it means the file disagrees with      */
        /* itself about its own color type, and going on would apply          */
        /* whichever interpretation the code happened to be written for.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     hdrIn    : The parsed IHDR.                                    */
        /*     arrPlte  : The PLTE body, or null when absent.                 */
        /*     arrTrns  : The tRNS body, or null when absent.                 */
        /*     sReason  : Receives "" when legal, else why not.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the decoder can proceed.                  */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryCheckDecodeScope(PNGH_clsHeader hdrIn, byte[] arrPlte,
                                                    byte[] arrTrns, out string sReason)
        {
            int iPaletteCount;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            /*----------------------------------------------------------------*/
            /* PLTE rules.                                                    */
            /*----------------------------------------------------------------*/

            if (arrPlte != null && (hdrIn.PNGH_iColorType == PNG_COLOR_GRAY ||
                                    hdrIn.PNGH_iColorType == PNG_COLOR_GRAY_ALPHA))
            {   /* Grayscale has no indices, so a palette cannot mean          */
                /* anything; the specification forbids the pairing outright.   */
                sReason = "PNG: a PLTE chunk is not allowed with grayscale color type " +
                          hdrIn.PNGH_iColorType.ToString();
                return(false);
            }

            if (hdrIn.PNGH_bIsPalettised && arrPlte == null)
            {   /* Color type 3 stores nothing but indices, so without the   */
                /* table there is no image at all -- not a degraded one.     */
                sReason = "PNG: color type 3 has no PLTE chunk to index";
                return(false);
            }

            if (arrPlte != null)
            {   /* Validate the palette's own shape whether or not this     */
                /* color type will use it, because a malformed chunk is a   */
                /* malformed file either way.                               */
                if ((arrPlte.Length % PNG_PALETTE_ENTRY_BYTES) != 0 || arrPlte.Length == 0)
                {   /* Entries are exactly three bytes and there is at least   */
                    /* one, so any other length means the chunk is damaged     */
                    /* or was written by something confused.                   */
                    sReason = "PNG: PLTE is " + arrPlte.Length.ToString() +
                              " bytes, which is not a positive multiple of 3";
                    return(false);
                }

                /* Exactly divisible, as the test above proved. */
                iPaletteCount = arrPlte.Length / PNG_PALETTE_ENTRY_BYTES;

                if (iPaletteCount > PNG_PALETTE_MAX_ENTRIES)
                {   /* An index is at most 8 bits, so entries past 256 can   */
                    /* never be named by anything.                           */
                    sReason = "PNG: PLTE declares " + iPaletteCount.ToString() +
                              " entries, more than the 256 an index can reach";
                    return(false);
                }

                /* MORE ENTRIES THAN THE DEPTH CAN INDEX ARE ACCEPTED -- three    */
                /* in a one-bit image, say -- though the specification has a      */
                /* palette no longer than the depth allows.  stb accepts them     */
                /* too, testing only the 256 above, and an index cannot reach     */
                /* past its depth, so the surplus is never read and the picture   */
                /* is the one the file describes.                                 */
            }
            else
            {   /* No palette, so nothing to size the tRNS against below. */
                iPaletteCount = 0;
            }

            /*----------------------------------------------------------------*/
            /* tRNS rules. Its length is determined by the color type, and    */
            /* the three cases are genuinely different chunks wearing one     */
            /* name.                                                          */
            /*----------------------------------------------------------------*/

            if (arrTrns != null && hdrIn.PNGH_bHasAlpha)
            {   /* Color types 4 and 6 already carry alpha per pixel. */
                sReason = "PNG: a tRNS chunk is not allowed with color type " +
                          hdrIn.PNGH_iColorType.ToString() + ", which already carries alpha";
                return(false);
            }

            if (arrTrns != null && hdrIn.PNGH_bIsPalettised &&
                arrTrns.Length > iPaletteCount)
            {   /* One alpha per palette entry, and no more. FEWER is legal    */
                /* and common -- entries the chunk does not reach stay fully   */
                /* opaque -- which is why this is a maximum rather than an     */
                /* equality.                                                   */
                sReason = "PNG: tRNS gives " + arrTrns.Length.ToString() +
                          " alphas for a palette of " + iPaletteCount.ToString() + " entries";
                return(false);
            }

            if (arrTrns != null && !hdrIn.PNGH_bIsPalettised &&
                arrTrns.Length != (hdrIn.PNGH_iSamplesPerPixel * 2))
            {   /* One 16-BIT value per channel, so two bytes for grayscale   */
                /* and six for truecolor -- and the width is 16 bits even     */
                /* when the image's samples are narrower, which is the part   */
                /* that surprises people. Any other length means the file     */
                /* disagrees with its own color type.                         */
                sReason = "PNG: tRNS is " + arrTrns.Length.ToString() + " bytes, but color type " +
                          hdrIn.PNGH_iColorType.ToString() + " requires " +
                          (hdrIn.PNGH_iSamplesPerPixel * 2).ToString();
                return(false);
            }

            /* A palette if the image needs one and a well-formed tRNS if it   */
            /* has one.                                                        */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryUnfilterImage:                                              */
        /*                                                                    */
        /* Reverses the per-scanline filters and unpacks sub-byte samples,    */
        /* turning the inflated stream into one value per FILE SAMPLE: a byte */
        /* at depths 1 to 8, and at depth 16 a ushort, the two bytes joined   */
        /* by Png_CombineWideRow.                                             */
        /*                                                                    */
        /* Transcoded from stb_image.h v2.30 (nothings/stb, commit 2c980bb5), */
        /* stbi__create_png_image_raw, taking its depth-1-to-8 paths where    */
        /* the output channel count equals the file's. The alternating        */
        /* two-row workspace, the split of each filter into a first-pixel     */
        /* loop and a rest-of-row loop, and the Paeth formulation are all     */
        /* kept as they are there, so this function can be diffed against its */
        /* source.                                                            */
        /*                                                                    */
        /* THE FILTER STEP IS ONE BYTE BELOW A DEPTH OF 8, NOT ONE PIXEL, and */
        /* that single line is what makes sub-byte images work. The filters   */
        /* predict from "the pixel to the left", but when several samples     */
        /* share a byte that pixel is a fraction of a byte away and there is  */
        /* nothing to index. The specification's answer is that the step is   */
        /* the pixel size in bytes ROUNDED UP TO ONE, so below depth 8 every  */
        /* filter works byte by byte over the packed row and knows nothing    */
        /* about where the sample boundaries fall. Unpacking happens after,   */
        /* never before -- filtering the unpacked bytes would give different  */
        /* and wrong answers.                                                 */
        /*                                                                    */
        /* THE PREVIOUS ROW IS THE RECONSTRUCTED ONE, NOT THE FILTERED ONE.   */
        /* That is the single detail this whole function turns on. Every      */
        /* prediction refers to bytes as they will be AFTER decoding, both    */
        /* above and to the left, so the workspace has to hold the finished   */
        /* previous scanline while the current one is still being built. Two  */
        /* buffers, used alternately by row parity: row j writes into half    */
        /* (j & 1) and reads half (~j & 1), which is where row j-1 landed.    */
        /*                                                                    */
        /* WHY THERE IS NO SPECIAL FIRST-ROW HANDLING, and why that is not a  */
        /* deviation. Row 0 has no row above it, so every prediction must     */
        /* treat the bytes above as zero. stb cannot simply do that: its      */
        /* workspace comes from malloc and holds whatever was there before,   */
        /* so it carries a first_row_filter table that rewrites the five      */
        /* filters into equivalents that never read the row above -- Up       */
        /* becomes None, Paeth becomes Sub, Average becomes a synthetic sixth */
        /* filter. Here the caller's workspace is zero-filled first, so the   */
        /* row above genuinely IS all zeroes and the ordinary five filters    */
        /* already                                                            */
        /* produce the right answer. The equivalences stb's table encodes are */
        /* the proof: with b = 0, Up gives raw + 0 = None; with b = c = 0,    */
        /* Paeth returns a, which is Sub; with b = 0, Average's (a + 0) >> 1  */
        /* is stb's avg_first. Same output, one fewer table, and no synthetic */
        /* filter constant that does not exist in the specification.          */
        /*                                                                    */
        /* The two rows are the caller's workspace, so nothing is allocated.  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrRaw           : The inflated stream: for each scanline, one */
        /*                        filter byte then iPackedRowBytes filtered   */
        /*                        bytes. Must hold at least that much; the    */
        /*                        caller checks.                              */
        /*     iRawOffset       : Where in arrRaw this image's first filter   */
        /*                        byte sits. Zero for a whole image; for an   */
        /*                        Adam7 pass, wherever the preceding passes   */
        /*                        ended.                                      */
        /*     hdrIn            : The parsed IHDR, for the depth, the color   */
        /*                        type and the samples per pixel. NOT for the */
        /*                        geometry -- see iWidth and iHeight.         */
        /*     iWidth           : Width IN THIS CALL, which is the image's    */
        /*                        width for a whole image and the pass's own  */
        /*                        width for an Adam7 pass.                    */
        /*     iHeight          : Likewise the row count for this call.       */
        /*     iPackedRowBytes  : Bytes per scanline in the FILE, which is    */
        /*                        the row's bit count rounded up. Computed by */
        /*                        the caller, which needs it anyway to size   */
        /*                        the inflate cap.                            */
        /*     arrWorkIo        : The caller's two-row workspace, two         */
        /*                        scanlines of iPackedRowBytes or more;       */
        /*                        zeroed here, then overwritten.  The caller  */
        /*                        checks its length.                          */
        /*     arrDest8Io       : Receives one byte per FILE SAMPLE at every  */
        /*                        depth from 1 to 8, row major with no        */
        /*                        padding -- grey levels or palette indices   */
        /*                        or color channels, not necessarily          */
        /*                        finished pixels. Null at depth 16.          */
        /*     arrDest16Io      : The same, one ushort per sample, at depth   */
        /*                        16. Null at every other depth. Exactly one  */
        /*                        of the two destinations is non-null.        */
        /*     sReason          : Receives "" or which scanline was bad.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool             : true when every scanline was reconstructed. */
        /*                        Nothing is allocated.                       */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryUnfilterImage(byte[] arrRaw, int iRawOffset, PNGH_clsHeader hdrIn,
                                                 int iWidth, int iHeight, int iPackedRowBytes,
                                                 byte[] arrWorkIo, byte[] arrDest8Io, ushort[] arrDest16Io,
                                                 out string sReason)
        {
            byte[] arrWork;
            int iFilterBytes;
            int iSamplesPerRow;
            int iCur;
            int iPrior;
            int iDest;
            int iRawPos;
            int iFilter;
            int j;
            int k;

            /* Stays "" unless the refusal below replaces it. */
            sReason = "";

            /* What a finished row holds in the destination: one per sample. */
            iSamplesPerRow = iWidth * hdrIn.PNGH_iSamplesPerPixel;

            if (hdrIn.PNGH_iBitDepth < 8)
            {   /* Several samples share a byte, so the pixel to the left is    */
                /* not a whole number of bytes away; the specification's left   */
                /* neighbour is then the byte immediately before, so the step   */
                /* is one byte and the filters work over                        */
                /* packed bytes without knowing where samples begin.            */
                iFilterBytes = 1;
            }
            else if (hdrIn.PNGH_iBitDepth == 16)
            {   /* TWO bytes per sample, so a pixel is twice its sample         */
                /* count. The filters themselves are unchanged -- they work     */
                /* on BYTES and always have, and a 16-bit sample is simply      */
                /* two neighbouring bytes that get filtered independently       */
                /* against the two bytes one pixel to the left. Only the        */
                /* STEP changes for filtering; the filter recurrences are       */
                /* independent of sample depth. Final unpacking still selects   */
                /* the destination width.                                       */
                iFilterBytes = hdrIn.PNGH_iSamplesPerPixel * 2;
            }
            else
            {   /* One byte per sample, so a pixel is its sample count. */
                iFilterBytes = hdrIn.PNGH_iSamplesPerPixel;
            }

            /* The caller's two scanlines of workspace, zero-filled, which is   */
            /* what makes row 0's "row above" correct without a special case:   */
            /* a reused workspace holds the last image's or pass's rows.        */
            arrWork = arrWorkIo;
            Array.Clear(arrWork, 0, iPackedRowBytes * 2);

            /* The stream cursor starts at this image or pass's first filter byte. */
            iRawPos = iRawOffset;

            for (j = 0; j < iHeight; j++)
            {   /* One scanline per iteration. The halves swap roles every   */
                /* row so the finished previous row is always readable.      */
                iCur   = (j & 1) * iPackedRowBytes;
                iPrior = ((~j) & 1) * iPackedRowBytes;
                iDest  = j * iSamplesPerRow;

                /* The row's filter byte, ahead of its data. */
                iFilter = (int)arrRaw[iRawPos];
                iRawPos = iRawPos + 1;

                if (iFilter > PNG_FILTER_PAETH)
                {   /* Only five filter types are defined, and a sixth value   */
                    /* means the stream is not what IHDR said it was. Refuse   */
                    /* rather than guessing which filter was meant.            */
                    sReason = "PNG: scanline " + j.ToString() + " declares filter type " +
                              iFilter.ToString() + ", which is not 0 to 4";
                    return(false);
                }

                if (iFilter == PNG_FILTER_NONE)
                {   /* No prediction at all: the bytes are already the          */
                    /* samples, so this is a straight copy into the             */
                    /* workspace, which the next row may need as its "above".   */
                    Array.Copy(arrRaw, iRawPos, arrWork, iCur, iPackedRowBytes);
                }
                else if (iFilter == PNG_FILTER_SUB)
                {   /* Predict from the pixel to the left. The first pixel of   */
                    /* the row has nothing to its left, so its bytes stand as   */
                    /* they are -- that is the first-pixel copy, and it is      */
                    /* why the second loop starts at iFilterBytes.              */
                    Array.Copy(arrRaw, iRawPos, arrWork, iCur, iFilterBytes);

                    for (k = iFilterBytes; k < iPackedRowBytes; k++)
                    {   /* Add back the already-reconstructed byte one whole   */
                        /* pixel to the left, within this same row.            */
                        arrWork[iCur + k] = (byte)((arrRaw[iRawPos + k] +
                            arrWork[iCur + k - iFilterBytes]) & 0xFF);
                    }
                }
                else if (iFilter == PNG_FILTER_UP)
                {   /* Predict from the byte directly above. No first-pixel     */
                    /* special case: every byte in the row has one above it,    */
                    /* and on row 0 that is the zeroed half of the workspace.   */
                    for (k = 0; k < iPackedRowBytes; k++)
                    {   /* Add back the finished byte from the previous row. */
                        arrWork[iCur + k] = (byte)((arrRaw[iRawPos + k] +
                            arrWork[iPrior + k]) & 0xFF);
                    }
                }
                else if (iFilter == PNG_FILTER_AVERAGE)
                {   /* Predict from the mean of left and above, rounded DOWN.   */
                    /* The floor matters: the encoder used the same floor, so   */
                    /* rounding differently here would drift by a unit per      */
                    /* byte and produce an image that looks almost right.       */
                    for (k = 0; k < iFilterBytes; k++)
                    {   /* First pixel: nothing to the left, so the mean is   */
                        /* of the above byte and zero.                        */
                        arrWork[iCur + k] = (byte)((arrRaw[iRawPos + k] +
                            (arrWork[iPrior + k] >> 1)) & 0xFF);
                    }

                    for (k = iFilterBytes; k < iPackedRowBytes; k++)
                    {   /* Both neighbours present. The sum is taken in int     */
                        /* before the shift: two bytes can sum past 255 and a   */
                        /* byte-width add would wrap before the halving.        */
                        arrWork[iCur + k] = (byte)((arrRaw[iRawPos + k] +
                            (((int)arrWork[iPrior + k] +
                              (int)arrWork[iCur + k - iFilterBytes]) >> 1)) & 0xFF);
                    }
                }
                else
                {   /* Paeth: predict with whichever of left, above and      */
                    /* above-left is closest to left + above - above-left.   */
                    for (k = 0; k < iFilterBytes; k++)
                    {   /* First pixel: left and above-left are both zero,   */
                        /* and Paeth(0, b, 0) is b, so this reduces to Up.   */
                        arrWork[iCur + k] = (byte)((arrRaw[iRawPos + k] +
                            arrWork[iPrior + k]) & 0xFF);
                    }

                    for (k = iFilterBytes; k < iPackedRowBytes; k++)
                    {   /* All three neighbours present. */
                        arrWork[iCur + k] = (byte)((arrRaw[iRawPos + k] +
                            Png_PaethPredictor((int)arrWork[iCur + k - iFilterBytes],
                                               (int)arrWork[iPrior + k],
                                               (int)arrWork[iPrior + k - iFilterBytes])) & 0xFF);
                    }
                }

                /* Step past this scanline's filtered bytes. The filter byte   */
                /* was consumed separately above.                              */
                iRawPos = iRawPos + iPackedRowBytes;

                if (hdrIn.PNGH_iBitDepth == 8)
                {   /* One byte per sample already, so the reconstructed row   */
                    /* IS the output row and nothing needs unpacking.          */
                    Array.Copy(arrWork, iCur, arrDest8Io, iDest, iSamplesPerRow);
                }
                else if (hdrIn.PNGH_iBitDepth == 16)
                {   /* Two bytes per sample, big-endian on the wire, joined   */
                    /* into host-order ushorts here.                          */
                    Png_CombineWideRow(arrWork, iCur, arrDest16Io, iDest, iSamplesPerRow);
                }
                else
                {   /* Samples narrower than a byte, packed several to a   */
                    /* byte, most significant first.                       */
                    Png_ExpandPackedRow(arrWork, iCur, arrDest8Io, iDest, iSamplesPerRow,
                                        hdrIn.PNGH_iBitDepth, hdrIn.PNGH_iColorType);
                }
            }

            /* Every scanline reconstructed, and unpacked where it needed it. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_Adam7PassWidth:                                                */
        /*                                                                    */
        /* How many pixels across one interlace pass is, for a given image    */
        /* width.                                                             */
        /*                                                                    */
        /* The arithmetic is a ceiling divide of the pixels the pass's grid   */
        /* reaches. It can legitimately come out ZERO -- pass 1 starts at     */
        /* column 4, so an image three pixels wide has no pass-1 columns at   */
        /* all -- and a zero here means the pass is absent from the stream    */
        /* entirely rather than present and empty.                            */
        /*                                                                    */
        /* THE NUMERATOR CANNOT GO NEGATIVE, though its first subtraction     */
        /* can (a width of 1 less an origin of 4 is -3), which is worth       */
        /* knowing because C# integer division truncates toward zero and      */
        /* would give the wrong answer for a negative numerator. The largest  */
        /* origin is 4 and it pairs with a spacing of 8, so its numerator's   */
        /* least is 1 - 4 + 8 - 1, which is 4; the other pairings with an     */
        /* origin, 2 by 4 and 1 by 2, reach 2 and 1, and none goes below      */
        /* zero.                                                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iWidth  : The full image width in pixels, at least 1.          */
        /*     iPass   : 0 to 6.                                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : Pixels across in this pass; 0 when the pass is       */
        /*               absent.                                              */
        /*--------------------------------------------------------------------*/

        private static int Png_Adam7PassWidth(int iWidth, int iPass)
        {
            /* Ceiling divide over the columns this pass's grid lands on. */
            return((iWidth - PNG_arrAdam7Xorig[iPass] + PNG_arrAdam7Xspacing[iPass] - 1) /
                   PNG_arrAdam7Xspacing[iPass]);
        }

        /*--------------------------------------------------------------------*/
        /* Png_Adam7PassHeight:                                               */
        /*                                                                    */
        /* How many rows one interlace pass has, for a given image height.    */
        /* The same ceiling divide as Png_Adam7PassWidth, on the other axis,  */
        /* and it can be zero for the same reason.                            */
        /*                                                                    */
        /* Written as its own function rather than folded into a shared       */
        /* helper taking four table references, because two three-line        */
        /* functions read better at the call site than one that needs its     */
        /* arguments decoded.                                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iHeight  : The full image height in pixels, at least 1.        */
        /*     iPass    : 0 to 6.                                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int      : Rows in this pass; 0 when the pass is absent.       */
        /*--------------------------------------------------------------------*/

        private static int Png_Adam7PassHeight(int iHeight, int iPass)
        {
            /* Ceiling divide over the rows this pass's grid lands on. */
            return((iHeight - PNG_arrAdam7Yorig[iPass] + PNG_arrAdam7Yspacing[iPass] - 1) /
                   PNG_arrAdam7Yspacing[iPass]);
        }

        /*--------------------------------------------------------------------*/
        /* Png_Adam7RawLength:                                                */
        /*                                                                    */
        /* How many bytes an interlaced image's inflated stream must hold:    */
        /* the sum over the seven passes of each one's packed rows plus its   */
        /* filter bytes.                                                      */
        /*                                                                    */
        /* EMPTY PASSES CONTRIBUTE NOTHING, not even the one filter byte a    */
        /* zero-width row might seem to need. Counting them would make this   */
        /* figure too large, and since the decoder passes it to               */
        /* ZLIB_clsStreamCodec as the inflate CAP rather than as a hint, too  */
        /* large means a real file is refused for being too short.            */
        /*                                                                    */
        /* Returns long for the reason Png_TryPlanDecode computes its figure  */
        /* in long: the products involved overflow an int well below the      */
        /* dimension cap IHDR validation allows.                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     hdrIn  : The parsed IHDR.                                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     long   : Total bytes across all seven passes.                  */
        /*--------------------------------------------------------------------*/

        private static long Png_Adam7RawLength(PNGH_clsHeader hdrIn)
        {
            long lTotal;
            long lPassRowBytes;
            int iPassWidth;
            int iPassHeight;
            int p;

            /* The sum starts empty. */
            lTotal = 0L;

            for (p = 0; p < PNG_ADAM7_PASSES; p++)
            {   /* One pass per iteration. */
                iPassWidth  = Png_Adam7PassWidth(hdrIn.PNGH_iWidth, p);
                iPassHeight = Png_Adam7PassHeight(hdrIn.PNGH_iHeight, p);

                if (iPassWidth <= 0 || iPassHeight <= 0)
                {   /* Absent from the stream; contributes not one byte. */
                    continue;
                }

                /* The pass's own packed row width, padded to a byte on its   */
                /* own account rather than on the image's.                    */
                lPassRowBytes = (((long)iPassWidth * (long)hdrIn.PNGH_iSamplesPerPixel *
                                  (long)hdrIn.PNGH_iBitDepth) + 7L) / 8L;

                /* Each row is that plus its filter byte. */
                lTotal = lTotal + ((lPassRowBytes + 1L) * (long)iPassHeight);
            }

            /* What the whole seven-pass stream must inflate to, exactly. */
            return(lTotal);
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryDeinterlace:                                                */
        /*                                                                    */
        /* Decodes the seven Adam7 passes and scatters them into one dense    */
        /* image.                                                             */
        /*                                                                    */
        /* Transcoded from stb_image.h v2.30 (nothings/stb, commit 2c980bb5), */
        /* the de-interlacing half of stbi__create_png_image.                 */
        /*                                                                    */
        /* THE UNFILTERING IS NOT REIMPLEMENTED HERE. Each pass is a small    */
        /* complete image in its own right -- its own width, its own padding, */
        /* its own filter byte per row -- so it goes through exactly the same */
        /* Png_TryUnfilterImage every non-interlaced file uses, told the      */
        /* pass's geometry instead of the image's. That is why sub-byte       */
        /* packing and 16-bit joining need no interlace-specific work at all: */
        /* both already happen inside that function and are therefore         */
        /* per-pass automatically.                                            */
        /*                                                                    */
        /* THE SCATTER IS SEPARATE FROM THE UNFILTER, DELIBERATELY. It would  */
        /* be possible to write each reconstructed row straight into its      */
        /* scattered positions and skip the pass buffer. It would also mean   */
        /* the filter loop knowing about interlacing, which is precisely the  */
        /* coupling that makes interlaced decoders hard to read -- and the    */
        /* filters must see the pass's rows CONTIGUOUSLY anyway, because each */
        /* row predicts from the reconstructed row above it IN THE PASS, not  */
        /* in the finished image.                                             */
        /*                                                                    */
        /* THE PASS BUFFER IS THE CALLER's, one for all seven: each pass's    */
        /* dense samples are unfiltered into it and scattered out before the  */
        /* next pass overwrites it, so it need only hold the largest pass     */
        /* (Png_DecodeWorkSizes says which, and how many samples).            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrRaw       : The whole inflated stream, all passes.          */
        /*     hdrIn        : The parsed IHDR.                                */
        /*     arrWorkIo    : The caller's two-row workspace, two of the      */
        /*                    image's scanlines or more.                      */
        /*     arrPass8Io   : The caller's pass buffer at depths 1 to 8, the  */
        /*                    largest pass's samples or more; null at 16.     */
        /*     arrPass16Io  : The same at depth 16; null otherwise.  The      */
        /*                    caller checks each length.                      */
        /*     arrDest8Io   : Receives one byte per file sample at depths 1   */
        /*                    to 8; null at depth 16.                         */
        /*     arrDest16Io  : Receives one ushort per file sample at depth    */
        /*                    16; null otherwise. Exactly one is non-null.    */
        /*     sReason      : Receives "" or what went wrong, naming the      */
        /*                    pass.                                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when all seven passes decoded and landed;  */
        /*                    false for a bad filter type.  Nothing is        */
        /*                    allocated.                                      */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryDeinterlace(byte[] arrRaw, PNGH_clsHeader hdrIn, byte[] arrWorkIo,
                                               byte[] arrPass8Io, ushort[] arrPass16Io,
                                               byte[] arrDest8Io, ushort[] arrDest16Io,
                                               out string sReason)
        {
            byte[] arrPass8;
            ushort[] arrPass16;
            int iSamples;
            int iPassWidth;
            int iPassHeight;
            int iPassRowBytes;
            int iRawPos;
            int iOutX;
            int iOutY;
            int iSrcBase;
            int iDstBase;
            int p;
            int i;
            int j;
            int k;

            /* No reason yet; the samples per pixel every pass shares; and the   */
            /* stream cursor at its start, where the first PRESENT pass's data   */
            /* begins, whichever pass that turns out to be.                      */
            sReason  = "";
            iSamples = hdrIn.PNGH_iSamplesPerPixel;
            iRawPos  = 0;

            for (p = 0; p < PNG_ADAM7_PASSES; p++)
            {   /* One pass per iteration, in stream order. */
                iPassWidth  = Png_Adam7PassWidth(hdrIn.PNGH_iWidth, p);
                iPassHeight = Png_Adam7PassHeight(hdrIn.PNGH_iHeight, p);

                if (iPassWidth <= 0 || iPassHeight <= 0)
                {   /* Absent from the stream. Skipping WITHOUT advancing      */
                    /* iRawPos is the whole of the correctness here: consume   */
                    /* so much as a filter byte for a pass that was never      */
                    /* written and every later pass reads shifted data.        */
                    continue;
                }

                /* The pass's own packed row width. Padding is per pass, not   */
                /* per image, which is what makes sub-byte interlacing         */
                /* different from sub-byte anything else.                      */
                iPassRowBytes = ((iPassWidth * iSamples * hdrIn.PNGH_iBitDepth) + 7) / 8;

                /* The caller's pass buffer, in whichever width the samples     */
                /* are: exactly one of the two is non-null, as for the image.   */
                arrPass8  = arrPass8Io;
                arrPass16 = arrPass16Io;

                if (!Png_TryUnfilterImage(arrRaw, iRawPos, hdrIn, iPassWidth, iPassHeight,
                                          iPassRowBytes, arrWorkIo, arrPass8, arrPass16, out sReason))
                {   /* Name the pass: "scanline 3" means something different   */
                    /* in each of seven sub-images, and without the pass       */
                    /* number the message sends the reader to the wrong row.   */
                    sReason = "PNG: interlace pass " + p.ToString() + ": " + sReason;
                    return(false);
                }

                /*------------------------------------------------------------*/
                /* Scatter this pass's dense pixels to the positions its grid */
                /* names in the finished image.                               */
                /*------------------------------------------------------------*/

                for (j = 0; j < iPassHeight; j++)
                {   /* One pass row per iteration: its row in the image. */
                    iOutY = (j * PNG_arrAdam7Yspacing[p]) + PNG_arrAdam7Yorig[p];

                    for (i = 0; i < iPassWidth; i++)
                    {   /* One pass pixel per iteration: its column in the image. */
                        iOutX = (i * PNG_arrAdam7Xspacing[p]) + PNG_arrAdam7Xorig[p];

                        /* Where its samples are, and where they go. */
                        iSrcBase = ((j * iPassWidth) + i) * iSamples;
                        iDstBase = ((iOutY * hdrIn.PNGH_iWidth) + iOutX) * iSamples;

                        for (k = 0; k < iSamples; k++)
                        {   /* Whole pixels move, one sample at a time. */
                            if (arrPass16 != null)
                            {   /* Sixteen-bit. */
                                arrDest16Io[iDstBase + k] = arrPass16[iSrcBase + k];
                            }
                            else
                            {   /* Eight bits or fewer, already widened. */
                                arrDest8Io[iDstBase + k] = arrPass8[iSrcBase + k];
                            }
                        }
                    }
                }

                /* Step over exactly what this pass occupied: its rows and   */
                /* their filter bytes, and nothing else.                     */
                iRawPos = iRawPos + ((iPassRowBytes + 1) * iPassHeight);
            }

            /* Seven passes read in order and every pixel placed; the pass   */
            /* buffer and the workspace stay the caller's.                   */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_DecodeWorkSizes:                                               */
        /*                                                                    */
        /* The two working buffers a decode needs beyond its streams and      */
        /* staging: the unfilter's two-row workspace and, for an Adam7 file,  */
        /* the pass buffer, sized for the largest pass.  One place works both */
        /* out, so the measure that names them and the allocating cover that  */
        /* makes them agree.                                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     hdrIn           : The parsed, validated IHDR.                  */
        /*     iPackedRowBytes : The image's packed scanline bytes.           */
        /*     iWorkBytes      : Receives the workspace's bytes.              */
        /*     iPassSamples    : Receives the largest pass's samples, or 0    */
        /*                       for a file not interlaced.                   */
        /*     iLargestPass    : Receives that pass's number, or -1.          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void            : The three figures, each fitting an int for a */
        /*                       validated header.                            */
        /*--------------------------------------------------------------------*/

        private static void Png_DecodeWorkSizes(PNGH_clsHeader hdrIn, int iPackedRowBytes, out int iWorkBytes,
                                                out int iPassSamples, out int iLargestPass)
        {
            int iPassWidth;
            int iPassHeight;
            int iSamples;
            int p;

            /* Two scanlines: a pass's rows are never wider than the image's. */
            iWorkBytes   = iPackedRowBytes * 2;
            iPassSamples = 0;
            iLargestPass = -1;

            if (hdrIn.PNGH_iInterlace != PNG_INTERLACE_ADAM7)
            {   /* Not interlaced: the unfilter writes straight to the staging. */
                return;
            }

            for (p = 0; p < PNG_ADAM7_PASSES; p++)
            {   /* One pass per iteration: its dense samples, kept if the most. */
                iPassWidth  = Png_Adam7PassWidth(hdrIn.PNGH_iWidth, p);
                iPassHeight = Png_Adam7PassHeight(hdrIn.PNGH_iHeight, p);

                if (iPassWidth <= 0 || iPassHeight <= 0)
                {   /* Absent from the stream: it needs no room. */
                    continue;
                }

                /* A pass's samples, one for each of its pixels' samples. */
                iSamples = iPassWidth * iPassHeight * hdrIn.PNGH_iSamplesPerPixel;

                if (iSamples > iPassSamples)
                {   /* The largest so far. */
                    iPassSamples = iSamples;
                    iLargestPass = p;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Png_CombineWideRow:                                                */
        /*                                                                    */
        /* Joins one reconstructed scanline of 16-bit samples from pairs of   */
        /* big-endian bytes into host-order ushorts.                          */
        /*                                                                    */
        /* Transcoded from the depth-16 branch of stb_image.h's               */
        /* stbi__create_png_image_raw, which does the same shift-and-or.      */
        /*                                                                    */
        /* THE BYTE ORDER IS THE FILE'S, NOT THE MACHINE'S. PNG is big-endian */
        /* throughout, so the high byte comes first, and the join has to be   */
        /* written out rather than done by reinterpreting memory. A cast of   */
        /* the byte array to ushorts would give the right answer on a         */
        /* big-endian machine and a byte-swapped image on every machine this  */
        /* library actually runs on.  The swap changes every sample whose two */
        /* bytes differ and leaves alone one whose bytes are equal (0x8080),  */
        /* so a test image widened from 8 bits by multiplying by 257, every   */
        /* level of that equal-byte form, passes while a true 16-bit image    */
        /* comes out wrong -- the worst way round for noticing it.            */
        /*                                                                    */
        /* NO SCALING HAPPENS HERE. A 16-bit sample already fills the range   */
        /* the ushort array carries, so unlike the sub-byte path there is     */
        /* nothing to widen -- which is also why the depth-scale table has no */
        /* entry at index 16 and must not be consulted for this depth.        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrWork       : The workspace holding the reconstructed row.   */
        /*     iWorkOffset   : Index of that row's first byte in arrWork.     */
        /*     arrDestIo     : Receives the joined samples.                   */
        /*     iDestOffset   : Index of the row's first sample in arrDestIo.  */
        /*     iSampleCount  : Samples in the row: width times samples per    */
        /*                     pixel. The row occupies twice this many bytes. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void          : The row is written into arrDestIo.             */
        /*--------------------------------------------------------------------*/

        private static void Png_CombineWideRow(byte[] arrWork, int iWorkOffset,
                                               ushort[] arrDestIo, int iDestOffset,
                                               int iSampleCount)
        {
            int iIn;
            int i;

            /* The input walks two bytes for each sample written. */
            iIn = iWorkOffset;

            for (i = 0; i < iSampleCount; i++)
            {   /* High byte first, low byte second, as PNG stores every   */
                /* multi-byte value.                                       */
                arrDestIo[iDestOffset + i] = (ushort)((((int)arrWork[iIn]) << 8) |
                                                       ((int)arrWork[iIn + 1]));
                iIn = iIn + 2;
            }
        }

        /*---------------------------------------------------------------------*/
        /* Png_ExpandPackedRow:                                                */
        /*                                                                     */
        /* Unpacks one reconstructed scanline of sub-byte samples into one     */
        /* byte per sample, scaling grayscale levels to fill 0 to 255 and      */
        /* leaving palette indices alone.                                      */
        /*                                                                     */
        /* Transcoded from stb_image.h's depth-4, depth-2 and depth-1          */
        /* branches inside stbi__create_png_image_raw, keeping its             */
        /* shift-and-consume shape: take a byte when the sample index says a   */
        /* new one is due, use its top bits, then shift the byte left so the   */
        /* next sample is on top again.                                        */
        /*                                                                     */
        /* SAMPLES ARE PACKED MOST SIGNIFICANT FIRST, which is why the value   */
        /* is taken from the TOP of the byte and the byte is shifted LEFT.     */
        /* The leftmost pixel of a row lives in the high bits of the first     */
        /* byte, not the low ones, and a decoder that read from the bottom     */
        /* would return every group of pixels in reverse order -- an image     */
        /* that looks almost plausible, which is the worst kind of wrong.      */
        /*                                                                     */
        /* THE TRAILING BITS OF THE LAST BYTE ARE SIMPLY NOT VISITED. A row    */
        /* of five 1-bit pixels occupies one byte with three bits of padding;  */
        /* the loop runs to the sample count, not to the byte count, so the    */
        /* padding is read in with the last byte and then shifted away unused. */
        /* It still had to be filtered, which is why the packed width and not  */
        /* the sample count governs everything above this point.               */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrWork      : The workspace holding the reconstructed row.     */
        /*     iWorkOffset  : Index of that row's first byte in arrWork.       */
        /*     arrDestIo    : Receives the unpacked samples.                   */
        /*     iDestOffset  : Index of the row's first sample in arrDestIo.    */
        /*     iSampleCount : Samples in the row: width times samples per      */
        /*                    pixel.                                           */
        /*     iBitDepth    : 1, 2 or 4. Depth 8 never reaches here.           */
        /*     iColorType   : Decides whether the values are light levels to   */
        /*                    be scaled or palette indices to be left alone.   */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void         : The row is written into arrDestIo.               */
        /*---------------------------------------------------------------------*/

        private static void Png_ExpandPackedRow(byte[] arrWork, int iWorkOffset,
                                                byte[] arrDestIo, int iDestOffset,
                                                int iSampleCount, int iBitDepth,
                                                int iColorType)
        {
            int iScale;
            int iIn;
            int iByte;
            int i;

            if (iColorType == PNG_COLOR_PALETTE)
            {   /* An index names an entry; scaling it would look up an        */
                /* entirely different color, so it is carried through as-is.   */
                iScale = 1;
            }
            else
            {   /* A grayscale level, widened by bit replication so that the   */
                /* depth's maximum becomes 255 exactly.                        */
                iScale = (int)PNG_arrDepthScale[iBitDepth];
            }

            /* The first sample of each branch below takes the first byte; no   */
            /* byte is held until it does.                                      */
            iIn = iWorkOffset;
            iByte = 0;

            if (iBitDepth == 4)
            {   /* Two samples per byte. */
                for (i = 0; i < iSampleCount; i++)
                {   /* Take a fresh byte on every even sample. */
                    if ((i & 1) == 0)
                    {   /* Start of a new packed byte. */
                        iByte = (int)arrWork[iIn];
                        iIn   = iIn + 1;
                    }

                    /* The top nibble is this sample; the shift brings the next. */
                    arrDestIo[iDestOffset + i] = (byte)((iScale * (iByte >> 4)) & 0xFF);
                    iByte = (iByte << 4) & 0xFF;
                }
            }
            else if (iBitDepth == 2)
            {   /* Four samples per byte. */
                for (i = 0; i < iSampleCount; i++)
                {   /* Take a fresh byte every fourth sample. */
                    if ((i & 3) == 0)
                    {   /* Start of a new packed byte. */
                        iByte = (int)arrWork[iIn];
                        iIn   = iIn + 1;
                    }

                    /* The top two bits are this sample; the shift brings the next. */
                    arrDestIo[iDestOffset + i] = (byte)((iScale * (iByte >> 6)) & 0xFF);
                    iByte = (iByte << 2) & 0xFF;
                }
            }
            else
            {   /* Depth 1: eight samples per byte. The caller never sends   */
                /* any other depth here, depths 8 and 16 having branches     */
                /* of their own in Png_TryUnfilterImage.                     */
                for (i = 0; i < iSampleCount; i++)
                {   /* Take a fresh byte every eighth sample. */
                    if ((i & 7) == 0)
                    {   /* Start of a new packed byte. */
                        iByte = (int)arrWork[iIn];
                        iIn   = iIn + 1;
                    }

                    /* The top bit is this sample; the shift brings the next. */
                    arrDestIo[iDestOffset + i] = (byte)((iScale * (iByte >> 7)) & 0xFF);
                    iByte = (iByte << 1) & 0xFF;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Png_PaethPredictor:                                                */
        /*                                                                    */
        /* The Paeth prediction: of the three neighbouring bytes, returns     */
        /* whichever is closest to the initial estimate a + b - c.            */
        /*                                                                    */
        /* Transcoded from stb_image.h's stbi__paeth, and it deliberately     */
        /* keeps stb's formulation rather than the specification's. THE TWO   */
        /* LOOK NOTHING ALIKE AND ARE THE SAME FUNCTION. The specification    */
        /* computes p = a + b - c, then the three absolute distances          */
        /* |p - a|, |p - b| and |p - c|, and picks the smallest with ties     */
        /* going to a then b. stb rearranges that into two comparisons        */
        /* against a threshold, which has better data dependencies and admits */
        /* branch-free code.                                                  */
        /*                                                                    */
        /* Keeping stb's version means a misbehaving function can be diffed   */
        /* against its source.                                                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iA  : The byte one pixel to the left, already reconstructed.   */
        /*     iB  : The byte directly above, already reconstructed.          */
        /*     iC  : The byte above and one pixel to the left.                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : Whichever of iA, iB or iC the rule selects, 0 to 255.    */
        /*--------------------------------------------------------------------*/

        private static int Png_PaethPredictor(int iA, int iB, int iC)
        {
            int iThresh;
            int iLo;
            int iHi;
            int iT0;
            int iT1;

            /* stb's single threshold, in place of the three distances. */
            iThresh = (iC * 3) - (iA + iB);

            if (iA < iB)
            {   /* a is the smaller of the two outer neighbours. */
                iLo = iA;
                iHi = iB;
            }
            else
            {   /* b is the smaller, or they are equal. */
                iLo = iB;
                iHi = iA;
            }

            if (iHi <= iThresh)
            {   /* The diagonal sits toward the larger neighbour, so the   */
                /* estimate a + b - c lands nearest the smaller.           */
                iT0 = iLo;
            }
            else
            {   /* Otherwise the diagonal is the candidate at this stage. */
                iT0 = iC;
            }

            if (iThresh <= iLo)
            {   /* The diagonal sits toward the smaller neighbour, so the   */
                /* estimate lands nearest the larger.                       */
                iT1 = iHi;
            }
            else
            {   /* Neither extreme applies; keep what the first test chose. */
                iT1 = iT0;
            }

            /* The selected neighbour, which the caller adds to the stored   */
            /* residual to recover the true sample.                          */
            return(iT1);
        }

        /*--------------------------------------------------------------------*/
        /* Png_DecodedChannelCount:                                           */
        /*                                                                    */
        /* How many channels the DECODED image has, which is not always the   */
        /* same as how many samples the file stores per pixel.                */
        /*                                                                    */
        /* The two diverge in exactly two ways and this is the one place that */
        /* knows about either. A palettised file stores one sample -- an      */
        /* index -- and means three channels, or four when tRNS has given the */
        /* palette entries alpha. A grayscale or truecolor file with a tRNS   */
        /* chunk stores what it always stored and means one channel more,     */
        /* because naming a transparent color is the same as carrying an      */
        /* alpha channel that is everywhere either 0 or the sample's maximum  */
        /* -- 255 at depths up to 8, 65535 at depth 16.                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     hdrIn      : The parsed IHDR.                                  */
        /*     bHasTrns   : Whether a tRNS chunk was present.                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int        : Channels in the decoded buffer: 1, 2, 3 or 4.     */
        /*--------------------------------------------------------------------*/

        private static int Png_DecodedChannelCount(PNGH_clsHeader hdrIn, bool bHasTrns)
        {
            if (hdrIn.PNGH_bIsPalettised)
            {   /* Indices resolve to colors; whether alpha comes with them   */
                /* is the only question.                                      */
                if (bHasTrns)
                {   /* A tRNS chunk is present, whatever alphas it holds. */
                    return(IMG_clsBuffer.IMG_CHANNELS_RGBA);
                }

                /* No tRNS, so every entry is opaque and alpha would carry no   */
                /* information at all.                                          */
                return(IMG_clsBuffer.IMG_CHANNELS_RGB);
            }

            if (bHasTrns)
            {   /* Color type 0 or 2 -- types 4 and 6 cannot reach here,      */
                /* the scope check having refused tRNS alongside them -- so   */
                /* the file gains exactly one alpha channel.                  */
                return(hdrIn.PNGH_iSamplesPerPixel + 1);
            }

            /* Everything else: what the file stores is what it means. */
            return(hdrIn.PNGH_iSamplesPerPixel);
        }

        /*--------------------------------------------------------------------*/
        /* Png_BuildPaletteRgba:                                              */
        /*                                                                    */
        /* Turns a PLTE chunk, and a tRNS chunk when there is one, into one   */
        /* four-byte-per-entry table the expansion can read without caring    */
        /* whether the image has transparency.                                */
        /*                                                                    */
        /* ENTRIES tRNS DOES NOT REACH ARE OPAQUE, and that is a rule rather  */
        /* than a convenience. A tRNS chunk for a palette may be SHORTER than */
        /* the palette -- an image whose first three entries are transparent  */
        /* and whose remaining two hundred are not carries three bytes, not   */
        /* two hundred and three -- and every entry past the end is fully     */
        /* opaque by definition. Filling alpha with 255 first and overwriting */
        /* only what the chunk covers is how that falls out with no special   */
        /* case, and it is what the declared source does.                     */
        /*                                                                    */
        /* Not a Try function because no input can be refused: every length   */
        /* rule this depends on was checked by Png_TryCheckDecodeScope before */
        /* the decode began, and a function that always returns true would    */
        /* only invite a caller to write a branch that never runs.  Its one   */
        /* array holds at most 256 entries, a small object whose              */
        /* out-of-memory is the runtime's.                                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrPlte         : The PLTE body, a positive multiple of three  */
        /*                       bytes long; never null here, the scope check */
        /*                       requiring a PLTE for a palettised image.     */
        /*     arrTrns         : The tRNS body, no longer than the entry      */
        /*                       count, or null when there is none.           */
        /*     iEntryCountOut  : Receives how many entries the table holds.   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]          : Red, green, blue, alpha per entry.           */
        /*--------------------------------------------------------------------*/

        private static byte[] Png_BuildPaletteRgba(byte[] arrPlte, byte[] arrTrns,
                                                   out int iEntryCountOut)
        {
            byte[] arrPalette;
            int iEntries;
            int i;

            /* The scope check proved the length divides evenly. */
            iEntries   = arrPlte.Length / PNG_PALETTE_ENTRY_BYTES;
            arrPalette = new byte[iEntries * PNG_RGBA_ENTRY_BYTES];

            for (i = 0; i < iEntries; i++)
            {   /* Three bytes in, four bytes out, alpha fully opaque until   */
                /* and unless tRNS says otherwise below.                      */
                arrPalette[(i * PNG_RGBA_ENTRY_BYTES)]     = arrPlte[(i * PNG_PALETTE_ENTRY_BYTES)];
                arrPalette[(i * PNG_RGBA_ENTRY_BYTES) + 1] = arrPlte[(i * PNG_PALETTE_ENTRY_BYTES) + 1];
                arrPalette[(i * PNG_RGBA_ENTRY_BYTES) + 2] = arrPlte[(i * PNG_PALETTE_ENTRY_BYTES) + 2];
                arrPalette[(i * PNG_RGBA_ENTRY_BYTES) + 3] = 255;
            }

            if (arrTrns != null)
            {   /* One alpha per entry, for as many entries as the chunk       */
                /* covers. Its length was checked against the entry count by   */
                /* the scope check, so this cannot run off the end.            */
                for (i = 0; i < arrTrns.Length; i++)
                {   /* Replace the opaque default for this entry. */
                    arrPalette[(i * PNG_RGBA_ENTRY_BYTES) + 3] = arrTrns[i];
                }
            }

            /* The caller's range test for every index needs this count. */
            iEntryCountOut = iEntries;

            /* A table the expansion can index without further checks, other   */
            /* than that the index is in range.                                */
            return(arrPalette);
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryExpandPalette:                                              */
        /*                                                                    */
        /* Replaces every palette index with the color it names.              */
        /*                                                                    */
        /* Transcoded from stb_image.h's stbi__expand_png_palette, with one   */
        /* deliberate difference: AN INDEX BEYOND THE PALETTE IS REFUSED.     */
        /*                                                                    */
        /* stb does not refuse it. Its palette is a 1024-byte array on the    */
        /* stack, always big enough for any 8-bit index, so an out-of-range   */
        /* index reads whatever happened to be in that memory and produces a  */
        /* plausible-looking image built partly from stack contents. The      */
        /* upstream reason for omitting a range check is not established.     */
        /* Here the index is out of range because the FILE is wrong, and this */
        /* library's contract is to say so rather than to invent pixels.      */
        /* The specification is explicit that indices must be less than the   */
        /* palette length, so no correct encoder can produce a file this      */
        /* rejects.                                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIndices      : One index per pixel, row major; may be       */
        /*                       longer than the image (a reused buffer).     */
        /*     iPixels         : The image's pixel count: how many indices    */
        /*                       are walked, whatever the array's length.     */
        /*     arrPaletteRgba  : Four bytes per entry from                    */
        /*                       Png_BuildPaletteRgba.                        */
        /*     iEntryCount     : How many entries that table holds.           */
        /*     iChannels       : 3 or 4, from Png_DecodedChannelCount.        */
        /*     arrDestIo       : Receives iChannels bytes per pixel.          */
        /*     sReason         : Receives "" or which pixel was out of range. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool            : true when every index named a real entry.    */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryExpandPalette(byte[] arrIndices, int iPixels, byte[] arrPaletteRgba,
                                                 int iEntryCount, int iChannels,
                                                 byte[] arrDestIo, out string sReason)
        {
            int iIndex;
            int iSrc;
            int iDst;
            int i;

            /* No reason yet, and the output starts at the image's first byte. */
            sReason = "";
            iDst = 0;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration; a palettised file stores exactly   */
                /* one sample per pixel, so iPixels indices are read -- the    */
                /* array may be a longer reused one, never walked past them.   */
                iIndex = (int)arrIndices[i];

                if (iIndex >= iEntryCount)
                {   /* The file names an entry its own palette does not have. */
                    sReason = "PNG: pixel " + i.ToString() + " uses palette index " +
                              iIndex.ToString() + " but PLTE holds only " +
                              iEntryCount.ToString() + " entries";
                    return(false);
                }

                /* Where the entry sits in the four-byte-per-entry table. */
                iSrc = iIndex * PNG_RGBA_ENTRY_BYTES;

                /* Its red, green and blue, which every output pixel takes. */
                arrDestIo[iDst]     = arrPaletteRgba[iSrc];
                arrDestIo[iDst + 1] = arrPaletteRgba[iSrc + 1];
                arrDestIo[iDst + 2] = arrPaletteRgba[iSrc + 2];

                if (iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
                {   /* tRNS gave the palette alpha, so carry it through. */
                    arrDestIo[iDst + 3] = arrPaletteRgba[iSrc + 3];
                }

                /* On to the next output pixel. */
                iDst = iDst + iChannels;
            }

            /* Every index resolved to a real entry. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_ReadTransparentColor:                                          */
        /*                                                                    */
        /* Reads the single fully-transparent color a tRNS chunk names for    */
        /* color type 0 or 2, scaled into the same range the image's samples  */
        /* were scaled into.                                                  */
        /*                                                                    */
        /* EVERY VALUE IS STORED AS SIXTEEN BITS, WHATEVER THE IMAGE'S DEPTH, */
        /* which is the part of this chunk that catches people out. A 4-bit   */
        /* grayscale image still writes its transparent level as a two-byte   */
        /* big-endian field; the PNG third edition's tRNS section says the    */
        /* least significant bits are the ones used.                          */
        /*                                                                    */
        /* AT DEPTH 16 THE VALUE IS USED WHOLE AND UNSCALED, which is what    */
        /* the second branch below is for. Below 16 the samples were widened  */
        /* on unpacking, so the transparent level has to be widened by the    */
        /* SAME replication before it can be compared -- a 4-bit level of 5   */
        /* has to become 5 times 0x11 here exactly as it did there. At depth  */
        /* 16 no widening happened, both sides are already sixteen bits, and  */
        /* scaling would be wrong twice over: the multiplier table does not   */
        /* even have an entry at index 16, and the low-byte mask that suits   */
        /* the narrow depths would throw away half the value.                 */
        /*                                                                    */
        /* Getting this wrong in either direction is SILENT: the transparent  */
        /* color simply matches nothing, the image comes back fully opaque,   */
        /* and no error is raised anywhere.                                   */
        /*                                                                    */
        /* Not a Try function because no input can be refused: the chunk's    */
        /* length was checked against the color type before the decode began. */
        /* Its one array holds a sample per channel, a small object whose     */
        /* out-of-memory is the runtime's.                                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     hdrIn    : The parsed IHDR.                                    */
        /*     arrTrns  : The tRNS body, two bytes per channel.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int[]    : One value per channel, in the widened sample range. */
        /*--------------------------------------------------------------------*/

        private static int[] Png_ReadTransparentColor(PNGH_clsHeader hdrIn, byte[] arrTrns)
        {
            int[] arrColor;
            int iSamples;
            int iScale;
            int iValue;
            int k;

            /* One compare value per channel the file stores. */
            iSamples = hdrIn.PNGH_iSamplesPerPixel;
            arrColor = new int[iSamples];

            if (hdrIn.PNGH_iBitDepth == 16)
            {   /* Whole sixteen-bit values, compared against samples that   */
                /* were never widened. No mask and no scale.                 */
                for (k = 0; k < iSamples; k++)
                {   /* Big-endian on the wire, as everywhere in PNG. */
                    arrColor[k] = ((int)arrTrns[k * 2] << 8) | (int)arrTrns[(k * 2) + 1];
                }

                /* The color to compare unpacked samples against. */
                return(arrColor);
            }

            /* The widening the samples themselves went through. */
            iScale = (int)PNG_arrDepthScale[hdrIn.PNGH_iBitDepth];

            for (k = 0; k < iSamples; k++)
            {   /* Sixteen bits big-endian per channel, masked to the image's    */
                /* own depth -- the PNG third edition's tRNS section has a       */
                /* decoder clear every bit above it before the value is used     */
                /* -- then scaled as the samples were.  stb masks to eight       */
                /* bits at every depth, which at 1, 2 and 4 bits lets a stray    */
                /* high bit give a color no widened sample can equal; at 8 the   */
                /* two masks are one.                                            */
                iValue = ((int)arrTrns[k * 2] << 8) | (int)arrTrns[(k * 2) + 1];
                iValue = iValue & ((1 << hdrIn.PNGH_iBitDepth) - 1);

                /* Widened by the depth's multiplier, kept to a byte. */
                arrColor[k] = (iValue * iScale) & 0xFF;
            }

            /* The color to compare unpacked samples against. */
            return(arrColor);
        }

        /*--------------------------------------------------------------------*/
        /* Png_ApplyTransparentColor:                                         */
        /*                                                                    */
        /* Copies the file's samples into the output and appends an alpha     */
        /* channel that is 0 where the pixel is exactly the transparent       */
        /* color and 255 everywhere else.                                     */
        /*                                                                    */
        /* Transcoded from stb_image.h's stbi__compute_transparency, which    */
        /* does the same test in place on an image already widened with an    */
        /* opaque alpha; here the copy and the test happen in one pass        */
        /* because the widening has not been done yet.                        */
        /*                                                                    */
        /* THE ALPHA IS BINARY -- 0 OR 255, NEVER ANYTHING BETWEEN. tRNS on a */
        /* non-palettised image names one color and says it is invisible; it  */
        /* has no way to express partial transparency, and a decoder that     */
        /* produced a soft edge here would be inventing information. The      */
        /* match must be exact across EVERY channel, which is why one         */
        /* differing channel is enough to make the pixel opaque.              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrSamples        : The unpacked file samples, row major; may  */
        /*                         be longer than the image (a reused         */
        /*                         buffer).                                   */
        /*     iPixels           : The image's pixel count: how many pixels   */
        /*                         are walked, whatever the array's length.   */
        /*     iSamplesPerPixel  : 1 for grayscale, 3 for truecolor.          */
        /*     arrColor          : The transparent color, one value per       */
        /*                         channel, already scaled.                   */
        /*     arrDestIo         : Receives iSamplesPerPixel + 1 bytes per    */
        /*                         pixel.                                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void              : The image is written into arrDestIo.       */
        /*--------------------------------------------------------------------*/

        private static void Png_ApplyTransparentColor(byte[] arrSamples, int iPixels,
                                                      int iSamplesPerPixel,
                                                      int[] arrColor, byte[] arrDestIo)
        {
            bool bMatches;
            int iSrc;
            int iDst;
            int i;
            int k;

            /* Both walks start at the first pixel; the count is the image's,   */
            /* passed in, since the staging array may be a longer reused one.   */
            iSrc = 0;
            iDst = 0;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, a match until a channel differs. */
                bMatches = true;

                for (k = 0; k < iSamplesPerPixel; k++)
                {   /* Copy the channel out and test it in the same pass, so   */
                    /* the samples are read once rather than twice.            */
                    arrDestIo[iDst + k] = arrSamples[iSrc + k];

                    if ((int)arrSamples[iSrc + k] != arrColor[k])
                    {   /* One differing channel is enough to make the pixel   */
                        /* opaque; the match has to be exact.                  */
                        bMatches = false;
                    }
                }

                if (bMatches)
                {   /* Exactly the color tRNS named: fully transparent. */
                    arrDestIo[iDst + iSamplesPerPixel] = 0;
                }
                else
                {   /* Any other color: fully opaque. */
                    arrDestIo[iDst + iSamplesPerPixel] = 255;
                }

                /* The output holds one sample more per pixel than the input. */
                iSrc = iSrc + iSamplesPerPixel;
                iDst = iDst + iSamplesPerPixel + 1;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Png_ApplyTransparentColor16:                                       */
        /*                                                                    */
        /* The 16-bit form of Png_ApplyTransparentColor: copies the file's    */
        /* samples into the output and appends an alpha channel that is 0     */
        /* where the pixel is exactly the transparent color and 0xFFFF        */
        /* everywhere else.                                                   */
        /*                                                                    */
        /* Transcoded from stb_image.h's stbi__compute_transparency16.        */
        /*                                                                    */
        /* A SEPARATE FUNCTION RATHER THAN A WIDTH ARGUMENT, and deliberately */
        /* so. The two differ in the array they write, the type they compare  */
        /* and the value that means opaque, which is essentially all of them; */
        /* a single function taking both arrays would be two function bodies  */
        /* sharing a brace and a loop counter. Keeping them apart also keeps  */
        /* each one's indexing readable, which is where this kind of code     */
        /* goes wrong.                                                        */
        /*                                                                    */
        /* THE OPAQUE VALUE IS 0xFFFF, NOT 0xFF. Writing 255 into a 16-bit    */
        /* alpha channel produces a pixel that is very nearly invisible       */
        /* rather than opaque -- an error that looks like a decode failure    */
        /* of the COLOR channels when it is nothing of the kind. That is      */
        /* what IMG_clsBuffer.IMG_OPAQUE_16 exists for.                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrSamples        : The unpacked file samples, row major; may  */
        /*                         be longer than the image (a reused         */
        /*                         buffer).                                   */
        /*     iPixels           : The image's pixel count: how many pixels   */
        /*                         are walked, whatever the array's length.   */
        /*     iSamplesPerPixel  : 1 for grayscale, 3 for truecolor.          */
        /*     arrColor          : The transparent color, one whole 16-bit    */
        /*                         value per channel, unscaled.               */
        /*     arrDestIo         : Receives iSamplesPerPixel + 1 samples per  */
        /*                         pixel.                                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void              : The image is written into arrDestIo.       */
        /*--------------------------------------------------------------------*/

        private static void Png_ApplyTransparentColor16(ushort[] arrSamples, int iPixels,
                                                        int iSamplesPerPixel,
                                                        int[] arrColor, ushort[] arrDestIo)
        {
            bool bMatches;
            int iSrc;
            int iDst;
            int i;
            int k;

            /* Both walks start at the first pixel; the count is the image's,   */
            /* passed in, since the staging array may be a longer reused one.   */
            iSrc = 0;
            iDst = 0;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, a match until a channel differs. */
                bMatches = true;

                for (k = 0; k < iSamplesPerPixel; k++)
                {   /* Copy the channel out and test it in the same pass, so   */
                    /* the samples are read once rather than twice.            */
                    arrDestIo[iDst + k] = arrSamples[iSrc + k];

                    if ((int)arrSamples[iSrc + k] != arrColor[k])
                    {   /* One differing channel is enough to make the pixel   */
                        /* opaque; the match has to be exact.                  */
                        bMatches = false;
                    }
                }

                if (bMatches)
                {   /* Exactly the color tRNS named: fully transparent. */
                    arrDestIo[iDst + iSamplesPerPixel] = 0;
                }
                else
                {   /* Any other color: fully opaque, at SIXTEEN bits. */
                    arrDestIo[iDst + iSamplesPerPixel] = (ushort)IMG_clsBuffer.IMG_OPAQUE_16;
                }

                /* The output holds one sample more per pixel than the input. */
                iSrc = iSrc + iSamplesPerPixel;
                iDst = iDst + iSamplesPerPixel + 1;
            }
        }

        /*--------------------------------------------------------------------*/
        /*                                                                    */
        /*  ENCODE                                                            */
        /*                                                                    */
        /*  Everything above this line reads a PNG. Everything below writes   */
        /*  one, and the lineage changes here: the decoder is transcoded from */
        /*  stb_image.h, the encoder from lodepng. The reason is in this      */
        /*  file's header -- in short, stb_image_write cannot express a       */
        /*  palette or a depth choice, so it could never have written every   */
        /*  shape this decoder reads.                                         */
        /*                                                                    */
        /*  WHAT IS DELIBERATELY NOT SHARED WITH THE DECODER: the five        */
        /*  forward filters. They are near-mirrors of the reconstruction in   */
        /*  Png_TryUnfilterImage and it is tempting to derive one from the    */
        /*  other, but a codec whose encoder and decoder shared a filter      */
        /*  would round-trip perfectly while agreeing on a wrong one.  They   */
        /*  stay separate -- though both call the one Png_PaethPredictor, so  */
        /*  that function is where a check against the specification counts.  */
        /*                                                                    */
        /*--------------------------------------------------------------------*/

        /*--------------------------------------------------------------------*/
        /* PNG_DefaultEncodeOptions:                                          */
        /*                                                                    */
        /* The options a caller gets by passing null: deflate at the          */
        /* conventional default effort, no interlacing, and depth and color   */
        /* type matched to whatever buffer is handed in.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     PNGOPT_clsEncodeOptions : A fresh instance, never shared, so a */
        /*                               caller may modify it without         */
        /*                               affecting anyone else's defaults.    */
        /*--------------------------------------------------------------------*/

        public static PNGOPT_clsEncodeOptions PNG_DefaultEncodeOptions()
        {
            PNGOPT_clsEncodeOptions optNew;

            /* A new object each time, so a caller's change stays its own. */
            optNew = new PNGOPT_clsEncodeOptions();

            /* The conventional effort, no interlacing, and 0 -- the match   */
            /* sentinel -- for both the depth and the color type.            */
            optNew.PNGOPT_iCompressionLevel = PNG_DEFAULT_DEFLATE_LEVEL;
            optNew.PNGOPT_bInterlace        = false;
            optNew.PNGOPT_iBitDepth         = 0;
            optNew.PNGOPT_iColorType        = 0;

            /* Defaults that produce a plain, widely readable file. */
            return(optNew);
        }

        /*----------------------------------------------------------------------*/
        /* PNG_TryEncodeIntoWork:                                               */
        /*                                                                      */
        /* Writes an IMG_clsBuffer as a PNG: any depth from 1 to 16, any of the */
        /* five color types, interlaced or not, with a filter chosen per        */
        /* scanline.                                                            */
        /*                                                                      */
        /* THIS WRITES EVERY SHAPE PNG_TryDecode CAN READ.  Each refusal is a   */
        /* statement about the REQUEST -- a lossy narrowing, an illegal         */
        /* depth-and-color-type pairing, or more colors than a palette can      */
        /* name.                                                                */
        /*                                                                      */
        /* THE OUTPUT'S COLOR TYPE AND CHANNEL COUNT FOLLOW THE INPUT SHAPE AND */
        /* THE OPTIONS, NEVER THE PIXEL VALUES, and that is a decision rather   */
        /* than an accident.  (A palette's index DEPTH is the one exception:    */
        /* it follows how many distinct colors the image has, as below.)  A     */
        /* four-channel 8-bit buffer whose alpha happens to be 255 everywhere   */
        /* could be written as color type 2, losing nothing and cutting the     */
        /* pixel bytes by a quarter before compression -- what it saves in the  */
        /* compressed file depends on the data.  This encoder does NOT, for     */
        /* three reasons: a caller can predict the color type without knowing   */
        /* what is in the pixels; encoding and decoding round-trip to the same  */
        /* channel count; and the saving is available to anyone who wants it    */
        /* by converting the buffer down first, which says so at the call       */
        /* site. It is the same line the decoder draws when it hands back the   */
        /* file's own channel count rather than a convenient one.               */
        /*                                                                      */
        /* A LOSSY conversion is refused rather than performed -- asking for    */
        /* fewer channels than the buffer has, or for a color type that         */
        /* would drop its alpha, names IMG_TryConvertChannels instead.          */
        /* Lossless WIDENING is done without asking, matching what BMP_clsCodec */
        /* does and what the buffer type's own converter is for.                */
        /*                                                                      */
        /* PALETTISED OUTPUT IS BUILT IN A DIFFERENT ORDER FROM EVERYTHING      */
        /* ELSE and the ordering is forced rather than chosen. For every        */
        /* other color type the depth can be settled from the request and       */
        /* the buffer alone; for a palette the depth depends on how many        */
        /* DISTINCT COLORS the image turns out to have, which is not known      */
        /* until the palette has been extracted. So the palette branch          */
        /* extracts first, resolves the depth second, and hands the filter      */
        /* stage a one-sample-per-pixel index image rather than the caller's    */
        /* buffer.                                                              */
        /*                                                                      */
        /* EVERY BUFFER SIZED BY THE IMAGE IS THE CALLER'S, sized by            */
        /* PNG_TryEncodeSizesWork: the filtered stream (the Adam7 stream too,   */
        /* when interlaced) and its row scratch, the compressed stream, the     */
        /* file -- written straight into the caller's WINDOW of arrFile,        */
        /* iOutCapacity bytes from iOutOffset, nothing outside it touched --    */
        /* and, only when the request needs them, the widened copy of the       */
        /* source, a palette's indices and the largest Adam7 pass.  The         */
        /* widened copy is a small record over the caller's wide array, filled  */
        /* by IMG_TryConvertChannelsInto; the index image a record over the     */
        /* indices; each pass a record over the pass array -- so a caller       */
        /* encoding image after image keeps every array, and nothing sized by   */
        /* the image is allocated here.  The palette table, the table of        */
        /* colors seen and the PLTE, tRNS and IHDR bodies are small, and their  */
        /* out-of-memory is the runtime's.  PNG_TryEncodeIntoWindow and         */
        /* PNG_TryEncodeInto are its covers.                                    */
        /*                                                                      */
        /* A null imgIn or one of the first six arrays throws                   */
        /* ArgumentNullException; one of the five a                             */
        /* request needs, null or short, is refused with its size.              */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     imgIn        : The image to write.                               */
        /*     optIn        : Encode options, or null for the defaults.         */
        /*     arrFiltered  : The caller's filtered-stream buffer, which holds  */
        /*                    the Adam7 stream for an interlaced request.       */
        /*     arrRow       : Scratch for one packed row.                       */
        /*     arrPrev      : Scratch for the row above, the same size.         */
        /*     arrAttempt   : Scratch for PNG_FILTER_COUNT packed rows.         */
        /*     arrZlib      : The caller's compressed-stream buffer.            */
        /*     arrWide8     : The widened copy's samples for an 8-bit picture   */
        /*                    the options widen; may be null otherwise.         */
        /*     arrWide16    : The same for a 16-bit picture.                    */
        /*     arrIndices   : One byte a pixel for a palettised file.           */
        /*     arrPass8     : The largest Adam7 pass's samples for an           */
        /*                    interlaced 8-bit (or palettised) file.            */
        /*     arrPass16    : The same for an interlaced 16-bit file.           */
        /*     arrFile      : The caller's file buffer.                         */
        /*     iOutOffset   : Where in it the file starts.                      */
        /*     iOutCapacity : How many bytes from there the file may take; the  */
        /*                    window must lie inside arrFile.                   */
        /*     iFileLength  : Receives the file's length from iOutOffset; 0 on  */
        /*                    failure.                                          */
        /*     sReason      : Receives "" on success, or why it was refused.    */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool         : true when the window holds a complete PNG of      */
        /*                    iFileLength bytes; false when a buffer is too     */
        /*                    small (the reason names it) or the image refused. */
        /*----------------------------------------------------------------------*/

        public static bool PNG_TryEncodeIntoWork(IMG_clsBuffer imgIn, PNGOPT_clsEncodeOptions optIn,
                                                 byte[] arrFiltered, byte[] arrRow, byte[] arrPrev,
                                                 byte[] arrAttempt, byte[] arrZlib,
                                                 byte[] arrWide8, ushort[] arrWide16, byte[] arrIndices,
                                                 byte[] arrPass8, ushort[] arrPass16, byte[] arrFile,
                                                 int iOutOffset, int iOutCapacity,
                                                 out int iFileLength, out string sReason)
        {
            PNGOPT_clsEncodeOptions optUse;
            IMG_clsBuffer imgUse;
            IMG_clsBuffer imgWide;
            IMG_clsBuffer imgData;
            byte[] arrIhdr;
            int iFilteredBytes;
            long lAdamBytes;
            int iWideSamples;
            int iPassSamples;
            int iIndicesLength;
            int iZlibBytes;
            int iPos;
            long lFileSize;
            byte[] arrPaletteRgba;
            byte[] arrPlte;
            byte[] arrTrns;
            int iColorType;
            int iWantChannels;
            int iBitDepth;
            int iEntryCount;
            int iInterlace;
            long lRowBytes;
            long lStreamBytes;

            /* Fail closed: no file unless the encode below reaches its end. */
            iFileLength = 0;
            sReason     = "";

            if (imgIn == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("imgIn");
            }

            if (arrFiltered == null || arrRow == null || arrPrev == null || arrAttempt == null ||
                arrZlib == null || arrFile == null)
            {   /* A missing buffer argument, not bad data. */
                throw new ArgumentNullException("every buffer must be given");
            }

            /* The window inside the file buffer, its end summed in long so a      */
            /* large offset and capacity cannot wrap past int and pass as small.   */
            if (iOutOffset < 0 || iOutCapacity < 0 ||
                ((long)iOutOffset + (long)iOutCapacity) > (long)arrFile.Length)
            {   /* The output window is not inside the caller's buffer: refused. */
                sReason = "PNG: the output window does not lie inside its buffer";
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgIn, out sReason))
            {   /* A malformed buffer; the validator says which field. */
                sReason = "PNG encode: " + sReason;
                return(false);
            }

            if (optIn == null)
            {   /* Null options mean the defaults, everywhere in this library. */
                optUse = PNG_DefaultEncodeOptions();
            }
            else
            {   /* The caller's own settings. */
                optUse = optIn;
            }

            if (!Png_TryResolveColorType(imgIn, optUse, out iColorType, out iWantChannels,
                                         out sReason))
            {   /* An impossible or lossy request; the resolver says which. */
                return(false);
            }

            if (iWantChannels == imgIn.IMG_iChannels)
            {   /* The buffer is already the shape being written. */
                imgUse = imgIn;
            }
            else
            {   /* A lossless widening, into the caller's wide array.  First   */
                /* every refusal the conversion makes, in the converter's      */
                /* own words, which are IMG_TryConvertChannels' too -- and     */
                /* the copy's sample count.                                    */
                if (!IMG_clsBuffer.IMG_TryConvertChannelsSizes(imgIn, iWantChannels, out iWideSamples,
                                                               out sReason))
                {   /* A lossless widening the converter nonetheless declined. */
                    sReason = "PNG encode: " + sReason;
                    return(false);
                }

                /* A small record laid over the caller's array in the picture's   */
                /* own sample width, at the widened shape.  An array missing or   */
                /* short is refused, naming the count.                            */
                imgWide                    = new IMG_clsBuffer();
                imgWide.IMG_iWidth         = imgIn.IMG_iWidth;
                imgWide.IMG_iHeight        = imgIn.IMG_iHeight;
                imgWide.IMG_iChannels      = iWantChannels;
                imgWide.IMG_iBitsPerSample = imgIn.IMG_iBitsPerSample;

                if (imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                {   /* Sixteen-bit samples: the 16-bit wide array. */
                    if (arrWide16 == null || arrWide16.Length < iWideSamples)
                    {   /* Missing or shorter than the widened picture. */
                        sReason = "PNG encode: the 16-bit widened-copy buffer must hold at least " +
                                  iWideSamples.ToString() + " samples";
                        return(false);
                    }

                    /* The record's samples are the caller's. */
                    imgWide.IMG_arrSamples16 = arrWide16;
                }
                else
                {   /* Eight-bit samples: the 8-bit wide array. */
                    if (arrWide8 == null || arrWide8.Length < iWideSamples)
                    {   /* Missing or shorter than the widened picture. */
                        sReason = "PNG encode: the 8-bit widened-copy buffer must hold at least " +
                                  iWideSamples.ToString() + " samples";
                        return(false);
                    }

                    /* The record's samples are the caller's. */
                    imgWide.IMG_arrSamples8 = arrWide8;
                }

                /* The conversion itself, which also refuses a wide array that   */
                /* is the picture's own: widening writes ahead of reads.         */
                if (!IMG_clsBuffer.IMG_TryConvertChannelsInto(imgIn, imgWide, out sReason))
                {   /* Refused; the converter says why. */
                    sReason = "PNG encode: " + sReason;
                    return(false);
                }

                /* The widened copy, over the caller's array, is written from. */
                imgUse = imgWide;
            }

            /* Only the palette branch below fills these. */
            arrPaletteRgba = null;
            arrPlte        = null;
            arrTrns        = null;

            if (iColorType == PNG_COLOR_PALETTE)
            {   /* The palette order described in this function's header:         */
                /* extract the colors, size the index from how many there         */
                /* are, then filter an index image rather than the caller's       */
                /* pixels.  The indices, one byte a pixel, go into the caller's   */
                /* array: one missing or short is refused, naming its size.       */
                iIndicesLength = imgUse.IMG_iWidth * imgUse.IMG_iHeight;

                if (arrIndices == null || arrIndices.Length < iIndicesLength)
                {   /* No index array, or one shorter than the image. */
                    sReason = "PNG encode: the index buffer must hold at least " +
                              iIndicesLength.ToString() + " bytes";
                    return(false);
                }

                if (!Png_TryBuildPalette(imgUse, out arrPaletteRgba, out iEntryCount,
                                         arrIndices, out sReason))
                {   /* More colors than a palette can name, and this encoder   */
                    /* does not reduce colors on the caller's behalf.          */
                    return(false);
                }

                if (!Png_TryResolvePaletteDepth(optUse, iEntryCount, out iBitDepth,
                                                out sReason))
                {   /* A depth that is illegal for a palette, or too narrow   */
                    /* to number the entries this image needs.                */
                    return(false);
                }

                /* The index image, a record over the indices themselves (no   */
                /* copy), is what gets filtered.                               */
                imgData = Png_MakeIndexImage(imgUse.IMG_iWidth, imgUse.IMG_iHeight, arrIndices);

                /* The chunk's body: the colors without their alphas. */
                arrPlte = Png_BuildPlteData(arrPaletteRgba, iEntryCount);

                if (imgUse.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
                {   /* THE INPUT SHAPE DECIDES, NOT THE PIXEL VALUES, which     */
                    /* is the same rule the color-type resolver follows. A      */
                    /* buffer that carries alpha gets a tRNS chunk even when    */
                    /* every entry turns out opaque, so that decoding the       */
                    /* file returns the four channels that went in. Omitting    */
                    /* it in the all-opaque case would make the output depend   */
                    /* on the pixels and would silently change a round trip's   */
                    /* channel count.                                           */
                    arrTrns = Png_BuildPaletteTrnsData(arrPaletteRgba, iEntryCount);
                }
            }
            else
            {   /* Every other color type: the depth is settled from the      */
                /* request and the buffer, and the caller's pixels are what   */
                /* gets filtered.                                             */
                if (!Png_TryResolveBitDepth(imgIn, optUse, iColorType, out iBitDepth,
                                            out sReason))
                {   /* A depth that is illegal for the color type or lossy   */
                    /* for the buffer.                                       */
                    return(false);
                }

                /* The caller's pixels, converted if they had to be. */
                imgData = imgUse;
            }

            if (optUse.PNGOPT_bInterlace)
            {   /* Seven passes, each a complete little image of its own. */
                iInterlace = PNG_INTERLACE_ADAM7;

                /* The Adam7 stream's exact size and the largest pass's       */
                /* samples, over the seven passes at the depth being          */
                /* written.  The stream goes into the caller's arrFiltered,   */
                /* which the builder tests against it; the passes are         */
                /* gathered one at a time into the caller's pass array.       */
                Png_Adam7Sizes(imgData.IMG_iWidth, imgData.IMG_iHeight, imgData.IMG_iChannels,
                               iBitDepth, out lAdamBytes, out iPassSamples);

                if (lAdamBytes > (long)int.MaxValue)
                {   /* Too large for one array: refused, with the size it needs. */
                    sReason = "PNG encode: the interlaced image data would be " + lAdamBytes.ToString() +
                              " bytes, past the largest array";
                    return(false);
                }

                if (imgData.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                {   /* Sixteen-bit samples: the 16-bit pass array, the 8-bit unused. */
                    if (arrPass16 == null || arrPass16.Length < iPassSamples)
                    {   /* Missing or shorter than the largest pass. */
                        sReason = "PNG encode: the 16-bit pass buffer must hold at least " +
                                  iPassSamples.ToString() + " samples";
                        return(false);
                    }

                    /* The seven passes, filtered end to end into the caller's stream. */
                    if (!Png_TryBuildInterlacedStream(imgData, iBitDepth, iColorType, arrFiltered, null,
                                                      arrPass16, arrRow, arrPrev, arrAttempt,
                                                      out iFilteredBytes, out sReason))
                    {   /* A pass could not be built, or the stream array is short. */
                        return(false);
                    }
                }
                else
                {   /* Eight-bit samples or palette indices: the 8-bit pass array. */
                    if (arrPass8 == null || arrPass8.Length < iPassSamples)
                    {   /* Missing or shorter than the largest pass. */
                        sReason = "PNG encode: the 8-bit pass buffer must hold at least " +
                                  iPassSamples.ToString() + " samples";
                        return(false);
                    }

                    /* The seven passes, filtered end to end into the caller's stream. */
                    if (!Png_TryBuildInterlacedStream(imgData, iBitDepth, iColorType, arrFiltered, arrPass8,
                                                      null, arrRow, arrPrev, arrAttempt,
                                                      out iFilteredBytes, out sReason))
                    {   /* A pass could not be built, or the stream array is short. */
                        return(false);
                    }
                }
            }
            else
            {   /* One filter byte plus one packed row per scanline, into the   */
                /* caller's buffers; a buffer too small is refused with the     */
                /* size it needs, nothing written.                              */
                iInterlace = PNG_INTERLACE_NONE;

                /* The stream's exact size, counted in a long: each row's     */
                /* packed bytes and its filter byte.  An image just inside    */
                /* the sample limit can need more than an array holds at 16   */
                /* bits, and is refused here rather than handed on.           */
                lRowBytes    = (((long)imgData.IMG_iWidth * (long)imgData.IMG_iChannels *
                                 (long)iBitDepth) + 7L) / 8L;
                lStreamBytes = (lRowBytes + 1L) * (long)imgData.IMG_iHeight;

                if (lStreamBytes > (long)int.MaxValue)
                {   /* Too large for one array: refused, with the size it needs. */
                    sReason = "PNG encode: the filtered image data would be " +
                              lStreamBytes.ToString() + " bytes, past the largest array";
                    return(false);
                }

                if (!Png_TryBuildFilteredStreamInto(imgData, iBitDepth, iColorType, arrFiltered, 0,
                                                    arrRow, arrPrev, arrAttempt, out sReason))
                {   /* A buffer too small for this image: its reason names which. */
                    sReason = "PNG encode: " + sReason;
                    return(false);
                }

                /* The stream's exact length in the caller's array. */
                iFilteredBytes = (int)lStreamBytes;
            }

            /* Either way the deflate's source is the caller's arrFiltered. */
            if (!ZLIB_clsStreamCodec.ZLIB_TryDeflateInto(arrFiltered, 0, iFilteredBytes,
                                                         optUse.PNGOPT_iCompressionLevel,
                                                         arrZlib, 0, arrZlib.Length,
                                                         out iZlibBytes, out sReason))
            {   /* The compressor failed, or its output outgrew the caller's   */
                /* buffer; report rather than raise.                           */
                sReason = "PNG encode: " + sReason;
                return(false);
            }

            /*----------------------------------------------------------------*/
            /* Assemble. The chunk order here is the minimum a valid PNG      */
            /* needs and the one every decoder expects: signature, IHDR,      */
            /* PLTE and tRNS when the image is palettised, IDAT, IEND.        */
            /* Other ancillary metadata chunks are deliberately not written   */
            /* -- no gamma, no timestamp, no text -- because this library has */
            /* no metadata to put in them and inventing values would be worse */
            /* than their absence.                                            */
            /*                                                                */
            /* PLTE BEFORE tRNS BEFORE IDAT IS NOT A STYLE CHOICE. The        */
            /* specification fixes that order, and our own decoder enforces   */
            /* it -- Png_TryGatherChunksInto refuses a tRNS that arrives      */
            /* before its PLTE or after the first IDAT. This encoder writes   */
            /* the required order; the gather still tolerates a late PLTE     */
            /* when no tRNS conflicts.                                        */
            /*----------------------------------------------------------------*/

            /* The file's exact size, counted in a long before a byte is        */
            /* written: the signature, IHDR, PLTE and tRNS when present, the    */
            /* one IDAT and IEND.  A file past the caller's buffer is refused   */
            /* with the size it needs, nothing written.                         */
            arrIhdr   = Png_BuildIhdrData(imgUse.IMG_iWidth, imgUse.IMG_iHeight, iBitDepth,
                                          iColorType, iInterlace);
            lFileSize = (long)PNG_SIGNATURE_SIZE + (long)arrIhdr.Length + (long)PNG_CHUNK_OVERHEAD +
                        (long)iZlibBytes + (long)PNG_CHUNK_OVERHEAD + (long)PNG_CHUNK_OVERHEAD;

            if (arrPlte != null)
            {   /* The palette, and when present its alphas. */
                lFileSize = lFileSize + (long)arrPlte.Length + (long)PNG_CHUNK_OVERHEAD;

                if (arrTrns != null)
                {   /* One byte per entry the chunk reaches. */
                    lFileSize = lFileSize + (long)arrTrns.Length + (long)PNG_CHUNK_OVERHEAD;
                }
            }

            if (lFileSize > (long)iOutCapacity)
            {   /* The file would not fit the caller's window. */
                sReason = "PNG encode: the file needs " + lFileSize.ToString() +
                          " bytes; the buffer given holds " + iOutCapacity.ToString();
                return(false);
            }

            /* The signature at the window's start, then each chunk straight   */
            /* after the last.  The size test above proved every chunk fits,   */
            /* so the writer's answers are not tested here.                    */
            Array.Copy(PNG_arrSignature, 0, arrFile, iOutOffset, PNG_SIGNATURE_SIZE);
            iPos = iOutOffset + PNG_SIGNATURE_SIZE;
            Png_WriteChunkInto(arrFile, ref iPos, PNG_TYPE_IHDR, arrIhdr, 0, arrIhdr.Length);

            if (arrPlte != null)
            {   /* Palettised: the colors the indices name. */
                Png_WriteChunkInto(arrFile, ref iPos, PNG_TYPE_PLTE, arrPlte, 0, arrPlte.Length);

                if (arrTrns != null)
                {   /* And their alphas, for as many entries as it reaches. */
                    Png_WriteChunkInto(arrFile, ref iPos, PNG_TYPE_TRNS, arrTrns, 0, arrTrns.Length);
                }
            }

            /* One IDAT holding the whole stream, then IEND, whose length of   */
            /* zero makes the array passed for it irrelevant.                  */
            Png_WriteChunkInto(arrFile, ref iPos, PNG_TYPE_IDAT, arrZlib, 0, iZlibBytes);
            Png_WriteChunkInto(arrFile, ref iPos, PNG_TYPE_IEND, PNG_arrSignature, 0, 0);

            /* The file's length: everything written from the window's start,   */
            /* which is lFileSize.                                              */
            iFileLength = iPos - iOutOffset;

            /* A complete PNG file in the caller's window. */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* PNG_TryEncodeIntoWindow:                                             */
        /*                                                                      */
        /* PNG_TryEncodeIntoWork under the existing windowed signature, kept    */
        /* for every caller that already uses it; PNG_TryEncodeInto is the      */
        /* whole-array cover below.  It makes the arrays sized by the image     */
        /* that the Work                                                        */
        /* form takes and this signature does not -- the widened copy, a        */
        /* palette's indices, and for an interlaced request the Adam7 stream    */
        /* and the largest pass -- each only for a request that needs it, and   */
        /* lets the Work form encode.  The caller's arrFiltered serves a        */
        /* non-interlaced image as before and goes unused for an interlaced     */
        /* one, whose stream is made here.                                      */
        /*                                                                      */
        /* ITS ANSWERS, REFUSAL TEXTS AND EXCEPTIONS ARE KEPT WORD FOR WORD.  A */
        /* request this cannot size -- a missing argument, a window outside its */
        /* array, a picture or options the encoder refuses -- is handed to the  */
        /* Work form with no extra arrays, and the Work form, testing in the    */
        /* order this function always did, throws or refuses in the same        */
        /* words.  An array made here and refused for no memory is refused in   */
        /* the words its old maker used: the allocator's for the widened copy,  */
        /* this encoder's own for the indices and the Adam7 stream.             */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     imgIn        : The image to write.  A null image or array throws */
        /*                    ArgumentNullException, from the Work form.        */
        /*     optIn        : Encode options, or null for the defaults.         */
        /*     arrFiltered  : The caller's filtered-stream buffer; unused for   */
        /*                    Adam7.                                            */
        /*     arrRow       : Scratch for one packed row.                       */
        /*     arrPrev      : Scratch for the row above, the same size.         */
        /*     arrAttempt   : Scratch for PNG_FILTER_COUNT packed rows.         */
        /*     arrZlib      : The caller's compressed-stream buffer.            */
        /*     arrFile      : The caller's file buffer.                         */
        /*     iOutOffset   : Where in it the file starts.                      */
        /*     iOutCapacity : How many bytes from there the file may take; the  */
        /*                    window must lie inside arrFile.                   */
        /*     iFileLength  : Receives the file's length from iOutOffset; 0 on  */
        /*                    failure.                                          */
        /*     sReason      : Receives "" on success, or why it was refused.    */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool         : true when the window holds a complete PNG of      */
        /*                    iFileLength bytes; false when a buffer is too     */
        /*                    small (the reason names it) or the image refused. */
        /*----------------------------------------------------------------------*/

        public static bool PNG_TryEncodeIntoWindow(IMG_clsBuffer imgIn, PNGOPT_clsEncodeOptions optIn,
                                                   byte[] arrFiltered, byte[] arrRow, byte[] arrPrev,
                                                   byte[] arrAttempt, byte[] arrZlib, byte[] arrFile,
                                                   int iOutOffset, int iOutCapacity,
                                                   out int iFileLength, out string sReason)
        {
            PNGOPT_clsEncodeOptions optUse;
            IMG_clsBuffer imgWide;
            byte[] arrStream;
            byte[] arrWide8;
            ushort[] arrWide16;
            byte[] arrIndices;
            byte[] arrPass8;
            ushort[] arrPass16;
            string sIgnored;
            long lStreamBytes;
            int iWideSamples;
            int iPassSamples;
            int iColorType;
            int iWantChannels;
            int iChannels;
            int iBitDepth;
            bool bSized;

            /* Nothing made yet, and no file until the Work form writes one. */
            imgWide       = null;
            arrStream     = null;
            arrWide8      = null;
            arrWide16     = null;
            arrIndices    = null;
            arrPass8      = null;
            arrPass16     = null;
            optUse        = null;
            iColorType    = 0;
            iWantChannels = 0;
            iChannels     = 0;
            iBitDepth     = 0;
            iFileLength   = 0;
            sReason       = "";

            /* The Work form's first tests, in its order, asked here without      */
            /* keeping a reason: while every one passes this goes on to size      */
            /* what it makes; the first that fails leaves bSized false, and the   */
            /* Work form, handed no extra array, throws or refuses in its own     */
            /* words.                                                             */
            bSized = (imgIn != null && arrFiltered != null && arrRow != null && arrPrev != null &&
                      arrAttempt != null && arrZlib != null && arrFile != null &&
                      iOutOffset >= 0 && iOutCapacity >= 0 &&
                      ((long)iOutOffset + (long)iOutCapacity) <= (long)arrFile.Length &&
                      IMG_clsBuffer.IMG_TryValidate(imgIn, out sIgnored));

            if (bSized)
            {   /* The options, as the Work form takes them, and the color type   */
                /* and channel count they ask for.                                */
                if (optIn == null)
                {   /* Null options mean the defaults, everywhere in this library. */
                    optUse = PNG_DefaultEncodeOptions();
                }
                else
                {   /* The caller's own settings. */
                    optUse = optIn;
                }

                bSized = Png_TryResolveColorType(imgIn, optUse, out iColorType, out iWantChannels,
                                                 out sIgnored);
            }

            if (bSized && iWantChannels != imgIn.IMG_iChannels)
            {   /* A lossless widening: the converter's own sizing first, then   */
                /* the copy, made by the allocator the old conversion used, so   */
                /* running out of memory is refused in the same words.           */
                bSized = IMG_clsBuffer.IMG_TryConvertChannelsSizes(imgIn, iWantChannels, out iWideSamples,
                                                                   out sIgnored);

                if (bSized)
                {   /* The copy, the widened shape at the picture's depth. */
                    if (!IMG_clsBuffer.IMG_TryAllocate(imgIn.IMG_iWidth, imgIn.IMG_iHeight, iWantChannels,
                                                       imgIn.IMG_iBitsPerSample, out imgWide, out sReason))
                    {   /* No memory for the copy: the allocator says so. */
                        sReason = "PNG encode: " + sReason;
                        return(false);
                    }

                    /* Its array in its own sample width; the other stays null. */
                    arrWide8  = imgWide.IMG_arrSamples8;
                    arrWide16 = imgWide.IMG_arrSamples16;
                }
            }

            if (bSized)
            {   /* The channels and depth the file is written with. */
                if (iColorType == PNG_COLOR_PALETTE)
                {   /* One index a pixel, at most 8 bits, so the indices and the   */
                    /* passes are sized at 8 -- an upper bound, as the palette's   */
                    /* own depth is not known until its colors are counted.        */
                    iChannels = 1;
                    iBitDepth = 8;

                    try
                    {   /* One index per pixel, sized by the image. */
                        arrIndices = new byte[imgIn.IMG_iWidth * imgIn.IMG_iHeight];
                    }
                    catch (OutOfMemoryException)
                    {   /* No memory for the indices: refused, saying how many. */
                        sReason = "PNG encode: no memory for " +
                                  (imgIn.IMG_iWidth * imgIn.IMG_iHeight).ToString() + " palette indices";
                        return(false);
                    }
                }
                else
                {   /* The widened shape at the depth the Work form will resolve. */
                    iChannels = iWantChannels;
                    bSized    = Png_TryResolveBitDepth(imgIn, optUse, iColorType, out iBitDepth,
                                                       out sIgnored);
                }
            }

            if (bSized && optUse.PNGOPT_bInterlace)
            {   /* The Adam7 stream and the largest pass, at that shape and      */
                /* depth.  A stream past the largest array is left to the Work   */
                /* form, which refuses it with its size.                         */
                Png_Adam7Sizes(imgIn.IMG_iWidth, imgIn.IMG_iHeight, iChannels, iBitDepth,
                               out lStreamBytes, out iPassSamples);

                if (lStreamBytes <= (long)int.MaxValue)
                {   /* The stream, and the pass in the written samples' width. */
                    try
                    {   /* Both sized by the image, so no memory is a refusal. */
                        arrStream = new byte[(int)lStreamBytes];

                        if (iColorType != PNG_COLOR_PALETTE &&
                            imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                        {   /* Sixteen-bit samples. */
                            arrPass16 = new ushort[iPassSamples];
                        }
                        else
                        {   /* Eight-bit samples, or palette indices. */
                            arrPass8 = new byte[iPassSamples];
                        }
                    }
                    catch (OutOfMemoryException)
                    {   /* No memory for the stream or the pass: refused, the size named. */
                        sReason = "PNG encode: no memory for " + lStreamBytes.ToString() +
                                  " bytes of interlaced image data";
                        return(false);
                    }
                }
            }

            if (arrStream == null)
            {   /* Not interlaced, or not sized: the caller's own stream array. */
                arrStream = arrFiltered;
            }

            /* The one implementation, with what was made and the caller's arrays. */
            return(PNG_TryEncodeIntoWork(imgIn, optIn, arrStream, arrRow, arrPrev, arrAttempt, arrZlib,
                                         arrWide8, arrWide16, arrIndices, arrPass8, arrPass16, arrFile,
                                         iOutOffset, iOutCapacity, out iFileLength, out sReason));
        }

        /*-----------------------------------------------------------------------*/
        /* PNG_TryEncodeInto:                                                    */
        /*                                                                       */
        /* PNG_TryEncodeIntoWindow over the WHOLE of arrFile -- the file from    */
        /* index 0, the array's length its capacity -- under its existing        */
        /* signature, kept for the callers that already use it (the windowed     */
        /* form is PNG_TryEncodeIntoWindow, since one name cannot carry two      */
        /* signatures).                                                          */
        /* Its answers, refusal texts and exceptions are kept word for word: a   */
        /* null arrFile throws, from the windowed form's check.                  */
        /*                                                                       */
        /* Arguments:                                                            */
        /*     imgIn       : The image to write.  A null image or buffer throws  */
        /*                   ArgumentNullException, from the windowed form.      */
        /*     optIn       : Encode options, or null for the defaults.           */
        /*     arrFiltered : The caller's filtered-stream buffer.                */
        /*     arrRow      : Scratch for one packed row.                         */
        /*     arrPrev     : Scratch for the row above, the same size.           */
        /*     arrAttempt  : Scratch for PNG_FILTER_COUNT packed rows.           */
        /*     arrZlib     : The caller's compressed-stream buffer.              */
        /*     arrFile     : The caller's file buffer; the file starts at 0.     */
        /*     iFileLength : Receives the file's length; 0 on failure.           */
        /*     sReason     : Receives "" on success, or why it was refused.      */
        /*                                                                       */
        /* Returns:                                                              */
        /*     bool        : true when arrFile holds a complete PNG of           */
        /*                   iFileLength bytes; false when a buffer is too       */
        /*                   small (the reason names it) or the image refused.   */
        /*-----------------------------------------------------------------------*/

        public static bool PNG_TryEncodeInto(IMG_clsBuffer imgIn, PNGOPT_clsEncodeOptions optIn,
                                             byte[] arrFiltered, byte[] arrRow, byte[] arrPrev,
                                             byte[] arrAttempt, byte[] arrZlib, byte[] arrFile,
                                             out int iFileLength, out string sReason)
        {
            int iCapacity;

            if (arrFile == null)
            {   /* No file buffer: no capacity to give, and the windowed form   */
                /* throws for the null array.                                   */
                iCapacity = 0;
            }
            else
            {   /* The whole array is the window. */
                iCapacity = arrFile.Length;
            }

            /* The windowed cover, over the whole array from index 0. */
            return(PNG_TryEncodeIntoWindow(imgIn, optIn, arrFiltered, arrRow, arrPrev, arrAttempt, arrZlib,
                                           arrFile, 0, iCapacity, out iFileLength, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* Png_WriteChunkInto:                                                */
        /*                                                                    */
        /* Writes one chunk into the caller's file buffer at a position and   */
        /* moves the position past it: the data's length (big-endian), the    */
        /* four type bytes, the data, and the CRC -- taken over the type and  */
        /* the data where they now lie in the buffer, so nothing is copied    */
        /* to compute it.  The caller has checked the whole file fits, so     */
        /* nothing here is tested.                                            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrOut   : the file buffer.                                    */
        /*     iPos     : the chunk's start; moved past its CRC.              */
        /*     uType    : the chunk's type, packed as four bytes.             */
        /*     arrData  : the data's array.                                   */
        /*     iOffset  : its first byte.                                     */
        /*     iLength  : its length; zero for IEND.                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the chunk is in arrOut and iPos is past it.             */
        /*--------------------------------------------------------------------*/

        private static void Png_WriteChunkInto(byte[] arrOut, ref int iPos, uint uType, byte[] arrData,
                                               int iOffset, int iLength)
        {
            uint uCrc;
            int iTypeAt;

            /* The length, most significant byte first. */
            arrOut[iPos]     = (byte)((iLength >> 24) & 0xFF);
            arrOut[iPos + 1] = (byte)((iLength >> 16) & 0xFF);
            arrOut[iPos + 2] = (byte)((iLength >> 8) & 0xFF);
            arrOut[iPos + 3] = (byte)(iLength & 0xFF);

            /* The type, the same way, then the data straight after it. */
            iTypeAt             = iPos + 4;
            arrOut[iTypeAt]     = (byte)((uType >> 24) & 0xFFu);
            arrOut[iTypeAt + 1] = (byte)((uType >> 16) & 0xFFu);
            arrOut[iTypeAt + 2] = (byte)((uType >> 8) & 0xFFu);
            arrOut[iTypeAt + 3] = (byte)(uType & 0xFFu);

            /* The data straight after the type bytes (IEND copies none). */
            Array.Copy(arrData, iOffset, arrOut, iTypeAt + 4, iLength);

            /* The CRC covers the type and the data, NOT the length, read   */
            /* from the buffer where both now are.                          */
            uCrc = CRC32_clsCrc32.CRC32_Finish(
                       CRC32_clsCrc32.CRC32_Update(CRC32_clsCrc32.CRC32_Begin(), arrOut, iTypeAt, 4 + iLength));

            /* The CRC after the data, most significant byte first, and the   */
            /* position past it.                                              */
            iPos = iTypeAt + 4 + iLength;
            arrOut[iPos]     = (byte)((uCrc >> 24) & 0xFFu);
            arrOut[iPos + 1] = (byte)((uCrc >> 16) & 0xFFu);
            arrOut[iPos + 2] = (byte)((uCrc >> 8) & 0xFFu);
            arrOut[iPos + 3] = (byte)(uCrc & 0xFFu);
            iPos = iPos + 4;
        }

        /*--------------------------------------------------------------------*/
        /* PNG_TryEncode:                                                     */
        /*                                                                    */
        /* Encodes an image as a PNG file in a new array of exactly its size. */
        /* The allocating form, kept for every existing caller: it sizes the  */
        /* buffers (PNG_TryEncodeSizes), makes them, lets PNG_TryEncodeInto   */
        /* -- a cover that reaches the one implementation,                    */
        /* PNG_TryEncodeIntoWork, through PNG_TryEncodeIntoWindow -- fill     */
        /* them, and copies the file out at its exact size.                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn    : as PNG_TryEncodeInto's.                             */
        /*     optIn    : as PNG_TryEncodeInto's; null means the defaults.    */
        /*     arrOut   : Receives the file; null on failure.                 */
        /*     sReason  : Receives "" on success, or why it was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when arrOut holds a complete PNG file.         */
        /*--------------------------------------------------------------------*/

        public static bool PNG_TryEncode(IMG_clsBuffer imgIn, PNGOPT_clsEncodeOptions optIn,
                                         out byte[] arrOut, out string sReason)
        {
            byte[] arrFiltered;
            byte[] arrRow;
            byte[] arrPrev;
            byte[] arrAttempt;
            byte[] arrZlib;
            byte[] arrFile;
            int iFilteredBytes;
            int iRowBytes;
            int iZlibBytes;
            int iFileBytes;
            int iLength;

            /* Fail closed: both outputs are defined before any test runs. */
            arrOut  = null;
            sReason = "";

            if (imgIn == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("imgIn");
            }

            /* The buffers' sizes, refusing an image or options that cannot   */
            /* be encoded before anything is allocated.                       */
            if (!PNG_TryEncodeSizes(imgIn, optIn, out iFilteredBytes, out iRowBytes,
                                    out iZlibBytes, out iFileBytes, out sReason))
            {   /* Refused; its reason stands. */
                return(false);
            }

            try
            {   /* The buffers, each sized by the image, so no memory for any   */
                /* of them is answered false, as the Try promises.              */
                arrFiltered = new byte[iFilteredBytes];
                arrRow      = new byte[iRowBytes];
                arrPrev     = new byte[iRowBytes];
                arrAttempt  = new byte[iRowBytes * PNG_FILTER_COUNT];
                arrZlib     = new byte[iZlibBytes];
                arrFile     = new byte[iFileBytes];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the buffers: refused, the file's bound named. */
                sReason = "PNG encode: no memory for the buffers of a file of up to " +
                          iFileBytes.ToString() + " bytes";
                return(false);
            }

            /* The encode, into the buffers just made, through the covers   */
            /* that make the rest.                                          */
            if (!PNG_TryEncodeInto(imgIn, optIn, arrFiltered, arrRow, arrPrev, arrAttempt,
                                   arrZlib, arrFile, out iLength, out sReason))
            {   /* Refused; its reason stands. */
                return(false);
            }

            try
            {   /* The caller's own array, exactly the file's size: what this   */
                /* function hands back.                                         */
                arrOut = new byte[iLength];
                Array.Copy(arrFile, 0, arrOut, 0, iLength);
            }
            catch (OutOfMemoryException)
            {   /* No memory for the copy: refused, saying how large. */
                arrOut  = null;
                sReason = "PNG encode: no memory for a " + iLength.ToString() + "-byte copy";
                return(false);
            }

            /* A complete PNG file. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* PNG_TryEncodeSizes:                                                */
        /*                                                                    */
        /* The sizes PNG_TryEncodeInto's buffers must have for an image and   */
        /* options -- UPPER BOUNDS, found without building a palette: the     */
        /* filtered stream at the written channels (one for a palette) and    */
        /* depth 16 when the image or the options say 16, else 8 (a palette's */
        /* depth is at most 8); the row scratch the same way (the attempt     */
        /* buffer is PNG_FILTER_COUNT rows); the deflate's bound; and the     */
        /* file's, the deflate bound with every chunk around it and room for  */
        /* the largest palette and its alphas.  For Adam7 the stream bound    */
        /* adds two bytes for each row of each of the seven passes, which     */
        /* covers every pass's filter bytes and padding -- so the filtered-   */
        /* stream buffer it sizes also holds the Adam7 stream                 */
        /* PNG_TryEncodeIntoWork writes there.  PNG_TryEncodeSizesWork gives  */
        /* these four and the three arrays only the Work form takes.          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn          : the image to encode.  A null image throws     */
        /*                      ArgumentNullException.                        */
        /*     optIn          : the options; null means the defaults.         */
        /*     iFilteredBytes : Receives the filtered stream's bound.         */
        /*     iRowBytes      : Receives one packed row's bound.              */
        /*     iZlibBytes     : Receives the compressed stream's bound.       */
        /*     iFileBytes     : Receives the file's bound.                    */
        /*     sReason        : Receives "" on success, or why it is refused. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool           : true when every size fits an int; false, all  */
        /*                      0, when the image or the request is refused.  */
        /*--------------------------------------------------------------------*/

        public static bool PNG_TryEncodeSizes(IMG_clsBuffer imgIn, PNGOPT_clsEncodeOptions optIn,
                                              out int iFilteredBytes, out int iRowBytes,
                                              out int iZlibBytes, out int iFileBytes,
                                              out string sReason)
        {
            PNGOPT_clsEncodeOptions optUse;
            long lRow;
            long lStream;
            long lZlib;
            long lFile;
            int iColorType;
            int iWantChannels;
            int iChannels;
            int iDepth;

            /* Fail closed: every size 0 until the end. */
            iFilteredBytes = 0;
            iRowBytes      = 0;
            iZlibBytes     = 0;
            iFileBytes     = 0;
            sReason        = "";

            if (imgIn == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("imgIn");
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgIn, out sReason))
            {   /* A malformed buffer; the validator says which field. */
                sReason = "PNG encode: " + sReason;
                return(false);
            }

            if (optIn == null)
            {   /* Null options mean the defaults, everywhere in this library. */
                optUse = PNG_DefaultEncodeOptions();
            }
            else
            {   /* The caller's own settings. */
                optUse = optIn;
            }

            if (!Png_TryResolveColorType(imgIn, optUse, out iColorType, out iWantChannels, out sReason))
            {   /* An impossible or lossy request; the resolver says which. */
                return(false);
            }

            /* The channels written: one index for a palette, else the shape. */
            iChannels = iWantChannels;

            if (iColorType == PNG_COLOR_PALETTE)
            {   /* A palette writes one index per pixel. */
                iChannels = 1;
            }

            /* The widest depth the file can be written at. */
            iDepth = 8;

            if (imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16 || optUse.PNGOPT_iBitDepth == 16)
            {   /* Sixteen-bit samples, or sixteen asked for. */
                iDepth = 16;
            }

            /* The row and the stream, then Adam7's extra filter bytes and   */
            /* padding, at most two a row in each of seven passes.           */
            lRow    = (((long)imgIn.IMG_iWidth * (long)iChannels * (long)iDepth) + 7L) / 8L;
            lStream = (lRow + 1L) * (long)imgIn.IMG_iHeight;

            if (optUse.PNGOPT_bInterlace)
            {   /* Seven passes, each row with its own filter byte and padding. */
                lStream = lStream + 14L * (long)imgIn.IMG_iHeight;
            }

            if (lStream > (long)int.MaxValue)
            {   /* Too large for one array: refused, with the size it needs. */
                sReason = "PNG encode: the filtered image data would be " +
                          lStream.ToString() + " bytes, past the largest array";
                return(false);
            }

            /* The deflate's bound, then the file's around it. */
            lZlib = ZLIB_clsStreamCodec.ZLIB_DeflateBound((int)lStream);
            lFile = lZlib + (long)PNG_ENCODE_OVERHEAD +
                    (long)(PNG_PALETTE_MAX_ENTRIES * PNG_PALETTE_ENTRY_BYTES) + (long)PNG_CHUNK_OVERHEAD +
                    (long)PNG_PALETTE_MAX_ENTRIES + (long)PNG_CHUNK_OVERHEAD;

            if (lFile > (long)int.MaxValue)
            {   /* The file would not fit one array: refused, with its size. */
                sReason = "PNG encode: the file would need up to " + lFile.ToString() +
                          " bytes, past the largest array";
                return(false);
            }

            /* Every bound within an int. */
            iFilteredBytes = (int)lStream;
            iRowBytes      = (int)lRow;
            iZlibBytes     = (int)lZlib;
            iFileBytes     = (int)lFile;

            /* Every size known, each a bound the encode stays within. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* PNG_TryEncodeSizesWork:                                            */
        /*                                                                    */
        /* The sizes PNG_TryEncodeIntoWork's arrays must have for an image    */
        /* and options: PNG_TryEncodeSizes' four bounds -- the filtered       */
        /* stream, which holds the Adam7 stream too, one packed row, the      */
        /* compressed stream and the file -- found by that function, and      */
        /* then the three a request may not need, each 0 when it does not:    */
        /* the widened copy's samples, in the picture's own sample width,     */
        /* when the options widen it; the index bytes, one a pixel, for a     */
        /* palettised file; and the largest Adam7 pass's samples at the       */
        /* written channels, in the written samples' width (8-bit for a       */
        /* palette), for an interlaced one.  A widening the converter would   */
        /* refuse (its copy past an int's samples) is refused here, in the    */
        /* converter's words prefixed, where PNG_TryEncodeSizes, giving no    */
        /* copy's size, does not look.                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn          : the image to encode.  A null image throws     */
        /*                      ArgumentNullException, from                   */
        /*                      PNG_TryEncodeSizes.                           */
        /*     optIn          : the options; null means the defaults.         */
        /*     iFilteredBytes : Receives the filtered stream's bound.         */
        /*     iRowBytes      : Receives one packed row's bound.              */
        /*     iZlibBytes     : Receives the compressed stream's bound.       */
        /*     iFileBytes     : Receives the file's bound.                    */
        /*     iWideSamples   : Receives the widened copy's samples, or 0.    */
        /*     iIndexBytes    : Receives the palette indices' bytes, or 0.    */
        /*     iPassSamples   : Receives the largest Adam7 pass's samples,    */
        /*                      or 0.                                         */
        /*     sReason        : Receives "" on success, or why it is refused. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool           : true with every size set; false, all 0, when  */
        /*                      the image or the request is refused.          */
        /*--------------------------------------------------------------------*/

        public static bool PNG_TryEncodeSizesWork(IMG_clsBuffer imgIn, PNGOPT_clsEncodeOptions optIn,
                                                  out int iFilteredBytes, out int iRowBytes,
                                                  out int iZlibBytes, out int iFileBytes,
                                                  out int iWideSamples, out int iIndexBytes,
                                                  out int iPassSamples, out string sReason)
        {
            PNGOPT_clsEncodeOptions optUse;
            long lAdam7Bytes;
            int iColorType;
            int iWantChannels;
            int iChannels;

            /* Fail closed: the three sizes this adds are 0 until every check   */
            /* passes; PNG_TryEncodeSizes sets its four.                        */
            iWideSamples = 0;
            iIndexBytes  = 0;
            iPassSamples = 0;

            /* The four bounds, and every refusal of the picture and the   */
            /* options, from the function that has always found them.      */
            if (!PNG_TryEncodeSizes(imgIn, optIn, out iFilteredBytes, out iRowBytes, out iZlibBytes,
                                    out iFileBytes, out sReason))
            {   /* Refused; its reason stands, the three extra sizes left 0. */
                return(false);
            }

            /* The options and the color type again, as PNG_TryEncodeSizes      */
            /* has just resolved them without fault, to know which arrays are   */
            /* needed.                                                          */
            if (optIn == null)
            {   /* Null options mean the defaults, everywhere in this library. */
                optUse = PNG_DefaultEncodeOptions();
            }
            else
            {   /* The caller's own settings. */
                optUse = optIn;
            }

            if (!Png_TryResolveColorType(imgIn, optUse, out iColorType, out iWantChannels, out sReason))
            {   /* A guard: the same call has just succeeded inside the Sizes.   */
                /* The four bounds are cleared so nothing is half handed back.   */
                iFilteredBytes = 0;
                iRowBytes      = 0;
                iZlibBytes     = 0;
                iFileBytes     = 0;
                return(false);
            }

            if (iWantChannels != imgIn.IMG_iChannels)
            {   /* A lossless widening: the converter's own sizing, so a    */
                /* widening it would refuse is refused here in its words.   */
                if (!IMG_clsBuffer.IMG_TryConvertChannelsSizes(imgIn, iWantChannels, out iWideSamples,
                                                               out sReason))
                {   /* A widening the converter would decline: refused, the four   */
                    /* bounds cleared so nothing is half handed back.              */
                    sReason        = "PNG encode: " + sReason;
                    iFilteredBytes = 0;
                    iRowBytes      = 0;
                    iZlibBytes     = 0;
                    iFileBytes     = 0;
                    return(false);
                }
            }

            /* The channels written: one index for a palette, else the shape. */
            iChannels = iWantChannels;

            if (iColorType == PNG_COLOR_PALETTE)
            {   /* A palette writes one index per pixel, a byte each. */
                iChannels   = 1;
                iIndexBytes = imgIn.IMG_iWidth * imgIn.IMG_iHeight;
            }

            if (optUse.PNGOPT_bInterlace)
            {   /* The largest Adam7 pass at the written channels.  Its samples   */
                /* are fewer than the picture's, so they fit an int; the depth    */
                /* passed does not change the count.                              */
                Png_Adam7Sizes(imgIn.IMG_iWidth, imgIn.IMG_iHeight, iChannels, IMG_clsBuffer.IMG_BITS_8,
                               out lAdam7Bytes, out iPassSamples);
            }

            /* Every size known, each one the Work form's array needs. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_Adam7Sizes:                                                    */
        /*                                                                    */
        /* The exact size of an Adam7 stream for a picture's shape at a       */
        /* depth -- each of the seven passes' rows at its own packed width,   */
        /* with a filter byte a row, an empty pass adding nothing -- and the  */
        /* largest pass's sample count, which is what one pass array reused   */
        /* for every pass must hold.  The encode's Sizes, its cover and its   */
        /* Work form share it, so the three count alike;                      */
        /* Png_TryBuildInterlacedStream counts the same stream as it writes.  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iWidth            : the picture's width in pixels.             */
        /*     iHeight           : its height in pixels.                      */
        /*     iChannels         : the samples a pixel written (one for a     */
        /*                         palette).                                  */
        /*     iBitDepth         : the depth written.                         */
        /*     lStreamBytesOut   : receives the stream's bytes, in a long, as */
        /*                         a large picture's can pass an int.         */
        /*     iPassSamplesOut   : receives the largest pass's samples.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void              : both figures are set.                      */
        /*--------------------------------------------------------------------*/

        private static void Png_Adam7Sizes(int iWidth, int iHeight, int iChannels, int iBitDepth,
                                           out long lStreamBytesOut, out int iPassSamplesOut)
        {
            long lRowBytes;
            int  iPassWidth;
            int  iPassHeight;
            int  iPass;

            /* Nothing counted yet. */
            lStreamBytesOut = 0L;
            iPassSamplesOut = 0;

            for (iPass = 0; iPass < PNG_ADAM7_PASSES; iPass++)
            {   /* One pass's share per iteration; an empty pass adds nothing. */
                iPassWidth  = Png_Adam7PassWidth(iWidth, iPass);
                iPassHeight = Png_Adam7PassHeight(iHeight, iPass);

                if (iPassWidth > 0 && iPassHeight > 0)
                {   /* Its packed rows with their filter bytes, and its samples,   */
                    /* which are fewer than the picture's and so fit an int.       */
                    lRowBytes       = (((long)iPassWidth * (long)iChannels * (long)iBitDepth) + 7L) / 8L;
                    lStreamBytesOut = lStreamBytesOut + ((lRowBytes + 1L) * (long)iPassHeight);

                    if (iPassWidth * iPassHeight * iChannels > iPassSamplesOut)
                    {   /* The largest pass so far. */
                        iPassSamplesOut = iPassWidth * iPassHeight * iChannels;
                    }
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryResolveColorType:                                           */
        /*                                                                    */
        /* Works out which color type to write and how many channels the      */
        /* buffer must be converted to, honouring an explicit request when it */
        /* is lossless and refusing it when it is not.                        */
        /*                                                                    */
        /* THE LOSSLESS/LOSSY LINE IS THE WHOLE OF THIS FUNCTION, and it is   */
        /* the same line every other encoder in this library draws. Widening  */
        /* is free and is done silently -- grey to color, or an opaque alpha  */
        /* appended -- because nothing is lost and the caller's pixels come   */
        /* back unchanged. Narrowing is refused with a reason naming          */
        /* IMG_TryConvertChannels, because collapsing color to luminance or   */
        /* discarding an alpha channel is a decision with a visible result    */
        /* and belongs to the caller.                                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn            : The buffer being written.                   */
        /*     optIn            : Resolved options, never null.               */
        /*     iColorTypeOut    : Receives the PNG color type to write.       */
        /*     iWantChannelsOut : Receives the channel count the buffer must  */
        /*                        have; equal to the buffer's own when no     */
        /*                        conversion is needed.                       */
        /*     sReason          : Receives "" or why the request was refused. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool             : true when a color type was resolved.        */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryResolveColorType(IMG_clsBuffer imgIn, PNGOPT_clsEncodeOptions optIn,
                                                    out int iColorTypeOut,
                                                    out int iWantChannelsOut, out string sReason)
        {
            int iNaturalType;
            int iRequested;
            int iRequestedChannels;
            bool bSourceHasAlpha;
            bool bRequestHasAlpha;

            /* Nothing resolved and no reason, until the tests below say so. */
            iColorTypeOut    = 0;
            iWantChannelsOut = 0;
            sReason          = "";

            /* What the buffer would be written as, and what was asked for. */
            iNaturalType = Png_ColorTypeForChannels(imgIn.IMG_iChannels);
            iRequested   = optIn.PNGOPT_iColorType;

            if (iRequested == 0)
            {   /* The sentinel: match the buffer. See PNGOPT_clsEncodeOptions   */
                /* for why zero can mean this without stealing color type 0.     */
                iColorTypeOut    = iNaturalType;
                iWantChannelsOut = imgIn.IMG_iChannels;
                return(true);
            }

            if (iRequested == PNG_COLOR_PALETTE)
            {   /* PALETTE INVERTS THIS FUNCTION'S ARITHMETIC, which is why     */
                /* it is a branch rather than another row in the comparison     */
                /* below. Everywhere else iWantChannels is the file's samples   */
                /* per pixel, so the two numbers are the same thing seen from   */
                /* two sides. A palettised file stores ONE sample per pixel     */
                /* -- an index -- and means three or four channels, so the      */
                /* sample count carries no information about the conversion     */
                /* the buffer needs and the usual subtraction would compare     */
                /* 1 against 3 and call a widening a loss.                      */
                /*                                                              */
                /* What iWantChannels means here is the width of the PALETTE    */
                /* ENTRY, and the lossless/lossy line is unchanged: a grey      */
                /* buffer widens to RGB entries, a grey+alpha buffer to RGBA    */
                /* ones, and nothing is ever dropped.                           */
                if (imgIn.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
                {   /* A PLTE entry is three 8-bit bytes and the format has   */
                    /* no wider form, so palettising 16-bit samples would     */
                    /* discard half of every one, so it is refused.           */
                    sReason = "PNG encode: the buffer holds 16-bit samples and a PLTE entry " +
                              "is 8 bits per channel, so a palette would discard half of " +
                              "every sample";
                    return(false);
                }

                if (imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA ||
                    imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
                {   /* The buffer carries alpha, so the entries must too and   */
                    /* a tRNS chunk will be written alongside PLTE.            */
                    iWantChannelsOut = IMG_clsBuffer.IMG_CHANNELS_RGBA;
                }
                else
                {   /* No alpha anywhere, so PLTE alone says everything. */
                    iWantChannelsOut = IMG_clsBuffer.IMG_CHANNELS_RGB;
                }

                /* The request stands. */
                iColorTypeOut = PNG_COLOR_PALETTE;

                /* An exact palette will be extracted; whether the image has   */
                /* few enough colors to fit one is Png_TryBuildPalette's       */
                /* question, not this function's.                              */
                return(true);
            }

            if (iRequested != PNG_COLOR_RGB && iRequested != PNG_COLOR_GRAY_ALPHA &&
                iRequested != PNG_COLOR_RGBA)
            {   /* Not a color type at all. Note that 0 was consumed above   */
                /* as the sentinel, so it cannot reach here.                 */
                sReason = "PNG encode: color type " + iRequested.ToString() +
                          " is not 2, 4 or 6";
                return(false);
            }

            /* The two facts the lossy tests below compare. */
            iRequestedChannels = PNG_SamplesForColorType(iRequested);
            bSourceHasAlpha    = (imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA ||
                                  imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA);
            bRequestHasAlpha   = (iRequested == PNG_COLOR_GRAY_ALPHA ||
                                  iRequested == PNG_COLOR_RGBA);

            if (iRequestedChannels < imgIn.IMG_iChannels)
            {   /* Fewer channels out than in: color collapsing to grey, or   */
                /* an alpha channel being discarded. Either way the caller    */
                /* should say so explicitly.                                  */
                sReason = "PNG encode: color type " + iRequested.ToString() + " has " +
                          iRequestedChannels.ToString() + " channels but the buffer has " +
                          imgIn.IMG_iChannels.ToString() +
                          "; convert it first with IMG_TryConvertChannels if that loss is intended";
                return(false);
            }

            if (bSourceHasAlpha && !bRequestHasAlpha)
            {   /* Wider overall but still dropping the alpha -- gray+alpha   */
                /* asked to become truecolor is the case that reaches here.   */
                sReason = "PNG encode: color type " + iRequested.ToString() +
                          " carries no alpha but the buffer does" +
                          "; convert it first with IMG_TryConvertChannels if that loss is intended";
                return(false);
            }

            /* Neither test fired, so the request stands. */
            iColorTypeOut    = iRequested;
            iWantChannelsOut = iRequestedChannels;

            /* A request that widens losslessly, or asks for what is already   */
            /* there.                                                          */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryResolveBitDepth:                                            */
        /*                                                                    */
        /* Works out which bit depth to write, honouring an explicit request  */
        /* when it is lossless and refusing it when it is not.                */
        /*                                                                    */
        /* THIS IS THE SAME LOSSLESS/LOSSY LINE Png_TryResolveColorType DRAWS */
        /* FOR CHANNELS, applied to sample width. Widening is free and is     */
        /* done silently; narrowing is refused and the caller is told why.    */
        /*                                                                    */
        /*   source  request      what happens                                */
        /*   ------  -----------  ---------------------------------------     */
        /*    8      0 or 8       write 8                                     */
        /*    8      16           WIDEN by 257 and write 16 -- lossless       */
        /*    8      1, 2 or 4    write sub-byte IF every sample is exactly   */
        /*                        representable, else refuse                  */
        /*   16      0 or 16      write 16                                    */
        /*   16      8 or below   REFUSE: narrowing                           */
        /*                                                                    */
        /* WHY 257 IS THE LOSSLESS WIDENING and not 256. Multiplying by 257   */
        /* copies the byte into both halves of the ushort -- 0xAB becomes     */
        /* 0xABAB -- so 0 maps to 0, 255 maps to 65535, and taking the high   */
        /* byte back recovers the original exactly. It is the same bit-       */
        /* replication rule PNG_arrDepthScale encodes for the narrow depths,  */
        /* one octave up. Multiplying by 256 would map 255 to 0xFF00 and lose */
        /* the top of the range.                                              */
        /*                                                                    */
        /* WHY SUB-BYTE OUTPUT DEMANDS EXACT REPRESENTABILITY rather than     */
        /* quantising. An 8-bit buffer holds 0 to 255 and a 4-bit file holds  */
        /* sixteen levels, so writing one as the other is a lossy reduction   */
        /* with more than one defensible answer -- round, truncate, dither.   */
        /* This library refuses that class of decision on the caller's        */
        /* behalf wherever its format allows: BMP_clsCodec refuses an image   */
        /* with more colors than its palette can name rather than quantising, */
        /* and the PNG palette encoder below does the same; only the GIF      */
        /* encoder, whose format holds no more than 256 colors, reduces them. */
        /* So the encoder writes sub-byte only when it can do so EXACTLY,     */
        /* which is precisely the case that matters in practice -- an image   */
        /* that came from decoding a sub-byte PNG has samples that are        */
        /* multiples of the depth's replication step and round-trips          */
        /* perfectly.                                                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : The buffer being written.                      */
        /*     optIn         : Resolved options, never null.                  */
        /*     iColorType    : The color type already resolved.               */
        /*     iBitDepthOut  : Receives the depth to write.                   */
        /*     sReason       : Receives "" or why the request was refused.    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when a depth was resolved.                */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryResolveBitDepth(IMG_clsBuffer imgIn, PNGOPT_clsEncodeOptions optIn,
                                                   int iColorType, out int iBitDepthOut,
                                                   out string sReason)
        {
            int iSourceDepth;
            int iRequested;

            /* Nothing resolved and no reason, until the tests below say so. */
            iBitDepthOut = 0;
            sReason      = "";

            /* What the buffer holds, and what was asked for. */
            iSourceDepth = imgIn.IMG_iBitsPerSample;
            iRequested   = optIn.PNGOPT_iBitDepth;

            if (iRequested == 0)
            {   /* The sentinel: match the buffer. Zero is not a legal PNG   */
                /* depth, so unlike the color-type sentinel it steals        */
                /* nothing at all.                                           */
                iRequested = iSourceDepth;
            }

            if (iRequested != 1 && iRequested != 2 && iRequested != 4 &&
                iRequested != 8 && iRequested != 16)
            {   /* Not a depth the format has. */
                sReason = "PNG encode: a bit depth of " + iRequested.ToString() +
                          " is not 1, 2, 4, 8 or 16";
                return(false);
            }

            if (!Png_IsDepthValidForColorType(iRequested, iColorType))
            {   /* A legal depth and a legal color type that cannot go     */
                /* together under PNG's depth/color-type rules. The        */
                /* same table the decoder validates IHDR against, reused   */
                /* rather than restated.                                   */
                sReason = "PNG encode: bit depth " + iRequested.ToString() +
                          " is not allowed with color type " + iColorType.ToString();
                return(false);
            }

            if (iRequested < iSourceDepth)
            {   /* Narrowing: 16-bit samples asked to become 8 or fewer, or    */
                /* 8-bit samples asked to become sub-byte. The sub-byte case   */
                /* has an exact path and is taken below; anything narrowing    */
                /* from 16 has none, because this library has no depth         */
                /* converter for a caller to have used deliberately.           */
                if (iSourceDepth == IMG_clsBuffer.IMG_BITS_16)
                {   /* From 16 bits there is no exact narrowing worth having. */
                    sReason = "PNG encode: the buffer holds 16-bit samples and depth " +
                              iRequested.ToString() +
                              " would discard part of every one of them";
                    return(false);
                }

                if (!Png_TrySubByteRepresentable(imgIn, iRequested, out sReason))
                {   /* At least one sample cannot be written exactly. */
                    return(false);
                }
            }

            /* Every test passed, so the request stands. */
            iBitDepthOut = iRequested;

            /* A depth that is legal for the color type and either matches   */
            /* the buffer, widens it losslessly, or narrows it exactly.      */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_TrySubByteRepresentable:                                       */
        /*                                                                    */
        /* Whether every sample in an 8-bit buffer can be written at a        */
        /* narrower depth without loss.                                       */
        /*                                                                    */
        /* A sample survives if it is an exact multiple of the depth's        */
        /* replication step -- 0x11 at depth 4, 0x55 at depth 2, 0xFF at      */
        /* depth 1 -- because that is what decoding the narrow value back     */
        /* produces. Anything else would have to be rounded, and rounding is  */
        /* the caller's decision to make.                                     */
        /*                                                                    */
        /* THE REASON NAMES THE FIRST OFFENDING SAMPLE AND WHAT WOULD HAVE    */
        /* BEEN ACCEPTABLE, because "not representable" on its own sends the  */
        /* reader looking for a bug in their image rather than at a value     */
        /* they can correct.                                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn      : An 8-bit buffer.                                  */
        /*     iBitDepth  : 1, 2 or 4.                                        */
        /*     sReason    : Receives "" or which sample cannot be written.    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when every sample is exactly representable.  */
        /*--------------------------------------------------------------------*/

        private static bool Png_TrySubByteRepresentable(IMG_clsBuffer imgIn, int iBitDepth,
                                                        out string sReason)
        {
            int iScale;
            int iSample;
            int i;

            /* No reason yet, and the step every sample must be a multiple of. */
            sReason = "";
            iScale = (int)PNG_arrDepthScale[iBitDepth];

            /* The picture's own samples, by its geometry -- never the array's   */
            /* length, which a caller reusing one larger buffer may exceed.      */
            /* The count is taken on every pass of the loop.                     */
            for (i = 0; i < IMG_clsBuffer.IMG_SampleCount(imgIn); i++)
            {   /* Every sample, stopping at the first that will not fit. */
                iSample = (int)imgIn.IMG_arrSamples8[i];

                if ((iSample % iScale) != 0)
                {   /* Not a multiple of the replication step, so writing it   */
                    /* at this depth would round it.                           */
                    sReason = "PNG encode: sample " + i.ToString() + " is " +
                              iSample.ToString() + ", which cannot be written at depth " +
                              iBitDepth.ToString() + " without rounding; values there must be " +
                              "multiples of " + iScale.ToString() +
                              ". Quantise the image first if that loss is intended";
                    return(false);
                }
            }

            /* Every sample lands exactly on one of the depth's levels. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryResolvePaletteDepth:                                        */
        /*                                                                    */
        /* Works out how many bits an index needs, for a palettised file.     */
        /*                                                                    */
        /* THE SIBLING OF Png_TryResolveBitDepth AND DELIBERATELY NOT PART OF */
        /* IT, because the question is a different one. That function asks    */
        /* whether the SAMPLE VALUES survive a narrower depth; this one asks  */
        /* only whether the depth can COUNT far enough, and the sample values */
        /* have nothing to do with it -- an index of 5 is the number five at  */
        /* every depth that can hold it, where a grey level of 5 means a      */
        /* different brightness at every depth. Folding the two together      */
        /* would mean a function whose meaning changed halfway down.          */
        /*                                                                    */
        /* AN UNREQUESTED DEPTH IS CHOSEN AUTOMATICALLY, as the smallest that */
        /* can name every entry: 2 colors fit depth 1, 4 fit 2, 16 fit 4 and  */
        /* 256 fit 8. That is a decision rather than an accident. The         */
        /* alternative -- always write 8 -- is simpler to describe and is     */
        /* what a caller gets who asks for it explicitly, but it spends eight */
        /* bits on each index of a two-color image where one would do -- a    */
        /* row up to eight times longer before compression, though for a row  */
        /* only a few pixels wide each depth rounds up to the same byte.      */
        /* Since the palette is exact, the narrow depth is exactly as         */
        /* lossless as the wide one: the depths differ in the stream's size   */
        /* and in the packing work, never in the pixels.                      */
        /*                                                                    */
        /* AN EXPLICIT REQUEST IS HONOURED WHEN IT FITS, including a request  */
        /* WIDER than necessary -- writing a four-color image at depth 8 is   */
        /* wasteful but not wrong, and refusing it would be this function     */
        /* overruling a caller who may have a reader in mind that dislikes    */
        /* sub-byte indices. Only a depth too narrow to number the entries is */
        /* refused, and the reason names both figures.                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     optIn         : Resolved options, never null.                  */
        /*     iEntryCount   : How many distinct colors the palette holds,    */
        /*                     from Png_TryBuildPalette. At least 1.          */
        /*     iBitDepthOut  : Receives the depth to write.                   */
        /*     sReason       : Receives "" or why the request was refused.    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when a depth was resolved.                */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryResolvePaletteDepth(PNGOPT_clsEncodeOptions optIn, int iEntryCount,
                                                       out int iBitDepthOut, out string sReason)
        {
            int iNatural;
            int iRequested;

            /* Nothing resolved and no reason, until the tests below say so. */
            iBitDepthOut = 0;
            sReason      = "";

            /* The smallest depth that can number every entry. Written as a    */
            /* ladder rather than as a logarithm because there are only four   */
            /* answers and the boundaries are the interesting part.            */
            if (iEntryCount <= 2)
            {   /* One bit names two colors. */
                iNatural = 1;
            }
            else if (iEntryCount <= 4)
            {   /* Two bits name four. */
                iNatural = 2;
            }
            else if (iEntryCount <= 16)
            {   /* Four bits name sixteen. */
                iNatural = 4;
            }
            else
            {   /* Eight bits name 256, and Png_TryBuildPalette has already   */
                /* refused anything that needs more.                          */
                iNatural = 8;
            }

            /* What the caller asked for, if anything. */
            iRequested = optIn.PNGOPT_iBitDepth;

            if (iRequested == 0)
            {   /* The sentinel: no depth was asked for, so choose one. */
                iBitDepthOut = iNatural;
                return(true);
            }

            if (iRequested != 1 && iRequested != 2 && iRequested != 4 &&
                iRequested != 8 && iRequested != 16)
            {   /* Not a depth the format has at all. Checked separately from   */
                /* the palette rule below so the reason says which of the two   */
                /* things is wrong.                                             */
                sReason = "PNG encode: a bit depth of " + iRequested.ToString() +
                          " is not 1, 2, 4, 8 or 16";
                return(false);
            }

            if (!Png_IsDepthValidForColorType(iRequested, PNG_COLOR_PALETTE))
            {   /* Depth 16 is the only case that reaches here: the format's   */
                /* table permits palette indices only at depths 1, 2, 4 and    */
                /* 8.  The same table the decoder validates IHDR against,      */
                /* reused rather than restated.                                */
                sReason = "PNG encode: bit depth " + iRequested.ToString() +
                          " is not allowed with color type " + PNG_COLOR_PALETTE.ToString();
                return(false);
            }

            if ((1 << iRequested) < iEntryCount)
            {   /* Too narrow to number the colors this image actually has.    */
                /* The reason names the count and the depth that would work,   */
                /* because "too narrow" alone leaves the caller guessing at    */
                /* which of the two numbers to change.                         */
                sReason = "PNG encode: depth " + iRequested.ToString() + " can name " +
                          (1 << iRequested).ToString() + " palette entries but the image needs " +
                          iEntryCount.ToString() + "; depth " + iNatural.ToString() +
                          " is the narrowest that fits";
                return(false);
            }

            /* Every test passed, so the request stands. */
            iBitDepthOut = iRequested;

            /* A depth wide enough to number every entry. */
            return(true);
        }

        /*-------------------------------------------------------------------------*/
        /* Png_TryBuildPalette:                                                    */
        /*                                                                         */
        /* Collects the distinct colors of an image into a palette and             */
        /* produces the per-pixel index array that names them.                     */
        /*                                                                         */
        /* The inverse of Png_BuildPaletteRgba, and it produces the same           */
        /* four-bytes-per-entry table that function does, so the two ends of       */
        /* the round trip speak one layout.                                        */
        /*                                                                         */
        /* THE PALETTE IS EXACT AND IS NEVER QUANTISED. An image with more         */
        /* colors than 256 is REFUSED, exactly as BMP_clsCodec refuses one with    */
        /* more colors than its depth can hold. Choosing which colors to           */
        /* throw away, and whether to dither, is real work with real choices       */
        /* in it; it belongs with GIF, which needs it and whose                    */
        /* GIFOPT_iPaletteSize and GIFOPT_bDither exist to control it. A           */
        /* silent undithered reduction here would be the worst available           */
        /* answer.                                                                 */
        /*                                                                         */
        /* Colors are numbered in the order they are first ENCOUNTERED,            */
        /* scanning top-left to bottom-right. That is arbitrary but it is          */
        /* deterministic, which is what matters: the same image always             */
        /* produces the same palette and therefore the same file. It is also       */
        /* what BMP_clsCodec does, so this library's two exact-palette encoders    */
        /* number their entries the same way.                                      */
        /*                                                                         */
        /* THE KEY PACKS ALL FOUR CHANNELS even when the image has three, and      */
        /* that is what makes two colors differing only in alpha two entries       */
        /* rather than one. Getting it wrong would merge them and silently         */
        /* drop the transparency of whichever arrived second.                      */
        /*                                                                         */
        /* THE INDICES GO INTO THE CALLER's ARRAY, one byte a pixel, so nothing    */
        /* sized by the image is allocated here; only the fixed-size table and     */
        /* the table of colors seen are made.                                      */
        /*                                                                         */
        /* Arguments:                                                              */
        /*     imgIn           : Source image, 8-bit, exactly 3 or 4 channels;     */
        /*                       Png_TryResolveColorType guarantees both.          */
        /*     arrPaletteOut   : Receives 4 bytes per entry as R, G, B, A.         */
        /*     iEntryCountOut  : Receives the number of distinct colors.           */
        /*     arrIndices      : The caller's index array, one byte a pixel, the   */
        /*                       pixel count or more; a null or shorter one is     */
        /*                       refused.                                          */
        /*                       Its bytes are not to be used after a refusal.     */
        /*     sReason         : Receives "" or why the image was refused.         */
        /*                                                                         */
        /* Returns:                                                                */
        /*     bool            : true when the image fits a 256-entry palette.     */
        /*-------------------------------------------------------------------------*/

        private static bool Png_TryBuildPalette(IMG_clsBuffer imgIn, out byte[] arrPaletteOut,
                                                out int iEntryCountOut, byte[] arrIndices,
                                                out string sReason)
        {
            Dictionary<uint, int> dictSeen;
            byte[] arrPalette;
            int iChannels;
            int iPixels;
            int iCount;
            int iIndex;
            int iSrc;
            int iAlpha;
            uint uKey;
            int i;

            /* Fail closed: no table comes back unless every pixel fits. */
            arrPaletteOut  = null;
            iEntryCountOut = 0;
            sReason        = "";

            /* The caller's index array, one byte a pixel, tested before any   */
            /* work: the encoder's Work form has already tested it, so this    */
            /* is a guard for the one caller.                                  */
            iChannels = imgIn.IMG_iChannels;
            iPixels   = imgIn.IMG_iWidth * imgIn.IMG_iHeight;

            if (arrIndices == null || arrIndices.Length < iPixels)
            {   /* No index array, or one shorter than the image: refused. */
                sReason = "PNG encode: the index buffer must hold at least " + iPixels.ToString() + " bytes";
                return(false);
            }

            /* A palette of the largest size, filled as colors are met, and   */
            /* the table of colors seen, which the refusal below keeps to     */
            /* that size: both small.                                         */
            arrPalette = new byte[PNG_PALETTE_MAX_ENTRIES * PNG_RGBA_ENTRY_BYTES];
            dictSeen   = new Dictionary<uint, int>();
            iCount     = 0;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, in reading order. */
                iSrc = i * iChannels;

                if (iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
                {   /* The buffer carries its own alpha. */
                    iAlpha = (int)imgIn.IMG_arrSamples8[iSrc + 3];
                }
                else
                {   /* Three channels, so every pixel is fully opaque. */
                    iAlpha = IMG_clsBuffer.IMG_OPAQUE_8;
                }

                /* Pack the four channels into one unsigned key. Unsigned   */
                /* rather than int because the red byte occupies the top    */
                /* eight bits and a signed key would go negative for any    */
                /* red above 127 -- which works, but reads as a bug every   */
                /* time someone looks at it.                                */
                uKey = (((uint)imgIn.IMG_arrSamples8[iSrc]) << 24) |
                       (((uint)imgIn.IMG_arrSamples8[iSrc + 1]) << 16) |
                       (((uint)imgIn.IMG_arrSamples8[iSrc + 2]) << 8) |
                        ((uint)iAlpha);

                if (!dictSeen.TryGetValue(uKey, out iIndex))
                {   /* A color not seen before; give it the next slot. */
                    if (iCount >= PNG_PALETTE_MAX_ENTRIES)
                    {   /* Out of palette entries. Refuse rather than reduce.     */
                        /* A quantiser does exist, in GIF_clsCodec, and it is     */
                        /* deliberately not reached from here because a caller    */
                        /* asking for color type 3 asked for a PALETTE, not for   */
                        /* an approximation of their image, and PNG carries no    */
                        /* option to request one. A caller who wants a lossy      */
                        /* reduction asks GIF for one; a caller who wants this    */
                        /* image losslessly leaves PNGOPT_iColorType at 0 and     */
                        /* gets the source's own type -- truecolor for an RGB     */
                        /* image, grayscale for a gray one.                       */
                        sReason = "PNG encode: the image has more than " +
                                  PNG_PALETTE_MAX_ENTRIES.ToString() +
                                  " distinct colors, which a palette cannot hold; this " +
                                  "encoder takes an EXACT palette and never quantises";
                        return(false);
                    }

                    /* The next slot, remembered for the color's later pixels. */
                    iIndex = iCount;
                    dictSeen.Add(uKey, iIndex);

                    /* The new entry, alpha included. */
                    arrPalette[(iIndex * PNG_RGBA_ENTRY_BYTES)]     = imgIn.IMG_arrSamples8[iSrc];
                    arrPalette[(iIndex * PNG_RGBA_ENTRY_BYTES) + 1] = imgIn.IMG_arrSamples8[iSrc + 1];
                    arrPalette[(iIndex * PNG_RGBA_ENTRY_BYTES) + 2] = imgIn.IMG_arrSamples8[iSrc + 2];
                    arrPalette[(iIndex * PNG_RGBA_ENTRY_BYTES) + 3] = (byte)iAlpha;

                    /* One more entry used. */
                    iCount = iCount + 1;
                }

                /* Found or just added, and at most 255, as a byte holds. */
                arrIndices[i] = (byte)iIndex;
            }

            /* Handed back only now that every pixel fitted; the indices are   */
            /* already in the caller's array.                                  */
            arrPaletteOut  = arrPalette;
            iEntryCountOut = iCount;

            /* Every pixel now has an index, and every index a color. A         */
            /* validated buffer has at least one pixel, so iCount is at least   */
            /* one and the depth ladder above always has something to size.     */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_MakeIndexImage:                                                */
        /*                                                                    */
        /* Wraps a per-pixel palette index array in a one-channel 8-bit       */
        /* IMG_clsBuffer so the ordinary filter and packing stages can write  */
        /* it without knowing it is a palette.                                */
        /*                                                                    */
        /* WHY A BUFFER RATHER THAN A SPECIAL PATH. The packing and filtering */
        /* a palettised scanline needs is EXACTLY what a one-channel image    */
        /* needs at the same depth -- one sample per pixel, packed most       */
        /* significant first, filtered with a step of one byte below depth 8. */
        /* Handing the filter stage (Png_TryBuildFilteredStreamInto, or       */
        /* the same for each Adam7 pass) a buffer whose                       */
        /* samples happen to be indices reuses all of it, and keeps           */
        /* interlaced palettised output working for free: the Adam7 gather    */
        /* sees an ordinary one-channel image.                                */
        /*                                                                    */
        /* THE ONE THING THAT IS NOT ORDINARY is that these samples must NOT  */
        /* be scaled when they are packed sub-byte, which is why the scale    */
        /* travels as an argument and is chosen by Png_PackScaleFor from the  */
        /* color type rather than from the depth alone.                       */
        /*                                                                    */
        /* THE RECORD IS LAID OVER THE INDICES THEMSELVES, never a copy: its  */
        /* samples are the index array, so only the small record is made.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iWidth      : Image width in pixels.                           */
        /*     iHeight     : Image height in pixels.                          */
        /*     arrIndices  : One index per pixel, row major.                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     IMG_clsBuffer : the index image over arrIndices.               */
        /*--------------------------------------------------------------------*/

        private static IMG_clsBuffer Png_MakeIndexImage(int iWidth, int iHeight, byte[] arrIndices)
        {
            IMG_clsBuffer imgNew;

            /* One gray 8-bit sample a pixel -- the index -- over the array. */
            imgNew                    = new IMG_clsBuffer();
            imgNew.IMG_iWidth         = iWidth;
            imgNew.IMG_iHeight        = iHeight;
            imgNew.IMG_iChannels      = IMG_clsBuffer.IMG_CHANNELS_GRAY;
            imgNew.IMG_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
            imgNew.IMG_arrSamples8    = arrIndices;

            /* A buffer the ordinary filter stage can write. */
            return(imgNew);
        }

        /*--------------------------------------------------------------------*/
        /* Png_BuildPlteData:                                                 */
        /*                                                                    */
        /* The body of a PLTE chunk: three bytes per entry, red then green    */
        /* then blue.                                                         */
        /*                                                                    */
        /* Alpha is dropped here on purpose rather than lost -- PLTE has no   */
        /* room for it and Png_BuildPaletteTrnsData writes it into the tRNS   */
        /* chunk instead. That split is the format's, not this library's.     */
        /*                                                                    */
        /* Not a Try function because no input can be refused: the entry      */
        /* count came from Png_TryBuildPalette, which caps it at 256, so its  */
        /* array is a small object whose out-of-memory is the runtime's.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrPaletteRgba  : Four bytes per entry, from                   */
        /*                       Png_TryBuildPalette.                         */
        /*     iEntryCount     : How many entries to write.                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]          : Exactly three bytes per entry.               */
        /*--------------------------------------------------------------------*/

        private static byte[] Png_BuildPlteData(byte[] arrPaletteRgba, int iEntryCount)
        {
            byte[] arrPlte;
            int i;

            /* Sized to the entries in use, not the working table's 256. */
            arrPlte = new byte[iEntryCount * PNG_PALETTE_ENTRY_BYTES];

            for (i = 0; i < iEntryCount; i++)
            {   /* Four bytes in, three bytes out. */
                arrPlte[(i * PNG_PALETTE_ENTRY_BYTES)]     =
                    arrPaletteRgba[(i * PNG_RGBA_ENTRY_BYTES)];
                arrPlte[(i * PNG_PALETTE_ENTRY_BYTES) + 1] =
                    arrPaletteRgba[(i * PNG_RGBA_ENTRY_BYTES) + 1];
                arrPlte[(i * PNG_PALETTE_ENTRY_BYTES) + 2] =
                    arrPaletteRgba[(i * PNG_RGBA_ENTRY_BYTES) + 2];
            }

            /* The chunk body, ready for Png_WriteChunkInto. */
            return(arrPlte);
        }

        /*--------------------------------------------------------------------*/
        /* Png_BuildPaletteTrnsData:                                          */
        /*                                                                    */
        /* The body of a tRNS chunk for a palettised image: one alpha byte    */
        /* per entry, with trailing opaque entries omitted.                   */
        /*                                                                    */
        /* TRAILING OPAQUE ENTRIES ARE IMPLIED, so writing them is waste. The */
        /* format says every entry the chunk does not reach is fully opaque,  */
        /* which is the rule Png_BuildPaletteRgba relies on when decoding, so */
        /* an image whose first three entries are transparent and whose       */
        /* remaining two hundred are not needs three bytes rather than two    */
        /* hundred and three.                                                 */
        /*                                                                    */
        /* THE TRIM STOPS AT ONE ENTRY AND NEVER AT ZERO, which is the one    */
        /* thing here that is not obvious. A fully opaque palette would trim  */
        /* away to nothing, and an empty tRNS is a chunk that says nothing    */
        /* while still announcing that the image has transparency -- legal by */
        /* the length rule, pointless, and the sort of thing a strict reader  */
        /* elsewhere may well reject. One byte of 255 says the same thing     */
        /* unambiguously. That case is not hypothetical: it is exactly what   */
        /* an RGBA buffer with no actual transparency produces, and the       */
        /* chunk is written for it because the OUTPUT SHAPE FOLLOWS THE INPUT */
        /* SHAPE -- see the tRNS decision in PNG_TryEncodeIntoWork.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrPaletteRgba  : Four bytes per entry, from                   */
        /*                       Png_TryBuildPalette.                         */
        /*     iEntryCount     : How many entries the palette holds.          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]          : One alpha per entry up to the last           */
        /*                       non-opaque one; at least one byte long.      */
        /*--------------------------------------------------------------------*/

        private static byte[] Png_BuildPaletteTrnsData(byte[] arrPaletteRgba, int iEntryCount)
        {
            byte[] arrTrns;
            int iKeep;
            int i;

            /* The trim below works down from every entry. */
            iKeep = iEntryCount;

            while (iKeep > 1 &&
                   arrPaletteRgba[((iKeep - 1) * PNG_RGBA_ENTRY_BYTES) + 3] ==
                       (byte)IMG_clsBuffer.IMG_OPAQUE_8)
            {   /* This entry is opaque and is the last one, so the decoder   */
                /* will assume opacity for it anyway.                         */
                iKeep = iKeep - 1;
            }

            /* Exactly as long as the trim left it. */
            arrTrns = new byte[iKeep];

            for (i = 0; i < iKeep; i++)
            {   /* One alpha per entry the chunk still reaches. */
                arrTrns[i] = arrPaletteRgba[(i * PNG_RGBA_ENTRY_BYTES) + 3];
            }

            /* The chunk body, ready for Png_WriteChunkInto. */
            return(arrTrns);
        }

        /*--------------------------------------------------------------------*/
        /* Png_ColorTypeForChannels:                                          */
        /*                                                                    */
        /* The color type that stores a given channel count without loss.     */
        /* The inverse of PNG_SamplesForColorType for the four non-palettised */
        /* types, and written separately rather than by searching that one,   */
        /* because a reader following the encoder should not have to run a    */
        /* table backwards in their head.                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iChannels  : 1, 2, 3 or 4.                                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int        : PNG_COLOR_GRAY, _GRAY_ALPHA, _RGB or _RGBA.       */
        /*--------------------------------------------------------------------*/

        private static int Png_ColorTypeForChannels(int iChannels)
        {
            if (iChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA)
            {   /* Grey and alpha. */
                return(PNG_COLOR_GRAY_ALPHA);
            }

            if (iChannels == IMG_clsBuffer.IMG_CHANNELS_RGB)
            {   /* Red, green, blue. */
                return(PNG_COLOR_RGB);
            }

            if (iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
            {   /* Red, green, blue, alpha. */
                return(PNG_COLOR_RGBA);
            }

            /* One channel: a grey level. IMG_TryValidate has already refused   */
            /* any count outside 1 to 4, so this is the only case left.         */
            return(PNG_COLOR_GRAY);
        }

        /*--------------------------------------------------------------------*/
        /* Png_BuildIhdrData:                                                 */
        /*                                                                    */
        /* The thirteen bytes of an IHDR chunk's payload.                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iWidth      : Image width in pixels.                           */
        /*     iHeight     : Image height in pixels.                          */
        /*     iBitDepth   : Bits per sample.                                 */
        /*     iColorType  : PNG color type.                                  */
        /*     iInterlace  : PNG_INTERLACE_NONE or PNG_INTERLACE_ADAM7.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]      : Exactly thirteen bytes, big-endian throughout.   */
        /*--------------------------------------------------------------------*/

        private static byte[] Png_BuildIhdrData(int iWidth, int iHeight, int iBitDepth,
                                                int iColorType, int iInterlace)
        {
            BYTEW_clsWriter bwIhdr;

            /* A writer sized to IHDR's thirteen bytes. */
            bwIhdr = new BYTEW_clsWriter(PNG_IHDR_DATA_SIZE);

            /* In the specification's order: the two sizes, the depth, the    */
            /* color type, compression method 0 and filter method 0, each     */
            /* the only one defined, then the interlace the caller decided.   */
            bwIhdr.BYTEW_WriteU32BE((uint)iWidth);
            bwIhdr.BYTEW_WriteU32BE((uint)iHeight);
            bwIhdr.BYTEW_WriteU8(iBitDepth);
            bwIhdr.BYTEW_WriteU8(iColorType);
            bwIhdr.BYTEW_WriteU8(0);
            bwIhdr.BYTEW_WriteU8(0);
            bwIhdr.BYTEW_WriteU8(iInterlace);

            /* IHDR's fixed-length payload. */
            return(bwIhdr.BYTEW_ToArray());
        }

        /*--------------------------------------------------------------------*/
        /* Png_FilteredStreamSizes:                                           */
        /*                                                                    */
        /* The sizes Png_TryBuildFilteredStreamInto's buffers must have, for  */
        /* an image written at a depth: one packed scanline's bytes, and the  */
        /* whole filtered stream's, a filter byte and a packed row per        */
        /* scanline.  Worked in a long, since a wide image at 16 bits per     */
        /* sample multiplies past int; the caller decides what fits.          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : the image to be written.                       */
        /*     iBitDepth     : the depth it is written at, 1 to 16.           */
        /*     iRowBytes     : receives one packed row's bytes (the size of   */
        /*                     the row and previous-row buffers; the attempt  */
        /*                     buffer is PNG_FILTER_COUNT of them).           */
        /*     lStreamBytes  : receives the whole stream's bytes.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the two sizes come back through the out arguments.      */
        /*--------------------------------------------------------------------*/

        private static void Png_FilteredStreamSizes(IMG_clsBuffer imgIn, int iBitDepth,
                                                    out int iRowBytes, out long lStreamBytes)
        {
            long lRow;

            /* A row's bits rounded up to whole bytes, as PNG packs them. */
            lRow = (((long)imgIn.IMG_iWidth * (long)imgIn.IMG_iChannels * (long)iBitDepth) + 7L) / 8L;

            /* The row as an int (the stream's own check bounds it), and the   */
            /* stream: each scanline's filter byte and its row.                */
            iRowBytes    = (int)lRow;
            lStreamBytes = (lRow + 1L) * (long)imgIn.IMG_iHeight;
        }

        /*--------------------------------------------------------------------*/
        /* Png_TryBuildFilteredStreamInto:                                    */
        /*                                                                    */
        /* Turns an image -- 8-bit or 16-bit samples, packed to whichever     */
        /* depth from 1 to 16 is being written -- into the filter-byte-plus-  */
        /* residuals stream a PNG's zlib payload carries, choosing a filter   */
        /* per scanline.                                                      */
        /*                                                                    */
        /* Transcoded from lodepng.cpp (lvandeve/lodepng, version 20260119,   */
        /* commit ed6fe582), the LFS_MINSUM branch of its filter function     */
        /* together with filterScanline.                                      */
        /*                                                                    */
        /* THE FILTER CHOICE IS FREE AND THAT IS WHY IT NEEDS A HEURISTIC.    */
        /* Any of the five produces a valid file and no decoder cares which;  */
        /* the choice only affects how well the row then deflates. lodepng's  */
        /* default strategy, and the conventional one, is to filter the row   */
        /* five ways and keep whichever gives the smallest approximate total  */
        /* absolute deviation, on the reasoning that the flattest byte        */
        /* distribution compresses best. It is a heuristic, not an optimum -- */
        /* the only way to know which filter actually deflates smallest is to */
        /* deflate five times -- and it is not worth improving here, because  */
        /* what matters is that the file is CORRECT and small enough, not     */
        /* that it is minimal.  lodepng can override MINSUM for palette or    */
        /* sub-byte images with filter_palette_zero; this function does not   */
        /* apply that override.                                               */
        /*                                                                    */
        /* THE COST FUNCTION TREATS FILTER 0 DIFFERENTLY, faithfully to the   */
        /* source, and the asymmetry is deliberate there. For the four        */
        /* differencing filters a residual byte is a SIGNED value, so 250     */
        /* means -6 and is cheap; for filter None the byte is the sample      */
        /* itself and 250 means 250. lodepng's own comment notes the effect:  */
        /* filter None is almost never chosen, and that is justified.         */
        /*                                                                    */
        /* THE PREDICTION COMES FROM THE SOURCE ROW ABOVE, not from a         */
        /* reconstruction, which is correct and is the mirror of the          */
        /* decoder's rule rather than a contradiction of it: on this side the */
        /* source IS what the decoder will reconstruct. Row 0 predicts from a */
        /* zero-filled row, which makes the five filters degenerate into      */
        /* exactly the no-previous-row variants lodepng writes out by hand -- */
        /* Up becomes None, Paeth becomes Sub, Average halves only the left   */
        /* neighbour -- so those variants are not needed here for the same    */
        /* reason the decoder does not need stb's first_row_filter table.     */
        /*                                                                    */
        /* A PACKING STAGE SITS IN FRONT OF THE FILTER LOOP, and it is why    */
        /* the wider output shapes cost almost nothing. Reading the sample    */
        /* array directly works only while one sample is one byte. Every      */
        /* other depth needs the row turned into its ON-THE-WIRE bytes first  */
        /* -- two per sample at 16, several samples per byte below 8 -- and   */
        /* the filters then work on those bytes knowing nothing about the     */
        /* depth, exactly as the decoder's unfilter does. Pack, then filter;  */
        /* never the reverse.                                                 */
        /*                                                                    */
        /* IT ALLOCATES NOTHING: the stream goes into the caller's array, and */
        /* the scratch rows are the caller's too, their sizes given by        */
        /* Png_FilteredStreamSizes.  A caller that encodes image after image  */
        /* makes them once.  A buffer too small for the image is refused,     */
        /* nothing written past it.                                           */
        /*                                                                    */
        /* IT IS ALSO WHAT AN ADAM7 PASS GOES THROUGH, unchanged, which is    */
        /* the whole of why interlaced output costs so little. A pass is a    */
        /* complete little image on its own geometry, filtered and padded     */
        /* entirely independently of its neighbours, so                       */
        /* Png_TryBuildInterlacedStream gathers each one into the caller's    */
        /* pass buffer and comes here, writing after the passes before it.    */
        /* The                                                                */
        /* mirror of the decoder, which sends every pass through the one      */
        /* Png_TryUnfilterImage.                                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn       : An image whose channel count already matches the */
        /*                   color type being written -- for a palettised     */
        /*                   file that means the ONE-CHANNEL index image, not */
        /*                   the caller's pixels.                             */
        /*     iBitDepth   : The depth to write, already resolved and already */
        /*                   checked to be reachable from the buffer without  */
        /*                   loss.                                            */
        /*     iColorType  : The color type being written. Needed only to     */
        /*                   decide whether sub-byte samples are scaled; see  */
        /*                   Png_PackScaleFor.                                */
        /*     arrOut      : The caller's array for the stream.  A null array */
        /*                   is not tested, here or for the scratch below:    */
        /*                   its Length throws NullReferenceException.        */
        /*     iOutOffset  : Where in arrOut the stream starts; the stream's  */
        /*                   whole size (Png_FilteredStreamSizes) must fit    */
        /*                   from there.                                      */
        /*     arrRow      : Scratch for the row being packed, at least one   */
        /*                   packed row long.                                 */
        /*     arrPrev     : Scratch for the row above, the same size; its    */
        /*                   contents on entry do not matter.                 */
        /*     arrAttempt  : Scratch for the five filtered attempts, at least */
        /*                   PNG_FILTER_COUNT packed rows long.               */
        /*     sReason     : Receives "" on success, or which buffer is too   */
        /*                   small.                                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when arrOut holds the whole filtered        */
        /*                   stream from iOutOffset; false, nothing written,  */
        /*                   when a buffer is too small.                      */
        /*--------------------------------------------------------------------*/

        private static bool Png_TryBuildFilteredStreamInto(IMG_clsBuffer imgIn, int iBitDepth,
                                                           int iColorType, byte[] arrOut, int iOutOffset,
                                                           byte[] arrRow, byte[] arrPrev, byte[] arrAttempt,
                                                           out string sReason)
        {
            long lCost;
            long lSmallest;
            long lStreamBytes;
            int iSamplesPerRow;
            int iPackedRowBytes;
            int iByteWidth;
            int iSampleScale;
            int iBestType;
            int iType;
            int iPos;
            int j;

            /* Clear until a buffer is found too small. */
            sReason = "";

            /* The row's shape at this depth, and the two per-depth facts. */
            Png_FilteredStreamSizes(imgIn, iBitDepth, out iPackedRowBytes, out lStreamBytes);
            iSamplesPerRow = imgIn.IMG_iWidth * imgIn.IMG_iChannels;
            iByteWidth     = Png_FilterStepFor(iBitDepth, imgIn.IMG_iChannels);
            iSampleScale   = Png_PackScaleFor(iBitDepth, iColorType);

            /* Every buffer checked before a byte is written, so a refusal   */
            /* leaves the caller's arrays as they were.                      */
            if (iOutOffset < 0 || (long)iOutOffset + lStreamBytes > (long)arrOut.Length)
            {   /* The stream would run past the end of the caller's array. */
                sReason = "the filtered stream needs " + lStreamBytes.ToString() + " bytes from offset " +
                          iOutOffset.ToString() + " of a " + arrOut.Length.ToString() + "-byte array";
                return(false);
            }

            if (arrRow.Length < iPackedRowBytes || arrPrev.Length < iPackedRowBytes)
            {   /* A row's scratch is shorter than one packed row. */
                sReason = "a row buffer is shorter than the " + iPackedRowBytes.ToString() + "-byte packed row";
                return(false);
            }

            if ((long)arrAttempt.Length < (long)iPackedRowBytes * PNG_FILTER_COUNT)
            {   /* The attempts' scratch cannot hold the five filtered rows. */
                sReason = "the attempt buffer is shorter than " + PNG_FILTER_COUNT.ToString() +
                          " packed rows of " + iPackedRowBytes.ToString() + " bytes";
                return(false);
            }

            /* The previous row starts zero-filled, which stands in for "no   */
            /* row above" and makes row 0 correct with no special case --     */
            /* the same trick the decoder uses, and the reason lodepng's      */
            /* no-previous-row filter variants are not needed here.  It is    */
            /* cleared here because the caller's buffer may hold the last     */
            /* image's row.                                                   */
            Array.Clear(arrPrev, 0, iPackedRowBytes);

            /* The stream is written from the caller's offset onward. */
            iPos = iOutOffset;

            /* Definite for the compiler; each row's first attempt seeds them. */
            iBestType = PNG_FILTER_NONE;
            lSmallest = 0L;

            for (j = 0; j < imgIn.IMG_iHeight; j++)
            {   /* One scanline per iteration: pack it, then filter it five   */
                /* ways and keep the cheapest.                                */
                Png_PackScanline(imgIn, j, iBitDepth, iSamplesPerRow, iSampleScale, arrRow);

                for (iType = PNG_FILTER_NONE; iType <= PNG_FILTER_PAETH; iType++)
                {   /* Filter the packed row every way. */
                    Png_FilterScanlineInto(arrRow, 0, arrPrev, iPackedRowBytes, iByteWidth,
                                           iType, arrAttempt, iType * iPackedRowBytes);

                    /* The cost belongs to this attempt's packed row only. */
                    lCost = Png_ScanlineCost(arrAttempt, iType * iPackedRowBytes,
                                             iPackedRowBytes, iType);

                    if (iType == PNG_FILTER_NONE || lCost < lSmallest)
                    {   /* The first attempt always seeds the comparison;       */
                        /* after that only a strict improvement wins, so ties   */
                        /* go to the earlier filter and the choice is stable.   */
                        iBestType = iType;
                        lSmallest = lCost;
                    }
                }

                /* The winner's filter byte, then its residuals, and the   */
                /* place for the next scanline past them.                  */
                arrOut[iPos] = (byte)iBestType;
                Array.Copy(arrAttempt, iBestType * iPackedRowBytes, arrOut, iPos + 1, iPackedRowBytes);
                iPos = iPos + 1 + iPackedRowBytes;

                /* The next row predicts from THIS row's PACKED bytes, which   */
                /* is what the decoder will have reconstructed by then.        */
                Array.Copy(arrRow, 0, arrPrev, 0, iPackedRowBytes);
            }

            /* Filter bytes and residuals, ready for the compressor. */
            return(true);
        }

        /*------------------------------------------------------------------------*/
        /* Png_TryBuildInterlacedStream:                                          */
        /*                                                                        */
        /* Builds the filtered stream of an Adam7 image: the seven passes in      */
        /* order, each gathered into a dense little image and filtered on its     */
        /* own geometry.                                                          */
        /*                                                                        */
        /* THE MIRROR OF Png_TryDeinterlace, AND IT REUSES THE SAME FOUR          */
        /* TABLES. Pass p carries the pixels at                                   */
        /*                                                                        */
        /*     x = PNG_arrAdam7Xorig[p] + (i * PNG_arrAdam7Xspacing[p])           */
        /*     y = PNG_arrAdam7Yorig[p] + (j * PNG_arrAdam7Yspacing[p])           */
        /*                                                                        */
        /* and is stored as though it were a complete image of its own -- its     */
        /* own width, its own row padding, its own filter byte per row. That      */
        /* is why the whole of the encoding work here is a gather and a loop:     */
        /* Png_TryBuildFilteredStreamInto already does everything one pass needs. */
        /*                                                                        */
        /* AN EMPTY PASS IS SKIPPED ENTIRELY -- no rows and NOT EVEN A FILTER     */
        /* BYTE. This is the single rule the format punishes hardest, and it      */
        /* is the same rule the decoder turns on: a one-pixel-wide image has      */
        /* at least three empty passes, and emitting so much as one byte for      */
        /* a pass that should not exist puts every later pass out of step for the */
        /* reader. Writing nothing here and consuming nothing there is what       */
        /* makes the two agree.                                                   */
        /*                                                                        */
        /* THE STREAM CAN BE LARGER THAN THE FLAT ONE, which is worth expecting   */
        /* rather than discovering: every pass pays its own row padding and       */
        /* its own filter byte, so a 9x9 image writes 19 filter bytes, one per    */
        /* pass row, where the flat form writes 9, plus any per-pass padding.     */
        /* Interlacing buys progressive display, not size.                        */
        /*                                                                        */
        /* Arguments:                                                             */
        /*     imgIn       : The image to write -- for a palettised file the      */
        /*                   one-channel index image, exactly as the flat         */
        /*                   path receives.                                       */
        /*     iBitDepth   : The depth to write.                                  */
        /*     iColorType  : The color type being written.                        */
        /*     arrOut      : The caller's stream buffer, the seven passes'        */
        /*                   filtered bytes written end to end from its start;    */
        /*                   a shorter one is refused.                            */
        /*     arrPass8    : The caller's pass buffer at 8 bits, the largest      */
        /*                   pass's samples or more; null at 16.                  */
        /*     arrPass16   : The same at 16 bits; null at 8.                      */
        /*     arrRow      : The caller's packed-row scratch.                     */
        /*     arrPrev     : The caller's previous-row scratch.                   */
        /*     arrAttempt  : The caller's PNG_FILTER_COUNT-row scratch.           */
        /*     iLength     : Receives the stream's length, 0 on failure.          */
        /*     sReason     : Receives "" or which pass could not be built.        */
        /*                                                                        */
        /* Returns:                                                               */
        /*     bool        : true when arrOut holds the whole stream; false for   */
        /*                   a refusal (too large, or a buffer short).  Nothing   */
        /*                   is allocated past a small record per pass.           */
        /*------------------------------------------------------------------------*/

        private static bool Png_TryBuildInterlacedStream(IMG_clsBuffer imgIn, int iBitDepth, int iColorType,
                                                         byte[] arrOut, byte[] arrPass8, ushort[] arrPass16,
                                                         byte[] arrRow, byte[] arrPrev, byte[] arrAttempt,
                                                         out int iLength, out string sReason)
        {
            IMG_clsBuffer imgPass;
            long lTotal;
            long lPassRowBytes;
            int iPos;
            int iPassWidth;
            int iPassHeight;
            int p;

            /* Fail closed: no length unless every pass below is written. */
            iLength = 0;
            sReason = "";

            /* The stream's exact size, counted in a long over the passes as     */
            /* the filter stage writes them: each pass's rows at its own         */
            /* packed width, and a filter byte per row.  So the caller's         */
            /* buffer is tested once, and an image whose passes would pass the   */
            /* largest array is refused here rather than by a pass partway.      */
            lTotal = 0L;

            for (p = 0; p < PNG_ADAM7_PASSES; p++)
            {   /* One pass's share per iteration; an empty pass adds nothing. */
                iPassWidth  = Png_Adam7PassWidth(imgIn.IMG_iWidth, p);
                iPassHeight = Png_Adam7PassHeight(imgIn.IMG_iHeight, p);

                if (iPassWidth > 0 && iPassHeight > 0)
                {   /* Its packed rows and their filter bytes. */
                    lPassRowBytes = (((long)iPassWidth * (long)imgIn.IMG_iChannels *
                                      (long)iBitDepth) + 7L) / 8L;
                    lTotal        = lTotal + ((lPassRowBytes + 1L) * (long)iPassHeight);
                }
            }

            if (lTotal > (long)int.MaxValue)
            {   /* Too large for one array: refused, with the size it needs. */
                sReason = "PNG encode: the interlaced image data would be " + lTotal.ToString() +
                          " bytes, past the largest array";
                return(false);
            }

            if (arrOut == null || (long)arrOut.Length < lTotal)
            {   /* The caller's stream buffer shorter than the seven passes. */
                sReason = "PNG encode: the interlaced image data needs a " + lTotal.ToString() + "-byte buffer";
                return(false);
            }

            /* The passes are written end to end from the buffer's start. */
            iPos = 0;

            for (p = 0; p < PNG_ADAM7_PASSES; p++)
            {   /* One pass per iteration, in stream order. */
                iPassWidth  = Png_Adam7PassWidth(imgIn.IMG_iWidth, p);
                iPassHeight = Png_Adam7PassHeight(imgIn.IMG_iHeight, p);

                if (iPassWidth <= 0 || iPassHeight <= 0)
                {   /* This pass's grid lands on no pixel of this image, so   */
                    /* it is absent from the stream and contributes not one   */
                    /* byte.                                                  */
                    continue;
                }

                /* A small record laid over the caller's pass buffer, at the   */
                /* pass's shape: the samples are the caller's.                 */
                imgPass                    = new IMG_clsBuffer();
                imgPass.IMG_iWidth         = iPassWidth;
                imgPass.IMG_iHeight        = iPassHeight;
                imgPass.IMG_iChannels      = imgIn.IMG_iChannels;
                imgPass.IMG_iBitsPerSample = imgIn.IMG_iBitsPerSample;
                imgPass.IMG_arrSamples8    = arrPass8;
                imgPass.IMG_arrSamples16   = arrPass16;
                Png_GatherAdam7Pass(imgIn, p, iPassWidth, iPassHeight, imgPass);

                /* Filtered as a whole image of its own, straight into the   */
                /* caller's stream after the passes before it.               */
                if (!Png_TryBuildFilteredStreamInto(imgPass, iBitDepth, iColorType, arrOut, iPos,
                                                    arrRow, arrPrev, arrAttempt, out sReason))
                {   /* The pass's stream could not be built: the pass named. */
                    sReason = "PNG encode: interlace pass " + p.ToString() + ": " + sReason;
                    return(false);
                }

                /* Past this pass's rows and their filter bytes. */
                lPassRowBytes = (((long)iPassWidth * (long)imgIn.IMG_iChannels * (long)iBitDepth) + 7L) / 8L;
                iPos          = iPos + (int)((lPassRowBytes + 1L) * (long)iPassHeight);
            }

            /* Seven passes written in order, empty ones genuinely absent,   */
            /* in the caller's buffer.                                       */
            iLength = iPos;
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Png_GatherAdam7Pass:                                               */
        /*                                                                    */
        /* Copies the pixels one interlace pass covers out of the full image  */
        /* and into a dense buffer of the pass's own dimensions.              */
        /*                                                                    */
        /* THE EXACT INVERSE OF THE SCATTER IN Png_TryDeinterlace, reading    */
        /* where that one writes, and written as its own function for the     */
        /* same reason the scatter is kept out of the unfilter loop: the      */
        /* filter stage must see a pass's rows contiguously, because each row */
        /* predicts from the row above it IN THE PASS rather than in the      */
        /* finished image. Gathering first is what makes that true.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn        : The full image.                                 */
        /*     iPass        : 0 to 6.                                         */
        /*     iPassWidth   : The pass's width, already computed and already  */
        /*                    known to be positive.                           */
        /*     iPassHeight  : Likewise its height.                            */
        /*     imgPassIo    : The caller's record over its pass buffer, set   */
        /*                    to the pass's shape; filled here, nothing       */
        /*                    allocated.                                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void         : the pass's samples are in the record's buffer.  */
        /*--------------------------------------------------------------------*/

        private static void Png_GatherAdam7Pass(IMG_clsBuffer imgIn, int iPass, int iPassWidth,
                                                int iPassHeight, IMG_clsBuffer imgPassIo)
        {
            IMG_clsBuffer imgPass;
            int iChannels;
            int iSrcX;
            int iSrcY;
            int iSrcBase;
            int iDstBase;
            int i;
            int j;
            int k;

            /* The caller's record, filled in place. */
            imgPass = imgPassIo;

            /* The pass has the image's own channel count. */
            iChannels = imgIn.IMG_iChannels;

            for (j = 0; j < iPassHeight; j++)
            {   /* One pass row per iteration: its row in the image. */
                iSrcY = (j * PNG_arrAdam7Yspacing[iPass]) + PNG_arrAdam7Yorig[iPass];

                for (i = 0; i < iPassWidth; i++)
                {   /* One pass pixel per iteration: its column in the image. */
                    iSrcX = (i * PNG_arrAdam7Xspacing[iPass]) + PNG_arrAdam7Xorig[iPass];

                    /* Where its samples are, and where they go. */
                    iSrcBase = ((iSrcY * imgIn.IMG_iWidth) + iSrcX) * iChannels;
                    iDstBase = ((j * iPassWidth) + i) * iChannels;

                    for (k = 0; k < iChannels; k++)
                    {   /* Whole pixels move, one sample at a time, out of   */
                        /* whichever of the two sample arrays is live.       */
                        if (imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                        {   /* Sixteen-bit samples. */
                            imgPass.IMG_arrSamples16[iDstBase + k] =
                                imgIn.IMG_arrSamples16[iSrcBase + k];
                        }
                        else
                        {   /* Eight-bit samples, or palette indices. */
                            imgPass.IMG_arrSamples8[iDstBase + k] =
                                imgIn.IMG_arrSamples8[iSrcBase + k];
                        }
                    }
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Png_PackScaleFor:                                                  */
        /*                                                                    */
        /* The divisor Png_PackScanline uses to turn a widened 8-bit sample   */
        /* back into the narrow value the file carries.                       */
        /*                                                                    */
        /* PALETTE INDICES ARE NEVER SCALED, and that is the whole reason     */
        /* this is a function taking the COLOR TYPE rather than a lookup on   */
        /* the depth alone. A 4-bit grey level of 15 is stored in an          */
        /* IMG_clsBuffer as 255, because the decoder replicated its bits to   */
        /* fill a byte, so writing it back means dividing by 0x11. A 4-bit    */
        /* palette index of 15 is stored as 15, because an index is a NUMBER  */
        /* NAMING AN ENTRY and not a light level -- dividing it would write   */
        /* index 1 and produce an image in the wrong colors. The decoder's    */
        /* PNG_arrDepthScale comment states the same rule from the other      */
        /* side; this is where the encoder obeys it.                          */
        /*                                                                    */
        /* Returning 1 at depth 8 and above keeps the function total rather   */
        /* than partial: those depths do not go through the sub-byte path at  */
        /* all, so the value is unused, and a caller that has to know which   */
        /* depths may safely ask is a caller waiting to get it wrong.         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBitDepth   : 1, 2, 4, 8 or 16.                                */
        /*     iColorType  : The color type being written.                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int         : The divisor; always at least 1.                  */
        /*--------------------------------------------------------------------*/

        private static int Png_PackScaleFor(int iBitDepth, int iColorType)
        {
            if (iColorType == PNG_COLOR_PALETTE)
            {   /* An index means itself at every depth. */
                return(1);
            }

            if (iBitDepth >= 8)
            {   /* Nothing was widened, so nothing is narrowed. */
                return(1);
            }

            /* A grey level narrower than a byte: undo the bit replication. */
            return((int)PNG_arrDepthScale[iBitDepth]);
        }

        /*--------------------------------------------------------------------*/
        /* Png_FilterStepFor:                                                 */
        /*                                                                    */
        /* The byte distance to the neighbouring pixel, which is what all     */
        /* five filters predict from.                                         */
        /*                                                                    */
        /* Three cases and no judgement: one byte below depth 8, because the  */
        /* specification's left neighbour is then the byte immediately        */
        /* before; the sample count at depth 8; twice the sample count at     */
        /* depth 16.                                                          */
        /*                                                                    */
        /* A FUNCTION RATHER THAN A COMPUTED ARGUMENT, deliberately, because  */
        /* the rule looks obvious until a pixel stops being one byte. One     */
        /* place, one answer.                                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBitDepth  : 1, 2, 4, 8 or 16.                                 */
        /*     iChannels  : Samples per pixel.                                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int        : The filter step in bytes, always at least 1.      */
        /*--------------------------------------------------------------------*/

        private static int Png_FilterStepFor(int iBitDepth, int iChannels)
        {
            if (iBitDepth < 8)
            {   /* Samples share a byte, so a pixel is a fraction of one and   */
                /* the step rounds up.                                         */
                return(1);
            }

            if (iBitDepth == 16)
            {   /* Two bytes per sample. */
                return(iChannels * 2);
            }

            /* One byte per sample. */
            return(iChannels);
        }

        /*--------------------------------------------------------------------*/
        /* Png_PackScanline:                                                  */
        /*                                                                    */
        /* Turns one row of an IMG_clsBuffer into the bytes a PNG scanline    */
        /* carries at the depth being written.                                */
        /*                                                                    */
        /* The inverse of the decoder's unpacking: Png_CombineWideRow at      */
        /* depth 16, a straight copy at 8, Png_ExpandPackedRow below that.    */
        /*                                                                    */
        /* SUB-BYTE SAMPLES ARE PACKED MOST SIGNIFICANT FIRST, so the         */
        /* leftmost pixel of a row occupies the HIGH bits of the first byte   */
        /* and the shift counts down. Getting that backwards produces an      */
        /* image whose pixels are reversed within each group, plausible       */
        /* enough at a glance.                                                */
        /*                                                                    */
        /* THE SUB-BYTE ROW IS CLEARED FIRST, which matters only for the last */
        /* byte of a row whose width does not fill it (depths 8 and 16 write  */
        /* every byte of the row, so need no clear). Those trailing bits are  */
        /* real: they are written to the file and covered by the filters, and */
        /* leaving whatever the previous row put there would make the output  */
        /* depend on rows above it for no reason.                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn           : The image being written.                     */
        /*     iRow            : Which row to pack.                           */
        /*     iBitDepth       : The depth being written.                     */
        /*     iSamplesPerRow  : Width times channels.                        */
        /*     iSampleScale    : The divisor that turns a widened 8-bit       */
        /*                       sample back into its narrow form, or 1 when  */
        /*                       the samples are already what the file wants. */
        /*                       From Png_PackScaleFor; passed in rather than */
        /*                       recomputed per row.                          */
        /*     arrRowIo        : Receives the packed bytes, at least one      */
        /*                       packed row long; sub-byte packing clears     */
        /*                       that row's bytes first.                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void            : The row is written into arrRowIo.            */
        /*--------------------------------------------------------------------*/

        private static void Png_PackScanline(IMG_clsBuffer imgIn, int iRow, int iBitDepth,
                                             int iSamplesPerRow, int iSampleScale,
                                             byte[] arrRowIo)
        {
            int iSrcBase;
            int iPerByte;
            int iValue;
            int iShift;
            int i;

            /* Where this row starts in the buffer's sample array. */
            iSrcBase = iRow * iSamplesPerRow;

            if (iBitDepth == 16)
            {   /* Two bytes per sample, high byte first. */
                for (i = 0; i < iSamplesPerRow; i++)
                {   /* The source may be 8-bit, in which case each sample is   */
                    /* widened by bit replication on the way out.              */
                    if (imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                    {   /* Already 16-bit; write it as it stands. */
                        iValue = (int)imgIn.IMG_arrSamples16[iSrcBase + i];
                    }
                    else
                    {   /* Widen 8 bits to 16 by copying the byte into both    */
                        /* halves, which is what multiplying by 257 does and   */
                        /* is exactly reversible.                              */
                        iValue = ((int)imgIn.IMG_arrSamples8[iSrcBase + i]) * 257;
                    }

                    /* High byte first, as PNG stores every multi-byte value. */
                    arrRowIo[i * 2]       = (byte)((iValue >> 8) & 0xFF);
                    arrRowIo[(i * 2) + 1] = (byte)(iValue & 0xFF);
                }

                return;
            }

            if (iBitDepth == 8)
            {   /* One byte per sample: the samples ARE the scanline. */
                Array.Copy(imgIn.IMG_arrSamples8, iSrcBase, arrRowIo, 0, iSamplesPerRow);
                return;
            }

            /*----------------------------------------------------------------*/
            /* Below eight bits. For a grey level the caller has already      */
            /* proved every sample is an exact multiple of the replication    */
            /* step, so dividing by it recovers the narrow value with nothing */
            /* lost. For a palette index the scale is 1 and the division is a */
            /* no-op, which is the whole reason it arrives as an argument --  */
            /* see Png_PackScaleFor.                                          */
            /*----------------------------------------------------------------*/

            /* How many samples share each byte at this depth. */
            iPerByte = 8 / iBitDepth;

            /* The clear covers the packed row's own bytes -- the samples       */
            /* rounded up to whole bytes -- not the array's length: a caller    */
            /* may hand in a longer reused row buffer, and clearing all of it   */
            /* on every row would be work for nothing.  The count is worked     */
            /* out from the samples.                                            */
            for (i = 0; i < (iSamplesPerRow + iPerByte - 1) / iPerByte; i++)
            {   /* Clear, so the trailing bits of a partial last byte are   */
                /* zero rather than left over from the previous row.        */
                arrRowIo[i] = 0;
            }

            for (i = 0; i < iSamplesPerRow; i++)
            {   /* One sample per iteration, placed from the top of its byte   */
                /* downward.                                                   */
                iValue = ((int)imgIn.IMG_arrSamples8[iSrcBase + i]) / iSampleScale;
                iShift = 8 - iBitDepth - ((i % iPerByte) * iBitDepth);

                /* ORed into its place in the byte, which the clear left zero. */
                arrRowIo[i / iPerByte] = (byte)(arrRowIo[i / iPerByte] |
                                                ((iValue << iShift) & 0xFF));
            }
        }

        /*--------------------------------------------------------------------*/
        /* Png_FilterScanlineInto:                                            */
        /*                                                                    */
        /* Applies one filter to one scanline, in the ENCODING direction.     */
        /*                                                                    */
        /* Transcoded from lodepng.cpp's filterScanline, taking its           */
        /* has-a-previous-row branches only, because this caller always       */
        /* supplies one -- zero-filled for the first row, which produces the  */
        /* same bytes as the source's no-previous-row branches.               */
        /*                                                                    */
        /* IT WORKS ON PACKED BYTES, NOT SAMPLES. The row it is handed is     */
        /* already in its on-the-wire form, so a byte is one sample only at   */
        /* depth 8: below 8 it holds several, and at 16 a sample is two.      */
        /*                                                                    */
        /* Every residual is taken modulo 256. The subtraction is ALLOWED to  */
        /* wrap and the decoder's addition wraps back, which is why a byte    */
        /* of 2 predicted as 250 stores 8 rather than saturating.             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrSrc       : The scanline's packed bytes.                    */
        /*     iSrcOffset   : Index of this scanline's first byte.            */
        /*     arrPrev      : The previous scanline's packed bytes,           */
        /*                    zero-filled for row 0.                          */
        /*     iLineBytes   : Bytes in a scanline.                            */
        /*     iByteWidth   : Byte distance to the pixel on the left.         */
        /*     iFilter      : Which filter to apply, 0 to 4.                  */
        /*     arrDestIo    : Receives the residuals.                         */
        /*     iDestOffset  : Where in arrDestIo to write them.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void         : The residuals are written into arrDestIo.       */
        /*--------------------------------------------------------------------*/

        private static void Png_FilterScanlineInto(byte[] arrSrc, int iSrcOffset, byte[] arrPrev,
                                                   int iLineBytes, int iByteWidth, int iFilter,
                                                   byte[] arrDestIo, int iDestOffset)
        {
            int i;

            if (iFilter == PNG_FILTER_NONE)
            {   /* No prediction: the bytes stand as they are. */
                Array.Copy(arrSrc, iSrcOffset, arrDestIo, iDestOffset, iLineBytes);
            }
            else if (iFilter == PNG_FILTER_SUB)
            {   /* Predict from the pixel to the left; the row's first filter   */
                /* step -- its first pixel's bytes, or its first byte below     */
                /* depth 8 -- has nothing there, so those bytes stand as they   */
                /* are.                                                         */
                Array.Copy(arrSrc, iSrcOffset, arrDestIo, iDestOffset, iByteWidth);

                for (i = iByteWidth; i < iLineBytes; i++)
                {   /* Subtract the byte one filter step back: a whole pixel's   */
                    /* bytes at depth 8 and up, one byte below it.               */
                    arrDestIo[iDestOffset + i] = (byte)((arrSrc[iSrcOffset + i] -
                        arrSrc[iSrcOffset + i - iByteWidth]) & 0xFF);
                }
            }
            else if (iFilter == PNG_FILTER_UP)
            {   /* Predict from the byte directly above. */
                for (i = 0; i < iLineBytes; i++)
                {   /* Subtract the row above, which is zeroes on row 0. */
                    arrDestIo[iDestOffset + i] = (byte)((arrSrc[iSrcOffset + i] -
                        arrPrev[i]) & 0xFF);
                }
            }
            else if (iFilter == PNG_FILTER_AVERAGE)
            {   /* Predict from the mean of left and above, rounded down. */
                for (i = 0; i < iByteWidth; i++)
                {   /* The first filter step: nothing to the left, so the   */
                    /* mean is of the byte above and zero.                  */
                    arrDestIo[iDestOffset + i] = (byte)((arrSrc[iSrcOffset + i] -
                        (arrPrev[i] >> 1)) & 0xFF);
                }

                for (i = iByteWidth; i < iLineBytes; i++)
                {   /* Both neighbours present. The sum is taken in int       */
                    /* before the shift: two bytes can total past 255 and a   */
                    /* byte-width add would wrap before the halving.          */
                    arrDestIo[iDestOffset + i] = (byte)((arrSrc[iSrcOffset + i] -
                        (((int)arrSrc[iSrcOffset + i - iByteWidth] + (int)arrPrev[i]) >> 1)) & 0xFF);
                }
            }
            else
            {   /* Paeth: predict with whichever neighbour is closest to   */
                /* left + above - above-left.                              */
                for (i = 0; i < iByteWidth; i++)
                {   /* The first filter step: left and above-left are   */
                    /* zero, and Paeth(0, b, 0) is b, so this reduces   */
                    /* to Up.                                           */
                    arrDestIo[iDestOffset + i] = (byte)((arrSrc[iSrcOffset + i] -
                        arrPrev[i]) & 0xFF);
                }

                for (i = iByteWidth; i < iLineBytes; i++)
                {   /* All three neighbours present. */
                    arrDestIo[iDestOffset + i] = (byte)((arrSrc[iSrcOffset + i] -
                        Png_PaethPredictor((int)arrSrc[iSrcOffset + i - iByteWidth],
                                           (int)arrPrev[i],
                                           (int)arrPrev[i - iByteWidth])) & 0xFF);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Png_ScanlineCost:                                                  */
        /*                                                                    */
        /* How expensive a filtered scanline looks, by lodepng's MINSUM       */
        /* measure: an approximation to the total absolute deviation of its   */
        /* bytes.                                                             */
        /*                                                                    */
        /* THE TWO CASES ARE NOT AN OVERSIGHT. For the four differencing      */
        /* filters a residual byte is a signed value in disguise, so 250      */
        /* means -6 and costs 5 rather than 250; for filter None the byte is  */
        /* the sample itself and means what it says. Transcoded exactly,      */
        /* including the source's 255-minus rather than 256-minus, which      */
        /* undercounts a residual of 128 by one and which lodepng evidently   */
        /* considers close enough for a heuristic. Changing it would make     */
        /* this file harder to diff against its source for no gain in         */
        /* correctness, since any choice here still produces a valid file.    */
        /*                                                                    */
        /* Accumulated in long: a wide row of large values overflows an int,  */
        /* and an overflowed cost would look like the cheapest option and be  */
        /* chosen every time.                                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData     : Buffer holding the filtered row.                 */
        /*     iOffset     : Index of the row's first byte.                   */
        /*     iLineBytes  : Bytes in the row.                                */
        /*     iFilter     : Which filter produced it, 0 to 4.                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     long        : The row's cost; smaller is preferred.            */
        /*--------------------------------------------------------------------*/

        private static long Png_ScanlineCost(byte[] arrData, int iOffset, int iLineBytes,
                                             int iFilter)
        {
            long lSum;
            int iByte;
            int i;

            /* The sum starts empty. */
            lSum = 0L;

            if (iFilter == PNG_FILTER_NONE)
            {   /* Unfiltered bytes are magnitudes already. */
                for (i = 0; i < iLineBytes; i++)
                {   /* Straight sum. */
                    lSum = lSum + (long)arrData[iOffset + i];
                }

                /* The cost of leaving the row alone. */
                return(lSum);
            }

            for (i = 0; i < iLineBytes; i++)
            {   /* Residuals are signed: 0 to 127 are themselves, 128 to 255   */
                /* are negative and cost their distance from 255.              */
                iByte = (int)arrData[iOffset + i];

                if (iByte < 128)
                {   /* A small positive difference. */
                    lSum = lSum + (long)iByte;
                }
                else
                {   /* A negative difference, measured as the source does. */
                    lSum = lSum + (long)(255 - iByte);
                }
            }

            /* The cost of this filter on this row. */
            return(lSum);
        }
    }
}
