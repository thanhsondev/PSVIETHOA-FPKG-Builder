#!/usr/bin/env python3
"""Logo PSVH và bộ icon màu Vice City (theme "Vice City") từ logo gốc của psviethoa.com.

Cách dùng:  python3 scripts/make-vicecity-logo.py
Nguồn:      src/PsViethoa.FpkgBuilder.App/Assets/logo-dark.png (biểu tượng PlayStation xanh + chữ VH trắng + cờ, nền trong suốt, 1024×569)
Kết quả:    src/PsViethoa.FpkgBuilder.App/Assets/vicecity/logo-dark.png  (thanh bên, cùng cỡ với logo gốc)
            src/PsViethoa.FpkgBuilder.App/Assets/vicecity/icon-*.png, app.ico  (icon cửa sổ khi dùng theme Vice City)

Biểu tượng PS và dấu ® tô dải màu hoàng hôn chéo kiểu Vice City (cam → hồng neon → tím), chữ VH trắng ánh hồng; cờ Việt Nam giữ
nguyên màu. Icon: ô bo góc kiểu macOS (như scripts/make-icons.py), nền đêm tím, mặt trời và đường chân trời synthwave, viền neon.
"""
from __future__ import annotations

import sys
from pathlib import Path

try:
    import numpy as np
    from PIL import Image, ImageDraw, ImageFilter
except ImportError:  # pragma: no cover
    sys.exit("Cần Pillow và numpy: pip3 install pillow numpy")

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "src" / "PsViethoa.FpkgBuilder.App" / "Assets"
OUT = ASSETS / "vicecity"

SUNSET = [(0.0, (255, 190, 80)), (0.42, (255, 77, 157)), (1.0, (140, 82, 255))]   # cam → hồng neon → tím
VH_TOP, VH_BOTTOM = (255, 255, 255), (255, 196, 228)
NIGHT_TOP, NIGHT_BOTTOM = (44, 14, 72), (14, 7, 28)
NEON_PINK = (255, 77, 157)

SIZE = 1024
LOGO_WIDTH = 0.80
CORNER = 0.2237
SIZES = [16, 32, 48, 64, 128, 256, 512, 1024]


def ramp(t: np.ndarray, stops: list[tuple[float, tuple[int, int, int]]]) -> np.ndarray:
    """Dải màu nhiều điểm: t ∈ [0, 1] → RGB (float)."""
    t = np.clip(t, 0.0, 1.0)
    out = np.zeros(t.shape + (3,), dtype=np.float64)
    for (p0, c0), (p1, c1) in zip(stops, stops[1:]):
        inside = (t >= p0) & (t <= p1)
        k = ((t - p0) / (p1 - p0))[..., None]
        out[inside] = (np.array(c0) * (1 - k) + np.array(c1) * k)[inside]
    return out


def recolor(logo: Image.Image) -> Image.Image:
    px = np.asarray(logo.convert("RGBA")).astype(np.float64)
    r, g, b, a = px[..., 0], px[..., 1], px[..., 2], px[..., 3]
    playstation = (b > 90) & (r < 110) & (g < 80) & (a > 0)          # xanh PlayStation (#1A00A8) + dấu ®
    letters = (r > 170) & (g > 170) & (b > 170) & (a > 0)            # chữ VH trắng
    out = px.copy()

    ys, xs = np.nonzero(playstation)
    x0, x1, y0, y1 = xs.min(), xs.max(), ys.min(), ys.max()
    yy, xx = np.mgrid[0:px.shape[0], 0:px.shape[1]]
    diagonal = ((xx - x0) / max(1, x1 - x0) * 0.55 + (yy - y0) / max(1, y1 - y0) * 0.45)
    out[..., :3][playstation] = ramp(diagonal, SUNSET)[playstation]

    ys, xs = np.nonzero(letters)
    if len(ys):
        t = ((yy - ys.min()) / max(1, ys.max() - ys.min()))[..., None]
        vh = np.array(VH_TOP) * (1 - t) + np.array(VH_BOTTOM) * t
        out[..., :3][letters] = vh[letters]

    return Image.fromarray(out.round().astype(np.uint8), "RGBA")


def rounded_mask(size: int, radius: int) -> Image.Image:
    mask = Image.new("L", (size * 4, size * 4), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, size * 4 - 1, size * 4 - 1), radius=radius * 4, fill=255)
    return mask.resize((size, size), Image.LANCZOS)


def radial(size: int, cx: float, cy: float, rx: float, ry: float, color: tuple[int, int, int], alpha: float) -> Image.Image:
    yy, xx = np.mgrid[0:size, 0:size]
    d = np.sqrt(((xx - cx) / rx) ** 2 + ((yy - cy) / ry) ** 2)
    a = np.clip(1 - d, 0, 1) ** 1.6 * alpha * 255
    layer = np.zeros((size, size, 4), dtype=np.uint8)
    layer[..., :3] = color
    layer[..., 3] = a.astype(np.uint8)
    return Image.fromarray(layer, "RGBA")


def background() -> Image.Image:
    t = np.linspace(0, 1, SIZE)[:, None, None]
    sky = np.array(NIGHT_TOP) * (1 - t) + np.array(NIGHT_BOTTOM) * t
    tile = Image.fromarray(np.repeat(sky, SIZE, axis=1).astype(np.uint8), "RGB").convert("RGBA")

    horizon = int(SIZE * 0.74)
    tile.alpha_composite(radial(SIZE, SIZE / 2, horizon, SIZE * 0.75, SIZE * 0.42, NEON_PINK, 0.55))
    tile.alpha_composite(radial(SIZE, SIZE / 2, horizon, SIZE * 0.38, SIZE * 0.20, (255, 170, 70), 0.45))

    # Mặt trời synthwave nửa vầng trên đường chân trời, có các khe ngang.
    sun = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    radius = int(SIZE * 0.25)
    cx, cy = SIZE // 2, horizon
    yy, xx = np.mgrid[0:SIZE, 0:SIZE]
    inside = ((xx - cx) ** 2 + (yy - cy) ** 2 <= radius ** 2) & (yy <= cy)
    t = np.clip((yy - (cy - radius)) / radius, 0, 1)
    color = ramp(t, [(0.0, (255, 214, 102)), (0.55, (255, 120, 90)), (1.0, NEON_PINK)])
    slits = np.zeros_like(inside)
    for i in range(5):
        top = cy - int(radius * (0.42 - i * 0.085))
        slits |= (yy >= top) & (yy < top + 6 + i * 3)
    keep = inside & ~slits
    layer = np.zeros((SIZE, SIZE, 4), dtype=np.uint8)
    layer[..., :3] = color.round().astype(np.uint8)
    layer[..., 3] = np.where(keep, 150, 0).astype(np.uint8)
    sun = Image.fromarray(layer, "RGBA")
    tile.alpha_composite(sun)

    # Mặt nước tối + lưới chân trời (các đường ngang thưa dần về phía trước).
    draw = ImageDraw.Draw(tile)
    draw.rectangle((0, horizon, SIZE, SIZE), fill=(14, 7, 28, 255))
    gap, y = 10.0, float(horizon)
    while y < SIZE:
        alpha = int(150 * (1 - (y - horizon) / (SIZE - horizon)) + 40)
        draw.line((0, int(y), SIZE, int(y)), fill=NEON_PINK + (alpha,), width=3)
        gap *= 1.45
        y += gap
    for k in range(-6, 7):
        draw.line((SIZE / 2 + k * 40, horizon, SIZE / 2 + k * 260, SIZE), fill=NEON_PINK + (70,), width=2)
    draw.line((0, horizon, SIZE, horizon), fill=(255, 200, 120, 230), width=4)
    return tile


def neon_border(icon: Image.Image, radius: int) -> None:
    ring = Image.new("L", (SIZE, SIZE), 0)
    ImageDraw.Draw(ring).rounded_rectangle((14, 14, SIZE - 15, SIZE - 15), radius=radius - 14, outline=255, width=12)
    yy, xx = np.mgrid[0:SIZE, 0:SIZE]
    color = ramp((xx + yy) / (2 * SIZE), SUNSET).round().astype(np.uint8)
    layer = np.dstack([color, np.asarray(ring)])
    glow = Image.fromarray(layer, "RGBA").filter(ImageFilter.GaussianBlur(10))
    icon.alpha_composite(glow)
    icon.alpha_composite(Image.fromarray(layer, "RGBA"))


def build_icon(logo: Image.Image) -> Image.Image:
    tile = background()
    logo = logo.crop(logo.getbbox())
    width = round(SIZE * LOGO_WIDTH)
    height = round(logo.height * width / logo.width)
    logo = logo.resize((width, height), Image.LANCZOS)
    x, y = (SIZE - width) // 2, int(SIZE * 0.40 - height / 2)

    # Bóng tối nhẹ dưới logo cho nổi trên mặt trời.
    shadow = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    shadow.paste((10, 4, 20, 200), (x, y + 10), logo.split()[3])
    tile.alpha_composite(shadow.filter(ImageFilter.GaussianBlur(14)))
    tile.alpha_composite(logo, (x, y))

    radius = round(SIZE * CORNER)
    neon_border(tile, radius)
    icon = Image.new("RGBA", (SIZE, SIZE), (0, 0, 0, 0))
    icon.paste(tile, (0, 0), rounded_mask(SIZE, radius))
    return icon


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    logo = recolor(Image.open(ASSETS / "logo-dark.png"))
    logo.save(OUT / "logo-dark.png", optimize=True)

    icon = build_icon(logo)
    for size in SIZES:
        (icon if size == SIZE else icon.resize((size, size), Image.LANCZOS)).save(OUT / f"icon-{size}.png", optimize=True)
    icon.save(OUT / "app.ico", sizes=[(s, s) for s in (16, 24, 32, 48, 64, 128, 256)])
    print("Wrote", OUT)


if __name__ == "__main__":
    main()
