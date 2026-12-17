// "Paper Moon": the Snow Miku preset's art. A paper-cut winter night built from Snow Miku 2023's own details
// (the crescent moon on her broom, the gold snowflake, the pink bow). Run inside After Effects:
//   $.evalFile("X:/ae theme/art/paper-moon.jsx"); pmBuild("wall", "X:/.../wall.png", heroPath)
// Modes: "art" (viewer: scene framing the comp, no character), "wall" (window: scene with Miku),
// "splash" (loading screen: scene, Miku and the wordmark), "hero" (Miku as a paper cut-out, transparent),
// "timeline" (the Timeline panel: the moon's phases over the snowfield, a wide strip).
// saveFrameToPng renders asynchronously: callers poll for the file before removing the comp (pmCleanup).

var PM = {
    ink: [0x16, 0x1A, 0x3D], dusk: [0x2B, 0x2F, 0x6B], peri: [0x7C, 0x86, 0xD9], lilac: [0xB7, 0xA8, 0xEE],
    snow: [0xEE, 0xF1, 0xFF], pink: [0xF0, 0x7F, 0x9A], gold: [0xF3, 0xD0, 0x8A]
};

function pmC(c) { return [c[0] / 255, c[1] / 255, c[2] / 255]; }
function pmMix(a, b, t) { return [a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t, a[2] + (b[2] - a[2]) * t]; }

// Deterministic random so every render of a mode is identical.
function pmRng(seed) {
    var s = seed % 2147483647; if (s <= 0) s += 2147483646;
    return function () { s = (s * 16807) % 2147483647; return (s - 1) / 2147483646; };
}

function pmShapeLayer(comp, name) {
    var l = comp.layers.addShape();
    l.name = name;
    // Shape layers are positioned around the comp's top-left so path coordinates are comp pixels.
    l.property("ADBE Transform Group").property("ADBE Anchor Point").setValue([0, 0]);
    l.property("ADBE Transform Group").property("ADBE Position").setValue([0, 0]);
    return l;
}

// Adds one finished group (path + fill) to a shape layer. Each group is completed before the next is added:
// adding a group invalidates references to its siblings.
function pmPathGroup(layer, verts, inT, outT, color, opacity) {
    var g = layer.property("ADBE Root Vectors Group").addProperty("ADBE Vector Group");
    var c = g.property("ADBE Vectors Group");
    var p = c.addProperty("ADBE Vector Shape - Group");
    var s = new Shape(); s.vertices = verts; s.inTangents = inT; s.outTangents = outT; s.closed = true;
    p.property("ADBE Vector Shape").setValue(s);
    var f = c.addProperty("ADBE Vector Graphic - Fill");
    f.property("ADBE Vector Fill Color").setValue(pmC(color));
    if (opacity != null) f.property("ADBE Vector Fill Opacity").setValue(opacity);
    return g;
}

function pmEllipseGroup(layer, x, y, r, color, opacity) {
    var g = layer.property("ADBE Root Vectors Group").addProperty("ADBE Vector Group");
    var c = g.property("ADBE Vectors Group");
    var e = c.addProperty("ADBE Vector Shape - Ellipse");
    e.property("ADBE Vector Ellipse Size").setValue([r * 2, r * 2]);
    e.property("ADBE Vector Ellipse Position").setValue([x, y]);
    var f = c.addProperty("ADBE Vector Graphic - Fill");
    f.property("ADBE Vector Fill Color").setValue(pmC(color));
    if (opacity != null) f.property("ADBE Vector Fill Opacity").setValue(opacity);
}

// A four-point sparkle (the star on her hair ribbon).
function pmSparkleGroup(layer, x, y, r, color, opacity, rot) {
    var g = layer.property("ADBE Root Vectors Group").addProperty("ADBE Vector Group");
    var c = g.property("ADBE Vectors Group");
    var st = c.addProperty("ADBE Vector Shape - Star");
    st.property("ADBE Vector Star Type").setValue(1);
    st.property("ADBE Vector Star Points").setValue(4);
    st.property("ADBE Vector Star Position").setValue([x, y]);
    st.property("ADBE Vector Star Outer Radius").setValue(r);
    st.property("ADBE Vector Star Inner Radius").setValue(r * 0.22);
    st.property("ADBE Vector Star Rotation").setValue(rot || 0);
    var f = c.addProperty("ADBE Vector Graphic - Fill");
    f.property("ADBE Vector Fill Color").setValue(pmC(color));
    if (opacity != null) f.property("ADBE Vector Fill Opacity").setValue(opacity);
}

function pmEffect(layer, match) { return layer.property("ADBE Effect Parade").addProperty(match); }

// Effects on a shape or footage layer are clipped to its content's bounds; grow them first so shadows and
// blurs can spread.
function pmGrow(layer, px) { pmEffect(layer, "ADBE GROW BOUNDS").property(1).setValue(px); }

// Paper casts a soft shadow upward onto the sheet behind it.
function pmPaperShadow(layer, distance, softness, opacity) {
    var d = pmEffect(layer, "ADBE Drop Shadow");
    d.property("ADBE Drop Shadow-0001").setValue(pmC([8, 9, 30]));
    d.property("ADBE Drop Shadow-0002").setValue(opacity * 2.55);
    d.property("ADBE Drop Shadow-0003").setValue(8); // direction: just off straight up
    d.property("ADBE Drop Shadow-0004").setValue(distance);
    d.property("ADBE Drop Shadow-0005").setValue(softness);
}

// The height of a hill's top edge at x: a few slow sine waves.
function pmHillY(w, h, hill, x) {
    var t = x / w, y = hill.base * h;
    for (var i = 0; i < hill.waves.length; i++) {
        var wv = hill.waves[i];
        y += Math.sin((t * wv[0] + wv[1]) * Math.PI * 2) * wv[2] * h;
    }
    return y;
}

function pmHill(comp, w, h, hill) {
    var l = pmShapeLayer(comp, hill.name);
    var n = 28, pts = [];
    for (var i = 0; i <= n; i++) { var x = -60 + (w + 120) * i / n; pts.push([x, pmHillY(w, h, hill, x)]); }
    var verts = [], inT = [], outT = [];
    for (var j = 0; j < pts.length; j++) {
        var a = pts[Math.max(0, j - 1)], b = pts[Math.min(pts.length - 1, j + 1)];
        var tx = (b[0] - a[0]) / 6, ty = (b[1] - a[1]) / 6;
        verts.push(pts[j]); inT.push([-tx, -ty]); outT.push([tx, ty]);
    }
    verts.push([w + 60, h + 60]); inT.push([0, 0]); outT.push([0, 0]);
    verts.push([-60, h + 60]); inT.push([0, 0]); outT.push([0, 0]);
    pmPathGroup(l, verts, inT, outT, hill.color, 100);
    if (hill.trees) pmTrees(l, w, h, hill);
    pmGrow(l, 120);
    pmPaperShadow(l, hill.shadow[0], hill.shadow[1], hill.shadow[2]);
    return l;
}

// Paper pines standing on a hill: three stacked tiers each.
function pmTrees(layer, w, h, hill) {
    var t = hill.trees, rnd = pmRng(t.seed);
    for (var i = 0; i < t.xs.length; i++) {
        var x = t.xs[i] * w, size = t.size * h * (0.75 + rnd() * 0.5);
        var ground = pmHillY(w, h, hill, x) + size * 0.08;
        var verts = [], tiers = 3;
        // Outline: up the left side tier by tier, down the right side.
        var left = [], right = [];
        for (var k = 0; k < tiers; k++) {
            var top = ground - size * (0.42 + k * 0.29), bottom = ground - size * (k * 0.27);
            var half = size * (0.36 - k * 0.08);
            left.push([x - half, bottom]); left.push([x - half * 0.38, top + size * 0.12]);
            right.unshift([x + half, bottom]); right.unshift([x + half * 0.38, top + size * 0.12]);
        }
        verts = left.concat([[x, ground - size * 1.05]]).concat(right);
        var z = []; for (var q = 0; q < verts.length; q++) z.push([0, 0]);
        pmPathGroup(layer, verts, z, z, t.color, 100);
    }
}

function pmSky(comp, w, h, top, bottom) {
    var sky = comp.layers.addSolid(pmC(top), "Sky", w, h, 1);
    var ramp = pmEffect(sky, "ADBE Ramp");
    ramp.property("ADBE Ramp-0001").setValue([w / 2, 0]);
    ramp.property("ADBE Ramp-0002").setValue(pmC(top));
    ramp.property("ADBE Ramp-0003").setValue([w / 2, h]);
    ramp.property("ADBE Ramp-0004").setValue(pmC(bottom));
    ramp.property("ADBE Ramp-0006").setValue(30); // ramp scatter: no banding
    return sky;
}

function pmMoon(comp, x, y, r) {
    // Halo: a radial ramp added over the sky (a blurred shape would be clipped to its own bounds).
    var w = comp.width, h = comp.height;
    var halo = comp.layers.addSolid([0, 0, 0], "Moon halo", w, h, 1);
    var ramp = pmEffect(halo, "ADBE Ramp");
    ramp.property("ADBE Ramp-0001").setValue([x, y]);
    ramp.property("ADBE Ramp-0002").setValue(pmC(pmMix(PM.gold, PM.lilac, 0.45)));
    ramp.property("ADBE Ramp-0003").setValue([x + r * 2.6, y]);
    ramp.property("ADBE Ramp-0004").setValue([0, 0, 0]);
    ramp.property("ADBE Ramp-0005").setValue(2); // radial
    ramp.property("ADBE Ramp-0006").setValue(40);
    halo.blendingMode = BlendingMode.SCREEN;
    halo.property("ADBE Transform Group").property("ADBE Opacity").setValue(30);

    var moon = pmShapeLayer(comp, "Moon");
    var g = moon.property("ADBE Root Vectors Group").addProperty("ADBE Vector Group");
    var c = g.property("ADBE Vectors Group");
    // Merge Paths subtracts the paths above from the bottom one: the cutter goes first, the disc below it.
    var cut = c.addProperty("ADBE Vector Shape - Ellipse");
    cut.property("ADBE Vector Ellipse Size").setValue([r * 1.9, r * 1.9]);
    cut.property("ADBE Vector Ellipse Position").setValue([x - r * 0.52, y - r * 0.26]);
    var disc = c.addProperty("ADBE Vector Shape - Ellipse");
    disc.property("ADBE Vector Ellipse Size").setValue([r * 2, r * 2]);
    disc.property("ADBE Vector Ellipse Position").setValue([x, y]);
    var merge = c.addProperty("ADBE Vector Filter - Merge");
    merge.property("ADBE Vector Merge Type").setValue(3);
    var f = c.addProperty("ADBE Vector Graphic - Fill");
    f.property("ADBE Vector Fill Color").setValue(pmC(PM.gold));
    pmGrow(moon, 80);
    pmPaperShadow(moon, 6, 24, 35);
    return moon;
}

// A horizontal band [y0, y1] that stars and snowflakes stay out of (null: none). The timeline's time ruler is a
// thin window of its own that shows only the image's vertical middle, so that band stays empty there.
var PM_BAND = null;
function pmInBand(y) { return PM_BAND !== null && y > PM_BAND[0] && y < PM_BAND[1]; }

// dotsOnly: no four-point sparkles, just dots (the Timeline: a sparkle among its rows reads as an icon or a keyframe).
function pmStars(comp, w, h, count, seed, avoid, dotsOnly) {
    var l = pmShapeLayer(comp, "Stars"), rnd = pmRng(seed);
    for (var i = 0; i < count; i++) {
        var x = rnd() * w, y = rnd() * h * 0.5;
        if (pmInBand(y)) continue;
        if (avoid && Math.sqrt(Math.pow(x - avoid[0], 2) + Math.pow(y - avoid[1], 2)) < avoid[2]) continue;
        var big = rnd() < 0.14;
        if (big && dotsOnly) pmEllipseGroup(l, x, y, 2.6 + rnd() * 1.2, PM.snow, 60);
        else if (big) pmSparkleGroup(l, x, y, 9 + rnd() * 10, PM.snow, 85, 0);
        else pmEllipseGroup(l, x, y, 1.2 + rnd() * 1.8, PM.snow, 35 + rnd() * 45);
    }
    return l;
}

function pmSnow(comp, w, h, count, rMin, rMax, opacity, blur, seed, name) {
    var l = pmShapeLayer(comp, name), rnd = pmRng(seed);
    for (var i = 0; i < count; i++) {
        var x = rnd() * w, y = rnd() * h, r = rMin + rnd() * (rMax - rMin), o = opacity * (0.6 + rnd() * 0.4);
        if (!pmInBand(y)) pmEllipseGroup(l, x, y, r, PM.snow, o);
    }
    if (blur > 0) pmGrow(l, blur * 4);
    if (blur > 0) pmEffect(l, "ADBE Gaussian Blur 2").property("ADBE Gaussian Blur 2-0001").setValue(blur);
    return l;
}

// The sparkle trail her broom leaves: shrinking sparkles along a gentle arc.
function pmTrail(comp, from, to, bend, count, size) {
    var l = pmShapeLayer(comp, "Trail");
    for (var i = 0; i < count; i++) {
        var t = i / (count - 1), u = 1 - t;
        var cx = (from[0] + to[0]) / 2, cy = (from[1] + to[1]) / 2 - bend;
        var x = u * u * from[0] + 2 * u * t * cx + t * t * to[0], y = u * u * from[1] + 2 * u * t * cy + t * t * to[1];
        var r = size * (1 - t * 0.8);
        if (i % 4 === 0) pmSparkleGroup(l, x, y, r, PM.gold, 95 - t * 55, 0);
        else pmEllipseGroup(l, x, y, r * 0.16, PM.snow, 85 - t * 50);
    }
    return l;
}

// Miku as a paper cut-out: a snow-white margin around her and a soft shadow.
function pmHero(comp, heroPath, x, y, height, rotation) {
    var item = app.project.importFile(new ImportOptions(new File(heroPath)));
    var scale = height / item.height * 100;
    var paper = comp.layers.add(item);
    paper.name = "Hero paper";
    pmEffect(paper, "ADBE GROW BOUNDS").property(1).setValue(120);
    var fill = pmEffect(paper, "ADBE Fill");
    fill.property("ADBE Fill-0002").setValue(pmC(PM.snow));
    var choke = pmEffect(paper, "ADBE Simple Choker");
    choke.property("ADBE Simple Choker-0002").setValue(-10 / (scale / 100)); // 10 px of margin at the final size
    pmPaperShadow(paper, 14 / (scale / 100), 50 / (scale / 100), 55);
    var hero = comp.layers.add(item);
    hero.name = "Hero";
    var layers = [paper, hero];
    for (var i = 0; i < 2; i++) {
        var tr = layers[i].property("ADBE Transform Group");
        tr.property("ADBE Position").setValue([x, y]);
        tr.property("ADBE Scale").setValue([scale, scale]);
        tr.property("ADBE Rotate Z").setValue(rotation || 0);
    }
    return hero;
}

function pmText(comp, text, font, size, color, x, y, tracking, justify) {
    var l = comp.layers.addText(text);
    var p = l.property("ADBE Text Properties").property("ADBE Text Document");
    var d = p.value;
    d.resetCharStyle();
    d.font = font; d.fontSize = size; d.fillColor = pmC(color); d.applyFill = true; d.applyStroke = false;
    d.tracking = tracking || 0;
    d.justification = justify || ParagraphJustification.LEFT_JUSTIFY;
    p.setValue(d);
    l.property("ADBE Transform Group").property("ADBE Position").setValue([x, y]);
    return l;
}

// A hanko-style seal: the snowflake from her bow, reversed out of a ribbon-pink square. (Drawn, not typed:
// After Effects' text engine raises a "BIB Error" warning dialog for CJK text added by script.)
function pmSeal(comp, x, y, size) {
    var l = pmShapeLayer(comp, "Seal");
    // The first group draws on top: the snowflake goes in first, finished before the square is added.
    var g = l.property("ADBE Root Vectors Group").addProperty("ADBE Vector Group");
    var c = g.property("ADBE Vectors Group");
    var R = size * 0.32;
    function line(a, b) {
        var p = c.addProperty("ADBE Vector Shape - Group");
        var s = new Shape(); s.vertices = [a, b]; s.inTangents = [[0, 0], [0, 0]]; s.outTangents = [[0, 0], [0, 0]]; s.closed = false;
        p.property("ADBE Vector Shape").setValue(s);
    }
    for (var k = 0; k < 6; k++) {
        var a = k * Math.PI / 3 - Math.PI / 2, ca = Math.cos(a), sa = Math.sin(a);
        line([x, y], [x + ca * R, y + sa * R]);
        var bx = x + ca * R * 0.55, by = y + sa * R * 0.55;
        for (var side = -1; side <= 1; side += 2) {
            var b = a + side * Math.PI / 4;
            line([bx, by], [bx + Math.cos(b) * R * 0.34, by + Math.sin(b) * R * 0.34]);
        }
    }
    var st = c.addProperty("ADBE Vector Graphic - Stroke");
    st.property("ADBE Vector Stroke Color").setValue(pmC(PM.snow));
    st.property("ADBE Vector Stroke Width").setValue(size * 0.07);
    st.property("ADBE Vector Stroke Line Cap").setValue(2); // round

    var g2 = l.property("ADBE Root Vectors Group").addProperty("ADBE Vector Group");
    var c2 = g2.property("ADBE Vectors Group");
    var r = c2.addProperty("ADBE Vector Shape - Rect");
    r.property("ADBE Vector Rect Size").setValue([size, size]);
    r.property("ADBE Vector Rect Position").setValue([x, y]);
    r.property("ADBE Vector Rect Roundness").setValue(size * 0.12);
    var f = c2.addProperty("ADBE Vector Graphic - Fill");
    f.property("ADBE Vector Fill Color").setValue(pmC(PM.pink));
    l.property("ADBE Transform Group").property("ADBE Anchor Point").setValue([x, y]);
    l.property("ADBE Transform Group").property("ADBE Position").setValue([x, y]);
    l.property("ADBE Transform Group").property("ADBE Rotate Z").setValue(-4);
    return l;
}

function pmPaperGrain(comp, w, h) {
    var grain = comp.layers.addSolid([0.5, 0.5, 0.5], "Paper grain", w, h, 1);
    var n = pmEffect(grain, "ADBE Fractal Noise");
    n.property("Contrast").setValue(160);
    try { n.property("Transform").property("Scale").setValue(6); } catch (e) { n.property("Scale").setValue(6); } // fine fibres
    grain.blendingMode = BlendingMode.OVERLAY;
    grain.property("ADBE Transform Group").property("ADBE Opacity").setValue(9);
    return grain;
}

// The timeline's own element: the moon through its phases, left to right, like time passing. Lit width L sits on
// the right while waxing, the left while waning; the new moon is a faint ring. Each lit shape is drawn the way the
// real moon looks: a semicircle on the lit side and a half-ellipse terminator (circle cutters with Merge Paths
// make lens-shaped gibbous moons).
// The moons are quiet paper cut-outs, a step lighter than the sky, not gold: keyframe rows open right over this
// strip, and gold moons hid the theme's gold keyframes sitting on them. The gold in the Timeline is the keyframes.
function pmPhases(comp, w, h, y, r, x0, x1) {
    var lit = [null, 0.5, 1, 1.5, 2, -1.5, -1, -0.5, null]; // multiples of r; negative = waning
    var paper = pmC(pmMix(PM.dusk, PM.peri, 0.42));
    var l = pmShapeLayer(comp, "Moon phases");
    for (var i = 0; i < lit.length; i++) {
        var x = x0 + (x1 - x0) * i / (lit.length - 1);
        var g = l.property("ADBE Root Vectors Group").addProperty("ADBE Vector Group");
        var c = g.property("ADBE Vectors Group");
        if (lit[i] === null) {
            var ring = c.addProperty("ADBE Vector Shape - Ellipse");
            ring.property("ADBE Vector Ellipse Size").setValue([r * 2, r * 2]);
            ring.property("ADBE Vector Ellipse Position").setValue([x, y]);
            var st = c.addProperty("ADBE Vector Graphic - Stroke");
            st.property("ADBE Vector Stroke Color").setValue(paper);
            st.property("ADBE Vector Stroke Width").setValue(r * 0.08);
            st.property("ADBE Vector Stroke Opacity").setValue(80);
            continue;
        }
        // One path: the lit side's semicircle, then the terminator back as a half-ellipse with horizontal
        // semi-axis a = L - r (negative bulges toward the lit side: a crescent; 0: a half moon; positive: gibbous).
        var L = Math.abs(lit[i]) * r, s = lit[i] > 0 ? 1 : -1, a = L - r, k = 0.5523;
        var p = c.addProperty("ADBE Vector Shape - Group");
        var sh = new Shape();
        sh.vertices = [[x, y - r], [x + s * r, y], [x, y + r], [x - s * a, y]];
        sh.outTangents = [[s * k * r, 0], [0, k * r], [-s * k * a, 0], [0, -k * r]];
        sh.inTangents = [[-s * k * a, 0], [0, -k * r], [s * k * r, 0], [0, k * r]];
        sh.closed = true;
        p.property("ADBE Vector Shape").setValue(sh);
        var f = c.addProperty("ADBE Vector Graphic - Fill");
        f.property("ADBE Vector Fill Color").setValue(paper);
    }
    pmGrow(l, 40);
    pmPaperShadow(l, 4, 14, 40);
    return l;
}

// The timeline strip: a quiet sky, the moon's phases across the track area (the layer column on the left stays
// plain), and the paper snowfield low along the bottom where empty timeline space usually is.
function pmTimeline(comp, w, h) {
    pmSky(comp, w, h, PM.ink, pmMix(PM.ink, PM.dusk, 0.7));
    PM_BAND = [h * 0.43, h * 0.57];
    pmStars(comp, w, h, 70, 23, null, true);
    pmPhases(comp, w, h, h * 0.36, h * 0.05, w * 0.36, w * 0.94); // below the first few layer rows, above the band
    pmSnow(comp, w, h, 110, 1.2, 2.4, 50, 0, 131, "Snow far");
    var hills = [
        { name: "Range far", base: 0.72, waves: [[1.6, 0.1, 0.05], [3.4, 0.4, 0.02]], color: pmMix(PM.dusk, PM.peri, 0.3), shadow: [5, 24, 30] },
        { name: "Range near", base: 0.79, waves: [[2.1, 0.6, 0.04], [4.6, 0.2, 0.015]], color: pmMix(PM.dusk, PM.peri, 0.12), shadow: [6, 26, 40],
          trees: { xs: [0.03, 0.06, 0.27, 0.3, 0.55, 0.58, 0.83, 0.97], size: 0.13, color: pmMix(PM.ink, PM.dusk, 0.5), seed: 15 } },
        { name: "Snow far", base: 0.86, waves: [[1.4, 0.3, 0.03], [3.1, 0.8, 0.012]], color: pmMix(PM.peri, PM.dusk, 0.35), shadow: [7, 30, 45] },
        { name: "Snow near", base: 0.94, waves: [[1.0, 0.75, 0.03], [3.7, 0.1, 0.01]], color: pmMix(PM.lilac, PM.dusk, 0.45), shadow: [8, 34, 50] }
    ];
    for (var i = 0; i < hills.length; i++) pmHill(comp, w, h, hills[i]);
    pmSnow(comp, w, h, 10, 6, 10, 45, 4, 333, "Snow near");
    PM_BAND = null;
    pmPaperGrain(comp, w, h);
}

// Layout per mode. Everything is in fractions of the frame so the three sizes share one composition.
function pmBuild(mode, outPath, heroPath) {
    var sizes = { art: [2560, 1440], wall: [2560, 1440], splash: [2298, 1548], hero: [1400, 1600], timeline: [2560, 700] };
    var w = sizes[mode][0], h = sizes[mode][1];
    var comp = app.project.items.addComp("Paper Moon " + mode, w, h, 1, 1, 24);
    comp.bgColor = pmC(PM.ink);

    if (mode === "timeline") {
        pmTimeline(comp, w, h);
        comp.saveFrameToPng(0, new File(outPath));
        return comp.name;
    }

    if (mode === "hero") {
        pmHero(comp, heroPath, w / 2, h / 2, h * 0.9, 0);
        comp.saveFrameToPng(0, new File(outPath));
        return comp.name;
    }

    var moon, trailFrom, trailTo;
    if (mode === "art") moon = [w * 0.85, h * 0.25, h * 0.2];
    else if (mode === "wall") moon = [w * 0.68, h * 0.36, h * 0.27];
    else moon = [w * 0.69, h * 0.36, h * 0.29];

    pmSky(comp, w, h, PM.ink, PM.dusk);
    pmStars(comp, w, h, 150, mode === "splash" ? 11 : 7, [moon[0], moon[1], moon[2] * 1.6]);
    pmMoon(comp, moon[0], moon[1], moon[2]);
    pmSnow(comp, w, h, 220, 1.2, 2.6, 55, 0, 101, "Snow far");

    // Five paper sheets, back to front: distant indigo ranges, then snowfields lit by the moon.
    var art = mode === "art"; // the viewer art keeps its hills low so the comp sits on open sky
    var lift = art ? 0.06 : 0;
    var hills = [
        { name: "Range far", base: 0.66 + lift, waves: [[1.3, 0.1, 0.06], [3.1, 0.4, 0.025]], color: pmMix(PM.dusk, PM.peri, 0.35), shadow: [6, 30, 30] },
        { name: "Range near", base: 0.73 + lift, waves: [[1.7, 0.6, 0.05], [4.2, 0.2, 0.02]], color: pmMix(PM.dusk, PM.peri, 0.12), shadow: [8, 34, 40],
          trees: { xs: [0.05, 0.09, 0.31, 0.35, 0.62, 0.9, 0.94], size: 0.09, color: pmMix(PM.ink, PM.dusk, 0.5), seed: 5 } },
        { name: "Snow far", base: 0.8 + lift, waves: [[1.1, 0.3, 0.035], [2.7, 0.8, 0.015]], color: pmMix(PM.peri, PM.lilac, 0.55), shadow: [10, 40, 45] },
        { name: "Snow mid", base: 0.87 + lift, waves: [[0.9, 0.75, 0.03], [3.3, 0.1, 0.012]], color: pmMix(PM.lilac, PM.snow, 0.55), shadow: [12, 46, 50],
          trees: { xs: [0.02, 0.97], size: 0.15, color: PM.dusk, seed: 9 } },
        { name: "Snow near", base: 0.95 + lift, waves: [[0.7, 0.2, 0.035], [2.2, 0.5, 0.01]], color: PM.snow, shadow: [14, 52, 55] }
    ];
    // On the splash, After Effects writes its version and loading text in white over the lower left: the
    // snowfields lie in the moon's shadow there so the text stays readable.
    if (mode === "splash") for (var s = 2; s < hills.length; s++) hills[s].color = pmMix(hills[s].color, PM.dusk, s === 2 ? 0.45 : 0.6);
    for (var i = 0; i < hills.length; i++) {
        pmHill(comp, w, h, hills[i]);
        if (i === 1) pmSnow(comp, w, h, 90, 2.5, 4.5, 70, 1, 202, "Snow mid");
    }

    if (mode === "wall") {
        trailFrom = [w * 0.6, h * 0.73]; trailTo = [w * 0.06, h * 0.52]; // from the broom's brush, fading behind her
        pmTrail(comp, trailFrom, trailTo, h * 0.14, 40, 24);
        pmHero(comp, heroPath, w * 0.7, h * 0.46, h * 0.86, -6);
    } else if (mode === "splash") {
        trailFrom = [w * 0.585, h * 0.78]; trailTo = [w * 0.03, h * 0.56];
        pmTrail(comp, trailFrom, trailTo, h * 0.12, 40, 28);
        pmHero(comp, heroPath, w * 0.71, h * 0.5, h * 0.9, -6);
        var title = pmText(comp, "Snow Miku", "Cormorant-Light", 168, PM.snow, w * 0.065, h * 0.2, -10);
        pmText(comp, "After Effects 2026", "CormorantRoman-Medium", 54, PM.lilac, w * 0.07, h * 0.2 + 74, 60);
        pmSeal(comp, w * 0.07 + 36, h * 0.2 + 176, 72);
    } else {
        pmTrail(comp, [w * 0.6, h * 0.12], [w * 0.8, h * 0.17], -h * 0.04, 16, 14);
    }

    pmSnow(comp, w, h, 16, 9, 16, 55, 7, 303, "Snow near");
    pmPaperGrain(comp, w, h);

    comp.saveFrameToPng(0, new File(outPath));
    return comp.name;
}

// Remove the comps and footage once their files exist (removing a comp mid-render can crash After Effects).
function pmCleanup() {
    for (var i = app.project.numItems; i >= 1; i--) {
        var it = app.project.item(i);
        if (it instanceof CompItem && it.name.indexOf("Paper Moon") === 0) it.remove();
    }
    for (var j = app.project.numItems; j >= 1; j--) {
        var f = app.project.item(j);
        if (f instanceof FootageItem && f.usedIn.length === 0) f.remove();
        else if (f instanceof FolderItem && f.numItems === 0) f.remove();
    }
    return "clean";
}
