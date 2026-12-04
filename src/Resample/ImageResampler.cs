/*----------------------------------------------------------------------------*/
/* SPDX-License-Identifier: MIT OR GPL-2.0-or-later                           */
/* Copyright (c) 2026 B. C. Services                                          */
/*                                                                            */
/* Dual-licensed at the recipient's choice -- see LICENSE in this folder for  */
/* the full terms of both licences.  GPL-2.0 full text in GPL-2.0.txt.        */
/*----------------------------------------------------------------------------*/
/* ImageResampler.cs -- image scaling                             (RESAMP_)   */
/*----------------------------------------------------------------------------*/
/* THE LINEAGE IS MIXED, DELIBERATELY, and the split is not where a reader    */
/* would guess.                                                               */
/*                                                                            */
/*   - THE MATHEMATICS IS TRANSCODED from stb_image_resize2.h v2.18           */
/*     (nothings/stb), public domain, which permits its use under this        */
/*     file's MIT OR GPL-2.0-or-later.  Specifically: the five filter         */
/*     kernels and                                                            */
/*     their support radii from its stbir__filter_* group, the pixel-centre   */
/*     and contributor-range arithmetic from                                  */
/*     stbir__calculate_coefficients_for_gather_upsample and its downsample   */
/*     counterpart, and the normalise-then-fold-the-edge order from           */
/*     stbir__cleanup_gathered_coefficients.                                  */
/*                                                                            */
/*   - THE PIPELINE IS OURS.  stb's is a gather/scatter architecture with     */
/*     ring buffers, split ranges, a coder dispatch table and roughly 2 500   */
/*     lines of the file INCLUDING ITSELF to generate per-layout and          */
/*     per-channel-count variants.  This library                              */
/*     takes stb's SCALAR reference path alone and leaves out that SIMD and   */
/*     worker-thread machinery; how its speed compares with stb's is not      */
/*     established.                                                           */
/*----------------------------------------------------------------------------*/
/* WHAT THIS FILE DOES: THE COEFFICIENTS AND THE TWO PASSES.                  */
/*                                                                            */
/* THE COEFFICIENTS -- the five filter kernels, their support radii, and the  */
/* contributor table for ONE axis: which input pixels feed each output pixel, */
/* and with what weights.  There is no image in any of it, so its expected    */
/* output is arithmetic a person can work out.  It is also the part whose     */
/* failures are least legible downstream: a table that is subtly wrong        */
/* produces an image that is slightly soft or slightly shifted EVERYWHERE,    */
/* which is precisely what a tolerance in a test hides.                       */
/*                                                                            */
/* THE RESIZE -- RESAMP_TryResize and the two passes that consume those       */
/* tables: horizontal into a FLOAT intermediate, vertical out of it, and one  */
/* clamp back at the very end.  Every channel count, every ratio.             */
/*                                                                            */
/* SIXTEEN-BIT SAMPLES go through the same pipeline, as do the degenerate     */
/* geometries: the intermediate is float and therefore depth-agnostic, so     */
/* 16-bit is a different source read and a different clamp ceiling, not a     */
/* second pipeline.  What it costs is four pass functions where there would   */
/* be two, because C# 5 has no way to write one loop over two element types   */
/* that does not either box every sample or widen the whole source first.     */
/*                                                                            */
/* NO SHAPE AN IMG_clsBuffer CAN HOLD IS REFUSED FOR ITS SHAPE: both sample   */
/* depths, all four channel counts, every ratio including a single pixel in   */
/* or out.  What can still refuse is SIZE: the intermediate (the new width by */
/* the old height) past the largest array, the output past what               */
/* IMG_TryAllocate admits, or any allocation past the memory there is, even   */
/* where the input and the output each fit.                                   */
/*----------------------------------------------------------------------------*/
/* THREE DECISIONS a reader would otherwise take for oversights.              */
/*                                                                            */
/* 1. THE INTERMEDIATE IS FLOAT, AND A SAMPLE IS ROUNDED EXACTLY ONCE.        */
/*    Quantising between the passes would round twice and throw away up to    */
/*    half a count per axis, which on a four-times downscale of a gradient    */
/*    can show as banding (the second pass's negative lobes can even magnify  */
/*    the first rounding).  It costs nothing structurally -- the intermediate */
/*    is a scratch array either way.                                          */
/*                                                                            */
/*    A FLOAT INTERMEDIATE IS ALSO WHY 16-BIT FITS SO EASILY.  A 24-bit       */
/*    mantissa represents every integer up to 16 777 216 exactly, so a        */
/*    full-scale 16-bit value is held to about a 256th of a count.  Each      */
/*    weighted addition rounds at that grain, and the errors accumulate over  */
/*    a run's terms, so the result is close rather than exact; for the short  */
/*    runs of an upscale it stays far below a count, and no bound is worked   */
/*    out here for a wide downscale's long ones.  Had the intermediate been   */
/*    the obvious int or short, 16-bit support would have needed a second     */
/*    pipeline rather than a second clamp; a double, or an int wide enough    */
/*    for scaled sums, would have served too, at more memory or more work.    */
/*                                                                            */
/* 2. HORIZONTAL FIRST, ALWAYS, rather than whichever order is cheaper.       */
/*    stb can do the vertical pass first when it estimates that cheaper, and  */
/*    on a large resize that is a real saving.  It is deliberately NOT done   */
/*    here: it doubles the pass code or forces a transpose.  Both libraries   */
/*    keep horizontal-first; whether the other order would pay on a given     */
/*    resize is for a profile to say.                                         */
/*                                                                            */
/* 3. ALPHA HAS A MODE, AND IT DEFAULTS TO PREMULTIPLIED.  Color is           */
/*    multiplied by coverage on the way into the intermediate and divided by  */
/*    it on the way out, so an invisible pixel contributes no color to its    */
/*    visible neighbours.  RESAMP_ALPHA_STRAIGHT turns that off and           */
/*    resamples every channel independently, alpha included, so resizing RGBA */
/*    equals resizing each channel alone in that mode always; premultiplied   */
/*    agrees with it EXACTLY on a wholly opaque picture, which takes the      */
/*    straight path, and, float rounding aside, wherever every pixel feeding  */
/*    an output pixel has the same nonzero alpha.                             */
/*----------------------------------------------------------------------------*/
/* HOW A SEPARABLE RESAMPLER WORKS, because the rest of this file assumes it. */
/*                                                                            */
/* Resizing an image is done one AXIS at a time: the source is resampled      */
/* horizontally into an intermediate of the new width and the old height,     */
/* and that intermediate is resampled vertically into the output.  The two    */
/* passes are identical in form, which is why the contributor table below     */
/* knows nothing about images -- it is built once per axis and used for every */
/* row or column on that axis.                                                */
/*                                                                            */
/* AN OUTPUT PIXEL IS A WEIGHTED SUM OF INPUT PIXELS.  For output pixel n the */
/* centre in input coordinates is (n + 0.5) * invScale, and every input pixel */
/* within the filter's support of that centre contributes, weighted by the    */
/* kernel evaluated at the distance between them.  The half-pixel offsets are */
/* not decoration: a pixel is a SAMPLE AT THE CENTRE OF A CELL, and dropping  */
/* the 0.5 shifts the whole image by half an output pixel -- which looks      */
/* almost right, which is what makes it dangerous.                            */
/*                                                                            */
/* THE KERNEL IS MEASURED IN DIFFERENT UNITS IN THE TWO DIRECTIONS, and this  */
/* is the single easiest thing to get wrong.                                  */
/*                                                                            */
/*   UPSAMPLING -- more output pixels than input.  Each output pixel reads a  */
/*   few input pixels around it, so the kernel keeps its natural width and is */
/*   measured in INPUT pixels.                                                */
/*                                                                            */
/*   DOWNSAMPLING -- fewer output pixels than input.  Each output pixel must  */
/*   average a whole neighbourhood of input pixels or the result aliases, so  */
/*   the kernel is STRETCHED by the ratio and is measured in OUTPUT pixels.   */
/*   A kernel that was not stretched would sample a handful of input pixels   */
/*   and ignore everything between them, which is point sampling wearing a    */
/*   filter's name and which produces the shimmering that a 4x downscale is   */
/*   most likely to show.                                                     */
/*                                                                            */
/* EVERY OUTPUT PIXEL'S WEIGHTS SUM TO ONE, to float rounding, enforced by    */
/* normalising after the kernel has been evaluated.  That is what makes a     */
/* flat image stay flat at every ratio and every filter, and it is a sharp    */
/* check -- but not a complete one: weights that sum to one at the wrong      */
/* offsets (a run shifted by a pixel, say) pass it and still move the image.  */
/*                                                                            */
/* EDGES CLAMP.  An output pixel near a border wants input pixels that do not */
/* exist; their weight is folded onto the nearest pixel that does, so the sum */
/* stays one and the border does not darken.  stb calls this STBIR_EDGE_CLAMP */
/* and it is the only edge mode this library exposes, as RESAMP_TryResize has */
/* no parameter for another.                                                  */
/*----------------------------------------------------------------------------*/

/* The framework: Math.Ceiling and Math.Floor for the axis arithmetic,   */
/* OutOfMemoryException, caught where the allocating forms make their    */
/* arrays, and ArgumentNullException, thrown for a missing record or     */
/* buffer.                                                               */
using System;

namespace GraphicsEncDec
{
    /*------------------------------------------------------------------------*/
    /* RSMPA_clsAxis:                                                         */
    /* The contributor table for ONE axis of one resize: for every output     */
    /* pixel, which input pixels feed it and with what weights.               */
    /*                                                                        */
    /* IT IS BUILT ONCE AND USED FOR EVERY ROW OR COLUMN, which is the whole  */
    /* point of a separable resampler and the reason this is a table rather   */
    /* than a calculation done per pixel.  A 512-wide resize evaluates the    */
    /* kernel a few thousand times here instead of a few million times in the */
    /* inner loop.                                                            */
    /*                                                                        */
    /* THE WEIGHTS ARE A RECTANGULAR TABLE, not a ragged one.  Every output   */
    /* pixel gets RSMPA_iMaxCount slots whether it needs them all or not, so  */
    /* the weights for output pixel n start at n * RSMPA_iMaxCount and the    */
    /* inner loop indexes without a second lookup.  The wasted slots grow     */
    /* with the output length -- each output pixel's unused tail -- and they  */
    /* buy a flat array in the hot path.                                      */
    /*                                                                        */
    /* IT IS PUBLIC so a caller can give RESAMP_TryResizeInto table storage   */
    /* of its own to reuse, and can read the weights RESAMP_TryResize keeps   */
    /* to itself -- to check them against hand-computed values, for one.      */
    /*------------------------------------------------------------------------*/

    public sealed class RSMPA_clsAxis
    {
        /* The table's identity, and the table itself. */
        public int     RSMPA_iInSize;                // input pixels on this axis
        public int     RSMPA_iOutSize;               // output pixels on this axis
        public int     RSMPA_iFilter;                // the RESAMP_FILTER_* this table was built with

        public int[]   RSMPA_arrFirst;               // one per output pixel: the first input pixel that contributes, always in range
        public int[]   RSMPA_arrCount;               // one per output pixel: how many consecutive input pixels contribute
        public float[] RSMPA_arrWeights;             // RSMPA_iOutSize * RSMPA_iMaxCount weights; output pixel n starts at n * RSMPA_iMaxCount
        public int     RSMPA_iMaxCount;              // the table's stride: a bound on every output pixel's run, not always the widest one stored
    }

    /*------------------------------------------------------------------------*/
    /* RESAMP_clsResampler:                                                   */
    /* Image scaling: the coefficient tables, and the resize that uses them.  */
    /* A null record, array or picture given to a caller-buffer form throws.  */
    /*                                                                        */
    /* PORTABILITY: pure array and floating-point work, no platform surface.  */
    /*------------------------------------------------------------------------*/

    public static class RESAMP_clsResampler
    {
        /*--------------------------------------------------------------------*/
        /* THE FIVE FILTERS a caller may ask RESAMP_TryResize for.            */
        /*                                                                    */
        /* THE NUMBERS ARE stb's OWN, deliberately.  Its stbir_filter enum    */
        /* gives BOX 1, TRIANGLE 2, CUBICBSPLINE 3, CATMULLROM 4 and MITCHELL */
        /* 5, and these five names map onto those five kernels one for one.   */
        /* Keeping the values identical means a reader comparing the two      */
        /* files is never doing arithmetic in their head, and it costs        */
        /* nothing.                                                           */
        /*                                                                    */
        /* ZERO IS DELIBERATELY NOT A FILTER.  stb reserves it for "pick one  */
        /* for me" and this library does not offer that -- so zero is the     */
        /* value an uninitialised variable holds, and it is REFUSED rather    */
        /* than quietly meaning BOX.  Same call GIFOPT_iPaletteSize makes.    */
        /*--------------------------------------------------------------------*/

        public const int RESAMP_FILTER_BOX        = 1;   // a trapezoid with one-pixel ramps; a true box at integer ratios
        public const int RESAMP_FILTER_TRIANGLE   = 2;   // linear; on upsampling this is bilinear interpolation
        public const int RESAMP_FILTER_CUBIC      = 3;   // the cubic B-spline, Mitchell-Netravali with B=1 C=0; smooth and blurring
        public const int RESAMP_FILTER_CATMULLROM = 4;   // an INTERPOLATING cubic spline; sharp, with an exact unit-scale kernel
        public const int RESAMP_FILTER_MITCHELL   = 5;   // Mitchell-Netravali with B=C=1/3; the usual compromise

        /*--------------------------------------------------------------------*/
        /* A weight whose MAGNITUDE is below this is treated as zero -- a     */
        /* small negative weight as well as a small positive one; the larger  */
        /* negative lobes are kept -- and flushed at build time so a filter   */
        /* tail is not multiplied a million times at run time.  stb flushes   */
        /* at build time too, for DENORMALS, with a far smaller               */
        /* stbir__small_float; this figure is not stb's.  It is small enough  */
        /* that one flushed RAW weight times a full sixteen-bit sample is     */
        /* under a tenth of a count; normalising by a total near one keeps it */
        /* about so, though a footprint whose total is small would scale it   */
        /* up, so that is not a bound on every final sample.                  */
        /*--------------------------------------------------------------------*/

        public const float RESAMP_SMALL_WEIGHT = 0.000001f;   // below this, a contribution is dropped

        /*--------------------------------------------------------------------*/
        /* THE TWO ALPHA MODES RESAMP_TryResize accepts.                      */
        /*                                                                    */
        /* WHAT THEY DECIDE.  Resampling averages pixels, and the question is */
        /* what the average of a VISIBLE pixel and an INVISIBLE one should    */
        /* be.  Take opaque red (255,0,0,255) beside fully transparent blue   */
        /* (0,0,255,0), averaged half and half:                               */
        /*                                                                    */
        /*     STRAIGHT        (128, 0, 128, 128)   half-transparent PURPLE   */
        /*     PREMULTIPLIED   (255, 0, 0,   128)   half-transparent RED      */
        /*                                                                    */
        /* The blue pixel is invisible and should contribute nothing.         */
        /* Straight alpha averages RGB as though it were data even where      */
        /* coverage is zero; premultiplied averages color times coverage, so  */
        /* an invisible pixel adds nothing.  (It works on the samples as      */
        /* stored: it ties color to coverage, but it does not make            */
        /* gamma-encoded values into linear light.)  The symptom of getting   */
        /* it wrong is a fringe of whatever color sits under the transparent  */
        /* region, wherever an output pixel mixes visible and transparent     */
        /* input -- at the edges of a transparent region, on a resize that    */
        /* blends across them.                                                */
        /*                                                                    */
        /* AND THIS LIBRARY FEEDS ITSELF THE TRIGGERING SHAPE.  GIF_clsCodec  */
        /* zero-fills its canvas, so every transparent pixel in a decoded GIF */
        /* carries RGB (0,0,0): decode a transparent GIF here, resize it here */
        /* with STRAIGHT, and its edges against transparency get a black      */
        /* halo.                                                              */
        /*                                                                    */
        /* STRAIGHT IS KEPT BECAUSE ALPHA IS NOT ALWAYS COVERAGE.  Where it   */
        /* is a MASK over real data, the RGB beneath alpha 0 is meaningful    */
        /* and premultiplying destroys it irrecoverably.  That caller knows   */
        /* who they are; the caller with an icon does not, which is why the   */
        /* default points the other way.                                      */
        /*                                                                    */
        /* ZERO IS A LEGAL VALUE HERE AND IS REFUSED FOR iFilter, AND THE     */
        /* INCONSISTENCY IS DELIBERATE.  An uninitialised FILTER has no       */
        /* correct meaning, so reading it as one would be inventing an answer */
        /* -- the same call GIFOPT_iPaletteSize makes about a palette of zero */
        /* colors.  An uninitialised ALPHA MODE does have a correct meaning:  */
        /* it says the caller has not thought about alpha, and the right      */
        /* thing to hand them is the behaviour that is correct when you have  */
        /* not.  So zero is not an unnamed sentinel here, it is a named       */
        /* constant that happens to be the default.                           */
        /*--------------------------------------------------------------------*/

        public const int RESAMP_ALPHA_PREMULTIPLIED = 0;   // the DEFAULT; correct for coverage alpha
        public const int RESAMP_ALPHA_STRAIGHT      = 1;   // every channel independent, alpha included

        /*--------------------------------------------------------------------*/
        /* Below this many counts of alpha, a pixel is not un-premultiplied   */
        /* and its color is written as zero.                                  */
        /*                                                                    */
        /* THE VALUE IS NOT ARBITRARY: it is the point at which the output    */
        /* ALPHA ITSELF ROUNDS TO ZERO.  Resamp_ClampToByte and its 16-bit    */
        /* twin add a half and truncate, so any alpha below 0.5 is stored as  */
        /* 0 and the pixel is invisible however its color is filled in.       */
        /* Dividing by an alpha that small would amplify float noise into a   */
        /* bright speckle nobody can see but a later compositing step might.  */
        /* Above it the division is well behaved -- with positive weights the */
        /* premultiplied color cannot exceed the alpha, both counted in       */
        /* samples (the color already scaled by coverage), so at alpha 0.6    */
        /* it is at most 0.6 and the quotient cannot exceed full scale; a     */
        /* negative lobe can pass it, and the final clamp holds that.         */
        /*--------------------------------------------------------------------*/

        private const float RESAMP_ALPHA_FLOOR = 0.5f;   // below this the stored alpha is 0 anyway

        /*--------------------------------------------------------------------*/
        /* Dimension limits.  The upper one is IMG_clsBuffer's own; the lower */
        /* one is that an axis of zero pixels has no centre to sample.        */
        /*--------------------------------------------------------------------*/

        public const int RESAMP_MIN_DIMENSION = 1;                                // a one-pixel axis is legal, and is exercised deliberately
        public const int RESAMP_MAX_DIMENSION = IMG_clsBuffer.IMG_MAX_DIMENSION;  // shared with the buffer, so the two cannot disagree

        /*--------------------------------------------------------------------*/
        /* RESAMP_FilterKernel:                                               */
        /*                                                                    */
        /* Evaluates one of the five filters at a distance from its centre.   */
        /*                                                                    */
        /* ALL FIVE ARE EVEN FUNCTIONS -- f(-x) equals f(x) -- which is why   */
        /* each folds a negative argument before doing anything else, and why */
        /* the callers below never care which side of the centre a sample     */
        /* falls on.  A kernel that was accidentally asymmetric would shift   */
        /* the image by a fraction of a pixel.                                */
        /*                                                                    */
        /* THE SCALE ARGUMENT IS USED BY EXACTLY ONE OF THEM.  Only the box   */
        /* trapezoid changes shape with the ratio; the other four are fixed   */
        /* curves and ignore it.  It is still passed to all five, because     */
        /* that is stb's signature and a caller should not have to know which */
        /* kernels care.                                                      */
        /*                                                                    */
        /* Transcoded from stb_image_resize2.h's stbir__filter_trapezoid,     */
        /* _triangle, _cubic, _catmullrom and _mitchell.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iFilter  : One of the RESAMP_FILTER_* constants.               */
        /*     fX       : Distance from the kernel's centre, in the units the */
        /*                caller is working in -- input pixels when           */
        /*                upsampling, output pixels when downsampling.        */
        /*     fScale   : The ratio the box filter widens by.  Ignored by the */
        /*                other four.                                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     float    : The weight, which may be NEGATIVE for Catmull-Rom   */
        /*                and Mitchell -- that is what makes them sharpen.    */
        /*--------------------------------------------------------------------*/

        public static float RESAMP_FilterKernel(int iFilter, float fX, float fScale)
        {
            float fHalf;
            float fTop;
            float fFlat;

            if (fX < 0.0f)
            {   /* Every kernel here is even, so only the magnitude matters. */
                fX = -fX;
            }

            if (iFilter == RESAMP_FILTER_BOX)
            {   /* A TRAPEZOID, not a rectangle, and the difference matters    */
                /* at non-integer ratios.  A true box would include or         */
                /* exclude a whole input pixel depending on which side of a    */
                /* boundary its centre fell, so a 2.5x downscale can show      */
                /* rows alternating between two brightnesses.  Ramping the     */
                /* edges over one pixel makes the transition continuous.  At   */
                /* an INTEGER ratio the ramps land exactly on pixel            */
                /* boundaries and the result is a true box, which is why the   */
                /* name is still honest.                                       */
                fHalf = fScale / 2.0f;
                fTop  = 0.5f + fHalf;

                if (fX >= fTop)
                {   /* Outside the trapezoid entirely. */
                    return(0.0f);
                }

                fFlat = 0.5f - fHalf;

                if (fX <= fFlat)
                {   /* On the flat top, where the weight is full. */
                    return(1.0f);
                }

                /* On one of the ramps, falling linearly to zero at fTop. */
                return((fTop - fX) / fScale);
            }

            if (iFilter == RESAMP_FILTER_TRIANGLE)
            {   /* Linear falloff over one pixel.  On upsampling this is   */
                /* exactly bilinear interpolation.                         */
                if (fX <= 1.0f)
                {   /* Inside the support. */
                    return(1.0f - fX);
                }

                /* Outside; contributes nothing. */
                return(0.0f);
            }

            if (iFilter == RESAMP_FILTER_CUBIC)
            {   /* The cubic B-spline.  It never goes negative, so it cannot   */
                /* overshoot or ring -- and it does not pass through the       */
                /* source samples either, so it BLURS even at scale 1.  That   */
                /* is a property of the curve rather than a defect.            */
                if (fX < 1.0f)
                {   /* The central lobe. */
                    return((4.0f + (fX * fX * ((3.0f * fX) - 6.0f))) / 6.0f);
                }

                if (fX < 2.0f)
                {   /* The outer lobe, falling to zero at two. */
                    return((8.0f + (fX * (-12.0f + (fX * (6.0f - fX))))) / 6.0f);
                }

                /* Outside the support. */
                return(0.0f);
            }

            if (iFilter == RESAMP_FILTER_CATMULLROM)
            {   /* An INTERPOLATING spline: it passes exactly through the   */
                /* source samples mathematically, though the two float      */
                /* passes and premultiplication can still keep a scale-1    */
                /* resize's bytes from matching.  Its outer lobe is         */
                /* negative, which sharpens edges and can overshoot into    */
                /* ringing on a hard one.                                   */
                if (fX < 1.0f)
                {   /* The central lobe. */
                    return(1.0f - (fX * fX * (2.5f - (1.5f * fX))));
                }

                if (fX < 2.0f)
                {   /* The negative outer lobe. */
                    return(2.0f - (fX * (4.0f + (fX * ((0.5f * fX) - 2.5f)))));
                }

                /* Outside the support. */
                return(0.0f);
            }

            if (iFilter == RESAMP_FILTER_MITCHELL)
            {   /* Mitchell-Netravali with B = C = 1/3, the compromise the      */
                /* authors chose to balance blurring against ringing.  Mildly   */
                /* negative outer lobe, so mildly sharpening.                   */
                if (fX < 1.0f)
                {   /* The central lobe. */
                    return((16.0f + (fX * fX * ((21.0f * fX) - 36.0f))) / 18.0f);
                }

                if (fX < 2.0f)
                {   /* The outer lobe. */
                    return((32.0f + (fX * (-60.0f + (fX * (36.0f - (7.0f * fX)))))) /
                           18.0f);
                }

                /* Outside the support. */
                return(0.0f);
            }

            /* NOT A FILTER THIS LIBRARY KNOWS.  Zero rather than a throw.       */
            /* Inside this file it is not reached: Resamp_TryCheckAxis refuses   */
            /* an unknown filter before either build's loop calls here, and a    */
            /* throw from that inner loop would be the worse answer.  The        */
            /* function is public, though, and validates nothing for a direct    */
            /* caller, who gets a weight of zero at every distance.  (A          */
            /* footprint that came out all zeroes would not normalise away in    */
            /* the axis builder: it falls back to taking one sample whole.)      */
            return(0.0f);
        }

        /*--------------------------------------------------------------------*/
        /* RESAMP_FilterSupport:                                              */
        /*                                                                    */
        /* How far from its centre a filter reaches before it is identically  */
        /* zero, which is what decides how many input pixels contribute.      */
        /*                                                                    */
        /* GET THIS TOO SMALL AND THE FILTER IS SILENTLY TRUNCATED -- the     */
        /* image is subtly wrong and the weights still sum to one, because    */
        /* normalisation hides the missing tail.  Get it too LARGE and the    */
        /* weights stay right, but the work is slower and the tables wider -- */
        /* wide enough, on a big axis, for an allocation to be refused.  Just */
        /* outside it, the kernel must actually be zero.                      */
        /*                                                                    */
        /* Transcoded from stb_image_resize2.h's stbir__support_trapezoid,    */
        /* _one and _two.                                                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iFilter  : One of the RESAMP_FILTER_* constants.               */
        /*     fScale   : The ratio the box filter widens by.  Ignored by the */
        /*                other four.                                         */
        /*                                                                    */
        /* Returns:                                                           */
        /*     float    : The radius, in the same units the kernel takes.     */
        /*--------------------------------------------------------------------*/

        public static float RESAMP_FilterSupport(int iFilter, float fScale)
        {
            if (iFilter == RESAMP_FILTER_BOX)
            {   /* Half the flat top plus half a pixel of ramp on each side. */
                return(0.5f + (fScale / 2.0f));
            }

            if (iFilter == RESAMP_FILTER_TRIANGLE)
            {   /* Reaches exactly one pixel. */
                return(1.0f);
            }

            if (iFilter == RESAMP_FILTER_CUBIC || iFilter == RESAMP_FILTER_CATMULLROM ||
                iFilter == RESAMP_FILTER_MITCHELL)
            {   /* All three cubics have a second lobe and reach two pixels. */
                return(2.0f);
            }

            /* Not a filter this library knows: RESAMP_TryBuildAxis refuses one   */
            /* before calling here; a direct caller, unchecked, gets zero.        */
            return(0.0f);
        }

        /*--------------------------------------------------------------------*/
        /* RESAMP_IsKnownFilter:                                              */
        /*                                                                    */
        /* Says whether a value names one of the five filters.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iFilter  : The value to check.                                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool     : true when it is a RESAMP_FILTER_* constant.         */
        /*--------------------------------------------------------------------*/

        public static bool RESAMP_IsKnownFilter(int iFilter)
        {
            /* The five are consecutive, which is stb's numbering and is the   */
            /* only reason a range test is honest here rather than a list.     */
            return(iFilter >= RESAMP_FILTER_BOX && iFilter <= RESAMP_FILTER_MITCHELL);
        }

        /*--------------------------------------------------------------------*/
        /* RESAMP_FilterName:                                                 */
        /*                                                                    */
        /* A short name for a filter, for a caller's log or interface.        */
        /* Public surface, kept for callers outside the library.              */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iFilter  : One of the RESAMP_FILTER_* constants.               */
        /*                                                                    */
        /* Returns:                                                           */
        /*     string   : The name, or "unknown" for anything else.           */
        /*--------------------------------------------------------------------*/

        public static string RESAMP_FilterName(int iFilter)
        {
            if (iFilter == RESAMP_FILTER_BOX)
            {   /* The trapezoid. */
                return("box");
            }

            if (iFilter == RESAMP_FILTER_TRIANGLE)
            {   /* Linear. */
                return("triangle");
            }

            if (iFilter == RESAMP_FILTER_CUBIC)
            {   /* The B-spline. */
                return("cubic");
            }

            if (iFilter == RESAMP_FILTER_CATMULLROM)
            {   /* The interpolating spline. */
                return("catmull-rom");
            }

            if (iFilter == RESAMP_FILTER_MITCHELL)
            {   /* B = C = 1/3. */
                return("mitchell");
            }

            /* Not one of the five. */
            return("unknown");
        }

        /*--------------------------------------------------------------------*/
        /* RESAMP_TryBuildAxis:                                               */
        /*                                                                    */
        /* Builds the contributor table for ONE axis in a new RSMPA_clsAxis   */
        /* of its own.  The allocating form, kept for every existing caller:  */
        /* it checks the axis, sizes and makes the table's three arrays and   */
        /* the scratch row (RESAMP_AxisSizes), and lets                       */
        /* RESAMP_TryBuildAxisInto -- the one implementation -- fill them.    */
        /* A caller building tables again and again should call               */
        /* RESAMP_TryBuildAxisInto with arrays of its own.  The table's       */
        /* element count is not tested against int's limit: the bound         */
        /* Resamp_AxisGeometry gives makes that needless here.                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iInSize   : Input pixels on this axis; at least one.           */
        /*     iOutSize  : Output pixels on this axis; at least one.          */
        /*     iFilter   : One of the RESAMP_FILTER_* constants.              */
        /*     axisOut   : Receives the complete table, or null on failure.   */
        /*     sReason   : Receives "" or why it was refused.                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when axisOut holds a usable table.            */
        /*--------------------------------------------------------------------*/

        public static bool RESAMP_TryBuildAxis(int iInSize, int iOutSize, int iFilter,
                                               out RSMPA_clsAxis axisOut, out string sReason)
        {
            RSMPA_clsAxis axis;
            float[] arrRaw;
            int iMaxCount;
            int iRawCount;

            /* Fail closed: both outputs are defined before any test runs. */
            axisOut = null;
            sReason = "";

            if (!Resamp_TryCheckAxis(iInSize, iOutSize, iFilter, out sReason))
            {   /* A size out of range or an unknown filter: refused before   */
                /* anything is allocated.                                     */
                return(false);
            }

            /* The table's stride and the scratch row's width, the same figures   */
            /* RESAMP_TryBuildAxisInto checks the arrays against.                 */
            RESAMP_AxisSizes(iInSize, iOutSize, iFilter, out iMaxCount, out iRawCount);

            /* The record the arrays hang on. */
            axis = new RSMPA_clsAxis();

            try
            {   /* The table's three arrays and the scratch row are sized by    */
                /* the axes, so running out of memory for any of them answers   */
                /* false with its reason, as a Try promises, rather than        */
                /* throwing out of the resize that asked for the axis.  The     */
                /* table is the output length TIMES the stride, which stays     */
                /* inside an int at the largest axes admitted                   */
                /* (Resamp_AxisGeometry says why).                              */
                axis.RSMPA_arrFirst   = new int[iOutSize];
                axis.RSMPA_arrCount   = new int[iOutSize];
                axis.RSMPA_arrWeights = new float[iOutSize * iMaxCount];
                arrRaw                = new float[iRawCount];
            }
            catch (OutOfMemoryException)
            {   /* No memory for the table: refused, saying how large.  One   */
                /* reason covers all four arrays.                             */
                sReason = "resample: no memory for an axis table of " + iOutSize.ToString() +
                          " outputs x " + iMaxCount.ToString() + " weights";
                return(false);
            }

            /* The one implementation, into the arrays just made. */
            if (!RESAMP_TryBuildAxisInto(iInSize, iOutSize, iFilter, axis, arrRaw, out sReason))
            {   /* Refused; its reason stands, and the part-built record and   */
                /* the scratch row are simply dropped for the collector.       */
                return(false);
            }

            /* Handed over only now that the table is complete. */
            axisOut = axis;

            /* A complete table: every output pixel's run and its weights. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* RESAMP_AxisSizes:                                                  */
        /*                                                                    */
        /* The sizes RESAMP_TryBuildAxisInto needs for one axis: the table's  */
        /* stride (how many weights each output pixel's run may hold) and the */
        /* scratch row's width.  The table's start and count arrays are each  */
        /* the output length, its weight array the output length times the    */
        /* stride.  The axis must be one Resamp_TryCheckAxis accepts.         */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iInSize   : Input pixels on this axis.                         */
        /*     iOutSize  : Output pixels on this axis.                        */
        /*     iFilter   : One of the RESAMP_FILTER_* constants.              */
        /*     iMaxCount : Receives the stride.                               */
        /*     iRawCount : Receives the scratch row's width.                  */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the sizes come back through the out arguments.          */
        /*--------------------------------------------------------------------*/

        public static void RESAMP_AxisSizes(int iInSize, int iOutSize, int iFilter,
                                            out int iMaxCount, out int iRawCount)
        {
            float fInvScale;
            float fOffsetScale;
            float fKernelScale;
            float fSupportIn;

            /* The geometry carries both sizes; the scales are not needed here. */
            Resamp_AxisGeometry(iInSize, iOutSize, iFilter, out fInvScale, out fOffsetScale,
                                out fKernelScale, out fSupportIn, out iRawCount, out iMaxCount);
        }

        /*--------------------------------------------------------------------*/
        /* Resamp_TryCheckAxis:                                               */
        /*                                                                    */
        /* Whether an axis can be built: both sizes within the range the      */
        /* resampler admits, and a filter it knows.  Shared by the cover and  */
        /* the Into form, so both refuse with the same words.                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iInSize   : Input pixels on this axis.                         */
        /*     iOutSize  : Output pixels on this axis.                        */
        /*     iFilter   : The filter asked for.                              */
        /*     sReason   : Receives "" or why it was refused.                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when the axis can be built.                   */
        /*--------------------------------------------------------------------*/

        private static bool Resamp_TryCheckAxis(int iInSize, int iOutSize, int iFilter,
                                                out string sReason)
        {
            /* Clear until a test below refuses. */
            sReason = "";

            if (iInSize < RESAMP_MIN_DIMENSION || iInSize > RESAMP_MAX_DIMENSION)
            {   /* An axis of no pixels has no centres to sample. */
                sReason = "resample: an input axis of " + iInSize.ToString() +
                          " pixels is outside the range " +
                          RESAMP_MIN_DIMENSION.ToString() + " to " +
                          RESAMP_MAX_DIMENSION.ToString();
                return(false);
            }

            if (iOutSize < RESAMP_MIN_DIMENSION || iOutSize > RESAMP_MAX_DIMENSION)
            {   /* Likewise for the output. */
                sReason = "resample: an output axis of " + iOutSize.ToString() +
                          " pixels is outside the range " +
                          RESAMP_MIN_DIMENSION.ToString() + " to " +
                          RESAMP_MAX_DIMENSION.ToString();
                return(false);
            }

            if (!RESAMP_IsKnownFilter(iFilter))
            {   /* Zero lands here, which is the point: an uninitialised     */
                /* filter is a caller mistake worth saying out loud rather   */
                /* than quietly meaning box.                                 */
                sReason = "resample: filter " + iFilter.ToString() +
                          " is not one of RESAMP_FILTER_BOX, _TRIANGLE, _CUBIC, " +
                          "_CATMULLROM or _MITCHELL";
                return(false);
            }

            /* Both sizes in range and the filter known. */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Resamp_AxisGeometry:                                               */
        /*                                                                    */
        /* The numbers an axis is built from: the inverse scale, the offset   */
        /* and kernel scales for the direction, the support in input pixels,  */
        /* the scratch row's width and the table's stride.  Shared by         */
        /* RESAMP_AxisSizes and RESAMP_TryBuildAxisInto, so the sizes a       */
        /* caller is told are exactly the ones the build uses.  The axis must */
        /* be one Resamp_TryCheckAxis accepts.                                */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iInSize      : Input pixels on this axis.                      */
        /*     iOutSize     : Output pixels on this axis.                     */
        /*     iFilter      : One of the RESAMP_FILTER_* constants.           */
        /*     fInvScale    : Receives input over output.                     */
        /*     fOffsetScale : Receives the factor that puts an offset in the  */
        /*                    kernel's units.                                 */
        /*     fKernelScale : Receives the kernel's scale argument.           */
        /*     fSupportIn   : Receives the support in input pixels.           */
        /*     iRawCount    : Receives the scratch row's width.               */
        /*     iMaxCount    : Receives the table's stride.                    */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void : the numbers come back through the out arguments.        */
        /*--------------------------------------------------------------------*/

        private static void Resamp_AxisGeometry(int iInSize, int iOutSize, int iFilter,
                                                out float fInvScale, out float fOffsetScale,
                                                out float fKernelScale, out float fSupportIn,
                                                out int iRawCount, out int iMaxCount)
        {
            float fScale;

            /* The ratio both ways: one decides the direction, the other   */
            /* places the centres in input coordinates.                    */
            fScale = (float)iOutSize / (float)iInSize;
            fInvScale = (float)iInSize / (float)iOutSize;

            if (fScale >= 1.0f)
            {   /* UPSAMPLING.  The kernel keeps its natural width and the        */
                /* offsets below are measured in INPUT pixels, so a unit step     */
                /* along the input is a unit step for the kernel.  Its scale      */
                /* argument is the INVERSE scale, as stb's gather passes it,      */
                /* and the box's support takes the same: only the box reads it,   */
                /* its flat top widening as the ratio grows, so a large upscale   */
                /* stays close to nearest-neighbour with a ramp one output        */
                /* pixel wide, and the support stops where its ramp ends.         */
                fOffsetScale = 1.0f;
                fKernelScale = fInvScale;
                fSupportIn   = RESAMP_FilterSupport(iFilter, fInvScale);
            }
            else
            {   /* DOWNSAMPLING.  The kernel is stretched to cover the whole   */
                /* input neighbourhood an output pixel averages, so the        */
                /* offsets are converted to OUTPUT pixels before the kernel    */
                /* sees them -- which is what multiplying by fScale does in    */
                /* the build -- and the support correspondingly widens in      */
                /* input pixels.  The kernel's scale argument is the same      */
                /* scale, as stb's scatter passes it.                          */
                fOffsetScale = fScale;
                fKernelScale = fScale;
                fSupportIn   = RESAMP_FilterSupport(iFilter, fScale) * fInvScale;
            }

            /* THE WIDEST ANY OUTPUT PIXEL's UNCLAMPED RANGE CAN BE, plus a      */
            /* slot of headroom for the rounding in the range arithmetic: the    */
            /* scratch row's width, computed once from the support rather than   */
            /* discovered by growing an array.                                   */
            iRawCount = (int)Math.Ceiling((double)(fSupportIn * 2.0f)) + 2;

            /* THE TABLE's STRIDE: the same width, unless the filter is wider      */
            /* than the whole image.  That is legal -- it happens on any large     */
            /* downscale -- and then the range still runs past both ends, but      */
            /* the fold lands every weight on one of the iInSize pixels that       */
            /* exist, so no stored run is longer than the image and the table      */
            /* needs no more.  Only what is STORED is capped: the range itself     */
            /* is evaluated whole into the scratch row, so every input pixel       */
            /* within the support keeps its weight.  The table is the output       */
            /* length TIMES this stride, which is at most twice the support in     */
            /* input pixels plus three: on an upscale at most six; on a            */
            /* downscale the product is at most 4 x in + 3 x out.  Either way it   */
            /* stays under seven times 2^24 at the largest axes admitted, which    */
            /* an int holds.                                                       */
            iMaxCount = iRawCount;

            if (iMaxCount > iInSize)
            {   /* A filter wider than the image: the stride is the image's width. */
                iMaxCount = iInSize;
            }
        }

        /*--------------------------------------------------------------------*/
        /* RESAMP_TryBuildAxisInto:                                           */
        /*                                                                    */
        /* Builds the contributor table for ONE axis: for every output pixel, */
        /* which input pixels feed it and with what weights -- into a record  */
        /* whose arrays the caller supplies, sized by RESAMP_AxisSizes, so a  */
        /* caller resizing image after image makes them once.  Arrays longer  */
        /* than needed are fine; shorter ones are refused.                    */
        /*                                                                    */
        /* THIS TABLE IS THE HEART OF THE RESAMPLER.  Once this table is      */
        /* right, the two passes that use it are loops.                       */
        /*                                                                    */
        /* THE FOUR STEPS, in the order stb does them and for the reasons its */
        /* source and this file's header give:                                */
        /*                                                                    */
        /*   1. CENTRE.  Output pixel n samples input coordinate              */
        /*      (n + 0.5) * invScale.  The half-pixels make the centres of    */
        /*      cells line up; dropping them shifts the image by half an      */
        /*      output pixel.                                                 */
        /*                                                                    */
        /*   2. RANGE.  Every input pixel whose centre is within the support  */
        /*      of that point contributes.  The range is computed UNCLAMPED,  */
        /*      so near a border it runs off the end of the image -- that is  */
        /*      deliberate and step 4 deals with it.                          */
        /*                                                                    */
        /*   3. NORMALISE.  Divide by the total so the weights sum to one.    */
        /*      Done BEFORE the edge fold, which is stb's order.  Folding     */
        /*      first would give the same answer in exact arithmetic --       */
        /*      folding moves weight around without changing the total --     */
        /*      though in float the two orders can differ in the last bits.   */
        /*      Following the source keeps the two diffable.                  */
        /*                                                                    */
        /*   4. FOLD THE EDGE.  A weight belonging to an input pixel that     */
        /*      does not exist is added to the nearest one that does.  The    */
        /*      sum stays one, so the border neither darkens nor brightens.   */
        /*                                                                    */
        /* THE UNITS DIFFER BETWEEN THE TWO DIRECTIONS and that is the single */
        /* easiest thing to get wrong here; this file's header explains why.  */
        /* Upsampling measures the kernel in INPUT pixels; downsampling       */
        /* stretches it and measures in OUTPUT pixels.                        */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iInSize   : Input pixels on this axis; at least one.           */
        /*     iOutSize  : Output pixels on this axis; at least one.          */
        /*     iFilter   : One of the RESAMP_FILTER_* constants.              */
        /*     axis      : The caller's record: its RSMPA_arrFirst and        */
        /*                 RSMPA_arrCount at least iOutSize long, its         */
        /*                 RSMPA_arrWeights at least iOutSize times the       */
        /*                 stride; its sizes and contents are set here.  A    */
        /*                 null record throws ArgumentNullException.          */
        /*     arrRaw    : The caller's scratch row, at least the width       */
        /*                 RESAMP_AxisSizes gives.  A null array throws the   */
        /*                 same.                                              */
        /*     sReason   : Receives "" or why it was refused.                 */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool      : true when axis holds a usable table; on false its  */
        /*                 contents are undefined.                            */
        /*--------------------------------------------------------------------*/

        public static bool RESAMP_TryBuildAxisInto(int iInSize, int iOutSize, int iFilter,
                                                   RSMPA_clsAxis axis, float[] arrRaw, out string sReason)
        {
            float fInvScale;
            float fOffsetScale;
            float fKernelScale;
            float fSupportIn;
            double dblCentre;
            float fOffset;
            float fWeight;
            float fTotal;
            int iRawCount;
            int iMaxCount;
            int iFirst;
            int iLast;
            int iRunFirst;
            int iRunLast;
            int iClamped;
            int iAt;
            int iCount;
            int n;
            int i;

            /* Clear until a test below refuses. */
            sReason = "";

            if (axis == null || arrRaw == null)
            {   /* A missing argument, not a bad axis: thrown, a caller's bug. */
                throw new ArgumentNullException("axis and arrRaw must both be given");
            }

            if (!Resamp_TryCheckAxis(iInSize, iOutSize, iFilter, out sReason))
            {   /* A size out of range or an unknown filter. */
                return(false);
            }

            /* The scales for this direction, the support, the scratch row's   */
            /* width and the table's stride.                                   */
            Resamp_AxisGeometry(iInSize, iOutSize, iFilter, out fInvScale, out fOffsetScale,
                                out fKernelScale, out fSupportIn, out iRawCount, out iMaxCount);

            if (axis.RSMPA_arrFirst == null || axis.RSMPA_arrCount == null || axis.RSMPA_arrWeights == null ||
                axis.RSMPA_arrFirst.Length < iOutSize || axis.RSMPA_arrCount.Length < iOutSize ||
                (long)axis.RSMPA_arrWeights.Length < (long)iOutSize * (long)iMaxCount ||
                arrRaw.Length < iRawCount)
            {   /* The caller's arrays are missing or too short for this axis. */
                sReason = "resample: an axis of " + iOutSize.ToString() + " outputs needs " +
                          iOutSize.ToString() + " starts and counts, " +
                          ((long)iOutSize * (long)iMaxCount).ToString() + " weights and a " +
                          iRawCount.ToString() + "-wide scratch row";
                return(false);
            }

            /* The table's identity and stride, set on the caller's record.    */
            /* Its arrays are the caller's and are left as they are, whether   */
            /* the build succeeds or not.                                      */
            axis.RSMPA_iInSize = iInSize;
            axis.RSMPA_iOutSize = iOutSize;
            axis.RSMPA_iFilter = iFilter;
            axis.RSMPA_iMaxCount = iMaxCount;

            for (n = 0; n < iOutSize; n++)
            {   /* One output pixel per iteration. */

                /* STEP 1: where this output pixel sits in input coordinates,     */
                /* in a double, as are the candidates' positions below.  A        */
                /* float holds every half pixel only below 2^23 and an axis may   */
                /* be twice that: past it the half rounds away, the weights       */
                /* land at the wrong offsets, and a scale-one axis no longer      */
                /* reproduces its input.  A double holds every coordinate an      */
                /* admitted axis reaches far more finely than any kernel needs;   */
                /* only the small offset is handed to the kernel as a float.      */
                dblCentre = ((double)n + 0.5) * (double)fInvScale;

                /* STEP 2: the unclamped range of input pixels within reach.    */
                /* The +0.5 and -0.5 convert a coordinate span into the pixel   */
                /* INDICES whose centres fall inside it.                        */
                iFirst = (int)Math.Floor(dblCentre - (double)fSupportIn + 0.5);
                iLast  = (int)Math.Floor(dblCentre + (double)fSupportIn - 0.5);

                if (iLast < iFirst)
                {   /* A support narrower than one pixel can leave the two   */
                    /* crossed, which stb guards the same way.  One pixel    */
                    /* always contributes.                                   */
                    iLast = iFirst;
                }

                if ((iLast - iFirst + 1) > iRawCount)
                {   /* A GUARD.  The range spans at most twice the support plus   */
                    /* one pixel, inside the scratch row's width by its           */
                    /* headroom slot, so by the arithmetic this does not fire;    */
                    /* it keeps the row's bounds from resting on that alone.      */
                    iLast = iFirst + iRawCount - 1;
                }

                /* Evaluate the kernel across that range, in the units this   */
                /* direction works in.                                        */
                fTotal = 0.0f;
                iCount = iLast - iFirst + 1;

                for (i = 0; i < iCount; i++)
                {   /* One candidate input pixel per iteration: its distance       */
                    /* from the centre in the kernel's units, worked in a double   */
                    /* and handed over as a float, then its weight.                */
                    fOffset = (float)((dblCentre - ((double)(iFirst + i) + 0.5)) * (double)fOffsetScale);
                    fWeight = RESAMP_FilterKernel(iFilter, fOffset, fKernelScale);

                    if (fWeight < RESAMP_SMALL_WEIGHT && fWeight > -RESAMP_SMALL_WEIGHT)
                    {   /* Flush a vanishing tail to a true zero. */
                        fWeight = 0.0f;
                    }

                    /* Kept, and counted toward the total. */
                    arrRaw[i] = fWeight;
                    fTotal = fTotal + fWeight;
                }

                /* STEP 3: normalise, so the weights sum to one and a flat   */
                /* image stays flat.                                         */
                if (fTotal > RESAMP_SMALL_WEIGHT || fTotal < -RESAMP_SMALL_WEIGHT)
                {   /* An ordinary filter footprint. */
                    for (i = 0; i < iCount; i++)
                    {   /* One weight per iteration. */
                        arrRaw[i] = arrRaw[i] / fTotal;
                    }
                }
                else
                {   /* A TOTAL AT OR NEAR ZERO: every weight flushed, or the   */
                    /* negative lobes of a cubic all but cancelling the rest   */
                    /* on a degenerate footprint.  Dividing by an exact zero   */
                    /* would give infinities, and by a tiny total would blow   */
                    /* the weights up, so the pixel falls back to taking one   */
                    /* sample whole.                                           */
                    for (i = 0; i < iCount; i++)
                    {   /* Clear the cancelled weights. */
                        arrRaw[i] = 0.0f;
                    }

                    /* The first candidate of the range, not its centre. */
                    arrRaw[0] = 1.0f;
                }

                /* STEP 4: fold anything outside the image onto the nearest   */
                /* pixel inside it, then write the run into the table.        */
                for (i = 0; i < iMaxCount; i++)
                {   /* Clear this output pixel's slots before accumulating. */
                    axis.RSMPA_arrWeights[(n * iMaxCount) + i] = 0.0f;
                }

                /* THE RUN IS THE CLAMPED RANGE.  iFirst and iLast are kept    */
                /* UNTOUCHED here and the clamped pair gets its own names --   */
                /* the fold below has to map each weight from its ORIGINAL     */
                /* input index onto its clamped home, so overwriting the       */
                /* original base would silently shift every weight near a      */
                /* border.  That is a one-character mistake that produces a    */
                /* picture which is right in the middle and wrong at the       */
                /* edges, so the two are named apart rather than reused.       */
                iRunFirst = RESAMP_ClampIndex(iFirst, iInSize);
                iRunLast  = RESAMP_ClampIndex(iLast, iInSize);

                /* What the two passes read for this output pixel.  The run   */
                /* lies inside the image, and clamping never moves two        */
                /* indices further apart, so it is no longer than the range   */
                /* either -- though a range wholly off one end clamps to an   */
                /* edge pixel outside it.  So it never passes the stride,     */
                /* which is the smaller of the two lengths.                   */
                axis.RSMPA_arrFirst[n] = iRunFirst;
                axis.RSMPA_arrCount[n] = iRunLast - iRunFirst + 1;

                for (i = 0; i < iCount; i++)
                {   /* One weight per iteration, onto its clamped home.  The   */
                    /* offset cannot fall outside the run: the clamp lands     */
                    /* every index in 0 .. iInSize-1, and the run spans from   */
                    /* the clamped first to the clamped last, so it contains   */
                    /* every clamped value by construction.                    */
                    iClamped = RESAMP_ClampIndex(iFirst + i, iInSize);
                    iAt      = iClamped - iRunFirst;

                    axis.RSMPA_arrWeights[(n * iMaxCount) + iAt] =
                        axis.RSMPA_arrWeights[(n * iMaxCount) + iAt] + arrRaw[i];
                }
            }

            /* A contributor table every row or column on this axis can use,   */
            /* every output pixel's run written into the caller's record.      */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* RESAMP_ClampIndex:                                                 */
        /*                                                                    */
        /* Brings a pixel index inside the image, which is the whole of the   */
        /* CLAMP edge mode.                                                   */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     iIndex  : The index, possibly outside the image.               */
        /*     iSize   : The axis length in pixels; positive for an in-range  */
        /*               result.                                              */
        /*                                                                    */
        /* Returns:                                                           */
        /*     int     : The index, brought into 0 .. iSize-1.                */
        /*--------------------------------------------------------------------*/

        public static int RESAMP_ClampIndex(int iIndex, int iSize)
        {
            if (iIndex < 0)
            {   /* Off the top or left. */
                return(0);
            }

            if (iIndex >= iSize)
            {   /* Off the bottom or right. */
                return(iSize - 1);
            }

            /* Already inside. */
            return(iIndex);
        }

        /*--------------------------------------------------------------------*/
        /*                                                                    */
        /*   THE RESIZE.  Everything above is per-axis arithmetic             */
        /*   with no image in it; everything below moves pixels.              */
        /*                                                                    */
        /*--------------------------------------------------------------------*/

        /*--------------------------------------------------------------------*/
        /* RESAMP_TryResize:                                                  */
        /*                                                                    */
        /* Scales an image into a new IMG_clsBuffer.  The allocating form,    */
        /* kept for every existing caller: it checks the request              */
        /* (Resamp_TryCheckResize), sizes and makes the two axis tables, the  */
        /* scratch row, the intermediate and the output picture               */
        /* (RESAMP_ResizeScratchSizes, IMG_TryAllocate), and lets             */
        /* RESAMP_TryResizeInto -- the one implementation -- fill them.  A    */
        /* caller that resizes again and again should call                    */
        /* RESAMP_TryResizeInto with storage of its own.                      */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     imgIn       : as RESAMP_TryResizeInto's.                       */
        /*     iNewWidth   : as RESAMP_TryResizeInto's.                       */
        /*     iNewHeight  : as RESAMP_TryResizeInto's.                       */
        /*     iFilter     : as RESAMP_TryResizeInto's.                       */
        /*     iAlphaMode  : as RESAMP_TryResizeInto's.                       */
        /*     imgOut      : Receives the scaled image, or null on failure.   */
        /*     sReason     : Receives "" or why the resize was refused.       */
        /*                                                                    */
        /* Returns:                                                           */
        /*     bool        : true when imgOut holds the scaled image.         */
        /*--------------------------------------------------------------------*/

        public static bool RESAMP_TryResize(IMG_clsBuffer imgIn, int iNewWidth,
                                            int iNewHeight, int iFilter,
                                            int iAlphaMode,
                                            out IMG_clsBuffer imgOut, out string sReason)
        {
            RSMPA_clsAxis axisWide;
            RSMPA_clsAxis axisTall;
            IMG_clsBuffer imgNew;
            float[] arrRaw;
            float[] arrMiddle;
            long lMiddleCount;
            int iWideMax;
            int iTallMax;
            int iRawCount;

            /* Fail closed: the out parameters are set before the first test. */
            imgOut = null;
            sReason = "";

            if (!Resamp_TryCheckResize(imgIn, iNewWidth, iNewHeight, iFilter, iAlphaMode, out sReason))
            {   /* No image, a bad one, a bad size, filter or mode, or an   */
                /* intermediate past an array: refused before allocating.   */
                return(false);
            }

            /* Every scratch size this resize needs. */
            RESAMP_ResizeScratchSizes(imgIn.IMG_iWidth, imgIn.IMG_iHeight, imgIn.IMG_iChannels,
                                      iNewWidth, iNewHeight, iFilter, out lMiddleCount,
                                      out iWideMax, out iTallMax, out iRawCount);

            try
            {   /* The two axis tables, the scratch row and the intermediate,    */
                /* each sized by the request, so running out of memory answers   */
                /* false with its size rather than throwing.                     */
                axisWide = new RSMPA_clsAxis();
                axisWide.RSMPA_arrFirst = new int[iNewWidth];
                axisWide.RSMPA_arrCount = new int[iNewWidth];
                axisWide.RSMPA_arrWeights = new float[iNewWidth * iWideMax];
                axisTall = new RSMPA_clsAxis();
                axisTall.RSMPA_arrFirst = new int[iNewHeight];
                axisTall.RSMPA_arrCount = new int[iNewHeight];
                axisTall.RSMPA_arrWeights = new float[iNewHeight * iTallMax];
                arrRaw = new float[iRawCount];
                arrMiddle = new float[(int)lMiddleCount];
            }
            catch (OutOfMemoryException)
            {   /* Not enough memory for the tables or the intermediate. */
                sReason = "resample: the intermediate needs " + lMiddleCount.ToString() +
                          " samples, more memory than is available";
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryAllocate(iNewWidth, iNewHeight, imgIn.IMG_iChannels,
                                               imgIn.IMG_iBitsPerSample, out imgNew, out sReason))
            {   /* The two axes accepted the sizes one at a time; their   */
                /* product can still be refused or not fit in memory.     */
                /* THE OUTPUT KEEPS THE SOURCE'S DEPTH: resizing is a     */
                /* geometry operation and has no business narrowing or    */
                /* widening a sample.                                     */
                sReason = "resample: the output buffer could not be allocated: " + sReason;
                return(false);
            }

            /* The one implementation, into the buffers just made. */
            if (!RESAMP_TryResizeInto(imgIn, iNewWidth, iNewHeight, iFilter, iAlphaMode,
                                      axisWide, axisTall, arrRaw, arrMiddle, imgNew, out sReason))
            {   /* Refused; its reason stands. */
                return(false);
            }

            /* Handed over only once the output is complete. */
            imgOut = imgNew;

            /* The scaled image, in arrays of its own. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* RESAMP_ResizeScratchSizes:                                          */
        /*                                                                     */
        /* The sizes RESAMP_TryResizeInto's buffers must have: the             */
        /* intermediate's sample count (the NEW width by the OLD height by     */
        /* the channels), each axis table's stride (its start and count arrays */
        /* are the new width or height, its weights that times the stride),    */
        /* and one scratch row wide enough for either axis.  The output        */
        /* picture is the new width and height at the input's channels and     */
        /* depth.  The request must be one Resamp_TryCheckResize accepts.      */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     iInWidth     : the input's width.                               */
        /*     iInHeight    : the input's height.                              */
        /*     iChannels    : the input's channels.                            */
        /*     iNewWidth    : the output's width.                              */
        /*     iNewHeight   : the output's height.                             */
        /*     iFilter      : the filter.                                      */
        /*     lMiddleCount : Receives the intermediate's sample count.        */
        /*     iWideMax     : Receives the horizontal table's stride.          */
        /*     iTallMax     : Receives the vertical table's stride.            */
        /*     iRawCount    : Receives the scratch row's width (both axes').   */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void : the sizes come back through the out arguments.           */
        /*---------------------------------------------------------------------*/

        public static void RESAMP_ResizeScratchSizes(int iInWidth, int iInHeight, int iChannels,
                                                     int iNewWidth, int iNewHeight, int iFilter,
                                                     out long lMiddleCount, out int iWideMax,
                                                     out int iTallMax, out int iRawCount)
        {
            int iTallRaw;

            /* Each axis's stride and scratch width; one row serves both,   */
            /* the axes being built one after the other.                    */
            RESAMP_AxisSizes(iInWidth, iNewWidth, iFilter, out iWideMax, out iRawCount);
            RESAMP_AxisSizes(iInHeight, iNewHeight, iFilter, out iTallMax, out iTallRaw);

            if (iTallRaw > iRawCount)
            {   /* The vertical axis needs the wider row. */
                iRawCount = iTallRaw;
            }

            /* The intermediate: the new width by the old height. */
            lMiddleCount = (long)iNewWidth * (long)iInHeight * (long)iChannels;
        }

        /*---------------------------------------------------------------------*/
        /* Resamp_TryCheckResize:                                              */
        /*                                                                     */
        /* Whether a resize can be done at all, before any buffer is sized:    */
        /* the source image present and consistent, the alpha mode known, both */
        /* axes buildable, and the intermediate within one array.  Shared by   */
        /* the cover and the Into form, so both refuse in the same words.      */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn      : the source image.                                  */
        /*     iNewWidth  : the output's width.                                */
        /*     iNewHeight : the output's height.                               */
        /*     iFilter    : the filter.                                        */
        /*     iAlphaMode : the alpha mode.                                    */
        /*     sReason    : Receives "" or why it was refused.                 */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool       : true when the resize can go ahead.                 */
        /*---------------------------------------------------------------------*/

        private static bool Resamp_TryCheckResize(IMG_clsBuffer imgIn, int iNewWidth, int iNewHeight,
                                                  int iFilter, int iAlphaMode, out string sReason)
        {
            string sInner;
            long lMiddleCount;

            /* Clear until a test below refuses. */
            sReason = "";

            if (imgIn == null)
            {   /* A null buffer is a caller mistake rather than bad data,     */
                /* but it is REPORTED rather than thrown, because a consumer   */
                /* checking one bool is the contract this library offers and   */
                /* a single exception escaping it would break that promise.    */
                sReason = "resample: no image was supplied";
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgIn, out sInner))
            {   /* Malformed geometry, a channel count outside 1 to 4, or the   */
                /* wrong sample array live for the declared depth.  Validate    */
                /* rather than trust, because the two passes index off these    */
                /* fields and a lie in any of them reads out of bounds.         */
                sReason = "resample: the source image is not usable: " + sInner;
                return(false);
            }

            /* THERE IS NO DEPTH REFUSAL HERE ANY MORE.  There was one --      */
            /* "this resampler works on 8-bit samples" -- and it was DELETED   */
            /* rather than edited, which is the whole reason that              */
            /* refusal was written to name the CAPABILITY and never the        */
            /* sub-step: a sentence that names a piece of work goes quietly    */
            /* stale when the work lands, and nothing complains.  This         */
            /* comment is the only trace, and it is here so the next person    */
            /* to add a temporary refusal writes it the same way.              */

            if (iAlphaMode != RESAMP_ALPHA_PREMULTIPLIED &&
                iAlphaMode != RESAMP_ALPHA_STRAIGHT)
            {   /* Zero IS legal here, unlike the filter -- see the constants   */
                /* above for why the two differ.  Anything else is a caller     */
                /* mistake worth naming rather than rounding toward a mode.     */
                sReason = "resample: alpha mode " + iAlphaMode.ToString() +
                          " is not RESAMP_ALPHA_PREMULTIPLIED or " +
                          "RESAMP_ALPHA_STRAIGHT";
                return(false);
            }

            /* THE AXIS CHECK IS THE ONE VALIDATOR FOR SIZES AND FILTERS, so a   */
            /* bad new width, a bad new height and an unknown filter refuse in   */
            /* the same words here as when a caller builds an axis directly.     */
            if (!Resamp_TryCheckAxis(imgIn.IMG_iWidth, iNewWidth, iFilter, out sReason))
            {   /* The horizontal axis was refused; its reason names the fault. */
                return(false);
            }

            if (!Resamp_TryCheckAxis(imgIn.IMG_iHeight, iNewHeight, iFilter, out sReason))
            {   /* Likewise the vertical axis. */
                return(false);
            }

            /* THE INTERMEDIATE CARRIES ITS OWN OVERFLOW RISK, and it is NOT    */
            /* the one IMG_TryAllocate guards.  That check covers the OUTPUT    */
            /* geometry; this array is the NEW width by the OLD height, a       */
            /* product neither buffer ever holds.  Upscaling a tall image       */
            /* horizontally is exactly the shape that makes it the largest      */
            /* of the three, so it is checked in long arithmetic before it is   */
            /* narrowed -- a wrapped count would size a small array that the    */
            /* first pass then runs off the end of.                             */
            lMiddleCount = (long)iNewWidth * (long)imgIn.IMG_iHeight * (long)imgIn.IMG_iChannels;

            if (lMiddleCount > (long)int.MaxValue)
            {   /* Individually legal sizes whose product does not fit an   */
                /* array index.                                             */
                sReason = "resample: the intermediate needs " +
                          lMiddleCount.ToString() +
                          " samples, which exceeds the maximum array length";
                return(false);
            }

            /* The resize can go ahead. */
            return(true);
        }

        /*---------------------------------------------------------------------*/
        /* RESAMP_TryResizeInto:                                               */
        /*                                                                     */
        /* The resize itself, into buffers the caller passes in -- sized by    */
        /* RESAMP_ResizeScratchSizes -- so a caller scaling image after image  */
        /* makes them once.  Every buffer may be longer than needed -- one     */
        /* large array reused for several sizes -- since every pass counts the */
        /* geometry, never an array's length; a shorter one is refused.  The   */
        /* output picture's SHAPE must be exactly the new size at the input's  */
        /* channels and depth, and a wrong one is refused.                     */
        /*                                                                     */
        /* Scales an image to a new size with one of the five filters;         */
        /* RESAMP_TryResize is the allocating form of the same resize.         */
        /*                                                                     */
        /* HOW IT WORKS, IN ONE PARAGRAPH.  A separable filter lets the two    */
        /* axes be done one at a time.  The source is resampled HORIZONTALLY   */
        /* into a float intermediate of the new width and the OLD height, and  */
        /* that intermediate is resampled VERTICALLY into the output.  Both    */
        /* passes read a contributor table built once per axis by              */
        /* RESAMP_TryBuildAxisInto, which is why the kernel is evaluated a few */
        /* thousand times in this function and not a few million times in the  */
        /* inner loops.                                                        */
        /*                                                                     */
        /* THE INPUT IS NEVER WRITTEN TO and the output is the caller's own    */
        /* picture, never the input, so a caller may keep using the source     */
        /* afterwards and may resize the same image repeatedly.                */
        /*                                                                     */
        /* WHY THERE IS NO SHORTCUT FOR "SAME SIZE".  Asking for the size the  */
        /* image already has runs the full pipeline, and that is correct       */
        /* rather than lazy: CUBIC and MITCHELL are BLURRING kernels and are   */
        /* meant to blur at scale 1, so returning a copy would silently give   */
        /* a caller a different answer from the one the filter names.          */
        /* TRIANGLE and CATMULLROM, whose weights at scale 1 are 1 and 0, come */
        /* back as their input -- but not guaranteed byte for byte: the float  */
        /* passes still round, and premultiplied mode clears the color under   */
        /* every pixel whose alpha rounds to zero.  CUBIC and MITCHELL do not  */
        /* come back as their input at all.                                    */
        /*                                                                     */
        /* THE RESULT KEEPS THE SOURCE'S DEPTH AND CHANNEL COUNT.  Resizing    */
        /* is a geometry operation; narrowing 16 bits to 8 on the way through  */
        /* would be a second, invisible decision, and a caller who wants it    */
        /* converts the depth itself: this library offers no depth converter   */
        /* (IMG_TryConvertChannels keeps the depth).                           */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     imgIn       : The image to scale.  Eight- OR sixteen-bit        */
        /*                   samples, 1 to 4 channels.  Not modified.          */
        /*     iNewWidth   : Width of the result in pixels; at least 1.        */
        /*     iNewHeight  : Height of the result in pixels; at least 1.       */
        /*     iFilter     : One of the RESAMP_FILTER_* constants.  Zero is    */
        /*                   refused rather than quietly defaulted.            */
        /*     iAlphaMode  : RESAMP_ALPHA_PREMULTIPLIED (0, the default and    */
        /*                   the right answer for coverage alpha) or           */
        /*                   RESAMP_ALPHA_STRAIGHT (1).  Has no effect on an   */
        /*                   image with no alpha channel, and is ACCEPTED      */
        /*                   rather than refused there, so a caller resizing   */
        /*                   a mixed set need not vary it per image.  A        */
        /*                   picture whose every alpha sample is at full scale */
        /*                   gives the straight result in either mode.         */
        /*     axisWide    : The caller's record for the horizontal table      */
        /*                   (RESAMP_TryBuildAxisInto's sizes).                */
        /*     axisTall    : The caller's record for the vertical table.       */
        /*     arrRaw      : The caller's scratch row, wide enough for both.   */
        /*     arrMiddle   : The caller's intermediate, at least the sample    */
        /*                   count RESAMP_ResizeScratchSizes gives.            */
        /*     imgOut      : The caller's output picture, exactly the new size */
        /*                   at the input's channels and depth, its sample     */
        /*                   array at least their count; filled here.          */
        /*     sReason     : Receives "" or why the resize was refused.        */
        /*                                                                     */
        /*     A null record, array or output picture throws                   */
        /*     ArgumentNullException.                                          */
        /*                                                                     */
        /* Returns:                                                            */
        /*     bool        : true when imgOut holds the scaled image; on false */
        /*                   its samples and the scratch are undefined.        */
        /*---------------------------------------------------------------------*/

        public static bool RESAMP_TryResizeInto(IMG_clsBuffer imgIn, int iNewWidth,
                                                int iNewHeight, int iFilter, int iAlphaMode,
                                                RSMPA_clsAxis axisWide, RSMPA_clsAxis axisTall,
                                                float[] arrRaw, float[] arrMiddle,
                                                IMG_clsBuffer imgOut, out string sReason)
        {
            string sInner;
            long lMiddleCount;
            float fAlphaMax;
            bool bPremultiply;
            bool bOpaque;
            int iAlphaChannel;
            int iChannels;
            int iSampleCount;
            int i;

            /* Clear until a test below refuses. */
            sReason = "";

            if (axisWide == null || axisTall == null || arrRaw == null || arrMiddle == null || imgOut == null)
            {   /* A missing buffer argument, not bad data: thrown, a caller's   */
                /* bug.                                                          */
                throw new ArgumentNullException("axisWide, axisTall, arrRaw, arrMiddle and imgOut must all be given");
            }

            if (!Resamp_TryCheckResize(imgIn, iNewWidth, iNewHeight, iFilter, iAlphaMode, out sReason))
            {   /* No image, a bad one, a bad size, filter or mode, or an   */
                /* intermediate past an array.                              */
                return(false);
            }

            /* The intermediate's size, which the check kept within an int. */
            lMiddleCount = (long)iNewWidth * (long)imgIn.IMG_iHeight * (long)imgIn.IMG_iChannels;

            if ((long)arrMiddle.Length < lMiddleCount)
            {   /* The caller's intermediate is too short. */
                sReason = "resample: the intermediate needs " + lMiddleCount.ToString() +
                          " samples; the buffer given holds " + arrMiddle.Length.ToString();
                return(false);
            }

            if (!IMG_clsBuffer.IMG_TryValidate(imgOut, out sInner) ||
                imgOut.IMG_iWidth != iNewWidth || imgOut.IMG_iHeight != iNewHeight ||
                imgOut.IMG_iChannels != imgIn.IMG_iChannels ||
                imgOut.IMG_iBitsPerSample != imgIn.IMG_iBitsPerSample)
            {   /* The output picture is not exactly the result's shape (a   */
                /* longer sample array passes IMG_TryValidate; its shape     */
                /* must still match).                                        */
                sReason = "resample: the output picture must be " + iNewWidth.ToString() + "x" +
                          iNewHeight.ToString() + " with " + imgIn.IMG_iChannels.ToString() +
                          " channels at " + imgIn.IMG_iBitsPerSample.ToString() + " bits";
                return(false);
            }

            /* The two tables, built into the caller's records; a record or   */
            /* the scratch row too short is refused with its sizes.           */
            if (!RESAMP_TryBuildAxisInto(imgIn.IMG_iWidth, iNewWidth, iFilter, axisWide, arrRaw, out sReason))
            {   /* The horizontal table could not be built in the buffers given. */
                return(false);
            }

            if (!RESAMP_TryBuildAxisInto(imgIn.IMG_iHeight, iNewHeight, iFilter, axisTall, arrRaw, out sReason))
            {   /* Likewise the vertical table. */
                return(false);
            }

            /* The output keeps it, so it serves the whole function. */
            iChannels = imgIn.IMG_iChannels;

            /* WHICH CHANNEL IS ALPHA, OR -1 WHEN THERE IS NONE.  Exactly two   */
            /* of the four layouts carry one and in both it is LAST:            */
            /* GRAY_ALPHA is luminance then alpha, RGBA is red green blue       */
            /* then alpha.  Deriving it rather than branching on the channel    */
            /* count keeps the two cases identical in the passes below --       */
            /* premultiplying a grayscale image's one color channel is the      */
            /* same operation as premultiplying three.                          */
            if (iChannels == IMG_clsBuffer.IMG_CHANNELS_GRAY_ALPHA ||
                iChannels == IMG_clsBuffer.IMG_CHANNELS_RGBA)
            {   /* The last channel is coverage. */
                iAlphaChannel = iChannels - 1;
            }
            else
            {   /* One or three channels: no alpha, so the mode cannot   */
                /* matter and the passes take the plain path.            */
                iAlphaChannel = -1;
            }

            /* Premultiply only when there is something to premultiply BY.   */
            /* An image with no alpha takes the straight path whatever the   */
            /* caller asked for, which is why the mode is accepted rather    */
            /* than refused on a 1- or 3-channel image.                      */
            bPremultiply = (iAlphaMode == RESAMP_ALPHA_PREMULTIPLIED) && (iAlphaChannel >= 0);

            /* Full scale for this depth, which is what the premultiply   */
            /* divides by and the un-premultiply multiplies back.         */
            if (imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_8)
            {   /* Eight-bit samples run 0 to 255. */
                fAlphaMax = 255.0f;
            }
            else
            {   /* Sixteen-bit samples run 0 to 65535. */
                fAlphaMax = 65535.0f;
            }

            /* A WHOLLY OPAQUE PICTURE TAKES THE STRAIGHT PATH, so the two modes   */
            /* agree on it exactly.  Premultiplying by full coverage leaves        */
            /* every color weight as it was; what still differs is the vertical    */
            /* pass's recovery, which multiplies the color by full scale over      */
            /* the resampled alpha -- and that alpha, a sum of float weights       */
            /* times full scale, is full scale only to within rounding, so the     */
            /* product can carry a color across a rounding step and the two        */
            /* modes part by one.  When every alpha sample is at full scale the    */
            /* premultiplied result IS the straight one, so the straight path      */
            /* gives it exactly and skips the premultiply's work as well.  The     */
            /* test reads the alpha samples once and stops at the first that is    */
            /* short of full; a picture with any such sample keeps the             */
            /* premultiplied path, where coverage really does weight the color.    */
            /* The sample count fits an int: IMG_TryValidate (in                   */
            /* Resamp_TryCheckResize) held the array to it.                        */
            if (bPremultiply)
            {   /* Premultiplied was asked for on a picture with alpha. */
                bOpaque = true;
                iSampleCount = (int)((long)imgIn.IMG_iWidth * (long)imgIn.IMG_iHeight * (long)iChannels);

                if (imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_8)
                {   /* Eight-bit: full coverage is 255. */
                    for (i = iAlphaChannel; i < iSampleCount && bOpaque; i = i + iChannels)
                    {   /* One pixel's alpha sample per iteration. */
                        if (imgIn.IMG_arrSamples8[i] != 255)
                        {   /* Short of full: coverage matters for this picture. */
                            bOpaque = false;
                        }
                    }
                }
                else
                {   /* Sixteen-bit: full coverage is 65535. */
                    for (i = iAlphaChannel; i < iSampleCount && bOpaque; i = i + iChannels)
                    {   /* One pixel's alpha sample per iteration. */
                        if (imgIn.IMG_arrSamples16[i] != 65535)
                        {   /* Short of full: coverage matters for this picture. */
                            bOpaque = false;
                        }
                    }
                }

                if (bOpaque)
                {   /* Every pixel fully covered: the straight path's result. */
                    bPremultiply = false;
                }
            }

            /* THE DEPTH IS DECIDED ONCE, HERE AND AT THE VERTICAL PASS, and     */
            /* never inside a loop.  Branching per sample would cost a test      */
            /* on the hottest line in the file to save two function bodies       */
            /* that differ only in an array type, and C# 5 has no generic over   */
            /* the two element types that would not box every sample -- so       */
            /* the test stays out here, outside the sample loops.                */
            /* THE COLOR WEIGHTS GO IN THE CALLER's SCRATCH ROW, which           */
            /* both axis builds above are finished with: it is at least the      */
            /* wider axis's raw count, and the horizontal table's stride never   */
            /* exceeds its own, so the pass allocates nothing.                   */
            if (imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_8)
            {   /* Eight-bit source. */
                Resamp_PassHorizontal8(imgIn.IMG_arrSamples8, imgIn.IMG_iWidth,
                                       imgIn.IMG_iHeight, iChannels, axisWide,
                                       bPremultiply, iAlphaChannel, fAlphaMax,
                                       arrRaw, arrMiddle);
            }
            else
            {   /* Sixteen-bit source.  IMG_TryValidate has already confirmed   */
                /* the matching array is the live one, so no null check is      */
                /* needed on either branch.                                     */
                Resamp_PassHorizontal16(imgIn.IMG_arrSamples16, imgIn.IMG_iWidth,
                                        imgIn.IMG_iHeight, iChannels, axisWide,
                                        bPremultiply, iAlphaChannel, fAlphaMax,
                                        arrRaw, arrMiddle);
            }

            /* THE OUTPUT KEEPS THE SOURCE'S DEPTH, which the shape check on   */
            /* the caller's picture required: resizing is a geometry           */
            /* operation and has no business narrowing or widening a sample.   */
            if (imgIn.IMG_iBitsPerSample == IMG_clsBuffer.IMG_BITS_8)
            {   /* Eight-bit output, clamped to 0..255. */
                Resamp_PassVertical8(arrMiddle, iNewWidth, imgIn.IMG_iHeight,
                                     iChannels, axisTall, bPremultiply,
                                     iAlphaChannel, fAlphaMax,
                                     imgOut.IMG_arrSamples8);
            }
            else
            {   /* Sixteen-bit output, clamped to 0..65535. */
                Resamp_PassVertical16(arrMiddle, iNewWidth, imgIn.IMG_iHeight,
                                      iChannels, axisTall, bPremultiply,
                                      iAlphaChannel, fAlphaMax,
                                      imgOut.IMG_arrSamples16);
            }

            /* The caller's picture, filled to exactly the requested geometry,   */
            /* with the same channel count and depth as the source.              */
            return(true);
        }

        /*--------------------------------------------------------------------*/
        /* Resamp_PassHorizontal8:                                            */
        /*                                                                    */
        /* The first pass over an EIGHT-BIT source: resamples every row       */
        /* across, writing the weighted sums into the float intermediate      */
        /* UNROUNDED.                                                         */
        /*                                                                    */
        /* THE SUMS ARE LEFT AS FLOATS ON PURPOSE.  Rounding here and again   */
        /* in the second pass would throw away up to half a count twice, and  */
        /* on a gradient that can show as banding.  One rounding to an        */
        /* integer, at the very end, is the whole reason the intermediate is  */
        /* not a byte array.                                                  */
        /*                                                                    */
        /* THE ROW COUNT DOES NOT CHANGE in this pass -- only the width does  */
        /* -- so the intermediate is iOutWidth by iSrcHeight.                 */
        /*                                                                    */
        /* ITS SIXTEEN-BIT TWIN IS THE NEXT FUNCTION, and its code differs    */
        /* only in its name and the element type of arrSrc (some comments are */
        /* shorter there).  Keeping them apart rather than testing the depth  */
        /* inside the innermost loop is a deliberate trade, argued at the     */
        /* call site.                                                         */
        /*                                                                    */
        /* PREMULTIPLICATION HAPPENS HERE, ON THE WAY IN, AND IS UNDONE ONLY  */
        /* AT THE FINAL WRITE.  The intermediate therefore carries color      */
        /* already multiplied by coverage and alpha as itself, the form in    */
        /* which a weighted sum of either is meaningful -- so the vertical    */
        /* pass's sums are plain weighted sums, and alpha enters it only at   */
        /* the end, where it divides the coverage back out.                   */
        /*                                                                    */
        /* THE MODE IS NOT TESTED PER SAMPLE.  The coverage factor depends on */
        /* the contributing PIXEL, not on the channel, so it is folded into a */
        /* copy of the weights once per output pixel and the inner loop stays */
        /* a clean dot product.  Alpha itself uses the unfolded weights,      */
        /* because coverage is not scaled by coverage.                        */
        /*                                                                    */
        /* NO ARGUMENT TEST: its one caller, RESAMP_TryResizeInto, has        */
        /* checked the image, the sizes, the intermediate's length and built  */
        /* and checked the axis before calling, so every index below is       */
        /* inside the arrays given.                                           */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrSrc         : The source samples, row-major, channel-       */
        /*                      interleaved.                                  */
        /*     iSrcWidth      : Source pixels across.                         */
        /*     iSrcHeight     : Source rows, and the intermediate's too.      */
        /*     iChannels      : Samples per pixel, 1 to 4.                    */
        /*     axisIn         : The horizontal contributor table.             */
        /*     bPremultiply   : true to fold coverage into color.  Already    */
        /*                      false when the image has no alpha channel.    */
        /*     iAlphaChannel  : Index of the alpha channel, or -1.            */
        /*     fAlphaMax      : Full scale for this depth, 255 or 65535.      */
        /*     arrColorWeight : The caller's scratch row, at least the        */
        /*                      table's stride (RSMPA_iMaxCount) long: one    */
        /*                      pixel's color weights, coverage folded in,    */
        /*                      rewritten per pixel.                          */
        /*     arrDstIo       : Receives iOutWidth * iSrcHeight * iChannels   */
        /*                      floats; every element is written.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void           : The result is arrDstIo; nothing is            */
        /*                      allocated.                                    */
        /*--------------------------------------------------------------------*/

        private static void Resamp_PassHorizontal8(byte[] arrSrc, int iSrcWidth,
                                                   int iSrcHeight, int iChannels,
                                                   RSMPA_clsAxis axisIn,
                                                   bool bPremultiply,
                                                   int iAlphaChannel,
                                                   float fAlphaMax,
                                                   float[] arrColorWeight,
                                                   float[] arrDstIo)
        {
            float fSum;
            int iOutWidth;
            int iSrcRow;
            int iDstRow;
            int iWeightBase;
            int iFirst;
            int iCount;
            int y;
            int x;
            int c;
            int i;

            /* The new width; the color weights for one pixel are kept in the   */
            /* caller's scratch row.                                            */
            iOutWidth = axisIn.RSMPA_iOutSize;

            for (y = 0; y < iSrcHeight; y++)
            {   /* One source row per iteration; the table is the same for      */
                /* every one of them, which is the point of a separable pass.   */
                iSrcRow = y * iSrcWidth * iChannels;
                iDstRow = y * iOutWidth * iChannels;

                for (x = 0; x < iOutWidth; x++)
                {   /* One output pixel of this row per iteration: its run   */
                    /* from the table.                                       */
                    iFirst      = axisIn.RSMPA_arrFirst[x];
                    iCount      = axisIn.RSMPA_arrCount[x];
                    iWeightBase = x * axisIn.RSMPA_iMaxCount;

                    if (bPremultiply)
                    {   /* Fold each contributor's coverage into its weight,   */
                        /* once, for every color channel to share.             */
                        for (i = 0; i < iCount; i++)
                        {   /* One contributor per iteration. */
                            arrColorWeight[i] =
                                axisIn.RSMPA_arrWeights[iWeightBase + i] *
                                ((float)arrSrc[iSrcRow +
                                               ((iFirst + i) * iChannels) +
                                               iAlphaChannel] / fAlphaMax);
                        }
                    }
                    else
                    {   /* Straight: color weights are the plain weights. */
                        for (i = 0; i < iCount; i++)
                        {   /* One contributor per iteration. */
                            arrColorWeight[i] =
                                axisIn.RSMPA_arrWeights[iWeightBase + i];
                        }
                    }

                    for (c = 0; c < iChannels; c++)
                    {   /* One channel per iteration, its sum starting clear. */
                        fSum = 0.0f;

                        if (c == iAlphaChannel)
                        {   /* Coverage itself, summed with the plain weights   */
                            /* -- scaling coverage by coverage would square     */
                            /* it.  Unreachable when iAlphaChannel is -1.       */
                            for (i = 0; i < iCount; i++)
                            {   /* One contributing input pixel. */
                                fSum = fSum +
                                       (axisIn.RSMPA_arrWeights[iWeightBase + i] *
                                        (float)arrSrc[iSrcRow +
                                                      ((iFirst + i) * iChannels) +
                                                      c]);
                            }
                        }
                        else
                        {   /* A color channel.  In straight mode the folded   */
                            /* factor is simply one.                           */
                            for (i = 0; i < iCount; i++)
                            {   /* One contributing input pixel. */
                                fSum = fSum +
                                       (arrColorWeight[i] *
                                        (float)arrSrc[iSrcRow +
                                                      ((iFirst + i) * iChannels) +
                                                      c]);
                            }
                        }

                        /* Stored unrounded: the one rounding is at the end. */
                        arrDstIo[iDstRow + (x * iChannels) + c] = fSum;
                    }
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Resamp_PassHorizontal16:                                           */
        /*                                                                    */
        /* The first pass over a SIXTEEN-BIT source.  Line for line the       */
        /* previous function with a ushort array in place of a byte one.      */
        /*                                                                    */
        /* THE FLOAT INTERMEDIATE IS WIDE ENOUGH AND THAT IS NOT LUCK.  A     */
        /* single-precision mantissa holds every integer to 16 777 216        */
        /* exactly, so a 65 535 sample is exact, and each addition into a     */
        /* weighted sum rounds at about a 256th of a count -- the sum cannot  */
        /* exceed the largest sample by more than the negative lobes          */
        /* overshoot.  Those roundings accumulate over a run's terms, so a    */
        /* long sum's error is several of them, not one; for the short runs   */
        /* of an upscale it stays far below a count, and no bound is worked   */
        /* out here for a wide downscale.  That is why the same intermediate  */
        /* serves both depths.                                                */
        /*                                                                    */
        /* NO ARGUMENT TEST, as the previous function: its one caller has     */
        /* checked everything every index below rests on.                     */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     arrSrc         : The source samples, row-major, channel-       */
        /*                      interleaved.                                  */
        /*     iSrcWidth      : Source pixels across.                         */
        /*     iSrcHeight     : Source rows, and the intermediate's too.      */
        /*     iChannels      : Samples per pixel, 1 to 4.                    */
        /*     axisIn         : The horizontal contributor table.             */
        /*     bPremultiply   : true to fold coverage into color.             */
        /*     iAlphaChannel  : Index of the alpha channel, or -1.            */
        /*     fAlphaMax      : Full scale for this depth, 65535 here.        */
        /*     arrColorWeight : The caller's scratch row, at least the        */
        /*                      table's stride long, as for the 8-bit pass.   */
        /*     arrDstIo       : Receives iOutWidth * iSrcHeight * iChannels   */
        /*                      floats; every element is written.             */
        /*                                                                    */
        /* Returns:                                                           */
        /*     void           : The result is arrDstIo; nothing is            */
        /*                      allocated.                                    */
        /*--------------------------------------------------------------------*/

        private static void Resamp_PassHorizontal16(ushort[] arrSrc, int iSrcWidth,
                                                    int iSrcHeight, int iChannels,
                                                    RSMPA_clsAxis axisIn,
                                                    bool bPremultiply,
                                                    int iAlphaChannel,
                                                    float fAlphaMax,
                                                    float[] arrColorWeight,
                                                    float[] arrDstIo)
        {
            float fSum;
            int iOutWidth;
            int iSrcRow;
            int iDstRow;
            int iWeightBase;
            int iFirst;
            int iCount;
            int y;
            int x;
            int c;
            int i;

            /* The new width; the color weights for one pixel are kept in the   */
            /* caller's scratch row, as in the 8-bit pass.                      */
            iOutWidth = axisIn.RSMPA_iOutSize;

            for (y = 0; y < iSrcHeight; y++)
            {   /* One source row per iteration; the table is the same for      */
                /* every one of them, which is the point of a separable pass.   */
                iSrcRow = y * iSrcWidth * iChannels;
                iDstRow = y * iOutWidth * iChannels;

                for (x = 0; x < iOutWidth; x++)
                {   /* One output pixel of this row per iteration: its run   */
                    /* from the table.                                       */
                    iFirst      = axisIn.RSMPA_arrFirst[x];
                    iCount      = axisIn.RSMPA_arrCount[x];
                    iWeightBase = x * axisIn.RSMPA_iMaxCount;

                    if (bPremultiply)
                    {   /* Fold each contributor's coverage into its weight. */
                        for (i = 0; i < iCount; i++)
                        {   /* One contributor per iteration. */
                            arrColorWeight[i] =
                                axisIn.RSMPA_arrWeights[iWeightBase + i] *
                                ((float)arrSrc[iSrcRow +
                                               ((iFirst + i) * iChannels) +
                                               iAlphaChannel] / fAlphaMax);
                        }
                    }
                    else
                    {   /* Straight: color weights are the plain weights. */
                        for (i = 0; i < iCount; i++)
                        {   /* One contributor per iteration. */
                            arrColorWeight[i] =
                                axisIn.RSMPA_arrWeights[iWeightBase + i];
                        }
                    }

                    for (c = 0; c < iChannels; c++)
                    {   /* One channel per iteration, its sum starting clear. */
                        fSum = 0.0f;

                        if (c == iAlphaChannel)
                        {   /* Coverage itself, on the plain weights. */
                            for (i = 0; i < iCount; i++)
                            {   /* One contributing input pixel. */
                                fSum = fSum +
                                       (axisIn.RSMPA_arrWeights[iWeightBase + i] *
                                        (float)arrSrc[iSrcRow +
                                                      ((iFirst + i) * iChannels) +
                                                      c]);
                            }
                        }
                        else
                        {   /* A color channel. */
                            for (i = 0; i < iCount; i++)
                            {   /* One contributing input pixel. */
                                fSum = fSum +
                                       (arrColorWeight[i] *
                                        (float)arrSrc[iSrcRow +
                                                      ((iFirst + i) * iChannels) +
                                                      c]);
                            }
                        }

                        /* Stored unrounded: the one rounding is at the end. */
                        arrDstIo[iDstRow + (x * iChannels) + c] = fSum;
                    }
                }
            }
        }

        /*---------------------------------------------------------------------*/
        /* Resamp_PassVertical8:                                               */
        /*                                                                     */
        /* The second pass: resamples every intermediate column down, rounds   */
        /* once, and clamps into the output buffer's bytes.                    */
        /*                                                                     */
        /* THE CLAMP IS LOAD-BEARING, NOT DEFENSIVE.  Catmull-Rom and          */
        /* Mitchell have NEGATIVE outer lobes -- that is what makes them       */
        /* sharpen -- so across a hard edge the weighted sum genuinely         */
        /* undershoots below zero and overshoots above 255.  Narrowing the     */
        /* rounded int to a byte without the clamp does not fail loudly: it    */
        /* WRAPS, turning an overshoot of 273 into 17 and an undershoot of -18 */
        /* into 238, which reads as speckle rather than as a missing bounds    */
        /* check.                                                              */
        /*                                                                     */
        /* THE WIDTH DOES NOT CHANGE in this pass -- only the row count does.  */
        /*                                                                     */
        /* THIS PASS DOES NOT PREMULTIPLY AND DOES NOT NEED TO.  The           */
        /* intermediate already carries color times coverage, and that         */
        /* product is the quantity a weighted sum treats correctly -- which is */
        /* the whole reason premultiplication is done on the way IN.  The sums */
        /* here are plain weighted sums, and then the product is UNDONE at the */
        /* final write, which is where this pass reads alpha.                  */
        /*                                                                     */
        /* THE WHOLE PIXEL IS ACCUMULATED BEFORE ANY OF IT IS WRITTEN, which   */
        /* is why there is a small scratch array.  Un-premultiplying a color   */
        /* channel needs that pixel's resampled ALPHA, and alpha is the LAST   */
        /* channel -- so writing channels as they are computed would need the  */
        /* answer before it existed.                                           */
        /*                                                                     */
        /* NO ARGUMENT TEST: its one caller, RESAMP_TryResizeInto, has         */
        /* checked the image, the output picture's shape, the intermediate's   */
        /* length and built and checked the axis before calling, so every      */
        /* index below is inside the arrays given.                             */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrSrc         : The float intermediate from the first pass.    */
        /*     iWidth         : Pixels across, the same for both.              */
        /*     iSrcHeight     : Rows in the intermediate; passed and not read. */
        /*     iChannels      : Samples per pixel, 1 to 4.                     */
        /*     axisIn         : The vertical contributor table.                */
        /*     bPremultiply   : true when the intermediate carries color       */
        /*                      times coverage, to be undone here.             */
        /*     iAlphaChannel  : Index of the alpha channel, or -1.             */
        /*     fAlphaMax      : Full scale for this depth, 255 here.           */
        /*     arrDstIo       : Receives iWidth * iOutHeight * iChannels       */
        /*                      bytes; every element is written.               */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void           : The result is arrDstIo.                        */
        /*---------------------------------------------------------------------*/

        private static void Resamp_PassVertical8(float[] arrSrc, int iWidth,
                                                 int iSrcHeight, int iChannels,
                                                 RSMPA_clsAxis axisIn,
                                                 bool bPremultiply,
                                                 int iAlphaChannel,
                                                 float fAlphaMax,
                                                 byte[] arrDstIo)
        {
            float[] arrPixel;
            float fSum;
            float fAlpha;
            float fRecover;
            int iOutHeight;
            int iRowStride;
            int iWeightBase;
            int iFirst;
            int iCount;
            int y;
            int x;
            int c;
            int i;

            /* The new height, a row's samples, and one reused pixel's scratch:   */
            /* iChannels floats made here per call -- small and fixed, but the    */
            /* one allocation this pass makes.                                    */
            iOutHeight = axisIn.RSMPA_iOutSize;
            iRowStride = iWidth * iChannels;
            arrPixel = new float[iChannels];

            for (y = 0; y < iOutHeight; y++)
            {   /* One output row per iteration.  The contributor run is a    */
                /* property of the ROW here, so it is read once outside the   */
                /* column loop rather than per pixel.                         */
                iFirst      = axisIn.RSMPA_arrFirst[y];
                iCount      = axisIn.RSMPA_arrCount[y];
                iWeightBase = y * axisIn.RSMPA_iMaxCount;

                for (x = 0; x < iWidth; x++)
                {   /* One column per iteration. */
                    for (c = 0; c < iChannels; c++)
                    {   /* One channel per iteration, into the scratch, its   */
                        /* sum starting clear.                                */
                        fSum = 0.0f;

                        for (i = 0; i < iCount; i++)
                        {   /* One contributing intermediate row per   */
                            /* iteration.                              */
                            fSum = fSum +
                                   (axisIn.RSMPA_arrWeights[iWeightBase + i] *
                                    arrSrc[((iFirst + i) * iRowStride) +
                                           (x * iChannels) + c]);
                        }

                        /* This channel's weighted sum, not yet rounded. */
                        arrPixel[c] = fSum;
                    }

                    if (bPremultiply)
                    {   /* Undo the coverage factor, so what is stored is the   */
                        /* color the pixel would be if fully opaque -- which    */
                        /* is what an RGBA buffer holds in this library.        */
                        fAlpha = arrPixel[iAlphaChannel];

                        if (fAlpha >= RESAMP_ALPHA_FLOOR)
                        {   /* Enough coverage for the division to mean   */
                            /* something and to be numerically safe.      */
                            fRecover = fAlphaMax / fAlpha;

                            for (c = 0; c < iChannels; c++)
                            {   /* Color only; coverage keeps its own value. */
                                if (c != iAlphaChannel)
                                {   /* Recover the unpremultiplied color. */
                                    arrPixel[c] = arrPixel[c] * fRecover;
                                }
                            }
                        }
                        else
                        {   /* The stored alpha will round to zero, so the        */
                            /* pixel is invisible and its color is not            */
                            /* recoverable -- nor does it matter.  Zero is        */
                            /* the same answer GIF_clsCodec's round trip gives.   */
                            for (c = 0; c < iChannels; c++)
                            {   /* Color only. */
                                if (c != iAlphaChannel)
                                {   /* Nothing to recover. */
                                    arrPixel[c] = 0.0f;
                                }
                            }
                        }
                    }

                    for (c = 0; c < iChannels; c++)
                    {   /* One channel per iteration, rounded and clamped. */
                        arrDstIo[(y * iRowStride) + (x * iChannels) + c] =
                            Resamp_ClampToByte(arrPixel[c]);
                    }
                }
            }
        }

        /*---------------------------------------------------------------------*/
        /* Resamp_PassVertical16:                                              */
        /*                                                                     */
        /* The second pass writing SIXTEEN-BIT samples.  Line for line the     */
        /* previous function with a ushort destination and the wider clamp.    */
        /*                                                                     */
        /* THE RINGING IS PROPORTIONALLY THE SAME AT THIS DEPTH, which is      */
        /* worth saying because the numbers look so different.  Catmull-Rom    */
        /* across a black-to-white step overshoots by the same FRACTION        */
        /* whatever the range, float rounding aside: the 8-bit edge that       */
        /* reaches about 272.93 out of 255 becomes a 16-bit edge reaching      */
        /* about 70 143 out of 65 535 (272.93 x 257 is 70 143.01).  So the     */
        /* clamp is exactly as load-bearing here, and an unclamped narrowing   */
        /* of the rounded int wraps exactly as badly -- 70 143 narrowed to a   */
        /* ushort is 4 607, a near-black speckle on the BRIGHT side of an      */
        /* edge.                                                               */
        /*                                                                     */
        /* NO ARGUMENT TEST, as the previous function: the caller's checks     */
        /* cover every index.                                                  */
        /*                                                                     */
        /* Arguments:                                                          */
        /*     arrSrc         : The float intermediate from the first pass.    */
        /*     iWidth         : Pixels across, the same for both.              */
        /*     iSrcHeight     : Rows in the intermediate; passed and not read. */
        /*     iChannels      : Samples per pixel, 1 to 4.                     */
        /*     axisIn         : The vertical contributor table.                */
        /*     bPremultiply   : true when the intermediate carries color       */
        /*                      times coverage, to be undone here.             */
        /*     iAlphaChannel  : Index of the alpha channel, or -1.             */
        /*     fAlphaMax      : Full scale for this depth, 65535 here.         */
        /*     arrDstIo       : Receives iWidth * iOutHeight * iChannels       */
        /*                      ushorts; every element is written.             */
        /*                                                                     */
        /* Returns:                                                            */
        /*     void           : The result is arrDstIo.                        */
        /*---------------------------------------------------------------------*/

        private static void Resamp_PassVertical16(float[] arrSrc, int iWidth,
                                                  int iSrcHeight, int iChannels,
                                                  RSMPA_clsAxis axisIn,
                                                  bool bPremultiply,
                                                  int iAlphaChannel,
                                                  float fAlphaMax,
                                                  ushort[] arrDstIo)
        {
            float[] arrPixel;
            float fSum;
            float fAlpha;
            float fRecover;
            int iOutHeight;
            int iRowStride;
            int iWeightBase;
            int iFirst;
            int iCount;
            int y;
            int x;
            int c;
            int i;

            /* The new height, a row's samples, and one reused pixel's scratch,   */
            /* made here as in the 8-bit pass.                                    */
            iOutHeight = axisIn.RSMPA_iOutSize;
            iRowStride = iWidth * iChannels;
            arrPixel = new float[iChannels];

            for (y = 0; y < iOutHeight; y++)
            {   /* One output row per iteration.  The contributor run is a    */
                /* property of the ROW here, so it is read once outside the   */
                /* column loop rather than per pixel.                         */
                iFirst      = axisIn.RSMPA_arrFirst[y];
                iCount      = axisIn.RSMPA_arrCount[y];
                iWeightBase = y * axisIn.RSMPA_iMaxCount;

                for (x = 0; x < iWidth; x++)
                {   /* One column per iteration. */
                    for (c = 0; c < iChannels; c++)
                    {   /* One channel per iteration, into the scratch, its   */
                        /* sum starting clear.                                */
                        fSum = 0.0f;

                        for (i = 0; i < iCount; i++)
                        {   /* One contributing intermediate row per   */
                            /* iteration.                              */
                            fSum = fSum +
                                   (axisIn.RSMPA_arrWeights[iWeightBase + i] *
                                    arrSrc[((iFirst + i) * iRowStride) +
                                           (x * iChannels) + c]);
                        }

                        /* This channel's weighted sum, not yet rounded. */
                        arrPixel[c] = fSum;
                    }

                    if (bPremultiply)
                    {   /* Undo the coverage factor.  The floor is in SAMPLE    */
                        /* units and is the same 0.5 at either depth, because   */
                        /* both clamps round by adding a half.                  */
                        fAlpha = arrPixel[iAlphaChannel];

                        if (fAlpha >= RESAMP_ALPHA_FLOOR)
                        {   /* Enough coverage for the division to be safe. */
                            fRecover = fAlphaMax / fAlpha;

                            for (c = 0; c < iChannels; c++)
                            {   /* Color only; coverage keeps its own value. */
                                if (c != iAlphaChannel)
                                {   /* Recover the unpremultiplied color. */
                                    arrPixel[c] = arrPixel[c] * fRecover;
                                }
                            }
                        }
                        else
                        {   /* Invisible pixel; nothing to recover. */
                            for (c = 0; c < iChannels; c++)
                            {   /* Color only. */
                                if (c != iAlphaChannel)
                                {   /* Zero, as GIF_clsCodec's round trip gives. */
                                    arrPixel[c] = 0.0f;
                                }
                            }
                        }
                    }

                    for (c = 0; c < iChannels; c++)
                    {   /* One channel per iteration, rounded and clamped. */
                        arrDstIo[(y * iRowStride) + (x * iChannels) + c] =
                            Resamp_ClampToUshort(arrPixel[c]);
                    }
                }
            }
        }

        /*--------------------------------------------------------------------*/
        /* Resamp_ClampToByte:                                                */
        /*                                                                    */
        /* Rounds one accumulated sample to nearest and brings it inside the  */
        /* eight-bit range.  This is the ONLY place in the pipeline where a   */
        /* value is rounded to an integer, which spares a two-pass resize the */
        /* half count per pass an integer intermediate would cost.  It does   */
        /* not make the two passes equal to one: the float sums before it     */
        /* still round in their low bits.                                     */
        /*                                                                    */
        /* THE ORDER MATTERS: the range tests come FIRST and the rounding     */
        /* only runs on a value already known to be inside.  Adding 0.5 to a  */
        /* large overshoot and then casting would be a second chance to go    */
        /* wrong, and testing afterwards would mean reasoning about what the  */
        /* cast did to a value that could not be represented.                 */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     fValue  : The weighted sum, which may legitimately fall        */
        /*               outside 0 to 255 wherever a sharpening kernel rings. */
        /*                                                                    */
        /* Returns:                                                           */
        /*     byte    : The sample, rounded to nearest and clamped.          */
        /*--------------------------------------------------------------------*/

        private static byte Resamp_ClampToByte(float fValue)
        {
            if (fValue <= 0.0f)
            {   /* At or below black, which a negative lobe reaches on the   */
                /* dark side of a hard edge.                                 */
                return(0);
            }

            if (fValue >= 255.0f)
            {   /* At or above white, the same overshoot on the light side. */
                return(255);
            }

            /* Strictly inside, so adding a half and truncating rounds to    */
            /* nearest and cannot leave the byte range.  The half is added   */
            /* in a double, where the sum is exact: in a float the largest   */
            /* value below 0.5 plus 0.5 rounds up to exactly 1, so a pixel   */
            /* the vertical pass found below RESAMP_ALPHA_FLOOR, its color   */
            /* cleared, would still store an alpha of 1.                     */
            return((byte)(int)((double)fValue + 0.5));
        }

        /*--------------------------------------------------------------------*/
        /* Resamp_ClampToUshort:                                              */
        /*                                                                    */
        /* The same rounding and clamping against the sixteen-bit ceiling.    */
        /*                                                                    */
        /* WHY THIS IS A SECOND FUNCTION RATHER THAN ONE TAKING A MAXIMUM.    */
        /* A shared helper would have to return an int for the caller to cast */
        /* anyway, which puts an unchecked narrowing back at every call site  */
        /* -- exactly the thing the clamp exists to make impossible.  Two     */
        /* functions each returning their own type keep the narrowing inside  */
        /* the only code that has proved the value is in range.               */
        /*                                                                    */
        /* Arguments:                                                         */
        /*     fValue    : The weighted sum, which may legitimately fall      */
        /*                 outside 0 to 65535 wherever a kernel rings.        */
        /*                                                                    */
        /* Returns:                                                           */
        /*     ushort    : The sample, rounded to nearest and clamped.        */
        /*--------------------------------------------------------------------*/

        private static ushort Resamp_ClampToUshort(float fValue)
        {
            if (fValue <= 0.0f)
            {   /* At or below black. */
                return(0);
            }

            if (fValue >= 65535.0f)
            {   /* At or above white. */
                return(65535);
            }

            /* Strictly inside.  The half is added in a double, where the sum    */
            /* of any float in range and a half is exact, so the addition adds   */
            /* no error to the rounding to nearest, though it cannot take back   */
            /* what the sums before it rounded -- in a float the largest value   */
            /* below 0.5 plus 0.5 rounds up to exactly 1, as the byte clamp's    */
            /* comment says.                                                     */
            return((ushort)(int)((double)fValue + 0.5));
        }
    }
}
