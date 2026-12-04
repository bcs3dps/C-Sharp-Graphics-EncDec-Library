/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* ImageBuffer.cs -- the decoded-image carrier every codec produces  (IMG_)   */
/*----------------------------------------------------------------------------*/
/* This is the single type the whole library is built around: every decoder   */
/* returns one, every encoder consumes one, and the resampler maps one to     */
/* another.  Its shape is part of the library's public contract and is not to */
/* be changed casually: it appears in every codec's inner loop, so a change   */
/* here is a change everywhere.                                               */
/*                                                                            */
/* SAMPLE LAYOUT -- interleaved, row-major, top row first, no row padding.    */
/* The stride is IMG_iWidth * IMG_iChannels SAMPLES (not bytes), and the      */
/* sample for pixel (x, y) channel c sits at:                                 */
/*                                                                            */
/*     ((y * IMG_iWidth) + x) * IMG_iChannels + c                             */
/*                                                                            */
/* That is stb_image's own layout, and matching it is deliberate: most of     */
/* this library's codecs are transcodings of stb (QOI's is of phoboslab's     */
/* qoi.h, the GIF encoder's quantiser of gif-h, and PNG names a source per    */
/* path), and a transcoded function that has to re-index as it goes cannot be */
/* diffed against its source when it misbehaves.                              */
/*                                                                            */
/* TWO SAMPLE ARRAYS, EXACTLY ONE LIVE.  PNG's full specification carries     */
/* 16-bit samples; the other four codecs return 8-bit.  Rather than widen     */
/* every image to ushort (which would double memory and halve cache density   */
/* in the exact inner loops that matter) or pack 16-bit into byte pairs       */
/* (which taxes                                                               */
/* every read with a shift-pair and gets unpacked at the point of use         */
/* anyway), the buffer carries one array of each type and IMG_iBitsPerSample  */
/* says which is live.  The other is null.  This was chosen deliberately over */
/* a single widened array and over a generic, for the reasons above.          */
/*                                                                            */
/* The dead array is a plain reference null, tested with == null.             */
/*                                                                            */
/* WHAT IS DELIBERATELY ABSENT: palette, gamma, ICC profile, EXIF, DPI.  A    */
/* decoder resolves a palette to real samples before returning, so a buffer   */
/* is always true color or true grayscale and a consumer never has to know    */
/* what the file happened to be.  Metadata, if it is ever wanted, is a purely */
/* additive change -- adding a field here breaks nobody, whereas changing the */
/* sample layout breaks everyone.                                             */
/*                                                                            */
/* PORTABILITY: nothing in this file is Windows-specific, and nothing in this */
/* library may be.  No System.Drawing, no P/Invoke, no registry, no platform  */
/* string handling.                                                           */
/*----------------------------------------------------------------------------*/

/* The framework: ArgumentNullException, thrown here only for a caller's   */
/* own bug (a null buffer or destination), and OutOfMemoryException,       */
/* caught where the sample array is allocated.                             */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* IMG_clsBuffer:                                                         */
    /* A decoded raster image, plus the static helpers that create and check  */
    /* one.  Sealed because the "exactly one sample array is live" invariant  */
    /* is enforced by the helpers below, and a subclass could quietly break   */
    /* it: the encoders run IMG_TryValidate on a buffer they are handed, but  */
    /* nothing re-checks it between those checks.                             */
    /*------------------------------------------------------------------------*/

    public sealed class IMG_clsBuffer
    {
        /*--------------------------------------------------------------------*/
        /* Channel counts.  These are the only four legal values, and they    */
        /* double as the count itself, so arithmetic can use the field        */
        /* directly rather than switching on an enum.                         */
        /*--------------------------------------------------------------------*/

        public const int IMG_CHANNELS_GRAY       = 1;    // one sample: luminance
        public const int IMG_CHANNELS_GRAY_ALPHA = 2;    // luminance, then alpha
        public const int IMG_CHANNELS_RGB        = 3;    // red, green, blue in that order
        public const int IMG_CHANNELS_RGBA       = 4;    // red, green, blue, then alpha

        /*--------------------------------------------------------------------*/
        /* Sample depths.  Eight or sixteen bits, nothing else.  Sub-byte     */
        /* depths (PNG's 1, 2 and 4) are expanded to 8 by the decoder, so     */
        /* they never reach this type.                                        */
        /*--------------------------------------------------------------------*/

        public const int IMG_BITS_8  = 8;                // samples live in IMG_arrSamples8
        public const int IMG_BITS_16 = 16;               // samples live in IMG_arrSamples16

        /*--------------------------------------------------------------------*/
        /* Sanity ceiling on a single dimension.  Matches stb_image's own     */
        /* limit of 1 << 24.  Its purpose is not to be a real-world cap but   */
        /* to make a corrupt header fail immediately instead of asking the    */
        /* allocator for an absurd block -- a decoder meets malformed bytes   */
        /* as a matter of course (a truncated file, a slicer's bad output),   */
        /* and a bogus width is the cheapest corruption there is.             */
        /*--------------------------------------------------------------------*/

        public const int IMG_MAX_DIMENSION = 1 << 24;    // 16777216 pixels per side

        /*--------------------------------------------------------------------*/
        /* The image itself.  Plain public fields, no properties: this is a   */
        /* data carrier, read and written as plain fields.                    */
        /* Every name carries the IMG_ group prefix and a Hungarian type tag, */
        /* so a grep for any one of them returns exactly this definition and  */
        /* its real uses.                                                     */
        /*--------------------------------------------------------------------*/

        public int      IMG_iWidth;                      // pixels across; always >= 1 on a valid buffer
        public int      IMG_iHeight;                     // pixel rows; always >= 1 on a valid buffer
        public int      IMG_iChannels;                   // one of the IMG_CHANNELS_* values above
        public int      IMG_iBitsPerSample;              // IMG_BITS_8 or IMG_BITS_16; nothing else
        public byte[]   IMG_arrSamples8;                 // live when 8-bit, else null; at least IMG_SampleCount long
        public ushort[] IMG_arrSamples16;                // live when 16-bit, else null; at least IMG_SampleCount long

        /*--------------------------------------------------------------------*/
        /* IMG_TryAllocate:                                                   */
        /*                                                                    */
        /* Creates a zero-filled buffer of the requested geometry, validating */
        /* every argument before allocating anything, so a decoder routed     */
        /* through here cannot get the invariant wrong.  GifCodec.cs is the   */
        /* one that builds its own, from samples it already holds, and runs   */
        /* IMG_TryValidate on the result.                                     */
        /*                                                                    */
        /* A geometry that fits an int but not the machine is refused too:    */
        /* the SAMPLE ARRAY's out-of-memory failure -- the one allocation a   */
        /* header sizes -- answers false with its reason, so a corrupt header */
        /* can never throw out of a decoder.  The carrier made before it is a */
        /* few fixed fields, and its out-of-memory, like any small object's   */
        /* in this program, is the runtime's own and is not caught here.      */
        /*                                                                    */
        /* The sample count is computed in LONG arithmetic and checked before */
        /* it is narrowed to int.  A 30000 x 30000 RGBA image is 3.6 billion  */
        /* samples, which overflows a signed int: computed in int it wraps to */
        /* -694 967 296, which an allocation would refuse with an exception,  */
        /* and other products wrap to a small positive number -- 65537 x      */
        /* 65536 gray gives 65536 -- allocating a tiny array that every       */
        /* subsequent write runs off the end of.  A corrupt header can ask    */
        /* for exactly that, so the check is the guard against malformed data */
        /* corrupting the picture, not a tidiness measure.                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iWidth          : Requested width in pixels.  Must be at least */
        /*                       1 and at most IMG_MAX_DIMENSION.             */
        /*     iHeight         : Requested height in pixels.  Same bounds.    */
        /*     iChannels       : One of the IMG_CHANNELS_* constants.         */
        /*     iBitsPerSample  : IMG_BITS_8 or IMG_BITS_16.                   */
        /*     imgOut          : Receives the new buffer on success, or null  */
        /*                       on any failure.                              */
        /*     sReason         : Receives "" on success, or a short human-    */
        /*                       readable cause on failure.  For a log line   */
        /*                       or a diagnostic report, never for the        */
        /*                       caller to parse.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool            : true when imgOut holds a usable buffer;      */
        /*                       false when the geometry was rejected or its  */
        /*                       samples could not be allocated, in which     */
        /*                       case nothing is handed back.                 */
        /*--------------------------------------------------------------------*/

        public static bool IMG_TryAllocate(int iWidth, int iHeight, int iChannels,
                                           int iBitsPerSample,
                                           out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer imgNew;
            long          lSampleCount;

            /* Fail closed: the out parameters are set before any test runs,   */
            /* so no path can leave a caller reading an uninitialised value.   */
            imgOut  = null;
            sReason = "";

            if (iWidth < 1 || iWidth > IMG_MAX_DIMENSION)
            {   /* Width is zero, negative, or absurd -- almost always a corrupt header field. */
                sReason = "image width " + iWidth.ToString() + " is out of range 1.." + IMG_MAX_DIMENSION.ToString();
                return(false);
            }

            if (iHeight < 1 || iHeight > IMG_MAX_DIMENSION)
            {   /* Same test on the other axis, reported separately so the message names the culprit. */
                sReason = "image height " + iHeight.ToString() + " is out of range 1.." + IMG_MAX_DIMENSION.ToString();
                return(false);
            }

            if (iChannels < IMG_CHANNELS_GRAY || iChannels > IMG_CHANNELS_RGBA)
            {   /* Channel counts outside 1..4 have no meaning in this library's buffer layout. */
                sReason = "channel count " + iChannels.ToString() + " is not 1, 2, 3 or 4";
                return(false);
            }

            if (iBitsPerSample != IMG_BITS_8 && iBitsPerSample != IMG_BITS_16)
            {   /* Sub-byte depths are expanded by the decoder and must never arrive here. */
                sReason = "bits per sample " + iBitsPerSample.ToString() + " is not 8 or 16";
                return(false);
            }

            /* Long arithmetic deliberately: see the overflow note in the header. */
            lSampleCount = (long)iWidth * (long)iHeight * (long)iChannels;

            if (lSampleCount > (long)int.MaxValue)
            {   /* The geometry is individually legal but the product does not fit an array index. */
                sReason = "image needs " + lSampleCount.ToString() + " samples, which exceeds the maximum array length";
                return(false);
            }

            /* Geometry accepted.  Build the carrier, then allocate exactly   */
            /* one of the two sample arrays and leave the other null.         */
            imgNew                    = new IMG_clsBuffer();
            imgNew.IMG_iWidth         = iWidth;
            imgNew.IMG_iHeight        = iHeight;
            imgNew.IMG_iChannels      = iChannels;
            imgNew.IMG_iBitsPerSample = iBitsPerSample;

            try
            {   /* The allocation itself can fail on a geometry that fits an    */
                /* array index but not the machine -- a corrupt header asking   */
                /* for gigabytes -- and that is an answer of false like any     */
                /* other refusal, never an exception out of a decoder whose     */
                /* contract is not to throw on bad data.                        */
                if (iBitsPerSample == IMG_BITS_8)
                {   /* Eight-bit image: the byte array is live and the ushort array stays null. */
                    imgNew.IMG_arrSamples8  = new byte[(int)lSampleCount];
                    imgNew.IMG_arrSamples16 = null;
                }
                else
                {   /* Sixteen-bit image: the ushort array is live and the byte array stays null. */
                    imgNew.IMG_arrSamples8  = null;
                    imgNew.IMG_arrSamples16 = new ushort[(int)lSampleCount];
                }
            }
            catch (OutOfMemoryException)
            {   /* Not enough memory for it: refused, nothing kept. */
                sReason = "image needs " + lSampleCount.ToString() + " samples, more memory than is available";
                return(false);
            }

            /* Handed over only now that nothing above can still refuse it. */
            imgOut = imgNew;

            /* Success: imgOut holds a zero-filled buffer of the exact         */
            /* geometry asked for, with the array invariant already correct.   */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* IMG_TryValidate:                                                   */
        /*                                                                    */
        /* Checks that a buffer handed in from OUTSIDE this library is        */
        /* internally consistent, before an encoder starts indexing into it.  */
        /* IMG_TryAllocate cannot be the only guard, because a caller may     */
        /* legitimately build a buffer by hand or mutate one it was given,    */
        /* and an encoder reading a buffer whose array is shorter than its    */
        /* own width and height need will walk off the end.  A longer array   */
        /* is accepted, since every walk counts the geometry                  */
        /* (IMG_SampleCount).                                                 */
        /*                                                                    */
        /* It is cheap -- a handful of integer compares, no traversal of the  */
        /* samples -- and BmpCodec.cs, GifCodec.cs and JpegCodec.cs among     */
        /* others run it before they index a buffer they were handed.         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn    : The buffer to check.  A null reference is a caller  */
        /*                bug and is reported as such rather than throwing,   */
        /*                because an encoder's job is to answer with a reason */
        /*                rather than to raise.                               */
        /*     sReason  : Receives "" when the buffer is sound, or a short    */
        /*                description of the first inconsistency found.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when every field agrees with every other and   */
        /*                the live sample array holds at least the samples    */
        /*                the geometry needs; false otherwise.                */
        /*--------------------------------------------------------------------*/

        public static bool IMG_TryValidate(IMG_clsBuffer imgIn, out string sReason)
        {
            long lExpectedSamples;

            /* Clear until a test below finds the first inconsistency. */
            sReason = "";

            if (imgIn == null)
            {   /* No buffer at all -- report rather than throw, so an encoder can answer normally. */
                sReason = "image buffer is null";
                return(false);
            }

            if (imgIn.IMG_iWidth < 1 || imgIn.IMG_iWidth > IMG_MAX_DIMENSION)
            {   /* Width field is unusable, so nothing derived from it can be trusted either. */
                sReason = "image width " + imgIn.IMG_iWidth.ToString() + " is out of range 1.." + IMG_MAX_DIMENSION.ToString();
                return(false);
            }

            if (imgIn.IMG_iHeight < 1 || imgIn.IMG_iHeight > IMG_MAX_DIMENSION)
            {   /* Height field is unusable for the same reason. */
                sReason = "image height " + imgIn.IMG_iHeight.ToString() + " is out of range 1.." + IMG_MAX_DIMENSION.ToString();
                return(false);
            }

            if (imgIn.IMG_iChannels < IMG_CHANNELS_GRAY || imgIn.IMG_iChannels > IMG_CHANNELS_RGBA)
            {   /* Channel count outside 1..4 makes the index arithmetic meaningless. */
                sReason = "channel count " + imgIn.IMG_iChannels.ToString() + " is not 1, 2, 3 or 4";
                return(false);
            }

            /* How many samples the geometry says the live array must hold. */
            lExpectedSamples = (long)imgIn.IMG_iWidth * (long)imgIn.IMG_iHeight * (long)imgIn.IMG_iChannels;

            if (imgIn.IMG_iBitsPerSample == IMG_BITS_8)
            {   /* Eight-bit: the byte array must be present, the ushort array absent, and long enough. */
                if (imgIn.IMG_arrSamples8 == null)
                {   /* Depth says 8-bit but the 8-bit array was never allocated. */
                    sReason = "buffer is 8-bit but IMG_arrSamples8 is null";
                    return(false);
                }

                if (imgIn.IMG_arrSamples16 != null)
                {   /* Both arrays live: the invariant is broken and it is ambiguous which one is real. */
                    sReason = "buffer is 8-bit but IMG_arrSamples16 is also populated";
                    return(false);
                }

                if ((long)imgIn.IMG_arrSamples8.Length < lExpectedSamples)
                {   /* Shorter than the geometry needs: a walk would run      */
                    /* off the end.  A LONGER array is accepted -- a caller   */
                    /* may reuse one large buffer for pictures of several     */
                    /* sizes -- and every walk counts the geometry's          */
                    /* samples, never the array's length (IMG_SampleCount).   */
                    sReason = "8-bit sample array holds " + imgIn.IMG_arrSamples8.Length.ToString() +
                              " samples but the geometry needs " + lExpectedSamples.ToString();
                    return(false);
                }
            }
            else if (imgIn.IMG_iBitsPerSample == IMG_BITS_16)
            {   /* Sixteen-bit: the mirror image of the checks above. */
                if (imgIn.IMG_arrSamples16 == null)
                {   /* Depth says 16-bit but the 16-bit array was never allocated. */
                    sReason = "buffer is 16-bit but IMG_arrSamples16 is null";
                    return(false);
                }

                if (imgIn.IMG_arrSamples8 != null)
                {   /* Both arrays live again, from the other direction. */
                    sReason = "buffer is 16-bit but IMG_arrSamples8 is also populated";
                    return(false);
                }

                if ((long)imgIn.IMG_arrSamples16.Length < lExpectedSamples)
                {   /* Shorter than the geometry needs on the 16-bit   */
                    /* path; a longer array is accepted, as on the     */
                    /* 8-bit path above.                               */
                    sReason = "16-bit sample array holds " + imgIn.IMG_arrSamples16.Length.ToString() +
                              " samples but the geometry needs " + lExpectedSamples.ToString();
                    return(false);
                }
            }
            else
            {   /* Depth is neither 8 nor 16, so neither array can be interpreted at all. */
                sReason = "bits per sample " + imgIn.IMG_iBitsPerSample.ToString() + " is not 8 or 16";
                return(false);
            }

            /* Every field agrees with every other and the live array holds at   */
            /* least the samples the geometry demands: safe to index into, up    */
            /* to IMG_SampleCount.                                               */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* IMG_SampleCount:                                                   */
        /*                                                                    */
        /* Returns the total number of samples in a buffer -- width times     */
        /* height times channels.  It is NOT necessarily the length of the    */
        /* live sample array: a caller may supply a longer, reused array, so  */
        /* every walk over a picture's samples counts this, never the         */
        /* array's length (PNG's sub-byte check, QOI's decode and encode      */
        /* walks and BMP's alpha fill call it for that).  It names the        */
        /* channel factor, the single easiest mistake to make in this         */
        /* layout, and it assumes the                                         */
        /* buffer has already passed IMG_TryValidate rather than checking     */
        /* again.                                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn  : A buffer that has already been validated.  A null     */
        /*              throws ArgumentNullException.                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int    : Total sample count.  Guaranteed to fit an int because */
        /*              IMG_TryAllocate and IMG_TryValidate both reject any   */
        /*              geometry whose product does not.                      */
        /*--------------------------------------------------------------------*/

        public static int IMG_SampleCount(IMG_clsBuffer imgIn)
        {
            if (imgIn == null)
            {   /* A null here is a caller bug, not image data, so it throws. */
                throw new ArgumentNullException("imgIn");
            }

            /* Safe to multiply in int: the allocation and validation paths   */
            /* have both already refused anything that would overflow.        */
            return(imgIn.IMG_iWidth * imgIn.IMG_iHeight * imgIn.IMG_iChannels);
        }

        /*--------------------------------------------------------------------*/
        /* IMG_RowStride:                                                     */
        /*                                                                    */
        /* Returns the number of SAMPLES from the start of one pixel row to   */
        /* the start of the next.  Samples, not bytes: on a 16-bit buffer the */
        /* byte stride is twice this.                                         */
        /*                                                                    */
        /* Public surface, kept for callers outside the library.  There is no */
        /* row padding in this layout, so it is simply width times channels,  */
        /* which the codecs inside the library work out for themselves.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn  : A buffer that has already been validated.  A null     */
        /*              throws ArgumentNullException.                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int    : Samples per row.                                      */
        /*--------------------------------------------------------------------*/

        public static int IMG_RowStride(IMG_clsBuffer imgIn)
        {
            if (imgIn == null)
            {   /* Caller bug, same reasoning as IMG_SampleCount. */
                throw new ArgumentNullException("imgIn");
            }

            /* No inter-row padding exists in this layout, so the stride is   */
            /* exactly the width in samples.                                  */
            return(imgIn.IMG_iWidth * imgIn.IMG_iChannels);
        }

        /*--------------------------------------------------------------------*/
        /* IMG_SampleIndex:                                                   */
        /*                                                                    */
        /* Maps a pixel coordinate and channel to an index into the live      */
        /* sample array, by the formula in the file header.                   */
        /*                                                                    */
        /* Public surface, for a caller's own indexing and tests; the codecs  */
        /* index the arrays with their own arithmetic, so a change of layout  */
        /* has to reach them too.                                             */
        /*                                                                    */
        /* Bounds are NOT checked: a caller that is not certain of them must  */
        /* check before calling, not after.                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn     : A validated buffer.  No null test is made, so a    */
        /*                 null throws NullReferenceException at the read.    */
        /*     iX        : Pixel column, 0 to IMG_iWidth - 1.                 */
        /*     iY        : Pixel row, 0 to IMG_iHeight - 1.                   */
        /*     iChannel  : Channel within the pixel, 0 to IMG_iChannels - 1.  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int       : Index into IMG_arrSamples8 or IMG_arrSamples16,    */
        /*                 whichever the buffer's depth makes live.           */
        /*--------------------------------------------------------------------*/

        public static int IMG_SampleIndex(IMG_clsBuffer imgIn, int iX, int iY, int iChannel)
        {
            /* Row-major, interleaved, no padding -- the one formula this   */
            /* whole library indexes by.                                    */
            return((((iY * imgIn.IMG_iWidth) + iX) * imgIn.IMG_iChannels) + iChannel);
        }

        /*--------------------------------------------------------------------*/
        /* Luminance weights, from stb_image.h v2.30 (nothings/stb, commit    */
        /* 2c980bb5), its stbi__compute_y.  These are the integer form of the */
        /* ITU-R BT.601 luma coefficients, and they sum to exactly 256 so the */
        /* division is a shift of 8 and the result cannot exceed the input    */
        /* range.  The SAME weights and the SAME shift serve both 8-bit and   */
        /* 16-bit samples, which looks wrong at a glance and is correct: the  */
        /* weights are a weighted MEAN, so the output range matches the input */
        /* range whatever that range is.                                      */
        /*                                                                    */
        /* Green dominates because human vision is most sensitive to it.  Do  */
        /* not "improve" these to the BT.709 coefficients -- matching stb     */
        /* exactly is what lets a converted image be compared against stb's   */
        /* own output when a codec is suspected of being wrong.               */
        /*--------------------------------------------------------------------*/

        private const int IMG_LUMA_WEIGHT_R = 77;        // 0.299 * 256, rounded
        private const int IMG_LUMA_WEIGHT_G = 150;       // 0.587 * 256, rounded
        private const int IMG_LUMA_WEIGHT_B = 29;        // 0.114 * 256, rounded
        private const int IMG_LUMA_SHIFT    = 8;         // log2(77 + 150 + 29) == log2(256)

        /*--------------------------------------------------------------------*/
        /* Fully opaque alpha, per depth.  Two constants rather than one      */
        /* computed value, because writing 255 into a 16-bit alpha channel    */
        /* produces an image that is very nearly transparent rather than very */
        /* nearly opaque -- a mistake that looks like a decoder bug and is    */
        /* not.                                                               */
        /*                                                                    */
        /* PUBLIC, because the question "what value means opaque at this      */
        /* sample width?" belongs to the type that owns the sample width, and */
        /* PngCodec.cs and GifCodec.cs both need the answer.  The alternative */
        /* is a private copy per codec, which is how one of them eventually   */
        /* gets 255 where it needed 65535.                                    */
        /*--------------------------------------------------------------------*/

        public const int IMG_OPAQUE_8  = 255;            // 0xFF
        public const int IMG_OPAQUE_16 = 65535;          // 0xFFFF

        /*---------------------------------------------------------------------*/
        /* IMG_TryConvertChannels:                                             */
        /*                                                                     */
        /* Produces a NEW buffer holding the same image with a different       */
        /* channel count -- grayscale to RGB, RGBA to RGB, and every other     */
        /* combination of 1, 2, 3 and 4.  The sample depth is unchanged.       */
        /*                                                                     */
        /* Transcoded from stb_image.h v2.30 (nothings/stb, commit 2c980bb5),  */
        /* its stbi__convert_format and stbi__convert_format16 combination     */
        /* tables.  The twelve cases below are stb's twelve, tested by source  */
        /* channel count where stb lists 3 to 4 before 3 to 1 and 4 to 3       */
        /* last.  stb is dual-licensed MIT or public domain, either of which   */
        /* permits its use under this file's MIT OR GPL-2.0-or-later.          */
        /*                                                                     */
        /* WHY EVERY CODEC NEEDS THIS.  A decoder produces whatever the file   */
        /* contained -- PNG alone can hand back any of the four -- while a     */
        /* consumer usually wants one specific shape.  Without a shared        */
        /* conversion, each codec would grow its own, and they would disagree  */
        /* about the luma weights.                                             */
        /*                                                                     */
        /* ALPHA IS SYNTHESISED AS FULLY OPAQUE when adding a channel that     */
        /* the source did not have, which is the only defensible answer: an    */
        /* image without an alpha channel is an image where every pixel is     */
        /* opaque.                                                             */
        /*                                                                     */
        /* ALPHA IS DISCARDED, NOT BLENDED AGAINST ANYTHING, when dropping it; */
        /* and color becomes luminance when dropping to grayscale.  Neither    */
        /* is reversible, which is why this returns a new buffer rather than   */
        /* converting in place -- a caller that still needs the original has   */
        /* it.                                                                 */
        /*                                                                     */
        /* Converting to the SAME channel count is legal and returns a copy.   */
        /* A copy rather than the same reference, so a caller can always       */
        /* treat the result as its own to modify without having to know        */
        /* whether a conversion actually happened.                             */
        /*                                                                     */
        /* THE ALLOCATING FORM, kept for every existing caller:                */
        /* IMG_TryConvertChannelsSizes makes every refusal, IMG_TryAllocate    */
        /* makes the destination, and IMG_TryConvertChannelsInto, the one      */
        /* implementation, converts into it.                                   */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn         : Source buffer.  Must be valid per               */
        /*                     IMG_TryValidate; not modified.                  */
        /*     iNewChannels  : Desired channel count, one of the               */
        /*                     IMG_CHANNELS_* values.                          */
        /*     imgOut        : Receives the converted buffer; null on          */
        /*                     failure.                                        */
        /*     sReason       : Receives "" on success, or the cause.           */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool          : true when imgOut holds the converted image;     */
        /*                     false when the source is malformed, the target  */
        /*                     count invalid, or the new buffer could not be   */
        /*                     allocated (too many samples, or no memory).     */
        /*---------------------------------------------------------------------*/

        public static bool IMG_TryConvertChannels(IMG_clsBuffer imgIn, int iNewChannels,
                                                  out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer imgNew;
            int           iSamples;

            /* Fail closed, as IMG_TryAllocate does. */
            imgOut = null;

            /* Every refusal the conversion makes, in the order and words it     */
            /* always made them, before anything is allocated.  The count it     */
            /* reports is the allocator's own product, so it is not used here.   */
            if (!IMG_TryConvertChannelsSizes(imgIn, iNewChannels, out iSamples, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            if (!IMG_TryAllocate(imgIn.IMG_iWidth, imgIn.IMG_iHeight, iNewChannels,
                                 imgIn.IMG_iBitsPerSample, out imgNew, out sReason))
            {   /* The destination was refused -- no memory for it, the size   */
                /* having been proved by Sizes; the allocator says why.        */
                return(false);
            }

            /* The one implementation, into the new picture.  A fresh picture   */
            /* of the source's size and depth passes every check it makes, so   */
            /* this refusal is a guard; its reason is kept if it ever fires.    */
            if (!IMG_TryConvertChannelsInto(imgIn, imgNew, out sReason))
            {   /* Refused: nothing is handed over. */
                return(false);
            }

            /* Handed over only once every pixel is converted. */
            imgOut = imgNew;

            /* A new buffer of the requested shape, holding the same image. */
            return(true);
        }

        /*----------------------------------------------------------------------*/
        /* IMG_TryConvertChannelsSizes:                                         */
        /*                                                                      */
        /* Every refusal IMG_TryConvertChannels makes, without converting or    */
        /* allocating anything, and how many samples the converted picture      */
        /* holds: what a caller of IMG_TryConvertChannelsInto allocates for     */
        /* the destination's live array.  The refusals are the allocating       */
        /* form's own, in its order and its words: a source IMG_TryValidate     */
        /* rejects, a target count outside 1 to 4, and a product of width,      */
        /* height and the target count past the largest array, worded as        */
        /* IMG_TryAllocate words it.                                            */
        /*                                                                      */
        /* Arguments:                                                           */
        /*     imgIn        : Source buffer; must be valid per IMG_TryValidate. */
        /*     iNewChannels : Desired channel count, one of the IMG_CHANNELS_*  */
        /*                    values.                                           */
        /*     iSamples     : Receives width x height x iNewChannels; 0 on      */
        /*                    refusal.                                          */
        /*     sReason      : Receives "" or why the conversion would be        */
        /*                    refused.                                          */
        /*                                                                      */
        /* Returns:                                                             */
        /*     bool : true when the conversion is possible and the count was    */
        /*            given.                                                    */
        /*----------------------------------------------------------------------*/

        public static bool IMG_TryConvertChannelsSizes(IMG_clsBuffer imgIn, int iNewChannels,
                                                       out int iSamples, out string sReason)
        {
            long lSamples;

            /* Fail closed: no count unless every check below passes. */
            iSamples = 0;
            sReason  = "";

            if (!IMG_TryValidate(imgIn, out sReason))
            {   /* Source is malformed; pass the validator's own reason up unchanged. */
                return(false);
            }

            if (iNewChannels < IMG_CHANNELS_GRAY || iNewChannels > IMG_CHANNELS_RGBA)
            {   /* Target channel count outside 1..4 has no meaning in this layout. */
                sReason = "target channel count " + iNewChannels.ToString() + " is not 1, 2, 3 or 4";
                return(false);
            }

            /* The destination's sample count in a long, as IMG_TryAllocate   */
            /* forms it: the source's sides are each legal, but a wider       */
            /* target can push their product past the largest array.          */
            lSamples = (long)imgIn.IMG_iWidth * (long)imgIn.IMG_iHeight * (long)iNewChannels;

            if (lSamples > (long)int.MaxValue)
            {   /* The product does not fit one array; the allocator's words. */
                sReason = "image needs " + lSamples.ToString() + " samples, which exceeds the maximum array length";
                return(false);
            }

            /* The count, now known to fit. */
            iSamples = (int)lSamples;

            /* The conversion can be made into a picture of that many samples. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* IMG_TryConvertChannelsInto:                                         */
        /*                                                                     */
        /* The channel conversion of IMG_TryConvertChannels -- every one of    */
        /* the twelve combinations and the same-count copy, with its alpha and */
        /* luma rules -- written into a picture the CALLER supplies, so a      */
        /* caller that converts often keeps one destination and allocates      */
        /* nothing here.  The destination's channel count IS the target.  Its  */
        /* width, height and depth must equal the source's; its live array may */
        /* be longer than its geometry needs (IMG_TryValidate accepts that),   */
        /* and only the geometry's samples are written, so the rest is left as */
        /* it was.                                                             */
        /*                                                                     */
        /* THE TWO ARRAYS MUST NOT BE THE SAME ARRAY, and that is refused:     */
        /* widening writes ahead of the reads still to come, so converting a   */
        /* picture over itself would read samples it had already overwritten.  */
        /* Managed arrays cannot partly overlap, so sharing means the same     */
        /* array object.                                                       */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn   : Source buffer; must be valid per IMG_TryValidate; not */
        /*               modified.                                             */
        /*     imgOut  : Destination picture, valid per IMG_TryValidate, of    */
        /*               the source's width, height and depth; its samples are */
        /*               overwritten.  A null throws ArgumentNullException.    */
        /*     sReason : Receives "" or why the conversion was refused.        */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool : true when every pixel was converted into imgOut.  On     */
        /*            false nothing has been written.                          */
        /*---------------------------------------------------------------------*/

        public static bool IMG_TryConvertChannelsInto(IMG_clsBuffer imgIn, IMG_clsBuffer imgOut,
                                                      out string sReason)
        {
            string sFinding;
            bool   bShared;
            int    iSamples;
            int    iNewChannels;
            int    iPixels;
            int    iSrcChannels;
            int    iOpaque;
            int    iSrc;
            int    iDst;
            int    iLuma;
            int    i;
            int    c;

            if (imgOut == null)
            {   /* A missing destination is a caller's bug: it throws. */
                throw new ArgumentNullException("imgOut");
            }

            /* The source, the target count and its product, refused exactly    */
            /* as the allocating form refuses them; the destination's channel   */
            /* count is the target.                                             */
            iNewChannels = imgOut.IMG_iChannels;

            if (!IMG_TryConvertChannelsSizes(imgIn, iNewChannels, out iSamples, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* The destination must itself be sound before it is written: its   */
            /* geometry legal and its live array at least that geometry's.      */
            if (!IMG_TryValidate(imgOut, out sFinding))
            {   /* Named as the destination, with the validator's own finding. */
                sReason = "the destination picture: " + sFinding;
                return(false);
            }

            if (imgOut.IMG_iWidth != imgIn.IMG_iWidth || imgOut.IMG_iHeight != imgIn.IMG_iHeight ||
                imgOut.IMG_iBitsPerSample != imgIn.IMG_iBitsPerSample)
            {   /* A conversion changes the channels only; any other difference   */
                /* is a caller's mismatch, and walking it would run past one.     */
                sReason = "the destination is " + imgOut.IMG_iWidth.ToString() + "x" +
                          imgOut.IMG_iHeight.ToString() + " at " + imgOut.IMG_iBitsPerSample.ToString() +
                          " bits; the source is " + imgIn.IMG_iWidth.ToString() + "x" +
                          imgIn.IMG_iHeight.ToString() + " at " + imgIn.IMG_iBitsPerSample.ToString() + " bits";
                return(false);
            }

            /* The same live array on both sides is the one way they can share   */
            /* storage; the depths are equal, so one comparison of that          */
            /* depth's arrays says it.                                           */
            if (imgIn.IMG_iBitsPerSample == IMG_BITS_8)
            {   /* Eight-bit: the byte arrays are live. */
                bShared = ReferenceEquals(imgIn.IMG_arrSamples8, imgOut.IMG_arrSamples8);
            }
            else
            {   /* Sixteen-bit: the ushort arrays are live instead. */
                bShared = ReferenceEquals(imgIn.IMG_arrSamples16, imgOut.IMG_arrSamples16);
            }

            if (bShared)
            {   /* The destination is the source's own array: refused, as this   */
                /* function's header explains, before any sample is written.     */
                sReason = "the destination's samples are the source's; a conversion needs separate storage";
                return(false);
            }

            /* The pixel count cannot overflow: a validated source holds at   */
            /* least this many samples in one array.                          */
            iPixels      = imgIn.IMG_iWidth * imgIn.IMG_iHeight;
            iSrcChannels = imgIn.IMG_iChannels;

            if (imgIn.IMG_iBitsPerSample == IMG_BITS_8)
            {   /* Eight-bit path: both buffers use the byte arrays. */
                iOpaque = IMG_OPAQUE_8;
            }
            else
            {   /* Sixteen-bit path: both use the ushort arrays, and opaque is 0xFFFF not 0xFF. */
                iOpaque = IMG_OPAQUE_16;
            }

            /* Conversion preserves the source's pixel order. */
            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration.  The index arithmetic is hoisted    */
                /* out of the per-channel work below because the two strides    */
                /* differ and recomputing them per channel is the easiest way   */
                /* to get this loop subtly wrong.                               */
                iSrc = i * iSrcChannels;
                iDst = i * iNewChannels;

                if (iSrcChannels == iNewChannels)
                {   /* No conversion: copy the pixel's samples straight across. */
                    for (c = 0; c < iSrcChannels; c++)
                    {   /* Same count, same order, same values. */
                        Img_PutSample(imgOut, iDst + c, Img_GetSample(imgIn, iSrc + c));
                    }
                }
                else if (iSrcChannels == IMG_CHANNELS_GRAY && iNewChannels == IMG_CHANNELS_GRAY_ALPHA)
                {   /* 1 to 2: keep the grey, add an opaque alpha. */
                    Img_PutSample(imgOut, iDst,     Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 1, iOpaque);
                }
                else if (iSrcChannels == IMG_CHANNELS_GRAY && iNewChannels == IMG_CHANNELS_RGB)
                {   /* 1 to 3: the grey value becomes all three color channels. */
                    Img_PutSample(imgOut, iDst,     Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 1, Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 2, Img_GetSample(imgIn, iSrc));
                }
                else if (iSrcChannels == IMG_CHANNELS_GRAY && iNewChannels == IMG_CHANNELS_RGBA)
                {   /* 1 to 4: grey into all three colors, plus opaque alpha. */
                    Img_PutSample(imgOut, iDst,     Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 1, Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 2, Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 3, iOpaque);
                }
                else if (iSrcChannels == IMG_CHANNELS_GRAY_ALPHA && iNewChannels == IMG_CHANNELS_GRAY)
                {   /* 2 to 1: keep the grey, discard the alpha. */
                    Img_PutSample(imgOut, iDst, Img_GetSample(imgIn, iSrc));
                }
                else if (iSrcChannels == IMG_CHANNELS_GRAY_ALPHA && iNewChannels == IMG_CHANNELS_RGB)
                {   /* 2 to 3: grey into all three colors, alpha discarded. */
                    Img_PutSample(imgOut, iDst,     Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 1, Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 2, Img_GetSample(imgIn, iSrc));
                }
                else if (iSrcChannels == IMG_CHANNELS_GRAY_ALPHA && iNewChannels == IMG_CHANNELS_RGBA)
                {   /* 2 to 4: grey into all three colors, alpha carried across. */
                    Img_PutSample(imgOut, iDst,     Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 1, Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 2, Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 3, Img_GetSample(imgIn, iSrc + 1));
                }
                else if (iSrcChannels == IMG_CHANNELS_RGB && iNewChannels == IMG_CHANNELS_GRAY)
                {   /* 3 to 1: color collapses to weighted luminance. */
                    iLuma = Img_ComputeLuma(Img_GetSample(imgIn, iSrc),
                                            Img_GetSample(imgIn, iSrc + 1),
                                            Img_GetSample(imgIn, iSrc + 2));
                    Img_PutSample(imgOut, iDst, iLuma);
                }
                else if (iSrcChannels == IMG_CHANNELS_RGB && iNewChannels == IMG_CHANNELS_GRAY_ALPHA)
                {   /* 3 to 2: luminance plus a synthesised opaque alpha. */
                    iLuma = Img_ComputeLuma(Img_GetSample(imgIn, iSrc),
                                            Img_GetSample(imgIn, iSrc + 1),
                                            Img_GetSample(imgIn, iSrc + 2));
                    Img_PutSample(imgOut, iDst,     iLuma);
                    Img_PutSample(imgOut, iDst + 1, iOpaque);
                }
                else if (iSrcChannels == IMG_CHANNELS_RGB && iNewChannels == IMG_CHANNELS_RGBA)
                {   /* 3 to 4: colors unchanged, opaque alpha appended. */
                    Img_PutSample(imgOut, iDst,     Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 1, Img_GetSample(imgIn, iSrc + 1));
                    Img_PutSample(imgOut, iDst + 2, Img_GetSample(imgIn, iSrc + 2));
                    Img_PutSample(imgOut, iDst + 3, iOpaque);
                }
                else if (iSrcChannels == IMG_CHANNELS_RGBA && iNewChannels == IMG_CHANNELS_GRAY)
                {   /* 4 to 1: luminance of the color channels; alpha discarded. */
                    iLuma = Img_ComputeLuma(Img_GetSample(imgIn, iSrc),
                                            Img_GetSample(imgIn, iSrc + 1),
                                            Img_GetSample(imgIn, iSrc + 2));
                    Img_PutSample(imgOut, iDst, iLuma);
                }
                else if (iSrcChannels == IMG_CHANNELS_RGBA && iNewChannels == IMG_CHANNELS_GRAY_ALPHA)
                {   /* 4 to 2: luminance, with the original alpha carried across. */
                    iLuma = Img_ComputeLuma(Img_GetSample(imgIn, iSrc),
                                            Img_GetSample(imgIn, iSrc + 1),
                                            Img_GetSample(imgIn, iSrc + 2));
                    Img_PutSample(imgOut, iDst,     iLuma);
                    Img_PutSample(imgOut, iDst + 1, Img_GetSample(imgIn, iSrc + 3));
                }
                else
                {   /* The only combination left is 4 to 3: colors kept, alpha dropped. */
                    Img_PutSample(imgOut, iDst,     Img_GetSample(imgIn, iSrc));
                    Img_PutSample(imgOut, iDst + 1, Img_GetSample(imgIn, iSrc + 1));
                    Img_PutSample(imgOut, iDst + 2, Img_GetSample(imgIn, iSrc + 2));
                }
            }

            /* Every pixel of the picture is now in the caller's destination. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Img_ComputeLuma:                                                   */
        /*                                                                    */
        /* Collapses red, green and blue into a single luminance sample using */
        /* the BT.601 integer weights.  See the constants above for why these */
        /* particular numbers and why the same shift serves both depths.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iRed    : Red sample, in the buffer's own range.               */
        /*     iGreen  : Green sample.                                        */
        /*     iBlue   : Blue sample.                                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : The luminance, in the same range as the inputs.      */
        /*--------------------------------------------------------------------*/

        private static int Img_ComputeLuma(int iRed, int iGreen, int iBlue)
        {
            /* Weights sum to 256, so the shift is an exact divide by their   */
            /* total and the result cannot leave the input range.             */
            return(((iRed * IMG_LUMA_WEIGHT_R) +
                    (iGreen * IMG_LUMA_WEIGHT_G) +
                    (iBlue * IMG_LUMA_WEIGHT_B)) >> IMG_LUMA_SHIFT);
        }

        /*--------------------------------------------------------------------*/
        /* Img_GetSample:                                                     */
        /*                                                                    */
        /* Reads one sample by flat index from whichever array the buffer's   */
        /* depth makes live, returning it as an int so callers do not branch  */
        /* on depth themselves.                                               */
        /*                                                                    */
        /* This is what keeps the channel conversion                          */
        /* (IMG_TryConvertChannelsInto and its cover) a single set of twelve  */
        /* cases rather than two near-identical sets -- which is exactly the  */
        /* duplication that lets an 8-bit fix miss its 16-bit twin.  The cost */
        /* is one branch per sample; the conversion is not an inner loop that */
        /* runs per output pixel of a scaled image, so that is the right      */
        /* trade here.                                                        */
        /*                                                                    */
        /* Bounds are not checked; the caller has already established them.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn   : A validated buffer.                                  */
        /*     iIndex  : Flat sample index into the live array.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : The sample value, 0..255 or 0..65535 by depth.       */
        /*--------------------------------------------------------------------*/

        private static int Img_GetSample(IMG_clsBuffer imgIn, int iIndex)
        {
            if (imgIn.IMG_iBitsPerSample == IMG_BITS_8)
            {   /* Eight-bit: the byte array is the live one. */
                return((int)imgIn.IMG_arrSamples8[iIndex]);
            }

            /* Sixteen-bit: the ushort array is live instead. */
            return((int)imgIn.IMG_arrSamples16[iIndex]);
        }

        /*--------------------------------------------------------------------*/
        /* Img_PutSample:                                                     */
        /*                                                                    */
        /* Writes one sample by flat index into whichever array the buffer's  */
        /* depth makes live.  The counterpart of Img_GetSample and paired     */
        /* with it for the same reason.                                       */
        /*                                                                    */
        /* Bounds are not checked; the caller has already established them.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIo   : A validated buffer, written in place.                */
        /*     iIndex  : Flat sample index into the live array.               */
        /*     iValue  : Value to store.  Narrowed to the array's element     */
        /*               type, which is safe because every value written here */
        /*               originates from a sample of the same depth or from   */
        /*               the matching IMG_OPAQUE_* constant.                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : The sample is stored.                                */
        /*--------------------------------------------------------------------*/

        private static void Img_PutSample(IMG_clsBuffer imgIo, int iIndex, int iValue)
        {
            if (imgIo.IMG_iBitsPerSample == IMG_BITS_8)
            {   /* Eight-bit: store into the byte array. */
                imgIo.IMG_arrSamples8[iIndex] = (byte)iValue;
            }
            else
            {   /* Sixteen-bit: store into the ushort array. */
                imgIo.IMG_arrSamples16[iIndex] = (ushort)iValue;
            }
        }
    }
}
