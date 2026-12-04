/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* GifCodec.cs -- GIF decode and encode                             (GIF_)    */
/*----------------------------------------------------------------------------*/
/* Transcoded from stb_image.h v2.30 (nothings/stb, commit 2c980bb5), the     */
/* GIF decode path at lines 6552 to 7080.  Structure and variable roles are   */
/* kept so this file can be diffed against its source when it misbehaves;     */
/* naming and commentary are this library's own.                              */
/*                                                                            */
/* stb is dual-licensed MIT / public domain, either of which permits its use  */
/* under this file's MIT OR GPL-2.0-or-later.                                 */
/*                                                                            */
/*----------------------------------------------------------------------------*/
/* WHAT THIS FILE DOES: GIF IN BOTH DIRECTIONS, COMPLETE -- stills AND        */
/* animation, decode AND encode.                                              */
/*                                                                            */
/* GIF_TryDecode, GIF_TryMeasureDecode and GIF_TryDecodeInto serve            */
/* ImageDecoderDispatch.cs.  GIF_TryDecodeFrames, the encoders and the other  */
/* public helpers are the library's surface for its callers.                  */
/*                                                                            */
/* THE RASTER: the header and logical screen descriptor, global               */
/* and local color tables, the image descriptor, the LZW stream, the          */
/* four-pass interlace walk and the transparent-index rule, ending at         */
/* GIF_TryDecode, which returns the first frame composited onto the logical   */
/* screen.                                                                    */
/*                                                                            */
/* ANIMATION ON TOP OF IT: per-frame delays, the loop count from the          */
/* NETSCAPE application extension, the four disposal methods, compositing     */
/* across frames, and GIF_TryDecodeFrames, which returns every frame as a     */
/* complete image.                                                            */
/*                                                                            */
/* ENCODE: GIF_TryEncode writes the container, a global color                 */
/* table taken EXACTLY from the image when its colors fit, and an LZW raster. */
/* That exact path preserves visible colors and binary alpha.                 */
/*                                                                            */
/* ADAPTIVE QUANTISATION: a median-split palette over the image's             */
/* own colors, with optional Floyd-Steinberg dithering, so an image with      */
/* more colors than the table can hold is APPROXIMATED rather than refused.   */
/* GIFOPT_iPaletteSize and GIFOPT_bDither are both honoured.                  */
/*                                                                            */
/* THE EXACT PALETTE IS STILL TRIED FIRST, ALWAYS, and that ordering is why   */
/* the zero-tolerance guarantee survives quantisation intact: an image that   */
/* FITS is still encoded losslessly, and the quantiser is reached only by     */
/* images that could not be written at all otherwise.                         */
/*                                                                            */
/* ANIMATION ENCODE: GIF_TryEncodeFrames, in two forms chosen by whether a    */
/* hole ever OPENS between consecutive frames -- delta frames with disposal   */
/* 1, or self-contained full-canvas frames with disposal 2.                   */
/*                                                                            */
/* A null argument throws, some arguments are left untested and an index      */
/* past an array's end throws; running out of memory is the runtime's         */
/* OutOfMemoryException, caught and answered false by some Try forms and      */
/* thrown to the caller by others; the classes are made with new, and the     */
/* decode state's one flag, GIFS_bCallerBuffers, covers all its buffers.      */
/*----------------------------------------------------------------------------*/
/* THE ENCODER'S LINEAGE IS MIXED, AND DELIBERATELY SO.  The decode half is   */
/* transcoded from stb, which writes no GIF at all, so the encode half has    */
/* no counterpart there to follow.                                            */
/*                                                                            */
/*   - THE LZW WRITER IS OURS, written from the GIF89a specification and      */
/*     from this file's own decoder rather than transcribed from anywhere.    */
/*     An LZW encoder is the decoder run backwards; writing it keeps the two  */
/*     directions symmetric and diffable the way QOI_clsCodec's pair is.      */
/*     GIF_TryEncodeLzwRaster's header names the three places the two halves  */
/*     must agree exactly.                                                    */
/*                                                                            */
/*   - THE QUANTISER IS TRANSCODED FROM gif-h (charlietangora/gif-h, commit   */
/*     70b64528), chosen for that purpose because its bitDepth and dither     */
/*     parameters map 1:1 onto this library's palette-size and dither         */
/*     options.  gif.h's own header says "Public domain", which permits its   */
/*     use under this file's MIT OR GPL-2.0-or-later.  Its GifSplitPalette,   */
/*     GifMakePalette, GifGetClosestPaletteColor, GifDitherImage and          */
/*     GifThresholdImage became the GIF_Quant* group.                         */
/*                                                                            */
/* A mixed lineage is acceptable because each part names its own source.      */
/* PngCodec.cs does the same, decoding from stb and encoding from lodepng.    */
/*                                                                            */
/* TWO THINGS gif-h DOES THAT THIS FILE DELIBERATELY DOES NOT, both           */
/* adaptations rather than defects:                                           */
/*                                                                            */
/*   1. IT RESERVES PALETTE INDEX 0 AS TRANSPARENT UNCONDITIONALLY, because   */
/*      its whole inter-frame delta scheme marks unchanged pixels             */
/*      transparent.  For an animation that is exactly right; for a still     */
/*      image it silently costs a color, so a 256-entry table would carry     */
/*      255.  Here it is the caller's choice through GIFOPT_iTransparency,    */
/*      whose default asks the IMAGE rather than the caller.                  */
/*                                                                            */
/*   2. IT WRITES A LOCAL COLOR TABLE PER FRAME rather than a global one.     */
/*      Legal, and normal for animation -- but a single still image           */
/*      conventionally carries a global table, and that is what both GDI+     */
/*      and Pillow emit (as found; not re-run here).                          */
/*----------------------------------------------------------------------------*/
/* gif-h's GifSwapPixels LOSES THE SECOND PIXEL'S ALPHA, and this file does   */
/* not copy that.  It is a gif-h matter, so it is not among the three         */
/* deviations from stb numbered below.                                        */
/*                                                                            */
/* Its line reads "uint8_t aB = image[pixA*4+3];" where the function's other  */
/* loads of the second pixel use pixB, so a swap gives BOTH pixels the first  */
/* one's alpha.                                                               */
/* GIF_QuantSwapPixels reads pixB there.  Nothing can see the difference      */
/* today: the buffer being shuffled is a throwaway copy that is only ever     */
/* read for R, G and B, in gif-h or here.                                     */
/*                                                                            */
/* NOT A DEVIATION, and listed here because it looks like one: the tree       */
/* search is APPROXIMATE.  gif-h prunes subtrees the way an exact             */
/* nearest-neighbour search does.  Averages alone stay inside their pixels'   */
/* partition bounds, and so do the dither's channel extremes, taken over a    */
/* leaf's own pixels -- but the mean partition leaves its range's last pixel  */
/* on the right whatever its value, and an empty leaf keeps zero, so a leaf   */
/* can lie across an ancestor's plane and be pruned away.  Against an         */
/* exhaustive scan over 20 000 colors it disagrees 2 times, the worst         */
/* costing 6 of a possible 765 (as found; not re-run here).                   */
/*----------------------------------------------------------------------------*/
/* HOW A GIF IS LAID OUT, because the rest of this file assumes it.           */
/*                                                                            */
/* A six-byte signature, "GIF87a" or "GIF89a".  Then the LOGICAL SCREEN       */
/* DESCRIPTOR -- width and height as little-endian 16-bit values, a packed    */
/* flags byte, a background color index and a pixel aspect ratio.  Bit 7 of   */
/* the flags says a GLOBAL COLOR TABLE follows, and its low three bits give   */
/* the size as 2 << n entries of three bytes each, R then G then B.           */
/*                                                                            */
/* After that the file is a sequence of BLOCKS, each introduced by one byte:  */
/*                                                                            */
/*   0x2C   IMAGE DESCRIPTOR -- left, top, width, height (all LE16) and a     */
/*          packed byte whose bit 7 means a LOCAL color table follows and     */
/*          whose bit 6 means the raster is INTERLACED.  Then the LZW data.   */
/*   0x21   EXTENSION -- a second byte names which.  0xF9 is the Graphic      */
/*          Control Extension, carrying the disposal method, the transparent  */
/*          index and the delay.  An application extension naming             */
/*          NETSCAPE2.0 carries the loop count, which is read.  Comments,     */
/*          plain text (a rendering block this decoder does not draw) and     */
/*          other applications are skipped.                                   */
/*   0x3B   TRAILER -- the stream ends.                                       */
/*                                                                            */
/* EVERY MULTI-BYTE FIELD IN A GIF IS LITTLE-ENDIAN, as in BMP and unlike     */
/* PNG, JPEG and QOI, which are big-endian on the wire.  Reading one field    */
/* with the wrong reader yields a plausible wrong number rather than a        */
/* failure, so the calls below are deliberately BYTER_TryReadU16LE throughout */
/* and never the BE form.                                                     */
/*                                                                            */
/* SUB-BLOCKS: the LZW data and every extension payload are stored as a chain */
/* of length-prefixed chunks, each up to 255 bytes, terminated by a length of */
/* zero.  A reader that treats the payload as one span walks straight off the */
/* end of the first chunk.                                                    */
/*                                                                            */
/* A FRAME NEED NOT FILL THE SCREEN.  The image descriptor carries its own    */
/* origin and size, and the rest of the logical screen keeps whatever was     */
/* there -- which on the first frame is nothing at all.  That is why the      */
/* decoded buffer is the LOGICAL SCREEN's size and not the frame's.           */
/*----------------------------------------------------------------------------*/
/* THREE DELIBERATE DEVIATIONS FROM stb.  The first keeps a damaged file from */
/* taking the process down; the second and third correct stb paths.           */
/*                                                                            */
/*   1. THE LZW PREFIX WALK IS ITERATIVE, NOT RECURSIVE.  A dictionary entry  */
/*      names its prefix, so emitting one code means walking a backward       */
/*      chain and writing it out FORWARDS.  stb does that by recursing into   */
/*      stbi__out_gif_code, one C stack frame per character, and a chain may  */
/*      legally reach 4096 entries.  That is a deep stack; in C# a            */
/*      StackOverflowException CANNOT BE CAUGHT and takes the process down,   */
/*      so a damaged GIF would end any program using this library.            */
/*      This library's contract is explicit that a corrupt                    */
/*      image is DATA and must come back as false plus a reason.  So the      */
/*      chain is walked into an explicit stack and replayed in reverse, with  */
/*      a hard depth bound of GIF_LZW_MAX_CODES.  The output is identical     */
/*      character for character; only the mechanism differs.                  */
/*                                                                            */
/*   2. THE FIRST-FRAME BACKGROUND FILL WRITES RGBA, NOT BGRA -- a BUG in     */
/*      stb, and the reason it is invisible is worth knowing.  stb stores a   */
/*      color table entry as B, G, R, A: its parse_colortable puts the        */
/*      first byte read (RED, per the specification) at index 2.  Its         */
/*      per-pixel writer then un-swaps, emitting c[2], c[1], c[0], c[3] --    */
/*      correct RGBA.  But its first-frame background fill memcpys the        */
/*      palette entry STRAIGHT into the output with no swap, so every pixel   */
/*      the first frame did not draw gets its RED AND BLUE EXCHANGED.         */
/*                                                                            */
/*      This file stores color table entries as RGBA in the first place, so   */
/*      both paths copy straight through and the two agree by construction.   */
/*      The double swap stb performs on every pixel is removed with it.       */
/*                                                                            */
/*      The fill is guarded by "first_frame && bgindex > 0", and both GDI+    */
/*      and Pillow write a background index of ZERO (as found; not re-run     */
/*      here), so seeing it takes a file with a non-zero background index and */
/*      a frame smaller than the screen.                                      */
/*                                                                            */
/*   3. THE ANIMATION MODEL IS WRITTEN FROM THE SPECIFICATION, NOT            */
/*      TRANSCRIBED, because stb's reads out of bounds by inspection (not     */
/*      run).  Its multi-frame driver sets two_back = out - 2 * stride,       */
/*      which addresses memory BEFORE its own allocation, where it means the  */
/*      frame at out + (layers - 2) * stride; disposal method 3 then reads    */
/*      through it.  That is stb_image.h at the commit named above.           */
/*                                                                            */
/*      GIF_ApplyPendingDisposal implements the GIF89a definition instead,    */
/*      which is both correct and simpler: "restore to previous" means the    */
/*      canvas as it stood BEFORE THE CURRENT FRAME DREW -- a snapshot taken  */
/*      at that moment -- and has nothing to do with the frame two back.  No  */
/*      history of earlier output frames is needed for that restoration.      */
/*      That function's header carries the rest, including why "restore to    */
/*      background" clears to transparent rather than to the background       */
/*      color the specification names.                                        */
/*                                                                            */
/* AND ONE STALE COMMENT IN THE SOURCE, flagged so a reader diffing against   */
/* it is not misled.  stb's raster loop is introduced by "support no starting */
/* clear code", and the code beneath it does the opposite: it pre-seeds avail */
/* and oldcode as though a clear had been seen, and then REFUSES the first    */
/* data code if no clear code actually arrived.  The refusal is kept.         */
/*----------------------------------------------------------------------------*/

/* The framework (System): the exceptions -- a caller's own bug, no memory --     */
/* and the array copies and clears.  The exact palette's and the LZW writer's     */
/* maps are int arrays of this file's own (Gif_MapFind); Collections.Generic is   */
/* here for one thing only, the Dictionary of the encode state's compatibility    */
/* field GIFE_dictStrings and the two functions that convert it to and from the   */
/* int-array map.                                                                 */
using System;
using System.Collections.Generic;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* GIFH_clsHeader:                                                        */
    /* The logical screen descriptor, which is what a GIF says about itself   */
    /* before any frame appears.                                              */
    /*                                                                        */
    /* THE SCREEN IS NOT THE FRAME.  These dimensions describe the canvas     */
    /* every frame is composited onto; an individual frame carries its own    */
    /* origin and size in its image descriptor and may be smaller, may be     */
    /* offset, and in an animation usually is both.  A decoder that returned  */
    /* the frame's size would disagree with every other reader about how big  */
    /* the picture is.                                                        */
    /*------------------------------------------------------------------------*/

    public sealed class GIFH_clsHeader
    {
        public int  GIFH_iWidth;                     // logical screen width in pixels, 1..65535
        public int  GIFH_iHeight;                    // logical screen height in pixels, 1..65535
        public int  GIFH_iFlags;                     // packed byte: bit 7 global table, bits 0-2 its size exponent
        public int  GIFH_iBackgroundIndex;           // the descriptor's background index as read; the decode state takes it only when inside the global table
        public int  GIFH_iAspectRatio;               // pixel aspect ratio byte; 0 means "not specified", which this file's writer emits; read, never used
        public bool GIFH_bIs89a;                     // true for "GIF89a", false for "GIF87a" (89a is the version with extension blocks); set by the header parse, read by nothing in this library
        public bool GIFH_bHasGlobalTable;            // bit 7 of GIFH_iFlags, used by the header parser's table checks
        public int  GIFH_iGlobalTableEntries;        // 2 << (flags & 7) when present, else 0
    }

    /*------------------------------------------------------------------------*/
    /* GIFS_clsDecodeState:                                                   */
    /* Everything one decode carries between the blocks of a GIF stream.      */
    /*                                                                        */
    /* IT IS PUBLIC so a caller can drive the LZW raster and the interlace    */
    /* walk directly; most callers use GIF_TryDecode or GIF_TryDecodeFrames   */
    /* instead.  Being public, it is held to the same compatibility as the    */
    /* functions: a field present here keeps its name and its meaning.        */
    /*                                                                        */
    /* ONE CANVAS-SIZED BUFFER AND A ONE-BYTE-PER-PIXEL HISTORY ARE HELD, AND */
    /* A SECOND CANVAS WHEN A FRAME REQUESTS DISPOSAL 3 -- made by the        */
    /* decode, or the caller's when an Into decode attached them, as          */
    /* GIFS_bCallerBuffers says.                                              */
    /* GIFS_arrOut is the picture, and GIFS_arrHistory tells the first-frame  */
    /* background fill which pixels the frame did NOT draw.  GIFS_arrRestore  */
    /* serves disposal 3, made when a frame first asks for it -- a still's    */
    /* one frame included, though no later frame will use it.                 */
    /*                                                                        */
    /* THE RASTER COORDINATE FIELDS ARE IN BYTES, NOT PIXELS, and that is     */
    /* stb's choice kept deliberately.  GIFS_iCurX advances by four per pixel */
    /* and GIFS_iCurY by a whole row at a time, so the interlace advance is   */
    /* plain arithmetic on GIFS_iLineSize rather than a multiply at every     */
    /* step.                                                                  */
    /* Converting the walk to pixel units would touch every index expression  */
    /* in the one part of this codec whose control flow is hardest to check   */
    /* by eye, which is a poor trade for tidiness.  The one place it matters  */
    /* to a reader is GIFS_arrHistory, which is indexed in PIXELS -- so an    */
    /* index into it is a byte offset divided by four.                        */
    /*------------------------------------------------------------------------*/

    public sealed class GIFS_clsDecodeState
    {
        public int    GIFS_iWidth;                   // logical screen width, copied from the header
        public int    GIFS_iHeight;                  // logical screen height, copied from the header

        public byte[] GIFS_arrOut;                   // the canvas, width * height * 4 bytes, RGBA, zero-filled means fully transparent
        public byte[] GIFS_arrHistory;               // one byte per PIXEL: 1 where any frame so far drew, never cleared; only the first frame's fill reads it

        public byte[] GIFS_arrGlobalPalette;         // 256 entries of RGBA; only the first GIFH_iGlobalTableEntries are meaningful
        public byte[] GIFS_arrLocalPalette;          // 256 entries of RGBA, rebuilt per frame that carries a local table
        public byte[] GIFS_arrColorTable;            // REFERENCE to whichever of the two the current frame uses; never its own array

        public int    GIFS_iFlags;                   // the logical screen descriptor's packed byte
        public int    GIFS_iBackgroundIndex;         // palette index for pixels the first frame leaves undrawn; 0 (nothing painted) with no global table or an index past its end
        public int    GIFS_iTransparentIndex;        // palette index that must not be drawn, or -1 when none is in force
        public int    GIFS_iExtFlags;                // the Graphic Control Extension's packed byte
        public int    GIFS_iDelayMs;                 // this frame's delay, already converted from hundredths to milliseconds
        public int    GIFS_iLocalFlags;              // the current image descriptor's packed byte

        /*--------------------------------------------------------------------*/
        /* ANIMATION STATE, kept by the frame walk that the still and the     */
        /* multi-frame decode both run; only a multi-frame decode reaches a   */
        /* second frame for it to act on.                                     */
        /*                                                                    */
        /* DISPOSAL IS APPLIED BEFORE THE NEXT FRAME, NOT AFTER THIS ONE, and */
        /* that ordering is the whole of the bookkeeping below.  A Graphic    */
        /* Control Extension names what to do with the frame it introduces    */
        /* ONCE THAT FRAME HAS BEEN SHOWN -- so the frame is emitted first,   */
        /* and its disposal is remembered and carried out when the following  */
        /* frame arrives.  Applying it immediately would erase the frame      */
        /* before anyone saw it.                                              */
        /*--------------------------------------------------------------------*/

        public int    GIFS_iDisposal;                // the CURRENT frame's disposal method, 0 to 7, from its own extension
        public int    GIFS_iPendingDisposal;         // what to do to the canvas before the NEXT frame is drawn
        public int    GIFS_iPendingX;                // the rectangle that disposal applies to: the previous frame's own bounds
        public int    GIFS_iPendingY;                // in PIXELS, unlike the byte-scaled walk cursor above
        public int    GIFS_iPendingW;                // width in pixels; zero means there is nothing pending
        public int    GIFS_iPendingH;                // height in pixels

        public byte[] GIFS_arrRestore;               // disposal 3's snapshot: the canvas as it stood before the current frame drew; null until a frame first needs it
        public int    GIFS_iLoopCount;               // from the NETSCAPE application extension; 0 means forever
        public bool   GIFS_bHasLoopCount;            // false when no NETSCAPE extension was present, which is not the same as a count of zero

        public short[] GIFS_arrCodePrefix;           // LZW dictionary: index of the code this one extends, or -1 for a root
        public byte[]  GIFS_arrCodeFirst;            // LZW dictionary: first character of this code's string, used by the KwKwK case
        public byte[]  GIFS_arrCodeSuffix;           // LZW dictionary: the single character this code appends to its prefix

        public byte[] GIFS_arrEmitStack;             // scratch for the iterative prefix walk; see deviation 1 in the file header

        public bool   GIFS_bCallerBuffers;           // true when an Into decode (GIF_TryDecodeInto or GIF_TryDecodeFramesInto) attached the CALLER's canvas, history, tables and restore: GIF_TryAllocateCanvas then clears them where it would make fresh ones

        public int    GIFS_iLineSize;                // bytes in one canvas row, always width * 4
        public int    GIFS_iStartX;                  // frame origin, in BYTES across the canvas
        public int    GIFS_iStartY;                  // frame origin, in BYTES down the canvas (a whole number of rows)
        public int    GIFS_iMaxX;                    // one past the frame's right edge, in bytes
        public int    GIFS_iMaxY;                    // one past the frame's bottom edge, in bytes
        public int    GIFS_iCurX;                    // the write cursor, in bytes across
        public int    GIFS_iCurY;                    // the write cursor, in bytes down
        public int    GIFS_iStep;                    // how far GIFS_iCurY advances per row: one row normally, eight on an interlaced first pass
        public int    GIFS_iParse;                   // interlace passes still to come; 0 on a non-interlaced frame
    }

    /*------------------------------------------------------------------------*/
    /* GIFOPT_clsEncodeOptions:                                               */
    /* What a caller may ask of GIF_TryEncode.  This shape is part of the     */
    /* public contract.  A null options argument means these defaults, which  */
    /* GIF_DefaultEncodeOptions supplies.                                     */
    /*                                                                        */
    /* NOTE THAT ZERO IS NOT A DEFAULT HERE, unlike PNGOPT_iBitDepth and      */
    /* PNGOPT_iColorType, where zero means "match the source".  A             */
    /* default-constructed GIFOPT_clsEncodeOptions carrying zero is REFUSED   */
    /* the way BMPOPT_iBitsPerPixel refuses zero -- a caller who wants the    */
    /* defaults calls the factory or passes null.                             */
    /*------------------------------------------------------------------------*/

    public sealed class GIFOPT_clsEncodeOptions
    {
        /*--------------------------------------------------------------------*/
        /* HOW MANY ENTRIES THE COLOR TABLE HOLDS -- not how many colors      */
        /* are usable, which is one fewer when an index is reserved for       */
        /* transparency.  Entries is the meaning the format's own size field  */
        /* expresses and the one a caller managing file size cares about.     */
        /*                                                                    */
        /* 2 to 256, rounded UP to a power of two, because the size field is  */
        /* a three-bit exponent and 2 << n is the only shape it can name.     */
        /* The table is written at exactly this size; unused entries are      */
        /* zero-filled.                                                       */
        /*                                                                    */
        /* IT IS BOTH A CAP AND A TARGET, and which one depends on the image. */
        /* The exact palette is tried first, so an image whose colors FIT is  */
        /* written losslessly and this is simply the table size.  An image    */
        /* with more distinct colors than the table can hold goes to the      */
        /* quantiser instead, and the same number becomes the target it aims  */
        /* at.  The field means the same thing either way; only the path      */
        /* through the encoder changes.                                       */
        /*--------------------------------------------------------------------*/

        public int GIFOPT_iPaletteSize;                  // 2..256, rounded up to a power of two; counts TABLE ENTRIES

        /*--------------------------------------------------------------------*/
        /* Floyd-Steinberg dithering, which only has meaning once colors are  */
        /* being APPROXIMATED.  On the exact-palette path every drawn pixel   */
        /* gets the entry holding its own color (a fully transparent one's    */
        /* RGB is ignored), so there is no error to diffuse and this field    */
        /* cannot change a single output byte.  It                            */
        /* takes effect only when an image goes to the quantiser, which is    */
        /* what gives it something to do.                                     */
        /*--------------------------------------------------------------------*/

        public bool GIFOPT_bDither;                      // true applies Floyd-Steinberg; no effect on the exact-palette path

        /*------------------------------------------------------------------------*/
        /* How many times an animation plays.  0 to 65535 is taken literally      */
        /* and ZERO MEANS FOREVER; GIF_clsCodec.GIFOPT_LOOP_FROM_FRAMES defers to */
        /* FRM_clsFrameSet.FRM_iLoopCount instead and is the default.  The        */
        /* single-frame call ignores this field; GIF_TryEncodeFrames is where     */
        /* it takes effect.                                                       */
        /*------------------------------------------------------------------------*/

        public int GIFOPT_iLoopCount;                    // 0..65535 plays (0 = forever), or GIFOPT_LOOP_FROM_FRAMES

        /*--------------------------------------------------------------------*/
        /* Whether palette entry 0 is a color or the transparent index, as    */
        /* one of GIF_clsCodec's GIF_TRANSPARENCY_* constants.  The reasoning */
        /* behind a tri-state rather than a plain on/off is that three        */
        /* separate things hide behind the question; the                      */
        /* short form is that a source carrying real transparency NEEDS an    */
        /* index, so "none" asked of such an image is a refusal and not an    */
        /* override, and AUTO therefore has to exist to be the right default. */
        /*--------------------------------------------------------------------*/

        public int GIFOPT_iTransparency;                 // GIF_clsCodec.GIF_TRANSPARENCY_*; 0 is AUTO and is the default
    }

    /*-----------------------------------------------------------------------------*/
    /* GIFE_clsEncodeState:                                                        */
    /* Everything the LZW encoder carries between one code and the next.           */
    /*                                                                             */
    /* IT IS PUBLIC on the same footing as GIFS_clsDecodeState, so a caller        */
    /* could drive the LZW writer directly, and it is held to the same             */
    /* compatibility: a field present here keeps its name and its meaning.         */
    /*                                                                             */
    /* THE DICTIONARY IS THE DECODER'S RUN BACKWARDS, AND IS A DIFFERENT           */
    /* SHAPE FOR THAT REASON.  GIFS_clsDecodeState carries three arrays indexed BY */
    /* CODE -- prefix, first character, suffix -- because decoding asks "what      */
    /* string is code N?".  Encoding asks the inverse, "which code names the       */
    /* string I have?", so the natural structure is a map FROM a string TO a       */
    /* code.  A string being always a known code plus one character, the key       */
    /* is exactly that pair packed into one integer.  The two structures are       */
    /* inverses rather than copies, which is why they do not look alike.           */
    /*-----------------------------------------------------------------------------*/

    public sealed class GIFE_clsEncodeState
    {
        public BYTEW_clsWriter GIFE_bwOut;                // where finished sub-blocks are written; not owned
        public byte[]          GIFE_arrPending;           // bytes waiting for a sub-block length header, at most GIF_SUB_BLOCK_MAX of them
        public int             GIFE_iPendingLen;          // how many of GIFE_arrPending are live

        public int        GIFE_iBits;                // the bit accumulator, filled LEAST SIGNIFICANT BIT FIRST to match the decoder
        public int        GIFE_iValidBits;           // how many low bits of GIFE_iBits are live; always under 8 between codes

        public int        GIFE_iMinCodeSize;         // the width the dictionary resets to, minus one; also the byte that opens the raster
        public int        GIFE_iCodeSize;            // current code width in bits, from GIFE_iMinCodeSize + 1 up to twelve
        public int        GIFE_iCodeMask;            // (1 << GIFE_iCodeSize) - 1, kept beside the width so the growth test reads as one comparison
        public int        GIFE_iClear;               // the clear code, 1 << GIFE_iMinCodeSize
        public int        GIFE_iEnd;                 // the end-of-information code, one above the clear code
        public int        GIFE_iNext;                // the dictionary slot the NEXT learned string will be given

        public int[]      GIFE_aiStrings;              // the string table, an open-addressed map (Gif_MapFind): (prefix code << 8) | next character  ->  the code naming that string; the caller's or made by GIF_EncodeInitLzw
        public Dictionary<int, int> GIFE_dictStrings;  // the same table in the earlier Dictionary form, kept so code naming it still compiles; the encoder neither reads nor fills it -- GIF_StringsFromDictionary / GIF_DictionaryFromStrings convert between the two
    }

    /*------------------------------------------------------------------------*/
    /* GIFQ_clsQuantPalette:                                                  */
    /* An ADAPTIVE palette, and the k-d tree over RGB space that was built    */
    /* alongside it to look colors up in.                                     */
    /*                                                                        */
    /* THE TREE IS STORED AS A HEAP, which is gif-h's arrangement kept        */
    /* deliberately: the children of node n are nodes 2n and 2n+1, the root   */
    /* is node 1, and nodes from (1 << bitDepth) upward are implicitly the    */
    /* LEAVES -- node (1 << bitDepth) + e holds palette entry e.  So the      */
    /* interior nodes are 1 to (1 << bitDepth) - 1 and the two split arrays   */
    /* only ever need entries for those.                                      */
    /*                                                                        */
    /* IT IS NOT A PROPER k-d TREE AND ITS AUTHOR SAYS SO.  Each interior     */
    /* node splits on whichever axis had the widest range among the pixels    */
    /* that reached it, usually at their median, else by a partition around   */
    /* a mean as an escape; each LEAF then holds its pixels' average, or for  */
    /* the dither their channel extremes.  An average of bounded pixels alone */
    /* stays inside its ancestors' planes, but the mean partition leaves its  */
    /* range's last pixel on the right whatever its value, and an empty leaf  */
    /* keeps zero, so a leaf can lie across an ancestor's plane.  That makes  */
    /* the pruned descent an APPROXIMATE nearest-neighbour search rather than */
    /* an exact one; the file header gives the disagreement rate.             */
    /*                                                                        */
    /* IT IS PUBLIC on the same footing as GIFS_clsDecodeState and            */
    /* GIFE_clsEncodeState, so a caller could build a palette and drive the   */
    /* lookup directly.                                                       */
    /*                                                                        */
    /* IT ALSO CARRIES THE LOOKUP's STACK.  The search runs once per pixel,   */
    /* so its explicit stack is made on a palette's first search and reused   */
    /* by every search after it, rather than allocated for each pixel.  One   */
    /* search at a time per palette, which is how the encoder uses it.  The   */
    /* stack's two halves may also be the caller's: GIF_TryQuantiseToPalette- */
    /* Into points both fields at ONE array of GIF_QUANT_SEARCH_INTS ints,    */
    /* the node numbers from GIFQ_iSearchNodeBase and the plane distances     */
    /* from GIFQ_iSearchDistBase -- one buffer with offsets.  A record left   */
    /* as made has both bases 0.                                              */
    /*------------------------------------------------------------------------*/

    public sealed class GIFQ_clsQuantPalette
    {
        public int    GIFQ_iBitDepth;                // 1 to 8; the table holds 1 << GIFQ_iBitDepth entries
        public int    GIFQ_iEntries;                 // 1 << GIFQ_iBitDepth, kept beside it because every loop wants it
        public int    GIFQ_iFirstEntry;              // 0 normally; 1 when index 0 is reserved for transparency and is not a color

        public byte[] GIFQ_arrRed;                   // GIF_PALETTE_ENTRIES entries; only 0 .. GIFQ_iEntries-1 are meaningful
        public byte[] GIFQ_arrGreen;                 // the green channel of the same entries
        public byte[] GIFQ_arrBlue;                  // the blue channel of the same entries

        public byte[] GIFQ_arrSplitElt;              // per INTERIOR node: which axis it splits on, 0 red, 1 green, 2 blue
        public byte[] GIFQ_arrSplitValue;            // per INTERIOR node: the value on that axis the split falls at

        public int[]  GIFQ_arrSearchNode;            // the lookup's stack of node numbers, GIF_QUANT_STACK_DEPTH long from GIFQ_iSearchNodeBase; null until the first search makes it
        public int[]  GIFQ_arrSearchDist;            // the same stack's plane distances, GIF_QUANT_VISIT_ALWAYS for a node visited whatever the best so far
        public int    GIFQ_iSearchNodeBase;          // where in GIFQ_arrSearchNode the node stack starts; 0 for a stack of its own
        public int    GIFQ_iSearchDistBase;          // where in GIFQ_arrSearchDist the distance stack starts; GIF_QUANT_STACK_DEPTH when it shares the node stack's array
    }

    /*------------------------------------------------------------------------*/
    /* GIFT_clsEncodeTables:                                                  */
    /* The still encoder's small fixed tables in one reusable object: the     */
    /* wire-form color table,                                                 */
    /* the quantiser's palette record (its five 256-byte vectors) and the     */
    /* LZW writer's pending sub-block.  A caller encoding many pictures       */
    /* makes one with GIFT_Create and hands it to every GIF_TryEncodeInto,    */
    /* so nothing of these is allocated per call.                             */
    /*                                                                        */
    /* WHY AN OBJECT AND NOT ONE byte[] WITH OFFSETS: a C#                    */
    /* array cannot view the middle of another, and the palette's vectors are */
    /* the PUBLIC fields of GIFQ_clsQuantPalette, so one combined array could */
    /* only feed them by breaking those fields or copying.  The record keeps  */
    /* its own arrays and the object carries it.  One encode at a time per    */
    /* object: the tables are working storage, overwritten by each encode.    */
    /*------------------------------------------------------------------------*/

    public sealed class GIFT_clsEncodeTables
    {
        public byte[]               GIFT_arrTable;    // the wire-form color table, GIF_PALETTE_ENTRIES x 3 bytes; the first entries x 3 written per encode
        public GIFQ_clsQuantPalette GIFT_palQuant;    // the quantiser's palette record, its five vectors GIF_PALETTE_ENTRIES bytes each; used only when the colors do not fit
        public byte[]               GIFT_arrPending;  // the LZW writer's pending sub-block, GIF_SUB_BLOCK_MAX bytes

        /*--------------------------------------------------------------------*/
        /* GIFT_Create:                                                       */
        /*                                                                    */
        /* Makes a tables object with every table at its full size, ready to  */
        /* hand to GIF_TryEncodeInto for as many encodes as the caller        */
        /* likes.  The one way this library makes one; a caller building one  */
        /* by hand must give each table at least these sizes, or the encode   */
        /* refuses it.                                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     GIFT_clsEncodeTables : the new object.                         */
        /*--------------------------------------------------------------------*/

        public static GIFT_clsEncodeTables GIFT_Create()
        {
            GIFT_clsEncodeTables tbls;

            /* The wire table and the pending sub-block at their fixed sizes. */
            tbls                 = new GIFT_clsEncodeTables();
            tbls.GIFT_arrTable   = new byte[GIF_clsCodec.GIF_PALETTE_ENTRIES * GIF_clsCodec.GIF_RGB_STRIDE];
            tbls.GIFT_arrPending = new byte[GIF_clsCodec.GIF_SUB_BLOCK_MAX];

            /* The palette record with its five vectors; its lookup stack is    */
            /* the encode's own (GIF_TryEncodeInto's aiSearch), so none here.   */
            tbls.GIFT_palQuant                    = new GIFQ_clsQuantPalette();
            tbls.GIFT_palQuant.GIFQ_arrRed        = new byte[GIF_clsCodec.GIF_PALETTE_ENTRIES];
            tbls.GIFT_palQuant.GIFQ_arrGreen      = new byte[GIF_clsCodec.GIF_PALETTE_ENTRIES];
            tbls.GIFT_palQuant.GIFQ_arrBlue       = new byte[GIF_clsCodec.GIF_PALETTE_ENTRIES];
            tbls.GIFT_palQuant.GIFQ_arrSplitElt   = new byte[GIF_clsCodec.GIF_PALETTE_ENTRIES];
            tbls.GIFT_palQuant.GIFQ_arrSplitValue = new byte[GIF_clsCodec.GIF_PALETTE_ENTRIES];

            /* Ready for any number of encodes. */
            return(tbls);
        }
    }

    /*------------------------------------------------------------------------*/
    /* GIF_clsCodec:                                                          */
    /* The GIF codec, complete in both directions: stills and animation on    */
    /* the decode side, and on the encode side the container, the LZW writer, */
    /* an exact palette, adaptive quantisation with dithering, and animation. */
    /*                                                                        */
    /* PORTABILITY: pure array and integer work, no platform surface.         */
    /*------------------------------------------------------------------------*/

    public static class GIF_clsCodec
    {
        /*---------------------------------------------------------------------*/
        /* Block introducers, from the GIF89a specification.  Every one of     */
        /* these is the FIRST byte of a block, read where a block is expected. */
        /*---------------------------------------------------------------------*/

        public const int GIF_BLOCK_IMAGE     = 0x2C;     // image descriptor: a frame's geometry, flags, optional local table and LZW raster
        public const int GIF_BLOCK_EXTENSION = 0x21;     // extension introducer; the next byte names which extension
        public const int GIF_BLOCK_TRAILER   = 0x3B;     // end of the GIF stream; nothing follows

        /*--------------------------------------------------------------------*/
        /* Extension labels, the byte after GIF_BLOCK_EXTENSION.  A Graphic   */
        /* Control Extension governs the graphic block that follows it, a     */
        /* Plain Text block included.  This decoder skips comments and plain  */
        /* text, and reads the loop count from the NETSCAPE2.0 application    */
        /* extension.                                                         */
        /*--------------------------------------------------------------------*/

        public const int GIF_EXT_GRAPHIC_CONTROL = 0xF9; // disposal method, transparent index and delay
        public const int GIF_EXT_COMMENT         = 0xFE; // human-readable text; skipped
        public const int GIF_EXT_PLAIN_TEXT      = 0x01; // an obsolete text-rendering block; skipped
        public const int GIF_EXT_APPLICATION     = 0xFF; // application data; NETSCAPE2.0's loop count is read from here

        /*--------------------------------------------------------------------*/
        /* Bit masks in the packed bytes.  The logical screen descriptor and  */
        /* the image descriptor use the SAME bit for "a color table           */
        /* follows" and the same low three bits for its size, which is why    */
        /* one pair of constants serves both.                                 */
        /*--------------------------------------------------------------------*/

        public const int GIF_FLAG_COLOR_TABLE = 0x80;    // bit 7: a color table follows this descriptor
        public const int GIF_FLAG_INTERLACED  = 0x40;    // bit 6, IMAGE DESCRIPTOR ONLY: the raster arrives in four passes
        public const int GIF_FLAG_TABLE_SIZE  = 0x07;    // bits 0-2: the table holds 2 << n entries
        public const int GIF_FLAG_TRANSPARENT = 0x01;    // bit 0 of the Graphic Control Extension: the transparent index is meaningful
        public const int GIF_FLAG_DISPOSAL    = 0x1C;    // bits 2-4 of the same byte: the disposal method
        public const int GIF_DISPOSAL_SHIFT   = 2;       // how far to shift GIF_FLAG_DISPOSAL down to read it as a number

        /*--------------------------------------------------------------------*/
        /* THE FOUR DISPOSAL METHODS, from the GIF89a specification.  They    */
        /* say what happens to the canvas AFTER a frame has been shown, so    */
        /* they are applied when the NEXT frame arrives.                      */
        /*--------------------------------------------------------------------*/

        public const int GIF_DISPOSE_UNSPECIFIED = 0;    // no method given; treated exactly as "do not dispose"
        public const int GIF_DISPOSE_KEEP        = 1;    // leave the frame on the canvas
        public const int GIF_DISPOSE_BACKGROUND  = 2;    // clear the frame's own rectangle
        public const int GIF_DISPOSE_PREVIOUS    = 3;    // put the frame's rectangle back as it was before the frame drew

        /*--------------------------------------------------------------------*/
        /* The NETSCAPE application extension, which is where a loop count    */
        /* lives.  It is not in the GIF89a specification -- it is a           */
        /* convention from Netscape Navigator 2.0, and the one way of saying  */
        /* how many times to play that this decoder recognises.               */
        /*--------------------------------------------------------------------*/

        private const int    GIF_APP_ID_LENGTH   = 11;             // the identifier plus authentication code, as one span
        private const string GIF_APP_NETSCAPE    = "NETSCAPE2.0";  // the only application extension this decoder reads
        private const int    GIF_NETSCAPE_LOOP   = 1;              // sub-block byte 0 when the payload carries a loop count

        /*--------------------------------------------------------------------*/
        /* A GIF stores its delay in HUNDREDTHS of a second; this library and */
        /* FRM_clsFrameSet both work in milliseconds.                         */
        /*--------------------------------------------------------------------*/

        private const int GIF_DELAY_TO_MS = 10;          // multiply the wire value by this

        /*--------------------------------------------------------------------*/
        /* LZW limits.  The dictionary is capped at 4096 codes by the format  */
        /* -- twelve bits -- and stb sizes its table at 8192, which this file */
        /* keeps so the two can be diffed.  The spare half is never written:  */
        /* once the twelve-bit table is full the decoder learns nothing until */
        /* a clear code, as the GIF89a specification's cover sheet has it     */
        /* ("Deferred Clear Code in LZW Compression").  GIF_LZW_MAX_CODES is  */
        /* what the allocation and the depth bound use, and                   */
        /* GIF_LZW_CODE_LIMIT is the twelve-bit ceiling the code size stops   */
        /* growing at.                                                        */
        /*--------------------------------------------------------------------*/

        public const int GIF_LZW_MAX_CODES   = 8192;     // entries in the dictionary arrays, matching stb's codes[8192]
        public const int GIF_LZW_CODE_LIMIT  = 0x0FFF;   // 4095: the largest code a twelve-bit stream can name
        public const int GIF_LZW_MAX_MINIMUM = 12;       // the largest LZW minimum code size this decoder tolerates (its first codes then 13 bits wide); an encoder writes 2..8; anything above is refused as corrupt

        /*--------------------------------------------------------------------*/
        /* A color table entry is four bytes here -- RGBA -- although the     */
        /* file stores three.  The alpha is synthesised: 255 for every entry  */
        /* except the transparent index, which gets 0.                        */
        /*--------------------------------------------------------------------*/

        public const int GIF_PALETTE_ENTRIES = 256;      // the largest table the format allows
        public const int GIF_PALETTE_STRIDE  = 4;        // bytes per entry once alpha is attached
        public const int GIF_CHANNELS        = 4;        // the canvas is always RGBA; see GIF_TryBuildImage for why

        /*--------------------------------------------------------------------*/
        /* The color tables a caller of GIF_TryDecodeInto supplies, the       */
        /* global and the local one each this many bytes or more; the three   */
        /* dictionary tables and the emit stack are GIF_LZW_MAX_CODES entries */
        /* each.                                                              */
        /*--------------------------------------------------------------------*/

        public const int GIF_DECODE_PALETTE_BYTES = GIF_PALETTE_ENTRIES * GIF_PALETTE_STRIDE;   // 1024: one color table, 256 entries of RGBA

        /*--------------------------------------------------------------------*/
        /* THE ALPHA TEST stb APPLIES WHEN DRAWING, kept exactly.  A palette  */
        /* entry's alpha is only ever 0 or 255 here, so any threshold between */
        /* them behaves the same -- but the constant is named rather than     */
        /* written as a bare 128, because the reason it is a THRESHOLD rather */
        /* than a comparison against zero is not obvious and would invite     */
        /* someone to "simplify" it.                                          */
        /*--------------------------------------------------------------------*/

        public const int GIF_ALPHA_DRAW_ABOVE = 128;     // a palette entry with alpha above this is drawn; at or below, the pixel is left alone

        /*--------------------------------------------------------------------*/
        /* The signature.  Six bytes: "GIF" then a two-digit revision then    */
        /* 'a'.  This decoder takes the two revisions it knows, 87a and 89a.  */
        /*--------------------------------------------------------------------*/

        private const int GIF_SIG_LENGTH = 6;            // bytes in "GIF87a" or "GIF89a"

        /*--------------------------------------------------------------------*/
        /* THE TRANSPARENCY TRI-STATE.                                        */
        /*                                                                    */
        /* WHY THREE VALUES AND NOT A BOOL.  Three separate things hide       */
        /* behind "is palette entry 0 a color": whether the file DECLARES a   */
        /* transparent index, whether an index is RESERVED out of the table,  */
        /* and whether an animation can DELTA-ENCODE, which needs an index to */
        /* mark unchanged pixels.  One of them is not the caller's to choose  */
        /* -- a source carrying real transparency needs an index, and         */
        /* producing a file without one would turn transparent pixels into    */
        /* some opaque color.  That is the silent lossy narrowing this        */
        /* library refuses everywhere else, so GIF_TRANSPARENCY_NONE asked of */
        /* such an image is a REFUSAL rather than an override -- which is     */
        /* precisely why AUTO has to exist as the default.                    */
        /*--------------------------------------------------------------------*/

        public const int GIF_TRANSPARENCY_AUTO    = 0;   // default: reserve for source holes or multi-frame delta encoding
        public const int GIF_TRANSPARENCY_NONE    = 1;   // never declare one, so every table entry is a color; refused when the source has transparent pixels
        public const int GIF_TRANSPARENCY_RESERVE = 2;   // always reserve index 0, even for a fully opaque image

        /*-----------------------------------------------------------------------*/
        /* THE LOOP-COUNT SENTINEL.                                              */
        /*                                                                       */
        /* GIFOPT_iLoopCount is read LITERALLY for 0 to 65535, and ZERO MEANS    */
        /* FOREVER.  Only this sentinel defers to                                */
        /* FRM_clsFrameSet.FRM_iLoopCount.                                       */
        /*                                                                       */
        /* WHY A SENTINEL IS SAFE HERE WHEN GIFOPT_iPaletteSize REFUSES ONE,     */
        /* which is the obvious objection since the two sit in the same          */
        /* class.  Two reasons, and the second is the load-bearing one:          */
        /*                                                                       */
        /*   - It is NAMED, not implied.  The harm to avoid is a zeroed          */
        /*     object falling SILENTLY into a meaning, not sentinels as such     */
        /*     -- the same line RESAMP_clsResampler's                            */
        /*     RESAMP_ALPHA_PREMULTIPLIED draws at zero.                         */
        /*                                                                       */
        /*   - A ZEROED STRUCT CANNOT REACH THE ENCODER AT ALL.                  */
        /*     GIFOPT_iPaletteSize refuses 0, so a default-constructed           */
        /*     GIFOPT_clsEncodeOptions is rejected long before the loop count is */
        /*     read.  A caller must go through GIF_DefaultEncodeOptions or       */
        /*     set the fields deliberately -- which is exactly the condition     */
        /*     under which -1 cannot be mistaken for "uninitialised".            */
        /*                                                                       */
        /* ANY OTHER NEGATIVE VALUE IS REFUSED by GIF_TryEncodeFrames rather     */
        /* than read as the sentinel: this is a documented constant, not         */
        /* "negative means default".  The single-frame GIF_TryEncode ignores     */
        /* the field, so it refuses nothing there.                               */
        /*-----------------------------------------------------------------------*/

        public const int GIFOPT_LOOP_FROM_FRAMES = -1;   // take the count from FRM_clsFrameSet.FRM_iLoopCount; the default

        /*--------------------------------------------------------------------*/
        /* ENCODE LIMITS AND THE WIRE CONSTANTS THAT GO WITH THEM.            */
        /*--------------------------------------------------------------------*/

        public const int GIF_SUB_BLOCK_MAX     = 255;    // the largest sub-block the one-byte length prefix can describe
        public const int GIF_ENCODE_MIN_WIDTH  = 2;      // the smallest LZW minimum code size the format allows, even for a two-color table
        public const int GIF_ENCODE_MAX_WIDTH  = 8;      // the largest one an encoder can need: a 256-entry table
        public const int GIF_PALETTE_MINIMUM   = 2;      // the smallest color table the size field can describe
        public const int GIF_RGB_STRIDE        = 3;      // bytes per entry ON THE WIRE, where there is no alpha
        public const int GIF_MAX_DIMENSION     = 65535;  // the logical screen fields are unsigned 16-bit
        public const int GIF_MAX_LOOP_COUNT    = 65535;  // the NETSCAPE extension's count is two little-endian bytes
        public const int GIF_BLOCK_TERMINATOR  = 0x00;   // the zero length that ends a sub-block chain
        public const int GIF_GCE_PAYLOAD_SIZE  = 4;      // the Graphic Control Extension's fixed block size byte

        /*--------------------------------------------------------------------*/
        /* The LZW encoder's string table, an open-addressed map in one int   */
        /* array (keys, then values): twice the complete twelve-bit code      */
        /* space in slots, so it is never more than half full, and the        */
        /* fold-and-multiply hash's multiplier.                               */
        /*--------------------------------------------------------------------*/

        public const int  GIF_DICTIONARY_SLOTS = (GIF_LZW_CODE_LIMIT + 1) * 2;   // 8192 slots
        public const int  GIF_DICTIONARY_INTS  = GIF_DICTIONARY_SLOTS * 2;       // 16384 ints: the keys (plus one, 0 empty), then the codes
        private const uint GIF_HASH_MULTIPLIER = 2654435761u;                    // the golden-ratio multiplier; slot order never sets a code
        public const int  GIF_EXACT_SEEN_SLOTS = GIF_PALETTE_ENTRIES * 2;        // 512 slots: the exact palette's colors-seen map, twice the colors it can hold
        public const int  GIF_EXACT_SEEN_INTS  = GIF_EXACT_SEEN_SLOTS * 2;       // 1024 ints: the colors (plus one, 0 empty), then their indices

        /*--------------------------------------------------------------------*/
        /* Fields only the ENCODER writes; this file's decoder reads none of  */
        /* them (its frame defaults, no disposal and no delay, are its own).  */
        /* They are what a conventional file carries.                         */
        /*--------------------------------------------------------------------*/

        private const int GIF_COLOR_RESOLUTION = 0x70;   // bits 6-4 of the screen descriptor: 7 means eight bits per primary
        private const int GIF_STILL_DISPOSAL   = 0x00;   // bits 4-2 of the extension byte: a still frame specifies no disposal
        private const int GIF_STILL_DELAY      = 0;      // hundredths of a second; a still image does not wait

        /*--------------------------------------------------------------------*/
        /* QUANTISATION CONSTANTS.                                            */
        /*--------------------------------------------------------------------*/

        /* The starting "best" distance for a palette search.  The search         */
        /* clamps its wanted color into 0..255 before measuring anything, so      */
        /* every L1 distance it measures is at most 765 -- three channels, 255    */
        /* apart each -- and any entry beats this.  The round number is gif-h's   */
        /* and is kept so the two can be diffed.                                  */
        public const int GIF_QUANT_WORST_DIFF = 1000000;  // larger than any achievable sum of three channel differences

        /* Floyd-Steinberg works in a buffer scaled by this, so that error     */
        /* smaller than one color count survives being carried to the next     */
        /* pixel.  Any scale of 16 or more keeps a 1/16 share of a one-count   */
        /* error non-zero; 256 is gif-h's, kept so the two diff, and carries   */
        /* eight bits of fraction where 16 would carry four.                   */
        public const int GIF_DITHER_SCALE = 256;          // fixed-point scale for the dither's working buffer

        /* The highest value a channel of the dither's working buffer may        */
        /* hold: twice the color range, scaled.  Ordinary dithering overshoots   */
        /* 255 by at most one pixel's error and never comes near it.  It binds   */
        /* only where the palette has no entry bright enough in a channel to     */
        /* pay that channel's error back, which then grows on every pixel of a   */
        /* flat run without limit and, in a long enough run, past an int's       */
        /* range -- so the buffer is held here instead, every value below it     */
        /* untouched.                                                            */
        public const int GIF_DITHER_CEILING = 2 * byte.MaxValue * GIF_DITHER_SCALE;  // 130 560: the working buffer's per-channel ceiling, scaled

        /* The palette tree is walked by loops over explicit stacks, never by   */
        /* recursion.  Each walk pushes only the children of the node in hand   */
        /* and takes the newest entry first, so what waits on a stack is at     */
        /* most one sibling for each level above that node.  A 256-entry        */
        /* table's tree has GIF_ENCODE_MAX_WIDTH interior levels, so a stack    */
        /* one longer than that can never overflow.                             */
        public const int GIF_QUANT_STACK_DEPTH = GIF_ENCODE_MAX_WIDTH + 1;  // entries in the split's and the search's stacks

        /* A search-stack entry's plane distance when its node is to be         */
        /* visited whatever the best distance so far.  Every real distance to   */
        /* a split plane is 0 or more, so this one can never be mistaken for    */
        /* a far side waiting on the prune test.                                */
        public const int GIF_QUANT_VISIT_ALWAYS = -1;     // the search stack's "no prune test" distance

        /* The search's whole stack as one caller buffer: the node numbers,   */
        /* then the plane distances.                                          */
        public const int GIF_QUANT_SEARCH_INTS = 2 * GIF_QUANT_STACK_DEPTH;  // 18 ints: the lookup stack's node numbers, then its distances

        /*--------------------------------------------------------------------*/
        /* THIS THREAD's OWN SMALL ENCODE TABLES.  Where a small fixed array  */
        /* is needed, or a caller passes null for a                           */
        /* small fixed table, the encoder uses one of these instead: made     */
        /* on a thread's first use and reused by every encode after it on     */
        /* that thread, so a steady caller allocates nothing for them and two */
        /* threads encoding at once never share one.  [ThreadStatic] fields   */
        /* take no initializer (one would run on the first thread only), so   */
        /* each is made where it is first wanted.                             */
        /*--------------------------------------------------------------------*/

        [ThreadStatic] private static int[]                Gif_aiSplitOffset;  // GIF_QuantSplitPalette's stack: each waiting node's first pixel, GIF_QUANT_STACK_DEPTH entries
        [ThreadStatic] private static int[]                Gif_aiSplitPixels;  // the same stack: each waiting node's pixel count
        [ThreadStatic] private static int[]                Gif_aiSplitNode;    // the same stack: each waiting node's heap index
        [ThreadStatic] private static int[]                Gif_aiSplitLevel;   // the same stack: each waiting node's depth
        [ThreadStatic] private static int[]                Gif_aiSeenMap;      // GIF_TryEncodeSizes' colors-seen map, and GIF_TryEncodeInto's when the caller passes null (the one is done before the other starts), GIF_EXACT_SEEN_INTS ints
        [ThreadStatic] private static int[]                Gif_aiEncodeStrings;// GIF_TryEncodeInto's LZW dictionary when the caller passes null, GIF_DICTIONARY_INTS ints
        [ThreadStatic] private static int[]                Gif_aiQuantSearch;  // the quantiser's lookup stack when the caller passes null, GIF_QUANT_SEARCH_INTS ints
        [ThreadStatic] private static GIFQ_clsQuantPalette Gif_palQuant;       // GIF_TryQuantiseToPaletteInto's palette record when the caller passes null
        [ThreadStatic] private static GIFT_clsEncodeTables Gif_tblsEncode;     // GIF_TryEncodeInto's tables object when the caller passes null

        /*--------------------------------------------------------------------*/
        /* GIF_TryParseHeader:                                                */
        /*                                                                    */
        /* Reads the signature and the logical screen descriptor, and the     */
        /* global color table when one is present.                            */
        /*                                                                    */
        /* PUBLIC so a caller can parse a header directly, without a raster   */
        /* behind it.                                                         */
        /*                                                                    */
        /* THE VERSION IS RECORDED BUT NOT ENFORCED, deliberately.  A GIF87a  */
        /* file carrying an 89a-only block is malformed by the letter of the  */
        /* specification, and this decoder reads it anyway: refusing would    */
        /* reject a picture it can draw.  Nothing in this library reads the   */
        /* flag once it is set; it is kept for a caller.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     rdrIo    : Positioned at the first byte of the file.  Advanced */
        /*                past the header and the global table.  A null       */
        /*                reader throws ArgumentNullException.                */
        /*     stateIo  : Receives the palette and the descriptor fields.  A  */
        /*                null state throws likewise.                         */
        /*     hdrOut   : Receives the parsed header, or null on failure.     */
        /*     sReason  : Receives "" on success, or why the file was         */
        /*                refused.                                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the header is present and                 */
        /*                self-consistent.                                    */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryParseHeader(BYTER_clsReader rdrIo, GIFS_clsDecodeState stateIo,
                                              out GIFH_clsHeader hdrOut, out string sReason)
        {
            GIFH_clsHeader hdr;
            byte[]         arrSig;
            int            iVersion;
            int            iEntries;
            int            iValue;

            /* Fail closed: no header unless the last lines are reached. */
            hdrOut  = null;
            sReason = "";

            if (rdrIo == null)
            {   /* A null reader is a CALLER bug, not malformed image data. */
                throw new ArgumentNullException("rdrIo");
            }

            if (stateIo == null)
            {   /* Likewise -- the caller owns the state object. */
                throw new ArgumentNullException("stateIo");
            }

            if (!rdrIo.BYTER_TryReadBytes(GIF_SIG_LENGTH, out arrSig))
            {   /* Fewer than six bytes: this cannot be a GIF at all.  (No   */
                /* memory for the copy is the runtime's.)                    */
                sReason = "GIF: the file is too short to hold a signature";
                return(false);
            }

            /* The first four bytes never vary between the two revisions, so   */
            /* they are checked together and the revision digit separately.    */
            if (arrSig[0] != (byte)'G' || arrSig[1] != (byte)'I' ||
                arrSig[2] != (byte)'F' || arrSig[3] != (byte)'8')
            {   /* Not a GIF.  Said plainly, because that is what a caller   */
                /* handing us the wrong bytes most needs told.               */
                sReason = "GIF: the file does not begin with a GIF signature";
                return(false);
            }

            /* The digit that tells the two revisions apart. */
            iVersion = (int)arrSig[4];

            if (iVersion != (int)'7' && iVersion != (int)'9')
            {   /* Not one of the two revisions this decoder knows: refused. */
                sReason = "GIF: revision '8" + ((char)iVersion).ToString() +
                          "' is not 87a or 89a";
                return(false);
            }

            if (arrSig[5] != (byte)'a')
            {   /* The trailing 'a' is part of the signature, not decoration. */
                sReason = "GIF: the signature does not end with 'a'";
                return(false);
            }

            /* The signature passed.  A fresh header record, every field zero   */
            /* until the reads below set it.                                    */
            hdr = new GIFH_clsHeader();

            /* Record the accepted revision without enforcing later block versions. */
            hdr.GIFH_bIs89a = (iVersion == (int)'9');

            /* EVERY MULTI-BYTE FIELD IN A GIF IS LITTLE-ENDIAN, so the LE   */
            /* reader is used deliberately here and the BE one appears       */
            /* nowhere in this file.                                         */
            if (!rdrIo.BYTER_TryReadU16LE(out iValue))
            {   /* Truncated inside the logical screen descriptor. */
                sReason = "GIF: the file ends inside the logical screen width";
                return(false);
            }

            /* The canvas's width, not the frame's. */
            hdr.GIFH_iWidth = iValue;

            if (!rdrIo.BYTER_TryReadU16LE(out iValue))
            {   /* Truncated one field later. */
                sReason = "GIF: the file ends inside the logical screen height";
                return(false);
            }

            /* The canvas's height. */
            hdr.GIFH_iHeight = iValue;

            if (!rdrIo.BYTER_TryReadU8(out iValue))
            {   /* Truncated at the packed flags byte. */
                sReason = "GIF: the file ends at the logical screen flags";
                return(false);
            }

            /* The packed byte: the global table's flag and size bits, used below. */
            hdr.GIFH_iFlags = iValue;

            if (!rdrIo.BYTER_TryReadU8(out iValue))
            {   /* Truncated at the background index. */
                sReason = "GIF: the file ends at the background color index";
                return(false);
            }

            /* Only the first frame's fill ever reads this. */
            hdr.GIFH_iBackgroundIndex = iValue;

            if (!rdrIo.BYTER_TryReadU8(out iValue))
            {   /* Truncated at the aspect ratio. */
                sReason = "GIF: the file ends at the pixel aspect ratio";
                return(false);
            }

            /* Kept on the header and never applied: pixels stay square here. */
            hdr.GIFH_iAspectRatio = iValue;

            /* A ZERO DIMENSION IS REFUSED HERE rather than being allowed to   */
            /* produce an empty buffer downstream.  IMG_clsBuffer's own        */
            /* validation requires at least one pixel each way, so accepting   */
            /* it would only move the failure somewhere less informative.      */
            if (hdr.GIFH_iWidth < 1 || hdr.GIFH_iHeight < 1)
            {   /* A screen with no area cannot hold a picture. */
                sReason = "GIF: the logical screen is " +
                          hdr.GIFH_iWidth.ToString() + "x" +
                          hdr.GIFH_iHeight.ToString() + ", which has no area";
                return(false);
            }

            /* Bit 7, lifted out for the tests below. */
            hdr.GIFH_bHasGlobalTable = ((hdr.GIFH_iFlags & GIF_FLAG_COLOR_TABLE) != 0);

            /* The size field is an EXPONENT, not a count: n means 2 << n   */
            /* entries, so 7 means 256 and 0 means 2.  There is no way to   */
            /* express a table of one entry or of an odd size.              */
            iEntries = 0;

            if (hdr.GIFH_bHasGlobalTable)
            {   /* Bit 7 says a global table follows the descriptor. */
                iEntries = 2 << (hdr.GIFH_iFlags & GIF_FLAG_TABLE_SIZE);
            }

            /* Zero when there is no table, so the field cannot mislead. */
            hdr.GIFH_iGlobalTableEntries = iEntries;

            /* Carry the descriptor fields into the decode state before the    */
            /* table is read, because GIF_TryParseColorTable writes into the   */
            /* state's palette array.                                          */
            stateIo.GIFS_iWidth           = hdr.GIFH_iWidth;
            stateIo.GIFS_iHeight          = hdr.GIFH_iHeight;
            stateIo.GIFS_iFlags           = hdr.GIFH_iFlags;

            if (hdr.GIFH_iBackgroundIndex < iEntries)
            {   /* An index inside the global table: the color the first   */
                /* frame's undrawn pixels are painted with.                */
                stateIo.GIFS_iBackgroundIndex = hdr.GIFH_iBackgroundIndex;
            }
            else
            {   /* No global table, where GIF89a has the field ignored, or   */
                /* an index past its end, which this decoder treats the      */
                /* same way by its own choice: the state holds zero, which   */
                /* the first frame's fill leaves transparent, rather than    */
                /* painting an empty entry's zeros as opaque black.          */
                stateIo.GIFS_iBackgroundIndex = 0;
            }

            /* NO TRANSPARENT INDEX IS IN FORCE UNTIL A GRAPHIC CONTROL        */
            /* EXTENSION SAYS SO.  Minus one rather than zero, because zero    */
            /* is a perfectly ordinary palette index and a decoder that used   */
            /* it as the sentinel would silently punch holes in every image    */
            /* whose first palette entry is used.                              */
            stateIo.GIFS_iTransparentIndex = -1;

            if (stateIo.GIFS_arrGlobalPalette == null)
            {   /* First use of this state object: give it its palettes, two   */
                /* small fixed arrays whose out-of-memory is the runtime's.    */
                stateIo.GIFS_arrGlobalPalette =
                    new byte[GIF_PALETTE_ENTRIES * GIF_PALETTE_STRIDE];
                stateIo.GIFS_arrLocalPalette =
                    new byte[GIF_PALETTE_ENTRIES * GIF_PALETTE_STRIDE];
            }

            if (hdr.GIFH_bHasGlobalTable)
            {   /* Read the global table, with no transparent index yet --     */
                /* the Graphic Control Extension that names one has not been   */
                /* seen, and it will punch the alpha when it arrives.          */
                if (!GIF_TryParseColorTable(rdrIo, stateIo.GIFS_arrGlobalPalette,
                                            iEntries, -1, out sReason))
                {   /* The table is truncated. */
                    return(false);
                }
            }

            /* Handed to the caller only now that the whole header has been read. */
            hdrOut = hdr;

            /* The screen is described and the global palette, if any, is in   */
            /* hand; the caller may now allocate a canvas and walk blocks.     */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryParseColorTable:                                            */
        /*                                                                    */
        /* Reads one color table of iEntries three-byte RGB entries and       */
        /* stores them as four-byte RGBA.                                     */
        /*                                                                    */
        /* THE ENTRIES ARE STORED RGBA, WHICH IS DEVIATION 2 (see the file    */
        /* header).  stb stores them B, G, R, A and un-swaps at every pixel;  */
        /* its background fill forgets to, and emits the background color     */
        /* with red and blue exchanged.  Storing the natural order removes    */
        /* both the per-pixel swap and the bug.                               */
        /*                                                                    */
        /* ENTRIES BEYOND iEntries ARE LEFT ALONE, not cleared.  A frame may  */
        /* name an index its own table does not define, and GIF_PutPixel      */
        /* masks an index to 0..255, so it stays inside the 256-entry array   */
        /* and reads whatever is there: zero, undrawn, in a table never       */
        /* filled that far, or an earlier local table's color.  Clearing      */
        /* would cost writes per frame to change only such a file's pixels.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     rdrIo         : Positioned at the first table byte.  Advanced  */
        /*                     past the whole table.  Not tested: a null      */
        /*                     reader throws NullReferenceException.          */
        /*     arrPaletteIo  : Receives the entries; at least 256 * 4 bytes.  */
        /*                     Neither null nor length is tested: a null      */
        /*                     array throws NullReferenceException and a      */
        /*                     shorter one IndexOutOfRangeException.          */
        /*     iEntries      : How many entries to read, 2 to 256; not        */
        /*                     tested here.                                   */
        /*     iTransparent  : Palette index to give an alpha of zero, or -1  */
        /*                     when no index is transparent.                  */
        /*     sReason       : Receives "" or why the table was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when the whole table was present.         */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryParseColorTable(BYTER_clsReader rdrIo, byte[] arrPaletteIo,
                                                  int iEntries, int iTransparent,
                                                  out string sReason)
        {
            int iRed;
            int iGreen;
            int iBlue;
            int iBase;
            int i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            for (i = 0; i < iEntries; i++)
            {   /* One three-byte entry per iteration, in file order. */
                if (!rdrIo.BYTER_TryReadU8(out iRed) ||
                    !rdrIo.BYTER_TryReadU8(out iGreen) ||
                    !rdrIo.BYTER_TryReadU8(out iBlue))
                {   /* The table is cut short.  Naming the entry that failed   */
                    /* tells a reader how much of the table was present.       */
                    sReason = "GIF: the color table ends after " +
                              i.ToString() + " of " + iEntries.ToString() +
                              " entries";
                    return(false);
                }

                /* Stored R, G, B in the file's own order; see the header. */
                iBase = i * GIF_PALETTE_STRIDE;

                arrPaletteIo[iBase]     = (byte)iRed;
                arrPaletteIo[iBase + 1] = (byte)iGreen;
                arrPaletteIo[iBase + 2] = (byte)iBlue;

                if (i == iTransparent)
                {   /* This is the index the Graphic Control Extension named. */
                    arrPaletteIo[iBase + 3] = 0;
                }
                else
                {   /* Every other entry is fully opaque. */
                    arrPaletteIo[iBase + 3] = (byte)IMG_clsBuffer.IMG_OPAQUE_8;
                }
            }

            /* The whole table was read and is now RGBA. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryAllocateCanvas:                                             */
        /*                                                                    */
        /* Allocates the canvas and its history once the screen size is       */
        /* known, and the LZW dictionary that goes with them.  Disposal 3's   */
        /* restore buffer is not among them: GIF_TryDecodeNextFrame makes it  */
        /* when a frame first asks for disposal 3, so a file with no such     */
        /* frame never pays for one -- a still whose one frame asks for it    */
        /* does, though nothing after that frame uses it.                     */
        /*                                                                    */
        /* THE CANVAS STARTS FULLY TRANSPARENT, which is not the same as      */
        /* starting at the background color.  A GIF's first frame may leave   */
        /* pixels undrawn, and what belongs there is decided AFTER the frame  */
        /* by GIF_FillFirstFrameBackground, which needs to know which pixels  */
        /* were drawn -- so the canvas cannot be pre-painted.  A C# array is  */
        /* already zero-filled, so this costs nothing and stb's three memsets */
        /* have no counterpart here.                                          */
        /*                                                                    */
        /* The canvas and the history are sized by the screen, so no memory   */
        /* for them answers false; the four dictionary arrays after them are  */
        /* a fixed size, GIF_LZW_MAX_CODES entries each, small objects whose  */
        /* out-of-memory is the runtime's.                                    */
        /*                                                                    */
        /* WITH THE CALLER's BUFFERS -- GIFS_bCallerBuffers, set by           */
        /* GIF_TryDecodeInto and GIF_TryDecodeFramesInto -- nothing is made:  */
        /* each attached buffer is checked against the screen (a short or     */
        /* missing one refused) and the canvas, the history and the           */
        /* dictionary are cleared over what the screen needs, so the decode   */
        /* starts exactly as on fresh arrays.                                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : Has its width and height set; receives the buffers. */
        /*                Not tested: a null state throws                     */
        /*                NullReferenceException.                             */
        /*     sReason  : Receives "" or why the allocation was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when every buffer exists.                      */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryAllocateCanvas(GIFS_clsDecodeState stateIo, out string sReason)
        {
            int iPixels;
            int iCanvasBytes;

            /* The screen's size, tested in 64 bits before anything is made   */
            /* or cleared; Gif_TryCheckScreen says why.                       */
            if (!Gif_TryCheckScreen(stateIo.GIFS_iWidth, stateIo.GIFS_iHeight, out sReason))
            {   /* The canvas cannot be addressed by a C# array index. */
                return(false);
            }

            /* The narrowings the test above has made safe. */
            iPixels      = stateIo.GIFS_iWidth * stateIo.GIFS_iHeight;
            iCanvasBytes = iPixels * GIF_CHANNELS;

            if (stateIo.GIFS_bCallerBuffers)
            {   /* An Into decode attached the caller's buffers, so nothing      */
                /* is made here.  Each must hold what the screen needs: the      */
                /* Into has checked, but this function is public and a caller    */
                /* could set the flag itself, and Array.Clear on a short array   */
                /* would throw where the contract promises a refusal.            */
                if (stateIo.GIFS_arrOut == null || stateIo.GIFS_arrOut.Length < iCanvasBytes ||
                    stateIo.GIFS_arrHistory == null || stateIo.GIFS_arrHistory.Length < iPixels ||
                    (stateIo.GIFS_arrRestore != null && stateIo.GIFS_arrRestore.Length < iCanvasBytes) ||
                    stateIo.GIFS_arrCodePrefix == null || stateIo.GIFS_arrCodePrefix.Length < GIF_LZW_MAX_CODES ||
                    stateIo.GIFS_arrCodeFirst == null || stateIo.GIFS_arrCodeFirst.Length < GIF_LZW_MAX_CODES ||
                    stateIo.GIFS_arrCodeSuffix == null || stateIo.GIFS_arrCodeSuffix.Length < GIF_LZW_MAX_CODES ||
                    stateIo.GIFS_arrEmitStack == null || stateIo.GIFS_arrEmitStack.Length < GIF_LZW_MAX_CODES)
                {   /* A buffer missing or too short for this screen: refused. */
                    sReason = "GIF: the caller's buffers are smaller than a logical screen of " +
                              stateIo.GIFS_iWidth.ToString() + "x" +
                              stateIo.GIFS_iHeight.ToString() + " needs";
                    return(false);
                }

                /* A fresh array's zeros, made by hand: the canvas starts fully   */
                /* transparent and the history empty, each over the screen's      */
                /* extent only, so a longer reused buffer's tail is never         */
                /* touched.  The dictionary is cleared too, so a reused table     */
                /* starts as a fresh one would; the restore buffer, the           */
                /* caller's or null, is filled before it is ever read.            */
                Array.Clear(stateIo.GIFS_arrOut, 0, iCanvasBytes);
                Array.Clear(stateIo.GIFS_arrHistory, 0, iPixels);
                Array.Clear(stateIo.GIFS_arrCodePrefix, 0, GIF_LZW_MAX_CODES);
                Array.Clear(stateIo.GIFS_arrCodeFirst, 0, GIF_LZW_MAX_CODES);
                Array.Clear(stateIo.GIFS_arrCodeSuffix, 0, GIF_LZW_MAX_CODES);
                Array.Clear(stateIo.GIFS_arrEmitStack, 0, GIF_LZW_MAX_CODES);

                /* One canvas row in bytes; the frame walk sets it again. */
                stateIo.GIFS_iLineSize = stateIo.GIFS_iWidth * GIF_CHANNELS;

                /* The caller's buffers, cleared and in place. */
                return(true);
            }

            try
            {   /* The canvas and its history, for a still image as for an        */
                /* animation; disposal 3's restore buffer is made only when a     */
                /* frame first asks for it (GIF_TryDecodeNextFrame), so most      */
                /* files pay for none.  A size under the limit can still be       */
                /* more than the machine has, from a header of a few bytes, and   */
                /* that is a refusal, never an exception out of the decoder.      */
                stateIo.GIFS_arrOut        = new byte[iPixels * GIF_CHANNELS];
                stateIo.GIFS_arrHistory    = new byte[iPixels];
                stateIo.GIFS_arrRestore    = null;
            }
            catch (OutOfMemoryException)
            {   /* Not enough memory for the canvases: refused. */
                sReason = "GIF: a logical screen of " +
                          stateIo.GIFS_iWidth.ToString() + "x" +
                          stateIo.GIFS_iHeight.ToString() +
                          " needs more memory than is available";
                return(false);
            }

            /* The dictionary and the emit stack, sized as stb's codes[8192]. */
            stateIo.GIFS_arrCodePrefix = new short[GIF_LZW_MAX_CODES];
            stateIo.GIFS_arrCodeFirst  = new byte[GIF_LZW_MAX_CODES];
            stateIo.GIFS_arrCodeSuffix = new byte[GIF_LZW_MAX_CODES];
            stateIo.GIFS_arrEmitStack  = new byte[GIF_LZW_MAX_CODES];

            /* One canvas row in bytes; the frame walk sets it again. */
            stateIo.GIFS_iLineSize = stateIo.GIFS_iWidth * GIF_CHANNELS;

            /* The canvas, its companions and the dictionary all exist. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_TryCheckScreen:                                                */
        /*                                                                    */
        /* Whether a logical screen's canvas -- width x height x 4 bytes --   */
        /* can be held in one C# array, refused in the words every decode     */
        /* path uses: the canvas set-up, GIF_TryMeasureDecode and             */
        /* GIF_TryDecodeInto share it so their refusals cannot drift apart.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iWidth   : The screen's width, from the header.                */
        /*     iHeight  : The screen's height, from the header.               */
        /*     sReason  : Receives "" or why the screen is refused.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the canvas's size fits an int.            */
        /*--------------------------------------------------------------------*/

        private static bool Gif_TryCheckScreen(int iWidth, int iHeight, out string sReason)
        {
            long lBytes;

            /* Stays "" unless the refusal below replaces it. */
            sReason = "";

            /* THE PRODUCT IS COMPUTED IN 64 BITS BEFORE ANYTHING IS           */
            /* ALLOCATED.  A GIF's dimensions are sixteen bits each, so the    */
            /* worst case is 65535 x 65535 x 4, which is over seventeen        */
            /* thousand million and overflows a signed int to a NEGATIVE       */
            /* number -- and a negative length reaches new byte[] as an        */
            /* exception rather than as the refusal this library's contract    */
            /* requires.  Checking in long is what keeps THAT a refusal; the   */
            /* canvas set-up's allocation then catches a size that fits an     */
            /* index but not the machine.                                      */
            lBytes = (long)iWidth * (long)iHeight * (long)GIF_CHANNELS;

            if (lBytes > (long)int.MaxValue)
            {   /* The canvas cannot be addressed by a C# array index. */
                sReason = "GIF: a logical screen of " +
                          iWidth.ToString() + "x" +
                          iHeight.ToString() +
                          " needs more than two gigabytes of canvas";
                return(false);
            }

            /* The canvas fits. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_EmitCode:                                                      */
        /*                                                                    */
        /* Writes the whole character string one LZW code stands for, in the  */
        /* order the picture needs it.                                        */
        /*                                                                    */
        /* THIS IS DEVIATION 1.  A dictionary entry stores the index of the   */
        /* code it EXTENDS plus the one character it appends, so the string   */
        /* is a backward chain and the characters come out in reverse.  stb   */
        /* resolves that by recursing into itself before writing anything.    */
        /* A chain may reach thousands of characters, and in C# a stack       */
        /* overflow cannot be caught -- it terminates the process -- so a     */
        /* damaged GIF would end the process rather than be refused.          */
        /*                                                                    */
        /* THE DEPTH BOUND IS A GUARD.  The raster decoder only ever writes   */
        /* an entry whose prefix is an index BELOW its own, with roots        */
        /* carrying -1, so through it the walk ends in fewer than             */
        /* GIF_LZW_MAX_CODES steps and this cannot fire.  It covers a         */
        /* caller of this public function that built its own dictionary.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : Supplies the dictionary and the write cursor.  Not  */
        /*                tested: a null state throws NullReferenceException, */
        /*                and a caller's own dictionary naming an index past  */
        /*                an array IndexOutOfRangeException.                  */
        /*     iCode    : The code to expand and draw.                        */
        /*     sReason  : Receives "" or why the code was refused.            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the string was drawn or clipped at the    */
        /*                frame's bottom edge; false when its chain is longer */
        /*                than the dictionary can be.                         */
        /*--------------------------------------------------------------------*/

        public static bool GIF_EmitCode(GIFS_clsDecodeState stateIo, int iCode, out string sReason)
        {
            int iDepth;
            int iWalk;
            int i;

            /* The stack starts empty and the walk at the code itself. */
            sReason = "";
            iDepth  = 0;
            iWalk   = iCode;

            while (iWalk >= 0)
            {   /* Walk the prefix chain, collecting suffixes as we go.  They   */
                /* come out last-character-first, which is why they are         */
                /* stacked rather than written.                                 */
                if (iDepth >= GIF_LZW_MAX_CODES)
                {   /* Longer than the dictionary can possibly be, so the   */
                    /* chain must be corrupt.  Refuse rather than spin.     */
                    sReason = "GIF: an LZW code expands to a chain longer " +
                              "than the dictionary, so the dictionary is corrupt";
                    return(false);
                }

                /* This code's character goes on the stack, then its prefix's turn. */
                stateIo.GIFS_arrEmitStack[iDepth] = stateIo.GIFS_arrCodeSuffix[iWalk];
                iDepth = iDepth + 1;
                iWalk  = (int)stateIo.GIFS_arrCodePrefix[iWalk];
            }

            for (i = iDepth - 1; i >= 0; i--)
            {   /* Replay forwards: the deepest prefix is the first character. */
                GIF_PutPixel(stateIo, (int)stateIo.GIFS_arrEmitStack[i]);
            }

            /* The whole string is on the canvas, or was clipped away by the    */
            /* frame's bottom edge, which GIF_PutPixel decides per character.   */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* GIF_PutPixel:                                                       */
        /*                                                                     */
        /* Draws one palette index at the write cursor and advances it,        */
        /* including across the interlace passes.                              */
        /*                                                                     */
        /* A TRANSPARENT PIXEL IS NOT DRAWN AT ALL -- it is not drawn AS       */
        /* transparent.  Whatever the canvas already held stays, which is how  */
        /* a GIF frame shows the frame beneath it through its holes.  Writing  */
        /* a transparent black would erase the canvas instead, and on a        */
        /* single frame the two are indistinguishable, so this is the sort of  */
        /* fault that appears only once animation is added.  The cursor        */
        /* advances either way: a transparent pixel still occupies its place.  */
        /*                                                                     */
        /* THE HISTORY BYTE IS SET EVEN FOR A TRANSPARENT PIXEL, matching      */
        /* stb.  History records where the frame CLAIMED territory, not where  */
        /* it changed a color, and that is what the first-frame background     */
        /* fill needs.  Disposal here works from the frame's rectangle and     */
        /* does not read it, unlike stb's.                                     */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     stateIo  : Supplies the cursor, the canvas and the palette.     */
        /*                Not tested: a null state throws                      */
        /*                NullReferenceException.                              */
        /*     iIndex   : Palette index to draw, 0 to 255.                     */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void     : The canvas and the cursor are updated in place.  A   */
        /*                null state or a cursor or index outside its arrays   */
        /*                throws.                                              */
        /*---------------------------------------------------------------------*/

        public static void GIF_PutPixel(GIFS_clsDecodeState stateIo, int iIndex)
        {
            int  iOut;
            int  iEntry;
            int  iAlpha;
            long lNextY;

            if (stateIo.GIFS_iCurY >= stateIo.GIFS_iMaxY)
            {   /* Past the frame's bottom edge.  A raster can carry more     */
                /* characters than the frame has pixels, so this is an        */
                /* ordinary stop, not an error, and it is exactly where stb   */
                /* returns too.                                               */
                return;
            }

            /* The canvas offset, and the palette slot: the mask keeps any      */
            /* index inside the 256-entry array, whatever a minimum code size   */
            /* above 8 might have seeded the dictionary with.                   */
            iOut   = stateIo.GIFS_iCurX + stateIo.GIFS_iCurY;
            iEntry = (iIndex & 0xFF) * GIF_PALETTE_STRIDE;

            /* GIFS_arrHistory IS INDEXED IN PIXELS while the cursor is in      */
            /* bytes, so the offset is divided by the channel count.  This is   */
            /* the one place the byte-scaled coordinates need translating and   */
            /* it is the one place a reader is likely to trip.                  */
            stateIo.GIFS_arrHistory[iOut / GIF_CHANNELS] = 1;

            /* The entry's synthesised alpha decides whether anything is drawn. */
            iAlpha = (int)stateIo.GIFS_arrColorTable[iEntry + 3];

            if (iAlpha > GIF_ALPHA_DRAW_ABOVE)
            {   /* An opaque entry: paint it.  The palette is already RGBA in   */
                /* this file (deviation 2), so the four bytes copy straight     */
                /* through with no channel swap.                                */
                stateIo.GIFS_arrOut[iOut]     = stateIo.GIFS_arrColorTable[iEntry];
                stateIo.GIFS_arrOut[iOut + 1] = stateIo.GIFS_arrColorTable[iEntry + 1];
                stateIo.GIFS_arrOut[iOut + 2] = stateIo.GIFS_arrColorTable[iEntry + 2];
                stateIo.GIFS_arrOut[iOut + 3] = stateIo.GIFS_arrColorTable[iEntry + 3];
            }

            /* The cursor moves on either way: a hole still occupies its place. */
            stateIo.GIFS_iCurX = stateIo.GIFS_iCurX + GIF_CHANNELS;

            if (stateIo.GIFS_iCurX >= stateIo.GIFS_iMaxX)
            {   /* End of a raster row: back to the frame's left edge and     */
                /* down by one STEP, which is one row on a normal frame and   */
                /* eight on an interlaced frame's first pass.                 */
                stateIo.GIFS_iCurX = stateIo.GIFS_iStartX;

                /* The step is added in a long and held at the bottom edge:     */
                /* the cursor is a BYTE offset, so on a canvas just under the   */
                /* largest array eight rows past a pass's last row can pass     */
                /* an int, and a wrapped, negative cursor would slip past the   */
                /* bottom-edge test and index the canvas below zero.  Any       */
                /* value at or past GIFS_iMaxY means the same thing here --     */
                /* below the frame -- so the edge itself stands for them all.   */
                lNextY = (long)stateIo.GIFS_iCurY + (long)stateIo.GIFS_iStep;

                if (lNextY > (long)stateIo.GIFS_iMaxY)
                {   /* Below the frame: the edge, which ends this pass. */
                    lNextY = (long)stateIo.GIFS_iMaxY;
                }

                /* Back to an int; the clamp above holds it at or   */
                /* below GIFS_iMaxY, so the narrowing loses         */
                /* nothing.                                         */
                stateIo.GIFS_iCurY = (int)lNextY;

                while (stateIo.GIFS_iCurY >= stateIo.GIFS_iMaxY &&
                       stateIo.GIFS_iParse > 0)
                {   /* An interlace pass has finished, so drop to the next      */
                    /* one.  GIF interlacing is four passes: rows 0, 8, 16...   */
                    /* then 4, 12, 20... then 2, 6, 10... then every odd row.   */
                    /* The spacings run 8, 8, 4, 2: the second pass keeps the   */
                    /* first's, each after halves it, and each starts halfway   */
                    /* into the gap the passes before it leave, which is what   */
                    /* the shift by one expresses.  A WHILE rather than an IF   */
                    /* because a short frame can exhaust several passes at      */
                    /* once -- a three-row frame has no rows at all in pass     */
                    /* two.                                                     */
                    stateIo.GIFS_iStep  = (1 << stateIo.GIFS_iParse) * stateIo.GIFS_iLineSize;
                    /* F-16: a pass restart still uses the source's 32-bit offset. */
                    stateIo.GIFS_iCurY  = stateIo.GIFS_iStartY + (stateIo.GIFS_iStep >> 1);
                    stateIo.GIFS_iParse = stateIo.GIFS_iParse - 1;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryDecodeLzwRaster:                                            */
        /*                                                                    */
        /* Decodes one frame's LZW-compressed raster onto the canvas.         */
        /*                                                                    */
        /* GIF's LZW IS NOT DEFLATE AND NOT THE UNISYS TIFF VARIANT.  Codes   */
        /* are packed LEAST SIGNIFICANT BIT FIRST within each byte, which is  */
        /* the opposite of JPEG's entropy stream in this same library, and    */
        /* the code width GROWS as the dictionary fills -- normally from the  */
        /* minimum code size plus one, up to twelve bits.  This decoder, as   */
        /* stb's does, takes a minimum code size up to twelve, so its first   */
        /* codes may be thirteen bits wide.  Two codes are reserved           */
        /* immediately above the alphabet: CLEAR resets the dictionary and    */
        /* the width, and END terminates the raster.                          */
        /*                                                                    */
        /* THE DATA ARRIVES IN SUB-BLOCKS of at most 255 bytes each, chained  */
        /* by a leading length byte and ended by a length of zero.  The       */
        /* refill below therefore fetches a new length whenever the current   */
        /* chunk is spent, which is why iLen is loop state rather than a      */
        /* parameter.                                                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     rdrIo    : Positioned at the LZW minimum code size byte.  Not  */
        /*                tested: a null reader throws                        */
        /*                NullReferenceException.                             */
        /*     stateIo  : Supplies the canvas, the cursor, the palette and    */
        /*                the dictionary.  Not tested either: a null state,   */
        /*                or a dictionary too short for a code, throws.       */
        /*     sReason  : Receives "" or why the raster was refused.          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the raster ended -- at its end code, or   */
        /*                at the end of its sub-block chain with no end code, */
        /*                which is accepted as stb accepts it; false for a    */
        /*                truncated file or a code the dictionary cannot      */
        /*                name.                                               */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryDecodeLzwRaster(BYTER_clsReader rdrIo, GIFS_clsDecodeState stateIo,
                                                  out string sReason)
        {
            int  iMinCodeSize;
            int  iClear;
            int  iCodeSize;
            int  iCodeMask;
            int  iBits;
            int  iValidBits;
            int  iAvail;
            int  iOldCode;
            int  iLen;
            int  iCode;
            int  iByte;
            int  iEntry;
            bool bSeenClear;
            int  i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (!rdrIo.BYTER_TryReadU8(out iMinCodeSize))
            {   /* The frame has a descriptor but no raster behind it. */
                sReason = "GIF: the file ends where the LZW minimum code size should be";
                return(false);
            }

            if (iMinCodeSize > GIF_LZW_MAX_MINIMUM)
            {   /* Past stb's ceiling, which is kept.  A palette needs at most   */
                /* eight; a minimum of twelve makes the first codes thirteen     */
                /* bits wide, past the twelve-bit limit codes otherwise keep     */
                /* to.                                                           */
                sReason = "GIF: an LZW minimum code size of " +
                          iMinCodeSize.ToString() + " exceeds the maximum of " +
                          GIF_LZW_MAX_MINIMUM.ToString();
                return(false);
            }

            /* The clear code sits just above the alphabet, codes start one   */
            /* bit wider than it, and the bit window starts empty.            */
            iClear     = 1 << iMinCodeSize;
            iCodeSize  = iMinCodeSize + 1;
            iCodeMask  = (1 << iCodeSize) - 1;
            iBits      = 0;
            iValidBits = 0;

            /* The single-character alphabet starts every learned prefix chain. */
            for (i = 0; i < iClear; i++)
            {   /* One root per iteration: the single-character strings.  A   */
                /* root has no prefix, which is what minus one records.       */
                stateIo.GIFS_arrCodePrefix[i] = -1;
                stateIo.GIFS_arrCodeFirst[i]  = (byte)i;
                stateIo.GIFS_arrCodeSuffix[i] = (byte)i;
            }

            /* THE TWO CODES ABOVE THE ALPHABET ARE RESERVED, so the first      */
            /* dictionary entry a stream can define is at clear + 2.  Seeding   */
            /* iAvail here rather than at the first clear code is what lets a   */
            /* stream that omits its leading clear code still have a            */
            /* consistent dictionary -- although bSeenClear then refuses it     */
            /* anyway.  stb's comment claims the opposite; see the file         */
            /* header.                                                          */
            iAvail     = iClear + 2;
            iOldCode   = -1;
            iLen       = 0;
            bSeenClear = false;

            for (;;)
            {   /* One pass either refills the bit window or spends a code    */
                /* from it, never both, which keeps the two concerns apart.   */
                if (iValidBits < iCodeSize)
                {   /* Not enough bits buffered to read a whole code. */
                    if (iLen == 0)
                    {   /* The current sub-block is spent; fetch the next   */
                        /* one's length.                                    */
                        if (!rdrIo.BYTER_TryReadU8(out iLen))
                        {   /* The chain of sub-blocks was never terminated. */
                            sReason = "GIF: the file ends inside the LZW sub-block chain";
                            return(false);
                        }

                        if (iLen == 0)
                        {   /* A zero length ends the chain.  Reaching here    */
                            /* means the raster stopped without an end code,   */
                            /* which stb's raster loop accepts and so does     */
                            /* this.  Whether the frame was full is not        */
                            /* tested; what was drawn stands.                  */
                            return(true);
                        }
                    }

                    if (!rdrIo.BYTER_TryReadU8(out iByte))
                    {   /* A sub-block declared more bytes than the file has. */
                        sReason = "GIF: the file ends inside an LZW sub-block";
                        return(false);
                    }

                    /* One byte of the current sub-block spent. */
                    iLen = iLen - 1;

                    /* LEAST SIGNIFICANT BIT FIRST: each new byte goes ABOVE     */
                    /* the bits already buffered, and codes come off the         */
                    /* bottom.  Shifting the other way decodes nonsense -- a     */
                    /* wrong picture, or a code no entry defines and a refusal   */
                    /* -- rather than failing every time.                        */
                    iBits      = iBits | (iByte << iValidBits);
                    iValidBits = iValidBits + 8;
                }
                else
                {   /* Enough bits buffered: take one code off the bottom. */
                    iCode      = iBits & iCodeMask;
                    iBits      = iBits >> iCodeSize;
                    iValidBits = iValidBits - iCodeSize;

                    if (iCode == iClear)
                    {   /* CLEAR: forget every learned string and go back to     */
                        /* the starting code width.  An encoder emits this       */
                        /* when it chooses to start over -- this file's own      */
                        /* writer when the dictionary fills, though the format   */
                        /* lets an encoder code on at twelve bits instead        */
                        /* (the deferred clear below).                           */
                        iCodeSize  = iMinCodeSize + 1;
                        iCodeMask  = (1 << iCodeSize) - 1;
                        iAvail     = iClear + 2;
                        iOldCode   = -1;
                        bSeenClear = true;
                    }
                    else if (iCode == iClear + 1)
                    {   /* END OF INFORMATION: the raster is complete.  Walk   */
                        /* the rest of the sub-block chain so the reader is    */
                        /* left positioned at the next block rather than in    */
                        /* the middle of this one.                             */
                        if (!GIF_TrySkipSubBlockChain(rdrIo, iLen, out sReason))
                        {   /* Truncated in the trailing sub-blocks. */
                            return(false);
                        }

                        /* The frame's raster ended where it said it would. */
                        return(true);
                    }
                    else if (iCode <= iAvail)
                    {   /* An ordinary data code -- either one already in the    */
                        /* dictionary, or the one this step is about to          */
                        /* define, which is the classic self-referential case.   */
                        if (!bSeenClear)
                        {   /* A raster must open with a clear code: this         */
                            /* decoder's policy, kept from stb's code (the file   */
                            /* header's last paragraph).  The dictionary is       */
                            /* seeded above, so the codes could be read; the      */
                            /* stream is refused for not opening as one.          */
                            sReason = "GIF: the LZW raster carries data before any clear code";
                            return(false);
                        }

                        if (iOldCode >= 0 && iAvail <= GIF_LZW_CODE_LIMIT)
                        {   /* Learn a new string: the previous one plus the     */
                            /* first character of this one -- only while a       */
                            /* twelve-bit code can name it.  Once the table is   */
                            /* full, the GIF89a specification's cover sheet      */
                            /* ("Deferred Clear Code in LZW Compression") has    */
                            /* the decoder leave it alone until a clear code,    */
                            /* an encoder being free to code on at twelve bits   */
                            /* meanwhile, so nothing is learned and nothing      */
                            /* refused (stb learns on and refuses past 8192).    */
                            iEntry = iAvail;
                            iAvail = iAvail + 1;

                            /* The new entry extends the previous string, so it   */
                            /* starts with that string's first character.         */
                            stateIo.GIFS_arrCodePrefix[iEntry] = (short)iOldCode;
                            stateIo.GIFS_arrCodeFirst[iEntry]  =
                                stateIo.GIFS_arrCodeFirst[iOldCode];

                            /* THE SELF-REFERENTIAL CASE.  When the incoming    */
                            /* code IS the entry being defined, its first       */
                            /* character is not yet known from the dictionary   */
                            /* -- it is the first character of the previous     */
                            /* string, which is what was just stored.  Both     */
                            /* arms of stb's ternary give that same answer      */
                            /* here, because its comparison is made after the   */
                            /* increment and can therefore never be true;       */
                            /* the form below is the one that is actually       */
                            /* reachable.                                       */
                            if (iCode == iEntry)
                            {   /* The stream named the entry being defined. */
                                stateIo.GIFS_arrCodeSuffix[iEntry] =
                                    stateIo.GIFS_arrCodeFirst[iEntry];
                            }
                            else
                            {   /* An ordinary already-known code. */
                                stateIo.GIFS_arrCodeSuffix[iEntry] =
                                    stateIo.GIFS_arrCodeFirst[iCode];
                            }
                        }
                        else if (iCode == iAvail)
                        {   /* The not-yet-defined code when no entry is      */
                            /* being learned: the first code after a clear,   */
                            /* with no previous string to extend, or a code   */
                            /* past the twelve-bit ceiling, where learning    */
                            /* has stopped.  Either way nothing defines it.   */
                            sReason = "GIF: the LZW raster names code " + iCode.ToString() +
                                      ", which no entry defines";
                            return(false);
                        }

                        if (!GIF_EmitCode(stateIo, iCode, out sReason))
                        {   /* The dictionary chain was corrupt. */
                            return(false);
                        }

                        /* THE CODE WIDTH GROWS WHEN THE DICTIONARY FILLS the   */
                        /* current width, and stops at twelve bits.  Testing    */
                        /* the mask rather than a power of two is stb's form    */
                        /* and is the same test: avail has just wrapped to a    */
                        /* multiple of the width's capacity.                    */
                        if ((iAvail & iCodeMask) == 0 && iAvail <= GIF_LZW_CODE_LIMIT)
                        {   /* One more bit per code from here on. */
                            iCodeSize = iCodeSize + 1;
                            iCodeMask = (1 << iCodeSize) - 1;
                        }

                        /* This code's string is what the next one extends. */
                        iOldCode = iCode;
                    }
                    else
                    {   /* A code beyond anything the dictionary defines. */
                        sReason = "GIF: the LZW raster names code " +
                                  iCode.ToString() + " but only " +
                                  iAvail.ToString() + " codes are defined";
                        return(false);
                    }
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TrySkipSubBlockChain:                                          */
        /*                                                                    */
        /* Walks to the end of a sub-block chain, discarding what it holds.   */
        /*                                                                    */
        /* USED FROM TWO PLACES THAT LOOK UNRELATED and are the same problem: */
        /* an extension whose payload we do not care about, and the tail of   */
        /* an LZW raster after its end code.  Both are chains of length-      */
        /* prefixed chunks and both must leave the reader on the next BLOCK,  */
        /* because a reader left mid-chain reads a payload byte as a block    */
        /* introducer and refuses a perfectly good file.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     rdrIo       : Positioned inside the chain.  Advanced past its  */
        /*                   terminating zero.  Not tested: a null reader     */
        /*                   throws NullReferenceException.                   */
        /*     iPendingLen : Bytes still owed by the CURRENT chunk, or zero   */
        /*                   when positioned at a length byte.                */
        /*     sReason     : Receives "" or why the chain was refused.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when the terminating zero was reached.      */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TrySkipSubBlockChain(BYTER_clsReader rdrIo, int iPendingLen,
                                                    out string sReason)
        {
            int iLen;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (iPendingLen > 0)
            {   /* Finish the chunk that was already in progress. */
                if (!rdrIo.BYTER_TrySkip(iPendingLen))
                {   /* The chunk claimed more bytes than the file holds. */
                    sReason = "GIF: a sub-block claims " + iPendingLen.ToString() +
                              " bytes past the end of the file";
                    return(false);
                }
            }

            for (;;)
            {   /* One chunk per iteration until the zero-length terminator. */
                if (!rdrIo.BYTER_TryReadU8(out iLen))
                {   /* The chain runs off the end of the file. */
                    sReason = "GIF: the file ends inside a sub-block chain";
                    return(false);
                }

                if (iLen == 0)
                {   /* The terminator.  The reader now sits on the next block. */
                    return(true);
                }

                if (!rdrIo.BYTER_TrySkip(iLen))
                {   /* A chunk claims more bytes than remain. */
                    sReason = "GIF: a sub-block claims " + iLen.ToString() +
                              " bytes past the end of the file";
                    return(false);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryParseGraphicControl:                                        */
        /*                                                                    */
        /* Reads a Graphic Control Extension, which is where transparency,    */
        /* the frame delay and the disposal method live.                      */
        /*                                                                    */
        /* IT APPLIES TO THE NEXT FRAME, NOT THIS ONE.  The block sits BEFORE */
        /* the image descriptor it governs, so its effects are recorded in    */
        /* the state and consumed when the descriptor arrives.                */
        /*                                                                    */
        /* THE TRANSPARENT INDEX IS PUNCHED INTO THE GLOBAL PALETTE'S ALPHA,  */
        /* and the PREVIOUS one is restored to opaque first.  A GIF may       */
        /* change its transparent index between frames, and a decoder that    */
        /* only ever punched holes would accumulate them until most of the    */
        /* palette was invisible.  Restoring first is what keeps the palette  */
        /* a function of the CURRENT extension rather than of every extension */
        /* so far.                                                            */
        /*                                                                    */
        /* THE HOLE LASTS ONE FRAME.  GIF89a scopes this block to the first   */
        /* graphic after it, so GIF_TryDecodeNextFrame closes the hole before */
        /* each frame's blocks are read; a later frame with no extension of   */
        /* its own draws every index.  stb keeps the index instead.           */
        /*                                                                    */
        /* A BLOCK SIZE OTHER THAN FOUR IS SKIPPED, NOT REFUSED, which is     */
        /* this decoder's tolerant reading (stb skips such a block too,       */
        /* though not the rest of its chain).  The specification fixes        */
        /* the size at four; a writer that disagrees has produced something   */
        /* this decoder cannot interpret, and ignoring one extension is a far */
        /* better answer than rejecting the picture.                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     rdrIo    : Positioned at the extension's block size byte.      */
        /*                Not tested: a null reader throws                    */
        /*                NullReferenceException.                             */
        /*     stateIo  : Receives the flags, delay and transparent index;    */
        /*                must hold its global palette.  Not tested: a null   */
        /*                state, a missing palette, or a caller's state       */
        /*                holding a transparent index past the palette        */
        /*                throws.                                             */
        /*     sReason  : Receives "" or why the extension was refused.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the extension was read or skipped         */
        /*                cleanly.                                            */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryParseGraphicControl(BYTER_clsReader rdrIo, GIFS_clsDecodeState stateIo,
                                                      out string sReason)
        {
            int iBlockSize;
            int iFlags;
            int iDelay;
            int iIndex;
            int iBase;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (!rdrIo.BYTER_TryReadU8(out iBlockSize))
            {   /* Truncated at the block size. */
                sReason = "GIF: the file ends at a graphic control block size";
                return(false);
            }

            if (iBlockSize != 4)
            {   /* Not the shape the specification defines, so it cannot be   */
                /* interpreted.  Skip its payload and carry on.               */
                return(GIF_TrySkipSubBlockChain(rdrIo, iBlockSize, out sReason));
            }

            if (!rdrIo.BYTER_TryReadU8(out iFlags))
            {   /* Truncated at the packed field. */
                sReason = "GIF: the file ends inside a graphic control extension";
                return(false);
            }

            if (!rdrIo.BYTER_TryReadU16LE(out iDelay))
            {   /* Truncated at the delay. */
                sReason = "GIF: the file ends at a graphic control delay";
                return(false);
            }

            if (!rdrIo.BYTER_TryReadU8(out iIndex))
            {   /* Truncated at the transparent index. */
                sReason = "GIF: the file ends at a graphic control transparent index";
                return(false);
            }

            /* Kept as read; only the two fields below are ever taken from it. */
            stateIo.GIFS_iExtFlags = iFlags;

            /* THE DISPOSAL METHOD IS THREE BITS IN THE MIDDLE OF THE PACKED     */
            /* BYTE, and reading it as the whole byte -- or forgetting the       */
            /* shift -- yields a number that is occasionally right, which is     */
            /* the worst kind of wrong.  Values 4 to 7 are reserved -- GIF89a    */
            /* lists them as "To be defined" -- and are carried through          */
            /* unchanged rather than rejected: GIF_ApplyPendingDisposal treats   */
            /* anything unrecognised as "leave it alone", which is the safe      */
            /* reading of a value no method is defined for.                      */
            stateIo.GIFS_iDisposal =
                (iFlags & GIF_FLAG_DISPOSAL) >> GIF_DISPOSAL_SHIFT;

            /* THE DELAY IS IN HUNDREDTHS OF A SECOND ON THE WIRE and this   */
            /* library reports milliseconds, which is what FRM_clsFrameSet   */
            /* declares and what every consumer of an animation wants.       */
            stateIo.GIFS_iDelayMs = iDelay * GIF_DELAY_TO_MS;

            if (stateIo.GIFS_iTransparentIndex >= 0)
            {   /* Undo the previous extension's hole before punching a new   */
                /* one, so the palette reflects only what is in force now.    */
                iBase = stateIo.GIFS_iTransparentIndex * GIF_PALETTE_STRIDE;
                stateIo.GIFS_arrGlobalPalette[iBase + 3] = (byte)IMG_clsBuffer.IMG_OPAQUE_8;
            }

            if ((iFlags & GIF_FLAG_TRANSPARENT) != 0)
            {   /* An index is transparent for the frame this extension   */
                /* governs.                                               */
                stateIo.GIFS_iTransparentIndex = iIndex;

                /* And that entry's alpha punched to zero in the global table. */
                iBase = iIndex * GIF_PALETTE_STRIDE;
                stateIo.GIFS_arrGlobalPalette[iBase + 3] = 0;
            }
            else
            {   /* The index byte is present but meaningless when the flag is   */
                /* clear, so nothing is transparent.                            */
                stateIo.GIFS_iTransparentIndex = -1;
            }

            /* The extension's payload is followed by its own chain   */
            /* terminator, which has to be consumed like any other.   */
            return(GIF_TrySkipSubBlockChain(rdrIo, 0, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TrySetUpFrameWalk:                                             */
        /*                                                                    */
        /* Turns an image descriptor's geometry into the byte-scaled cursor   */
        /* the raster decoder walks, and chooses the interlace schedule.      */
        /*                                                                    */
        /* THE FRAME IS BOUNDS-CHECKED AGAINST THE SCREEN and a frame that    */
        /* hangs off the edge is REFUSED rather than clipped.  stb refuses it */
        /* too.  Clipping would need the raster walk to test both axes on     */
        /* every pixel, where refusing tests two sums once.                   */
        /*                                                                    */
        /* A ZERO-WIDTH FRAME IS THE CASE THAT NEEDS SAYING.  The cursor is   */
        /* driven straight past the bottom edge so GIF_PutPixel discards      */
        /* every character.  With no columns its row-advance test fires after */
        /* every pixel, so the walk would otherwise write one pixel at the    */
        /* frame's left edge in each row it visits -- pixels a zero-width     */
        /* frame does not have.  A zero-HEIGHT frame needs no such help:      */
        /* max_y equals start_y, so the very first test already stops it.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : Receives the cursor, extents and interlace state.   */
        /*                Not tested: a null state throws                     */
        /*                NullReferenceException.                             */
        /*     iLeft    : Frame origin from the descriptor, in pixels.        */
        /*     iTop     : Frame origin from the descriptor, in pixels.        */
        /*     iWidth   : Frame width in pixels.                              */
        /*     iHeight  : Frame height in pixels.                             */
        /*     sReason  : Receives "" or why the geometry was refused.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the frame fits the logical screen.        */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TrySetUpFrameWalk(GIFS_clsDecodeState stateIo, int iLeft, int iTop,
                                                 int iWidth, int iHeight, out string sReason)
        {
            /* Stays "" unless the refusal below replaces it. */
            sReason = "";

            if ((iLeft + iWidth) > stateIo.GIFS_iWidth ||
                (iTop + iHeight) > stateIo.GIFS_iHeight)
            {   /* The frame claims territory outside the canvas. */
                sReason = "GIF: a frame at " + iLeft.ToString() + "," +
                          iTop.ToString() + " sized " + iWidth.ToString() + "x" +
                          iHeight.ToString() + " does not fit a " +
                          stateIo.GIFS_iWidth.ToString() + "x" +
                          stateIo.GIFS_iHeight.ToString() + " logical screen";
                return(false);
            }

            /* Everything in bytes, the state class says why.  The test above   */
            /* keeps these inside the canvas, so none can overflow.             */
            stateIo.GIFS_iLineSize = stateIo.GIFS_iWidth * GIF_CHANNELS;
            stateIo.GIFS_iStartX   = iLeft * GIF_CHANNELS;
            stateIo.GIFS_iStartY   = iTop * stateIo.GIFS_iLineSize;
            stateIo.GIFS_iMaxX     = stateIo.GIFS_iStartX + (iWidth * GIF_CHANNELS);
            stateIo.GIFS_iMaxY     = stateIo.GIFS_iStartY + (iHeight * stateIo.GIFS_iLineSize);
            stateIo.GIFS_iCurX     = stateIo.GIFS_iStartX;
            stateIo.GIFS_iCurY     = stateIo.GIFS_iStartY;

            if (iWidth == 0)
            {   /* No columns, so no pixel can ever be written.  Park the   */
                /* cursor past the bottom edge, which is the one test       */
                /* GIF_PutPixel makes before doing anything.                */
                stateIo.GIFS_iCurY = stateIo.GIFS_iMaxY;
            }

            if ((stateIo.GIFS_iLocalFlags & GIF_FLAG_INTERLACED) != 0)
            {   /* Four passes: start eight rows apart with three passes to   */
                /* follow.                                                    */
                stateIo.GIFS_iStep  = 8 * stateIo.GIFS_iLineSize;
                stateIo.GIFS_iParse = 3;
            }
            else
            {   /* One pass, one row at a time. */
                stateIo.GIFS_iStep  = stateIo.GIFS_iLineSize;
                stateIo.GIFS_iParse = 0;
            }

            /* The cursor is at the frame's top-left and the schedule is set. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_FillFirstFrameBackground:                                      */
        /*                                                                    */
        /* Paints the background color into every pixel the FIRST frame did   */
        /* not draw.                                                          */
        /*                                                                    */
        /* ONLY THE FIRST FRAME, AND ONLY WHEN THE BACKGROUND INDEX IS        */
        /* NON-ZERO.  Both conditions are stb's.  After the first frame the   */
        /* undrawn pixels belong to whatever was there before, which is the   */
        /* whole point of an animation; and index zero is left transparent,   */
        /* though GIF89a gives it no such meaning.                            */
        /*                                                                    */
        /* AN IGNORED INDEX IS ALREADY ZERO HERE: GIF89a ignores it without   */
        /* a global table; this decoder also ignores an out-of-range value.   */
        /* The descriptor's read leaves the state's index at zero, so no      */
        /* empty entry is painted as black.                                   */
        /*                                                                    */
        /* THIS IS WHERE DEVIATION 2 LIVES.  stb copies the palette entry     */
        /* into the canvas with no channel swap while its per-pixel path      */
        /* swaps -- so upstream, the background comes out with red and blue   */
        /* exchanged.  Because this file stores the palette RGBA to begin     */
        /* with, both paths are the same copy and the two agree.              */
        /*                                                                    */
        /* THE ENTRY IS FORCED OPAQUE FIRST, matching stb.  The background    */
        /* index may also be the transparent index, in which case the         */
        /* extension punched its alpha to zero -- and a transparent           */
        /* background would leave the undrawn area showing nothing, which is  */
        /* what the canvas already holds and would make this whole pass a     */
        /* no-op.                                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : Supplies the canvas, the history and the palette.   */
        /*                Not tested: a null state throws                     */
        /*                NullReferenceException.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void     : The canvas is updated in place.  A null state, an   */
        /*                index past the palette, or a short palette or       */
        /*                canvas throws.                                      */
        /*--------------------------------------------------------------------*/

        public static void GIF_FillFirstFrameBackground(GIFS_clsDecodeState stateIo)
        {
            int iPixels;
            int iBase;
            int iOut;
            int i;

            if (stateIo.GIFS_iBackgroundIndex <= 0)
            {   /* Nothing to paint: stb's rule for index zero, in the header. */
                return;
            }

            /* Where the background's entry sits in the palette. */
            iBase = stateIo.GIFS_iBackgroundIndex * GIF_PALETTE_STRIDE;

            /* Undo any transparency on this entry; the background is a   */
            /* color, not a hole.                                         */
            stateIo.GIFS_arrGlobalPalette[iBase + 3] = (byte)IMG_clsBuffer.IMG_OPAQUE_8;

            /* The whole canvas: history is indexed in pixels. */
            iPixels = stateIo.GIFS_iWidth * stateIo.GIFS_iHeight;

            for (i = 0; i < iPixels; i++)
            {   /* One canvas pixel per iteration. */
                if (stateIo.GIFS_arrHistory[i] == 0)
                {   /* The frame never claimed this pixel, so the background   */
                    /* shows through.                                          */
                    iOut = i * GIF_CHANNELS;

                    /* The background entry's four bytes, copied straight in. */
                    stateIo.GIFS_arrOut[iOut]     = stateIo.GIFS_arrGlobalPalette[iBase];
                    stateIo.GIFS_arrOut[iOut + 1] = stateIo.GIFS_arrGlobalPalette[iBase + 1];
                    stateIo.GIFS_arrOut[iOut + 2] = stateIo.GIFS_arrGlobalPalette[iBase + 2];
                    stateIo.GIFS_arrOut[iOut + 3] = stateIo.GIFS_arrGlobalPalette[iBase + 3];
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryDecodeNextFrame:                                            */
        /*                                                                    */
        /* Walks blocks until ONE image descriptor has been decoded onto the  */
        /* canvas, or the stream ends.  Called once for a still image and     */
        /* repeatedly for an animation.                                       */
        /*                                                                    */
        /* THE BLOCK WALK IS A LOOP RATHER THAN A LOOKUP because any number   */
        /* of extensions may precede a frame and their order is not fixed.    */
        /* A decoder that expected the descriptor immediately would refuse a  */
        /* file with a Graphic Control Extension before its image.            */
        /*                                                                    */
        /* THE PREVIOUS FRAME'S DISPOSAL IS CARRIED OUT HERE, AT THE TOP, and */
        /* that is the ordering the whole animation model turns on.  A        */
        /* Graphic Control Extension says what to do with the frame it        */
        /* introduces ONCE THAT FRAME HAS BEEN SHOWN -- so a frame is emitted */
        /* whole, and its disposal is remembered and performed when the next  */
        /* frame arrives.  Doing it at the end of a frame instead would erase */
        /* the frame before the caller ever received it.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     rdrIo         : Positioned after the header, or after the      */
        /*                     previous frame.  Not tested: a null reader     */
        /*                     throws NullReferenceException.                 */
        /*     stateIo       : Supplies and receives the whole decode state.  */
        /*                     Not tested either: a null state, or one whose  */
        /*                     palette or canvas is short, throws.            */
        /*     bFirstFrame   : true only for the first frame of the stream.   */
        /*                     Controls the background fill, which applies    */
        /*                     once and never again.                          */
        /*     bEndedOut     : Receives true when the trailer was reached     */
        /*                     before another frame -- for an animation that  */
        /*                     is the normal way the stream finishes.         */
        /*     sReason       : Receives "" or why the stream was refused.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when a frame was decoded, or when the     */
        /*                     stream ended cleanly with none left.           */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryDecodeNextFrame(BYTER_clsReader rdrIo, GIFS_clsDecodeState stateIo,
                                                  bool bFirstFrame, out bool bEndedOut,
                                                  out string sReason)
        {
            int  iTag;
            int  iLabel;
            int  iLeft;
            int  iTop;
            int  iWidth;
            int  iHeight;
            int  iFlags;
            int  iEntries;
            int  iBase;

            /* Not ended, and no reason, until something below says otherwise. */
            bEndedOut = false;
            sReason   = "";

            /* THE PREVIOUS FRAME'S DISPOSAL, CARRIED OUT NOW.  On the first   */
            /* frame there is nothing pending and this does nothing.           */
            GIF_ApplyPendingDisposal(stateIo);

            /* A FRAME INHERITS NOTHING FROM THE ONE BEFORE IT.  These are set   */
            /* by a Graphic Control Extension, and a frame that carries none     */
            /* must get the defaults rather than whatever the last extension     */
            /* happened to say -- otherwise one frame's delay, disposal or       */
            /* transparent index silently governs every frame after it.          */
            /* GIF89a scopes the extension to "the first graphic rendering       */
            /* block to follow"; stb keeps the index for later frames, this      */
            /* file does not.                                                    */
            stateIo.GIFS_iDelayMs  = 0;
            stateIo.GIFS_iDisposal = GIF_DISPOSE_UNSPECIFIED;

            if (stateIo.GIFS_iTransparentIndex >= 0)
            {   /* The last frame's hole is closed: its global palette entry   */
                /* opaque again, and nothing transparent until this frame's    */
                /* own extension, read in the loop below, says so.  A local    */
                /* table is rebuilt for its frame and needs no undoing.        */
                iBase = stateIo.GIFS_iTransparentIndex * GIF_PALETTE_STRIDE;
                stateIo.GIFS_arrGlobalPalette[iBase + 3] = (byte)IMG_clsBuffer.IMG_OPAQUE_8;
                stateIo.GIFS_iTransparentIndex = -1;
            }

            for (;;)
            {   /* One block per iteration until a frame or the trailer. */
                if (!rdrIo.BYTER_TryReadU8(out iTag))
                {   /* The file ended without a trailer.  Refused rather than   */
                    /* treated as an end, because a truncated GIF and a         */
                    /* complete one are worth telling apart.                    */
                    sReason = "GIF: the file ends without a trailer block";
                    return(false);
                }

                if (iTag == GIF_BLOCK_IMAGE)
                {   /* An image descriptor: this is the frame we came for. */
                    if (!rdrIo.BYTER_TryReadU16LE(out iLeft) ||
                        !rdrIo.BYTER_TryReadU16LE(out iTop) ||
                        !rdrIo.BYTER_TryReadU16LE(out iWidth) ||
                        !rdrIo.BYTER_TryReadU16LE(out iHeight) ||
                        !rdrIo.BYTER_TryReadU8(out iFlags))
                    {   /* Truncated inside the descriptor. */
                        sReason = "GIF: the file ends inside an image descriptor";
                        return(false);
                    }

                    /* The frame walk reads the interlace bit from here. */
                    stateIo.GIFS_iLocalFlags = iFlags;

                    if (!GIF_TrySetUpFrameWalk(stateIo, iLeft, iTop, iWidth, iHeight,
                                               out sReason))
                    {   /* The frame does not fit the logical screen. */
                        return(false);
                    }

                    if ((iFlags & GIF_FLAG_COLOR_TABLE) != 0)
                    {   /* A LOCAL TABLE OVERRIDES THE GLOBAL ONE for this     */
                        /* frame only, and it is read with the transparent     */
                        /* index applied directly, because the local palette   */
                        /* is rebuilt each time, as far as its size reaches.   */
                        iEntries = 2 << (iFlags & GIF_FLAG_TABLE_SIZE);

                        if (!GIF_TryParseColorTable(rdrIo, stateIo.GIFS_arrLocalPalette,
                                                    iEntries,
                                                    stateIo.GIFS_iTransparentIndex,
                                                    out sReason))
                        {   /* The local table is truncated. */
                            return(false);
                        }

                        /* GIF_PutPixel draws from whichever this points at. */
                        stateIo.GIFS_arrColorTable = stateIo.GIFS_arrLocalPalette;
                    }
                    else if ((stateIo.GIFS_iFlags & GIF_FLAG_COLOR_TABLE) != 0)
                    {   /* No local table, so the global one applies. */
                        stateIo.GIFS_arrColorTable = stateIo.GIFS_arrGlobalPalette;
                    }
                    else
                    {   /* NEITHER TABLE EXISTS: any palette chosen here          */
                        /* would be invented color.  Refuse and say so.  GIF89a   */
                        /* section 11 permits a retained or decoder-selected      */
                        /* table; this codec supplies neither.                    */
                        sReason = "GIF: the frame has no local color table and " +
                                  "the file has no global one";
                        return(false);
                    }

                    /* DISPOSAL 3 NEEDS ITS SNAPSHOT TAKEN BEFORE THE RASTER    */
                    /* RUNS, which is the only place it can be taken -- the     */
                    /* method means "put back what was here before this frame   */
                    /* drew", and once the frame has drawn, that is gone.       */
                    /* Only the frame's own rectangle is ever restored, but     */
                    /* the whole canvas is copied, as the simpler copy.         */
                    if (stateIo.GIFS_iDisposal == GIF_DISPOSE_PREVIOUS)
                    {   /* This frame will be undone when the next arrives. */
                        if (stateIo.GIFS_arrRestore == null)
                        {   /* The first frame to need a snapshot: the buffer   */
                            /* is made now, never for a file with no such       */
                            /* frame, and a lack of memory is a refusal, as     */
                            /* the canvas's is.                                 */
                            try
                            {   /* One canvas-sized buffer, kept for the file:   */
                                /* the screen's extent, not the canvas array's   */
                                /* length, which a caller's reused picture may   */
                                /* pass.                                         */
                                stateIo.GIFS_arrRestore = new byte[stateIo.GIFS_iWidth * stateIo.GIFS_iHeight *
                                                                   GIF_CHANNELS];
                            }
                            catch (OutOfMemoryException)
                            {   /* Not enough memory for the snapshot: refused. */
                                sReason = "GIF: a frame that restores the previous image needs more memory than is available";
                                return(false);
                            }
                        }

                        /* The canvas as it stands before this frame draws,   */
                        /* over the screen's extent only.                     */
                        Array.Copy(stateIo.GIFS_arrOut, stateIo.GIFS_arrRestore,
                                   stateIo.GIFS_iWidth * stateIo.GIFS_iHeight * GIF_CHANNELS);
                    }

                    if (!GIF_TryDecodeLzwRaster(rdrIo, stateIo, out sReason))
                    {   /* The raster is corrupt or truncated. */
                        return(false);
                    }

                    if (bFirstFrame)
                    {   /* THE BACKGROUND FILL HAPPENS ONCE, EVER.  After the   */
                        /* first frame, undrawn pixels belong to whatever was   */
                        /* on the canvas already, which is the entire point     */
                        /* of an animation.                                     */
                        GIF_FillFirstFrameBackground(stateIo);
                    }

                    /* REMEMBER WHAT TO UNDO, AND WHERE.  The rectangle is     */
                    /* this frame's own bounds, which is what the              */
                    /* specification says disposal applies to -- "the area     */
                    /* used by the graphic".  stb uses the pixels the raster   */
                    /* actually visited instead; the two agree on any frame    */
                    /* whose raster fills its rectangle, which is every        */
                    /* well-formed one, and the specification is the better    */
                    /* authority where they part.                              */
                    stateIo.GIFS_iPendingDisposal = stateIo.GIFS_iDisposal;
                    stateIo.GIFS_iPendingX        = iLeft;
                    stateIo.GIFS_iPendingY        = iTop;
                    stateIo.GIFS_iPendingW        = iWidth;
                    stateIo.GIFS_iPendingH        = iHeight;

                    /* One frame is composited onto the canvas. */
                    return(true);
                }

                if (iTag == GIF_BLOCK_EXTENSION)
                {   /* An extension.  The next byte says which. */
                    if (!rdrIo.BYTER_TryReadU8(out iLabel))
                    {   /* Truncated at the extension label. */
                        sReason = "GIF: the file ends at an extension label";
                        return(false);
                    }

                    if (iLabel == GIF_EXT_GRAPHIC_CONTROL)
                    {   /* Frame control: transparency, delay and disposal. */
                        if (!GIF_TryParseGraphicControl(rdrIo, stateIo, out sReason))
                        {   /* Truncated inside it. */
                            return(false);
                        }
                    }
                    else if (iLabel == GIF_EXT_APPLICATION)
                    {   /* Application data; NETSCAPE2.0 supplies the loop count. */
                        if (!GIF_TryParseApplicationExtension(rdrIo, stateIo, out sReason))
                        {   /* Truncated inside it. */
                            return(false);
                        }
                    }
                    else
                    {   /* Comment, plain text or another extension: none is     */
                        /* drawn here, so the payload is walked and discarded.   */
                        if (!GIF_TrySkipSubBlockChain(rdrIo, 0, out sReason))
                        {   /* Truncated inside the payload. */
                            return(false);
                        }

                        if (iLabel == GIF_EXT_PLAIN_TEXT)
                        {   /* Plain text IS a graphic rendering block, so   */
                            /* a Graphic Control Extension before it was     */
                            /* its own and ends with it, GIF89a scoping      */
                            /* one to the first such block to follow: the    */
                            /* defaults return, as at entry, and the         */
                            /* transparent index closes, so an image after   */
                            /* the text does not take the text's.            */
                            stateIo.GIFS_iDelayMs  = 0;
                            stateIo.GIFS_iDisposal = GIF_DISPOSE_UNSPECIFIED;

                            if (stateIo.GIFS_iTransparentIndex >= 0)
                            {   /* The text's hole closed: its entry opaque again. */
                                iBase = stateIo.GIFS_iTransparentIndex * GIF_PALETTE_STRIDE;
                                stateIo.GIFS_arrGlobalPalette[iBase + 3] = (byte)IMG_clsBuffer.IMG_OPAQUE_8;
                                stateIo.GIFS_iTransparentIndex = -1;
                            }
                        }
                    }

                    /* The extension is consumed; on to the next block. */
                    continue;
                }

                if (iTag == GIF_BLOCK_TRAILER)
                {   /* The stream ended before any image descriptor.  Legal,   */
                    /* and the caller decides what to make of it.              */
                    bEndedOut = true;

                    /* Nothing was decoded, but nothing was wrong either. */
                    return(true);
                }

                /* AN UNKNOWN INTRODUCER IS FATAL, and it has to be: block   */
                /* lengths in a GIF are carried inside the blocks, so a      */
                /* reader that does not recognise one has no way to find     */
                /* where it ends and cannot skip it.  Guessing would         */
                /* desynchronise the whole rest of the file.                 */
                sReason = "GIF: 0x" + iTag.ToString("X2") +
                          " is not a known block introducer";
                return(false);
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_ApplyPendingDisposal:                                          */
        /*                                                                    */
        /* Carries out the PREVIOUS frame's disposal method, over the         */
        /* previous frame's own rectangle.                                    */
        /*                                                                    */
        /* THIS IS DEVIATION 3, AND IT IS WRITTEN FROM THE SPECIFICATION      */
        /* RATHER THAN TRANSCRIBED; the file header says why stb's is not     */
        /* followed.                                                          */
        /*                                                                    */
        /* SO THE MODEL HERE IS THE SPECIFICATION'S, WHICH IS ALSO SIMPLER.   */
        /* "Restore to previous" does not mean "the frame from two back" at   */
        /* all -- it means the canvas as it stood BEFORE THE CURRENT FRAME    */
        /* DREW, which is a snapshot taken at that moment and needs no        */
        /* history of frames.  GIF_TryDecodeNextFrame takes it.               */
        /*                                                                    */
        /* "RESTORE TO BACKGROUND" CLEARS TO TRANSPARENT, and that is a       */
        /* deliberate departure from the specification's words, "must be      */
        /* restored to the background color".  stb restores the canvas as it  */
        /* stood before the frame instead.  A reader's decode of an animation */
        /* using all four methods returned alpha 0 across a disposed region   */
        /* (as found; not re-run here), and following the literal wording     */
        /* would flash a solid color through a transparent animation.         */
        /*                                                                    */
        /* AN UNRECOGNISED METHOD LEAVES THE CANVAS ALONE.  Values 4 to 7 are */
        /* reserved and no file should use one, but "do nothing" is the only  */
        /* safe guess: it degrades to disposal 1, which is what a decoder     */
        /* that ignored disposal entirely would do, and cannot erase          */
        /* anything.                                                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo  : Supplies the pending method and rectangle, and the  */
        /*                canvas to act on.  The pending state is cleared.    */
        /*                Not tested: a null state throws                     */
        /*                NullReferenceException.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void     : The canvas is updated in place.  A null state or a  */
        /*                pending rectangle or buffer outside the canvas      */
        /*                throws.                                             */
        /*--------------------------------------------------------------------*/

        public static void GIF_ApplyPendingDisposal(GIFS_clsDecodeState stateIo)
        {
            int iRowStart;
            int iCount;
            int x;
            int y;

            if (stateIo.GIFS_iPendingW <= 0 || stateIo.GIFS_iPendingH <= 0)
            {   /* Nothing pending: this is the first frame, or the previous   */
                /* one claimed no area.                                        */
                return;
            }

            if (stateIo.GIFS_iPendingDisposal != GIF_DISPOSE_BACKGROUND &&
                stateIo.GIFS_iPendingDisposal != GIF_DISPOSE_PREVIOUS)
            {   /* Methods 0 and 1 both mean "leave it", and so does anything   */
                /* reserved.  The frame stays on the canvas.                    */
                stateIo.GIFS_iPendingW = 0;
                stateIo.GIFS_iPendingH = 0;
                return;
            }

            /* Apply one saved frame rectangle. */
            for (y = 0; y < stateIo.GIFS_iPendingH; y++)
            {   /* One row of the previous frame's rectangle per iteration. */
                iRowStart = (((stateIo.GIFS_iPendingY + y) * stateIo.GIFS_iWidth) +
                             stateIo.GIFS_iPendingX) * GIF_CHANNELS;
                iCount    = stateIo.GIFS_iPendingW * GIF_CHANNELS;

                if (stateIo.GIFS_iPendingDisposal == GIF_DISPOSE_PREVIOUS)
                {   /* Put the row back exactly as the snapshot has it. */
                    Array.Copy(stateIo.GIFS_arrRestore, iRowStart,
                               stateIo.GIFS_arrOut, iRowStart, iCount);
                }
                else
                {   /* Clear the row to nothing.  Every sample is zeroed, not    */
                    /* only alpha, so the cleared area holds exactly the zeros   */
                    /* the canvas started with: a reader that honours alpha      */
                    /* sees no difference, and one that reads the color bytes    */
                    /* alone sees the same black as in a pixel no frame drew,    */
                    /* never a stale color.                                      */
                    for (x = 0; x < iCount; x++)
                    {   /* One sample per iteration. */
                        stateIo.GIFS_arrOut[iRowStart + x] = 0;
                    }
                }
            }

            /* Consumed.  Clearing the rectangle is what makes this idempotent   */
            /* if it were ever called twice.                                     */
            stateIo.GIFS_iPendingW = 0;
            stateIo.GIFS_iPendingH = 0;
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryParseApplicationExtension:                                  */
        /*                                                                    */
        /* Reads an application extension, and takes the loop count out of it */
        /* when it is NETSCAPE2.0.                                            */
        /*                                                                    */
        /* THE LOOP COUNT IS NOT IN THE SPECIFICATION AT ALL.  GIF89a defines */
        /* the application extension as an escape hatch and says nothing      */
        /* about looping; NETSCAPE2.0 is a convention from Netscape Navigator */
        /* 2.0, and the one way of saying how many times to play that this    */
        /* decoder recognises.  A GIF with no such block plays once.          */
        /*                                                                    */
        /* ZERO MEANS FOREVER, which is why GIFS_bHasLoopCount exists beside  */
        /* the count: a file with no extension and a file asking to loop      */
        /* endlessly both leave it at zero.  Any other count is taken as the  */
        /* number of PLAYS, the meaning FRM_clsFrameSet gives its loop count  */
        /* and the one GIF_WriteLoopExtension writes, so a file this library  */
        /* writes reads back to the count it was given.  Whether other        */
        /* readers play it that many times or one more is not established.    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     rdrIo    : Positioned at the extension's block size byte.      */
        /*                Not tested: a null reader throws                    */
        /*                NullReferenceException.                             */
        /*     stateIo  : Receives the loop count when one is found.  Not     */
        /*                tested either.                                      */
        /*     sReason  : Receives "" or why the extension was refused.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the extension was read or skipped         */
        /*                cleanly.                                            */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryParseApplicationExtension(BYTER_clsReader rdrIo,
                                                            GIFS_clsDecodeState stateIo,
                                                            out string sReason)
        {
            byte[] arrId;
            string sId;
            int    iBlockSize;
            int    iSubSize;
            int    iKind;
            int    iLow;
            int    iHigh;
            int    i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (!rdrIo.BYTER_TryReadU8(out iBlockSize))
            {   /* Truncated at the block size. */
                sReason = "GIF: the file ends at an application extension block size";
                return(false);
            }

            if (iBlockSize != GIF_APP_ID_LENGTH)
            {   /* Not the eleven-byte identifier the convention uses, so it   */
                /* cannot be one we know.  Skip its payload and carry on.      */
                return(GIF_TrySkipSubBlockChain(rdrIo, iBlockSize, out sReason));
            }

            if (!rdrIo.BYTER_TryReadBytes(GIF_APP_ID_LENGTH, out arrId))
            {   /* Truncated inside the identifier.  (No memory for the copy is   */
                /* the runtime's.)                                                */
                sReason = "GIF: the file ends inside an application identifier";
                return(false);
            }

            /* BUILT CHARACTER BY CHARACTER rather than through a text       */
            /* decoder, because the identifier is eleven raw bytes that a    */
            /* malformed file may fill with anything at all -- and running   */
            /* arbitrary bytes through an encoding can replace or drop the   */
            /* ones that are not valid text, so the identifier compared      */
            /* would not be the one in the file.                             */
            sId = "";

            for (i = 0; i < GIF_APP_ID_LENGTH; i++)
            {   /* One byte per iteration. */
                sId = sId + ((char)arrId[i]).ToString();
            }

            if (!string.Equals(sId, GIF_APP_NETSCAPE, StringComparison.Ordinal))
            {   /* Some other application's data.  Skipping it is correct --   */
                /* the block exists precisely so unknown extensions can be     */
                /* ignored safely.                                             */
                return(GIF_TrySkipSubBlockChain(rdrIo, 0, out sReason));
            }

            /* NETSCAPE2.0's payload is one sub-block of three bytes: a kind   */
            /* byte of 1, then the count little-endian.                        */
            if (!rdrIo.BYTER_TryReadU8(out iSubSize))
            {   /* Truncated at the payload's length. */
                sReason = "GIF: the file ends inside a NETSCAPE extension";
                return(false);
            }

            if (iSubSize == 3)
            {   /* The shape the convention defines. */
                if (!rdrIo.BYTER_TryReadU8(out iKind) ||
                    !rdrIo.BYTER_TryReadU8(out iLow) ||
                    !rdrIo.BYTER_TryReadU8(out iHigh))
                {   /* Truncated inside the payload. */
                    sReason = "GIF: the file ends inside a NETSCAPE loop count";
                    return(false);
                }

                if (iKind == GIF_NETSCAPE_LOOP)
                {   /* A loop count, little-endian like every other multi-   */
                    /* byte field in the format.                             */
                    stateIo.GIFS_iLoopCount    = iLow | (iHigh << 8);
                    stateIo.GIFS_bHasLoopCount = true;
                }

                /* Whatever the kind byte said, the chain still has to be   */
                /* walked to its terminator.                                */
                return(GIF_TrySkipSubBlockChain(rdrIo, 0, out sReason));
            }

            /* An unexpected payload size: skip what it declared and then the   */
            /* rest of the chain.                                               */
            return(GIF_TrySkipSubBlockChain(rdrIo, iSubSize, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryBuildImage:                                                 */
        /*                                                                    */
        /* Wraps the finished canvas in an IMG_clsBuffer.  NOTHING IN THIS    */
        /* LIBRARY CALLS THIS: GIF_TryDecode's picture is the canvas itself,  */
        /* and GIF_TryDecodeFramesInto copies each frame into the caller's    */
        /* pictures; it is kept as a public helper for a caller driving the   */
        /* decode's pieces by hand.                                           */
        /*                                                                    */
        /* THE RESULT IS ALWAYS FOUR CHANNELS, and that is a decision rather  */
        /* than an accident.  Every other codec here returns a channel count  */
        /* the FILE's own fields decide -- PNG's color type and transparency  */
        /* chunk, JPEG's components -- mapped onto the buffer's shapes.  GIF  */
        /* has no such field: it has a CANVAS that a frame need not fill, so  */
        /* pixels outside the frame belong to no palette entry, and this      */
        /* decoder leaves them transparent unless the first frame's           */
        /* background fill paints them.  Alpha is therefore intrinsic to      */
        /* GIF's model here and not an optional extra, and a decoder          */
        /* returning three channels would have to invent a color for those    */
        /* pixels.  stb reaches the same answer by the same route.            */
        /*                                                                    */
        /* A CALLER WANTING RGB USES IMG_TryConvertChannels, which exists for */
        /* exactly this; the dispatcher hands every codec's result back as    */
        /* the codec made it, so the conversion is the caller's.              */
        /*                                                                    */
        /* WHETHER THE CANVAS IS COPIED IS THE CALLER'S CHOICE, and both      */
        /* answers are right for their caller.  Passing false hands the       */
        /* canvas over, right for a caller that decodes one frame and then    */
        /* drops the state, where a copy would protect a buffer with no other */
        /* owner; GIF_TryDecode no longer comes here at all, as its picture   */
        /* IS the canvas from the start (GIF_TryDecodeInto draws into it).  A */
        /* direct caller passing false gets the live canvas, which any        */
        /* further frame it decodes would draw over.                          */
        /*                                                                    */
        /* AN ANIMATION MUST COPY (GIF_TryDecodeFramesInto copies too, for    */
        /* the same reason), and getting that wrong is a bug with a           */
        /* very recognisable shape: every frame of the returned set would be  */
        /* the same array, so the whole animation would show the LAST frame   */
        /* N times over.  It would pass any check of frame count, geometry or */
        /* delay, and only a comparison of the pixels between two frames      */
        /* would notice.                                                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIn  : The finished decode state.  Not tested: a null      */
        /*                state throws NullReferenceException.                */
        /*     bCopy    : true takes a private copy of the canvas; false      */
        /*                hands the live one over.                            */
        /*     imgOut   : Receives the image, or null on failure.             */
        /*     sReason  : Receives "" or why the buffer was refused.          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when a valid buffer was produced.              */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryBuildImage(GIFS_clsDecodeState stateIn, bool bCopy,
                                             out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer img;
            byte[]        arrSamples;

            /* Fail closed: no image unless validation passes. */
            imgOut  = null;
            sReason = "";

            if (bCopy)
            {   /* An animation frame: the canvas keeps being drawn on, so   */
                /* this frame needs its own copy of it.                      */
                try
                {   /* As large as the canvas, so no memory for it is   */
                    /* answered false, as the Try promises.             */
                    arrSamples = new byte[stateIn.GIFS_arrOut.Length];
                }
                catch (OutOfMemoryException)
                {   /* No memory for the frame's copy: refused, saying how large. */
                    sReason = "GIF: no memory for a " + stateIn.GIFS_arrOut.Length.ToString() +
                              "-byte frame copy";
                    return(false);
                }

                /* The canvas as it stands, into the frame's own array. */
                Array.Copy(stateIn.GIFS_arrOut, arrSamples, arrSamples.Length);
            }
            else
            {   /* No copy asked for: the live canvas is handed over, and   */
                /* any further frame decoded on this state draws over it.   */
                arrSamples = stateIn.GIFS_arrOut;
            }

            /* Filled by hand rather than through IMG_TryAllocate, which     */
            /* would allocate the samples this already has; the validation   */
            /* below stands in for that function's checks.                   */
            img = new IMG_clsBuffer();

            /* The screen's size, four 8-bit channels, and the samples above. */
            img.IMG_iWidth         = stateIn.GIFS_iWidth;
            img.IMG_iHeight        = stateIn.GIFS_iHeight;
            img.IMG_iChannels      = IMG_clsBuffer.IMG_CHANNELS_RGBA;
            img.IMG_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
            img.IMG_arrSamples8    = arrSamples;
            img.IMG_arrSamples16   = null;

            if (!IMG_clsBuffer.IMG_TryValidate(img, out sReason))
            {   /* The canvas and the declared geometry disagree -- possible   */
                /* only in a caller's own state, or through a defect in this   */
                /* file, never from the GIF.                                   */
                return(false);
            }

            /* Handed to the caller only now that it has validated. */
            imgOut = img;

            /* A complete RGBA image of the logical screen. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryMeasureDecode:                                              */
        /*                                                                    */
        /* Reads a GIF's header and gives the logical screen's size -- the    */
        /* picture GIF_TryDecodeInto decodes into is always that size, four   */
        /* channels (RGBA) at 8 bits -- making the decode's header refusals   */
        /* and the canvas's size refusal in the same words, without decoding. */
        /* The header record, the reader and the two color tables the header  */
        /* parse makes are small objects, the runtime's.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Caller-owned buffer holding the file.  Not          */
        /*                modified.  A null array throws                      */
        /*                ArgumentNullException.                              */
        /*     iOffset  : Index of the file's first byte within arrData.      */
        /*     iLength  : Length of the file in bytes.                        */
        /*     iWidth   : Receives the screen's width; 0 on refusal.          */
        /*     iHeight  : Receives the screen's height; 0 on refusal.         */
        /*     sReason  : Receives "" or why the file is refused.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the header is good and the size stands.   */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryMeasureDecode(byte[] arrData, int iOffset, int iLength,
                                                out int iWidth, out int iHeight, out string sReason)
        {
            BYTER_clsReader     rdr;
            GIFS_clsDecodeState state;
            GIFH_clsHeader      hdr;

            /* Fail closed: no size unless the header and screen pass. */
            iWidth  = 0;
            iHeight = 0;
            sReason = "";

            if (arrData == null)
            {   /* A null buffer is a CALLER bug, not malformed image data,   */
                /* so it throws rather than returning a reason string.        */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength,
                                                               out sReason))
            {   /* The offset and length do not describe a region of the   */
                /* array; nothing can be read.                             */
                return(false);
            }

            /* The header, read by the decode's own parser into a state of   */
            /* its own, so its refusals are the decode's.                    */
            rdr   = new BYTER_clsReader(arrData, iOffset, iLength);
            state = new GIFS_clsDecodeState();

            if (!GIF_TryParseHeader(rdr, state, out hdr, out sReason))
            {   /* Not a GIF, or a GIF whose screen makes no sense. */
                return(false);
            }

            if (!Gif_TryCheckScreen(state.GIFS_iWidth, state.GIFS_iHeight, out sReason))
            {   /* The declared screen is too large to hold. */
                return(false);
            }

            /* The screen's size, the picture's. */
            iWidth  = state.GIFS_iWidth;
            iHeight = state.GIFS_iHeight;

            /* A header the decode would accept. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryDecodeInto:                                                 */
        /*                                                                    */
        /* GIF_TryDecode's work into the CALLER's buffers: the first frame,   */
        /* composited onto the logical screen, drawn straight into imgOut --  */
        /* the canvas IS the caller's picture, which must be exactly the      */
        /* measured screen, four channels at 8 bits, its sample array that    */
        /* size or longer (only the screen's extent is cleared and drawn).    */
        /* The rest is the decode's working memory: the history (a byte a     */
        /* pixel or more), the two color tables (GIF_DECODE_PALETTE_BYTES or  */
        /* more each, cleared first, as fresh ones would be), the three LZW   */
        /* dictionary tables and the emit stack (GIF_LZW_MAX_CODES or more    */
        /* each) and disposal 3's restore buffer (the canvas's size or more)  */
        /* -- each its own argument, since one C# array cannot be split into  */
        /* several.                                                           */
        /*                                                                    */
        /* arrRestore MAY BE NULL: a file with no disposal-3 frame never      */
        /* touches it, and one that has such a frame then makes its own       */
        /* snapshot, the one allocation this function can make.  On a refusal */
        /* after the header the picture's samples are unspecified.            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData          : Caller-owned buffer holding the file.  Not  */
        /*                        modified.  A null array throws              */
        /*                        ArgumentNullException, as does a null       */
        /*                        imgOut.                                     */
        /*     iOffset          : Index of the file's first byte.             */
        /*     iLength          : Length of the file in bytes.                */
        /*     arrHistory       : Which pixels a frame drew, width x height.  */
        /*     arrRestore       : Disposal 3's snapshot, or null -- second.   */
        /*     arrGlobalPalette : The global color table.                     */
        /*     arrLocalPalette  : The local color table.                      */
        /*     arrCodePrefix    : The dictionary's prefix table.              */
        /*     arrCodeFirst     : The dictionary's first-character table.     */
        /*     arrCodeSuffix    : The dictionary's suffix table.              */
        /*     arrEmitStack     : The code expansion's stack.                 */
        /*     imgOut           : The picture.                                */
        /*     sReason          : Receives "" or why the decode was refused.  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the first frame is in imgOut.                 */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryDecodeInto(byte[] arrData, int iOffset, int iLength,
                                             byte[] arrHistory, byte[] arrRestore,
                                             byte[] arrGlobalPalette, byte[] arrLocalPalette,
                                             short[] arrCodePrefix, byte[] arrCodeFirst,
                                             byte[] arrCodeSuffix, byte[] arrEmitStack,
                                             IMG_clsBuffer imgOut, out string sReason)
        {
            BYTER_clsReader     rdr;
            GIFS_clsDecodeState state;
            GIFH_clsHeader      hdr;
            bool                bEnded;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (arrData == null)
            {   /* A null file buffer is a caller bug, so it throws. */
                throw new ArgumentNullException("arrData");
            }

            if (imgOut == null)
            {   /* No picture to draw into: a caller bug, so it throws. */
                throw new ArgumentNullException("imgOut");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength,
                                                               out sReason))
            {   /* The offset and length do not describe a region of the   */
                /* array; nothing can be read.                             */
                return(false);
            }

            if (arrGlobalPalette == null || arrGlobalPalette.Length < GIF_DECODE_PALETTE_BYTES ||
                arrLocalPalette == null || arrLocalPalette.Length < GIF_DECODE_PALETTE_BYTES)
            {   /* The header parse needs both tables before anything else. */
                sReason = "GIF decode: each color table must be " + GIF_DECODE_PALETTE_BYTES.ToString() +
                          " bytes or longer";
                return(false);
            }

            /* The caller's color tables, cleared to a fresh table's zeros:   */
            /* an index past a short table reads an empty entry, and a        */
            /* reused table's old colors must not show through there.  The    */
            /* header parse then uses them instead of making its own.         */
            Array.Clear(arrGlobalPalette, 0, GIF_DECODE_PALETTE_BYTES);
            Array.Clear(arrLocalPalette, 0, GIF_DECODE_PALETTE_BYTES);

            /* The reader over the file, and a state holding the two tables. */
            rdr   = new BYTER_clsReader(arrData, iOffset, iLength);
            state = new GIFS_clsDecodeState();
            state.GIFS_arrGlobalPalette = arrGlobalPalette;
            state.GIFS_arrLocalPalette  = arrLocalPalette;

            if (!GIF_TryParseHeader(rdr, state, out hdr, out sReason))
            {   /* Not a GIF, or a GIF whose screen makes no sense. */
                return(false);
            }

            if (!Gif_TryCheckScreen(state.GIFS_iWidth, state.GIFS_iHeight, out sReason))
            {   /* The declared screen is too large to hold. */
                return(false);
            }

            if (imgOut.IMG_iWidth != state.GIFS_iWidth || imgOut.IMG_iHeight != state.GIFS_iHeight ||
                imgOut.IMG_iChannels != IMG_clsBuffer.IMG_CHANNELS_RGBA ||
                imgOut.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
            {   /* The picture's shape stays exact: the measured screen, RGBA,   */
                /* tested before the validation.                                 */
                sReason = "GIF decode: the picture must be " + state.GIFS_iWidth.ToString() + "x" +
                          state.GIFS_iHeight.ToString() + ", 4 channels, 8 bits";
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgOut, out sReason))
            {   /* Its array shorter than its shape: the validator's reason. */
                return(false);
            }

            /* The caller's buffers attached; the canvas set-up then checks   */
            /* the rest against the screen and clears what it would have      */
            /* made fresh.                                                    */
            state.GIFS_bCallerBuffers = true;
            state.GIFS_arrOut         = imgOut.IMG_arrSamples8;
            state.GIFS_arrHistory     = arrHistory;
            state.GIFS_arrRestore     = arrRestore;
            state.GIFS_arrCodePrefix  = arrCodePrefix;
            state.GIFS_arrCodeFirst   = arrCodeFirst;
            state.GIFS_arrCodeSuffix  = arrCodeSuffix;
            state.GIFS_arrEmitStack   = arrEmitStack;

            if (!GIF_TryAllocateCanvas(state, out sReason))
            {   /* A working buffer missing or too short: refused. */
                return(false);
            }

            /* The first frame only; the rest of the file is never read. */
            if (!GIF_TryDecodeNextFrame(rdr, state, true, out bEnded, out sReason))
            {   /* Malformed somewhere between the header and the raster. */
                return(false);
            }

            if (bEnded)
            {   /* A structurally valid GIF that carries no image at all;     */
                /* returning a blank canvas would be a picture we invented.   */
                sReason = "GIF: the stream ended without any image descriptor";
                return(false);
            }

            /* The first frame is in the caller's picture. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryDecode:                                                     */
        /*                                                                    */
        /* THE PUBLIC ENTRY POINT.  Decodes a GIF's first frame, composited   */
        /* onto the logical screen.                                           */
        /*                                                                    */
        /* AN ANIMATED GIF DECODES TO ITS FIRST FRAME HERE, which is what a   */
        /* caller that does not care about animation wants.                   */
        /* GIF_TryDecodeFrames is the call that returns all of them.          */
        /*                                                                    */
        /* THE ALLOCATING FORM, kept for every existing caller:               */
        /* GIF_TryMeasureDecode reads the header, the picture and the history */
        /* are made -- sized by the file, so no memory for them is answered   */
        /* false, in the canvas set-up's words -- then the two color tables   */
        /* and the dictionary, small objects, the runtime's, and              */
        /* GIF_TryDecodeInto, the one implementation, decodes into them with  */
        /* no restore buffer (a disposal-3 frame makes its own).              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Caller-owned buffer holding the file.  Not          */
        /*                modified.  A null array throws                      */
        /*                ArgumentNullException, from GIF_TryMeasureDecode    */
        /*               .                                                    */
        /*     iOffset  : Index of the file's first byte within arrData.      */
        /*     iLength  : Length of the file in bytes.                        */
        /*     imgOut   : Receives the decoded image, or null on failure.     */
        /*     sReason  : Receives "" on success, or a short human-readable   */
        /*                cause.  For a log line, never for a caller to       */
        /*                parse.                                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the first frame decoded.                  */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryDecode(byte[] arrData, int iOffset, int iLength,
                                         out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer img;
            byte[]        arrHistory;
            byte[]        arrGlobal;
            byte[]        arrLocal;
            short[]       arrPrefix;
            byte[]        arrFirst;
            byte[]        arrSuffix;
            byte[]        arrStack;
            int           iWidth;
            int           iHeight;
            int           iPixels;

            /* Fail closed: no image unless the last lines are reached. */
            imgOut = null;

            /* The window and the header: every refusal the decode makes   */
            /* before its first block, and the screen's size.              */
            if (!GIF_TryMeasureDecode(arrData, iOffset, iLength, out iWidth, out iHeight, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* The measure has checked that the canvas's size fits an int. */
            iPixels = iWidth * iHeight;

            try
            {   /* The picture, which the decode draws into as its canvas,     */
                /* filled by hand rather than through IMG_TryAllocate so the   */
                /* geometry the decode checks is the GIF's own; and the        */
                /* history.  Sized by the file, so a size under the limit      */
                /* that is more than the machine has is a refusal, in the      */
                /* canvas set-up's words.                                      */
                img                    = new IMG_clsBuffer();
                img.IMG_iWidth         = iWidth;
                img.IMG_iHeight        = iHeight;
                img.IMG_iChannels      = IMG_clsBuffer.IMG_CHANNELS_RGBA;
                img.IMG_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
                img.IMG_arrSamples8    = new byte[iPixels * GIF_CHANNELS];
                img.IMG_arrSamples16   = null;
                arrHistory             = new byte[iPixels];
            }
            catch (OutOfMemoryException)
            {   /* Not enough memory for the canvases: refused. */
                sReason = "GIF: a logical screen of " + iWidth.ToString() + "x" + iHeight.ToString() +
                          " needs more memory than is available";
                return(false);
            }

            /* The color tables and the dictionary: fixed sizes, small   */
            /* objects whose out-of-memory is the runtime's.             */
            arrGlobal = new byte[GIF_DECODE_PALETTE_BYTES];
            arrLocal  = new byte[GIF_DECODE_PALETTE_BYTES];
            arrPrefix = new short[GIF_LZW_MAX_CODES];
            arrFirst  = new byte[GIF_LZW_MAX_CODES];
            arrSuffix = new byte[GIF_LZW_MAX_CODES];
            arrStack  = new byte[GIF_LZW_MAX_CODES];

            /* The one implementation, into those buffers, with no restore   */
            /* buffer: a disposal-3 frame makes its own snapshot.            */
            if (!GIF_TryDecodeInto(arrData, iOffset, iLength, arrHistory, null, arrGlobal, arrLocal,
                                   arrPrefix, arrFirst, arrSuffix, arrStack, img, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* Handed over now that the frame is in it. */
            imgOut = img;

            /* A complete RGBA image of the logical screen. */
            return(true);
        }

        /*------------------------------------------------------------------------*/
        /* GIF_TryMeasureDecodeFrames:                                            */
        /*                                                                        */
        /* Reads a GIF's header and walks its blocks to COUNT its frames,         */
        /* without decoding any: the screen's size and the frame count are        */
        /* what a caller of GIF_TryDecodeFramesInto allocates by -- that many     */
        /* pictures of the screen's size, RGBA at 8 bits.  The walk is the        */
        /* frame decode's own block dispatch, its parsers making the same         */
        /* refusals, with each frame's LZW raster skipped as a sub-block          */
        /* chain after its minimum-code-size byte; no canvas is needed, as        */
        /* nothing it calls reads one.  A frame count past                        */
        /* FRM_clsFrameSet.FRM_MAX_FRAMES -- the decode's frame-count limit -- is */
        /* refused here first.  A file whose raster the walk passes but the       */
        /* decode refuses still fails, with the decoder's reason, in the          */
        /* Into.  The header record, reader and color tables are small, the       */
        /* runtime's.                                                             */
        /*                                                                        */
        /* Arguments:                                                             */
        /*     arrData  : Caller-owned buffer holding the file.  Not              */
        /*                modified.  A null array throws ArgumentNullException    */
        /*               .                                                        */
        /*     iOffset  : Index of the file's first byte within arrData.          */
        /*     iLength  : Length of the file in bytes.                            */
        /*     iWidth   : Receives the screen's width; 0 on refusal.              */
        /*     iHeight  : Receives the screen's height; 0 on refusal.             */
        /*     iFrames  : Receives the frame count; 0 on refusal.                 */
        /*     sReason  : Receives "" or why the file is refused.                 */
        /*                                                                        */
        /* Returns:                                                               */
        /*     bool     : true when at least one frame was counted.               */
        /*------------------------------------------------------------------------*/

        public static bool GIF_TryMeasureDecodeFrames(byte[] arrData, int iOffset, int iLength,
                                                      out int iWidth, out int iHeight, out int iFrames,
                                                      out string sReason)
        {
            BYTER_clsReader     rdr;
            GIFS_clsDecodeState state;
            GIFH_clsHeader      hdr;
            int                 iTag;
            int                 iLabel;
            int                 iLeft;
            int                 iTop;
            int                 iFrameWidth;
            int                 iFrameHeight;
            int                 iFlags;
            int                 iEntries;
            int                 iCount;

            /* Fail closed: no sizes unless the walk reaches the trailer. */
            iWidth  = 0;
            iHeight = 0;
            iFrames = 0;
            sReason = "";

            if (arrData == null)
            {   /* A null buffer is a CALLER bug, not malformed image data. */
                throw new ArgumentNullException("arrData");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength,
                                                               out sReason))
            {   /* The offset and length do not describe a region of the   */
                /* array; nothing can be read.                             */
                return(false);
            }

            /* The header, by the decode's own parser into a state of its   */
            /* own; its two color tables are where a local table is read.   */
            rdr   = new BYTER_clsReader(arrData, iOffset, iLength);
            state = new GIFS_clsDecodeState();

            if (!GIF_TryParseHeader(rdr, state, out hdr, out sReason))
            {   /* Not a GIF, or a GIF whose screen makes no sense. */
                return(false);
            }

            if (!Gif_TryCheckScreen(state.GIFS_iWidth, state.GIFS_iHeight, out sReason))
            {   /* The declared screen is too large to hold. */
                return(false);
            }

            /* No frame counted yet. */
            iCount = 0;

            for (;;)
            {   /* One block per iteration, until the trailer. */
                if (!rdr.BYTER_TryReadU8(out iTag))
                {   /* The file ended between blocks: the decode's refusal. */
                    sReason = "GIF: the file ends without a trailer block";
                    return(false);
                }

                if (iTag == GIF_BLOCK_TRAILER)
                {   /* The end of the stream: every frame counted. */
                    break;
                }

                if (iTag == GIF_BLOCK_EXTENSION)
                {   /* An extension, through the decode's own parsers, which   */
                    /* only set the state's fields; their truncations are      */
                    /* refusals here as there.                                 */
                    if (!rdr.BYTER_TryReadU8(out iLabel))
                    {   /* Truncated at the extension label. */
                        sReason = "GIF: the file ends at an extension label";
                        return(false);
                    }

                    if (iLabel == GIF_EXT_GRAPHIC_CONTROL)
                    {   /* Frame control: parsed, as its truncation is a refusal. */
                        if (!GIF_TryParseGraphicControl(rdr, state, out sReason))
                        {   /* Truncated inside it. */
                            return(false);
                        }
                    }
                    else if (iLabel == GIF_EXT_APPLICATION)
                    {   /* Application data, parsed for its refusals. */
                        if (!GIF_TryParseApplicationExtension(rdr, state, out sReason))
                        {   /* Truncated inside it. */
                            return(false);
                        }
                    }
                    else if (!GIF_TrySkipSubBlockChain(rdr, 0, out sReason))
                    {   /* Comment, plain text or another extension, truncated. */
                        return(false);
                    }

                    /* The extension is consumed; on to the next block. */
                    continue;
                }

                if (iTag != GIF_BLOCK_IMAGE)
                {   /* Neither an image, an extension nor the trailer. */
                    sReason = "GIF: 0x" + iTag.ToString("X2") +
                              " is not a known block introducer";
                    return(false);
                }

                /* An image descriptor: its fields, then the frame's          */
                /* rectangle checked against the screen as the decode does.   */
                if (!rdr.BYTER_TryReadU16LE(out iLeft) ||
                    !rdr.BYTER_TryReadU16LE(out iTop) ||
                    !rdr.BYTER_TryReadU16LE(out iFrameWidth) ||
                    !rdr.BYTER_TryReadU16LE(out iFrameHeight) ||
                    !rdr.BYTER_TryReadU8(out iFlags))
                {   /* Truncated inside the descriptor. */
                    sReason = "GIF: the file ends inside an image descriptor";
                    return(false);
                }

                /* The frame walk reads the interlace bit from here. */
                state.GIFS_iLocalFlags = iFlags;

                if (!GIF_TrySetUpFrameWalk(state, iLeft, iTop, iFrameWidth, iFrameHeight, out sReason))
                {   /* The frame does not fit the logical screen. */
                    return(false);
                }

                if ((iFlags & GIF_FLAG_COLOR_TABLE) != 0)
                {   /* A local table: read into this call's own, for its   */
                    /* refusals.                                           */
                    iEntries = 2 << (iFlags & GIF_FLAG_TABLE_SIZE);

                    if (!GIF_TryParseColorTable(rdr, state.GIFS_arrLocalPalette, iEntries,
                                                state.GIFS_iTransparentIndex, out sReason))
                    {   /* The local table is truncated. */
                        return(false);
                    }
                }
                else if ((state.GIFS_iFlags & GIF_FLAG_COLOR_TABLE) == 0)
                {   /* Neither table exists: the decode's own refusal. */
                    sReason = "GIF: the frame has no local color table and " +
                              "the file has no global one";
                    return(false);
                }

                /* The raster skipped: its minimum-code-size byte, then its   */
                /* sub-block chain to the terminator.                         */
                if (!rdr.BYTER_TrySkip(1) || !GIF_TrySkipSubBlockChain(rdr, 0, out sReason))
                {   /* Truncated inside the frame's image data. */
                    sReason = "GIF: the file ends inside a frame's image data";
                    return(false);
                }

                /* One more frame counted. */
                iCount = iCount + 1;

                /* THE FRAME-COUNT LIMIT, which bounds the work: a small file   */
                /* can declare an enormous canvas and then repeat a tiny        */
                /* frame, so the cost is frames times canvas rather than        */
                /* anything the file's own size bounds.  FRM_clsFrameSet        */
                /* caps what it will validate; refusing here, while only        */
                /* counting, means no picture is ever made for such a file.     */
                if (iCount > FRM_clsFrameSet.FRM_MAX_FRAMES)
                {   /* More frames than any set may hold: refused. */
                    sReason = "GIF: the stream declares more than " +
                              FRM_clsFrameSet.FRM_MAX_FRAMES.ToString() + " frames";
                    return(false);
                }
            }

            if (iCount < 1)
            {   /* A structurally valid GIF carrying no image at all. */
                sReason = "GIF: the stream ended without any image descriptor";
                return(false);
            }

            /* The screen's size and the count, the set's shape. */
            iWidth  = state.GIFS_iWidth;
            iHeight = state.GIFS_iHeight;
            iFrames = iCount;

            /* A file whose every block the decode's walk accepts. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryDecodeFramesInto:                                           */
        /*                                                                    */
        /* GIF_TryDecodeFrames' work into the CALLER's buffers: every frame,  */
        /* composited onto the logical screen, drawn on the caller's canvas   */
        /* and copied into the caller's frame set as it completes.  The set   */
        /* must hold exactly as many pictures as the file has frames          */
        /* (GIF_TryMeasureDecodeFrames' count), each exactly the screen,      */
        /* RGBA at 8 bits, its array that size or longer (only the screen's   */
        /* extent written), and a delay array at least that long; the frames' */
        /* delays and the file's loop count are written into it.  A file with */
        /* more frames, or fewer, than the set's pictures is refused.  The    */
        /* canvas (the screen's bytes or more) is the caller's own -- a frame */
        /* is copied out of it, never drawn in a frame picture -- and the     */
        /* history, tables and optional restore are GIF_TryDecodeInto's.      */
        /* On a refusal after the header the pictures' samples are            */
        /* unspecified.                                                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData          : Caller-owned buffer holding the file.  Not  */
        /*                        modified.  A null array throws              */
        /*                        ArgumentNullException, as does a null       */
        /*                        frmOut.                                     */
        /*     iOffset          : Index of the file's first byte.             */
        /*     iLength          : Length of the file in bytes.                */
        /*     arrCanvas        : The canvas the frames are drawn on.         */
        /*     arrHistory       : Which pixels a frame drew, width x height.  */
        /*     arrRestore       : Disposal 3's snapshot, or null -- after the */
        /*                        history.                                    */
        /*     arrGlobalPalette : The global color table.                     */
        /*     arrLocalPalette  : The local color table.                      */
        /*     arrCodePrefix    : The dictionary's prefix table.              */
        /*     arrCodeFirst     : The dictionary's first-character table.     */
        /*     arrCodeSuffix    : The dictionary's suffix table.              */
        /*     arrEmitStack     : The code expansion's stack.                 */
        /*     frmOut           : The frame set.                              */
        /*     sReason          : Receives "" or why the decode was refused.  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when every frame is in the set.                    */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryDecodeFramesInto(byte[] arrData, int iOffset, int iLength,
                                                   byte[] arrCanvas, byte[] arrHistory,
                                                   byte[] arrRestore, byte[] arrGlobalPalette,
                                                   byte[] arrLocalPalette, short[] arrCodePrefix,
                                                   byte[] arrCodeFirst, byte[] arrCodeSuffix,
                                                   byte[] arrEmitStack, FRM_clsFrameSet frmOut,
                                                   out string sReason)
        {
            BYTER_clsReader     rdr;
            GIFS_clsDecodeState state;
            GIFH_clsHeader      hdr;
            IMG_clsBuffer       imgFrame;
            bool                bEnded;
            bool                bFirst;
            int                 iPictures;
            int                 iCanvasBytes;
            int                 iFrame;
            int                 i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (arrData == null)
            {   /* A null file buffer is a caller bug, so it throws. */
                throw new ArgumentNullException("arrData");
            }

            if (frmOut == null)
            {   /* No set to fill: a caller bug, so it throws. */
                throw new ArgumentNullException("frmOut");
            }

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength,
                                                               out sReason))
            {   /* The offset and length do not describe a region of the   */
                /* array; nothing can be read.                             */
                return(false);
            }

            if (arrGlobalPalette == null || arrGlobalPalette.Length < GIF_DECODE_PALETTE_BYTES ||
                arrLocalPalette == null || arrLocalPalette.Length < GIF_DECODE_PALETTE_BYTES)
            {   /* The header parse needs both tables before anything else. */
                sReason = "GIF decode: each color table must be " + GIF_DECODE_PALETTE_BYTES.ToString() +
                          " bytes or longer";
                return(false);
            }

            /* The caller's color tables cleared, as GIF_TryDecodeInto does,   */
            /* and given to the header parse.                                  */
            Array.Clear(arrGlobalPalette, 0, GIF_DECODE_PALETTE_BYTES);
            Array.Clear(arrLocalPalette, 0, GIF_DECODE_PALETTE_BYTES);

            /* The reader over the file, and a state holding the two tables. */
            rdr   = new BYTER_clsReader(arrData, iOffset, iLength);
            state = new GIFS_clsDecodeState();
            state.GIFS_arrGlobalPalette = arrGlobalPalette;
            state.GIFS_arrLocalPalette  = arrLocalPalette;

            if (!GIF_TryParseHeader(rdr, state, out hdr, out sReason))
            {   /* Not a GIF, or a GIF whose screen makes no sense. */
                return(false);
            }

            if (!Gif_TryCheckScreen(state.GIFS_iWidth, state.GIFS_iHeight, out sReason))
            {   /* The declared screen is too large to hold. */
                return(false);
            }

            if (frmOut.FRM_arrFrames == null || frmOut.FRM_arrFrames.Length < 1 ||
                frmOut.FRM_arrDelaysMs == null || frmOut.FRM_arrDelaysMs.Length < frmOut.FRM_arrFrames.Length)
            {   /* No pictures, or too few delay slots for them; a longer   */
                /* delay array is taken.                                    */
                sReason = "GIF decode: the frame set needs at least one picture and a delay for each";
                return(false);
            }

            /* Every picture checked up front, so no frame is decoded into a   */
            /* set that could not take them all.                               */
            iPictures = frmOut.FRM_arrFrames.Length;

            for (i = 0; i < iPictures; i++)
            {   /* One picture per iteration: the screen, RGBA, 8 bits. */
                imgFrame = frmOut.FRM_arrFrames[i];

                if (imgFrame == null || imgFrame.IMG_iWidth != state.GIFS_iWidth ||
                    imgFrame.IMG_iHeight != state.GIFS_iHeight ||
                    imgFrame.IMG_iChannels != IMG_clsBuffer.IMG_CHANNELS_RGBA ||
                    imgFrame.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
                {   /* Missing, or not the screen's exact shape: refused. */
                    sReason = "GIF decode: every picture must be " + state.GIFS_iWidth.ToString() + "x" +
                              state.GIFS_iHeight.ToString() + ", 4 channels, 8 bits";
                    return(false);
                }

                if (!IMG_clsBuffer.IMG_TryValidate(imgFrame, out sReason))
                {   /* Its array shorter than its shape: the validator's reason. */
                    return(false);
                }
            }

            /* The caller's buffers attached; the canvas set-up checks them   */
            /* against the screen and clears what it would have made fresh.   */
            state.GIFS_bCallerBuffers = true;
            state.GIFS_arrOut         = arrCanvas;
            state.GIFS_arrHistory     = arrHistory;
            state.GIFS_arrRestore     = arrRestore;
            state.GIFS_arrCodePrefix  = arrCodePrefix;
            state.GIFS_arrCodeFirst   = arrCodeFirst;
            state.GIFS_arrCodeSuffix  = arrCodeSuffix;
            state.GIFS_arrEmitStack   = arrEmitStack;

            if (!GIF_TryAllocateCanvas(state, out sReason))
            {   /* A working buffer missing or too short: refused. */
                return(false);
            }

            /* The canvas's extent, the bytes each frame copies. */
            iCanvasBytes = state.GIFS_iWidth * state.GIFS_iHeight * GIF_CHANNELS;
            iFrame       = 0;
            bFirst       = true;

            for (;;)
            {   /* One frame per iteration until the trailer. */
                if (!GIF_TryDecodeNextFrame(rdr, state, bFirst, out bEnded, out sReason))
                {   /* Malformed somewhere in this frame. */
                    return(false);
                }

                if (bEnded)
                {   /* The trailer.  Every frame the file holds is decoded. */
                    break;
                }

                if (iFrame >= iPictures)
                {   /* A frame with no picture left for it: refused. */
                    sReason = "GIF decode: the file has more frames than the set's " +
                              iPictures.ToString() + " pictures";
                    return(false);
                }

                /* COPIED out of the canvas, which keeps being drawn on, into   */
                /* this frame's picture over the screen's extent only; the      */
                /* frame's delay beside it, and the count on by one.            */
                Array.Copy(state.GIFS_arrOut, frmOut.FRM_arrFrames[iFrame].IMG_arrSamples8, iCanvasBytes);
                frmOut.FRM_arrDelaysMs[iFrame] = state.GIFS_iDelayMs;
                iFrame = iFrame + 1;

                /* From here on, undrawn pixels are left to what is there. */
                bFirst = false;
            }

            if (iFrame < 1)
            {   /* A structurally valid GIF carrying no image at all. */
                sReason = "GIF: the stream ended without any image descriptor";
                return(false);
            }

            if (iFrame < iPictures)
            {   /* Fewer frames than pictures: the set would hold blanks. */
                sReason = "GIF decode: the file has " + iFrame.ToString() + " frames, fewer than the set's " +
                          iPictures.ToString() + " pictures";
                return(false);
            }

            /* NO NETSCAPE EXTENSION MEANS PLAY ONCE, which is not the same    */
            /* as the loop count being zero -- zero means forever.  A file     */
            /* that says nothing gets 1, and only a file that asked for        */
            /* endless play gets FRM_LOOP_FOREVER.  A file's own count of 1    */
            /* reads the same as no extension: one play either way, which is   */
            /* why the encoder writes no extension for a count of 1.           */
            if (state.GIFS_bHasLoopCount)
            {   /* The file said how many times. */
                frmOut.FRM_iLoopCount = state.GIFS_iLoopCount;
            }
            else
            {   /* No extension: the default is a single play. */
                frmOut.FRM_iLoopCount = 1;
            }

            /* Every frame, composited, in order, with its delay. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryDecodeFrames:                                               */
        /*                                                                    */
        /* THE ANIMATION ENTRY POINT.                                         */
        /* Decodes every frame of a GIF, each one fully composited onto the   */
        /* logical screen, into an FRM_clsFrameSet.                           */
        /*                                                                    */
        /* THE FRAMES ARE PRE-COMPOSITED AND THAT IS THE WHOLE VALUE OF THIS  */
        /* CALL.  A GIF frame on the wire is a PATCH: a rectangle somewhere   */
        /* on the canvas, possibly with holes, whose meaning depends on what  */
        /* the frames before it left behind and on their disposal methods.    */
        /* Handing a caller the raw patches would make them reimplement half  */
        /* a GIF decoder to display anything.  This library's contract is     */
        /* complete images of identical size, and that is what comes back.    */
        /*                                                                    */
        /* A STILL GIF IS A ONE-FRAME ANIMATION here, not an error.  Nothing  */
        /* in the format distinguishes them -- a still image is simply a      */
        /* stream with one image descriptor -- so a caller that always uses   */
        /* this entry point never has to ask which kind it has.               */
        /*                                                                    */
        /* THE ALLOCATING FORM, kept for every existing caller:               */
        /* GIF_TryMeasureDecodeFrames counts the frames, the canvas, its      */
        /* history and the whole set -- every picture, made up front, and the */
        /* delays -- are made, then the color tables and the dictionary, and  */
        /* GIF_TryDecodeFramesInto, the one implementation, decodes into them */
        /* with no restore buffer (a disposal-3 frame makes its own).  The    */
        /* canvas, history and pictures are sized by the file, so no memory   */
        /* for them is answered false, in the canvas set-up's words; the      */
        /* tables, dictionary and set record are small, the runtime's.  A     */
        /* file the measure refuses is refused in the decoder's words: the    */
        /* decoder's frame walk is replayed (Gif_TryReplayFrameWalk) and its  */
        /* first refusal returned.                                            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : Caller-owned buffer holding the file.  Not          */
        /*                modified.  A null array throws                      */
        /*                ArgumentNullException, from the measure.            */
        /*     iOffset  : Index of the file's first byte within arrData.      */
        /*     iLength  : Length of the file in bytes.                        */
        /*     frmOut   : Receives the frame set, or null on failure.         */
        /*     sReason  : Receives "" on success, or a short human-readable   */
        /*                cause.                                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when at least one frame decoded.               */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryDecodeFrames(byte[] arrData, int iOffset, int iLength,
                                               out FRM_clsFrameSet frmOut, out string sReason)
        {
            FRM_clsFrameSet frm;
            IMG_clsBuffer   img;
            byte[]          arrCanvas;
            byte[]          arrHistory;
            int             iWidth;
            int             iHeight;
            int             iFrames;
            int             iCanvasBytes;
            int             i;
            string          sMeasureReason;

            /* Fail closed: no set unless the last lines are reached. */
            frmOut = null;

            /* The window, the header and the frame count: every refusal the   */
            /* block walk can make, the frame-count limit among them, before   */
            /* any frame is decoded or any picture made.                       */
            if (!GIF_TryMeasureDecodeFrames(arrData, iOffset, iLength, out iWidth, out iHeight, out iFrames,
                                            out sMeasureReason))
            {   /* Refused.  THE MEASURE'S WORDS ARE NOT NECESSARILY THE         */
                /* DECODER'S: it parses every frame's blocks before any raster   */
                /* is decoded, while the decoder decodes each frame before       */
                /* reading the next, so a cut or damaged raster is refused by    */
                /* the decoder, in its own words, before anything after it is    */
                /* read.  The decoder's walk is replayed to find that verdict;   */
                /* only if it somehow accepts the file does the measure's        */
                /* reason stand.                                                 */
                if (!Gif_TryReplayFrameWalk(arrData, iOffset, iLength, out sReason))
                {   /* The decoder's refusal. */
                    return(false);
                }

                /* The decoder's walk accepted it: the measure's reason stands. */
                sReason = sMeasureReason;
                return(false);
            }

            /* The measure has checked that the canvas's size fits an int. */
            iCanvasBytes = iWidth * iHeight * GIF_CHANNELS;

            try
            {   /* The canvas and its history, sized by the file: a size    */
                /* under the limit that is more than the machine has is a   */
                /* refusal, in the canvas set-up's words.                   */
                arrCanvas  = new byte[iCanvasBytes];
                arrHistory = new byte[iWidth * iHeight];
            }
            catch (OutOfMemoryException)
            {   /* Not enough memory for the canvases: refused. */
                sReason = "GIF: a logical screen of " + iWidth.ToString() + "x" + iHeight.ToString() +
                          " needs more memory than is available";
                return(false);
            }

            /* The set: a picture per frame, each filled by hand, and a   */
            /* delay slot per frame.                                      */
            frm                 = new FRM_clsFrameSet();
            frm.FRM_arrFrames   = new IMG_clsBuffer[iFrames];
            frm.FRM_arrDelaysMs = new int[iFrames];

            for (i = 0; i < iFrames; i++)
            {   /* One picture per iteration. */
                img                    = new IMG_clsBuffer();
                img.IMG_iWidth         = iWidth;
                img.IMG_iHeight        = iHeight;
                img.IMG_iChannels      = IMG_clsBuffer.IMG_CHANNELS_RGBA;
                img.IMG_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
                img.IMG_arrSamples16   = null;

                try
                {   /* As large as the canvas, so no memory for it is   */
                    /* answered false, as the Try promises.             */
                    img.IMG_arrSamples8 = new byte[iCanvasBytes];
                }
                catch (OutOfMemoryException)
                {   /* No memory for a frame's copy: refused, saying how large. */
                    sReason = "GIF: no memory for a " + iCanvasBytes.ToString() + "-byte frame copy";
                    return(false);
                }

                /* The picture into the set. */
                frm.FRM_arrFrames[i] = img;
            }

            /* The one implementation, into those buffers, with the tables      */
            /* and dictionary made here (small, the runtime's) and no restore   */
            /* buffer: a disposal-3 frame makes its own snapshot.               */
            if (!GIF_TryDecodeFramesInto(arrData, iOffset, iLength, arrCanvas, arrHistory, null,
                                         new byte[GIF_DECODE_PALETTE_BYTES],
                                         new byte[GIF_DECODE_PALETTE_BYTES],
                                         new short[GIF_LZW_MAX_CODES], new byte[GIF_LZW_MAX_CODES],
                                         new byte[GIF_LZW_MAX_CODES], new byte[GIF_LZW_MAX_CODES],
                                         frm, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            if (!FRM_clsFrameSet.FRM_TryValidate(frm, out sReason))
            {   /* The set is internally inconsistent, which would be a   */
                /* defect in this file rather than in the GIF.            */
                return(false);
            }

            /* Handed to the caller only now that it has validated. */
            frmOut = frm;

            /* Every frame, composited, in order, with its delay. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_TryReplayFrameWalk:                                            */
        /*                                                                    */
        /* Finds the decoder's own refusal of a malformed file, for           */
        /* GIF_TryDecodeFrames when GIF_TryMeasureDecodeFrames has refused    */
        /* the file in its own words.  It runs the decoder's frame walk --    */
        /* the header, the canvas set-up, then each frame decoded in turn,    */
        /* the frame-count limit after each, and the no-image refusal at the  */
        /* end -- keeping no frame, so the first refusal reached is the       */
        /* decoder's.  It runs only on a refusal path, so the canvas and      */
        /* dictionary it makes for itself cost nothing on a good file.        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrData  : The file's buffer, as the caller gave it.           */
        /*     iOffset  : Index of the file's first byte within arrData.      */
        /*     iLength  : Length of the file in bytes.                        */
        /*     sReason  : Receives the decoder's refusal; "" if none.         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : false with the decoder's reason when the walk       */
        /*                refuses the file; true when it does not, leaving    */
        /*                the measure's reason to stand.                      */
        /*--------------------------------------------------------------------*/

        private static bool Gif_TryReplayFrameWalk(byte[] arrData, int iOffset, int iLength, out string sReason)
        {
            BYTER_clsReader     rdr;
            GIFS_clsDecodeState state;
            GIFH_clsHeader      hdr;
            bool                bFirst;
            bool                bEnded;
            int                 iCount;

            /* Nothing refused yet. */
            sReason = "";

            if (!IMGDEC_clsDispatch.IMGDEC_TryValidateWindow(arrData, iOffset, iLength, out sReason))
            {   /* The window describes no region of the array. */
                return(false);
            }

            /* The header and the canvas, as the decode sets them up. */
            rdr   = new BYTER_clsReader(arrData, iOffset, iLength);
            state = new GIFS_clsDecodeState();

            if (!GIF_TryParseHeader(rdr, state, out hdr, out sReason))
            {   /* Not a GIF, or a GIF whose screen makes no sense. */
                return(false);
            }

            if (!GIF_TryAllocateCanvas(state, out sReason))
            {   /* The declared screen is too large to hold, or there is no   */
                /* memory for its canvas.                                     */
                return(false);
            }

            /* Each frame decoded in turn; nothing kept. */
            bFirst = true;
            iCount = 0;

            for (;;)
            {   /* One frame per iteration until the trailer. */
                if (!GIF_TryDecodeNextFrame(rdr, state, bFirst, out bEnded, out sReason))
                {   /* Malformed somewhere in this frame: the decoder's words. */
                    return(false);
                }

                if (bEnded)
                {   /* The trailer: the walk accepted every frame. */
                    break;
                }

                /* From here on, undrawn pixels are left to what is there. */
                bFirst = false;

                /* One more frame counted. */
                iCount = iCount + 1;

                /* The frame-count limit, after the frame. */
                if (iCount > FRM_clsFrameSet.FRM_MAX_FRAMES)
                {   /* More frames than any set may hold. */
                    sReason = "GIF: the stream declares more than " +
                              FRM_clsFrameSet.FRM_MAX_FRAMES.ToString() + " frames";
                    return(false);
                }
            }

            if (iCount < 1)
            {   /* A structurally valid GIF carrying no image at all. */
                sReason = "GIF: the stream ended without any image descriptor";
                return(false);
            }

            /* The walk refused nothing: the measure's reason stands. */
            sReason = "";
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_DefaultEncodeOptions:                                          */
        /*                                                                    */
        /* The options a caller gets by passing null: the largest table the   */
        /* format allows, no dithering, an animation's loop count taken from  */
        /* its frame set (GIFOPT_LOOP_FROM_FRAMES), and transparency decided  */
        /* from the image rather than by the caller.                          */
        /*                                                                    */
        /* THE PALETTE DEFAULT IS 256 RATHER THAN SOMETHING SMALLER because   */
        /* it is the only value that never sends an image to the quantiser    */
        /* that could have been written exactly.  Public surface, documented  */
        /* for callers outside the library.                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     GIFOPT_clsEncodeOptions : A fresh instance, never shared, so a */
        /*                               caller may modify it without         */
        /*                               affecting anyone else's defaults.    */
        /*--------------------------------------------------------------------*/

        public static GIFOPT_clsEncodeOptions GIF_DefaultEncodeOptions()
        {
            GIFOPT_clsEncodeOptions optNew;

            /* A fresh object, never shared. */
            optNew = new GIFOPT_clsEncodeOptions();

            /* Each field set by name; a new object's zero palette size is   */
            /* the value GIF_TryResolveTableSize refuses.                    */
            optNew.GIFOPT_iPaletteSize  = GIF_PALETTE_ENTRIES;
            optNew.GIFOPT_bDither       = false;
            optNew.GIFOPT_iLoopCount    = GIFOPT_LOOP_FROM_FRAMES;
            optNew.GIFOPT_iTransparency = GIF_TRANSPARENCY_AUTO;

            /* The new object, the caller's to use as it stands. */
            return(optNew);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryResolveTableSize:                                           */
        /*                                                                    */
        /* Turns the caller's requested palette size into the entry count the */
        /* color table will actually carry, which the format constrains to a  */
        /* power of two from 2 to 256.                                        */
        /*                                                                    */
        /* ROUNDING IS UPWARDS, WHICH IS THE ONLY SAFE DIRECTION.  Rounding   */
        /* down would refuse images the caller's own number permits.          */
        /* Rounding up costs three bytes per unused entry and refuses         */
        /* nothing, and it means the request is not a strict cap: the table   */
        /* holds the rounded count, so a request for 3 admits 4 colors.       */
        /*                                                                    */
        /* ZERO IS REFUSED RATHER THAN TREATED AS A DEFAULT.  The range is 2  */
        /* to 256 with no sentinel, so a default-constructed options object   */
        /* is a caller mistake worth saying out loud -- exactly as            */
        /* BMPOPT_iBitsPerPixel treats zero.  Passing null, or calling        */
        /* GIF_DefaultEncodeOptions, is how a caller asks for the defaults.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iRequested  : The caller's GIFOPT_iPaletteSize.                */
        /*     iEntriesOut : Receives the power-of-two entry count to write.  */
        /*     sReason     : Receives "" or why the request was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when the request names a writable table.    */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryResolveTableSize(int iRequested, out int iEntriesOut,
                                                   out string sReason)
        {
            int iEntries;

            /* Fail closed: no size until the last lines. */
            iEntriesOut = 0;
            sReason     = "";

            if (iRequested < GIF_PALETTE_MINIMUM || iRequested > GIF_PALETTE_ENTRIES)
            {   /* Outside the range, which includes the zero a   */
                /* default-constructed options object carries.    */
                sReason = "GIF encode: a palette size of " + iRequested.ToString() +
                          " is outside the permitted range " +
                          GIF_PALETTE_MINIMUM.ToString() + " to " +
                          GIF_PALETTE_ENTRIES.ToString() +
                          "; pass null options for the defaults";
                return(false);
            }

            /* The smallest table the format can name, doubled from there. */
            iEntries = GIF_PALETTE_MINIMUM;

            while (iEntries < iRequested)
            {   /* One doubling per iteration, at most seven, from 2 to 256. */
                iEntries = iEntries * 2;
            }

            /* The rounded-up size is the caller's. */
            iEntriesOut = iEntries;

            /* A legal table size the three-bit size field can express. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryClassifyAlpha:                                              */
        /*                                                                    */
        /* Decides whether an RGBA image carries transparency GIF can express */
        /* and refuses the kind it cannot.                                    */
        /*                                                                    */
        /* GIF HAS EXACTLY ONE BIT OF TRANSPARENCY: a pixel either names the  */
        /* transparent index and is not drawn at all, or it names a color     */
        /* and is fully opaque.  There is no partial alpha anywhere in the    */
        /* format.  So a source carrying an alpha of, say, 128 cannot be      */
        /* written without deciding on the caller's behalf whether that pixel */
        /* vanishes or becomes solid, and either answer changes the picture.  */
        /* THAT IS REFUSED, on the same line BMP draws when asked to drop an  */
        /* alpha channel and JPEG draws when handed one.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  Not modified.  Not        */
        /*                     tested: a null image throws                    */
        /*                     NullReferenceException, and its shape is not   */
        /*                     checked here.                                  */
        /*     bHasHolesOut  : Receives true when at least one pixel is fully */
        /*                     transparent.                                   */
        /*     sReason       : Receives "" or which pixel was refused.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when every pixel is fully opaque or fully */
        /*                     transparent.                                   */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryClassifyAlpha(IMG_clsBuffer imgIn, out bool bHasHolesOut,
                                                out string sReason)
        {
            int iPixels;
            int iAlpha;
            int i;

            /* No holes and no reason, until a pixel below says otherwise. */
            bHasHolesOut = false;
            sReason      = "";

            /* The whole image, and it stops at the first partial alpha. */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, reading only its alpha sample. */
                iAlpha = (int)imgIn.IMG_arrSamples8[(i * GIF_CHANNELS) + 3];

                if (iAlpha == 0)
                {   /* Fully transparent: this image needs an index reserved. */
                    bHasHolesOut = true;
                }
                else if (iAlpha != IMG_clsBuffer.IMG_OPAQUE_8)
                {   /* Partial alpha, which the format cannot carry.  The     */
                    /* pixel is named so the caller can find it rather than   */
                    /* having to search an image for the one bad sample.      */
                    sReason = "GIF encode: pixel (" +
                              (i % imgIn.IMG_iWidth).ToString() + ", " +
                              (i / imgIn.IMG_iWidth).ToString() + ") has alpha " +
                              iAlpha.ToString() +
                              ", and GIF carries only fully opaque or fully " +
                              "transparent pixels";
                    return(false);
                }
            }

            /* Every pixel is one GIF can represent exactly. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* GIF_TryResolveTransparency:                                         */
        /*                                                                     */
        /* Applies the GIFOPT_iTransparency tri-state to what the image        */
        /* actually contains, and says whether a table entry is reserved.      */
        /*                                                                     */
        /* THE ONE CASE WORTH READING TWICE IS "NONE" AGAINST AN IMAGE WITH    */
        /* HOLES, and it is a refusal rather than an override.  The caller     */
        /* has asked for something that cannot be done without inventing a     */
        /* color for pixels that have none; saying no is the only answer       */
        /* that does not silently change their picture.  AUTO exists so that   */
        /* a caller who has not thought about any of this never meets that     */
        /* refusal, because AUTO asks the image instead of the caller.         */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     iRequested   : The caller's GIFOPT_iTransparency.               */
        /*     bHasHoles    : Whether the source has fully transparent pixels, */
        /*                    as GIF_TryClassifyAlpha determined.              */
        /*     bReserveOut  : Receives true when index 0 is to be reserved as  */
        /*                    the transparent index.                           */
        /*     sReason      : Receives "" or why the request was refused.      */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool         : true when the request and the image agree.       */
        /*---------------------------------------------------------------------*/

        public static bool GIF_TryResolveTransparency(int iRequested, bool bHasHoles,
                                                      out bool bReserveOut,
                                                      out string sReason)
        {
            /* Nothing reserved and no reason, until a branch says otherwise. */
            bReserveOut = false;
            sReason     = "";

            if (iRequested == GIF_TRANSPARENCY_AUTO)
            {   /* Ask the image.  A source with holes needs an index; one   */
                /* without one gains nothing from spending an entry on it.   */
                bReserveOut = bHasHoles;

                /* The default, and the answer that is right without being   */
                /* asked for.                                                */
                return(true);
            }

            if (iRequested == GIF_TRANSPARENCY_NONE)
            {   /* The caller wants every entry to be a color. */
                if (bHasHoles)
                {   /* It cannot be done without turning transparent pixels   */
                    /* into an opaque color we would have to invent.          */
                    sReason = "GIF encode: transparency was disabled but the image has " +
                              "fully transparent pixels, which would have to become an " +
                              "opaque color; use GIF_TRANSPARENCY_AUTO";
                    return(false);
                }

                /* An opaque image, so nothing is lost by declaring nothing. */
                return(true);
            }

            if (iRequested == GIF_TRANSPARENCY_RESERVE)
            {   /* Always reserve, even for an image with no holes at all,   */
                /* at the cost of one table entry.                           */
                bReserveOut = true;

                /* Reserved on the caller's say-so rather than the image's. */
                return(true);
            }

            /* Not one of the three constants this file names. */
            sReason = "GIF encode: transparency mode " + iRequested.ToString() +
                      " is not one of GIF_TRANSPARENCY_AUTO, _NONE or _RESERVE";
            return(false);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryBuildExactPalette:                                          */
        /*                                                                    */
        /* Builds an exact palette and the per-pixel indices that name it,    */
        /* when the image's colors fit the table.  THE ALLOCATING FORM, kept  */
        /* for every existing caller: the index array (a byte a pixel) is     */
        /* made here -- its out-of-memory thrown to the caller, whose catch   */
        /* answers false -- and GIF_TryBuildExactPaletteInto, the one         */
        /* implementation, makes its own colors-seen map.                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn          : Source, 8-bit RGBA.  Not modified.  A null    */
        /*                      image throws NullReferenceException here,     */
        /*                      read for its size before the Into is called;  */
        /*                      another shape is refused by the Into.         */
        /*     iTableEntries  : How many entries the table will carry, 2 to   */
        /*                      256; outside that the Into refuses it, but a  */
        /*                      negative one throws first, making the table.  */
        /*     bReserve       : true when index 0 is the transparent index.   */
        /*     arrTableOut    : Receives the wire-form table.                 */
        /*     iColorCountOut : Receives how many distinct colors were used.  */
        /*     arrIndicesOut  : Receives one table index per pixel.           */
        /*     sReason        : Receives "" or why the image was refused.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool           : true when the image fits the table.           */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryBuildExactPalette(IMG_clsBuffer imgIn, int iTableEntries,
                                                    bool bReserve, out byte[] arrTableOut,
                                                    out int iColorCountOut,
                                                    out byte[] arrIndicesOut,
                                                    out string sReason)
        {
            byte[] arrIndices;
            byte[] arrTable;
            bool   bTooMany;

            /* Fail closed: no table or indices unless the Into fills them. */
            arrTableOut   = null;
            arrIndicesOut = null;

            /* One index per pixel, and the wire table at exactly its size;   */
            /* an out-of-memory goes to the caller.                           */
            arrIndices = new byte[imgIn.IMG_iWidth * imgIn.IMG_iHeight];
            arrTable   = new byte[iTableEntries * GIF_RGB_STRIDE];

            /* The one implementation, its own seen-map. */
            if (!GIF_TryBuildExactPaletteInto(imgIn, iTableEntries, bReserve, arrTable, arrIndices, null,
                                              out iColorCountOut, out bTooMany, out sReason))
            {   /* Too many colors, or a refusal; the reason stands. */
                return(false);
            }

            /* The table and the index array, the caller's now. */
            arrTableOut   = arrTable;
            arrIndicesOut = arrIndices;

            /* Every pixel names an entry holding its exact color. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* GIF_TryBuildExactPaletteInto:                                       */
        /*                                                                     */
        /* GIF_TryBuildExactPalette's work into the CALLER's wire table        */
        /* (entries x 3 bytes or more, cleared over the entries first, the     */
        /* bytes past them left alone) and index array (a byte a pixel or      */
        /* more), with the caller's colors-seen map, aiSeen --                 */
        /* GIF_EXACT_SEEN_INTS ints or more, or null to have one made -- an    */
        /* open-addressed map (Gif_MapFind) twice the colors it can hold, so   */
        /* never more than half full.                                          */
        /* A short table, index array or map is refused, with bTooMany false;  */
        /* bTooMany is true only when the colors do not fit.                   */
        /*                                                                     */
        /* Collects the distinct colors of an RGBA image into a color table    */
        /* and produces the per-pixel index array that names them.             */
        /*                                                                     */
        /* EXACT, NEVER QUANTISED.  Every drawn pixel gets an entry holding    */
        /* its own color (a fully transparent pixel's RGB is ignored, below),  */
        /* so the encoding is LOSSLESS and an image with more colors than the  */
        /* table can hold is REFUSED rather than reduced.  That is the same    */
        /* line BMP and PNG draw at their own palettised outputs, where the    */
        /* refusal is final; here it leads the encoders on to the GIF          */
        /* quantiser, where GIFOPT_iPaletteSize and GIFOPT_bDither control     */
        /* the reduction.                                                      */
        /*                                                                     */
        /* COLORS ARE NUMBERED IN THE ORDER THEY ARE FIRST ENCOUNTERED,        */
        /* scanning top-left to bottom-right, which is arbitrary but           */
        /* deterministic: the same image always produces the same file.        */
        /*                                                                     */
        /* A FULLY TRANSPARENT PIXEL'S COLOR IS IGNORED, and it must be.       */
        /* Such a pixel is never drawn, so its RGB carries no information --   */
        /* but a source can easily hold hundreds of DIFFERENT fully            */
        /* transparent RGB values (a PNG's fully transparent regions often     */
        /* do), and treating each as a distinct color would exhaust the        */
        /* table on pixels nobody will ever see.                               */
        /*                                                                     */
        /* ITS false IS "TOO MANY COLORS" (bTooMany), A PICTURE OR TABLE SIZE  */
        /* REFUSED, OR A MISSING OR SHORT BUFFER, AND AN OUT-OF-MEMORY IS NOT  */
        /* MADE ANOTHER: the encoders                                          */
        /* read bTooMany as the cue to quantise, so a caller passes buffers    */
        /* it has already sized.  The index array -- the one allocation        */
        /* sized by the image -- is made outside: GIF_TryEncode and            */
        /* GIF_TryEncodeFrames each make their own in a try whose catch        */
        /* answers false, and the cover's out-of-memory is thrown to its own   */
        /* caller.  The table and the map are small.                           */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn          : Source, 8-bit RGBA.  Not modified.  A null     */
        /*                      picture, any other shape or one that fails     */
        /*                      validation is refused.                         */
        /*     iTableEntries  : How many entries the table will carry, 2 to    */
        /*                      256; outside that it is refused.               */
        /*     bReserve       : true when index 0 is the transparent index     */
        /*                      and colors therefore start at 1.               */
        /*     arrTable       : Receives iTableEntries * 3 bytes, R, G and B   */
        /*                      per entry, ready to write.  Unused entries     */
        /*                      are left zero.                                 */
        /*     arrIndices     : Receives one table index per pixel.            */
        /*     aiSeen         : The colors-seen map, or null to have one made. */
        /*     iColorCountOut : Receives how many distinct colors were used.   */
        /*     bTooMany       : Receives true only when the image has more     */
        /*                      colors than the table holds.                   */
        /*     sReason        : Receives "" or why the image was refused.      */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool           : true when the image fits the table.            */
        /*---------------------------------------------------------------------*/

        public static bool GIF_TryBuildExactPaletteInto(IMG_clsBuffer imgIn, int iTableEntries,
                                                        bool bReserve, byte[] arrTable, byte[] arrIndices,
                                                        int[] aiSeen, out int iColorCountOut,
                                                        out bool bTooMany, out string sReason)
        {
            int iPixels;
            int iUsable;
            int iFirst;
            int iCount;
            int iKey;
            int iIndex;
            int iSrc;
            int i;

            /* Fail closed: no count, no overflow, until every pixel has an index. */
            iColorCountOut = 0;
            bTooMany       = false;
            sReason        = "";

            /* The picture and the table size checked first: a null picture,   */
            /* one that is not 8-bit RGBA                                      */
            /* or fails validation, and a size outside 2 to                    */
            /* GIF_PALETTE_ENTRIES are refused before any array is indexed.    */
            /* Without the size test a table past 256 entries would have its   */
            /* indices past 255 wrapped silently into the byte index array.    */
            if (imgIn == null ||
                imgIn.IMG_iChannels != IMG_clsBuffer.IMG_CHANNELS_RGBA ||
                imgIn.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8 ||
                iTableEntries < 2 ||
                iTableEntries > GIF_PALETTE_ENTRIES ||
                !IMG_clsBuffer.IMG_TryValidate(imgIn, out sReason))
            {   /* A picture or a table size this build cannot serve: refused. */
                sReason = "GIF: invalid native argument or buffer extent";
                return(false);
            }

            /* One index a pixel. */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;

            /* The three buffers checked before any is written. */
            if (arrTable == null || arrTable.Length < iTableEntries * GIF_RGB_STRIDE ||
                arrIndices == null || arrIndices.Length < iPixels ||
                (aiSeen != null && aiSeen.Length < GIF_EXACT_SEEN_INTS))
            {   /* No table or index array, or one of them or the map too   */
                /* short: refused, and not an overflow.                     */
                sReason = "GIF encode: the exact palette needs a " + (iTableEntries * GIF_RGB_STRIDE).ToString() +
                          "-byte table, an index array of " + iPixels.ToString() +
                          " bytes and a colors-seen map of " + GIF_EXACT_SEEN_INTS.ToString() + " ints or more";
                return(false);
            }

            if (aiSeen == null)
            {   /* No caller map: one is made, a small fixed size. */
                aiSeen = new int[GIF_EXACT_SEEN_INTS];
            }

            /* The table's entries zero until filled, as a new table's are;   */
            /* the colors seen so far, none yet.                              */
            Array.Clear(arrTable, 0, iTableEntries * GIF_RGB_STRIDE);
            Gif_MapClear(aiSeen, GIF_EXACT_SEEN_SLOTS);
            iCount = 0;

            if (bReserve)
            {   /* Entry 0 belongs to transparency, so real colors begin at   */
                /* 1 and one fewer of them will fit.                          */
                iFirst  = 1;
                iUsable = iTableEntries - 1;
            }
            else
            {   /* Every entry is a color. */
                iFirst  = 0;
                iUsable = iTableEntries;
            }

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, in reading order, four samples each. */
                iSrc = i * GIF_CHANNELS;

                if (bReserve && imgIn.IMG_arrSamples8[iSrc + 3] == 0)
                {   /* Fully transparent: it names the reserved index and its   */
                    /* color plays no part, which is what stops a hundred       */
                    /* invisible RGB values eating the table.                   */
                    arrIndices[i] = 0;
                    continue;
                }

                /* Pack the three channels into one int so the dictionary has   */
                /* a cheap key.  Alpha is deliberately absent: it is known to   */
                /* be fully opaque here, every other case having been either    */
                /* handled above or refused by GIF_TryClassifyAlpha.            */
                iKey = ((int)imgIn.IMG_arrSamples8[iSrc] << 16) |
                       ((int)imgIn.IMG_arrSamples8[iSrc + 1] << 8) |
                        (int)imgIn.IMG_arrSamples8[iSrc + 2];

                if (!Gif_MapFind(aiSeen, GIF_EXACT_SEEN_SLOTS, iKey, out iIndex))
                {   /* A color not seen before; give it the next slot. */
                    if (iCount >= iUsable)
                    {   /* Out of table entries.  This is NOT an error for a   */
                        /* caller of GIF_TryEncode -- it is the signal that    */
                        /* sends it to the quantiser instead, and the one      */
                        /* refusal that sets bTooMany.                         */
                        sReason = "GIF encode: the image has more than " +
                                  iUsable.ToString() +
                                  " distinct colors, which a palette of " +
                                  iTableEntries.ToString() +
                                  " entries cannot hold exactly; it needs " +
                                  "quantising";
                        bTooMany = true;
                        return(false);
                    }

                    /* Numbered by first appearance, remembered for later pixels. */
                    iIndex = iFirst + iCount;
                    Gif_MapInsert(aiSeen, GIF_EXACT_SEEN_SLOTS, iKey, iIndex);

                    /* The table is R, G, B on the wire already. */
                    arrTable[(iIndex * GIF_RGB_STRIDE)]     = imgIn.IMG_arrSamples8[iSrc];
                    arrTable[(iIndex * GIF_RGB_STRIDE) + 1] = imgIn.IMG_arrSamples8[iSrc + 1];
                    arrTable[(iIndex * GIF_RGB_STRIDE) + 2] = imgIn.IMG_arrSamples8[iSrc + 2];

                    /* One more slot taken. */
                    iCount = iCount + 1;
                }

                /* iIndex is the new slot, or the one the map found. */
                arrIndices[i] = (byte)iIndex;
            }

            /* The count, now that the walk has finished. */
            iColorCountOut = iCount;

            /* Every pixel now names an entry holding its exact color. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_EncodeInitLzw:                                                 */
        /*                                                                    */
        /* Prepares a GIFE_clsEncodeState to write one raster: the bit        */
        /* accumulator, the sub-block buffer and an empty dictionary.  A      */
        /* sub-block buffer or string table already in the state, long        */
        /* enough, is kept (a caller's reused storage); each missing or short */
        /* one is made here.                                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo      : Receives the initialised state.  Not tested: a  */
        /*                    null state throws NullReferenceException.       */
        /*     bwOut        : Where finished sub-blocks are written.  Held by */
        /*                    reference, never released here.  Not tested     */
        /*                    either.                                         */
        /*     iMinCodeSize : The LZW minimum code size for this raster --    */
        /*                    its range not checked here.                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void         : The state is the output.                        */
        /*--------------------------------------------------------------------*/

        public static void GIF_EncodeInitLzw(GIFE_clsEncodeState stateIo, BYTEW_clsWriter bwOut,
                                             int iMinCodeSize)
        {
            /* The writer held, the empty sub-block and bit buffers, and the     */
            /* two reserved codes just above the alphabet.  The clear and end    */
            /* codes are fixed for the raster; the reset below sets everything   */
            /* that is not.                                                      */
            stateIo.GIFE_bwOut        = bwOut;
            stateIo.GIFE_iPendingLen  = 0;
            stateIo.GIFE_iBits        = 0;
            stateIo.GIFE_iValidBits   = 0;
            stateIo.GIFE_iMinCodeSize = iMinCodeSize;
            stateIo.GIFE_iClear       = 1 << iMinCodeSize;
            stateIo.GIFE_iEnd         = stateIo.GIFE_iClear + 1;

            if (stateIo.GIFE_arrPending == null || stateIo.GIFE_arrPending.Length < GIF_SUB_BLOCK_MAX)
            {   /* No caller buffer (or a short one): the sub-block buffer   */
                /* is made here, GIF_SUB_BLOCK_MAX bytes.  A caller's is     */
                /* kept; only its first GIFE_iPendingLen bytes are live.     */
                stateIo.GIFE_arrPending = new byte[GIF_SUB_BLOCK_MAX];
            }

            if (stateIo.GIFE_aiStrings == null || stateIo.GIFE_aiStrings.Length < GIF_DICTIONARY_INTS)
            {   /* No caller table (or a short one): the string table is   */
                /* made here, a fixed GIF_DICTIONARY_INTS ints.            */
                stateIo.GIFE_aiStrings = new int[GIF_DICTIONARY_INTS];
            }

            /* Width and dictionary start where a clear code would put them;   */
            /* the reset clears the table, so a reused one starts empty.       */
            GIF_ResetLzwDictionary(stateIo);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_ResetLzwDictionary:                                            */
        /*                                                                    */
        /* Returns the dictionary and the code width to their post-clear      */
        /* state, which is exactly what the decoder does when it reads a      */
        /* clear code.                                                        */
        /*                                                                    */
        /* THE FIRST LEARNABLE SLOT IS clear + 2 BECAUSE THE TWO CODES ABOVE  */
        /* THE ALPHABET ARE RESERVED -- the clear code itself and the end-of- */
        /* information code.  GIF_TryDecodeLzwRaster seeds its own avail to   */
        /* the same value for the same reason, and the two must agree or      */
        /* every code after the first learned string is off by one.           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : The encoder state to reset.  Its clear and end       */
        /*               codes and its minimum code size are left alone.      */
        /*               Its string table must hold the dictionary            */
        /*               (GIF_EncodeInitLzw sees to that).  Neither that nor  */
        /*               a null state is tested here; the first               */
        /*               GIF_DICTIONARY_SLOTS of a longer table are used.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : The state is the output.                             */
        /*--------------------------------------------------------------------*/

        public static void GIF_ResetLzwDictionary(GIFE_clsEncodeState stateIo)
        {
            /* The starting width, and the first learnable slot. */
            stateIo.GIFE_iCodeSize = stateIo.GIFE_iMinCodeSize + 1;
            stateIo.GIFE_iCodeMask = (1 << stateIo.GIFE_iCodeSize) - 1;
            stateIo.GIFE_iNext     = stateIo.GIFE_iClear + 2;

            /* Every learned string forgotten; the single characters are   */
            /* never in here, being named by their own value.              */
            Gif_MapClear(stateIo.GIFE_aiStrings, GIF_DICTIONARY_SLOTS);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_MapClear:                                                      */
        /*                                                                    */
        /* Empties an open-addressed map held in an int array: the first      */
        /* iSlots ints are the keys, stored as key + 1 so 0 means empty, and  */
        /* the next iSlots ints the values, which an empty key makes          */
        /* irrelevant -- so only the keys are cleared.                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     aiMap  : The map, 2 x iSlots ints or more.                     */
        /*     iSlots : Its slot count.                                       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void   : The map is the output.                                */
        /*--------------------------------------------------------------------*/

        private static void Gif_MapClear(int[] aiMap, int iSlots)
        {
            /* Every key slot empty. */
            Array.Clear(aiMap, 0, iSlots);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_MapFind:                                                       */
        /*                                                                    */
        /* Looks a nonnegative key up in an open-addressed map (Gif_MapClear  */
        /* says the layout): its home slot by a fold-and-multiply hash, then  */
        /* forward, wrapping, until the key or an empty slot.  The map is     */
        /* never more than half full where it is used, so a probe always      */
        /* ends; the walk is bounded by the slot count all the same.  Where a */
        /* value sits never decides what it is, so any map gives the same     */
        /* answers -- the property that keeps the encoders' output unchanged. */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     aiMap  : The map, 2 x iSlots ints or more.                     */
        /*     iSlots : Its slot count, more than zero.                       */
        /*     iKey   : The key, nonnegative.                                 */
        /*     iValue : Receives the key's value; 0 when absent.              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool   : true when the key is in the map.                      */
        /*--------------------------------------------------------------------*/

        private static bool Gif_MapFind(int[] aiMap, int iSlots, int iKey, out int iValue)
        {
            int iAt;
            int i;

            /* Absent unless found. */
            iValue = 0;

            /* The probe starts at the key's home slot. */
            iAt = Gif_MapHome(iKey, iSlots);

            for (i = 0; i < iSlots; i++)
            {   /* One candidate slot per iteration. */
                if (aiMap[iAt] == 0)
                {   /* An empty slot ends the probe: the key is absent. */
                    return(false);
                }

                if (aiMap[iAt] == iKey + 1)
                {   /* The key: its value beside it. */
                    iValue = aiMap[iSlots + iAt];
                    return(true);
                }

                /* The next slot, wrapping. */
                iAt = iAt + 1;
                if (iAt == iSlots)
                {   /* Past the end: back to the first. */
                    iAt = 0;
                }
            }

            /* Every slot full and none the key: absent. */
            return(false);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_MapInsert:                                                     */
        /*                                                                    */
        /* Stores a key and its value in an open-addressed map, at the key's  */
        /* home slot or the first empty (or same-key) slot after it.  The     */
        /* callers keep the map under half full, so a free slot exists.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     aiMap  : The map, 2 x iSlots ints or more, with room for this  */
        /*              key.                                                  */
        /*     iSlots : Its slot count, more than zero.                       */
        /*     iKey   : The key, nonnegative.                                 */
        /*     iValue : Its value.                                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void   : The map is the output.                                */
        /*--------------------------------------------------------------------*/

        private static void Gif_MapInsert(int[] aiMap, int iSlots, int iKey, int iValue)
        {
            int iAt;

            /* The probe starts at the key's home slot, as Gif_MapFind's does. */
            iAt = Gif_MapHome(iKey, iSlots);

            while (aiMap[iAt] != 0 && aiMap[iAt] != iKey + 1)
            {   /* Occupied by another key: the next slot, wrapping. */
                iAt = iAt + 1;
                if (iAt == iSlots)
                {   /* Past the end: back to the first. */
                    iAt = 0;
                }
            }

            /* The key (plus one) and its value. */
            aiMap[iAt]          = iKey + 1;
            aiMap[iSlots + iAt] = iValue;
        }

        /*--------------------------------------------------------------------*/
        /* Gif_MapHome:                                                       */
        /*                                                                    */
        /* A key's home slot: a fold-and-multiply mix (the golden-ratio       */
        /* multiplier, GIF_HASH_MULTIPLIER), in unsigned 32-bit arithmetic,   */
        /* reduced to the slot count.                                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iKey   : The key, nonnegative.                                 */
        /*     iSlots : The map's slot count.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int    : The home slot, 0 to iSlots - 1.                       */
        /*--------------------------------------------------------------------*/

        private static int Gif_MapHome(int iKey, int iSlots)
        {
            uint uHash;

            /* Fold the high half down, multiply, fold again. */
            uHash = (uint)iKey;
            uHash = uHash ^ (uHash >> 16);
            uHash = unchecked(uHash * GIF_HASH_MULTIPLIER);
            uHash = uHash ^ (uHash >> 16);

            /* Reduced to a slot. */
            return((int)(uHash % (uint)iSlots));
        }

        /*--------------------------------------------------------------------*/
        /* GIF_StringsFromDictionary:                                         */
        /*                                                                    */
        /* Fills an LZW string table in the int-array form the encoder uses   */
        /* (GIFE_clsEncodeState.GIFE_aiStrings) from the same table in the    */
        /* earlier Dictionary form (GIFE_dictStrings), so code that built or  */
        /* kept the Dictionary can hand it to the table-based writer.  The    */
        /* table is emptied first, so it then holds exactly the Dictionary's  */
        /* entries.  Nothing is allocated: both are the caller's.             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     dictIn    : The strings, (prefix code << 8) | next character   */
        /*                 -> the code naming that string.                    */
        /*     aiStrings : The table filled, GIF_DICTIONARY_INTS ints or more */
        /*                 (only that many are used).                         */
        /*     sReason   : Why the conversion was refused; empty on success.  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when the table holds the Dictionary's         */
        /*                 entries; false (table unchanged) when an argument  */
        /*                 is missing or short, a key is negative, or there   */
        /*                 are more entries than a GIF dictionary can hold.   */
        /*--------------------------------------------------------------------*/

        public static bool GIF_StringsFromDictionary(Dictionary<int, int> dictIn, int[] aiStrings, out string sReason)
        {
            /* Nothing refused yet. */
            sReason = "";

            if (dictIn == null || aiStrings == null)
            {   /* Nothing to convert from, or nowhere to put it. */
                sReason = "GIF: both the dictionary and the string table must be given";
                return(false);
            }

            if (aiStrings.Length < GIF_DICTIONARY_INTS)
            {   /* Too short for the table's keys and values. */
                sReason = "GIF: the string table needs " + GIF_DICTIONARY_INTS.ToString() + " ints";
                return(false);
            }

            /* The map is kept at most half full so every probe ends at an   */
            /* empty slot (Gif_MapFind); a real LZW dictionary never comes   */
            /* near that, as twelve-bit codes name at most 4 096 strings.    */
            if (dictIn.Count > GIF_DICTIONARY_SLOTS / 2)
            {   /* More strings than any GIF dictionary holds. */
                sReason = "GIF: " + dictIn.Count.ToString() + " strings are more than a GIF dictionary holds";
                return(false);
            }

            /* Every key checked BEFORE the table is touched, so a refusal      */
            /* leaves the caller's table as it was.  A negative key cannot be   */
            /* stored: the map keeps key + 1 and reads 0 as an empty slot.      */
            foreach (KeyValuePair<int, int> kvp in dictIn)
            {   /* One entry per iteration. */
                if (kvp.Key < 0)
                {   /* A key the map cannot hold. */
                    sReason = "GIF: a string key is negative (" + kvp.Key.ToString() + ")";
                    return(false);
                }
            }

            /* The table emptied, then every entry stored at its home slot or   */
            /* the first free one after it.                                     */
            Gif_MapClear(aiStrings, GIF_DICTIONARY_SLOTS);
            foreach (KeyValuePair<int, int> kvp in dictIn)
            {   /* One entry per iteration. */
                Gif_MapInsert(aiStrings, GIF_DICTIONARY_SLOTS, kvp.Key, kvp.Value);
            }

            /* The table holds exactly the Dictionary's entries. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_DictionaryFromStrings:                                         */
        /*                                                                    */
        /* The reverse of GIF_StringsFromDictionary: fills the caller's       */
        /* Dictionary with the entries of an int-array LZW string table, so   */
        /* code that reads the earlier GIFE_dictStrings form can read the     */
        /* table the encoder actually keeps.  The Dictionary is emptied       */
        /* first.  Nothing is allocated by this function; the Dictionary may  */
        /* grow its own storage as entries are added, as any Dictionary does. */
        /* C# only, as its reverse is.                                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     aiStrings : The table, GIF_DICTIONARY_INTS ints or more.       */
        /*     dictOut   : Receives every string in the table, key -> code.   */
        /*     sReason   : Why the conversion was refused; empty on success.  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when the Dictionary holds the table's         */
        /*                 entries; false (Dictionary unchanged) when an      */
        /*                 argument is missing or the table short.            */
        /*--------------------------------------------------------------------*/

        public static bool GIF_DictionaryFromStrings(int[] aiStrings, Dictionary<int, int> dictOut, out string sReason)
        {
            int i;

            /* Nothing refused yet. */
            sReason = "";

            if (aiStrings == null || dictOut == null)
            {   /* Nothing to convert from, or nowhere to put it. */
                sReason = "GIF: both the string table and the dictionary must be given";
                return(false);
            }

            if (aiStrings.Length < GIF_DICTIONARY_INTS)
            {   /* Too short to be a whole table. */
                sReason = "GIF: the string table needs " + GIF_DICTIONARY_INTS.ToString() + " ints";
                return(false);
            }

            /* The Dictionary emptied, then every occupied slot copied out:   */
            /* the first GIF_DICTIONARY_SLOTS ints are the keys stored plus   */
            /* one (0 empty), the next as many the codes beside them.         */
            dictOut.Clear();
            for (i = 0; i < GIF_DICTIONARY_SLOTS; i++)
            {   /* One slot per iteration. */
                if (aiStrings[i] != 0)
                {   /* An occupied slot: its key, less the stored one, and its code. */
                    dictOut[aiStrings[i] - 1] = aiStrings[GIF_DICTIONARY_SLOTS + i];
                }
            }

            /* The Dictionary holds exactly the table's entries. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_FlushLzwSubBlock:                                              */
        /*                                                                    */
        /* Writes whatever bytes are pending as one length-prefixed           */
        /* sub-block, and empties the buffer.  Writes nothing at all when     */
        /* nothing is pending, which matters: a zero-length sub-block is the  */
        /* chain TERMINATOR, so emitting one here would end the raster early. */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : Encoder state whose pending buffer is written out.   */
        /*               Not tested: a null state throws                      */
        /*               NullReferenceException.                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : Bytes go to the state's BYTEW_clsWriter, which       */
        /*               throws on a refused write.                           */
        /*--------------------------------------------------------------------*/

        public static void GIF_FlushLzwSubBlock(GIFE_clsEncodeState stateIo)
        {
            if (stateIo.GIFE_iPendingLen < 1)
            {   /* Nothing buffered.  Returning early is not an optimisation   */
                /* here -- writing a zero length would terminate the chain.    */
                return;
            }

            /* One sub-block: its length, then its bytes. */
            stateIo.GIFE_bwOut.BYTEW_WriteU8(stateIo.GIFE_iPendingLen);
            stateIo.GIFE_bwOut.BYTEW_WriteBytes(stateIo.GIFE_arrPending, 0,
                                                stateIo.GIFE_iPendingLen);

            /* The buffer is empty again. */
            stateIo.GIFE_iPendingLen = 0;
        }

        /*--------------------------------------------------------------------*/
        /* GIF_PushLzwByte:                                                   */
        /*                                                                    */
        /* Adds one finished byte to the pending sub-block, flushing it when  */
        /* it reaches the 255 bytes a length prefix can describe.             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : Encoder state holding the pending buffer.  Not       */
        /*               tested: a null state throws, and its fill is not     */
        /*               checked here.                                        */
        /*     iByte   : The byte to append; only its low eight bits are      */
        /*               used.                                                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : The state and its BYTEW_clsWriter are the output.    */
        /*--------------------------------------------------------------------*/

        public static void GIF_PushLzwByte(GIFE_clsEncodeState stateIo, int iByte)
        {
            /* The byte appended.  The flush below keeps this index under the   */
            /* array's length.                                                  */
            stateIo.GIFE_arrPending[stateIo.GIFE_iPendingLen] = (byte)(iByte & 0xFF);
            stateIo.GIFE_iPendingLen = stateIo.GIFE_iPendingLen + 1;

            if (stateIo.GIFE_iPendingLen >= GIF_SUB_BLOCK_MAX)
            {   /* Full: a length prefix cannot describe more than this. */
                GIF_FlushLzwSubBlock(stateIo);
            }
        }

        /*---------------------------------------------------------------------*/
        /* GIF_EmitLzwCode:                                                    */
        /*                                                                     */
        /* Writes one LZW code at the current width into the bit stream.       */
        /*                                                                     */
        /* LEAST SIGNIFICANT BIT FIRST, which is the mirror of what            */
        /* GIF_TryDecodeLzwRaster does when it reads: the code goes ABOVE the  */
        /* bits already buffered and whole bytes come off the BOTTOM.  Filling */
        /* the accumulator the other way round produces a stream that is a     */
        /* plausible GIF and decodes to noise -- or names a code no entry      */
        /* defines and is refused -- which is the failure this pairing exists  */
        /* to avoid.                                                           */
        /*                                                                     */
        /* THE ACCUMULATOR CANNOT OVERFLOW an int: it holds under eight live   */
        /* bits between codes, and the widest code is twelve, so nineteen      */
        /* bits is the most that is ever in flight.                            */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     stateIo : Encoder state carrying the accumulator and width.     */
        /*               Not tested: a null state throws, and its width and    */
        /*               accumulator are not checked here.                     */
        /*     iCode   : The code to write, which must fit the current width.  */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void    : Bytes reach the BYTEW_clsWriter through the pending   */
        /*               sub-block.                                            */
        /*---------------------------------------------------------------------*/

        public static void GIF_EmitLzwCode(GIFE_clsEncodeState stateIo, int iCode)
        {
            /* The code goes above the bits already waiting. */
            stateIo.GIFE_iBits = stateIo.GIFE_iBits |
                                 (iCode << stateIo.GIFE_iValidBits);
            stateIo.GIFE_iValidBits = stateIo.GIFE_iValidBits + stateIo.GIFE_iCodeSize;

            while (stateIo.GIFE_iValidBits >= 8)
            {   /* A whole byte is ready at the bottom of the accumulator. */
                GIF_PushLzwByte(stateIo, stateIo.GIFE_iBits & 0xFF);

                /* Those eight bits are gone from the accumulator. */
                stateIo.GIFE_iBits      = stateIo.GIFE_iBits >> 8;
                stateIo.GIFE_iValidBits = stateIo.GIFE_iValidBits - 8;
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_FinishLzwRaster:                                               */
        /*                                                                    */
        /* Closes a raster: pads the last partial byte, writes the final      */
        /* sub-block and terminates the chain.                                */
        /*                                                                    */
        /* THE PADDING BITS ARE ZERO AND ARE NEVER READ.  The end-of-         */
        /* information code has already been emitted, at the width the        */
        /* decoder reads it at, so a decoder stops before it reaches them --  */
        /* but the byte still has to be written, because a sub-block carries  */
        /* whole bytes and the bits below the pad are real.                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     stateIo : Encoder state to close out.  Not tested: a null      */
        /*               state throws NullReferenceException.                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : Bytes go to the state's BYTEW_clsWriter.             */
        /*--------------------------------------------------------------------*/

        public static void GIF_FinishLzwRaster(GIFE_clsEncodeState stateIo)
        {
            if (stateIo.GIFE_iValidBits > 0)
            {   /* A partial byte: write it, zero-padded at the top. */
                GIF_PushLzwByte(stateIo, stateIo.GIFE_iBits & 0xFF);

                /* Nothing is left in the accumulator. */
                stateIo.GIFE_iBits      = 0;
                stateIo.GIFE_iValidBits = 0;
            }

            /* Whatever the last sub-block holds. */
            GIF_FlushLzwSubBlock(stateIo);

            /* Then the zero-length sub-block that ends the chain. */
            stateIo.GIFE_bwOut.BYTEW_WriteU8(GIF_BLOCK_TERMINATOR);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryEncodeLzwRaster:                                            */
        /*                                                                    */
        /* Writes a whole LZW raster -- the minimum-code-size byte, the coded */
        /* indices in sub-blocks, the terminator.  THE ALLOCATING FORM, kept  */
        /* for every existing caller: every index of arrIndices is coded and  */
        /* GIF_TryEncodeLzwRasterInto, the one implementation, makes its own  */
        /* sub-block buffer and string table (GIF_SUB_BLOCK_MAX bytes and     */
        /* GIF_DICTIONARY_INTS ints, small fixed sizes, made per call).       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut        : Destination.  Advanced past the whole raster.   */
        /*                    A null writer, or a null arrIndices, throws     */
        /*                    ArgumentNullException.                          */
        /*     arrIndices   : One palette index per pixel, its whole length   */
        /*                    coded.                                          */
        /*     iMinCodeSize : The LZW minimum code size, 2 to 8 here.         */
        /*     sReason      : Receives "" or why the raster was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when the raster was written.               */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryEncodeLzwRaster(BYTEW_clsWriter bwOut, byte[] arrIndices,
                                                  int iMinCodeSize, out string sReason)
        {
            if (arrIndices == null)
            {   /* No index array: a caller bug, so it throws. */
                throw new ArgumentNullException("arrIndices");
            }

            /* The one implementation: the whole array, its own sub-block   */
            /* buffer and table.                                            */
            return(GIF_TryEncodeLzwRasterInto(bwOut, arrIndices, arrIndices.Length, iMinCodeSize, null, null,
                                              out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryEncodeLzwRasterInto:                                        */
        /*                                                                    */
        /* GIF_TryEncodeLzwRaster's work over the first iCount indices of     */
        /* arrIndices (a longer reused array's tail is never read), with the  */
        /* CALLER's pending sub-block buffer, arrPending -- GIF_SUB_BLOCK_MAX */
        /* bytes or more -- and string table, aiStrings --                    */
        /* GIF_DICTIONARY_INTS ints or more -- each null to have it made, so  */
        /* a hot path allocates nothing here past the                         */
        /* small state record.  The table is an open-addressed map            */
        /* (Gif_MapFind), keys being (prefix code << 8) | next index; LZW's   */
        /* output depends only on which code names which string, never on     */
        /* where the map keeps it.                                            */
        /*                                                                    */
        /* Writes a whole raster: the minimum code size byte, the LZW code    */
        /* stream packed into sub-blocks, and the chain terminator.           */
        /*                                                                    */
        /* PUBLIC so a caller can feed it index arrays built by hand and read */
        /* the bytes that come out back through GIF_TryDecodeLzwRaster.       */
        /*                                                                    */
        /* THIS IS THE DECODER RUN BACKWARDS AND THE TWO MUST AGREE ON THREE  */
        /* THINGS OR THE STREAM DESYNCHRONISES -- producing a wrong picture   */
        /* or invalid codes that a decoder can refuse.  They are worth        */
        /* naming, because each is an off-by-one waiting to happen:           */
        /*                                                                    */
        /*   1. THE FIRST LEARNABLE SLOT IS clear + 2, the two codes above    */
        /*      the alphabet being reserved.  GIF_ResetLzwDictionary and the  */
        /*      decoder's avail agree on this.                                */
        /*                                                                    */
        /*   2. DURING ORDINARY LEARNING THE ENCODER'S DICTIONARY RUNS ONE    */
        /*      ENTRY AHEAD of the decoder's, and that is correct rather than */
        /*      a discrepancy to fix.  The encoder learns a string at the     */
        /*      moment it emits the code for that string's prefix; the        */
        /*      decoder cannot learn it until the NEXT code arrives, because  */
        /*      only then does it know the character that extends it.  The    */
        /*      gap is what makes the self-referential case exist at all --   */
        /*      the decoder's "iCode == iEntry" branch is the encoder         */
        /*      referring to a string one step before the decoder would       */
        /*      otherwise have it.                                            */
        /*                                                                    */
        /*   3. DURING THAT LEARNING THE CODE WIDTH GROWS AT THE SAME EMITTED */
        /*      CODE ON BOTH SIDES, and because of point 2 the two tests LOOK */
        /*      different.  The decoder grows once the entry it just defined  */
        /*      is the last the current width can name.  The encoder is one   */
        /*      ahead, so it grows when the entry it just ASSIGNED is one     */
        /*      PAST that -- the comparison against GIFE_iCodeMask + 1 below. */
        /*      Writing the decoder's test here instead would widen every     */
        /*      code one step early and the picture would dissolve partway    */
        /*      down.                                                         */
        /*                                                                    */
        /* WHEN THE DICTIONARY FILLS, A CLEAR CODE RESETS IT rather than the  */
        /* encoder simply stopping learning.  GIF89a allows both; clearing is */
        /* chosen because it goes on learning past 4096 strings, and because  */
        /* every decoder must read a clear code wherever it comes (Appendix   */
        /* F), where the deferred form is one the GIF89a cover sheet itself   */
        /* warns many decoders mishandle -- stb among them, which learns on   */
        /* and refuses past 8192 codes.                                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut        : Destination.  Advanced past the whole raster.   */
        /*                    A null writer throws ArgumentNullException, as  */
        /*                    does a null arrIndices; a fixed writer that     */
        /*                    fills throws InvalidOperationException out of   */
        /*                    this call.                                      */
        /*     arrIndices   : One palette index per pixel, in reading order,  */
        /*                    each below 2^iMinCodeSize.  Tested: an index at */
        /*                    the clear code or above would be written as a   */
        /*                    code and read back as control, so such a raster */
        /*                    is refused, naming its first pixel past the     */
        /*                    alphabet, before any byte is written.           */
        /*     iCount       : How many indices to code, from index 0; 1 to    */
        /*                    arrIndices' length.                             */
        /*     iMinCodeSize : The LZW minimum code size, 2 to 8 here.         */
        /*     arrPending   : The sub-block buffer, or null to have one made. */
        /*     aiStrings    : The string table, or null to have one made.     */
        /*     sReason      : Receives "" or why the raster was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when the raster was written.               */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryEncodeLzwRasterInto(BYTEW_clsWriter bwOut, byte[] arrIndices, int iCount,
                                                      int iMinCodeSize, byte[] arrPending, int[] aiStrings,
                                                      out string sReason)
        {
            /* The one implementation, the indices from the array's start. */
            return(Gif_TryEncodeLzwRasterAt(bwOut, arrIndices, 0, iCount, iMinCodeSize, arrPending, aiStrings,
                                            out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* Gif_TryEncodeLzwRasterAt:                                          */
        /*                                                                    */
        /* GIF_TryEncodeLzwRasterInto's work over iCount indices starting at  */
        /* iStart in arrIndices, so one frame inside a buffer of every        */
        /* frame's indices (frame i at i x the canvas's pixels) is coded      */
        /* where it lies, with no copy.  GIF_TryEncodeLzwRasterInto's header  */
        /* says what it writes and refuses.                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut        : Destination.  Advanced past the whole raster.   */
        /*     arrIndices   : Holds the indices to code.                      */
        /*     iStart       : Where in arrIndices the first one is.           */
        /*     iCount       : How many to code from there; 1 or more.         */
        /*     iMinCodeSize : The LZW minimum code size, 2 to 8 here.         */
        /*     arrPending   : The sub-block buffer, or null to have one made. */
        /*     aiStrings    : The string table, or null to have one made.     */
        /*     sReason      : Receives "" or why the raster was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when the raster was written.               */
        /*--------------------------------------------------------------------*/

        private static bool Gif_TryEncodeLzwRasterAt(BYTEW_clsWriter bwOut, byte[] arrIndices, int iStart,
                                                     int iCount, int iMinCodeSize, byte[] arrPending,
                                                     int[] aiStrings, out string sReason)
        {
            GIFE_clsEncodeState state;
            int                 iPrefix;
            int                 iSuffix;
            int                 iKey;
            int                 iFound;
            int                 iAlphabet;
            int                 i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (bwOut == null)
            {   /* A null writer is a CALLER bug, not malformed image data. */
                throw new ArgumentNullException("bwOut");
            }

            if (arrIndices == null)
            {   /* Likewise -- the caller owns the index array. */
                throw new ArgumentNullException("arrIndices");
            }

            if (iCount < 1)
            {   /* A frame with no pixels has no raster, and the loop below   */
                /* would read arrIndices[0].                                  */
                sReason = "GIF encode: a raster must carry at least one pixel";
                return(false);
            }

            if (iStart < 0 || (long)iStart + (long)iCount > (long)arrIndices.Length ||
                (aiStrings != null && aiStrings.Length < GIF_DICTIONARY_INTS))
            {   /* More indices than the array holds, or a short table:   */
                /* refused before the code size and the alphabet.         */
                sReason = "GIF encode: the raster's " + iCount.ToString() + " indices need an array that " +
                          "long and a string table of " + GIF_DICTIONARY_INTS.ToString() + " ints or more";
                return(false);
            }

            if (arrPending != null && arrPending.Length < GIF_SUB_BLOCK_MAX)
            {   /* A given sub-block buffer too short for one sub-block. */
                sReason = "GIF encode: the raster's sub-block buffer needs " + GIF_SUB_BLOCK_MAX.ToString() +
                          " bytes or more";
                return(false);
            }

            if (iMinCodeSize < GIF_ENCODE_MIN_WIDTH || iMinCodeSize > GIF_ENCODE_MAX_WIDTH)
            {   /* Two is the format's floor even for a two-color table, and   */
                /* eight is all a 256-entry table can need.                    */
                sReason = "GIF encode: an LZW minimum code size of " +
                          iMinCodeSize.ToString() + " is outside the range " +
                          GIF_ENCODE_MIN_WIDTH.ToString() + " to " +
                          GIF_ENCODE_MAX_WIDTH.ToString();
                return(false);
            }

            /* THE ALPHABET: every index must be one of the 2^iMinCodeSize    */
            /* single-character codes.  The clear code and the end code sit   */
            /* just above them, so an index there or higher would be read     */
            /* back as a clear, an end or a dictionary entry -- a legal       */
            /* stream of another picture -- and the raster is refused here,   */
            /* before the caller's writer holds a byte of it.                 */
            iAlphabet = 1 << iMinCodeSize;

            if (iAlphabet <= byte.MaxValue)
            {   /* Below eight bits some byte values lie outside the alphabet,   */
                /* so every index is looked at; at eight every byte is a code    */
                /* and the pass is not made.                                     */
                for (i = 0; i < iCount; i++)
                {   /* One pixel's index per iteration. */
                    if (arrIndices[iStart + i] >= iAlphabet)
                    {   /* Outside the alphabet: refused, naming the pixel. */
                        sReason = "GIF encode: pixel " + i.ToString() + "'s index " +
                                  arrIndices[iStart + i].ToString() + " is outside the " +
                                  iAlphabet.ToString() + "-code alphabet of LZW minimum code size " +
                                  iMinCodeSize.ToString();
                        return(false);
                    }
                }
            }

            try
            {   /* THE CALLER'S WRITER GROWS WITH THE RASTER, so any write   */
                /* below -- each sub-block the codes fill, and the bytes     */
                /* around them -- can be the one that needs more room: no    */
                /* memory for it is answered false, as the Try promises.     */
                /* The sub-block buffer and the string table are the         */
                /* caller's, or made by the init when null.                  */

                /* A fresh state for this one raster, given the caller's       */
                /* buffers; the init clears whichever table it ends up with.   */
                state = new GIFE_clsEncodeState();
                state.GIFE_arrPending = arrPending;
                state.GIFE_aiStrings  = aiStrings;

                GIF_EncodeInitLzw(state, bwOut, iMinCodeSize);

                /* The minimum code size is a plain byte ahead of the sub-block   */
                /* chain, not part of it, and it is written here so that a        */
                /* caller gets a complete raster from one call.                   */
                bwOut.BYTEW_WriteU8(iMinCodeSize);

                /* EVERY RASTER OPENS WITH A CLEAR CODE.  This library's        */
                /* decoder refuses a stream that carries data before one, and   */
                /* GIF89a recommends a starting clear, so the writer always     */
                /* supplies it.                                                 */
                GIF_EmitLzwCode(state, state.GIFE_iClear);

                /* The current string starts as the first pixel's single   */
                /* character, whose code is its own value.                 */
                iPrefix = (int)arrIndices[iStart];

                for (i = 1; i < iCount; i++)
                {   /* One pixel per iteration, extending the current string   */
                    /* for as long as the dictionary already knows the         */
                    /* result.  The key is the current string's code and the   */
                    /* next character.                                         */
                    iSuffix = (int)arrIndices[iStart + i];
                    iKey    = (iPrefix << 8) | iSuffix;

                    if (Gif_MapFind(state.GIFE_aiStrings, GIF_DICTIONARY_SLOTS, iKey, out iFound))
                    {   /* The longer string is already known: say nothing yet   */
                        /* and keep growing it, which is the whole of LZW's      */
                        /* compression.                                          */
                        iPrefix = iFound;
                        continue;
                    }

                    /* The string ends here.  Emit the code for what we had,   */
                    /* then learn the one-character-longer string for next     */
                    /* time.                                                   */
                    GIF_EmitLzwCode(state, iPrefix);

                    if (state.GIFE_iNext > GIF_LZW_CODE_LIMIT)
                    {   /* The dictionary is full at twelve bits.  Tell the   */
                        /* decoder to forget everything and start again,      */
                        /* which is the only way to keep learning.            */
                        GIF_EmitLzwCode(state, state.GIFE_iClear);
                        GIF_ResetLzwDictionary(state);
                    }
                    else
                    {   /* Room for one more string. */
                        Gif_MapInsert(state.GIFE_aiStrings, GIF_DICTIONARY_SLOTS, iKey, state.GIFE_iNext);

                        /* POINT 3 OF THE HEADER: one PAST the mask, not the   */
                        /* mask itself, because this dictionary runs one       */
                        /* entry ahead of the decoder's.  The width cannot     */
                        /* pass twelve from here -- at twelve the mask is      */
                        /* 4095, so this would need an entry numbered 4096,    */
                        /* and the branch above has already cleared the        */
                        /* dictionary by then.                                 */
                        if (state.GIFE_iNext == (state.GIFE_iCodeMask + 1))
                        {   /* One more bit per code from here on. */
                            state.GIFE_iCodeSize = state.GIFE_iCodeSize + 1;
                            state.GIFE_iCodeMask = (1 << state.GIFE_iCodeSize) - 1;
                        }

                        /* The slot just used is spoken for. */
                        state.GIFE_iNext = state.GIFE_iNext + 1;
                    }

                    /* The next string starts with the character that ended this one. */
                    iPrefix = iSuffix;
                }

                /* The last string never met a character that ended it, so it is   */
                /* still unemitted.  Dropping this loses the tail of the image.    */
                GIF_EmitLzwCode(state, iPrefix);

                /* THE DECODER's LAST ENTRY.  A decoder adds an entry for that   */
                /* last code too -- one behind this dictionary, so its next      */
                /* code is now GIFE_iNext -- and widens when that reaches one    */
                /* past the mask, before it reads another code.  The end code    */
                /* is therefore written at the width the decoder will read it    */
                /* at; left at the old one, a strict decoder misreads the end    */
                /* of the raster.  Twelve bits is the ceiling on both sides.     */
                if (state.GIFE_iNext == (state.GIFE_iCodeMask + 1) && state.GIFE_iCodeSize < 12)
                {   /* The decoder widens here: so does the end code. */
                    state.GIFE_iCodeSize = state.GIFE_iCodeSize + 1;
                    state.GIFE_iCodeMask = (1 << state.GIFE_iCodeSize) - 1;
                }

                /* The end code, then the padding and the chain's terminator. */
                GIF_EmitLzwCode(state, state.GIFE_iEnd);
                GIF_FinishLzwRaster(state);
            }
            catch (OutOfMemoryException)
            {   /* No memory for the raster: refused, saying how far it got.   */
                /* A full fixed writer's InvalidOperationException is not      */
                /* caught: it passes to the caller, which is how               */
                /* GIF_TryEncodeInto counts the overflow.                      */
                sReason = "GIF encode: no memory for the raster's codes past " +
                          bwOut.BYTEW_Length().ToString() + " bytes";
                return(false);
            }

            /* A complete raster: size byte, sub-block chain, terminator. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_WriteScreenDescriptor:                                         */
        /*                                                                    */
        /* Writes the signature and the logical screen descriptor, followed   */
        /* by the global color table.                                         */
        /*                                                                    */
        /* GIF89a IS WRITTEN UNCONDITIONALLY, rather than 87a for a plain     */
        /* still: making the declared revision depend on the PIXELS means a   */
        /* rarely-taken branch decides a header field, which is how a file    */
        /* that declares 87a while carrying an 89a-only block gets written.   */
        /* The revision is a statement about what the file may contain, and   */
        /* this encoder may write a Graphic Control Extension.                */
        /*                                                                    */
        /* THE BACKGROUND INDEX IS ZERO.  It names the color shown where the  */
        /* first frame draws nothing, and the first frame written here always */
        /* covers the whole screen, so no pixel is left undrawn for it.  A    */
        /* viewer can still show its own idea of the background through a     */
        /* transparent pixel or where disposal 2 clears -- readers differ     */
        /* there, and this library's decoder leaves such pixels transparent   */
        /* -- and index zero is what it would take.                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut         : Destination.  Advanced past the table.  Not    */
        /*                     tested: a null writer throws                   */
        /*                     NullReferenceException.                        */
        /*     iWidth        : Logical screen width in pixels.                */
        /*     iHeight       : Logical screen height in pixels.               */
        /*     iTableEntries : Entries in the global color table; a power of  */
        /*                     two from 2 to 256 -- not checked here.         */
        /*     arrTableIn    : iTableEntries * 3 bytes, R, G and B per entry. */
        /*                     A null or short table throws from the writer.  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void          : Bytes go to bwOut.                             */
        /*--------------------------------------------------------------------*/

        public static void GIF_WriteScreenDescriptor(BYTEW_clsWriter bwOut, int iWidth,
                                                     int iHeight, int iTableEntries,
                                                     byte[] arrTableIn)
        {
            int iExponent;
            int iPacked;

            /* The six-byte signature. */
            bwOut.BYTEW_WriteU8((int)'G');
            bwOut.BYTEW_WriteU8((int)'I');
            bwOut.BYTEW_WriteU8((int)'F');
            bwOut.BYTEW_WriteU8((int)'8');
            bwOut.BYTEW_WriteU8((int)'9');
            bwOut.BYTEW_WriteU8((int)'a');

            /* EVERY MULTI-BYTE FIELD IN A GIF IS LITTLE-ENDIAN.  Writing these   */
            /* big-endian would produce a plausible wrong size rather than a      */
            /* failure, so the LE form is deliberate at every call.               */
            bwOut.BYTEW_WriteU16LE(iWidth);
            bwOut.BYTEW_WriteU16LE(iHeight);

            /* The size field is an EXPONENT: the table holds 2 << n entries,   */
            /* so n counts the doublings above two.                             */
            iExponent = 0;

            while ((GIF_PALETTE_MINIMUM << iExponent) < iTableEntries)
            {   /* One doubling per iteration, at most seven, from 2 to 256. */
                iExponent = iExponent + 1;
            }

            /* The flags, the background index (zero, as the header says) and   */
            /* the pixel aspect ratio (zero: not specified).                    */
            iPacked = GIF_FLAG_COLOR_TABLE | GIF_COLOR_RESOLUTION | iExponent;

            bwOut.BYTEW_WriteU8(iPacked);
            bwOut.BYTEW_WriteU8(0);
            bwOut.BYTEW_WriteU8(0);

            /* The global table, whose presence the flag above has declared. */
            bwOut.BYTEW_WriteBytes(arrTableIn, 0, iTableEntries * GIF_RGB_STRIDE);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_WriteGraphicControl:                                           */
        /*                                                                    */
        /* Writes the Graphic Control Extension that declares which palette   */
        /* index is transparent.                                              */
        /*                                                                    */
        /* WITHOUT THIS BLOCK A RESERVED INDEX IS JUST A COLOR.  Reserving    */
        /* an entry and failing to declare it would produce a file whose      */
        /* transparent pixels came back as whatever RGB the unused entry      */
        /* happened to hold -- black, here -- which is exactly the silent     */
        /* wrong picture the refusals elsewhere in this encoder exist to      */
        /* prevent.  The two always travel together.                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut             : Destination.  Advanced past the block.     */
        /*                         Not tested: a null writer throws.          */
        /*     iTransparentIndex : The palette index that is not drawn.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void              : Bytes go to bwOut.                         */
        /*--------------------------------------------------------------------*/

        public static void GIF_WriteGraphicControl(BYTEW_clsWriter bwOut, int iTransparentIndex)
        {
            /* The introducer, the label and the fixed block size. */
            bwOut.BYTEW_WriteU8(GIF_BLOCK_EXTENSION);
            bwOut.BYTEW_WriteU8(GIF_EXT_GRAPHIC_CONTROL);
            bwOut.BYTEW_WriteU8(GIF_GCE_PAYLOAD_SIZE);

            /* The packed byte: disposal in bits 4-2, a user-input flag in   */
            /* bit 1 that is never set here, and the transparency flag in    */
            /* bit 0.  A still image specifies no disposal, so only the      */
            /* low bit is set.                                               */
            bwOut.BYTEW_WriteU8(GIF_STILL_DISPOSAL | GIF_FLAG_TRANSPARENT);

            /* No delay, the index the flag declares, and the terminator. */
            bwOut.BYTEW_WriteU16LE(GIF_STILL_DELAY);
            bwOut.BYTEW_WriteU8(iTransparentIndex);
            bwOut.BYTEW_WriteU8(GIF_BLOCK_TERMINATOR);
        }

        /*---------------------------------------------------------------------*/
        /* GIF_WriteImageDescriptor:                                           */
        /*                                                                     */
        /* Writes the image descriptor for a frame filling the whole screen,   */
        /* carrying no local color table and not interlaced.                   */
        /*                                                                     */
        /* THE RASTER IS NOT INTERLACED: the options class has no field to ask */
        /* for it.  This file's decoder reads interlaced files all the same.   */
        /*                                                                     */
        /* THERE IS NO LOCAL COLOR TABLE EITHER: the file header says why.     */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     bwOut   : Destination.  Advanced past the descriptor.  Not      */
        /*               tested: a null writer throws.                         */
        /*     iWidth  : Frame width in pixels.                                */
        /*     iHeight : Frame height in pixels.                               */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void    : Bytes go to bwOut.                                    */
        /*---------------------------------------------------------------------*/

        public static void GIF_WriteImageDescriptor(BYTEW_clsWriter bwOut, int iWidth,
                                                    int iHeight)
        {
            /* The introducer. */
            bwOut.BYTEW_WriteU8(GIF_BLOCK_IMAGE);

            /* Left and top edge at the origin, then the frame's size. */
            bwOut.BYTEW_WriteU16LE(0);
            bwOut.BYTEW_WriteU16LE(0);
            bwOut.BYTEW_WriteU16LE(iWidth);
            bwOut.BYTEW_WriteU16LE(iHeight);

            /* The packed byte: no local table, not interlaced, not sorted. */
            bwOut.BYTEW_WriteU8(0);
        }

        /*--------------------------------------------------------------------*/
        /*  ADAPTIVE QUANTISATION                                             */
        /*                                                                    */
        /*  Transcoded from gif-h (charlietangora/gif-h, commit 70b64528),    */
        /*  its GifSplitPalette / GifMakePalette / GifGetClosestPaletteColor  */
        /*  / GifDitherImage / GifThresholdImage group; the file header gives */
        /*  its licence and why it was chosen.  Structure and variable roles  */
        /*  are kept so this can be diffed against the source when it         */
        /*  misbehaves.  NOTHING IN THIS LIBRARY REACHES THE QUANTISER: only  */
        /*  the encoders call it, and nothing in this library calls the       */
        /*  encoders.                                                         */
        /*                                                                    */
        /*  NOTHING HERE CALLS ITSELF, where gif-h's three tree routines do.  */
        /*  GIF_QuantPartitionByMedian is a loop over the narrowing range:    */
        /*  gif-h's version recurses into the side holding its target, with   */
        /*  whatever value sits there as the pivot, so its depth would depend */
        /*  on the pixels and could grow with their count, and a C# stack     */
        /*  overflow cannot be caught (the reason the LZW prefix walk is a    */
        /*  loop too).  GIF_QuantSplitPalette and GIF_FindClosestPaletteColor */
        /*  walk the tree from explicit stacks of GIF_QUANT_STACK_DEPTH       */
        /*  entries, visiting its nodes in the order gif-h's recursion does,  */
        /*  so the same image gives the same palette and each pixel the same  */
        /*  entry.                                                            */
        /*                                                                    */
        /*  THREE DEVIATIONS FROM THE SOURCE: GIF_QuantSwapPixels's alpha, in */
        /*  this file's header, the median partition's loop, and the tree's   */
        /*  two walks, above.                                                 */
        /*--------------------------------------------------------------------*/

        /*--------------------------------------------------------------------*/
        /* GIF_QuantSwapPixels:                                               */
        /*                                                                    */
        /* Exchanges two pixels in the destroyable scratch copy.              */
        /*                                                                    */
        /* gif-h reads the SECOND pixel's alpha from the FIRST pixel here;    */
        /* this file does not (see this file's header).                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIo  : The scratch image, four bytes per pixel.  Not tested: */
        /*              a null array throws.                                  */
        /*     iPixA  : Index of the first pixel, in PIXELS not bytes.        */
        /*     iPixB  : Index of the second.  A pixel off the array is not    */
        /*              checked here -- the runtime throws.                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void   : arrIo is modified in place.                           */
        /*--------------------------------------------------------------------*/

        public static void GIF_QuantSwapPixels(byte[] arrIo, int iPixA, int iPixB)
        {
            byte bRedA;
            byte bGreenA;
            byte bBlueA;
            byte bAlphaA;

            /* Pixel A's four samples set aside.  B's alpha is read from B   */
            /* below, where gif-h reads A's (the file header's deviation).   */
            bRedA   = arrIo[(iPixA * 4)];
            bGreenA = arrIo[(iPixA * 4) + 1];
            bBlueA  = arrIo[(iPixA * 4) + 2];
            bAlphaA = arrIo[(iPixA * 4) + 3];

            /* Pixel B copied over A. */
            arrIo[(iPixA * 4)]     = arrIo[(iPixB * 4)];
            arrIo[(iPixA * 4) + 1] = arrIo[(iPixB * 4) + 1];
            arrIo[(iPixA * 4) + 2] = arrIo[(iPixB * 4) + 2];
            arrIo[(iPixA * 4) + 3] = arrIo[(iPixB * 4) + 3];

            /* The saved A over B, completing the exchange. */
            arrIo[(iPixB * 4)]     = bRedA;
            arrIo[(iPixB * 4) + 1] = bGreenA;
            arrIo[(iPixB * 4) + 2] = bBlueA;
            arrIo[(iPixB * 4) + 3] = bAlphaA;
        }

        /*--------------------------------------------------------------------*/
        /* GIF_QuantPartition:                                                */
        /*                                                                    */
        /* One quicksort partition step over a half-open pixel range, keyed   */
        /* on a single color axis.                                            */
        /*                                                                    */
        /* THE ALTERNATING "split" FLAG IS NOT DECORATION.  Pixels EQUAL to   */
        /* the pivot are sent left and right alternately rather than all one  */
        /* way, which keeps the partition balanced on an image with a large   */
        /* flat region.  Sending every equal pixel one way could make         */
        /* repeated median partitions remove only one pixel at a time, giving */
        /* quadratic work on a flat range.                                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIo    : The scratch image, four bytes per pixel.  Not       */
        /*                tested: a null array throws.                        */
        /*     iLeft    : First pixel of the range.                           */
        /*     iRight   : One past the last pixel of the range.  A range off  */
        /*                the array is not checked here -- the runtime        */
        /*                throws.                                             */
        /*     iElt     : The axis to compare on: 0 red, 1 green, 2 blue --   */
        /*                another not checked here.                           */
        /*     iPivot   : The value to partition around.                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int      : The boundary after the values below the pivot and   */
        /*                the equals sent left.                               */
        /*--------------------------------------------------------------------*/

        public static int GIF_QuantPartition(byte[] arrIo, int iLeft, int iRight,
                                             int iElt, int iPivot)
        {
            int  iStore;
            int  iValue;
            bool bSplit;
            int  i;

            /* The left part starts empty, and the first equal pixel goes right. */
            iStore = iLeft;
            bSplit = false;

            for (i = iLeft; i < iRight; i++)
            {   /* One pixel per iteration; only the one axis is compared. */
                iValue = (int)arrIo[(i * 4) + iElt];

                if (iValue < iPivot)
                {   /* Below the pivot: it belongs on the left. */
                    GIF_QuantSwapPixels(arrIo, i, iStore);

                    /* The next selected pixel belongs in the following   */
                    /* left-hand slot.                                    */
                    iStore = iStore + 1;
                }
                else if (iValue == iPivot)
                {   /* Exactly the pivot: alternate, so a flat region does   */
                    /* not all pile up on one side.                          */
                    if (bSplit)
                    {   /* This one's turn to go left. */
                        GIF_QuantSwapPixels(arrIo, i, iStore);

                        /* The next selected pixel belongs in the   */
                        /* following left-hand slot.                */
                        iStore = iStore + 1;
                    }

                    /* The next equal pixel takes the other side. */
                    bSplit = !bSplit;
                }
            }

            /* Everything below iStore is less than the pivot, or a pivot-   */
            /* equal pixel whose turn it was to go left.                     */
            return(iStore);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_QuantPartitionByMedian:                                        */
        /*                                                                    */
        /* An INCOMPLETE sort that puts the pixel at iNeededCenter where it   */
        /* would be if the range were sorted on one axis, with everything     */
        /* smaller before it and everything larger after.                     */
        /*                                                                    */
        /* IT ONLY SORTS THE HALF THAT CONTAINS THE TARGET, which is why it   */
        /* is a quickselect rather than a quicksort: after each partition     */
        /* only the side holding iNeededCenter is partitioned further.  A     */
        /* full sort would cost more and the palette build does not need one  */
        /* -- all it wants is the median to split at.  Written as a loop over */
        /* the narrowing range, where gif-h recurses, so it needs no stack    */
        /* however many steps the pixels' arrangement takes.                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIo         : The scratch image, four bytes per pixel.       */
        /*     iLeft         : First pixel of the range.                      */
        /*     iRight        : One past the last pixel.                       */
        /*     iCom          : The axis to sort on, 0 to 2.                   */
        /*     iNeededCenter : The index whose sorted occupant is wanted.     */
        /*                     The range, the axis and the target are not     */
        /*                     checked here -- the runtime throws on an index */
        /*                     off the array -- and a null array throws.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void          : arrIo is reordered in place.                   */
        /*--------------------------------------------------------------------*/

        public static void GIF_QuantPartitionByMedian(byte[] arrIo, int iLeft, int iRight,
                                                      int iCom, int iNeededCenter)
        {
            int iPivotValue;
            int iPivotIndex;

            while (iLeft < (iRight - 1))
            {   /* One partition per iteration of the range still holding the   */
                /* target, while it holds more than one pixel; each narrows     */
                /* the range to the side holding iNeededCenter, where gif-h     */
                /* recurses into that side.                                     */

                /* The target's own value is the pivot, parked at the range's   */
                /* end while the rest is partitioned around it.                 */
                iPivotValue = (int)arrIo[(iNeededCenter * 4) + iCom];

                /* Parked at the range's end. */
                GIF_QuantSwapPixels(arrIo, iNeededCenter, iRight - 1);

                /* The rest of the range partitioned around it, the parked   */
                /* pivot left out; the answer lies in [iLeft, iRight - 1].   */
                iPivotIndex = GIF_QuantPartition(arrIo, iLeft, iRight - 1, iCom,
                                                 iPivotValue);

                /* The pivot goes to the place the partition left for it. */
                GIF_QuantSwapPixels(arrIo, iPivotIndex, iRight - 1);

                if (iPivotIndex == iNeededCenter)
                {   /* The pivot landed on the target's place: it is where a   */
                    /* sort would put it, and nothing more is needed.          */
                    break;
                }

                if (iPivotIndex > iNeededCenter)
                {   /* The target is in the left part; only that side needs   */
                    /* sorting further.                                       */
                    iRight = iPivotIndex;
                }
                else
                {   /* The target is in the right part. */
                    iLeft = iPivotIndex + 1;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_QuantPartitionByMean:                                          */
        /*                                                                    */
        /* Partitions around a GIVEN value rather than around the median, and */
        /* reports where the split fell.                                      */
        /*                                                                    */
        /* WHY THE PALETTE BUILDER EVER WANTS THIS instead of the median: a   */
        /* median split on an image that is 99 percent sky puts almost every  */
        /* subdivision inside the sky and spends the whole palette on shades  */
        /* of blue, throwing away every rare color in the picture.  When the  */
        /* median turns out to be very lopsided within the axis's range,      */
        /* splitting at the RANGE's midpoint instead preserves those rare     */
        /* colors at some cost to the common ones.  See the unbalance test    */
        /* in Gif_QuantSplitNode.  The range's last pixel takes no part,      */
        /* as in gif-h, and so stays on the right whatever its value.         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIo       : The scratch image, four bytes per pixel.         */
        /*     iLeft       : First pixel of the range.                        */
        /*     iRight      : One past the last pixel.                         */
        /*     iCom        : The axis to compare on, 0 to 2.  The array, the  */
        /*                   range and the axis are not checked here.         */
        /*     iNeededMean : The value to partition around.                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int         : Where the split fell.                            */
        /*--------------------------------------------------------------------*/

        public static int GIF_QuantPartitionByMean(byte[] arrIo, int iLeft, int iRight,
                                                   int iCom, int iNeededMean)
        {
            if (iLeft < (iRight - 1))
            {   /* More than one pixel: a real partition. */
                return(GIF_QuantPartition(arrIo, iLeft, iRight - 1, iCom, iNeededMean));
            }

            /* Nothing to divide, so the split is at the start of the range. */
            return(iLeft);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_QuantSplitPalette:                                             */
        /*                                                                    */
        /* Builds the palette and its tree by the median split: a block of    */
        /* pixels divided along its widest color axis, each half divided      */
        /* again, and what reaches the bottom usually averaged into an entry, */
        /* with componentwise extreme entries for dithering -- the quantiser. */
        /* Gif_QuantSplitNode does one node's work; this walks the tree.      */
        /*                                                                    */
        /* THE WALK IS A LOOP OVER AN EXPLICIT STACK, not a recursion: the    */
        /* nodes still to split wait on a stack of GIF_QUANT_STACK_DEPTH      */
        /* entries, and an interior node's two halves are pushed right half   */
        /* first, so the left half is split before the right, the order       */
        /* gif-h's recursion follows.  Each node owns its own pixels and its  */
        /* own palette and tree entries, so the order could change nothing    */
        /* in the result; it is kept so the two read alike.                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIo       : The scratch image, reordered in place.           */
        /*     iOffset     : First pixel of the starting node's block, in     */
        /*                   PIXELS.                                          */
        /*     iNumPixels  : How many pixels the starting node is given.      */
        /*     iTreeNode   : The starting node's heap index; callers pass 1,  */
        /*                   the root.                                        */
        /*     iTreeLevel  : The starting node's depth; callers pass 0.       */
        /*     bForDither  : true pins componentwise extrema of selected leaf */
        /*                   buckets; Gif_QuantSplitNode explains the choice. */
        /*     palIo       : The palette being filled in.  Neither it, the    */
        /*                   array, the block nor the starting node is tested */
        /*                   here; a bad one throws.                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void        : palIo and arrIo are the output.                  */
        /*--------------------------------------------------------------------*/

        public static void GIF_QuantSplitPalette(byte[] arrIo, int iOffset, int iNumPixels,
                                                 int iTreeNode, int iTreeLevel,
                                                 bool bForDither, GIFQ_clsQuantPalette palIo)
        {
            int[] arrStackOffset;
            int[] arrStackPixels;
            int[] arrStackNode;
            int[] arrStackLevel;
            int   iTop;
            int   iNodeOffset;
            int   iNodePixels;
            int   iNode;
            int   iLevel;
            int   iSubPixelsA;

            /* The stack of nodes still to split: four parallel arrays, one     */
            /* entry per waiting node -- this thread's own, made on its first   */
            /* palette and reused after,                                        */
            /* so a steady caller allocates nothing here.  One walk at a time   */
            /* per thread, and a walk calls nothing that walks again.           */
            if (Gif_aiSplitOffset == null)
            {   /* This thread's first palette: its four stacks made now. */
                Gif_aiSplitOffset = new int[GIF_QUANT_STACK_DEPTH];
                Gif_aiSplitPixels = new int[GIF_QUANT_STACK_DEPTH];
                Gif_aiSplitNode   = new int[GIF_QUANT_STACK_DEPTH];
                Gif_aiSplitLevel  = new int[GIF_QUANT_STACK_DEPTH];
            }
            arrStackOffset = Gif_aiSplitOffset;
            arrStackPixels = Gif_aiSplitPixels;
            arrStackNode   = Gif_aiSplitNode;
            arrStackLevel  = Gif_aiSplitLevel;

            /* The walk starts with the node the caller names. */
            arrStackOffset[0] = iOffset;
            arrStackPixels[0] = iNumPixels;
            arrStackNode[0]   = iTreeNode;
            arrStackLevel[0]  = iTreeLevel;
            iTop              = 1;

            while (iTop > 0)
            {   /* One node per iteration: the newest on the stack. */

                /* Take it off the stack. */
                iTop        = iTop - 1;
                iNodeOffset = arrStackOffset[iTop];
                iNodePixels = arrStackPixels[iTop];
                iNode       = arrStackNode[iTop];
                iLevel      = arrStackLevel[iTop];

                /* Its work.  A leaf or an empty block is finished there and   */
                /* pushes nothing.                                             */
                if (Gif_QuantSplitNode(arrIo, iNodeOffset, iNodePixels, iNode, iLevel,
                                       bForDither, palIo, out iSubPixelsA))
                {   /* An interior node, split: its first iSubPixelsA pixels    */
                    /* are the left child's block and the rest the right's.     */
                    /* The right is pushed FIRST, so the left comes off next.   */
                    arrStackOffset[iTop] = iNodeOffset + iSubPixelsA;
                    arrStackPixels[iTop] = iNodePixels - iSubPixelsA;
                    arrStackNode[iTop]   = (iNode * 2) + 1;
                    arrStackLevel[iTop]  = iLevel + 1;
                    iTop                 = iTop + 1;

                    /* Then the left half, on top.  No depth guard here: a   */
                    /* walk from the root of a tree no deeper than           */
                    /* GIF_ENCODE_MAX_WIDTH fits the stack, and a deeper     */
                    /* one throws.                                           */
                    arrStackOffset[iTop] = iNodeOffset;
                    arrStackPixels[iTop] = iSubPixelsA;
                    arrStackNode[iTop]   = iNode * 2;
                    arrStackLevel[iTop]  = iLevel + 1;
                    iTop                 = iTop + 1;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Gif_QuantSplitNode:                                                */
        /*                                                                    */
        /* One node of GIF_QuantSplitPalette's split: a LEAF averages its     */
        /* pixels or pins a dither extreme into its palette entry, and an     */
        /* INTERIOR node divides its pixels along their widest color axis     */
        /* and records the split, leaving its two halves for the walk to      */
        /* take next.                                                         */
        /*                                                                    */
        /* HOW IT WORKS, because the heap indexing makes it terse.  Node 1 is */
        /* the root and sees every pixel.  Each interior node measures the    */
        /* range of red, green and blue among the pixels it was given, picks  */
        /* the WIDEST of the three, usually partitions about its median, with */
        /* the midpoint escape described below, and hands each half to a      */
        /* child.  After iBitDepth levels the node number reaches             */
        /* 1 << iBitDepth, which is a LEAF, and the pixels that arrived there */
        /* supply an average or a dither extreme.  So the palette is drawn    */
        /* from 2^bitDepth adaptively chosen groups of pixels, an empty leaf  */
        /* keeping zero.                                                      */
        /*                                                                    */
        /* THE UNBALANCE ESCAPE, and it is the cleverest thing in gif-h.  A   */
        /* median split follows the pixel COUNT, so a picture that is mostly  */
        /* sky subdivides the sky over and over and spends its whole palette  */
        /* there.  When the median sits far from the middle of the axis's     */
        /* RANGE, this splits at the range's midpoint instead, which          */
        /* preserves rare colors.  The threshold 1536 >> treeLevel tightens   */
        /* with depth, and the unbalance can be 255 at most, so the escape    */
        /* cannot fire at the top three levels (1536, 768, 384) and fires     */
        /* more readily the deeper the node.  gif-h gives no reason for the   */
        /* figure.                                                            */
        /*                                                                    */
        /* THE RESERVED-INDEX SPECIAL CASE IS OURS TO CONTROL, and this is    */
        /* a deliberate adaptation of gif-h.  gif-h reserves palette          */
        /* entry 0 as transparent UNCONDITIONALLY, because its whole          */
        /* inter-frame delta scheme marks unchanged pixels transparent -- so  */
        /* it forces the node whose children are entries 0 and 1 to give ALL  */
        /* its pixels to entry 1, leaving entry 0 free.  Right for an         */
        /* animation; for a still image it silently costs a color.  Here it   */
        /* happens only when the caller's GIFOPT_iTransparency, or the image  */
        /* itself, actually asked for a reserved index.                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIo       : The scratch image, reordered in place.           */
        /*     iOffset     : First pixel of this node's block, in PIXELS.     */
        /*     iNumPixels  : How many pixels this node was given.             */
        /*     iTreeNode   : This node's heap index; 1 is the root.           */
        /*     iTreeLevel  : Depth, 0 at the root, used by the unbalance      */
        /*                   threshold.                                       */
        /*     bForDither  : true pins componentwise extrema of selected leaf */
        /*                   buckets; see the note inside.                    */
        /*     palIo       : The palette being filled in.                     */
        /*     iSubPixelsA : OUT: an interior node's left-half count, the     */
        /*                   first that many of its pixels; 0 otherwise.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true for an interior node, whose two halves the  */
        /*                   caller splits next; false for a leaf or an empty */
        /*                   block, finished here.  palIo and arrIo are       */
        /*                   written either way.                              */
        /*--------------------------------------------------------------------*/

        private static bool Gif_QuantSplitNode(byte[] arrIo, int iOffset, int iNumPixels,
                                               int iTreeNode, int iTreeLevel,
                                               bool bForDither, GIFQ_clsQuantPalette palIo,
                                               out int iSubPixelsA)
        {
            int iEntries;
            int iEntry;
            int iMinRed;
            int iMaxRed;
            int iMinGreen;
            int iMaxGreen;
            int iMinBlue;
            int iMaxBlue;
            int iValue;
            int iSplitCom;
            int iRangeMin;
            int iRangeMax;
            int iSplitValue;
            int iUnbalance;
            long lRed;
            long lGreen;
            long lBlue;
            int i;

            /* Nothing is split until an interior node below says so. */
            iSubPixelsA = 0;

            if (iNumPixels == 0)
            {   /* An empty block contributes no color, and averaging over   */
                /* zero pixels would divide by zero.                         */
                return(false);
            }

            /* Nodes from this number up are the leaves. */
            iEntries = palIo.GIFQ_iEntries;

            if (iTreeNode >= iEntries)
            {   /* A LEAF: this node IS a palette entry, and the pixels that   */
                /* reached it are the colors it has to represent.              */
                iEntry = iTreeNode - iEntries;

                if (bForDither)
                {   /* DITHERING NEEDS THE EXTREMES PRESENT, and this is the     */
                    /* reason rather than a preference.  Floyd-Steinberg         */
                    /* pushes each pixel's rounding error into its unwritten     */
                    /* neighbours; if the palette holds nothing as dark as       */
                    /* the darkest region of the image, every pixel there is     */
                    /* quantised upward, the error accumulates in one            */
                    /* direction with nothing to discharge it, and the result    */
                    /* is a visible band or a swirl rather than noise.  So       */
                    /* the first real entry is pinned to the per-channel         */
                    /* minimum of the pixels its own leaf holds, and the last    */
                    /* to its leaf's per-channel maximum -- the darkest and      */
                    /* lightest in each channel at the split's two ends, which   */
                    /* need not be a color the image actually has.               */
                    if (iEntry == palIo.GIFQ_iFirstEntry)
                    {   /* The darkest color in this block, per channel: each   */
                        /* starts at the top so the first pixel replaces it.    */
                        iMinRed   = 255;
                        iMinGreen = 255;
                        iMinBlue  = 255;

                        for (i = 0; i < iNumPixels; i++)
                        {   /* One pixel per iteration. */
                            iValue = (int)arrIo[((iOffset + i) * 4)];

                            if (iValue < iMinRed)
                            {   /* A new darkest red. */
                                iMinRed = iValue;
                            }

                            iValue = (int)arrIo[((iOffset + i) * 4) + 1];

                            if (iValue < iMinGreen)
                            {   /* A new darkest green. */
                                iMinGreen = iValue;
                            }

                            iValue = (int)arrIo[((iOffset + i) * 4) + 2];

                            if (iValue < iMinBlue)
                            {   /* A new darkest blue. */
                                iMinBlue = iValue;
                            }
                        }

                        /* The entry pinned, and this leaf is finished. */
                        palIo.GIFQ_arrRed[iEntry]   = (byte)iMinRed;
                        palIo.GIFQ_arrGreen[iEntry] = (byte)iMinGreen;
                        palIo.GIFQ_arrBlue[iEntry]  = (byte)iMinBlue;

                        /* A finished leaf: no split. */
                        return(false);
                    }

                    if (iEntry == (iEntries - 1))
                    {   /* The lightest color in this block, per channel: each   */
                        /* starts at zero so the first pixel replaces it.        */
                        iMaxRed   = 0;
                        iMaxGreen = 0;
                        iMaxBlue  = 0;

                        for (i = 0; i < iNumPixels; i++)
                        {   /* One pixel per iteration. */
                            iValue = (int)arrIo[((iOffset + i) * 4)];

                            if (iValue > iMaxRed)
                            {   /* A new lightest red. */
                                iMaxRed = iValue;
                            }

                            iValue = (int)arrIo[((iOffset + i) * 4) + 1];

                            if (iValue > iMaxGreen)
                            {   /* A new lightest green. */
                                iMaxGreen = iValue;
                            }

                            iValue = (int)arrIo[((iOffset + i) * 4) + 2];

                            if (iValue > iMaxBlue)
                            {   /* A new lightest blue. */
                                iMaxBlue = iValue;
                            }
                        }

                        /* The entry pinned, and this leaf is finished. */
                        palIo.GIFQ_arrRed[iEntry]   = (byte)iMaxRed;
                        palIo.GIFQ_arrGreen[iEntry] = (byte)iMaxGreen;
                        palIo.GIFQ_arrBlue[iEntry]  = (byte)iMaxBlue;

                        /* A finished leaf: no split. */
                        return(false);
                    }
                }

                /* THE ORDINARY LEAF: the average of the subcube.  Summed in    */
                /* 64 bits: a leaf can hold up to the largest RGBA image an     */
                /* array carries, about 536 million pixels, and 255 per pixel   */
                /* over that many passes a 32-bit accumulator.                  */
                lRed   = 0;
                lGreen = 0;
                lBlue  = 0;

                for (i = 0; i < iNumPixels; i++)
                {   /* One pixel per iteration. */
                    lRed   = lRed + (long)arrIo[((iOffset + i) * 4)];
                    lGreen = lGreen + (long)arrIo[((iOffset + i) * 4) + 1];
                    lBlue  = lBlue + (long)arrIo[((iOffset + i) * 4) + 2];
                }

                /* Half the count added before dividing is integer rounding   */
                /* to nearest rather than truncation, which matters: a        */
                /* consistent downward bias across every entry would darken   */
                /* the whole image by up to one count.                        */
                lRed   = (lRed + (long)(iNumPixels / 2)) / (long)iNumPixels;
                lGreen = (lGreen + (long)(iNumPixels / 2)) / (long)iNumPixels;
                lBlue  = (lBlue + (long)(iNumPixels / 2)) / (long)iNumPixels;

                /* An average of bytes fits a byte. */
                palIo.GIFQ_arrRed[iEntry]   = (byte)lRed;
                palIo.GIFQ_arrGreen[iEntry] = (byte)lGreen;
                palIo.GIFQ_arrBlue[iEntry]  = (byte)lBlue;

                /* A finished leaf: no split. */
                return(false);
            }

            /* AN INTERIOR NODE: find the axis with the widest spread. */
            iMinRed   = 255;
            iMaxRed   = 0;
            iMinGreen = 255;
            iMaxGreen = 0;
            iMinBlue  = 255;
            iMaxBlue  = 0;

            for (i = 0; i < iNumPixels; i++)
            {   /* One pixel per iteration, tracking six extremes. */
                iValue = (int)arrIo[((iOffset + i) * 4)];

                if (iValue > iMaxRed)
                {   /* A new widest red, upward. */
                    iMaxRed = iValue;
                }

                if (iValue < iMinRed)
                {   /* A new widest red, downward. */
                    iMinRed = iValue;
                }

                iValue = (int)arrIo[((iOffset + i) * 4) + 1];

                if (iValue > iMaxGreen)
                {   /* A new widest green, upward. */
                    iMaxGreen = iValue;
                }

                if (iValue < iMinGreen)
                {   /* A new widest green, downward. */
                    iMinGreen = iValue;
                }

                iValue = (int)arrIo[((iOffset + i) * 4) + 2];

                if (iValue > iMaxBlue)
                {   /* A new widest blue, upward. */
                    iMaxBlue = iValue;
                }

                if (iValue < iMinBlue)
                {   /* A new widest blue, downward. */
                    iMinBlue = iValue;
                }
            }

            /* GREEN IS THE DEFAULT AND THE TESTS ARE ORDERED, not chained      */
            /* with else.  Blue displaces green only if strictly wider, and     */
            /* red displaces both only if strictly wider than each -- so ties   */
            /* resolve green, then blue, then red, deterministically.  The      */
            /* same image must always produce the same palette.                 */
            iSplitCom = 1;
            iRangeMin = iMinGreen;
            iRangeMax = iMaxGreen;

            if ((iMaxBlue - iMinBlue) > (iMaxGreen - iMinGreen))
            {   /* Blue spreads wider than green. */
                iSplitCom = 2;
                iRangeMin = iMinBlue;
                iRangeMax = iMaxBlue;
            }

            if ((iMaxRed - iMinRed) > (iMaxBlue - iMinBlue) &&
                (iMaxRed - iMinRed) > (iMaxGreen - iMinGreen))
            {   /* Red spreads wider than both. */
                iSplitCom = 0;
                iRangeMin = iMinRed;
                iRangeMax = iMaxRed;
            }

            /* The first half by count, and the value the median left at its    */
            /* boundary, which is where the node splits unless the test below   */
            /* moves it.                                                        */
            iSubPixelsA = iNumPixels / 2;

            /* The median put in its sorted place on the chosen axis. */
            GIF_QuantPartitionByMedian(arrIo, iOffset, iOffset + iNumPixels, iSplitCom,
                                       iOffset + iSubPixelsA);

            /* The selected median's axis value, the provisional split plane. */
            iSplitValue = (int)arrIo[((iOffset + iSubPixelsA) * 4) + iSplitCom];

            /* THE UNBALANCE ESCAPE described in this function's header. */
            iUnbalance = (iSplitValue - iRangeMin) - (iRangeMax - iSplitValue);

            if (iUnbalance < 0)
            {   /* Absolute value, spelled out rather than through a helper. */
                iUnbalance = -iUnbalance;
            }

            if (iUnbalance > (1536 >> iTreeLevel))
            {   /* The median is far off the centre of the range, so split at   */
                /* the range's midpoint instead and keep the rare colors.       */
                iSplitValue = iRangeMin + ((iRangeMax - iRangeMin) / 2);

                /* The midpoint partition's absolute boundary, made this   */
                /* node's left count.                                      */
                iSubPixelsA = GIF_QuantPartitionByMean(arrIo, iOffset,
                                                       iOffset + iNumPixels,
                                                       iSplitCom, iSplitValue)
                              - iOffset;
            }

            if (palIo.GIFQ_iFirstEntry > 0 && iTreeNode == (iEntries / 2))
            {   /* THE RESERVED INDEX.  This node's children are entries 0     */
                /* and 1, so giving it no left-hand pixels leaves entry 0      */
                /* empty and free to be the transparent index.  Done ONLY      */
                /* when an index is actually being reserved -- gif-h does it   */
                /* unconditionally and a still image pays a color for it.      */
                iSubPixelsA = 0;
                iSplitValue = 0;
            }

            /* The node records where it split, for the search to use. */
            palIo.GIFQ_arrSplitElt[iTreeNode]   = (byte)iSplitCom;
            palIo.GIFQ_arrSplitValue[iTreeNode] = (byte)iSplitValue;

            /* Split: the first iSubPixelsA pixels are the left child's block   */
            /* and the rest the right's, each its child's to take from here.    */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_FindClosestPaletteColor:                                       */
        /*                                                                    */
        /* Walks the k-d tree to pick the palette entry nearest a wanted      */
        /* color, improving the caller's running best rather than returning   */
        /* an answer outright.  Gif_QuantSearchNode does one node's work;     */
        /* this walks the tree.                                               */
        /*                                                                    */
        /* THE WALK IS A LOOP OVER AN EXPLICIT STACK, not a recursion, and it */
        /* keeps gif-h's recursive order and its prune exactly.  An interior  */
        /* node's far side is pushed FIRST, with the color's distance to the  */
        /* node's plane, and its near side on top, so the near side's whole   */
        /* subtree is searched before the far side comes off -- and only then */
        /* is the far side tested against the best distance found by that     */
        /* moment, as gif-h's recursion tests it on coming back from the near */
        /* side.  The stack is the palette's own (GIFQ_arrSearchNode and      */
        /* GIFQ_arrSearchDist, each read from its base), made on its first    */
        /* search when the record has none, since this runs once per pixel    */
        /* and a stack made per call would be an allocation per pixel.        */
        /*                                                                    */
        /* THE DISTANCE IS L1 -- the sum of the three absolute channel        */
        /* differences -- and not Euclidean.  That is gif-h's choice kept:    */
        /* it needs no multiplies, and the pruning test below is only valid   */
        /* for a metric where crossing a split plane costs at least the       */
        /* distance to it, which L1 satisfies exactly.                        */
        /*                                                                    */
        /* THE SEARCH IS APPROXIMATE.  It descends to the near side of each   */
        /* split, then visits the far side only if the best distance so far   */
        /* exceeds the distance to the plane.  That is the standard           */
        /* exact-search prune -- but it is only sound when every leaf's color */
        /* lies on its own side of every ancestor's plane, and here it need   */
        /* not: the mean partition leaves its last pixel on the right         */
        /* regardless of value, and an empty leaf keeps a zero color.         */
        /* Averaging correctly bounded pixels alone would preserve their      */
        /* bounds.  So this can miss a nearer entry; the file header gives    */
        /* how often.                                                         */
        /*                                                                    */
        /* ANY WANTED COLOR IS TAKEN, and each channel is clamped into 0..255 */
        /* before anything is measured.  Under L1 that changes no entry's     */
        /* rank: for a channel past 255 every entry's difference grows by the */
        /* same overshoot, and below 0 likewise, so the entry nearest the     */
        /* clamped color is the entry nearest the wanted one.  What the clamp */
        /* buys is a bound -- no distance measured can pass 765 -- so the     */
        /* callers' GIF_QUANT_WORST_DIFF is beaten by any entry, however far  */
        /* the dither's error has carried the color, and no subtraction or    */
        /* sum can wrap, however extreme the query.                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     palIn      : The palette and its tree.  Not tested: a null     */
        /*                  palette throws, and neither it nor iTreeRoot is   */
        /*                  checked here.                                     */
        /*     iRed       : Wanted red, any int; the dither hands over values */
        /*                  past 0..255 deliberately, and they are clamped    */
        /*                  here.                                             */
        /*     iGreen     : Wanted green, likewise.                           */
        /*     iBlue      : Wanted blue, likewise.                            */
        /*     iBestInd   : Running best entry; improved in place.            */
        /*     iBestDiff  : Running best distance; improved in place.         */
        /*     iTreeRoot  : Node to search from; callers pass 1, the root.    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void       : iBestInd and iBestDiff are the output.            */
        /*--------------------------------------------------------------------*/

        public static void GIF_FindClosestPaletteColor(GIFQ_clsQuantPalette palIn, int iRed,
                                                       int iGreen, int iBlue,
                                                       ref int iBestInd, ref int iBestDiff,
                                                       int iTreeRoot)
        {
            int[] arrNode;
            int[] arrDist;
            int   iNodeBase;
            int   iDistBase;
            int   iTop;
            int   iNode;
            int   iPlaneDist;
            int   iNearNode;
            int   iFarNode;
            int   iFarDist;

            /* The wanted color clamped into the range every entry lies in,   */
            /* one channel and one side at a time (this function's header     */
            /* says why no entry's rank moves).                               */
            if (iRed < 0)
            {   /* Below the range: measured from 0. */
                iRed = 0;
            }
            else if (iRed > byte.MaxValue)
            {   /* Above the range: measured from 255. */
                iRed = byte.MaxValue;
            }

            if (iGreen < 0)
            {   /* Below the range: measured from 0. */
                iGreen = 0;
            }
            else if (iGreen > byte.MaxValue)
            {   /* Above the range: measured from 255. */
                iGreen = byte.MaxValue;
            }

            if (iBlue < 0)
            {   /* Below the range: measured from 0. */
                iBlue = 0;
            }
            else if (iBlue > byte.MaxValue)
            {   /* Above the range: measured from 255. */
                iBlue = byte.MaxValue;
            }

            if (palIn.GIFQ_arrSearchNode == null)
            {   /* This palette's first search: its stack is made now and   */
                /* kept for every search after it, one per pixel.           */
                palIn.GIFQ_arrSearchNode = new int[GIF_QUANT_STACK_DEPTH];
                palIn.GIFQ_arrSearchDist = new int[GIF_QUANT_STACK_DEPTH];
            }

            /* The two halves of each stack entry: the node, and the   */
            /* distance its visit waits on -- each from its base, so   */
            /* the two may share one caller's array (the record's      */
            /* header).                                                */
            arrNode   = palIn.GIFQ_arrSearchNode;
            arrDist   = palIn.GIFQ_arrSearchDist;
            iNodeBase = palIn.GIFQ_iSearchNodeBase;
            iDistBase = palIn.GIFQ_iSearchDistBase;

            /* The search starts at the node the caller names, visited   */
            /* whatever the best so far.                                 */
            arrNode[iNodeBase] = iTreeRoot;
            arrDist[iDistBase] = GIF_QUANT_VISIT_ALWAYS;
            iTop               = 1;

            while (iTop > 0)
            {   /* One stack entry per iteration, the newest: a node to        */
                /* visit, or a far side whose visit waits on the prune test.   */

                /* Take it off the stack. */
                iTop       = iTop - 1;
                iNode      = arrNode[iNodeBase + iTop];
                iPlaneDist = arrDist[iDistBase + iTop];

                if (iPlaneDist != GIF_QUANT_VISIT_ALWAYS && iBestDiff <= iPlaneDist)
                {   /* A far side PRUNED: the best entry found by now is no     */
                    /* further from the wanted color than this side's plane,    */
                    /* which would bound every entry beyond it in a properly    */
                    /* partitioned tree.  The mean partition's last pixel and   */
                    /* an empty leaf can break that bound; the prune is         */
                    /* gif-h's, kept, and so is its approximate search.         */
                    continue;
                }

                /* Visit it.  A leaf is compared with the running best there   */
                /* and pushes nothing.                                         */
                if (Gif_QuantSearchNode(palIn, iRed, iGreen, iBlue, ref iBestInd, ref iBestDiff,
                                        iNode, out iNearNode, out iFarNode, out iFarDist))
                {   /* An interior node: its far side pushed FIRST, with its   */
                    /* plane's distance, and its near side on top, so the      */
                    /* near side's subtree is searched before the far side's   */
                    /* prune test is made.                                     */

                    /* The far side pushed first, with its plane's distance. */
                    arrNode[iNodeBase + iTop] = iFarNode;
                    arrDist[iDistBase + iTop] = iFarDist;
                    iTop                      = iTop + 1;

                    /* Then the near side, on top, visited whatever the best. */
                    arrNode[iNodeBase + iTop] = iNearNode;
                    arrDist[iDistBase + iTop] = GIF_QUANT_VISIT_ALWAYS;
                    iTop                      = iTop + 1;
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Gif_QuantSearchNode:                                               */
        /*                                                                    */
        /* One node of GIF_FindClosestPaletteColor's search: a LEAF's entry   */
        /* is compared with the running best and kept if nearer, and an       */
        /* INTERIOR node names which child lies on the wanted color's side of */
        /* its plane, which on the other side, and how far the color is from  */
        /* the plane, for the walk to search and prune by.                    */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     palIn      : The palette and its tree.                         */
        /*     iRed       : Wanted red, already clamped into 0..255 by        */
        /*                  GIF_FindClosestPaletteColor, so every difference  */
        /*                  and sum below stays small.                        */
        /*     iGreen     : Wanted green, likewise.                           */
        /*     iBlue      : Wanted blue, likewise.                            */
        /*     iBestInd   : Running best entry; improved in place.            */
        /*     iBestDiff  : Running best distance; improved in place.         */
        /*     iTreeRoot  : The node to visit.                                */
        /*     iNearNode  : OUT: an interior node's child on the color's side */
        /*                  of its plane.                                     */
        /*     iFarNode   : OUT: its child on the other side.                 */
        /*     iFarDist   : OUT: the color's distance to the plane, 0 or      */
        /*                  more; the far side is worth searching only while  */
        /*                  the best distance exceeds it.                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool       : true for an interior node, whose children the     */
        /*                  caller searches; false for a leaf, compared here. */
        /*--------------------------------------------------------------------*/

        private static bool Gif_QuantSearchNode(GIFQ_clsQuantPalette palIn, int iRed,
                                                int iGreen, int iBlue,
                                                ref int iBestInd, ref int iBestDiff,
                                                int iTreeRoot, out int iNearNode,
                                                out int iFarNode, out int iFarDist)
        {
            int iInd;
            int iRedErr;
            int iGreenErr;
            int iBlueErr;
            int iDiff;
            int iSplitComp;
            int iSplitPos;

            /* No children named until an interior node below names them. */
            iNearNode = 0;
            iFarNode  = 0;
            iFarDist  = GIF_QUANT_VISIT_ALWAYS;

            if (iTreeRoot > (palIn.GIFQ_iEntries - 1))
            {   /* A LEAF: compare this one entry against the running best. */
                iInd = iTreeRoot - palIn.GIFQ_iEntries;

                if (iInd < palIn.GIFQ_iFirstEntry)
                {   /* The reserved transparent index is not a color and   */
                    /* must never be chosen for an opaque pixel.           */
                    return(false);
                }

                /* The L1 distance, one channel difference at a time; each lies   */
                /* in -255..255, the wanted color being clamped by the caller.    */
                iRedErr   = iRed - (int)palIn.GIFQ_arrRed[iInd];
                iGreenErr = iGreen - (int)palIn.GIFQ_arrGreen[iInd];
                iBlueErr  = iBlue - (int)palIn.GIFQ_arrBlue[iInd];

                if (iRedErr < 0)
                {   /* Absolute value, spelled out. */
                    iRedErr = -iRedErr;
                }

                if (iGreenErr < 0)
                {   /* Absolute value, spelled out. */
                    iGreenErr = -iGreenErr;
                }

                if (iBlueErr < 0)
                {   /* Absolute value, spelled out. */
                    iBlueErr = -iBlueErr;
                }

                /* The sum is what the running best is judged by: 0 to 765. */
                iDiff = iRedErr + iGreenErr + iBlueErr;

                if (iDiff < iBestDiff)
                {   /* Nearer than anything seen so far. */
                    iBestInd  = iInd;
                    iBestDiff = iDiff;
                }

                /* The leaf compared: no children to search. */
                return(false);
            }

            /* An interior node: pick the wanted color's value on this     */
            /* node's axis and compare it against where the node splits.   */
            if (palIn.GIFQ_arrSplitElt[iTreeRoot] == 0)
            {   /* This node splits on red. */
                iSplitComp = iRed;
            }
            else if (palIn.GIFQ_arrSplitElt[iTreeRoot] == 1)
            {   /* This node splits on green. */
                iSplitComp = iGreen;
            }
            else
            {   /* This node splits on blue. */
                iSplitComp = iBlue;
            }

            /* Where this node's plane sits on that axis. */
            iSplitPos = (int)palIn.GIFQ_arrSplitValue[iTreeRoot];

            if (iSplitPos > iSplitComp)
            {   /* The wanted color is on the LEFT of the plane, so that side     */
                /* is searched first -- it holds the likelier answer -- and the   */
                /* right side only while the best so far is further away than     */
                /* the plane is, when it could still hold something nearer.       */
                iNearNode = iTreeRoot * 2;
                iFarNode  = (iTreeRoot * 2) + 1;
                iFarDist  = iSplitPos - iSplitComp;
            }
            else
            {   /* The wanted color is on the RIGHT of the plane: the right   */
                /* side first, the left on the same test.                     */
                iNearNode = (iTreeRoot * 2) + 1;
                iFarNode  = iTreeRoot * 2;
                iFarDist  = iSplitComp - iSplitPos;
            }

            /* An interior node: its two children are the walk's to search. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryBuildQuantPalette:                                          */
        /*                                                                    */
        /* Builds an adaptive palette for an image that has more colors than  */
        /* the table can hold.  THE ALLOCATING FORM, kept for every existing  */
        /* caller: the scratch copy (four bytes a pixel) is made here --      */
        /* sized by the image, so no memory for it is answered false, saying  */
        /* how large -- and GIF_TryBuildQuantPaletteInto, the one             */
        /* implementation, builds the palette with it.                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  NOT modified.  Not        */
        /*                     tested: a null image throws                    */
        /*                     NullReferenceException.                        */
        /*     iTableEntries : Entries the table will carry; a power of two   */
        /*                     from 2 to 256, another refused by the Into.    */
        /*     bReserve      : true when index 0 is the transparent index.    */
        /*     bDither       : true builds a palette suited to dithering.     */
        /*     palOut        : Receives the palette and its tree.             */
        /*     sReason       : Receives "" or why it could not be built.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when palOut holds a usable palette.       */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryBuildQuantPalette(IMG_clsBuffer imgIn, int iTableEntries,
                                                    bool bReserve, bool bDither,
                                                    out GIFQ_clsQuantPalette palOut,
                                                    out string sReason)
        {
            GIFQ_clsQuantPalette pal;
            byte[]               arrScratch;
            int                  iPixels;

            /* Fail closed: no palette unless the Into builds one. */
            palOut = null;

            /* The scratch copy, four bytes a pixel, sized by the image. */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;
            try
            {   /* Made here, so no memory for it is a refusal. */
                arrScratch = new byte[iPixels * GIF_CHANNELS];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the scratch copy: refused, saying how large. */
                sReason = "GIF encode: no memory for a " + iPixels.ToString() +
                          "-pixel quantiser scratch copy";
                return(false);
            }

            /* A record of the caller's own, its vectors made by the Into. */
            pal = new GIFQ_clsQuantPalette();

            /* The one implementation, into it. */
            if (!GIF_TryBuildQuantPaletteInto(imgIn, iTableEntries, bReserve, bDither, pal, arrScratch,
                                              out sReason))
            {   /* Refused; the reason stands and no palette is handed back. */
                return(false);
            }

            /* The palette, the caller's now. */
            palOut = pal;

            /* An adaptive palette over the image's opaque colors. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryBuildQuantPaletteInto:                                      */
        /*                                                                    */
        /* GIF_TryBuildQuantPalette's work into the CALLER's palette record,  */
        /* palIo, with the caller's scratch copy, arrScratch -- four bytes a  */
        /* pixel or more, a shorter one refused.  The record's five vectors   */
        /* are kept when each is already                                      */
        /* GIF_PALETTE_ENTRIES bytes or more (cleared first, so a reused      */
        /* record builds exactly what a new one would) and made when missing  */
        /* or short; its lookup stack is left as the caller set it.  So a     */
        /* caller reusing one record allocates nothing here.                  */
        /*                                                                    */
        /* IT PARTITIONS A DESTROYABLE COPY, which is why the scratch buffer  */
        /* exists: GIF_QuantSplitPalette sorts the pixels by color as it      */
        /* goes, and the caller's image must survive intact.  Budget four     */
        /* bytes per source pixel: the copy is allocated for every pixel and  */
        /* only its first part, the drawn ones packed down, is used.          */
        /*                                                                    */
        /* ONLY DRAWN PIXELS GO IN -- every pixel whose alpha is not zero,    */
        /* which is every opaque one once the encoders have refused partial   */
        /* alpha; a direct caller's partly transparent pixels go in too --    */
        /* and that is a departure from gif-h worth stating.  A fully         */
        /* transparent pixel is never drawn, so its color                     */
        /* must not pull a palette entry toward itself -- an image with a     */
        /* large transparent region full of stale black would otherwise spend */
        /* entries representing a color nobody will ever see.  gif-h has no   */
        /* equivalent because it treats alpha as a delta-encoding marker      */
        /* rather than as transparency.                                       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  NOT modified.  Not        */
        /*                     tested for null (it throws                     */
        /*                     NullReferenceException); another shape is      */
        /*                     refused.                                       */
        /*     iTableEntries : Entries the table will carry; a power of two   */
        /*                     from 2 to 256, another refused.                */
        /*     bReserve      : true when index 0 is the transparent index.    */
        /*     bDither       : true builds a palette suited to dithering, by  */
        /*                     pinning the first and last entries to their    */
        /*                     leaves' per-channel extremes.                  */
        /*     palIo         : Receives the palette and its tree.  A null     */
        /*                     record throws ArgumentNullException.  Complete */
        /*                     only when true is returned.                    */
        /*     arrScratch    : The scratch copy, width x height x 4 bytes or  */
        /*                     more; overwritten.                             */
        /*     sReason       : Receives "" or why it could not be built.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when palIo holds a usable palette.        */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryBuildQuantPaletteInto(IMG_clsBuffer imgIn, int iTableEntries,
                                                        bool bReserve, bool bDither,
                                                        GIFQ_clsQuantPalette palIo, byte[] arrScratch,
                                                        out string sReason)
        {
            GIFQ_clsQuantPalette pal;
            int                  iPixels;
            int                  iOpaque;
            int                  iBitDepth;
            int                  iSrc;
            int                  i;

            /* Nothing refused yet. */
            sReason = "";

            if (palIo == null)
            {   /* No record to fill: a caller bug, so it throws. */
                throw new ArgumentNullException("palIo");
            }

            if (imgIn.IMG_iChannels != IMG_clsBuffer.IMG_CHANNELS_RGBA ||
                imgIn.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
            {   /* THE SHAPE IS CHECKED RATHER THAN ASSUMED, because this is   */
                /* public and a caller reaching past                           */
                /* GIF_TryEncode does not get its channel conversion.  Fed a   */
                /* three-channel buffer this function would read past the      */
                /* end of the samples and throw an index exception.  A         */
                /* refusal names the problem; that exception names nothing.    */
                sReason = "GIF encode: the quantiser needs an 8-bit RGBA buffer and was " +
                          "given " + imgIn.IMG_iChannels.ToString() + " channels at " +
                          imgIn.IMG_iBitsPerSample.ToString() + " bits";
                return(false);
            }

            /* The table size checked before the tree is sized by it: outside   */
            /* 2 to GIF_PALETTE_ENTRIES, or not a power of two, it is           */
            /* refused.  Past 256 the depth would reach                         */
            /* 9 and the tree's node numbers run past the 256-entry split       */
            /* vectors.                                                         */
            if (iTableEntries < 2 || iTableEntries > GIF_PALETTE_ENTRIES ||
                (iTableEntries & (iTableEntries - 1)) != 0)
            {   /* A table size the quantiser does not build: refused. */
                sReason = "GIF: invalid native argument or buffer extent";
                return(false);
            }

            /* The image's pixel count, and the table's width in bits. */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;

            /* The depth count starts at the smallest permitted palette. */
            iBitDepth = 1;

            while ((1 << iBitDepth) < iTableEntries)
            {   /* One doubling per iteration, at most seven, from 2 to 256. */
                iBitDepth = iBitDepth + 1;
            }

            if (arrScratch == null || arrScratch.Length < iPixels * GIF_CHANNELS)
            {   /* No scratch, or too short for the image's pixels: refused   */
                /* before the record is touched.                              */
                sReason = "GIF encode: the quantiser's scratch copy must be " +
                          (iPixels * GIF_CHANNELS).ToString() + " bytes or longer";
                return(false);
            }

            /* The channel and split arrays are always full size, gif-h's         */
            /* 256, whatever the table carries; a smaller table's tree reaches    */
            /* only its own entries and nodes, below its entry count.  The        */
            /* caller's record: each vector kept and cleared when long enough,    */
            /* made when not, so every entry starts at zero as a new one would.   */
            pal = palIo;

            pal.GIFQ_iBitDepth  = iBitDepth;
            pal.GIFQ_iEntries   = iTableEntries;
            pal.GIFQ_arrRed        = Gif_ClearedPaletteVector(pal.GIFQ_arrRed);
            pal.GIFQ_arrGreen      = Gif_ClearedPaletteVector(pal.GIFQ_arrGreen);
            pal.GIFQ_arrBlue       = Gif_ClearedPaletteVector(pal.GIFQ_arrBlue);
            pal.GIFQ_arrSplitElt   = Gif_ClearedPaletteVector(pal.GIFQ_arrSplitElt);
            pal.GIFQ_arrSplitValue = Gif_ClearedPaletteVector(pal.GIFQ_arrSplitValue);

            if (bReserve)
            {   /* Entry 0 is the transparent index and is not a color, so     */
                /* the split must skip it and the search must never pick it.   */
                pal.GIFQ_iFirstEntry = 1;
            }
            else
            {   /* Every entry is a color. */
                pal.GIFQ_iFirstEntry = 0;
            }

            /* Copy the DRAWN pixels into the destroyable buffer, compacting   */
            /* as we go so the split never sees a pixel that is not drawn.     */
            iOpaque = 0;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration. */
                iSrc = i * GIF_CHANNELS;

                if (imgIn.IMG_arrSamples8[iSrc + 3] == 0)
                {   /* Fully transparent: contributes no color. */
                    continue;
                }

                /* A drawn pixel, packed down over any holes before it. */
                arrScratch[(iOpaque * 4)]     = imgIn.IMG_arrSamples8[iSrc];
                arrScratch[(iOpaque * 4) + 1] = imgIn.IMG_arrSamples8[iSrc + 1];
                arrScratch[(iOpaque * 4) + 2] = imgIn.IMG_arrSamples8[iSrc + 2];
                arrScratch[(iOpaque * 4) + 3] = imgIn.IMG_arrSamples8[iSrc + 3];

                /* The live scratch prefix advanced past this copied pixel. */
                iOpaque = iOpaque + 1;
            }

            if (iOpaque < 1)
            {   /* Every pixel is transparent, so there is no color to           */
                /* quantise.  Not an error -- the palette is simply unused,      */
                /* and every pixel names the hole when an index is reserved;     */
                /* without reservation there is no hole marker for the mapping   */
                /* to emit.  The record stands as set above, every entry zero.   */

                /* A palette of nothing, for an image of nothing visible. */
                return(true);
            }

            /* The whole of it starts at the root, node 1. */
            GIF_QuantSplitPalette(arrScratch, 0, iOpaque, 1, 0, bDither, pal);

            if (bReserve)
            {   /* Match gif-h in pinning the reserved node's split to a red    */
                /* axis at zero, and its color to black.  The color is          */
                /* never drawn -- the transparent index is not rendered -- so   */
                /* this is about the file being predictable rather than about   */
                /* what it looks like.                                          */
                pal.GIFQ_arrSplitElt[iTableEntries / 2]   = 0;
                pal.GIFQ_arrSplitValue[iTableEntries / 2] = 0;

                pal.GIFQ_arrRed[0]   = 0;
                pal.GIFQ_arrGreen[0] = 0;
                pal.GIFQ_arrBlue[0]  = 0;
            }

            /* The caller's record holds the complete tree. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_ClearedPaletteVector:                                          */
        /*                                                                    */
        /* One of a palette record's five vectors, ready for a build: the     */
        /* caller's own when it is GIF_PALETTE_ENTRIES bytes or more, its     */
        /* first GIF_PALETTE_ENTRIES cleared, so a reused record starts as a  */
        /* new one would; a new vector when it is missing or short.  The      */
        /* build reads and writes only the first GIF_PALETTE_ENTRIES, so a    */
        /* longer vector's tail is left alone.                                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrVector : The record's vector, or null.                      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]    : the vector to store back in the record.            */
        /*--------------------------------------------------------------------*/

        private static byte[] Gif_ClearedPaletteVector(byte[] arrVector)
        {
            if (arrVector == null || arrVector.Length < GIF_PALETTE_ENTRIES)
            {   /* Missing or short: a new one, zero throughout. */
                return(new byte[GIF_PALETTE_ENTRIES]);
            }

            /* Long enough: kept, its working part zeroed. */
            Array.Clear(arrVector, 0, GIF_PALETTE_ENTRIES);
            return(arrVector);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_QuantiseThreshold:                                             */
        /*                                                                    */
        /* Maps drawn pixels through the approximate palette lookup, with no  */
        /* dithering.                                                         */
        /*                                                                    */
        /* THE PLAIN CHOICE, AND THE RIGHT DEFAULT.  Each pixel is decided on */
        /* its own, so flat regions stay flat and a gradient bands.  That is  */
        /* the trade dithering reverses, and which one a caller wants depends */
        /* on their picture -- which is why GIFOPT_bDither exists and is off  */
        /* by default, the same call BMPOPT_bRleCompress makes.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  Not modified.             */
        /*     palIn         : The palette to map into.  Neither it, imgIn,   */
        /*                     nor either one's shape is tested here; a null  */
        /*                     throws.                                        */
        /*     arrIndicesOut : Receives one palette index per pixel.  Must    */
        /*                     already be the pixel count in length -- a      */
        /*                     shorter one throws.                            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void          : arrIndicesOut is the output.                   */
        /*--------------------------------------------------------------------*/

        public static void GIF_QuantiseThreshold(IMG_clsBuffer imgIn, GIFQ_clsQuantPalette palIn,
                                                 byte[] arrIndicesOut)
        {
            /* The one implementation, the indices from the array's start. */
            Gif_QuantiseThresholdAt(imgIn, palIn, arrIndicesOut, 0);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_QuantiseThresholdAt:                                           */
        /*                                                                    */
        /* GIF_QuantiseThreshold's work with the indices written from         */
        /* iIndexBase in arrIndicesOut, so a frame of one shared index buffer */
        /* (frame i at i x the canvas's pixels) is mapped where it lies.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  Not modified.             */
        /*     palIn         : The palette to map into.                       */
        /*     arrIndicesOut : Receives one palette index per pixel.          */
        /*     iIndexBase    : Where in arrIndicesOut the first one goes.     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void          : arrIndicesOut is the output.                   */
        /*--------------------------------------------------------------------*/

        private static void Gif_QuantiseThresholdAt(IMG_clsBuffer imgIn, GIFQ_clsQuantPalette palIn,
                                                    byte[] arrIndicesOut, int iIndexBase)
        {
            int iPixels;
            int iBestInd;
            int iBestDiff;
            int iSrc;
            int i;

            /* The whole image, in reading order. */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, four samples each. */
                iSrc = i * GIF_CHANNELS;

                if (palIn.GIFQ_iFirstEntry > 0 && imgIn.IMG_arrSamples8[iSrc + 3] == 0)
                {   /* Fully transparent: it names the reserved index and its   */
                    /* color plays no part.                                     */
                    arrIndicesOut[iIndexBase + i] = 0;
                    continue;
                }

                /* Any real distance beats the starting best, so the search   */
                /* always answers, starting from the first usable entry.      */
                iBestInd  = palIn.GIFQ_iFirstEntry;
                iBestDiff = GIF_QUANT_WORST_DIFF;

                GIF_FindClosestPaletteColor(palIn, (int)imgIn.IMG_arrSamples8[iSrc],
                                            (int)imgIn.IMG_arrSamples8[iSrc + 1],
                                            (int)imgIn.IMG_arrSamples8[iSrc + 2],
                                            ref iBestInd, ref iBestDiff, 1);

                /* The index is at most 255 by the table's size. */
                arrIndicesOut[iIndexBase + i] = (byte)iBestInd;
            }
        }

        /*---------------------------------------------------------------------*/
        /* GIF_QuantiseDither:                                                 */
        /*                                                                     */
        /* Maps an image onto a palette with Floyd-Steinberg error diffusion.  */
        /* THE ALLOCATING FORM, kept for every existing caller: the error      */
        /* buffer (four ints a pixel) is made here and GIF_QuantiseDitherInto, */
        /* the one implementation, does the work.  NOT A TRY FUNCTION, AND     */
        /* THAT BUFFER IS SIZED BY THE IMAGE: an out-of-memory for it is       */
        /* thrown to the caller.  GIF_TryQuantiseFrames catches it around this */
        /* call and answers false; GIF_TryQuantiseToPalette makes its error    */
        /* buffer itself and calls GIF_QuantiseDitherInto instead.             */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn         : Source, 8-bit RGBA.  Not modified.              */
        /*     palIn         : The palette to map into.                        */
        /*     arrIndicesOut : Receives one palette index per pixel.           */
        /*     None of the three is tested here.                               */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void          : arrIndicesOut is the output.                    */
        /*---------------------------------------------------------------------*/

        public static void GIF_QuantiseDither(IMG_clsBuffer imgIn, GIFQ_clsQuantPalette palIn,
                                              byte[] arrIndicesOut)
        {
            int[] arrQuant;

            /* The error buffer, four ints a pixel; its out-of-memory is   */
            /* the caller's to catch, as the header says.                  */
            arrQuant = new int[imgIn.IMG_iWidth * imgIn.IMG_iHeight * GIF_CHANNELS];

            /* The one implementation, into it. */
            GIF_QuantiseDitherInto(imgIn, palIn, arrIndicesOut, arrQuant);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_QuantiseDitherInto:                                            */
        /*                                                                    */
        /* Maps every pixel to a palette entry, diffusing each pixel's        */
        /* rounding error into its neighbours -- Floyd-Steinberg.             */
        /*                                                                    */
        /* THE WORKING BUFFER HOLDS EACH CHANNEL SCALED BY 256, preserving    */
        /* sub-count precision at eight bits.  The error pushed into a        */
        /* neighbour can include fractions of one color count, and            */
        /* accumulating those fractions is the point; rounding each to a      */
        /* whole count as it was stored would discard the sub-count part of   */
        /* those corrections.                                                 */
        /*                                                                    */
        /* THE FOUR WEIGHTS ARE FLOYD AND STEINBERG'S, and they are pushed    */
        /* toward the intended FORWARD neighbours -- right and the three      */
        /* below.  They are aimed by flat pixel index, as the source aims     */
        /* them, so at a row's ends they wrap onto other rows                 */
        /* (GIF_DiffuseError's header says where); at a width of one the      */
        /* lower-left share lands back on the pixel just decided, whose index */
        /* is already written, so it changes only a working value nothing     */
        /* reads again.                                                       */
        /*                                                                    */
        /*     . . . . . . . . . . . . . . . . . . *  7                       */
        /*     . . . . . . . . . . . . . . . 3   5   1     (all over 16)      */
        /*                                                                    */
        /* THE CLAMP IS TWO-SIDED, AND ONLY ITS FLOOR IS GIF-H'S.  Each       */
        /* accumulation is floored at zero, as the source floors it, so a     */
        /* channel can never go negative; and it is held at                   */
        /* GIF_DITHER_CEILING above, where the source has no cap at all.      */
        /* Ordinary dithering never reaches the ceiling -- it overshoots 255  */
        /* by at most one pixel's error -- so such an image dithers exactly   */
        /* as the source dithers it.  The ceiling binds only when the palette */
        /* cannot pay a channel's error back (no entry bright enough in it):  */
        /* there the source's value grows on every pixel of a flat run, past  */
        /* any search's starting distance and, past an int's range, round to  */
        /* a negative.  A wanted color above 255 is handed to the search,     */
        /* which clamps it into range, so a channel past 255 is measured from */
        /* 255 and the entries brightest in that channel win it.              */
        /*                                                                    */
        /* THE ERROR BUFFER IS THE CALLER's, aiWork, four ints a pixel or     */
        /* more (only that many are used), so this allocates nothing; it      */
        /* comes after the indices.  Not a Try function: a missing or short   */
        /* buffer is a caller bug and throws, as a null argument does         */
        /* throughout this library.                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  Not modified.  Not        */
        /*                     tested: a null image throws.                   */
        /*     palIn         : The palette to map into.  Best built with      */
        /*                     bDither true, so the extremes are present and  */
        /*                     the error stays small; any other palette still */
        /*                     maps every pixel to an entry by the            */
        /*                     approximate search, the error it cannot pay    */
        /*                     back held at the ceiling.                      */
        /*     arrIndicesOut : Receives one palette index per pixel.          */
        /*     aiWork        : The error buffer, width x height x 4 ints or   */
        /*                     more; overwritten.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void          : arrIndicesOut is the output.                   */
        /*--------------------------------------------------------------------*/

        public static void GIF_QuantiseDitherInto(IMG_clsBuffer imgIn, GIFQ_clsQuantPalette palIn,
                                                  byte[] arrIndicesOut, int[] aiWork)
        {
            /* The one implementation, the indices from the array's start. */
            Gif_QuantiseDitherAt(imgIn, palIn, arrIndicesOut, 0, aiWork);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_QuantiseDitherAt:                                              */
        /*                                                                    */
        /* GIF_QuantiseDitherInto's work with the indices written from        */
        /* iIndexBase in arrIndicesOut, so a frame of one shared index buffer */
        /* (frame i at i x the canvas's pixels) is mapped where it lies; the  */
        /* error buffer is still this frame's alone, from index 0, so no      */
        /* error crosses into another frame.                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  Not modified.             */
        /*     palIn         : The palette to map into.                       */
        /*     arrIndicesOut : Receives one palette index per pixel.          */
        /*     iIndexBase    : Where in arrIndicesOut the first one goes.     */
        /*     aiWork        : The error buffer, width x height x 4 ints or   */
        /*                     more; overwritten.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void          : arrIndicesOut is the output.                   */
        /*--------------------------------------------------------------------*/

        private static void Gif_QuantiseDitherAt(IMG_clsBuffer imgIn, GIFQ_clsQuantPalette palIn,
                                                 byte[] arrIndicesOut, int iIndexBase, int[] aiWork)
        {
            int   iPixels;
            int   iWidth;
            int   iHeight;
            int   iWantRed;
            int   iWantGreen;
            int   iWantBlue;
            int   iBestInd;
            int   iBestDiff;
            int   iRedErr;
            int   iGreenErr;
            int   iBlueErr;
            int   iHere;
            int   iX;
            int   iY;
            int   i;

            /* The geometry, and the fixed-point working copy of the image. */
            iWidth  = imgIn.IMG_iWidth;
            iHeight = imgIn.IMG_iHeight;
            iPixels = iWidth * iHeight;

            if (aiWork == null)
            {   /* No error buffer: a caller bug, so it throws. */
                throw new ArgumentNullException("aiWork");
            }

            if (aiWork.Length < iPixels * GIF_CHANNELS)
            {   /* Too short for the image: a caller bug, so it throws. */
                throw new ArgumentException("the error buffer needs " + (iPixels * GIF_CHANNELS).ToString() +
                                            " ints", "aiWork");
            }

            for (i = 0; i < (iPixels * GIF_CHANNELS); i++)
            {   /* One sample per iteration, alpha too, scaled up so sub-count   */
                /* error survives.                                               */
                aiWork[i] = (int)imgIn.IMG_arrSamples8[i] * GIF_DITHER_SCALE;
            }

            for (iY = 0; iY < iHeight; iY++)
            {   /* One row per iteration, top to bottom, because the error   */
                /* is diffused downward and normally lands on undecided      */
                /* pixels.                                                   */
                for (iX = 0; iX < iWidth; iX++)
                {   /* One pixel per iteration, left to right, for the same   */
                    /* reason.                                                */
                    iHere = ((iY * iWidth) + iX) * GIF_CHANNELS;

                    if (palIn.GIFQ_iFirstEntry > 0 &&
                        imgIn.IMG_arrSamples8[iHere + 3] == 0)
                    {   /* Fully transparent: it names the reserved index,    */
                        /* and NO ERROR IS DIFFUSED FROM IT -- there was no   */
                        /* rounding, because nothing was drawn.  Diffusing    */
                        /* from an invisible pixel would smear a color        */
                        /* nobody chose into the pixels around a hole.        */
                        arrIndicesOut[iIndexBase + (iY * iWidth) + iX] = 0;
                        continue;
                    }

                    /* Round to nearest on the way back down to color counts.    */
                    /* Every working sum lies in 0..GIF_DITHER_CEILING           */
                    /* (GIF_DiffuseError holds it there), so this cannot wrap.   */
                    iWantRed   = (aiWork[iHere] + (GIF_DITHER_SCALE / 2)) /
                                 GIF_DITHER_SCALE;
                    iWantGreen = (aiWork[iHere + 1] + (GIF_DITHER_SCALE / 2)) /
                                 GIF_DITHER_SCALE;
                    iWantBlue  = (aiWork[iHere + 2] + (GIF_DITHER_SCALE / 2)) /
                                 GIF_DITHER_SCALE;

                    /* Any real distance beats the starting best, so the search   */
                    /* always answers, starting from the first usable entry.      */
                    iBestInd  = palIn.GIFQ_iFirstEntry;
                    iBestDiff = GIF_QUANT_WORST_DIFF;

                    GIF_FindClosestPaletteColor(palIn, iWantRed, iWantGreen, iWantBlue,
                                                ref iBestInd, ref iBestDiff, 1);

                    /* The error is the difference between what was wanted at   */
                    /* full precision and what the palette could give.          */
                    iRedErr   = aiWork[iHere] -
                                ((int)palIn.GIFQ_arrRed[iBestInd] * GIF_DITHER_SCALE);
                    iGreenErr = aiWork[iHere + 1] -
                                ((int)palIn.GIFQ_arrGreen[iBestInd] * GIF_DITHER_SCALE);
                    iBlueErr  = aiWork[iHere + 2] -
                                ((int)palIn.GIFQ_arrBlue[iBestInd] * GIF_DITHER_SCALE);

                    /* The pixel is decided. */
                    arrIndicesOut[iIndexBase + (iY * iWidth) + iX] = (byte)iBestInd;

                    /* The four shares of its error; GIF_DiffuseError's header   */
                    /* says where the ones at a row's ends land.  First the      */
                    /* right-hand neighbour's seven sixteenths.                  */
                    GIF_DiffuseError(aiWork, iPixels, (iY * iWidth) + iX + 1,
                                     iRedErr, iGreenErr, iBlueErr, 7);

                    /* The lower-left neighbour's three. */
                    GIF_DiffuseError(aiWork, iPixels,
                                     (iY * iWidth) + iWidth + iX - 1,
                                     iRedErr, iGreenErr, iBlueErr, 3);

                    /* The neighbour directly below, five. */
                    GIF_DiffuseError(aiWork, iPixels, (iY * iWidth) + iWidth + iX,
                                     iRedErr, iGreenErr, iBlueErr, 5);

                    /* And the lower-right neighbour's one. */
                    GIF_DiffuseError(aiWork, iPixels, (iY * iWidth) + iWidth + iX + 1,
                                     iRedErr, iGreenErr, iBlueErr, 1);
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_DiffuseError:                                                  */
        /*                                                                    */
        /* Adds a weighted share of one pixel's quantisation error into a     */
        /* later pixel's working value.                                       */
        /*                                                                    */
        /* THE BOUNDS TEST IS ONLY AN UPPER ONE, matching the source, and the */
        /* consequence is worth knowing: a share aimed past a row's end is    */
        /* not discarded.  From the LAST pixel in a row, the right and        */
        /* lower-right shares land on the first pixels of the next two rows;  */
        /* from the FIRST pixel, the lower-left share lands on the last pixel */
        /* of its own row -- at a width of one, the pixel just decided.  That */
        /* differs from a textbook Floyd-Steinberg, and not only by those     */
        /* shares: the pixels they land on carry them on in their own errors. */
        /*                                                                    */
        /* EACH CHANNEL'S NEW VALUE IS HELD TO 0 .. GIF_DITHER_CEILING, and   */
        /* is worked out in a long.  The floor is the source's one-sided      */
        /* clamp -- a share never takes a channel below zero -- and the       */
        /* ceiling is this file's (GIF_QuantiseDitherInto's header says when  */
        /* it binds).  Below the ceiling the result is exactly the source's,  */
        /* whose truncating division this keeps; the long only means no       */
        /* argument -- an error or a weight far past what the dither hands    */
        /* over, from a direct call -- can wrap the product or the sum.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrQuantIo : The scaled working buffer, four ints a pixel.     */
        /*                  Not tested: a null or short buffer throws.        */
        /*     iPixels    : Total pixel count, the upper bound.               */
        /*     iTarget    : Which pixel receives the share.  A negative one   */
        /*                  is not checked here -- the runtime throws.        */
        /*     iRedErr    : The whole red error being diffused.               */
        /*     iGreenErr  : The whole green error.                            */
        /*     iBlueErr   : The whole blue error.                             */
        /*     iWeight    : This neighbour's share, out of sixteen.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void       : arrQuantIo is modified in place.                  */
        /*--------------------------------------------------------------------*/

        public static void GIF_DiffuseError(int[] arrQuantIo, int iPixels, int iTarget,
                                            int iRedErr, int iGreenErr, int iBlueErr,
                                            int iWeight)
        {
            int  iAt;
            long lValue;

            if (iTarget >= iPixels)
            {   /* Off the end of the image; there is nothing to receive it. */
                return;
            }

            /* The target's first sample in the working copy. */
            iAt = iTarget * GIF_CHANNELS;

            /* RED: the channel plus its share, the share truncated toward     */
            /* zero as the source's integer division truncates it, then held   */
            /* to the floor and the ceiling this function's header names.      */
            lValue = (long)arrQuantIo[iAt] + (((long)iRedErr * iWeight) / 16);

            if (lValue < 0)
            {   /* The share would drive this channel negative: floored. */
                lValue = 0;
            }
            else if (lValue > GIF_DITHER_CEILING)
            {   /* Error the palette cannot pay back: held at the ceiling. */
                lValue = GIF_DITHER_CEILING;
            }

            /* Red takes its share; green and blue follow the same shape. */
            arrQuantIo[iAt] = (int)lValue;

            /* GREEN, the same way. */
            lValue = (long)arrQuantIo[iAt + 1] + (((long)iGreenErr * iWeight) / 16);

            if (lValue < 0)
            {   /* The share would drive this channel negative: floored. */
                lValue = 0;
            }
            else if (lValue > GIF_DITHER_CEILING)
            {   /* Error the palette cannot pay back: held at the ceiling. */
                lValue = GIF_DITHER_CEILING;
            }

            /* Green takes its share. */
            arrQuantIo[iAt + 1] = (int)lValue;

            /* BLUE, the same way. */
            lValue = (long)arrQuantIo[iAt + 2] + (((long)iBlueErr * iWeight) / 16);

            if (lValue < 0)
            {   /* The share would drive this channel negative: floored. */
                lValue = 0;
            }
            else if (lValue > GIF_DITHER_CEILING)
            {   /* Error the palette cannot pay back: held at the ceiling. */
                lValue = GIF_DITHER_CEILING;
            }

            /* Blue takes its share; alpha is never touched. */
            arrQuantIo[iAt + 2] = (int)lValue;
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryQuantiseToPalette:                                          */
        /*                                                                    */
        /* The whole quantisation path in one call: build an adaptive palette */
        /* for the image, then map every pixel into it.  THE ALLOCATING FORM, */
        /* kept for every existing caller: the quantiser's scratch copy, then */
        /* the index array and (dithering) the error buffer are made here --  */
        /* each sized by the image, so no memory for one is answered false,   */
        /* each in its own words -- and GIF_TryQuantiseToPaletteInto, the one */
        /* implementation, does the work with them.                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  Not modified.  Not        */
        /*                     tested: a null image throws.                   */
        /*     iTableEntries : Entries the table will carry.                  */
        /*     bReserve      : true when index 0 is the transparent index.    */
        /*     bDither       : true applies Floyd-Steinberg.                  */
        /*     arrTableOut   : Receives the wire-form color table.            */
        /*     arrIndicesOut : Receives one index per pixel.                  */
        /*     sReason       : Receives "" or why it was refused.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when the image was quantised.             */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryQuantiseToPalette(IMG_clsBuffer imgIn, int iTableEntries,
                                                    bool bReserve, bool bDither,
                                                    out byte[] arrTableOut,
                                                    out byte[] arrIndicesOut,
                                                    out string sReason)
        {
            byte[] arrScratch;
            byte[] arrIndices;
            byte[] arrTable;
            int[]  arrQuant;
            int    iPixels;

            /* Fail closed: nothing handed back until both are ready. */
            arrTableOut   = null;
            arrIndicesOut = null;
            arrTable      = null;

            /* The quantiser's scratch copy, four bytes a pixel. */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;
            try
            {   /* Sized by the image, so no memory for it is a refusal. */
                arrScratch = new byte[iPixels * GIF_CHANNELS];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the scratch copy: refused, saying how large.   */
                /* No memory for the table is the runtime's, thrown.            */
                sReason = "GIF encode: no memory for a " + iPixels.ToString() +
                          "-pixel quantiser scratch copy";
                return(false);
            }

            try
            {   /* The index array and, when dithering, the error buffer:   */
                /* both sized by the image, so no memory for either is a    */
                /* refusal.                                                 */
                arrIndices = new byte[iPixels];
                arrQuant   = null;
                if (bDither)
                {   /* Dithering: four error ints a pixel. */
                    arrQuant = new int[iPixels * GIF_CHANNELS];
                }
            }
            catch (OutOfMemoryException)
            {   /* No memory for the mapping: refused, the image named. */
                sReason = "GIF encode: no memory to map a " + imgIn.IMG_iWidth.ToString() +
                          "x" + imgIn.IMG_iHeight.ToString() + " image to its palette";
                return(false);
            }

            /* The wire table, exactly the table's size -- small, so made      */
            /* outside the catches above: an out-of-memory for it is thrown.   */
            arrTable = new byte[iTableEntries * GIF_RGB_STRIDE];

            /* The one implementation, with them; the palette record and the   */
            /* lookup stack this thread's own (the nulls).                     */
            if (!GIF_TryQuantiseToPaletteInto(imgIn, iTableEntries, bReserve, bDither, arrTable, arrIndices,
                                              arrScratch, arrQuant, null, null, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* The table and the index array, the caller's now. */
            arrTableOut   = arrTable;
            arrIndicesOut = arrIndices;

            /* An adaptive palette and the image mapped into it. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryQuantiseToPaletteInto:                                      */
        /*                                                                    */
        /* GIF_TryQuantiseToPalette's work with the CALLER's buffers, in this */
        /* order: the wire table (entries x 3 bytes or more), the             */
        /* index array (a byte a pixel or more), the quantiser's scratch copy */
        /* (four bytes a pixel or more), the error buffer (four ints a pixel  */
        /* or more, used only when dithering, null allowed otherwise), then   */
        /* the two small fixed tables -- the palette record and the lookup    */
        /* stack, GIF_QUANT_SEARCH_INTS ints -- each                          */
        /* null to use this thread's own, made once.  Each short buffer is    */
        /* refused; nothing is allocated here past a thread's first call.     */
        /* The lookup stack is shared through the record's two bases, the     */
        /* node numbers first, then the distances.                            */
        /*                                                                    */
        /* THE PALETTE IS BUILT DIFFERENTLY DEPENDING ON bDither, which is    */
        /* easy to miss and matters.  Dithering does not merely change the    */
        /* MAPPING pass -- it changes the palette itself, because the split   */
        /* pins the first and last real entries to their leaves' per-channel  */
        /* extremes when it knows error will be diffused.  Building a plain   */
        /* palette and then dithering into it produces the accumulation       */
        /* artefacts that pinning exists to prevent, so the flag is passed to */
        /* both halves and not just the second.                               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : Source, 8-bit RGBA.  Not modified.  Not        */
        /*                     tested: a null image throws.                   */
        /*     iTableEntries : Entries the table will carry.                  */
        /*     bReserve      : true when index 0 is the transparent index.    */
        /*     bDither       : true applies Floyd-Steinberg, and builds the   */
        /*                     palette to suit it.                            */
        /*     arrTable      : Receives the wire-form color table, entries x  */
        /*                     3 bytes; the bytes past them left alone.       */
        /*     arrIndices    : Receives one index per pixel.                  */
        /*     arrScratch    : The quantiser's scratch copy; overwritten.     */
        /*     aiWork        : The error buffer, or null when not dithering.  */
        /*     palIo         : The palette record to build into, or null for  */
        /*                     this thread's own.                             */
        /*     aiSearch      : The lookup stack, or null for this thread's    */
        /*                     own.                                           */
        /*     sReason       : Receives "" or why it was refused.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when the image was quantised.             */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryQuantiseToPaletteInto(IMG_clsBuffer imgIn, int iTableEntries,
                                                        bool bReserve, bool bDither, byte[] arrTable,
                                                        byte[] arrIndices, byte[] arrScratch, int[] aiWork,
                                                        GIFQ_clsQuantPalette palIo, int[] aiSearch,
                                                        out string sReason)
        {
            GIFQ_clsQuantPalette pal;
            int                  iPixels;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            if (bReserve && iTableEntries < 2)
            {   /* Reserving an index out of a table this small would leave   */
                /* no color at all.  Not reachable through GIF_TryEncode,     */
                /* whose table is at least two, but this is public.           */
                sReason = "GIF encode: a reserved transparent index needs a table of at " +
                          "least two entries";
                return(false);
            }

            /* The index array, and the error buffer when dithering, must   */
            /* hold the image before any work is done.                      */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;
            if (arrIndices == null || arrIndices.Length < iPixels ||
                (bDither && (aiWork == null || aiWork.Length < iPixels * GIF_CHANNELS)))
            {   /* A mapping buffer missing or too short: refused. */
                sReason = "GIF encode: the index array must be " + iPixels.ToString() +
                          " bytes or longer, and a dithered map's error buffer " +
                          (iPixels * GIF_CHANNELS).ToString() + " ints or longer";
                return(false);
            }

            if (arrTable == null || arrTable.Length < iTableEntries * GIF_RGB_STRIDE ||
                (aiSearch != null && aiSearch.Length < GIF_QUANT_SEARCH_INTS))
            {   /* The table, or a given lookup stack, missing or short. */
                sReason = "GIF encode: the color table needs " + (iTableEntries * GIF_RGB_STRIDE).ToString() +
                          " bytes and the quantiser's lookup stack " + GIF_QUANT_SEARCH_INTS.ToString() + " ints";
                return(false);
            }

            /* The two small fixed tables: the caller's, or this thread's   */
            /* own, made on its first quantised image.                      */
            if (palIo == null)
            {   /* No caller record: this thread's. */
                if (Gif_palQuant == null)
                {   /* This thread's first: made now, its vectors by the build. */
                    Gif_palQuant = new GIFQ_clsQuantPalette();
                }
                palIo = Gif_palQuant;
            }

            if (aiSearch == null)
            {   /* No caller stack: this thread's. */
                if (Gif_aiQuantSearch == null)
                {   /* This thread's first: made now. */
                    Gif_aiQuantSearch = new int[GIF_QUANT_SEARCH_INTS];
                }
                aiSearch = Gif_aiQuantSearch;
            }

            /* The lookup stack's two halves in the one array, the record's   */
            /* bases saying where each starts (the record's header).          */
            palIo.GIFQ_arrSearchNode   = aiSearch;
            palIo.GIFQ_iSearchNodeBase = 0;
            palIo.GIFQ_arrSearchDist   = aiSearch;
            palIo.GIFQ_iSearchDistBase = GIF_QUANT_STACK_DEPTH;

            if (!GIF_TryBuildQuantPaletteInto(imgIn, iTableEntries, bReserve, bDither, palIo, arrScratch,
                                              out sReason))
            {   /* The palette builder declined; it says why. */
                return(false);
            }

            /* The record now holds the palette and its tree. */
            pal = palIo;

            if (bDither)
            {   /* Diffuse each pixel's error into its undecided neighbours. */
                GIF_QuantiseDitherInto(imgIn, pal, arrIndices, aiWork);
            }
            else
            {   /* Decide every pixel on its own. */
                GIF_QuantiseThreshold(imgIn, pal, arrIndices);
            }

            /* The wire table into the caller's array (checked above). */
            GIF_TryFillQuantTable(pal, iTableEntries, arrTable);

            /* An adaptive palette and the image mapped into it. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_BuildQuantTable:                                               */
        /*                                                                    */
        /* Flattens a GIFQ_clsQuantPalette into the wire form the color table */
        /* writer wants: three bytes an entry, red then green then blue.      */
        /* THE ALLOCATING FORM, kept for every existing caller: the table is  */
        /* made here at exactly its size, and GIF_TryFillQuantTable, the one  */
        /* implementation, fills it.                                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     palIn         : The palette to flatten.                        */
        /*     iTableEntries : How many entries the table carries.            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]        : iTableEntries * 3 bytes, ready to write.  The  */
        /*                     palette and the count are not tested here, and */
        /*                     an out-of-memory is the caller's.              */
        /*--------------------------------------------------------------------*/

        public static byte[] GIF_BuildQuantTable(GIFQ_clsQuantPalette palIn, int iTableEntries)
        {
            byte[] arrTable;

            /* Exactly the table's size on the wire. */
            arrTable = new byte[iTableEntries * GIF_RGB_STRIDE];

            /* The one implementation; the table is always long enough. */
            GIF_TryFillQuantTable(palIn, iTableEntries, arrTable);

            /* The flattened table, the caller's to write. */
            return(arrTable);
        }

        /*---------------------------------------------------------------------*/
        /* GIF_TryFillQuantTable:                                              */
        /*                                                                     */
        /* GIF_BuildQuantTable's work into the CALLER's table: entries x 3     */
        /* bytes or more, the bytes past them                                  */
        /* left alone, a shorter or missing table refused.                     */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     palIn         : The palette to flatten.  Neither a null palette */
        /*                     nor a count past its tables is checked here --  */
        /*                     the runtime throws.                             */
        /*     iTableEntries : How many entries the table carries.             */
        /*     arrTable      : Receives iTableEntries * 3 bytes.               */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool          : true when the table was filled; false when it   */
        /*                     is null or shorter than the entries need.       */
        /*---------------------------------------------------------------------*/

        public static bool GIF_TryFillQuantTable(GIFQ_clsQuantPalette palIn, int iTableEntries, byte[] arrTable)
        {
            int i;

            if (arrTable == null || arrTable.Length < iTableEntries * GIF_RGB_STRIDE)
            {   /* No table, or one shorter than the entries need. */
                return(false);
            }

            for (i = 0; i < iTableEntries; i++)
            {   /* One entry per iteration. */
                arrTable[(i * GIF_RGB_STRIDE)]     = palIn.GIFQ_arrRed[i];
                arrTable[(i * GIF_RGB_STRIDE) + 1] = palIn.GIFQ_arrGreen[i];
                arrTable[(i * GIF_RGB_STRIDE) + 2] = palIn.GIFQ_arrBlue[i];
            }

            /* The table is filled, the caller's to write. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryEncodeSizes:                                                */
        /*                                                                    */
        /* Checks a picture and options the way GIF_TryEncode does and gives  */
        /* the buffers GIF_TryEncodeInto takes, without encoding: the output  */
        /* bound -- a PROVABLE worst case, every pixel a 12-bit code plus a   */
        /* clear code per dictionary refill, the first clear and the end, a   */
        /* length byte per 255 data bytes, and the signature, screen, table,  */
        /* control extension, image descriptor and trailer -- the RGBA copy a */
        /* 1- to 3-channel source needs (0 for                                */
        /* RGBA), the index array, and the quantiser's scratch and error      */
        /* buffer, which are 0 when the picture's colors fit the table        */
        /* exactly: it reads the picture to count them, with this thread's    */
        /* own small seen-map (made once), so a caller makes those only when  */
        /* they are used.  The small                                          */
        /* fixed tables are not sized here -- they are fixed, carried by a    */
        /* GIFT_clsEncodeTables and the three constant-sized maps.  Every     */
        /* refusal is the encoder's, in its words.                            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn         : The picture.  A null picture throws            */
        /*                     ArgumentNullException.                         */
        /*     optIn         : Encode options, or null for the defaults.      */
        /*     iOutputBytes  : Receives the output bound.                     */
        /*     iIndexBytes   : Receives the index array's bytes.              */
        /*     iRgbaBytes    : Receives the RGBA copy's bytes, 0 for RGBA.    */
        /*     iScratchBytes : Receives the quantiser scratch's bytes, or 0.  */
        /*     iWorkInts     : Receives the error buffer's ints, or 0.        */
        /*     sReason       : Receives "" or why the encode is refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the picture can be encoded and sizes stand.   */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryEncodeSizes(IMG_clsBuffer imgIn, GIFOPT_clsEncodeOptions optIn,
                                              out int iOutputBytes, out int iIndexBytes, out int iRgbaBytes,
                                              out int iScratchBytes, out int iWorkInts, out string sReason)
        {
            GIFOPT_clsEncodeOptions optUse;
            int[]                   aiSeen;
            long                    lPixels;
            long                    lCodes;
            long                    lDataBytes;
            long                    lTotal;
            int                     iTableEntries;
            int                     iMinCodeSize;
            int                     iPerReset;
            int                     iPixels;
            int                     iUsable;
            int                     iCount;
            int                     iChannels;
            int                     iSrc;
            int                     iKey;
            int                     iFound;
            int                     i;
            bool                    bHasHoles;
            bool                    bReserve;
            bool                    bFits;

            /* Fail closed: no sizes unless every check passes. */
            iOutputBytes  = 0;
            iIndexBytes   = 0;
            iRgbaBytes    = 0;
            iScratchBytes = 0;
            iWorkInts     = 0;
            sReason       = "";

            if (imgIn == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("imgIn");
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgIn, out sReason))
            {   /* A malformed buffer; the validator says which field. */
                sReason = "GIF encode: " + sReason;
                return(false);
            }

            if (imgIn.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
            {   /* GIF is palettised eight-bit throughout. */
                sReason = "GIF encode: the source is " + imgIn.IMG_iBitsPerSample.ToString() +
                          "-bit, and GIF carries only 8-bit samples";
                return(false);
            }

            if (imgIn.IMG_iWidth > GIF_MAX_DIMENSION || imgIn.IMG_iHeight > GIF_MAX_DIMENSION)
            {   /* The logical screen fields are unsigned sixteen-bit. */
                sReason = "GIF encode: " + imgIn.IMG_iWidth.ToString() + "x" + imgIn.IMG_iHeight.ToString() +
                          " exceeds the largest screen a GIF can declare, " +
                          GIF_MAX_DIMENSION.ToString() + " per side";
                return(false);
            }

            if (optIn == null)
            {   /* Null options mean the defaults, everywhere in this library. */
                optUse = GIF_DefaultEncodeOptions();
            }
            else
            {   /* The caller's own settings. */
                optUse = optIn;
            }

            if (!GIF_TryResolveTableSize(optUse.GIFOPT_iPaletteSize, out iTableEntries, out sReason))
            {   /* A palette size outside the permitted range. */
                return(false);
            }

            /* The alpha read from the source itself, at its own stride, so   */
            /* no widened copy is needed to make that refusal.                */
            if (!Gif_TryClassifySourceAlpha(imgIn, out bHasHoles, out sReason))
            {   /* Partial alpha, which the format cannot express. */
                return(false);
            }

            if (!GIF_TryResolveTransparency(optUse.GIFOPT_iTransparency, bHasHoles, out bReserve, out sReason))
            {   /* An unknown mode, or "none" asked of an image with holes. */
                return(false);
            }

            /* The output bound: see the header.  First the                 */
            /* pixel count and the table's width in bits, floored at two.   */
            lPixels      = (long)imgIn.IMG_iWidth * (long)imgIn.IMG_iHeight;
            iMinCodeSize = GIF_ENCODE_MIN_WIDTH;

            while ((1 << iMinCodeSize) < iTableEntries)
            {   /* One doubling per iteration, the encode's own width. */
                iMinCodeSize = iMinCodeSize + 1;
            }

            /* Then the bound: the codes a dictionary holds between clears,   */
            /* the worst-case code count, its bytes, and the whole file.      */
            iPerReset  = GIF_LZW_CODE_LIMIT - ((1 << iMinCodeSize) + 2) + 1;
            lCodes     = lPixels + (lPixels / (long)iPerReset) + 4;
            lDataBytes = ((lCodes * 12) + 7) / 8;
            lTotal     = 6 + 7 + ((long)iTableEntries * GIF_RGB_STRIDE) + 8 + 10 + 1 + lDataBytes +
                         ((lDataBytes + GIF_SUB_BLOCK_MAX - 1) / GIF_SUB_BLOCK_MAX) + 1 + 1;

            if (lTotal > (long)int.MaxValue || lPixels * GIF_CHANNELS > (long)int.MaxValue)
            {   /* A worst-case file or a four-byte-a-pixel buffer past an int:   */
                /* refused in one refusal.                                        */
                sReason = "GIF encode: a " + imgIn.IMG_iWidth.ToString() + "x" + imgIn.IMG_iHeight.ToString() +
                          " image's worst-case buffers pass two gigabytes";
                return(false);
            }

            /* Whether the colors fit the table exactly: counted as the   */
            /* exact palette counts them (a transparent pixel names the   */
            /* reserved index and adds no color), stopping at the first   */
            /* color past what the table can hold.                        */
            iPixels   = (int)lPixels;
            iChannels = imgIn.IMG_iChannels;
            iUsable   = iTableEntries;

            if (bReserve)
            {   /* Entry 0 is the transparent index. */
                iUsable = iTableEntries - 1;
            }

            if (Gif_aiSeenMap == null)
            {   /* This thread's first count: its seen-map made now, kept. */
                Gif_aiSeenMap = new int[GIF_EXACT_SEEN_INTS];
            }

            /* The seen-map emptied, no color counted, and the colors   */
            /* assumed to fit until one past the table's room is met.   */
            aiSeen = Gif_aiSeenMap;
            Gif_MapClear(aiSeen, GIF_EXACT_SEEN_SLOTS);
            iCount = 0;
            bFits  = true;

            for (i = 0; i < iPixels && bFits; i++)
            {   /* One pixel per iteration, read at the source's stride. */
                iSrc = i * iChannels;

                if (bReserve && (iChannels == 2 || iChannels == 4) &&
                    imgIn.IMG_arrSamples8[iSrc + iChannels - 1] == 0)
                {   /* Fully transparent: the reserved index, no color. */
                    continue;
                }

                if (iChannels <= 2)
                {   /* Gray: the one value in all three channels. */
                    iKey = ((int)imgIn.IMG_arrSamples8[iSrc] << 16) | ((int)imgIn.IMG_arrSamples8[iSrc] << 8) |
                           (int)imgIn.IMG_arrSamples8[iSrc];
                }
                else
                {   /* Color: red, green, blue. */
                    iKey = ((int)imgIn.IMG_arrSamples8[iSrc] << 16) | ((int)imgIn.IMG_arrSamples8[iSrc + 1] << 8) |
                           (int)imgIn.IMG_arrSamples8[iSrc + 2];
                }

                if (!Gif_MapFind(aiSeen, GIF_EXACT_SEEN_SLOTS, iKey, out iFound))
                {   /* A new color: past the table's room, it does not fit. */
                    if (iCount >= iUsable)
                    {   /* Too many colors: the quantiser's buffers are needed. */
                        bFits = false;
                    }
                    else
                    {   /* Remembered, one more slot taken. */
                        Gif_MapInsert(aiSeen, GIF_EXACT_SEEN_SLOTS, iKey, iCount);
                        iCount = iCount + 1;
                    }
                }
            }

            /* The sizes: the output bound and the index array always. */
            iOutputBytes = (int)lTotal;
            iIndexBytes  = iPixels;

            if (iChannels != IMG_clsBuffer.IMG_CHANNELS_RGBA)
            {   /* A widened copy, four bytes a pixel. */
                iRgbaBytes = iPixels * GIF_CHANNELS;
            }

            if (!bFits)
            {   /* The quantiser's scratch, and the error buffer if dithering. */
                iScratchBytes = iPixels * GIF_CHANNELS;

                if (optUse.GIFOPT_bDither)
                {   /* Four error ints a pixel. */
                    iWorkInts = iPixels * GIF_CHANNELS;
                }
            }

            /* A picture the encoder accepts. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* Gif_TryClassifySourceAlpha:                                         */
        /*                                                                     */
        /* GIF_TryClassifyAlpha read straight from a source of any channel     */
        /* count, in its words: 1 and 3 channels have no alpha (no holes),     */
        /* 2 and 4 carry it last in each pixel.                                */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn        : The source, 8-bit, validated.                    */
        /*     bHasHolesOut : Receives whether any pixel is fully transparent. */
        /*     sReason      : Receives "" or why the alpha is refused.         */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool         : true when every alpha is 0 or 255.               */
        /*---------------------------------------------------------------------*/

        private static bool Gif_TryClassifySourceAlpha(IMG_clsBuffer imgIn, out bool bHasHolesOut,
                                                       out string sReason)
        {
            int iPixels;
            int iAlpha;
            int iStride;
            int i;

            /* No holes and no refusal until a pixel says otherwise; the   */
            /* stride is the source's channel count.                       */
            bHasHolesOut = false;
            sReason      = "";
            iStride      = imgIn.IMG_iChannels;

            if (iStride != 2 && iStride != 4)
            {   /* No alpha channel: every pixel is opaque. */
                return(true);
            }

            /* Every pixel, in reading order. */
            iPixels = imgIn.IMG_iWidth * imgIn.IMG_iHeight;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, reading only its alpha sample. */
                iAlpha = (int)imgIn.IMG_arrSamples8[(i * iStride) + iStride - 1];

                if (iAlpha == 0)
                {   /* Fully transparent: this image needs an index reserved. */
                    bHasHolesOut = true;
                }
                else if (iAlpha != IMG_clsBuffer.IMG_OPAQUE_8)
                {   /* Partial alpha: GIF_TryClassifyAlpha's refusal. */
                    sReason = "GIF encode: pixel (" + (i % imgIn.IMG_iWidth).ToString() + ", " +
                              (i / imgIn.IMG_iWidth).ToString() + ") has alpha " + iAlpha.ToString() +
                              ", and GIF carries only fully opaque or fully transparent pixels";
                    return(false);
                }
            }

            /* Every alpha is 0 or 255. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryEncodeInto:                                                 */
        /*                                                                    */
        /* GIF_TryEncode's work into the CALLER's buffers: the file into      */
        /* arrOut's window, from                                              */
        /* iOutOffset for at most iOutCapacity bytes, through a writer that   */
        /* never grows (BYTEW_OverWindow), so nothing outside the window is   */
        /* touched -- GIF_TryEncodeSizes' bound always suffices, and a file   */
        /* that does not fit is refused with bOverflow set.  arrRgba takes a  */
        /* 1- to 3-channel source's widened copy (null for RGBA); arrIndices  */
        /* the indices; arrScratch and aiWork the quantiser's buffers, needed */
        /* only when the Sizes call reported them (null otherwise).  Then the */
        /* small fixed tables, each null to use this thread's own (made once  */
        /* per thread): tblsIo the wire table, the quantiser's palette record */
        /* and the LZW pending sub-block (one GIFT_clsEncodeTables); aiSeen   */
        /* the exact palette's colors-seen map,                               */
        /* aiDictionary the LZW string table and aiSearch the quantiser's     */
        /* lookup stack.  Each is the size stated or longer.  NOTHING IS      */
        /* ALLOCATED HERE but the small per-call records (the widened view,   */
        /* the writer, the LZW state) and, on a thread's first use, the       */
        /* tables a null stands for.                                          */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn        : The picture.  A null picture throws             */
        /*                    ArgumentNullException, from GIF_TryEncodeSizes  */
        /*                   .                                                */
        /*     optIn        : Encode options, or null for the defaults.       */
        /*     arrRgba      : The widened copy, or null for an RGBA source.   */
        /*     arrIndices   : The index array.                                */
        /*     arrScratch   : The quantiser's scratch, or null.               */
        /*     aiWork       : The error buffer, or null.                      */
        /*     tblsIo       : The small tables object, or null.               */
        /*     aiSeen       : The colors-seen map, GIF_EXACT_SEEN_INTS ints,  */
        /*                    or null.                                        */
        /*     aiDictionary : The LZW string table, GIF_DICTIONARY_INTS ints, */
        /*                    or null.                                        */
        /*     aiSearch     : The lookup stack, GIF_QUANT_SEARCH_INTS ints,   */
        /*                    or null.                                        */
        /*     arrOut       : The output array.  A null array throws          */
        /*                    ArgumentNullException; a null table or map      */
        /*                    takes this thread's own.                        */
        /*     iOutOffset   : Where in it the file starts.                    */
        /*     iOutCapacity : How many bytes from there it may take.          */
        /*     iOutLength   : Receives the file's length from iOutOffset.     */
        /*     bOverflow    : true when the refusal is only that the file did */
        /*                    not fit the window.                             */
        /*     sReason      : Receives "" or why the encode was refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when a complete GIF file is in arrOut's window.    */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryEncodeInto(IMG_clsBuffer imgIn, GIFOPT_clsEncodeOptions optIn, byte[] arrRgba,
                                             byte[] arrIndices, byte[] arrScratch, int[] aiWork,
                                             GIFT_clsEncodeTables tblsIo, int[] aiSeen, int[] aiDictionary,
                                             int[] aiSearch, byte[] arrOut, int iOutOffset, int iOutCapacity,
                                             out int iOutLength, out bool bOverflow, out string sReason)
        {
            GIFOPT_clsEncodeOptions optUse;
            IMG_clsBuffer           imgUse;
            BYTEW_clsWriter         bwOut;
            byte[]                  arrTable;
            string                  sExact;
            int                     iOutputBytes;
            int                     iRgbaBytes;
            int                     iIndexBytes;
            int                     iScratchBytes;
            int                     iWorkInts;
            int                     iTableEntries;
            int                     iColorCount;
            int                     iMinCodeSize;
            bool                    bHasHoles;
            bool                    bReserve;
            bool                    bTooMany;

            /* Fail closed: no file, no overflow, unless set below. */
            iOutLength = 0;
            bOverflow  = false;

            if (arrOut == null)
            {   /* No array to write into: a caller bug, so it throws. */
                throw new ArgumentNullException("arrOut");
            }

            if (iOutOffset < 0 || iOutCapacity < 0 ||
                ((long)iOutOffset + (long)iOutCapacity) > (long)arrOut.Length)
            {   /* The output window is not inside the caller's array:   */
                /* refused before any work.                              */
                sReason = "GIF encode: the output window is not inside the buffer given";
                return(false);
            }

            /* Every refusal the encoder makes, and the buffers' sizes. */
            if (!GIF_TryEncodeSizes(imgIn, optIn, out iOutputBytes, out iIndexBytes, out iRgbaBytes,
                                    out iScratchBytes, out iWorkInts, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* The small fixed tables: the caller's, or this thread's own,   */
            /* each made on the thread's first encode and kept.              */
            if (tblsIo == null)
            {   /* No caller tables object: this thread's. */
                if (Gif_tblsEncode == null)
                {   /* This thread's first encode: made now. */
                    Gif_tblsEncode = GIFT_clsEncodeTables.GIFT_Create();
                }
                tblsIo = Gif_tblsEncode;
            }

            if (aiSeen == null)
            {   /* No caller seen-map: this thread's (GIF_TryEncodeSizes has   */
                /* already made it, and is done with it).                      */
                aiSeen = Gif_aiSeenMap;
            }

            if (aiDictionary == null)
            {   /* No caller dictionary: this thread's. */
                if (Gif_aiEncodeStrings == null)
                {   /* This thread's first encode: made now. */
                    Gif_aiEncodeStrings = new int[GIF_DICTIONARY_INTS];
                }
                aiDictionary = Gif_aiEncodeStrings;
            }

            if (aiSearch == null)
            {   /* No caller lookup stack: this thread's. */
                if (Gif_aiQuantSearch == null)
                {   /* This thread's first encode: made now. */
                    Gif_aiQuantSearch = new int[GIF_QUANT_SEARCH_INTS];
                }
                aiSearch = Gif_aiQuantSearch;
            }

            if (tblsIo.GIFT_arrTable == null || tblsIo.GIFT_arrTable.Length < GIF_PALETTE_ENTRIES * GIF_RGB_STRIDE ||
                tblsIo.GIFT_arrPending == null || tblsIo.GIFT_arrPending.Length < GIF_SUB_BLOCK_MAX ||
                tblsIo.GIFT_palQuant == null ||
                aiSeen.Length < GIF_EXACT_SEEN_INTS || aiDictionary.Length < GIF_DICTIONARY_INTS ||
                aiSearch.Length < GIF_QUANT_SEARCH_INTS)
            {   /* A fixed table missing or short (a tables object built by   */
                /* hand, or a short map): refused, naming every size.         */
                sReason = "GIF encode: the tables need a " + (GIF_PALETTE_ENTRIES * GIF_RGB_STRIDE).ToString() +
                          "-byte color table, a palette record and a " + GIF_SUB_BLOCK_MAX.ToString() +
                          "-byte sub-block buffer, the maps " + GIF_EXACT_SEEN_INTS.ToString() + " and " +
                          GIF_DICTIONARY_INTS.ToString() + " ints and the lookup stack " +
                          GIF_QUANT_SEARCH_INTS.ToString() + " ints";
                return(false);
            }

            if (arrIndices == null || arrIndices.Length < iIndexBytes ||
                (iRgbaBytes > 0 && (arrRgba == null || arrRgba.Length < iRgbaBytes)))
            {   /* The index array or a needed RGBA copy missing or short. */
                sReason = "GIF encode: the index array must be " + iIndexBytes.ToString() +
                          " bytes or longer, and a widened copy " + iRgbaBytes.ToString() + " bytes";
                return(false);
            }

            /* The wire table, the caller's. */
            arrTable = tblsIo.GIFT_arrTable;

            /* The options and the settings Sizes has already accepted. */
            if (optIn == null)
            {   /* Null options mean the defaults. */
                optUse = GIF_DefaultEncodeOptions();
            }
            else
            {   /* The caller's own settings. */
                optUse = optIn;
            }

            /* The table size, the holes and the reservation, read again:   */
            /* Sizes accepted them, so none of these can refuse now.        */
            GIF_TryResolveTableSize(optUse.GIFOPT_iPaletteSize, out iTableEntries, out sReason);
            Gif_TryClassifySourceAlpha(imgIn, out bHasHoles, out sReason);
            GIF_TryResolveTransparency(optUse.GIFOPT_iTransparency, bHasHoles, out bReserve, out sReason);

            if (imgIn.IMG_iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
            {   /* Already the shape this encoder works in. */
                imgUse = imgIn;
            }
            else
            {   /* Widened into the caller's copy, losslessly. */
                imgUse                    = new IMG_clsBuffer();
                imgUse.IMG_iWidth         = imgIn.IMG_iWidth;
                imgUse.IMG_iHeight        = imgIn.IMG_iHeight;
                imgUse.IMG_iChannels      = IMG_clsBuffer.IMG_CHANNELS_RGBA;
                imgUse.IMG_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
                imgUse.IMG_arrSamples8    = arrRgba;

                if (!IMG_clsBuffer.IMG_TryConvertChannelsInto(imgIn, imgUse, out sReason))
                {   /* A lossless widening the converter nonetheless declined. */
                    sReason = "GIF encode: " + sReason;
                    return(false);
                }
            }

            /* THE EXACT PALETTE IS TRIED FIRST, ALWAYS, and that ordering     */
            /* is the point rather than an optimisation: when the image        */
            /* fits, an exact palette is LOSSLESS and no quantiser can         */
            /* improve on it, so the quantiser's error appears only on         */
            /* images the exact path cannot write at all.  Its false means     */
            /* too many colors here (bTooMany) -- the buffers it takes are     */
            /* the ones checked above -- and GIFOPT_bDither matters only on    */
            /* the quantiser's path.  Each writes into the caller's buffers.   */
            if (!GIF_TryBuildExactPaletteInto(imgUse, iTableEntries, bReserve, arrTable, arrIndices, aiSeen,
                                              out iColorCount, out bTooMany, out sExact))
            {   /* Refused: approximate the colors, or stop on any other cause. */
                if (!bTooMany)
                {   /* Not an overflow (not reachable with the buffers checked   */
                    /* above): the quantiser would not help.                     */
                    sReason = sExact;
                    return(false);
                }

                if (!GIF_TryQuantiseToPaletteInto(imgUse, iTableEntries, bReserve, optUse.GIFOPT_bDither,
                                                  arrTable, arrIndices, arrScratch, aiWork,
                                                  tblsIo.GIFT_palQuant, aiSearch, out sReason))
                {   /* The quantiser declined; it says why. */
                    return(false);
                }
            }

            /* The LZW minimum code size: the table's width, floored at two. */
            iMinCodeSize = GIF_ENCODE_MIN_WIDTH;

            while ((1 << iMinCodeSize) < iTableEntries)
            {   /* One doubling per iteration, at most six, from 4 to 256. */
                iMinCodeSize = iMinCodeSize + 1;
            }

            /* A writer over the caller's window, which never grows. */
            bwOut = BYTEW_clsWriter.BYTEW_OverWindow(arrOut, iOutOffset, iOutCapacity);

            try
            {   /* The whole file, every write into the caller's window; the   */
                /* fixed writer throws InvalidOperationException at its end,   */
                /* the one overflow.                                           */

                /* The signature, the screen descriptor and the table. */
                GIF_WriteScreenDescriptor(bwOut, imgUse.IMG_iWidth, imgUse.IMG_iHeight, iTableEntries, arrTable);

                if (bReserve)
                {   /* Declare the reserved entry transparent. */
                    GIF_WriteGraphicControl(bwOut, 0);
                }

                /* The one frame's descriptor, then its raster. */
                GIF_WriteImageDescriptor(bwOut, imgUse.IMG_iWidth, imgUse.IMG_iHeight);

                if (!GIF_TryEncodeLzwRasterInto(bwOut, arrIndices, iIndexBytes, iMinCodeSize,
                                                tblsIo.GIFT_arrPending, aiDictionary, out sReason))
                {   /* The raster writer refused; it says why. */
                    return(false);
                }

                /* The trailer closes the stream. */
                bwOut.BYTEW_WriteU8(GIF_BLOCK_TRAILER);
            }
            catch (InvalidOperationException)
            {   /* The file did not fit the caller's window: an overflow. */
                bOverflow = true;
                sReason   = "GIF encode: the file does not fit the " + iOutCapacity.ToString() +
                            "-byte output; " + iOutputBytes.ToString() + " bytes always suffice";
                return(false);
            }

            /* The file's length from the window's start. */
            iOutLength = bwOut.BYTEW_Length();

            /* A complete GIF file. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryEncode:                                                     */
        /*                                                                    */
        /* Writes one image as a GIF.  Public surface, documented for callers */
        /* outside the library.                                               */
        /*                                                                    */
        /* WHEN THE COLORS FIT, THE ENCODING IS LOSSLESS.  Every pixel names  */
        /* a table entry holding its own color, which means the file decodes  */
        /* back to the pixels it was given, exactly.  An image with more      */
        /* distinct colors than the table can hold goes to the quantiser      */
        /* instead, and is approximated.                                      */
        /*                                                                    */
        /* WITH ONE STATED EXCEPTION, AND IT IS THE ONLY ONE: THE COLOR       */
        /* UNDER A FULLY TRANSPARENT PIXEL IS NOT PRESERVED.  Such a pixel is */
        /* never drawn, so its RGB carries no information -- and ignoring it  */
        /* is not an economy but a requirement, because a real RGBA source    */
        /* can hold hundreds of different colors beneath alpha 0 and giving   */
        /* each a table entry would exhaust the palette on pixels nobody can  */
        /* see.  So the guarantee is exact in every VISIBLE sample: alpha     */
        /* everywhere, and color wherever alpha is not zero.  A round trip    */
        /* returns those transparent pixels as zero.                          */
        /*                                                                    */
        /* WHAT IS NOT HERE IS ANIMATION, which belongs to the                */
        /* GIF_TryEncodeFrames call.  GIFOPT_iLoopCount is therefore ignored. */
        /*                                                                    */
        /* THE OUTPUT IS DETERMINISTIC.  Palette entries are numbered in the  */
        /* order the colors are first encountered, so the same buffer always  */
        /* produces the same bytes.                                           */
        /*                                                                    */
        /* THE ALLOCATING FORM, kept for every existing caller:               */
        /* GIF_TryEncodeSizes makes every refusal and sizes the buffers, the  */
        /* widened copy, the indices, -- only when the colors do not fit --   */
        /* the quantiser's scratch and errors, and the output (at its bound)  */
        /* are made, sized by the image, so no memory for one of them is      */
        /* answered false, each in its own words; GIF_TryEncodeInto, the one  */
        /* implementation, encodes into them, and the file is copied out at   */
        /* its own length.  The small fixed tables are this thread's own,     */
        /* made on its first encode and reused after.                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn    : Source image.  8-bit; any of the four channel       */
        /*                counts.  Not modified.  A null image throws         */
        /*                ArgumentNullException, from GIF_TryEncodeSizes.     */
        /*     optIn    : Encode options, or null for the defaults.           */
        /*     arrOut   : Receives the complete file, or null on failure.     */
        /*     sReason  : Receives "" on success, or a short human-readable   */
        /*                cause.  For a log line, never for a caller to       */
        /*                parse.                                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when arrOut holds a complete GIF.              */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryEncode(IMG_clsBuffer imgIn, GIFOPT_clsEncodeOptions optIn,
                                         out byte[] arrOut, out string sReason)
        {
            byte[] arrBound;
            byte[] arrRgba;
            byte[] arrIndices;
            byte[] arrScratch;
            int[]  arrQuant;
            int    iOutputBytes;
            int    iRgbaBytes;
            int    iIndexBytes;
            int    iScratchBytes;
            int    iQuantInts;
            int    iWritten;
            bool   bOverflow;

            /* Fail closed: no file unless the last lines are reached. */
            arrOut = null;

            /* Every refusal the encoder makes, and its buffers' sizes. */
            if (!GIF_TryEncodeSizes(imgIn, optIn, out iOutputBytes, out iIndexBytes, out iRgbaBytes,
                                    out iScratchBytes, out iQuantInts, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* Only the buffers this picture needs: a widened copy for a          */
            /* source that is not RGBA, the quantiser's only when its colors      */
            /* do not fit the table.                                              */
            /*                                                                    */
            /* EACH BUFFER IS MADE IN ITS OWN TRY, IN A FIXED ORDER -- the        */
            /* widened copy, the indices, the quantiser's scratch, the dither's   */
            /* ints, the file -- so running out of memory at any one of them is   */
            /* refused in that allocation's own words.                            */
            arrRgba    = null;
            arrScratch = null;
            arrQuant   = null;

            if (iRgbaBytes > 0)
            {   /* A source that is not RGBA: its widened copy. */
                try
                {   /* Sized by the image, so no memory is a refusal. */
                    arrRgba = new byte[iRgbaBytes];
                }
                catch (OutOfMemoryException)
                {   /* In the channel converter's words. */
                    sReason = "GIF encode: image needs " + ((long)iRgbaBytes).ToString() +
                              " samples, more memory than is available";
                    return(false);
                }
            }

            try
            {   /* The indices, a byte a pixel. */
                arrIndices = new byte[iIndexBytes];
            }
            catch (OutOfMemoryException)
            {   /* In the exact palette's words. */
                sReason = "GIF encode: no memory to index a " + imgIn.IMG_iWidth.ToString() +
                          "x" + imgIn.IMG_iHeight.ToString() + " image";
                return(false);
            }

            if (iScratchBytes > 0)
            {   /* Colors past the table: the quantiser's scratch copy. */
                try
                {   /* Sized by the image. */
                    arrScratch = new byte[iScratchBytes];
                }
                catch (OutOfMemoryException)
                {   /* The quantiser's words, the pixel count named. */
                    sReason = "GIF encode: no memory for a " + (imgIn.IMG_iWidth * imgIn.IMG_iHeight).ToString() +
                              "-pixel quantiser scratch copy";
                    return(false);
                }
            }

            if (iQuantInts > 0)
            {   /* Dithering: the error buffer. */
                try
                {   /* Sized by the image. */
                    arrQuant = new int[iQuantInts];
                }
                catch (OutOfMemoryException)
                {   /* The quantiser's mapping words, the image named. */
                    sReason = "GIF encode: no memory to map a " + imgIn.IMG_iWidth.ToString() +
                              "x" + imgIn.IMG_iHeight.ToString() + " image to its palette";
                    return(false);
                }
            }

            try
            {   /* The output at its bound. */
                arrBound = new byte[iOutputBytes];
            }
            catch (OutOfMemoryException)
            {   /* The file's words, the image named. */
                sReason = "GIF encode: no memory for the file of a " + imgIn.IMG_iWidth.ToString() +
                          "x" + imgIn.IMG_iHeight.ToString() + " image";
                return(false);
            }

            /* The one implementation, into those buffers, the small tables   */
            /* this thread's own (the nulls); never an overflow, the output   */
            /* being at its bound and the window the whole array.             */
            if (!GIF_TryEncodeInto(imgIn, optIn, arrRgba, arrIndices, arrScratch, arrQuant, null, null, null,
                                   null, arrBound, 0, arrBound.Length, out iWritten, out bOverflow, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            try
            {   /* The file at its own length, the caller's array. */
                arrOut = new byte[iWritten];
                Buffer.BlockCopy(arrBound, 0, arrOut, 0, iWritten);
            }
            catch (OutOfMemoryException)
            {   /* No memory for the caller's copy: refused, the image named. */
                arrOut  = null;
                sReason = "GIF encode: no memory for the file of a " + imgIn.IMG_iWidth.ToString() +
                          "x" + imgIn.IMG_iHeight.ToString() + " image";
                return(false);
            }

            /* A complete single-frame GIF, exact or quantised. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /*  ANIMATION ENCODE                                                  */
        /*                                                                    */
        /*  ONE GLOBAL COLOR TABLE SERVES EVERY FRAME, which is the first     */
        /*  decision and it shapes the rest.  The alternative -- a local      */
        /*  table per frame, which is what gif-h writes -- lets each frame    */
        /*  have its own optimal palette at the cost of up to 768 bytes per   */
        /*  frame.                                                            */
        /*                                                                    */
        /*  IT ALSO MAKES THE PALETTE WORK REUSE ITSELF EXACTLY.  The frames  */
        /*  are STACKED into one tall IMG_clsBuffer and handed to the same    */
        /*  Into forms the still encoder uses (GIF_TryBuildExactPaletteInto,  */
        /*  and GIF_TryBuildQuantPaletteInto under the quantiser), so an      */
        /*  animation gets the identical treatment: exact                     */
        /*  when the colors across ALL frames fit, adaptive when they do      */
        /*  not.  No second palette path exists to drift from the first.      */
        /*                                                                    */
        /*  THE ONE THING THE STACK MUST NOT DO IS DITHER ACROSS A FRAME      */
        /*  BOUNDARY.  Floyd-Steinberg pushes error downward, so a stacked    */
        /*  image can smear the bottom row of frame k into the top row of     */
        /*  frame k+1 -- potentially a faint band at a frame's top, from an   */
        /*  image region that is not adjacent to it in time or space.  The    */
        /*  stack is therefore used to CHOOSE the palette and each frame is   */
        /*  MAPPED into it separately.                                        */
        /*--------------------------------------------------------------------*/

        /*--------------------------------------------------------------------*/
        /* GIF_TryStackFrames:                                                */
        /*                                                                    */
        /* Copies every frame into one tall buffer, so the palette machinery  */
        /* can see the whole animation's colors in a single call.             */
        /*                                                                    */
        /* THE RESULT IS DELIBERATELY THE CONCATENATION IN FRAME ORDER, which */
        /* is what lets every frame's indices stay in the one index buffer,   */
        /* each frame cropped where it lies: the indices for frame k begin at */
        /* k * width * height.  A different arrangement would work for the    */
        /* palette and would need a second mapping pass to undo.              */
        /*                                                                    */
        /* THE ALLOCATING FORM of GIF_TryStackFramesInto, kept for every      */
        /* existing caller: it makes the stacked picture and lays the frames  */
        /* into it through the one implementation.  NOTHING IN THIS LIBRARY   */
        /* CALLS THIS: GIF_TryEncodeFramesInto calls GIF_TryStackFramesInto   */
        /* with the caller's stack array.                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     frmIn    : The animation.  Already validated.  Not modified.   */
        /*                Not tested here: a null or empty set throws.        */
        /*     imgOut   : Receives the stacked buffer.                        */
        /*     sReason  : Receives "" or why it could not be built.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when imgOut holds every frame.                 */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryStackFrames(FRM_clsFrameSet frmIn, out IMG_clsBuffer imgOut,
                                              out string sReason)
        {
            IMG_clsBuffer imgStack;
            int           iFrames;
            int           iWidth;
            int           iHeight;

            /* Fail closed: no stack unless every frame went in. */
            imgOut  = null;
            sReason = "";

            /* The validated set guarantees a first frame, and every frame's   */
            /* size is that one's.                                             */
            iFrames = frmIn.FRM_arrFrames.Length;
            iWidth  = frmIn.FRM_arrFrames[0].IMG_iWidth;
            iHeight = frmIn.FRM_arrFrames[0].IMG_iHeight;

            /* THE STACK IS HEIGHT TIMES FRAMES TALL, and on a long animation   */
            /* that can exceed the buffer validator's dimension ceiling even    */
            /* though every real frame is small.  Checked here so the failure   */
            /* names the animation rather than surfacing as a confusing         */
            /* complaint about a height nobody asked for.                       */
            if (iHeight > (IMG_clsBuffer.IMG_MAX_DIMENSION / iFrames))
            {   /* Stacking would overflow what a buffer may describe. */
                sReason = "GIF encode: " + iFrames.ToString() + " frames of " +
                          iHeight.ToString() +
                          " rows cannot be stacked for palette selection";
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryAllocate(iWidth, iHeight * iFrames,
                                               IMG_clsBuffer.IMG_CHANNELS_RGBA,
                                               IMG_clsBuffer.IMG_BITS_8, out imgStack,
                                               out sReason))
            {   /* Too large to hold; the allocator says so. */
                sReason = "GIF encode: " + sReason;
                return(false);
            }

            /* THE ALLOCATING FORM: the stack made above, in the allocator's   */
            /* words, then GIF_TryStackFramesInto, the one implementation,     */
            /* fills it.                                                       */
            return(GIF_TryStackFramesInto(frmIn, imgStack.IMG_arrSamples8, out imgOut, out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryStackFramesInto:                                            */
        /*                                                                    */
        /* GIF_TryStackFrames' work into the CALLER's stack array, arrStack   */
        /* -- width x height x frames x 4 bytes or more (only that many       */
        /* written), a shorter one refused -- the stacked picture handed      */
        /* back as a record over that array, so nothing image-sized is made.  */
        /* The same height refusal comes first; the frames in order, frame k  */
        /* at k x width x height pixels, as the exact path's slicing needs.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     frmIn    : The animation.  Already validated.  Not modified.   */
        /*                Not tested here.                                    */
        /*     arrStack : The stack's samples.                                */
        /*     imgOut   : Receives the stacked picture, over arrStack.        */
        /*     sReason  : Receives "" or why it could not be built.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when imgOut holds every frame.                 */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryStackFramesInto(FRM_clsFrameSet frmIn, byte[] arrStack,
                                                  out IMG_clsBuffer imgOut, out string sReason)
        {
            IMG_clsBuffer imgStack;
            int           iFrames;
            int           iWidth;
            int           iHeight;
            int           iSamples;
            int           i;

            /* Fail closed: no stack unless every frame went in. */
            imgOut  = null;
            sReason = "";

            /* The validated set guarantees a first frame of every frame's   */
            /* size.                                                         */
            iFrames = frmIn.FRM_arrFrames.Length;
            iWidth  = frmIn.FRM_arrFrames[0].IMG_iWidth;
            iHeight = frmIn.FRM_arrFrames[0].IMG_iHeight;

            if (iHeight > (IMG_clsBuffer.IMG_MAX_DIMENSION / iFrames))
            {   /* Stacking would overflow what a buffer may describe. */
                sReason = "GIF encode: " + iFrames.ToString() + " frames of " + iHeight.ToString() +
                          " rows cannot be stacked for palette selection";
                return(false);
            }

            /* One frame's samples, also its offset step in the stack. */
            iSamples = iWidth * iHeight * GIF_CHANNELS;

            if (arrStack == null || arrStack.Length < (long)iSamples * iFrames)
            {   /* No stack array, or too short for every frame: refused.   */
                /* A frame whose samples run short is not tested; it        */
                /* throws from the copy below.                              */
                sReason = "GIF encode: the stack must be " + ((long)iSamples * iFrames).ToString() +
                          " bytes or longer";
                return(false);
            }

            for (i = 0; i < iFrames; i++)
            {   /* One frame per iteration, laid end to end. */
                Array.Copy(frmIn.FRM_arrFrames[i].IMG_arrSamples8, 0, arrStack, i * iSamples, iSamples);
            }

            /* A record over the caller's array, filled by hand: the stack's   */
            /* shape, its samples the caller's.                                */
            imgStack                    = new IMG_clsBuffer();
            imgStack.IMG_iWidth         = iWidth;
            imgStack.IMG_iHeight        = iHeight * iFrames;
            imgStack.IMG_iChannels      = IMG_clsBuffer.IMG_CHANNELS_RGBA;
            imgStack.IMG_iBitsPerSample = IMG_clsBuffer.IMG_BITS_8;
            imgStack.IMG_arrSamples8    = arrStack;
            imgStack.IMG_arrSamples16   = null;

            /* Handed to the caller only now that every frame is in. */
            imgOut = imgStack;

            /* Every frame's pixels, in order, in one buffer. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_CanDeltaEncode:                                                */
        /*                                                                    */
        /* Says whether the whole animation can be written as deltas on top   */
        /* of one another, which turns on ONE question about transparency.    */
        /*                                                                    */
        /* WHY THIS IS NOT SIMPLY "does it have holes".  Delta encoding marks */
        /* an unchanged pixel TRANSPARENT and relies on disposal method 1 --  */
        /* "do not dispose" -- to leave the previous frame showing through.   */
        /* So a transparent pixel in frame N does not mean "nothing here", it */
        /* means "whatever frame N-1 left here".  That is exactly right for   */
        /* an unchanged pixel and exactly WRONG for a real hole that has just */
        /* opened: if frame N-1 was opaque at that pixel and frame N wants it */
        /* transparent, there is no way to say so, because the only mark      */
        /* available already means "keep what was there".                     */
        /*                                                                    */
        /* SO THE TEST IS: does any pixel go OPAQUE to TRANSPARENT between    */
        /* consecutive frames -- the last back to the first included, as a    */
        /* viewer replaying the loop draws it?  Holes that persist are fine.  */
        /* Holes that close are fine.  Holes that OPEN are not.               */
        /*                                                                    */
        /* WHEN IT FAILS, the caller falls back to full-canvas frames with    */
        /* disposal 2, which clears the canvas before each frame so every one */
        /* is self-contained: usually bigger, and never wrong about a hole,   */
        /* though the colors may still have been quantised.  The alternative  */
        /* was a per-frame mixture of the two, which is possible but cascades */
        /* backwards -- whether a frame may mark a pixel transparent depends  */
        /* on the disposal the frame BEFORE it carries in its own extension   */
        /* -- and the complexity buys size on an uncommon input.              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     frmIn  : The animation.  Already validated -- not tested here. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool   : true when no pixel ever goes opaque to transparent,   */
        /*              the loop's restart included.                          */
        /*--------------------------------------------------------------------*/

        public static bool GIF_CanDeltaEncode(FRM_clsFrameSet frmIn)
        {
            byte[] arrPrev;
            byte[] arrThis;
            int    iPixels;
            int    i;
            int    k;

            /* Every frame has the first one's pixel count. */
            iPixels = frmIn.FRM_arrFrames[0].IMG_iWidth *
                      frmIn.FRM_arrFrames[0].IMG_iHeight;

            for (k = 1; k < frmIn.FRM_arrFrames.Length; k++)
            {   /* One frame per iteration, against its predecessor. */
                arrPrev = frmIn.FRM_arrFrames[k - 1].IMG_arrSamples8;
                arrThis = frmIn.FRM_arrFrames[k].IMG_arrSamples8;

                for (i = 0; i < iPixels; i++)
                {   /* One pixel per iteration, alpha only. */
                    if (arrThis[(i * GIF_CHANNELS) + 3] == 0 &&
                        arrPrev[(i * GIF_CHANNELS) + 3] != 0)
                    {   /* A hole opened where the previous frame drew, and   */
                        /* no delta can express that.                         */
                        return(false);
                    }
                }
            }

            /* THE LOOP'S RESTART IS ONE MORE TRANSITION: a viewer playing it     */
            /* again draws the first frame over what the last one left, so a      */
            /* hole the first frame has where the last drew would show the last   */
            /* through it.  Counted whatever the loop count says -- a play-once   */
            /* animation pays the fallback too, usually bigger, never wrong.      */
            /* With one frame the pair is that frame with itself, which never     */
            /* fails.                                                             */
            arrPrev = frmIn.FRM_arrFrames[frmIn.FRM_arrFrames.Length - 1].IMG_arrSamples8;
            arrThis = frmIn.FRM_arrFrames[0].IMG_arrSamples8;

            for (i = 0; i < iPixels; i++)
            {   /* One pixel per iteration, alpha only. */
                if (arrThis[(i * GIF_CHANNELS) + 3] == 0 &&
                    arrPrev[(i * GIF_CHANNELS) + 3] != 0)
                {   /* The restart would open a hole no delta can express. */
                    return(false);
                }
            }

            /* Every frame can be written as a patch on the one before it. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_FindChangedBounds:                                             */
        /*                                                                    */
        /* Finds the smallest rectangle containing every pixel whose INDEX    */
        /* differs from the previous frame's, and rewrites the rest to the    */
        /* transparent index when the frame declares one.                     */
        /*                                                                    */
        /* WITH NO TRANSPARENT INDEX THE REST IS LEFT AS IT IS, which is      */
        /* still right: an unchanged pixel holds the very index the canvas    */
        /* already shows there, so a frame that redraws it with that index    */
        /* changes nothing.  The rectangle still crops the frame; only the    */
        /* unchanged pixels inside it cost their own codes, where a           */
        /* transparent index would have let them run together.  Writing any   */
        /* byte in their place would draw that palette entry, opaque.         */
        /*                                                                    */
        /* IT COMPARES INDICES AND NOT SOURCE COLORS, which matters once a    */
        /* quantiser is in play: two different source colors that map to the  */
        /* same palette entry produce the same output pixel, so the pixel has */
        /* not changed as far as the FILE is concerned.  Comparing the        */
        /* sources would mark it changed, write it, and gain nothing.         */
        /*                                                                    */
        /* AN EMPTY RECTANGLE IS A REAL CASE and is reported as such: two     */
        /* identical consecutive frames are legal.  The caller writes a       */
        /* minimal one-pixel frame for it rather than nothing, because the    */
        /* DELAY lives on the frame and dropping the frame would drop the     */
        /* pause.                                                             */
        /*                                                                    */
        /* THE PREVIOUS FRAME MUST BE ITS INDICES AS QUANTISED, never an      */
        /* array this function has rewritten: a rewritten pixel holds the     */
        /* transparent index, so a pixel steady across three frames would     */
        /* read as changed in the third.  GIF_TryWriteOneFrame's caller keeps */
        /* a copy of each frame from before its rewrite for that.             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrPrevIn    : The previous frame's indices as quantised.      */
        /*     arrThisIo    : This frame's indices; unchanged pixels are      */
        /*                    rewritten to iTransparent when it is 0 or more. */
        /*     iWidth       : Frame width in pixels.                          */
        /*     iHeight      : Frame height in pixels.                         */
        /*     iTransparent : The index meaning "leave what was there", or a  */
        /*                    negative number (the frame writer passes -1)    */
        /*                    when the frame declares none, as                */
        /*                    GIF_WriteFrameControl reads it.                 */
        /*     iLeftOut     : Receives the rectangle's left edge.             */
        /*     iTopOut      : Receives its top edge.                          */
        /*     iRightOut    : Receives one past its right edge.               */
        /*     iBottomOut   : Receives one past its bottom edge.              */
        /*     None of the arguments is tested here: a null or short buffer   */
        /*     throws.                                                        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool         : true when anything changed at all.              */
        /*--------------------------------------------------------------------*/

        public static bool GIF_FindChangedBounds(byte[] arrPrevIn, byte[] arrThisIo,
                                                 int iWidth, int iHeight,
                                                 int iTransparent, out int iLeftOut,
                                                 out int iTopOut, out int iRightOut,
                                                 out int iBottomOut)
        {
            /* The one implementation, both frames from their arrays' starts. */
            return(Gif_FindChangedBoundsAt(arrPrevIn, 0, arrThisIo, 0, iWidth, iHeight, iTransparent,
                                           out iLeftOut, out iTopOut, out iRightOut, out iBottomOut));
        }

        /*---------------------------------------------------------------------*/
        /* Gif_FindChangedBoundsAt:                                            */
        /*                                                                     */
        /* GIF_FindChangedBounds' work with each frame starting at a base in   */
        /* its array, so frames inside one buffer of every frame's indices     */
        /* (frame i at i x the canvas's pixels) are compared where they lie,   */
        /* with no copy.  GIF_FindChangedBounds' header says what it finds and */
        /* rewrites.                                                           */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrPrevIn    : Holds the previous frame's indices as quantised. */
        /*     iPrevBase    : Where in arrPrevIn that frame starts.            */
        /*     arrThisIo    : Holds this frame's indices; unchanged pixels     */
        /*                    are rewritten as GIF_FindChangedBounds says.     */
        /*     iThisBase    : Where in arrThisIo this frame starts.            */
        /*     iWidth       : Frame width in pixels.                           */
        /*     iHeight      : Frame height in pixels.                          */
        /*     iTransparent : The "leave what was there" index, or negative.   */
        /*     iLeftOut     : Receives the rectangle's left edge.              */
        /*     iTopOut      : Receives its top edge.                           */
        /*     iRightOut    : Receives one past its right edge.                */
        /*     iBottomOut   : Receives one past its bottom edge.               */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool         : true when anything changed at all.               */
        /*---------------------------------------------------------------------*/

        private static bool Gif_FindChangedBoundsAt(byte[] arrPrevIn, int iPrevBase, byte[] arrThisIo,
                                                    int iThisBase, int iWidth, int iHeight,
                                                    int iTransparent, out int iLeftOut,
                                                    out int iTopOut, out int iRightOut,
                                                    out int iBottomOut)
        {
            int  iLeft;
            int  iTop;
            int  iRight;
            int  iBottom;
            int  iAt;
            bool bAny;
            int  iX;
            int  iY;

            /* An inverted rectangle, so the first changed pixel sets all four. */
            iLeft   = iWidth;
            iTop    = iHeight;
            iRight  = 0;
            iBottom = 0;
            bAny    = false;

            for (iY = 0; iY < iHeight; iY++)
            {   /* One row per iteration. */
                for (iX = 0; iX < iWidth; iX++)
                {   /* One pixel per iteration, by its flat index. */
                    iAt = (iY * iWidth) + iX;

                    if (arrThisIo[iThisBase + iAt] == arrPrevIn[iPrevBase + iAt])
                    {   /* Unchanged: with a transparent index it is marked     */
                        /* so the previous frame shows through, which is what   */
                        /* disposal 1 leaves there; with none it keeps its      */
                        /* own index, the same thing drawn again (this          */
                        /* function's header).                                  */
                        if (iTransparent >= 0)
                        {   /* The frame declares one: the pixel takes it. */
                            arrThisIo[iThisBase + iAt] = (byte)iTransparent;
                        }

                        /* On to the next pixel: an unchanged one cannot widen   */
                        /* the rectangle.                                        */
                        continue;
                    }

                    /* A changed pixel: it may widen the rectangle on any side. */
                    bAny = true;

                    if (iX < iLeft)
                    {   /* A new leftmost changed column. */
                        iLeft = iX;
                    }

                    if (iX >= iRight)
                    {   /* A new rightmost changed column. */
                        iRight = iX + 1;
                    }

                    if (iY < iTop)
                    {   /* A new topmost changed row. */
                        iTop = iY;
                    }

                    if (iY >= iBottom)
                    {   /* A new bottommost changed row. */
                        iBottom = iY + 1;
                    }
                }
            }

            if (!bAny)
            {   /* Nothing changed, so there is no rectangle.  Reported    */
                /* rather than returned as a degenerate one, because the   */
                /* caller has a specific answer for this case.             */
                iLeftOut   = 0;
                iTopOut    = 0;
                iRightOut  = 0;
                iBottomOut = 0;

                /* The two frames are identical. */
                return(false);
            }

            /* Something changed, so the rectangle is real. */
            iLeftOut   = iLeft;
            iTopOut    = iTop;
            iRightOut  = iRight;
            iBottomOut = iBottom;

            /* The smallest rectangle holding every changed pixel. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_WriteLoopExtension:                                            */
        /*                                                                    */
        /* Writes the NETSCAPE2.0 application extension, the loop-count       */
        /* convention this file's decoder recognizes.                         */
        /*                                                                    */
        /* IT IS NOT IN THE SPECIFICATION AT ALL -- it is a convention, which */
        /* this file's decoder reads back in                                  */
        /* GIF_TryParseApplicationExtension.  The shape is fixed: an          */
        /* eleven-byte identifier block, then a three-byte sub-block whose    */
        /* first byte is 1 and whose next two are the count, little-endian.   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut      : Destination.  Advanced past the extension.  Not   */
        /*                  tested: a null writer throws.                     */
        /*     iLoopCount : 0 for endless play, or the number of plays,       */
        /*                  written as that count (the decoder reads it back  */
        /*                  as plays).                                        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void       : Bytes go to bwOut.                                */
        /*--------------------------------------------------------------------*/

        public static void GIF_WriteLoopExtension(BYTEW_clsWriter bwOut, int iLoopCount)
        {
            int i;

            /* The introducer, the label and the identifier block's length. */
            bwOut.BYTEW_WriteU8(GIF_BLOCK_EXTENSION);
            bwOut.BYTEW_WriteU8(GIF_EXT_APPLICATION);
            bwOut.BYTEW_WriteU8(GIF_APP_ID_LENGTH);

            for (i = 0; i < GIF_APP_ID_LENGTH; i++)
            {   /* "NETSCAPE2.0", one byte at a time.  ASCII by construction,   */
                /* so no encoding is involved and none is introduced --         */
                /* Encoding.Default differs by platform, so it is not used.     */
                bwOut.BYTEW_WriteU8((int)GIF_APP_NETSCAPE[i]);
            }

            /* The sub-block: its length of 3, the id that means a loop count   */
            /* follows, the count, and the chain's terminator.                  */
            bwOut.BYTEW_WriteU8(3);
            bwOut.BYTEW_WriteU8(GIF_NETSCAPE_LOOP);
            bwOut.BYTEW_WriteU16LE(iLoopCount);
            bwOut.BYTEW_WriteU8(GIF_BLOCK_TERMINATOR);
        }

        /*---------------------------------------------------------------------*/
        /* GIF_WriteFrameControl:                                              */
        /*                                                                     */
        /* Writes the Graphic Control Extension in front of one animation      */
        /* frame: its delay, its disposal method and its transparent index.    */
        /*                                                                     */
        /* THE DISPOSAL FIELD DESCRIBES THIS FRAME'S AFTERMATH, not its        */
        /* setup, and that is the single most confusable thing in GIF          */
        /* animation.  It says what to do with this frame's rectangle ONCE     */
        /* THIS FRAME HAS BEEN SHOWN -- so the value that makes the NEXT       */
        /* frame's delta work is written HERE, one frame early.                */
        /* GIF_ApplyPendingDisposal reads it from the same side.               */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     bwOut             : Destination.  Advanced past the block.      */
        /*                         Not tested: a null writer throws.           */
        /*     iDelayMs          : This frame's delay, in milliseconds; a      */
        /*                         multiple of ten, checked by the caller.     */
        /*     iDisposal         : GIF_DISPOSE_KEEP or GIF_DISPOSE_BACKGROUND. */
        /*     iTransparentIndex : The index not to draw, or -1 for none.      */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void              : Bytes go to bwOut.                          */
        /*---------------------------------------------------------------------*/

        public static void GIF_WriteFrameControl(BYTEW_clsWriter bwOut, int iDelayMs,
                                                 int iDisposal, int iTransparentIndex)
        {
            int iPacked;
            int iIndex;

            /* The introducer, the label and the fixed block size. */
            bwOut.BYTEW_WriteU8(GIF_BLOCK_EXTENSION);
            bwOut.BYTEW_WriteU8(GIF_EXT_GRAPHIC_CONTROL);
            bwOut.BYTEW_WriteU8(GIF_GCE_PAYLOAD_SIZE);

            /* Disposal in its three bits; the transparency flag is added below. */
            iPacked = (iDisposal << GIF_DISPOSAL_SHIFT) & GIF_FLAG_DISPOSAL;

            if (iTransparentIndex >= 0)
            {   /* An index is declared, so the flag must say so or a decoder   */
                /* reads it as an ordinary color.                               */
                iPacked = iPacked | GIF_FLAG_TRANSPARENT;
                iIndex  = iTransparentIndex;
            }
            else
            {   /* No index.  The byte still has to be written, and with the   */
                /* flag clear a reader ignores it.                             */
                iIndex = 0;
            }

            /* The packed byte, the delay in hundredths, the index, the end. */
            bwOut.BYTEW_WriteU8(iPacked);
            bwOut.BYTEW_WriteU16LE(iDelayMs / GIF_DELAY_TO_MS);
            bwOut.BYTEW_WriteU8(iIndex);
            bwOut.BYTEW_WriteU8(GIF_BLOCK_TERMINATOR);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_WriteFrameDescriptor:                                          */
        /*                                                                    */
        /* Writes an image descriptor for a frame at an arbitrary origin and  */
        /* size, which is what a cropped delta frame needs.                   */
        /*                                                                    */
        /* SEPARATE FROM GIF_WriteImageDescriptor rather than replacing it,   */
        /* because no two functions in this library may share a name, and     */
        /* the still encoder's version genuinely takes fewer arguments -- a   */
        /* still frame is always at the origin and always fills the screen,   */
        /* and a function that cannot express otherwise is a small guarantee  */
        /* worth keeping.                                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut    : Destination.  Advanced past the descriptor.  Not    */
        /*                tested: a null writer throws.                       */
        /*     iLeft    : Frame origin, pixels from the screen's left.        */
        /*     iTop     : Frame origin, pixels from the screen's top.         */
        /*     iWidth   : Frame width in pixels.                              */
        /*     iHeight  : Frame height in pixels.                             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void     : Bytes go to bwOut.                                  */
        /*--------------------------------------------------------------------*/

        public static void GIF_WriteFrameDescriptor(BYTEW_clsWriter bwOut, int iLeft, int iTop,
                                                    int iWidth, int iHeight)
        {
            /* The introducer. */
            bwOut.BYTEW_WriteU8(GIF_BLOCK_IMAGE);

            /* The frame's rectangle. */
            bwOut.BYTEW_WriteU16LE(iLeft);
            bwOut.BYTEW_WriteU16LE(iTop);
            bwOut.BYTEW_WriteU16LE(iWidth);
            bwOut.BYTEW_WriteU16LE(iHeight);

            /* The packed byte: no local table, not interlaced, not sorted. */
            bwOut.BYTEW_WriteU8(0);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_CropIndices:                                                   */
        /*                                                                    */
        /* Lifts a rectangle out of a full-canvas index array.  Not a Try     */
        /* function: its array is sized by the rectangle, and an              */
        /* out-of-memory for it is thrown to its caller.  The frame writer    */
        /* (GIF_TryWriteOneFrameInto) makes its own crop buffer and calls     */
        /* Gif_CropIndicesAt instead, inside its own catch.                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIn    : Indices for the whole canvas.                       */
        /*     iStride  : Canvas width in pixels.                             */
        /*     iLeft    : Rectangle's left edge.                              */
        /*     iTop     : Rectangle's top edge.                               */
        /*     iWidth   : Rectangle's width.                                  */
        /*     iHeight  : Rectangle's height.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]   : iWidth * iHeight indices in reading order.  The     */
        /*                rectangle is not tested here, and a null or short   */
        /*                arrIn throws.                                       */
        /*--------------------------------------------------------------------*/

        public static byte[] GIF_CropIndices(byte[] arrIn, int iStride, int iLeft,
                                             int iTop, int iWidth, int iHeight)
        {
            byte[] arrOut;

            /* THE ALLOCATING FORM: exactly the rectangle's size, then        */
            /* Gif_CropIndicesAt, the one implementation, fills it from the   */
            /* array's start (the array is always long enough).               */
            arrOut = new byte[iWidth * iHeight];
            Gif_CropIndicesAt(arrIn, 0, iStride, iLeft, iTop, iWidth, iHeight, arrOut);

            /* The rectangle, in reading order. */
            return(arrOut);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryCropIndicesInto:                                            */
        /*                                                                    */
        /* GIF_CropIndices' work into the CALLER's array, arrOut -- the       */
        /* rectangle's size or more, only that many written -- so nothing is  */
        /* made.  A missing or short output array is refused with false,      */
        /* nothing written.                                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIn    : Indices for the whole canvas.                       */
        /*     iStride  : Canvas width in pixels.                             */
        /*     iLeft    : Rectangle's left edge.                              */
        /*     iTop     : Rectangle's top edge.                               */
        /*     iWidth   : Rectangle's width.                                  */
        /*     iHeight  : Rectangle's height.                                 */
        /*     arrOut   : Receives iWidth * iHeight indices in reading order. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when the rectangle was copied; false when      */
        /*                arrOut is null or shorter than the rectangle.  A    */
        /*                rectangle reaching past the input throws.           */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryCropIndicesInto(byte[] arrIn, int iStride, int iLeft, int iTop, int iWidth,
                                                  int iHeight, byte[] arrOut)
        {
            if (arrOut == null || arrOut.Length < iWidth * iHeight)
            {   /* No output array, or one shorter than the rectangle. */
                return(false);
            }

            /* The one implementation, the canvas from the array's start. */
            Gif_CropIndicesAt(arrIn, 0, iStride, iLeft, iTop, iWidth, iHeight, arrOut);

            /* The rectangle is in arrOut. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Gif_CropIndicesAt:                                                 */
        /*                                                                    */
        /* The crop itself, with the canvas starting at iInBase in arrIn --   */
        /* so a frame inside one buffer of every frame's indices (frame i at  */
        /* i x the canvas's pixels) is cropped where it lies, with no copy.   */
        /* Its callers have sized arrOut already, so nothing is tested here.  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrIn    : Indices holding the canvas.                         */
        /*     iInBase  : Where in arrIn the canvas's first index is.         */
        /*     iStride  : Canvas width in pixels.                             */
        /*     iLeft    : Rectangle's left edge.                              */
        /*     iTop     : Rectangle's top edge.                               */
        /*     iWidth   : Rectangle's width.                                  */
        /*     iHeight  : Rectangle's height.                                 */
        /*     arrOut   : Receives iWidth * iHeight indices in reading order. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void     : arrOut is the output.                               */
        /*--------------------------------------------------------------------*/

        private static void Gif_CropIndicesAt(byte[] arrIn, int iInBase, int iStride, int iLeft, int iTop,
                                              int iWidth, int iHeight, byte[] arrOut)
        {
            int iY;

            for (iY = 0; iY < iHeight; iY++)
            {   /* One row per iteration, copied whole. */
                Array.Copy(arrIn, iInBase + ((iTop + iY) * iStride) + iLeft, arrOut, iY * iWidth, iWidth);
            }
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryCheckFrames:                                                */
        /*                                                                    */
        /* Walks every frame checking what the format can carry, before any   */
        /* palette work is done.                                              */
        /*                                                                    */
        /* THE DELAY CHECK IS THE ONE WORTH ARGUING ABOUT, and it refuses.    */
        /* GIF measures delay in HUNDREDTHS of a second, so 105 milliseconds  */
        /* cannot be written -- it would become 100, and a round trip would   */
        /* silently return a different animation from the one handed in.      */
        /* That is the same silent lossy narrowing this library refuses for   */
        /* pixels: BMP will not drop an alpha channel, JPEG will not take     */
        /* one, and GIF_TryClassifyAlpha will not snap a half-transparent     */
        /* pixel.  A delay is smaller in consequence and identical in kind.   */
        /* The reason string says exactly what to pass instead, which is what */
        /* makes a refusal usable rather than merely correct.                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     frmIn         : The animation.  Already validated -- not       */
        /*                     tested here.                                   */
        /*     bHasHolesOut  : Receives true when any frame has a fully       */
        /*                     transparent pixel.                             */
        /*     sReason       : Receives "" or which frame was refused.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when every frame can be written.          */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryCheckFrames(FRM_clsFrameSet frmIn, out bool bHasHolesOut,
                                              out string sReason)
        {
            IMG_clsBuffer imgFrame;
            bool          bFrameHoles;
            int           i;

            /* No holes and no reason, until a frame below says otherwise. */
            bHasHolesOut = false;
            sReason      = "";

            for (i = 0; i < frmIn.FRM_arrFrames.Length; i++)
            {   /* One frame per iteration, checked before any palette work. */
                imgFrame = frmIn.FRM_arrFrames[i];

                if (imgFrame.IMG_iBitsPerSample != IMG_clsBuffer.IMG_BITS_8)
                {   /* GIF is palettised eight-bit throughout. */
                    sReason = "GIF encode: frame " + i.ToString() + " is " +
                              imgFrame.IMG_iBitsPerSample.ToString() +
                              "-bit, and GIF carries only 8-bit samples";
                    return(false);
                }

                if (imgFrame.IMG_iChannels != IMG_clsBuffer.IMG_CHANNELS_RGBA)
                {   /* THE ANIMATION PATH DOES NOT CONVERT CHANNELS, unlike     */
                    /* the still one, and refusing is the honest answer         */
                    /* rather than a limitation quietly worked around.  Every   */
                    /* frame would have to be converted and the converted       */
                    /* copies held for the whole encode.  GIF_TryDecodeFrames   */
                    /* produces RGBA; any other caller chooses the shape.       */
                    sReason = "GIF encode: frame " + i.ToString() + " has " +
                              imgFrame.IMG_iChannels.ToString() +
                              " channels; an animation's frames must all be RGBA";
                    return(false);
                }

                if (!GIF_TryClassifyAlpha(imgFrame, out bFrameHoles, out sReason))
                {   /* Partial alpha, which the format cannot express. */
                    sReason = "GIF encode: frame " + i.ToString() + ": " + sReason;
                    return(false);
                }

                if (bFrameHoles)
                {   /* One frame with a hole is enough to need an index. */
                    bHasHolesOut = true;
                }

                if (frmIn.FRM_arrDelaysMs[i] < 0)
                {   /* A negative delay has no encoding. */
                    sReason = "GIF encode: frame " + i.ToString() + " has a delay of " +
                              frmIn.FRM_arrDelaysMs[i].ToString() +
                              " ms, which is negative";
                    return(false);
                }

                if ((frmIn.FRM_arrDelaysMs[i] % GIF_DELAY_TO_MS) != 0)
                {   /* See this function's header: refused rather than         */
                    /* rounded, because rounding would change the animation.   */
                    sReason = "GIF encode: frame " + i.ToString() + " asks for " +
                              frmIn.FRM_arrDelaysMs[i].ToString() +
                              " ms, and GIF measures delay in hundredths of a second; " +
                              "use a multiple of " + GIF_DELAY_TO_MS.ToString() + " ms";
                    return(false);
                }

                if ((frmIn.FRM_arrDelaysMs[i] / GIF_DELAY_TO_MS) > GIF_MAX_DIMENSION)
                {   /* The delay field is unsigned sixteen-bit, same ceiling   */
                    /* as the screen dimensions.                               */
                    sReason = "GIF encode: frame " + i.ToString() + " asks for " +
                              frmIn.FRM_arrDelaysMs[i].ToString() +
                              " ms, which exceeds the largest delay a GIF can declare";
                    return(false);
                }
            }

            /* Every frame is a shape and a timing the format can carry. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_SliceFrameIndices:                                             */
        /*                                                                    */
        /* Splits the stacked index array back into one array per frame.      */
        /*                                                                    */
        /* A COPY rather than offsets into the stack, as the delta pass       */
        /* REWRITES a frame's unchanged pixels and each frame gets an array   */
        /* of its own for that; the next frame's comparison reads a copy      */
        /* taken before the rewrite, not this array.                          */
        /*                                                                    */
        /* NOTHING IN THIS LIBRARY CALLS THIS: the frames encode keeps every  */
        /* frame's indices in one buffer and crops where they lie.  It is     */
        /* public, kept for its callers.  Not a Try function: the copies are  */
        /* sized by the animation, and an out-of-memory for them is thrown    */
        /* to the caller.                                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrAllIn  : Indices for every frame, laid end to end.          */
        /*     iFrames   : How many frames are in it.                         */
        /*     iPixels   : Pixels per frame.                                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[][]  : One index array per frame.  No argument is tested  */
        /*                 here: a missing or short input throws.             */
        /*--------------------------------------------------------------------*/

        public static byte[][] GIF_SliceFrameIndices(byte[] arrAllIn, int iFrames,
                                                     int iPixels)
        {
            byte[][] arrOut;
            int      i;

            /* One slot per frame, each filled with its own copy below. */
            arrOut = new byte[iFrames][];

            for (i = 0; i < iFrames; i++)
            {   /* One frame per iteration, from its place in the stack. */
                arrOut[i] = new byte[iPixels];

                /* Its pixels copied out of the stack into it. */
                Array.Copy(arrAllIn, i * iPixels, arrOut[i], 0, iPixels);
            }

            /* The frames, the caller's to rewrite. */
            return(arrOut);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryQuantiseFrames:                                             */
        /*                                                                    */
        /* Builds one adaptive palette over the whole animation, then maps    */
        /* each frame into it SEPARATELY.                                     */
        /*                                                                    */
        /* THE SEPARATION IS THE POINT, and it is why this does not simply    */
        /* call GIF_TryQuantiseToPalette on the stack.  Floyd-Steinberg       */
        /* diffuses error downward and rightward; on a stacked image the      */
        /* bottom row of frame k would push its error into the top row of     */
        /* frame k+1, which is not adjacent to it in space or in time.  The   */
        /* result is a faint band across the top of every frame after the     */
        /* first.  Choosing the palette from the stack is unaffected -- the   */
        /* split only cares which colors are present -- so the stack is used  */
        /* for that and each frame is mapped on its own.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     frmIn          : The animation.                                */
        /*     imgStackIn     : Every frame's pixels in one buffer.           */
        /*     iTableEntries  : Entries the table will carry.                 */
        /*     bReserve       : true when index 0 is the transparent index.   */
        /*     bDither        : true applies Floyd-Steinberg per frame.       */
        /*     arrTableOut    : Receives the wire-form color table.           */
        /*     arrFramesOut   : Receives one index array per frame.           */
        /*     sReason        : Receives "" or why it was refused.            */
        /*     The set is not tested here.                                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool           : true when every frame was mapped.  This       */
        /*                      cover builds the palette and maps each frame  */
        /*                      itself, with one no-memory refusal of its     */
        /*                      own.                                          */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryQuantiseFrames(FRM_clsFrameSet frmIn,
                                                 IMG_clsBuffer imgStackIn,
                                                 int iTableEntries, bool bReserve,
                                                 bool bDither, out byte[] arrTableOut,
                                                 out byte[][] arrFramesOut,
                                                 out string sReason)
        {
            GIFQ_clsQuantPalette pal;
            byte[][]             arrFrames;
            int                  iPixels;
            int                  i;

            /* Fail closed; the palette builder below sets sReason. */
            arrTableOut  = null;
            arrFramesOut = null;

            if (!GIF_TryBuildQuantPalette(imgStackIn, iTableEntries, bReserve, bDither,
                                          out pal, out sReason))
            {   /* The palette builder declined; it says why. */
                return(false);
            }

            /* Every frame has the first one's pixel count. */
            iPixels   = frmIn.FRM_arrFrames[0].IMG_iWidth *
                        frmIn.FRM_arrFrames[0].IMG_iHeight;
            arrFrames = new byte[frmIn.FRM_arrFrames.Length][];

            try
            {   /* Each frame's index array and the dither's error buffer   */
                /* are sized by the frames, so no memory for any of them    */
                /* is answered false, as the Try promises.                  */
                for (i = 0; i < frmIn.FRM_arrFrames.Length; i++)
                {   /* One frame per iteration, mapped on its own. */
                    arrFrames[i] = new byte[iPixels];

                    if (bDither)
                    {   /* Diffuse each pixel's error into its undecided   */
                        /* neighbours, within this frame only.             */
                        GIF_QuantiseDither(frmIn.FRM_arrFrames[i], pal, arrFrames[i]);
                    }
                    else
                    {   /* Decide every pixel on its own. */
                        GIF_QuantiseThreshold(frmIn.FRM_arrFrames[i], pal, arrFrames[i]);
                    }
                }
            }
            catch (OutOfMemoryException)
            {   /* No memory for the frames' indices: refused, the frames   */
                /* named.                                                   */
                sReason = "GIF encode: no memory to map " + frmIn.FRM_arrFrames.Length.ToString() +
                          " frames of " + iPixels.ToString() + " pixels to their palette";
                return(false);
            }

            /* Handed over together. */
            arrTableOut  = GIF_BuildQuantTable(pal, iTableEntries);
            arrFramesOut = arrFrames;

            /* One palette for the animation, every frame mapped into it. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryQuantiseFramesInto:                                         */
        /*                                                                    */
        /* GIF_TryQuantiseFrames' work into the CALLER's buffers, in this     */
        /* order: the wire table (entries x 3 bytes or more), ONE index       */
        /* buffer for every frame (frame i at i x the canvas's pixels;        */
        /* frames x pixels bytes or more -- one buffer, as a C# array cannot  */
        /* be a view into another), the quantiser's scratch over the stack    */
        /* (four bytes a stacked pixel                                        */
        /* or more), ONE frame's error buffer (four ints a pixel, reused for  */
        /* every frame, dithering only), then the palette record and the      */
        /* lookup stack, each null to use this thread's own.  Each short      */
        /* buffer is refused; nothing is allocated past a thread's first      */
        /* call.  The jagged-array cover keeps its own per-frame arrays and   */
        /* shares the palette builder and the mappers rather than this.       */
        /* GIF_TryQuantiseFrames' header says why each frame is mapped alone. */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     frmIn          : The animation.                                */
        /*     imgStackIn     : Every frame's pixels in one buffer.           */
        /*     iTableEntries  : Entries the table will carry.                 */
        /*     bReserve       : true when index 0 is the transparent index.   */
        /*     bDither        : true applies Floyd-Steinberg per frame.       */
        /*     arrTable       : Receives the wire-form color table.           */
        /*     arrIndices     : Receives every frame's indices, frame i at    */
        /*                      i x pixels.                                   */
        /*     arrScratch     : The quantiser's scratch copy; overwritten.    */
        /*     aiWork         : One frame's error buffer, or null when not    */
        /*                      dithering.                                    */
        /*     palIo          : The palette record to build into, or null.    */
        /*     aiSearch       : The lookup stack, or null.                    */
        /*     sReason        : Receives "" or why it was refused.            */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool           : true when every frame was mapped.             */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryQuantiseFramesInto(FRM_clsFrameSet frmIn, IMG_clsBuffer imgStackIn,
                                                     int iTableEntries, bool bReserve, bool bDither,
                                                     byte[] arrTable, byte[] arrIndices, byte[] arrScratch,
                                                     int[] aiWork, GIFQ_clsQuantPalette palIo, int[] aiSearch,
                                                     out string sReason)
        {
            long lAll;
            int  iFrames;
            int  iPixels;
            int  i;

            /* Stays "" unless a refusal below replaces it. */
            sReason = "";

            /* Every frame has the first one's pixel count. */
            iFrames = frmIn.FRM_arrFrames.Length;
            iPixels = frmIn.FRM_arrFrames[0].IMG_iWidth * frmIn.FRM_arrFrames[0].IMG_iHeight;
            lAll    = (long)iFrames * (long)iPixels;

            if (arrTable == null || arrTable.Length < iTableEntries * GIF_RGB_STRIDE ||
                arrIndices == null || (long)arrIndices.Length < lAll ||
                (bDither && (aiWork == null || aiWork.Length < iPixels * GIF_CHANNELS)) ||
                (aiSearch != null && aiSearch.Length < GIF_QUANT_SEARCH_INTS))
            {   /* A buffer missing or shorter than the animation needs.  The   */
                /* set itself is not tested here.                               */
                sReason = "GIF encode: the frames' quantiser needs a " + (iTableEntries * GIF_RGB_STRIDE).ToString() +
                          "-byte table, " + lAll.ToString() + " index bytes, a dithered frame's " +
                          (iPixels * GIF_CHANNELS).ToString() + " error ints and a " +
                          GIF_QUANT_SEARCH_INTS.ToString() + "-int lookup stack";
                return(false);
            }

            /* The two small fixed tables: the caller's, or this thread's. */
            if (palIo == null)
            {   /* No caller record: this thread's, made on its first use. */
                if (Gif_palQuant == null)
                {   /* This thread's first: made now, its vectors by the build. */
                    Gif_palQuant = new GIFQ_clsQuantPalette();
                }
                palIo = Gif_palQuant;
            }

            if (aiSearch == null)
            {   /* No caller stack: this thread's, made on its first use. */
                if (Gif_aiQuantSearch == null)
                {   /* This thread's first: made now. */
                    Gif_aiQuantSearch = new int[GIF_QUANT_SEARCH_INTS];
                }
                aiSearch = Gif_aiQuantSearch;
            }

            /* The lookup stack's two halves in the one array. */
            palIo.GIFQ_arrSearchNode   = aiSearch;
            palIo.GIFQ_iSearchNodeBase = 0;
            palIo.GIFQ_arrSearchDist   = aiSearch;
            palIo.GIFQ_iSearchDistBase = GIF_QUANT_STACK_DEPTH;

            /* The palette over the whole stack, as the cover builds it. */
            if (!GIF_TryBuildQuantPaletteInto(imgStackIn, iTableEntries, bReserve, bDither, palIo, arrScratch,
                                              out sReason))
            {   /* The palette builder declined; it says why. */
                return(false);
            }

            for (i = 0; i < iFrames; i++)
            {   /* One frame per iteration, mapped on its own into its slot. */
                if (bDither)
                {   /* Error diffused within this frame only, its own ints. */
                    Gif_QuantiseDitherAt(frmIn.FRM_arrFrames[i], palIo, arrIndices, i * iPixels, aiWork);
                }
                else
                {   /* Decide every pixel on its own. */
                    Gif_QuantiseThresholdAt(frmIn.FRM_arrFrames[i], palIo, arrIndices, i * iPixels);
                }
            }

            /* The wire table into the caller's array (checked above). */
            GIF_TryFillQuantTable(palIo, iTableEntries, arrTable);

            /* One palette for the animation, every frame mapped into it. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryWriteOneFrame:                                              */
        /*                                                                    */
        /* Writes one animation frame: its control extension, its descriptor  */
        /* and its raster, cropped to the changed region when delta encoding. */
        /*                                                                    */
        /* THE DISPOSAL VALUE IS THE WHOLE DIFFERENCE BETWEEN THE TWO FORMS.  */
        /* Delta frames carry GIF_DISPOSE_KEEP, so each frame stays on the    */
        /* canvas for the next one to patch.  Full-canvas frames carry        */
        /* GIF_DISPOSE_BACKGROUND, which clears the canvas to transparent     */
        /* before the next frame draws and makes each one self-contained.     */
        /* GIF_ApplyPendingDisposal's header says why that reading of it.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut         : Destination.  Advanced past the frame.         */
        /*     frmIn         : The animation, for the delay.                  */
        /*     arrFramesIo   : Per-frame indices; the delta pass rewrites     */
        /*                     unchanged pixels in the current frame's array. */
        /*     arrPrevIn     : The previous frame's indices as they stood     */
        /*                     BEFORE the delta pass rewrote them -- what the */
        /*                     canvas shows once that frame has drawn -- or   */
        /*                     null for the first frame or a full-canvas      */
        /*                     write.  Read only.                             */
        /*     iFrame        : Which frame to write.                          */
        /*     iWidth        : Canvas width in pixels.                        */
        /*     iHeight       : Canvas height in pixels.                       */
        /*     bDelta        : true crops to the changed region and keeps     */
        /*                     each frame on the canvas.  With bReserve the   */
        /*                     region's unchanged pixels are written as the   */
        /*                     transparent index; without it each keeps its   */
        /*                     own index, which is what the canvas already    */
        /*                     shows -- the same picture, less compressed     */
        /*                     (GIF_FindChangedBounds' header).  The          */
        /*                     animation encoder always reserves with delta.  */
        /*     bReserve      : true when index 0 is the transparent index.    */
        /*     iMinCodeSize  : The LZW minimum code size for the table.       */
        /*     sReason       : Receives "" or why the frame was refused.      */
        /*     No argument is tested here; a null array or frame throws.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when the frame was written.               */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryWriteOneFrame(BYTEW_clsWriter bwOut, FRM_clsFrameSet frmIn,
                                                byte[][] arrFramesIo, byte[] arrPrevIn, int iFrame,
                                                int iWidth, int iHeight, bool bDelta,
                                                bool bReserve, int iMinCodeSize,
                                                out string sReason)
        {
            /* THE ALLOCATING FORM, kept for every existing caller: the one   */
            /* implementation, GIF_TryWriteOneFrameInto, given this frame's   */
            /* own array from its start, the crop and the LZW buffers made    */
            /* by it (the nulls).                                             */
            return(GIF_TryWriteOneFrameInto(bwOut, frmIn, arrFramesIo[iFrame], 0, arrPrevIn, iFrame, iWidth,
                                            iHeight, bDelta, bReserve, iMinCodeSize, null, null, null,
                                            out sReason));
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryWriteOneFrameInto:                                          */
        /*                                                                    */
        /* GIF_TryWriteOneFrame's work with this frame's indices at           */
        /* iFrameBase in arrFrameIo -- frame i of one buffer of every frame's */
        /* indices at i x the canvas's pixels, or a frame's own array at 0 -- */
        /* and the CALLER's crop buffer (width x height or more), pending     */
        /* sub-block and string table, each null to have it made.  It takes   */
        /* the one frame's buffer and base, since only that frame's indices   */
        /* are read or rewritten.  Coded where it lies:                       */
        /* a whole-canvas frame is never copied.                              */
        /* GIF_TryWriteOneFrame's header says what is written.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     bwOut         : Destination.  Advanced past the frame.         */
        /*     frmIn         : The animation, for the delay.                  */
        /*     arrFrameIo    : Holds this frame's indices; the delta pass     */
        /*                     rewrites its unchanged pixels.                 */
        /*     iFrameBase    : Where in arrFrameIo this frame starts.         */
        /*     arrPrevIn     : The previous frame's indices before its        */
        /*                     rewrite, from index 0, or null (the first      */
        /*                     frame, a full-canvas write).  Read only.       */
        /*     iFrame        : Which frame this is.                           */
        /*     iWidth        : Canvas width in pixels.                        */
        /*     iHeight       : Canvas height in pixels.                       */
        /*     bDelta        : true crops to the changed region.              */
        /*     bReserve      : true when index 0 is the transparent index.    */
        /*     iMinCodeSize  : The LZW minimum code size for the table.       */
        /*     arrCrop       : The crop buffer, or null to have one made.     */
        /*     arrPending    : The sub-block buffer, or null.                 */
        /*     aiStrings     : The string table, or null.                     */
        /*     sReason       : Receives "" or why the frame was refused.      */
        /*     No argument is tested here, and a short arrCrop is replaced    */
        /*     by one made for the frame.                                     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool          : true when the frame was written.               */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryWriteOneFrameInto(BYTEW_clsWriter bwOut, FRM_clsFrameSet frmIn,
                                                    byte[] arrFrameIo, int iFrameBase, byte[] arrPrevIn,
                                                    int iFrame, int iWidth, int iHeight, bool bDelta,
                                                    bool bReserve, int iMinCodeSize, byte[] arrCrop,
                                                    byte[] arrPending, int[] aiStrings, out string sReason)
        {
            int iLeft;
            int iTop;
            int iRight;
            int iBottom;
            int iDisposal;
            int iTransparent;

            /* Stays "" unless the raster writer below replaces it. */
            sReason = "";

            if (bReserve)
            {   /* Index 0 is declared and must not be drawn. */
                iTransparent = 0;
            }
            else
            {   /* No index is declared at all. */
                iTransparent = -1;
            }

            if (bDelta)
            {   /* Each frame stays on the canvas for the next to patch. */
                iDisposal = GIF_DISPOSE_KEEP;
            }
            else
            {   /* This decoder clears the canvas before the next frame,   */
                /* so each full-canvas frame is self-contained.            */
                iDisposal = GIF_DISPOSE_BACKGROUND;
            }

            /* The whole canvas, unless the delta test below narrows it. */
            iLeft   = 0;
            iTop    = 0;
            iRight  = iWidth;
            iBottom = iHeight;

            if (bDelta && iFrame > 0 && arrPrevIn != null)
            {   /* Crop to what actually changed, and mark the rest     */
                /* transparent so the previous frame shows through --   */
                /* or, with no index reserved, leave the rest its own   */
                /* index, which draws what is already there.            */
                /* Compared against the previous frame as it was        */
                /* quantised, never its rewritten array, in which a     */
                /* pixel left alone holds the transparent index and     */
                /* would read as changed in this frame.                 */
                if (!Gif_FindChangedBoundsAt(arrPrevIn, 0, arrFrameIo, iFrameBase,
                                             iWidth, iHeight, iTransparent, out iLeft,
                                             out iTop, out iRight, out iBottom))
                {   /* NOTHING CHANGED, which is legal and usually means the    */
                    /* caller wants a longer pause.  The frame still has to     */
                    /* exist, because the DELAY lives on it -- dropping the     */
                    /* frame would drop the pause.  One pixel is the smallest   */
                    /* thing that carries a delay: transparent when an index    */
                    /* is reserved, else its own unchanged index.               */
                    iLeft   = 0;
                    iTop    = 0;
                    iRight  = 1;
                    iBottom = 1;
                }
            }

            try
            {   /* THE WRITER GROWS WITH THE ANIMATION, so any write below   */
                /* can be the one that needs more room -- a small one        */
                /* included, once the buffer is near full -- and the crop    */
                /* is sized by the frame: no memory for either is answered   */
                /* false, as the Try promises.                               */

                /* The extension and the descriptor go ahead of the raster. */
                GIF_WriteFrameControl(bwOut, frmIn.FRM_arrDelaysMs[iFrame], iDisposal,
                                      iTransparent);

                /* Then the descriptor, at the rectangle. */
                GIF_WriteFrameDescriptor(bwOut, iLeft, iTop, iRight - iLeft, iBottom - iTop);

                if (iLeft == 0 && iTop == 0 && iRight == iWidth && iBottom == iHeight)
                {   /* The whole canvas: the frame's indices are already the   */
                    /* raster, coded where they lie, no copy.                  */
                    if (!Gif_TryEncodeLzwRasterAt(bwOut, arrFrameIo, iFrameBase, iWidth * iHeight, iMinCodeSize,
                                                  arrPending, aiStrings, out sReason))
                    {   /* The raster writer refused; it says why. */
                        return(false);
                    }
                }
                else
                {   /* A cropped rectangle out of the canvas, into the       */
                    /* caller's crop buffer or one made at its exact size.   */
                    if (arrCrop == null || arrCrop.Length < (iRight - iLeft) * (iBottom - iTop))
                    {   /* No crop buffer, or a short one: made for this frame. */
                        arrCrop = new byte[(iRight - iLeft) * (iBottom - iTop)];
                    }

                    /* The rectangle lifted out of the canvas into it. */
                    Gif_CropIndicesAt(arrFrameIo, iFrameBase, iWidth, iLeft, iTop, iRight - iLeft,
                                      iBottom - iTop, arrCrop);

                    if (!Gif_TryEncodeLzwRasterAt(bwOut, arrCrop, 0, (iRight - iLeft) * (iBottom - iTop),
                                                  iMinCodeSize, arrPending, aiStrings, out sReason))
                    {   /* The raster writer refused; it says why. */
                        return(false);
                    }
                }
            }
            catch (OutOfMemoryException)
            {   /* No memory for this frame: refused, the frame named.  A   */
                /* full fixed writer's InvalidOperationException is not     */
                /* caught: it passes to the caller, which counts the        */
                /* overflow.                                                */
                sReason = "GIF encode: frame " + iFrame.ToString() + ": no memory to write it, " +
                          bwOut.BYTEW_Length().ToString() + " bytes written so far";
                return(false);
            }

            /* One complete frame: control, descriptor and raster. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* GIF_TryEncodeFramesSizes:                                          */
        /*                                                                    */
        /* Checks an animation and options the way GIF_TryEncodeFrames does   */
        /* and gives the buffers GIF_TryEncodeFramesInto takes, without       */
        /* encoding, its sizes in this order: the                             */
        /* output bound (the still bound's raster per frame, each frame's     */
        /* control extension, descriptor, code size and terminator, plus the  */
        /* signature, screen, table, loop extension and trailer), the stack   */
        /* (every frame's RGBA end to end), the index buffer (every frame's   */
        /* indices, frame i at i x pixels), the quantiser's scratch and one   */
        /* frame's error ints (0 when every color of every frame fits, which  */
        /* it counts with this thread's seen-map, made on the thread's first  */
        /* call), and one frame's bytes                                       */
        /* (the crop and the two previous-frame copies each take that many).  */
        /* The small fixed tables are not sized here: GIF_TryEncodeFramesInto */
        /* takes each as null for this thread's own.  Every refusal is the    */
        /* encoder's, in its words.                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     frmIn         : The animation.  A null set throws              */
        /*                     ArgumentNullException.                         */
        /*     optIn         : Encode options, or null for the defaults.      */
        /*     iOutputBytes  : Receives the output bound.                     */
        /*     iStackBytes   : Receives the stack's bytes.                    */
        /*     iIndexBytes   : Receives the index buffer's bytes.             */
        /*     iScratchBytes : Receives the quantiser scratch's bytes, or 0.  */
        /*     iWorkInts     : Receives one frame's error ints, or 0.         */
        /*     iFrameBytes   : Receives one frame's pixel count.              */
        /*     sReason       : Receives "" or why the encode is refused.      */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool : true when the animation can be encoded and sizes stand. */
        /*--------------------------------------------------------------------*/

        public static bool GIF_TryEncodeFramesSizes(FRM_clsFrameSet frmIn, GIFOPT_clsEncodeOptions optIn,
                                                    out int iOutputBytes, out int iStackBytes,
                                                    out int iIndexBytes, out int iScratchBytes,
                                                    out int iWorkInts, out int iFrameBytes, out string sReason)
        {
            GIFOPT_clsEncodeOptions optUse;
            byte[]                  arrSamples;
            int[]                   aiSeen;
            long                    lStack;
            long                    lCodes;
            long                    lDataBytes;
            long                    lTotal;
            int                     iFrames;
            int                     iWidth;
            int                     iHeight;
            int                     iPixels;
            int                     iTableEntries;
            int                     iMinCodeSize;
            int                     iPerReset;
            int                     iUsable;
            int                     iCount;
            int                     iKey;
            int                     iFound;
            int                     f;
            int                     i;
            bool                    bHasHoles;
            bool                    bReserve;
            bool                    bDelta;
            bool                    bQuantise;

            /* Fail closed: no sizes unless every check passes. */
            iOutputBytes  = 0;
            iStackBytes   = 0;
            iIndexBytes   = 0;
            iScratchBytes = 0;
            iWorkInts     = 0;
            iFrameBytes   = 0;
            sReason       = "";

            if (frmIn == null)
            {   /* Missing argument, not bad data. */
                throw new ArgumentNullException("frmIn");
            }

            if (!FRM_clsFrameSet.FRM_TryValidate(frmIn, out sReason))
            {   /* The set is internally inconsistent; the validator says how. */
                sReason = "GIF encode: " + sReason;
                return(false);
            }

            /* The canvas, every frame the first one's size. */
            iFrames = frmIn.FRM_arrFrames.Length;
            iWidth  = frmIn.FRM_arrFrames[0].IMG_iWidth;
            iHeight = frmIn.FRM_arrFrames[0].IMG_iHeight;

            if (iWidth > GIF_MAX_DIMENSION || iHeight > GIF_MAX_DIMENSION)
            {   /* The logical screen fields are unsigned sixteen-bit. */
                sReason = "GIF encode: " + iWidth.ToString() + "x" + iHeight.ToString() +
                          " exceeds the largest screen a GIF can declare, " +
                          GIF_MAX_DIMENSION.ToString() + " per side";
                return(false);
            }

            if (optIn == null)
            {   /* Null options mean the defaults, everywhere in this library. */
                optUse = GIF_DefaultEncodeOptions();
            }
            else
            {   /* The caller's own settings. */
                optUse = optIn;
            }

            if (!GIF_TryResolveTableSize(optUse.GIFOPT_iPaletteSize, out iTableEntries, out sReason))
            {   /* A palette size outside the permitted range. */
                return(false);
            }

            if (!GIF_TryCheckFrames(frmIn, out bHasHoles, out sReason))
            {   /* A frame the wrong shape, partial alpha, or a delay that   */
                /* cannot be written.                                        */
                return(false);
            }

            if (optUse.GIFOPT_iLoopCount != GIFOPT_LOOP_FROM_FRAMES &&
                (optUse.GIFOPT_iLoopCount < 0 || optUse.GIFOPT_iLoopCount > GIF_MAX_LOOP_COUNT))
            {   /* A literal loop count outside the extension's two bytes. */
                sReason = "GIF encode: loop count " + optUse.GIFOPT_iLoopCount.ToString() +
                          " is outside 0.." + GIF_MAX_LOOP_COUNT.ToString() +
                          " and is not GIFOPT_LOOP_FROM_FRAMES";
                return(false);
            }

            if (optUse.GIFOPT_iLoopCount == GIFOPT_LOOP_FROM_FRAMES && frmIn.FRM_iLoopCount > GIF_MAX_LOOP_COUNT)
            {   /* The frame set's own count, deferred to, past the extension. */
                sReason = "GIF encode: the frame set's loop count " + frmIn.FRM_iLoopCount.ToString() +
                          " is past " + GIF_MAX_LOOP_COUNT.ToString() + ", the most a GIF can declare";
                return(false);
            }

            if (!GIF_TryResolveTransparency(optUse.GIFOPT_iTransparency, bHasHoles, out bReserve, out sReason))
            {   /* An unknown mode, or "none" asked of frames with holes. */
                return(false);
            }

            /* Delta encoding needs an index, so it reserves one. */
            bDelta = (iFrames > 1) && GIF_CanDeltaEncode(frmIn);

            if (bDelta && optUse.GIFOPT_iTransparency != GIF_TRANSPARENCY_NONE)
            {   /* Delta on: an index is required. */
                bReserve = true;
            }

            /* The stack's height, as GIF_TryStackFramesInto refuses it. */
            if (iHeight > (IMG_clsBuffer.IMG_MAX_DIMENSION / iFrames))
            {   /* Stacking would overflow what a buffer may describe: the   */
                /* stack's own refusal, in its words.                        */
                sReason = "GIF encode: " + iFrames.ToString() + " frames of " + iHeight.ToString() +
                          " rows cannot be stacked for palette selection";
                return(false);
            }

            /* The stack's bytes: every frame's RGBA, end to end. */
            lStack = (long)iWidth * (long)iHeight * (long)iFrames * GIF_CHANNELS;

            if (lStack > (long)int.MaxValue)
            {   /* The stack cannot be one array: refused in the words of   */
                /* IMG_TryAllocate's refusal (the stack's samples are its   */
                /* bytes), which callers already see.                       */
                sReason = "GIF encode: image needs " + lStack.ToString() +
                          " samples, which exceeds the maximum array length";
                return(false);
            }

            /* Whether every color of every frame fits the table: counted as   */
            /* the exact palette counts them, stopping at the first color      */
            /* past what the table holds; this thread's seen-map.              */
            iPixels = iWidth * iHeight;
            iUsable = iTableEntries;

            if (bReserve)
            {   /* Entry 0 is the hole, so one fewer color fits. */
                iUsable = iTableEntries - 1;
            }

            if (Gif_aiSeenMap == null)
            {   /* This thread's first count: its seen-map made now, kept. */
                Gif_aiSeenMap = new int[GIF_EXACT_SEEN_INTS];
            }

            /* The seen-map emptied, no color counted, nothing to quantise   */
            /* until one past the table's room is met.                       */
            aiSeen = Gif_aiSeenMap;
            Gif_MapClear(aiSeen, GIF_EXACT_SEEN_SLOTS);
            iCount    = 0;
            bQuantise = false;

            for (f = 0; f < iFrames && !bQuantise; f++)
            {   /* One frame per iteration. */
                arrSamples = frmIn.FRM_arrFrames[f].IMG_arrSamples8;

                for (i = 0; i < iPixels && !bQuantise; i++)
                {   /* One pixel per iteration, until a color does not fit. */
                    if (bReserve && arrSamples[(i * GIF_CHANNELS) + 3] == 0)
                    {   /* A hole names the reserved index. */
                        continue;
                    }

                    /* Red, green and blue packed into the map's key. */
                    iKey = ((int)arrSamples[i * GIF_CHANNELS] << 16) | ((int)arrSamples[(i * GIF_CHANNELS) + 1] << 8) |
                           (int)arrSamples[(i * GIF_CHANNELS) + 2];

                    if (!Gif_MapFind(aiSeen, GIF_EXACT_SEEN_SLOTS, iKey, out iFound))
                    {   /* A new color: a slot, or the quantiser. */
                        if (iCount >= iUsable)
                        {   /* One color too many for the table. */
                            bQuantise = true;
                        }
                        else
                        {   /* Remembered, one more slot taken. */
                            Gif_MapInsert(aiSeen, GIF_EXACT_SEEN_SLOTS, iKey, iCount);
                            iCount = iCount + 1;
                        }
                    }
                }
            }

            /* The minimum code size, as the encode works it: the table's   */
            /* width in bits, floored at two.                               */
            iMinCodeSize = GIF_ENCODE_MIN_WIDTH;

            while ((1 << iMinCodeSize) < iTableEntries)
            {   /* One doubling per iteration. */
                iMinCodeSize = iMinCodeSize + 1;
            }

            /* The still encoder's raster bound for one frame: at most a      */
            /* 12-bit code a pixel, a clear per refill, the first clear and   */
            /* the end code, two codes of slack.                              */
            iPerReset  = GIF_LZW_CODE_LIMIT - ((1 << iMinCodeSize) + 2) + 1;
            lCodes     = (long)iPixels + ((long)iPixels / (long)iPerReset) + 4;
            lDataBytes = ((lCodes * 12) + 7) / 8;

            /* The file: signature 6, screen 7, the table, the loop         */
            /* extension 19, the trailer 1, and per frame a control         */
            /* extension 8, a descriptor 10, the minimum code size 1, the   */
            /* data with its length bytes and the terminator 1.             */
            lTotal     = 6 + 7 + ((long)iTableEntries * GIF_RGB_STRIDE) + 19 + 1 +
                         (long)iFrames * (8 + 10 + 1 + lDataBytes +
                         ((lDataBytes + GIF_SUB_BLOCK_MAX - 1) / GIF_SUB_BLOCK_MAX) + 1);

            if (lTotal > (long)int.MaxValue)
            {   /* A file this large cannot be one array. */
                sReason = "GIF encode: " + iFrames.ToString() + " frames of " + iWidth.ToString() + "x" +
                          iHeight.ToString() + " have a worst-case file past two gigabytes";
                return(false);
            }

            /* The sizes. */
            iOutputBytes = (int)lTotal;
            iStackBytes  = (int)lStack;
            iIndexBytes  = iPixels * iFrames;
            iFrameBytes  = iPixels;

            if (bQuantise)
            {   /* The quantiser's scratch over the stack, and one frame's   */
                /* error ints when dithering.                                */
                iScratchBytes = (int)lStack;

                if (optUse.GIFOPT_bDither)
                {   /* Four error ints a pixel, one frame at a time. */
                    iWorkInts = iPixels * GIF_CHANNELS;
                }
            }

            /* An animation the encoder accepts. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* GIF_TryEncodeFramesInto:                                            */
        /*                                                                     */
        /* GIF_TryEncodeFrames' work into the CALLER's buffers, in this        */
        /* order: the stack, ONE index                                         */
        /* buffer for every frame (frame i at i x pixels), the quantiser's     */
        /* scratch and                                                         */
        /* one frame's error ints (only when the Sizes call reported them),    */
        /* the crop and the two previous-frame copies (one frame's bytes       */
        /* each), then the small fixed tables -- tblsIo, aiSeen, aiDictionary  */
        /* and aiSearch, each null to use this thread's own, as                */
        /* GIF_TryEncodeInto takes them -- and arrOut's window, from           */
        /* iOutOffset for at most iOutCapacity bytes, nothing outside it       */
        /* touched.  The Sizes bound always suffices; a file that does not     */
        /* fit is refused with bOverflow set.  NOTHING IS ALLOCATED HERE but   */
        /* the small per-call records and, on a thread's first use, the        */
        /* tables a null stands for.  GIF_TryEncodeFrames' header says what    */
        /* is written and why.                                                 */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     frmIn        : The animation.  A null set throws                */
        /*                    ArgumentNullException (from                      */
        /*                    GIF_TryEncodeFramesSizes).                       */
        /*     optIn        : Encode options, or null for the defaults.        */
        /*     arrStack     : The stack, its Sizes bytes or more; a short one  */
        /*                    is refused by GIF_TryStackFramesInto, the        */
        /*                    scratch and error ints by the quantiser.         */
        /*     arrIndices   : The index buffer, its Sizes bytes or more.       */
        /*     arrScratch   : The quantiser's scratch, or null.                */
        /*     aiWork       : One frame's error ints, or null.                 */
        /*     arrCrop      : The crop buffer, one frame's bytes or more.      */
        /*     arrSourceA   : A previous-frame copy, one frame's bytes or      */
        /*                    more, needed only for a delta encode.            */
        /*     arrSourceB   : The other copy, likewise.                        */
        /*     tblsIo       : The small tables object, or null.                */
        /*     aiSeen       : The colors-seen map, or null.                    */
        /*     aiDictionary : The LZW string table, or null.                   */
        /*     aiSearch     : The quantiser's lookup stack, or null.           */
        /*     arrOut       : The output array.  A null one throws             */
        /*                    ArgumentNullException.                           */
        /*     iOutOffset   : Where in it the file starts.                     */
        /*     iOutCapacity : How many bytes from there it may take.           */
        /*     iOutLength   : Receives the file's length from iOutOffset.      */
        /*     bOverflow    : true when the refusal is only that the file did  */
        /*                    not fit the window.                              */
        /*     sReason      : Receives "" or why the encode was refused.       */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool : true when a complete animated GIF is in arrOut's window. */
        /*---------------------------------------------------------------------*/

        public static bool GIF_TryEncodeFramesInto(FRM_clsFrameSet frmIn, GIFOPT_clsEncodeOptions optIn,
                                                   byte[] arrStack, byte[] arrIndices, byte[] arrScratch,
                                                   int[] aiWork, byte[] arrCrop, byte[] arrSourceA,
                                                   byte[] arrSourceB, GIFT_clsEncodeTables tblsIo, int[] aiSeen,
                                                   int[] aiDictionary, int[] aiSearch, byte[] arrOut,
                                                   int iOutOffset, int iOutCapacity, out int iOutLength,
                                                   out bool bOverflow, out string sReason)
        {
            GIFOPT_clsEncodeOptions optUse;
            IMG_clsBuffer           imgStack;
            BYTEW_clsWriter         bwOut;
            byte[]                  arrTable;
            byte[]                  arrPrev;
            byte[]                  arrThis;
            string                  sExact;
            int                     iOutputBytes;
            int                     iStackBytes;
            int                     iIndexBytes;
            int                     iScratchBytes;
            int                     iWorkInts;
            int                     iFrameBytes;
            int                     iTableEntries;
            int                     iColorCount;
            int                     iMinCodeSize;
            int                     iFrames;
            int                     iWidth;
            int                     iHeight;
            int                     iLoopCount;
            int                     i;
            bool                    bHasHoles;
            bool                    bReserve;
            bool                    bDelta;
            bool                    bTooMany;

            /* Fail closed: no file, no overflow, unless set below. */
            iOutLength = 0;
            bOverflow  = false;

            if (arrOut == null)
            {   /* No array to write into: a caller bug, so it throws. */
                throw new ArgumentNullException("arrOut");
            }

            if (iOutOffset < 0 || iOutCapacity < 0 ||
                ((long)iOutOffset + (long)iOutCapacity) > (long)arrOut.Length)
            {   /* The window is not inside the caller's array. */
                sReason = "GIF encode: the output window is not inside the buffer given";
                return(false);
            }

            /* Every refusal the encoder makes, and the buffers' sizes. */
            if (!GIF_TryEncodeFramesSizes(frmIn, optIn, out iOutputBytes, out iStackBytes, out iIndexBytes,
                                          out iScratchBytes, out iWorkInts, out iFrameBytes, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* The settings Sizes has already accepted, read again here. */
            if (optIn == null)
            {   /* Null options mean the defaults. */
                optUse = GIF_DefaultEncodeOptions();
            }
            else
            {   /* The caller's own settings. */
                optUse = optIn;
            }

            /* The set's geometry, as the sizes call read it. */
            iFrames = frmIn.FRM_arrFrames.Length;
            iWidth  = frmIn.FRM_arrFrames[0].IMG_iWidth;
            iHeight = frmIn.FRM_arrFrames[0].IMG_iHeight;

            /* The table size, the holes and the transparency, as the sizes    */
            /* call settled them (it refused anything that would fail here).   */
            GIF_TryResolveTableSize(optUse.GIFOPT_iPaletteSize, out iTableEntries, out sReason);
            GIF_TryCheckFrames(frmIn, out bHasHoles, out sReason);
            GIF_TryResolveTransparency(optUse.GIFOPT_iTransparency, bHasHoles, out bReserve, out sReason);

            /* Delta encoding, as the sizes call decided it: only when the     */
            /* frames allow it and the caller has not forbidden the index it   */
            /* needs.                                                          */
            bDelta = (iFrames > 1) && GIF_CanDeltaEncode(frmIn);

            if (bDelta && optUse.GIFOPT_iTransparency != GIF_TRANSPARENCY_NONE)
            {   /* Delta encoding is on, so an index is reserved. */
                bReserve = true;
            }
            else
            {   /* No delta: the frames cannot be, or the caller forbade the index. */
                bDelta = false;
            }

            /* The small fixed tables: the caller's, or this thread's own. */
            if (tblsIo == null)
            {   /* No caller tables object: this thread's. */
                if (Gif_tblsEncode == null)
                {   /* This thread's first encode: made now. */
                    Gif_tblsEncode = GIFT_clsEncodeTables.GIFT_Create();
                }
                tblsIo = Gif_tblsEncode;
            }

            if (aiSeen == null)
            {   /* No caller seen-map: this thread's (Sizes made it, and is done). */
                aiSeen = Gif_aiSeenMap;
            }

            if (aiDictionary == null)
            {   /* No caller dictionary: this thread's. */
                if (Gif_aiEncodeStrings == null)
                {   /* This thread's first encode: made now. */
                    Gif_aiEncodeStrings = new int[GIF_DICTIONARY_INTS];
                }
                aiDictionary = Gif_aiEncodeStrings;
            }

            if (aiSearch == null)
            {   /* No caller lookup stack: this thread's. */
                if (Gif_aiQuantSearch == null)
                {   /* This thread's first encode: made now. */
                    Gif_aiQuantSearch = new int[GIF_QUANT_SEARCH_INTS];
                }
                aiSearch = Gif_aiQuantSearch;
            }

            if (tblsIo.GIFT_arrTable == null || tblsIo.GIFT_arrTable.Length < GIF_PALETTE_ENTRIES * GIF_RGB_STRIDE ||
                tblsIo.GIFT_arrPending == null || tblsIo.GIFT_arrPending.Length < GIF_SUB_BLOCK_MAX ||
                tblsIo.GIFT_palQuant == null ||
                aiSeen.Length < GIF_EXACT_SEEN_INTS || aiDictionary.Length < GIF_DICTIONARY_INTS ||
                aiSearch.Length < GIF_QUANT_SEARCH_INTS)
            {   /* A fixed table missing or short: refused, naming every size. */
                sReason = "GIF encode: the tables need a " + (GIF_PALETTE_ENTRIES * GIF_RGB_STRIDE).ToString() +
                          "-byte color table, a palette record and a " + GIF_SUB_BLOCK_MAX.ToString() +
                          "-byte sub-block buffer, the maps " + GIF_EXACT_SEEN_INTS.ToString() + " and " +
                          GIF_DICTIONARY_INTS.ToString() + " ints and the lookup stack " +
                          GIF_QUANT_SEARCH_INTS.ToString() + " ints";
                return(false);
            }

            if (arrIndices == null || arrIndices.Length < iIndexBytes ||
                arrCrop == null || arrCrop.Length < iFrameBytes ||
                (bDelta && (arrSourceA == null || arrSourceA.Length < iFrameBytes ||
                            arrSourceB == null || arrSourceB.Length < iFrameBytes)))
            {   /* The indices, the crop or a needed previous-frame copy   */
                /* missing or short -- the copies needed for a delta       */
                /* encode only.                                            */
                sReason = "GIF encode: the index buffer must be " + iIndexBytes.ToString() +
                          " bytes or longer, and the crop and each previous-frame copy " +
                          iFrameBytes.ToString() + " bytes";
                return(false);
            }

            /* The stack, for the palette over every frame; its own refusal   */
            /* names a short array.                                           */
            if (!GIF_TryStackFramesInto(frmIn, arrStack, out imgStack, out sReason))
            {   /* No stack, or one too short. */
                return(false);
            }

            /* The exact palette over the whole animation first, into the     */
            /* tables object's table and the shared index buffer -- the       */
            /* stack's indices ARE every frame's, frame i at i x pixels, so   */
            /* no slicing; else the quantiser, each frame mapped alone.       */
            arrTable = tblsIo.GIFT_arrTable;
            if (!GIF_TryBuildExactPaletteInto(imgStack, iTableEntries, bReserve, arrTable, arrIndices, aiSeen,
                                              out iColorCount, out bTooMany, out sExact))
            {   /* Refused: quantise on too many colors, else stop. */
                if (!bTooMany)
                {   /* Not an overflow (not reachable with the buffers checked   */
                    /* above): the quantiser would not help.                     */
                    sReason = sExact;
                    return(false);
                }

                if (!GIF_TryQuantiseFramesInto(frmIn, imgStack, iTableEntries, bReserve, optUse.GIFOPT_bDither,
                                               arrTable, arrIndices, arrScratch, aiWork, tblsIo.GIFT_palQuant,
                                               aiSearch, out sReason))
                {   /* The quantiser declined; it says why. */
                    return(false);
                }
            }

            /* The LZW minimum code size: the table's width, floored at two. */
            iMinCodeSize = GIF_ENCODE_MIN_WIDTH;

            while ((1 << iMinCodeSize) < iTableEntries)
            {   /* One doubling per iteration, at most six. */
                iMinCodeSize = iMinCodeSize + 1;
            }

            if (optUse.GIFOPT_iLoopCount == GIFOPT_LOOP_FROM_FRAMES)
            {   /* The default: the frame set's own count. */
                iLoopCount = frmIn.FRM_iLoopCount;
            }
            else
            {   /* Any value in range, literally. */
                iLoopCount = optUse.GIFOPT_iLoopCount;
            }

            /* A writer over the caller's window, which never grows. */
            bwOut = BYTEW_clsWriter.BYTEW_OverWindow(arrOut, iOutOffset, iOutCapacity);

            try
            {   /* The whole file into the caller's window; the fixed writer   */
                /* throws InvalidOperationException at its end, the one        */
                /* overflow.                                                   */

                /* The signature, the screen and the global table. */
                GIF_WriteScreenDescriptor(bwOut, iWidth, iHeight, iTableEntries, arrTable);

                if (iLoopCount != 1)
                {   /* No extension means play once, so one is written only   */
                    /* for another count.                                     */
                    GIF_WriteLoopExtension(bwOut, iLoopCount);
                }

                /* The frames in order, no previous frame before the first. */
                arrPrev = null;

                for (i = 0; i < iFrames; i++)
                {   /* One frame per iteration, in order: a delta needs the last. */

                    /* No copy unless delta encoding needs one. */
                    arrThis = null;

                    if (bDelta)
                    {   /* This frame's indices before the delta pass rewrites    */
                        /* them, for the next frame to compare against: the two   */
                        /* copies alternate, so the previous one survives.        */
                        if ((i % 2) == 0)
                        {   /* Even frames into the first copy. */
                            arrThis = arrSourceA;
                        }
                        else
                        {   /* Odd frames into the second. */
                            arrThis = arrSourceB;
                        }

                        /* This frame's indices copied aside, as they are now. */
                        Array.Copy(arrIndices, i * iFrameBytes, arrThis, 0, iFrameBytes);
                    }

                    if (!GIF_TryWriteOneFrameInto(bwOut, frmIn, arrIndices, i * iFrameBytes, arrPrev, i, iWidth,
                                                  iHeight, bDelta, bReserve, iMinCodeSize, arrCrop,
                                                  tblsIo.GIFT_arrPending, aiDictionary, out sReason))
                    {   /* The frame writer refused; it says why. */
                        return(false);
                    }

                    /* This frame's copy is the next frame's previous. */
                    arrPrev = arrThis;
                }

                /* The trailer closes the stream. */
                bwOut.BYTEW_WriteU8(GIF_BLOCK_TRAILER);
            }
            catch (InvalidOperationException)
            {   /* The file did not fit the caller's window: an overflow. */
                bOverflow = true;
                sReason   = "GIF encode: the file does not fit the " + iOutCapacity.ToString() +
                            "-byte output; " + iOutputBytes.ToString() + " bytes always suffice";
                return(false);
            }

            /* The file's length from the window's start. */
            iOutLength = bwOut.BYTEW_Length();

            /* A complete animated GIF. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* GIF_TryEncodeFrames:                                                */
        /*                                                                     */
        /* THE PUBLIC ENTRY POINT FOR ANIMATION.  Writes an FRM_clsFrameSet as */
        /* a multi-frame GIF.  Public surface, documented for callers outside  */
        /* the library.                                                        */
        /*                                                                     */
        /* THE FRAMES ARRIVE FULLY COMPOSITED and are written back as a        */
        /* patch sequence, which is the inverse of what GIF_TryDecodeFrames    */
        /* does.  A caller never sees the patch form in either direction.      */
        /*                                                                     */
        /* TWO ENCODINGS, CHOSEN BY ONE PROPERTY OF THE ANIMATION:             */
        /*                                                                     */
        /*   DELTA, when no pixel ever goes opaque to transparent between      */
        /*   consecutive frames.  Frame 0 covers the screen; every later       */
        /*   frame is cropped to the rectangle that changed and marks          */
        /*   unchanged pixels with the transparent index, and every frame      */
        /*   carries disposal 1 so the one before it stays on the canvas.      */
        /*                                                                     */
        /*   FULL CANVAS, otherwise.  Every frame covers the screen and        */
        /*   carries disposal 2, which clears the canvas before the next one   */
        /*   draws, so each frame's transparency stands on its own as this     */
        /*   library's decoder clears it.  Quantisation can still approximate  */
        /*   colors.                                                           */
        /*   GIF_CanDeltaEncode's header explains why the delta form cannot    */
        /*   express a hole that OPENS.                                        */
        /*                                                                     */
        /* GIF_TRANSPARENCY_NONE FORCES THE SECOND FORM, because delta         */
        /* encoding has nothing to mark unchanged pixels with.  That costs     */
        /* coverage and usually size, not transparency; in either form a       */
        /* quantised palette can still approximate colors, and the byte size   */
        /* depends on the image.                                               */
        /*                                                                     */
        /* THE LOOP COUNT: THE OPTION IS READ LITERALLY, AND ONLY THE          */
        /* SENTINEL DEFERS TO THE FRAME SET.  Both FRM_clsFrameSet.            */
        /* FRM_iLoopCount and GIFOPT_clsEncodeOptions.GIFOPT_iLoopCount exist  */
        /* and mean the number of plays.  The default is the frame set: a      */
        /* round trip must not silently alter the count, because the decoder   */
        /* puts it into FRM_iLoopCount and an encoder that ignored it would    */
        /* turn "play 7 times" into "play forever" on every re-encode.         */
        /* GIFOPT_LOOP_FROM_FRAMES carries "defer" explicitly, so 0 can mean   */
        /* what it says.  Either way the count must fit the NETSCAPE           */
        /* extension's two bytes, 0 to GIF_MAX_LOOP_COUNT; one past it is      */
        /* refused rather than written.                                        */
        /*                                                                     */
        /* THE ALLOCATING FORM, kept for every existing caller:                */
        /* GIF_TryEncodeFramesSizes makes every refusal and sizes the buffers; */
        /* the stack (through IMG_TryAllocate), the indices, the quantiser's   */
        /* scratch and one frame's error ints when needed, then the crop, the  */
        /* two previous-frame copies and the output at its bound are made in   */
        /* a fixed order, each out-of-memory answered false in its own words,  */
        /* kept for the callers' sake; GIF_TryEncodeFramesInto, the one        */
        /* implementation, encodes into them, and the file is copied out at    */
        /* its own length.  The small fixed tables are this thread's own,      */
        /* made on its first encode.                                           */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     frmIn    : The animation.  Not modified.  A null set throws     */
        /*                ArgumentNullException (from                          */
        /*                GIF_TryEncodeFramesSizes).                           */
        /*     optIn    : Encode options, or null for the defaults.            */
        /*     arrOut   : Receives the complete file, or null on failure.      */
        /*     sReason  : Receives "" on success, or a short human-readable    */
        /*                cause.                                               */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool     : true when arrOut holds a complete animated GIF.      */
        /*---------------------------------------------------------------------*/

        public static bool GIF_TryEncodeFrames(FRM_clsFrameSet frmIn, GIFOPT_clsEncodeOptions optIn,
                                               out byte[] arrOut, out string sReason)
        {
            IMG_clsBuffer imgStack;
            byte[]        arrIndices;
            byte[]        arrScratch;
            byte[]        arrCrop;
            byte[]        arrSourceA;
            byte[]        arrSourceB;
            byte[]        arrBound;
            int[]         aiWork;
            int           iOutputBytes;
            int           iStackBytes;
            int           iIndexBytes;
            int           iScratchBytes;
            int           iWorkInts;
            int           iFrameBytes;
            int           iFrames;
            int           iWidth;
            int           iHeight;
            int           iWritten;
            bool          bOverflow;

            /* Fail closed: no file unless the last lines are reached. */
            arrOut = null;

            /* Every refusal the encoder makes, and its buffers' sizes. */
            if (!GIF_TryEncodeFramesSizes(frmIn, optIn, out iOutputBytes, out iStackBytes, out iIndexBytes,
                                          out iScratchBytes, out iWorkInts, out iFrameBytes, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            /* The set's geometry, as the sizes call read it. */
            iFrames = frmIn.FRM_arrFrames.Length;
            iWidth  = frmIn.FRM_arrFrames[0].IMG_iWidth;
            iHeight = frmIn.FRM_arrFrames[0].IMG_iHeight;

            /* EACH BUFFER IS MADE IN A FIXED ORDER, an out-of-memory at each   */
            /* refused in its own words, kept for the callers' sake: the        */
            /* stack first, through IMG_TryAllocate as GIF_TryStackFrames       */
            /* makes it.                                                        */
            if (!IMG_clsBuffer.IMG_TryAllocate(iWidth, iHeight * iFrames, IMG_clsBuffer.IMG_CHANNELS_RGBA,
                                               IMG_clsBuffer.IMG_BITS_8, out imgStack, out sReason))
            {   /* The image allocator's words, the encoder's prefix on them. */
                sReason = "GIF encode: " + sReason;
                return(false);
            }

            /* No quantiser buffers until the sizes ask for them. */
            arrScratch = null;
            aiWork     = null;

            try
            {   /* The indices next: a byte for each pixel of every frame. */
                arrIndices = new byte[iIndexBytes];
            }
            catch (OutOfMemoryException)
            {   /* The indexing words, the animation named. */
                sReason = "GIF encode: no memory to index " + iFrames.ToString() + " frames of " +
                          iWidth.ToString() + "x" + iHeight.ToString();
                return(false);
            }

            if (iScratchBytes > 0)
            {   /* Colors past the table: the quantiser's scratch over the stack. */
                try
                {   /* Sized by the stack. */
                    arrScratch = new byte[iScratchBytes];
                }
                catch (OutOfMemoryException)
                {   /* The quantiser's words, the stacked pixels counted. */
                    sReason = "GIF encode: no memory for a " + (iWidth * iHeight * iFrames).ToString() +
                              "-pixel quantiser scratch copy";
                    return(false);
                }
            }

            if (iWorkInts > 0)
            {   /* Dithering: one frame's error ints, reused per frame. */
                try
                {   /* Sized by a frame. */
                    aiWork = new int[iWorkInts];
                }
                catch (OutOfMemoryException)
                {   /* The frames' mapping words. */
                    sReason = "GIF encode: no memory to map " + iFrames.ToString() + " frames of " +
                              iFrameBytes.ToString() + " pixels to their palette";
                    return(false);
                }
            }

            try
            {   /* The crop, the two previous-frame copies and the output at   */
                /* its bound: the file's words.                                */
                arrCrop    = new byte[iFrameBytes];
                arrSourceA = new byte[iFrameBytes];
                arrSourceB = new byte[iFrameBytes];
                arrBound   = new byte[iOutputBytes];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the file's buffers, the animation named. */
                sReason = "GIF encode: no memory for the file of " + iFrames.ToString() +
                          " frames of " + iWidth.ToString() + "x" + iHeight.ToString();
                return(false);
            }

            /* The one implementation, the small tables this thread's own   */
            /* (the nulls); never an overflow, the output at its bound.     */
            if (!GIF_TryEncodeFramesInto(frmIn, optIn, imgStack.IMG_arrSamples8, arrIndices, arrScratch, aiWork,
                                         arrCrop, arrSourceA, arrSourceB, null, null, null, null, arrBound, 0,
                                         arrBound.Length, out iWritten, out bOverflow, out sReason))
            {   /* Refused; the reason stands. */
                return(false);
            }

            try
            {   /* The file at its own length, the caller's array. */
                arrOut = new byte[iWritten];
                Buffer.BlockCopy(arrBound, 0, arrOut, 0, iWritten);
            }
            catch (OutOfMemoryException)
            {   /* No memory for the caller's copy: the file's words. */
                arrOut  = null;
                sReason = "GIF encode: no memory for the file of " + iFrames.ToString() +
                          " frames of " + iWidth.ToString() + "x" + iHeight.ToString();
                return(false);
            }

            /* A complete animated GIF. */
            return(true);
        }
    }
}
