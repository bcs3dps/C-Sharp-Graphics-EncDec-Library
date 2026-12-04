/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* Transcoded from qoi.h (phoboslab/qoi, commit 97bacc86), its qoi_encode and */
/* qoi_decode functions and the format specification in its header comment.   */
/* Structure and variable roles are kept -- the 64-entry running index, the   */
/* previous-pixel state, the run counter, the order the encoder tries each    */
/* chunk type -- so this file can be diffed against its source when it        */
/* misbehaves.  qoi.h is MIT (Copyright (c) 2021 Dominic Szablewski), which   */
/* permits its use under this file's MIT OR GPL-2.0-or-later.                 */
/*----------------------------------------------------------------------------*/
/* QoiCodec.cs -- the Quite OK Image format, both directions          (QOI_)  */
/*----------------------------------------------------------------------------*/
/* QOI is a lossless RGB and RGBA format designed to be trivial to implement: */
/* one pass, no entropy coding, no tables to build.                           */
/*                                                                            */
/* THE FORMAT, in full, because it is short enough to state:                  */
/*                                                                            */
/*   14-byte header:  "qoif", width (BE u32), height (BE u32),                */
/*                    channels (1 byte, 3 or 4), colorspace (1 byte, 0 or 1)  */
/*   then chunks:     one of the six operations below, byte-aligned           */
/*   8-byte trailer:  00 00 00 00 00 00 00 01                                 */
/*                                                                            */
/* Both encoder and decoder start from the previous pixel {0, 0, 0, 255} and  */
/* maintain a 64-entry array of recently seen pixels, indexed by              */
/*                                                                            */
/*     (r * 3 + g * 5 + b * 7 + a * 11) % 64                                  */
/*                                                                            */
/* The six chunk types, and the order the encoder tries them, which is also   */
/* the order of preference by size:                                           */
/*                                                                            */
/*   QOI_OP_RUN    11xxxxxx            repeat the previous pixel 1..62 times  */
/*   QOI_OP_INDEX  00xxxxxx            a pixel already in the running index   */
/*   QOI_OP_DIFF   01rrggbb            per-channel delta of -2..1, bias 2     */
/*   QOI_OP_LUMA   10gggggg rrrrbbbb   green delta -32..31, red and blue      */
/*                                     deltas relative to it, -8..7           */
/*   QOI_OP_RGB    11111110 r g b      literal color, alpha unchanged         */
/*   QOI_OP_RGBA   11111111 r g b a    literal color and alpha                */
/*                                                                            */
/* THE 8-BIT TAGS TAKE PRECEDENCE.  0xFE and 0xFF both begin 11, which is     */
/* also QOI_OP_RUN's tag, so a decoder MUST test the two full-byte tags       */
/* before masking down to two bits.  Testing in the other order silently      */
/* decodes every literal pixel as a 63- or 64-length run, which is why the    */
/* run length is specified as 1..62 rather than 1..64 and why the tests below */
/* are ordered as they are.                                                   */
/*                                                                            */
/* ALL CHANNEL ARITHMETIC WRAPS AT 8 BITS, and this is the single easiest     */
/* thing to get wrong when transcoding the reference.  The reference          */
/* stores channels in unsigned char, so "1 - 2" is 255 and "255 + 1" is 0;    */
/* and it computes the encoder's deltas in SIGNED char, so a red channel      */
/* going from 255 to 0 is a delta of +1, not -255.  C# has no such implicit   */
/* narrowing, so every one of those places is an explicit mask or an explicit */
/* cast through sbyte below.  Getting either wrong produces a codec that      */
/* works on most images and corrupts the ones that wrap.                      */
/*                                                                            */
/* THREE DELIBERATE DEVIATIONS FROM THE REFERENCE.  The first two are in the  */
/* DECODER and both move toward strictness:                                   */
/*                                                                            */
/*   1. A TRUNCATED FILE IS REFUSED.  The reference decoder, on running out   */
/*      of chunk bytes early, quietly fills the remaining pixels with the     */
/*      last color it saw and returns success.  This library reports          */
/*      malformed data instead, per the failure contract every entry point    */
/*      here obeys -- a half image that claims to be whole is worse than an   */
/*      error, because nothing downstream can tell.                           */
/*   2. THE END MARKER IS VERIFIED.  The reference ignores the trailing eight */
/*      bytes entirely.  The specification mandates them, they cost eight     */
/*      byte comparisons, and they are the cheapest possible check that a     */
/*      file arrived complete.                                                */
/*                                                                            */
/* Neither of those can reject a whole file the reference encoder produced,   */
/* given a window that ends where the file ends.                              */
/*                                                                            */
/* The third is in the ENCODER and it changes THE BYTES THIS LIBRARY WRITES:  */
/*                                                                            */
/*   3. A RUN'S PIXEL ENTERS THE RUNNING INDEX.  qoi.h's encoder adds a       */
/*      pixel to the index only in its non-run branch, while its own DECODER  */
/*      indexes the pixel of every chunk INCLUDING runs.  The two halves of   */
/*      the reference therefore disagree about what the index holds after a   */
/*      run, and the encoder is the half that loses by it: it cannot emit an  */
/*      INDEX chunk for a color its own decoder would have remembered.        */
/*      This encoder indexes on the run path too, which makes the two halves  */
/*      symmetric and finds INDEX opportunities qoi.h leaves on the table.    */
/*                                                                            */
/* THE OUTPUT STAYS VALID QOI.  Nothing about the format changes: a           */
/* QOI_OP_INDEX naming a run-indexed color is exactly what any conformant     */
/* decoder expects -- qoi.h's included, since indexing runs is what its       */
/* decoder already does.  It saves bytes where a later pixel finds that color */
/* indexed, can cost some where it overwrote a slot, and is not               */
/* byte-identical to qoi.h's own encoder wherever either happens.             */
/*                                                                            */
/* PORTABILITY: pure array and integer work, no platform surface.             */
/*----------------------------------------------------------------------------*/

/* The framework: the exceptions -- a caller's null argument, no memory   */
/* for the allocating forms' arrays, the fixed writer's overflow -- and   */
/* Buffer.BlockCopy, the allocating encode's copy.                        */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* QOIOPT_clsEncodeOptions:                                               */
    /* Encoder settings for QOI.  There is exactly one, because the format    */
    /* has no quality, no filter choice and no compression level -- it is     */
    /* lossless and single-pass, so the only thing left to say about an image */
    /* is how its color values should be interpreted.                         */
    /*------------------------------------------------------------------------*/

    public sealed class QOIOPT_clsEncodeOptions
    {
        /*--------------------------------------------------------------------*/
        /* The colorspace byte written into the header.  Purely advisory:     */
        /* QOI stores whatever values it is given either way; the             */
        /* specification calls it "purely informative", not affecting how     */
        /* chunks are coded, and this library's decoder converts nothing on   */
        /* the strength of it.  It records the author's intent for a consumer */
        /* that cares.                                                        */
        /*--------------------------------------------------------------------*/

        public int QOIOPT_iColorspace;                   // QOI_SRGB_LINEAR_ALPHA or QOI_LINEAR
    }

    /*------------------------------------------------------------------------*/
    /* QOI_clsCodec:                                                          */
    /* Static-only.  Decodes and encodes the Quite OK Image format.  A null   */
    /* buffer, picture or output throws.                                      */
    /*------------------------------------------------------------------------*/

    public static class QOI_clsCodec
    {
        /*--------------------------------------------------------------------*/
        /* Colorspace values, as written into the header's fourteenth byte    */
        /* (offset 13).                                                       */
        /*--------------------------------------------------------------------*/

        public const int QOI_SRGB_LINEAR_ALPHA = 0;      // sRGB color channels, linear alpha
        public const int QOI_LINEAR            = 1;      // all channels linear

        /*--------------------------------------------------------------------*/
        /* Chunk tags.  The two-bit tags occupy the top two bits; the two     */
        /* eight-bit tags are complete byte values that collide with the      */
        /* QOI_OP_RUN two-bit tag and must therefore be tested first.         */
        /*--------------------------------------------------------------------*/

        private const int QOI_OP_INDEX = 0x00;           // 00xxxxxx  index into the running array
        private const int QOI_OP_DIFF  = 0x40;           // 01rrggbb  small per-channel deltas
        private const int QOI_OP_LUMA  = 0x80;           // 10gggggg  green-relative deltas
        private const int QOI_OP_RUN   = 0xC0;           // 11xxxxxx  repeat the previous pixel
        private const int QOI_OP_RGB   = 0xFE;           // 11111110  literal r, g, b
        private const int QOI_OP_RGBA  = 0xFF;           // 11111111  literal r, g, b, a
        private const int QOI_MASK_2   = 0xC0;           // isolates the two-bit tag

        /*--------------------------------------------------------------------*/
        /* Structural constants.                                              */
        /*--------------------------------------------------------------------*/

        private const int QOI_HEADER_SIZE  = 14;         // magic, width, height, channels, colorspace
        private const int QOI_PADDING_SIZE = 8;          // the mandatory end marker
        private const int QOI_INDEX_SIZE   = 64;         // entries in the running pixel array
        private const int QOI_RUN_MAX      = 62;         // longest run a single chunk can express

        /*--------------------------------------------------------------------*/
        /* The reference's own pixel-count ceiling, kept rather than          */
        /* reinvented.  It is qoi.h's limit, not the format's: qoi.h sets it  */
        /* as the most its implementation handles safely, a 2 GB file at five */
        /* bytes a pixel.  A file over it is one the reference refuses too;   */
        /* the reverse does not hold, as IMG_TryAllocate has a per-side limit */
        /* of its own.  The figure is about 20000 by 20000, far beyond        */
        /* anything real and comfortably short of arithmetic trouble.         */
        /*--------------------------------------------------------------------*/

        private const int QOI_PIXELS_MAX = 400000000;    // the header's width times height must stay below this

        /*--------------------------------------------------------------------*/
        /* Hash multipliers, from the specification's index formula.  They    */
        /* are the first four odd primes, so swapping two channel values      */
        /* usually changes the index, which a sum of equal weights never      */
        /* would.  Not always: the index moves by the two values' difference  */
        /* times the gap between their weights, mod 64, so red and green that */
        /* differ by 32, for one, swap to the same slot.                      */
        /*--------------------------------------------------------------------*/

        private const int QOI_HASH_R = 3;                // red weight
        private const int QOI_HASH_G = 5;                // green weight
        private const int QOI_HASH_B = 7;                // blue weight
        private const int QOI_HASH_A = 11;               // alpha weight

        /*--------------------------------------------------------------------*/
        /* The mandatory eight-byte end marker: seven zeroes and a one.       */
        /*--------------------------------------------------------------------*/

        private static readonly byte[] QOI_arrPadding =
            new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 };       // QOI_PADDING_SIZE bytes, written and tested in this order

        /*------------------------------------------------------------------------*/
        /* QOI_DefaultEncodeOptions:                                              */
        /*                                                                        */
        /* Returns the settings used when a caller passes null options.           */
        /* A static factory rather than a second constructor, because this        */
        /* library never gives two callables the same name.                       */
        /*                                                                        */
        /* sRGB with linear alpha is the default because it is what an image      */
        /* coming from any ordinary source actually is, and because it is the     */
        /* value the reference tools write.                                       */
        /*                                                                        */
        /* Arguments:                                                             */
        /*     None.                                                              */
        /*                                                                        */
        /* Returns:                                                               */
        /*     QOIOPT_clsEncodeOptions  : A new options object with defaults set. */
        /*------------------------------------------------------------------------*/

        public static QOIOPT_clsEncodeOptions QOI_DefaultEncodeOptions()
        {
            QOIOPT_clsEncodeOptions optNew;

            /* The object, and the format's one setting at its default. */
            optNew = new QOIOPT_clsEncodeOptions();
            optNew.QOIOPT_iColorspace = QOI_SRGB_LINEAR_ALPHA;

            /* Defaults matching what the reference tools emit. */
            return(optNew);
        }

        /*--------------------------------------------------------------------*/
        /* QOI_TryDecode:                                                     */
        /*                                                                    */
        /* Decodes a QOI image into an 8-bit buffer with the channel count    */
        /* the file itself declares -- 3 for RGB, 4 for RGBA.                 */
        /*                                                                    */
        /* Returning the file's own channel count rather than always four is  */
        /* deliberate: it preserves the information that the image had no     */
        /* alpha, which a caller may care about, and                          */
        /* IMG_TryConvertChannels is right there for a caller that wants a    */
        /* specific shape.  The reference offers a channels argument for the  */
        /* same purpose; here that concern lives in one shared place instead  */
        /* of in every codec.                                                 */
        /*                                                                    */
        /* THE ALLOCATING FORM, kept for every existing caller:               */
        /* QOI_TryMeasureDecode reads the header, the picture is made at the  */
        /* file's shape, and QOI_TryDecodeInto, the one implementation,       */
        /* decodes into it.                                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer holding the QOI file.  A null throws         */
        /*                ArgumentNullException.                              */
        /*     iOffset  : Index of the first byte of the image.               */
        /*     iLength  : Byte count of the whole file, trailer included.     */
        /*     imgOut   : Receives the decoded image; null on failure.        */
        /*     sReason  : Receives "" on success, or why the file was         */
        /*                rejected.                                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when imgOut holds the decoded image.           */
        /*--------------------------------------------------------------------*/

        public static bool QOI_TryDecode(byte[] arrData, int iOffset, int iLength,
                                         out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer imgNew;
            int           iWidth;
            int           iHeight;
            int           iChannels;

            /* Fail closed: no picture unless the decode below completes. */
            imgOut = null;

            /* The picture the file describes, from a read that makes   */
            /* nothing; a null buffer throws there, as it always did.   */
            if (!QOI_TryMeasureDecode(arrData, iOffset, iLength, out iWidth, out iHeight,
                                      out iChannels, out sReason))
            {   /* The file is refused; the measure's reason stands. */
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryAllocate(iWidth, iHeight, iChannels,
                                               IMG_clsBuffer.IMG_BITS_8, out imgNew, out sReason))
            {   /* Geometry rejected by the allocator; its reason is the right one. */
                return(false);
            }

            /* The one implementation, into the picture just made. */
            if (!QOI_TryDecodeInto(arrData, iOffset, iLength, imgNew, out sReason))
            {   /* A refusal of the chunk data; the picture is dropped and the   */
                /* reason stands.                                                */
                return(false);
            }

            /* Handed over only once every pixel is written. */
            imgOut = imgNew;

            /* Header valid, end marker present, every pixel accounted for. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* QOI_TryMeasureDecode:                                              */
        /*                                                                    */
        /* Reads a QOI file's header and checks its end marker, and gives the */
        /* picture the file describes -- its width, height and channel count, */
        /* always 8-bit -- without decoding a pixel or allocating anything.   */
        /* It makes every refusal the decode makes before its first chunk,    */
        /* in the decode's own words, so a caller sizing a picture for        */
        /* QOI_TryDecodeInto learns of a bad header here.                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData   : Buffer holding the QOI file.  A null throws        */
        /*                 ArgumentNullException.                             */
        /*     iOffset   : Index of the first byte of the image.              */
        /*     iLength   : Byte count of the whole file, trailer included.    */
        /*     iWidth    : Receives the picture's width; 0 on refusal.        */
        /*     iHeight   : Receives its height; 0 on refusal.                 */
        /*     iChannels : Receives 3 or 4; 0 on refusal.                     */
        /*     sReason   : Receives "" or why the file was rejected.          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the header is valid and the marker present.   */
        /*--------------------------------------------------------------------*/

        public static bool QOI_TryMeasureDecode(byte[] arrData, int iOffset, int iLength,
                                                out int iWidth, out int iHeight,
                                                out int iChannels, out string sReason)
        {
            uint uWidth;
            uint uHeight;
            int  iFileChannels;
            int  iColorspace;
            int  i;

            /* Fail closed: no size is reported by any refusal below. */
            iWidth    = 0;
            iHeight   = 0;
            iChannels = 0;
            sReason   = "";

            if (arrData == null)
            {   /* Missing argument, not malformed image data. */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength, out sReason))
            {   /* The window itself is unusable; pass its reason straight up. */
                return(false);
            }

            if (iLength < (QOI_HEADER_SIZE + QOI_PADDING_SIZE))
            {   /* Too short to hold a header and an end marker, never mind pixels. */
                sReason = "QOI: file is " + iLength.ToString() + " bytes, shorter than the 22-byte minimum";
                return(false);
            }

            /* Header.  The magic is checked byte by byte rather than through   */
            /* the sniffer, so this function is complete on its own and can     */
            /* be called directly without IMGDEC_TryDecodeAny.                  */
            if (arrData[iOffset] != (byte)'q' || arrData[iOffset + 1] != (byte)'o' ||
                arrData[iOffset + 2] != (byte)'i' || arrData[iOffset + 3] != (byte)'f')
            {   /* Not a QOI file at all. */
                sReason = "QOI: missing 'qoif' magic";
                return(false);
            }

            /* The size, big-endian, kept unsigned until the ceiling below has   */
            /* made the casts to int safe.  The two bytes after it follow.       */
            uWidth = ((uint)arrData[iOffset + 4] << 24) | ((uint)arrData[iOffset + 5] << 16) |
                     ((uint)arrData[iOffset + 6] <<  8) |  (uint)arrData[iOffset + 7];

            uHeight = ((uint)arrData[iOffset +  8] << 24) | ((uint)arrData[iOffset +  9] << 16) |
                      ((uint)arrData[iOffset + 10] <<  8) |  (uint)arrData[iOffset + 11];

            iFileChannels = (int)arrData[iOffset + 12];
            iColorspace   = (int)arrData[iOffset + 13];

            if (uWidth == 0u || uHeight == 0u)
            {   /* A zero dimension means there are no pixels to decode. */
                sReason = "QOI: header declares " + uWidth.ToString() + "x" + uHeight.ToString();
                return(false);
            }

            if (iFileChannels < 3 || iFileChannels > 4)
            {   /* The format defines only 3 and 4. */
                sReason = "QOI: channel count " + iFileChannels.ToString() + " is not 3 or 4";
                return(false);
            }

            if (iColorspace > 1)
            {   /* Only 0 and 1 are defined; anything else means a corrupt header. */
                sReason = "QOI: colorspace " + iColorspace.ToString() + " is not 0 or 1";
                return(false);
            }

            /* The reference's pixel ceiling, expressed as the reference        */
            /* expresses it -- as a division rather than a multiplication, so   */
            /* the check itself cannot overflow.                                */
            if (uHeight >= ((uint)QOI_PIXELS_MAX / uWidth))
            {   /* More pixels than the reference's limit allows. */
                sReason = "QOI: " + uWidth.ToString() + "x" + uHeight.ToString() +
                          " exceeds the " + QOI_PIXELS_MAX.ToString() + " pixel limit";
                return(false);
            }

            /* THE END MARKER.  Verified here, before any decoding, so a      */
            /* truncated file is rejected immediately rather than after the   */
            /* work.  The reference skips this check entirely.                */
            for (i = 0; i < QOI_PADDING_SIZE; i++)
            {   /* Seven zero bytes then a single one, per the specification. */
                if (arrData[iOffset + iLength - QOI_PADDING_SIZE + i] != QOI_arrPadding[i])
                {   /* Marker wrong or absent: the file is truncated or damaged. */
                    sReason = "QOI: end marker is missing or damaged at byte " +
                              (iLength - QOI_PADDING_SIZE + i).ToString();
                    return(false);
                }
            }

            /* The picture the file describes.  The ceiling above keeps both   */
            /* sides well inside an int, so the casts are exact.               */
            iWidth    = (int)uWidth;
            iHeight   = (int)uHeight;
            iChannels = iFileChannels;

            /* Header valid and end marker present: the sizes stand. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* QOI_TryDecodeInto:                                                 */
        /*                                                                    */
        /* Decodes a QOI file into a picture the caller passes in, so a       */
        /* caller decoding image after image makes its picture once.  The     */
        /* picture must be exactly the file's shape -- QOI_TryMeasureDecode's */
        /* width, height and channel count, 8-bit -- and its sample array     */
        /* that picture's size or larger (the walk counts the picture, never  */
        /* the array); any other picture is refused before a byte is written. */
        /* Nothing picture-sized is allocated: the only allocation is the     */
        /* format's 64-entry running index, a fixed small array per call.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Buffer holding the QOI file.  A null throws         */
        /*                ArgumentNullException.                              */
        /*     iOffset  : Index of the first byte of the image.               */
        /*     iLength  : Byte count of the whole file, trailer included.     */
        /*     imgOut   : The caller's picture, written in place; it stays    */
        /*                the caller's, whatever the verdict.  A null throws  */
        /*                ArgumentNullException.                              */
        /*     sReason  : Receives "" on success, or why the file was         */
        /*                rejected.                                           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when imgOut holds every pixel of the file; false   */
        /*            on invalid input or a picture of the wrong shape, its   */
        /*            samples then undefined.                                 */
        /*--------------------------------------------------------------------*/

        public static bool QOI_TryDecodeInto(byte[] arrData, int iOffset, int iLength,
                                             IMG_clsBuffer imgOut, out string sReason)
        {
            uint[]        arrIndex;
            int           iWidth;
            int           iHeight;
            int           iChannels;
            int           iChunksEnd;
            int           iPos;
            int           iSampleCount;
            int           iSamplePos;
            int           iRun;
            int           iByte1;
            int           iByte2;
            int           iGreenDelta;
            int           iRed;
            int           iGreen;
            int           iBlue;
            int           iAlpha;

            /* The file first, every header refusal in the measure's words;   */
            /* a null buffer throws there.                                    */
            if (!QOI_TryMeasureDecode(arrData, iOffset, iLength, out iWidth, out iHeight,
                                      out iChannels, out sReason))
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
                sReason = "QOI: the output picture is " + imgOut.IMG_iWidth.ToString() + "x" +
                          imgOut.IMG_iHeight.ToString() + ", " + imgOut.IMG_iChannels.ToString() +
                          " channels, " + imgOut.IMG_iBitsPerSample.ToString() + "-bit; the file needs " +
                          iWidth.ToString() + "x" + iHeight.ToString() + ", " + iChannels.ToString() +
                          " channels, 8-bit";
                return(false);
            }

            /* The zeroed running array, and the chunks: they stop short of   */
            /* the end marker, so a chunk cannot read into it.                */
            arrIndex     = new uint[QOI_INDEX_SIZE];
            iSampleCount = IMG_clsBuffer.IMG_SampleCount(imgOut);
            iChunksEnd   = iOffset + iLength - QOI_PADDING_SIZE;
            iPos         = iOffset + QOI_HEADER_SIZE;
            iRun         = 0;

            /* Both sides start from opaque black, per the specification. */
            iRed   = 0;
            iGreen = 0;
            iBlue  = 0;
            iAlpha = 255;

            for (iSamplePos = 0; iSamplePos < iSampleCount; iSamplePos += iChannels)
            {   /* One pixel per iteration, emitting into the buffer at the end. */
                if (iRun > 0)
                {   /* Still inside a run: repeat the previous pixel, consuming no bytes. */
                    iRun = iRun - 1;
                }
                else
                {   /* Need a new chunk.  Unlike the reference, running out     */
                    /* of bytes here is an ERROR rather than a signal to fill   */
                    /* the rest of the image with the last color seen.          */
                    if (iPos >= iChunksEnd)
                    {   /* Chunk data exhausted before the pixel count was met. */
                        sReason = "QOI: chunk data ran out after " +
                                  (iSamplePos / iChannels).ToString() + " of " +
                                  (iSampleCount / iChannels).ToString() + " pixels";
                        return(false);
                    }

                    /* The tag byte, tested below in the order the format needs. */
                    iByte1 = (int)arrData[iPos];
                    iPos   = iPos + 1;

                    if (iByte1 == QOI_OP_RGB)
                    {   /* Literal color, alpha carried over from the previous pixel. */
                        if ((iPos + 3) > iChunksEnd)
                        {   /* Chunk claims three more bytes than the file holds. */
                            sReason = "QOI: truncated QOI_OP_RGB chunk";
                            return(false);
                        }

                        /* The three channels, and past them. */
                        iRed   = (int)arrData[iPos];
                        iGreen = (int)arrData[iPos + 1];
                        iBlue  = (int)arrData[iPos + 2];
                        iPos   = iPos + 3;
                    }
                    else if (iByte1 == QOI_OP_RGBA)
                    {   /* Literal color and alpha. */
                        if ((iPos + 4) > iChunksEnd)
                        {   /* Chunk claims four more bytes than the file holds. */
                            sReason = "QOI: truncated QOI_OP_RGBA chunk";
                            return(false);
                        }

                        /* The four channels, and past them. */
                        iRed   = (int)arrData[iPos];
                        iGreen = (int)arrData[iPos + 1];
                        iBlue  = (int)arrData[iPos + 2];
                        iAlpha = (int)arrData[iPos + 3];
                        iPos   = iPos + 4;
                    }
                    else if ((iByte1 & QOI_MASK_2) == QOI_OP_INDEX)
                    {   /* A pixel already in the running array; the whole   */
                        /* color including alpha comes from there.           */
                        iRed   = (int)((arrIndex[iByte1] >> 24) & 0xFFu);
                        iGreen = (int)((arrIndex[iByte1] >> 16) & 0xFFu);
                        iBlue  = (int)((arrIndex[iByte1] >>  8) & 0xFFu);
                        iAlpha = (int)(arrIndex[iByte1] & 0xFFu);
                    }
                    else if ((iByte1 & QOI_MASK_2) == QOI_OP_DIFF)
                    {   /* Three two-bit deltas, each biased by 2, alpha      */
                        /* unchanged.  The mask after each add is the 8-bit   */
                        /* wraparound the specification requires.             */
                        iRed   = (iRed   + (((iByte1 >> 4) & 0x03) - 2)) & 0xFF;
                        iGreen = (iGreen + (((iByte1 >> 2) & 0x03) - 2)) & 0xFF;
                        iBlue  = (iBlue  + ((iByte1        & 0x03) - 2)) & 0xFF;
                    }
                    else if ((iByte1 & QOI_MASK_2) == QOI_OP_LUMA)
                    {   /* Green carries the general direction of change in     */
                        /* six bits; red and blue are stored relative to it     */
                        /* in four bits each, which is why they add the green   */
                        /* delta back in.                                       */
                        if (iPos >= iChunksEnd)
                        {   /* The second byte of the chunk is missing. */
                            sReason = "QOI: truncated QOI_OP_LUMA chunk";
                            return(false);
                        }

                        /* The second byte holds the two four-bit deltas. */
                        iByte2 = (int)arrData[iPos];
                        iPos   = iPos + 1;

                        /* Green's six bits, biased by 32. */
                        iGreenDelta = (iByte1 & 0x3F) - 32;

                        /* Red and blue biased by 8, each relative to green;   */
                        /* the masks are the 8-bit wraparound again.           */
                        iRed   = (iRed   + iGreenDelta - 8 + ((iByte2 >> 4) & 0x0F)) & 0xFF;
                        iGreen = (iGreen + iGreenDelta) & 0xFF;
                        iBlue  = (iBlue  + iGreenDelta - 8 + (iByte2 & 0x0F)) & 0xFF;
                    }
                    else
                    {   /* The only tag left is QOI_OP_RUN.  The stored value   */
                        /* is biased by -1, and this pixel is the first of      */
                        /* the run, so the counter holds the REMAINDER.         */
                        iRun = iByte1 & 0x3F;
                    }

                    /* Every decoded pixel enters the running index, exactly   */
                    /* as the encoder does it -- including pixels that came    */
                    /* FROM the index, which is harmless and keeps the two     */
                    /* sides in step.                                          */
                    arrIndex[Qoi_ColorHash(iRed, iGreen, iBlue, iAlpha)] =
                        Qoi_Pack(iRed, iGreen, iBlue, iAlpha);
                }

                /* The pixel, whichever way it was arrived at. */
                imgOut.IMG_arrSamples8[iSamplePos]     = (byte)iRed;
                imgOut.IMG_arrSamples8[iSamplePos + 1] = (byte)iGreen;
                imgOut.IMG_arrSamples8[iSamplePos + 2] = (byte)iBlue;

                if (iChannels == 4)
                {   /* Four-channel image: the alpha goes out as well. */
                    imgOut.IMG_arrSamples8[iSamplePos + 3] = (byte)iAlpha;
                }
            }

            /* Every pixel is written.  Chunk bytes left before the end marker     */
            /* are not looked at, and nor is a run still counting: a last run      */
            /* longer than the pixels it had left is cut at the declared size      */
            /* and the rest of it ignored.  Both are accepted as the reference     */
            /* decoder accepts them, its loop ending at the pixel count too, and   */
            /* neither changes a pixel the file describes.                         */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* QOI_TryEncode:                                                     */
        /*                                                                    */
        /* Encodes an 8-bit buffer into a complete QOI file, handed back as   */
        /* a new array of the file's size.  The allocating form, kept for     */
        /* every existing caller (no code inside the library calls it).       */
        /* QOI_TryEncodeSizes makes the picture's refusals and gives the      */
        /* worst-case size, a buffer of that size is made, QOI_TryEncodeInto, */
        /* the one implementation, writes the file into it, and the file is   */
        /* copied out at its own length.  A caller encoding again and again   */
        /* should call QOI_TryEncodeInto with an array of its own.            */
        /*                                                                    */
        /* REFUSES AN IMAGE AT THE REFERENCE'S PIXEL CEILING -- its height at */
        /* or past QOI_PIXELS_MAX divided by its width, the whole-number      */
        /* division catching a few sizes just under the ceiling too -- as     */
        /* qoi.h's encoder does and as this file's decoder refuses to read    */
        /* one, so it never writes a file that neither decoder would take.    */
        /*                                                                    */
        /* ACCEPTS 1, 2, 3 OR 4 CHANNELS, converting the first two up to RGB  */
        /* and RGBA respectively.  REFUSES 16-BIT.  The line between those    */
        /* two answers is whether the conversion loses anything: widening     */
        /* grayscale to RGB is exact and nobody would want it refused, while  */
        /* narrowing 16-bit samples to 8 throws away half of every value and  */
        /* is a decision the caller must make deliberately rather than have   */
        /* made for them silently.                                            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn    : Source image, 8-bit, 1 to 4 channels.               */
        /*     optIn    : Encoder settings.  null means the defaults.         */
        /*     arrOut   : Receives the complete QOI file; null on failure.    */
        /*     sReason  : Receives "" on success, or why encoding was         */
        /*                refused.                                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when arrOut holds a complete QOI file.         */
        /*--------------------------------------------------------------------*/

        public static bool QOI_TryEncode(IMG_clsBuffer imgIn, QOIOPT_clsEncodeOptions optIn,
                                         out byte[] arrOut, out string sReason)
        {
            byte[] arrBound;
            int    iBound;
            int    iWritten;
            bool   bOverflow;

            /* Fail closed: no file unless the encode below completes. */
            arrOut = null;

            /* The largest the file can be, from a check that makes nothing. */
            if (!QOI_TryEncodeSizes(imgIn, out iBound, out sReason))
            {   /* The picture is refused; the check's reason stands. */
                return(false);
            }

            try
            {   /* A buffer of the bound's size, which always holds the file;   */
                /* sized by the input, so no memory for it is answered false.   */
                arrBound = new byte[iBound];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the output: refused, saying how large. */
                sReason = "QOI encode: no memory for a " + iBound.ToString() + "-byte output";
                return(false);
            }

            /* The one implementation, into that buffer -- the whole of it as   */
            /* the window.                                                      */
            if (!QOI_TryEncodeInto(imgIn, optIn, arrBound, 0, iBound, out iWritten, out bOverflow, out sReason))
            {   /* A refusal -- never an overflow, at the bound -- whose reason   */
                /* stands.                                                        */
                return(false);
            }

            try
            {   /* Exactly the file's bytes, as the caller's own array -- sized   */
                /* by the input too, so no memory for it is answered false.       */
                arrOut = new byte[iWritten];
                Buffer.BlockCopy(arrBound, 0, arrOut, 0, iWritten);
            }
            catch (OutOfMemoryException)
            {   /* No memory for the caller's copy: refused, saying how large. */
                arrOut  = null;
                sReason = "QOI encode: no memory for a " + iWritten.ToString() + "-byte copy";
                return(false);
            }

            /* A complete QOI file: header, chunks, end marker. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* QOI_TryEncodeSizes:                                                */
        /*                                                                    */
        /* Checks a picture the way the encoder does and gives the largest    */
        /* file it can make -- every pixel a literal chunk, plus the header   */
        /* and the end marker -- without encoding or allocating anything, so  */
        /* a caller can size the output for QOI_TryEncodeInto.  The           */
        /* refusals are the encoder's own, in its words: a picture the        */
        /* validator rejects, 16-bit samples, and the reference's pixel       */
        /* ceiling.  One and two channels are widened to an RGB and an RGBA   */
        /* file, and the size counts the file's channels.                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn        : The picture to encode.                          */
        /*     iOutputBytes : Receives the worst-case file size; 0 on         */
        /*                    refusal.                                        */
        /*     sReason      : Receives "" or why the picture is refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the picture can be encoded and the size       */
        /*            stands.                                                 */
        /*--------------------------------------------------------------------*/

        public static bool QOI_TryEncodeSizes(IMG_clsBuffer imgIn, out int iOutputBytes, out string sReason)
        {
            int iFileChannels;

            /* Fail closed: no size is reported by any refusal below. */
            iOutputBytes = 0;
            sReason      = "";

            if (!IMG_clsBuffer.IMG_TryValidate(imgIn, out sReason))
            {   /* Source is malformed; the validator's reason is the right one. */
                return(false);
            }

            if (imgIn.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
            {   /* QOI has no 16-bit form, and narrowing is lossy, so the caller must choose. */
                sReason = "QOI: the format stores only 8-bit samples; convert the 16-bit source first";
                return(false);
            }

            /* The reference's pixel ceiling, tested as the decoder tests it --   */
            /* a division, so the test cannot overflow (the width is at least     */
            /* 1, the validator having passed) -- and as qoi.h's qoi_encode       */
            /* refuses it.  Before any size is worked out, so the product below   */
            /* is known to stay inside an int.                                    */
            if ((uint)imgIn.IMG_iHeight >= ((uint)QOI_PIXELS_MAX / (uint)imgIn.IMG_iWidth))
            {   /* More pixels than the reference's limit allows: neither its reader nor this one would take the file. */
                sReason = "QOI: " + imgIn.IMG_iWidth.ToString() + "x" + imgIn.IMG_iHeight.ToString() +
                          " exceeds the " + QOI_PIXELS_MAX.ToString() + " pixel limit";
                return(false);
            }

            /* The channels the FILE carries: grayscale is widened to RGB, and    */
            /* grayscale with alpha to RGBA, losslessly, as the encoder writes.   */
            if (imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY ||
                imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_RGB)
            {   /* One or three channels: an RGB file. */
                iFileChannels = 3;
            }
            else
            {   /* Two or four: an RGBA file. */
                iFileChannels = 4;
            }

            /* The worst case: one tag byte plus the channels for every pixel,    */
            /* the header and the end marker.  The pixel ceiling keeps it below   */
            /* int.MaxValue -- under 400 000 000 pixels at five bytes, plus 22    */
            /* -- so it is formed in an int and nothing past it is refused.       */
            iOutputBytes = (imgIn.IMG_iWidth * imgIn.IMG_iHeight * (iFileChannels + 1)) +
                           QOI_HEADER_SIZE + QOI_PADDING_SIZE;

            /* The picture can be encoded and the size stands. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* QOI_TryEncodeInto:                                                 */
        /*                                                                    */
        /* QOI_TryEncode's work into the CALLER's output array, so a caller   */
        /* encoding often allocates nothing sized by the picture.  The        */
        /* output's size cannot be known before the encode, so any array is   */
        /* taken: one of QOI_TryEncodeSizes' size always holds the file, and  */
        /* a smaller one holds it when it fits; when it does not, the encode  */
        /* is refused with bOverflow set, so a caller can retry larger.  The  */
        /* file goes into the caller's WINDOW of arrOut -- iOutCapacity bytes */
        /* from iOutOffset -- through a                                       */
        /* writer that never grows (BYTEW_OverWindow), so nothing outside the */
        /* window is touched.  One and two channels are widened a pixel at a  */
        /* time as they are read, so no converted copy is made; the format's  */
        /* 64-entry running index is the one small array made per call.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn        : The picture to encode, 8-bit, 1 to 4 channels.  */
        /*     optIn        : Encoder settings.  null means the defaults.     */
        /*     arrOut       : The output array.  A null throws                */
        /*                    ArgumentNullException.                          */
        /*     iOutOffset   : Where in it the file starts.                    */
        /*     iOutCapacity : How many bytes from there it may use, any       */
        /*                    number; a window outside arrOut is refused.     */
        /*     iOutLength   : Receives the file's length from iOutOffset; 0   */
        /*                    on refusal.                                     */
        /*     bOverflow    : true when the refusal is only that the file did */
        /*                    not fit the window.                             */
        /*     sReason      : Receives "" on success, or why encoding was     */
        /*                    refused.                                        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when a complete QOI file is in the window.  On     */
        /*            false the window's contents are undefined.              */
        /*--------------------------------------------------------------------*/

        public static bool QOI_TryEncodeInto(IMG_clsBuffer imgIn, QOIOPT_clsEncodeOptions optIn,
                                             byte[] arrOut, int iOutOffset, int iOutCapacity,
                                             out int iOutLength, out bool bOverflow, out string sReason)
        {
            QOIOPT_clsEncodeOptions optUse;
            BYTEW_clsWriter         bwOut;
            int                     iBound;

            /* Fail closed: no file and no overflow unless said below. */
            iOutLength = 0;
            bOverflow  = false;

            /* The picture's refusals, in the order and words they always had;   */
            /* the bound is kept for the overflow's message.                     */
            if (!QOI_TryEncodeSizes(imgIn, out iBound, out sReason))
            {   /* The picture is refused; the check's reason stands. */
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
                sReason = "QOI: the output window does not lie inside its buffer";
                return(false);
            }

            if (optIn == null)
            {   /* No options supplied, which is legal and means the defaults. */
                optUse = QOI_DefaultEncodeOptions();
            }
            else
            {   /* Caller supplied settings; use them as given. */
                optUse = optIn;
            }

            if (optUse.QOIOPT_iColorspace != QOI_SRGB_LINEAR_ALPHA &&
                optUse.QOIOPT_iColorspace != QOI_LINEAR)
            {   /* Only two values are defined, and writing a third makes an unreadable header. */
                sReason = "QOI: colorspace " + optUse.QOIOPT_iColorspace.ToString() + " is not 0 or 1";
                return(false);
            }

            /* A writer over the caller's window that never grows. */
            bwOut = BYTEW_clsWriter.BYTEW_OverWindow(arrOut, iOutOffset, iOutCapacity);

            try
            {   /* The whole file through it.  A write past the window's end   */
                /* throws InvalidOperationException before any byte of it is   */
                /* placed, which is the one overflow, caught below.            */
                Qoi_WriteFile(imgIn, optUse.QOIOPT_iColorspace, bwOut);
            }
            catch (InvalidOperationException)
            {   /* The file outgrew the caller's window: refused as an overflow,   */
                /* the window's capacity and the bound named, so a retry knows     */
                /* what always suffices.                                           */
                bOverflow = true;
                sReason   = "QOI encode: the output buffer of " + iOutCapacity.ToString() +
                            " bytes was too small (" + iBound.ToString() + " always suffice)";
                return(false);
            }

            /* The file's length, as written from the window's start. */
            iOutLength = bwOut.BYTEW_Length();

            /* A complete QOI file in the caller's window. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Qoi_WriteFile:                                                     */
        /*                                                                    */
        /* Writes a whole QOI file -- header, chunks, end marker -- for an    */
        /* already checked 8-bit picture into a writer.  QOI_TryEncodeInto's  */
        /* body, apart so that its one catch can surround every write: the    */
        /* writer over a caller's array throws InvalidOperationException at   */
        /* the first write past its end, and that is the overflow.            */
        /*                                                                    */
        /* One and two channels are widened as each pixel is read -- the      */
        /* gray value into all three colors, the second channel as alpha --   */
        /* exactly as a converted copy would hold them, and the file says     */
        /* RGB or RGBA accordingly.                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn       : The picture, 8-bit, 1 to 4 channels, already     */
        /*                   checked by QOI_TryEncodeSizes.                   */
        /*     iColorspace : The header's colorspace byte, already checked.   */
        /*     bwOut       : The writer the file goes into.                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : The file is in the writer; a fixed writer that fills    */
        /*            throws instead.                                         */
        /*--------------------------------------------------------------------*/

        private static void Qoi_WriteFile(IMG_clsBuffer imgIn, int iColorspace, BYTEW_clsWriter bwOut)
        {
            uint[]                  arrIndex;
            uint                    uPixel;
            uint                    uPrevPixel;
            int                     iChannels;
            int                     iSampleCount;
            int                     iSamplePos;
            int                     iSampleEnd;
            int                     iRun;
            int                     iIndexPos;
            int                     iRed;
            int                     iGreen;
            int                     iBlue;
            int                     iAlpha;
            int                     iPrevRed;
            int                     iPrevGreen;
            int                     iPrevBlue;
            int                     iPrevAlpha;
            int                     iDeltaR;
            int                     iDeltaG;
            int                     iDeltaB;
            int                     iLumaR;
            int                     iLumaB;
            int                     iSrcChannels;
            int                     i;

            /* The channels the FILE carries: one and three are an RGB file,   */
            /* two and four an RGBA file, the first two widened as read.       */
            iSrcChannels = imgIn.IMG_iChannels;
            if (iSrcChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY ||
                iSrcChannels == IMG_clsBuffer.IMG_CHANNELS_RGB)
            {   /* One or three channels: an RGB file. */
                iChannels = 3;
            }
            else
            {   /* Two or four: an RGBA file. */
                iChannels = 4;
            }

            /* The walk's bounds, over the SOURCE's samples; iSampleEnd is the   */
            /* last pixel, which a run has to flush at.                          */
            iSampleCount = IMG_clsBuffer.IMG_SampleCount(imgIn);
            iSampleEnd   = iSampleCount - iSrcChannels;

            /* Header. */
            bwOut.BYTEW_WriteU8((int)'q');
            bwOut.BYTEW_WriteU8((int)'o');
            bwOut.BYTEW_WriteU8((int)'i');
            bwOut.BYTEW_WriteU8((int)'f');
            bwOut.BYTEW_WriteU32BE((uint)imgIn.IMG_iWidth);
            bwOut.BYTEW_WriteU32BE((uint)imgIn.IMG_iHeight);
            bwOut.BYTEW_WriteU8(iChannels);
            bwOut.BYTEW_WriteU8(iColorspace);

            /* The zeroed running array, and no run yet. */
            arrIndex = new uint[QOI_INDEX_SIZE];
            iRun     = 0;

            /* Both sides start from opaque black, per the specification. */
            iPrevRed   = 0;
            iPrevGreen = 0;
            iPrevBlue  = 0;
            iPrevAlpha = 255;

            for (iSamplePos = 0; iSamplePos < iSampleCount; iSamplePos += iSrcChannels)
            {   /* One source pixel per iteration. */

                /* Its three color channels: a gray source's one value is all   */
                /* three, as widening to RGB would make them.                   */
                if (iSrcChannels <= IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA)
                {   /* Gray, with or without alpha. */
                    iRed   = (int)imgIn.IMG_arrSamples8[iSamplePos];
                    iGreen = iRed;
                    iBlue  = iRed;
                }
                else
                {   /* Color: the three samples as they are. */
                    iRed   = (int)imgIn.IMG_arrSamples8[iSamplePos];
                    iGreen = (int)imgIn.IMG_arrSamples8[iSamplePos + 1];
                    iBlue  = (int)imgIn.IMG_arrSamples8[iSamplePos + 2];
                }

                if (iSrcChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
                {   /* Four-channel source carries its own alpha. */
                    iAlpha = (int)imgIn.IMG_arrSamples8[iSamplePos + 3];
                }
                else if (iSrcChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA)
                {   /* Gray with alpha: its second sample is the alpha. */
                    iAlpha = (int)imgIn.IMG_arrSamples8[iSamplePos + 1];
                }
                else
                {   /* One- and three-channel sources are fully opaque throughout. */
                    iAlpha = iPrevAlpha;
                }

                /* Both pixels packed, so one compare says whether they match. */
                uPixel     = Qoi_Pack(iRed, iGreen, iBlue, iAlpha);
                uPrevPixel = Qoi_Pack(iPrevRed, iPrevGreen, iPrevBlue, iPrevAlpha);

                if (uPixel == uPrevPixel)
                {   /* Identical to the previous pixel: extend the run rather   */
                    /* than emitting anything yet.                              */
                    iRun = iRun + 1;

                    /* DEVIATION 3 FROM qoi.h (see the file header).  The         */
                    /* reference encoder does NOT index a run's pixel; its        */
                    /* decoder does.  Indexing here keeps the two halves in       */
                    /* step, so a later occurrence of this color can be one       */
                    /* INDEX byte instead of a DIFF, LUMA or RGB chunk.           */
                    /*                                                            */
                    /* Every pixel of a run is by definition the same color,      */
                    /* so this writes the same value to the same slot for the     */
                    /* whole run and adds no encoded bytes.  The decoder writes   */
                    /* the slot for a new RUN chunk once; repeated pixels leave   */
                    /* that state unchanged.  Both directions therefore keep      */
                    /* the same index state even though the write frequency       */
                    /* differs.                                                   */
                    arrIndex[Qoi_ColorHash(iRed, iGreen, iBlue, iAlpha)] = uPixel;

                    if (iRun == QOI_RUN_MAX || iSamplePos == iSampleEnd)
                    {   /* Run is as long as one chunk can express, or the   */
                        /* image just ended -- flush it either way.          */
                        bwOut.BYTEW_WriteU8(QOI_OP_RUN | (iRun - 1));
                        iRun = 0;
                    }
                }
                else
                {   /* The pixel changed, so any run in progress must be   */
                    /* flushed before this pixel's own chunk is written.   */
                    if (iRun > 0)
                    {   /* Close the run first; order matters to the decoder. */
                        bwOut.BYTEW_WriteU8(QOI_OP_RUN | (iRun - 1));
                        iRun = 0;
                    }

                    /* The one slot this color could be in. */
                    iIndexPos = Qoi_ColorHash(iRed, iGreen, iBlue, iAlpha);

                    if (arrIndex[iIndexPos] == uPixel)
                    {   /* This exact color is already in the running array,   */
                        /* so one byte names it.                               */
                        bwOut.BYTEW_WriteU8(QOI_OP_INDEX | iIndexPos);
                    }
                    else
                    {   /* Not in the index: record it there, then choose the   */
                        /* smallest chunk that can express the change.          */
                        arrIndex[iIndexPos] = uPixel;

                        if (iAlpha == iPrevAlpha)
                        {   /* Alpha unchanged, so a delta form is available. */

                            /* The casts through sbyte are the whole subtlety   */
                            /* of this encoder.  The reference computes these   */
                            /* in signed char, so a channel wrapping from 255   */
                            /* to 0 is a delta of +1, not -255 -- and the       */
                            /* decoder's own wraparound reverses it exactly.    */
                            /* Computed as plain ints, every wrapping pixel     */
                            /* would fall through to a literal chunk: still     */
                            /* correct output, but larger.                      */
                            iDeltaR = (int)(sbyte)(iRed   - iPrevRed);
                            iDeltaG = (int)(sbyte)(iGreen - iPrevGreen);
                            iDeltaB = (int)(sbyte)(iBlue  - iPrevBlue);

                            /* Red and blue relative to green, for the LUMA form. */
                            iLumaR = (int)(sbyte)(iDeltaR - iDeltaG);
                            iLumaB = (int)(sbyte)(iDeltaB - iDeltaG);

                            if (iDeltaR > -3 && iDeltaR < 2 &&
                                iDeltaG > -3 && iDeltaG < 2 &&
                                iDeltaB > -3 && iDeltaB < 2)
                            {   /* All three deltas fit in two bits with a bias of 2. */
                                bwOut.BYTEW_WriteU8(QOI_OP_DIFF |
                                                    ((iDeltaR + 2) << 4) |
                                                    ((iDeltaG + 2) << 2) |
                                                     (iDeltaB + 2));
                            }
                            else if (iLumaR >  -9 && iLumaR <  8 &&
                                     iDeltaG > -33 && iDeltaG < 32 &&
                                     iLumaB >  -9 && iLumaB <  8)
                            {   /* Green fits in six bits and the other two      */
                                /* fit in four each once expressed relative to   */
                                /* it.                                           */
                                bwOut.BYTEW_WriteU8(QOI_OP_LUMA | (iDeltaG + 32));
                                bwOut.BYTEW_WriteU8(((iLumaR + 8) << 4) | (iLumaB + 8));
                            }
                            else
                            {   /* Too large a change for any delta form; emit the color literally. */
                                bwOut.BYTEW_WriteU8(QOI_OP_RGB);
                                bwOut.BYTEW_WriteU8(iRed);
                                bwOut.BYTEW_WriteU8(iGreen);
                                bwOut.BYTEW_WriteU8(iBlue);
                            }
                        }
                        else
                        {   /* Alpha changed, and no delta form carries alpha,   */
                            /* so the whole pixel goes out literally.            */
                            bwOut.BYTEW_WriteU8(QOI_OP_RGBA);
                            bwOut.BYTEW_WriteU8(iRed);
                            bwOut.BYTEW_WriteU8(iGreen);
                            bwOut.BYTEW_WriteU8(iBlue);
                            bwOut.BYTEW_WriteU8(iAlpha);
                        }
                    }
                }

                /* This pixel is the next one's previous, on every path above. */
                iPrevRed   = iRed;
                iPrevGreen = iGreen;
                iPrevBlue  = iBlue;
                iPrevAlpha = iAlpha;
            }

            for (i = 0; i < QOI_PADDING_SIZE; i++)
            {   /* One byte of the mandatory end marker per iteration. */
                bwOut.BYTEW_WriteU8((int)QOI_arrPadding[i]);
            }
        }

        /*--------------------------------------------------------------------*/
        /* Qoi_ColorHash:                                                     */
        /*                                                                    */
        /* The specification's index hash: r*3 + g*5 + b*7 + a*11, modulo 64. */
        /*                                                                    */
        /* Encoder and decoder MUST agree on this exactly, so it lives in one */
        /* function that both call rather than being written out twice.  Two  */
        /* copies that drifted apart by one multiplier would make a codec     */
        /* that misreads its own output.  The one shared copy guards against  */
        /* that, not against drifting from the specification: wrong for both  */
        /* sides at once, it would still read its own output and nothing      */
        /* else could -- the worst failure mode for a file format, which is   */
        /* why the multipliers are the specification's constants above.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iRed    : Red channel, 0..255.                                 */
        /*     iGreen  : Green channel, 0..255.                               */
        /*     iBlue   : Blue channel, 0..255.                                */
        /*     iAlpha  : Alpha channel, 0..255.                               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : Index into the 64-entry running array.               */
        /*--------------------------------------------------------------------*/

        private static int Qoi_ColorHash(int iRed, int iGreen, int iBlue, int iAlpha)
        {
            /* The modulo is a mask because the array size is a power of two,   */
            /* which is exactly how the reference writes it too.                */
            return(((iRed * QOI_HASH_R) + (iGreen * QOI_HASH_G) +
                    (iBlue * QOI_HASH_B) + (iAlpha * QOI_HASH_A)) & (QOI_INDEX_SIZE - 1));
        }

        /*--------------------------------------------------------------------*/
        /* Qoi_Pack:                                                          */
        /*                                                                    */
        /* Packs four channels into one uint so two pixels can be compared in */
        /* a single operation, and so the running index can be a flat uint    */
        /* array.                                                             */
        /*                                                                    */
        /* This mirrors the union in the reference, whose whole purpose is    */
        /* the same single-comparison trick.  The packing order is arbitrary  */
        /* as long as it is consistent, but note one property that is NOT     */
        /* arbitrary: a freshly zeroed index array reads as the color         */
        /* {0, 0, 0, 0}, so a genuinely transparent-black pixel can match an  */
        /* empty slot.  That is the reference's behaviour, and it is harmless */
        /* -- a decoder's own zeroed index answers with that very color.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iRed    : Red channel, 0..255.                                 */
        /*     iGreen  : Green channel, 0..255.                               */
        /*     iBlue   : Blue channel, 0..255.                                */
        /*     iAlpha  : Alpha channel, 0..255.                               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     uint    : The four channels packed as r, g, b, a from the top. */
        /*--------------------------------------------------------------------*/

        private static uint Qoi_Pack(int iRed, int iGreen, int iBlue, int iAlpha)
        {
            /* Red in the top byte, alpha in the bottom, matching the   */
            /* unpacking in the QOI_OP_INDEX branch of the decoder.     */
            return(((uint)iRed << 24) | ((uint)iGreen << 16) |
                   ((uint)iBlue << 8) | (uint)iAlpha);
        }
    }
}
