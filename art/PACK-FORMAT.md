# Theme packs

A theme pack is one folder (or the same folder zipped as `.aethemepack`) that holds everything a theme needs.
The built-in themes are packs in `art/presets/<id>/`, carried inside the exe; a published theme is the same thing.

```
theme.json      the theme (same shape as an exported .aetheme.json), with file names instead of full paths
cover.jpg       960x540  the card on the main menu: the theme's poster
wall.jpg        2560x1440 behind every panel of After Effects
viewer.jpg      2560x1440 around the comp in the Composition viewer
timeline.jpg    2560x700  the Timeline panel's own strip
hero.png        up to 1400x1600, transparent: one object or figure placed over the viewer art
splash.png      2298x1548 the picture After Effects shows while it starts
sounds/*.wav    up to seven sounds (44.1 kHz, 16-bit PCM)
*.mp4, *.gif    loops: short videos or animated GIFs used as layers (see "Loops" below)
```

`art/presets/snow-miku/` is the model: look at its images before making a pack, and at
`ui-revamp/studio-overview.png` to see how they sit in After Effects.

## How After Effects uses each picture

- **wall.jpg** is drawn at about 50% opacity, slightly blurred and dimmed, behind the text and controls of every
  panel. It has to stay quiet: large soft shapes, low contrast, nothing that fights small text.
- **viewer.jpg** is drawn around the composition. The comp covers the middle (roughly the central 50% of the
  width and 60% of the height), so the scene frames the edges and leaves the middle open.
- **timeline.jpg** sits under layer bars and keyframes. Keep it low in contrast, and keep the middle band of its
  height (about the central 12%) empty: the time ruler shows exactly that slice. Bright or saturated shapes hide
  keyframes; keep motifs within a few steps of the background's tone.
- **hero.png** is placed over the viewer art, usually at the right edge (`"x": 0.885, "y": 0.55, "scale": 0.42`).
- **splash.png**: After Effects prints its version and loading text in white over the left 40%. Keep that side
  dark and plain, or set `"shadeLeft": true`.
- **cover.jpg** is what people pick the theme by. It carries the theme's name, lettered to suit it.

## Any workspace

People arrange After Effects in many ways, so a theme should not depend on where panels sit:
- A `window` picture is cut into whatever panels lie over it, so its composition only reads in the layout it was
  drawn for. Use it for even textures (Snow Miku's night sky), not for scenes placed to match panels.
- For scenes, use one `panel` picture per named panel plus one `each` picture as the fallback for every other panel.
  A panel picture is fitted to the whole panel (all its parts show one picture), cropped to the panel's shape, so
  keep what matters in the middle: the middle fifth of a landscape picture, the middle two-thirds of a portrait one.
- Bake the dimming into panel pictures and draw them at full opacity, so a named panel's picture covers the `each`
  picture under it instead of mixing with it.

## Loops

Any layer can be a loop instead of a still: an animated GIF or a short video (MP4/MOV/WebM/WMV, anything
Windows can decode). After Effects decodes every frame when the theme loads (up to 180 frames and 15 seconds, kept
within about 160 MB per loop) and plays them over and over; `backgrounds.animationFps` (default 12, 0 = still) says how
often the panels showing one repaint. Keep loops short (2 to 8 seconds), small (about 480 to 720 px), and on panels
rather than across the whole window: every panel a loop shows in repaints that often.

A loop that needs transparency (a character floating over the viewer art) is a packed-alpha video named
`*.alpha.mp4`: the color on the left half and its matte (white = solid) on the right half, side by side.
Layer blur and dim don't apply to loops.

## theme.json

Copy the shape of an existing pack's `theme.json`. Paths are file names inside the pack
(`"path": "wall.jpg"`, `"image": "splash.png"`, `"renderDone": "sounds/done.wav"`).

- `interface.palette`: six colors (`background`, `panel`, `surface`, `textDim`, `text`, `accent`).
  Text on panel needs 4.5:1 contrast; After Effects is a dark interface, so panels stay dark.
- `interface.elements`: all eighteen ids, as in the model (`app-bg`, `panel`, `field`, `divider`, `scroll-thumb`,
  `text`, `tab-text`, `switch-icons`, `keyframes`, `layer-rows`, `track-rows`, `property-rows`, `grid-lines`,
  `work-area`, `navigator`, `playhead`, `values`, `selection`). Keyframes and the playhead must stand out from
  the rows.
- `labels`: exactly sixteen, each a name from the theme's world and a color; neighbours should differ clearly.
- `expression`: the thirteen keys of the model.
- `viewer`: `grid`, `guide`, and `background` (-1 leaves After Effects' own).
- `backgrounds.layers`: bottom first. The usual four: wall (window), viewer art, hero, timeline strip
  (`"target": "panel", "panel": "Timeline", "role": "panel-background"`, last so it replaces the wall there).
- `sounds`: `renderDone`, `renderFailed`, and `other` with `snapshot`, `roto-fg`, `roto-bg`, `refine-fg`,
  `refine-bg`. The four brush sounds play on every stroke: keep them under a quarter of a second and soft.
  A value is a file in the pack, or `builtin:<id>` for one of the app's own.

## Art

One built-in theme: Snow Miku · Paper Moon. Every character theme was removed at the user's request. Never ship a scene drawn or generated by script as a theme's
main picture.
