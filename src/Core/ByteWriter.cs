/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* ByteWriter.cs -- a growable output buffer for encoders           (BYTEW_)  */
/*----------------------------------------------------------------------------*/
/* The mirror of BYTER_clsReader, and every encoder's output sink.  The write */
/* methods pair one for one with the reader's reads, so an encoder and its    */
/* decoder read as reflections of each other and a mismatched endianness      */
/* between the two shows up as a visible asymmetry in the source rather than  */
/* as a corrupt file.                                                         */
/*                                                                            */
/* WHY NOT MemoryStream.  It has no big-endian writes, so every encoder would */
/* spell out the shifts at each call site -- which is exactly where an        */
/* endianness bug hides, and exactly what naming BYTEW_WriteU32BE prevents.   */
/* Nor is the live array the reason: MemoryStream's GetBuffer gives that      */
/* too, and MemoryStream is in the core library on both .NET and Mono.        */
/*                                                                            */
/* TWO KINDS OF WRITER.  The constructor makes one that grows its own array;  */
/* BYTEW_OverBuffer and BYTEW_OverWindow one fixed over a caller's array, or  */
/* a window of it, which refuses a write past its end (BYTEW_Reserve throws   */
/* InvalidOperationException).  The window form exists because a C# array     */
/* reference cannot start inside a buffer, so the writer carries the offset   */
/* itself.  Every write here returns nothing and throws on a failure -- a     */
/* full fixed writer, an invalid run, no memory to grow into.                 */
/*                                                                            */
/* GROWTH IS BY DOUBLING, which keeps the total copying done over the life of */
/* a buffer proportional to its final size rather than to its size squared.   */
/* Near the largest array a doubling no longer fits, and growth halves the    */
/* gap to that limit instead; each such growth copies the whole buffer, so    */
/* the bound holds only below about a gigabyte.  An encoder that knows how    */
/* big its output will be should say so at construction: an upper bound       */
/* avoids the regrowth entirely, a rough figure most of it.                   */
/*                                                                            */
/* PORTABILITY: pure array handling and integer arithmetic.  No BitConverter, */
/* whose byte order follows the host; the shifts below are explicit.          */
/*----------------------------------------------------------------------------*/

/* The framework: Array.Copy and the exceptions a caller's own bug raises. */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* BYTEW_clsWriter:                                                       */
    /* An append-only byte buffer: self-growing, or -- made by                */
    /* BYTEW_OverBuffer or BYTEW_OverWindow -- fixed over a caller's array or */
    /* a window of one, refusing a write past its end.  Sealed, for the same  */
    /* reason as BYTER_clsReader: the length and capacity invariant is the    */
    /* whole contract and a subclass could break it where no encoder would    */
    /* check.  There is nothing to release: the collector reclaims a growing  */
    /* writer's own array, and a fixed writer's array is the caller's         */
    /* throughout.                                                            */
    /*------------------------------------------------------------------------*/

    public sealed class BYTEW_clsWriter
    {
        /*--------------------------------------------------------------------*/
        /* Used when the caller gives no useful hint.  256 bytes is enough    */
        /* for a PNG header plus its first chunks, or a whole QOI header, so  */
        /* the common small cases never regrow at all.                        */
        /*--------------------------------------------------------------------*/

        private const int BYTEW_DEFAULT_CAPACITY = 256;  // bytes, before the first growth

        /*--------------------------------------------------------------------*/
        /* The buffer and how much of it is live.  The bytes written are the  */
        /* BYTEW_iCount bytes from index BYTEW_iBase -- 0 but for a writer    */
        /* over a caller's window.  The CAPACITY is BYTEW_arrBuffer.Length    */
        /* for a growing writer and BYTEW_iLimit for a fixed one, whose array */
        /* may run on past its window into bytes that are not the writer's.   */
        /* Everything past the written bytes is stale and must never be       */
        /* handed out.                                                        */
        /*--------------------------------------------------------------------*/

        private byte[] BYTEW_arrBuffer;                  // grows as BYTEW_GrowCapacity says (never, when BYTEW_bFixed); may hold stale tail bytes
        private int    BYTEW_iCount;                     // bytes actually written so far, from BYTEW_iBase
        private bool   BYTEW_bFixed;                     // true for a writer over a caller's buffer or window (BYTEW_OverBuffer, BYTEW_OverWindow): it never grows
        private int    BYTEW_iBase;                      // index of the first byte written: a window's offset (BYTEW_OverWindow), else 0
        private int    BYTEW_iLimit;                     // bytes a fixed writer may hold from BYTEW_iBase, its window's capacity; unread while the writer grows

        /*--------------------------------------------------------------------*/
        /* BYTEW_clsWriter (constructor):                                     */
        /*                                                                    */
        /* Creates an empty writer.  One constructor only, taking a capacity  */
        /* hint, because a parameterless sibling would be a second callable   */
        /* sharing this name -- so a caller with no useful estimate passes 0  */
        /* and gets the default.                                              */
        /*                                                                    */
        /* The hint is worth giving where it is known.  An encoder that has   */
        /* already computed its output size, as QOI's worst case and BMP's    */
        /* exact size both can be, avoids every regrowth and its copy by      */
        /* passing it here; BYTEW_ToArray still makes its one final copy.     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iInitialCapacity  : Expected output size in bytes.  Zero or    */
        /*                         negative means "no estimate", and the      */
        /*                         default is used.  Too small costs          */
        /*                         regrowths, too large the memory asked      */
        /*                         for; neither changes the bytes written.    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void              : An empty writer; no memory for its array   */
        /*                         throws OutOfMemoryException.               */
        /*--------------------------------------------------------------------*/

        public BYTEW_clsWriter(int iInitialCapacity)
        {
            int iCapacity;

            if (iInitialCapacity > 0)
            {   /* Caller supplied a real estimate; trust it. */
                iCapacity = iInitialCapacity;
            }
            else
            {   /* No estimate, or a nonsensical one; fall back to the default. */
                iCapacity = BYTEW_DEFAULT_CAPACITY;
            }

            /* A capacity of at least one, which BYTEW_GrowCapacity's        */
            /* doubling relies on to grow at all, and nothing written yet.   */
            BYTEW_arrBuffer = new byte[iCapacity];
            BYTEW_iCount    = 0;

            /* A growing writer starts its bytes at index 0 and has no window   */
            /* limit; BYTEW_OverWindow sets both for a fixed one.               */
            BYTEW_iBase  = 0;
            BYTEW_iLimit = 0;
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_OverBuffer:                                                  */
        /*                                                                    */
        /* A writer whose bytes go into the CALLER's array, from index 0, and */
        /* which never grows: a write past the array's end is refused         */
        /* (BYTEW_Reserve throws InvalidOperationException) before any byte   */
        /* of it is placed.  The buffer forms use it so an encode allocates   */
        /* no output of its own; the caller sizes the array from the form's   */
        /* sizing function, whose figure the output cannot pass, or passes a  */
        /* smaller one and is told when the output does not fit.  It is       */
        /* BYTEW_OverWindow over the whole array.                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrBuffer : the caller's array, written from index 0; must not */
        /*                 be null (a null throws ArgumentNullException).     */
        /*                                                                    */
        /* Returns:                                                           */
        /*     BYTEW_clsWriter : an empty writer over that array.             */
        /*--------------------------------------------------------------------*/

        public static BYTEW_clsWriter BYTEW_OverBuffer(byte[] arrBuffer)
        {
            if (arrBuffer == null)
            {   /* No array to write into: a caller bug, so it throws -- here,   */
                /* before the window below reads the array's length.             */
                throw new ArgumentNullException("arrBuffer");
            }

            /* The whole array as the window: from index 0, its length the   */
            /* capacity.                                                     */
            return(BYTEW_OverWindow(arrBuffer, 0, arrBuffer.Length));
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_OverWindow:                                                  */
        /*                                                                    */
        /* A writer over a WINDOW of the caller's array: its bytes go from    */
        /* index iOffset on, and it never grows -- a write that would pass    */
        /* iCapacity bytes from there is refused (BYTEW_Reserve throws        */
        /* InvalidOperationException) before any byte of it is placed, so the */
        /* array outside the window is never touched.  A C# array cannot be   */
        /* offset, so the writer carries the offset itself, and the buffer    */
        /* forms take their output window -- an array, an offset, a capacity  */
        /* -- through it.  BYTEW_Length and BYTEW_ToArray count from the      */
        /* window's start; BYTEW_Buffer hands out the whole array.            */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrBuffer : the caller's array; never null.                    */
        /*     iOffset   : the index the first byte is written at.            */
        /*     iCapacity : how many bytes from there the writer may use.  The */
        /*                 window must lie inside the array: a buffer form    */
        /*                 refuses one that does not, in words, before it     */
        /*                 gets here, so reaching here with one is a caller   */
        /*                 bug and throws.                                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     BYTEW_clsWriter : an empty writer over that window.            */
        /*--------------------------------------------------------------------*/

        public static BYTEW_clsWriter BYTEW_OverWindow(byte[] arrBuffer, int iOffset, int iCapacity)
        {
            BYTEW_clsWriter bwNew;

            if (arrBuffer == null)
            {   /* No array to write into: a caller bug, so it throws. */
                throw new ArgumentNullException("arrBuffer");
            }

            /* The window inside the array, the end summed in long so a large   */
            /* offset and capacity cannot wrap past int and pass as small.      */
            if (iOffset < 0 || iCapacity < 0 || ((long)iOffset + (long)iCapacity) > (long)arrBuffer.Length)
            {   /* The window runs outside the array: a caller bug. */
                throw new ArgumentOutOfRangeException("iCapacity");
            }

            /* An ordinary writer with the smallest start, then its array     */
            /* replaced by the caller's, the window set and growth switched   */
            /* off.                                                           */
            bwNew = new BYTEW_clsWriter(1);
            bwNew.BYTEW_arrBuffer = arrBuffer;
            bwNew.BYTEW_iBase     = iOffset;
            bwNew.BYTEW_iLimit    = iCapacity;
            bwNew.BYTEW_bFixed    = true;

            /* The writer, empty, over the caller's window. */
            return(bwNew);
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_Length:                                                      */
        /*                                                                    */
        /* Bytes written so far.  Note this is the LENGTH, not the capacity;  */
        /* the underlying array is usually larger and its tail is stale.      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int  : Count of live bytes, from the writer's first byte --    */
        /*            index 0, or a window's offset (BYTEW_OverWindow).       */
        /*--------------------------------------------------------------------*/

        public int BYTEW_Length()
        {
            /* The write cursor, which is also the live length. */
            return(BYTEW_iCount);
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_Buffer:                                                      */
        /*                                                                    */
        /* Exposes the LIVE internal array, without copying.                  */
        /*                                                                    */
        /* *** THE ARRAY CAN BE LONGER THAN THE DATA. *** Only the first      */
        /* BYTEW_Length() bytes are meaningful; anything after them is        */
        /* stale, and a caller that uses Length on this array instead of      */
        /* BYTEW_Length will read rubbish.  The reference is also invalidated */
        /* by the next write that triggers a growth.  For a writer over a     */
        /* window (BYTEW_OverWindow) it is the caller's whole array, and the  */
        /* meaningful bytes start at the window's offset, not at index 0.     */
        /*                                                                    */
        /* It exists so an encoder can CRC the chunk bytes it has just        */
        /* written without BYTEW_ToArray copying the entire output once per   */
        /* chunk.  Part of the writer's documented surface (the API           */
        /* reference's byte writers); nothing in this library calls it.  For  */
        /* anything else, use BYTEW_ToArray.                                  */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]  : The live buffer.  Valid only up to BYTEW_Length(),   */
        /*               and only until the next write that grows it.         */
        /*--------------------------------------------------------------------*/

        public byte[] BYTEW_Buffer()
        {
            /* Deliberately the live array, with the caveats above. */
            return(BYTEW_arrBuffer);
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_ToArray:                                                     */
        /*                                                                    */
        /* Returns a new array holding exactly the bytes written, trimmed to  */
        /* the live length.  This is what an encoder hands back to its caller */
        /* as the finished file.                                              */
        /*                                                                    */
        /* Always copies, and always should: handing out the internal buffer  */
        /* as a result would give the caller an array whose length lies about */
        /* its contents, and one that a later write could still mutate.       */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     None.                                                          */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte[]  : A new array of exactly BYTEW_Length() bytes, owned   */
        /*               outright by the caller; no memory for it throws      */
        /*               OutOfMemoryException.                                */
        /*--------------------------------------------------------------------*/

        public byte[] BYTEW_ToArray()
        {
            byte[] arrExact;

            /* An array of exactly the live length, and the live bytes in it,    */
            /* taken from the writer's first byte (a window's offset, else 0).   */
            arrExact = new byte[BYTEW_iCount];
            Array.Copy(BYTEW_arrBuffer, BYTEW_iBase, arrExact, 0, BYTEW_iCount);

            /* Exactly the live bytes, in an array the caller owns. */
            return(arrExact);
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_GrowCapacity:                                                */
        /*                                                                    */
        /* The capacity a buffer of lCapacity bytes grows to so that it holds */
        /* lNeeded: doubled until it fits, and -- once a doubling would pass  */
        /* the largest array -- halfway from the size reached to that limit   */
        /* instead, never less than lNeeded.  Public for testability: the     */
        /* growth near the limit can be checked without allocating two        */
        /* gigabytes.                                                         */
        /*                                                                    */
        /* WHY HALFWAY AND NOT EXACTLY lNeeded.  An exact fit leaves no room, */
        /* so each later small write would allocate and copy the whole buffer */
        /* again -- a copy per write, the quadratic encode the doubling is    */
        /* there to prevent -- just where the copies are largest.  Halving    */
        /* the gap leaves room every time, so later growths stay few, without */
        /* asking for the whole limit at once when far less is needed.        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     lCapacity : the present capacity, at least 1.                  */
        /*     lNeeded   : the bytes it must hold, more than lCapacity and at */
        /*                 most int.MaxValue.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     long      : the new capacity, from lNeeded to int.MaxValue.    */
        /*--------------------------------------------------------------------*/

        public static long BYTEW_GrowCapacity(long lCapacity, long lNeeded)
        {
            long lGrown;

            /* Doubled from the present size while a doubling stays within   */
            /* an int, which is every growth an ordinary encode makes.       */
            lGrown = lCapacity;

            while (lGrown < lNeeded && (lGrown * 2L) <= (long)int.MaxValue)
            {   /* One doubling per iteration, until it fits.  The loop,      */
                /* rather than a single doubling, covers a write far larger   */
                /* than the current capacity -- a whole scanline into a       */
                /* fresh writer, say.                                         */
                lGrown = lGrown * 2L;
            }

            if (lGrown < lNeeded)
            {   /* The next doubling would pass the limit: halfway to it   */
                /* instead, leaving room for the writes that follow.       */
                lGrown = lGrown + (((long)int.MaxValue - lGrown) / 2L);

                if (lGrown < lNeeded)
                {   /* The need lies nearer the limit than halfway: exactly   */
                    /* that, as nothing smaller holds it.                     */
                    lGrown = lNeeded;
                }
            }

            /* At least lNeeded, and within an int. */
            return(lGrown);
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_Reserve:                                                     */
        /*                                                                    */
        /* Ensures the buffer can hold iExtra more bytes, growing it if not.  */
        /* Private: every public write that adds bytes calls it first (a      */
        /* zero-length BYTEW_WriteBytes returns before it), so no encoder     */
        /* ever has to think about capacity.                                  */
        /*                                                                    */
        /* Growth doubles until the requirement fits, rather than growing to  */
        /* exactly what is needed, and near the largest array goes halfway to */
        /* it (BYTEW_GrowCapacity).  Growing exactly would make an encoder    */
        /* that appends one byte at a time reallocate and copy on EVERY byte, */
        /* turning a linear encode into a quadratic one.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iExtra  : Additional bytes about to be written.                */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : The buffer is large enough on return, or the method  */
        /*               threw because it could not be made so.               */
        /*--------------------------------------------------------------------*/

        private void BYTEW_Reserve(int iExtra)
        {
            byte[] arrGrown;
            long   lNeeded;
            long   lCapacity;

            /* In long, so the sum cannot wrap past int and pass as small. */
            lNeeded = (long)BYTEW_iCount + (long)iExtra;

            if (BYTEW_bFixed)
            {   /* A writer over a caller's buffer or window never grows,   */
                /* and its capacity is its window's, BYTEW_iLimit -- not    */
                /* the array's length, which may run on past the window     */
                /* into bytes that are not the writer's to touch.           */
                if (lNeeded <= (long)BYTEW_iLimit)
                {   /* Room in the window -- the common case, nothing allocated. */
                    return;
                }

                /* The write would pass the window's end, so it is refused here,   */
                /* before a byte is placed.  A buffer form catches this and        */
                /* answers that the caller's output buffer is too small.           */
                throw new InvalidOperationException("BYTEW_clsWriter: the caller's buffer of " +
                    BYTEW_iLimit.ToString() + " bytes cannot hold " + lNeeded.ToString());
            }

            if (lNeeded <= (long)BYTEW_arrBuffer.Length)
            {   /* Already big enough -- the overwhelmingly common case, and it allocates nothing. */
                return;
            }

            if (lNeeded > (long)int.MaxValue)
            {   /* Beyond any possible array.  An encoder producing two         */
                /* gigabytes from an image this library would accept means      */
                /* something above is badly wrong, so this raises rather than   */
                /* reporting.                                                   */
                throw new InvalidOperationException("BYTEW_clsWriter output would exceed the maximum array length");
            }

            /* The new size, grown from the present one so it holds lNeeded. */
            lCapacity = BYTEW_GrowCapacity((long)BYTEW_arrBuffer.Length, lNeeded);

            /* Only the live bytes move, and the old array goes: any reference     */
            /* BYTEW_Buffer handed out is stale from here, as its header says.     */
            /* A growing writer's bytes start at index 0 (BYTEW_iBase is a fixed   */
            /* writer's), so the copy runs from 0.                                 */
            arrGrown = new byte[(int)lCapacity];
            Array.Copy(BYTEW_arrBuffer, 0, arrGrown, 0, BYTEW_iCount);
            BYTEW_arrBuffer = arrGrown;
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_WriteU8:                                                     */
        /*                                                                    */
        /* Appends one byte.  Takes an int for symmetry with                  */
        /* BYTER_TryReadU8 and because callers almost always have an int in   */
        /* hand; only the low eight bits are used, and higher bits are        */
        /* discarded silently.                                                */
        /*                                                                    */
        /* Silently rather than by refusing, because masking to eight bits is */
        /* what every caller wants at these sites -- a computed pixel value,  */
        /* a packed bitfield -- and a check would turn ordinary arithmetic    */
        /* into an error path with no benefit.                                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iValue  : Value whose low eight bits are appended.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : The byte is appended and the length grows by one; a  */
        /*               full fixed writer throws InvalidOperationException   */
        /*               (from BYTEW_Reserve) and nothing is written.         */
        /*--------------------------------------------------------------------*/

        public void BYTEW_WriteU8(int iValue)
        {
            /* Room first: BYTEW_Reserve may replace the array written below. */
            BYTEW_Reserve(1);

            /* The low eight bits at the write position, and the position on. */
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount] = (byte)(iValue & 0xFF);
            BYTEW_iCount = BYTEW_iCount + 1;
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_WriteU16BE:                                                  */
        /*                                                                    */
        /* Appends a sixteen-bit value most significant byte first, the order */
        /* a JPEG marker segment's length and its frame header's dimensions   */
        /* use (the JPEG encoder is its caller).                              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iValue  : Value whose low sixteen bits are appended.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : Two bytes appended; a full fixed writer throws       */
        /*               InvalidOperationException and nothing is written.    */
        /*--------------------------------------------------------------------*/

        public void BYTEW_WriteU16BE(int iValue)
        {
            /* Room first, as in BYTEW_WriteU8. */
            BYTEW_Reserve(2);

            /* The high byte first, then the position on past both. */
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount]     = (byte)((iValue >> 8) & 0xFF);
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount + 1] = (byte)(iValue & 0xFF);
            BYTEW_iCount = BYTEW_iCount + 2;
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_WriteU16LE:                                                  */
        /*                                                                    */
        /* Appends a sixteen-bit value least significant byte first, the      */
        /* order GIF and BMP use.                                             */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iValue  : Value whose low sixteen bits are appended.           */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : Two bytes appended; a full fixed writer throws       */
        /*               InvalidOperationException and nothing is written.    */
        /*--------------------------------------------------------------------*/

        public void BYTEW_WriteU16LE(int iValue)
        {
            /* Room first, as in BYTEW_WriteU8. */
            BYTEW_Reserve(2);

            /* The low byte first, then the position on past both. */
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount]     = (byte)(iValue & 0xFF);
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount + 1] = (byte)((iValue >> 8) & 0xFF);
            BYTEW_iCount = BYTEW_iCount + 2;
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_WriteU32BE:                                                  */
        /*                                                                    */
        /* Appends a thirty-two-bit value most significant byte first.  Every */
        /* PNG chunk length and every PNG CRC goes out through this method,   */
        /* as do QOI's header width and height.                               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     uValue  : The value to append.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : Four bytes appended; a full fixed writer throws      */
        /*               InvalidOperationException and nothing is written.    */
        /*--------------------------------------------------------------------*/

        public void BYTEW_WriteU32BE(uint uValue)
        {
            /* Room first, as in BYTEW_WriteU8. */
            BYTEW_Reserve(4);

            /* The highest byte first, then the position on past all four. */
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount]     = (byte)((uValue >> 24) & 0xFFu);
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount + 1] = (byte)((uValue >> 16) & 0xFFu);
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount + 2] = (byte)((uValue >>  8) & 0xFFu);
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount + 3] = (byte)(uValue & 0xFFu);
            BYTEW_iCount = BYTEW_iCount + 4;
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_WriteU32LE:                                                  */
        /*                                                                    */
        /* Appends a thirty-two-bit value least significant byte first, the   */
        /* order BMP's header fields use.                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     uValue  : The value to append.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void    : Four bytes appended; a full fixed writer throws      */
        /*               InvalidOperationException and nothing is written.    */
        /*--------------------------------------------------------------------*/

        public void BYTEW_WriteU32LE(uint uValue)
        {
            /* Room first, as in BYTEW_WriteU8. */
            BYTEW_Reserve(4);

            /* The lowest byte first, then the position on past all four. */
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount]     = (byte)(uValue & 0xFFu);
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount + 1] = (byte)((uValue >>  8) & 0xFFu);
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount + 2] = (byte)((uValue >> 16) & 0xFFu);
            BYTEW_arrBuffer[BYTEW_iBase + BYTEW_iCount + 3] = (byte)((uValue >> 24) & 0xFFu);
            BYTEW_iCount = BYTEW_iCount + 4;
        }

        /*--------------------------------------------------------------------*/
        /* BYTEW_WriteBytes:                                                  */
        /*                                                                    */
        /* Appends a run of bytes from a source array.  The bulk path: pixel  */
        /* data, compressed chunk payloads, palettes.                         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrSrc   : Source array; must not be null (a null throws       */
        /*                ArgumentNullException).  Not modified.  It may be   */
        /*                the writer's own array (from BYTEW_Buffer), even    */
        /*                across growth: the old array lives on while the     */
        /*                caller holds it, and Array.Copy handles an overlap  */
        /*                as if through a temporary copy.                     */
        /*     iOffset  : Index of the first byte to copy; a negative one, or */
        /*                a run past the source's end, throws                 */
        /*                ArgumentOutOfRangeException.                        */
        /*     iLength  : Count of bytes to copy; likewise.  Zero is legal    */
        /*                and does nothing.                                   */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void     : iLength bytes appended; a full fixed writer throws  */
        /*                InvalidOperationException and nothing is written.   */
        /*--------------------------------------------------------------------*/

        public void BYTEW_WriteBytes(byte[] arrSrc, int iOffset, int iLength)
        {
            if (arrSrc == null)
            {   /* Caller bug: this is the encoder's own data, not file input. */
                throw new ArgumentNullException("arrSrc");
            }

            if (iOffset < 0 || iLength < 0)
            {   /* Negative index or count is a programming error, not bad data;   */
                /* one test covers both, so the exception names iOffset either     */
                /* way.                                                            */
                throw new ArgumentOutOfRangeException("iOffset");
            }

            /* Long arithmetic, same overflow reasoning as everywhere else a   */
            /* caller-supplied offset and length are added together.           */
            if (((long)iOffset + (long)iLength) > (long)arrSrc.Length)
            {   /* The requested run runs off the end of the source. */
                throw new ArgumentOutOfRangeException("iLength");
            }

            if (iLength == 0)
            {   /* Nothing to do; avoid a pointless Reserve and Array.Copy. */
                return;
            }

            /* Room first, as in BYTEW_WriteU8. */
            BYTEW_Reserve(iLength);

            /* The run at the write position, and the position on past it. */
            Array.Copy(arrSrc, iOffset, BYTEW_arrBuffer, BYTEW_iBase + BYTEW_iCount, iLength);
            BYTEW_iCount = BYTEW_iCount + iLength;
        }
    }
}
