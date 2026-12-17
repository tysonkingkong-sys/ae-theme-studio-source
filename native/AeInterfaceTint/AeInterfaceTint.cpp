// AeInterfaceTint: recolors After Effects' interface (panels, tabs, toolbars, text) as AE paints it.
//
// AE draws its UI through the Direct2D backend in Adobe's dvaui.dll. Every solid color goes through
// one of these exported functions, which this library hooks in memory:
//   dvaui::drawbot::d2d::OSSupplier::NewBrush(ColorRGBA const&)        fills and text
//   dvaui::drawbot::d2d::OSSupplier::NewPen(ColorRGBA const&, float)   strokes, borders
//   dvaui::drawbot::d2d::OSSurfaceInterface::PaintRect(ColorRGBA const&, RectT<float> const&)  panel backgrounds
//   dvaui::drawbot::d2d::OSSurfaceInterface::DrawGdiString(ColorRGBA const&, ...)  older GDI text
// See "Color mapping" below for what changes. Images (footage, thumbnails) are never touched.
//
// Nothing on disk is modified. Restarting AE removes everything. Each hook decodes the function's
// first instructions and refuses to install if they aren't a known, safely movable prologue.
//
// It is an ExtendScript ExternalObject:
//   var tint = new ExternalObject("lib:" + dllPath);
//   tint.apply(r, g, b, strength);        // tint mode, 0..1 each; installs the hooks on first use
//   tint.palette(strength, "#bg,#panel,#surface,#textDim,#text,#accent");  // full color theme
//   tint.off();                           // AE's own colors again (hooks stay, pass-through)
//   tint.status();                        // JSON

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <intrin.h>
#include <objbase.h>
#include <d2d1_1.h>
#include <d2d1_1helper.h>
#include <wincodec.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "mfuuid.lib") // GUIDs only; Media Foundation itself is loaded when a video is first used
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <io.h>
#include <sys/utime.h>

// ---------------------------------------------------------------- ExtendScript ABI (SoSharedLibDefs.h)

struct TaggedData {
    union { long intval; double fltval; char* string; } data;
    long type;
    long filler;
};
enum { kTypeBool = 2, kTypeDouble = 3, kTypeString = 4, kTypeInteger = 123, kTypeUInteger = 124 };
enum { kESErrOK = 0, kESErrBadArgumentList = 19 };

static long ReturnString(TaggedData* result, const char* text) {
    size_t n = strlen(text) + 1;
    char* s = (char*)malloc(n);
    if (!s) return kESErrOK;
    memcpy(s, text, n);
    result->type = kTypeString;
    result->data.string = s;
    return kESErrOK;
}

static bool Num(const TaggedData& t, double& out) {
    switch (t.type) {
    case kTypeDouble: out = t.data.fltval; return true;
    case kTypeInteger: out = (double)t.data.intval; return true;
    case kTypeUInteger: out = (double)(unsigned long)t.data.intval; return true;
    case kTypeBool: out = t.data.intval ? 1 : 0; return true;
    default: return false;
    }
}

// ---------------------------------------------------------------- Color mapping
//
// Two modes (keep the math in sync with InterfaceTint.Apply in InterfaceTintService.cs):
//  Tint:    dark greys (luminance <= 0.5) are pulled toward one color, keeping their luminance.
//  Palette: every grey is mapped by luminance onto a gradient through the user's background, panel, surface,
//           secondary text and text colors; AE's blue accent is replaced with the user's accent.
// Saturated colors other than AE's blue (labels, warnings, footage previews) are never touched.

struct ColorRGBA { float r, g, b, a; }; // dvaui::drawbot::ColorRGBA
struct Rgb { float r, g, b; };

static const float kMaxLuminance = 0.5f;  // tint mode: brighter greys are text/icons, keep them neutral
static const float kMaxSaturation = 0.06f;

enum { kAnchorCount = 8 };
struct Palette {
    float lum[kAnchorCount];
    Rgb color[kAnchorCount];
    Rgb accent;
};

// Exact-color overrides: AE gives each UI element its own exact color, so mapping one exact RGBA value
// recolors one kind of element (tab bar, field, divider, ...). Checked before the palette.
enum { kMaxOverrides = 512 };

// Settings are written to the inactive slot and published by flipping g_active, so painting threads never
// see a half-written palette.
struct Settings {
    int mode; // 0 off, 1 tint, 2 palette
    float strength;
    Rgb tint;
    Palette palette;
    int overrideCount;
    unsigned int overrideKeys[kMaxOverrides]; // RGBA8, sorted
    Rgb overrideValues[kMaxOverrides];
};
static Settings g_settings[2];
static volatile LONG g_active = 0;
static volatile LONG g_seen = 0, g_tinted = 0;

static unsigned int Q8(float v) { return (unsigned int)(fminf(fmaxf(v, 0.0f), 1.0f) * 255.0f + 0.5f); }
static unsigned int Key(const ColorRGBA& c) { return Q8(c.r) << 24 | Q8(c.g) << 16 | Q8(c.b) << 8 | Q8(c.a); }

// ---------------------------------------------------------------- Color inventory
// Every distinct original color AE asks for, with a count per drawing path. Lets the app (and its
// "identify" tool) learn which exact colors this AE build uses.

enum { kSourceBrush, kSourcePen, kSourceRect, kSourceText, kSourceCount };
enum { kInventorySize = 4096 }; // power of two
struct InventoryEntry { volatile LONG key; volatile LONG used; volatile LONG count[kSourceCount]; };
static InventoryEntry g_inventory[kInventorySize];

static void Record(unsigned int key, int source) {
    unsigned int h = (key * 2654435761u) & (kInventorySize - 1);
    for (int probe = 0; probe < 64; probe++, h = (h + 1) & (kInventorySize - 1)) {
        InventoryEntry& e = g_inventory[h];
        if (e.used && (unsigned int)e.key == key) { InterlockedIncrement(&e.count[source]); return; }
        if (!e.used) {
            if (InterlockedCompareExchange(&e.used, 2, 0) == 0) { // claim the slot
                e.key = (LONG)key;
                MemoryBarrier();
                e.used = 1;
                InterlockedIncrement(&e.count[source]);
                return;
            }
            while (e.used == 2) YieldProcessor(); // another thread is writing this slot
            if ((unsigned int)e.key == key) { InterlockedIncrement(&e.count[source]); return; }
        }
    }
}

static bool FindOverride(const Settings& st, unsigned int key, Rgb& out) {
    int lo = 0, hi = st.overrideCount - 1;
    while (lo <= hi) {
        int mid = (lo + hi) / 2;
        unsigned int k = st.overrideKeys[mid];
        if (k == key) { out = st.overrideValues[mid]; return true; }
        if (k < key) lo = mid + 1; else hi = mid - 1;
    }
    return false;
}

static float Luminance(float r, float g, float b) { return 0.2126f * r + 0.7152f * g + 0.0722f * b; }
static Rgb Mix(Rgb a, Rgb b, float t) { return { a.r + (b.r - a.r) * t, a.g + (b.g - a.g) * t, a.b + (b.b - a.b) * t }; }
static Rgb Scale(Rgb a, float k) { return { fminf(a.r * k, 1.0f), fminf(a.g * k, 1.0f), fminf(a.b * k, 1.0f) }; }

// AE 2026 Darkest, measured: app frame #1D1D1D (lum 0.114), panels #323232 (0.196), rows #3F3F3F-#434343 (~0.255),
// dividers #545454 (0.33), scrollbar thumbs #909090 (0.565), text #EBEBEB (0.92). Exact element colors are
// normally handled by the override table; this gradient covers everything else.
static void BuildPalette(Palette& p, Rgb bg, Rgb panel, Rgb surface, Rgb textDim, Rgb text, Rgb accent) {
    const float lum[kAnchorCount] = { 0.0f, 0.114f, 0.196f, 0.255f, 0.33f, 0.565f, 0.92f, 1.0f };
    const Rgb white = { 1, 1, 1 };
    const Rgb color[kAnchorCount] = { Scale(bg, 0.7f), bg, panel, surface, Mix(surface, textDim, 0.35f), textDim, text, Mix(text, white, 0.6f) };
    for (int i = 0; i < kAnchorCount; i++) { p.lum[i] = lum[i]; p.color[i] = color[i]; }
    p.accent = accent;
}

static void RgbToHsv(float r, float g, float b, float& h, float& s, float& v) {
    float mx = fmaxf(r, fmaxf(g, b)), mn = fminf(r, fminf(g, b)), d = mx - mn;
    v = mx;
    s = mx > 0 ? d / mx : 0;
    if (d <= 0) { h = 0; return; }
    if (mx == r) h = 60 * fmodf((g - b) / d, 6);
    else if (mx == g) h = 60 * ((b - r) / d + 2);
    else h = 60 * ((r - g) / d + 4);
    if (h < 0) h += 360;
}

// AE's Spectrum blue (selection, active controls, focus): hue ~205-222, strongly saturated.
static bool IsAccentBlue(const ColorRGBA& c) {
    float h, s, v;
    RgbToHsv(c.r, c.g, c.b, h, s, v);
    return h >= 200 && h <= 225 && s > 0.55f && v > 0.45f;
}

static bool MapColor(const Settings& st, const ColorRGBA& c, ColorRGBA& out) {
    Rgb target;
    bool grey = fabsf(c.r - c.g) + fabsf(c.g - c.b) <= kMaxSaturation;
    float lum = Luminance(c.r, c.g, c.b);
    if (st.mode == 1) {
        if (!grey || lum > kMaxLuminance) return false;
        float tl = fmaxf(Luminance(st.tint.r, st.tint.g, st.tint.b), 0.01f);
        target = Scale(st.tint, lum / tl);
    } else if (st.mode == 2) {
        if (grey) {
            const Palette& p = st.palette;
            int i = 1;
            while (i < kAnchorCount - 1 && lum > p.lum[i]) i++;
            float t = (lum - p.lum[i - 1]) / (p.lum[i] - p.lum[i - 1]);
            target = Mix(p.color[i - 1], p.color[i], fminf(fmaxf(t, 0.0f), 1.0f));
        } else if (IsAccentBlue(c)) {
            float h, s, v;
            RgbToHsv(c.r, c.g, c.b, h, s, v);
            target = Scale(st.palette.accent, v / 0.9f); // keep AE's lighter/darker accent shades
        } else {
            return false;
        }
    } else {
        return false;
    }
    out.r = c.r + (target.r - c.r) * st.strength;
    out.g = c.g + (target.g - c.g) * st.strength;
    out.b = c.b + (target.b - c.b) * st.strength;
    out.a = c.a;
    return true;
}

// Returns true and writes `out` when `c` should be drawn in another color.
static bool Tint(const ColorRGBA& c, ColorRGBA& out, int source) {
    InterlockedIncrement(&g_seen);
    unsigned int key = Key(c);
    Record(key, source);
    const Settings& st = g_settings[g_active & 1];
    Rgb exact;
    if (st.overrideCount > 0 && FindOverride(st, key, exact)) {
        out = { exact.r, exact.g, exact.b, c.a };
        InterlockedIncrement(&g_tinted);
        return true;
    }
    if (st.mode == 0 || st.strength <= 0.0f) return false;
    if (!MapColor(st, c, out)) return false;
    InterlockedIncrement(&g_tinted);
    return true;
}

static void Publish(const Settings& s) {
    LONG next = (g_active + 1) & 1;
    g_settings[next] = s;
    MemoryBarrier();
    InterlockedExchange(&g_active, next);
}

// ---------------------------------------------------------------- Prologue decoder
//
// To hook a function, its first 14+ bytes are moved into a trampoline. Only a small set of prologue
// instructions is understood; anything else makes the hook refuse to install (so an unknown AE build is
// left alone rather than broken). Keep in sync with PrologueDecoder in InterfaceTintService.cs.

enum InsnKind { kInsnPlain, kInsnRipLoadRax, kInsnUnknown };

// Length of a ModRM operand (ModRM byte + SIB + displacement). RIP-relative forms return -1.
static int ModRmLength(const unsigned char* m) {
    int mod = m[0] >> 6, rm = m[0] & 7;
    if (mod == 3) return 1;
    int len = 1;
    if (rm == 4) {
        len++; // SIB
        if (mod == 0 && (m[1] & 7) == 5) return -1;
    }
    if (mod == 0 && rm == 5) return -1;
    if (mod == 1) len += 1;
    else if (mod == 2) len += 4;
    return len;
}

static int DecodeInsn(const unsigned char* p, InsnKind& kind) {
    kind = kInsnPlain;
    if (p[0] == 0xC5) { // two-byte VEX: vmovaps/vmovups/vmovss loads and stores
        unsigned char op = p[2];
        if (op != 0x10 && op != 0x11 && op != 0x28 && op != 0x29) { kind = kInsnUnknown; return 0; }
        int m = ModRmLength(p + 3);
        if (m < 0) { kind = kInsnUnknown; return 0; }
        return 3 + m;
    }
    int i = 0;
    bool rexW = false;
    if ((p[0] & 0xF0) == 0x40) { rexW = (p[0] & 8) != 0; i = 1; }
    unsigned char op = p[i];
    if (op >= 0x50 && op <= 0x57) return i + 1;                          // push r64
    if (op >= 0xB8 && op <= 0xBF) return i + (rexW ? 9 : 5);             // mov r, imm
    if (op == 0x83 && (p[i + 1] & 0xF8) == 0xE8 && (p[i + 1] & 7) == 4) return i + 3; // sub rsp, imm8
    if (op == 0x81 && (p[i + 1] & 0xF8) == 0xE8 && (p[i + 1] & 7) == 4) return i + 6; // sub rsp, imm32
    if (op == 0x89 || op == 0x8B) {                                      // mov r/m, r  /  mov r, r/m
        unsigned char modrm = p[i + 1];
        if ((modrm & 0xC7) == 0x05) {                                    // RIP-relative
            if (op == 0x8B && p[0] == 0x48 && i == 1 && ((modrm >> 3) & 7) == 0) { kind = kInsnRipLoadRax; return 7; }
            kind = kInsnUnknown;
            return 0;
        }
        int m = ModRmLength(p + i + 1);
        if (m < 0) { kind = kInsnUnknown; return 0; }
        return i + 1 + m;
    }
    kind = kInsnUnknown;
    return 0;
}

// ---------------------------------------------------------------- Background image layers
// Up to 16 image layers, drawn in order. Each layer: an image (decoded once with WIC into premultiplied
// 32-bit BGRA, so transparent PNGs work), a target, a center position (fractions of the target area,
// 0.5/0.5 = middle), a scale (1 = just covers the area), a rotation in degrees and an opacity.
// Targets:
//   window  one image across the whole AE window: each panel draws its own slice of it (panels know where
//           they sit via the window being painted, tracked with dvaui's BeginPaint/EndPaint), and the
//           composition viewer draws its slice too
//   each    fitted to every panel separately
//   panel   only in panels whose window title contains the given name
//   viewer  the composition viewer, around the comp
// Panels draw with Direct2D through the surface's own device context (OSSurfaceInterface::GetDeviceContext)
// right after AE paints the panel grey (PaintRect), clipped to the painted rect. The viewer's layers are
// composited on the CPU (cached until something changes) and copied into its GPU frame after AE's pasteboard
// fill: CUDA memory via the driver API, or host memory directly.
// A layer set is reference counted: the published set holds one reference, and every painter takes one for as
// long as it draws (AcquireLayers/ReleaseLayers). A set is freed only when the last reference goes, so a live
// push can never free pixels a painter (possibly on another thread, possibly mid-composite) still reads.

// A layer's picture. Animated ones (a GIF or a video) hold every frame, one after another in `pixels`, with each
// frame's duration in ms; a still picture is one frame.
struct BgImage { int w, h; unsigned int* pixels; LONG generation; int frames; int* delays; int totalMs; };
enum { kTargetWindow, kTargetEach, kTargetPanel, kTargetViewer };
struct Layer { BgImage* image; int target; wchar_t panel[64]; float x, y, scale, rotation, opacity; };
enum { kMaxLayers = 16 };
struct LayerSet { int count; Layer layers[kMaxLayers]; LONG generation; volatile LONG refs; };
static LayerSet* g_layers = nullptr; // guarded by g_layersLock
static SRWLOCK g_layersLock = SRWLOCK_INIT;
static volatile LONG g_bgGeneration = 0;
static char g_bgError[160] = "";

static void SetBgError(const char* text) { strncpy_s(g_bgError, text, _TRUNCATE); }

// ---- Animated layers (GIF, video)
// Every frame is decoded when the layer is first loaded (see "Loop cache") and kept in memory, scaled so a
// layer's frames fit a budget:
// at most kMaxFrames frames, sampled at up to kMaxFps, each at most kMaxFrameSide on its long side, all of them
// together at most kAnimBudget bytes. Loops are meant to be short (a few seconds).
enum { kMaxFrames = 180, kMaxFps = 24, kMaxFrameSide = 1600 };
static const size_t kAnimBudget = 160u * 1024 * 1024;
static ULONGLONG g_animEpoch = 0; // all loops start together when a layer set is published
static volatile LONG g_animFps = 12; // repaints a second while something is animated (animate export); 0 = still

static bool IsAnimated(const BgImage* image) { return image && image->frames > 1 && image->totalMs > 0; }

static const unsigned int* FramePixels(const BgImage* image, int frame) {
    return image->pixels + (size_t)frame * image->w * image->h;
}

// The frame showing now (0 for a still).
static int FrameNow(const BgImage* image) {
    if (!IsAnimated(image) || g_animFps <= 0) return 0;
    ULONGLONG t = (GetTickCount64() - g_animEpoch) % (ULONGLONG)image->totalMs;
    for (int i = 0; i < image->frames; i++) {
        if (t < (ULONGLONG)image->delays[i]) return i;
        t -= image->delays[i];
    }
    return image->frames - 1;
}

static void FreeImage(BgImage* image) {
    if (!image) return;
    free(image->pixels);
    free(image->delays);
    free(image);
}

// The size a frame of w x h is kept at, for `frames` frames within the budget.
static void FrameSize(int w, int h, int frames, int& ow, int& oh) {
    double k = 1.0;
    int side = w > h ? w : h;
    if (side > kMaxFrameSide) k = (double)kMaxFrameSide / side;
    double bytes = (double)w * h * 4 * (frames > 0 ? frames : 1) * k * k;
    if (bytes > (double)kAnimBudget) k *= sqrt((double)kAnimBudget / bytes);
    ow = (int)(w * k);
    oh = (int)(h * k);
    if (ow < 1) ow = 1;
    if (oh < 1) oh = 1;
}

// Scales a premultiplied BGRA frame (sw x sh) into dst (dw x dh) with WIC; a plain copy when the sizes match.
static bool ScaleFrame(IWICImagingFactory* factory, const unsigned int* src, int sw, int sh, unsigned int* dst, int dw, int dh) {
    if (sw == dw && sh == dh) { memcpy(dst, src, (size_t)sw * sh * 4); return true; }
    IWICBitmap* bitmap = nullptr;
    IWICBitmapScaler* scaler = nullptr;
    bool ok = SUCCEEDED(factory->CreateBitmapFromMemory(sw, sh, GUID_WICPixelFormat32bppPBGRA, sw * 4, (UINT)((size_t)sw * sh * 4), (BYTE*)src, &bitmap)) &&
              SUCCEEDED(factory->CreateBitmapScaler(&scaler)) &&
              SUCCEEDED(scaler->Initialize(bitmap, dw, dh, WICBitmapInterpolationModeFant)) &&
              SUCCEEDED(scaler->CopyPixels(nullptr, dw * 4, (UINT)((size_t)dw * dh * 4), (BYTE*)dst));
    if (scaler) scaler->Release();
    if (bitmap) bitmap->Release();
    return ok;
}

// Collects frames into an image: Add() scales each frame into place; Finish() returns the image (or null).
struct FrameSink {
    IWICImagingFactory* factory;
    int w = 0, h = 0, count = 0, capacity = 0;
    unsigned int* pixels = nullptr;
    int* delays = nullptr;
    bool failed = false;
    bool Add(const unsigned int* frame, int fw, int fh, int delayMs) {
        if (failed || count >= kMaxFrames) return false;
        if (count >= capacity) {
            int next = capacity ? capacity * 2 : 16;
            if (next > kMaxFrames) next = kMaxFrames;
            unsigned int* p = (unsigned int*)realloc(pixels, (size_t)next * w * h * 4);
            int* d = (int*)realloc(delays, next * sizeof(int));
            if (p) pixels = p;
            if (d) delays = d;
            if (!p || !d) { failed = true; return false; }
            capacity = next;
        }
        if (!ScaleFrame(factory, frame, fw, fh, pixels + (size_t)count * w * h, w, h)) { failed = true; return false; }
        delays[count++] = delayMs < 20 ? 100 : delayMs;
        return true;
    }
    BgImage* Finish() {
        if (failed || count == 0) { free(pixels); free(delays); return nullptr; }
        BgImage* image = (BgImage*)calloc(1, sizeof(BgImage));
        if (!image) { free(pixels); free(delays); return nullptr; }
        image->w = w;
        image->h = h;
        image->pixels = pixels;
        image->delays = delays;
        image->frames = count;
        for (int i = 0; i < count; i++) image->totalMs += delays[i];
        image->generation = InterlockedIncrement(&g_bgGeneration);
        return image;
    }
};

static bool MetaUInt(IWICMetadataQueryReader* q, const wchar_t* name, UINT& out) {
    PROPVARIANT v;
    PropVariantInit(&v);
    bool ok = false;
    if (q && SUCCEEDED(q->GetMetadataByName(name, &v))) {
        if (v.vt == VT_UI1) { out = v.bVal; ok = true; }
        else if (v.vt == VT_UI2) { out = v.uiVal; ok = true; }
        else if (v.vt == VT_UI4) { out = v.ulVal; ok = true; }
    }
    PropVariantClear(&v);
    return ok;
}

// An animated GIF: each frame drawn over the previous ones as the GIF says (position, transparency, disposal).
static BgImage* LoadGif(IWICImagingFactory* factory, IWICBitmapDecoder* decoder) {
    UINT count = 0;
    if (FAILED(decoder->GetFrameCount(&count)) || count < 2) return nullptr;
    IWICMetadataQueryReader* meta = nullptr;
    UINT W = 0, H = 0;
    decoder->GetMetadataQueryReader(&meta);
    MetaUInt(meta, L"/logscrdesc/Width", W);
    MetaUInt(meta, L"/logscrdesc/Height", H);
    if (meta) meta->Release();
    if (!W || !H) {
        IWICBitmapFrameDecode* f0 = nullptr;
        if (SUCCEEDED(decoder->GetFrame(0, &f0))) { f0->GetSize(&W, &H); f0->Release(); }
    }
    if (!W || !H || W > 8192 || H > 8192) return nullptr;
    // Every step-th frame is kept (its delay grows to cover the ones skipped) so long GIFs stay in budget.
    UINT step = (count + kMaxFrames - 1) / kMaxFrames;
    if (step < 1) step = 1;
    FrameSink sink = { factory };
    FrameSize((int)W, (int)H, (int)((count + step - 1) / step), sink.w, sink.h);
    unsigned int* canvas = (unsigned int*)calloc((size_t)W * H, 4);
    unsigned int* saved = (unsigned int*)malloc((size_t)W * H * 4);
    unsigned int* part = nullptr;
    int pending = 0;
    for (UINT i = 0; canvas && saved && i < count; i++) {
        IWICBitmapFrameDecode* frame = nullptr;
        IWICFormatConverter* conv = nullptr;
        IWICMetadataQueryReader* q = nullptr;
        UINT left = 0, top = 0, fw = 0, fh = 0, delay = 10, disposal = 0;
        bool ok = SUCCEEDED(decoder->GetFrame(i, &frame)) && SUCCEEDED(frame->GetSize(&fw, &fh));
        if (ok) {
            frame->GetMetadataQueryReader(&q);
            MetaUInt(q, L"/imgdesc/Left", left);
            MetaUInt(q, L"/imgdesc/Top", top);
            MetaUInt(q, L"/grctlext/Delay", delay);
            MetaUInt(q, L"/grctlext/Disposal", disposal);
            if (q) q->Release();
            unsigned int* grown = (unsigned int*)realloc(part, (size_t)fw * fh * 4);
            ok = grown && SUCCEEDED(factory->CreateFormatConverter(&conv)) &&
                 SUCCEEDED(conv->Initialize(frame, GUID_WICPixelFormat32bppPBGRA, WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom)) &&
                 SUCCEEDED(conv->CopyPixels(nullptr, fw * 4, fw * fh * 4, (BYTE*)grown));
            if (grown) part = grown;
        }
        if (conv) conv->Release();
        if (frame) frame->Release();
        if (!ok) break;
        if (disposal == 3) memcpy(saved, canvas, (size_t)W * H * 4);
        for (UINT y = 0; y < fh && top + y < H; y++)
            for (UINT x = 0; x < fw && left + x < W; x++) {
                unsigned int s = part[(size_t)y * fw + x];
                unsigned int a = s >> 24;
                if (a == 255) canvas[(size_t)(top + y) * W + left + x] = s;
                else if (a) {
                    unsigned int d = canvas[(size_t)(top + y) * W + left + x], r = 0;
                    for (int ch = 0; ch < 32; ch += 8) {
                        unsigned int v = ((s >> ch) & 255) + (((d >> ch) & 255) * (255 - a) + 127) / 255;
                        r |= (v > 255 ? 255 : v) << ch;
                    }
                    canvas[(size_t)(top + y) * W + left + x] = r;
                }
            }
        pending += (int)delay * 10;
        if (i % step == step - 1 || i == count - 1) {
            sink.Add(canvas, (int)W, (int)H, pending);
            pending = 0;
        }
        if (disposal == 2)
            for (UINT y = 0; y < fh && top + y < H; y++) memset(canvas + (size_t)(top + y) * W + left, 0, (size_t)((left + fw > W ? W - left : fw)) * 4);
        else if (disposal == 3)
            memcpy(canvas, saved, (size_t)W * H * 4);
    }
    free(part);
    free(saved);
    free(canvas);
    return sink.Finish();
}

// Media Foundation, loaded on first use (so AE never depends on it unless a video layer is used).
struct MediaFoundation {
    HRESULT (WINAPI* startup)(ULONG, DWORD);
    HRESULT (WINAPI* shutdown)();
    HRESULT (WINAPI* createAttributes)(IMFAttributes**, UINT32);
    HRESULT (WINAPI* createMediaType)(IMFMediaType**);
    HRESULT (WINAPI* createReader)(LPCWSTR, IMFAttributes*, IMFSourceReader**);
    bool tried, ok;
};
static MediaFoundation g_mf = {};

static bool LoadMediaFoundation() {
    if (g_mf.tried) return g_mf.ok;
    g_mf.tried = true;
    HMODULE plat = LoadLibraryW(L"mfplat.dll"), rw = LoadLibraryW(L"mfreadwrite.dll");
    if (!plat || !rw) return false;
    g_mf.startup = (decltype(g_mf.startup))GetProcAddress(plat, "MFStartup");
    g_mf.shutdown = (decltype(g_mf.shutdown))GetProcAddress(plat, "MFShutdown");
    g_mf.createAttributes = (decltype(g_mf.createAttributes))GetProcAddress(plat, "MFCreateAttributes");
    g_mf.createMediaType = (decltype(g_mf.createMediaType))GetProcAddress(plat, "MFCreateMediaType");
    g_mf.createReader = (decltype(g_mf.createReader))GetProcAddress(rw, "MFCreateSourceReaderFromURL");
    g_mf.ok = g_mf.startup && g_mf.shutdown && g_mf.createAttributes && g_mf.createMediaType && g_mf.createReader;
    return g_mf.ok;
}

// A video (MP4, MOV, WMV, WebM where Windows can decode it): frames sampled at up to kMaxFps, first 15 seconds.
static BgImage* LoadVideo(IWICImagingFactory* factory, const wchar_t* path) {
    if (!LoadMediaFoundation()) { SetBgError("video decoding unavailable (Media Foundation)"); return nullptr; }
    if (FAILED(g_mf.startup(MF_VERSION, MFSTARTUP_LITE))) { SetBgError("video decoding unavailable"); return nullptr; }
    BgImage* image = nullptr;
    IMFAttributes* attrs = nullptr;
    IMFSourceReader* reader = nullptr;
    IMFMediaType* want = nullptr;
    IMFMediaType* got = nullptr;
    const DWORD stream = (DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM;
    UINT32 w = 0, h = 0;
    LONG stride = 0;
    LONGLONG duration = 0;
    PROPVARIANT dur;
    PropVariantInit(&dur);
    if (FAILED(g_mf.createAttributes(&attrs, 2)) || FAILED(attrs->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, TRUE)) ||
        FAILED(g_mf.createReader(path, attrs, &reader))) { SetBgError("couldn't open a video"); goto done; }
    reader->SetStreamSelection((DWORD)MF_SOURCE_READER_ALL_STREAMS, FALSE);
    reader->SetStreamSelection(stream, TRUE);
    if (FAILED(g_mf.createMediaType(&want)) || FAILED(want->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video)) ||
        FAILED(want->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32)) || FAILED(reader->SetCurrentMediaType(stream, nullptr, want)) ||
        FAILED(reader->GetCurrentMediaType(stream, &got)) || FAILED(MFGetAttributeSize(got, MF_MT_FRAME_SIZE, &w, &h)) || !w || !h) {
        SetBgError("couldn't decode a video (unsupported format?)");
        goto done;
    }
    if (w > 8192 || h > 8192) { SetBgError("a video is too large"); goto done; }
    {
        // "name.alpha.mp4": packed alpha, the color on the left half and its matte (grey) on the right half.
        const bool packed = wcsstr(path, L".alpha.") != nullptr || wcsstr(path, L".ALPHA.") != nullptr;
        const UINT32 ow = packed ? w / 2 : w;
        UINT32 s = 0;
        stride = SUCCEEDED(got->GetUINT32(MF_MT_DEFAULT_STRIDE, &s)) ? (LONG)s : (LONG)w * 4;
        if (SUCCEEDED(reader->GetPresentationAttribute((DWORD)MF_SOURCE_READER_MEDIASOURCE, MF_PD_DURATION, &dur)) && dur.vt == VT_UI8)
            duration = (LONGLONG)dur.uhVal.QuadPart;
        const LONGLONG limit = 15 * 10000000LL, step = 10000000LL / kMaxFps;
        LONGLONG span = duration > 0 && duration < limit ? duration : limit;
        int estimate = (int)(span / step) + 1;
        if (estimate > kMaxFrames) estimate = kMaxFrames;
        FrameSink sink = { factory };
        FrameSize((int)ow, (int)h, estimate, sink.w, sink.h);
        unsigned int* frame = (unsigned int*)malloc((size_t)w * h * 4);
        LONGLONG nextKeep = 0, lastKept = -1;
        while (frame && sink.count < kMaxFrames) {
            DWORD index = 0, flags = 0;
            LONGLONG ts = 0;
            IMFSample* sample = nullptr;
            if (FAILED(reader->ReadSample(stream, 0, &index, &flags, &ts, &sample))) break;
            if (flags & MF_SOURCE_READERF_ENDOFSTREAM) { if (sample) sample->Release(); break; }
            if (!sample) continue;
            if (ts > limit) { sample->Release(); break; }
            if (ts + step / 4 >= nextKeep) {
                IMFMediaBuffer* buffer = nullptr;
                IMF2DBuffer* buffer2d = nullptr;
                BYTE* data = nullptr;
                DWORD length = 0;
                LONG pitch = 0;
                bool locked2d = false, locked = false;
                // The decoder pads rows (to 16 or more pixels) when the width isn't a multiple of it: the buffer's own
                // pitch says how far apart rows really are. A 2D buffer gives it directly (top-down, from scan line 0).
                if (SUCCEEDED(sample->GetBufferByIndex(0, &buffer)) && SUCCEEDED(buffer->QueryInterface(__uuidof(IMF2DBuffer), (void**)&buffer2d)) &&
                    SUCCEEDED(buffer2d->Lock2D(&data, &pitch))) {
                    locked2d = true;
                    length = (DWORD)((pitch < 0 ? -pitch : pitch) * h);
                } else {
                    if (buffer2d) { buffer2d->Release(); buffer2d = nullptr; }
                    if (buffer) { buffer->Release(); buffer = nullptr; }
                    if (SUCCEEDED(sample->ConvertToContiguousBuffer(&buffer)) && SUCCEEDED(buffer->Lock(&data, nullptr, &length))) {
                        locked = true;
                        // No 2D buffer: the decoder's frame is padded to its macroblocks in both directions (a
                        // 1428x630 video comes as 1440x640), and the media type's stride doesn't say so. The real
                        // pitch is the padded width whose rows, times a padded height, make up the buffer exactly
                        // (each padded as is, or to 16, 32 or 64).
                        pitch = stride;
                        LONG absDefault = stride < 0 ? -stride : stride;
                        if ((size_t)absDefault * h != (size_t)length) {
                            const UINT32 heights[] = { h, (h + 15) & ~15u, (h + 31) & ~31u, (h + 63) & ~63u };
                            const UINT32 widths[] = { w, (w + 15) & ~15u, (w + 31) & ~31u, (w + 63) & ~63u };
                            // Widths outside: the least padding of the width wins (736x360 and 720x368 are the same
                            // size; decoders pad the height of a 720-wide frame, not its width).
                            bool found = false;
                            for (UINT32 ww : widths) {
                                for (UINT32 hh : heights)
                                    if ((size_t)ww * 4 * hh == (size_t)length) { pitch = (stride < 0 ? -1 : 1) * (LONG)ww * 4; found = true; break; }
                                if (found) break;
                            }
                        }
                    }
                }
                if (locked || locked2d) {
                    LONG absStride = pitch < 0 ? -pitch : pitch;
                    if ((size_t)length >= (size_t)absStride * h && absStride >= (LONG)w * 4) {
                        for (UINT32 y = 0; y < h; y++) {
                            // Lock2D: scan line 0 is the top row and the next is `pitch` bytes on (negative for a
                            // bottom-up image). A plain buffer with a negative stride is stored bottom-up.
                            const BYTE* row = locked2d ? data + (LONG_PTR)y * pitch
                                            : pitch < 0 ? data + (size_t)(h - 1 - y) * absStride : data + (size_t)y * absStride;
                            unsigned int* out = frame + (size_t)y * ow;
                            const unsigned int* in = (const unsigned int*)row;
                            if (!packed) {
                                for (UINT32 x = 0; x < w; x++) out[x] = in[x] | 0xFF000000u; // RGB32 is BGRX: opaque
                                continue;
                            }
                            for (UINT32 x = 0; x < ow; x++) {
                                unsigned int c = in[x], a = (in[ow + x] >> 8) & 255; // matte: its green channel
                                unsigned int b = (c & 255) * a / 255, g = ((c >> 8) & 255) * a / 255, r = ((c >> 16) & 255) * a / 255;
                                out[x] = (a << 24) | (r << 16) | (g << 8) | b; // premultiplied, as layers are drawn
                            }
                        }
                        // The previous frame lasts until this one.
                        if (lastKept >= 0 && sink.count > 0) sink.delays[sink.count - 1] = (int)((ts - lastKept) / 10000);
                        sink.Add(frame, (int)ow, (int)h, (int)(step / 10000));
                        lastKept = ts;
                        nextKeep = ts + step;
                    }
                    if (locked2d) buffer2d->Unlock2D();
                    else buffer->Unlock();
                }
                if (buffer2d) buffer2d->Release();
                if (buffer) buffer->Release();
            }
            sample->Release();
        }
        free(frame);
        // The last frame lasts as long as the one before it (there's no next frame to measure it by).
        if (sink.count > 1) sink.delays[sink.count - 1] = sink.delays[sink.count - 2];
        image = sink.Finish();
        if (!image) SetBgError("couldn't decode a video");
    }
done:
    PropVariantClear(&dur);
    if (got) got->Release();
    if (want) want->Release();
    if (reader) reader->Release();
    if (attrs) attrs->Release();
    g_mf.shutdown();
    return image;
}

static bool HasExtension(const wchar_t* path, const wchar_t* const* exts) {
    const wchar_t* dot = wcsrchr(path, L'.');
    if (!dot) return false;
    for (; *exts; exts++) if (_wcsicmp(dot, *exts) == 0) return true;
    return false;
}

static BgImage* DecodeImageFile(const wchar_t* path) {
    HRESULT co = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    static const wchar_t* const videoExts[] = { L".mp4", L".m4v", L".mov", L".wmv", L".avi", L".webm", L".mkv", nullptr };
    if (HasExtension(path, videoExts)) {
        IWICImagingFactory* vf = nullptr;
        static const GUID clsidWicV = { 0xcacaf262, 0x9370, 0x4615, { 0xa1, 0x3b, 0x9f, 0x55, 0x39, 0xda, 0x4c, 0x0a } };
        BgImage* video = nullptr;
        if (SUCCEEDED(CoCreateInstance(clsidWicV, nullptr, CLSCTX_INPROC_SERVER, __uuidof(IWICImagingFactory), (void**)&vf))) {
            video = LoadVideo(vf, path);
            vf->Release();
        } else SetBgError("image decoder unavailable");
        if (SUCCEEDED(co)) CoUninitialize();
        return video;
    }
    IWICImagingFactory* factory = nullptr;
    IWICBitmapDecoder* decoder = nullptr;
    IWICBitmapFrameDecode* frame = nullptr;
    IWICBitmapScaler* scaler = nullptr;
    IWICFormatConverter* converter = nullptr;
    BgImage* image = nullptr;
    // CLSID_WICImagingFactory {cacaf262-9370-4615-a13b-9f5539da4c0a}
    static const GUID clsidWic = { 0xcacaf262, 0x9370, 0x4615, { 0xa1, 0x3b, 0x9f, 0x55, 0x39, 0xda, 0x4c, 0x0a } };
    UINT w = 0, h = 0;
    IWICBitmapSource* source = nullptr;
    if (FAILED(CoCreateInstance(clsidWic, nullptr, CLSCTX_INPROC_SERVER, __uuidof(IWICImagingFactory), (void**)&factory))) { SetBgError("image decoder unavailable"); goto done; }
    if (FAILED(factory->CreateDecoderFromFilename(path, nullptr, GENERIC_READ, WICDecodeMetadataCacheOnDemand, &decoder))) { SetBgError("couldn't open an image"); goto done; }
    {
        GUID container = {};
        UINT frameCount = 0;
        if (SUCCEEDED(decoder->GetContainerFormat(&container)) && container == GUID_ContainerFormatGif &&
            SUCCEEDED(decoder->GetFrameCount(&frameCount)) && frameCount > 1) {
            image = LoadGif(factory, decoder);
            if (image) goto done;
        }
    }
    if (FAILED(decoder->GetFrame(0, &frame)) || FAILED(frame->GetSize(&w, &h)) || !w || !h) { SetBgError("couldn't read an image"); goto done; }
    // A giant image (or a tiny file claiming giant dimensions) would take ages to scale on AE's thread: refuse
    // it before decoding anything. The app sends nothing over 8192 a side.
    if (w > 20000 || h > 20000 || (unsigned long long)w * h > 200000000ull) { SetBgError("an image is too large"); goto done; }
    source = frame;
    if (w > 3840 || h > 3840) { // plenty for a background, and keeps uploads small
        double k = 3840.0 / (w > h ? w : h);
        UINT sw = (UINT)(w * k), sh = (UINT)(h * k);
        if (SUCCEEDED(factory->CreateBitmapScaler(&scaler)) && SUCCEEDED(scaler->Initialize(frame, sw, sh, WICBitmapInterpolationModeFant))) {
            source = scaler;
            w = sw;
            h = sh;
        }
    }
    if (FAILED(factory->CreateFormatConverter(&converter)) ||
        FAILED(converter->Initialize(source, GUID_WICPixelFormat32bppPBGRA, WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom))) {
        SetBgError("couldn't convert an image");
        goto done;
    }
    image = (BgImage*)calloc(1, sizeof(BgImage));
    if (image) image->pixels = (unsigned int*)malloc((size_t)w * h * 4);
    if (!image || !image->pixels || FAILED(converter->CopyPixels(nullptr, w * 4, w * h * 4, (BYTE*)image->pixels))) {
        if (image) free(image->pixels);
        free(image);
        image = nullptr;
        SetBgError("couldn't decode an image");
        goto done;
    }
    image->w = (int)w;
    image->h = (int)h;
    image->frames = 1;
    image->generation = InterlockedIncrement(&g_bgGeneration);
done:
    if (converter) converter->Release();
    if (scaler) scaler->Release();
    if (frame) frame->Release();
    if (decoder) decoder->Release();
    if (factory) factory->Release();
    if (SUCCEEDED(co)) CoUninitialize();
    return image;
}

// ---- Loop cache
// Decoding a loop takes seconds (every frame of a video comes through Media Foundation and is scaled), on After
// Effects' own thread, at every start and at every live push. So a loop's decoded frames are kept beside the
// library, in ...\AeThemeStudio\loops\<hash>.frames, and read back from there. The hash covers the file's path,
// size and time (an edited file is decoded again) and the frame budget. Caches not used for a week are deleted
// whenever a new one is written.
struct LoopHeader { unsigned int magic; int w, h, frames; };
static const unsigned int kLoopMagic = 0x314C4541; // "AEL1"

static bool LoopCachePath(const wchar_t* path, wchar_t (&file)[MAX_PATH * 2]) {
    WIN32_FILE_ATTRIBUTE_DATA info;
    HMODULE self = nullptr;
    wchar_t dir[MAX_PATH * 2];
    if (!GetFileAttributesExW(path, GetFileExInfoStandard, &info) ||
        !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)&g_bgError, &self) ||
        !GetModuleFileNameW(self, dir, MAX_PATH * 2 - 1)) return false;
    // ...\AeThemeStudio\native\AeInterfaceTint-<hash>.dll -> ...\AeThemeStudio
    for (int up = 0; up < 2; up++) {
        wchar_t* slash = wcsrchr(dir, L'\\');
        if (!slash) return false;
        *slash = 0;
    }
    unsigned long long hash = 14695981039346656037ull; // FNV-1a
    auto mix = [&hash](const void* data, size_t n) { for (size_t i = 0; i < n; i++) hash = (hash ^ ((const unsigned char*)data)[i]) * 1099511628211ull; };
    const unsigned long long facts[] = { info.nFileSizeLow, info.nFileSizeHigh, info.ftLastWriteTime.dwLowDateTime, info.ftLastWriteTime.dwHighDateTime,
                                         kMaxFrames, kMaxFps, kMaxFrameSide, kAnimBudget };
    mix(path, wcslen(path) * sizeof(wchar_t));
    mix(facts, sizeof facts);
    return _snwprintf_s(file, _TRUNCATE, L"%s\\loops\\%016llx.frames", dir, hash) > 0;
}

static BgImage* ReadLoopCache(const wchar_t* file) {
    FILE* f = nullptr;
    if (_wfopen_s(&f, file, L"rb") != 0 || !f) return nullptr;
    LoopHeader head = {};
    BgImage* image = nullptr;
    bool ok = false;
    // Nothing in the file is taken on trust: sizes a decoded loop can have, and a file exactly as long as they say.
    if (fread(&head, sizeof head, 1, f) == 1 && head.magic == kLoopMagic && head.w > 0 && head.h > 0 && head.w <= 8192 && head.h <= 8192 &&
        head.frames > 1 && head.frames <= kMaxFrames) {
        const size_t delays = (size_t)head.frames * sizeof(int), pixels = (size_t)head.w * head.h * 4 * head.frames;
        if (pixels <= 2 * kAnimBudget && _filelengthi64(_fileno(f)) == (long long)(sizeof head + delays + pixels) &&
            (image = (BgImage*)calloc(1, sizeof(BgImage))) != nullptr) {
            image->delays = (int*)malloc(delays);
            image->pixels = (unsigned int*)malloc(pixels);
            ok = image->delays && image->pixels && fread(image->delays, 1, delays, f) == delays && fread(image->pixels, 1, pixels, f) == pixels;
            for (int i = 0; ok && i < head.frames; i++) {
                ok = image->delays[i] > 0 && image->delays[i] <= 600000;
                image->totalMs += image->delays[i];
            }
        }
    }
    fclose(f);
    if (!ok) { FreeImage(image); return nullptr; }
    image->w = head.w;
    image->h = head.h;
    image->frames = head.frames;
    image->generation = InterlockedIncrement(&g_bgGeneration);
    _wutime(file, nullptr); // used now: a cache is cleaned up a week after its last use
    return image;
}

static void WriteLoopCache(const wchar_t* file, const BgImage* image) {
    wchar_t dir[MAX_PATH * 2], other[MAX_PATH * 2 + 300];
    wcsncpy_s(dir, file, _TRUNCATE);
    wchar_t* slash = wcsrchr(dir, L'\\');
    if (!slash) return;
    *slash = 0;
    CreateDirectoryW(dir, nullptr);

    FILETIME now;
    GetSystemTimeAsFileTime(&now);
    const ULONGLONG cutoff = (((ULONGLONG)now.dwHighDateTime << 32) | now.dwLowDateTime) - 7ull * 24 * 3600 * 10000000ull;
    WIN32_FIND_DATAW found = {};
    HANDLE find = _snwprintf_s(other, _TRUNCATE, L"%s\\*", dir) > 0 ? FindFirstFileW(other, &found) : INVALID_HANDLE_VALUE;
    if (find != INVALID_HANDLE_VALUE) {
        do {
            const ULONGLONG used = ((ULONGLONG)found.ftLastWriteTime.dwHighDateTime << 32) | found.ftLastWriteTime.dwLowDateTime;
            if (!(found.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) && used < cutoff &&
                _snwprintf_s(other, _TRUNCATE, L"%s\\%s", dir, found.cFileName) > 0) DeleteFileW(other);
        } while (FindNextFileW(find, &found));
        FindClose(find);
    }

    // Written under a name of its own, then swapped in whole: another After Effects may be reading the same loop.
    FILE* f = nullptr;
    if (_snwprintf_s(other, _TRUNCATE, L"%s.%lu.tmp", file, GetCurrentProcessId()) <= 0 || _wfopen_s(&f, other, L"wb") != 0 || !f) return;
    const LoopHeader head = { kLoopMagic, image->w, image->h, image->frames };
    const size_t pixels = (size_t)image->w * image->h * 4 * image->frames;
    bool ok = fwrite(&head, sizeof head, 1, f) == 1 && fwrite(image->delays, sizeof(int), image->frames, f) == (size_t)image->frames &&
              fwrite(image->pixels, 1, pixels, f) == pixels;
    ok = fclose(f) == 0 && ok;
    if (!ok || !MoveFileExW(other, file, MOVEFILE_REPLACE_EXISTING)) DeleteFileW(other);
}

// A layer's picture from its file; a loop that was decoded before comes from its cache.
static BgImage* LoadImageFile(const wchar_t* path) {
    wchar_t cache[MAX_PATH * 2];
    const bool cacheable = LoopCachePath(path, cache);
    BgImage* image = cacheable ? ReadLoopCache(cache) : nullptr;
    if (image) return image;
    image = DecodeImageFile(path);
    if (cacheable && IsAnimated(image)) WriteLoopCache(cache, image);
    return image;
}

static void FreeLayerSet(LayerSet* set) {
    if (!set) return;
    for (int i = 0; i < set->count; i++)
        FreeImage(set->layers[i].image);
    free(set);
}

// The current set with a reference taken (null if none). Pair with ReleaseLayers.
static LayerSet* AcquireLayers() {
    AcquireSRWLockShared(&g_layersLock);
    LayerSet* set = g_layers;
    if (set) InterlockedIncrement(&set->refs);
    ReleaseSRWLockShared(&g_layersLock);
    return set;
}

static void ReleaseLayers(LayerSet* set) {
    if (set && InterlockedDecrement(&set->refs) == 0) FreeLayerSet(set);
}

static void PublishLayers(LayerSet* next) {
    if (next) next->refs = 1; // the published reference
    AcquireSRWLockExclusive(&g_layersLock);
    LayerSet* previous = g_layers;
    g_layers = next;
    ReleaseSRWLockExclusive(&g_layersLock);
    ReleaseLayers(previous); // freed now, or by the last painter still drawing it
}

static int LayerCount() {
    LayerSet* set = AcquireLayers();
    int n = set ? set->count : 0;
    ReleaseLayers(set);
    return n;
}

static bool HasLayers(int target) {
    LayerSet* set = AcquireLayers();
    bool found = false;
    for (int i = 0; set && i < set->count && !found; i++)
        found = target < 0 ? set->layers[i].target != kTargetViewer : set->layers[i].target == target;
    ReleaseLayers(set);
    return found;
}

// Where a layer's image goes inside an area of size (aw, ah): center, scale factor (image pixels -> area
// units), and rotation in radians. k is 0 when the area or image has no size: callers skip the layer then.
struct Placement { float cx, cy, k, angle; };
static Placement Place(const Layer& l, float aw, float ah) {
    if (!(aw > 0) || !(ah > 0) || l.image->w <= 0 || l.image->h <= 0) return { 0, 0, 0, 0 };
    float cover = aw / l.image->w > ah / l.image->h ? aw / l.image->w : ah / l.image->h;
    float k = cover * (l.scale > 0.01f ? l.scale : 0.01f);
    return { l.x * aw, l.y * ah, std::isfinite(k) ? k : 0, l.rotation * 3.14159265f / 180.0f };
}

// ---- Which panel is being painted

static __declspec(thread) HWND t_paintHwnd = nullptr;
using BeginPaintFn = HDC(WINAPI*)(HWND, PAINTSTRUCT*);
using EndPaintFn = BOOL(WINAPI*)(HWND, const PAINTSTRUCT*);
static BeginPaintFn g_origBeginPaint = nullptr;
static EndPaintFn g_origEndPaint = nullptr;
static HDC WINAPI HookedBeginPaint(HWND hwnd, PAINTSTRUCT* ps) { t_paintHwnd = hwnd; return g_origBeginPaint(hwnd, ps); }
static BOOL WINAPI HookedEndPaint(HWND hwnd, const PAINTSTRUCT* ps) { if (t_paintHwnd == hwnd) t_paintHwnd = nullptr; return g_origEndPaint(hwnd, ps); }
static HWND g_mainRoot = nullptr; // AE's main window, learned from painting

// The greys AE paints panel backgrounds with; image layers are drawn right after them. Panels use #323232,
// the timeline's empty track area #393939. Settable (panelKeys export) for other AE builds or brightness.
static volatile unsigned int g_panelKeys[8] = { 0x323232FF, 0x393939FF };
static bool IsPanelBackground(unsigned int key) {
    for (unsigned int k : g_panelKeys) if (k && k == key) return true;
    return false;
}

// Diagnostics (paintLog export): the last panel-background fills, to see how a panel is painted.
struct PaintLogEntry { int source; unsigned int key; float l, t, r, b; HWND hwnd; float sw, sh; };
static PaintLogEntry g_paintLog[256];
static volatile LONG g_paintLogNext = 0;
static void LogPaint(int source, unsigned int key, float l, float t, float r, float b, HWND hwnd, float sw, float sh) {
    LONG i = InterlockedIncrement(&g_paintLogNext) & 255;
    g_paintLog[i] = { source, key, l, t, r, b, hwnd, sw, sh };
}
static bool TabName(HWND hwnd, wchar_t* out, int size); // a panel's active tab name (see HookedDrawString)

// The first non-empty title of the window or its ancestors below the top-level window (panel names).
static void PanelTitle(HWND hwnd, wchar_t* out, int size) {
    out[0] = 0;
    HWND root = GetAncestor(hwnd, GA_ROOT);
    for (HWND w = hwnd; w && w != root; w = GetParent(w))
        if (GetWindowTextW(w, out, size) > 0) return;
}

// Diagnostics: windows seen painting panel backgrounds (panels() export).
struct PaintedWindow { HWND hwnd; RECT rect; };
static PaintedWindow g_painted[64];
static void NotePainted(HWND hwnd, HWND root) {
    RECT r = {};
    GetWindowRect(hwnd, &r);
    RECT rr = {};
    GetWindowRect(root, &rr);
    OffsetRect(&r, -rr.left, -rr.top);
    for (auto& p : g_painted)
        if (p.hwnd == hwnd) { p.rect = r; return; }
    // A free slot, or one whose window is gone (switching workspaces closes panels).
    for (auto& p : g_painted)
        if (!p.hwnd || !IsWindow(p.hwnd)) { p.hwnd = hwnd; p.rect = r; return; }
}

// Case-insensitive "contains" (panel names).
static bool ContainsNoCase(const wchar_t* text, const wchar_t* part) {
    size_t n = wcslen(part);
    if (!n) return false;
    for (; *text; text++) if (_wcsnicmp(text, part, n) == 0) return true;
    return false;
}

// ---- The Timeline
// The Timeline's tab carries the open comp's name, so it can't be found by name. It's the panel that paints its
// empty track area in a grey of its own (#393939): windows seen painting it are remembered, with their parents up
// to (not including) the panel frame, so other tabs in the same frame (Render Queue) don't count. "Timeline" as a
// layer's panel name matches them, and a tab named "(none)" (the Timeline with no comp open).
static const unsigned int kTimelineKey = 0x393939FF;
static HWND g_timelineWindows[32];
static bool IsNamedFrame(HWND hwnd); // see g_frameNames

static void NoteTimeline(HWND hwnd) {
    if (!hwnd) return;
    HWND root = GetAncestor(hwnd, GA_ROOT);
    HWND frame = nullptr;
    HWND w = hwnd;
    for (int up = 0; w && w != root && up < 4; up++, w = GetParent(w))
        if (IsNamedFrame(w)) frame = w;
    w = hwnd;
    for (int up = 0; w && w != root && w != frame && up < 4; up++, w = GetParent(w)) {
        int free = -1;
        bool known = false;
        for (int i = 0; i < 32; i++) {
            if (g_timelineWindows[i] == w) { known = true; break; }
            if (free < 0 && (!g_timelineWindows[i] || !IsWindow(g_timelineWindows[i]))) free = i;
        }
        if (!known && free >= 0) g_timelineWindows[free] = w;
    }
}

static bool IsTimeline(HWND hwnd) {
    HWND root = hwnd ? GetAncestor(hwnd, GA_ROOT) : nullptr;
    for (int up = 0; hwnd && hwnd != root && up < 4; up++, hwnd = GetParent(hwnd))
        for (HWND t : g_timelineWindows)
            if (t == hwnd) return true;
    return false;
}

// Does a panel-target layer (its panel name) belong in the panel being painted (window, active tab name)?
static bool PanelMatches(HWND hwnd, const wchar_t* title, const wchar_t* name) {
    if (_wcsicmp(name, L"Timeline") == 0)
        return IsTimeline(hwnd) || (title[0] && _wcsicmp(title, L"(none)") == 0) || (title[0] && ContainsNoCase(title, name));
    return title[0] && ContainsNoCase(title, name);
}

// ---- Panels (Direct2D)

struct PanelBitmap { ID2D1Device* device; ID2D1Bitmap* bitmap; LONG generation; int frame; };

// Windows that drew an animated layer: the animation thread asks them to repaint on every tick.
static HWND g_animWindows[64];
static void NoteAnimated(HWND hwnd) {
    if (!hwnd) return;
    int free = -1;
    for (int i = 0; i < 64; i++) {
        if (g_animWindows[i] == hwnd) return;
        if (free < 0 && (!g_animWindows[i] || !IsWindow(g_animWindows[i]))) free = i;
    }
    if (free >= 0) g_animWindows[free] = hwnd;
}
static PanelBitmap g_panelBitmaps[32];
static volatile LONG g_panelBitmapNext = 0;
using GetDeviceContextFn = void** (*)(const void* self, void** out);
static GetDeviceContextFn g_getDeviceContext = nullptr;

// When a new layer set is first painted: release every cached bitmap whose image isn't in it. Without this, a
// live push leaves the previous theme's GPU bitmaps (up to ~59 MB each) cached until their slot comes round again.
// UI thread only, like the cache itself; Direct2D keeps its own reference to anything still queued for drawing.
static LONG g_bitmapsSetGeneration = 0;
static void EvictStaleBitmaps(const LayerSet* set) {
    if (set->generation == g_bitmapsSetGeneration) return;
    g_bitmapsSetGeneration = set->generation;
    for (auto& e : g_panelBitmaps) {
        if (!e.bitmap) continue;
        bool used = false;
        for (int i = 0; i < set->count && !used; i++)
            used = set->layers[i].image && set->layers[i].image->generation == e.generation;
        if (used) continue;
        e.bitmap->Release();
        if (e.device) e.device->Release();
        e = {};
    }
}

// The image's bitmap on this device, showing `frame` (an animated image keeps one bitmap and has the frame's
// pixels copied into it when the frame changes).
static ID2D1Bitmap* PanelBitmapFor(ID2D1DeviceContext* ctx, const BgImage* image, int frame = 0) {
    ID2D1Device* device = nullptr;
    ctx->GetDevice(&device);
    if (!device) return nullptr;
    for (auto& e : g_panelBitmaps)
        if (e.device == device && e.generation == image->generation && e.bitmap) {
            device->Release();
            if (e.frame != frame && SUCCEEDED(e.bitmap->CopyFromMemory(nullptr, FramePixels(image, frame), image->w * 4))) e.frame = frame;
            return e.bitmap;
        }
    D2D1_BITMAP_PROPERTIES props = { { DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED }, 96, 96 };
    ID2D1Bitmap* bitmap = nullptr;
    if (FAILED(ctx->CreateBitmap(D2D1::SizeU(image->w, image->h), FramePixels(image, frame), image->w * 4, &props, &bitmap)) || !bitmap) {
        device->Release();
        return nullptr;
    }
    // PaintRect runs on AE's UI thread only, so the cache needs no lock; the device reference is kept so its
    // address can't be reused by another device while cached.
    PanelBitmap& slot = g_panelBitmaps[InterlockedIncrement(&g_panelBitmapNext) & 31];
    if (slot.bitmap) slot.bitmap->Release();
    if (slot.device) slot.device->Release();
    slot = { device, bitmap, image->generation, frame };
    return bitmap;
}

// dvacore::geom::RectT<float>: origin and size (a timeline track area logged as [543,68,1180,315] is
// 543..1723 wide, the 17-px scrollbar as [1730,0,17,401]).
struct RectF { float x, y, width, height; };

// After a panel-grey PaintRect: every panel layer over it, clipped to the painted rect (in the surface's current
// coordinates, or in device pixels when deviceRect).
static void DrawPanelLayersWith(LayerSet* set, void* surface, const void* rect, bool deviceRect);

static void DrawPanelLayers(void* surface, const void* rect, bool deviceRect = false) {
    if (!g_getDeviceContext) return;
    LayerSet* set = AcquireLayers();
    if (set) DrawPanelLayersWith(set, surface, rect, deviceRect);
    ReleaseLayers(set);
}

// A modal dialog of AE's (Preferences, Composition Settings, Render Settings): while it's up, its owner, AE's main
// window, takes no input. Dialogs paint the same panel grey, but a wallpaper behind a form's fields and labels
// only makes them harder to read, so they get the theme's colors and no images.
static bool IsModalDialog(HWND hwnd) {
    if (!hwnd || !IsWindow(hwnd)) return false;
    HWND top = GetAncestor(hwnd, GA_ROOT);
    HWND owner = top ? GetWindow(top, GW_OWNER) : nullptr;
    return owner && !IsWindowEnabled(owner);
}

static void DrawPanelLayersWith(LayerSet* set, void* surface, const void* rect, bool deviceRect) {
    if (IsModalDialog(t_paintHwnd)) return;
    EvictStaleBitmaps(set);
    ID2D1DeviceContext* ctx = nullptr;
    __try { g_getDeviceContext(surface, (void**)&ctx); }
    __except (EXCEPTION_EXECUTE_HANDLER) { ctx = nullptr; }
    if (!ctx) return;

    D2D1_SIZE_F size = ctx->GetSize();
    float dpiX = 96, dpiY = 96;
    ctx->GetDpi(&dpiX, &dpiY);
    float toDipX = 96.0f / (dpiX > 0 ? dpiX : 96), toDipY = 96.0f / (dpiY > 0 ? dpiY : 96);

    // The whole window, and where this panel sits in it (DIPs). Without a known window: the surface itself.
    HWND hwnd = t_paintHwnd;
    float winW = size.width, winH = size.height, offX = 0, offY = 0;
    wchar_t title[128] = L"";
    if (hwnd && IsWindow(hwnd)) {
        HWND root = GetAncestor(hwnd, GA_ROOT);
        g_mainRoot = root;
        NotePainted(hwnd, root);
        RECT rc;
        POINT p0 = { 0, 0 }, r0 = { 0, 0 };
        if (GetClientRect(root, &rc) && ClientToScreen(hwnd, &p0) && ClientToScreen(root, &r0)) {
            winW = rc.right * toDipX;
            winH = rc.bottom * toDipY;
            offX = (p0.x - r0.x) * toDipX;
            offY = (p0.y - r0.y) * toDipY;
        }
        for (int i = 0; i < set->count; i++)
            if (set->layers[i].target == kTargetPanel) { TabName(hwnd, title, 128); break; }
    }

    // A panel is several windows (its header, its list, its bottom bar...), each painted on its own. Panel and
    // every-panel pictures are fitted to the whole panel (the window that draws its tab label) and each of its
    // windows draws its own part, so a panel shows one picture, not a copy squeezed into every part.
    float panelW = size.width, panelH = size.height, panelX = 0, panelY = 0;
    if (hwnd && IsWindow(hwnd)) {
        HWND root = GetAncestor(hwnd, GA_ROOT), frame = nullptr;
        int up = 0;
        for (HWND w = hwnd; w && w != root && !frame && up < 8; w = GetParent(w), up++)
            if (IsNamedFrame(w)) frame = w;
        RECT fr;
        POINT f0 = { 0, 0 }, p0 = { 0, 0 };
        if (frame && GetClientRect(frame, &fr) && fr.right > 0 && fr.bottom > 0 && ClientToScreen(frame, &f0) && ClientToScreen(hwnd, &p0)) {
            panelW = fr.right * toDipX;
            panelH = fr.bottom * toDipY;
            panelX = (p0.x - f0.x) * toDipX;
            panelY = (p0.y - f0.y) * toDipY;
        }
    }

    const RectF& r = *(const RectF*)rect;
    D2D1_MATRIX_3X2_F saved;
    ctx->GetTransform(&saved);
    if (deviceRect) {
        ctx->SetTransform(D2D1::Matrix3x2F::Identity());
        ctx->PushAxisAlignedClip(D2D1::RectF(r.x * toDipX, r.y * toDipY, (r.x + r.width) * toDipX, (r.y + r.height) * toDipY), D2D1_ANTIALIAS_MODE_ALIASED);
    } else {
        ctx->PushAxisAlignedClip(D2D1::RectF(r.x, r.y, r.x + r.width, r.y + r.height), D2D1_ANTIALIAS_MODE_ALIASED);
    }
    for (int i = 0; i < set->count; i++) {
        const Layer& l = set->layers[i];
        if (l.target == kTargetViewer || !l.image || l.opacity <= 0) continue;
        if (l.target == kTargetPanel && !PanelMatches(hwnd, title, l.panel)) continue;
        ID2D1Bitmap* bitmap = PanelBitmapFor(ctx, l.image, FrameNow(l.image));
        if (!bitmap) continue;
        if (IsAnimated(l.image)) NoteAnimated(hwnd);
        bool window = l.target == kTargetWindow;
        Placement p = Place(l, window ? winW : panelW, window ? winH : panelH);
        if (!(p.k > 0)) continue;
        float cx = p.cx - (window ? offX : panelX), cy = p.cy - (window ? offY : panelY);
        float hw = l.image->w * p.k / 2, hh = l.image->h * p.k / 2;
        // Rotation about (cx, cy), clockwise for positive degrees (y down), same as the viewer's math.
        float c = cosf(p.angle), s = sinf(p.angle);
        D2D1_MATRIX_3X2_F m = { c, s, -s, c, cx - cx * c + cy * s, cy - cx * s - cy * c };
        ctx->SetTransform(m);
        ctx->DrawBitmap(bitmap, D2D1::RectF(cx - hw, cy - hh, cx + hw, cy + hh), l.opacity, D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, nullptr);
    }
    ctx->SetTransform(saved);
    ctx->PopAxisAlignedClip();
    ctx->Release();
}

// ---- Viewer (GPU frame)

using CUresult = int;
using CUcontext = void*;
using CUdeviceptr = unsigned long long;
struct CudaMemcpy2D {
    size_t srcXInBytes, srcY; int srcMemoryType; const void* srcHost; CUdeviceptr srcDevice; void* srcArray; size_t srcPitch;
    size_t dstXInBytes, dstY; int dstMemoryType; void* dstHost; CUdeviceptr dstDevice; void* dstArray; size_t dstPitch;
    size_t WidthInBytes, Height;
};
struct Cuda {
    CUresult (*pointerGetAttribute)(void* data, int attribute, CUdeviceptr ptr);
    CUresult (*ctxPush)(CUcontext);
    CUresult (*ctxPop)(CUcontext*);
    CUresult (*ctxSynchronize)();
    CUresult (*memcpy2D)(const CudaMemcpy2D*);
    bool loaded, failed;
};
static Cuda g_cuda = {};

static bool LoadCuda() {
    if (g_cuda.loaded) return true;
    if (g_cuda.failed) return false;
    HMODULE m = GetModuleHandleW(L"nvcuda.dll");
    if (m) {
        g_cuda.pointerGetAttribute = (decltype(g_cuda.pointerGetAttribute))GetProcAddress(m, "cuPointerGetAttribute");
        g_cuda.ctxPush = (decltype(g_cuda.ctxPush))GetProcAddress(m, "cuCtxPushCurrent_v2");
        g_cuda.ctxPop = (decltype(g_cuda.ctxPop))GetProcAddress(m, "cuCtxPopCurrent_v2");
        g_cuda.ctxSynchronize = (decltype(g_cuda.ctxSynchronize))GetProcAddress(m, "cuCtxSynchronize");
        g_cuda.memcpy2D = (decltype(g_cuda.memcpy2D))GetProcAddress(m, "cuMemcpy2D_v2");
    }
    g_cuda.loaded = m && g_cuda.pointerGetAttribute && g_cuda.ctxPush && g_cuda.ctxPop && g_cuda.ctxSynchronize && g_cuda.memcpy2D;
    g_cuda.failed = !g_cuda.loaded;
    return g_cuda.loaded;
}

// Finds the viewer's window (client size w x h, inside AE's main window) to place window-wide layers in it.
struct ViewerSearch { int w, h; HWND found; };
static BOOL CALLBACK FindViewerWindow(HWND hwnd, LPARAM param) {
    auto s = (ViewerSearch*)param;
    RECT rc;
    if (IsWindowVisible(hwnd) && GetClientRect(hwnd, &rc) && rc.right == s->w && rc.bottom == s->h) { s->found = hwnd; return FALSE; }
    return TRUE;
}

static bool ViewerOffset(int w, int h, float& offX, float& offY, float& winW, float& winH) {
    HWND root = g_mainRoot;
    if (!root || !IsWindow(root)) return false;
    ViewerSearch s = { w, h, nullptr };
    EnumChildWindows(root, &FindViewerWindow, (LPARAM)&s);
    if (!s.found) return false;
    RECT rc;
    POINT p0 = { 0, 0 }, r0 = { 0, 0 };
    if (!GetClientRect(root, &rc) || !ClientToScreen(s.found, &p0) || !ClientToScreen(root, &r0)) return false;
    offX = (float)(p0.x - r0.x);
    offY = (float)(p0.y - r0.y);
    winW = (float)rc.right;
    winH = (float)rc.bottom;
    return true;
}

// Bilinear sample of a premultiplied BGRA8 image at (sx, sy) in image pixels; false outside the image.
static bool Sample(const BgImage* image, const unsigned int* pixels, float sx, float sy, float out[4]) {
    if (sx < -0.5f || sy < -0.5f || sx > image->w - 0.5f || sy > image->h - 0.5f) return false;
    float fx = sx - 0.5f, fy = sy - 0.5f;
    int x0 = (int)floorf(fx), y0 = (int)floorf(fy);
    float tx = fx - x0, ty = fy - y0;
    auto px = [&](int x, int y) {
        x = x < 0 ? 0 : x >= image->w ? image->w - 1 : x;
        y = y < 0 ? 0 : y >= image->h ? image->h - 1 : y;
        return pixels[(size_t)y * image->w + x];
    };
    unsigned int a = px(x0, y0), b = px(x0 + 1, y0), c = px(x0, y0 + 1), d = px(x0 + 1, y0 + 1);
    for (int ch = 0; ch < 4; ch++) {
        int s = ch * 8;
        float top = ((a >> s) & 255) * (1 - tx) + ((b >> s) & 255) * tx;
        float bottom = ((c >> s) & 255) * (1 - tx) + ((d >> s) & 255) * tx;
        out[ch] = (top * (1 - ty) + bottom * ty) / 255.0f; // B, G, R, A (premultiplied)
    }
    return true;
}

// The viewer's pixels: the fill color with the viewer layers (and the window layers' slice) composited over
// it, float BGRA. Cached until the size, color, layers or the viewer's position change.
// With animated layers, `below` keeps everything under the first animated layer; each new frame starts from it
// and composites only the layers from there up, each only over the part of the viewer it covers.
struct ViewerBuffer { float* pixels; float* below; int w, h; LONG generation; float color[4]; float offX, offY, winW, winH; int firstAnimated; unsigned long long frameKey; };
static ViewerBuffer g_viewerBuffer = {}; // guarded by g_viewerLock, held from compositing through the copy
static SRWLOCK g_viewerLock = SRWLOCK_INIT;
static HWND g_viewerHwnd = nullptr; // the viewer's window, once found (for animation repaints)

// One layer over the viewer pixels (only where it lands).
static void CompositeLayer(float* pixels, int w, int h, const Layer& l, bool window, float ox, float oy, float winW, float winH) {
    Placement p = Place(l, window ? winW : (float)w, window ? winH : (float)h);
    if (!(p.k > 0)) return;
    const unsigned int* frame = FramePixels(l.image, FrameNow(l.image));
    float cosA = cosf(-p.angle), sinA = sinf(-p.angle);
    // The layer's bounds in viewer pixels: its rotated corners.
    float hw = l.image->w * p.k / 2, hh = l.image->h * p.k / 2, ca = fabsf(cosf(p.angle)), sa = fabsf(sinf(p.angle));
    float ex = hw * ca + hh * sa, ey = hw * sa + hh * ca;
    int x0 = (int)floorf(p.cx - ox - ex) - 1, x1 = (int)ceilf(p.cx - ox + ex) + 1;
    int y0 = (int)floorf(p.cy - oy - ey) - 1, y1 = (int)ceilf(p.cy - oy + ey) + 1;
    if (x0 < 0) x0 = 0;
    if (y0 < 0) y0 = 0;
    if (x1 > w) x1 = w;
    if (y1 > h) y1 = h;
    for (int y = y0; y < y1; y++) {
        float* row = pixels + (size_t)y * w * 4;
        for (int x = x0; x < x1; x++) {
            // Viewer pixel -> area -> unrotate around the layer center -> image pixel.
            float dx = x + 0.5f + ox - p.cx, dy = y + 0.5f + oy - p.cy;
            float ux = dx * cosA - dy * sinA, uy = dx * sinA + dy * cosA;
            float s[4];
            if (!Sample(l.image, frame, ux / p.k + l.image->w / 2.0f, uy / p.k + l.image->h / 2.0f, s)) continue;
            float a = s[3] * l.opacity;
            row[x * 4 + 0] = s[0] * l.opacity + row[x * 4 + 0] * (1 - a);
            row[x * 4 + 1] = s[1] * l.opacity + row[x * 4 + 1] * (1 - a);
            row[x * 4 + 2] = s[2] * l.opacity + row[x * 4 + 2] * (1 - a);
        }
    }
}

static const float* ViewerPixels(LayerSet* set, int w, int h, const float bgra[4]) {
    float offX = 0, offY = 0, winW = 0, winH = 0;
    bool windowKnown = false;
    for (int i = 0; i < set->count && !windowKnown; i++)
        if (set->layers[i].target == kTargetWindow) windowKnown = ViewerOffset(w, h, offX, offY, winW, winH);
    auto shown = [&](const Layer& l) {
        return l.image && l.opacity > 0 && (l.target == kTargetViewer || (l.target == kTargetWindow && windowKnown));
    };
    int firstAnimated = -1;
    unsigned long long frameKey = 0;
    for (int i = 0; i < set->count; i++) {
        const Layer& l = set->layers[i];
        if (!shown(l) || !IsAnimated(l.image)) continue;
        if (firstAnimated < 0) firstAnimated = i;
        frameKey = frameKey * 1000003ull + (unsigned long long)FrameNow(l.image) + 1;
    }
    ViewerBuffer& b = g_viewerBuffer;
    bool same = b.pixels && b.w == w && b.h == h && b.generation == set->generation && memcmp(b.color, bgra, sizeof b.color) == 0 &&
        b.offX == offX && b.offY == offY && b.winW == winW && b.winH == winH;
    if (same && b.frameKey == frameKey) return b.pixels;

    if (!same) {
        float* pixels = (float*)realloc(b.pixels, (size_t)w * h * 16);
        if (!pixels) return nullptr;
        b.pixels = pixels;
        for (size_t i = 0; i < (size_t)w * h; i++) {
            pixels[i * 4 + 0] = bgra[0];
            pixels[i * 4 + 1] = bgra[1];
            pixels[i * 4 + 2] = bgra[2];
            pixels[i * 4 + 3] = 1.0f;
        }
        int stop = firstAnimated >= 0 ? firstAnimated : set->count;
        for (int li = 0; li < stop; li++)
            if (shown(set->layers[li]))
                CompositeLayer(pixels, w, h, set->layers[li], set->layers[li].target == kTargetWindow, set->layers[li].target == kTargetWindow ? offX : 0,
                    set->layers[li].target == kTargetWindow ? offY : 0, winW, winH);
        free(b.below);
        b.below = nullptr;
        if (firstAnimated >= 0) {
            b.below = (float*)malloc((size_t)w * h * 16);
            if (b.below) memcpy(b.below, pixels, (size_t)w * h * 16);
        }
        b.w = w;
        b.h = h;
        b.generation = set->generation;
        memcpy(b.color, bgra, sizeof b.color);
        b.offX = offX; b.offY = offY; b.winW = winW; b.winH = winH;
        b.firstAnimated = firstAnimated;
    } else if (b.below) {
        memcpy(b.pixels, b.below, (size_t)w * h * 16);
    }
    if (firstAnimated >= 0)
        for (int li = firstAnimated; li < set->count; li++)
            if (shown(set->layers[li]))
                CompositeLayer(b.pixels, w, h, set->layers[li], set->layers[li].target == kTargetWindow, set->layers[li].target == kTargetWindow ? offX : 0,
                    set->layers[li].target == kTargetWindow ? offY : 0, winW, winH);
    b.frameKey = frameKey;
    return b.pixels;
}

static void CopyViewerPixels(const float* pixels, const void* data, int rowBytes, int x, int y, int w, int h);

// Called right after the viewer's pasteboard fill (bgra = the color it was filled with).
static void DrawViewerBackground(const void* data, int rowBytes, int x, int y, int w, int h, const float bgra[4]) {
    if (!data || w <= 0 || h <= 0 || x < 0 || y < 0) return;
    if (rowBytes < w * 16) { SetBgError("viewer frame format not supported (not 32-bit float)"); return; }
    if (!HasLayers(kTargetViewer) && !HasLayers(kTargetWindow)) return;
    LayerSet* set = AcquireLayers();
    if (!set) return;
    // An animated layer shows here: the viewer joins the windows the animation repaints.
    for (int i = 0; i < set->count; i++) {
        const Layer& l = set->layers[i];
        if (!IsAnimated(l.image) || (l.target != kTargetViewer && l.target != kTargetWindow)) continue;
        if ((!g_viewerHwnd || !IsWindow(g_viewerHwnd)) && g_mainRoot && IsWindow(g_mainRoot)) {
            ViewerSearch s = { w, h, nullptr };
            EnumChildWindows(g_mainRoot, &FindViewerWindow, (LPARAM)&s);
            g_viewerHwnd = s.found;
        }
        if (g_viewerHwnd) NoteAnimated(g_viewerHwnd);
        break;
    }
    // One viewer at a time: the composited buffer is shared, and it's read until the copy finishes.
    AcquireSRWLockExclusive(&g_viewerLock);
    const float* pixels = ViewerPixels(set, w, h, bgra);
    if (pixels) CopyViewerPixels(pixels, data, rowBytes, x, y, w, h);
    ReleaseSRWLockExclusive(&g_viewerLock);
    ReleaseLayers(set);
}

static void CopyViewerPixels(const float* pixels, const void* data, int rowBytes, int x, int y, int w, int h) {
    if (LoadCuda()) {
        CUcontext ctx = nullptr;
        if (g_cuda.pointerGetAttribute(&ctx, 1 /* CU_POINTER_ATTRIBUTE_CONTEXT */, (CUdeviceptr)data) == 0 && ctx) {
            if (g_cuda.ctxPush(ctx) != 0) { SetBgError("CUDA: couldn't use AE's context"); return; }
            CudaMemcpy2D copy = {};
            copy.srcMemoryType = 1; // host
            copy.srcHost = pixels;
            copy.srcPitch = (size_t)w * 16;
            copy.dstMemoryType = 2; // device
            copy.dstDevice = (CUdeviceptr)data;
            copy.dstXInBytes = (size_t)x * 16;
            copy.dstY = (size_t)y;
            copy.dstPitch = (size_t)rowBytes;
            copy.WidthInBytes = (size_t)w * 16;
            copy.Height = (size_t)h;
            // AE's fill may still be queued on its own stream: wait for it, then copy over it.
            CUresult r = g_cuda.ctxSynchronize();
            if (r == 0) r = g_cuda.memcpy2D(&copy);
            CUcontext popped;
            g_cuda.ctxPop(&popped);
            if (r != 0) SetBgError("CUDA copy failed");
            return;
        }
    }
    // Not CUDA memory: only write if it's ordinary, writable host memory covering the whole frame.
    MEMORY_BASIC_INFORMATION mbi = {};
    unsigned char* first = (unsigned char*)data + (size_t)y * rowBytes + (size_t)x * 16;
    unsigned char* last = first + (size_t)(h - 1) * rowBytes + (size_t)w * 16;
    if (!VirtualQuery(first, &mbi, sizeof mbi) || mbi.State != MEM_COMMIT || !(mbi.Protect & (PAGE_READWRITE | PAGE_EXECUTE_READWRITE)) ||
        last > (unsigned char*)mbi.BaseAddress + mbi.RegionSize) {
        SetBgError("viewer frame is GPU memory this build can't write (not CUDA)");
        return;
    }
    for (int row = 0; row < h; row++) memcpy(first + (size_t)row * rowBytes, pixels + (size_t)row * w * 4, (size_t)w * 16);
}

static float Finite(double v, float fallback, float lo, float hi) {
    if (!std::isfinite(v)) return fallback;
    return v < lo ? lo : v > hi ? hi : (float)v;
}

// ---- Animation
// While any layer is animated, a thread asks every window that drew one to repaint, g_animFps times a second
// (0 = frozen on the first frame). Nothing is asked while AE is minimized or hidden. Each repaint draws the frame
// for the current time, so a slow repaint skips frames instead of slowing the loop.
static volatile LONG g_animThreadStarted = 0;

static bool AnyAnimated() {
    LayerSet* set = AcquireLayers();
    bool any = false;
    for (int i = 0; set && i < set->count && !any; i++) any = IsAnimated(set->layers[i].image);
    ReleaseLayers(set);
    return any;
}

static DWORD WINAPI AnimationThread(LPVOID) {
    for (;;) {
        LONG fps = g_animFps;
        Sleep(fps > 0 ? 1000 / fps : 500);
        if (fps <= 0 || !AnyAnimated()) continue;
        HWND root = g_mainRoot;
        if (!root || !IsWindow(root) || IsIconic(root) || !IsWindowVisible(root)) continue;
        for (auto& slot : g_animWindows) {
            HWND w = slot;
            if (!w) continue;
            if (!IsWindow(w)) { slot = nullptr; continue; }
            if (IsWindowVisible(w)) InvalidateRect(w, nullptr, FALSE);
        }
    }
}

static void StartAnimation() {
    if (!AnyAnimated() || InterlockedExchange(&g_animThreadStarted, 1)) return;
    // The thread runs this library's code for as long as AE does: keep the library loaded.
    HMODULE self;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&AnimationThread, &self);
    HANDLE t = CreateThread(nullptr, 0, &AnimationThread, nullptr, 0, nullptr);
    if (t) CloseHandle(t);
    else InterlockedExchange(&g_animThreadStarted, 0);
}

// layers spec: one layer per line, "path|target|panel|x|y|scale|rotation|opacity" (UTF-8; target is window,
// each, panel or viewer). Returns false (and sets the error) if nothing could be loaded from a non-empty spec.
static void SetLayers(const char* spec) {
    LayerSet* set = (LayerSet*)calloc(1, sizeof(LayerSet));
    if (!set) return;
    set->generation = InterlockedIncrement(&g_bgGeneration);
    const char* p = spec ? spec : "";
    while (*p && set->count < kMaxLayers) {
        const char* end = strchr(p, '\n');
        size_t len = end ? (size_t)(end - p) : strlen(p);
        char line[2048];
        if (len > 0 && len < sizeof line) {
            memcpy(line, p, len);
            line[len] = 0;
            char* fields[8] = {};
            int n = 0;
            for (char* f = line; f && n < 8; n++) {
                fields[n] = f;
                char* bar = strchr(f, '|');
                if (bar) *bar = 0;
                f = bar ? bar + 1 : nullptr;
            }
            if (n == 8 && fields[0][0]) {
                Layer& l = set->layers[set->count];
                wchar_t path[MAX_PATH * 2];
                if (MultiByteToWideChar(CP_UTF8, 0, fields[0], -1, path, MAX_PATH * 2) > 0) l.image = LoadImageFile(path);
                l.target = !strcmp(fields[1], "viewer") ? kTargetViewer : !strcmp(fields[1], "each") ? kTargetEach
                         : !strcmp(fields[1], "panel") ? kTargetPanel : kTargetWindow;
                // A name too long for the field fails to convert and may leave a partial write: always terminate.
                if (MultiByteToWideChar(CP_UTF8, 0, fields[2], -1, l.panel, 63) <= 0) l.panel[0] = 0;
                l.panel[63] = 0;
                // atof takes "nan", "inf" and 1e400: every value finite and in range before it reaches Direct2D
                // or the viewer's math (NaN passes plain < and > clamps).
                l.x = Finite(atof(fields[3]), 0.5f, -10, 10);
                l.y = Finite(atof(fields[4]), 0.5f, -10, 10);
                l.scale = Finite(atof(fields[5]), 1, 0.01f, 100);
                l.rotation = Finite(atof(fields[6]), 0, -3600, 3600);
                l.opacity = Finite(atof(fields[7]), 0, 0, 1);
                if (l.image) set->count++;
            }
        }
        if (!end) break;
        p = end + 1;
    }
    g_animEpoch = GetTickCount64();
    memset((void*)g_animWindows, 0, sizeof g_animWindows);
    PublishLayers(set);
    StartAnimation();
}


// ---------------------------------------------------------------- Inline hooks

struct Hook {
    const char* name;
    const char* exportName;
    void* detour;
    unsigned char* target;
    void* trampoline;
    const char* error;
};

using NewBrushFn = void* (*)(const void* self, const ColorRGBA* color);
using NewPenFn = void* (*)(const void* self, const ColorRGBA* color, float width);
using PaintRectFn = void (*)(void* self, const ColorRGBA* color, const void* rect);
using GdiStringFn = void (*)(void* self, const ColorRGBA* color, const void* font, const wchar_t* text, const void* rect);

static void* HookedNewBrush(const void* self, const ColorRGBA* color);
static void* HookedNewPen(const void* self, const ColorRGBA* color, float width);
static void HookedPaintRect(void* self, const ColorRGBA* color, const void* rect);
static void HookedGdiString(void* self, const ColorRGBA* color, const void* font, const wchar_t* text, const void* rect);
using DrawStringFn = void (*)(void* self, const void* brush, const void* font, const wchar_t* text, const void* point, int alignment);
static void HookedDrawString(void* self, const void* brush, const void* font, const wchar_t* text, const void* point, int alignment);
using FillPathFn = void (*)(void* self, const void* brush, const void* path, int fillType);
static void HookedFillPath(void* self, const void* brush, const void* path, int fillType);

static Hook g_hooks[] = {
    { "NewBrush", "?NewBrush@OSSupplier@d2d@drawbot@dvaui@@UEBAPEAUBrushInterface@34@AEBVColorRGBA@34@@Z", (void*)&HookedNewBrush },
    { "NewPen", "?NewPen@OSSupplier@d2d@drawbot@dvaui@@UEBAPEAUPenInterface@34@AEBVColorRGBA@34@M@Z", (void*)&HookedNewPen },
    // Panel backgrounds. Not exported before AE 2025; without it only tabs, headers and controls are tinted.
    { "PaintRect", "?PaintRect@OSSurfaceInterface@d2d@drawbot@dvaui@@UEAAXAEBVColorRGBA@34@AEBV?$RectT@M@geom@dvacore@@@Z", (void*)&HookedPaintRect },
    // Older GDI-rendered text (some AE panels). Optional.
    { "GdiText", "?DrawGdiString@OSSurfaceInterface@d2d@drawbot@dvaui@@QEAAXAEBVColorRGBA@34@AEBUFontInterface@34@PEB_WAEBV?$RectT@M@geom@dvacore@@@Z", (void*)&HookedGdiString },
    // Text drawing: only watched (not changed) to learn each panel's active tab name. Optional.
    { "TabNames", "?DrawStringImpl@OSSurfaceInterface@d2d@drawbot@dvaui@@MEAAXAEBUBrushInterface@34@AEBUFontInterface@34@PEB_WAEBV?$PointT@M@geom@dvacore@@W4TextAlignment@34@@Z", (void*)&HookedDrawString },
    // Panel backgrounds AE fills as shapes (e.g. the timeline's track area): image layers go there too. Optional.
    { "PanelFills", "?FillPath@OSSurfaceInterface@d2d@drawbot@dvaui@@UEAAXAEBUBrushInterface@34@AEBUPathInterface@34@W4FillType@34@@Z", (void*)&HookedFillPath },
};
enum { kNewBrush, kNewPen, kPaintRect, kGdiString, kDrawString, kFillPath, kHookCount };

// Brush -> the original color AE asked for (so text drawing can tell the white active-tab label apart).
struct BrushColor { const void* volatile brush; volatile unsigned int key; };
static BrushColor g_brushColors[2048];

static void RememberBrush(const void* brush, unsigned int key) {
    if (!brush) return;
    size_t h = ((size_t)brush >> 4) * 0x9E3779B97F4A7C15ull >> 53; // 11 bits
    BrushColor& e = g_brushColors[h & 2047];
    e.brush = brush; // last writer wins; a stale entry only means a tab name isn't learned
    e.key = key;
}

static bool BrushKey(const void* brush, unsigned int& key) {
    size_t h = ((size_t)brush >> 4) * 0x9E3779B97F4A7C15ull >> 53;
    const BrushColor& e = g_brushColors[h & 2047];
    if (e.brush != brush) return false;
    key = e.key;
    return true;
}

static void* HookedNewBrush(const void* self, const ColorRGBA* color) {
    auto original = (NewBrushFn)g_hooks[kNewBrush].trampoline;
    ColorRGBA t;
    unsigned int key = Key(*color);
    void* brush = Tint(*color, t, kSourceBrush) ? original(self, &t) : original(self, color);
    RememberBrush(brush, key);
    return brush;
}

// Active tab names per panel frame window: AE draws the active tab's label in pure white in the frame's tab
// strip (the frame window is being painted, text near the top).
struct FrameName { HWND frame; wchar_t name[64]; };
static FrameName g_frameNames[64];

static bool IsNamedFrame(HWND hwnd) {
    for (const auto& f : g_frameNames)
        if (f.frame == hwnd && f.name[0]) return true;
    return false;
}

static void HookedDrawString(void* self, const void* brush, const void* font, const wchar_t* text, const void* point, int alignment) {
    auto original = (DrawStringFn)g_hooks[kDrawString].trampoline;
    HWND hwnd = t_paintHwnd;
    unsigned int key;
    if (hwnd && text && text[0] && point && ((const float*)point)[1] < 40 && BrushKey(brush, key) && key == 0xFFFFFFFF) {
        // Its own slot, else a free one, else one whose window is gone: switching workspaces closes and opens
        // panels, and without reusing the dead ones the table fills up and new panels go unnamed.
        FrameName* slot = nullptr;
        for (auto& f : g_frameNames)
            if (f.frame == hwnd) { slot = &f; break; }
        for (auto& f : g_frameNames) {
            if (slot) break;
            if (!f.frame || !IsWindow(f.frame)) slot = &f;
        }
        if (slot) {
            wcsncpy_s(slot->name, text, _TRUNCATE);
            slot->frame = hwnd;
        }
    }
    original(self, brush, font, text, point, alignment);
}

// Surface state and clip helpers (dvaui's own, called on the surface being drawn).
using SurfaceVoidFn = void (*)(void* self);
using SurfaceClipFn = void (*)(void* self, const void* path, int fillType);
struct RectI { int x, y, width, height; }; // dvacore::geom::RectT<int>: origin and size, like RectT<float>
using SurfaceClipBoundsFn = RectI* (*)(const void* self, RectI* out);
static SurfaceVoidFn g_pushState = nullptr, g_popState = nullptr;
static SurfaceClipFn g_clipToPath = nullptr;
static SurfaceClipBoundsFn g_clipBounds = nullptr;

// A shape AE fills with the panel grey: the image layers go inside it. The surface's state is saved, clipped
// to the shape, and restored, so AE's own drawing afterwards is unaffected.
static void HookedFillPath(void* self, const void* brush, const void* path, int fillType) {
    auto original = (FillPathFn)g_hooks[kFillPath].trampoline;
    original(self, brush, path, fillType);
    unsigned int key;
    if (!path || !g_pushState || !g_popState || !g_clipToPath || !g_clipBounds || !HasLayers(-1)) return;
    if (!BrushKey(brush, key) || !IsPanelBackground(key)) return;
    if (key == kTimelineKey) NoteTimeline(t_paintHwnd);
    __try {
        g_pushState(self);
        g_clipToPath(self, path, fillType);
        RectI bounds = {};
        g_clipBounds(self, &bounds);
        LogPaint(1, key, (float)bounds.x, (float)bounds.y, (float)bounds.width, (float)bounds.height, t_paintHwnd, 0, 0);
        if (bounds.width > 0 && bounds.height > 0) {
            RectF r = { (float)bounds.x, (float)bounds.y, (float)bounds.width, (float)bounds.height };
            DrawPanelLayers(self, &r, true);
        }
        g_popState(self);
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { SetBgError("panel image drawing failed (shape)"); }
}

// The active tab name of the panel a window belongs to. A panel's inner windows can draw white text near their
// own top too (the Project panel's "8 bpc" button), so the outermost named window below AE's main window wins:
// that's the panel frame with the tab strip.
static bool TabName(HWND hwnd, wchar_t* out, int size) {
    out[0] = 0;
    HWND root = hwnd ? GetAncestor(hwnd, GA_ROOT) : nullptr;
    // Up to 8 levels: some panels' headers (the Project panel's search row) sit 5 or more windows below the frame.
    for (int up = 0; hwnd && hwnd != root && up < 8; up++, hwnd = GetParent(hwnd))
        for (const auto& f : g_frameNames)
            if (f.frame == hwnd && f.name[0]) { wcsncpy_s(out, size, f.name, _TRUNCATE); break; }
    return out[0] != 0;
}

static void* HookedNewPen(const void* self, const ColorRGBA* color, float width) {
    auto original = (NewPenFn)g_hooks[kNewPen].trampoline;
    ColorRGBA t;
    return Tint(*color, t, kSourcePen) ? original(self, &t, width) : original(self, color, width);
}

static void HookedPaintRect(void* self, const ColorRGBA* color, const void* rect) {
    auto original = (PaintRectFn)g_hooks[kPaintRect].trampoline;
    ColorRGBA t;
    bool panelGrey = IsPanelBackground(Key(*color));
    if (Key(*color) == kTimelineKey) NoteTimeline(t_paintHwnd);
    if (panelGrey && rect) {
        const float* rf = (const float*)rect;
        LogPaint(0, Key(*color), rf[0], rf[1], rf[2], rf[3], t_paintHwnd, 0, 0);
    }
    if (Tint(*color, t, kSourceRect)) original(self, &t, rect);
    else original(self, color, rect);
    if (panelGrey && rect && HasLayers(-1)) {
        __try { DrawPanelLayers(self, rect); }
        __except (EXCEPTION_EXECUTE_HANDLER) { SetBgError("panel image drawing failed"); }
    }
}

static void HookedGdiString(void* self, const ColorRGBA* color, const void* font, const wchar_t* text, const void* rect) {
    auto original = (GdiStringFn)g_hooks[kGdiString].trampoline;
    ColorRGBA t;
    if (Tint(*color, t, kSourceText)) original(self, &t, font, text, rect);
    else original(self, color, font, text, rect);
}

static void WriteAbsJump(unsigned char* at, const void* to) {
    at[0] = 0xFF; at[1] = 0x25; *(DWORD*)(at + 2) = 0; // jmp qword ptr [rip+0]
    *(const void**)(at + 6) = to;
}

static const char* Install(Hook& h, HMODULE module) {
    if (h.target) return nullptr;
    auto target = (unsigned char*)GetProcAddress(module, h.exportName);
    if (!target) return "not in this AE version";

    // Move whole instructions until the 14-byte jump fits, rebuilding RIP-relative loads.
    auto tramp = (unsigned char*)VirtualAlloc(nullptr, 96, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!tramp) return "VirtualAlloc failed";
    unsigned char* p = tramp;
    size_t moved = 0;
    while (moved < 14) {
        InsnKind kind;
        int len = DecodeInsn(target + moved, kind);
        if (kind == kInsnUnknown || len <= 0) {
            VirtualFree(tramp, 0, MEM_RELEASE);
            return "unrecognized code (different AE build)";
        }
        if (kind == kInsnRipLoadRax) {
            int disp = *(int*)(target + moved + 3);
            unsigned char* address = target + moved + 7 + disp;
            *p++ = 0x48; *p++ = 0xB8; *(void**)p = address; p += 8; // mov rax, imm64
            *p++ = 0x48; *p++ = 0x8B; *p++ = 0x00;                  // mov rax, [rax]
        } else {
            memcpy(p, target + moved, len);
            p += len;
        }
        moved += len;
    }
    WriteAbsJump(p, target + moved);
    FlushInstructionCache(GetCurrentProcess(), tramp, 96);
    h.trampoline = tramp;

    DWORD old;
    if (!VirtualProtect(target, moved, PAGE_EXECUTE_READWRITE, &old)) return "VirtualProtect failed";
    unsigned char patch[32];
    memset(patch, 0x90, sizeof patch);
    WriteAbsJump(patch, h.detour);
    memcpy(target, patch, moved);
    VirtualProtect(target, moved, old, &old);
    FlushInstructionCache(GetCurrentProcess(), target, moved);
    h.target = target;
    return nullptr;
}

// ---------------------------------------------------------------- Import-table patches
// Redirect one module's calls to an imported function, leaving every other caller alone.

static bool PatchImport(HMODULE module, const char* dll, const char* function, void* hook, void** original) {
    if (!module) return false;
    auto base = (unsigned char*)module;
    auto dos = (IMAGE_DOS_HEADER*)base;
    auto nt = (IMAGE_NT_HEADERS64*)(base + dos->e_lfanew);
    auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (!dir.VirtualAddress) return false;
    for (auto imp = (IMAGE_IMPORT_DESCRIPTOR*)(base + dir.VirtualAddress); imp->Name; imp++) {
        if (_stricmp((const char*)(base + imp->Name), dll) != 0) continue;
        auto names = (IMAGE_THUNK_DATA64*)(base + (imp->OriginalFirstThunk ? imp->OriginalFirstThunk : imp->FirstThunk));
        auto slots = (IMAGE_THUNK_DATA64*)(base + imp->FirstThunk);
        for (; names->u1.AddressOfData; names++, slots++) {
            if (IMAGE_SNAP_BY_ORDINAL64(names->u1.Ordinal)) continue;
            auto byName = (IMAGE_IMPORT_BY_NAME*)(base + names->u1.AddressOfData);
            if (strcmp((const char*)byName->Name, function) != 0) continue;
            DWORD old;
            if (!VirtualProtect(&slots->u1.Function, sizeof(void*), PAGE_READWRITE, &old)) return false;
            if (original && !*original) *original = (void*)slots->u1.Function;
            slots->u1.Function = (ULONGLONG)hook;
            VirtualProtect(&slots->u1.Function, sizeof(void*), old, &old);
            return true;
        }
    }
    return false;
}

// ---------------------------------------------------------------- Extension (CEP) panels
// csxsmanager.dll tells HTML extension panels AE's colors (appSkinInfo / ThemeColorChanged). It asks dvaui for
// them; redirecting just csxsmanager's imports hands the panels the themed colors.

using ContentBackgroundFn = const ColorRGBA* (*)(const void* provider, void* skinSetByValue);
using ThemeClientColorFn = const ColorRGBA* (*)(const void* self, size_t id);
static ContentBackgroundFn g_origContentBackground = nullptr;
static ThemeClientColorFn g_origThemeClientColor = nullptr;
static const char* g_cepError = nullptr;
static const char* g_viewerError = "not installed";

// These functions return a reference into AE's theme storage, which callers may keep. So each source color
// gets one stable themed copy (keyed by its address), rewritten on every call: a kept reference behaves like
// the original (it follows the current theme) instead of pointing at a reused buffer.
struct ThemedSlot { const ColorRGBA* volatile source; ColorRGBA themed; };
static ThemedSlot g_themedSlots[4096];

static const ColorRGBA* Themed(const ColorRGBA* c) {
    if (!c) return c;
    ColorRGBA t;
    if (!Tint(*c, t, kSourceRect)) t = *c; // still goes through its slot, so a kept reference returns to AE's color
    size_t h = ((size_t)c >> 4) * 0x9E3779B97F4A7C15ull;
    for (size_t n = 0; n < 64; n++) {
        ThemedSlot& slot = g_themedSlots[(h + n) & 4095];
        const ColorRGBA* owner = slot.source;
        if (!owner)
            owner = (const ColorRGBA*)InterlockedCompareExchangePointer((PVOID volatile*)&slot.source, (PVOID)c, nullptr);
        if (!owner || owner == c) {
            slot.themed = t;
            return &slot.themed;
        }
    }
    return c; // table full: AE's own color
}

// The by-value IntrusivePtr is passed as a pointer to the caller's temporary and destroyed by the callee
// (MSVC x64), so it's forwarded untouched to the original, which destroys it exactly once.
static const ColorRGBA* HookedContentBackground(const void* provider, void* skinSet) { return Themed(g_origContentBackground(provider, skinSet)); }
static const ColorRGBA* HookedThemeClientColor(const void* self, size_t id) { return Themed(g_origThemeClientColor(self, id)); }

static void InstallCepHooks() {
    HMODULE csxs = GetModuleHandleW(L"csxsmanager.dll");
    if (!csxs) { g_cepError = "csxsmanager.dll not loaded"; return; }
    bool a = PatchImport(csxs, "dvaui.dll",
        "?GetContentBackgroundColor@utilities@skins@dvaui@@YAAEBVColorRGBA@drawbot@3@PEBVThemeProvider@ui@3@V?$IntrusivePtr@VSkinSet@core@skins@dvaui@@@RefCountedInterface@utility@dvacore@@@Z",
        (void*)&HookedContentBackground, (void**)&g_origContentBackground);
    bool b = PatchImport(csxs, "dvaui.dll", "?GetThemeColor@ThemeClient@ui@dvaui@@UEBAAEBVColorRGBA@drawbot@3@_K@Z",
        (void*)&HookedThemeClientColor, (void**)&g_origThemeClientColor);
    g_cepError = (a || b) ? nullptr : "skin imports not found";
}

// ---------------------------------------------------------------- Viewer pasteboard
// The composition viewer's pasteboard (the area around the comp) isn't painted with a UI brush. aedisplay.dll
// fills the viewer's GPU frame with GF::FillWithColor (GPUFoundation.dll, a delay-loaded import) using AE's
// panel grey. Only aedisplay's import is redirected, so renders and other GPU work never go through the hook,
// and only AE's exact interface greys are recolored.
// (Measured: the viewer's Direct3D 12 clears and DrawVideoFrame background are black; the grey is this fill.)
// Each fill color is logged (color, calling module) for the clears() export.

enum { kApiFill, kApiCount };
static const char* const kApiNames[kApiCount] = { "fill" };

// Like PatchImport, for a delay-loaded import. The original is looked up by name in the (already loaded)
// target DLL, since the slot may still hold the delay-load thunk.
static bool PatchDelayImport(HMODULE module, const char* dll, const char* function, void* hook, void** original) {
    if (!module) return false;
    HMODULE target = GetModuleHandleA(dll);
    FARPROC real = target ? GetProcAddress(target, function) : nullptr;
    if (!real) return false; // not loaded yet
    auto base = (unsigned char*)module;
    auto nt = (IMAGE_NT_HEADERS64*)(base + ((IMAGE_DOS_HEADER*)base)->e_lfanew);
    auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT];
    if (!dir.VirtualAddress) return false;
    for (auto d = (IMAGE_DELAYLOAD_DESCRIPTOR*)(base + dir.VirtualAddress); d->DllNameRVA; d++) {
        if (_stricmp((const char*)(base + d->DllNameRVA), dll) != 0) continue;
        auto names = (IMAGE_THUNK_DATA64*)(base + d->ImportNameTableRVA);
        auto slots = (IMAGE_THUNK_DATA64*)(base + d->ImportAddressTableRVA);
        for (; names->u1.AddressOfData; names++, slots++) {
            if (IMAGE_SNAP_BY_ORDINAL64(names->u1.Ordinal)) continue;
            auto byName = (IMAGE_IMPORT_BY_NAME*)(base + names->u1.AddressOfData);
            if (strcmp((const char*)byName->Name, function) != 0) continue;
            DWORD old;
            if (!VirtualProtect(&slots->u1.Function, sizeof(void*), PAGE_READWRITE, &old)) return false;
            if (original && !*original) *original = (void*)real;
            slots->u1.Function = (ULONGLONG)hook;
            VirtualProtect(&slots->u1.Function, sizeof(void*), old, &old);
            return true;
        }
    }
    return false;
}

struct ClearLogEntry { volatile LONG used; unsigned int key; int api; ULONG_PTR module; volatile LONG count; };
static ClearLogEntry g_clearLog[256];

static ULONG_PTR ModuleBaseOf(const void* address) {
    HMODULE m = nullptr;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCWSTR)address, &m);
    return (ULONG_PTR)m;
}

static void LogClear(unsigned int key, int api, const void* caller) {
    ULONG_PTR module = ModuleBaseOf(caller);
    for (auto& e : g_clearLog) {
        if (e.used == 2) continue; // being written by another thread
        if (e.used == 1 && e.key == key && e.api == api && e.module == module) {
            InterlockedIncrement(&e.count);
            return;
        }
        if (e.used == 0 && InterlockedCompareExchange(&e.used, 2, 0) == 0) {
            e.key = key;
            e.api = api;
            e.module = module;
            e.count = 1;
            MemoryBarrier();
            e.used = 1;
            return;
        }
    }
}

// AE's exact interface greys the viewer may fill with: frame, panel, field.
static bool IsUiGrey(unsigned int key) { return key == 0x1D1D1DFF || key == 0x323232FF || key == 0x262626FF; }

// GF::FillWithColor(device, data, rowBytes, PixelFormat, x, y, w, h, float4 color). float4 (16 bytes) is
// passed as a pointer; PixelFormat takes one 8-byte argument slot either way.
using FillWithColorFn = int (*)(const void* device, const void* data, int rowBytes, void* format, int x, int y, int w, int h, const float* color);
static FillWithColorFn g_origFillWithColor = nullptr;
static bool g_viewerFill = false;
static const char kFillWithColor[] = "?FillWithColor@GF@@YAHAEBV?$shared_ptr@VDevice@GF@@@std@@PEBXHUPixelFormat@dvamediatypes@@HHHHUfloat4@@@Z";

// Probe: what the viewer's fill target looks like (for background images).
static char g_fillProbe[512] = "";
static volatile LONG g_fillProbed = 0;

static int HookedFillWithColor(const void* device, const void* data, int rowBytes, void* format, int x, int y, int w, int h, const float* color) {
    if (InterlockedCompareExchange(&g_fillProbed, 1, 0) == 0) {
        MEMORY_BASIC_INFORMATION mbi = {};
        SIZE_T q = data ? VirtualQuery(data, &mbi, sizeof mbi) : 0;
        snprintf(g_fillProbe, sizeof g_fillProbe,
            "{\"data\":\"%p\",\"rowBytes\":%d,\"format\":\"%p\",\"x\":%d,\"y\":%d,\"w\":%d,\"h\":%d,\"query\":%d,\"state\":%lu,\"protect\":%lu,\"type\":%lu,\"regionSize\":%llu,\"device\":\"%p\"}",
            data, rowBytes, format, x, y, w, h, (int)q, mbi.State, mbi.Protect, mbi.Type, (unsigned long long)mbi.RegionSize, device ? *(void**)device : nullptr);
    }
    float themed[4];
    if (color) {
        ColorRGBA c = { color[0], color[1], color[2], color[3] };
        unsigned int key = Key(c);
        LogClear(key, kApiFill, _ReturnAddress());
        ColorRGBA t;
        // The color is in the frame's BGRA order (confirmed: writing RGBA turned teal into olive). A grey reads
        // the same either way, so the key is fine; the themed color is written back as BGRA.
        if (IsUiGrey(key) && Tint(c, t, kSourceRect)) {
            themed[0] = t.b; themed[1] = t.g; themed[2] = t.r; themed[3] = color[3];
            color = themed;
        }
        if (IsUiGrey(key) && (HasLayers(kTargetViewer) || HasLayers(kTargetWindow))) {
            int result = g_origFillWithColor(device, data, rowBytes, format, x, y, w, h, color);
            __try { DrawViewerBackground(data, rowBytes, x, y, w, h, color); }
            __except (EXCEPTION_EXECUTE_HANDLER) { SetBgError("viewer image copy failed"); }
            return result;
        }
    }
    return g_origFillWithColor(device, data, rowBytes, format, x, y, w, h, color);
}

static char g_viewerStatus[64] = "not installed";
static volatile LONG g_viewerBusy = 0;

// Idempotent: aedisplay/GPUFoundation may load after the startup loader ran (they load with the first
// viewer), so this is retried on a timer for the first minute and on every apply until it's in.
static void InstallViewerHooks() {
    if (g_viewerFill) return;
    if (InterlockedCompareExchange(&g_viewerBusy, 1, 0) != 0) return;
    g_viewerFill = PatchDelayImport(GetModuleHandleW(L"aedisplay.dll"), "GPUFoundation.dll", kFillWithColor,
        (void*)&HookedFillWithColor, (void**)&g_origFillWithColor);
    if (g_viewerFill) {
        snprintf(g_viewerStatus, sizeof g_viewerStatus, "ok");
        g_viewerError = nullptr;
    } else {
        g_viewerError = "viewer not loaded yet";
    }
    InterlockedExchange(&g_viewerBusy, 0);
}

static volatile LONG g_viewerRetries = 0;
static VOID CALLBACK ViewerRetry(PVOID, BOOLEAN) {
    if (g_viewerFill || InterlockedIncrement(&g_viewerRetries) > 30) return; // ~1 minute
    __try { InstallViewerHooks(); } __except (EXCEPTION_EXECUTE_HANDLER) {}
}

static void StartViewerRetries() {
    HANDLE timer;
    CreateTimerQueueTimer(&timer, nullptr, &ViewerRetry, nullptr, 2000, 2000, WT_EXECUTEDEFAULT);
}

// Pushes the (themed) colors to open extension panels: CSXSManager::UpdateSkinInfo().
static void UpdateExtensionPanels() {
    HMODULE csxs = GetModuleHandleW(L"csxsmanager.dll");
    if (!csxs) return;
    auto update = (void (*)())GetProcAddress(csxs, "?UpdateSkinInfo@CSXSManager@@YAXXZ");
    if (!update) return;
    __try { update(); } __except (EXCEPTION_EXECUTE_HANDLER) {}
}

// ---------------------------------------------------------------- Fonts
// DirectWrite text: IDWriteFactory::CreateTextFormat (vtable slot 15) gets the family/size swapped. The
// factory class is shared by every DirectWrite factory in the process, so one patch covers AE's own.
// GDI text: dvaui's import of CreateFontIndirectW.

static wchar_t g_fontFamily[64];
static volatile float g_fontScale = 1.0f;
static const char* g_fontError = "not installed";

using CreateTextFormatFn = HRESULT(STDMETHODCALLTYPE*)(void* self, const wchar_t* family, void* collection, int weight, int style,
    int stretch, float size, const wchar_t* locale, void** format);
static CreateTextFormatFn g_origCreateTextFormat = nullptr;
using CreateFontIndirectWFn = HFONT(WINAPI*)(const LOGFONTW*);
static CreateFontIndirectWFn g_origCreateFontIndirectW = nullptr;

static HRESULT STDMETHODCALLTYPE HookedCreateTextFormat(void* self, const wchar_t* family, void* collection, int weight, int style,
    int stretch, float size, const wchar_t* locale, void** format) {
    float scale = g_fontScale;
    if (g_fontFamily[0]) {
        HRESULT hr = g_origCreateTextFormat(self, g_fontFamily, nullptr, weight, style, stretch, size * scale, locale, format);
        if (SUCCEEDED(hr)) return hr; // otherwise fall back to AE's font
    }
    return g_origCreateTextFormat(self, family, collection, weight, style, stretch, size * scale, locale, format);
}

static HFONT WINAPI HookedCreateFontIndirectW(const LOGFONTW* font) {
    if (!font || (!g_fontFamily[0] && g_fontScale == 1.0f)) return g_origCreateFontIndirectW(font);
    LOGFONTW copy = *font;
    if (g_fontFamily[0]) wcsncpy_s(copy.lfFaceName, g_fontFamily, _TRUNCATE);
    copy.lfHeight = (LONG)lroundf(copy.lfHeight * g_fontScale);
    return g_origCreateFontIndirectW(&copy);
}

static void InstallFontHooks() {
    if (g_origCreateTextFormat) return;
    HMODULE dwrite = LoadLibraryW(L"dwrite.dll");
    using DWriteCreateFactoryFn = HRESULT(WINAPI*)(int type, REFIID iid, void** factory);
    auto create = dwrite ? (DWriteCreateFactoryFn)GetProcAddress(dwrite, "DWriteCreateFactory") : nullptr;
    // IID_IDWriteFactory {b859ee5a-d838-4b5b-a2e8-1adc7d93db48}
    static const GUID iid = { 0xb859ee5a, 0xd838, 0x4b5b, { 0xa2, 0xe8, 0x1a, 0xdc, 0x7d, 0x93, 0xdb, 0x48 } };
    void* factory = nullptr;
    if (!create || FAILED(create(0 /* shared */, iid, &factory)) || !factory) { g_fontError = "DirectWrite unavailable"; return; }
    void** slot = &(*(void***)factory)[15];
    DWORD old;
    if (VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old)) {
        g_origCreateTextFormat = (CreateTextFormatFn)*slot;
        *slot = (void*)&HookedCreateTextFormat;
        VirtualProtect(slot, sizeof(void*), old, &old);
        g_fontError = nullptr;
    } else {
        g_fontError = "VirtualProtect failed";
    }
    ((ULONG(STDMETHODCALLTYPE*)(void*))(*(void***)factory)[2])(factory); // Release
    PatchImport(GetModuleHandleW(L"dvaui.dll"), "GDI32.dll", "CreateFontIndirectW", (void*)&HookedCreateFontIndirectW, (void**)&g_origCreateFontIndirectW);
}

static bool g_installed = false;

static void InstallAll() {
    if (g_installed) return;
    HMODULE dvaui = GetModuleHandleW(L"dvaui.dll");
    if (!dvaui) {
        for (auto& h : g_hooks) h.error = "dvaui.dll not loaded";
        return;
    }
    // Stay loaded for the life of AE: the hooks point into this module.
    HMODULE self;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&InstallAll, &self);
    for (auto& h : g_hooks) {
        __try { h.error = Install(h, dvaui); }
        __except (EXCEPTION_EXECUTE_HANDLER) { h.error = "fault while installing"; }
    }
    __try { InstallCepHooks(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { g_cepError = "fault while installing"; }
    __try { InstallViewerHooks(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { g_viewerError = "fault while installing"; }
    StartViewerRetries();
    g_getDeviceContext = (GetDeviceContextFn)GetProcAddress(dvaui,
        "?GetDeviceContext@OSSurfaceInterface@d2d@drawbot@dvaui@@QEBA?AV?$CComPtr@UID2D1DeviceContext@@@ATL@@XZ");
    g_pushState = (SurfaceVoidFn)GetProcAddress(dvaui, "?PushStateStack@OSSurfaceInterface@d2d@drawbot@dvaui@@UEAAXXZ");
    g_popState = (SurfaceVoidFn)GetProcAddress(dvaui, "?PopStateStack@OSSurfaceInterface@d2d@drawbot@dvaui@@UEAAXXZ");
    g_clipToPath = (SurfaceClipFn)GetProcAddress(dvaui, "?Clip@OSSurfaceInterface@d2d@drawbot@dvaui@@UEAAXAEBUPathInterface@34@W4FillType@34@@Z");
    g_clipBounds = (SurfaceClipBoundsFn)GetProcAddress(dvaui, "?GetClipBounds@OSSurfaceInterface@d2d@drawbot@dvaui@@UEBA?AV?$RectT@H@geom@dvacore@@XZ");
    // Which window is being painted (for images spanning all panels).
    PatchImport(dvaui, "USER32.dll", "BeginPaint", (void*)&HookedBeginPaint, (void**)&g_origBeginPaint);
    PatchImport(dvaui, "USER32.dll", "EndPaint", (void*)&HookedEndPaint, (void**)&g_origEndPaint);
    g_installed = true;
}

// Asks dvaui to redraw with the theme (dvaui::ui::Theme::Get().NotifyThemeChanged()).
static void Repaint() {
    HMODULE dvaui = GetModuleHandleW(L"dvaui.dll");
    if (!dvaui) return;
    using GetFn = void* (*)();
    using NotifyFn = void (*)(const void*);
    auto get = (GetFn)GetProcAddress(dvaui, "?Get@Theme@ui@dvaui@@SAAEAV123@XZ");
    auto notify = (NotifyFn)GetProcAddress(dvaui, "?NotifyThemeChanged@Theme@ui@dvaui@@QEBAXXZ");
    if (!get || !notify) return;
    __try { if (void* theme = get()) notify(theme); }
    __except (EXCEPTION_EXECUTE_HANDLER) {}
    UpdateExtensionPanels();
    if (g_installed) { __try { InstallViewerHooks(); } __except (EXCEPTION_EXECUTE_HANDLER) {} }
}

static int ActiveHooks() {
    int n = 0;
    for (auto& h : g_hooks) if (h.target) n++;
    return n;
}

static long Status(TaggedData* result) {
    char buf[1024];
    const Settings& st = g_settings[g_active & 1];
    int n = snprintf(buf, sizeof buf, "{\"version\":2,\"mode\":%d,\"active\":%d,\"total\":%d,\"strength\":%.3f,\"seen\":%ld,\"tinted\":%ld,\"hooks\":{",
        st.mode, ActiveHooks(), (int)kHookCount, st.mode ? st.strength : 0.0f, g_seen, g_tinted);
    for (int i = 0; i < kHookCount; i++)
        n += snprintf(buf + n, sizeof buf - n, "%s\"%s\":\"%s\"", i ? "," : "", g_hooks[i].name,
            g_hooks[i].target ? "ok" : (g_hooks[i].error ? g_hooks[i].error : "not installed"));
    n += snprintf(buf + n, sizeof buf - n, ",\"Backgrounds\":\"%s\"",
        g_bgError[0] ? g_bgError : LayerCount() > 0 ? "ok" : "none");
    {
        int animated = 0, frames = 0, windows = 0;
        LayerSet* set = AcquireLayers();
        for (int i = 0; set && i < set->count; i++)
            if (IsAnimated(set->layers[i].image)) { animated++; frames += set->layers[i].image->frames; }
        ReleaseLayers(set);
        for (HWND w : g_animWindows) if (w) windows++;
        n += snprintf(buf + n, sizeof buf - n, ",\"Animation\":\"%d layers, %d frames, %ld fps, %d windows\"", animated, frames, (long)g_animFps, windows);
    }
    n += snprintf(buf + n, sizeof buf - n, ",\"Extensions\":\"%s\",\"Viewer\":\"%s\",\"Fonts\":\"%s\"}}",
        g_installed ? (g_cepError ? g_cepError : "ok") : "not installed", !g_installed ? "not installed" : g_viewerError ? g_viewerError : g_viewerStatus,
        g_fontError ? g_fontError : "ok");
    return ReturnString(result, buf);
}

// ---------------------------------------------------------------- Exports

extern "C" {

__declspec(dllexport) long ESGetVersion() { return 1; }
__declspec(dllexport) char* ESInitialize(const TaggedData**, long) { return (char*)"apply,palette,overrides,fonts,backgrounds,layers,panels,panelKeys,paintLog,colors,resetColors,clears,fillProbe,off,status"; }
__declspec(dllexport) void ESTerminate() {}
__declspec(dllexport) void ESFreeMem(void* p) { free(p); }

static float Clamp01(double v) { return (float)(v < 0 ? 0 : v > 1 ? 1 : v); }

// apply(r, g, b, strength): tint mode, components 0..1. Returns status JSON.
__declspec(dllexport) long apply(TaggedData* argv, long argc, TaggedData* result) {
    double v[4];
    if (argc < 4) return kESErrBadArgumentList;
    for (int i = 0; i < 4; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    Settings s = g_settings[g_active & 1]; // keeps the override table
    s.mode = 1;
    s.tint = { Clamp01(v[0]), Clamp01(v[1]), Clamp01(v[2]) };
    s.strength = Clamp01(v[3]);
    if (s.strength > 0) InstallAll();
    Publish(s);
    Repaint();
    return Status(result);
}

static bool ParseHex(const char* p, Rgb& out) {
    if (*p == '#') p++;
    unsigned int value;
    if (sscanf_s(p, "%6x", &value) != 1) return false;
    out = { ((value >> 16) & 0xFF) / 255.0f, ((value >> 8) & 0xFF) / 255.0f, (value & 0xFF) / 255.0f };
    return true;
}

// overrides("RRGGBBAA=RRGGBB;RRGGBBAA=RRGGBB;..."): exact-color replacements, checked before the palette.
// An empty string clears them. They apply even with the tint/palette off (used by the identify tool).
__declspec(dllexport) long overrides(TaggedData* argv, long argc, TaggedData* result) {
    if (argc < 1 || argv[0].type != kTypeString || !argv[0].data.string) return kESErrBadArgumentList;
    Settings s = g_settings[g_active & 1];
    s.overrideCount = 0;
    const char* p = argv[0].data.string;
    while (*p && s.overrideCount < kMaxOverrides) {
        unsigned int key, value;
        if (sscanf_s(p, "%8x=%6x", &key, &value) == 2) {
            // insertion sort keeps the table ordered for binary search
            int i = s.overrideCount++;
            while (i > 0 && s.overrideKeys[i - 1] > key) { s.overrideKeys[i] = s.overrideKeys[i - 1]; s.overrideValues[i] = s.overrideValues[i - 1]; i--; }
            s.overrideKeys[i] = key;
            s.overrideValues[i] = { ((value >> 16) & 0xFF) / 255.0f, ((value >> 8) & 0xFF) / 255.0f, (value & 0xFF) / 255.0f };
        }
        const char* next = strchr(p, ';');
        if (!next) break;
        p = next + 1;
    }
    if (s.overrideCount > 0) InstallAll();
    Publish(s);
    Repaint();
    return Status(result);
}

// colors(): JSON array of every distinct color AE has drawn since load (or resetColors), with counts per path:
// [["RRGGBBAA",brush,pen,rect,text],...]
__declspec(dllexport) long colors(TaggedData*, long, TaggedData* result) {
    size_t cap = 64 + (size_t)kInventorySize * 64;
    char* buf = (char*)malloc(cap);
    if (!buf) return ReturnString(result, "[]");
    size_t n = 0;
    buf[n++] = '[';
    for (int i = 0; i < kInventorySize; i++) {
        const InventoryEntry& e = g_inventory[i];
        if (e.used != 1) continue;
        n += snprintf(buf + n, cap - n, "%s[\"%08X\",%ld,%ld,%ld,%ld]", n > 1 ? "," : "", (unsigned int)e.key,
            e.count[kSourceBrush], e.count[kSourcePen], e.count[kSourceRect], e.count[kSourceText]);
    }
    snprintf(buf + n, cap - n, "]");
    result->type = kTypeString;
    result->data.string = buf;
    return kESErrOK;
}

// Appends to a JSON buffer; false (and nothing added) when it wouldn't fit, so callers stop instead of running
// past the end (snprintf returns the length it wanted, not what it wrote).
static bool Append(char* buf, size_t cap, size_t& n, const char* fmt, ...) {
    if (n >= cap) return false;
    va_list args;
    va_start(args, fmt);
    int w = vsnprintf(buf + n, cap - n, fmt, args);
    va_end(args);
    if (w < 0 || (size_t)w >= cap - n) { buf[n] = 0; return false; }
    n += (size_t)w;
    return true;
}

// UTF-8 text made safe inside a JSON string: quotes and backslashes become ', control characters are dropped.
static void JsonSafe(char* s) {
    char* out = s;
    for (char* c = s; *c; c++) {
        if ((unsigned char)*c < 0x20) continue;
        *out++ = (*c == '"' || *c == '\\') ? '\'' : *c;
    }
    *out = 0;
}

// clears(): every viewer fill color seen since load, with the calling module:
// [["RRGGBBAA","fill","aedisplay.dll",count],...]
__declspec(dllexport) long clears(TaggedData*, long, TaggedData* result) {
    size_t cap = 64 + sizeof g_clearLog / sizeof g_clearLog[0] * 160;
    char* buf = (char*)malloc(cap);
    if (!buf) return ReturnString(result, "[]");
    size_t n = 0;
    buf[n++] = '[';
    for (const auto& e : g_clearLog) {
        if (e.used != 1) continue;
        wchar_t path[MAX_PATH] = L"?";
        if (e.module) GetModuleFileNameW((HMODULE)e.module, path, MAX_PATH);
        const wchar_t* name = wcsrchr(path, L'\\');
        char name8[3 * MAX_PATH] = "?";
        WideCharToMultiByte(CP_UTF8, 0, name ? name + 1 : path, -1, name8, sizeof name8, nullptr, nullptr);
        JsonSafe(name8);
        if (!Append(buf, cap - 2, n, "%s[\"%08X\",\"%s\",\"%s\",%ld]", n > 1 ? "," : "", e.key, kApiNames[e.api], name8, e.count)) break;
    }
    buf[n++] = ']';
    buf[n] = 0;
    result->type = kTypeString;
    result->data.string = buf;
    return kESErrOK;
}

__declspec(dllexport) long fillProbe(TaggedData*, long, TaggedData* result) {
    InterlockedExchange(&g_fillProbed, 0); // re-arm for the next fill
    return ReturnString(result, g_fillProbe[0] ? g_fillProbe : "{}");
}

// backgrounds(viewerImagePath, viewerOpacity, panelImagePath, panelOpacity): background images for the
// composition viewer's pasteboard and for panel backgrounds. Empty path = none. Returns status JSON.
// (Kept for older loader scripts; same as two layers: viewer, and fitted to each panel.)
__declspec(dllexport) long backgrounds(TaggedData* argv, long argc, TaggedData* result) {
    double viewerOpacity = 0, panelOpacity = 0;
    if (argc < 4 || argv[0].type != kTypeString || argv[2].type != kTypeString ||
        !Num(argv[1], viewerOpacity) || !Num(argv[3], panelOpacity))
        return kESErrBadArgumentList;
    g_bgError[0] = 0;
    size_t cap = strlen(argv[0].data.string) + strlen(argv[2].data.string) + 128;
    char* spec = (char*)malloc(cap);
    if (!spec) return kESErrBadArgumentList;
    snprintf(spec, cap, "%s|viewer||0.5|0.5|1|0|%.3f\n%s|each||0.5|0.5|1|0|%.3f",
        argv[0].data.string, viewerOpacity, argv[2].data.string, panelOpacity);
    SetLayers(spec);
    free(spec);
    if (LayerCount() > 0) InstallAll();
    Repaint();
    return Status(result);
}

// layers("path|target|panel|x|y|scale|rotation|opacity\n..."): background image layers (see "Background
// image layers"). An empty string removes them. Returns status JSON.
__declspec(dllexport) long layers(TaggedData* argv, long argc, TaggedData* result) {
    if (argc < 1 || argv[0].type != kTypeString) return kESErrBadArgumentList;
    g_bgError[0] = 0;
    SetLayers(argv[0].data.string);
    if (LayerCount() > 0) InstallAll();
    Repaint();
    // Panels repaint on the theme notification; the viewer redraws when its frame is next drawn.
    if (g_mainRoot && IsWindow(g_mainRoot)) RedrawWindow(g_mainRoot, nullptr, nullptr, RDW_INVALIDATE | RDW_ALLCHILDREN);
    return Status(result);
}

// animate(fps): how often animated layers (GIFs, videos) advance, 0..30 a second; 0 holds them on their first
// frame. Returns status JSON.
__declspec(dllexport) long animate(TaggedData* argv, long argc, TaggedData* result) {
    double fps = 12;
    if (argc < 1 || !Num(argv[0], fps)) return kESErrBadArgumentList;
    if (!std::isfinite(fps)) fps = 12;
    InterlockedExchange(&g_animFps, (LONG)(fps < 0 ? 0 : fps > 30 ? 30 : fps));
    StartAnimation();
    if (g_mainRoot && IsWindow(g_mainRoot)) RedrawWindow(g_mainRoot, nullptr, nullptr, RDW_INVALIDATE | RDW_ALLCHILDREN);
    return Status(result);
}

// dumpLayer(index, path): diagnostics. Writes the layer's first frame as raw premultiplied BGRA to path and
// returns {"w":..,"h":..,"frames":..,"totalMs":..}.
__declspec(dllexport) long dumpLayer(TaggedData* argv, long argc, TaggedData* result) {
    double index = 0;
    if (argc < 2 || !Num(argv[0], index) || argv[1].type != kTypeString) return kESErrBadArgumentList;
    LayerSet* set = AcquireLayers();
    char buf[200] = "{}";
    int i = (int)index;
    if (set && i >= 0 && i < set->count && set->layers[i].image) {
        const BgImage* im = set->layers[i].image;
        wchar_t path[MAX_PATH];
        MultiByteToWideChar(CP_UTF8, 0, argv[1].data.string, -1, path, MAX_PATH);
        FILE* f = nullptr;
        if (_wfopen_s(&f, path, L"wb") == 0 && f) { fwrite(im->pixels, 4, (size_t)im->w * im->h, f); fclose(f); }
        snprintf(buf, sizeof buf, "{\"w\":%d,\"h\":%d,\"frames\":%d,\"totalMs\":%d}", im->w, im->h, im->frames, im->totalMs);
    }
    ReleaseLayers(set);
    return ReturnString(result, buf);
}

// paintLog(): the last panel-background fills, newest last:
// [[source(0 rect,1 shape),"RRGGBBAA",l,t,r,b,"hwnd"],...]
__declspec(dllexport) long paintLog(TaggedData*, long, TaggedData* result) {
    size_t cap = 64 + 256 * 120;
    char* buf = (char*)malloc(cap);
    if (!buf) return ReturnString(result, "[]");
    size_t n = 0;
    buf[n++] = '[';
    LONG last = g_paintLogNext;
    for (LONG k = last - 255; k <= last; k++) {
        const PaintLogEntry& e = g_paintLog[k & 255];
        if (!e.key) continue;
        n += snprintf(buf + n, cap - n, "%s[%d,\"%08X\",%.0f,%.0f,%.0f,%.0f,\"%p\"]", n > 1 ? "," : "",
            e.source, e.key, e.l, e.t, e.r, e.b, (void*)e.hwnd);
    }
    snprintf(buf + n, cap - n, "]");
    result->type = kTypeString;
    result->data.string = buf;
    return kESErrOK;
}

// panelKeys("323232FF,393939FF"): the exact greys (RGBA8) that count as panel backgrounds for image layers.
__declspec(dllexport) long panelKeys(TaggedData* argv, long argc, TaggedData* result) {
    if (argc < 1 || argv[0].type != kTypeString || !argv[0].data.string) return kESErrBadArgumentList;
    unsigned int keys[8] = {};
    int n = 0;
    for (const char* p = argv[0].data.string; *p && n < 8;) {
        unsigned int k;
        if (sscanf_s(p, "%8x", &k) == 1) keys[n++] = k;
        const char* comma = strchr(p, ',');
        if (!comma) break;
        p = comma + 1;
    }
    if (n > 0) for (int i = 0; i < 8; i++) g_panelKeys[i] = keys[i];
    Repaint();
    return Status(result);
}

// panels(): windows that painted panel backgrounds: [{"title":..,"class":..,"x":..,"y":..,"w":..,"h":..},...]
// (position relative to the top-level window). For finding panel names to target.
__declspec(dllexport) long panels(TaggedData*, long, TaggedData* result) {
    size_t cap = 64 + 64 * 400;
    char* buf = (char*)malloc(cap);
    if (!buf) return ReturnString(result, "[]");
    size_t n = 0;
    buf[n++] = '[';
    for (const auto& p : g_painted) {
        if (!p.hwnd || !IsWindow(p.hwnd)) continue;
        wchar_t title[128], cls[64];
        if (!TabName(p.hwnd, title, 128)) PanelTitle(p.hwnd, title, 128);
        GetClassNameW(p.hwnd, cls, 64);
        char t8[384] = "", c8[192] = "";
        WideCharToMultiByte(CP_UTF8, 0, title, -1, t8, sizeof t8, nullptr, nullptr);
        WideCharToMultiByte(CP_UTF8, 0, cls, -1, c8, sizeof c8, nullptr, nullptr);
        t8[sizeof t8 - 1] = 0;
        c8[sizeof c8 - 1] = 0;
        JsonSafe(t8);
        JsonSafe(c8);
        if (!Append(buf, cap - 2, n, "%s{\"title\":\"%s\",\"class\":\"%s\",\"x\":%ld,\"y\":%ld,\"w\":%ld,\"h\":%ld,\"timeline\":%s}", n > 1 ? "," : "",
            t8, c8, p.rect.left, p.rect.top, p.rect.right - p.rect.left, p.rect.bottom - p.rect.top, IsTimeline(p.hwnd) ? "true" : "false")) break;
    }
    buf[n++] = ']';
    buf[n] = 0;
    result->type = kTypeString;
    result->data.string = buf;
    return kESErrOK;
}

__declspec(dllexport) long resetColors(TaggedData*, long, TaggedData* result) {
    for (auto& e : g_inventory) for (auto& c : e.count) InterlockedExchange(&c, 0);
    return ReturnString(result, "ok");
}

// palette(strength, "#bg,#panel,#surface,#textDim,#text,#accent"): full color theme. Returns status JSON.
__declspec(dllexport) long palette(TaggedData* argv, long argc, TaggedData* result) {
    double strength;
    if (argc < 2 || !Num(argv[0], strength) || argv[1].type != kTypeString || !argv[1].data.string) return kESErrBadArgumentList;
    Rgb c[6];
    const char* p = argv[1].data.string;
    for (int i = 0; i < 6; i++) {
        if (!ParseHex(p, c[i])) return ReturnString(result, "{\"error\":\"palette needs 6 colors\"}");
        const char* comma = strchr(p, ',');
        if (i < 5 && !comma) return ReturnString(result, "{\"error\":\"palette needs 6 colors\"}");
        if (comma) p = comma + 1;
    }
    Settings s = g_settings[g_active & 1]; // keeps the override table
    s.mode = 2;
    s.strength = Clamp01(strength);
    BuildPalette(s.palette, c[0], c[1], c[2], c[3], c[4], c[5]);
    if (s.strength > 0) InstallAll();
    Publish(s);
    Repaint();
    return Status(result);
}

// fonts(family, scale): UI font family ("" keeps AE's) and size multiplier (0.8..1.3). Text created after this
// call uses it; everything picks it up fully after AE restarts with the loader.
__declspec(dllexport) long fonts(TaggedData* argv, long argc, TaggedData* result) {
    double scale = 1.0;
    if (argc < 1 || argv[0].type != kTypeString || !argv[0].data.string) return kESErrBadArgumentList;
    if (argc >= 2) Num(argv[1], scale);
    if (!std::isfinite(scale)) scale = 1.0; // NaN passes the plain clamps below
    scale = scale < 0.8 ? 0.8 : scale > 1.3 ? 1.3 : scale;
    wchar_t family[64] = {};
    MultiByteToWideChar(CP_UTF8, 0, argv[0].data.string, -1, family, 63);
    if (family[0] || scale != 1.0) {
        HMODULE self;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&HookedCreateTextFormat, &self);
        __try { InstallFontHooks(); }
        __except (EXCEPTION_EXECUTE_HANDLER) { g_fontError = "fault while installing"; }
    }
    g_fontScale = (float)scale;
    wcsncpy_s(g_fontFamily, family, _TRUNCATE);
    Repaint();
    return Status(result);
}

// off(): back to AE's own colors (overrides cleared too). The hooks stay in place and pass everything through.
__declspec(dllexport) long off(TaggedData*, long, TaggedData* result) {
    static Settings s; // zeroed; static because Settings is large
    Publish(s);
    Repaint();
    return Status(result);
}

__declspec(dllexport) long status(TaggedData*, long, TaggedData* result) { return Status(result); }

} // extern "C"
