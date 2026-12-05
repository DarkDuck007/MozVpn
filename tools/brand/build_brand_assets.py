#!/usr/bin/env python3
"""Build MozVPN brand assets from the artist's sketch sheet.

Stage 1 (``trace``) turns ``assets/new_moz.png`` into palette-snapped master SVGs in
``assets/brand``. Stage 2 (``export``) derives every platform asset from those masters:

* ``Moz_Avalonia/Styles/MozArt.axaml``   native DrawingImage resources (no SVG runtime needed)
* ``Moz_Avalonia/Assets/moz-icon.ico``   window / executable icon
* ``Moz_Avalonia/Assets/tray-icon.png``  transparent tray icon
* ``Moz_Avalonia.Android/Resources/...``  adaptive launcher icon, monochrome icon, status-bar icon
* ``MozVpnMAUI``, ``MozVPNMaui2``, ``WinTestApp``  MAUI app-icon / splash SVGs

Requirements (use a throwaway virtualenv)::

    python3 -m venv /tmp/mozbrand && /tmp/mozbrand/bin/pip install vtracer pillow numpy resvg-py
    /tmp/mozbrand/bin/python tools/brand/build_brand_assets.py all

The master SVGs are committed, so ``export`` alone is enough after hand-editing them.
"""
from __future__ import annotations

import argparse
import io
import math
import re
import sys
from dataclasses import dataclass, field
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SHEET = ROOT / "assets" / "new_moz.png"
BRAND = ROOT / "assets" / "brand"

# Left-to-right order of the sketch sheet.
SKETCHES = [
    "banana-peeling",       # 1
    "banana-half-peeled",   # 2  connect button: idle / connecting
    "banana-lounging",      # 3  connect button: connected
    "banana-bloom",         # 4
    "banana-open-peel",     # 5
    "moz-duck",             # 6  app icon + splash
]

OUTLINE = "#25120D"
YELLOW = "#FFC736"
CREAM = "#FFE8AC"
CREAM_SHADE = "#F2CD8C"
YELLOW_SHADE = "#F2B12C"
PEEL_LINE = "#DA8C3E"
BEAK = "#FF9336"
STEM = "#4B2A22"
PALETTE = [OUTLINE, YELLOW, CREAM, CREAM_SHADE, YELLOW_SHADE, PEEL_LINE, BEAK, STEM]

ICON_BACKGROUND = "#13263A"   # navy that matches the Avalonia dark theme cards
FAILED_COLORS = {YELLOW: "#C9BC97", YELLOW_SHADE: "#BDAE88", CREAM: "#EFE7D3", CREAM_SHADE: "#E0D5BA",
                 PEEL_LINE: "#AE9273", BEAK: "#C99772", STEM: "#5A4A44"}
SWEAT = "#8CCBF5"

NUM = re.compile(r"[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")
TOK = re.compile(r"[MmLlCcZzHhVvSsQqTt]|[-+]?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?")


# --------------------------------------------------------------------------- scene model
@dataclass
class Fill:
    color: str
    d: str


@dataclass
class Stroke:
    color: str
    width: float
    d: str


@dataclass
class Group:
    items: list
    rotate: tuple[float, float, float] | None = None   # (degrees, cx, cy)
    scale: float = 1.0
    translate: tuple[float, float] = (0.0, 0.0)


@dataclass
class Art:
    width: float
    height: float
    items: list = field(default_factory=list)


def fmt(v: float) -> str:
    s = f"{v:.2f}".rstrip("0").rstrip(".")
    return "0" if s in ("-0", "") else s


def normalize_path(d: str, scale: float = 1.0) -> str:
    """Re-serialize path data with explicit separators (Avalonia's parser dislikes '.5.3')."""
    out: list[str] = []
    for tok in TOK.findall(d):
        if tok.isalpha():
            out.append(tok)
        else:
            out.append(fmt(float(tok) * scale))
    text = " ".join(out)
    return re.sub(r" ?([MmLlCcZz]) ?", r"\1", text).replace(" -", "-")


def nearest(color: str, palette=PALETTE) -> str:
    def rgb(c):
        return tuple(int(c[i:i + 2], 16) for i in (1, 3, 5))
    r, g, b = rgb(color)
    return min(palette, key=lambda p: sum((x - y) ** 2 for x, y in zip(rgb(p), (r, g, b))))


# --------------------------------------------------------------------------- SVG I/O
def art_to_svg(art: Art, width: float | None = None, height: float | None = None,
               background: str | None = None, view: tuple | None = None) -> str:
    vx, vy, vw, vh = view or (0, 0, art.width, art.height)
    w = width or vw
    h = height or vh
    lines = [f'<svg xmlns="http://www.w3.org/2000/svg" width="{fmt(w)}" height="{fmt(h)}" '
             f'viewBox="{fmt(vx)} {fmt(vy)} {fmt(vw)} {fmt(vh)}">']
    if background:
        lines.append(f'  <rect x="{fmt(vx)}" y="{fmt(vy)}" width="{fmt(vw)}" height="{fmt(vh)}" fill="{background}"/>')

    def emit(items, indent):
        pad = "  " * indent
        for it in items:
            if isinstance(it, Fill):
                lines.append(f'{pad}<path fill="{it.color}" d="{it.d}"/>')
            elif isinstance(it, Stroke):
                lines.append(f'{pad}<path fill="none" stroke="{it.color}" stroke-width="{fmt(it.width)}" '
                             f'stroke-linecap="round" stroke-linejoin="round" d="{it.d}"/>')
            else:
                tf = []
                if it.translate != (0.0, 0.0):
                    tf.append(f"translate({fmt(it.translate[0])} {fmt(it.translate[1])})")
                if it.scale != 1.0:
                    tf.append(f"scale({fmt(it.scale)})")
                if it.rotate:
                    tf.append(f"rotate({fmt(it.rotate[0])} {fmt(it.rotate[1])} {fmt(it.rotate[2])})")
                attr = f' transform="{" ".join(tf)}"' if tf else ""
                lines.append(f"{pad}<g{attr}>")
                emit(it.items, indent + 1)
                lines.append(f"{pad}</g>")

    emit(art.items, 1)
    lines.append("</svg>")
    return "\n".join(lines) + "\n"


def load_master(name: str) -> Art:
    text = (BRAND / f"{name}.svg").read_text()
    m = re.search(r'viewBox="0 0 ([\d.]+) ([\d.]+)"', text)
    art = Art(float(m.group(1)), float(m.group(2)))
    for fill, d in re.findall(r'<path fill="(#[0-9A-Fa-f]{6})" d="([^"]+)"', text):
        art.items.append(Fill(fill.upper(), d))
    return art


# --------------------------------------------------------------------------- stage 1: trace
def trace() -> None:
    import numpy as np
    import vtracer
    from PIL import Image

    BRAND.mkdir(parents=True, exist_ok=True)
    sheet = Image.open(SHEET).convert("RGBA")
    a = np.array(sheet)
    fg = (a[..., 3] > 20) & ~((a[..., 0] > 245) & (a[..., 1] > 245) & (a[..., 2] > 245))
    cols = fg.any(0)
    runs, start, last, inrun = [], 0, 0, False
    for x, c in enumerate(cols):
        if c:
            if not inrun:
                start, inrun = x, True
            last = x
        elif inrun and x - last > 40:
            runs.append((start, last))
            inrun = False
    if inrun:
        runs.append((start, last))
    if len(runs) != len(SKETCHES):
        sys.exit(f"Expected {len(SKETCHES)} sketches, found {len(runs)}")

    pal = np.array([[int(c[i:i + 2], 16) for i in (1, 3, 5)] for c in PALETTE], dtype=float)
    upscale, pad = 4, 12
    meta = {}
    for name, (x0, x1) in zip(SKETCHES, runs):
        ys = np.where(fg[:, x0:x1 + 1].any(1))[0]
        crop = sheet.crop((x0 - pad, ys[0] - pad, x1 + pad + 1, ys[-1] + pad + 1))
        ca = np.array(crop)
        # A palette colour is used only when enough pixels match it closely; anti-aliased
        # outline fringes must not introduce spurious colour regions.
        solid = ca[ca[..., 3] > 250][:, :3].astype(float)
        dist = ((solid[:, None, :] - pal[None]) ** 2).sum(-1)
        close = (dist.min(1) < 18 ** 2)
        counts = np.bincount(dist.argmin(1)[close], minlength=len(PALETTE))
        use = [c for i, c in enumerate(PALETTE) if counts[i] >= 120]
        upal = pal[[PALETTE.index(c) for c in use]]
        up = np.array(crop.resize((crop.width * upscale, crop.height * upscale), Image.LANCZOS)).astype(float)
        idx = ((up[..., None, :3] - upal[None, None]) ** 2).sum(-1).argmin(-1)
        q = np.zeros(up.shape, dtype=np.uint8)
        q[..., :3] = upal[idx].astype(np.uint8)
        q[..., 3] = np.where(up[..., 3] > 110, 255, 0)
        cfg = vtracer.Config(clustering="color-cluster", hierarchical="stacked", mode="spline",
                             filter_speckle=24, color_precision=8, layer_difference=8,
                             corner_threshold=60, length_threshold=4.0, max_iterations=10,
                             splice_threshold=45, path_precision=2)
        svg = cfg.convert_pixels(q.tobytes(), q.shape[1], q.shape[0])
        art = Art(crop.width, crop.height)
        for d, fill in re.findall(r'<path d="([^"]+)" fill="(#[0-9A-Fa-f]{6})"', svg):
            art.items.append(Fill(nearest(fill.upper(), use), normalize_path(d, 1 / upscale)))
        (BRAND / f"{name}.svg").write_text(art_to_svg(art))
        meta[name] = crop
        print(f"traced {name}: {len(art.items)} paths, {crop.width}x{crop.height}")

    # Duck derivatives used by the failure art, the monochrome icon and the status-bar icon.
    duck = np.array(meta["moz-duck"])
    duck_pal = pal[[PALETTE.index(c) for c in PALETTE]]
    idx = ((duck[..., None, :3].astype(float) - duck_pal[None, None]) ** 2).sum(-1).argmin(-1)
    opaque = duck[..., 3] > 110
    outline = opaque & (idx == PALETTE.index(OUTLINE))
    for name, mask in (("moz-duck-lineart", outline), ("moz-duck-silhouette", opaque)):
        img = Image.fromarray(np.where(mask, 0, 255).astype(np.uint8)).convert("RGB")
        img = img.resize((img.width * upscale, img.height * upscale), Image.LANCZOS)
        cfg = vtracer.Config.bw() if hasattr(vtracer.Config, "bw") else vtracer.Config(clustering="binary")
        cfg.filter_speckle = 6
        cfg.mode = "spline"
        buf = io.BytesIO()
        img.save(buf, format="PNG")
        svg = cfg.convert_bytes(buf.getvalue(), "png")
        art = Art(duck.shape[1], duck.shape[0])
        for d in re.findall(r'<path d="([^"]+)"', svg):
            art.items.append(Fill(OUTLINE, normalize_path(d, 1 / upscale)))
        (BRAND / f"{name}.svg").write_text(art_to_svg(art))
        print(f"traced {name}: {len(art.items)} paths")

    # Eye and face geometry for the failure variant (stored as a tiny sidecar).
    eyes, face = find_eyes_and_face(idx, opaque)
    (BRAND / "moz-duck.features.txt").write_text(
        "# x y radius (crop pixels); generated by build_brand_assets.py trace\n"
        + "".join(f"eye {fmt(x)} {fmt(y)} {fmt(r)}\n" for x, y, r in eyes)
        + "face {} {} {} {}\n".format(*map(fmt, face)))


def find_eyes_and_face(idx, opaque):
    import numpy as np
    h, w = idx.shape
    seen = np.zeros_like(opaque)
    comps = []
    for want in (PALETTE.index(OUTLINE), PALETTE.index(CREAM)):
        mask = opaque & (idx == want)
        for y in range(h):
            for x in range(w):
                if not mask[y, x] or seen[y, x]:
                    continue
                stack, pts = [(y, x)], []
                seen[y, x] = True
                while stack:
                    cy, cx = stack.pop()
                    pts.append((cy, cx))
                    for ny, nx in ((cy + 1, cx), (cy - 1, cx), (cy, cx + 1), (cy, cx - 1)):
                        if 0 <= ny < h and 0 <= nx < w and mask[ny, nx] and not seen[ny, nx]:
                            seen[ny, nx] = True
                            stack.append((ny, nx))
                arr = np.array(pts)
                comps.append((want, len(pts), arr[:, 1].min(), arr[:, 0].min(), arr[:, 1].max(), arr[:, 0].max()))
    face = max((c for c in comps if c[0] == PALETTE.index(CREAM)), key=lambda c: c[1])
    _, _, fx0, fy0, fx1, fy1 = face
    eyes = []
    for want, n, x0, y0, x1, y1 in comps:
        if want != PALETTE.index(OUTLINE) or not (15 <= n <= 250):
            continue
        if x1 - x0 > 18 or y1 - y0 > 18:
            continue
        if fx0 <= x0 and x1 <= fx1 and fy0 <= y0 and y1 <= fy1:
            eyes.append(((x0 + x1 + 1) / 2, (y0 + y1 + 1) / 2, max(x1 - x0, y1 - y0) / 2 + 1))
    return eyes, (fx0, fy0, fx1 + 1, fy1 + 1)


# --------------------------------------------------------------------------- derived art
def failed_duck() -> Art:
    duck = load_master("moz-duck")
    feats = (BRAND / "moz-duck.features.txt").read_text().splitlines()
    eyes = [tuple(map(float, l.split()[1:])) for l in feats if l.startswith("eye ")]
    face = [tuple(map(float, l.split()[1:])) for l in feats if l.startswith("face ")][0]
    body = [Fill(FAILED_COLORS.get(f.color, f.color), f.d) for f in duck.items]
    patch = FAILED_COLORS[CREAM]
    for x, y, r in eyes:
        body.append(Fill(patch, circle(x, y, r + 1.2)))
        k = r * 1.05
        body.append(Stroke(OUTLINE, 2.4, f"M{fmt(x - k)} {fmt(y - k)}L{fmt(x + k)} {fmt(y + k)}"
                                          f"M{fmt(x + k)} {fmt(y - k)}L{fmt(x - k)} {fmt(y + k)}"))
    # Sweat drop beside the face.
    fx0, fy0, fx1, fy1 = face
    sx, sy = fx1 + 9, fy0 + 4
    drop = (f"M{fmt(sx)} {fmt(sy)}C{fmt(sx + 5)} {fmt(sy + 8)} {fmt(sx + 8)} {fmt(sy + 12)} {fmt(sx + 8)} {fmt(sy + 16)}"
            f"C{fmt(sx + 8)} {fmt(sy + 21)} {fmt(sx - 8)} {fmt(sy + 21)} {fmt(sx - 8)} {fmt(sy + 16)}"
            f"C{fmt(sx - 8)} {fmt(sy + 12)} {fmt(sx - 5)} {fmt(sy + 8)} {fmt(sx)} {fmt(sy)}Z")
    body.append(Fill(SWEAT, drop))
    body.append(Stroke(OUTLINE, 2.6, drop))
    margin = 30
    group = Group(body, rotate=(-10, duck.width / 2, duck.height - 14), translate=(margin, margin / 2))
    return Art(duck.width + margin * 2, duck.height + margin, [group])


def circle(cx, cy, r) -> str:
    k = 0.5523 * r
    return (f"M{fmt(cx - r)} {fmt(cy)}C{fmt(cx - r)} {fmt(cy - k)} {fmt(cx - k)} {fmt(cy - r)} {fmt(cx)} {fmt(cy - r)}"
            f"C{fmt(cx + k)} {fmt(cy - r)} {fmt(cx + r)} {fmt(cy - k)} {fmt(cx + r)} {fmt(cy)}"
            f"C{fmt(cx + r)} {fmt(cy + k)} {fmt(cx + k)} {fmt(cy + r)} {fmt(cx)} {fmt(cy + r)}"
            f"C{fmt(cx - k)} {fmt(cy + r)} {fmt(cx - r)} {fmt(cy + k)} {fmt(cx - r)} {fmt(cy)}Z")


def placed(art: Art, canvas: float, content_height: float, color: str | None = None) -> Art:
    """Center ``art`` on a square canvas with the given content height."""
    s = content_height / art.height
    items = art.items if color is None else [Fill(color, i.d) for i in art.items]
    tx = (canvas - art.width * s) / 2
    ty = (canvas - art.height * s) / 2
    return Art(canvas, canvas, [Group(items, scale=s, translate=(tx, ty))])


# --------------------------------------------------------------------------- exporters
def to_xaml(key: str, art: Art) -> str:
    out = [f'    <DrawingImage x:Key="{key}">', "        <DrawingGroup>"]
    # A transparent frame keeps the image bounds equal to the art's canvas.
    out.append(f'            <GeometryDrawing Brush="Transparent" Geometry="M0,0H{fmt(art.width)}V{fmt(art.height)}H0Z"/>')

    def emit(items, indent):
        pad = " " * indent
        for it in items:
            if isinstance(it, Fill):
                out.append(f'{pad}<GeometryDrawing Brush="{it.color}" Geometry="F1 {it.d}"/>')
            elif isinstance(it, Stroke):
                out.append(f'{pad}<GeometryDrawing Geometry="{it.d}">')
                out.append(f'{pad}    <GeometryDrawing.Pen><Pen Brush="{it.color}" Thickness="{fmt(it.width)}" LineCap="Round" LineJoin="Round"/></GeometryDrawing.Pen>')
                out.append(f"{pad}</GeometryDrawing>")
            else:
                out.append(f"{pad}<DrawingGroup>")
                tf = []
                if it.rotate:
                    tf.append(f'<RotateTransform Angle="{fmt(it.rotate[0])}" CenterX="{fmt(it.rotate[1])}" CenterY="{fmt(it.rotate[2])}"/>')
                if it.scale != 1.0:
                    tf.append(f'<ScaleTransform ScaleX="{fmt(it.scale)}" ScaleY="{fmt(it.scale)}"/>')
                if it.translate != (0.0, 0.0):
                    tf.append(f'<TranslateTransform X="{fmt(it.translate[0])}" Y="{fmt(it.translate[1])}"/>')
                if tf:
                    out.append(f"{pad}    <DrawingGroup.Transform><TransformGroup>")
                    out.extend(f"{pad}        {t}" for t in tf)
                    out.append(f"{pad}    </TransformGroup></DrawingGroup.Transform>")
                emit(it.items, indent + 4)
                out.append(f"{pad}</DrawingGroup>")

    emit(art.items, 12)
    out += ["        </DrawingGroup>", "    </DrawingImage>"]
    return "\n".join(out)


# aapt2 cannot encode resource strings longer than 32767 UTF-8 bytes (APT2238 STRING_TOO_LARGE).
ANDROID_MAX_PATH = 30000


def _subpaths(d: str):
    """Split path data into self-contained subpaths (absolute start point) with control-point bboxes."""
    tokens = re.findall(r"[MmCcZz]|-?(?:\d+\.?\d*|\.\d+)(?:[eE][-+]?\d+)?", d)
    subs, cur, i = [], None, 0
    x = y = sx = sy = 0.0
    cmd = None
    while i < len(tokens):
        t = tokens[i]
        if t.isalpha():
            cmd = t
            i += 1
            if cmd in "Zz":
                cur["d"].append("z")
                cur["closed"] = True
                x, y = sx, sy
                continue
        nums = lambda n: [float(v) for v in tokens[i:i + n]]
        if cmd in "Mm":
            px, py = nums(2)
            if cmd == "m":
                px, py = x + px, y + py
            x, y = sx, sy = px, py
            cur = {"d": [f"M{fmt(x)} {fmt(y)}"], "pts": [(x, y)], "start": (x, y), "segs": [], "closed": False}
            subs.append(cur)
            i += 2
            cmd = "l" if cmd == "m" else "L"  # implicit lineto after moveto
        elif cmd in "Cc":
            v = nums(6)
            cur["d"].append(("c" if cmd == "c" else "C") + " ".join(tokens[i:i + 6]))
            pts = [(v[k], v[k + 1]) for k in (0, 2, 4)]
            if cmd == "c":
                pts = [(x + px, y + py) for px, py in pts]
            cur["pts"] += pts
            cur["segs"].append(pts)
            x, y = pts[-1]
            i += 6
        else:
            raise ValueError(f"unsupported path command {cmd!r} in Android path split")
    out = []
    for sp in subs:
        xs = [p[0] for p in sp["pts"]]
        ys = [p[1] for p in sp["pts"]]
        out.append(("".join(sp["d"]), (min(xs), min(ys), max(xs), max(ys)), sp))
    return out


def _compact_subpath(sp, decimals: int) -> str:
    """Re-encode one subpath with fewer decimals and implicit command repeats. Relative offsets are taken
    between already-rounded absolute points, so rounding error never accumulates along the outline."""
    q = 10 ** decimals

    def r(v):
        return round(v * q)

    def num(v):  # v is an integer count of 1/q units
        t = f"{v / q:.{decimals}f}".rstrip("0").rstrip(".") if decimals else str(v)
        if t.startswith("0."):
            t = t[1:]
        elif t.startswith("-0."):
            t = "-" + t[2:]
        return "0" if t in ("", "-0") else t

    def join(vals):
        out = ""
        for v in vals:
            t = num(v)
            if out and not t.startswith("-") and not (t.startswith(".") and "." in out.split(" ")[-1]):
                out += " "
            out += t
        return out

    px, py = r(sp["start"][0]), r(sp["start"][1])
    parts = ["M" + join([px, py]), "c"]
    first = True
    for seg in sp["segs"]:
        vals = []
        for (ax, ay) in seg:
            vals += [r(ax) - px, r(ay) - py]
        px, py = r(seg[2][0]), r(seg[2][1])
        text = join(vals)
        if not first and not text.startswith("-"):
            parts.append(" ")
        parts.append(text)
        first = False
    if sp["closed"]:
        parts.append("z")
    return "".join(parts)


def split_android_path(d: str):
    """Chunk long path data; each outline keeps its directly nested holes so nonzero filling is unchanged."""
    if len(d) <= ANDROID_MAX_PATH:
        return [d]
    subs = _subpaths(d)
    inside = lambda a, b: a != b and b[0] <= a[0] and b[1] <= a[1] and a[2] <= b[2] and a[3] <= b[3]
    area = lambda b: (b[2] - b[0]) * (b[3] - b[1])
    clusters = {}
    for idx, (_, box, _sp) in enumerate(subs):
        containers = [j for j, (_, other, _o) in enumerate(subs) if inside(box, other)]
        if len(containers) % 2 == 1:  # a hole: attach to its smallest container
            owner = min(containers, key=lambda j: area(subs[j][1]))
        else:
            owner = idx
        clusters.setdefault(owner, []).append(idx)
    chunks, current = [], ""
    for owner in sorted(clusters):
        members = sorted(clusters[owner])
        text = "".join(subs[k][0] for k in members)
        # One outline with all its holes (typical for line art) cannot be split without breaking the fill,
        # so drop coordinate precision until it fits. Callers pass art whose units are well below 1 px.
        for decimals in (2, 1, 0):
            if len(text) <= ANDROID_MAX_PATH:
                break
            text = "".join(_compact_subpath(subs[k][2], decimals) for k in members)
        if len(text) > ANDROID_MAX_PATH:
            raise ValueError("a single outline exceeds the Android path limit; simplify the source art")
        if current and len(current) + len(text) > ANDROID_MAX_PATH:
            chunks.append(current)
            current = ""
        current += text
    if current:
        chunks.append(current)
    return chunks


def to_android_vector(art: Art, size_dp: int) -> str:
    out = ['<?xml version="1.0" encoding="utf-8"?>',
           '<!-- Generated by tools/brand/build_brand_assets.py; edit assets/brand/*.svg instead. -->',
           '<vector xmlns:android="http://schemas.android.com/apk/res/android"',
           f'    android:width="{size_dp}dp" android:height="{size_dp}dp"',
           f'    android:viewportWidth="{fmt(art.width)}" android:viewportHeight="{fmt(art.height)}">']

    def emit(items, indent):
        pad = " " * indent
        for it in items:
            if isinstance(it, Fill):
                for d in split_android_path(it.d):
                    out.append(f'{pad}<path android:fillColor="{it.color}" android:pathData="{d}"/>')
            elif isinstance(it, Stroke):
                for d in split_android_path(it.d):
                    out.append(f'{pad}<path android:strokeColor="{it.color}" android:strokeWidth="{fmt(it.width)}" '
                               f'android:strokeLineCap="round" android:strokeLineJoin="round" android:pathData="{d}"/>')
            else:
                attrs = []
                if it.translate != (0.0, 0.0):
                    attrs.append(f'android:translateX="{fmt(it.translate[0])}" android:translateY="{fmt(it.translate[1])}"')
                if it.scale != 1.0:
                    attrs.append(f'android:scaleX="{it.scale:.5f}" android:scaleY="{it.scale:.5f}"')
                if it.rotate:
                    attrs.append(f'android:rotation="{fmt(it.rotate[0])}" android:pivotX="{fmt(it.rotate[1])}" android:pivotY="{fmt(it.rotate[2])}"')
                out.append(f"{pad}<group {' '.join(attrs)}>")
                emit(it.items, indent + 4)
                out.append(f"{pad}</group>")

    emit(art.items, 4)
    out.append("</vector>")
    return "\n".join(out) + "\n"


def render_png(svg: str, size: int):
    import resvg_py
    from PIL import Image
    data = bytes(resvg_py.svg_to_bytes(svg_string=svg, width=size, height=size))
    return Image.open(io.BytesIO(data)).convert("RGBA")


def write(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text)
    print("wrote", path.relative_to(ROOT))


def export() -> None:
    duck = load_master("moz-duck")
    lineart = load_master("moz-duck-lineart")
    silhouette = load_master("moz-duck-silhouette")
    failed = failed_duck()
    write(BRAND / "moz-duck-failed.svg", art_to_svg(failed))

    # Square icon compositions.
    icon_square = placed(duck, 512, 480)
    write(BRAND / "moz-icon-transparent.svg", art_to_svg(icon_square))
    rounded = Art(512, 512, [Fill(ICON_BACKGROUND, rounded_rect(0, 0, 512, 512, 112))] + placed(duck, 512, 420).items)
    write(BRAND / "moz-icon-rounded.svg", art_to_svg(rounded))

    # ---------------- Avalonia
    xaml = ['<!-- Generated by tools/brand/build_brand_assets.py from assets/brand/*.svg. Do not edit by hand. -->',
            '<ResourceDictionary xmlns="https://github.com/avaloniaui"',
            '                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">',
            to_xaml("MozDuckImage", duck),
            to_xaml("MozDuckFailedImage", failed),
            to_xaml("MozBananaIdleImage", load_master("banana-half-peeled")),
            to_xaml("MozBananaConnectedImage", load_master("banana-lounging")),
            "</ResourceDictionary>"]
    write(ROOT / "Moz_Avalonia" / "Styles" / "MozArt.axaml", "\n".join(xaml) + "\n")

    svg_square = art_to_svg(icon_square)
    sizes = [256, 128, 64, 48, 32, 24, 16]
    images = [render_png(svg_square, s) for s in sizes]
    ico = ROOT / "Moz_Avalonia" / "Assets" / "moz-icon.ico"
    images[0].save(ico, format="ICO", sizes=[(s, s) for s in sizes], append_images=images[1:])
    print("wrote", ico.relative_to(ROOT))
    tray = placed(duck, 64, 62)
    render_png(art_to_svg(tray), 64).save(ROOT / "Moz_Avalonia" / "Assets" / "tray-icon.png")
    render_png(svg_square, 256).save(ROOT / "Moz_Avalonia" / "Assets" / "moz-icon-256.png")
    render_png(art_to_svg(rounded), 512).save(BRAND / "moz-icon-512.png")   # store listing
    print("wrote tray-icon.png, moz-icon-256.png, assets/brand/moz-icon-512.png")

    # ---------------- Android (adaptive icon: 108dp canvas, keep the art in the 66dp safe zone)
    res = ROOT / "Moz_Avalonia.Android" / "Resources"
    write(res / "drawable" / "ic_launcher_foreground.xml", to_android_vector(placed(duck, 108, 62), 108))
    write(res / "drawable" / "ic_launcher_monochrome.xml",
          to_android_vector(placed(lineart, 108, 62, "#FFFFFFFF"), 108))
    write(res / "drawable" / "ic_stat_moz.xml", to_android_vector(placed(silhouette, 24, 22, "#FFFFFFFF"), 24))
    write(res / "drawable" / "splash_duck.xml", to_android_vector(placed(duck, 288, 168), 288))
    adaptive = ('<?xml version="1.0" encoding="utf-8"?>\n'
                '<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android">\n'
                '    <background android:drawable="@color/ic_launcher_background"/>\n'
                '    <foreground android:drawable="@drawable/ic_launcher_foreground"/>\n'
                '    <monochrome android:drawable="@drawable/ic_launcher_monochrome"/>\n'
                '</adaptive-icon>\n')
    write(res / "mipmap-anydpi-v26" / "ic_launcher.xml", adaptive)
    write(res / "mipmap-anydpi-v26" / "ic_launcher_round.xml", adaptive)
    render_png(art_to_svg(rounded), 192).save(res / "drawable" / "icon.png")
    print("wrote Moz_Avalonia.Android/Resources/drawable/icon.png")

    # ---------------- MAUI projects (appicon = background, appiconfg = foreground, splash = art)
    bg = Art(456, 456, [Fill(ICON_BACKGROUND, "M0 0H456V456H0Z")])
    fg = placed(duck, 456, 262)
    splash = placed(duck, 456, 420)
    for proj in ("MozVpnMAUI", "MozVPNMaui2", "WinTestApp"):
        base = ROOT / proj / "Resources"
        if not base.exists():
            continue
        write(base / "AppIcon" / "appicon.svg", art_to_svg(bg))
        write(base / "AppIcon" / "appiconfg.svg", art_to_svg(fg))
        if (base / "Splash").exists():
            write(base / "Splash" / "splash.svg", art_to_svg(splash))


def rounded_rect(x, y, w, h, r) -> str:
    k = 0.5523 * r
    return (f"M{fmt(x + r)} {fmt(y)}H{fmt(x + w - r)}C{fmt(x + w - r + k)} {fmt(y)} {fmt(x + w)} {fmt(y + r - k)} {fmt(x + w)} {fmt(y + r)}"
            f"V{fmt(y + h - r)}C{fmt(x + w)} {fmt(y + h - r + k)} {fmt(x + w - r + k)} {fmt(y + h)} {fmt(x + w - r)} {fmt(y + h)}"
            f"H{fmt(x + r)}C{fmt(x + r - k)} {fmt(y + h)} {fmt(x)} {fmt(y + h - r + k)} {fmt(x)} {fmt(y + h - r)}"
            f"V{fmt(y + r)}C{fmt(x)} {fmt(y + r - k)} {fmt(x + r - k)} {fmt(y)} {fmt(x + r)} {fmt(y)}Z")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("stage", choices=["trace", "export", "all"])
    args = parser.parse_args()
    if args.stage in ("trace", "all"):
        trace()
    if args.stage in ("export", "all"):
        export()


if __name__ == "__main__":
    main()
