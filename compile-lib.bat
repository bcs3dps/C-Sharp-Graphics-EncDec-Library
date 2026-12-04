@echo off
REM -----------------------------------------------------------------------------
REM SPDX-License-Identifier: MIT OR GPL-2.0-or-later
REM Copyright (c) 2026 B. C. Services
REM -----------------------------------------------------------------------------
REM compile-lib.bat -- build GraphicsEncDecLib.dll and nothing else
REM -----------------------------------------------------------------------------
REM This is the build a CONSUMER of the library wants: one target, the library
REM itself, referencing System.dll and nothing more.  It needs only the src\
REM tree.
REM
REM   GraphicsEncDecLib.dll    pure managed.  References System.dll and NOTHING
REM                            else.  A stray System.Drawing or P/Invoke is a
REM                            COMPILE ERROR here rather than a runtime surprise
REM                            on a platform that has no GDI+, which is the
REM                            whole reason this target is built on its own.
REM
REM Most consumers will not use this script at all -- the library is sixteen
REM .cs files and drops straight into an existing project.  It is supplied so
REM that "does this still build clean, standalone, with no GDI+" has a
REM one-command answer.
REM
REM Usage:  compile-lib.bat            release build
REM         compile-lib.bat DEBUG=1    debug build (defines DEBUG)
REM
REM A DEBUG=1 argument passed from a POSIX shell (Git Bash, WSL) arrives
REM split in two, as cmd.exe treats '=' as an argument delimiter; the debug
REM switch below accepts that form as well as the native one.
REM
REM DO NOT trust the "BUILD SUCCESSFUL" banner on its own.  An intermediate
REM command can zero %errorlevel% after csc has failed, which is why the csc
REM result is captured into a named variable the instant it returns, and why
REM the caller should still check the output timestamp.
REM -----------------------------------------------------------------------------

REM The banner.
echo.
echo ============================================
echo  GraphicsEncDecLib -- library only
echo ============================================
echo.

REM The library's own folder, wherever this was invoked from: every path
REM below is relative to it.  pushd, so each exit below can popd the caller
REM back to the folder it was in.
pushd "%~dp0"

REM ---------------------------------------------------------------------------
REM Debug switch.  Both spellings are checked: cmd.exe passes DEBUG=1 as ONE
REM token, but a shell wrapper may split it into two.
REM ---------------------------------------------------------------------------
set DEFINES=
if "%1"=="DEBUG" if "%2"=="1" set DEFINES=/define:DEBUG
if "%1"=="DEBUG=1" set DEFINES=/define:DEBUG
if defined DEFINES echo  *** DEBUG BUILD ***

REM ---------------------------------------------------------------------------
REM Locate csc.exe.  64-bit first, then 32-bit, so a machine with both uses the
REM one matching the OS.  Every Windows with .NET Framework 4.x has one of them.
REM ---------------------------------------------------------------------------
set CSC=
if exist "%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" (
    set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
) else if exist "%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" (
    set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
) else (
    echo ERROR: Could not find csc.exe
    echo Make sure .NET Framework 4.5+ is installed.
    popd
    exit /b 1
)

REM The compiler found, said.
echo Using compiler: %CSC%
echo.

REM ---------------------------------------------------------------------------
REM THE SOURCE LIST -- EVERY FILE NAMED EXPLICITLY, NO WILDCARDS.
REM
REM A new source file does NOT build until its name is added here.  That is
REM the point rather than a side effect: the compiler then says the type is
REM missing, which is a loud and immediate failure rather than a stray or
REM half-finished .cs being swept silently into the build by a wildcard.
REM
REM THIS LIST MUST MATCH compile-lib.sh's, and both must match any other
REM build that compiles these sources.  A file added to one and not the
REM others is the one failure mode this arrangement has, so when a file is
REM added the lists are compared name by name, not by their counts alone.
REM ---------------------------------------------------------------------------
set SRCLIB=src\Core\Adler32.cs
set SRCLIB=%SRCLIB% src\Core\ByteReader.cs
set SRCLIB=%SRCLIB% src\Core\ByteWriter.cs
set SRCLIB=%SRCLIB% src\Core\Crc32.cs
set SRCLIB=%SRCLIB% src\Core\ImageBuffer.cs
set SRCLIB=%SRCLIB% src\Core\ImageDecoderDispatch.cs
set SRCLIB=%SRCLIB% src\Core\ImageFrameSet.cs
set SRCLIB=%SRCLIB% src\Core\ZlibDeflate.cs
set SRCLIB=%SRCLIB% src\Core\ZlibInflate.cs
set SRCLIB=%SRCLIB% src\Core\ZlibStreamCodec.cs
set SRCLIB=%SRCLIB% src\Codecs\BmpCodec.cs
set SRCLIB=%SRCLIB% src\Codecs\GifCodec.cs
set SRCLIB=%SRCLIB% src\Codecs\JpegCodec.cs
set SRCLIB=%SRCLIB% src\Codecs\PngCodec.cs
set SRCLIB=%SRCLIB% src\Codecs\QoiCodec.cs
set SRCLIB=%SRCLIB% src\Resample\ImageResampler.cs

REM ---------------------------------------------------------------------------
REM /unsafe is on so a codec inner loop can take a fixed pointer into a managed
REM array without a build change.  That is the only sanctioned use of unsafe
REM here; Marshal and P/Invoke stay barred, because they are what would tie the
REM library to one platform.
REM
REM NOTE the reference list: System.dll and nothing more.  Do not add
REM System.Drawing.dll to this target under any circumstance -- its absence is
REM the proof the library is portable, not merely the intention.
REM ---------------------------------------------------------------------------
echo Building GraphicsEncDecLib.dll
"%CSC%" ^
    /target:library ^
    /out:GraphicsEncDecLib.dll ^
    /reference:System.dll ^
    /unsafe ^
    /optimize ^
    /nologo ^
    %DEFINES% ^
    %SRCLIB%

REM csc's result captured at once, before any other command can reset it;
REM a failure goes to the error exit.
set ERR_LIB=%errorlevel%
if not "%ERR_LIB%"=="0" goto :error

REM Built: the success banner and exit 0.
echo.
echo ============================================
echo  BUILD SUCCESSFUL
echo  Output: GraphicsEncDecLib.dll
echo ============================================
echo.
echo Verify by the OUTPUT TIMESTAMP, not by this banner.
popd
exit /b 0

:error
REM The compile failed: the failure banner and exit 1.
echo.
echo ============================================
echo  BUILD FAILED
echo  Check the errors above and fix them.
echo ============================================
echo.
popd
exit /b 1
