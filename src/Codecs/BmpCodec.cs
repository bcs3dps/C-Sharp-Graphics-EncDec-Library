/*-----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                            */
/* Copyright (c) 2026 B. C. Services                                           */
/*                                                                             */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for   */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.         */
/*-----------------------------------------------------------------------------*/
/* Transcoded from stb_image.h v2.30 and stb_image_write.h v1.16               */
/* (nothings/stb, commit 2c980bb5): the decoder from stbi__bmp_parse_header,   */
/* stbi__bmp_load and their bit helpers stbi__high_bit, stbi__bitcount and     */
/* stbi__shiftsigned; the encoder from stbi_write_bmp_core.  Structure and     */
/* variable roles are kept -- the mask/shift/count triples, the "easy" fast    */
/* paths, the all-alpha-zero fixup, the bottom-up flip -- so this file can be  */
/* diffed against its source when it misbehaves.  stb is dual-licensed MIT or  */
/* public domain, either of which permits its use under this file's            */
/* MIT OR GPL-2.0-or-later.                                                    */
/*-----------------------------------------------------------------------------*/
/* BmpCodec.cs -- Windows and OS/2 device-independent bitmaps         (BMP_)   */
/*-----------------------------------------------------------------------------*/
/* BMP looks like the simplest format here and is in fact the messiest, less   */
/* because it is hard than because it accumulated header and compression       */
/* variants over its history.  What this codec reads:                          */
/*                                                                             */
/*   header sizes   12 (BITMAPCOREHEADER, OS/2), 40 (BITMAPINFOHEADER),        */
/*                  56 (BITMAPV3INFOHEADER), 108 (V4), 124 (V5)                */
/*   bit depths     1, 4, 8 palettised; 16, 24, 32 direct                      */
/*   compression    BI_RGB, BI_BITFIELDS (explicit channel masks), and         */
/*                  BI_RLE8 / BI_RLE4 run-length compression                   */
/*   row order      bottom-up (positive height) and top-down (negative)        */
/*                                                                             */
/* WHAT IT DOES NOT READ: the BI_JPEG and BI_PNG modes, which embed a whole    */
/* JPEG or PNG file inside the BMP container.  Both are refused by name with   */
/* a reason string saying what was found, rather than failing obscurely.       */
/*                                                                             */
/* THAT OMISSION IS DELIBERATE, not a gap waiting to be filled.  Those two     */
/* modes were added to Windows GDI for the DEVICE path -- so a printer driver  */
/* could hand already-compressed data to hardware that decompresses it itself  */
/* -- and not as an on-disk BMP variant.  GDI+ is recorded as refusing to      */
/* load a file in either mode (as found; not re-run here).                     */
/*                                                                             */
/* The refusal therefore names a CAPABILITY this codec does not have, never a  */
/* piece of work that will arrive later, and it fires during the header parse  */
/* before any buffer is allocated.                                             */
/*                                                                             */
/* BI_RLE8 and BI_RLE4 are read AND written.  The reader, Bmp_TryDecodeRle,    */
/* takes encoded runs and the absolute, delta, end-of-line and end-of-bitmap   */
/* escapes.  The writers, Bmp_WriteRle8Row and Bmp_WriteRle4Row, emit encoded  */
/* and absolute runs, an end-of-line after each row and one end-of-bitmap,     */
/* and never a delta.                                                          */
/*                                                                             */
/* THREE THINGS ABOUT BMP THAT CATCH EVERY FIRST IMPLEMENTATION:               */
/*                                                                             */
/*   1. ROWS ARE STORED BOTTOM-UP by default.  A positive height in the        */
/*      header means the FIRST row in the file is the BOTTOM row of the        */
/*      image.  A negative height means top-down.  Getting this backwards      */
/*      produces a vertically mirrored image that still decodes "correctly"    */
/*      by every other measure.                                                */
/*                                                                             */
/*   2. EVERY UNCOMPRESSED ROW IS PADDED TO A FOUR-BYTE BOUNDARY.  The         */
/*      padding is counted in BYTES, after the row's pixels: a 3-pixel 24-bit  */
/*      row is 9 bytes of color and 3 bytes of padding.  Ignoring the padding  */
/*      shears the image progressively, which looks like a stride bug and is   */
/*      one.  An RLE stream's rows are not padded so; only each absolute run   */
/*      inside one is kept to an even number of bytes.                         */
/*                                                                             */
/*   3. CHANNELS ARE STORED B, G, R -- not R, G, B -- in a 24- or 32-bit       */
/*      pixel with the standard layout and in the color table.  Why the        */
/*      format chose that order is not established from its documents.         */
/*                                                                             */
/* THE ALL-ALPHA-ZERO FIXUP is stb's, and it is a compatibility hack rather    */
/* than a spec behaviour: honouring a file whose every alpha byte is zero      */
/* literally produces a completely transparent picture.  So if EVERY alpha in  */
/* the image is zero, the whole channel is forced to 255.  An image genuinely  */
/* meant to be invisible is indistinguishable from the broken case, and the    */
/* useful interpretation wins.  stb arms the fixup only for 32-bit BI_RGB,     */
/* the one case whose DEFAULT masks give the file an alpha channel, and this   */
/* file arms it exactly there; why such files hold zero alpha stb does not     */
/* say, and this file does not guess.  A BI_BITFIELDS file, whose masks are    */
/* its own, keeps an alpha of zero everywhere, whatever its header; a V4 or    */
/* V5 header at 32-bit BI_RGB takes the default masks, and with them the       */
/* fixup, like any other 32-bit BI_RGB file.                                   */
/*                                                                             */
/* WHERE THIS FILE DEPARTS FROM stb, deliberately:                             */
/*                                                                             */
/*   - THE 56-BYTE HEADER's FOUR WORDS ARE READ AS ITS MASKS.  They are the    */
/*     red, green, blue and alpha masks the header adds to the 40-byte one     */
/*     (Wikipedia's "BMP file format", BITMAPV3INFOHEADER; a first-party       */
/*     layout is not established here), and they lie inside the size the       */
/*     header declares.  stb skips them and, at BI_BITFIELDS, reads three      */
/*     masks from AFTER the header -- the palette or the pixels -- so this     */
/*     file treats the 56-byte header as V4 treats its own mask quad.          */
/*   - RLE IS READ, which stb refuses outright, and an RLE file's V4 or V5     */
/*     masks are zeroed as a BI_RGB file's are at depths without masks.        */
/*   - A DIRECT-COLOR FILE's PIXEL OFFSET IS TESTED AS stb TESTS IT: neither   */
/*     inside the headers nor more than BMP_MAX_EXTRA_DATA past them -- but    */
/*     a V4 or V5 header cut short is refused by name, where stb reads zeros   */
/*     past the end.                                                           */
/*                                                                             */
/* THE CODEC DECODES AND ENCODES: BMP_TryDecode, which the format dispatch in  */
/* ImageDecoderDispatch.cs also reaches, and BMP_TryEncode, whose defaults     */
/* BMP_DefaultEncodeOptions gives.  Each of the two is the allocating cover of */
/* a caller-buffer pair -- BMP_TryMeasureDecode / BMP_TryDecodeInto and        */
/* BMP_TryEncodeSizes / BMP_TryEncodeInto -- which do the work in the          */
/* caller's buffers.  The encoder and BMPOPT_clsEncodeOptions are public       */
/* surface, kept for callers outside the library.                              */
/*                                                                             */
/* PORTABILITY: pure array and integer work, no platform surface.              */
/*-----------------------------------------------------------------------------*/

/* The framework (System): the exceptions -- a caller's own bug, no memory,   */
/* the fixed writer's overflow -- and the array clear and block copy.  The    */
/* palette's color lookup is the caller's own table, so no collection.        */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* BMPOPT_clsEncodeOptions:                                               */
    /* Encoder settings for BMP.  The format has no quality or effort setting */
    /* -- only the pixel layout to write, and run-length compression at the   */
    /* palettised depths.                                                     */
    /*------------------------------------------------------------------------*/

    public sealed class BMPOPT_clsEncodeOptions
    {
        /*--------------------------------------------------------------------*/
        /* 4 and 8 write PALETTISED files with a 40-byte BITMAPINFOHEADER and */
        /* a color table. The source must have at most 16 or 256 distinct     */
        /* colors respectively; see Bmp_TryBuildPaletteInto for why more is   */
        /* refused rather than quantised.                                     */
        /*                                                                    */
        /* 24 writes BI_RGB with a 40-byte BITMAPINFOHEADER and no alpha.     */
        /* 32 writes BI_BITFIELDS with a 108-byte V4 header carrying explicit */
        /* channel masks -- which is what stb does, and for a good reason     */
        /* recorded at BMP_TryEncode: plain BI_RGB at 32 bits with an alpha   */
        /* mask is ignored by most readers.                                   */
        /*--------------------------------------------------------------------*/

        public int BMPOPT_iBitsPerPixel;                 // 4, 8, 24 or 32

        /*--------------------------------------------------------------------*/
        /* true run-length compresses a palettised file: BI_RLE8 at 8 bits,   */
        /* BI_RLE4 at 4.  REFUSED at 24 and 32 bits, where the format defines */
        /* no compression, and with a top-down file.                          */
        /*                                                                    */
        /* Off by default.  What RLE saves depends on the data: rows of       */
        /* repeats shrink, and a row with no repeats costs a two-byte         */
        /* absolute-run header on top of its pixels, so a noisy image can     */
        /* grow -- a choice the caller makes about their own data, not one to */
        /* make for them.                                                     */
        /*--------------------------------------------------------------------*/

        public bool BMPOPT_bRleCompress;                 // false writes the pixels uncompressed

        /*--------------------------------------------------------------------*/
        /* true writes a negative height, meaning the first row in the file   */
        /* is the TOP row.  Legal for an uncompressed file only -- a top-down */
        /* DIB cannot be RLE compressed, and the encoder refuses the pair --  */
        /* and not what stb's writer does; the default stays bottom-up, the   */
        /* form stb_image_write.h emits.  Which other readers refuse a        */
        /* top-down file is not established here.                             */
        /*--------------------------------------------------------------------*/

        public bool BMPOPT_bTopDown;                     // false writes the conventional bottom-up form
    }

    /*------------------------------------------------------------------------*/
    /* BMP_clsCodec:                                                          */
    /* Static-only.  Decodes and encodes Windows and OS/2 bitmaps.  A null    */
    /* argument throws, a fixed writer that fills throws, and a palettised    */
    /* file's headers are written first and their two sizes patched after.    */
    /*------------------------------------------------------------------------*/

    public static class BMP_clsCodec
    {
        /*--------------------------------------------------------------------*/
        /* Header sizes, which are how a BMP declares its own dialect.  The   */
        /* DIB header's first field is its own length, and that length is the */
        /* only way to tell the variants apart.                               */
        /*--------------------------------------------------------------------*/

        private const int BMP_HDR_CORE = 12;             // BITMAPCOREHEADER, OS/2 1.x
        private const int BMP_HDR_INFO = 40;             // BITMAPINFOHEADER, the common case
        private const int BMP_HDR_A56  = 56;             // BITMAPV3INFOHEADER: 40 bytes plus four mask words
        private const int BMP_HDR_V4   = 108;            // BITMAPV4HEADER
        private const int BMP_HDR_V5   = 124;            // BITMAPV5HEADER

        private const int BMP_FILE_HEADER_SIZE = 14;     // "BM", size, two reserved words, pixel offset

        /*--------------------------------------------------------------------*/
        /* Compression identifiers from the DIB header.                       */
        /*--------------------------------------------------------------------*/

        private const int BMP_BI_RGB       = 0;          // no compression
        private const int BMP_BI_RLE8      = 1;          // 8-bit run length, read and written
        private const int BMP_BI_RLE4      = 2;          // 4-bit run length, read and written
        private const int BMP_BI_BITFIELDS = 3;          // explicit channel masks follow
        private const int BMP_BI_JPEG      = 4;          // an entire JPEG embedded -- refused
        private const int BMP_BI_PNG       = 5;          // an entire PNG embedded -- refused

        /*--------------------------------------------------------------------*/
        /* Limits.  The palette cap is the format's own -- an 8-bit index     */
        /* cannot name more than 256 entries.  The extra-data figure is stb's */
        /* extra_data_limit, which stb applies to a file with NO palette, the */
        /* pixel offset being refused when it lies further past the headers;  */
        /* BMP_TryDecodeInto applies it so to the direct-color path, and      */
        /* Bmp_TryReadPalette uses it as the slack allowed beyond a full      */
        /* table.                                                             */
        /*--------------------------------------------------------------------*/

        private const int BMP_MAX_PALETTE    = 256;      // entries an index can address
        private const int BMP_MAX_EXTRA_DATA = 256 * 4;  // slack allowed between header and pixels

        public const int BMP_DECODE_PALETTE_BYTES = BMP_MAX_PALETTE * 4;  // bytes; the palette table BMP_TryDecodeInto reads a file's colors into
        public const int BMP_ENCODE_PALETTE_BYTES = BMP_MAX_PALETTE * 4;  // bytes; the palette BMP_TryEncodeInto builds at 4 or 8 bits
        public const int BMP_ENCODE_MAP_INTS      = BMP_MAX_PALETTE * 4;  // ints; the color lookup BMP_TryEncodeInto builds at 4 or 8 bits (keys then values)

        /*--------------------------------------------------------------------*/
        /* Words the V4 header carries after its channel mask quad: the       */
        /* color space type, the nine words of CIEXYZTRIPLE endpoints, and    */
        /* the three gamma words. Thirteen in all.                            */
        /*                                                                    */
        /* NAMED, AND DERIVED HERE, BECAUSE GETTING IT WRONG IS SILENT.       */
        /* A BITMAPV4HEADER is 108 bytes: 40 for the BITMAPINFOHEADER fields, */
        /* 16 for the four masks, and 52 -- thirteen words -- for this tail.  */
        /* An encoder that writes the wrong number produces a header whose    */
        /* real length disagrees with the 108 it declares, so the pixel       */
        /* offset points to the wrong place.  Too many words, and the offset  */
        /* lands among them: header bytes are read as pixels and the file     */
        /* decodes, wrong from its first pixel.  Too few, and the pixel data  */
        /* ends before the offset says it should, so a decoder that checks    */
        /* (this one does) runs out of bytes and refuses it.  Either way      */
        /* 24-bit output, which has no such tail, would stay perfect while    */
        /* every 32-bit file came out wrong.                                  */
        /*--------------------------------------------------------------------*/

        private const int BMP_V4_TAIL_WORDS = 13;        // (108 - 40 - 16) / 4

        /*--------------------------------------------------------------------*/
        /* The replication tables from stbi__shiftsigned, indexed by channel  */
        /* width in bits.  Entry n turns an n-bit value into an 8-bit one by  */
        /* repeating its bit pattern; the multiply can overshoot eight bits   */
        /* (5 bits of 31 x 0x21 is 1023), and the shift table brings the      */
        /* result back down to them, dropping the surplus low bits.  Read     */
        /* only by Bmp_ShiftSigned.                                           */
        /*--------------------------------------------------------------------*/

        private static readonly uint[] BMP_arrMulTable = new uint[9]
        {
            0u,                                          // width 0: unused
            0xFFu,                                       // 1 bit  -> 11111111
            0x55u,                                       // 2 bits -> 01010101
            0x49u,                                       // 3 bits -> 01001001
            0x11u,                                       // 4 bits -> 00010001
            0x21u,                                       // 5 bits -> 00100001
            0x41u,                                       // 6 bits -> 01000001
            0x81u,                                       // 7 bits -> 10000001
            0x01u                                        // 8 bits -> already full width
        };

        private static readonly int[] BMP_arrShiftTable = new int[9]
        {
            0,                                           // width 0: unused
            0,                                           // 1 bit
            0,                                           // 2 bits
            1,                                           // 3 bits
            0,                                           // 4 bits
            2,                                           // 5 bits
            4,                                           // 6 bits
            6,                                           // 7 bits
            0                                            // 8 bits
        };

        /*------------------------------------------------------------------------*/
        /* BMP_DefaultEncodeOptions:                                              */
        /*                                                                        */
        /* Returns the settings used when a caller passes null options: 24-bit    */
        /* bottom-up, which is the most widely readable BMP there is.  A          */
        /* static factory rather than a second constructor, because no two        */
        /* callables in this library share a name.                                */
        /*                                                                        */
        /* Note that 24 is the default even for a source WITH alpha.  That is     */
        /* deliberate: silently promoting to 32-bit would change the file's       */
        /* shape based on its content, and a caller who wants alpha preserved     */
        /* should say so.  BMP_TryEncodeSizes refuses rather than discards --     */
        /* see there.  In this library BMP_TryEncodeSizes and BMP_TryEncodeInto   */
        /* call it, each for a null optIn.                                        */
        /*                                                                        */
        /* Arguments:                                                             */
        /*     None.                                                              */
        /*                                                                        */
        /* Returns:                                                               */
        /*     BMPOPT_clsEncodeOptions  : A new options object with defaults set. */
        /*------------------------------------------------------------------------*/

        public static BMPOPT_clsEncodeOptions BMP_DefaultEncodeOptions()
        {
            BMPOPT_clsEncodeOptions optNew;

            /* Each field set by name rather than left to the zero a new     */
            /* object holds, since zero is a depth the encoder refuses and   */
            /* the other two read better stated.                             */
            optNew = new BMPOPT_clsEncodeOptions();
            optNew.BMPOPT_iBitsPerPixel = 24;
            optNew.BMPOPT_bTopDown      = false;
            optNew.BMPOPT_bRleCompress  = false;

            /* The new object, the caller's to use as it stands. */
            return(optNew);
        }

        /*--------------------------------------------------------------------*/
        /* BMP_TryDecode:                                                     */
        /*                                                                    */
        /* Decodes a BMP into an 8-bit buffer with 3 or 4 channels, choosing  */
        /* 4 when the masks in force name an alpha channel -- the file's own, */
        /* or the default alpha mask a 32-bit BI_RGB file takes -- and 3      */
        /* otherwise.                                                         */
        /*                                                                    */
        /* The one allocation sized by the file, the image, is                */
        /* IMG_TryAllocate's, which answers out-of-memory false; the reader   */
        /* and the 256-entry palette are small objects, the runtime's.        */
        /*                                                                    */
        /* THE ALLOCATING FORM, kept for every existing caller:               */
        /* BMP_TryMeasureDecode reads the headers, the picture and a palette  */
        /* table are made, and BMP_TryDecodeInto, the one implementation,     */
        /* decodes into them.                                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer holding the BMP file.  A null throws         */
        /*                ArgumentNullException.                              */
        /*     iOffset  : Index of the first byte of the file.                */
        /*     iLength  : Byte count of the whole file.                       */
        /*     imgOut   : Receives the decoded image; null on failure.        */
        /*     sReason  : Receives "" on success, or why the file was         */
        /*                rejected.                                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when imgOut holds the decoded image.           */
        /*--------------------------------------------------------------------*/

        public static bool BMP_TryDecode(byte[] arrData, int iOffset, int iLength,
                                         out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer imgNew;
            byte[]        arrPalette;
            int           iWidth;
            int           iHeight;
            int           iChannels;

            /* Fail closed: every return before the end leaves no image. */
            imgOut = null;

            /* The picture the file describes, from a read that makes no   */
            /* image; a null buffer throws there, as it always did.        */
            if (!BMP_TryMeasureDecode(arrData, iOffset, iLength, out iWidth, out iHeight,
                                      out iChannels, out sReason))
            {   /* The headers named their own problem. */
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryAllocate(iWidth, iHeight, iChannels,
                                               IMG_clsBuffer.IMG_BITS_8, out imgNew, out sReason))
            {   /* Geometry rejected by the allocator, which gives its reason:   */
                /* a size past what one array can index, or more memory than     */
                /* the machine has.                                              */
                return(false);
            }

            /* The palette table, a small fixed array, made whatever the depth   */
            /* because the Into form asks for one only when it needs it.         */
            arrPalette = new byte[BMP_DECODE_PALETTE_BYTES];

            /* The one implementation, into the picture and table just made. */
            if (!BMP_TryDecodeInto(arrData, iOffset, iLength, arrPalette, imgNew, out sReason))
            {   /* A refusal past the headers; the picture is dropped. */
                return(false);
            }

            /* Published only now, so no failure above left a half-made image. */
            imgOut = imgNew;

            /* Header understood, pixels read, row order corrected. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* BMP_TryMeasureDecode:                                              */
        /*                                                                    */
        /* Reads a BMP's headers and gives the picture it describes -- width, */
        /* height, and 3 or 4 channels by the decode's channel rule, always   */
        /* 8-bit -- without reading a pixel or making an image, so a caller   */
        /* can size a picture for BMP_TryDecodeInto.  Its refusals are the    */
        /* decode's own header refusals, in its words.                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData   : Buffer holding the BMP file.  A null throws        */
        /*                 ArgumentNullException.                             */
        /*     iOffset   : Index of the first byte of the file.               */
        /*     iLength   : Byte count of the whole file.                      */
        /*     iWidth    : Receives the picture's width; 0 on refusal.        */
        /*     iHeight   : Receives its height; 0 on refusal.                 */
        /*     iChannels : Receives 3 or 4; 0 on refusal.                     */
        /*     sReason   : Receives "" or why the file was rejected.          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the headers describe a picture this decodes.  */
        /*--------------------------------------------------------------------*/

        public static bool BMP_TryMeasureDecode(byte[] arrData, int iOffset, int iLength,
                                                out int iWidth, out int iHeight,
                                                out int iChannels, out string sReason)
        {
            BYTER_clsReader brIn;
            uint            uMaskR;
            uint            uMaskG;
            uint            uMaskB;
            uint            uMaskA;
            int             iPixelOffset;
            int             iHeaderSize;
            int             iHeightRaw;
            int             iBitsPerPixel;
            int             iCompression;
            bool            bBottomUp;

            /* The shared header walk; what it learns past the shape is not   */
            /* needed here.                                                   */
            if (!Bmp_TryReadLayout(arrData, iOffset, iLength, out brIn, out iPixelOffset,
                                   out iHeaderSize, out iWidth, out iHeightRaw, out iHeight,
                                   out iBitsPerPixel, out iCompression, out uMaskR, out uMaskG,
                                   out uMaskB, out uMaskA, out iChannels, out bBottomUp,
                                   out sReason))
            {   /* The headers named their own problem; no size is reported. */
                iWidth    = 0;
                iHeight   = 0;
                iChannels = 0;
                return(false);
            }

            /* The headers describe a picture of that shape. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryReadLayout:                                                 */
        /*                                                                    */
        /* The header walk BMP_TryMeasureDecode and BMP_TryDecodeInto share:  */
        /* the window checked, a reader made over it, the headers parsed, the */
        /* height's sign turned into a row order, the size checked, and the   */
        /* channel count chosen by stb's rule.  One walk, so the measure and  */
        /* the decode can never disagree about a file's shape.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData       : Buffer holding the BMP file.  Must not be      */
        /*                     null.                                          */
        /*     iOffset       : Index of the first byte of the file.           */
        /*     iLength       : Byte count of the whole file.                  */
        /*     brOut         : Receives the reader, left after the headers.   */
        /*     iPixelOffset  : Receives the pixel data's offset.              */
        /*     iHeaderSize   : Receives the DIB header's size.                */
        /*     iWidth        : Receives the width.                            */
        /*     iHeightRaw    : Receives the stored height, sign included.     */
        /*     iHeight       : Receives the height's magnitude.               */
        /*     iBitsPerPixel : Receives the bit depth.                        */
        /*     iCompression  : Receives the compression identifier.           */
        /*     uMaskR        : Receives the red mask.                         */
        /*     uMaskG        : Receives the green mask.                       */
        /*     uMaskB        : Receives the blue mask.                        */
        /*     uMaskA        : Receives the alpha mask, 0 for none.           */
        /*     iChannels     : Receives 3 or 4.                               */
        /*     bBottomUp     : Receives true when rows are stored bottom-up.  */
        /*     sReason       : Receives "" or the first problem found.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the headers describe a picture this decodes.  */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryReadLayout(byte[] arrData, int iOffset, int iLength,
                                              out BYTER_clsReader brOut, out int iPixelOffset,
                                              out int iHeaderSize, out int iWidth, out int iHeightRaw,
                                              out int iHeight, out int iBitsPerPixel, out int iCompression,
                                              out uint uMaskR, out uint uMaskG, out uint uMaskB,
                                              out uint uMaskA, out int iChannels, out bool bBottomUp,
                                              out string sReason)
        {
            /* Every out argument defined before any test, as C# requires;   */
            /* their values on a refusal are not used.                       */
            brOut         = null;
            iPixelOffset  = 0;
            iHeaderSize   = 0;
            iWidth        = 0;
            iHeightRaw    = 0;
            iHeight       = 0;
            iBitsPerPixel = 0;
            iCompression  = 0;
            uMaskR        = 0u;
            uMaskG        = 0u;
            uMaskB        = 0u;
            uMaskA        = 0u;
            iChannels     = 0;
            bBottomUp     = false;
            sReason       = "";

            if (arrData == null)
            {   /* Missing argument, not malformed image data: the caller's bug,   */
                /* so a throw rather than a false, which means a bad file.         */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength, out sReason))
            {   /* The window itself is unusable; pass its reason up. */
                return(false);
            }

            /* A reader over the window, so every offset below, the file's     */
            /* own pixel offset included, counts from the file's first byte.   */
            brOut = new BYTER_clsReader(arrData, iOffset, iLength);

            if (!Bmp_TryParseHeader(brOut, out iPixelOffset, out iHeaderSize, out iWidth,
                                    out iHeightRaw, out iBitsPerPixel, out iCompression,
                                    out uMaskR, out uMaskG, out uMaskB, out uMaskA, out sReason))
            {   /* The header named its own problem. */
                return(false);
            }

            /* A POSITIVE height means bottom-up, which is the surprising   */
            /* default; negative means top-down.  See the file header.      */
            bBottomUp = (iHeightRaw > 0);

            if (iHeightRaw < 0)
            {   /* Top-down: the magnitude is the real height. */
                iHeight = -iHeightRaw;
            }
            else
            {   /* Bottom-up: the value is the height as it stands. */
                iHeight = iHeightRaw;
            }

            if (iWidth < 1 || iHeight < 1)
            {   /* A zero or negative width, or a zero height, has no pixels.   */
                /* The height's most negative value lands here too: negating    */
                /* int.MinValue leaves it negative.  Nothing is held yet.       */
                sReason = "BMP: dimensions " + iWidth.ToString() + "x" + iHeight.ToString() + " are not positive";
                return(false);
            }

            if (iWidth > IMG_clsBuffer.IMG_MAX_DIMENSION || iHeight > IMG_clsBuffer.IMG_MAX_DIMENSION)
            {   /* Over the buffer's per-side limit, stb's STBI_MAX_DIMENSIONS   */
                /* role: taken as corruption before any allocation is tried.     */
                sReason = "BMP: dimensions " + iWidth.ToString() + "x" + iHeight.ToString() + " exceed the limit";
                return(false);
            }

            /* stb's channel rule, kept exactly: an alpha MASK is what makes    */
            /* the image four-channel, not the bit depth.  The 24-bit special   */
            /* case is stb's, for a V4 header declaring an alpha mask beside    */
            /* 24-bit pixels that have nowhere to put alpha.  No file reaches   */
            /* it: Bmp_TryParseHeader refuses BI_BITFIELDS at 24 bits, and      */
            /* Bmp_SetMaskDefaults zeroes every other 24-bit file's masks, as   */
            /* stb does both.  Kept as stb keeps it.                            */
            if (iBitsPerPixel == 24 && uMaskA == 0xFF000000u)
            {   /* Alpha mask present but unstorable at this depth; ignore it. */
                iChannels = 3;
            }
            else if (uMaskA != 0u)
            {   /* A real alpha mask, so the image has four channels. */
                iChannels = 4;
            }
            else
            {   /* No alpha anywhere. */
                iChannels = 3;
            }

            /* The headers describe a picture this decoder reads. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* BMP_TryDecodeInto:                                                 */
        /*                                                                    */
        /* Decodes a BMP into a picture and a palette table the caller passes */
        /* in, so a caller decoding image after image makes them once.  The   */
        /* picture must be exactly the file's shape -- BMP_TryMeasureDecode's */
        /* width, height and channel count, 8-bit -- its array that size or   */
        /* larger; the table is BMP_DECODE_PALETTE_BYTES or longer and is     */
        /* needed only by a palettised file (1, 4 or 8 bits, RLE included),   */
        /* so it may be null for the direct depths.  Nothing picture-sized is */
        /* allocated here; the byte reader over the file is a small object.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData    : Buffer holding the BMP file.  Must not be null.   */
        /*     iOffset    : Index of the first byte of the file.              */
        /*     iLength    : Byte count of the whole file.                     */
        /*     arrPalette : The caller's palette table, or null when the file */
        /*                  is not palettised; overwritten when used.         */
        /*     imgOut     : The caller's picture, written in place.  A null   */
        /*                  throws ArgumentNullException.                     */
        /*     sReason    : Receives "" on success, or why the file was       */
        /*                  rejected.                                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when imgOut holds the decoded image; false on      */
        /*            invalid input or a wrong picture or table, its samples  */
        /*            then undefined.                                         */
        /*--------------------------------------------------------------------*/

        public static bool BMP_TryDecodeInto(byte[] arrData, int iOffset, int iLength,
                                             byte[] arrPalette, IMG_clsBuffer imgOut,
                                             out string sReason)
        {
            BYTER_clsReader brIn;
            uint            uMaskR;
            uint            uMaskG;
            uint            uMaskB;
            uint            uMaskA;
            uint            uAllAlpha;
            int             iPixelOffset;
            int             iHeaderSize;
            int             iWidth;
            int             iHeightRaw;
            int             iHeight;
            int             iBitsPerPixel;
            int             iCompression;
            int             iPaletteSize;
            int             iChannels;
            bool            bBottomUp;
            bool            bAlphaFixup;

            /* The headers first, every refusal in the measure's words; a   */
            /* null buffer throws there.                                    */
            if (!Bmp_TryReadLayout(arrData, iOffset, iLength, out brIn, out iPixelOffset,
                                   out iHeaderSize, out iWidth, out iHeightRaw, out iHeight,
                                   out iBitsPerPixel, out iCompression, out uMaskR, out uMaskG,
                                   out uMaskB, out uMaskA, out iChannels, out bBottomUp,
                                   out sReason))
            {   /* The file is refused; nothing has been written. */
                return(false);
            }

            if (imgOut == null)
            {   /* A missing picture is a caller's bug, as a missing buffer is. */
                throw new ArgumentNullException("imgOut");
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgOut, out sReason))
            {   /* A picture whose own fields cannot be trusted: its geometry,   */
                /* depth, live array or sample extent.                           */
                return(false);
            }

            if (imgOut.IMG_iWidth != iWidth || imgOut.IMG_iHeight != iHeight ||
                imgOut.IMG_iChannels != iChannels || imgOut.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
            {   /* Not the file's shape: refused rather than decoded into a   */
                /* picture that would describe the pixels wrongly.            */
                sReason = "BMP: the output picture is " + imgOut.IMG_iWidth.ToString() + "x" +
                          imgOut.IMG_iHeight.ToString() + ", " + imgOut.IMG_iChannels.ToString() +
                          " channels, " + imgOut.IMG_iBitsPerSample.ToString() + "-bit; the file needs " +
                          iWidth.ToString() + "x" + iHeight.ToString() + ", " + iChannels.ToString() +
                          " channels, 8-bit";
                return(false);
            }

            /* Palette, for the sub-16-bit depths.  Absent otherwise, and the   */
            /* direct path below never reads the table or this count.           */
            iPaletteSize = 0;

            if (iBitsPerPixel < 16)
            {   /* Palettised: the table sits between the DIB header and the   */
                /* pixels, read into the caller's table, which must hold a     */
                /* full 256 entries whatever this file declares.               */
                if (arrPalette == null || arrPalette.Length < BMP_DECODE_PALETTE_BYTES)
                {   /* No room for the colors. */
                    sReason = "BMP: a palettised file needs a " + BMP_DECODE_PALETTE_BYTES.ToString() +
                              "-byte palette table";
                    return(false);
                }

                if (!Bmp_TryReadPalette(brIn, iHeaderSize, iPixelOffset,
                                        arrPalette, out iPaletteSize, out sReason))
                {   /* The palette could not be read; the reader says why. */
                    return(false);
                }
            }
            else if (iPixelOffset < brIn.BYTER_Position() ||
                     (iPixelOffset - brIn.BYTER_Position()) > BMP_MAX_EXTRA_DATA)
            {   /* Direct color, with no palette, so the pixels follow the       */
                /* headers -- the reader stands just past them -- with at most   */
                /* BMP_MAX_EXTRA_DATA bytes between, as stb's no-palette test    */
                /* has it.  An offset inside the headers would decode them as    */
                /* pixels and report success; one far past them is a corrupt     */
                /* file.  Nothing has been written to the picture yet.           */
                sReason = "BMP: pixel data offset " + iPixelOffset.ToString() + " is not within " +
                          BMP_MAX_EXTRA_DATA.ToString() + " bytes after the " +
                          brIn.BYTER_Position().ToString() + " bytes of headers";
                return(false);
            }

            /* Seek to the pixel data.  stb tracks a running "extra_read"      */
            /* count and skips relative to it; using the file's own absolute   */
            /* offset instead is equivalent and removes a whole class of       */
            /* off-by-one, because the offset is exactly what the field        */
            /* means.  The tests above have placed it after the headers.       */
            if (!brIn.BYTER_TrySeek(iPixelOffset))
            {   /* The declared pixel offset is outside the file. */
                sReason = "BMP: pixel data offset " + iPixelOffset.ToString() + " is outside the file";
                return(false);
            }

            /* Starts at zero for every path, as the only path that writes it   */
            /* is the direct one.                                               */
            uAllAlpha = 0u;

            /* The fixup is armed only for a 32-bit BI_RGB file, where stb's      */
            /* all_a starts at zero: there the defaults gave the file an alpha    */
            /* mask it never stated.  Every other file keeps its alpha as read.   */
            bAlphaFixup = (iBitsPerPixel == 32 && iCompression == BMP_BI_RGB);

            if (iCompression == BMP_BI_RLE8 || iCompression == BMP_BI_RLE4)
            {   /* Run-length encoded palettised data.  A different shape     */
                /* entirely from the packed-row form below: the stream is a   */
                /* sequence of operations rather than rows of indices.        */
                if (!Bmp_TryDecodeRle(brIn, imgOut, arrPalette, iPaletteSize,
                                      iBitsPerPixel, iChannels, out sReason))
                {   /* The RLE stream was malformed; the decoder says how. */
                    return(false);
                }
            }
            else if (iBitsPerPixel < 16)
            {   /* Palettised path: indices into the table just read. */
                if (!Bmp_TryDecodePalettised(brIn, imgOut, arrPalette, iPaletteSize,
                                             iBitsPerPixel, iChannels, out sReason))
                {   /* Pixel data ran out or an index was out of range. */
                    return(false);
                }
            }
            else
            {   /* Direct-color path: 16, 24 or 32 bits per pixel. */
                if (!Bmp_TryDecodeDirect(brIn, imgOut, iBitsPerPixel, iChannels,
                                         uMaskR, uMaskG, uMaskB, uMaskA,
                                         out uAllAlpha, out sReason))
                {   /* Pixel data ran out, or the masks were unusable. */
                    return(false);
                }
            }

            /* THE COMPATIBILITY FIXUP, from stb; the file header says why.      */
            /* Armed only as above, so a palettised, RLE or BI_BITFIELDS image   */
            /* is never touched, and a stated alpha of zero stays transparent.   */
            if (iChannels == 4 && bAlphaFixup && uAllAlpha == 0u)
            {   /* A 32-bit BI_RGB file whose every alpha was zero: the whole   */
                /* channel is taken as opaque.                                  */
                Bmp_ForceOpaque(imgOut);
            }

            /* The flip comes last, as every path above wrote stored rows from   */
            /* the buffer's top and the fixup is indifferent to row order.       */
            if (bBottomUp)
            {   /* The file stored the bottom row first, so put it back. */
                Bmp_FlipVertically(imgOut);
            }

            /* Header understood, pixels read, row order corrected. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryParseHeader:                                                */
        /*                                                                    */
        /* Reads the 14-byte file header and the DIB header that follows it,  */
        /* resolving the channel masks for whichever dialect this is.         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo           : Reader positioned at the file's first byte;   */
        /*                      left positioned after the DIB header.         */
        /*     iOffsetOut     : Receives the pixel-data offset.               */
        /*     iHeaderSizeOut : Receives the DIB header size.                 */
        /*     iWidthOut      : Receives the width.                           */
        /*     iHeightOut     : Receives the RAW height, sign included.       */
        /*     iBppOut        : Receives the bits per pixel.                  */
        /*     iCompressOut   : Receives the compression identifier.          */
        /*     uMaskROut      : Receives the red channel mask.                */
        /*     uMaskGOut      : Receives the green channel mask.              */
        /*     uMaskBOut      : Receives the blue channel mask.               */
        /*     uMaskAOut      : Receives the alpha channel mask, 0 for none.  */
        /*     sReason        : Receives "" or the first problem found.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the header is a dialect this codec reads;     */
        /*            false a refusal, the outs then cleared and not to be    */
        /*            used.                                                   */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryParseHeader(BYTER_clsReader brIo, out int iOffsetOut,
                                               out int iHeaderSizeOut, out int iWidthOut,
                                               out int iHeightOut, out int iBppOut,
                                               out int iCompressOut, out uint uMaskROut,
                                               out uint uMaskGOut, out uint uMaskBOut,
                                               out uint uMaskAOut, out string sReason)
        {
            uint uOffset;
            uint uHeaderSize;
            uint uWidth;
            uint uHeight;
            int iPlanes;
            int i;

            /* Every out cleared first, so a refusal anywhere below leaves a   */
            /* defined set behind; the caller reads none of them on false.     */
            iOffsetOut     = 0;
            iHeaderSizeOut = 0;
            iWidthOut      = 0;
            iHeightOut     = 0;
            iBppOut        = 0;
            iCompressOut   = BMP_BI_RGB;
            uMaskROut      = 0u;
            uMaskGOut      = 0u;
            uMaskBOut      = 0u;
            uMaskAOut      = 0u;
            sReason        = "";

            if (brIo.BYTER_Remaining() < BMP_FILE_HEADER_SIZE)
            {   /* Not even a file header's worth of bytes. */
                sReason = "BMP: file is too short to hold a header";
                return(false);
            }

            if (!Bmp_TryExpectByte(brIo, (int)'B', out sReason) ||
                !Bmp_TryExpectByte(brIo, (int)'M', out sReason))
            {   /* Missing the "BM" signature; not a BMP at all.  One message    */
                /* replaces whichever of Bmp_TryExpectByte's it wrote, as the    */
                /* length test above has already ruled the truncated case out.   */
                sReason = "BMP: missing 'BM' signature";
                return(false);
            }

            /* The file size, which nothing here needs, and two reserved words.   */
            /* The length test above covers all three.                            */
            brIo.BYTER_TrySkip(4);
            brIo.BYTER_TrySkip(2);
            brIo.BYTER_TrySkip(2);

            if (!brIo.BYTER_TryReadU32LE(out uOffset))
            {   /* Truncated before the pixel offset. */
                sReason = "BMP: truncated file header";
                return(false);
            }

            if (!brIo.BYTER_TryReadU32LE(out uHeaderSize))
            {   /* Truncated before the DIB header's own length field. */
                sReason = "BMP: truncated DIB header";
                return(false);
            }

            /* Read as unsigned then range-checked before narrowing, so a   */
            /* damaged 0xFFFFFFFF cannot arrive as -1 and pass a later      */
            /* "is it positive" test.  stb's own test is the same idea      */
            /* with a signed read.                                          */
            if (uOffset > (uint)int.MaxValue || uHeaderSize > (uint)int.MaxValue)
            {   /* Absurd values; corrupt header. */
                sReason = "BMP: header offset or size is implausibly large";
                return(false);
            }

            /* The narrowing the test above has made safe. */
            iOffsetOut     = (int)uOffset;
            iHeaderSizeOut = (int)uHeaderSize;

            if (iHeaderSizeOut != BMP_HDR_CORE && iHeaderSizeOut != BMP_HDR_INFO &&
                iHeaderSizeOut != BMP_HDR_A56 && iHeaderSizeOut != BMP_HDR_V4 &&
                iHeaderSizeOut != BMP_HDR_V5)
            {   /* An unknown dialect.  Refusing beats guessing at field positions. */
                sReason = "BMP: DIB header size " + iHeaderSizeOut.ToString() +
                          " is not 12, 40, 56, 108 or 124";
                return(false);
            }

            if (iHeaderSizeOut == BMP_HDR_CORE)
            {   /* OS/2 core header stores the dimensions as 16-bit values. */
                if (!brIo.BYTER_TryReadU16LE(out iWidthOut) ||
                    !brIo.BYTER_TryReadU16LE(out iHeightOut))
                {   /* Truncated inside the core header. */
                    sReason = "BMP: truncated BITMAPCOREHEADER";
                    return(false);
                }
            }
            else
            {   /* Every later header stores them as signed 32-bit values,     */
                /* and the SIGN of the height is what selects the row order.   */
                if (!brIo.BYTER_TryReadU32LE(out uWidth) || !brIo.BYTER_TryReadU32LE(out uHeight))
                {   /* Truncated inside the DIB header. */
                    sReason = "BMP: truncated DIB header dimensions";
                    return(false);
                }

                /* Reinterpreted, not range-tested: the bit pattern IS the   */
                /* signed value, and the caller judges width and height.     */
                iWidthOut  = unchecked((int)uWidth);
                iHeightOut = unchecked((int)uHeight);
            }

            if (!brIo.BYTER_TryReadU16LE(out iPlanes))
            {   /* Truncated before the plane count. */
                sReason = "BMP: truncated before the plane count";
                return(false);
            }

            if (iPlanes != 1)
            {   /* Microsoft's BITMAPINFOHEADER says this value must be 1, and   */
                /* stb refuses anything else too.                                */
                sReason = "BMP: plane count " + iPlanes.ToString() + " is not 1";
                return(false);
            }

            if (!brIo.BYTER_TryReadU16LE(out iBppOut))
            {   /* Truncated before the bit depth. */
                sReason = "BMP: truncated before the bit depth";
                return(false);
            }

            if (iHeaderSizeOut == BMP_HDR_CORE)
            {   /* The core header ends here; it has no compression field and   */
                /* no masks, so the defaults stand.                             */
                Bmp_SetMaskDefaults(iBppOut, BMP_BI_RGB, ref uMaskROut, ref uMaskGOut,
                                    ref uMaskBOut, ref uMaskAOut);
                return(true);
            }

            if (!brIo.BYTER_TryReadU32LE(out uWidth))
            {   /* Truncated before the compression field (uWidth is reused as   */
                /* its scratch read).                                            */
                sReason = "BMP: truncated before the compression field";
                return(false);
            }

            /* Reinterpreted as signed, so a wild value fails the tests below   */
            /* as "not recognised" whichever way its top bit lies.              */
            iCompressOut = unchecked((int)uWidth);

            if (iCompressOut == BMP_BI_RLE8 && iBppOut != 8)
            {   /* BI_RLE8 is defined only for 8-bit images. */
                sReason = "BMP: BI_RLE8 requires 8 bits per pixel, not " + iBppOut.ToString();
                return(false);
            }

            if (iCompressOut == BMP_BI_RLE4 && iBppOut != 4)
            {   /* BI_RLE4 is defined only for 4-bit images. */
                sReason = "BMP: BI_RLE4 requires 4 bits per pixel, not " + iBppOut.ToString();
                return(false);
            }

            if (iCompressOut == BMP_BI_JPEG || iCompressOut == BMP_BI_PNG)
            {   /* A whole other file embedded in the BMP container. */
                sReason = "BMP: embedded JPEG/PNG compression is not supported";
                return(false);
            }

            if (iCompressOut != BMP_BI_RGB && iCompressOut != BMP_BI_BITFIELDS &&
                iCompressOut != BMP_BI_RLE8 && iCompressOut != BMP_BI_RLE4)
            {   /* Any other value: one this codec does not read, whether or   */
                /* not the format defines it.                                  */
                sReason = "BMP: compression " + iCompressOut.ToString() + " is not recognised";
                return(false);
            }

            if ((iCompressOut == BMP_BI_RLE8 || iCompressOut == BMP_BI_RLE4) && iHeightOut < 0)
            {   /* Microsoft's own rule (BITMAPINFOHEADER: for compressed       */
                /* formats biHeight must be positive).  Refusing it is not      */
                /* strictness for its own sake -- the delta is defined as       */
                /* moving UP from the current position, which needs the first   */
                /* stored row to be the bottom one.                             */
                sReason = "BMP: a top-down DIB cannot be RLE compressed";
                return(false);
            }

            if (iCompressOut == BMP_BI_BITFIELDS && iBppOut != 16 && iBppOut != 32)
            {   /* Masks only mean anything at the two depths that have spare bits. */
                sReason = "BMP: BI_BITFIELDS requires 16 or 32 bits per pixel, not " + iBppOut.ToString();
                return(false);
            }

            /* Image byte size (0 is legal), the two resolutions, colors used    */
            /* and important colors: nothing below reads any of them, but they   */
            /* are part of the header, so a file that ends inside them is        */
            /* refused.  A skip that fails leaves the reader where it was, and   */
            /* nothing later would notice: the pixel offset could then point     */
            /* inside the declared header and its bytes decode as pixels.        */
            if (!brIo.BYTER_TrySkip(4) || !brIo.BYTER_TrySkip(4) || !brIo.BYTER_TrySkip(4) ||
                !brIo.BYTER_TrySkip(4) || !brIo.BYTER_TrySkip(4))
            {   /* The declared header runs past the end of the file. */
                sReason = "BMP: the file ends inside its " + iHeaderSizeOut.ToString() + "-byte header";
                return(false);
            }

            if (iHeaderSizeOut == BMP_HDR_INFO)
            {   /* BITMAPINFOHEADER: it holds no masks, so at BI_BITFIELDS   */
                /* three follow it, and a direct depth otherwise takes the   */
                /* defaults; a palettised one needs none.                    */
                if (iBppOut == 16 || iBppOut == 32)
                {   /* These depths need masks, from the header or by default. */
                    if (iCompressOut == BMP_BI_BITFIELDS)
                    {   /* Three explicit masks follow the header proper. */
                        if (!brIo.BYTER_TryReadU32LE(out uMaskROut) ||
                            !brIo.BYTER_TryReadU32LE(out uMaskGOut) ||
                            !brIo.BYTER_TryReadU32LE(out uMaskBOut))
                        {   /* Truncated inside the mask triple. */
                            sReason = "BMP: truncated BI_BITFIELDS masks";
                            return(false);
                        }

                        if (uMaskROut == uMaskGOut && uMaskGOut == uMaskBOut)
                        {   /* Three identical masks cannot separate three      */
                            /* channels.  stb refuses this outright and notes   */
                            /* it is undocumented but produced by Photoshop.    */
                            sReason = "BMP: BI_BITFIELDS masks are all identical";
                            return(false);
                        }
                    }
                    else
                    {   /* BI_RGB at these depths uses the standard layouts. */
                        Bmp_SetMaskDefaults(iBppOut, iCompressOut, ref uMaskROut, ref uMaskGOut,
                                            ref uMaskBOut, ref uMaskAOut);
                    }
                }
            }
            else
            {   /* The 56-byte BITMAPV3INFOHEADER, V4 and V5: four masks in   */
                /* the header proper.  The 56-byte one ends with them; stb    */
                /* skips them, the departure the file header records.         */
                if (!brIo.BYTER_TryReadU32LE(out uMaskROut) ||
                    !brIo.BYTER_TryReadU32LE(out uMaskGOut) ||
                    !brIo.BYTER_TryReadU32LE(out uMaskBOut) ||
                    !brIo.BYTER_TryReadU32LE(out uMaskAOut))
                {   /* Truncated inside the header's mask quad. */
                    sReason = "BMP: truncated header masks";
                    return(false);
                }

                if (iCompressOut != BMP_BI_BITFIELDS)
                {   /* The color masks are only authoritative in BI_BITFIELDS     */
                    /* mode (stb, "as per docs"); otherwise the defaults win at   */
                    /* 16 and 32 bits -- the header's alpha mask kept at 16, as   */
                    /* stb keeps it -- and every mask is zero at any other        */
                    /* depth.                                                     */
                    Bmp_SetMaskDefaults(iBppOut, iCompressOut, ref uMaskROut, ref uMaskGOut,
                                        ref uMaskBOut, ref uMaskAOut);
                }

                if (iHeaderSizeOut != BMP_HDR_A56)
                {   /* V4 or V5: the color space type, then twelve words of      */
                    /* endpoints and gamma, none of which affects a pixel this   */
                    /* codec writes.  Each skip is tested, so a header cut       */
                    /* short is refused by name rather than read as if whole.    */
                    if (!brIo.BYTER_TrySkip(4))
                    {   /* Truncated before the color space type. */
                        sReason = "BMP: truncated V4/V5 header";
                        return(false);
                    }

                    for (i = 0; i < 12; i++)
                    {   /* One color space word per iteration. */
                        if (!brIo.BYTER_TrySkip(4))
                        {   /* Truncated inside the endpoints or the gamma. */
                            sReason = "BMP: truncated V4/V5 header";
                            return(false);
                        }
                    }

                    if (iHeaderSizeOut == BMP_HDR_V5)
                    {   /* V5 adds rendering intent, the ICC profile's offset   */
                        /* and size, and a reserved word.  No profile is ever   */
                        /* applied.                                             */
                        for (i = 0; i < 4; i++)
                        {   /* One V5 word per iteration. */
                            if (!brIo.BYTER_TrySkip(4))
                            {   /* Truncated inside V5's last four words. */
                                sReason = "BMP: truncated V5 header";
                                return(false);
                            }
                        }
                    }
                }
            }

            /* Header understood and masks resolved. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_SetMaskDefaults:                                               */
        /*                                                                    */
        /* Fills in the channel masks a BI_RGB file does not state.           */
        /*                                                                    */
        /* 16-bit BI_RGB is X1R5G5B5 -- five bits each with one wasted, NOT   */
        /* R5G6B5 (Microsoft's BITMAPINFOHEADER: "always RGB 555").  Assuming */
        /* 565 reads red and green one bit out of place, halving the red and  */
        /* leaning the picture green, which is exactly the kind of "nearly    */
        /* right" bug that survives casual inspection.                        */
        /*                                                                    */
        /* Transcoded from stbi__bmp_set_mask_defaults: at any depth but 16   */
        /* and 32 every mask is zero, as stb's last branch has it, since      */
        /* masks mean nothing there and an alpha mask left standing would     */
        /* give a palettised or 24-bit image a fourth channel.  Only the      */
        /* 56-byte, V4 and V5 calls can arrive holding a mask there.  stb     */
        /* applies that branch to BI_RGB alone and refuses RLE; this file     */
        /* reads RLE and zeroes its masks the same way.                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iBpp        : Bits per pixel.                                  */
        /*     iCompress   : Compression identifier.                          */
        /*     uMaskRIo    : Red mask, written when a default applies.        */
        /*     uMaskGIo    : Green mask.                                      */
        /*     uMaskBIo    : Blue mask.                                       */
        /*     uMaskAIo    : Alpha mask.                                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void        : Masks are written through the ref parameters.    */
        /*--------------------------------------------------------------------*/

        private static void Bmp_SetMaskDefaults(int iBpp, int iCompress, ref uint uMaskRIo,
                                                ref uint uMaskGIo, ref uint uMaskBIo,
                                                ref uint uMaskAIo)
        {
            if (iCompress == BMP_BI_BITFIELDS)
            {   /* The file stated its own masks; never override them. */
                return;
            }

            if (iBpp == 16)
            {   /* X1R5G5B5, the format's actual 16-bit layout.  The alpha    */
                /* mask is left as the header gave it, as stb's 16-bit        */
                /* branch leaves it: a 56-byte, V4 or V5 header naming the    */
                /* spare bit as alpha gives the image a fourth channel from   */
                /* it, and no all-alpha-zero fix-up applies at 16 bits        */
                /* (stb's applies at 32 alone), so a file whose alpha bit     */
                /* is never set reads fully transparent, as it does in stb.   */
                uMaskRIo = 31u << 10;
                uMaskGIo = 31u << 5;
                uMaskBIo = 31u;
            }
            else if (iBpp == 32)
            {   /* B, G, R, A in memory order, so A occupies the top byte.       */
                /* The alpha mask being set here is what makes a 32-bit BI_RGB   */
                /* file decode as four channels, and is why the                  */
                /* all-alpha-zero fixup exists at all.                           */
                uMaskRIo = 0xFFu << 16;
                uMaskGIo = 0xFFu << 8;
                uMaskBIo = 0xFFu;
                uMaskAIo = 0xFFu << 24;
            }
            else
            {   /* Any other depth: no masks apply, so none is left standing. */
                uMaskRIo = 0u;
                uMaskGIo = 0u;
                uMaskBIo = 0u;
                uMaskAIo = 0u;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryReadPalette:                                                */
        /*                                                                    */
        /* Reads the color table that sits between the DIB header and the     */
        /* pixel data, for the 1, 4 and 8 bit depths.                         */
        /*                                                                    */
        /* Entries are 4 bytes (B, G, R, unused) in every dialect except the  */
        /* 12-byte OS/2 core header, where they are 3 bytes with no padding.  */
        /*                                                                    */
        /* THE ENTRY COUNT IS DERIVED FROM THE PIXEL OFFSET rather than from  */
        /* the header's "colors used" field, which is routinely zero even     */
        /* when a palette is present.  The space between the end of the       */
        /* header and the start of the pixels is the palette, so its size     */
        /* divided by the entry size is the count.  stb computes this with a  */
        /* running "extra_read" counter; the absolute arithmetic here is      */
        /* easier to check against the file layout, and differs in one case:  */
        /* for the 12-byte header stb subtracts 24, not 12, and so counts     */
        /* four entries fewer in a full 256-entry table than this does.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo          : Reader; repositioned to the palette and left   */
        /*                     after it.                                      */
        /*     iHeaderSize   : DIB header size, which selects the entry size. */
        /*     iPixelOffset  : Where the pixel data begins.                   */
        /*     arrPalette    : The caller's table, BMP_DECODE_PALETTE_BYTES   */
        /*                     long or longer; filled with 4 bytes per entry  */
        /*                     as R, G, B, A, the rest of the table zeroed.   */
        /*     iCountOut     : Receives the entry count.                      */
        /*     sReason       : Receives "" or the problem found.              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when a usable palette was read; false a refusal,   */
        /*            the count then 0.                                       */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryReadPalette(BYTER_clsReader brIo, int iHeaderSize, int iPixelOffset,
                                               byte[] arrPalette, out int iCountOut, out string sReason)
        {
            int iEntrySize;
            int iPaletteStart;
            int iPaletteBytes;
            int iCount;
            int iRed;
            int iGreen;
            int iBlue;
            int i;

            /* Fail closed: no entries until the last lines. */
            iCountOut = 0;
            sReason   = "";

            if (iHeaderSize == BMP_HDR_CORE)
            {   /* OS/2 entries are three bytes with no padding byte. */
                iEntrySize = 3;
            }
            else
            {   /* Every later dialect pads each entry to four bytes. */
                iEntrySize = 4;
            }

            /* The gap between the two headers' end and the pixels.  Neither    */
            /* can overflow: the header size is one of five small values, and   */
            /* the offset was range-tested as non-negative.                     */
            iPaletteStart = BMP_FILE_HEADER_SIZE + iHeaderSize;
            iPaletteBytes = iPixelOffset - iPaletteStart;

            if (iPaletteBytes < 0)
            {   /* The pixel data claims to start inside the header. */
                sReason = "BMP: pixel offset " + iPixelOffset.ToString() +
                          " points inside the header";
                return(false);
            }

            /* Whole entries only; a partial one at the gap's end is ignored,   */
            /* since the caller seeks to the pixels by the offset regardless.   */
            iCount = iPaletteBytes / iEntrySize;

            if (iCount < 1)
            {   /* A sub-16-bit image with no palette cannot be decoded at all. */
                sReason = "BMP: " + iEntrySize.ToString() +
                          "-byte palette expected before the pixels, but none is present";
                return(false);
            }

            if (iCount > BMP_MAX_PALETTE)
            {   /* More entries than an index can name; the gap is not a palette. */
                if (iPaletteBytes > (BMP_MAX_PALETTE * iEntrySize) + BMP_MAX_EXTRA_DATA)
                {   /* And far too large to be slack, so the header is corrupt. */
                    sReason = "BMP: " + iPaletteBytes.ToString() +
                              " bytes between header and pixels is not a plausible palette";
                    return(false);
                }

                /* Slack after a full table: the table is read and the rest   */
                /* left unread, where stb's "psize > 256" refuses the file.   */
                iCount = BMP_MAX_PALETTE;
            }

            if (!brIo.BYTER_TrySeek(iPaletteStart))
            {   /* The palette would start outside the file. */
                sReason = "BMP: palette offset is outside the file";
                return(false);
            }

            /* The caller's table is always the full size, whatever iCount is,    */
            /* and cleared whole first, so the entries past iCount are zero: an   */
            /* index past iCount is refused by its users, never read from here.   */
            Array.Clear(arrPalette, 0, BMP_DECODE_PALETTE_BYTES);

            for (i = 0; i < iCount; i++)
            {   /* Stored B, G, R -- reversed into R, G, B on the way in, so   */
                /* the rest of this codec never thinks about BMP's order.      */
                if (!brIo.BYTER_TryReadU8(out iBlue) ||
                    !brIo.BYTER_TryReadU8(out iGreen) ||
                    !brIo.BYTER_TryReadU8(out iRed))
                {   /* Ran out of file inside the palette. */
                    sReason = "BMP: truncated palette at entry " + i.ToString();
                    return(false);
                }

                if (iEntrySize == 4)
                {   /* Discard the padding byte, which is not an alpha value. */
                    brIo.BYTER_TrySkip(1);
                }

                /* R, G, B, then an opaque alpha the palettised paths never read. */
                arrPalette[(i * 4)]     = (byte)iRed;
                arrPalette[(i * 4) + 1] = (byte)iGreen;
                arrPalette[(i * 4) + 2] = (byte)iBlue;
                arrPalette[(i * 4) + 3] = 255;
            }

            /* The count, now that every entry has been read. */
            iCountOut = iCount;

            /* A palette of iCount entries, in R, G, B, A order. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryDecodePalettised:                                           */
        /*                                                                    */
        /* Decodes the 1, 4 and 8 bit depths, expanding each index through    */
        /* the color table.                                                   */
        /*                                                                    */
        /* Rows are written top-to-bottom into the buffer regardless of the   */
        /* file's row order; the caller flips afterwards if the file was      */
        /* bottom-up.  Doing it in one pass at the end is simpler than        */
        /* writing rows backwards here and getting the padding wrong.         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo          : Reader positioned at the pixel data.           */
        /*     imgIo         : Destination buffer, written in place.          */
        /*     arrPalette    : Color table, R, G, B, A per entry.             */
        /*     iPaletteSize  : Number of valid entries, every index checked   */
        /*                     against it.                                    */
        /*     iBpp          : 1, 4 or 8.                                     */
        /*     iChannels     : 3 or 4, matching the destination.              */
        /*     sReason       : Receives "" or the problem found.              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when every row was decoded; false a refusal, the   */
        /*            picture's samples then undefined.                       */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryDecodePalettised(BYTER_clsReader brIo, IMG_clsBuffer imgIo,
                                                    byte[] arrPalette, int iPaletteSize,
                                                    int iBpp, int iChannels, out string sReason)
        {
            int iRowBytes;
            int iPad;
            int iDest;
            int iIndex;
            int iByte;
            int iBitOffset;
            int iX;
            int iY;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (iBpp == 1)
            {   /* One bit per pixel, eight pixels per byte. */
                iRowBytes = (imgIo.IMG_iWidth + 7) >> 3;
            }
            else if (iBpp == 4)
            {   /* Two pixels per byte, high nibble first. */
                iRowBytes = (imgIo.IMG_iWidth + 1) >> 1;
            }
            else if (iBpp == 8)
            {   /* One byte per pixel. */
                iRowBytes = imgIo.IMG_iWidth;
            }
            else
            {   /* Any other depth under 16, 2 bits included: stb's "bad bpp".   */
                /* The picture stays its owner's, to drop or reuse.              */
                sReason = "BMP: " + iBpp.ToString() + " bits per pixel is not supported";
                return(false);
            }

            /* Every row is padded up to a four-byte boundary.  The negation   */
            /* trick is stb's and reads oddly: (-n) & 3 is the number of       */
            /* bytes needed to round n up to a multiple of four.  The          */
            /* destination runs straight through the buffer from its start.    */
            iPad  = (-iRowBytes) & 3;
            iDest = 0;

            for (iY = 0; iY < imgIo.IMG_iHeight; iY++)
            {   /* One stored row per iteration.  The packed byte and its   */
                /* bit position start clean, as a row never continues the   */
                /* last row's byte: the padding sits between them.          */
                iByte      = 0;
                iBitOffset = 0;

                for (iX = 0; iX < imgIo.IMG_iWidth; iX++)
                {   /* Pull the next index out of the packed row. */
                    if (iBpp == 8)
                    {   /* A whole byte per pixel; no unpacking needed. */
                        if (!brIo.BYTER_TryReadU8(out iIndex))
                        {   /* Pixel data ran out mid-row. */
                            sReason = "BMP: pixel data ran out at row " + iY.ToString();
                            return(false);
                        }
                    }
                    else if (iBpp == 4)
                    {   /* Two pixels per byte, most significant nibble first. */
                        if ((iX & 1) == 0)
                        {   /* Even column: fetch a fresh byte and take its high nibble. */
                            if (!brIo.BYTER_TryReadU8(out iByte))
                            {   /* Pixel data ran out mid-row. */
                                sReason = "BMP: pixel data ran out at row " + iY.ToString();
                                return(false);
                            }

                            iIndex = (iByte >> 4) & 0x0F;
                        }
                        else
                        {   /* Odd column: the low nibble of the byte already read. */
                            iIndex = iByte & 0x0F;
                        }
                    }
                    else
                    {   /* One bit per pixel, most significant bit first. */
                        if ((iX & 7) == 0)
                        {   /* Start of a new byte's worth of pixels. */
                            if (!brIo.BYTER_TryReadU8(out iByte))
                            {   /* Pixel data ran out mid-row. */
                                sReason = "BMP: pixel data ran out at row " + iY.ToString();
                                return(false);
                            }

                            iBitOffset = 7;
                        }

                        /* The current bit, then on to the next one down. */
                        iIndex     = (iByte >> iBitOffset) & 0x01;
                        iBitOffset = iBitOffset - 1;
                    }

                    if (iIndex >= iPaletteSize)
                    {   /* An index past the end of the table.  Refusing beats   */
                        /* reading whatever happens to be in the array.          */
                        sReason = "BMP: palette index " + iIndex.ToString() +
                                  " is beyond the " + iPaletteSize.ToString() + " entry table";
                        return(false);
                    }

                    /* The table is R, G, B already, so the pixel copies across. */
                    imgIo.IMG_arrSamples8[iDest]     = arrPalette[(iIndex * 4)];
                    imgIo.IMG_arrSamples8[iDest + 1] = arrPalette[(iIndex * 4) + 1];
                    imgIo.IMG_arrSamples8[iDest + 2] = arrPalette[(iIndex * 4) + 2];
                    iDest = iDest + 3;

                    if (iChannels == 4)
                    {   /* Palettised images have no alpha, so every pixel is opaque. */
                        imgIo.IMG_arrSamples8[iDest] = 255;
                        iDest = iDest + 1;
                    }
                }

                /* A failed skip is not tested: the last row's padding may be   */
                /* missing from a file that still holds every pixel, and the    */
                /* next row's read catches anything that matters.               */
                brIo.BYTER_TrySkip(iPad);
            }

            /* Every row expanded through the palette. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryDecodeRle:                                                  */
        /*                                                                    */
        /* Decodes BI_RLE8 and BI_RLE4 run-length compressed palettised data. */
        /*                                                                    */
        /* WRITTEN FROM MICROSOFT'S SPECIFICATION ("Bitmap Compression" in    */
        /* the Windows GDI documentation), NOT TRANSCODED, because stb's      */
        /* header declares its scope as "BMP non-1bpp, non-RLE" and refuses   */
        /* these two compressions outright.  Where a capability is needed and */
        /* no usable source exists, this library writes its own from the      */
        /* specification rather than narrowing what it supports.              */
        /*                                                                    */
        /* THE STREAM IS OPERATIONS, NOT ROWS.  Everywhere else in BMP the    */
        /* pixel data is rows of packed samples with a known length; here it  */
        /* is a sequence of byte pairs, each an instruction:                  */
        /*                                                                    */
        /*   n>0, v      ENCODED MODE.  Emit n pixels.  For RLE8 all of them  */
        /*               are index v; for RLE4 they alternate between v's     */
        /*               high and low nibble, starting high.                  */
        /*   0, 0        END OF LINE.  Move to the start of the next row.     */
        /*   0, 1        END OF BITMAP.  Stop.                                */
        /*   0, 2, dx,dy DELTA.  Move right dx and up dy, LEAVING THE         */
        /*               SKIPPED PIXELS ALONE.                                */
        /*   0, n>=3     ABSOLUTE MODE.  n literal pixels follow, packed as   */
        /*               for the depth, then padded so the run occupies an    */
        /*               even number of bytes.                                */
        /*                                                                    */
        /* THE DELTA IS THE OPERATION THAT MAKES THIS MORE THAN A RUN CODEC,  */
        /* and it is the one worth being careful about. It skips forward      */
        /* without writing anything, so the pixels it passes over keep        */
        /* whatever the image already held -- and the specification does not  */
        /* say what that should be.                                           */
        /*                                                                    */
        /* SKIPPED PIXELS ARE MEANT TO BE BLACK, not palette entry 0.  GDI+   */
        /* leaves them opaque black whatever entry 0 holds (as found; not     */
        /* re-run here).  Since the format is silent, the platform's          */
        /* behaviour is the tie-breaker.  This decoder clears the whole       */
        /* picture before the stream runs, so they are zero, so black,        */
        /* whichever form called it.                                          */
        /*                                                                    */
        /* Microsoft's "up" is the next STORED row, since a compressed file   */
        /* is always bottom-up, so dy adds to iY here. The rows go into the   */
        /* buffer in stored order and the caller flips afterwards, exactly as */
        /* the uncompressed palettised path does, so nothing in this function */
        /* has to know the file is bottom-up.                                 */
        /*                                                                    */
        /* TRUNCATION POLICY: running out of data in the MIDDLE of a delta or */
        /* an absolute run is a malformed file and is refused. Fewer than two */
        /* bytes left where an operation should start is accepted as an       */
        /* implicit end of bitmap, a lone stray byte included. How common a   */
        /* missing final (0,1) is in real files is not established here;      */
        /* pixels not supplied by the stream stay black, as the delta's do.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo          : Reader positioned at the pixel data.           */
        /*     imgIo         : Destination buffer, written in place.          */
        /*     arrPalette    : Color table, R, G, B, A per entry.             */
        /*     iPaletteSize  : Number of valid entries.                       */
        /*     iBpp          : 8 for BI_RLE8, 4 for BI_RLE4.                  */
        /*     iChannels     : 3 or 4, matching the destination.              */
        /*     sReason       : Receives "" or the problem found.              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the stream decoded cleanly; false a refusal,  */
        /*            the picture's samples then undefined.                   */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryDecodeRle(BYTER_clsReader brIo, IMG_clsBuffer imgIo, byte[] arrPalette,
                                             int iPaletteSize, int iBpp, int iChannels,
                                             out string sReason)
        {
            bool bDone;
            int iCount;
            int iValue;
            int iDeltaX;
            int iDeltaY;
            int iRunBytes;
            int iPackedByte;
            int iIndex;
            int iX;
            int iY;
            int i;

            /* The reason cleared; the packed byte given a value for the   */
            /* compiler -- an absolute run reads it on its first pixel,    */
            /* before any use.                                             */
            sReason     = "";
            iPackedByte = 0;

            /* The picture cleared first, by its geometry's count (width x        */
            /* height x channels, 8-bit), never the array's length: pixels the    */
            /* stream never covers -- because of a delta, a short row, or an      */
            /* early end of bitmap -- are then zero, black, in a caller's         */
            /* picture given to BMP_TryDecodeInto exactly as in BMP_TryDecode's   */
            /* new one, so both forms decode the same file to the same picture.   */
            Array.Clear(imgIo.IMG_arrSamples8, 0, imgIo.IMG_iWidth * imgIo.IMG_iHeight * iChannels);

            /* The stream starts at the first stored row's first column. */
            iX    = 0;
            iY    = 0;
            bDone = false;

            while (!bDone)
            {   /* One operation per iteration. */
                if (brIo.BYTER_Remaining() < 2)
                {   /* No whole operation left: treat a missing end-of-bitmap   */
                    /* marker as an implicit one.                               */
                    bDone = true;
                    continue;
                }

                /* Neither read can fail: the test above found two bytes. */
                brIo.BYTER_TryReadU8(out iCount);
                brIo.BYTER_TryReadU8(out iValue);

                if (iCount > 0)
                {   /* ENCODED MODE: iCount pixels from the single value byte. */
                    for (i = 0; i < iCount; i++)
                    {   /* RLE4 alternates nibbles; RLE8 repeats the whole byte. */
                        if (iBpp == 4)
                        {   /* Even positions in the run take the high nibble. */
                            if ((i & 1) == 0)
                            {   /* High nibble first, per the specification. */
                                iIndex = (iValue >> 4) & 0x0F;
                            }
                            else
                            {   /* Then the low nibble. */
                                iIndex = iValue & 0x0F;
                            }
                        }
                        else
                        {   /* RLE8: every pixel of the run is the same index. */
                            iIndex = iValue;
                        }

                        if (!Bmp_TryPutRlePixel(imgIo, arrPalette, iPaletteSize, iChannels,
                                                iX, iY, iIndex, out sReason))
                        {   /* Out of bounds or a bad index; the writer says which. */
                            return(false);
                        }

                        /* Past the right edge is still counted; the writer drops it. */
                        iX = iX + 1;
                    }
                }
                else if (iValue == 0)
                {   /* END OF LINE: back to column zero on the next stored row. */
                    iX = 0;
                    iY = iY + 1;
                }
                else if (iValue == 1)
                {   /* END OF BITMAP: the stream is finished. */
                    bDone = true;
                }
                else if (iValue == 2)
                {   /* DELTA: jump forward, leaving the skipped pixels as they are. */
                    if (brIo.BYTER_Remaining() < 2)
                    {   /* The two offset bytes are missing: truncated mid-operation. */
                        sReason = "BMP: RLE delta is missing its offset bytes";
                        return(false);
                    }

                    /* Two bytes are known to be there, each 0..255. */
                    brIo.BYTER_TryReadU8(out iDeltaX);
                    brIo.BYTER_TryReadU8(out iDeltaY);

                    /* Only the position moves, so a delta past the bottom is   */
                    /* not an error until a pixel is attempted there.           */
                    iX = iX + iDeltaX;
                    iY = iY + iDeltaY;
                }
                else
                {   /* ABSOLUTE MODE: iValue literal pixels follow. */
                    if (iBpp == 4)
                    {   /* Two pixels per byte, rounded up. */
                        iRunBytes = (iValue + 1) >> 1;
                    }
                    else
                    {   /* One byte per pixel. */
                        iRunBytes = iValue;
                    }

                    if (brIo.BYTER_Remaining() < iRunBytes)
                    {   /* The literal run is cut short: truncated mid-operation. */
                        sReason = "BMP: RLE absolute run of " + iValue.ToString() +
                                  " pixels is truncated";
                        return(false);
                    }

                    for (i = 0; i < iValue; i++)
                    {   /* One literal pixel per iteration, from the packed run;   */
                        /* the length test above makes every read below succeed.   */
                        if (iBpp == 4)
                        {   /* A fresh byte on even pixels, its low nibble on odd. */
                            if ((i & 1) == 0)
                            {   /* Read the byte and take the high nibble. */
                                brIo.BYTER_TryReadU8(out iPackedByte);
                                iIndex = (iPackedByte >> 4) & 0x0F;
                            }
                            else
                            {   /* Low nibble of the byte already read. */
                                iIndex = iPackedByte & 0x0F;
                            }
                        }
                        else
                        {   /* One index per byte. */
                            brIo.BYTER_TryReadU8(out iIndex);
                        }

                        if (!Bmp_TryPutRlePixel(imgIo, arrPalette, iPaletteSize, iChannels,
                                                iX, iY, iIndex, out sReason))
                        {   /* Out of bounds or a bad index. */
                            return(false);
                        }

                        /* Past the right edge is still counted; the writer drops it. */
                        iX = iX + 1;
                    }

                    if ((iRunBytes & 1) != 0)
                    {   /* An absolute run is padded so it occupies an even    */
                        /* number of bytes (Microsoft: "a 16-bit word          */
                        /* boundary").  Missing this desynchronises the        */
                        /* stream one operation later, which then decodes as   */
                        /* plausible nonsense.  A missing pad byte at the      */
                        /* very end fails the skip harmlessly.                 */
                        brIo.BYTER_TrySkip(1);
                    }
                }
            }

            /* The stream ended, whether by an explicit end-of-bitmap marker   */
            /* or by running out at an operation boundary.                     */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryPutRlePixel:                                                */
        /*                                                                    */
        /* Writes one palette-indexed pixel at a stored-row coordinate,       */
        /* checking both the coordinate and the index.                        */
        /*                                                                    */
        /* A COORDINATE PAST THE RIGHT EDGE IS TOLERATED, NOT REFUSED, and    */
        /* that is a deliberate softening: a run that overshoots the last     */
        /* column loses its surplus and the image stays usable.  Microsoft's  */
        /* text does not say what a reader should do; how often encoders do   */
        /* this is not established here.  A coordinate past the BOTTOM is     */
        /* different: it means the row count itself is wrong, so it is        */
        /* refused.  The index is tested first, so a bad index in a discarded */
        /* pixel still refuses the file.                                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIo         : Destination buffer.                            */
        /*     arrPalette    : Color table, R, G, B, A per entry.             */
        /*     iPaletteSize  : Number of valid entries, which the index is    */
        /*                     checked against.                               */
        /*     iChannels     : 3 or 4.                                        */
        /*     iX            : Column, may exceed the width.                  */
        /*     iY            : Stored row.                                    */
        /*     iIndex        : Palette index to write.                        */
        /*     sReason       : Receives "" or the problem found.              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the pixel was written or harmlessly           */
        /*            discarded; false when the file is malformed.            */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryPutRlePixel(IMG_clsBuffer imgIo, byte[] arrPalette,
                                               int iPaletteSize, int iChannels,
                                               int iX, int iY, int iIndex, out string sReason)
        {
            int iDest;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (iIndex >= iPaletteSize || iIndex < 0)
            {   /* An index outside the table cannot be resolved to a color. */
                sReason = "BMP: RLE palette index " + iIndex.ToString() +
                          " is beyond the " + iPaletteSize.ToString() + " entry table";
                return(false);
            }

            if (iY < 0 || iY >= imgIo.IMG_iHeight)
            {   /* Past the bottom means the stream disagrees with the header. */
                sReason = "BMP: RLE data runs past row " + (imgIo.IMG_iHeight - 1).ToString();
                return(false);
            }

            if (iX < 0 || iX >= imgIo.IMG_iWidth)
            {   /* Past the right edge: discard silently, per the header note. */
                return(true);
            }

            /* Both tests above bound the coordinate, and the buffer holds   */
            /* width x height x channels samples, so this cannot overflow.   */
            iDest = ((iY * imgIo.IMG_iWidth) + iX) * iChannels;

            /* The table is R, G, B already, so the pixel copies across. */
            imgIo.IMG_arrSamples8[iDest]     = arrPalette[(iIndex * 4)];
            imgIo.IMG_arrSamples8[iDest + 1] = arrPalette[(iIndex * 4) + 1];
            imgIo.IMG_arrSamples8[iDest + 2] = arrPalette[(iIndex * 4) + 2];

            if (iChannels == 4)
            {   /* Palettised images carry no alpha, so opaque. */
                imgIo.IMG_arrSamples8[iDest + 3] = 255;
            }

            /* Written, or discarded as an overshoot past the right edge. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryDecodeDirect:                                               */
        /*                                                                    */
        /* Decodes the 16, 24 and 32 bit depths, where the color is in the    */
        /* pixel rather than in a table.                                      */
        /*                                                                    */
        /* Two fast paths are recognised, exactly as stb does: 24-bit is      */
        /* always plain B, G, R, and 32-bit with the standard masks is plain  */
        /* B, G, R, A.  Everything else goes through the general              */
        /* mask-and-shift path, which reads any channel of up to eight bits   */
        /* -- a mask the format forbids (split, overlapping) read as stb      */
        /* reads it, as the mask checks below say -- but does real work per   */
        /* channel per pixel.                                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo          : Reader positioned at the pixel data.           */
        /*     imgIo         : Destination buffer, written in place.          */
        /*     iBpp          : 16, 24 or 32.                                  */
        /*     iChannels     : 3 or 4, matching the destination.              */
        /*     uMaskR        : Red channel mask.                              */
        /*     uMaskG        : Green channel mask.                            */
        /*     uMaskB        : Blue channel mask.                             */
        /*     uMaskA        : Alpha channel mask, 0 for none.                */
        /*     uAllAlphaOut  : Receives the OR of every pixel's alpha -- the  */
        /*                     file's, or 255 where the layout has none --    */
        /*                     whether or not the destination stores it,      */
        /*                     which the caller uses to detect the            */
        /*                     all-zero-alpha case.                           */
        /*     sReason       : Receives "" or the problem found.              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when every row was decoded; false a refusal, the   */
        /*            picture's samples then undefined.                       */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryDecodeDirect(BYTER_clsReader brIo, IMG_clsBuffer imgIo, int iBpp,
                                                int iChannels, uint uMaskR, uint uMaskG,
                                                uint uMaskB, uint uMaskA, out uint uAllAlphaOut,
                                                out string sReason)
        {
            uint uPixel;
            uint uAlpha;
            int iRowBytes;
            int iPad;
            int iDest;
            int iEasy;
            int iShiftR;
            int iShiftG;
            int iShiftB;
            int iShiftA;
            int iCountR;
            int iCountG;
            int iCountB;
            int iCountA;
            int iRed;
            int iGreen;
            int iBlue;
            int iValue;
            int iX;
            int iY;

            /* The OR of alphas starts empty, and stays "" unless refused. */
            uAllAlphaOut = 0u;
            sReason      = "";

            if (iBpp == 24)
            {   /* Three bytes per pixel; rows need padding. */
                iRowBytes = 3 * imgIo.IMG_iWidth;
            }
            else if (iBpp == 16)
            {   /* Two bytes per pixel; rows need padding. */
                iRowBytes = 2 * imgIo.IMG_iWidth;
            }
            else if (iBpp == 32)
            {   /* Four bytes per pixel, so rows are always aligned already;   */
                /* stb sets its width to 0 the same way, so the pad is 0.      */
                iRowBytes = 0;
            }
            else
            {   /* Any other depth at or above 16 is not a BMP layout. */
                sReason = "BMP: " + iBpp.ToString() + " bits per pixel is not supported";
                return(false);
            }

            /* Bytes to the next four-byte boundary; Bmp_TryDecodePalettised   */
            /* says how the negation gives it.                                 */
            iPad = (-iRowBytes) & 3;

            /* The two shortcuts stb recognises, kept by the same numbers: 1   */
            /* for B, G, R and 2 for B, G, R, A straight through.              */
            iEasy = 0;

            if (iBpp == 24)
            {   /* Always plain B, G, R with no masks involved. */
                iEasy = 1;
            }
            else if (iBpp == 32)
            {   /* Only when the masks are the conventional ones. */
                if (uMaskB == 0xFFu && uMaskG == 0xFF00u &&
                    uMaskR == 0x00FF0000u && uMaskA == 0xFF000000u)
                {   /* Standard 32-bit layout: B, G, R, A straight through. */
                    iEasy = 2;
                }
            }

            /* Zero for the fast paths, which never read them; the compiler   */
            /* cannot see that, and C# requires a value at the use below.     */
            iShiftR = 0;
            iShiftG = 0;
            iShiftB = 0;
            iShiftA = 0;
            iCountR = 0;
            iCountG = 0;
            iCountB = 0;
            iCountA = 0;

            if (iEasy == 0)
            {   /* General path: derive a shift and a bit count per channel   */
                /* from its mask, once, before the pixel loop.                */
                if (uMaskR == 0u || uMaskG == 0u || uMaskB == 0u)
                {   /* A zero mask means that channel cannot be extracted at all. */
                    sReason = "BMP: channel masks are missing or zero";
                    return(false);
                }

                /* The shift that brings each mask's top bit to bit 7, and its   */
                /* width.  A zero alpha mask gives -8 and 0, never used, as      */
                /* the loop below tests the mask before extracting alpha.        */
                iShiftR = Bmp_HighBit(uMaskR) - 7;
                iCountR = Bmp_BitCount(uMaskR);
                iShiftG = Bmp_HighBit(uMaskG) - 7;
                iCountG = Bmp_BitCount(uMaskG);
                iShiftB = Bmp_HighBit(uMaskB) - 7;
                iCountB = Bmp_BitCount(uMaskB);
                iShiftA = Bmp_HighBit(uMaskA) - 7;
                iCountA = Bmp_BitCount(uMaskA);

                if (iCountR > 8 || iCountG > 8 || iCountB > 8 || iCountA > 8)
                {   /* More than eight bits in a channel cannot be narrowed      */
                    /* by the replication table below, which only covers 0..8.   */
                    sReason = "BMP: a channel mask covers more than 8 bits";
                    return(false);
                }

                /* NOT TESTED, as stb tests none of them: that a mask's bits    */
                /* are contiguous, that two masks do not overlap, or that a     */
                /* mask stays inside the pixel's width -- all of which the      */
                /* format requires.  Such a mask is read as stb reads it, its   */
                /* value scaled by its count of set bits, so a malformed file   */
                /* decodes to the same colors there as here.                    */
            }

            /* The destination runs straight through the buffer from its start. */
            iDest = 0;

            for (iY = 0; iY < imgIo.IMG_iHeight; iY++)
            {   /* One stored row per iteration. */
                for (iX = 0; iX < imgIo.IMG_iWidth; iX++)
                {   /* One pixel per iteration. */
                    if (iEasy != 0)
                    {   /* Fast path: the bytes are already channel values,   */
                        /* just in B, G, R order.                             */
                        if (!brIo.BYTER_TryReadU8(out iBlue) ||
                            !brIo.BYTER_TryReadU8(out iGreen) ||
                            !brIo.BYTER_TryReadU8(out iRed))
                        {   /* Pixel data ran out mid-row. */
                            sReason = "BMP: pixel data ran out at row " + iY.ToString();
                            return(false);
                        }

                        /* Put back into this library's R, G, B order. */
                        imgIo.IMG_arrSamples8[iDest]     = (byte)iRed;
                        imgIo.IMG_arrSamples8[iDest + 1] = (byte)iGreen;
                        imgIo.IMG_arrSamples8[iDest + 2] = (byte)iBlue;
                        iDest = iDest + 3;

                        if (iEasy == 2)
                        {   /* 32-bit standard layout carries a real alpha byte. */
                            if (!brIo.BYTER_TryReadU8(out iValue))
                            {   /* Pixel data ran out before the alpha byte. */
                                sReason = "BMP: pixel data ran out at row " + iY.ToString();
                                return(false);
                            }

                            uAlpha = (uint)iValue;
                        }
                        else
                        {   /* 24-bit has no alpha; treat the pixel as opaque. */
                            uAlpha = 255u;
                        }

                        /* Tracked for the all-zero fixup in BMP_TryDecodeInto. */
                        uAllAlphaOut = uAllAlphaOut | uAlpha;

                        if (iChannels == 4)
                        {   /* Destination has an alpha channel to fill. */
                            imgIo.IMG_arrSamples8[iDest] = (byte)uAlpha;
                            iDest = iDest + 1;
                        }
                    }
                    else
                    {   /* General path: read the whole pixel as one value   */
                        /* and pull each channel out with its own mask.      */
                        if (iBpp == 16)
                        {   /* Two-byte pixel. */
                            if (!brIo.BYTER_TryReadU16LE(out iValue))
                            {   /* Pixel data ran out mid-row. */
                                sReason = "BMP: pixel data ran out at row " + iY.ToString();
                                return(false);
                            }

                            uPixel = (uint)iValue;
                        }
                        else
                        {   /* Four-byte pixel. */
                            if (!brIo.BYTER_TryReadU32LE(out uPixel))
                            {   /* Pixel data ran out mid-row. */
                                sReason = "BMP: pixel data ran out at row " + iY.ToString();
                                return(false);
                            }
                        }

                        /* Each channel masked out and scaled to the full 8 bits. */
                        imgIo.IMG_arrSamples8[iDest] =
                            (byte)Bmp_ShiftSigned(uPixel & uMaskR, iShiftR, iCountR);
                        imgIo.IMG_arrSamples8[iDest + 1] =
                            (byte)Bmp_ShiftSigned(uPixel & uMaskG, iShiftG, iCountG);
                        imgIo.IMG_arrSamples8[iDest + 2] =
                            (byte)Bmp_ShiftSigned(uPixel & uMaskB, iShiftB, iCountB);
                        iDest = iDest + 3;

                        if (uMaskA != 0u)
                        {   /* An alpha mask was declared, so extract it too. */
                            uAlpha = (uint)Bmp_ShiftSigned(uPixel & uMaskA, iShiftA, iCountA);
                        }
                        else
                        {   /* No alpha mask; the pixel is opaque. */
                            uAlpha = 255u;
                        }

                        /* Tracked for the all-zero fixup in BMP_TryDecodeInto. */
                        uAllAlphaOut = uAllAlphaOut | uAlpha;

                        if (iChannels == 4)
                        {   /* Destination has an alpha channel to fill. */
                            imgIo.IMG_arrSamples8[iDest] = (byte)uAlpha;
                            iDest = iDest + 1;
                        }
                    }
                }

                /* As in the palettised path: a failed skip is left untested,   */
                /* the next row's read catching anything that matters.          */
                brIo.BYTER_TrySkip(iPad);
            }

            /* Every row decoded, and uAllAlphaOut carries the OR of every   */
            /* pixel's alpha so the caller can spot the all-zero case.       */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* BMP_TryEncode:                                                     */
        /*                                                                    */
        /* Writes a BMP: 24-bit BI_RGB with a 40-byte header, 32-bit          */
        /* BI_BITFIELDS with a 108-byte V4 header, or 4- or 8-bit palettised  */
        /* with an EXACT palette (never quantised), run-length compressed if  */
        /* asked.  Public surface, kept for callers outside the library: the  */
        /* allocating form of BMP_TryEncodeSizes / BMP_TryEncodeInto, below.  */
        /*                                                                    */
        /* WHY 32-BIT NEEDS THE V4 HEADER, which is stb's finding and worth   */
        /* keeping (stb_image_write.h: "straight BI_RGB with alpha mask       */
        /* doesn't work in most readers"): a plain 40-byte BI_RGB header at   */
        /* 32 bits per pixel has no way to say that the fourth byte is alpha. */
        /* BI_BITFIELDS with an explicit alpha mask is what stb writes        */
        /* instead, in the V4 header that carries that mask.                  */
        /*                                                                    */
        /* THE ALLOCATING FORM, kept for every existing caller:               */
        /* BMP_TryEncodeSizes makes every refusal and gives the file's size   */
        /* (exact at 24 and 32 bits, a bound at 4 and 8), an output of that   */
        /* size is made -- with, for a palettised file, its palette, index    */
        /* and lookup tables -- BMP_TryEncodeInto, the one implementation,    */
        /* writes the file into it, and the file is copied out at its own     */
        /* length.  Each of those is sized by the input, so no memory for one */
        /* is answered false in the words this function's existing callers    */
        /* see: a direct file's output or copy by its size, any               */
        /* palettised allocation as "no memory for a palettised file of a W x */
        /* H image"; the default options are a small object, the runtime's.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn    : Source image, 8-bit, 1 to 4 channels.               */
        /*     optIn    : Encoder settings; null means the defaults.          */
        /*     arrOut   : Receives the complete BMP file; null on failure.    */
        /*     sReason  : Receives "" on success, or why it was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when arrOut holds a complete BMP file.         */
        /*--------------------------------------------------------------------*/

        public static bool BMP_TryEncode(IMG_clsBuffer imgIn, BMPOPT_clsEncodeOptions optIn,
                                         out byte[] arrOut, out string sReason)
        {
            byte[] arrBound;
            byte[] arrPalette;
            byte[] arrIndices;
            int[] aiMap;
            int iOutputBytes;
            int iIndexBytes;
            int iWritten;
            bool bOverflow;

            /* Fail closed: no file unless the last lines are reached. */
            arrOut = null;

            /* Every refusal the encoder makes, and the file's size or bound. */
            if (!BMP_TryEncodeSizes(imgIn, optIn, out iOutputBytes, out iIndexBytes, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* The tables exist only for a palettised file. */
            arrPalette = null;
            arrIndices = null;
            aiMap      = null;

            try
            {   /* The output at the size or bound and, for a palettised file,   */
                /* its three tables -- all sized by the input, so no memory      */
                /* for them is answered false, as the Try promises.              */
                arrBound = new byte[iOutputBytes];

                if (iIndexBytes > 0)
                {   /* A palettised file: palette, indices, color lookup. */
                    arrPalette = new byte[BMP_ENCODE_PALETTE_BYTES];
                    arrIndices = new byte[iIndexBytes];
                    aiMap      = new int[BMP_ENCODE_MAP_INTS];
                }
            }
            catch (OutOfMemoryException)
            {   /* No memory for the buffers: refused in the words existing      */
                /* callers see -- one sentence naming the image for any          */
                /* palettised allocation, the output's size for a direct file.   */
                if (iIndexBytes > 0)
                {   /* A palettised file. */
                    sReason = "BMP encode: no memory for a palettised file of a " + imgIn.IMG_iWidth.ToString() +
                              " x " + imgIn.IMG_iHeight.ToString() + " image";
                }
                else
                {   /* A direct (24- or 32-bit) file. */
                    sReason = "BMP encode: no memory for a " + iOutputBytes.ToString() + "-byte output";
                }
                return(false);
            }

            /* The one implementation, into those buffers; never an overflow,   */
            /* at the size or bound.                                            */
            if (!BMP_TryEncodeInto(imgIn, optIn, arrPalette, arrIndices, aiMap, arrBound, 0, arrBound.Length,
                                   out iWritten, out bOverflow, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            try
            {   /* The file at its own length, the caller's array -- sized by   */
                /* the input too, so no memory for it is answered false.        */
                arrOut = new byte[iWritten];
                Buffer.BlockCopy(arrBound, 0, arrOut, 0, iWritten);
            }
            catch (OutOfMemoryException)
            {   /* No memory for the caller's copy: refused in the same words     */
                /* -- the palettised sentence for a palettised file, the copy's   */
                /* size for a direct one.                                         */
                arrOut = null;
                if (iIndexBytes > 0)
                {   /* A palettised file. */
                    sReason = "BMP encode: no memory for a palettised file of a " + imgIn.IMG_iWidth.ToString() +
                              " x " + imgIn.IMG_iHeight.ToString() + " image";
                }
                else
                {   /* A direct file. */
                    sReason = "BMP encode: no memory for a " + iWritten.ToString() + "-byte copy";
                }
                return(false);
            }

            /* A complete BMP file of the requested shape. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* BMP_TryEncodeSizes:                                                */
        /*                                                                    */
        /* Checks a picture and options the way the encoder does and gives    */
        /* the file's size and the index scratch, without encoding or         */
        /* allocating anything, so a caller can size the buffers of           */
        /* BMP_TryEncodeInto.  At 24 and 32 bits the file's size is EXACT     */
        /* (neither compresses); at 4 and 8 bits it is a BOUND -- the         */
        /* headers, the whole palette, and the pixel data at its largest: the */
        /* padded index rows, or an RLE stream at two bytes a pixel plus each */
        /* row's end-of-line and the end-of-bitmap.  The refusals are the     */
        /* encoder's own, in its order and words.                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn        : The picture to encode.                          */
        /*     optIn        : Encode options, or null for the defaults.       */
        /*     iOutputBytes : Receives the file's exact size or bound; 0 on   */
        /*                    refusal.                                        */
        /*     iIndexBytes  : Receives the index scratch a palettised file    */
        /*                    needs, width x height; 0 otherwise.             */
        /*     sReason      : Receives "" or why the encode is refused.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the picture can be encoded and the sizes      */
        /*            stand.                                                  */
        /*--------------------------------------------------------------------*/

        public static bool BMP_TryEncodeSizes(IMG_clsBuffer imgIn, BMPOPT_clsEncodeOptions optIn,
                                              out int iOutputBytes, out int iIndexBytes,
                                              out string sReason)
        {
            BMPOPT_clsEncodeOptions optUse;
            long lFileSize;
            long lData;
            int iRowBytes;
            int iPad;
            int iHeaderSize;
            int iMaxColors;

            /* Fail closed: no size is reported by any refusal below. */
            iOutputBytes = 0;
            iIndexBytes  = 0;
            sReason      = "";

            if (!IMG_clsBuffer.IMG_TryValidate(imgIn, out sReason))
            {   /* Source is malformed; the validator's reason is the right one. */
                return(false);
            }

            if (imgIn.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
            {   /* BMP has no 16-bit-per-channel form, and narrowing is lossy. */
                sReason = "BMP: the format stores only 8-bit samples; convert the 16-bit source first";
                return(false);
            }

            if (optIn == null)
            {   /* No options supplied, which is legal and means the defaults. */
                optUse = BMP_DefaultEncodeOptions();
            }
            else
            {   /* Caller supplied settings. */
                optUse = optIn;
            }

            if (optUse.BMPOPT_iBitsPerPixel != 4 && optUse.BMPOPT_iBitsPerPixel != 8 &&
                optUse.BMPOPT_iBitsPerPixel != 24 && optUse.BMPOPT_iBitsPerPixel != 32)
            {   /* Only the four depths this encoder writes. */
                sReason = "BMP: encode bit depth " + optUse.BMPOPT_iBitsPerPixel.ToString() +
                          " is not 4, 8, 24 or 32";
                return(false);
            }

            if (optUse.BMPOPT_iBitsPerPixel == 4 || optUse.BMPOPT_iBitsPerPixel == 8)
            {   /* A palettised file: its two refusals, then its bound. */
                if (imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA ||
                    imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
                {   /* A palettised BMP has no alpha channel at all. */
                    sReason = "BMP: a palettised file cannot carry the source's alpha channel; " +
                              "convert to RGB first, or use 32 bits";
                    return(false);
                }

                if (optUse.BMPOPT_bRleCompress && optUse.BMPOPT_bTopDown)
                {   /* Microsoft's rule, enforced on the way out as well as in. */
                    sReason = "BMP: a top-down DIB cannot be RLE compressed";
                    return(false);
                }

                if (optUse.BMPOPT_iBitsPerPixel == 4)
                {   /* A four-bit index can name sixteen colors. */
                    iMaxColors = 16;
                }
                else
                {   /* An eight-bit index can name two hundred and fifty-six. */
                    iMaxColors = 256;
                }

                if (optUse.BMPOPT_bRleCompress)
                {   /* An RLE stream's most: two bytes a pixel (a run of three    */
                    /* or more costs two for all of them; a literal group of n    */
                    /* costs 2 + n, padded, no more than 2n for n of three or     */
                    /* more; a single-pixel run costs two), each row's two-byte   */
                    /* end-of-line, and the end-of-bitmap.                        */
                    lData = ((long)imgIn.IMG_iHeight * ((2L * (long)imgIn.IMG_iWidth) + 2L)) + 2L;
                }
                else
                {   /* Uncompressed: packed indices, each row padded to four. */
                    if (optUse.BMPOPT_iBitsPerPixel == 4)
                    {   /* Two indices per byte, rounded up. */
                        iRowBytes = (imgIn.IMG_iWidth + 1) >> 1;
                    }
                    else
                    {   /* One index per byte. */
                        iRowBytes = imgIn.IMG_iWidth;
                    }

                    /* Bytes to the next four-byte boundary, then every row. */
                    iPad  = (-iRowBytes) & 3;
                    lData = (long)(iRowBytes + iPad) * (long)imgIn.IMG_iHeight;
                }

                /* The headers, the depth's whole palette and the pixel data;     */
                /* the validator bounds the sample count, so the pixel count --   */
                /* the index scratch -- fits an int.                              */
                lFileSize   = (long)BMP_FILE_HEADER_SIZE + (long)BMP_HDR_INFO + ((long)iMaxColors * 4L) + lData;
                iIndexBytes = imgIn.IMG_iWidth * imgIn.IMG_iHeight;
            }
            else
            {   /* A direct-color file: its two refusals, then its exact size. */
                if (optUse.BMPOPT_bRleCompress)
                {   /* RLE exists only for the palettised depths. */
                    sReason = "BMP: RLE compression requires a bit depth of 4 or 8, not " +
                              optUse.BMPOPT_iBitsPerPixel.ToString();
                    return(false);
                }

                if ((imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA ||
                     imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA) &&
                    optUse.BMPOPT_iBitsPerPixel == 24)
                {   /* REFUSE rather than silently drop the alpha channel. */
                    sReason = "BMP: a 24-bit file cannot carry the source's alpha channel; " +
                              "set BMPOPT_iBitsPerPixel to 32, or convert to RGB first";
                    return(false);
                }

                if (optUse.BMPOPT_iBitsPerPixel == 24)
                {   /* Three bytes per pixel, rows padded to four. */
                    iRowBytes   = imgIn.IMG_iWidth * 3;
                    iHeaderSize = BMP_HDR_INFO;
                }
                else
                {   /* Four bytes per pixel; rows are inherently aligned. */
                    iRowBytes   = imgIn.IMG_iWidth * 4;
                    iHeaderSize = BMP_HDR_V4;
                }

                /* The file's exact size, stated in its own header, widened   */
                /* so the padding and headers stay representable.             */
                iPad      = (-iRowBytes) & 3;
                lFileSize = (long)BMP_FILE_HEADER_SIZE + (long)iHeaderSize +
                            ((long)(iRowBytes + iPad) * (long)imgIn.IMG_iHeight);
            }

            if (lFileSize > (long)int.MaxValue)
            {   /* Too large for one array: refused, with the size it needs. */
                iIndexBytes = 0;
                sReason     = "BMP encode: the file would be " + lFileSize.ToString() +
                              " bytes, past the largest array this library can return";
                return(false);
            }

            /* Within an int: the size stands. */
            iOutputBytes = (int)lFileSize;

            /* The picture can be encoded and the sizes stand. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* BMP_TryEncodeInto:                                                 */
        /*                                                                    */
        /* BMP_TryEncode's work into the CALLER's buffers: the file into the  */
        /* caller's WINDOW of arrOut -- iOutCapacity bytes from iOutOffset -- */
        /* through a writer that never                                        */
        /* grows (BYTEW_OverWindow), any capacity taken --                    */
        /* BMP_TryEncodeSizes' figure always suffices, and a file that does   */
        /* not fit is refused with bOverflow set.  One- to three-channel      */
        /* sources are widened a pixel at a time, so no converted copy is     */
        /* made.  arrPalette and aiMap (four bytes and four ints a color the  */
        /* depth can name, or more -- BMP_ENCODE_PALETTE_BYTES and            */
        /* BMP_ENCODE_MAP_INTS cover either depth) and arrIndices (Sizes'     */
        /* index bytes) are a palettised file's scratch.                      */
        /*                                                                    */
        /* At 4 and 8 bits the exact palette is numbered into the caller's    */
        /* tables, the file is written with its two sizes zero, and those are */
        /* patched in, relative to the window, once the pixel data's length   */
        /* is known.  A null output throws.                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn        : The picture to encode.                          */
        /*     optIn        : Encode options, or null for the defaults.       */
        /*     arrPalette   : A palettised file's palette table.              */
        /*     arrIndices   : A palettised file's index scratch.              */
        /*     aiMap        : A palettised file's color lookup.               */
        /*     arrOut       : The output array.  A null throws                */
        /*                    ArgumentNullException.                          */
        /*     iOutOffset   : Where in it the file starts.                    */
        /*     iOutCapacity : How many bytes from there it may use, any       */
        /*                    number; the window must lie inside arrOut.      */
        /*     iOutLength   : Receives the file's length from iOutOffset.     */
        /*     bOverflow    : true when the refusal is only that the file did */
        /*                    not fit the window.                             */
        /*     sReason      : Receives "" or why the encode was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when a complete BMP file is in the window.         */
        /*--------------------------------------------------------------------*/

        public static bool BMP_TryEncodeInto(IMG_clsBuffer imgIn, BMPOPT_clsEncodeOptions optIn,
                                             byte[] arrPalette, byte[] arrIndices, int[] aiMap,
                                             byte[] arrOut, int iOutOffset, int iOutCapacity,
                                             out int iOutLength, out bool bOverflow, out string sReason)
        {
            BMPOPT_clsEncodeOptions optUse;
            BYTEW_clsWriter         bwOut;
            int                     iOutputBytes;
            int                     iIndexBytes;
            int                     iMaxColors;
            int                     iPaletteCount;
            int                     iDataBytes;

            /* Fail closed: no file and no overflow unless said below. */
            iOutLength = 0;
            bOverflow  = false;

            /* Every refusal the encoder makes, and the file's size. */
            if (!BMP_TryEncodeSizes(imgIn, optIn, out iOutputBytes, out iIndexBytes, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            if (arrOut == null)
            {   /* No array to write into: a caller bug, so it throws. */
                throw new ArgumentNullException("arrOut");
            }

            /* The window inside the array, its end summed in long so a large   */
            /* offset and capacity cannot wrap past int and pass as small.      */
            if (iOutOffset < 0 || iOutCapacity < 0 ||
                ((long)iOutOffset + (long)iOutCapacity) > (long)arrOut.Length)
            {   /* The output window is not inside the caller's array: refused. */
                sReason = "BMP: the output window does not lie inside its buffer";
                return(false);
            }

            if (optIn == null)
            {   /* No options supplied, which is legal and means the defaults. */
                optUse = BMP_DefaultEncodeOptions();
            }
            else
            {   /* Caller supplied settings. */
                optUse = optIn;
            }

            if (optUse.BMPOPT_iBitsPerPixel == 4 || optUse.BMPOPT_iBitsPerPixel == 8)
            {   /* A palettised file: the caller's three tables, the exact   */
                /* palette numbered in first-seen order, then the file.      */
                if (optUse.BMPOPT_iBitsPerPixel == 4)
                {   /* A four-bit index can name sixteen colors. */
                    iMaxColors = 16;
                }
                else
                {   /* An eight-bit index can name two hundred and fifty-six. */
                    iMaxColors = 256;
                }

                /* The tables the size this depth needs, or larger: four       */
                /* palette bytes and four lookup ints a color the depth can    */
                /* name (the builder's map is twice as many slots as colors,   */
                /* two ints each).                                             */
                if (arrPalette == null || arrPalette.Length < iMaxColors * 4 ||
                    arrIndices == null || arrIndices.Length < iIndexBytes ||
                    aiMap == null || aiMap.Length < iMaxColors * 4)
                {   /* A table missing or short: refused, naming all three. */
                    sReason = "BMP: a palettised encode needs a " + (iMaxColors * 4).ToString() +
                              "-byte palette table, a " + iIndexBytes.ToString() + "-byte index array and a " +
                              (iMaxColors * 4).ToString() + "-int color lookup";
                    return(false);
                }

                if (!Bmp_TryBuildPaletteInto(imgIn, iMaxColors, arrPalette, arrIndices, aiMap,
                                             out iPaletteCount, out sReason))
                {   /* Too many distinct colors; the builder says so. */
                    return(false);
                }

                /* A writer over the caller's window that never grows. */
                bwOut = BYTEW_clsWriter.BYTEW_OverWindow(arrOut, iOutOffset, iOutCapacity);

                try
                {   /* The file: headers with the two sizes still zero, the    */
                    /* table, the pixel data.  A write past the window's end   */
                    /* throws InvalidOperationException, the one overflow.     */
                    Bmp_WritePalettised(imgIn, optUse, arrPalette, iPaletteCount, arrIndices, bwOut);
                }
                catch (InvalidOperationException)
                {   /* The file outgrew the caller's window: refused as an    */
                    /* overflow, the window's capacity and the bound named.   */
                    bOverflow = true;
                    sReason   = "BMP encode: the output buffer of " + iOutCapacity.ToString() +
                                " bytes was too small (" + iOutputBytes.ToString() + " always suffice)";
                    return(false);
                }

                /* The two sizes the header could not know before the pixel     */
                /* data was written, patched in place, little-endian: the       */
                /* file's size at its byte 2 and the pixel data's at its byte   */
                /* 34 (the info header's image-size field) -- the file's        */
                /* bytes, so counted from the window's start.                   */
                iOutLength = bwOut.BYTEW_Length();
                iDataBytes = iOutLength - (BMP_FILE_HEADER_SIZE + BMP_HDR_INFO + (iPaletteCount * 4));
                Bmp_PutU32LE(arrOut, iOutOffset + 2, iOutLength);
                Bmp_PutU32LE(arrOut, iOutOffset + BMP_FILE_HEADER_SIZE + 20, iDataBytes);

                /* A complete palettised BMP file in the caller's window. */
                return(true);
            }

            /* A writer over the caller's window that never grows. */
            bwOut = BYTEW_clsWriter.BYTEW_OverWindow(arrOut, iOutOffset, iOutCapacity);

            try
            {   /* The whole file through it.  A write past the window's end   */
                /* throws InvalidOperationException before any byte of it is   */
                /* placed, which is the one overflow, caught below.            */
                Bmp_WriteDirect(imgIn, optUse, iOutputBytes, bwOut);
            }
            catch (InvalidOperationException)
            {   /* The file outgrew the caller's window: refused as an overflow,   */
                /* the window's capacity and the size named so a retry knows       */
                /* what suffices.                                                  */
                bOverflow = true;
                sReason   = "BMP encode: the output buffer of " + iOutCapacity.ToString() +
                            " bytes was too small (" + iOutputBytes.ToString() + " always suffice)";
                return(false);
            }

            /* The file's length, as written from the window's start. */
            iOutLength = bwOut.BYTEW_Length();

            /* A complete BMP file in the caller's window. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_WriteDirect:                                                   */
        /*                                                                    */
        /* Writes a whole 24- or 32-bit file -- the file header, the info or  */
        /* V4 header, and the rows, bottom-up unless the options say top-down */
        /* -- for an already checked picture.  Kept apart from                */
        /* BMP_TryEncodeInto so that function's one catch surrounds every     */
        /* write.                                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn     : The picture, checked by BMP_TryEncodeSizes.        */
        /*     optUse    : The options in force, never null.                  */
        /*     iFileSize : The file's exact size, from BMP_TryEncodeSizes.    */
        /*     bwOut     : The writer the file goes into.                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : The file is in the writer; a fixed writer that fills    */
        /*            throws instead.                                         */
        /*--------------------------------------------------------------------*/

        private static void Bmp_WriteDirect(IMG_clsBuffer imgIn, BMPOPT_clsEncodeOptions optUse,
                                            int iFileSize, BYTEW_clsWriter bwOut)
        {
            int iHeaderSize;
            int iRowBytes;
            int iPad;
            int iHeightField;
            int iRow;
            int iRed;
            int iGreen;
            int iBlue;
            int iAlpha;
            int iX;
            int iY;
            int i;

            if (optUse.BMPOPT_iBitsPerPixel == 24)
            {   /* Three bytes per pixel, rows padded to four, the info header. */
                iRowBytes   = imgIn.IMG_iWidth * 3;
                iHeaderSize = BMP_HDR_INFO;
            }
            else
            {   /* Four bytes per pixel, rows aligned, the V4 header. */
                iRowBytes   = imgIn.IMG_iWidth * 4;
                iHeaderSize = BMP_HDR_V4;
            }

            /* Bytes to the next four-byte boundary. */
            iPad = (-iRowBytes) & 3;

            /* File header: signature, size, two reserved words, and the pixel   */
            /* data's offset, directly after the DIB header as there is no       */
            /* palette.                                                          */
            bwOut.BYTEW_WriteU8((int)'B');
            bwOut.BYTEW_WriteU8((int)'M');
            bwOut.BYTEW_WriteU32LE((uint)iFileSize);
            bwOut.BYTEW_WriteU16LE(0);
            bwOut.BYTEW_WriteU16LE(0);
            bwOut.BYTEW_WriteU32LE((uint)(BMP_FILE_HEADER_SIZE + iHeaderSize));

            if (optUse.BMPOPT_bTopDown)
            {   /* A negative height declares a top-down file. */
                iHeightField = -imgIn.IMG_iHeight;
            }
            else
            {   /* Conventional bottom-up. */
                iHeightField = imgIn.IMG_iHeight;
            }

            /* The DIB header's common fields: size, width, height, one plane,   */
            /* the depth.                                                        */
            bwOut.BYTEW_WriteU32LE((uint)iHeaderSize);
            bwOut.BYTEW_WriteU32LE((uint)imgIn.IMG_iWidth);
            bwOut.BYTEW_WriteU32LE(unchecked((uint)iHeightField));
            bwOut.BYTEW_WriteU16LE(1);
            bwOut.BYTEW_WriteU16LE(optUse.BMPOPT_iBitsPerPixel);

            if (optUse.BMPOPT_iBitsPerPixel == 24)
            {   /* 24 bits: the info header's compression is BI_RGB. */
                bwOut.BYTEW_WriteU32LE((uint)BMP_BI_RGB);

                /* The rest of BITMAPINFOHEADER is zeroes: the image byte    */
                /* size (Microsoft allows 0 for uncompressed RGB), the two   */
                /* resolutions, colors used and important colors.            */
                for (i = 0; i < 5; i++)
                {   /* One zero field per iteration. */
                    bwOut.BYTEW_WriteU32LE(0);
                }
            }
            else
            {   /* 32 bits: the compression is BI_BITFIELDS, in the V4 header. */
                bwOut.BYTEW_WriteU32LE((uint)BMP_BI_BITFIELDS);

                /* The same five zero fields as the 24-bit header's. */
                for (i = 0; i < 5; i++)
                {   /* One zero field per iteration. */
                    bwOut.BYTEW_WriteU32LE(0);
                }

                /* The standard red, green, blue and alpha masks stb writes,   */
                /* in the header's order -- B, G, R, A in a pixel's bytes.     */
                bwOut.BYTEW_WriteU32LE(0x00FF0000u);
                bwOut.BYTEW_WriteU32LE(0x0000FF00u);
                bwOut.BYTEW_WriteU32LE(0x000000FFu);
                bwOut.BYTEW_WriteU32LE(0xFF000000u);

                for (i = 0; i < BMP_V4_TAIL_WORDS; i++)
                {   /* One zero word per iteration: the color space type, the   */
                    /* nine endpoint words and the three gamma words.  The      */
                    /* count is a named constant because getting it wrong       */
                    /* writes a header whose real length disagrees with the     */
                    /* length it declares, and the symptom can be decoded       */
                    /* garbage or a rejected file -- see BMP_V4_TAIL_WORDS.     */
                    bwOut.BYTEW_WriteU32LE(0);
                }
            }

            for (iY = 0; iY < imgIn.IMG_iHeight; iY++)
            {   /* One file row per iteration, bottom-up unless top-down. */
                if (optUse.BMPOPT_bTopDown)
                {   /* Top-down: rows in their natural order. */
                    iRow = iY;
                }
                else
                {   /* Bottom-up: the last row of the image goes out first. */
                    iRow = imgIn.IMG_iHeight - 1 - iY;
                }

                for (iX = 0; iX < imgIn.IMG_iWidth; iX++)
                {   /* One pixel per iteration, widened as read, B, G, R on the   */
                    /* wire and the alpha after them at 32 bits.                  */
                    Bmp_ReadRgba(imgIn, (iRow * imgIn.IMG_iWidth) + iX, out iRed, out iGreen, out iBlue, out iAlpha);
                    bwOut.BYTEW_WriteU8(iBlue);
                    bwOut.BYTEW_WriteU8(iGreen);
                    bwOut.BYTEW_WriteU8(iRed);

                    if (optUse.BMPOPT_iBitsPerPixel == 32)
                    {   /* The fourth byte is a real alpha value here. */
                        bwOut.BYTEW_WriteU8(iAlpha);
                    }
                }

                for (i = 0; i < iPad; i++)
                {   /* One padding byte per iteration, to the four-byte boundary. */
                    bwOut.BYTEW_WriteU8(0);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_ReadRgba:                                                      */
        /*                                                                    */
        /* One pixel of an 8-bit picture as red, green, blue and alpha, as a  */
        /* conversion to RGBA would hold it: a gray value into all three      */
        /* colors, a missing alpha opaque.  Lets the encoder read any         */
        /* channel count without making a converted copy.                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn  : The picture, 8-bit, 1 to 4 channels.                  */
        /*     iPixel : The pixel's index, row by row.                        */
        /*     iRed   : Receives the red sample.                              */
        /*     iGreen : Receives the green sample.                            */
        /*     iBlue  : Receives the blue sample.                             */
        /*     iAlpha : Receives the alpha sample, 255 when the picture has   */
        /*              none.                                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : The four samples are in the out arguments.              */
        /*--------------------------------------------------------------------*/

        private static void Bmp_ReadRgba(IMG_clsBuffer imgIn, int iPixel, out int iRed, out int iGreen,
                                         out int iBlue, out int iAlpha)
        {
            int iBase;

            /* The pixel's first sample. */
            iBase = iPixel * imgIn.IMG_iChannels;

            if (imgIn.IMG_iChannels <= IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA)
            {   /* Gray, with or without alpha: one value into all three colors. */
                iRed   = (int)imgIn.IMG_arrSamples8[iBase];
                iGreen = iRed;
                iBlue  = iRed;
            }
            else
            {   /* Color: the three samples as they are. */
                iRed   = (int)imgIn.IMG_arrSamples8[iBase];
                iGreen = (int)imgIn.IMG_arrSamples8[iBase + 1];
                iBlue  = (int)imgIn.IMG_arrSamples8[iBase + 2];
            }

            if (imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA)
            {   /* Gray with alpha: the second sample. */
                iAlpha = (int)imgIn.IMG_arrSamples8[iBase + 1];
            }
            else if (imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
            {   /* Color with alpha: the fourth sample. */
                iAlpha = (int)imgIn.IMG_arrSamples8[iBase + 3];
            }
            else
            {   /* No alpha in the picture: opaque. */
                iAlpha = 255;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryBuildPaletteInto:                                           */
        /*                                                                    */
        /* Numbers a picture's colors in the order they are first met into    */
        /* the caller's palette (R, G, B, 255 per entry) and writes each      */
        /* pixel's index into the caller's index array -- the EXACT palette,  */
        /* never quantised: a picture with more colors than the depth can     */
        /* name is refused.  The lookup from color to index is an open-       */
        /* addressed table in the caller's aiMap, twice the palette's size so */
        /* it is never more than half full and every probe ends: slots        */
        /* 0..size-1 hold a color plus one (0 is empty), slots size..2size-1  */
        /* its index.  The numbering depends only on the order colors are     */
        /* met, so it is the same as any other lookup would give.             */
        /*                                                                    */
        /* WHY REFUSE AND NOT REDUCE: it is the line every encoder in this    */
        /* library draws -- lossless conversions are done for the caller,     */
        /* lossy ones are theirs to ask for.  Color quantisation is real work */
        /* with real choices in it, the palette's selection and the dither,   */
        /* and it belongs to the GIF encoder, which needs it and has options  */
        /* to control it; a hidden, undithered first-colors reduction here    */
        /* would be the worst of both.  Numbering by first appearance is      */
        /* arbitrary but deterministic, which is what matters: the same       */
        /* picture always gives the same palette, so the same file.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : The picture, 8-bit, 1 or 3 channels.           */
        /*     iMaxColors    : 16 or 256.                                     */
        /*     arrPalette    : The caller's palette, BMP_ENCODE_PALETTE_BYTES */
        /*                     or longer.                                     */
        /*     arrIndices    : The caller's index array, a byte a pixel or    */
        /*                     longer.                                        */
        /*     aiMap         : The caller's lookup, BMP_ENCODE_MAP_INTS or    */
        /*                     longer; overwritten.                           */
        /*     iPaletteCount : Receives the number of colors.                 */
        /*     sReason       : Receives "" or why the palette is refused.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when every pixel has its index.                    */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryBuildPaletteInto(IMG_clsBuffer imgIn, int iMaxColors, byte[] arrPalette,
                                                    byte[] arrIndices, int[] aiMap, out int iPaletteCount,
                                                    out string sReason)
        {
            int iMapSize;
            int iPixels;
            int iKey;
            int iSlot;
            int iIndex;
            int iRed;
            int iGreen;
            int iBlue;
            int iAlpha;
            int i;

            /* The count starts at zero and climbs as each new color is       */
            /* numbered, so a refusal leaves it at the depth's limit, which   */
            /* the caller ignores on false.                                   */
            iPaletteCount = 0;
            sReason       = "";

            /* The lookup, twice the palette's size, cleared: keys then indices. */
            iMapSize = iMaxColors * 2;
            Array.Clear(aiMap, 0, iMapSize * 2);

            /* The pixels, counted by the picture's geometry -- the index   */
            /* array may be longer, and its slack is never walked.          */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, in reading order, widened as read. */
                Bmp_ReadRgba(imgIn, i, out iRed, out iGreen, out iBlue, out iAlpha);

                /* The color as one 24-bit key.  The alpha is not part of it:   */
                /* a palettised file has none, and a source with one was        */
                /* refused before this was reached.                             */
                iKey = (iRed << 16) | (iGreen << 8) | iBlue;

                /* The color's home slot, then forward until it or an empty   */
                /* slot is found; the table is at most half full.             */
                iSlot = (int)(((uint)iKey * 2654435761u) % (uint)iMapSize);
                while (aiMap[iSlot] != 0 && aiMap[iSlot] != iKey + 1)
                {   /* Occupied by another color: the next slot, wrapping. */
                    iSlot = (iSlot + 1) % iMapSize;
                }

                if (aiMap[iSlot] == 0)
                {   /* A color not seen before; give it the next slot. */
                    if (iPaletteCount >= iMaxColors)
                    {   /* Out of palette entries.  Refuse rather than reduce;    */
                        /* THE REFUSAL IS PERMANENT and the wording says so: a    */
                        /* caller who wants a lossy reduction asks GIF for one,   */
                        /* where the palette size and the dither ARE options.     */
                        sReason = "BMP: the image has more than " + iMaxColors.ToString() +
                                  " distinct colors, which a palette of " +
                                  ((iMaxColors == 16) ? "4" : "8") +
                                  "-bit indices cannot hold; this encoder takes an EXACT " +
                                  "palette and never quantises";
                        return(false);
                    }

                    /* The color's entry, its lookup slot and its index. */
                    iIndex = iPaletteCount;
                    aiMap[iSlot] = iKey + 1;
                    aiMap[iMapSize + iSlot] = iIndex;
                    arrPalette[(iIndex * 4)]     = (byte)iRed;
                    arrPalette[(iIndex * 4) + 1] = (byte)iGreen;
                    arrPalette[(iIndex * 4) + 2] = (byte)iBlue;
                    arrPalette[(iIndex * 4) + 3] = 255;
                    iPaletteCount = iPaletteCount + 1;
                }
                else
                {   /* Seen before: its index from the lookup. */
                    iIndex = aiMap[iMapSize + iSlot];
                }

                /* The pixel's index. */
                arrIndices[i] = (byte)iIndex;
            }

            /* Every pixel indexed; a validated picture has at least one. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_WritePalettised:                                               */
        /*                                                                    */
        /* Writes a whole 4- or 8-bit file for an already indexed picture:    */
        /* the file header and info header with the file's size and the pixel */
        /* data's size left ZERO (BMP_TryEncodeInto patches them once the     */
        /* stream's length is known), the color table in the format's B, G,   */
        /* R, 0 order, then the rows -- packed and padded, or an RLE stream   */
        /* with each row's end-of-line and the end-of-bitmap.  Kept apart     */
        /* from BMP_TryEncodeInto so that function's one catch surrounds      */
        /* every write.                                                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : The picture (its size and order only).         */
        /*     optUse        : The options in force, never null.              */
        /*     arrPalette    : The palette, R, G, B, A per entry.             */
        /*     iPaletteCount : How many entries it holds.                     */
        /*     arrIndices    : A byte a pixel, the picture's indices.         */
        /*     bwOut         : The writer the file goes into.                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : The file is in the writer; a fixed writer that fills    */
        /*            throws instead.                                         */
        /*--------------------------------------------------------------------*/

        private static void Bmp_WritePalettised(IMG_clsBuffer imgIn, BMPOPT_clsEncodeOptions optUse,
                                                byte[] arrPalette, int iPaletteCount, byte[] arrIndices,
                                                BYTEW_clsWriter bwOut)
        {
            int iCompression;
            int iHeightField;
            int iRowBytes;
            int iPad;
            int iRow;
            int iY;
            int i;

            if (optUse.BMPOPT_bRleCompress)
            {   /* Run-length encoded, by the depth. */
                if (optUse.BMPOPT_iBitsPerPixel == 4)
                {   /* The 4-bit run-length form. */
                    iCompression = BMP_BI_RLE4;
                }
                else
                {   /* The 8-bit run-length form. */
                    iCompression = BMP_BI_RLE8;
                }
            }
            else
            {   /* Uncompressed. */
                iCompression = BMP_BI_RGB;
            }

            if (optUse.BMPOPT_bTopDown)
            {   /* A negative height declares top-down storage. */
                iHeightField = -imgIn.IMG_iHeight;
            }
            else
            {   /* Conventional bottom-up. */
                iHeightField = imgIn.IMG_iHeight;
            }

            /* File header: the signature, the size (patched later), two     */
            /* reserved words, and the pixel data's offset past the table.   */
            bwOut.BYTEW_WriteU8((int)'B');
            bwOut.BYTEW_WriteU8((int)'M');
            bwOut.BYTEW_WriteU32LE(0);
            bwOut.BYTEW_WriteU16LE(0);
            bwOut.BYTEW_WriteU16LE(0);
            bwOut.BYTEW_WriteU32LE((uint)(BMP_FILE_HEADER_SIZE + BMP_HDR_INFO + (iPaletteCount * 4)));

            /* Info header: size, width, height, one plane, depth, the        */
            /* compression, the pixel data's size (patched later), two zero   */
            /* resolutions, the colors used, and zero important colors.       */
            bwOut.BYTEW_WriteU32LE((uint)BMP_HDR_INFO);
            bwOut.BYTEW_WriteU32LE((uint)imgIn.IMG_iWidth);
            bwOut.BYTEW_WriteU32LE(unchecked((uint)iHeightField));
            bwOut.BYTEW_WriteU16LE(1);
            bwOut.BYTEW_WriteU16LE(optUse.BMPOPT_iBitsPerPixel);
            bwOut.BYTEW_WriteU32LE((uint)iCompression);
            bwOut.BYTEW_WriteU32LE(0);
            bwOut.BYTEW_WriteU32LE(0);
            bwOut.BYTEW_WriteU32LE(0);
            bwOut.BYTEW_WriteU32LE((uint)iPaletteCount);
            bwOut.BYTEW_WriteU32LE(0);

            for (i = 0; i < iPaletteCount; i++)
            {   /* One color table entry per iteration, B, G, R and a zero. */
                bwOut.BYTEW_WriteU8((int)arrPalette[(i * 4) + 2]);
                bwOut.BYTEW_WriteU8((int)arrPalette[(i * 4) + 1]);
                bwOut.BYTEW_WriteU8((int)arrPalette[(i * 4)]);
                bwOut.BYTEW_WriteU8(0);
            }

            /* The packed form's row length and padding; RLE needs neither. */
            iRowBytes = 0;
            iPad      = 0;

            if (!optUse.BMPOPT_bRleCompress)
            {   /* Packed indices, each row padded to four bytes. */
                if (optUse.BMPOPT_iBitsPerPixel == 4)
                {   /* Two indices per byte, rounded up. */
                    iRowBytes = (imgIn.IMG_iWidth + 1) >> 1;
                }
                else
                {   /* One index per byte. */
                    iRowBytes = imgIn.IMG_iWidth;
                }

                /* Bytes to the next four-byte boundary. */
                iPad = (-iRowBytes) & 3;
            }

            for (iY = 0; iY < imgIn.IMG_iHeight; iY++)
            {   /* One file row per iteration: bottom-up unless asked otherwise. */
                if (optUse.BMPOPT_bTopDown)
                {   /* Top-down: natural order. */
                    iRow = iY;
                }
                else
                {   /* Bottom-up: the image's last row is stored first. */
                    iRow = imgIn.IMG_iHeight - 1 - iY;
                }

                if (optUse.BMPOPT_bRleCompress)
                {   /* The row's RLE operations, then its end-of-line. */
                    if (optUse.BMPOPT_iBitsPerPixel == 4)
                    {   /* Nibble-packed runs. */
                        Bmp_WriteRle4Row(bwOut, arrIndices, iRow * imgIn.IMG_iWidth, imgIn.IMG_iWidth);
                    }
                    else
                    {   /* Byte runs. */
                        Bmp_WriteRle8Row(bwOut, arrIndices, iRow * imgIn.IMG_iWidth, imgIn.IMG_iWidth);
                    }

                    /* The row's end-of-line, the (0, 0) operation. */
                    bwOut.BYTEW_WriteU8(0);
                    bwOut.BYTEW_WriteU8(0);
                }
                else
                {   /* The row's indices packed, then its padding. */
                    Bmp_WritePackedRow(bwOut, arrIndices, iRow * imgIn.IMG_iWidth,
                                       imgIn.IMG_iWidth, optUse.BMPOPT_iBitsPerPixel);

                    /* The padding, zero bytes to the four-byte boundary. */
                    for (i = 0; i < iPad; i++)
                    {   /* One padding byte per iteration. */
                        bwOut.BYTEW_WriteU8(0);
                    }
                }
            }

            if (optUse.BMPOPT_bRleCompress)
            {   /* The stream ends with an explicit end-of-bitmap marker. */
                bwOut.BYTEW_WriteU8(0);
                bwOut.BYTEW_WriteU8(1);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_PutU32LE:                                                      */
        /*                                                                    */
        /* Stores a value as four little-endian bytes at a position in an     */
        /* array -- how BMP_TryEncodeInto patches the two sizes a palettised  */
        /* file's header could not know until its pixel data was written.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrOut : The array, long enough for the four bytes.            */
        /*     iPos   : Where the first byte goes.                            */
        /*     iValue : The value, written as unsigned.                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : The four bytes are stored.                              */
        /*--------------------------------------------------------------------*/

        private static void Bmp_PutU32LE(byte[] arrOut, int iPos, int iValue)
        {
            /* Lowest byte first, as the format stores every field. */
            arrOut[iPos]     = (byte)(iValue & 0xFF);
            arrOut[iPos + 1] = (byte)((iValue >> 8) & 0xFF);
            arrOut[iPos + 2] = (byte)((iValue >> 16) & 0xFF);
            arrOut[iPos + 3] = (byte)((iValue >> 24) & 0xFF);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_WritePackedRow:                                                */
        /*                                                                    */
        /* Writes one uncompressed row of palette indices, packed for the     */
        /* depth. The caller adds the row padding.                            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwIo         : Writer to append to.                            */
        /*     arrIndices   : Per-pixel palette indices for the whole image.  */
        /*     iRowStart    : Index of this row's first pixel.                */
        /*     iWidth       : Pixels in the row.                              */
        /*     iBpp         : 4 or 8.                                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void         : The packed row is appended; a fixed writer that */
        /*                    fills throws.                                   */
        /*--------------------------------------------------------------------*/

        private static void Bmp_WritePackedRow(BYTEW_clsWriter bwIo, byte[] arrIndices,
                                               int iRowStart, int iWidth, int iBpp)
        {
            int iLow;
            int i;

            if (iBpp == 8)
            {   /* One index per byte, so the row is a straight copy and the   */
                /* packing below does not apply.                               */
                for (i = 0; i < iWidth; i++)
                {   /* One pixel, one byte, per iteration. */
                    bwIo.BYTEW_WriteU8((int)arrIndices[iRowStart + i]);
                }

                return;
            }

            /* Past here the depth is 4, the only other one the caller passes. */
            for (i = 0; i < iWidth; i += 2)
            {   /* One output byte per iteration: two indices, the left pixel   */
                /* in the HIGH nibble.                                          */
                if ((i + 1) < iWidth)
                {   /* A full pair. */
                    iLow = (int)arrIndices[iRowStart + i + 1];
                }
                else
                {   /* Odd width: the final byte's low nibble is unused. */
                    iLow = 0;
                }

                /* The pair packed into one byte. */
                bwIo.BYTEW_WriteU8((((int)arrIndices[iRowStart + i] & 0x0F) << 4) | (iLow & 0x0F));
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_WriteRle8Row:                                                  */
        /*                                                                    */
        /* Run-length encodes one row at 8 bits per pixel.                    */
        /*                                                                    */
        /* THE HEURISTIC, and why it is where it is: an encoded run costs two */
        /* bytes whatever its length, while the same pixels inside an         */
        /* absolute run cost one byte each plus a two-byte header for the run */
        /* as a whole. So a repeat of three or more is always worth encoding, */
        /* a repeat of two breaks even, and a repeat of one is worse. This    */
        /* encoder therefore takes runs of three or more and gathers          */
        /* everything else into absolute runs -- falling back to a            */
        /* one-pixel encoded run for each literal when there are too few to   */
        /* reach absolute mode's three-pixel minimum.                         */
        /*                                                                    */
        /* The result is valid rather than optimal, and that distinction is   */
        /* deliberate: the format lets any valid encoding stand, and an       */
        /* optimal one would need a search across the row.  What the          */
        /* difference is on real images has not been measured.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwIo         : Writer to append to.                            */
        /*     arrIndices   : Per-pixel palette indices for the whole image.  */
        /*     iRowStart    : Index of this row's first pixel.                */
        /*     iWidth       : Pixels in the row.                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void         : The row's operations are appended, without a    */
        /*                    terminating end-of-line marker; a fixed writer  */
        /*                    that fills throws.                              */
        /*--------------------------------------------------------------------*/

        private static void Bmp_WriteRle8Row(BYTEW_clsWriter bwIo, byte[] arrIndices,
                                             int iRowStart, int iWidth)
        {
            int iRunLength;
            int iLiteralStart;
            int iX;

            /* A row always starts at its first column. */
            iX = 0;

            while (iX < iWidth)
            {   /* One operation per iteration: what lies ahead decides which. */
                iRunLength = Bmp_CountRun8(arrIndices, iRowStart, iWidth, iX);

                if (iRunLength >= 3)
                {   /* Worth an encoded run on its own: count, then the index. */
                    bwIo.BYTEW_WriteU8(iRunLength);
                    bwIo.BYTEW_WriteU8((int)arrIndices[iRowStart + iX]);

                    /* On past the run. */
                    iX = iX + iRunLength;
                }
                else
                {   /* Gather literals until a run worth encoding appears,   */
                    /* or the 255 a count byte can hold.                     */
                    iLiteralStart = iX;

                    while (iX < iWidth && (iX - iLiteralStart) < 255)
                    {   /* One pixel considered per iteration; stop as soon   */
                        /* as a three-or-longer run begins.                   */
                        if (Bmp_CountRun8(arrIndices, iRowStart, iWidth, iX) >= 3)
                        {   /* Leave that run for the next iteration. */
                            break;
                        }

                        /* A literal: take it into the gathered run. */
                        iX = iX + 1;
                    }

                    /* The flush picks the form that suits how many gathered. */
                    Bmp_FlushRle8Literals(bwIo, arrIndices, iRowStart + iLiteralStart,
                                          iX - iLiteralStart);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_CountRun8:                                                     */
        /*                                                                    */
        /* Counts how many consecutive pixels from a position share the same  */
        /* index, capped at 255 and at the end of the row.                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIndices  : Per-pixel palette indices.                       */
        /*     iRowStart   : Index of the row's first pixel.                  */
        /*     iWidth      : Pixels in the row.                               */
        /*     iX          : Column to start counting from.                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int         : Run length, at least 1.                          */
        /*--------------------------------------------------------------------*/

        private static int Bmp_CountRun8(byte[] arrIndices, int iRowStart, int iWidth, int iX)
        {
            byte byValue;
            int  iRun;

            /* The pixel at iX is a run of one by itself. */
            byValue = arrIndices[iRowStart + iX];
            iRun    = 1;

            while ((iX + iRun) < iWidth && iRun < 255 &&
                   arrIndices[iRowStart + iX + iRun] == byValue)
            {   /* Same index, still inside the row, still inside the count. */
                iRun = iRun + 1;
            }

            /* At least the pixel we started on. */
            return(iRun);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_FlushRle8Literals:                                             */
        /*                                                                    */
        /* Emits a gathered run of non-repeating pixels, choosing absolute    */
        /* mode when there are enough of them and short encoded runs when     */
        /* there are not.                                                     */
        /*                                                                    */
        /* Absolute mode needs at least three pixels -- counts of 0, 1 and 2  */
        /* are the escape codes for end-of-line, end-of-bitmap and delta --   */
        /* so one or two leftover literals must go out as encoded runs        */
        /* instead, each a run of length one.  Forgetting that produces a     */
        /* stream that reads as an escape and derails the whole row.          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwIo        : Writer to append to.                             */
        /*     arrIndices  : Per-pixel palette indices.                       */
        /*     iStart      : Absolute index of the first literal.             */
        /*     iCount      : Number of literals.                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void        : The literals are appended in some valid form; a  */
        /*                   fixed writer that fills throws.                  */
        /*--------------------------------------------------------------------*/

        private static void Bmp_FlushRle8Literals(BYTEW_clsWriter bwIo, byte[] arrIndices,
                                                  int iStart, int iCount)
        {
            int i;

            if (iCount < 1)
            {   /* Nothing gathered; emit nothing. */
                return;
            }

            if (iCount < 3)
            {   /* Too few for absolute mode, whose count byte would collide   */
                /* with an escape code. Emit them as short encoded runs.       */
                for (i = 0; i < iCount; i++)
                {   /* One pixel per two-byte operation; wasteful but valid. */
                    bwIo.BYTEW_WriteU8(1);
                    bwIo.BYTEW_WriteU8((int)arrIndices[iStart + i]);
                }

                /* The leftovers sent as single-pixel runs. */
                return;
            }

            /* The absolute-mode escape: a zero, then the pixel count. */
            bwIo.BYTEW_WriteU8(0);
            bwIo.BYTEW_WriteU8(iCount);

            for (i = 0; i < iCount; i++)
            {   /* One literal index per iteration, one byte each. */
                bwIo.BYTEW_WriteU8((int)arrIndices[iStart + i]);
            }

            if ((iCount & 1) != 0)
            {   /* An absolute run occupies an even number of bytes. */
                bwIo.BYTEW_WriteU8(0);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_WriteRle4Row:                                                  */
        /*                                                                    */
        /* Run-length encodes one row at 4 bits per pixel.                    */
        /*                                                                    */
        /* RLE4'S ENCODED MODE IS NOT A RUN OF ONE COLOR -- it is a run of    */
        /* an ALTERNATING PAIR. The value byte holds two indices and the      */
        /* decoder emits them alternately, high nibble first, for the whole   */
        /* count. A solid run is just the case where both nibbles are equal,  */
        /* so writing the general form costs nothing extra and additionally   */
        /* compresses two-color dither and hatch patterns.                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwIo         : Writer to append to.                            */
        /*     arrIndices   : Per-pixel palette indices for the whole image.  */
        /*     iRowStart    : Index of this row's first pixel.                */
        /*     iWidth       : Pixels in the row.                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void         : The row's operations are appended, without a    */
        /*                    terminating end-of-line marker; a fixed writer  */
        /*                    that fills throws.                              */
        /*--------------------------------------------------------------------*/

        private static void Bmp_WriteRle4Row(BYTEW_clsWriter bwIo, byte[] arrIndices,
                                             int iRowStart, int iWidth)
        {
            int iRunLength;
            int iLiteralStart;
            int iFirst;
            int iSecond;
            int iX;

            /* A row always starts at its first column. */
            iX = 0;

            while (iX < iWidth)
            {   /* One operation per iteration: what lies ahead decides which. */
                iRunLength = Bmp_CountRun4(arrIndices, iRowStart, iWidth, iX);

                if (iRunLength >= 3)
                {   /* Worth an encoded run. The two nibbles are this pixel     */
                    /* and the next; for a solid run they are the same value.   */
                    iFirst = (int)arrIndices[iRowStart + iX];

                    if ((iX + 1) < iWidth)
                    {   /* The alternating partner. */
                        iSecond = (int)arrIndices[iRowStart + iX + 1];
                    }
                    else
                    {   /* A guard only: a run of three or more always has a   */
                        /* next pixel, so this cannot fire.                    */
                        iSecond = iFirst;
                    }

                    /* Count, then the pair; the decoder alternates them. */
                    bwIo.BYTEW_WriteU8(iRunLength);
                    bwIo.BYTEW_WriteU8(((iFirst & 0x0F) << 4) | (iSecond & 0x0F));

                    /* On past the run. */
                    iX = iX + iRunLength;
                }
                else
                {   /* Gather literals until a run worth encoding appears,   */
                    /* or the 255 a count byte can hold.                     */
                    iLiteralStart = iX;

                    while (iX < iWidth && (iX - iLiteralStart) < 255)
                    {   /* One pixel considered per iteration; stop as soon   */
                        /* as a three-or-longer run begins.                   */
                        if (Bmp_CountRun4(arrIndices, iRowStart, iWidth, iX) >= 3)
                        {   /* Leave that run for the next iteration. */
                            break;
                        }

                        /* A literal: take it into the gathered run. */
                        iX = iX + 1;
                    }

                    /* The flush picks the form that suits how many gathered. */
                    Bmp_FlushRle4Literals(bwIo, arrIndices, iRowStart + iLiteralStart,
                                          iX - iLiteralStart);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_CountRun4:                                                     */
        /*                                                                    */
        /* Counts how far an ALTERNATING PAIR pattern continues from a        */
        /* position -- a, b, a, b, ... -- capped at 255 and the row end.      */
        /*                                                                    */
        /* A solid run of one color is the case a == b, so this single        */
        /* function serves both and there is no separate solid-run path to    */
        /* keep in step with it.                                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIndices  : Per-pixel palette indices.                       */
        /*     iRowStart   : Index of the row's first pixel.                  */
        /*     iWidth      : Pixels in the row.                               */
        /*     iX          : Column to start counting from.                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int         : Run length, at least 1.                          */
        /*--------------------------------------------------------------------*/

        private static int Bmp_CountRun4(byte[] arrIndices, int iRowStart, int iWidth, int iX)
        {
            byte byFirst;
            byte bySecond;
            byte byWanted;
            int  iRun;

            /* The pair is whatever the first two pixels are, whether they   */
            /* differ or not, so any two pixels are a pattern of two.        */
            byFirst = arrIndices[iRowStart + iX];

            if ((iX + 1) >= iWidth)
            {   /* Only one pixel left in the row, so a run of one. */
                return(1);
            }

            /* Two pixels or more remain: the pair's second value, and a   */
            /* pattern of two so far.                                      */
            bySecond = arrIndices[iRowStart + iX + 1];
            iRun     = 2;

            while ((iX + iRun) < iWidth && iRun < 255)
            {   /* One further pixel per iteration: even offsets from the   */
                /* start must match the first value, odd the second.        */
                if ((iRun & 1) == 0)
                {   /* An even step back to the first of the pair. */
                    byWanted = byFirst;
                }
                else
                {   /* An odd step, so the second. */
                    byWanted = bySecond;
                }

                if (arrIndices[iRowStart + iX + iRun] != byWanted)
                {   /* The pattern broke. */
                    break;
                }

                /* It held: one pixel longer. */
                iRun = iRun + 1;
            }

            /* The length of the alternating pattern, at least two here. */
            return(iRun);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_FlushRle4Literals:                                             */
        /*                                                                    */
        /* Emits gathered non-repeating pixels at 4 bits, in absolute mode    */
        /* when there are at least three and as short encoded runs otherwise. */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwIo        : Writer to append to.                             */
        /*     arrIndices  : Per-pixel palette indices.                       */
        /*     iStart      : Absolute index of the first literal.             */
        /*     iCount      : Number of literals.                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void        : The literals are appended in some valid form; a  */
        /*                   fixed writer that fills throws.                  */
        /*--------------------------------------------------------------------*/

        private static void Bmp_FlushRle4Literals(BYTEW_clsWriter bwIo, byte[] arrIndices,
                                                  int iStart, int iCount)
        {
            int iRunBytes;
            int iLow;
            int i;

            if (iCount < 1)
            {   /* Nothing gathered. */
                return;
            }

            if (iCount < 3)
            {   /* Too few for absolute mode; emit as encoded runs of one. */
                for (i = 0; i < iCount; i++)
                {   /* Both nibbles the same, so the run reads as one pixel. */
                    bwIo.BYTEW_WriteU8(1);
                    bwIo.BYTEW_WriteU8((((int)arrIndices[iStart + i] & 0x0F) << 4) |
                                        ((int)arrIndices[iStart + i] & 0x0F));
                }

                /* The leftovers sent as single-pixel runs. */
                return;
            }

            /* The absolute-mode escape: a zero, then the PIXEL count. */
            bwIo.BYTEW_WriteU8(0);
            bwIo.BYTEW_WriteU8(iCount);

            for (i = 0; i < iCount; i += 2)
            {   /* One output byte per iteration: two indices, the first   */
                /* in the high nibble.                                     */
                if ((i + 1) < iCount)
                {   /* A full pair. */
                    iLow = (int)arrIndices[iStart + i + 1];
                }
                else
                {   /* Odd count: the final low nibble is unused. */
                    iLow = 0;
                }

                /* The pair packed into one byte. */
                bwIo.BYTEW_WriteU8((((int)arrIndices[iStart + i] & 0x0F) << 4) | (iLow & 0x0F));
            }

            /* The bytes the loop above wrote, for the parity test below. */
            iRunBytes = (iCount + 1) >> 1;

            if ((iRunBytes & 1) != 0)
            {   /* An absolute run occupies an even number of BYTES -- note   */
                /* that is bytes, not pixels, which is why the count is       */
                /* halved before the parity test.                             */
                bwIo.BYTEW_WriteU8(0);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_FlipVertically:                                                */
        /*                                                                    */
        /* Reverses the row order of a decoded image in place, to turn a      */
        /* bottom-up file into a top-down buffer.                             */
        /*                                                                    */
        /* Done as a separate pass after decoding rather than by writing rows */
        /* backwards during it.  The decode loops already juggle bit          */
        /* unpacking and row padding, and adding a reversed destination index */
        /* to that is where off-by-one errors live.  One extra pass over the  */
        /* buffer is cheap by comparison.                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIo  : Buffer to flip, modified in place.                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void   : The rows are reversed.                                */
        /*--------------------------------------------------------------------*/

        private static void Bmp_FlipVertically(IMG_clsBuffer imgIo)
        {
            byte[] arrSamples;
            byte   bySwap;
            int    iStride;
            int    iTop;
            int    iBottom;
            int    iY;
            int    i;

            /* Only ever the 8-bit array: this decoder allocates no other. */
            arrSamples = imgIo.IMG_arrSamples8;
            iStride    = imgIo.IMG_iWidth * imgIo.IMG_iChannels;

            for (iY = 0; iY < (imgIo.IMG_iHeight >> 1); iY++)
            {   /* One row pair per iteration: half the rows, each swapped    */
                /* with its mirror, an odd height's middle row staying put.   */
                iTop    = iY * iStride;
                iBottom = (imgIo.IMG_iHeight - 1 - iY) * iStride;

                for (i = 0; i < iStride; i++)
                {   /* One sample swapped per iteration. */
                    bySwap                  = arrSamples[iTop + i];
                    arrSamples[iTop + i]    = arrSamples[iBottom + i];
                    arrSamples[iBottom + i] = bySwap;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_ForceOpaque:                                                   */
        /*                                                                    */
        /* Sets every alpha sample to 255.  Applied only when the decoded     */
        /* image's alpha was zero everywhere -- see the compatibility note in */
        /* the file header for why that case is treated as "opaque" rather    */
        /* than "invisible".                                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIo  : A four-channel buffer, modified in place.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void   : Every alpha sample becomes 255.                       */
        /*--------------------------------------------------------------------*/

        private static void Bmp_ForceOpaque(IMG_clsBuffer imgIo)
        {
            int i;

            for (i = 3; i < IMG_clsBuffer.IMG_SampleCount(imgIo); i += 4)
            {   /* Every fourth sample is an alpha, starting at index 3. */
                imgIo.IMG_arrSamples8[i] = 255;
            }
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_TryExpectByte:                                                 */
        /*                                                                    */
        /* Reads one byte and checks it against an expected value, for the    */
        /* two signature bytes.                                               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     brIo       : Reader to take the byte from.                     */
        /*     iExpected  : The value it must have.                           */
        /*     sReason    : Receives "" or a short description.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true when a byte was available and matched.       */
        /*--------------------------------------------------------------------*/

        private static bool Bmp_TryExpectByte(BYTER_clsReader brIo, int iExpected, out string sReason)
        {
            int iGot;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (!brIo.BYTER_TryReadU8(out iGot))
            {   /* Ran out of bytes. */
                sReason = "BMP: truncated signature";
                return(false);
            }

            if (iGot != iExpected)
            {   /* Wrong byte; the caller phrases the message. */
                sReason = "BMP: unexpected signature byte";
                return(false);
            }

            /* The expected byte was present. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_HighBit:                                                       */
        /*                                                                    */
        /* Returns the index of the highest set bit, or -1 for zero.          */
        /* Transcoded from stbi__high_bit, including its binary-search shape. */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     uValue  : The value to examine.                                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : Bit index 0..31, or -1 when uValue is zero.          */
        /*--------------------------------------------------------------------*/

        private static int Bmp_HighBit(uint uValue)
        {
            uint uWork;
            int  iBit;

            if (uValue == 0u)
            {   /* No bits set at all. */
                return(-1);
            }

            /* A binary search down the value's width: each test below that   */
            /* passes adds its half and discards it.                          */
            uWork = uValue;
            iBit  = 0;

            if (uWork >= 0x10000u)
            {   /* Top half occupied; discard the low sixteen bits. */
                iBit  = iBit + 16;
                uWork = uWork >> 16;
            }

            if (uWork >= 0x00100u)
            {   /* Discard the low eight of what remains. */
                iBit  = iBit + 8;
                uWork = uWork >> 8;
            }

            if (uWork >= 0x00010u)
            {   /* Discard the low four. */
                iBit  = iBit + 4;
                uWork = uWork >> 4;
            }

            if (uWork >= 0x00004u)
            {   /* Discard the low two. */
                iBit  = iBit + 2;
                uWork = uWork >> 2;
            }

            if (uWork >= 0x00002u)
            {   /* One more bit above the base. */
                iBit = iBit + 1;
            }

            /* The index of the highest set bit. */
            return(iBit);
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_BitCount:                                                      */
        /*                                                                    */
        /* Counts the set bits in a value, by the classic parallel-sum trick. */
        /* Transcoded from stbi__bitcount.                                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     uValue  : The value to examine.                                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : Number of set bits, 0..32.                           */
        /*--------------------------------------------------------------------*/

        private static int Bmp_BitCount(uint uValue)
        {
            uint uWork;

            /* A working copy; the argument stays as passed. */
            uWork = uValue;

            /* Each step folds pairs of counts together: bits, then nibbles,   */
            /* then bytes, then halves.  No branches and no loop.              */
            uWork = (uWork & 0x55555555u) + ((uWork >> 1) & 0x55555555u);
            uWork = (uWork & 0x33333333u) + ((uWork >> 2) & 0x33333333u);
            uWork = (uWork + (uWork >> 4)) & 0x0F0F0F0Fu;
            uWork = uWork + (uWork >> 8);
            uWork = uWork + (uWork >> 16);

            /* The low byte now holds the total. */
            return((int)(uWork & 0xFFu));
        }

        /*--------------------------------------------------------------------*/
        /* Bmp_ShiftSigned:                                                   */
        /*                                                                    */
        /* Extracts a channel of up to eight bits and scales it to a full     */
        /* 8-bit range.  Transcoded from stbi__shiftsigned, tables included.  */
        /*                                                                    */
        /* THE TABLES ARE BIT REPLICATION, NOT ARITHMETIC, and that is the    */
        /* part worth understanding.  A five-bit channel holding 31 must      */
        /* become 255, not 31 and not 248 -- so the value is not scaled by    */
        /* multiplying and dividing but by REPEATING its bit pattern up the   */
        /* byte: 11111 becomes 11111111.  The multiplier for a width of n     */
        /* is the number whose set bits sit exactly n apart, and the shift    */
        /* discards the surplus.  A naive value * 255 / 31 gives the same     */
        /* answer for the endpoints and differs in the middle, by one unit,   */
        /* which is hard to place when comparing against another decoder.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     uValue  : The masked-off channel bits, still in position.      */
        /*     iShift  : Right shift to bring the high bit to position 7;     */
        /*               negative means shift left instead.                   */
        /*     iBits   : Width of the channel, 0..8.                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : The channel scaled to 0..255.                        */
        /*--------------------------------------------------------------------*/

        private static int Bmp_ShiftSigned(uint uValue, int iShift, int iBits)
        {
            uint uWork;

            if (iBits < 0 || iBits > 8)
            {   /* Outside the tables.  The caller already refuses masks wider   */
                /* than eight bits, so reaching here means a logic error         */
                /* rather than bad data; return black instead of indexing off    */
                /* the end of the table.                                         */
                return(0);
            }

            /* A working copy; stb's asserts on the range have no place here,   */
            /* since the mask and the shift together keep it under 256.         */
            uWork = uValue;

            if (iShift < 0)
            {   /* The channel sits below bit 7 and must move up. */
                uWork = uWork << (-iShift);
            }
            else
            {   /* The channel sits above bit 7 and must move down. */
                uWork = uWork >> iShift;
            }

            /* Drop the bits below the channel's own width, leaving the value   */
            /* right-aligned in iBits bits.                                     */
            uWork = uWork >> (8 - iBits);

            /* Replicate the pattern up to eight bits.  See the header. */
            return((int)((uWork * BMP_arrMulTable[iBits]) >> BMP_arrShiftTable[iBits]));
        }

    }
}
