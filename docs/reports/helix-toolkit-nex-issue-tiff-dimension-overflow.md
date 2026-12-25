# Unvalidated TIFF `IMAGEWIDTH`/`IMAGELENGTH` overflows the raster size calculation in `TiffDecoder.ReadRgbaImage`

## Summary

- **Severity:** Medium
- **CWE:** CWE-190 (Integer Overflow or Wraparound) / CWE-789 (Uncontrolled Resource Consumption)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.Textures/TiffDecoder.cs:60-77, 130-182`

`TiffDecoder.ConvertToImage` reads attacker-controlled 32-bit `IMAGEWIDTH`/`IMAGELENGTH` tags as `int` and calls `ReadRgbaImage`, which allocates `new int[height * width]` with unchecked 32-bit multiplication. A crafted TIFF can overflow the product (undersized raster / exception) or request an allocation near the 2 GB CLR array limit (OutOfMemoryException). `Decode` does not catch exceptions, unlike `TgaDecoder.Decode`, so the exception escapes the image decoder contract and the glTF loader's `when (ex is not OutOfMemoryException)` filters.

## Root cause

```csharp
// TiffDecoder.cs:135-137
private static unsafe Image? ConvertToImage(Tiff tif)
{
    var width = tif.GetField(TiffTag.IMAGEWIDTH)[0].ToInt();
    var height = tif.GetField(TiffTag.IMAGELENGTH)[0].ToInt();
    var raster = ReadRgbaImage(tif, width, height);
```

```csharp
// TiffDecoder.cs:175-179
var raster = new int[height * width];
if (!img.GetRaster(raster, 0, width, height))
{
    return null;
}
```

- No validation that `width`, `height` are positive or below a sane limit.
- `height * width` is unchecked 32-bit arithmetic; overflow of the pixel count can produce a negative/small array length and `IndexOutOfRangeException` during `GetRaster` or later copy.
- Dimensions just below the overflow threshold (e.g. 46340 × 46340) allocate ~8.6 GB → `OutOfMemoryException` not caught by `Decode`.

## Trigger conditions

- Victim imports a glTF/GLB with an embedded buffer view or external image that is a crafted TIFF, which reaches `TiffDecoder` (registered for `ImageFileType.Tiff` in `Image.cs:77`; loader registry tries decoders in order and falls through when SkiaSharp returns null), or any host API loads attacker-supplied TIFF bytes (`Image.Load(byte[])`, etc.).

## Impact

Unhandled exception escaping `Importer.Import` / `ImportAsync` and process destabilization/DoS via large allocation from a few-hundred-byte TIFF header. Managed bounds checks prevent raw heap corruption, but the decoder contract is violated.

## Suggested fix

- In `ConvertToImage`, validate `width > 0`, `height > 0`, per-axis maximum, and `(long)width * height <= MaxPixelCount`; on failure return `null` (consistent with other decoder failure paths).
- In `ReadRgbaImage`, use `checked(height * width)` or `long` arithmetic and reject values exceeding a byte budget (e.g. 256 MiB).
- Wrap `Decode` / `ConvertToImage` in a `try/catch` that logs and returns `null` so malformed descriptions never throw into the loader registry.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
