// AE Theme Studio: the Mac add-on that recolors After Effects' interface.
//
// After Effects loads it from a script (new ExternalObject), as on Windows. After Effects keeps tables that say
// which routine to call for "new brush", "new pen" and "paint rectangle"; the add-on puts its own routine in
// those places. Each one swaps the color it is handed for the theme's and then calls After Effects' own routine.
// Nothing in After Effects' files is changed, and quitting After Effects removes every trace.
//
// The color logic between the two "Color mapping" lines is the Windows add-on's, word for word
// (native/AeInterfaceTint/AeInterfaceTint.cpp), so the two can later share one file.

#include <dlfcn.h>
#include <mach-o/dyld.h>
#include <mach-o/loader.h>
#include <mach/mach.h>
#include <mach/mach_vm.h>
#include <math.h>
#include <sched.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>

// The Windows names the color logic uses.
typedef int LONG;
#define InterlockedIncrement(p) __sync_add_and_fetch(p, 1)
#define InterlockedCompareExchange(p, value, expected) __sync_val_compare_and_swap(p, expected, value)
#define InterlockedExchange(p, value) __sync_lock_test_and_set(p, value)
#define MemoryBarrier() __sync_synchronize()
#define YieldProcessor() sched_yield()

// ---------------------------------------------------------------- ExtendScript ABI (SoSharedLibDefs.h)

struct TaggedData {
    union { long intval; double fltval; char* string; } data;
    long type;
    long filler;
};
enum { kTypeBool = 2, kTypeDouble = 3, kTypeString = 4, kTypeInteger = 123, kTypeUInteger = 124 };
enum { kESErrOK = 0, kESErrBadArgumentList = 19 };

static bool Num(const TaggedData& t, double& out) {
    switch (t.type) {
    case kTypeDouble: out = t.data.fltval; return true;
    case kTypeInteger: out = (double)t.data.intval; return true;
    case kTypeUInteger: out = (double)(unsigned long)t.data.intval; return true;
    case kTypeBool: out = t.data.intval ? 1 : 0; return true;
    default: return false;
    }
}

// ---------------------------------------------------------------- Color mapping (from the Windows add-on)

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

// ---------------------------------------------------------------- Color mapping ends

// ---------------------------------------------------------------- Stepping in

struct Hook { const char* name; const char* symbol; const char* table; void* replacement; void* original; void** entry; };

static void* HookedNewBrush(void* self, const ColorRGBA* color);
static void* HookedNewPen(void* self, const ColorRGBA* color, float width);
static void HookedPaintRect(void* self, const ColorRGBA* color, const void* rect);

static Hook g_hooks[] = {
    { "NewBrush", "_ZNK5dvaui7drawbot10OSSupplier8NewBrushERKNS0_9ColorRGBAE", "_ZTVN5dvaui7drawbot10OSSupplierE", (void*)&HookedNewBrush },
    { "NewPen", "_ZNK5dvaui7drawbot10OSSupplier6NewPenERKNS0_9ColorRGBAEf", "_ZTVN5dvaui7drawbot10OSSupplierE", (void*)&HookedNewPen },
    { "PaintRect", "_ZN5dvaui7drawbot18OSSurfaceInterface9PaintRectERKNS0_9ColorRGBAERKN7dvacore4geom5RectTIfEE", "_ZTVN5dvaui7drawbot18OSSurfaceInterfaceE", (void*)&HookedPaintRect },
};
static bool g_installed, g_repaints;
static const char* g_error = "";

static void* HookedNewBrush(void* self, const ColorRGBA* color) {
    ColorRGBA out;
    if (Tint(*color, out, kSourceBrush)) color = &out;
    return ((void* (*)(void*, const ColorRGBA*))g_hooks[0].original)(self, color);
}
static void* HookedNewPen(void* self, const ColorRGBA* color, float width) {
    ColorRGBA out;
    if (Tint(*color, out, kSourcePen)) color = &out;
    return ((void* (*)(void*, const ColorRGBA*, float))g_hooks[1].original)(self, color, width);
}
static void HookedPaintRect(void* self, const ColorRGBA* color, const void* rect) {
    ColorRGBA out;
    if (Tint(*color, out, kSourceRect)) color = &out;
    ((void (*)(void*, const ColorRGBA*, const void*))g_hooks[2].original)(self, color, rect);
}

static FILE* Open(const char* file, const char* mode) {
    char path[1024];
    const char* home = getenv("HOME");
    snprintf(path, sizeof path, "%s/Library/Application Support/AeThemeStudio/%s", home ? home : "", file);
    return fopen(path, mode);
}

// Reads memory without any chance of a crash: a bad address gives "no" instead.
static bool Peek(const void* address, void* into, size_t bytes) {
    mach_vm_size_t got = 0;
    return mach_vm_read_overwrite(mach_task_self(), (mach_vm_address_t)(uintptr_t)address, bytes,
                                  (mach_vm_address_t)(uintptr_t)into, &got) == KERN_SUCCESS && got == bytes;
}

// Writes one table entry: the table is read-only, so its page is opened for writing and closed again.
static bool SetEntry(void** entry, void* value) {
    uintptr_t page = (uintptr_t)getpagesize(), start = (uintptr_t)entry & ~(page - 1);
    if (mprotect((void*)start, page, PROT_READ | PROT_WRITE) != 0) return false;
    *entry = value;
    mprotect((void*)start, page, PROT_READ);
    return true;
}

// After Effects' drawing code, already loaded in this program.
static void* Dvaui() {
    static void* handle;
    for (uint32_t i = 0, n = _dyld_image_count(); !handle && i < n; i++) {
        const char* name = _dyld_get_image_name(i);
        const char* ending = "/dvaui.framework/Versions/A/dvaui";
        size_t length = name ? strlen(name) : 0, tail = strlen(ending);
        if (length >= tail && strcmp(name + length - tail, ending) == 0) handle = dlopen(name, RTLD_NOLOAD | RTLD_LAZY);
    }
    return handle;
}

// Reading only: lists every place in After Effects' own files that points at one of its drawing routines (other
// classes' tables, other parts' import slots). Written to slots.txt; says what else may need redirecting.
static void ListSlots(void* dvaui) {
    static const char* const names[] = { "NewBrush", "NewPen", "PaintRect", "FillPath", "DrawStringImpl" };
    void* targets[5] = { g_hooks[0].original, g_hooks[1].original, g_hooks[2].original,
        dlsym(dvaui, "_ZN5dvaui7drawbot18OSSurfaceInterface8FillPathERKNS0_14BrushInterfaceERKNS0_13PathInterfaceENS0_8FillTypeE"),
        dlsym(dvaui, "_ZN5dvaui7drawbot18OSSurfaceInterface14DrawStringImplERKNS0_14BrushInterfaceERKNS0_13FontInterfaceEPKtRKN7dvacore4geom6PointTIfEENS0_13TextAlignmentE") };
    FILE* out = Open("slots.txt", "w");
    if (!out) return;
    for (uint32_t i = 0, n = _dyld_image_count(); i < n; i++) {
        const char* path = _dyld_get_image_name(i);
        const mach_header_64* header = (const mach_header_64*)_dyld_get_image_header(i);
        if (!path || !strstr(path, ".app/Contents/") || !header || header->magic != MH_MAGIC_64) continue;
        intptr_t slide = _dyld_get_image_vmaddr_slide(i);
        const load_command* command = (const load_command*)(header + 1);
        for (uint32_t c = 0; c < header->ncmds; c++, command = (const load_command*)((const char*)command + command->cmdsize)) {
            if (command->cmd != LC_SEGMENT_64) continue;
            const segment_command_64* segment = (const segment_command_64*)command;
            if (strncmp(segment->segname, "__DATA", 6) != 0 && strncmp(segment->segname, "__AUTH", 6) != 0) continue;
            const section_64* section = (const section_64*)(segment + 1);
            for (uint32_t s = 0; s < segment->nsects; s++, section++) {
                if ((section->flags & SECTION_TYPE) == S_ZEROFILL || (section->addr & 7)) continue;
                int found[5] = {};
                static uintptr_t words[2048];
                for (uint64_t offset = 0; offset < section->size; offset += sizeof words) {
                    uint64_t bytes = section->size - offset < sizeof words ? section->size - offset : sizeof words;
                    if (!Peek((const void*)(uintptr_t)(section->addr + slide + offset), words, (size_t)(bytes & ~7ull))) continue;
                    for (uint64_t w = 0; w < bytes / 8; w++)
                        for (int t = 0; t < 5; t++) if (targets[t] && (void*)words[w] == targets[t]) found[t]++;
                }
                for (int t = 0; t < 5; t++)
                    if (found[t]) fprintf(out, "%s: %d in %s %.16s,%.16s\n", names[t], found[t], strrchr(path, '/') + 1, segment->segname, section->sectname);
            }
        }
    }
    fclose(out);
}

static void InstallAll() {
    if (g_installed || g_error[0]) return;
    Dl_info me;
    void* dvaui = Dvaui();
    // Stay loaded for as long as After Effects runs: the tables must never point at code that has gone away.
    if (!dladdr((void*)&InstallAll, &me) || !me.dli_fname || !dlopen(me.dli_fname, RTLD_NOW)) { g_error = "the add-on could not stay loaded"; return; }
    if (!dvaui) { g_error = "After Effects' drawing code was not found"; return; }
    for (Hook& hook : g_hooks) {
        void** table = (void**)dlsym(dvaui, hook.table);
        hook.original = dlsym(dvaui, hook.symbol);
        for (int slot = 0; table && hook.original && !hook.entry && slot < 64; slot++) {
            void* entry = nullptr;
            if (!Peek(table + 2 + slot, &entry, sizeof entry)) break;
            if (entry == hook.original) hook.entry = table + 2 + slot;
        }
        if (!hook.entry) { g_error = "a table entry was not found (another copy of the add-on is active, or this After Effects is built differently): quit and reopen After Effects"; return; }
    }
    ListSlots(dvaui);
    for (Hook& hook : g_hooks)
        if (!SetEntry(hook.entry, hook.replacement)) g_error = "a table entry could not be written";
    g_installed = true;
}

// Asks dvaui to redraw with the theme (dvaui::ui::Theme::Get().NotifyThemeChanged()), as on Windows.
static void Repaint() {
    void* dvaui = Dvaui();
    if (!dvaui) return;
    auto get = (void* (*)())dlsym(dvaui, "_ZN5dvaui2ui5Theme3GetEv");
    auto notify = (void (*)(const void*))dlsym(dvaui, "_ZNK5dvaui2ui5Theme18NotifyThemeChangedEv");
    g_repaints = get && notify;
    if (g_repaints) if (void* theme = get()) notify(theme);
}

// What the Apply and Turn off files read back.
static long Done(TaggedData* result) {
    const Settings& st = g_settings[g_active & 1];
    if (FILE* out = Open("status.txt", "w")) {
        fprintf(out, "state=%s\nmode=%d\nstrength=%.3f\noverrides=%d\ninstalled=%d\nredraw=%s\nseen=%d\nchanged=%d\nerror=%s\n",
                st.mode || st.overrideCount ? "on" : "off", st.mode, st.strength, st.overrideCount, g_installed ? 1 : 0,
                g_repaints ? "asked" : "not available", (int)g_seen, (int)g_tinted, g_error);
        fclose(out);
    }
    result->type = kTypeInteger;
    result->data.intval = g_error[0] ? 0 : 1;
    return kESErrOK;
}

// ---------------------------------------------------------------- Exports

extern "C" {

long ESGetVersion() { return 1; }
char* ESInitialize(const TaggedData**, long) { return (char*)"palette,overrides,colors,off"; }
void ESTerminate() {}
void ESFreeMem(void* p) { free(p); }

static float Clamp01(double v) { return (float)(v < 0 ? 0 : v > 1 ? 1 : v); }

static bool ParseHex(const char* p, Rgb& out) {
    if (*p == '#') p++;
    unsigned int value;
    if (sscanf(p, "%6x", &value) != 1) return false;
    out = { ((value >> 16) & 0xFF) / 255.0f, ((value >> 8) & 0xFF) / 255.0f, (value & 0xFF) / 255.0f };
    return true;
}

// palette(strength, "#bg,#panel,#surface,#textDim,#text,#accent"): full color theme.
long palette(TaggedData* argv, long argc, TaggedData* result) {
    double strength;
    if (argc < 2 || !Num(argv[0], strength) || argv[1].type != kTypeString || !argv[1].data.string) return kESErrBadArgumentList;
    Rgb c[6];
    const char* p = argv[1].data.string;
    for (int i = 0; i < 6; i++) {
        const char* comma = strchr(p, ',');
        if (!ParseHex(p, c[i]) || (i < 5 && !comma)) return kESErrBadArgumentList;
        if (comma) p = comma + 1;
    }
    Settings s = g_settings[g_active & 1]; // keeps the override table
    s.mode = 2;
    s.strength = Clamp01(strength);
    BuildPalette(s.palette, c[0], c[1], c[2], c[3], c[4], c[5]);
    if (s.strength > 0) InstallAll();
    Publish(s);
    Repaint();
    return Done(result);
}

// overrides("RRGGBBAA=RRGGBB;RRGGBBAA=RRGGBB;..."): exact-color replacements, checked before the palette.
long overrides(TaggedData* argv, long argc, TaggedData* result) {
    if (argc < 1 || argv[0].type != kTypeString || !argv[0].data.string) return kESErrBadArgumentList;
    Settings s = g_settings[g_active & 1];
    s.overrideCount = 0;
    const char* p = argv[0].data.string;
    while (*p && s.overrideCount < kMaxOverrides) {
        unsigned int key, value;
        if (sscanf(p, "%8x=%6x", &key, &value) == 2) {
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
    return Done(result);
}

// colors(): writes every distinct color After Effects has drawn since the add-on stepped in to colors.txt, one
// "RRGGBBAA brush pen rect" line each, so the exact colors of this After Effects can be compared with Windows.
long colors(TaggedData*, long, TaggedData* result) {
    if (FILE* out = Open("colors.txt", "w")) {
        for (const InventoryEntry& e : g_inventory)
            if (e.used == 1) fprintf(out, "%08X %d %d %d\n", (unsigned int)e.key, (int)e.count[kSourceBrush], (int)e.count[kSourcePen], (int)e.count[kSourceRect]);
        fclose(out);
    }
    return Done(result);
}

// off(): After Effects' own colors again. The add-on stays in place and passes every color through untouched.
long off(TaggedData*, long, TaggedData* result) {
    static Settings s; // zeroed; static because Settings is large
    Publish(s);
    Repaint();
    return Done(result);
}

} // extern "C"
