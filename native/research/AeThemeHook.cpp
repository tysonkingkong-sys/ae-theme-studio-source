// AeThemeHook: an ExtendScript ExternalObject library that drives the live UI theme of
// After Effects through the public exports of Adobe's dvaui.dll (dvaui::ui::Theme).
// Nothing on disk is modified: changes last until AE restarts or they are reset.
//
// ExtendScript usage:
//   var lib = new ExternalObject("lib:" + pathToDll);
//   lib.info();                      // JSON: exports found, brightness, theme type
//   lib.getColor(6004269);           // "r,g,b,a" for a theme color id
//   lib.setTint(r, g, b, a);         // dvaui::ui::Theme::SetTinting
//   lib.setColor(id, r, g, b, a);    // dvaui::ui::Theme::SetColor
//   lib.refresh();                   // NotifyThemeChanged

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cmath>

// ---- ExtendScript external object ABI (SoSharedLibDefs.h) ----
struct TaggedData {
    union { long intval; double fltval; char* string; } data;
    long type;
    long filler;
};
enum { kTypeUndefined = 0, kTypeBool = 2, kTypeDouble = 3, kTypeString = 4, kTypeInteger = 123, kTypeUInteger = 124 };
enum { kESErrOK = 0, kESErrBadArgumentList = 19, kESErrSyntax = 1 };

// ---- dvaui types (layout assumed: 4 floats, like the AE SDK's DRAWBOT_ColorRGBA) ----
struct ColorRGBA { float r, g, b, a; };

using GetFn = void* (*)();                                        // static Theme& Theme::Get()
using SetTintingFn = void (*)(void* self, const ColorRGBA* byValue); // by-value 16-byte struct = hidden pointer on x64
using SetColorFn = void (*)(void* self, size_t id, const ColorRGBA* color);
using GetColorFn = const ColorRGBA* (*)(const void* self, size_t id);
using HasColorFn = bool (*)(const void* self, size_t id);
using GetBrightnessFn = float (*)(const void* self);
using NotifyFn = void (*)(const void* self);

static struct {
    HMODULE dvaui = nullptr;
    GetFn get = nullptr;
    SetTintingFn setTinting = nullptr;
    SetColorFn setColor = nullptr;
    GetColorFn getColor = nullptr;       // Theme::GetColor (base implementation)
    GetColorFn kteGetColor = nullptr;    // KeyframeThemeEditor::GetColor
    HasColorFn hasColor = nullptr;
    GetBrightnessFn getBrightness = nullptr;
    NotifyFn notify = nullptr;
    void* kteVtables[2] = {};
} api;

static void Resolve() {
    if (api.dvaui) return;
    api.dvaui = GetModuleHandleW(L"dvaui.dll");
    if (!api.dvaui) return;
    auto P = [](const char* n) { return (void*)GetProcAddress(api.dvaui, n); };
    api.get = (GetFn)P("?Get@Theme@ui@dvaui@@SAAEAV123@XZ");
    api.setTinting = (SetTintingFn)P("?SetTinting@Theme@ui@dvaui@@QEAAXVColorRGBA@drawbot@3@@Z");
    api.setColor = (SetColorFn)P("?SetColor@Theme@ui@dvaui@@QEAAX_KAEBVColorRGBA@drawbot@3@@Z");
    api.getColor = (GetColorFn)P("?GetColor@Theme@ui@dvaui@@UEBAAEBVColorRGBA@drawbot@3@_K@Z");
    api.kteGetColor = (GetColorFn)P("?GetColor@KeyframeThemeEditor@ui@dvaui@@UEBAAEBVColorRGBA@drawbot@3@_K@Z");
    api.hasColor = (HasColorFn)P("?HasColor@Theme@ui@dvaui@@UEBA_N_K@Z");
    api.getBrightness = (GetBrightnessFn)P("?GetBrightness@Theme@ui@dvaui@@QEBAMXZ");
    api.notify = (NotifyFn)P("?NotifyThemeChanged@Theme@ui@dvaui@@QEBAXXZ");
    api.kteVtables[0] = P("??_7KeyframeThemeEditor@ui@dvaui@@6BRefCountedImplementation@utility@dvacore@@@");
    api.kteVtables[1] = P("??_7KeyframeThemeEditor@ui@dvaui@@6BRefCountedInterface@utility@dvacore@@@");
}

static void* Theme() {
    Resolve();
    if (!api.get) return nullptr;
    __try { return api.get(); } __except (EXCEPTION_EXECUTE_HANDLER) { return nullptr; }
}

static bool IsKeyframeTheme(void* t) {
    __try {
        void* vptr = *(void**)t;
        return vptr && (vptr == api.kteVtables[0] || vptr == api.kteVtables[1]);
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

static long ReturnString(TaggedData* result, const char* text) {
    size_t n = strlen(text) + 1;
    char* s = (char*)malloc(n);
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

static bool SafeGetColor(GetColorFn fn, void* t, size_t id, ColorRGBA& out) {
    if (!fn) return false;
    __try { const ColorRGBA* c = fn(t, id); if (!c) return false; out = *c; return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

static bool SafeHasColor(void* t, size_t id, bool& out) {
    if (!api.hasColor) return false;
    __try { out = api.hasColor(t, id); return true; } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

static bool SafeNotify(void* t) {
    if (!api.notify) return false;
    __try { api.notify(t); return true; } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

extern "C" {

__declspec(dllexport) long ESGetVersion() { return 1; }

__declspec(dllexport) char* ESInitialize(const TaggedData**, long) {
    Resolve();
    return (char*)"info,getColor,setTint,setColor,refresh,registry,kteColor,kteTint,probe,scan,scanc,vget,vset,update,hook,unhook,stats,hookApp,unhookApp,hookBrush,unhookBrush,brushStats,hookFill,unhookFill,fillStats,hookD2D,setTintD2D,unhookD2D,d2dStats,hookPaintRect,unhookPaintRect,paintStats";
}

__declspec(dllexport) void ESTerminate() {}

__declspec(dllexport) void ESFreeMem(void* p) { free(p); }

__declspec(dllexport) long info(TaggedData*, long, TaggedData* result) {
    void* t = Theme();
    char buf[1024];
    float brightness = -1;
    if (t && api.getBrightness) {
        __try { brightness = api.getBrightness(t); } __except (EXCEPTION_EXECUTE_HANDLER) { brightness = -2; }
    }
    snprintf(buf, sizeof buf,
        "{\"dvaui\":%s,\"get\":%s,\"setTinting\":%s,\"setColor\":%s,\"getColor\":%s,\"notify\":%s,"
        "\"theme\":\"%p\",\"keyframeTheme\":%s,\"brightness\":%.6f}",
        api.dvaui ? "true" : "false", api.get ? "true" : "false", api.setTinting ? "true" : "false",
        api.setColor ? "true" : "false", api.getColor ? "true" : "false", api.notify ? "true" : "false",
        t, (t && IsKeyframeTheme(t)) ? "true" : "false", brightness);
    return ReturnString(result, buf);
}

// getColor(id) -> "has=<0|1>;base=r,g,b,a;kte=r,g,b,a"
__declspec(dllexport) long getColor(TaggedData* argv, long argc, TaggedData* result) {
    double id;
    if (argc < 1 || !Num(argv[0], id)) return kESErrBadArgumentList;
    void* t = Theme();
    if (!t) return ReturnString(result, "error: no theme");
    char buf[256];
    int n = 0;
    bool has = false;
    n += snprintf(buf + n, sizeof buf - n, "has=%s", SafeHasColor(t, (size_t)id, has) ? (has ? "1" : "0") : "?");
    ColorRGBA c;
    if (SafeGetColor(api.getColor, t, (size_t)id, c))
        n += snprintf(buf + n, sizeof buf - n, ";base=%.4f,%.4f,%.4f,%.4f", c.r, c.g, c.b, c.a);
    if (IsKeyframeTheme(t) && SafeGetColor(api.kteGetColor, t, (size_t)id, c))
        n += snprintf(buf + n, sizeof buf - n, ";kte=%.4f,%.4f,%.4f,%.4f", c.r, c.g, c.b, c.a);
    return ReturnString(result, buf);
}

// setTint(r, g, b, a) with components 0..1
__declspec(dllexport) long setTint(TaggedData* argv, long argc, TaggedData* result) {
    double v[4];
    if (argc < 4) return kESErrBadArgumentList;
    for (int i = 0; i < 4; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    void* t = Theme();
    if (!t || !api.setTinting) return ReturnString(result, "error: SetTinting unavailable");
    ColorRGBA c{ (float)v[0], (float)v[1], (float)v[2], (float)v[3] };
    __try { api.setTinting(t, &c); } __except (EXCEPTION_EXECUTE_HANDLER) { return ReturnString(result, "error: SetTinting faulted"); }
    SafeNotify(t);
    return ReturnString(result, "ok");
}

// setColor(id, r, g, b, a)
__declspec(dllexport) long setColor(TaggedData* argv, long argc, TaggedData* result) {
    double v[5];
    if (argc < 5) return kESErrBadArgumentList;
    for (int i = 0; i < 5; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    void* t = Theme();
    if (!t || !api.setColor) return ReturnString(result, "error: SetColor unavailable");
    ColorRGBA c{ (float)v[1], (float)v[2], (float)v[3], (float)v[4] };
    __try { api.setColor(t, (size_t)v[0], &c); } __except (EXCEPTION_EXECUTE_HANDLER) { return ReturnString(result, "error: SetColor faulted"); }
    return ReturnString(result, "ok");
}

// ---- Theme registry walk (std::map<ImmutableString, IntrusivePtr<Theme>>, MSVC layout) ----
struct MapNode { MapNode* left; MapNode* parent; MapNode* right; char color; char isnil; };

static void* g_found[64];
static int g_foundCount = 0;

static int WalkNode(MapNode* n, MapNode* head, char* buf, int cap, int pos, int depth) {
    if (!n || n == head || depth > 64) return pos;
    __try {
        if (n->isnil) return pos;
        pos = WalkNode(n->left, head, buf, cap, pos, depth + 1);
        unsigned char* value = (unsigned char*)n + 0x20; // after 3 pointers + color/isnil (+padding)
        pos += snprintf(buf + pos, cap - pos, "{\"node\":\"%p\",\"slots\":[", (void*)n);
        for (int off = 0; off <= 0x30; off += 8) {
            void* p = *(void**)(value + off);
            bool kte = p && IsKeyframeTheme(p);
            pos += snprintf(buf + pos, cap - pos, "%s\"%p%s\"", off ? "," : "", p, kte ? "*KTE" : "");
            if (kte && g_foundCount < 64) {
                bool seen = false;
                for (int i = 0; i < g_foundCount; i++) if (g_found[i] == p) seen = true;
                if (!seen) g_found[g_foundCount++] = p;
            }
        }
        // try to print the key as a C string through one or two indirections
        const char* name = nullptr;
        __try {
            void* k = *(void**)value;
            if (k) {
                const char* c1 = (const char*)k;
                if (c1[0] >= 0x20 && c1[0] < 0x7f) name = c1;
                else { void* k2 = *(void**)k; if (k2 && ((const char*)k2)[0] >= 0x20 && ((const char*)k2)[0] < 0x7f) name = (const char*)k2; }
            }
        } __except (EXCEPTION_EXECUTE_HANDLER) { name = nullptr; }
        char nm[80] = "";
        if (name) { __try { for (int i = 0; i < 79 && name[i] >= 0x20 && name[i] < 0x7f && name[i] != '"' && name[i] != '\\'; i++) { nm[i] = name[i]; nm[i + 1] = 0; } } __except (EXCEPTION_EXECUTE_HANDLER) {} }
        pos += snprintf(buf + pos, cap - pos, "],\"name\":\"%s\"},", nm);
        pos = WalkNode(n->right, head, buf, cap, pos, depth + 1);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        pos += snprintf(buf + pos, cap - pos, "{\"fault\":\"%p\"},", (void*)n);
    }
    return pos;
}

// registry() -> JSON listing registered themes; KTE pointers are marked "*KTE"
__declspec(dllexport) long registry(TaggedData*, long, TaggedData* result) {
    Resolve();
    void* reg = api.dvaui ? (void*)GetProcAddress(api.dvaui,
        "?gThemeRegistry@Theme@ui@dvaui@@0V?$map@VImmutableString@utility@dvacore@@V?$IntrusivePtr@VTheme@ui@dvaui@@@RefCountedInterface@23@U?$less@VImmutableString@utility@dvacore@@@std@@V?$allocator@U?$pair@$$CBVImmutableString@utility@dvacore@@V?$IntrusivePtr@VTheme@ui@dvaui@@@RefCountedInterface@23@@std@@@7@@std@@A") : nullptr;
    static char buf[16384];
    int pos = 0;
    g_foundCount = 0;
    if (!reg) return ReturnString(result, "error: no registry export");
    __try {
        MapNode* head = *(MapNode**)reg;
        size_t size = *(size_t*)((char*)reg + 8);
        pos += snprintf(buf + pos, sizeof buf - pos, "{\"size\":%zu,\"themes\":[", size);
        if (head) pos = WalkNode(head->parent, head, buf, sizeof buf - 64, pos, 0); // root = head->parent
        if (buf[pos - 1] == ',') pos--;
        pos += snprintf(buf + pos, sizeof buf - pos, "]}");
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return ReturnString(result, "error: registry faulted");
    }
    return ReturnString(result, buf);
}

static void* ThemeArg(TaggedData* argv, long argc, int index) {
    double idx;
    if (argc > index && Num(argv[index], idx) && idx >= 0) {
        int i = (int)idx;
        return i < g_foundCount ? g_found[i] : nullptr;
    }
    return Theme();
}

// kteGetColor(themeIndex, id): read a color from a registry KTE theme found by registry()
__declspec(dllexport) long kteColor(TaggedData* argv, long argc, TaggedData* result) {
    double id;
    if (argc < 2 || !Num(argv[1], id)) return kESErrBadArgumentList;
    void* t = ThemeArg(argv, argc, 0);
    if (!t) return ReturnString(result, "error: no theme");
    char buf[160];
    ColorRGBA c;
    bool has = false;
    int n = snprintf(buf, sizeof buf, "has=%s", SafeHasColor(t, (size_t)id, has) ? (has ? "1" : "0") : "?");
    if (SafeGetColor(api.kteGetColor, t, (size_t)id, c)) snprintf(buf + n, sizeof buf - n, ";kte=%.4f,%.4f,%.4f,%.4f", c.r, c.g, c.b, c.a);
    return ReturnString(result, buf);
}

// kteTint(themeIndex, r, g, b, a): SetTinting on a registry theme, then notify both it and the global theme
__declspec(dllexport) long kteTint(TaggedData* argv, long argc, TaggedData* result) {
    double v[4];
    if (argc < 5) return kESErrBadArgumentList;
    for (int i = 0; i < 4; i++) if (!Num(argv[i + 1], v[i])) return kESErrBadArgumentList;
    void* t = ThemeArg(argv, argc, 0);
    if (!t || !api.setTinting) return ReturnString(result, "error: no theme");
    ColorRGBA c{ (float)v[0], (float)v[1], (float)v[2], (float)v[3] };
    __try { api.setTinting(t, &c); } __except (EXCEPTION_EXECUTE_HANDLER) { return ReturnString(result, "error: SetTinting faulted"); }
    SafeNotify(t);
    if (void* g = Theme()) SafeNotify(g);
    return ReturnString(result, "ok");
}

static void RttiName(void* obj, char* out, size_t cap) {
    out[0] = 0;
    __try {
        void** vptr = *(void***)obj;
        unsigned char* col = (unsigned char*)vptr[-1];
        DWORD tdRva = *(DWORD*)(col + 12), selfRva = *(DWORD*)(col + 20);
        unsigned char* base = col - selfRva;
        const char* name = (const char*)(base + tdRva + 16);
        size_t i = 0;
        for (; i + 1 < cap && name[i]; i++) out[i] = (name[i] == '"' || name[i] == '\\') ? '_' : name[i];
        out[i] = 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) { snprintf(out, cap, "?"); }
}

static int SlotOf(void** vtable, void* fn) {
    __try { for (int i = 0; i < 128; i++) if (vtable[i] == fn) return i; } __except (EXCEPTION_EXECUTE_HANDLER) {}
    return -1;
}

// probe(id): class of the global theme + virtual-dispatched HasColor/GetColor for id
__declspec(dllexport) long probe(TaggedData* argv, long argc, TaggedData* result) {
    double id = 6004269;
    if (argc >= 1) Num(argv[0], id);
    void* t = Theme();
    if (!t) return ReturnString(result, "error: no theme");
    void** baseVt[2] = {
        (void**)GetProcAddress(api.dvaui, "??_7Theme@ui@dvaui@@6BRefCountedImplementation@utility@dvacore@@@"),
        (void**)GetProcAddress(api.dvaui, "??_7Theme@ui@dvaui@@6BRefCountedInterface@utility@dvacore@@@") };
    char cls[160];
    RttiName(t, cls, sizeof cls);
    char buf[1024];
    int n = snprintf(buf, sizeof buf, "{\"class\":\"%s\"", cls);
    for (int v = 0; v < 2; v++) {
        if (!baseVt[v]) continue;
        int sGet = SlotOf(baseVt[v], (void*)api.getColor), sHas = SlotOf(baseVt[v], (void*)api.hasColor);
        n += snprintf(buf + n, sizeof buf - n, ",\"vt%d\":{\"getSlot\":%d,\"hasSlot\":%d", v, sGet, sHas);
        if (sGet >= 0 && sHas >= 0) {
            __try {
                void** objVt = *(void***)t;
                n += snprintf(buf + n, sizeof buf - n, ",\"objGetIsBase\":%s,\"objHasIsBase\":%s",
                    objVt[sGet] == (void*)api.getColor ? "true" : "false", objVt[sHas] == (void*)api.hasColor ? "true" : "false");
                bool has = ((HasColorFn)objVt[sHas])(t, (size_t)id);
                const ColorRGBA* c = ((GetColorFn)objVt[sGet])(t, (size_t)id);
                n += snprintf(buf + n, sizeof buf - n, ",\"has\":%s,\"color\":\"%.4f,%.4f,%.4f,%.4f\"", has ? "true" : "false", c->r, c->g, c->b, c->a);
            } __except (EXCEPTION_EXECUTE_HANDLER) { n += snprintf(buf + n, sizeof buf - n, ",\"fault\":true"); }
        }
        n += snprintf(buf + n, sizeof buf - n, "}");
    }
    snprintf(buf + n, sizeof buf - n, "}");
    return ReturnString(result, buf);
}

static int g_getSlot = -1, g_hasSlot = -1;

static bool VirtualSlots() {
    if (g_getSlot >= 0) return true;
    void** baseVt = (void**)GetProcAddress(api.dvaui, "??_7Theme@ui@dvaui@@6BRefCountedImplementation@utility@dvacore@@@");
    if (!baseVt) return false;
    g_getSlot = SlotOf(baseVt, (void*)api.getColor);
    g_hasSlot = SlotOf(baseVt, (void*)api.hasColor);
    return g_getSlot >= 0 && g_hasSlot >= 0;
}

static bool VHas(void* t, size_t id) { return ((HasColorFn)(*(void***)t)[g_hasSlot])(t, id); }
static const ColorRGBA* VGet(void* t, size_t id) { return ((GetColorFn)(*(void***)t)[g_getSlot])(t, id); }

// scan(start, end): contiguous id ranges where the live theme's virtual HasColor is true
__declspec(dllexport) long scan(TaggedData* argv, long argc, TaggedData* result) {
    double a, b;
    if (argc < 2 || !Num(argv[0], a) || !Num(argv[1], b)) return kESErrBadArgumentList;
    void* t = Theme();
    if (!t || !VirtualSlots()) return ReturnString(result, "error: no theme");
    static char buf[16384];
    int n = snprintf(buf, sizeof buf, "{\"ranges\":[");
    size_t count = 0, runStart = 0;
    bool inRun = false;
    __try {
        for (size_t id = (size_t)a; id <= (size_t)b; id++) {
            bool has = VHas(t, id);
            if (has) count++;
            if (has && !inRun) { inRun = true; runStart = id; }
            if ((!has || id == (size_t)b) && inRun) {
                size_t runEnd = has ? id : id - 1;
                const ColorRGBA* c = VGet(t, runStart);
                if (n < (int)sizeof buf - 200)
                    n += snprintf(buf + n, sizeof buf - n, "[%zu,%zu,\"%.3f,%.3f,%.3f,%.3f\"],", runStart, runEnd, c->r, c->g, c->b, c->a);
                inRun = false;
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) { n += snprintf(buf + n, sizeof buf - n, "\"fault\","); }
    if (buf[n - 1] == ',') n--;
    snprintf(buf + n, sizeof buf - n, "],\"count\":%zu}", count);
    return ReturnString(result, buf);
}

// scanc(start, end): ranges whose color differs from the color of an unknown id
__declspec(dllexport) long scanc(TaggedData* argv, long argc, TaggedData* result) {
    double a, b;
    if (argc < 2 || !Num(argv[0], a) || !Num(argv[1], b)) return kESErrBadArgumentList;
    void* t = Theme();
    if (!t || !VirtualSlots()) return ReturnString(result, "error: no theme");
    static char buf[32768];
    int n = 0;
    size_t count = 0, runStart = 0;
    bool inRun = false;
    __try {
        ColorRGBA def = *VGet(t, (size_t)0x7FFFFFF0);
        n = snprintf(buf, sizeof buf, "{\"default\":\"%.3f,%.3f,%.3f,%.3f\",\"ranges\":[", def.r, def.g, def.b, def.a);
        for (size_t id = (size_t)a; id <= (size_t)b; id++) {
            ColorRGBA c = *VGet(t, id);
            bool diff = memcmp(&c, &def, sizeof c) != 0;
            if (diff) count++;
            if (diff && !inRun) { inRun = true; runStart = id; }
            if ((!diff || id == (size_t)b) && inRun) {
                size_t runEnd = diff ? id : id - 1;
                ColorRGBA f = *VGet(t, runStart);
                if (n < (int)sizeof buf - 200)
                    n += snprintf(buf + n, sizeof buf - n, "[%zu,%zu,\"%.3f,%.3f,%.3f,%.3f\"],", runStart, runEnd, f.r, f.g, f.b, f.a);
                inRun = false;
            }
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) { n += snprintf(buf + n, sizeof buf - n, "\"fault\","); }
    if (buf[n - 1] == ',') n--;
    snprintf(buf + n, sizeof buf - n, "],\"count\":%zu}", count);
    return ReturnString(result, buf);
}

// ---- In-memory hook of the live theme's virtual GetColor (session only) ----
static GetColorFn g_origGetColor = nullptr;
static void** g_hookedSlot = nullptr;
static ColorRGBA g_tint{ 0.6f, 0.3f, 1.0f, 1.0f };
static float g_amount = 0.0f;
static ColorRGBA g_ring[4096];
static volatile LONG g_ringIndex = 0;
static volatile LONG g_calls = 0;

// Tints a grey color toward g_tint, keeping its luminance. Saturated colors are left alone.
static bool Colorize(ColorRGBA& c) {
    if (g_amount <= 0.0f) return false;
    float sat = fabsf(c.r - c.g) + fabsf(c.g - c.b);
    if (sat > 0.06f) return false; // accents, labels, highlights
    float lum = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
    float tl = 0.2126f * g_tint.r + 0.7152f * g_tint.g + 0.0722f * g_tint.b;
    if (tl < 0.01f) tl = 0.01f;
    float tr = fminf(lum * g_tint.r / tl, 1.0f), tg = fminf(lum * g_tint.g / tl, 1.0f), tb = fminf(lum * g_tint.b / tl, 1.0f);
    c.r += (tr - c.r) * g_amount;
    c.g += (tg - c.g) * g_amount;
    c.b += (tb - c.b) * g_amount;
    return true;
}

static const ColorRGBA* HookedGetColor(const void* self, size_t id) {
    InterlockedIncrement(&g_calls);
    const ColorRGBA* src = g_origGetColor(self, id);
    if (!src) return src;
    ColorRGBA c = *src;
    if (!Colorize(c)) return src;
    LONG i = InterlockedIncrement(&g_ringIndex) & 4095;
    g_ring[i] = c;
    return &g_ring[i];
}

// ---- Inline hook of AfterFXLib CAppearance::GetColor_Drawbot (AE's own panels) ----
using AppGetFn = ColorRGBA* (*)(void* self, ColorRGBA* out, int type, short index, bool flag);
static AppGetFn g_appTramp = nullptr;
static unsigned char* g_appTarget = nullptr;
static unsigned char g_appSaved[14];
static volatile LONG g_appCalls = 0;
static const unsigned char kAppPrologue[14] = { 0x66, 0x44, 0x89, 0x4C, 0x24, 0x20, 0x55, 0x53, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55 };

static ColorRGBA* HookedAppGet(void* self, ColorRGBA* out, int type, short index, bool flag) {
    InterlockedIncrement(&g_appCalls);
    ColorRGBA* r = g_appTramp(self, out, type, index, flag);
    if (r) Colorize(*r);
    return r;
}

static void WriteAbsJump(unsigned char* at, const void* to) {
    at[0] = 0xFF; at[1] = 0x25; *(DWORD*)(at + 2) = 0; // jmp qword ptr [rip+0]
    *(const void**)(at + 6) = to;
}

static const char* InstallAppHook() {
    if (g_appTarget) return nullptr;
    HMODULE afx = GetModuleHandleW(L"AfterFXLib.dll");
    if (!afx) return "AfterFXLib.dll not loaded";
    auto target = (unsigned char*)GetProcAddress(afx, "?GetColor_Drawbot@CAppearance@@QEAA?AVColorRGBA@drawbot@dvaui@@W4APR_ColorType@@F_N@Z");
    if (!target) return "GetColor_Drawbot export missing";
    if (memcmp(target, kAppPrologue, sizeof kAppPrologue) != 0) return "unexpected GetColor_Drawbot prologue (different AE build)";
    auto tramp = (unsigned char*)VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!tramp) return "VirtualAlloc failed";
    memcpy(tramp, target, 14);
    WriteAbsJump(tramp + 14, target + 14);
    g_appTramp = (AppGetFn)tramp;
    memcpy(g_appSaved, target, 14);
    DWORD old;
    if (!VirtualProtect(target, 14, PAGE_EXECUTE_READWRITE, &old)) return "VirtualProtect failed";
    unsigned char patch[14];
    WriteAbsJump(patch, (void*)&HookedAppGet);
    memcpy(target, patch, 14);
    VirtualProtect(target, 14, old, &old);
    FlushInstructionCache(GetCurrentProcess(), target, 14);
    g_appTarget = target;
    return nullptr;
}

static void RemoveAppHook() {
    if (!g_appTarget) return;
    DWORD old;
    if (VirtualProtect(g_appTarget, 14, PAGE_EXECUTE_READWRITE, &old)) {
        memcpy(g_appTarget, g_appSaved, 14);
        VirtualProtect(g_appTarget, 14, old, &old);
        FlushInstructionCache(GetCurrentProcess(), g_appTarget, 14);
        g_appTarget = nullptr; // trampoline memory is kept: a thread may still be inside it
    }
}

// ---- Inline hooks of drawbotagm brush/pen constructors (every solid fill and stroke) ----
static float g_maxLum = 0.5f; // greys brighter than this (text, icons) stay neutral
static volatile LONG g_brushCalls = 0, g_brushTinted = 0;

struct InlineHook {
    unsigned char* target = nullptr;
    unsigned char saved[24];
    void* tramp = nullptr;
};
static InlineHook g_brushHook, g_penHook;
static const unsigned char kBrushPrologue[16] = { 0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0xDA, 0x48, 0x8B, 0xF9 };
static const unsigned char kPenPrologue[16] = { 0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x30, 0xC5, 0xF8, 0x29, 0x74, 0x24, 0x20 };

static bool TintFill(ColorRGBA& c) {
    float lum = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
    if (lum > g_maxLum) return false;
    return Colorize(c);
}

using BrushCtor = void* (*)(void* self, const ColorRGBA* color);
using PenCtor = void* (*)(void* self, const ColorRGBA* color, float width);

static void* HookedBrush(void* self, const ColorRGBA* color) {
    InterlockedIncrement(&g_brushCalls);
    ColorRGBA c = *color;
    if (TintFill(c)) { InterlockedIncrement(&g_brushTinted); return ((BrushCtor)g_brushHook.tramp)(self, &c); }
    return ((BrushCtor)g_brushHook.tramp)(self, color);
}

static void* HookedPen(void* self, const ColorRGBA* color, float width) {
    ColorRGBA c = *color;
    TintFill(c);
    return ((PenCtor)g_penHook.tramp)(self, &c, width);
}

static const char* InstallInline(InlineHook& h, unsigned char* target, const unsigned char* expected, size_t len, void* detour) {
    if (h.target) return nullptr;
    if (!target) return "export missing";
    if (memcmp(target, expected, len) != 0) return "unexpected prologue (different AE build)";
    auto tramp = (unsigned char*)VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!tramp) return "VirtualAlloc failed";
    memcpy(tramp, target, len);
    WriteAbsJump(tramp + len, target + len);
    h.tramp = tramp;
    memcpy(h.saved, target, len);
    DWORD old;
    if (!VirtualProtect(target, len, PAGE_EXECUTE_READWRITE, &old)) return "VirtualProtect failed";
    unsigned char patch[24];
    memset(patch, 0x90, sizeof patch); // nop padding after the 14-byte jump
    WriteAbsJump(patch, detour);
    memcpy(target, patch, len);
    VirtualProtect(target, len, old, &old);
    FlushInstructionCache(GetCurrentProcess(), target, len);
    h.target = target;
    return nullptr;
}

static void RemoveInline(InlineHook& h, size_t len) {
    if (!h.target) return;
    DWORD old;
    if (VirtualProtect(h.target, len, PAGE_EXECUTE_READWRITE, &old)) {
        memcpy(h.target, h.saved, len);
        VirtualProtect(h.target, len, old, &old);
        FlushInstructionCache(GetCurrentProcess(), h.target, len);
        h.target = nullptr;
    }
}

// hookBrush(r, g, b, amount, maxLum): tint dark-grey brushes/pens as AE creates them
__declspec(dllexport) long hookBrush(TaggedData* argv, long argc, TaggedData* result) {
    double v[5];
    if (argc < 5) return kESErrBadArgumentList;
    for (int i = 0; i < 5; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    g_tint = ColorRGBA{ (float)v[0], (float)v[1], (float)v[2], 1.0f };
    g_amount = (float)v[3];
    g_maxLum = (float)v[4];
    HMODULE self;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&HookedBrush, &self);
    HMODULE agm = GetModuleHandleW(L"drawbotagm.dll");
    if (!agm) return ReturnString(result, "drawbotagm.dll not loaded");
    const char* e1 = nullptr; const char* e2 = nullptr;
    __try {
        e1 = InstallInline(g_brushHook, (unsigned char*)GetProcAddress(agm, "??0AGMSolidBrushInterface@drawbot@dvaui@@QEAA@AEBVColorRGBA@12@@Z"), kBrushPrologue, 16, (void*)&HookedBrush);
        e2 = InstallInline(g_penHook, (unsigned char*)GetProcAddress(agm, "??0AGMPenInterface@drawbot@dvaui@@QEAA@AEBVColorRGBA@12@M@Z"), kPenPrologue, 16, (void*)&HookedPen);
    } __except (EXCEPTION_EXECUTE_HANDLER) { return ReturnString(result, "hook faulted"); }
    if (void* t = Theme()) SafeNotify(t);
    char buf[200];
    snprintf(buf, sizeof buf, "brush=%s;pen=%s", e1 ? e1 : "ok", e2 ? e2 : "ok");
    return ReturnString(result, buf);
}

__declspec(dllexport) long unhookBrush(TaggedData*, long, TaggedData* result) {
    RemoveInline(g_brushHook, 16);
    RemoveInline(g_penHook, 16);
    if (void* t = Theme()) SafeNotify(t);
    return ReturnString(result, "ok");
}

__declspec(dllexport) long brushStats(TaggedData*, long, TaggedData* result) {
    char buf[96];
    snprintf(buf, sizeof buf, "brushes=%ld;tinted=%ld;hooked=%d", g_brushCalls, g_brushTinted, g_brushHook.target ? 1 : 0);
    return ReturnString(result, buf);
}

// ---- Inline hooks of AGMSurfaceInterface::FillPath / StrokePath ----
// The brush/pen color is tinted in place for the duration of the call, then restored.
static InlineHook g_fillHook, g_strokeHook;
static void* g_solidVt[2] = {};
static void* g_penVt[2] = {};
static volatile LONG g_fills = 0, g_fillsTinted = 0, g_strokes = 0;
static const unsigned char kFillPrologue[15] = { 0x40, 0x55, 0x53, 0x56, 0x57, 0x41, 0x56, 0x48, 0x8D, 0xAC, 0x24, 0xF0, 0xFC, 0xFF, 0xFF };
static const unsigned char kStrokePrologue[20] = { 0x48, 0x89, 0x5C, 0x24, 0x20, 0x56, 0x57, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57, 0x48, 0x81, 0xEC, 0xD0, 0x04, 0x00, 0x00 };

// Finds the ColorRGBA inside an AGM solid brush / pen given a reference to it (or to a base subobject).
static ColorRGBA* ColorOf(const void* ref, void* const vt[2]) {
    __try {
        for (int back = 0; back <= 16; back += 8) {
            auto obj = (unsigned char*)ref - back;
            void* v0 = *(void**)obj;
            void* v1 = *(void**)(obj + 8);
            if ((v0 == vt[0] && v1 == vt[1]) || (v0 == vt[1] && v1 == vt[0])) return (ColorRGBA*)(obj + 0x18);
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {}
    return nullptr;
}

using FillFn = void (*)(void* self, const void* brush, const void* path, int type);
using StrokeFn = void (*)(void* self, const void* pen, const void* path);

static void HookedFill(void* self, const void* brush, const void* path, int type) {
    InterlockedIncrement(&g_fills);
    ColorRGBA* c = ColorOf(brush, g_solidVt);
    if (c) {
        ColorRGBA original = *c, tinted = *c;
        if (TintFill(tinted)) {
            InterlockedIncrement(&g_fillsTinted);
            *c = tinted;
            ((FillFn)g_fillHook.tramp)(self, brush, path, type);
            *c = original;
            return;
        }
    }
    ((FillFn)g_fillHook.tramp)(self, brush, path, type);
}

static void HookedStroke(void* self, const void* pen, const void* path) {
    InterlockedIncrement(&g_strokes);
    ColorRGBA* c = ColorOf(pen, g_penVt);
    if (c) {
        ColorRGBA original = *c, tinted = *c;
        if (TintFill(tinted)) {
            *c = tinted;
            ((StrokeFn)g_strokeHook.tramp)(self, pen, path);
            *c = original;
            return;
        }
    }
    ((StrokeFn)g_strokeHook.tramp)(self, pen, path);
}

// hookFill(r, g, b, amount, maxLum)
__declspec(dllexport) long hookFill(TaggedData* argv, long argc, TaggedData* result) {
    double v[5];
    if (argc < 5) return kESErrBadArgumentList;
    for (int i = 0; i < 5; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    g_tint = ColorRGBA{ (float)v[0], (float)v[1], (float)v[2], 1.0f };
    g_amount = (float)v[3];
    g_maxLum = (float)v[4];
    HMODULE self;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&HookedFill, &self);
    HMODULE agm = GetModuleHandleW(L"drawbotagm.dll");
    if (!agm) return ReturnString(result, "drawbotagm.dll not loaded");
    g_solidVt[0] = (void*)GetProcAddress(agm, "??_7AGMSolidBrushInterface@drawbot@dvaui@@6BRefCountedImplementation@utility@dvacore@@@");
    g_solidVt[1] = (void*)GetProcAddress(agm, "??_7AGMSolidBrushInterface@drawbot@dvaui@@6BRefCountedInterface@utility@dvacore@@@");
    g_penVt[0] = (void*)GetProcAddress(agm, "??_7AGMPenInterface@drawbot@dvaui@@6BRefCountedImplementation@utility@dvacore@@@");
    g_penVt[1] = (void*)GetProcAddress(agm, "??_7AGMPenInterface@drawbot@dvaui@@6BRefCountedInterface@utility@dvacore@@@");
    const char* e1 = nullptr; const char* e2 = nullptr;
    __try {
        e1 = InstallInline(g_fillHook, (unsigned char*)GetProcAddress(agm, "?FillPath@AGMSurfaceInterface@drawbot@dvaui@@UEAAXAEBUBrushInterface@23@AEBUPathInterface@23@W4FillType@23@@Z"), kFillPrologue, 15, (void*)&HookedFill);
        e2 = InstallInline(g_strokeHook, (unsigned char*)GetProcAddress(agm, "?StrokePath@AGMSurfaceInterface@drawbot@dvaui@@UEAAXAEBUPenInterface@23@AEBUPathInterface@23@@Z"), kStrokePrologue, 20, (void*)&HookedStroke);
    } __except (EXCEPTION_EXECUTE_HANDLER) { return ReturnString(result, "hook faulted"); }
    if (void* t = Theme()) SafeNotify(t);
    char buf[256];
    snprintf(buf, sizeof buf, "fill=%s;stroke=%s;solidVt=%p,%p;penVt=%p,%p", e1 ? e1 : "ok", e2 ? e2 : "ok", g_solidVt[0], g_solidVt[1], g_penVt[0], g_penVt[1]);
    return ReturnString(result, buf);
}

__declspec(dllexport) long unhookFill(TaggedData*, long, TaggedData* result) {
    RemoveInline(g_fillHook, 15);
    RemoveInline(g_strokeHook, 20);
    if (void* t = Theme()) SafeNotify(t);
    return ReturnString(result, "ok");
}

__declspec(dllexport) long fillStats(TaggedData*, long, TaggedData* result) {
    char buf[128];
    snprintf(buf, sizeof buf, "fills=%ld;tinted=%ld;strokes=%ld;hooked=%d", g_fills, g_fillsTinted, g_strokes, g_fillHook.target ? 1 : 0);
    return ReturnString(result, buf);
}

// ---- Inline hooks of dvaui's Direct2D OSSupplier::NewBrush / NewPen (the UI's real drawing path) ----
static InlineHook g_d2dBrushHook, g_d2dPenHook;
static volatile LONG g_d2dBrushes = 0, g_d2dTinted = 0, g_d2dPens = 0;
static const unsigned char kD2DBrushPrologue[15] = { 0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x40, 0xB9, 0x30, 0x00, 0x00, 0x00 };
static const unsigned char kD2DPenPrologue[15] = { 0x40, 0x53, 0x55, 0x56, 0x57, 0x48, 0x83, 0xEC, 0x58, 0xC5, 0xF8, 0x29, 0x74, 0x24, 0x40 };

using NewBrushFn = void* (*)(const void* self, const ColorRGBA* color);
using NewPenFn = void* (*)(const void* self, const ColorRGBA* color, float width);

static void* HookedNewBrush(const void* self, const ColorRGBA* color) {
    InterlockedIncrement(&g_d2dBrushes);
    ColorRGBA c = *color;
    if (TintFill(c)) { InterlockedIncrement(&g_d2dTinted); return ((NewBrushFn)g_d2dBrushHook.tramp)(self, &c); }
    return ((NewBrushFn)g_d2dBrushHook.tramp)(self, color);
}

static void* HookedNewPen(const void* self, const ColorRGBA* color, float width) {
    InterlockedIncrement(&g_d2dPens);
    ColorRGBA c = *color;
    if (TintFill(c)) return ((NewPenFn)g_d2dPenHook.tramp)(self, &c, width);
    return ((NewPenFn)g_d2dPenHook.tramp)(self, color, width);
}

// hookD2D(r, g, b, amount, maxLum)
__declspec(dllexport) long hookD2D(TaggedData* argv, long argc, TaggedData* result) {
    double v[5];
    if (argc < 5) return kESErrBadArgumentList;
    for (int i = 0; i < 5; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    g_tint = ColorRGBA{ (float)v[0], (float)v[1], (float)v[2], 1.0f };
    g_amount = (float)v[3];
    g_maxLum = (float)v[4];
    HMODULE self;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&HookedNewBrush, &self);
    Resolve();
    if (!api.dvaui) return ReturnString(result, "dvaui.dll not loaded");
    const char* e1 = nullptr; const char* e2 = nullptr;
    __try {
        e1 = InstallInline(g_d2dBrushHook, (unsigned char*)GetProcAddress(api.dvaui, "?NewBrush@OSSupplier@d2d@drawbot@dvaui@@UEBAPEAUBrushInterface@34@AEBVColorRGBA@34@@Z"), kD2DBrushPrologue, 15, (void*)&HookedNewBrush);
        e2 = InstallInline(g_d2dPenHook, (unsigned char*)GetProcAddress(api.dvaui, "?NewPen@OSSupplier@d2d@drawbot@dvaui@@UEBAPEAUPenInterface@34@AEBVColorRGBA@34@M@Z"), kD2DPenPrologue, 15, (void*)&HookedNewPen);
    } __except (EXCEPTION_EXECUTE_HANDLER) { return ReturnString(result, "hook faulted"); }
    if (void* t = Theme()) SafeNotify(t);
    char buf[160];
    snprintf(buf, sizeof buf, "brush=%s;pen=%s", e1 ? e1 : "ok", e2 ? e2 : "ok");
    return ReturnString(result, buf);
}

// ---- OSSurfaceInterface::PaintRect(color, rect): direct rectangle fills (panel backgrounds) ----
// Prologue: mov [rsp+18h],rbx / push rdi / sub rsp,50h / mov rax,[rip+disp32] (security cookie).
// The RIP-relative load is rebuilt in the trampoline as mov rax,imm64 / mov rax,[rax].
static InlineHook g_paintRectHook;
static volatile LONG g_paintRects = 0, g_paintTinted = 0;
static const unsigned char kPaintRectHead[13] = { 0x48, 0x89, 0x5C, 0x24, 0x18, 0x57, 0x48, 0x83, 0xEC, 0x50, 0x48, 0x8B, 0x05 };

using PaintRectFn = void (*)(void* self, const ColorRGBA* color, const void* rect);

static void HookedPaintRect(void* self, const ColorRGBA* color, const void* rect) {
    InterlockedIncrement(&g_paintRects);
    ColorRGBA c = *color;
    if (TintFill(c)) { InterlockedIncrement(&g_paintTinted); ((PaintRectFn)g_paintRectHook.tramp)(self, &c, rect); return; }
    ((PaintRectFn)g_paintRectHook.tramp)(self, color, rect);
}

static const char* InstallPaintRect(unsigned char* target) {
    if (g_paintRectHook.target) return nullptr;
    if (!target) return "export missing";
    if (memcmp(target, kPaintRectHead, sizeof kPaintRectHead) != 0) return "unexpected prologue (different AE build)";
    int disp = *(int*)(target + 13);
    unsigned char* cookieAddr = target + 17 + disp;
    auto tramp = (unsigned char*)VirtualAlloc(nullptr, 64, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!tramp) return "VirtualAlloc failed";
    unsigned char* p = tramp;
    memcpy(p, target, 10); p += 10;                       // mov [rsp+18h],rbx / push rdi / sub rsp,50h
    *p++ = 0x48; *p++ = 0xB8; *(void**)p = cookieAddr; p += 8; // mov rax, imm64
    *p++ = 0x48; *p++ = 0x8B; *p++ = 0x00;                // mov rax, [rax]
    WriteAbsJump(p, target + 17);
    g_paintRectHook.tramp = tramp;
    memcpy(g_paintRectHook.saved, target, 17);
    DWORD old;
    if (!VirtualProtect(target, 17, PAGE_EXECUTE_READWRITE, &old)) return "VirtualProtect failed";
    unsigned char patch[17];
    memset(patch, 0x90, sizeof patch);
    WriteAbsJump(patch, (void*)&HookedPaintRect);
    memcpy(target, patch, 17);
    VirtualProtect(target, 17, old, &old);
    FlushInstructionCache(GetCurrentProcess(), target, 17);
    g_paintRectHook.target = target;
    return nullptr;
}

__declspec(dllexport) long hookPaintRect(TaggedData*, long, TaggedData* result) {
    HMODULE self;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&HookedPaintRect, &self);
    Resolve();
    if (!api.dvaui) return ReturnString(result, "dvaui.dll not loaded");
    const char* e = nullptr;
    __try {
        e = InstallPaintRect((unsigned char*)GetProcAddress(api.dvaui, "?PaintRect@OSSurfaceInterface@d2d@drawbot@dvaui@@UEAAXAEBVColorRGBA@34@AEBV?$RectT@M@geom@dvacore@@@Z"));
    } __except (EXCEPTION_EXECUTE_HANDLER) { e = "hook faulted"; }
    if (void* t = Theme()) SafeNotify(t);
    return ReturnString(result, e ? e : "ok");
}

__declspec(dllexport) long unhookPaintRect(TaggedData*, long, TaggedData* result) {
    RemoveInline(g_paintRectHook, 17);
    if (void* t = Theme()) SafeNotify(t);
    return ReturnString(result, "ok");
}

__declspec(dllexport) long paintStats(TaggedData*, long, TaggedData* result) {
    char buf[96];
    snprintf(buf, sizeof buf, "rects=%ld;tinted=%ld;hooked=%d", g_paintRects, g_paintTinted, g_paintRectHook.target ? 1 : 0);
    return ReturnString(result, buf);
}

// setTintD2D(r, g, b, amount, maxLum): retune without reinstalling
__declspec(dllexport) long setTintD2D(TaggedData* argv, long argc, TaggedData* result) {
    double v[5];
    if (argc < 5) return kESErrBadArgumentList;
    for (int i = 0; i < 5; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    g_tint = ColorRGBA{ (float)v[0], (float)v[1], (float)v[2], 1.0f };
    g_amount = (float)v[3];
    g_maxLum = (float)v[4];
    if (void* t = Theme()) SafeNotify(t);
    return ReturnString(result, "ok");
}

__declspec(dllexport) long unhookD2D(TaggedData*, long, TaggedData* result) {
    RemoveInline(g_d2dBrushHook, 15);
    RemoveInline(g_d2dPenHook, 15);
    if (void* t = Theme()) SafeNotify(t);
    return ReturnString(result, "ok");
}

__declspec(dllexport) long d2dStats(TaggedData*, long, TaggedData* result) {
    char buf[128];
    snprintf(buf, sizeof buf, "brushes=%ld;tinted=%ld;pens=%ld;hooked=%d", g_d2dBrushes, g_d2dTinted, g_d2dPens, g_d2dBrushHook.target ? 1 : 0);
    return ReturnString(result, buf);
}

// hookApp(r, g, b, amount): set the tint and install the CAppearance hook
__declspec(dllexport) long hookApp(TaggedData* argv, long argc, TaggedData* result) {
    double v[4];
    if (argc < 4) return kESErrBadArgumentList;
    for (int i = 0; i < 4; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    g_tint = ColorRGBA{ (float)v[0], (float)v[1], (float)v[2], 1.0f };
    g_amount = (float)v[3];
    HMODULE self;
    GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&HookedAppGet, &self);
    const char* err = nullptr;
    __try { err = InstallAppHook(); } __except (EXCEPTION_EXECUTE_HANDLER) { err = "hook faulted"; }
    if (err) return ReturnString(result, err);
    if (void* t = Theme()) SafeNotify(t);
    return ReturnString(result, "ok");
}

__declspec(dllexport) long unhookApp(TaggedData*, long, TaggedData* result) {
    RemoveAppHook();
    if (void* t = Theme()) SafeNotify(t);
    char buf[64];
    snprintf(buf, sizeof buf, "ok;appCalls=%ld", g_appCalls);
    return ReturnString(result, buf);
}

static bool WriteSlot(void** slot, void* value) {
    DWORD old;
    if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old)) return false;
    *slot = value;
    VirtualProtect(slot, sizeof(void*), old, &old);
    FlushInstructionCache(GetCurrentProcess(), slot, sizeof(void*));
    return true;
}

// hook(r, g, b, amount): install (or retune) the tint hook, then notify
__declspec(dllexport) long hook(TaggedData* argv, long argc, TaggedData* result) {
    double v[4];
    if (argc < 4) return kESErrBadArgumentList;
    for (int i = 0; i < 4; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    void* t = Theme();
    if (!t || !VirtualSlots()) return ReturnString(result, "error: no theme");
    g_tint = ColorRGBA{ (float)v[0], (float)v[1], (float)v[2], 1.0f };
    g_amount = (float)v[3];
    char buf[160];
    __try {
        if (!g_hookedSlot) {
            HMODULE self;
            GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCWSTR)&HookedGetColor, &self);
            void** slot = &(*(void***)t)[g_getSlot];
            g_origGetColor = (GetColorFn)*slot;
            if (!WriteSlot(slot, (void*)&HookedGetColor)) return ReturnString(result, "error: VirtualProtect failed");
            g_hookedSlot = slot;
        }
        SafeNotify(t);
        const ColorRGBA* c = VGet(t, 31);
        snprintf(buf, sizeof buf, "ok;calls=%ld;id31=%.3f,%.3f,%.3f", g_calls, c->r, c->g, c->b);
    } __except (EXCEPTION_EXECUTE_HANDLER) { return ReturnString(result, "error: hook faulted"); }
    return ReturnString(result, buf);
}

// unhook(): restore the original GetColor and notify
__declspec(dllexport) long unhook(TaggedData*, long, TaggedData* result) {
    void* t = Theme();
    if (g_hookedSlot && g_origGetColor) {
        WriteSlot(g_hookedSlot, (void*)g_origGetColor);
        g_hookedSlot = nullptr;
    }
    g_amount = 0.0f;
    if (t) SafeNotify(t);
    char buf[64];
    snprintf(buf, sizeof buf, "ok;calls=%ld", g_calls);
    return ReturnString(result, buf);
}

// stats(): how many times AE has asked the hooked theme for a color
__declspec(dllexport) long stats(TaggedData*, long, TaggedData* result) {
    char buf[64];
    snprintf(buf, sizeof buf, "calls=%ld;hooked=%d;appCalls=%ld;appHooked=%d", g_calls, g_hookedSlot ? 1 : 0, g_appCalls, g_appTarget ? 1 : 0);
    return ReturnString(result, buf);
}

// update(): Theme::Update() + NotifyThemeChanged()
__declspec(dllexport) long update(TaggedData*, long, TaggedData* result) {
    void* t = Theme();
    auto fn = (NotifyFn)GetProcAddress(api.dvaui, "?Update@Theme@ui@dvaui@@QEAAXXZ");
    if (!t || !fn) return ReturnString(result, "error: Update unavailable");
    __try { fn(t); } __except (EXCEPTION_EXECUTE_HANDLER) { return ReturnString(result, "error: Update faulted"); }
    SafeNotify(t);
    return ReturnString(result, "ok");
}

// vset(id, r, g, b, a): Theme::SetColor then NotifyThemeChanged; returns color read back
__declspec(dllexport) long vset(TaggedData* argv, long argc, TaggedData* result) {
    double v[5];
    if (argc < 5) return kESErrBadArgumentList;
    for (int i = 0; i < 5; i++) if (!Num(argv[i], v[i])) return kESErrBadArgumentList;
    void* t = Theme();
    if (!t || !api.setColor || !VirtualSlots()) return ReturnString(result, "error: no theme");
    ColorRGBA c{ (float)v[1], (float)v[2], (float)v[3], (float)v[4] };
    char buf[128];
    __try {
        api.setColor(t, (size_t)v[0], &c);
        api.notify(t);
        const ColorRGBA* r = VGet(t, (size_t)v[0]);
        snprintf(buf, sizeof buf, "ok;%.4f,%.4f,%.4f,%.4f", r->r, r->g, r->b, r->a);
    } __except (EXCEPTION_EXECUTE_HANDLER) { snprintf(buf, sizeof buf, "fault"); }
    return ReturnString(result, buf);
}

// vget(id) / vset(id, r, g, b, a): virtual-dispatched read, SetColor write (+notify)
__declspec(dllexport) long vget(TaggedData* argv, long argc, TaggedData* result) {
    double id;
    if (argc < 1 || !Num(argv[0], id)) return kESErrBadArgumentList;
    void* t = Theme();
    if (!t || !VirtualSlots()) return ReturnString(result, "error: no theme");
    char buf[128];
    __try {
        const ColorRGBA* c = VGet(t, (size_t)id);
        snprintf(buf, sizeof buf, "%d;%.4f,%.4f,%.4f,%.4f", VHas(t, (size_t)id) ? 1 : 0, c->r, c->g, c->b, c->a);
    } __except (EXCEPTION_EXECUTE_HANDLER) { snprintf(buf, sizeof buf, "fault"); }
    return ReturnString(result, buf);
}

__declspec(dllexport) long refresh(TaggedData*, long, TaggedData* result) {
    void* t = Theme();
    return ReturnString(result, (t && SafeNotify(t)) ? "ok" : "error: notify failed");
}

} // extern "C"
