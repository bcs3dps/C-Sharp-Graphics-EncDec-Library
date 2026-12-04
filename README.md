# GraphicsEncDecLib -- image codecs in managed C#

**Licence: MIT OR GPL-2.0-or-later, at the recipient's choice** -- see
`LICENSE` for both, and `GPL-2.0.txt` for the GPL in full. Copyright (c)
2026 B. C. Services. The code transcoded from zlib, stb_image, qoi.h,
lodepng and gif-h names its source and that source's licence in its own
file header.

## What it is

Pure managed image codecs: C# 5, .NET Framework 4, referencing System.dll
and nothing else -- no GDI+, no P/Invoke -- so the same DLL runs on Windows
and under Mono on Linux.

- **Codecs, decode and encode:** BMP, GIF (animation included), JPEG
  (baseline and progressive decode; baseline encode), PNG (every color type
  and bit depth, interlaced included), QOI.
- **The rest:** a resampler (five filters, straight or premultiplied alpha),
  format sniffing and a decode-anything dispatch, frame sets for
  animations, CRC-32 and Adler-32, byte readers and writers, and zlib's
  inflate and deflate transcoded to managed code (no `DeflateStream`).

**Caller buffers.** Every operation that needs working memory has a form
that takes the caller's arrays (`...Into`, sized by a `...Sizes` or
`...Measure...` function, and the PNG `...Work` forms), so a hot path
allocates nothing the picture sizes; the older names remain as covers that
allocate for themselves.

## Layout

| Folder | What |
|---|---|
| `src/Codecs/` | `BmpCodec`, `GifCodec`, `JpegCodec`, `PngCodec`, `QoiCodec` |
| `src/Core/` | `Adler32`, `ByteReader`, `ByteWriter`, `Crc32`, `ImageBuffer`, `ImageDecoderDispatch`, `ImageFrameSet`, `ZlibDeflate`, `ZlibInflate`, `ZlibStreamCodec` |
| `src/Resample/` | `ImageResampler` |

The sixteen files under `src/` are the whole library and drop straight into
another project's build.

## Building

From this folder (from Git Bash, through `cmd.exe //c`):

    compile-lib.bat              GraphicsEncDecLib.dll, release
    compile-lib.bat DEBUG=1      the same with DEBUG defined
    ./compile-lib.sh [DEBUG=1]   the same with Mono's mcs, into build-mono/

`compile-lib.bat` uses the csc.exe that ships with Windows and references
System.dll only, so a stray GDI+ or P/Invoke reference fails the build.
Check the DLL's timestamp rather than trusting the banner.

## The API

`API_Reference.md` (and its rendered `API_Reference.html`) in this folder
documents every function of this library under its heading.
