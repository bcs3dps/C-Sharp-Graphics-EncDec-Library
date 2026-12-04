#!/bin/sh
# -----------------------------------------------------------------------------
# SPDX-License-Identifier: MIT OR GPL-2.0-or-later
# Copyright (c) 2026 B. C. Services
# -----------------------------------------------------------------------------
# compile-lib.sh -- build GraphicsEncDecLib.dll under Mono, and nothing else
# -----------------------------------------------------------------------------
# The Linux half of compile-lib.bat: one target, the library itself,
# referencing System.dll and nothing more.  It needs only the src\ tree.
#
# THIS SCRIPT IS THE POINT OF THE LIBRARY, not an afterthought.  A managed
# codec library that only builds on Windows would have no reason to exist;
# this is what turns "should be portable" into "is portable".  If it fails,
# something platform-specific has reached src\ and must come back out.
#
# Usage, from any folder (the script moves to its own first):
#     ./compile-lib.sh              release build
#     ./compile-lib.sh DEBUG=1      debug build (defines DEBUG)
#
# Requires mcs (the Mono C# compiler).  Output goes to build-mono/ so a Linux
# build can never overwrite a Windows one sitting beside it.
# -----------------------------------------------------------------------------

# An unset variable is an error, never an empty string.
set -u

# The script's own folder, so every path below is relative to it; a
# folder that cannot be entered ends the run.
cd "$(dirname "$0")" || exit 1

# -----------------------------------------------------------------------------
# Debug switch.  Unlike cmd.exe, a POSIX shell passes DEBUG=1 through intact,
# so only the one spelling needs checking.
# -----------------------------------------------------------------------------
DEFINES=""
if [ "${1:-}" = "DEBUG=1" ]; then
    DEFINES="-define:DEBUG"
    echo " *** DEBUG BUILD ***"
fi

# The compiler must be on the PATH; without it nothing can be built.
if ! command -v mcs >/dev/null 2>&1; then
    # Not found: said, exit 1.
    echo "ERROR: mcs not found.  Install the Mono C# compiler."
    exit 1
fi

# The banner, and the compiler found.
echo ""
echo "============================================"
echo " GraphicsEncDecLib -- library only (Mono)"
echo "============================================"
echo ""
echo "Using compiler: $(command -v mcs)"
echo ""

# The output folder, made if absent; one that cannot be made ends the run.
mkdir -p build-mono || exit 1

# -----------------------------------------------------------------------------
# THE SOURCE LIST -- EVERY FILE NAMED EXPLICITLY, NO WILDCARDS.
#
# A new source file does NOT build until its name is added here.  That is the
# point rather than a side effect: the compiler then says the type is missing,
# which is a loud and immediate failure rather than a stray or half-finished
# .cs being swept silently into the build by a wildcard.
#
# THIS LIST MUST MATCH compile-lib.bat's, and both must match any other
# build that compiles these sources.  A file added to one and not the
# others is the one failure mode this arrangement has, so when a file is
# added the lists are compared name by name, not by their counts alone.
# -----------------------------------------------------------------------------
SRCLIB="src/Core/Adler32.cs"
SRCLIB="$SRCLIB src/Core/ByteReader.cs"
SRCLIB="$SRCLIB src/Core/ByteWriter.cs"
SRCLIB="$SRCLIB src/Core/Crc32.cs"
SRCLIB="$SRCLIB src/Core/ImageBuffer.cs"
SRCLIB="$SRCLIB src/Core/ImageDecoderDispatch.cs"
SRCLIB="$SRCLIB src/Core/ImageFrameSet.cs"
SRCLIB="$SRCLIB src/Core/ZlibDeflate.cs"
SRCLIB="$SRCLIB src/Core/ZlibInflate.cs"
SRCLIB="$SRCLIB src/Core/ZlibStreamCodec.cs"
SRCLIB="$SRCLIB src/Codecs/BmpCodec.cs"
SRCLIB="$SRCLIB src/Codecs/GifCodec.cs"
SRCLIB="$SRCLIB src/Codecs/JpegCodec.cs"
SRCLIB="$SRCLIB src/Codecs/PngCodec.cs"
SRCLIB="$SRCLIB src/Codecs/QoiCodec.cs"
SRCLIB="$SRCLIB src/Resample/ImageResampler.cs"

# -----------------------------------------------------------------------------
# -unsafe is on so a codec inner loop can take a fixed pointer into a managed
# array without a build change.  That is the only sanctioned use of unsafe
# here; Marshal and P/Invoke stay barred, because they are what would tie the
# library to one platform.
#
# NOTE the reference list: System.dll and nothing more.  Do not add
# System.Drawing.dll to this target under any circumstance -- its absence is
# the proof the library is portable, not merely the intention.
#
# $DEFINES and $SRCLIB are left unquoted on purpose, so each word is its own
# argument to mcs; the shellcheck line tells that tool so.
# -----------------------------------------------------------------------------
echo "Building build-mono/GraphicsEncDecLib.dll"
# shellcheck disable=SC2086
mcs \
    -target:library \
    -out:build-mono/GraphicsEncDecLib.dll \
    -r:System.dll \
    -unsafe \
    -optimize+ \
    -nologo \
    $DEFINES \
    $SRCLIB

# mcs's result captured at once, before any other command replaces it.
ERR_LIB=$?

if [ "$ERR_LIB" -ne 0 ]; then
    # The compile failed: the failure banner and exit 1.
    echo ""
    echo "============================================"
    echo " BUILD FAILED"
    echo " Check the errors above and fix them."
    echo "============================================"
    echo ""
    exit 1
fi

# Built: the success banner and exit 0.
echo ""
echo "============================================"
echo " BUILD SUCCESSFUL"
echo " Output: build-mono/GraphicsEncDecLib.dll"
echo "============================================"
echo ""
echo "Verify by the OUTPUT TIMESTAMP, not by this banner."
exit 0
