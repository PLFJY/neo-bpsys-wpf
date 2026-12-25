# Integer overflow in image pitch calculation under-allocates the pixel buffer and causes a heap out-of-bounds write when decoding crafted DDS images

## Summary

- **Severity:** High
- **CWE:** CWE-190 (Integer Overflow or Wraparound) → CWE-787 (Out-of-bounds Write)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.Textures/Image.cs:537-542`, `PitchCalculator.cs:88-116`, `HelixToolkit.Nex.Textures.DDS/DDSCodec.cs:710-771, 900-951`

`Image.Initialize` computes the total pixel-buffer size with unchecked 32-bit integer arithmetic and then allocates a single `Marshal.AllocHGlobal(_totalSizeInBytes)` block. When a crafted DDS image declares dimensions whose row/slice pitch or accumulated size overflows `Int32`, `_totalSizeInBytes` becomes small or negative while the decoded raster still writes the full pixel data row by row, producing a native heap out-of-bounds write.

## Root cause

1. `PitchCalculator.ComputePitches` computes `rowPitch` and `slicePitch` as unchecked `int`s:

```csharp
// HelixToolkit.Nex.Textures/PitchCalculator.cs
rowPitch = ((width * bpp) + 7) / 8;
slicePitch = rowPitch * height;
```

2. `Image.CalculateImageArray` accumulates mip/slice pitches into an `int` without checking for overflow:

```csharp
// HelixToolkit.Nex.Textures/Image.cs:558-590
private static List<int> CalculateImageArray(..., out int pixelSizeInBytes)
{
    pixelSizeInBytes = 0;
    ...
    pixelSizeInBytes += d * slicePitch;
}
```

3. `Image.Initialize` uses the wrapped value directly as the allocation size:

```csharp
// HelixToolkit.Nex.Textures/Image.cs:537-542
if (dataPointer == IntPtr.Zero)
{
    _buffer = Marshal.AllocHGlobal(_totalSizeInBytes);
    offset = 0;
    _bufferIsDisposable = true;
}
```

4. `DDSCodec` narrows the 32-bit header dimensions to `int` without bounds or overflow validation:

```csharp
// HelixToolkit.Nex.Textures.DDS/DDSCodec.cs:710-711
description.Width = (int)header.Width;
description.Height = (int)header.Height;
```

Later `DDSCodec` copies scanlines into `Image.DataPointer` using the same declared width/height.

## Trigger conditions

- A victim imports an attacker-supplied `.gltf`/`.glb` whose embedded or external image is a DDS blob (DDS is the first registered image loader in `Image.cs`), or calls any API that loads untrusted image bytes.
- No authentication or user interaction besides importing the file is required.
- Example: a DDS header with R8G8B8A8_UNORM, width `3`, height `715827883`:
  - `rowPitch = ((3 * 32) + 7) / 8 = 12`
  - `slicePitch = 12 * 715827883` wraps to `4`
  - `_totalSizeInBytes = 4` → `AllocHGlobal(4)`
  - the scanline copy still writes 12 bytes for the first row, immediately writing past the 4-byte allocation.

## Impact

A small malicious image file causes a native heap buffer overflow in the application process, which can corrupt memory, crash the process, or potentially be exploited for code execution depending on allocator layout. `glTF` texture loading reaches this path during model import without a catch for native memory corruption.

## Suggested fix

- Compute pitch and total sizes with `long`/`checked` 64-bit arithmetic in `PitchCalculator` and `Image.CalculateImageArray`.
- Validate `width`, `height`, `depth`, mip count, and `totalSizeInBytes` before allocation (positive, and within a reasonable configurable maximum) and reject the image (return `null`/throw a controlled exception) on overflow.
- Make `DDSCodec` validate the 32-bit header dimensions against supported limits before narrowing to `int` and before allocating.
- Avoid unchecked multiplication of `mip/slice/row` pitches; use `checked` and a maximum image byte budget (for example, 256 MiB).

## Verification

Statically confirmed against the Nex 1.4.0 source above; no live execution or exploit was performed.
