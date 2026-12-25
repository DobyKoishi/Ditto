"""Generate minimalist Ditto running-rabbit outline icons (zero eyes, zero mouth).

Uses dense capsule-swept vector rendering on a 4x supersampled canvas for
razor-smooth, artifact-free continuous crimson strokes (#C81E2B).

Outputs:
- Assets/DittoIcon-Title.png (128x128, transparent background, crimson outline only)
- Assets/DittoIcon-64.png (64x64, transparent background, crimson outline only)
- Assets/DittoIcon.png (512x512, white rounded-rectangle background, crimson outline)
- Assets/Ditto.ico (multi-size 16/24/32/48/64/128/256, white rounded-rectangle background)
"""

from __future__ import annotations

import math
from pathlib import Path
from PIL import Image, ImageDraw

CRIMSON = (200, 30, 43, 255)  # #C81E2B
WHITE = (255, 255, 255, 255)


def sample_cubic(p0, p1, p2, p3, steps=80):
    pts = []
    for i in range(steps + 1):
        t = i / steps
        mt = 1.0 - t
        x = mt**3 * p0[0] + 3 * mt**2 * t * p1[0] + 3 * mt * t**2 * p2[0] + t**3 * p3[0]
        y = mt**3 * p0[1] + 3 * mt**2 * t * p1[1] + 3 * mt * t**2 * p2[1] + t**3 * p3[1]
        pts.append((x, y))
    return pts


def draw_capsule_stroke(draw: ImageDraw.ImageDraw, pts, color, width: float):
    """Draw a perfectly smooth constant-width stroke by sweeping discs densely."""
    r = width * 0.5
    step_max = max(0.75, width * 0.12)
    prev = pts[0]
    draw.ellipse((prev[0] - r, prev[1] - r, prev[0] + r, prev[1] + r), fill=color)
    for curr in pts[1:]:
        dx = curr[0] - prev[0]
        dy = curr[1] - prev[1]
        dist = math.hypot(dx, dy)
        if dist == 0:
            continue
        n = max(1, int(math.ceil(dist / step_max)))
        for k in range(1, n + 1):
            t = k / n
            x = prev[0] + dx * t
            y = prev[1] + dy * t
            draw.ellipse((x - r, y - r, x + r, y + r), fill=color)
        prev = curr


def rabbit_strokes_normalized():
    """Minimalist sleek leaping rabbit silhouette in 0..100 coordinates.
    Continuous crisp outline, generous negative space, ZERO eyes/mouth/nose.
    """
    # Primary sweeping leaping contour: tail base -> arched back -> long ear -> head -> chest -> front leg -> belly -> hind leg
    outer = []
    # Smooth arched back rising rightwards from rump
    outer += sample_cubic((22, 56), (27, 40), (47, 36), (63, 41))
    # Back of neck up into graceful ear base
    outer += sample_cubic((63, 41), (65, 38), (66, 35), (64, 31))[1:]
    # Tall sleek swept-back ear (outer loop with wide open interior!)
    outer += sample_cubic((64, 31), (56, 22), (46, 17), (39, 19))[1:]
    outer += sample_cubic((39, 19), (34, 21), (36, 27), (45, 31))[1:]
    outer += sample_cubic((45, 31), (52, 34), (58, 35), (62, 35))[1:]
    # Wait: keep head/snout separate from ear tip so inner ear stays clean!

    # Cleaner, non-self-intersecting dual-arc design:
    body = []
    # Arched back (rump -> shoulders)
    body += sample_cubic((21, 56), (28, 39), (49, 36), (64, 41))
    # Head dome -> rounded snout tip (facing right, NO facial marks)
    body += sample_cubic((64, 41), (70, 34), (80, 34), (87, 41))[1:]
    body += sample_cubic((87, 41), (89, 44), (86, 48), (80, 49))[1:]
    # Cheek/throat curve down into chest & leaping front leg
    body += sample_cubic((80, 49), (74, 50), (72, 53), (75, 57))[1:]
    body += sample_cubic((75, 57), (81, 63), (86, 68), (85, 73))[1:]
    body += sample_cubic((85, 73), (84, 76), (79, 75), (76, 70))[1:]
    body += sample_cubic((76, 70), (72, 64), (67, 60), (61, 60))[1:]
    # Sleek tucked belly curve
    body += sample_cubic((61, 60), (50, 62), (41, 62), (34, 61))[1:]
    # Powerful kicking hind leg extending back-left
    body += sample_cubic((34, 61), (27, 68), (19, 74), (11, 75))[1:]
    body += sample_cubic((11, 75), (7, 75), (7, 70), (12, 68))[1:]
    body += sample_cubic((12, 68), (18, 65), (21, 61), (21, 56))[1:]

    # Single clean swept-back ear curving gracefully over the neck (clear open loop!)
    ear = []
    ear += sample_cubic((67, 38), (59, 25), (47, 17), (37, 19))
    ear += sample_cubic((37, 19), (33, 20), (35, 25), (43, 29))[1:]
    ear += sample_cubic((43, 29), (51, 33), (59, 37), (64, 41))[1:]

    # Delicate cotton tail arc tucked neatly at rump
    tail = []
    tail += sample_cubic((21, 56), (14, 55), (10, 49), (13, 44))
    tail += sample_cubic((13, 44), (16, 40), (22, 43), (23, 50))[1:]

    return [body, ear, tail]


def render_icon(size: int, with_rounded_white_bg: bool, stroke_ratio: float, pad_ratio: float) -> Image.Image:
    scale = 4
    hi = size * scale
    img = Image.new("RGBA", (hi, hi), (0, 0, 0, 0))
    draw = ImageDraw.Draw(img)

    if with_rounded_white_bg:
        margin = int(round(hi * 0.03))
        radius = int(round((hi - 2 * margin) * 0.22))
        draw.rounded_rectangle(
            (margin, margin, hi - margin, hi - margin),
            radius=radius,
            fill=WHITE,
        )

    inner_box = hi * (1.0 - 2.0 * pad_ratio)
    offset_x = hi * pad_ratio + hi * 0.01
    offset_y = hi * pad_ratio + hi * 0.03  # Optical center for swept ear

    stroke_w = max(2.2 * scale, hi * stroke_ratio)
    for stroke in rabbit_strokes_normalized():
        pts = [(offset_x + x / 100.0 * inner_box, offset_y + y / 100.0 * inner_box) for x, y in stroke]
        draw_capsule_stroke(draw, pts, CRIMSON, stroke_w)

    return img.resize((size, size), Image.Resampling.LANCZOS)


def main():
    assets_dir = Path(__file__).resolve().parents[1] / "src" / "Ditto.App" / "Assets"
    assets_dir.mkdir(parents=True, exist_ok=True)

    # 1. Transparent titlebar outline icons (NO white background inside launcher)
    title_128 = render_icon(128, with_rounded_white_bg=False, stroke_ratio=0.050, pad_ratio=0.04)
    title_128.save(assets_dir / "DittoIcon-Title.png", format="PNG")
    title_64 = render_icon(64, with_rounded_white_bg=False, stroke_ratio=0.054, pad_ratio=0.04)
    title_64.save(assets_dir / "DittoIcon-64.png", format="PNG")

    # 2. White rounded-rectangle icon for desktop, shortcuts, and taskbar
    app_512 = render_icon(512, with_rounded_white_bg=True, stroke_ratio=0.044, pad_ratio=0.10)
    app_512.save(assets_dir / "DittoIcon.png", format="PNG")

    # Multi-resolution ICO with slightly bolder stroke at small sizes for crispness
    ico_sizes = [16, 24, 32, 48, 64, 128, 256]
    ico_frames = []
    for sz in ico_sizes:
        sr = 0.068 if sz <= 24 else (0.056 if sz <= 48 else 0.044)
        ico_frames.append(render_icon(sz, with_rounded_white_bg=True, stroke_ratio=sr, pad_ratio=0.09))
    ico_frames[-1].save(
        assets_dir / "Ditto.ico",
        format="ICO",
        append_images=ico_frames[:-1],
    )
    print(f"Regenerated smooth outline icons in {assets_dir}")


if __name__ == "__main__":
    main()
