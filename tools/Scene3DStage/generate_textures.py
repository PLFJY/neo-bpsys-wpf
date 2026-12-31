"""Generate the original texture set for the neo-bpsys default gothic stage.

All textures are generated procedurally from mathematical noise and vector
drawing. No third-party image assets are used. The script is intentionally
kept beside the Blender build so the delivered scene remains reproducible.

Usage:
    python generate_textures.py --out <texture-directory>
"""

from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw, ImageFilter


def _hex(value: str) -> np.ndarray:
    value = value.lstrip("#")
    return np.array([int(value[i : i + 2], 16) / 255.0 for i in (0, 2, 4)], dtype=np.float32)


def _mix(a, b, t):
    return a * (1.0 - t) + b * t


def _clip01(value: np.ndarray) -> np.ndarray:
    return np.clip(value, 0.0, 1.0)


def _normalize(value: np.ndarray) -> np.ndarray:
    lo, hi = float(value.min()), float(value.max())
    if hi - lo < 1e-8:
        return np.zeros_like(value)
    return (value - lo) / (hi - lo)


def _smooth_noise(h: int, w: int, sigma: float, seed: int) -> np.ndarray:
    """Periodic Gaussian-filtered noise, implemented with an FFT."""
    rng = np.random.default_rng(seed)
    source = rng.standard_normal((h, w)).astype(np.float32)
    fy = np.fft.fftfreq(h, d=1.0 / h).astype(np.float32)[:, None]
    fx = np.fft.fftfreq(w, d=1.0 / w).astype(np.float32)[None, :]
    kernel = np.exp(-2.0 * math.pi**2 * sigma**2 * (fx**2 + fy**2))
    filtered = np.real(np.fft.ifft2(np.fft.fft2(source) * kernel))
    return _normalize(filtered).astype(np.float32)


def _smooth_noise_aniso(h: int, w: int, sigma_y: float, sigma_x: float, seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    source = rng.standard_normal((h, w)).astype(np.float32)
    fy = np.fft.fftfreq(h, d=1.0 / h).astype(np.float32)[:, None]
    fx = np.fft.fftfreq(w, d=1.0 / w).astype(np.float32)[None, :]
    kernel = np.exp(-2.0 * math.pi**2 * ((sigma_x * fx) ** 2 + (sigma_y * fy) ** 2))
    filtered = np.real(np.fft.ifft2(np.fft.fft2(source) * kernel))
    return _normalize(filtered).astype(np.float32)


def _fbm(h: int, w: int, seed: int, base: float = 3.0, octaves: int = 5, persistence: float = 0.55) -> np.ndarray:
    total = np.zeros((h, w), dtype=np.float32)
    weight = 1.0
    norm = 0.0
    for octave in range(octaves):
        total += _smooth_noise(h, w, max(0.8, base * (2.0**octave)), seed + octave * 197) * weight
        norm += weight
        weight *= persistence
    return _normalize(total / max(norm, 1e-6))


def _fine_noise(h: int, w: int, seed: int, amount: float = 0.035) -> np.ndarray:
    rng = np.random.default_rng(seed)
    return (rng.random((h, w)).astype(np.float32) - 0.5) * amount


def _normal_from_height(height: np.ndarray, strength: float = 2.2) -> np.ndarray:
    gy, gx = np.gradient(height.astype(np.float32))
    nx = -gx * strength
    ny = gy * strength
    nz = np.ones_like(nx)
    length = np.sqrt(nx * nx + ny * ny + nz * nz)
    normal = np.stack((nx / length, ny / length, nz / length), axis=-1)
    return ((normal * 0.5 + 0.5) * 255.0).astype(np.uint8)


def _to_image(rgb: np.ndarray) -> Image.Image:
    return Image.fromarray(np.clip(rgb * 255.0 + 0.5, 0, 255).astype(np.uint8), "RGB")


def _save_jpg(rgb: np.ndarray, path: Path, quality: int = 92) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    _to_image(rgb).save(path, "JPEG", quality=quality, subsampling=1, optimize=True, progressive=True)


def _save_png(rgb: np.ndarray, path: Path) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    _to_image(rgb).save(path, "PNG", optimize=True)


def _save_normal(height: np.ndarray, path: Path, strength: float = 2.2) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    Image.fromarray(_normal_from_height(height, strength), "RGB").save(path, "PNG", optimize=True)


def _upsampled_draw(size: int, factor: int = 2):
    canvas = Image.new("RGB", (size * factor, size * factor), (0, 0, 0))
    return canvas, ImageDraw.Draw(canvas), factor


def _downsample(image: Image.Image, size: int) -> Image.Image:
    return image.resize((size, size), Image.Resampling.LANCZOS)


def make_stone(out: Path) -> dict:
    size = 1024
    h, w = size, size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    broad = _fbm(h, w, 1101, base=5, octaves=5)
    medium = _fbm(h, w, 1102, base=22, octaves=4)
    pores = _fbm(h, w, 1103, base=2.2, octaves=3)
    base = _hex("#353a3d")
    dark = _hex("#24282b")
    light = _hex("#555b5c")

    color = np.empty((h, w, 3), dtype=np.float32)
    color[:] = base
    color = _mix(color, dark, broad[:, :, None] * 0.48)
    color = _mix(color, light, (medium[:, :, None] ** 1.7) * 0.28)
    color += (pores[:, :, None] - 0.5) * 0.045

    # Cut ashlar courses into the texture. A recessed joint and a thin
    # top-left bevel make the stone read at oblique camera angles.
    row_h = 128
    block_w = 256
    row = (yy // row_h).astype(np.int32)
    xoff = (row % 2) * (block_w // 2)
    bx = (xx + xoff) % block_w
    by = yy % row_h
    joint = (bx < 4) | (by < 4)
    bevel = ((bx >= 4) & (bx < 8)) | ((by >= 4) & (by < 8))
    color[joint] = _mix(color[joint], _hex("#15181a"), 0.78)
    color[bevel] = _mix(color[bevel], _hex("#6a6f6f"), 0.20)
    color *= 0.92 + _fine_noise(h, w, 1110, 0.055)[:, :, None]

    # Hairline cracks, damp stains and a small amount of cold verdigris.
    img = _to_image(color)
    draw = ImageDraw.Draw(img, "RGBA")
    rng = np.random.default_rng(101)
    for _ in range(22):
        x = int(rng.integers(0, w))
        y = int(rng.integers(0, h))
        points = [(x, y)]
        for _ in range(int(rng.integers(2, 6))):
            x = int((x + rng.integers(-38, 39)) % w)
            y = int((y + rng.integers(8, 42)) % h)
            points.append((x, y))
        draw.line(points, fill=(7, 9, 10, int(rng.integers(70, 155))), width=int(rng.integers(1, 3)))
    for _ in range(28):
        cx = int(rng.integers(0, w))
        cy = int(rng.integers(0, h))
        radius = int(rng.integers(12, 80))
        tint = (46, 62, 58, int(rng.integers(6, 20)))
        draw.ellipse((cx - radius, cy - radius, cx + radius, cy + radius), fill=tint)
    img = img.filter(ImageFilter.GaussianBlur(0.35))
    color = np.asarray(img, dtype=np.float32) / 255.0

    height = 0.35 + broad * 0.2 + medium * 0.15 + pores * 0.08
    height[joint] -= 0.22
    height[bevel] += 0.035
    height += _fine_noise(h, w, 1120, 0.02)

    _save_jpg(color, out / "T_Stone_BaseColor.jpg", 93)
    height_small = height.reshape(512, 2, 512, 2).mean(axis=(1, 3))
    _save_normal(height_small, out / "T_Stone_Normal.png", 2.4)
    return {"file": "T_Stone_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_wood(out: Path) -> dict:
    size = 1024
    h = w = size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    grain = _smooth_noise_aniso(h, w, 36.0, 2.4, 2101)
    warp = _smooth_noise_aniso(h, w, 55.0, 12.0, 2102)
    fine = _smooth_noise_aniso(h, w, 2.2, 1.0, 2103)
    board_w = 256
    bx = (xx % board_w)
    board = np.floor(xx / board_w).astype(np.int32)
    rng = np.random.default_rng(2104)
    tones = rng.uniform(-0.18, 0.18, 8)[(np.arange(w) // board_w) % 8][None, :, None]

    base = _hex("#3a2519")
    dark = _hex("#21140d")
    warm = _hex("#67432c")
    color = np.empty((h, w, 3), dtype=np.float32)
    color[:] = base
    color = _mix(color, dark, np.clip(0.45 + grain * 0.35 + warp * 0.20, 0, 1)[:, :, None] * 0.55)
    color = _mix(color, warm, np.clip(grain * 0.7 + fine * 0.25, 0, 1)[:, :, None] * 0.30)
    color *= (1.0 + tones * 0.35)

    seam = (bx < 4) | (bx > board_w - 4)
    color[seam] = _mix(color[seam], _hex("#0f0906"), 0.82)
    edge = ((bx >= 4) & (bx < 8)) | ((bx > board_w - 8) & (bx <= board_w - 4))
    color[edge] = _mix(color[edge], _hex("#7a5438"), 0.16)

    # Sparse knots and old scratches.
    img = _to_image(color)
    draw = ImageDraw.Draw(img, "RGBA")
    rng = np.random.default_rng(2110)
    for _ in range(7):
        cx = int(rng.integers(40, w - 40))
        cy = int(rng.integers(40, h - 40))
        rx = int(rng.integers(5, 13))
        ry = int(rng.integers(16, 38))
        draw.ellipse((cx - rx, cy - ry, cx + rx, cy + ry), outline=(20, 10, 6, 160), width=3)
        draw.ellipse((cx - rx // 2, cy - ry // 2, cx + rx // 2, cy + ry // 2), outline=(22, 11, 6, 120), width=2)
    for _ in range(34):
        x0 = int(rng.integers(0, w))
        y0 = int(rng.integers(0, h))
        x1 = int(np.clip(x0 + rng.normal(0, 25), 0, w - 1))
        y1 = int(np.clip(y0 + rng.normal(0, 160), 0, h - 1))
        draw.line((x0, y0, x1, y1), fill=(190, 152, 115, int(rng.integers(8, 28))), width=1)
    img = img.filter(ImageFilter.GaussianBlur(0.3))
    color = np.asarray(img, dtype=np.float32) / 255.0

    height = grain * 0.45 + fine * 0.22 + warp * 0.12
    height[seam] -= 0.34
    _save_jpg(color, out / "T_Wood_BaseColor.jpg", 93)
    _save_normal(height, out / "T_Wood_Normal.png", 1.8)
    return {"file": "T_Wood_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_marble(out: Path) -> dict:
    size = 1024
    h = w = size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    broad = _fbm(h, w, 3101, base=8, octaves=5)
    fine = _fbm(h, w, 3102, base=2.0, octaves=3)
    warp = _fbm(h, w, 3103, base=36, octaves=3)
    tile = 256
    tx = (xx // tile).astype(np.int32)
    ty = (yy // tile).astype(np.int32)
    checker = (tx + ty) % 2
    grout = ((xx % tile) < 4) | ((yy % tile) < 4)
    bevel = (((xx % tile) >= 4) & ((xx % tile) < 8)) | (((yy % tile) >= 4) & ((yy % tile) < 8))

    light = _hex("#4d4a44")
    mid = _hex("#3a3b3c")
    dark = _hex("#2c2e30")
    color = np.where(checker[:, :, None] == 1, light, mid).astype(np.float32)
    color = _mix(color, dark, np.clip(broad * 0.38 + fine * 0.12, 0, 1)[:, :, None])

    # Warm calcite veins. The pattern intentionally stays subtle so that the
    # characters remain the focal point.
    theta = 2 * math.pi * (3.0 * xx / w + 2.0 * yy / h + warp * 1.8)
    vein = np.power(np.clip(1.0 - np.abs(np.sin(theta)), 0, 1), 13)
    color = _mix(color, _hex("#85745a"), vein[:, :, None] * 0.22)
    theta2 = 2 * math.pi * (5.0 * xx / w - 3.0 * yy / h + broad * 1.1)
    vein2 = np.power(np.clip(1.0 - np.abs(np.sin(theta2)), 0, 1), 22)
    color = _mix(color, _hex("#70624e"), vein2[:, :, None] * 0.15)

    color[grout] = _mix(color[grout], _hex("#111315"), 0.86)
    color[bevel] = _mix(color[bevel], _hex("#aaa18e"), 0.12)
    color *= 0.94 + _fine_noise(h, w, 3110, 0.04)[:, :, None]

    height = 0.4 + broad * 0.2 + fine * 0.06
    height[grout] -= 0.26
    height[bevel] += 0.02
    _save_jpg(color, out / "T_MarbleFloor_BaseColor.jpg", 94)
    _save_normal(height, out / "T_MarbleFloor_Normal.png", 1.8)
    return {"file": "T_MarbleFloor_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_parquet(out: Path) -> dict:
    size = 1024
    factor = 2
    h = w = size * factor
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    square = 512
    sx = (xx // square).astype(np.int32)
    sy = (yy // square).astype(np.int32)
    horizontal = ((sx + sy) % 2) == 0
    plank_w = 128
    lx = xx % square
    ly = yy % square
    along = np.where(horizontal, lx, ly)
    across = np.where(horizontal, ly, lx)
    plank_id = (across // plank_w).astype(np.int32)
    seam = (across % plank_w) < 6
    board_edge = (lx < 4) | (ly < 4)
    grain = _smooth_noise_aniso(h, w, 28.0, 2.0, 12101)
    grain2 = _smooth_noise_aniso(h, w, 5.0, 1.1, 12102)
    varnish = _fbm(h, w, 12103, base=12, octaves=4)
    rng = np.random.default_rng(12104)
    tones = rng.uniform(-0.15, 0.15, 13)
    plank_tone = tones[(plank_id + sx * 3 + sy * 5) % len(tones)]

    dark = _hex("#2b1a10")
    mid = _hex("#4a2f1c")
    warm = _hex("#664225")
    color = np.empty((h, w, 3), dtype=np.float32)
    color[:] = mid
    color = _mix(color, dark, np.clip(0.35 + grain * 0.3 + varnish * 0.2, 0, 1)[:, :, None] * 0.50)
    color = _mix(color, warm, np.clip(grain2 * 0.55 + varnish * 0.25, 0, 1)[:, :, None] * 0.30)
    color *= (1.0 + plank_tone * 0.24)[:, :, None]
    color[seam] = _mix(color[seam], _hex("#120b07"), 0.82)
    color[board_edge] = _mix(color[board_edge], _hex("#0b0806"), 0.86)
    color *= 0.94 + _fine_noise(h, w, 12110, 0.055)[:, :, None]
    # Waxed highlights on the raised grain.
    color += (varnish[:, :, None] - 0.5) * 0.035
    # Small brass nails at the corners of each parquet square.
    for y0 in range(0, h, square):
        for x0 in range(0, w, square):
            for ox, oy in ((18, 18), (square - 18, 18), (18, square - 18), (square - 18, square - 18)):
                cx, cy = x0 + ox, y0 + oy
                rr = 7
                region = color[cy - rr:cy + rr, cx - rr:cx + rr]
                region[:] = _mix(region, _hex("#9a7438"), 0.55)
    img = _to_image(np.clip(color, 0, 1)).resize((size, size), Image.Resampling.LANCZOS)
    img.save(out / "T_Parquet_BaseColor.jpg", "JPEG", quality=93, subsampling=1,
             optimize=True, progressive=True)
    height = grain * 0.22 + grain2 * 0.10 + varnish * 0.06
    height[seam] -= 0.22
    height[board_edge] -= 0.30
    height_small = height.reshape(512, 4, 512, 4).mean(axis=(1, 3))
    _save_normal(height_small, out / "T_Parquet_Normal.png", 1.5)
    return {"file": "T_Parquet_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_damask(out: Path) -> dict:
    size = 1024
    factor = 2
    base = _hex("#19251f")
    pattern = _hex("#26372c")
    pale = _hex("#35473a")
    img, draw, f = _upsampled_draw(size, factor)
    img.paste(tuple((base * 255).astype(int).tolist()), (0, 0, size * f, size * f))
    draw = ImageDraw.Draw(img)
    cell = size * f // 2
    lw = max(2, 3 * f)
    muted = tuple((pattern * 255).astype(int).tolist()) + (32,)
    pale_c = tuple((pale * 255).astype(int).tolist()) + (22,)

    def motif(cx: float, cy: float, scale: float, alpha_scale: float = 1.0):
        s = scale
        # Central lily / fleur-de-lis.
        draw.line((cx, cy - 0.56 * s, cx, cy + 0.56 * s), fill=(*muted[:3], int(muted[3] * alpha_scale)), width=lw)
        draw.arc((cx - 0.28 * s, cy - 0.70 * s, cx + 0.02 * s, cy - 0.16 * s), 250, 116,
                 fill=(*pale_c[:3], int(pale_c[3] * alpha_scale)), width=lw)
        draw.arc((cx - 0.02 * s, cy - 0.70 * s, cx + 0.28 * s, cy - 0.16 * s), 64, 290,
                 fill=(*pale_c[:3], int(pale_c[3] * alpha_scale)), width=lw)
        draw.arc((cx - 0.44 * s, cy - 0.28 * s, cx, cy + 0.24 * s), 120, 300,
                 fill=(*muted[:3], int(muted[3] * alpha_scale)), width=lw)
        draw.arc((cx, cy - 0.28 * s, cx + 0.44 * s, cy + 0.24 * s), 240, 60,
                 fill=(*muted[:3], int(muted[3] * alpha_scale)), width=lw)
        draw.arc((cx - 0.38 * s, cy + 0.03 * s, cx + 0.38 * s, cy + 0.65 * s), 20, 160,
                 fill=(*muted[:3], int(muted[3] * alpha_scale)), width=lw)
        draw.ellipse((cx - 0.085 * s, cy - 0.72 * s, cx + 0.085 * s, cy - 0.60 * s),
                     outline=(*pale_c[:3], int(pale_c[3] * alpha_scale)), width=lw)
        draw.ellipse((cx - 0.055 * s, cy + 0.02 * s, cx + 0.055 * s, cy + 0.13 * s),
                     fill=(*pale_c[:3], int(pale_c[3] * alpha_scale)))

    # Diamond diaper and half-drop motifs.
    for ix in range(3):
        for iy in range(3):
            motif(ix * cell, iy * cell * 0.5 + (cell * 0.5 if ix % 2 else 0), cell * 0.42)
    for i in range(-2, 6):
        draw.line((i * cell, 0, i * cell + 2 * cell, 2 * cell), fill=(*muted[:3], 36), width=max(1, f))
        draw.line((i * cell, 2 * cell, i * cell + 2 * cell, 0), fill=(*muted[:3], 30), width=max(1, f))
    for cx in range(0, size * f + 1, cell // 2):
        for cy in range(0, size * f + 1, cell // 2):
            draw.ellipse((cx - 3 * f, cy - 3 * f, cx + 3 * f, cy + 3 * f), fill=(*pale_c[:3], 90))
    motif(cell // 2, cell // 2, cell * 0.32, 0.75)
    img = _downsample(img, size)

    color = np.asarray(img, dtype=np.float32) / 255.0
    h = w = size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    weave = (np.sin(xx * math.pi * 0.5) * np.sin(yy * math.pi * 0.5))[:, :, None] * 0.012
    color += weave
    color += (broad := _fbm(h, w, 4101, base=5, octaves=4))[:, :, None] * 0.035 - 0.0175
    color += _fine_noise(h, w, 4110, 0.004)[:, :, None]

    height = (color.mean(axis=2) - 0.1) * 1.4 + broad * 0.2
    _save_jpg(np.clip(color, 0, 1), out / "T_Damask_BaseColor.jpg", 92)
    height_small = height.reshape(512, 2, 512, 2).mean(axis=(1, 3))
    _save_normal(height_small, out / "T_Damask_Normal.png", 2.0)
    return {"file": "T_Damask_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_velvet(out: Path) -> dict:
    size = 1024
    h = w = size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    broad = _fbm(h, w, 5101, base=9, octaves=5)
    folds = _smooth_noise_aniso(h, w, 80, 5, 5102)
    weave = _smooth_noise_aniso(h, w, 1.2, 1.2, 5103)
    base = _hex("#4a1117")
    dark = _hex("#240609")
    warm = _hex("#7a2730")
    color = np.empty((h, w, 3), dtype=np.float32)
    color[:] = base
    color = _mix(color, dark, (0.25 + folds * 0.40 + broad * 0.15)[:, :, None])
    color = _mix(color, warm, np.clip(weave - 0.52, 0, 1)[:, :, None] * 0.30)
    color *= 0.92 + _fine_noise(h, w, 5110, 0.03)[:, :, None]
    height = folds * 0.45 + weave * 0.45 + broad * 0.1
    _save_jpg(color, out / "T_Velvet_BaseColor.jpg", 92)
    _save_normal(height, out / "T_Velvet_Normal.png", 1.7)
    return {"file": "T_Velvet_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_brass(out: Path) -> dict:
    size = 512
    h = w = size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    streaks = _smooth_noise_aniso(h, w, 1.2, 36.0, 6101)
    broad = _fbm(h, w, 6102, base=4, octaves=4)
    fine = _fine_noise(h, w, 6103, 0.035)
    base = _hex("#a37b3e")
    gold = _hex("#c6a15b")
    patina = _hex("#4a4a34")
    color = np.empty((h, w, 3), dtype=np.float32)
    color[:] = base
    color = _mix(color, gold, np.clip(streaks * 0.55 + broad * 0.25, 0, 1)[:, :, None])
    color = _mix(color, patina, np.clip((broad - 0.66) * 1.8, 0, 1)[:, :, None] * 0.38)
    color += fine[:, :, None]
    height = streaks * 0.5 + broad * 0.2 + fine * 5.0
    _save_jpg(np.clip(color, 0, 1), out / "T_Brass_BaseColor.jpg", 93)
    _save_normal(height, out / "T_Brass_Normal.png", 1.2)
    return {"file": "T_Brass_BaseColor.jpg", "resolution": [512, 512], "source": "procedural original"}


def make_iron(out: Path) -> dict:
    size = 512
    h = w = size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    broad = _fbm(h, w, 7101, base=4, octaves=4)
    scratch = _smooth_noise_aniso(h, w, 3, 32, 7102)
    fine = _fine_noise(h, w, 7103, 0.05)
    base = _hex("#15171a")
    blue = _hex("#242a30")
    rust = _hex("#5c3c26")
    color = np.empty((h, w, 3), dtype=np.float32)
    color[:] = base
    color = _mix(color, blue, broad[:, :, None] * 0.36)
    rust_mask = np.clip((broad - 0.72) * 2.2, 0, 1) * np.clip(scratch, 0, 1)
    color = _mix(color, rust, rust_mask[:, :, None] * 0.42)
    color += fine[:, :, None]
    height = scratch * 0.55 + broad * 0.2 + fine * 4.0
    _save_jpg(np.clip(color, 0, 1), out / "T_Iron_BaseColor.jpg", 93)
    _save_normal(height, out / "T_Iron_Normal.png", 1.1)
    return {"file": "T_Iron_BaseColor.jpg", "resolution": [512, 512], "source": "procedural original"}


def _draw_rose_window(size: int = 1024) -> Image.Image:
    factor = 2
    img = Image.new("RGB", (size * factor, size * factor), (4, 7, 10))
    d = ImageDraw.Draw(img)
    c = size * factor / 2
    R = size * factor * 0.485
    palette = ["#183f60", "#124a50", "#332852", "#6d401b", "#17384e", "#304726", "#51212b", "#123243"]
    for i in range(12):
        a0 = math.radians(i * 30 - 90)
        a1 = math.radians((i + 1) * 30 - 90)
        p0 = (c + math.cos(a0) * R * 0.93, c + math.sin(a0) * R * 0.93)
        p1 = (c + math.cos(a1) * R * 0.93, c + math.sin(a1) * R * 0.93)
        p2 = (c + math.cos(a1) * R * 0.20, c + math.sin(a1) * R * 0.20)
        p3 = (c + math.cos(a0) * R * 0.20, c + math.sin(a0) * R * 0.20)
        d.polygon([p0, p1, p2, p3], fill=palette[i % len(palette)])
    # Lead lines: concentric rings, radial ribs and petal jewels.
    lead = (9, 12, 14)
    for rr, lw in ((0.98, 12), (0.90, 8), (0.70, 7), (0.48, 6), (0.25, 5)):
        d.ellipse((c - R * rr, c - R * rr, c + R * rr, c + R * rr), outline=lead, width=lw * factor)
    for i in range(12):
        a = math.radians(i * 30 - 90)
        d.line((c + math.cos(a) * R * 0.25, c + math.sin(a) * R * 0.25,
                c + math.cos(a) * R * 0.95, c + math.sin(a) * R * 0.95),
               fill=lead, width=7 * factor)
        for rad in (0.56, 0.78):
            cx = c + math.cos(a) * R * rad
            cy = c + math.sin(a) * R * rad
            rr = R * 0.075
            d.ellipse((cx - rr, cy - rr, cx + rr, cy + rr), outline=lead, width=4 * factor,
                      fill="#8a5723" if rad > 0.6 else "#2d5c69")
    for i in range(12):
        a0 = math.radians(i * 30 - 90 + 15)
        cx = c + math.cos(a0) * R * 0.33
        cy = c + math.sin(a0) * R * 0.33
        rr = R * 0.055
        d.ellipse((cx - rr, cy - rr, cx + rr, cy + rr), fill="#75471c", outline=lead, width=3 * factor)
    # Central rose / sun.
    for rr, col in ((0.21, "#5e3718"), (0.16, "#8a5a28"), (0.11, "#a98348"), (0.06, "#4c1e1e")):
        d.ellipse((c - R * rr, c - R * rr, c + R * rr, c + R * rr), fill=col, outline=lead, width=5 * factor)
    for i in range(16):
        a = 2 * math.pi * i / 16
        d.line((c + math.cos(a) * R * 0.07, c + math.sin(a) * R * 0.07,
                c + math.cos(a) * R * 0.205, c + math.sin(a) * R * 0.205),
               fill=(168, 132, 74), width=4 * factor)

    # Slight painted-glass variation and vignette.
    arr = np.asarray(img, dtype=np.float32) / 255.0
    yy, xx = np.mgrid[0:size * factor, 0:size * factor].astype(np.float32)
    vignette = np.clip(1.0 - (((xx - c) ** 2 + (yy - c) ** 2) ** 0.5) / (R * 1.35), 0.0, 1.0)
    arr *= (0.72 + 0.28 * vignette)[:, :, None]
    noise = _fbm(size * factor, size * factor, 8101, base=8, octaves=4)
    arr *= (0.90 + 0.18 * noise)[:, :, None]
    img = Image.fromarray((np.clip(arr, 0, 1) * 255).astype(np.uint8), "RGB")
    return img.resize((size, size), Image.Resampling.LANCZOS).filter(ImageFilter.GaussianBlur(0.25))


def _draw_lancet_window(w: int = 512, h: int = 1024) -> Image.Image:
    """A jewelled two-light lancet with a leaded mosaic and rose medallion."""
    factor = 2
    W, H = w * factor, h * factor
    lead = (6, 8, 10)
    outer = Image.new("RGB", (W, H), (5, 7, 9))
    d = ImageDraw.Draw(outer)
    left, right = 30 * factor, (w - 30) * factor
    bottom = (h - 18) * factor
    spring = 390 * factor
    apex_y = 64 * factor
    center = W / 2
    arch = []
    for i in range(41):
        t = i / 40
        x = left + (center - left) * t
        y = spring - math.sin(t * math.pi / 2) * (spring - apex_y)
        arch.append((x, y))
    right_arch = [(2 * center - x, y) for x, y in reversed(arch)]
    mask_points = arch + right_arch + [(right, bottom), (left, bottom)]
    mask = Image.new("L", (W, H), 0)
    ImageDraw.Draw(mask).polygon(mask_points, fill=255)

    # Build a full leaded mosaic before clipping it to the pointed opening.
    mosaic = np.zeros((H, W, 3), dtype=np.float32)
    palette = np.array([
        [0.035, 0.120, 0.245], [0.025, 0.180, 0.205], [0.055, 0.095, 0.210],
        [0.200, 0.045, 0.075], [0.420, 0.240, 0.070], [0.150, 0.180, 0.060],
        [0.560, 0.380, 0.120], [0.120, 0.060, 0.225],
    ], dtype=np.float32)
    rng = np.random.default_rng(8240)
    rows = 8
    cols = 4
    pw, ph = W / cols, (bottom - 40 * factor) / rows
    for row in range(rows):
        for col in range(cols):
            x0 = int(col * pw)
            y0 = int(40 * factor + row * ph)
            x1 = int((col + 1) * pw)
            y1 = int(40 * factor + (row + 1) * ph)
            if col in (0, cols - 1):
                color_index = 3 if row % 3 == 0 else 0
            elif 2 <= row <= 5 and col in (1, 2):
                color_index = 6 if row in (2, 3) else 1
            else:
                color_index = (row * 2 + col) % 3
            base = palette[color_index]
            base = np.clip(base * rng.uniform(0.82, 1.08), 0.0, 1.0)
            yy, xx = np.mgrid[y0:y1, x0:x1]
            gx = (xx - x0) / max(x1 - x0, 1)
            gy = (yy - y0) / max(y1 - y0, 1)
            glow = 0.77 + 0.20 * (0.55 * (1 - gy) + 0.45 * (1 - gx))
            mosaic[y0:y1, x0:x1] = base[None, None, :] * glow[:, :, None]
    mosaic = np.clip(mosaic * 255, 0, 255).astype(np.uint8)
    mosaic_img = Image.fromarray(mosaic, "RGB")
    outer.paste(mosaic_img, (0, 0), mask)
    d = ImageDraw.Draw(outer)
    # Lead cames create the fine mosaic and the heavy border.
    for col in range(cols + 1):
        x = int(col * pw)
        d.line((x, int(40 * factor), x, bottom), fill=lead, width=7 * factor)
    for row in range(rows + 1):
        y = int(40 * factor + row * ph)
        d.line((0, y, W, y), fill=lead, width=6 * factor)
    d.line(mask_points + [mask_points[0]], fill=lead, width=11 * factor, joint="curve")
    # Stone-like mullion and transom inside the light.
    d.line((center, apex_y + 20 * factor, center, bottom), fill=(27, 29, 31), width=10 * factor)
    d.line((left, spring + 45 * factor, right, spring + 45 * factor), fill=(27, 29, 31), width=12 * factor)
    # A rose medallion in the head of the lancet.
    cy = 262 * factor
    R = 112 * factor
    for i in range(8):
        a0 = 2 * math.pi * i / 8 - math.pi / 2
        a1 = 2 * math.pi * (i + 1) / 8 - math.pi / 2
        pts = [(center, cy)]
        for t in (0.0, 1.0):
            a = a0 + (a1 - a0) * t
            pts.append((center + math.cos(a) * R, cy + math.sin(a) * R))
        col = palette[6 if i % 2 == 0 else 0]
        d.polygon(pts, fill=tuple((col * 255).astype(int).tolist()), outline=lead)
    d.ellipse((center - R * 0.32, cy - R * 0.32, center + R * 0.32, cy + R * 0.32),
              fill=(126, 83, 40), outline=lead, width=8 * factor)
    d.ellipse((center - 16 * factor, cy - 16 * factor, center + 16 * factor, cy + 16 * factor),
              fill=(196, 142, 74), outline=lead, width=5 * factor)
    arr = np.asarray(outer, dtype=np.float32) / 255.0
    noise = _fbm(H, W, 8201, base=5, octaves=4)
    arr *= (0.86 + 0.20 * noise)[:, :, None]
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    vignette = np.clip(1.0 - (((xx - center) / (W * 0.60)) ** 2 + ((yy - H * 0.55) / (H * 0.62)) ** 2), 0.0, 1.0)
    arr *= (0.80 + 0.24 * vignette)[:, :, None]
    img = Image.fromarray((np.clip(arr, 0, 1) * 255).astype(np.uint8), "RGB")
    return img.resize((w, h), Image.Resampling.LANCZOS).filter(ImageFilter.GaussianBlur(0.25))


def make_glass(out: Path) -> list[dict]:
    rose = _draw_rose_window(1024)
    rose.save(out / "T_Glass_Rose_BaseColor.jpg", "JPEG", quality=92, subsampling=1, optimize=True, progressive=True)
    lancet = _draw_lancet_window(1024, 1024)
    lancet.save(out / "T_Glass_Lancet_BaseColor.jpg", "JPEG", quality=92, subsampling=1, optimize=True, progressive=True)

    def emissive_variant(image: Image.Image) -> Image.Image:
        arr = np.asarray(image, dtype=np.float32) / 255.0
        gray = arr.mean(axis=2, keepdims=True)
        boosted = np.clip(gray * 0.34 + (arr - gray) * 1.45 + 0.014, 0.0, 1.0)
        boosted = np.power(boosted, 0.92) * 0.95
        return Image.fromarray((np.clip(boosted * 255, 0, 255)).astype(np.uint8), "RGB")

    emissive_variant(rose).save(out / "T_Glass_Rose_Emissive.jpg", "JPEG", quality=93,
                                subsampling=1, optimize=True, progressive=True)
    emissive_variant(lancet).save(out / "T_Glass_Lancet_Emissive.jpg", "JPEG", quality=93,
                                  subsampling=1, optimize=True, progressive=True)
    return [
        {"file": "T_Glass_Rose_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"},
        {"file": "T_Glass_Rose_Emissive.jpg", "resolution": [1024, 1024], "source": "procedural original"},
        {"file": "T_Glass_Lancet_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"},
        {"file": "T_Glass_Lancet_Emissive.jpg", "resolution": [1024, 1024], "source": "procedural original"},
    ]


def _painting_cell(size: int, kind: int, seed: int) -> Image.Image:
    factor = 2
    n = size * factor
    rng = np.random.default_rng(seed)
    img = Image.new("RGB", (n, n), (22, 19, 16))
    d = ImageDraw.Draw(img)
    if kind == 2:
        # A raven portrait; strong, readable silhouette without any third-party art.
        for y in range(n):
            t = y / max(n - 1, 1)
            d.line((0, y, n, y), fill=(int(24 + 20 * (1 - t)), int(25 + 20 * (1 - t)), int(29 + 20 * (1 - t))))
        cx, cy = n * 0.50, n * 0.50
        d.ellipse((cx - n * 0.22, cy - n * 0.28, cx + n * 0.22, cy + n * 0.18), fill=(16, 19, 21))
        d.ellipse((cx - n * 0.12, cy - n * 0.34, cx + n * 0.08, cy - n * 0.14), fill=(20, 23, 25))
        d.polygon([(cx + n * 0.06, cy - n * 0.27), (cx + n * 0.24, cy - n * 0.22), (cx + n * 0.07, cy - n * 0.20)],
                  fill=(79, 65, 49))
        d.ellipse((cx + n * 0.005, cy - n * 0.285, cx + n * 0.025, cy - n * 0.265), fill=(183, 142, 76))
        d.line((cx - n * 0.19, cy, cx - n * 0.31, cy + n * 0.18), fill=(14, 16, 18), width=8 * factor)
        d.line((cx + n * 0.14, cy, cx + n * 0.24, cy + n * 0.16), fill=(14, 16, 18), width=8 * factor)
        d.ellipse((n * 0.12, n * 0.08, n * 0.88, n * 0.88), outline=(65, 52, 37), width=4 * factor)
    else:
        # Ancestor silhouettes: deliberately abstract and painterly.
        bg_top = (31, 36, 30) if kind == 0 else (37, 28, 26)
        bg_bot = (9, 11, 11) if kind == 0 else (12, 8, 8)
        for y in range(n):
            t = y / max(n - 1, 1)
            d.line((0, y, n, y), fill=(int(bg_top[0] * (1 - t) + bg_bot[0] * t),
                                       int(bg_top[1] * (1 - t) + bg_bot[1] * t),
                                       int(bg_top[2] * (1 - t) + bg_bot[2] * t)))
        cx = n * (0.47 if kind == 0 else 0.54)
        # Halo / aged varnish.
        d.ellipse((cx - n * 0.30, n * 0.10, cx + n * 0.30, n * 0.70), fill=(46, 43, 34))
        # Sitter body.
        d.polygon([(cx - n * 0.32, n * 0.92), (cx - n * 0.24, n * 0.58), (cx - n * 0.12, n * 0.48),
                   (cx + n * 0.12, n * 0.48), (cx + n * 0.24, n * 0.58), (cx + n * 0.32, n * 0.92)],
                  fill=(17, 19, 18 if kind == 0 else 22))
        # Lace collar.
        d.polygon([(cx - n * 0.18, n * 0.50), (cx, n * 0.42), (cx + n * 0.18, n * 0.50),
                   (cx + n * 0.10, n * 0.57), (cx - n * 0.10, n * 0.57)], fill=(104, 96, 78))
        # Head and hair.
        d.ellipse((cx - n * 0.115, n * 0.20, cx + n * 0.115, n * 0.48), fill=(128, 112, 91))
        d.ellipse((cx - n * 0.13, n * 0.17, cx + n * 0.13, n * 0.42), fill=(19, 17, 16))
        d.ellipse((cx - n * 0.10, n * 0.23, cx + n * 0.10, n * 0.47), fill=(128, 112, 91))
        d.arc((cx - n * 0.11, n * 0.15, cx + n * 0.13, n * 0.41), 175, 355, fill=(22, 19, 17), width=8 * factor)
        # Eyes, nose, mouth with restrained painterly marks.
        for ex in (-0.045, 0.045):
            d.ellipse((cx + n * ex - n * 0.014, n * 0.32, cx + n * ex + n * 0.014, n * 0.335), fill=(27, 23, 20))
        d.line((cx, n * 0.33, cx - n * 0.012, n * 0.38), fill=(79, 63, 50), width=3 * factor)
        d.arc((cx - n * 0.04, n * 0.38, cx + n * 0.04, n * 0.42), 12, 168, fill=(58, 39, 36), width=3 * factor)
        # Hands folded, barely visible.
        d.ellipse((cx - n * 0.07, n * 0.68, cx + n * 0.07, n * 0.75), fill=(118, 102, 82))
        d.ellipse((n * 0.06, n * 0.07, n * 0.94, n * 0.95), outline=(57, 45, 31), width=5 * factor)

    # Craquelure and varnish bloom.
    d = ImageDraw.Draw(img, "RGBA")
    for _ in range(26):
        x = int(rng.integers(0, n))
        y = int(rng.integers(0, n))
        pts = [(x, y)]
        for _ in range(int(rng.integers(2, 5))):
            x = int(np.clip(x + rng.integers(-32 * factor, 32 * factor), 0, n - 1))
            y = int(np.clip(y + rng.integers(-30 * factor, 30 * factor), 0, n - 1))
            pts.append((x, y))
        d.line(pts, fill=(8, 7, 6, int(rng.integers(15, 45))), width=max(1, factor))
    img = img.filter(ImageFilter.GaussianBlur(1.1 * factor))
    arr = np.asarray(img, dtype=np.float32) / 255.0
    noise = _fbm(n, n, seed + 70, base=9, octaves=4)
    arr *= (0.86 + 0.28 * noise)[:, :, None]
    arr = arr * 0.92 + np.array([0.03, 0.02, 0.01])[None, None, :]
    return Image.fromarray((np.clip(arr, 0, 1) * 255).astype(np.uint8), "RGB").resize((size, size), Image.Resampling.LANCZOS)


def make_portraits(out: Path) -> dict:
    size = 1024
    atlas = Image.new("RGB", (size, size), (10, 10, 10))
    for idx in range(4):
        cell = _painting_cell(512, idx if idx < 3 else 2, 9100 + idx)
        atlas.paste(cell, ((idx % 2) * 512, (idx // 2) * 512))
    atlas.save(out / "T_Portrait_Atlas.jpg", "JPEG", quality=93, subsampling=1, optimize=True, progressive=True)
    return {"file": "T_Portrait_Atlas.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_clock(out: Path) -> dict:
    size = 512
    factor = 3
    img = Image.new("RGB", (size * factor, size * factor), (15, 16, 17))
    d = ImageDraw.Draw(img)
    c = size * factor / 2
    R = size * factor * 0.45
    d.ellipse((c - R, c - R, c + R, c + R), fill=(192, 177, 143), outline=(105, 79, 36), width=10 * factor)
    d.ellipse((c - R * 0.94, c - R * 0.94, c + R * 0.94, c + R * 0.94), outline=(78, 57, 30), width=3 * factor)
    for i in range(60):
        a = 2 * math.pi * i / 60 - math.pi / 2
        r0 = R * (0.79 if i % 5 else 0.72)
        r1 = R * 0.89
        width = 5 * factor if i % 5 == 0 else 2 * factor
        col = (78, 55, 27) if i % 5 == 0 else (135, 106, 57)
        d.line((c + math.cos(a) * r0, c + math.sin(a) * r0,
                c + math.cos(a) * r1, c + math.sin(a) * r1), fill=col, width=width)
    # Ornate hands fixed just before midnight.
    for angle, length, width in ((math.radians(-96), 0.55, 14), (math.radians(-176), 0.78, 8)):
        tipx = c + math.cos(angle) * R * length
        tipy = c + math.sin(angle) * R * length
        d.line((c, c, tipx, tipy), fill=(45, 37, 28), width=width * factor)
        d.ellipse((tipx - 6 * factor, tipy - 6 * factor, tipx + 6 * factor, tipy + 6 * factor), fill=(94, 70, 35))
    d.ellipse((c - 16 * factor, c - 16 * factor, c + 16 * factor, c + 16 * factor), fill=(87, 65, 35),
              outline=(42, 33, 23), width=3 * factor)
    # Moon-phase apertures and a small sun, an original occult clock dial.
    for idx, ang in enumerate((45, 135, 225, 315)):
        a = math.radians(ang)
        cx = c + math.cos(a) * R * 0.55
        cy = c + math.sin(a) * R * 0.55
        rr = R * 0.075
        d.ellipse((cx - rr, cy - rr, cx + rr, cy + rr), outline=(78, 57, 30), width=3 * factor)
        if idx % 2 == 0:
            d.ellipse((cx - rr * 0.6, cy - rr * 0.6, cx + rr * 0.6, cy + rr * 0.6), fill=(58, 44, 29))
    arr = np.asarray(img, dtype=np.float32) / 255.0
    arr *= (0.9 + 0.15 * _fbm(size * factor, size * factor, 9501, base=8, octaves=3))[:, :, None]
    img = Image.fromarray((np.clip(arr, 0, 1) * 255).astype(np.uint8), "RGB")
    img = img.resize((size, size), Image.Resampling.LANCZOS)
    img.save(out / "T_ClockFace.jpg", "JPEG", quality=94, subsampling=1, optimize=True, progressive=True)
    return {"file": "T_ClockFace.jpg", "resolution": [512, 512], "source": "procedural original"}


def make_medallion(out: Path) -> dict:
    size = 1024
    factor = 2
    img = Image.new("RGB", (size * factor, size * factor), (17, 19, 20))
    d = ImageDraw.Draw(img, "RGBA")
    c = size * factor / 2
    R = size * factor * 0.49
    # Aged stone ground inside the inlay.
    stone = np.random.default_rng(9600).normal(0, 1, (size * factor, size * factor)).astype(np.float32)
    stone = Image.fromarray(np.clip(47 + stone * 10, 0, 255).astype(np.uint8), "L").filter(ImageFilter.GaussianBlur(1.5))
    stone = Image.merge("RGB", (stone.point(lambda v: int(v * 0.90)), stone.point(lambda v: int(v * 0.95)), stone))
    img.paste(stone, (0, 0))
    d = ImageDraw.Draw(img, "RGBA")
    d.ellipse((c - R, c - R, c + R, c + R), outline=(198, 153, 80, 235), width=10 * factor)
    for rr, w in ((0.90, 4), (0.80, 7), (0.62, 3), (0.30, 4), (0.24, 2)):
        d.ellipse((c - R * rr, c - R * rr, c + R * rr, c + R * rr), outline=(180, 136, 67, 210), width=w * factor)
    # Compass / clock rose.
    for i in range(12):
        a = 2 * math.pi * i / 12 - math.pi / 2
        x0 = c + math.cos(a) * R * 0.31
        y0 = c + math.sin(a) * R * 0.31
        x1 = c + math.cos(a) * R * 0.78
        y1 = c + math.sin(a) * R * 0.78
        d.line((x0, y0, x1, y1), fill=(146, 109, 50, 200), width=3 * factor)
        xm = c + math.cos(a) * R * 0.60
        ym = c + math.sin(a) * R * 0.60
        d.ellipse((xm - 9 * factor, ym - 9 * factor, xm + 9 * factor, ym + 9 * factor),
                  outline=(192, 150, 76, 220), width=2 * factor)
        for side in (-1, 1):
            aa = a + side * 0.10
            d.arc((c - R * 0.64, c - R * 0.64, c + R * 0.64, c + R * 0.64),
                  math.degrees(aa) - 3, math.degrees(aa) + 3, fill=(175, 135, 68, 120), width=4 * factor)
    for i in range(8):
        a = 2 * math.pi * i / 8
        x = c + math.cos(a) * R * 0.43
        y = c + math.sin(a) * R * 0.43
        rr = R * 0.10
        pts = []
        for j in range(8):
            ang = 2 * math.pi * j / 8 + a
            rad = rr * (0.55 if j % 2 else 1.0)
            pts.append((x + math.cos(ang) * rad, y + math.sin(ang) * rad))
        d.polygon(pts, fill=(133, 54, 45, 190), outline=(211, 164, 89, 210))
    # Crescent and central garnet.
    d.arc((c - R * 0.19, c - R * 0.19, c + R * 0.19, c + R * 0.19), 70, 290, fill=(219, 180, 105, 230), width=7 * factor)
    d.ellipse((c - R * 0.065, c - R * 0.065, c + R * 0.065, c + R * 0.065),
              fill=(124, 44, 38, 230), outline=(204, 160, 89, 255), width=4 * factor)
    for i in range(16):
        a = 2 * math.pi * i / 16
        rr = R * 0.86
        x = c + math.cos(a) * rr
        y = c + math.sin(a) * rr
        d.ellipse((x - 4 * factor, y - 4 * factor, x + 4 * factor, y + 4 * factor), fill=(181, 140, 71, 200))
    # Slight worn edges.
    arr = np.asarray(img, dtype=np.float32) / 255.0
    arr *= (0.90 + 0.14 * _fbm(size * factor, size * factor, 9610, base=6, octaves=4))[:, :, None]
    img = Image.fromarray((np.clip(arr, 0, 1) * 255).astype(np.uint8), "RGB")
    img = img.resize((size, size), Image.Resampling.LANCZOS).filter(ImageFilter.GaussianBlur(0.4))
    img.save(out / "T_Medallion.jpg", "JPEG", quality=94, subsampling=1, optimize=True, progressive=True)
    return {"file": "T_Medallion.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_carpet(out: Path) -> dict:
    size = 1024
    h = w = size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    broad = _fbm(h, w, 10101, base=6, octaves=5)
    fine = _fbm(h, w, 10102, base=1.7, octaves=3)
    base = _hex("#421016")
    dark = _hex("#21070a")
    gold = _hex("#9a733b")
    color = np.empty((h, w, 3), dtype=np.float32)
    color[:] = base
    color = _mix(color, dark, broad[:, :, None] * 0.55)
    color += (fine[:, :, None] - 0.5) * 0.025
    border = 66
    edge = (xx < border) | (xx > w - border) | (yy < border) | (yy > h - border)
    edge2 = (xx < border + 12) | (xx > w - border - 12) | (yy < border + 12) | (yy > h - border - 12)
    inner = (xx > border + 22) & (xx < w - border - 22) & (yy > border + 22) & (yy < h - border - 22)
    color[edge] = _mix(color[edge], _hex("#16080a"), 0.65)
    color[edge & ~edge2] = _mix(color[edge & ~edge2], gold, 0.52)
    color[inner] = _mix(color[inner], _hex("#51121a"), 0.25)
    # Fine woven border pattern.
    stripe = (np.sin(xx * math.pi / 16) * np.sin(yy * math.pi / 16))[:, :, None]
    color[edge2] = np.clip(color[edge2] + stripe[edge2] * 0.03, 0, 1)
    # Central voided lozenge.
    cx = w / 2
    cy = h / 2
    diamond = np.abs(xx - cx) / (w * 0.34) + np.abs(yy - cy) / (h * 0.34)
    mask = (diamond > 0.93) & (diamond < 1.0) & inner
    color[mask] = _mix(color[mask], gold, 0.42)
    mask2 = (diamond > 0.75) & (diamond < 0.79) & inner
    color[mask2] = _mix(color[mask2], gold, 0.30)
    color *= 0.94 + _fine_noise(h, w, 10110, 0.055)[:, :, None]
    _save_jpg(color, out / "T_Carpet_BaseColor.jpg", 92)
    return {"file": "T_Carpet_BaseColor.jpg", "resolution": [1024, 1024], "source": "procedural original"}


def make_candle(out: Path) -> dict:
    size = 256
    h = w = size
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    broad = _fbm(h, w, 11101, base=3, octaves=3)
    ridge = _smooth_noise_aniso(h, w, 8, 1.5, 11102)
    base = _hex("#b7a786")
    shadow = _hex("#6f6149")
    color = np.empty((h, w, 3), dtype=np.float32)
    color[:] = base
    color = _mix(color, shadow, np.clip(ridge * 0.50 + broad * 0.25, 0, 1)[:, :, None] * 0.45)
    color += (broad[:, :, None] - 0.5) * 0.035
    _save_jpg(color, out / "T_Candle_BaseColor.jpg", 92)
    return {"file": "T_Candle_BaseColor.jpg", "resolution": [256, 256], "source": "procedural original"}


def make_contact_shadow(out: Path) -> dict:
    size = 512
    yy, xx = np.mgrid[0:size, 0:size].astype(np.float32)
    cx = cy = (size - 1) / 2
    dx = (xx - cx) / (size * 0.47)
    dy = (yy - cy) / (size * 0.37)
    radius = np.sqrt(dx * dx + dy * dy)
    noise = _fbm(size, size, 13101, base=13, octaves=4)
    alpha = np.clip(1.0 - radius, 0.0, 1.0) ** 1.7
    alpha *= 0.54 + noise * 0.18
    alpha = np.clip(alpha * 255.0, 0, 255).astype(np.uint8)
    color = np.zeros((size, size, 4), dtype=np.uint8)
    color[:, :, 0] = 18
    color[:, :, 1] = 12
    color[:, :, 2] = 9
    color[:, :, 3] = alpha
    Image.fromarray(color, "RGBA").save(out / "T_ContactShadow.png", "PNG", optimize=True)
    return {"file": "T_ContactShadow.png", "resolution": [512, 512], "source": "procedural original"}


def make_contact_sheet(out: Path, entries: list[dict]) -> None:
    thumbs = []
    for entry in entries:
        path = out / entry["file"]
        if not path.exists():
            continue
        img = Image.open(path).convert("RGB")
        img.thumbnail((220, 220), Image.Resampling.LANCZOS)
        thumbs.append((entry["file"], img.copy()))
    if not thumbs:
        return
    cell_w, cell_h = 250, 270
    cols = 5
    rows = math.ceil(len(thumbs) / cols)
    sheet = Image.new("RGB", (cols * cell_w, rows * cell_h), (23, 23, 23))
    d = ImageDraw.Draw(sheet)
    for index, (name, img) in enumerate(thumbs):
        x = (index % cols) * cell_w + 15
        y = (index // cols) * cell_h + 12
        sheet.paste(img, (x, y))
        d.text((x, y + 228), name.replace("_BaseColor", "")[:34], fill=(205, 198, 182))
    sheet.save(out / "contact_sheet.jpg", "JPEG", quality=90, optimize=True)


def lift_albedo(out: Path) -> None:
    """Lift the dark Gothic albedo into a mid-dark range for Three.js.

    The runtime does not add an environment map or own shadow pass, so pure
    physically-dark charcoal and walnut values collapse to black under ACES.
    This is a print-style tone lift, not an exposure change to the scene.
    """
    names = [
        "T_Stone_BaseColor.jpg",
        "T_Wood_BaseColor.jpg",
        "T_MarbleFloor_BaseColor.jpg",
        "T_Parquet_BaseColor.jpg",
        "T_Damask_BaseColor.jpg",
        "T_Velvet_BaseColor.jpg",
        "T_Brass_BaseColor.jpg",
        "T_Iron_BaseColor.jpg",
        "T_Carpet_BaseColor.jpg",
    ]
    for name in names:
        path = out / name
        if not path.exists():
            continue
        image = Image.open(path).convert("RGB")
        arr = np.asarray(image, dtype=np.float32) / 255.0
        arr = np.power(np.clip(arr, 0.0, 1.0), 0.72) * 1.015
        arr = np.clip(arr, 0.0, 1.0)
        Image.fromarray((arr * 255.0 + 0.5).astype(np.uint8), "RGB").save(
            path, "JPEG", quality=94, subsampling=1, optimize=True, progressive=True
        )


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--out", required=True)
    args = parser.parse_args()
    out = Path(args.out).resolve()
    out.mkdir(parents=True, exist_ok=True)
    entries: list[dict] = []
    generators = [
        make_stone,
        make_wood,
        make_marble,
        make_parquet,
        make_damask,
        make_velvet,
        make_brass,
        make_iron,
        make_glass,
        make_portraits,
        make_clock,
        make_medallion,
        make_carpet,
        make_candle,
        make_contact_shadow,
    ]
    for generator in generators:
        result = generator(out)
        if isinstance(result, list):
            entries.extend(result)
        else:
            entries.append(result)
        print(f"generated {generator.__name__}", flush=True)
    lift_albedo(out)
    make_contact_sheet(out, entries)
    manifest = {
        "formatVersion": 1,
        "project": "neo-bpsys-wpf Default 3D Stage",
        "generator": "tools/Scene3DStage/generate_textures.py",
        "license": "Original work, created for this repository",
        "thirdPartyArtAssets": [],
        "textures": entries,
    }
    (out / "texture_manifest.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"texture set written to {out}")


if __name__ == "__main__":
    main()
