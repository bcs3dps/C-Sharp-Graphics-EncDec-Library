/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* ZlibStreamCodec.cs -- RFC 1950 framing over raw deflate           (ZLIB_)  */
/*----------------------------------------------------------------------------*/
/* PNG does not store raw deflate data.  Its IDAT chunks hold a ZLIB STREAM,  */
/* which is raw deflate wrapped in a two-byte header and a four-byte Adler-32 */
/* trailer (RFC 1950).  The raw deflate is the library's own, both ways --    */
/* ZlibDeflate.cs and ZlibInflate.cs, transcoded from zlib 1.3.1, the same    */
/* code on every runtime and zlib's own bytes -- and neither frames it,       */
/* so this file is the wrapper that turns it into what PNG actually needs.    */
/*                                                                            */
/* WHY NOT GZipStream, WHICH ALSO HAS A HEADER.  Because it is the WRONG      */
/* header: gzip (RFC 1952) uses a header of at least ten bytes (optional      */
/* fields can follow), a CRC-32 trailer and a length field.  zlib (RFC 1950)  */
/* uses two bytes and an Adler-32.  They wrap the same deflate payload and    */
/* are not interchangeable, and reaching for GZipStream because it "adds the  */
/* header" produces a file no PNG decoder will read.                          */
/*                                                                            */
/* THE STREAM LAYOUT:                                                         */
/*                                                                            */
/*     byte 0        CMF   low nibble  CM = 8, meaning deflate                */
/*                         high nibble CINFO = log2(window) - 8, 7 for 32 KiB */
/*     byte 1        FLG   bits 0-4    FCHECK, chosen so that                 */
/*                                     (CMF * 256 + FLG) is a multiple of 31  */
/*                         bit  5      FDICT, a preset dictionary follows     */
/*                         bits 6-7    FLEVEL, a hint about effort spent      */
/*     bytes 2..n-5        the raw deflate payload                            */
/*     last 4 bytes        Adler-32 of the UNCOMPRESSED data, big-endian      */
/*                                                                            */
/* THE MULTIPLE-OF-31 CHECK is the header's one check value (the method and   */
/* window fields are tested too, below), and it is weak -- roughly one        */
/* random byte pair in 31 passes it.  It is still worth applying, because it  */
/* catches the common real failure of handing this function something that    */
/* is not a zlib stream at all.                                               */
/*                                                                            */
/* THE ADLER TRAILER IS VERIFIED ON INFLATE, and that is not optional         */
/* politeness: RFC 1950 section 2.3 has a compliant decompressor check it.    */
/* ZLIB_TryInflateInto -- and ZLIB_TryInflate, its allocating cover -- keeps  */
/* Mono 6.8's input-exhaustion end rule (its zlib-helper.c ReadZStream ends   */
/* a read short when input runs out, with no fault), so an unfinished         */
/* payload is not by itself a refusal: the output so far is                   */
/* taken as the whole, and the checksum is what stands between a damaged IDAT */
/* and an image that decodes to plausible garbage.                            */
/*                                                                            */
/* THE OUTPUT CAP IS NOT TIDINESS.  Deflate compresses a megabyte of zeroes   */
/* into about a kilobyte -- near its limit of roughly a thousand to one --    */
/* so a few megabytes of damaged or malformed IDAT can claim gigabytes of     */
/* output, more than a printer's memory holds.  Every inflate here takes a    */
/* maximum and stops its output there.  In ZLIB_TryInflateInto the maximum    */
/* is the caller's buffer, and nothing past it is ever written.  In           */
/* ZLIB_TryInflate the cap bounds the inflated BYTES, not the memory the      */
/* inflate holds, which is about twice the cap at its peak (ZLIB_TryInflate   */
/* says why).  A PNG decoder knows exactly how many bytes its IDAT must       */
/* produce, from the dimensions in IHDR, and should pass that number rather   */
/* than the default.                                                          */
/*                                                                            */
/* TWO FORMS OF EACH OPERATION.  ZLIB_TryDeflateInto and ZLIB_TryInflateInto  */
/* work in a buffer the caller passes in and allocate no output of their      */
/* own, so a caller that runs many operations -- a thumbnail render, one      */
/* image after another -- can make its buffers once and reuse them.           */
/* ZLIB_DeflateBound tells a caller how                                       */
/* large the deflate buffer must be.  ZLIB_TryDeflate and ZLIB_TryInflate     */
/* keep their original contract -- each hands back a new array of exactly     */
/* the stream's size -- and are covers that allocate a buffer and call the    */
/* Into forms, so there is one implementation of each operation.              */
/*                                                                            */
/* PORTABILITY: no framework compression at all -- the deflate and the        */
/* inflate are the library's own, the same code on every runtime, so the      */
/* bytes are the same on Windows and Mono alike.  Level 0's stored blocks are */
/* written by this file (Zlib_TryStoreBlocksInto), and levels 1 to 9          */
/* compress at two efforts (Zlib_MapLevel).                                   */
/*----------------------------------------------------------------------------*/

/* The framework: the base types and exceptions (System); the deflate and the   */
/* inflate are the library's own (ZlibDeflate.cs, ZlibInflate.cs).              */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* ZLIB_clsStreamCodec:                                                   */
    /* Static-only.  Wraps and unwraps RFC 1950 framing around raw deflate:   */
    /* the library's own deflate and inflate, their working storage kept per  */
    /* thread.                                                                */
    /*------------------------------------------------------------------------*/

    public static class ZLIB_clsStreamCodec
    {
        /*--------------------------------------------------------------------*/
        /* Header field values and structural constants.                      */
        /*--------------------------------------------------------------------*/

        private const int ZLIB_CM_DEFLATE   = 8;      // the only compression method RFC 1950 defines
        private const int ZLIB_CINFO_32K    = 7;      // log2(32768) - 8; the window this encoder declares, and the largest the decoder accepts (RFC 1950 2.2)
        private const int ZLIB_HEADER_BYTES = 2;      // CMF and FLG
        private const int ZLIB_ADLER_BYTES  = 4;      // big-endian Adler-32 trailer
        private const int ZLIB_CHECK_MODULUS = 31;    // (CMF * 256 + FLG) must be a multiple of this
        private const int ZLIB_FDICT_BIT    = 0x20;   // FLG bit 5: a preset dictionary follows

        /*--------------------------------------------------------------------*/
        /* A stored deflate block (RFC 1951 section 3.2.4), the form level 0  */
        /* writes -- documentation table.                                     */
        /*--------------------------------------------------------------------*/

        private const int ZLIB_STORED_MAX          = 65535;  // largest LEN a stored block's 16-bit field holds, in bytes
        private const int ZLIB_STORED_HEADER_BYTES = 5;      // the BFINAL / BTYPE byte, LEN and NLEN, before each block's data
        private const int ZLIB_STORED_FINAL        = 0x01;   // header byte of the last block: BFINAL 1, BTYPE 00 (stored), padding 0
        private const int ZLIB_STORED_MORE         = 0x00;   // header byte of a block with more after it: BFINAL 0, BTYPE 00, padding 0

        /*--------------------------------------------------------------------*/
        /* FLEVEL, the two-bit effort hint in the top of FLG, which RFC 1950  */
        /* section 2.2 says is not needed for decompressing.                  */
        /*--------------------------------------------------------------------*/

        private const int ZLIB_FLEVEL_FASTEST = 0;    // fastest algorithm
        private const int ZLIB_FLEVEL_FAST    = 1;    // fast
        private const int ZLIB_FLEVEL_DEFAULT = 2;    // default effort
        private const int ZLIB_FLEVEL_MAXIMUM = 3;    // maximum compression, slowest

        /*--------------------------------------------------------------------*/
        /* Default ceiling on ZLIB_TryInflate's output, used when the caller  */
        /* passes no estimate, set far above what a thumbnail's IDAT          */
        /* inflates to.  It bounds the inflated bytes, not the                */
        /* memory taken: the buffer the cover hands ZLIB_TryInflateInto       */
        /* doubles up to it, and a result shorter than the buffer is copied   */
        /* out at its exact size, so the peak is about twice this -- a modest */
        /* figure on a desktop, not established as safe on a small machine.   */
        /* A caller that knows the real figure should pass it and get a much  */
        /* tighter bound.                                                     */
        /*--------------------------------------------------------------------*/

        private const int ZLIB_DEFAULT_MAX_OUTPUT = 64 * 1024 * 1024;   // bytes

        /*--------------------------------------------------------------------*/
        /* ZLIB_TryInflate's first buffer: at least this many bytes, or four  */
        /* times the compressed input when that is more.  Big enough that a   */
        /* typical stream inflates on the first try, since every doubling     */
        /* after it inflates the whole stream again.                          */
        /*--------------------------------------------------------------------*/

        private const int ZLIB_INFLATE_START_BYTES = 64 * 1024;         // bytes; never more than the cap

        /*--------------------------------------------------------------------*/
        /* How much the deflate bound adds beyond zlib's own compressBound    */
        /* figure.  The compressor is zlib's own deflate, transcoded, so      */
        /* compressBound already holds its stream and the margin is spare     */
        /* room; a stream that still outgrew the buffer would be refused,     */
        /* never cut short.                                                   */
        /*--------------------------------------------------------------------*/

        private const int ZLIB_BOUND_MARGIN = 64;                       // bytes added to the bound

        /*--------------------------------------------------------------------*/
        /* The inflate's working storage, this thread's own -- documentation  */
        /* table.  ZLIB_TryInflateInto keeps its signature, so it cannot be   */
        /* handed these; it makes them the first time a thread inflates       */
        /* (Zlib_EnsureInflateWork) and reuses them for every stream after,   */
        /* so a steady caller allocates nothing.  [ThreadStatic], not one     */
        /* shared set, because two threads inflating at once must never write */
        /* the same window; such fields take no initializer.                  */
        /*--------------------------------------------------------------------*/

        private const int ZLIB_INFLATE_WINDOW_BITS = 15;                // deflate's 32 KB window, the largest RFC 1950 allows (CINFO 7)

        [ThreadStatic] private static ZINF_clsState Zlib_stateInflate;  // the decode record, reset for every stream
        [ThreadStatic] private static byte[]        Zlib_arrWindow;     // the sliding window, 1 << ZLIB_INFLATE_WINDOW_BITS bytes
        [ThreadStatic] private static int[]         Zlib_aiCodes;       // the dynamic code tables, ZINF_clsCodec.ZINF_ENOUGH entries
        [ThreadStatic] private static ushort[]      Zlib_arrLens;       // a dynamic block's code lengths, ZINF_clsCodec.ZINF_LENS_ENTRIES entries
        [ThreadStatic] private static ushort[]      Zlib_arrWork;       // the table builder's sort area, ZINF_clsCodec.ZINF_WORK_ENTRIES entries
        [ThreadStatic] private static byte[]        Zlib_arrProbe;      // one byte: where the overflow probe's output goes, never the caller's buffer

        /*--------------------------------------------------------------------*/
        /* The deflate's working storage, this thread's own, for the same     */
        /* reason as the inflate's -- documentation table.  Made by           */
        /* Zlib_EnsureDeflateWork on the thread's first deflate at a level    */
        /* above 0 (about 260 KB), reused by every stream after.              */
        /*--------------------------------------------------------------------*/

        [ThreadStatic] private static ZDEF_clsState Zlib_stateDeflate;  // the compression record, reset for every stream
        [ThreadStatic] private static byte[]        Zlib_arrDefWindow;  // the sliding window, ZDEF_WINDOW_BYTES
        [ThreadStatic] private static ushort[]      Zlib_arrDefPrev;    // the hash chains, ZDEF_PREV_ENTRIES
        [ThreadStatic] private static ushort[]      Zlib_arrDefHead;    // the hash heads, ZDEF_HEAD_ENTRIES
        [ThreadStatic] private static byte[]        Zlib_arrDefPending; // the pending output and symbol buffer, ZDEF_PENDING_BYTES

        /*--------------------------------------------------------------------*/
        /* ZLIB_DeflateBound:                                                 */
        /*                                                                    */
        /* The largest complete zlib stream ZLIB_TryDeflateInto can make from */
        /* an input of the given length, so a caller can size the buffer it   */
        /* passes in once and know the stream always fits.  It is the larger  */
        /* of two figures -- zlib's own compressBound, which bounds the       */
        /* library's transcoded compressor, and the exact size of level 0's   */
        /* stored blocks, which this file writes itself -- plus               */
        /* ZLIB_BOUND_MARGIN.                                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iLength : the number of bytes to be compressed; a negative     */
        /*               count is taken as none.                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     long    : the buffer size, in bytes, that always holds the     */
        /*               stream; past int.MaxValue, no single array can.      */
        /*--------------------------------------------------------------------*/

        public static long ZLIB_DeflateBound(int iLength)
        {
            long lLength;
            long lBlocks;
            long lStored;
            long lBound;

            /* The count as a long, since a length near int's limit plus its   */
            /* overhead would wrap; a negative one is read as nothing.         */
            lLength = (long)iLength;

            if (lLength < 0L)
            {   /* No such input: bounded as the empty one. */
                lLength = 0L;
            }

            /* zlib's compressBound: the input, a fraction of it for the    */
            /* block structure, and 13 bytes covering the framing and the   */
            /* final block -- the most zlib's deflate makes of any input.   */
            lBound = lLength + (lLength >> 12) + (lLength >> 14) + (lLength >> 25) + 13L;

            /* Level 0's stored blocks: one per ZLIB_STORED_MAX bytes, and   */
            /* one for an empty input, each behind its header, all inside    */
            /* the stream's header and trailer.  For a large input this is   */
            /* below compressBound, but it is counted rather than assumed.   */
            lBlocks = (lLength + ZLIB_STORED_MAX - 1L) / ZLIB_STORED_MAX;

            if (lBlocks == 0L)
            {   /* Empty input: its one empty final block. */
                lBlocks = 1L;
            }

            /* The stored form's whole size: the input, one header per block,   */
            /* and the stream's header and trailer.  The input is at most       */
            /* int.MaxValue, so this sum and compressBound's both fit a long.   */
            lStored = lLength + (lBlocks * ZLIB_STORED_HEADER_BYTES) + ZLIB_HEADER_BYTES + ZLIB_ADLER_BYTES;

            if (lStored > lBound)
            {   /* The stored form is the larger: it decides the size. */
                lBound = lStored;
            }

            /* The larger figure, plus ZLIB_BOUND_MARGIN. */
            return(lBound + ZLIB_BOUND_MARGIN);
        }

        /*---------------------------------------------------------------------*/
        /* ZLIB_TryDeflate:                                                    */
        /*                                                                     */
        /* Compresses a window of bytes into a complete zlib stream -- header, */
        /* deflate payload, Adler-32 trailer -- handed back as a new array of  */
        /* exactly the stream's size.  This is the allocating form, kept for   */
        /* every existing caller: it makes a buffer of the size                */
        /* ZLIB_DeflateBound says always holds the stream, has                 */
        /* ZLIB_TryDeflateInto write the stream there, and copies the stream   */
        /* out at its exact size.  A caller that compresses again and again    */
        /* should call ZLIB_TryDeflateInto with a buffer of its own instead,   */
        /* which allocates neither the buffer nor the copy.                    */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrData  : Bytes to compress.  A null throws                    */
        /*                ArgumentNullException.                               */
        /*     iOffset  : Index of the first byte.                             */
        /*     iLength  : Count of bytes.  Zero is legal and produces a valid  */
        /*                empty stream.                                        */
        /*     iLevel   : Effort, 0 to 9, in the conventional zlib sense: 0    */
        /*                stores without compressing, 1 is fastest, 9 is       */
        /*                smallest.  Values outside the range act as the       */
        /*                nearest end.  Level 0 is stored blocks written       */
        /*                here; Zlib_MapLevel says what the rest can do.       */
        /*     arrOut   : Receives the complete zlib stream; null on failure.  */
        /*     sReason  : Receives "" on success, or the cause of failure.     */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool     : true when arrOut holds a complete zlib stream; false */
        /*                when the window is refused, the stream could pass    */
        /*                the largest array, no memory is left, or the         */
        /*                compressor fails; sReason says which.                */
        /*---------------------------------------------------------------------*/

        public static bool ZLIB_TryDeflate(byte[] arrData, int iOffset, int iLength,
                                           int iLevel, out byte[] arrOut, out string sReason)
        {
            byte[] arrBuffer;
            long   lBound;
            int    iWritten;

            /* Fail closed: both outputs are defined before any test runs. */
            arrOut  = null;
            sReason = "";

            if (arrData == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("arrData");
            }

            if (!Zlib_TryValidateRange(arrData, iOffset, iLength, out sReason))
            {   /* The window does not lie inside the array; the check names why. */
                return(false);
            }

            /* The largest the stream can be, which must fit one array. */
            lBound = ZLIB_DeflateBound(iLength);

            if (lBound > (long)int.MaxValue)
            {   /* No single array is sure to hold the stream: refused before   */
                /* anything is allocated.                                       */
                sReason = "deflate: a stream made from " + iLength.ToString() +
                          " bytes could pass the largest array";
                return(false);
            }

            try
            {   /* The working buffer, sized by the input, so running out of    */
                /* memory for it is answered false with its size, not raised.   */
                arrBuffer = new byte[(int)lBound];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the buffer: refused, saying how large. */
                sReason = "deflate: no memory for a " + lBound.ToString() + "-byte buffer";
                return(false);
            }

            /* The one implementation, writing the stream into that buffer. */
            if (!ZLIB_TryDeflateInto(arrData, iOffset, iLength, iLevel, arrBuffer, 0, arrBuffer.Length,
                                     out iWritten, out sReason))
            {   /* The compressor failed; its reason stands as it is. */
                return(false);
            }

            try
            {   /* The caller's own array, exactly the stream's size: the   */
                /* contract this cover keeps for its existing callers.      */
                arrOut = new byte[iWritten];
                Array.Copy(arrBuffer, 0, arrOut, 0, iWritten);
            }
            catch (OutOfMemoryException)
            {   /* No memory for the exact-size copy: refused, saying how large. */
                arrOut  = null;
                sReason = "deflate: no memory for a " + iWritten.ToString() + "-byte stream";
                return(false);
            }

            /* A complete RFC 1950 stream: header, payload, checksum. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* ZLIB_TryDeflateInto:                                                */
        /*                                                                     */
        /* Compresses a window of bytes into a complete zlib stream --         */
        /* header, deflate payload, Adler-32 trailer -- written into a buffer  */
        /* the caller passes in.  It allocates no output: a caller that        */
        /* compresses image after image makes its buffer once and passes it    */
        /* each time.  A buffer of ZLIB_DeflateBound's size always holds the   */
        /* stream; a smaller one may, and when it does not the call is         */
        /* refused, never cut short.  The compressor is the library's own      */
        /* (ZDEF_clsCodec, transcoded from zlib 1.3.1, at two efforts --       */
        /* Zlib_MapLevel); its working storage, about 260 KB, is made once per */
        /* thread and reused (Zlib_EnsureDeflateWork), so a steady caller      */
        /* allocates nothing.                                                  */
        /*                                                                     */
        /* The Adler-32 is computed over the INPUT -- after the payload is     */
        /* made, but over the original bytes -- which is what RFC 1950         */
        /* specifies: it checksums the data the decoder should end up with,    */
        /* not the compressed form.  Computing it over the wrong one produces  */
        /* a stream that every decoder checking the sum rejects (stb_image's,  */
        /* which reads no trailer, would not notice), and is an easy mistake   */
        /* to make because both arrays are in hand here.                       */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrData      : Bytes to compress.  A null throws                */
        /*                    ArgumentNullException.                           */
        /*     iOffset      : Index of the first byte.                         */
        /*     iLength      : Count of bytes.  Zero is legal and produces a    */
        /*                    valid empty stream.                              */
        /*     iLevel       : Effort, 0 to 9, as ZLIB_TryDeflate's.            */
        /*     arrOut       : The caller's buffer.  A null throws, as for      */
        /*                    arrData.                                         */
        /*     iOutOffset   : Where in arrOut the stream starts.               */
        /*     iOutCapacity : How many bytes from there it may use.            */
        /*     iWritten     : Receives the stream's length on success, 0 on    */
        /*                    failure.                                         */
        /*     sReason      : Receives "" on success, or the cause of failure. */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool         : true when arrOut holds a complete zlib stream    */
        /*                    of iWritten bytes from iOutOffset.  On false     */
        /*                    the buffer's bytes are undefined.                */
        /*---------------------------------------------------------------------*/

        public static bool ZLIB_TryDeflateInto(byte[] arrData, int iOffset, int iLength, int iLevel,
                                               byte[] arrOut, int iOutOffset, int iOutCapacity,
                                               out int iWritten, out string sReason)
        {
            ZDEF_clsState stateDeflate;
            uint          uAdler;
            int           iFlevel;
            int           iCmf;
            int           iFlg;
            int           iRoom;
            int           iPayload;
            int           iTrailer;
            int           iCode;
            int           iBeforeIn;
            int           iBeforeOut;

            /* Fail closed: both outputs are defined before any test runs. */
            iWritten = 0;
            sReason  = "";

            if (arrData == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("arrData");
            }

            if (arrOut == null)
            {   /* No buffer to write into: a missing argument, as above. */
                throw new ArgumentNullException("arrOut");
            }

            if (!Zlib_TryValidateRange(arrData, iOffset, iLength, out sReason))
            {   /* The input window does not lie inside its array; the check names why. */
                return(false);
            }

            if (!Zlib_TryValidateRange(arrOut, iOutOffset, iOutCapacity, out sReason))
            {   /* The output window does not lie inside the caller's buffer. */
                sReason = "deflate output: " + sReason;
                return(false);
            }

            if (iOutCapacity < (ZLIB_HEADER_BYTES + ZLIB_ADLER_BYTES))
            {   /* Not even room for the framing, whatever the input. */
                sReason = "deflate: a " + iOutCapacity.ToString() +
                          "-byte buffer cannot hold a stream's six bytes of framing";
                return(false);
            }

            /* The payload's room: the caller's window, less the header in   */
            /* front of it and the trailer behind it.                        */
            iRoom = iOutCapacity - ZLIB_HEADER_BYTES - ZLIB_ADLER_BYTES;

            try
            {   /* The payload; only making this thread's deflate storage can   */
                /* throw (out of memory), answered below.                       */

                /* The payload first, written straight to its place after the   */
                /* header, so a failure is known before the framing is          */
                /* written.                                                     */
                if (iLevel <= 0)
                {   /* Level 0: stored blocks, written here, so the FLEVEL its   */
                    /* header carries is true.                                   */
                    if (!Zlib_TryStoreBlocksInto(arrData, iOffset, iLength, arrOut,
                                                 iOutOffset + ZLIB_HEADER_BYTES, iRoom,
                                                 out iPayload, out sReason))
                    {   /* The stored blocks do not fit the room; the reason says how large. */
                        return(false);
                    }
                }
                else
                {   /* Levels 1 to 9: the library's own deflate (ZDEF_clsCodec,   */
                    /* transcoded from zlib 1.3.1) at two efforts                 */
                    /* (Zlib_MapLevel).  This thread's storage, made once, is     */
                    /* reset for this input; the payload goes straight to its     */
                    /* place after the header, the room the hard limit.           */
                    Zlib_EnsureDeflateWork();
                    stateDeflate = Zlib_stateDeflate;
                    ZDEF_clsCodec.ZDEF_ResetState(stateDeflate, Zlib_MapLevel(iLevel), Zlib_arrDefWindow,
                                                  Zlib_arrDefPrev, Zlib_arrDefHead, Zlib_arrDefPending);
                    stateDeflate.ZDEFS_arrIn     = arrData;
                    stateDeflate.ZDEFS_iInNext   = iOffset;
                    stateDeflate.ZDEFS_iInAvail  = iLength;
                    stateDeflate.ZDEFS_arrOut    = arrOut;
                    stateDeflate.ZDEFS_iOutNext  = iOutOffset + ZLIB_HEADER_BYTES;
                    stateDeflate.ZDEFS_iOutAvail = iRoom;

                    do
                    {   /* One finish step per iteration, in the room that is left. */
                        iBeforeIn  = stateDeflate.ZDEFS_iInAvail;
                        iBeforeOut = stateDeflate.ZDEFS_iOutAvail;
                        iCode = ZDEF_clsCodec.ZDEF_Deflate(stateDeflate, true);

                        if ((iCode != ZDEF_clsCodec.ZDEF_OK) && (iCode != ZDEF_clsCodec.ZDEF_STREAM_END) &&
                            (iCode != ZDEF_clsCodec.ZDEF_BUF_ERROR))
                        {   /* A compressor failure never becomes a cut-short   */
                            /* payload; zlib's code and message.                */
                            sReason = "deflate failed: zlib " + iCode.ToString() + ": " + stateDeflate.ZDEFS_sMsg;
                            return(false);
                        }

                        if ((iCode != ZDEF_clsCodec.ZDEF_STREAM_END) && (stateDeflate.ZDEFS_iOutAvail == 0))
                        {   /* More output needed than the room holds: refused, never cut short. */
                            sReason = "deflate: the compressed stream outgrew the " +
                                      iOutCapacity.ToString() + "-byte buffer";
                            return(false);
                        }

                        if ((iCode != ZDEF_clsCodec.ZDEF_STREAM_END) && (iBeforeIn == stateDeflate.ZDEFS_iInAvail) &&
                            (iBeforeOut == stateDeflate.ZDEFS_iOutAvail))
                        {   /* Neither counter moved: the compressor cannot go on. */
                            sReason = "deflate failed: compressor made no progress";
                            return(false);
                        }
                    }
                    while (iCode != ZDEF_clsCodec.ZDEF_STREAM_END);

                    /* The payload's length: the room it took. */
                    iPayload = iRoom - stateDeflate.ZDEFS_iOutAvail;
                }
            }
            catch (OutOfMemoryException)
            {   /* This thread's deflate storage (about 260 KB, made on its   */
                /* first deflate) could not be made: answered in zlib's own   */
                /* words for a failed allocation (Z_MEM_ERROR, -4).           */
                sReason = "deflate failed: zlib -4: insufficient memory";
                return(false);
            }

            /* Adler-32 over the UNCOMPRESSED input, per RFC 1950. */
            uAdler = ADLER_clsAdler32.ADLER_Compute(arrData, iOffset, iLength);

            /* Build the two header bytes.  CMF is fixed for our purposes;   */
            /* FLG carries the effort hint and then the check bits.          */
            iFlevel = Zlib_MapFlevel(iLevel);
            iCmf    = (ZLIB_CINFO_32K << 4) | ZLIB_CM_DEFLATE;
            iFlg    = iFlevel << 6;
            iFlg    = iFlg | Zlib_ComputeFcheck(iCmf, iFlg);

            /* The header in front of the payload already written there. */
            arrOut[iOutOffset]     = (byte)iCmf;
            arrOut[iOutOffset + 1] = (byte)iFlg;

            /* The trailer straight after the payload, most significant byte   */
            /* first (RFC 1950 section 2.1).  The room left for it is sure:    */
            /* the payload was held to the window less the framing.            */
            iTrailer = iOutOffset + ZLIB_HEADER_BYTES + iPayload;
            arrOut[iTrailer]     = (byte)(uAdler >> 24);
            arrOut[iTrailer + 1] = (byte)(uAdler >> 16);
            arrOut[iTrailer + 2] = (byte)(uAdler >> 8);
            arrOut[iTrailer + 3] = (byte)uAdler;

            /* The whole stream's length: header, payload, trailer. */
            iWritten = ZLIB_HEADER_BYTES + iPayload + ZLIB_ADLER_BYTES;

            /* A complete RFC 1950 stream in the caller's buffer. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* ZLIB_TryInflate:                                                   */
        /*                                                                    */
        /* Decompresses a complete zlib stream, validating the header, the    */
        /* output size and the Adler-32 trailer, and hands the output back as */
        /* a new array of exactly its size.  This is the allocating form,     */
        /* kept for every existing caller.  It does not know the output's     */
        /* size beforehand, so it gives ZLIB_TryInflateInto a buffer and,     */
        /* while the stream overflows it, doubles the buffer -- never past    */
        /* the cap -- and inflates again; a shorter result is copied out at   */
        /* its exact size.  The memory held is therefore about twice the cap  */
        /* at worst (the last buffer and its copy), and a stream that needs   */
        /* several doublings is inflated that many times: a caller that knows */
        /* the output's size, or inflates repeatedly, should call             */
        /* ZLIB_TryInflateInto with a buffer of its own.                      */
        /*                                                                    */
        /* All three validations matter and none is redundant.  The header    */
        /* catches "this is not a zlib stream"; the cap stops a damaged       */
        /* stream's output at a set size; the trailer catches a payload that  */
        /* inflated without complaint but produced the wrong bytes.  Skipping */
        /* any one of them leaves a real failure mode undetected.             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData        : The zlib stream.  A null throws               */
        /*                      ArgumentNullException.                        */
        /*     iOffset        : Index of the first byte of the stream.        */
        /*     iLength        : Byte count of the whole stream, header and    */
        /*                      trailer included.                             */
        /*     iMaxOutput     : Largest acceptable decompressed size.  Zero   */
        /*                      or negative uses ZLIB_DEFAULT_MAX_OUTPUT.  A  */
        /*                      caller that knows the exact expected size --  */
        /*                      as a PNG decoder does, from IHDR -- should    */
        /*                      pass it, turning the cap from a backstop into */
        /*                      a real check.                                 */
        /*     arrOut         : Receives the decompressed bytes; null on      */
        /*                      failure.                                      */
        /*     sReason        : Receives "" on success, or the cause.         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool           : true when the stream inflated and its         */
        /*                      checksum matched; false leaves arrOut null,   */
        /*                      sReason saying why.                           */
        /*--------------------------------------------------------------------*/

        public static bool ZLIB_TryInflate(byte[] arrData, int iOffset, int iLength,
                                           int iMaxOutput, out byte[] arrOut, out string sReason)
        {
            byte[] arrBuffer;
            long   lSize;
            int    iCap;
            int    iWritten;
            bool   bOverflow;

            /* Fail closed: both outputs are defined before any test runs. */
            arrOut  = null;
            sReason = "";

            if (arrData == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("arrData");
            }

            if (!Zlib_TryValidateRange(arrData, iOffset, iLength, out sReason))
            {   /* The window does not lie inside the array. */
                return(false);
            }

            if (iMaxOutput > 0)
            {   /* Caller supplied a real expectation; use it as the ceiling. */
                iCap = iMaxOutput;
            }
            else
            {   /* No expectation given; fall back to the generous default. */
                iCap = ZLIB_DEFAULT_MAX_OUTPUT;
            }

            /* The first buffer: four times the compressed input, at least   */
            /* ZLIB_INFLATE_START_BYTES, never more than the cap.  Counted   */
            /* in a long, since four times a large input would wrap.         */
            lSize = 4L * (long)iLength;

            if (lSize < (long)ZLIB_INFLATE_START_BYTES)
            {   /* A small stream: the floor, so most inflate on the first try. */
                lSize = (long)ZLIB_INFLATE_START_BYTES;
            }

            if (lSize > (long)iCap)
            {   /* Never a buffer larger than the output may be. */
                lSize = (long)iCap;
            }

            while (true)
            {   /* One inflate per iteration, into a buffer of lSize bytes. */
                try
                {   /* The buffer, sized by the input and the cap, so   */
                    /* running out of memory for it is answered false   */
                    /* with its size.                                   */
                    arrBuffer = new byte[(int)lSize];
                }
                catch (OutOfMemoryException)
                {   /* No memory for the buffer: refused, saying how large. */
                    sReason = "inflate: no memory for a " + lSize.ToString() + "-byte buffer";
                    return(false);
                }

                if (ZLIB_TryInflateInto(arrData, iOffset, iLength, arrBuffer, 0, arrBuffer.Length,
                                        out iWritten, out bOverflow, out sReason))
                {   /* Inflated and checked.  The caller gets an array of   */
                    /* the output's exact size, the cover's contract for    */
                    /* its existing callers: the buffer itself when the     */
                    /* output filled it, else a copy.                       */
                    if (iWritten == arrBuffer.Length)
                    {   /* Exactly full: the buffer is already the right size. */
                        arrOut = arrBuffer;
                        return(true);
                    }

                    try
                    {   /* Shorter than the buffer: copied out at its size. */
                        arrOut = new byte[iWritten];
                        Array.Copy(arrBuffer, 0, arrOut, 0, iWritten);
                    }
                    catch (OutOfMemoryException)
                    {   /* No memory for the copy: refused, saying how large. */
                        arrOut  = null;
                        sReason = "inflate: no memory for a " + iWritten.ToString() + "-byte copy";
                        return(false);
                    }

                    /* Header valid, size within the cap, checksum matched. */
                    return(true);
                }

                if (!bOverflow)
                {   /* A real failure -- not zlib, bad data, a wrong sum: its   */
                    /* reason stands, and a larger buffer would not help.       */
                    return(false);
                }

                if (lSize >= (long)iCap)
                {   /* The output overflowed a buffer the size of the cap: it   */
                    /* expands past the limit, the damaged stream the cap is    */
                    /* here to stop.  Its words are the ones existing callers   */
                    /* match.                                                   */
                    sReason = "zlib stream expands to more than the " + iCap.ToString() +
                              " byte limit, refusing as a decompression bomb";
                    return(false);
                }

                /* Overflowed a buffer below the cap: twice as large, never      */
                /* past the cap, and the stream inflated again from the start.   */
                lSize = lSize * 2L;

                if (lSize > (long)iCap)
                {   /* The last doubling stops at the cap itself. */
                    lSize = (long)iCap;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* ZLIB_TryInflateInto:                                               */
        /*                                                                    */
        /* Decompresses a complete zlib stream into a buffer the caller       */
        /* passes in, validating the header, the output size and the Adler-32 */
        /* trailer.  It allocates no output: a caller that knows how large    */
        /* the output is -- a PNG decoder does, from IHDR -- or inflates      */
        /* again and again, makes its buffer once.  The buffer is also the    */
        /* cap: a stream that would write past it is refused, so a damaged    */
        /* stream claiming far more output stops at the buffer's end.  The    */
        /* inflate is this library's own (ZINF_clsCodec, transcoded from zlib */
        /* 1.3.1), and its working storage -- the 32 KB window and the code   */
        /* tables -- is made once per thread and reused                       */
        /* (Zlib_EnsureInflateWork), so a steady caller allocates nothing     */
        /* here at all.                                                       */
        /*                                                                    */
        /* A payload that ends early is not refused for that alone: when the  */
        /* input runs out with no further progress possible, the output so    */
        /* far is taken as the whole -- Mono 6.8's input-exhaustion end rule  */
        /* (the file header names it) -- and                                  */
        /* the Adler-32 sum, over every byte that came out, then decides.     */
        /* zlib's own message is the reason for data that is not valid        */
        /* deflate.                                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData      : The zlib stream.  A null throws                 */
        /*                    ArgumentNullException.                          */
        /*     iOffset      : Index of the first byte of the stream.          */
        /*     iLength      : Byte count of the whole stream, header and      */
        /*                    trailer included.                               */
        /*     arrOut       : The caller's buffer.  A null throws, as for     */
        /*                    arrData.                                        */
        /*     iOutOffset   : Where in arrOut the output starts.              */
        /*     iOutCapacity : The most output it may hold; more is refused.   */
        /*     iWritten     : Receives the output's length on success, 0 on   */
        /*                    failure.                                        */
        /*     bOverflow    : Receives true when the only fault was that the  */
        /*                    output would pass iOutCapacity -- a larger      */
        /*                    buffer might succeed -- and false otherwise.    */
        /*     sReason      : Receives "" on success, or the cause.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when the stream inflated into arrOut and   */
        /*                    its checksum matched.  On false the buffer's    */
        /*                    bytes are undefined.                            */
        /*--------------------------------------------------------------------*/

        public static bool ZLIB_TryInflateInto(byte[] arrData, int iOffset, int iLength,
                                               byte[] arrOut, int iOutOffset, int iOutCapacity,
                                               out int iWritten, out bool bOverflow, out string sReason)
        {
            ZINF_clsState stateWork;
            uint          uStoredAdler;
            uint          uActualAdler;
            int           iPayloadStart;
            int           iPayloadLength;
            int           iCount;
            int           iCode;
            int           iBeforeIn;
            int           iBeforeOut;
            bool          bProbing;

            /* Fail closed: every output is defined before any test runs. */
            iWritten  = 0;
            bOverflow = false;
            sReason   = "";

            if (arrData == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("arrData");
            }

            if (arrOut == null)
            {   /* No buffer to inflate into: a missing argument, as above. */
                throw new ArgumentNullException("arrOut");
            }

            if (!Zlib_TryValidateRange(arrData, iOffset, iLength, out sReason))
            {   /* The window does not lie inside the array. */
                return(false);
            }

            if (!Zlib_TryValidateRange(arrOut, iOutOffset, iOutCapacity, out sReason))
            {   /* The output window does not lie inside the caller's buffer. */
                sReason = "inflate output: " + sReason;
                return(false);
            }

            if (iLength < (ZLIB_HEADER_BYTES + ZLIB_ADLER_BYTES))
            {   /* Too short to hold even an empty payload's framing. */
                sReason = "zlib stream is " + iLength.ToString() + " bytes, too short for a 2-byte header and 4-byte trailer";
                return(false);
            }

            if (!Zlib_TryValidateHeader(arrData, iOffset, out sReason))
            {   /* Header is not a zlib header; the check names which field failed. */
                return(false);
            }

            /* The deflate payload sits between the header and the trailer. */
            iPayloadStart  = iOffset + ZLIB_HEADER_BYTES;
            iPayloadLength = iLength - ZLIB_HEADER_BYTES - ZLIB_ADLER_BYTES;

            /* This thread's decode record and storage, made on its first   */
            /* inflate, then reset for this stream and pointed at its       */
            /* payload and the caller's output window.                      */
            Zlib_EnsureInflateWork();
            stateWork = Zlib_stateInflate;
            ZINF_clsCodec.ZINF_ResetState(stateWork, Zlib_arrWindow, ZLIB_INFLATE_WINDOW_BITS,
                                          Zlib_aiCodes, Zlib_arrLens, Zlib_arrWork);
            stateWork.ZINFS_arrIn     = arrData;
            stateWork.ZINFS_iInNext   = iPayloadStart;
            stateWork.ZINFS_iInAvail  = iPayloadLength;
            stateWork.ZINFS_arrOut    = arrOut;
            stateWork.ZINFS_iOutNext  = iOutOffset;
            stateWork.ZINFS_iOutAvail = iOutCapacity;

            /* Nothing inflated yet, and no probe made. */
            iCount   = 0;
            bProbing = false;

            /* Inflate in steps, the caller's buffer the cap DURING the decode:   */
            /* every step writes only into the room left, so a damaged stream     */
            /* stops at the buffer's end instead of expanding first and being     */
            /* measured.                                                          */
            while (true)
            {   /* One inflate step per iteration, or the overflow probe's step. */

                if (!bProbing && (stateWork.ZINFS_iOutAvail == 0))
                {   /* The buffer is full: one more output byte would mean the   */
                    /* stream expands past it, so the next step writes into a    */
                    /* one-byte probe of this thread's -- never past the         */
                    /* caller's window -- and the output so far is all of it.    */
                    stateWork.ZINFS_arrOut    = Zlib_arrProbe;
                    stateWork.ZINFS_iOutNext  = 0;
                    stateWork.ZINFS_iOutAvail = 1;
                    bProbing = true;
                    iCount   = iOutCapacity;
                }

                /* Both counters before the step, so a step that moves neither   */
                /* is seen and the loop cannot spin on a payload cut short.      */
                iBeforeIn  = stateWork.ZINFS_iInAvail;
                iBeforeOut = stateWork.ZINFS_iOutAvail;
                iCode = ZINF_clsCodec.ZINF_Inflate(stateWork, false);

                if ((iCode != ZINF_clsCodec.ZINF_OK) && (iCode != ZINF_clsCodec.ZINF_STREAM_END) &&
                    (iCode != ZINF_clsCodec.ZINF_BUF_ERROR))
                {   /* Not valid deflate: ordinary bad input, not an   */
                    /* overflow to retry.  zlib's code and message.    */
                    if (stateWork.ZINFS_sMsg != null)
                    {   /* The decoder said why. */
                        sReason = "inflate failed: zlib " + iCode.ToString() + ": " + stateWork.ZINFS_sMsg;
                    }
                    else
                    {   /* A code with no message (the window missing: never here). */
                        sReason = "inflate failed: zlib " + iCode.ToString();
                    }
                    return(false);
                }

                if (bProbing && (stateWork.ZINFS_iOutAvail == 0))
                {   /* The probe took a byte: more output than room, the   */
                    /* overflow the caller may retry with a larger         */
                    /* buffer.                                             */
                    bOverflow = true;
                    sReason   = "zlib stream expands to more than the " + iOutCapacity.ToString() +
                                "-byte buffer";
                    return(false);
                }

                if (iCode == ZINF_clsCodec.ZINF_STREAM_END)
                {   /* The final block ended.  Unless the buffer had already   */
                    /* filled (iCount set then), the output is what the room   */
                    /* left untaken says.                                      */
                    if (!bProbing)
                    {   /* Counted from the caller's window. */
                        iCount = iOutCapacity - stateWork.ZINFS_iOutAvail;
                    }
                    break;
                }

                if ((iBeforeIn == stateWork.ZINFS_iInAvail) && (iBeforeOut == stateWork.ZINFS_iOutAvail))
                {   /* A step that made no progress. */
                    if (stateWork.ZINFS_iInAvail == 0)
                    {   /* The input is used up: the end-of-input rule this        */
                        /* function keeps (the header says why) takes the output   */
                        /* so far as the whole; the sum below still decides.       */
                        if (!bProbing)
                        {   /* Counted from the caller's window. */
                            iCount = iOutCapacity - stateWork.ZINFS_iOutAvail;
                        }
                        break;
                    }

                    /* Input left but no step can use it: a refusal, not the end. */
                    sReason = "inflate failed: truncated payload or no progress";
                    return(false);
                }
            }

            /* The trailer is taken as the last four bytes of the stream, big-   */
            /* endian, not from just after the deflate data ended: a stray       */
            /* byte between the two (RFC 1950 puts the sum straight after) is    */
            /* accepted and not looked at.  stb_image's inflate, which PNG's     */
            /* decoder follows, accepts far more -- it stops at the final        */
            /* block and reads no trailer at all -- and the sum below is still   */
            /* tested against every byte that came out, so the output is the     */
            /* one the stream describes.                                         */
            uStoredAdler = ((uint)arrData[iOffset + iLength - 4] << 24) |
                           ((uint)arrData[iOffset + iLength - 3] << 16) |
                           ((uint)arrData[iOffset + iLength - 2] <<  8) |
                            (uint)arrData[iOffset + iLength - 1];

            /* The same sum over what actually came out. */
            uActualAdler = ADLER_clsAdler32.ADLER_Compute(arrOut, iOutOffset, iCount);

            if (uActualAdler != uStoredAdler)
            {   /* Inflated without error but produced the wrong bytes -- the   */
                /* case this checksum is here for.                              */
                sReason = "zlib Adler-32 mismatch: stream says " + uStoredAdler.ToString("X8") +
                          ", data gives " + uActualAdler.ToString("X8");
                return(false);
            }

            /* The output's length, given only now that every check has passed. */
            iWritten = iCount;

            /* Header valid, size within the buffer, checksum matched. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Zlib_EnsureInflateWork:                                            */
        /*                                                                    */
        /* Makes this thread's inflate storage the first time the thread      */
        /* inflates: the decode record, the 32 KB window, the code tables,    */
        /* the code lengths, the sort area and the one-byte probe, about      */
        /* 39 KB in all.  Every later stream on the thread reuses them, which */
        /* is what lets ZLIB_TryInflateInto allocate nothing in steady use.   */
        /* An allocation failure here throws (OutOfMemoryException), as a     */
        /* small fixed allocation does anywhere in the library.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the thread's fields are set; nothing changes when they  */
        /*            already are.                                            */
        /*--------------------------------------------------------------------*/

        private static void Zlib_EnsureInflateWork()
        {
            if (Zlib_stateInflate != null)
            {   /* Made on an earlier inflate of this thread: reused as it is. */
                return;
            }

            /* The storage, each array at the size ZINF_clsCodec's constants   */
            /* name; the record last, since it is the "already made" test.     */
            Zlib_arrWindow    = new byte[1 << ZLIB_INFLATE_WINDOW_BITS];
            Zlib_aiCodes      = new int[ZINF_clsCodec.ZINF_ENOUGH];
            Zlib_arrLens      = new ushort[ZINF_clsCodec.ZINF_LENS_ENTRIES];
            Zlib_arrWork      = new ushort[ZINF_clsCodec.ZINF_WORK_ENTRIES];
            Zlib_arrProbe     = new byte[1];
            Zlib_stateInflate = new ZINF_clsState();
        }

        /*--------------------------------------------------------------------*/
        /* Zlib_EnsureDeflateWork:                                            */
        /*                                                                    */
        /* Makes this thread's deflate storage the first time the thread      */
        /* compresses at a level above 0: the record, the 64 KB window, the   */
        /* two 32 768-entry hash arrays and the 64 KB pending buffer, about   */
        /* 260 KB in all; every later stream on the thread reuses them.  An   */
        /* allocation failure throws OutOfMemoryException, which              */
        /* ZLIB_TryDeflateInto answers as a refusal.                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the thread's fields are set; nothing changes when they  */
        /*            already are.                                            */
        /*--------------------------------------------------------------------*/

        private static void Zlib_EnsureDeflateWork()
        {
            if (Zlib_stateDeflate != null)
            {   /* Made on an earlier deflate of this thread: reused as it is. */
                return;
            }

            /* The storage at ZDEF_clsCodec's sizes; the record last, since   */
            /* it is the "already made" test.                                 */
            Zlib_arrDefWindow  = new byte[ZDEF_clsCodec.ZDEF_WINDOW_BYTES];
            Zlib_arrDefPrev    = new ushort[ZDEF_clsCodec.ZDEF_PREV_ENTRIES];
            Zlib_arrDefHead    = new ushort[ZDEF_clsCodec.ZDEF_HEAD_ENTRIES];
            Zlib_arrDefPending = new byte[ZDEF_clsCodec.ZDEF_PENDING_BYTES];
            Zlib_stateDeflate  = new ZDEF_clsState();
        }

        /*--------------------------------------------------------------------*/
        /* Zlib_TryValidateHeader:                                            */
        /*                                                                    */
        /* Checks the two header bytes: the compression method, the window    */
        /* size (CINFO, which RFC 1950 section 2.2 caps at 7, a 32K window,   */
        /* and section 2.3 has a decompressor check), the multiple-of-31      */
        /* check, and the preset-dictionary flag.                             */
        /*                                                                    */
        /* FDICT is REFUSED rather than handled.  A preset dictionary means   */
        /* the stream can only be decoded by someone holding the same         */
        /* dictionary, which is not something PNG ever uses and not something */
        /* this library can supply.  Refusing with a clear reason beats       */
        /* attempting it and producing wrong pixels.                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer holding the stream.                          */
        /*     iOffset  : Index of the CMF byte.                              */
        /*     sReason  : Receives "" when the header is valid, or which      */
        /*                field failed.                                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the header is a usable zlib header.       */
        /*--------------------------------------------------------------------*/

        private static bool Zlib_TryValidateHeader(byte[] arrData, int iOffset, out string sReason)
        {
            int iCmf;
            int iFlg;

            /* Clear until a test below names the field that failed. */
            sReason = "";

            /* The two bytes; the caller has tested the stream is long enough. */
            iCmf = (int)arrData[iOffset];
            iFlg = (int)arrData[iOffset + 1];

            if ((iCmf & 0x0F) != ZLIB_CM_DEFLATE)
            {   /* CM is not 8, so this is not deflate and RFC 1950 defines nothing else. */
                sReason = "zlib compression method " + (iCmf & 0x0F).ToString() + " is not deflate";
                return(false);
            }

            if ((iCmf >> 4) > ZLIB_CINFO_32K)
            {   /* CINFO above 7 declares a window past 32K, which RFC 1950     */
                /* section 2.2 does not allow; refused, as section 2.3 has a    */
                /* decompressor do, rather than inflated as if it were legal.   */
                sReason = "zlib window size field " + (iCmf >> 4).ToString() +
                          " is above " + ZLIB_CINFO_32K.ToString() + " (a 32K window), which RFC 1950 does not allow";
                return(false);
            }

            if (((iCmf * 256) + iFlg) % ZLIB_CHECK_MODULUS != 0)
            {   /* The header's own consistency check failed -- usually means this is not a zlib stream at all. */
                sReason = "zlib header check failed: " + iCmf.ToString("X2") + iFlg.ToString("X2") +
                          " is not a multiple of 31";
                return(false);
            }

            if ((iFlg & ZLIB_FDICT_BIT) != 0)
            {   /* A preset dictionary we do not have and PNG never uses. */
                sReason = "zlib stream requires a preset dictionary, which is not supported";
                return(false);
            }

            /* Method, check bits and flags are all acceptable. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Zlib_ComputeFcheck:                                                */
        /*                                                                    */
        /* Finds the five-bit FCHECK value that makes the two header bytes a  */
        /* multiple of 31.                                                    */
        /*                                                                    */
        /* Computed by search rather than by arithmetic.  A closed form       */
        /* exists -- (31 - (CMF * 256 + FLG) % 31) % 31, FLG's low five bits  */
        /* being clear -- but the search runs at most 31 iterations once per  */
        /* compressed stream, and being able to see that it tests the actual  */
        /* condition is worth more here than the microseconds.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iCmf      : The finished CMF byte.                             */
        /*     iFlgBase  : FLG with its FLEVEL and FDICT fields in place and  */
        /*                 FCHECK zero.                                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int       : The FCHECK bits, 0 to 30, to OR into FLG.          */
        /*--------------------------------------------------------------------*/

        private static int Zlib_ComputeFcheck(int iCmf, int iFlgBase)
        {
            int i;

            /* There is exactly one matching residue among these candidates. */
            for (i = 0; i < ZLIB_CHECK_MODULUS; i++)
            {   /* Try each candidate against the real condition. */
                if ((((iCmf * 256) + (iFlgBase | i)) % ZLIB_CHECK_MODULUS) == 0)
                {   /* This value makes the header pass its own check. */
                    return(i);
                }
            }

            /* Unreachable: i takes all 31 values in the low five bits, which   */
            /* iFlgBase leaves clear, so the sum meets every residue once.      */
            /* Returning 0 rather than throwing keeps the encoder alive if      */
            /* that reasoning is ever wrong, and the resulting stream would     */
            /* fail its own header check at the first decoder that reads it.    */
            return(0);
        }

        /*--------------------------------------------------------------------*/
        /* Zlib_TryStoreBlocksInto:                                           */
        /*                                                                    */
        /* A raw deflate payload of STORED blocks (RFC 1951 section 3.2.4):   */
        /* the input copied as it is, in blocks of at most ZLIB_STORED_MAX    */
        /* bytes, each behind its five-byte header, written into the room     */
        /* ZLIB_TryDeflateInto leaves for the payload in the caller's buffer. */
        /* This is level 0's whole payload, written here because the          */
        /* transcoded compressor has no stored level, and so a stored stream  */
        /* does not depend on what zlib does with a requested stored mode.    */
        /*                                                                    */
        /* An empty input still makes one block, a final one of length 0,     */
        /* since a deflate stream must end with a block whose BFINAL is set.  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData      : Bytes to store; ZLIB_TryDeflateInto has checked */
        /*                    the window.                                     */
        /*     iOffset      : Index of the first byte.                        */
        /*     iLength      : Count of bytes, zero allowed.                   */
        /*     arrOut       : The caller's buffer, its window checked too.    */
        /*     iOutOffset   : Where the payload starts in it.                 */
        /*     iOutCapacity : The room the payload may take.                  */
        /*     iWritten     : Receives the payload's length; 0 on failure.    */
        /*     sReason      : Receives "" on success, or why it failed.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when the payload is in arrOut; false when  */
        /*                    headers and data together would pass the room.  */
        /*--------------------------------------------------------------------*/

        private static bool Zlib_TryStoreBlocksInto(byte[] arrData, int iOffset, int iLength,
                                                    byte[] arrOut, int iOutOffset, int iOutCapacity,
                                                    out int iWritten, out string sReason)
        {
            long lBlocks;
            long lTotal;
            int  iPos;
            int  iDone;
            int  iChunk;

            /* Fail closed: both outputs are defined before any test runs. */
            iWritten = 0;
            sReason  = "";

            /* How many blocks: one per ZLIB_STORED_MAX bytes, rounded up,   */
            /* and one for an empty input.  Worked in long, since an input   */
            /* near int's limit plus five bytes a block would wrap.          */
            lBlocks = ((long)iLength + ZLIB_STORED_MAX - 1) / ZLIB_STORED_MAX;

            if (lBlocks == 0)
            {   /* Nothing to store: the one empty final block. */
                lBlocks = 1;
            }

            /* The payload's size: every byte of the input plus each block's   */
            /* header, which must fit the room the caller's buffer leaves.     */
            lTotal = (long)iLength + lBlocks * ZLIB_STORED_HEADER_BYTES;

            if (lTotal > (long)iOutCapacity)
            {   /* Too large for the room: refused with the size it would need. */
                sReason = "a stored stream of " + lTotal.ToString() + " bytes does not fit the " +
                          iOutCapacity.ToString() + " bytes of room for it";
                return(false);
            }

            /* Writing starts at the room's first byte, nothing stored yet. */
            iPos  = iOutOffset;
            iDone = 0;

            /* The blocks in order; a do loop, so an empty input still gets   */
            /* its one block.                                                 */
            do
            {   /* One stored block per iteration: its header, then its bytes. */

                /* This block's share: what is left, at most ZLIB_STORED_MAX. */
                iChunk = iLength - iDone;

                if (iChunk > ZLIB_STORED_MAX)
                {   /* More than one block's worth left: this one takes the most it can. */
                    iChunk = ZLIB_STORED_MAX;
                }

                /* The header byte: BFINAL in bit 0 and BTYPE 00 (stored) in    */
                /* bits 1 and 2.  Every block here starts on a byte boundary,   */
                /* and a stored block's LEN must, so the five bits above        */
                /* BTYPE are the padding RFC 1951 section 3.2.4 has the         */
                /* reader skip, written 0.                                      */
                if (iDone + iChunk == iLength)
                {   /* This block takes the last byte (or is the empty one): BFINAL set. */
                    arrOut[iPos] = (byte)ZLIB_STORED_FINAL;
                }
                else
                {   /* More blocks follow: BFINAL clear. */
                    arrOut[iPos] = (byte)ZLIB_STORED_MORE;
                }

                /* LEN and its one's complement NLEN, each least-significant    */
                /* byte first, as RFC 1951 section 3.1 stores every             */
                /* multi-byte number, then the bytes themselves, and both       */
                /* counts on past them.  ~iChunk is negative, but C#'s shift    */
                /* of it is arithmetic and the mask keeps the same low bytes.   */
                arrOut[iPos + 1] = (byte)(iChunk & 0xFF);
                arrOut[iPos + 2] = (byte)((iChunk >> 8) & 0xFF);
                arrOut[iPos + 3] = (byte)(~iChunk & 0xFF);
                arrOut[iPos + 4] = (byte)((~iChunk >> 8) & 0xFF);
                Array.Copy(arrData, iOffset + iDone, arrOut, iPos + ZLIB_STORED_HEADER_BYTES, iChunk);
                iPos  = iPos + ZLIB_STORED_HEADER_BYTES + iChunk;
                iDone = iDone + iChunk;
            }
            while (iDone < iLength);

            /* The payload's length: from the room's start to the last block's end. */
            iWritten = iPos - iOutOffset;

            /* The stored payload, ready for ZLIB_TryDeflateInto's header and trailer. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Zlib_MapLevel:                                                     */
        /*                                                                    */
        /* Maps a conventional zlib effort level, 1 to 9, onto the two zlib   */
        /* levels the library compresses at.  Level 0 never reaches it: its   */
        /* stored blocks are written by Zlib_TryStoreBlocksInto.              */
        /*                                                                    */
        /* The lossy mapping is harmless: the level affects only how small    */
        /* the output is, never whether it decodes.  Accepting 1 to 9 anyway  */
        /* keeps the public option field familiar to anyone who has used      */
        /* zlib.                                                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iLevel  : 1 to 9; values above are taken as 9.                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int : zlib level 1 (Z_BEST_SPEED, the fast compressor) for 1   */
        /*           and 2; level 6 (Z_DEFAULT_COMPRESSION, lazy matching)    */
        /*           for everything above.                                    */
        /*--------------------------------------------------------------------*/

        private static int Zlib_MapLevel(int iLevel)
        {
            if (iLevel <= 2)
            {   /* The fast end of the scale. */
                return(1);
            }

            /* Everything from 3 upward, including zlib's default 6 and its   */
            /* maximum 9, at zlib's default effort.                           */
            return(6);
        }

        /*--------------------------------------------------------------------*/
        /* Zlib_MapFlevel:                                                    */
        /*                                                                    */
        /* Maps the same 0-to-9 level onto the two-bit FLEVEL hint in the     */
        /* header, which says what was asked for.  Level 0's is true, its     */
        /* blocks being stored by this file; for 1 to 9 the compressor runs   */
        /* at one of two efforts (Zlib_MapLevel), so the hint can name an     */
        /* effort a little off the one spent.  RFC 1950                       */
        /* section 2.2 makes FLEVEL informational: it is never needed to      */
        /* decompress.                                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iLevel  : 0 to 9.                                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : One of the ZLIB_FLEVEL_* values.                     */
        /*--------------------------------------------------------------------*/

        private static int Zlib_MapFlevel(int iLevel)
        {
            if (iLevel <= 0)
            {   /* Stored: the fastest possible, since nothing is compressed. */
                return(ZLIB_FLEVEL_FASTEST);
            }

            if (iLevel <= 2)
            {   /* Fast. */
                return(ZLIB_FLEVEL_FAST);
            }

            if (iLevel <= 6)
            {   /* zlib's own default sits at 6, so this is the default band. */
                return(ZLIB_FLEVEL_DEFAULT);
            }

            /* 7 and above: maximum compression. */
            return(ZLIB_FLEVEL_MAXIMUM);
        }

        /*--------------------------------------------------------------------*/
        /* Zlib_TryValidateRange:                                             */
        /*                                                                    */
        /* Checks an (array, offset, length) window, with the same long       */
        /* arithmetic used everywhere else a caller-supplied offset and       */
        /* length are added -- in int, the sum can wrap and pass a bounds     */
        /* test that should have failed.                                      */
        /*                                                                    */
        /* Local rather than calling IMGDEC_TryValidateWindow, because that   */
        /* one requires at least one byte and a zero-length deflate input is  */
        /* legitimate: compressing nothing produces a valid empty stream.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer the window refers into; never null here,     */
        /*                every caller having thrown for a null first.        */
        /*     iOffset  : Index of the first byte.                            */
        /*     iLength  : Byte count; zero is accepted here.                  */
        /*     sReason  : Receives "" when sound, or what is wrong.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the window lies inside the array.         */
        /*--------------------------------------------------------------------*/

        private static bool Zlib_TryValidateRange(byte[] arrData, int iOffset, int iLength,
                                                  out string sReason)
        {
            /* Clear until a test below finds the window wrong. */
            sReason = "";

            if (iOffset < 0)
            {   /* A negative start cannot refer into any array. */
                sReason = "offset " + iOffset.ToString() + " is negative";
                return(false);
            }

            if (iLength < 0)
            {   /* Negative length is meaningless; zero is fine. */
                sReason = "length " + iLength.ToString() + " is negative";
                return(false);
            }

            if (((long)iOffset + (long)iLength) > (long)arrData.Length)
            {   /* The window runs past the end of the array. */
                sReason = "offset " + iOffset.ToString() + " plus length " + iLength.ToString() +
                          " runs past the end of a " + arrData.Length.ToString() + " byte buffer";
                return(false);
            }

            /* The window lies wholly inside the array. */
            return(true);
        }
    }
}
