/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* ImageDecoderDispatch.cs -- format sniffing and dispatch         (IMGDEC_)  */
/*----------------------------------------------------------------------------*/
/* The format-agnostic front door.  A consumer that holds "some thumbnail"    */
/* and does not know or care what it is calls IMGDEC_TryDecodeAny and gets an */
/* IMG_clsBuffer back; a caller that needs only the format -- a thumbnail     */
/* extractor choosing a file name, say -- asks IMGDEC_TrySniffFormat.  The    */
/* window validator here also serves every codec; IMGDEC_FormatName is public */
/* surface for callers outside the library, none inside it.                   */
/*                                                                            */
/* SNIFFING IS BY MAGIC BYTES ONLY, NEVER BY FILE EXTENSION.  Extensions do   */
/* not exist inside a base64 blob, and where they do exist they are a claim   */
/* by whoever named the file rather than a fact about its contents.  Every    */
/* format this library handles carries a signature in its first few bytes --  */
/* strong for PNG's eight, weak for BMP's two -- so there is no reason to     */
/* trust anything weaker.  A match only names the candidate codec: whether    */
/* the bytes really are that format is the codec's to establish as it         */
/* decodes.                                                                   */
/*                                                                            */
/* SIGNATURES ARE TESTED LONGEST FIRST.  BMP's is only the two ASCII bytes    */
/* "BM", which is weak enough that some other format's payload could begin    */
/* with it by chance; PNG's is eight bytes chosen by its designers to survive */
/* exactly this kind of confusion.  Testing the strong signatures first means */
/* a weak one can only match when nothing better did.                         */
/*                                                                            */
/* EVERY BRANCH OF IMGDEC_TryDecodeAny CALLS A REAL CODEC, so any refusal a   */
/* caller sees from a format this recognises comes from that codec.  THE      */
/* BUFFER FORM, IMGDEC_TryMeasureDecodeAny and IMGDEC_TryDecodeAnyInto,       */
/* routes the same way to each codec's own buffer form, into the caller's     */
/* picture, its working storage from four scratch buffers the caller made by  */
/* element type -- the largest piece of each type, since a C# array cannot be */
/* carved, the rest held per thread (the Into's header says which).           */
/*                                                                            */
/* THIS FILE ALSO OWNS INPUT-WINDOW VALIDATION.  Every public decode entry    */
/* point takes an (array, offset, length) window rather than a whole array,   */
/* so a caller with a thumbnail embedded in a larger gcode buffer need not    */
/* copy it out first.  The bounds checking for that window is identical for   */
/* every codec, so it lives here once, at the format-agnostic layer where     */
/* input-shape concerns belong, rather than five times over.                  */
/*                                                                            */
/* PORTABILITY: nothing here is Windows-specific, and nothing in this library */
/* is -- that constraint is the reason it exists.                             */
/*----------------------------------------------------------------------------*/

/* The framework: ArgumentNullException, which the window check throws   */
/* for a null buffer (a caller's own bug); OutOfMemoryException, which   */
/* the buffer form catches; and ThreadStatic, which its held pieces      */
/* carry.                                                                */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* IMGDEC_clsDispatch:                                                    */
    /* Static-only.  Identifies an image format from its leading bytes and    */
    /* routes a decode to the codec that owns it.  Holds no shared state --   */
    /* the buffer form's own pieces are held per thread -- so it is safe to   */
    /* call from several threads at once.                                     */
    /*------------------------------------------------------------------------*/

    public static class IMGDEC_clsDispatch
    {
        /*--------------------------------------------------------------------*/
        /* Format identifiers returned by IMGDEC_TrySniffFormat.  Plain int   */
        /* constants rather than an enum, to stay consistent with the rest of */
        /* the library's C-shaped surface and to keep the values stable if a  */
        /* format is ever added in the middle of the list.                    */
        /*--------------------------------------------------------------------*/

        public const int IMGDEC_FORMAT_UNKNOWN = 0;      // no signature matched
        public const int IMGDEC_FORMAT_PNG     = 1;      // Portable Network Graphics
        public const int IMGDEC_FORMAT_JPEG    = 2;      // JFIF / EXIF JPEG
        public const int IMGDEC_FORMAT_BMP     = 3;      // Windows / OS-2 device-independent bitmap
        public const int IMGDEC_FORMAT_QOI     = 4;      // Quite OK Image
        public const int IMGDEC_FORMAT_GIF     = 5;      // Graphics Interchange Format, 87a or 89a

        /*--------------------------------------------------------------------*/
        /* The signatures themselves.                                         */
        /*                                                                    */
        /* PNG's eight bytes are the most carefully designed of the set (RFC  */
        /* 2083 section 12.11): the high bit in 0x89 detects a transport that */
        /* cleared it, the next three name the format, the CR-LF pair catches */
        /* a transfer that altered newlines, the 0x1A stops file display      */
        /* under MS-DOS, and the trailing LF catches the inverse conversion.  */
        /* It is worth knowing that this is deliberate rather than arbitrary, */
        /* because it is why PNG is tested first and trusted most.            */
        /*--------------------------------------------------------------------*/

        private static readonly byte[] IMGDEC_arrMagicPng =
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };   // \x89 P N G CR LF SUB LF

        private static readonly byte[] IMGDEC_arrMagicGif87 =
            new byte[] { 0x47, 0x49, 0x46, 0x38, 0x37, 0x61 };               // "GIF87a", the 1987 revision

        private static readonly byte[] IMGDEC_arrMagicGif89 =
            new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 };               // "GIF89a", adds transparency and animation

        private static readonly byte[] IMGDEC_arrMagicQoi =
            new byte[] { 0x71, 0x6F, 0x69, 0x66 };                           // "qoif"

        private static readonly byte[] IMGDEC_arrMagicJpeg =
            new byte[] { 0xFF, 0xD8, 0xFF };                                 // SOI marker, then the first segment's marker prefix

        private static readonly byte[] IMGDEC_arrMagicBmp =
            new byte[] { 0x42, 0x4D };                                       // "BM" -- only two bytes, so tested last

        /*--------------------------------------------------------------------*/
        /* Imgdec_clsPlan:                                                    */
        /* What a buffered decode of one file needs, worked out once from its */
        /* format and its codec's own measure: the picture's shape, each      */
        /* piece of the codec's working storage whose size the file decides,  */
        /* and the totals the four scratch buffers must hold, by element      */
        /* type.  The measure hands back the totals; the Into checks them and */
        /* hands the pieces out.  A small record made per call, as the        */
        /* library's other small records are.                                 */
        /*--------------------------------------------------------------------*/

        private sealed class Imgdec_clsPlan
        {
            public int  IMGDECP_iFormat;              // the IMGDEC_FORMAT_* value the sniff found
            public int  IMGDECP_iWidth;               // the picture's width
            public int  IMGDECP_iHeight;              // its height
            public int  IMGDECP_iChannels;            // its channels, the codec's own answer (GIF: 4, RGBA)
            public int  IMGDECP_iBitsPerSample;       // IMG_BITS_8, or IMG_BITS_16 for a 16-bit PNG
            public int  IMGDECP_iPngIdat;             // PNG: the joined compressed stream's bytes
            public int  IMGDECP_iPngRaw;              // PNG: the inflated scanlines' bytes
            public int  IMGDECP_iPngStage;            // PNG: staging samples in the picture's width (bytes at 8 bits, ushorts at 16), or 0
            public int  IMGDECP_iPngWork;             // PNG: the unfilter's two-row workspace bytes
            public int  IMGDECP_iPngPass;             // PNG: an interlaced file's pass-buffer samples (bytes at 8 bits, ushorts at 16), or 0
            public int  IMGDECP_iJpegCoefficients;    // JPEG: the stores' coefficient samples (shorts)
            public int  IMGDECP_iJpegDecoded;         // JPEG: the stores' decoded bytes
            public int  IMGDECP_iJpegPlanes;          // JPEG: the component planes' bytes
            public int  IMGDECP_iJpegLines;           // JPEG: the expanded rows' bytes
            public long IMGDECP_lBytes;               // bytes the byte scratch must hold (every byte piece, taken or held)
            public long IMGDECP_lShorts;              // shorts the short scratch must hold
            public long IMGDECP_lUShorts;             // unsigned shorts the unsigned short scratch must hold
            public long IMGDECP_lInts;                // ints the int scratch must hold
        }

        /*--------------------------------------------------------------------*/
        /* The pieces IMGDEC_TryDecodeAnyInto cannot take from the caller's   */
        /* scratch -- documentation table.  A C# array cannot be carved from  */
        /* the middle of another, so each scratch buffer carries ONE piece    */
        /* of its element type (the largest the codec wants, so the caller's  */
        /* memory does the heaviest work) and every other piece is held here, */
        /* made the first time a thread needs it and grown only when a later  */
        /* file needs more, so once a thread has met its largest file the     */
        /* dispatch allocates nothing of its own (the codec's small records,  */
        /* a PNG's palette table among them, aside).  Per thread, so two      */
        /* threads never share one.                                           */
        /*--------------------------------------------------------------------*/

        [ThreadStatic] private static byte[] Imgdec_arrPieceA;        // PNG's compressed stream, GIF's history, JPEG's decoded bytes
        [ThreadStatic] private static byte[] Imgdec_arrPieceB;        // PNG's 8-bit staging, JPEG's expanded rows
        [ThreadStatic] private static byte[] Imgdec_arrPngWork;       // PNG's two-row unfilter workspace
        [ThreadStatic] private static byte[] Imgdec_arrPngPass8;      // an interlaced PNG's pass buffer, 1 to 8 bits
        [ThreadStatic] private static ushort[] Imgdec_arrPngPass16;   // an interlaced PNG's pass buffer, 16 bits
        [ThreadStatic] private static byte[] Imgdec_arrGifGlobal;     // GIF's global color table, GIF_DECODE_PALETTE_BYTES
        [ThreadStatic] private static byte[] Imgdec_arrGifLocal;      // GIF's local color table, GIF_DECODE_PALETTE_BYTES
        [ThreadStatic] private static byte[] Imgdec_arrGifFirst;      // GIF's first-character table, GIF_LZW_MAX_CODES
        [ThreadStatic] private static byte[] Imgdec_arrGifSuffix;     // GIF's suffix table, GIF_LZW_MAX_CODES
        [ThreadStatic] private static byte[] Imgdec_arrGifEmit;       // GIF's emit stack, GIF_LZW_MAX_CODES

        /*---------------------------------------------------------------------*/
        /* IMGDEC_TryValidateWindow:                                           */
        /*                                                                     */
        /* Checks that an (array, offset, length) triple describes a range     */
        /* that actually lies inside the array, before any codec indexes into  */
        /* it.  Shared by every decode entry point in the library.             */
        /*                                                                     */
        /* The addition offset + length is done in LONG arithmetic on purpose. */
        /* Written in int, a large offset plus a large length can overflow to  */
        /* a small or negative number, and the obvious bounds test then        */
        /* PASSES on a window that runs far off the end of the array.  That    */
        /* is a classic and entirely silent way to turn a bounds check into a  */
        /* buffer overrun, and a decoder meets malformed input as a matter of  */
        /* course.                                                             */
        /*                                                                     */
        /* A null array is treated as a caller bug and throws, matching the    */
        /* rest of the library: bad IMAGE DATA earns a reason string, but a    */
        /* missing argument is a programming error and is not the caller's to  */
        /* recover from.                                                       */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrData  : Buffer the window refers into.  A null throws        */
        /*                ArgumentNullException, as above.                     */
        /*     iOffset  : Index of the first byte of the window.               */
        /*     iLength  : Number of bytes in the window.                       */
        /*     sReason  : Receives "" when the window is sound, or a short     */
        /*                description of what is wrong with it.                */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool     : true when the window lies wholly inside arrData and  */
        /*                holds at least one byte; false otherwise.            */
        /*---------------------------------------------------------------------*/

        public static bool IMGDEC_TryValidateWindow(byte[] arrData, int iOffset, int iLength,
                                                    out string sReason)
        {
            /* Clear until a test below finds the window wrong. */
            sReason = "";

            if (arrData == null)
            {   /* Missing argument, not malformed data -- this is a caller bug and raises. */
                throw new ArgumentNullException("arrData");
            }

            if (iOffset < 0)
            {   /* A negative start index cannot refer into any array. */
                sReason = "window offset " + iOffset.ToString() + " is negative";
                return(false);
            }

            if (iLength < 1)
            {   /* An empty window holds no image, so there is nothing any codec could do with it. */
                sReason = "window length " + iLength.ToString() + " is not at least 1";
                return(false);
            }

            /* Long arithmetic deliberately: see the overflow note above. */
            if (((long)iOffset + (long)iLength) > (long)arrData.Length)
            {   /* The window runs past the end of the array it claims to sit inside. */
                sReason = "window offset " + iOffset.ToString() + " plus length " + iLength.ToString() +
                          " runs past the end of a " + arrData.Length.ToString() + " byte buffer";
                return(false);
            }

            /* The window starts inside the array, holds at least one byte,   */
            /* and ends at or before the final byte: safe for a codec to      */
            /* index across.                                                  */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* IMGDEC_TrySniffFormat:                                             */
        /*                                                                    */
        /* Identifies which of the library's five formats a window of bytes   */
        /* holds, by matching the leading bytes against each format's         */
        /* signature.  Does not decode anything and does not validate the     */
        /* body -- a file can sniff as PNG and still be corrupt two bytes     */
        /* later, and reporting that is the decoder's job, not this one's.    */
        /*                                                                    */
        /* Signatures are tested longest and strongest first, so BMP's        */
        /* two-byte "BM" can only win when no better-evidenced format did.    */
        /*                                                                    */
        /* Returning false with IMGDEC_FORMAT_UNKNOWN is a NORMAL outcome,    */
        /* not an error: it means "this is not one of the five", which is a   */
        /* perfectly ordinary thing for a caller to be told about arbitrary   */
        /* input.                                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData     : Buffer holding the image.  A null throws         */
        /*                   ArgumentNullException, from the window check.    */
        /*     iOffset     : Index of the image's first byte.                 */
        /*     iLength     : Number of bytes available from iOffset.          */
        /*     iFormatOut  : Receives an IMGDEC_FORMAT_* value.  Set to       */
        /*                   IMGDEC_FORMAT_UNKNOWN on every failure path, so  */
        /*                   a caller that ignores the bool still reads       */
        /*                   something meaningful.                            */
        /*     sReason     : Receives "" on a match, or why no match was      */
        /*                   found.                                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when a signature matched; false when the    */
        /*                   window is unusable or matches nothing known.     */
        /*--------------------------------------------------------------------*/

        public static bool IMGDEC_TrySniffFormat(byte[] arrData, int iOffset, int iLength,
                                                 out int iFormatOut, out string sReason)
        {
            /* Fail closed: both out parameters carry a defined value before   */
            /* any test runs.                                                  */
            iFormatOut = IMGDEC_FORMAT_UNKNOWN;
            sReason    = "";

            if (!IMGDEC_TryValidateWindow(arrData, iOffset, iLength, out sReason))
            {   /* The window itself is unusable; pass the window's own reason straight up. */
                return(false);
            }

            if (Imgdec_MatchesMagic(arrData, iOffset, iLength, IMGDEC_arrMagicPng))
            {   /* Eight-byte PNG signature: the strongest evidence any of these formats offers. */
                iFormatOut = IMGDEC_FORMAT_PNG;
                return(true);
            }

            if (Imgdec_MatchesMagic(arrData, iOffset, iLength, IMGDEC_arrMagicGif87) ||
                Imgdec_MatchesMagic(arrData, iOffset, iLength, IMGDEC_arrMagicGif89))
            {   /* Either GIF revision: both go to one codec, so the sniffer need not say which. */
                iFormatOut = IMGDEC_FORMAT_GIF;
                return(true);
            }

            if (Imgdec_MatchesMagic(arrData, iOffset, iLength, IMGDEC_arrMagicQoi))
            {   /* Four-byte "qoif" header tag. */
                iFormatOut = IMGDEC_FORMAT_QOI;
                return(true);
            }

            if (Imgdec_MatchesMagic(arrData, iOffset, iLength, IMGDEC_arrMagicJpeg))
            {   /* SOI followed by the next marker's 0xFF prefix -- three bytes, and reliable in practice. */
                iFormatOut = IMGDEC_FORMAT_JPEG;
                return(true);
            }

            if (Imgdec_MatchesMagic(arrData, iOffset, iLength, IMGDEC_arrMagicBmp))
            {   /* Weakest signature in the set, so it is only reached once every other test failed. */
                iFormatOut = IMGDEC_FORMAT_BMP;
                return(true);
            }

            /* Nothing matched.  This is an ordinary answer about arbitrary   */
            /* input, not a malfunction, and the caller is told so plainly.   */
            sReason = "no known image signature at the start of the window";
            return(false);
        }

        /*--------------------------------------------------------------------*/
        /* IMGDEC_TryDecodeAny:                                               */
        /*                                                                    */
        /* Sniffs the format and hands the window to whichever codec owns it, */
        /* so a consumer holding an unidentified image never has to switch on */
        /* the format itself.                                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer holding the image.  A null throws            */
        /*                ArgumentNullException, from the window check.       */
        /*     iOffset  : Index of the image's first byte.                    */
        /*     iLength  : Number of bytes available from iOffset.             */
        /*     imgOut   : Receives the decoded image on success, null on any  */
        /*                failure.                                            */
        /*     sReason  : Receives "" on success, or the cause of failure --  */
        /*                the sniffer's or the codec's.                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when imgOut holds a decoded image.             */
        /*--------------------------------------------------------------------*/

        public static bool IMGDEC_TryDecodeAny(byte[] arrData, int iOffset, int iLength,
                                               out IMG_clsBuffer imgOut, out string sReason)
        {
            int iFormat;

            /* Fail closed: both outputs are defined before any test runs. */
            imgOut  = null;
            sReason = "";

            if (!IMGDEC_TrySniffFormat(arrData, iOffset, iLength, out iFormat, out sReason))
            {   /* Unusable window, or nothing we recognise; the sniffer's reason is already the right one. */
                return(false);
            }

            if (iFormat == IMGDEC_FORMAT_PNG)
            {   /* Recognised as PNG: PngCodec.cs takes it from here, and any   */
                /* refusal is its own.                                          */
                return(PNG_clsCodec.PNG_TryDecode(arrData, iOffset, iLength, out imgOut, out sReason));
            }

            if (iFormat == IMGDEC_FORMAT_QOI)
            {   /* Recognised as QOI.  The codec re-checks the magic itself   */
                /* rather than trusting the sniff, so that it can also be     */
                /* called directly without going through here.                */
                return(QOI_clsCodec.QOI_TryDecode(arrData, iOffset, iLength, out imgOut, out sReason));
            }

            if (iFormat == IMGDEC_FORMAT_BMP)
            {   /* Recognised as BMP: BmpCodec.cs takes it from here. */
                return(BMP_clsCodec.BMP_TryDecode(arrData, iOffset, iLength, out imgOut, out sReason));
            }

            if (iFormat == IMGDEC_FORMAT_JPEG)
            {   /* Recognised as JPEG: JpegCodec.cs takes it from here. */
                return(JPEG_clsCodec.JPEG_TryDecode(arrData, iOffset, iLength, out imgOut, out sReason));
            }

            if (iFormat == IMGDEC_FORMAT_GIF)
            {   /* Recognised as GIF.  AN ANIMATED GIF COMES BACK AS ITS FIRST   */
                /* FRAME here, because this call returns one IMG_clsBuffer; a    */
                /* caller wanting the animation calls GIF_TryDecodeFrames.       */
                return(GIF_clsCodec.GIF_TryDecode(arrData, iOffset, iLength, out imgOut, out sReason));
            }

            /* Unreachable while the sniffer only ever returns true for the     */
            /* five formats above, but written out rather than assumed: if a    */
            /* sixth format is added to the sniffer and its branch is missed    */
            /* here, this says so instead of silently returning a null image.   */
            sReason = "format identifier " + iFormat.ToString() + " has no decoder branch in IMGDEC_TryDecodeAny";
            return(false);
        }

        /*--------------------------------------------------------------------*/
        /* IMGDEC_TryMeasureDecodeAny:                                        */
        /*                                                                    */
        /* The dispatch's buffer form, first half: what a decode of this file */
        /* needs, whatever its format -- the format itself, the picture's     */
        /* shape, and four scratch counts, one per element type.  A caller    */
        /* decoding many images of mixed formats makes the four scratch       */
        /* buffers once at the largest counts it meets and reuses them with   */
        /* IMGDEC_TryDecodeAnyInto.                                           */
        /*                                                                    */
        /* THE COUNTS HOLD EVERY PIECE the file's codec wants, as if each     */
        /* were taken from the four buffers.  The decode uses the largest     */
        /* piece of each element type from them and holds the rest itself     */
        /* (the Into's header says which), and a JPEG's unsigned short and    */
        /* int counts -- its table arrays -- go unused here, where the tables */
        /* live in the codec's own table object.  So the counts are an upper  */
        /* bound on what the decode takes from the caller.                    */
        /*                                                                    */
        /* Its refusals are the sniffer's and then the codec measure's own,   */
        /* in their words; and a total past the largest array.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData         : Buffer holding the image.  A null throws     */
        /*                       ArgumentNullException, from the window       */
        /*                       check.                                       */
        /*     iOffset         : Index of the image's first byte.             */
        /*     iLength         : Number of bytes available from iOffset.      */
        /*     iFormatOut      : Receives the IMGDEC_FORMAT_* value.          */
        /*     iWidthOut       : Receives the picture's width.                */
        /*     iHeightOut      : Receives its height.                         */
        /*     iChannelsOut    : Receives its channels (a GIF's 4, RGBA).     */
        /*     iBitsOut        : Receives IMG_BITS_8 or IMG_BITS_16.          */
        /*     iByteScratchOut : Receives the bytes the byte scratch must     */
        /*                       hold.                                        */
        /*     iShortScratchOut  : Receives the shorts the short scratch must */
        /*                         hold.                                      */
        /*     iUShortScratchOut : Receives the unsigned shorts the unsigned  */
        /*                         short scratch must hold.                   */
        /*     iIntScratchOut    : Receives the ints the int scratch must     */
        /*                         hold.                                      */
        /*     sReason         : Receives "" on success, or the cause.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when every output is set; false leaves every one   */
        /*            zero.                                                   */
        /*--------------------------------------------------------------------*/

        public static bool IMGDEC_TryMeasureDecodeAny(byte[] arrData, int iOffset, int iLength,
                                                      out int iFormatOut, out int iWidthOut,
                                                      out int iHeightOut, out int iChannelsOut,
                                                      out int iBitsOut, out int iByteScratchOut,
                                                      out int iShortScratchOut, out int iUShortScratchOut,
                                                      out int iIntScratchOut, out string sReason)
        {
            Imgdec_clsPlan plnUse;

            /* Nothing measured until the plan below is made. */
            iFormatOut        = IMGDEC_FORMAT_UNKNOWN;
            iWidthOut         = 0;
            iHeightOut        = 0;
            iChannelsOut      = 0;
            iBitsOut          = 0;
            iByteScratchOut   = 0;
            iShortScratchOut  = 0;
            iUShortScratchOut = 0;
            iIntScratchOut    = 0;

            if (!Imgdec_TryPlan(arrData, iOffset, iLength, out plnUse, out sReason))
            {   /* Not an image this library decodes, or one too large: the   */
                /* sniffer's or the codec's own reason.                       */
                return(false);
            }

            /* The plan's shape and totals; the planner proved each fits an int. */
            iFormatOut        = plnUse.IMGDECP_iFormat;
            iWidthOut         = plnUse.IMGDECP_iWidth;
            iHeightOut        = plnUse.IMGDECP_iHeight;
            iChannelsOut      = plnUse.IMGDECP_iChannels;
            iBitsOut          = plnUse.IMGDECP_iBitsPerSample;
            iByteScratchOut   = (int)plnUse.IMGDECP_lBytes;
            iShortScratchOut  = (int)plnUse.IMGDECP_lShorts;
            iUShortScratchOut = (int)plnUse.IMGDECP_lUShorts;
            iIntScratchOut    = (int)plnUse.IMGDECP_lInts;

            /* Every output set. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* IMGDEC_TryDecodeAnyInto:                                           */
        /*                                                                    */
        /* The dispatch's buffer form, second half: sniffs the file and       */
        /* decodes it through its codec's buffer form into the caller's       */
        /* picture, the working storage taken from the caller's four scratch  */
        /* buffers where a C# array allows it.                                */
        /*                                                                    */
        /* WHAT COMES FROM WHERE.  A C# array cannot be carved from the       */
        /* middle of another, so each scratch buffer serves ONE piece, from   */
        /* its start: PNG -- the bytes the inflated scanlines, the unsigned   */
        /* shorts (16-bit) the staging; BMP -- the bytes the palette; GIF --  */
        /* the bytes the disposal snapshot (always given, so a disposal-3     */
        /* frame never makes its own), the shorts the prefix table; JPEG --   */
        /* the bytes the planes, the shorts the coefficients.  Every other    */
        /* piece -- PNG's compressed stream, unfilter workspace, 8-bit        */
        /* staging and interlace pass buffer (bytes, or unsigned shorts at    */
        /* 16 bits), GIF's history, color tables and three byte dictionary    */
        /* tables, JPEG's decoded bytes and expanded rows -- the dispatch     */
        /* holds per thread, made once and grown only when a larger file      */
        /* comes, and a JPEG's tables are the codec's own per-thread table    */
        /* object.  PNG goes through its Work form, so nothing the picture    */
        /* sizes is allocated inside its decode either.  QOI needs none.      */
        /*                                                                    */
        /* The scratch checks: a buffer the measure gave                      */
        /* a count for must be there and that long, its slack never touched;  */
        /* one the measure gave none for may be null.  The picture's shape is */
        /* the codec's to check, exactly as the measure gave it.  Its         */
        /* refusals are the sniffer's, then a scratch buffer too short, then  */
        /* the dispatch's own storage not made, then the codec's own.         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData           : Buffer holding the image.  A null throws   */
        /*                         ArgumentNullException, from the window     */
        /*                         check.                                     */
        /*     iOffset           : Index of the image's first byte.           */
        /*     iLength           : Number of bytes available from iOffset.    */
        /*     imgIo             : The picture to fill, the measured shape    */
        /*                         exactly.  Must not be null.                */
        /*     arrByteScratch    : Byte scratch, the measure's count or more. */
        /*     arrShortScratch   : Short scratch, likewise.                   */
        /*     arrUShortScratch  : Unsigned short scratch, likewise.          */
        /*     aiIntScratch      : Int scratch, likewise.                     */
        /*     sReason           : Receives "" on success, or the cause.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the picture holds the decoded image (a GIF's  */
        /*            first frame); false on a refusal, the picture then      */
        /*            undefined.                                              */
        /*--------------------------------------------------------------------*/

        public static bool IMGDEC_TryDecodeAnyInto(byte[] arrData, int iOffset, int iLength,
                                                   IMG_clsBuffer imgIo, byte[] arrByteScratch,
                                                   short[] arrShortScratch, ushort[] arrUShortScratch,
                                                   int[] aiIntScratch, out string sReason)
        {
            Imgdec_clsPlan plnUse;
            byte[]         arrStage8;
            byte[]         arrPass8;
            ushort[]       arrPass16;

            /* The format and every piece's size, by the measure's own plan. */
            if (!Imgdec_TryPlan(arrData, iOffset, iLength, out plnUse, out sReason))
            {   /* Not an image this library decodes, or one too large. */
                return(false);
            }

            if ((plnUse.IMGDECP_lBytes > 0 && (arrByteScratch == null || (long)arrByteScratch.Length < plnUse.IMGDECP_lBytes)) ||
                (plnUse.IMGDECP_lShorts > 0 && (arrShortScratch == null || (long)arrShortScratch.Length < plnUse.IMGDECP_lShorts)) ||
                (plnUse.IMGDECP_lUShorts > 0 && (arrUShortScratch == null || (long)arrUShortScratch.Length < plnUse.IMGDECP_lUShorts)) ||
                (plnUse.IMGDECP_lInts > 0 && (aiIntScratch == null || (long)aiIntScratch.Length < plnUse.IMGDECP_lInts)))
            {   /* A scratch buffer this file needs is missing or too short:    */
                /* the four counts named together, as the measure gives them.   */
                sReason = "dispatch scratch needs " + plnUse.IMGDECP_lBytes.ToString() + " bytes, " +
                          plnUse.IMGDECP_lShorts.ToString() + " shorts, " +
                          plnUse.IMGDECP_lUShorts.ToString() + " unsigned shorts and " +
                          plnUse.IMGDECP_lInts.ToString() + " ints";
                return(false);
            }

            try
            {   /* Every array the dispatch makes for itself is made here, so   */
                /* running out of memory meets one catch, before any codec      */
                /* has run.                                                     */

                if (plnUse.IMGDECP_iFormat == IMGDEC_FORMAT_PNG)
                {   /* PNG: the compressed stream and the unfilter's workspace   */
                    /* held here; the 8-bit staging held here too when the       */
                    /* measure asked for staging at 8 bits; and an interlaced    */
                    /* file's pass buffer, in its own sample width.              */
                    Imgdec_arrPieceA  = Imgdec_GrowPiece(Imgdec_arrPieceA, plnUse.IMGDECP_iPngIdat);
                    Imgdec_arrPngWork = Imgdec_GrowPiece(Imgdec_arrPngWork, plnUse.IMGDECP_iPngWork);

                    if (plnUse.IMGDECP_iBitsPerSample == IMG_clsBuffer.IMG_BITS_8 && plnUse.IMGDECP_iPngStage > 0)
                    {   /* Byte staging wanted: its own held array. */
                        Imgdec_arrPieceB = Imgdec_GrowPiece(Imgdec_arrPieceB, plnUse.IMGDECP_iPngStage);
                    }

                    if (plnUse.IMGDECP_iPngPass > 0 && plnUse.IMGDECP_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                    {   /* An interlaced 16-bit file: its pass buffer in unsigned shorts. */
                        Imgdec_arrPngPass16 = Imgdec_GrowUShortPiece(Imgdec_arrPngPass16, plnUse.IMGDECP_iPngPass);
                    }
                    else if (plnUse.IMGDECP_iPngPass > 0)
                    {   /* An interlaced file of 1 to 8 bits: its pass buffer in bytes. */
                        Imgdec_arrPngPass8 = Imgdec_GrowPiece(Imgdec_arrPngPass8, plnUse.IMGDECP_iPngPass);
                    }
                }
                else if (plnUse.IMGDECP_iFormat == IMGDEC_FORMAT_GIF)
                {   /* GIF: the history (a byte a pixel) held and grown here;   */
                    /* the two color tables and the three byte dictionary       */
                    /* tables are fixed sizes, made once per thread.            */
                    Imgdec_arrPieceA    = Imgdec_GrowPiece(Imgdec_arrPieceA, plnUse.IMGDECP_iWidth * plnUse.IMGDECP_iHeight);
                    Imgdec_arrGifGlobal = Imgdec_GrowPiece(Imgdec_arrGifGlobal, GIF_clsCodec.GIF_DECODE_PALETTE_BYTES);
                    Imgdec_arrGifLocal  = Imgdec_GrowPiece(Imgdec_arrGifLocal, GIF_clsCodec.GIF_DECODE_PALETTE_BYTES);
                    Imgdec_arrGifFirst  = Imgdec_GrowPiece(Imgdec_arrGifFirst, GIF_clsCodec.GIF_LZW_MAX_CODES);
                    Imgdec_arrGifSuffix = Imgdec_GrowPiece(Imgdec_arrGifSuffix, GIF_clsCodec.GIF_LZW_MAX_CODES);
                    Imgdec_arrGifEmit   = Imgdec_GrowPiece(Imgdec_arrGifEmit, GIF_clsCodec.GIF_LZW_MAX_CODES);
                }
                else if (plnUse.IMGDECP_iFormat == IMGDEC_FORMAT_JPEG)
                {   /* JPEG: the decoded bytes and the expanded rows held    */
                    /* here; the planes and coefficients are the caller's.   */
                    Imgdec_arrPieceA = Imgdec_GrowPiece(Imgdec_arrPieceA, plnUse.IMGDECP_iJpegDecoded);
                    Imgdec_arrPieceB = Imgdec_GrowPiece(Imgdec_arrPieceB, plnUse.IMGDECP_iJpegLines);
                }
            }
            catch (OutOfMemoryException)
            {   /* A first decode on this thread, or a larger file than any   */
                /* before, and the memory for the dispatch's own pieces is    */
                /* not there.  Nothing has been decoded.                      */
                sReason = "dispatch: no memory for the working storage of a " + plnUse.IMGDECP_iWidth.ToString() +
                          "x" + plnUse.IMGDECP_iHeight.ToString() + " picture";
                return(false);
            }

            if (plnUse.IMGDECP_iFormat == IMGDEC_FORMAT_PNG)
            {   /* PNG: the inflated scanlines in the caller's bytes, the      */
                /* compressed stream and the workspace held; the staging in    */
                /* the picture's own width -- the held bytes at 8 bits, the    */
                /* caller's unsigned shorts at 16 -- the other staging null,   */
                /* as the codec expects; an interlaced file's held pass        */
                /* buffer likewise in its own width, the other null.  The      */
                /* Work form takes every piece, so the decode allocates        */
                /* nothing the picture sizes.                                  */
                if (plnUse.IMGDECP_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                {   /* Wide staging from the caller's unsigned shorts; the   */
                    /* held wide pass buffer, or none when not interlaced.   */
                    arrPass16 = null;

                    if (plnUse.IMGDECP_iPngPass > 0)
                    {   /* Interlaced: the held pass buffer. */
                        arrPass16 = Imgdec_arrPngPass16;
                    }

                    return(PNG_clsCodec.PNG_TryDecodeIntoWork(arrData, iOffset, iLength, Imgdec_arrPieceA,
                                                              arrByteScratch, null, arrUShortScratch,
                                                              Imgdec_arrPngWork, null, arrPass16,
                                                              imgIo, out sReason));
                }

                /* Byte staging held here, or none when the measure gave none. */
                arrStage8 = null;

                if (plnUse.IMGDECP_iPngStage > 0)
                {   /* The measure asked for 8-bit staging. */
                    arrStage8 = Imgdec_arrPieceB;
                }

                /* The held byte pass buffer, or none when not interlaced. */
                arrPass8 = null;

                if (plnUse.IMGDECP_iPngPass > 0)
                {   /* Interlaced: the held pass buffer. */
                    arrPass8 = Imgdec_arrPngPass8;
                }

                /* The decode itself, its refusals the codec's own. */
                return(PNG_clsCodec.PNG_TryDecodeIntoWork(arrData, iOffset, iLength, Imgdec_arrPieceA,
                                                          arrByteScratch, arrStage8, null, Imgdec_arrPngWork,
                                                          arrPass8, null, imgIo, out sReason));
            }

            if (plnUse.IMGDECP_iFormat == IMGDEC_FORMAT_QOI)
            {   /* QOI decodes straight into the picture with no scratch. */
                return(QOI_clsCodec.QOI_TryDecodeInto(arrData, iOffset, iLength, imgIo, out sReason));
            }

            if (plnUse.IMGDECP_iFormat == IMGDEC_FORMAT_BMP)
            {   /* BMP: the palette, the caller's bytes. */
                return(BMP_clsCodec.BMP_TryDecodeInto(arrData, iOffset, iLength, arrByteScratch,
                                                      imgIo, out sReason));
            }

            if (plnUse.IMGDECP_iFormat == IMGDEC_FORMAT_GIF)
            {   /* GIF: the history held, the snapshot (four bytes a pixel,   */
                /* the largest piece) the caller's bytes, the tables held,    */
                /* the prefix table the caller's shorts -- in the codec's     */
                /* argument order.                                            */
                return(GIF_clsCodec.GIF_TryDecodeInto(arrData, iOffset, iLength, Imgdec_arrPieceA,
                                                      arrByteScratch, Imgdec_arrGifGlobal, Imgdec_arrGifLocal,
                                                      arrShortScratch, Imgdec_arrGifFirst, Imgdec_arrGifSuffix,
                                                      Imgdec_arrGifEmit, imgIo, out sReason));
            }

            if (plnUse.IMGDECP_iFormat == IMGDEC_FORMAT_JPEG)
            {   /* JPEG: the coefficients the caller's shorts, the planes the   */
                /* caller's bytes, the decoded bytes and rows held; null for    */
                /* the tables, so the codec uses its own per-thread object.     */
                return(JPEG_clsCodec.JPEG_TryDecodeInto(arrData, iOffset, iLength, imgIo, arrShortScratch,
                                                        Imgdec_arrPieceA, arrByteScratch, Imgdec_arrPieceB,
                                                        null, out sReason));
            }

            /* Unreachable while the planner only plans the five formats      */
            /* above; written out for the same reason IMGDEC_TryDecodeAny's   */
            /* is.                                                            */
            sReason = "format identifier " + plnUse.IMGDECP_iFormat.ToString() + " has no decoder branch in IMGDEC_TryDecodeAnyInto";
            return(false);
        }

        /*--------------------------------------------------------------------*/
        /* IMGDEC_FormatName:                                                 */
        /*                                                                    */
        /* Turns an IMGDEC_FORMAT_* value into a short display name.          */
        /*                                                                    */
        /* Public surface, kept for callers outside the library (a log line,  */
        /* a report); nothing inside the library names a format for display.  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iFormat  : An IMGDEC_FORMAT_* value, or any other int.         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     string   : The format's short name, or a bracketed rendering   */
        /*                of the raw number when the value is not one this    */
        /*                function knows.  Never null, so a caller can        */
        /*                concatenate the result without a guard.             */
        /*--------------------------------------------------------------------*/

        public static string IMGDEC_FormatName(int iFormat)
        {
            if (iFormat == IMGDEC_FORMAT_PNG)
            {   /* Portable Network Graphics. */
                return("PNG");
            }

            if (iFormat == IMGDEC_FORMAT_JPEG)
            {   /* JFIF or EXIF JPEG. */
                return("JPEG");
            }

            if (iFormat == IMGDEC_FORMAT_BMP)
            {   /* Windows or OS-2 device-independent bitmap. */
                return("BMP");
            }

            if (iFormat == IMGDEC_FORMAT_QOI)
            {   /* Quite OK Image. */
                return("QOI");
            }

            if (iFormat == IMGDEC_FORMAT_GIF)
            {   /* Either GIF revision. */
                return("GIF");
            }

            if (iFormat == IMGDEC_FORMAT_UNKNOWN)
            {   /* The sniffer's own "nothing matched" value. */
                return("unknown");
            }

            /* Some value that is not one of the constants at all -- render   */
            /* it visibly rather than pretending it is "unknown", so a bad    */
            /* identifier would show instead of blending in.                  */
            return("<format " + iFormat.ToString() + ">");
        }

        /*--------------------------------------------------------------------*/
        /* Imgdec_MatchesMagic:                                               */
        /*                                                                    */
        /* Compares the first bytes of a window against a signature.  Private */
        /* because it is a detail of sniffing, and because it deliberately    */
        /* does no bounds validation of its own -- IMGDEC_TrySniffFormat has  */
        /* already validated the window before the first call, and repeating  */
        /* that per signature would be six redundant checks per sniff.        */
        /*                                                                    */
        /* A window SHORTER than the signature is a non-match rather than an  */
        /* error: a four-byte file is simply not a PNG, and saying so is the  */
        /* correct answer rather than a complaint.                            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData   : Buffer holding the image; already validated.       */
        /*     iOffset   : Index of the image's first byte.                   */
        /*     iLength   : Number of bytes available from iOffset.            */
        /*     arrMagic  : The signature to compare against.                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when every byte of arrMagic is present at the */
        /*                 start of the window; false otherwise, including    */
        /*                 when the window is too short to hold it.           */
        /*--------------------------------------------------------------------*/

        private static bool Imgdec_MatchesMagic(byte[] arrData, int iOffset, int iLength,
                                                byte[] arrMagic)
        {
            int i;

            if (iLength < arrMagic.Length)
            {   /* Too few bytes available for this signature to be present at all. */
                return(false);
            }

            for (i = 0; i < arrMagic.Length; i++)
            {   /* One signature byte per iteration.  Byte-for-byte compare;     */
                /* bail on the first difference rather than scanning the whole   */
                /* signature every time.                                         */
                if (arrData[iOffset + i] != arrMagic[i])
                {   /* This byte differs, so the signature cannot match. */
                    return(false);
                }
            }

            /* Every byte of the signature was present, in order, at the   */
            /* start of the window.                                        */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Imgdec_TryPlan:                                                    */
        /*                                                                    */
        /* The one place the dispatch's buffer form works out what a file     */
        /* needs: sniffs its format, asks that codec's own measure for the    */
        /* picture's shape and the sizes the file decides, and sums every     */
        /* piece -- those and the codec's fixed tables -- into the four       */
        /* scratch totals.  The measure and the Into both call it, so the     */
        /* totals one hands back are the totals the other checks by.          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer holding the image.  A null throws            */
        /*                ArgumentNullException, from the window check.       */
        /*     iOffset  : Index of the image's first byte.                    */
        /*     iLength  : Number of bytes available from iOffset.             */
        /*     plnOut   : Receives the plan on success, null on a refusal.    */
        /*     sReason  : Receives "" on success, or the sniffer's, the codec */
        /*                measure's or the too-large reason.                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the plan is complete and every total fits an  */
        /*            int.                                                    */
        /*--------------------------------------------------------------------*/

        private static bool Imgdec_TryPlan(byte[] arrData, int iOffset, int iLength,
                                           out Imgdec_clsPlan plnOut, out string sReason)
        {
            Imgdec_clsPlan plnNew;
            long           lPixels;

            /* No plan until every branch below has filled one. */
            plnOut = null;
            plnNew = new Imgdec_clsPlan();

            if (!IMGDEC_TrySniffFormat(arrData, iOffset, iLength, out plnNew.IMGDECP_iFormat, out sReason))
            {   /* An unusable window, or no signature this library knows. */
                return(false);
            }

            if (plnNew.IMGDECP_iFormat == IMGDEC_FORMAT_PNG)
            {   /* PNG's Work measure gives the shape and its five                */
                /* file-decided pieces -- the Work form, not the cover, so the    */
                /* Into can hand the codec its workspace and pass buffer too      */
                /* and nothing the picture sizes is allocated inside the          */
                /* decode.  The staging and the pass buffer are counted against   */
                /* the scratch of their own sample width.                         */
                if (!PNG_clsCodec.PNG_TryMeasureDecodeWork(arrData, iOffset, iLength, out plnNew.IMGDECP_iWidth,
                                                           out plnNew.IMGDECP_iHeight, out plnNew.IMGDECP_iChannels,
                                                           out plnNew.IMGDECP_iBitsPerSample, out plnNew.IMGDECP_iPngIdat,
                                                           out plnNew.IMGDECP_iPngRaw, out plnNew.IMGDECP_iPngStage,
                                                           out plnNew.IMGDECP_iPngWork, out plnNew.IMGDECP_iPngPass,
                                                           out sReason))
                {   /* The codec's own refusal. */
                    return(false);
                }

                /* The two streams and the workspace, all bytes. */
                plnNew.IMGDECP_lBytes = (long)plnNew.IMGDECP_iPngIdat + (long)plnNew.IMGDECP_iPngRaw +
                                        (long)plnNew.IMGDECP_iPngWork;

                if (plnNew.IMGDECP_iBitsPerSample == IMG_clsBuffer.IMG_BITS_16)
                {   /* A 16-bit picture stages, and passes, in unsigned shorts. */
                    plnNew.IMGDECP_lUShorts = (long)plnNew.IMGDECP_iPngStage + (long)plnNew.IMGDECP_iPngPass;
                }
                else
                {   /* An 8-bit one in bytes, counted after the streams and the workspace. */
                    plnNew.IMGDECP_lBytes = plnNew.IMGDECP_lBytes + plnNew.IMGDECP_iPngStage +
                                            plnNew.IMGDECP_iPngPass;
                }
            }
            else if (plnNew.IMGDECP_iFormat == IMGDEC_FORMAT_QOI)
            {   /* QOI's measure gives the shape; it needs no scratch. */
                if (!QOI_clsCodec.QOI_TryMeasureDecode(arrData, iOffset, iLength, out plnNew.IMGDECP_iWidth,
                                                       out plnNew.IMGDECP_iHeight, out plnNew.IMGDECP_iChannels,
                                                       out sReason))
                {   /* The codec's own refusal. */
                    return(false);
                }

                /* QOI is 8-bit only. */
                plnNew.IMGDECP_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
            }
            else if (plnNew.IMGDECP_iFormat == IMGDEC_FORMAT_BMP)
            {   /* BMP's measure gives the shape; its one piece is the fixed   */
                /* palette table.                                              */
                if (!BMP_clsCodec.BMP_TryMeasureDecode(arrData, iOffset, iLength, out plnNew.IMGDECP_iWidth,
                                                       out plnNew.IMGDECP_iHeight, out plnNew.IMGDECP_iChannels,
                                                       out sReason))
                {   /* The codec's own refusal. */
                    return(false);
                }

                /* 8-bit samples; the palette's bytes the whole need. */
                plnNew.IMGDECP_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
                plnNew.IMGDECP_lBytes         = BMP_clsCodec.BMP_DECODE_PALETTE_BYTES;
            }
            else if (plnNew.IMGDECP_iFormat == IMGDEC_FORMAT_GIF)
            {   /* GIF's measure gives the screen; the picture is RGBA, and   */
                /* the pieces are the history and snapshot by the screen's    */
                /* pixels plus the two color tables and the four dictionary   */
                /* tables, GIF_LZW_MAX_CODES entries each.                    */
                if (!GIF_clsCodec.GIF_TryMeasureDecode(arrData, iOffset, iLength, out plnNew.IMGDECP_iWidth,
                                                       out plnNew.IMGDECP_iHeight, out sReason))
                {   /* The codec's own refusal. */
                    return(false);
                }

                /* RGBA at 8 bits; the byte pieces summed in long, so a large   */
                /* screen cannot wrap before the size test below.               */
                plnNew.IMGDECP_iChannels      = GIF_clsCodec.GIF_CHANNELS;
                plnNew.IMGDECP_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
                lPixels = (long)plnNew.IMGDECP_iWidth * (long)plnNew.IMGDECP_iHeight;
                plnNew.IMGDECP_lBytes  = lPixels + (lPixels * 4) + (2 * (long)GIF_clsCodec.GIF_DECODE_PALETTE_BYTES) +
                                         (3 * (long)GIF_clsCodec.GIF_LZW_MAX_CODES);
                plnNew.IMGDECP_lShorts = GIF_clsCodec.GIF_LZW_MAX_CODES;
            }
            else if (plnNew.IMGDECP_iFormat == IMGDEC_FORMAT_JPEG)
            {   /* JPEG's measure gives the shape and its four image-sized    */
                /* pieces; the five table arrays are fixed by its constants   */
                /* (counted in the totals, though the codec keeps them in     */
                /* its table object).                                         */
                if (!JPEG_clsCodec.JPEG_TryMeasureDecode(arrData, iOffset, iLength, out plnNew.IMGDECP_iWidth,
                                                         out plnNew.IMGDECP_iHeight, out plnNew.IMGDECP_iChannels,
                                                         out plnNew.IMGDECP_iJpegCoefficients,
                                                         out plnNew.IMGDECP_iJpegDecoded,
                                                         out plnNew.IMGDECP_iJpegPlanes,
                                                         out plnNew.IMGDECP_iJpegLines, out sReason))
                {   /* The codec's own refusal. */
                    return(false);
                }

                /* 8-bit samples; every piece counted in the four totals. */
                plnNew.IMGDECP_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
                plnNew.IMGDECP_lBytes   = (long)plnNew.IMGDECP_iJpegDecoded + (long)plnNew.IMGDECP_iJpegPlanes +
                                          (long)plnNew.IMGDECP_iJpegLines + JPEG_clsCodec.JPEG_DECODE_VALUE_BYTES +
                                          JPEG_clsCodec.JPEG_DECODE_SIZE_BYTES;
                plnNew.IMGDECP_lShorts  = (long)plnNew.IMGDECP_iJpegCoefficients + JPEG_clsCodec.JPEG_DECODE_FAST_ENTRIES;
                plnNew.IMGDECP_lUShorts = JPEG_clsCodec.JPEG_DECODE_FAST_ENTRIES;
                plnNew.IMGDECP_lInts    = JPEG_clsCodec.JPEG_DECODE_CODE_INTS;
            }
            else
            {   /* Unreachable while the sniffer knows only the five formats   */
                /* above.                                                      */
                sReason = "format identifier " + plnNew.IMGDECP_iFormat.ToString() + " has no decoder branch in IMGDEC_TryMeasureDecodeAny";
                return(false);
            }

            if (plnNew.IMGDECP_lBytes > int.MaxValue || plnNew.IMGDECP_lShorts > int.MaxValue ||
                plnNew.IMGDECP_lUShorts > int.MaxValue || plnNew.IMGDECP_lInts > int.MaxValue)
            {   /* A total past the largest array: no buffer could hold it. */
                sReason = "dispatch: the working storage for a " + plnNew.IMGDECP_iWidth.ToString() + "x" +
                          plnNew.IMGDECP_iHeight.ToString() + " picture exceeds the maximum array length";
                return(false);
            }

            /* Every piece and total set: the plan is handed over. */
            plnOut = plnNew;
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Imgdec_GrowPiece:                                                  */
        /*                                                                    */
        /* Keeps one of the dispatch's per-thread pieces at least the size a  */
        /* file needs: the held array itself when it is already that long     */
        /* (its slack and old contents left for the codec, which counts by    */
        /* the picture and clears what it must), else a new one exactly that  */
        /* long.  Never shrinks, so a thread's largest file sets its size.    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrHeld : The piece the thread holds now, or null.             */
        /*     iCount  : The bytes the file needs.                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[] : The array to use and to hold from now on; throws      */
        /*              OutOfMemoryException when a new one cannot be made.   */
        /*--------------------------------------------------------------------*/

        private static byte[] Imgdec_GrowPiece(byte[] arrHeld, int iCount)
        {
            if (arrHeld != null && arrHeld.Length >= iCount)
            {   /* Long enough already: reused as it is. */
                return(arrHeld);
            }

            /* Too short or never made: one exactly the size this file needs. */
            return(new byte[iCount]);
        }

        /*--------------------------------------------------------------------*/
        /* Imgdec_GrowUShortPiece:                                            */
        /*                                                                    */
        /* Imgdec_GrowPiece for the one per-thread piece of unsigned shorts,  */
        /* an interlaced 16-bit PNG's pass buffer: the caller's unsigned      */
        /* short scratch already carries that file's staging, and a C# array  */
        /* cannot be carved, so the pass buffer is held here.  The held       */
        /* array when it is long enough (slack and old contents left for the  */
        /* codec), else a new one exactly that long; never shrinks.  A        */
        /* function of its own name, since no two functions share one (no     */
        /* overloads), whatever their element type.                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrHeld : The piece the thread holds now, or null.             */
        /*     iCount  : The unsigned shorts the file needs.                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     ushort[] : The array to use and to hold from now on; throws    */
        /*                OutOfMemoryException when a new one cannot be made. */
        /*--------------------------------------------------------------------*/

        private static ushort[] Imgdec_GrowUShortPiece(ushort[] arrHeld, int iCount)
        {
            if (arrHeld != null && arrHeld.Length >= iCount)
            {   /* Long enough already: reused as it is. */
                return(arrHeld);
            }

            /* Too short or never made: one exactly the size this file needs. */
            return(new ushort[iCount]);
        }
    }
}
