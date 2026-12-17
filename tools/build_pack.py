"""
Builds a theme pack (art/PACK-FORMAT.md) around real artwork: the pictures After Effects shows are made from
the official illustrations listed in a recipe, and the theme's colors are read from them.

    python tools/build_pack.py art/sources/<id>/recipe.json

The recipe (JSON) names the source pictures and how to frame each one:

    {
      "id": "infinite-void",                      # the pack folder: art/presets/<id>
      "name": "Jujutsu Kaisen · Infinite Void",
      "sounds_from": "art/retired/infinite-void", # optional: a folder whose sounds/*.wav are reused
      "builtin_sounds": {...},                    # or: builtin:<id> per slot (see RenderSounds.BuiltIns)
      "labels": ["Limitless", ...16 names],
      "wall":     {"src": "key-visual.jpg", "focus": [0.5, 0.4]},
      "viewer":   {"src": "key-visual.jpg", "focus": [0.5, 0.4], "zoom": 1.0},
      "timeline": {"src": "key-visual.jpg", "band": [0.70, 1.0]},
      "splash":   {"src": "key-visual.jpg", "focus": [0.6, 0.4], "shade_left": true},
      "cover":    {"src": "key-visual.jpg", "focus": [0.5, 0.4]},
      "hero":     {"src": "character.png", "x": 0.885, "y": 0.55, "scale": 0.42},   # optional, needs transparency
      "palette":  {"accent": "#A259FF"}           # optional overrides of the colors read from the art
    }

"focus" is the point of the picture (0..1 across, 0..1 down) kept in view when it's cropped to a shape.
Every source path is relative to the recipe's folder. The art is cropped and scaled, never redrawn.
"""
import colorsys
import json
import math
import os
import shutil
import sys

import numpy as np
from PIL import Image, ImageFilter

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SIZES = {"wall": (2560, 1440), "viewer": (2560, 1440), "timeline": (2560, 700), "splash": (2298, 1548), "cover": (960, 540)}
SLOTS = ["snapshot", "roto-fg", "roto-bg", "refine-fg", "refine-bg"]


def load(path):
    image = Image.open(path)
    image.load()
    return image


def flat(image):
    """The picture without transparency: see-through parts become black (the dark behind After Effects' panels)."""
    if image.mode in ("RGBA", "LA", "P"):
        rgba = image.convert("RGBA")
        back = Image.new("RGBA", rgba.size, (0, 0, 0, 255))
        return Image.alpha_composite(back, rgba).convert("RGB")
    return image.convert("RGB")


def cover_crop(image, size, focus=(0.5, 0.5), zoom=1.0):
    """Scales the picture to fill the size (cropping what's over), keeping the focus point in view."""
    w, h = size
    scale = max(w / image.width, h / image.height) * zoom
    sw, sh = max(w, round(image.width * scale)), max(h, round(image.height * scale))
    scaled = image.resize((sw, sh), Image.LANCZOS)
    fx, fy = focus
    left = min(max(0, round(fx * sw - w / 2)), sw - w)
    top = min(max(0, round(fy * sh - h / 2)), sh - h)
    return scaled.crop((left, top, left + w, top + h))


def save_jpg(image, path, quality=90):
    image.convert("RGB").save(path, "JPEG", quality=quality, optimize=True, progressive=True)


# ------------------------------------------------------------------ colors read from the art

def hexc(rgb):
    return "#%02X%02X%02X" % tuple(int(round(max(0, min(255, c)))) for c in rgb)


def from_hls(h, l, s):
    r, g, b = colorsys.hls_to_rgb(h % 1.0, max(0, min(1, l)), max(0, min(1, s)))
    return (r * 255, g * 255, b * 255)


def to_hls(rgb):
    return colorsys.rgb_to_hls(*(c / 255 for c in rgb))


def luminance(rgb):
    def lin(c):
        c = c / 255
        return c / 12.92 if c <= 0.03928 else ((c + 0.055) / 1.055) ** 2.4
    r, g, b = rgb
    return 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b)


def contrast(a, b):
    la, lb = sorted((luminance(a), luminance(b)), reverse=True)
    return (la + 0.05) / (lb + 0.05)


def art_colors(images, k=12):
    """The art's main colors, most common first: k-means over the pictures, small and fast."""
    pixels = []
    for image in images:
        small = image.convert("RGB").copy()
        small.thumbnail((200, 200))
        pixels.append(np.asarray(small, dtype=np.float32).reshape(-1, 3))
    data = np.concatenate(pixels)
    rng = np.random.default_rng(7)
    centers = data[rng.choice(len(data), k, replace=False)]
    for _ in range(25):
        labels = np.argmin(((data[:, None, :] - centers[None, :, :]) ** 2).sum(-1), axis=1)
        for i in range(k):
            members = data[labels == i]
            if len(members):
                centers[i] = members.mean(0)
    counts = np.bincount(labels, minlength=k)
    order = np.argsort(-counts)
    return [(tuple(centers[i]), counts[i] / len(data)) for i in order]


def readable(rgb, background, target=4.5, lightness=None):
    """The color's hue, lightened (or darkened) until it reads on the background."""
    h, l, s = to_hls(rgb)
    l = lightness if lightness is not None else max(l, 0.55)
    for _ in range(40):
        c = from_hls(h, l, s)
        if contrast(c, background) >= target:
            return c
        l += 0.02
    return from_hls(h, 0.9, s)


def palette_from_art(images, overrides):
    colors = art_colors(images)
    # Panels take the hue of the art's most common deep color; After Effects stays a dark interface.
    darks = [c for c, share in colors if to_hls(c)[1] < 0.45 and to_hls(c)[2] > 0.08] or [colors[0][0]]
    base_h, _, base_s = to_hls(darks[0])
    tint = min(0.45, max(0.18, base_s * 0.8))
    background = from_hls(base_h, 0.075, tint)
    panel = from_hls(base_h, 0.105, tint)
    surface = from_hls(base_h, 0.165, tint * 0.9)
    field = from_hls(base_h, 0.09, tint)
    text = from_hls(base_h, 0.95, 0.25)
    text_dim = from_hls(base_h, 0.74, 0.18)

    # The accent: the most vivid color the art uses a fair amount of; a second, different hue for keyframes.
    vivid = sorted(((c, share) for c, share in colors if to_hls(c)[2] > 0.3 and 0.2 < to_hls(c)[1] < 0.85),
                   key=lambda cs: -(to_hls(cs[0])[2] * math.sqrt(cs[1])))
    accent_src = vivid[0][0] if vivid else from_hls(base_h + 0.5, 0.6, 0.6)
    accent = readable(accent_src, panel)

    def hue_gap(a, b):
        d = abs(to_hls(a)[0] - to_hls(b)[0])
        return min(d, 1 - d)
    second_src = next((c for c, _ in vivid[1:] if hue_gap(c, accent_src) > 0.12), from_hls(to_hls(accent_src)[0] + 0.33, 0.6, 0.7))
    second = readable(second_src, surface, lightness=0.68)

    p = {
        "background": hexc(background), "panel": hexc(panel), "surface": hexc(surface),
        "textDim": hexc(text_dim), "text": hexc(text), "accent": hexc(accent),
        "_field": hexc(field), "_second": hexc(second),
    }
    p.update(overrides or {})
    return p, colors


def oklab(rgb):
    def lin(c):
        c = c / 255
        return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4
    r, g, b = (lin(c) for c in rgb)
    l = (0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b) ** (1 / 3)
    m = (0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b) ** (1 / 3)
    s = (0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b) ** (1 / 3)
    return (0.2104542553 * l + 0.7936177850 * m - 0.0040720468 * s,
            1.9779984951 * l - 2.4285922050 * m + 0.4505937099 * s,
            0.0259040371 * l + 0.7827717662 * m - 0.8086757660 * s)


def delta_e(a, b):
    return math.dist(oklab(a), oklab(b))


def label_colors(colors, panel, count=16):
    """
    Sixteen label colors from the art: its own hues first, then the rest of the wheel. Every color reads on the
    panels, and each differs clearly from the ones before it (the app's own check wants 0.06 in OKLab; this asks 0.09).
    """
    candidates = []
    for c, _ in colors:
        h, l, s = to_hls(c)
        if s >= 0.15:
            candidates.append(from_hls(h, min(0.7, max(0.5, l)), max(0.5, s)))
    base = to_hls(candidates[0])[0] if candidates else 0.6
    for i in range(120):
        candidates.append(from_hls(base + i * 0.618034, (0.64, 0.5, 0.74, 0.56)[i % 4], (0.65, 0.75, 0.55, 0.7)[i % 3]))
    picks = []
    for limit in (0.09, 0.07, 0.05, 0.0):
        for c in candidates:
            c = readable(c, panel, target=3.0, lightness=to_hls(c)[1])
            if len(picks) < count and all(delta_e(c, p) >= limit for p in picks):
                picks.append(c)
        if len(picks) >= count:
            break
    return [hexc(c) for c in picks[:count]]


def mix(a, b, t):
    a = tuple(int(a[i:i + 2], 16) for i in (1, 3, 5))
    b = tuple(int(b[i:i + 2], 16) for i in (1, 3, 5))
    return hexc(tuple(a[i] + (b[i] - a[i]) * t for i in range(3)))


def theme_json(recipe, palette, labels, layers, splash_shade, sounds):
    p = palette
    elements = {
        "app-bg": p["background"], "panel": p["panel"], "field": p["_field"],
        "divider": mix(p["surface"], p["accent"], 0.18), "scroll-thumb": mix(p["surface"], p["accent"], 0.45),
        "text": p["text"], "tab-text": mix(p["text"], p["accent"], 0.18), "switch-icons": mix(p["textDim"], p["accent"], 0.2),
        "keyframes": p["_second"], "layer-rows": mix(p["panel"], p["surface"], 0.55), "track-rows": p["surface"],
        "property-rows": mix(p["panel"], p["surface"], 0.3), "grid-lines": mix(p["panel"], p["surface"], 0.45),
        "work-area": mix(p["surface"], p["accent"], 0.35), "navigator": mix(p["surface"], p["accent"], 0.18),
        "playhead": p["accent"], "values": mix(p["accent"], "#FFFFFF", 0.25), "selection": mix(p["surface"], p["accent"], 0.4),
    }
    expression = {
        "background": p["panel"], "text": p["text"], "comment": mix(p["textDim"], p["panel"], 0.25),
        "keyword": p["accent"], "string": p["_second"], "number": mix(p["accent"], "#FFFFFF", 0.35),
        "identifier": mix(p["text"], p["_second"], 0.35), "operator": mix(p["textDim"], p["accent"], 0.3),
        "braceLight": mix(p["_second"], "#FFFFFF", 0.4), "braceBad": "#F05653",
        "lineNumbers": mix(p["textDim"], p["panel"], 0.2), "indentGuide": p["surface"], "selection": mix(p["surface"], p["accent"], 0.3),
    }
    return {
        "name": recipe["name"],
        "author": recipe.get("author", "AE Theme Studio"),
        "labels": [{"name": n, "color": c} for n, c in zip(recipe["labels"], labels)],
        "expression": expression,
        "interface": {
            "color": p["accent"], "strength": 1,
            "palette": {k: v for k, v in p.items() if not k.startswith("_")},
            "elements": elements, "vibrance": 0, "textColor": 0.5,
        },
        "viewer": {"grid": mix(p["textDim"], p["panel"], 0.4), "guide": p["accent"], "background": -1},
        "backgrounds": {"layers": layers, "viewerOpacity": 0.6, "panelOpacity": 0.25},
        "splash": {"image": "splash.png", "shadeLeft": splash_shade},
        "sounds": sounds,
        "formatVersion": 4,
    }


def layer(path, target, **extra):
    base = {"path": path, "target": target, "x": 0.5, "y": 0.5, "scale": 1, "rotation": 0, "opacity": 1,
            "blur": 0, "dim": 0, "hidden": False, "locked": False}
    base.update(extra)
    return base


def build(recipe_path):
    recipe = json.load(open(recipe_path, encoding="utf-8-sig"))
    src_dir = os.path.dirname(os.path.abspath(recipe_path))
    out = os.path.join(ROOT, "art", "presets", recipe["id"])
    if os.path.isdir(out):
        shutil.rmtree(out)
    os.makedirs(out)

    def source(part):
        spec = recipe.get(part) or recipe["wall"]
        return flat(load(os.path.join(src_dir, spec["src"]))), spec

    used = []
    # Behind every panel: the art, softened at runtime by the layer's blur and dim so text stays readable.
    image, spec = source("wall")
    used.append(image)
    save_jpg(cover_crop(image, SIZES["wall"], spec.get("focus", (0.5, 0.5)), spec.get("zoom", 1)), os.path.join(out, "wall.jpg"), 88)

    image, spec = source("viewer")
    used.append(image)
    save_jpg(cover_crop(image, SIZES["viewer"], spec.get("focus", (0.5, 0.5)), spec.get("zoom", 1)), os.path.join(out, "viewer.jpg"), 90)

    # The Timeline's strip: a band of the art, blurred and darkened so bars and keyframes read over it, with its
    # middle (where the time ruler sits) flattened to one tone.
    image, spec = source("timeline")
    band = spec.get("band", (0.65, 1.0))
    strip = image.crop((0, round(image.height * band[0]), image.width, round(image.height * band[1])))
    strip = cover_crop(strip, SIZES["timeline"], spec.get("focus", (0.5, 0.5)))
    strip = strip.filter(ImageFilter.GaussianBlur(spec.get("blur", 6)))
    arr = np.asarray(strip, dtype=np.float32) * spec.get("brightness", 0.42)
    h = arr.shape[0]
    mid0, mid1 = int(h * 0.42), int(h * 0.58)
    tone = arr[mid0:mid1].mean(axis=(0, 1))
    ramp = np.ones(h, dtype=np.float32)
    feather = int(h * 0.08)
    for y in range(h):
        if mid0 <= y < mid1:
            ramp[y] = 0
        elif mid0 - feather <= y < mid0:
            ramp[y] = (mid0 - y) / feather
        elif mid1 <= y < mid1 + feather:
            ramp[y] = (y - mid1) / feather
    arr = arr * ramp[:, None, None] + tone[None, None, :] * (1 - ramp[:, None, None])
    save_jpg(Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8)), os.path.join(out, "timeline.jpg"), 88)

    image, spec = source("splash")
    used.append(image)
    splash = cover_crop(image, SIZES["splash"], spec.get("focus", (0.5, 0.5)), spec.get("zoom", 1))
    splash.convert("RGB").quantize(colors=256, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.FLOYDSTEINBERG).save(os.path.join(out, "splash.png"), optimize=True)
    if os.path.getsize(os.path.join(out, "splash.png")) > 2_500_000:
        splash.convert("RGB").quantize(colors=128).save(os.path.join(out, "splash.png"), optimize=True)

    image, spec = source("cover")
    save_jpg(cover_crop(image, SIZES["cover"], spec.get("focus", (0.5, 0.5)), spec.get("zoom", 1)), os.path.join(out, "cover.jpg"), 90)

    wall = recipe.get("wall", {})
    viewer = recipe.get("viewer", {})
    layers = [
        layer("wall.jpg", "window", opacity=wall.get("opacity", 0.45), blur=wall.get("layer_blur", 14), dim=wall.get("dim", 0.4)),
        layer("viewer.jpg", "viewer", opacity=viewer.get("opacity", 0.85), dim=viewer.get("dim", 0.1)),
    ]
    hero = recipe.get("hero")
    if hero:
        cut = load(os.path.join(src_dir, hero["src"])).convert("RGBA")
        bbox = cut.getchannel("A").point(lambda a: 255 if a > 8 else 0).getbbox()
        if bbox:
            cut = cut.crop(bbox)
        cut.thumbnail((1400, 1600), Image.LANCZOS)
        cut.save(os.path.join(out, "hero.png"), optimize=True)
        layers.append(layer("hero.png", "viewer", x=hero.get("x", 0.885), y=hero.get("y", 0.55), scale=hero.get("scale", 0.42)))
    layers.append(layer("timeline.jpg", "panel", panel="Timeline", role="panel-background", opacity=0.95))

    palette, colors = palette_from_art(used, recipe.get("palette"))
    labels = label_colors(colors, tuple(int(palette["panel"][i:i + 2], 16) for i in (1, 3, 5)))

    sounds_dir = recipe.get("sounds_from")
    if sounds_dir:
        shutil.copytree(os.path.join(ROOT, sounds_dir, "sounds"), os.path.join(out, "sounds"))
        sounds = {"renderDone": "sounds/done.wav", "renderFailed": "sounds/failed.wav",
                  "other": {slot: f"sounds/{slot}.wav" for slot in SLOTS}}
    else:
        b = recipe["builtin_sounds"]
        sounds = {"renderDone": "builtin:" + b["done"], "renderFailed": "builtin:" + b["failed"],
                  "other": {slot: "builtin:" + b[slot] for slot in SLOTS}}

    theme = theme_json(recipe, palette, labels, layers, recipe.get("splash", {}).get("shade_left", True), sounds)
    json.dump(theme, open(os.path.join(out, "theme.json"), "w", encoding="utf-8"), indent=2, ensure_ascii=False)

    # Where the art came from, kept beside it.
    if os.path.exists(os.path.join(src_dir, "SOURCES.md")):
        shutil.copy(os.path.join(src_dir, "SOURCES.md"), os.path.join(out, "SOURCES.md"))

    p = palette
    rgb = lambda x: tuple(int(x[i:i + 2], 16) for i in (1, 3, 5))
    print(f"{recipe['id']}: accent {p['accent']}, panel {p['panel']}; text {contrast(rgb(p['text']), rgb(p['panel'])):.1f}:1, "
          f"dim {contrast(rgb(p['textDim']), rgb(p['panel'])):.1f}:1, accent {contrast(rgb(p['accent']), rgb(p['panel'])):.1f}:1; "
          f"{sum(os.path.getsize(os.path.join(dp, f)) for dp, _, fs in os.walk(out) for f in fs) / 1e6:.1f} MB")


if __name__ == "__main__":
    for path in sys.argv[1:]:
        build(path)
