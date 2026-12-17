#!/bin/bash
# AE Theme Studio: Mac test 2.
#
# The question: can a small add-on of ours get inside After Effects on this Mac, and can it see the routines
# After Effects draws its interface with?
#
# What this does: builds a tiny add-on here (with Apple's developer tools), asks the After Effects that is open
# to load it once, and writes what happened to one text file, "ae-theme-test2.txt", in your home folder.
# Inside After Effects the add-on only looks: it changes no color, no setting and no file of After Effects,
# and it is unloaded again straight away. The few files it builds are deleted at the end.
#
# Before you run it: have After Effects open, with your work saved and no dialog on screen.
# macOS will ask whether Terminal may control After Effects: say OK (that is how the add-on is handed over).
# Nothing here uses the internet or asks for your password.
#
# Run it: double-click this file. The first time, macOS says it is from an unknown developer: right-click the file
# and choose Open (on the newest macOS: System Settings > Privacy & Security > Open Anyway).

report="$HOME/ae-theme-test2.txt"
inside="$HOME/ae-theme-test2-inside.txt"   # written by the add-on from inside After Effects
work="$HOME/ae-theme-test2"                # the add-on is built here, then the folder is deleted

say()  { printf '%s\n' "$*"; }
step() { printf '\n==== %s ====\n' "$*"; echo "  $*" >&3; } # the second line is progress, shown in the window

main() {
    say "AE Theme Studio: Mac test 2, version 1"
    say "date: $(date '+%Y-%m-%d %H:%M')"
    say "macOS: $(sw_vers -productVersion 2>/dev/null), chip: $(uname -m)"

    step "Finding the open After Effects"
    exe=$(ps -axo comm= 2>/dev/null | grep -E '/Adobe After Effects[^/]*\.app/Contents/MacOS/After Effects$' | head -1)
    if [ -z "$exe" ]; then
        say "After Effects is not open. Open it, wait until it has finished starting, and run this again."
        return
    fi
    app=${exe%/Contents/MacOS/After Effects}
    say "open: $app"
    say "version: $(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$app/Contents/Info.plist" 2>/dev/null)"

    step "Its settings file (read only)"
    prefs=$(ls -t "$HOME/Library/Preferences/Adobe/After Effects"/*/*" Prefs.txt" 2>/dev/null | head -1)
    if [ -n "$prefs" ]; then
        say "file: $prefs"
        say "line ends, old Mac style: $(LC_ALL=C tr -cd '\r' < "$prefs" | wc -c | tr -d ' '), Unix style: $(LC_ALL=C tr -cd '\n' < "$prefs" | wc -c | tr -d ' ')"
        say "section names (names only, none of your settings), up to 60:"
        LC_ALL=C tr '\r' '\n' < "$prefs" | LC_ALL=C grep -a -E '^\["' | head -60
    else
        say "no settings file found"
    fi

    step "Building the add-on"
    if ! xcode-select -p >/dev/null 2>&1; then
        say "Apple's developer tools are not installed, so the add-on cannot be built here."
        return
    fi
    rm -rf "$work"; rm -f "$inside"
    mkdir -p "$work" || { say "could not make $work"; return; }
    write_source > "$work/addon.c"
    lib="$work/AeThemeTest2.dylib"
    if ! clang -arch arm64 -arch x86_64 -mmacosx-version-min=11.0 -dynamiclib -O1 -o "$lib" "$work/addon.c" 2>&1; then
        say "building for both chips failed; building for this chip only:"
        clang -dynamiclib -O1 -o "$lib" "$work/addon.c" 2>&1
    fi
    if [ ! -f "$lib" ]; then
        say "The add-on could not be built. The lines above say why."
        return
    fi
    say "built: $(file -b "$lib" 2>/dev/null | head -1)"
    codesign -dv "$lib" 2>&1 | grep -E 'flags=|TeamIdentifier' | head -2

    # The same add-on in the shapes After Effects might expect: a framework folder, and the bare file.
    fw="$work/AeThemeTest2.framework"
    mkdir -p "$fw/Versions/A/Resources"
    cp "$lib" "$fw/Versions/A/AeThemeTest2"
    ln -s A "$fw/Versions/Current"
    ln -s Versions/Current/AeThemeTest2 "$fw/AeThemeTest2"
    ln -s Versions/Current/Resources "$fw/Resources"
    cat > "$fw/Versions/A/Resources/Info.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleExecutable</key><string>AeThemeTest2</string>
<key>CFBundleIdentifier</key><string>studio.aetheme.test2</string>
<key>CFBundleName</key><string>AeThemeTest2</string>
<key>CFBundlePackageType</key><string>FMWK</string>
<key>CFBundleVersion</key><string>1</string>
</dict></plist>
EOF
    cp "$lib" "$work/AeThemeTest2"
    write_script | sed "s|@WORK@|$work|g" > "$work/test2.jsx"

    step "Asking After Effects to load it (macOS may ask for your OK now)"
    say "After Effects says:"
    if ! osascript -e "tell application \"$app\" to DoScriptFile \"$work/test2.jsx\"" 2>&1; then
        say "that way of asking failed; asking the other way:"
        osascript -e "tell application \"$app\" to DoScript \"\$.evalFile('$work/test2.jsx')\"" 2>&1
    fi

    step "What the add-on saw from inside After Effects"
    sleep 1
    if [ -f "$inside" ]; then cat "$inside"; else say "Nothing: the add-on never ran inside After Effects."; fi

    step "End of test"
}

# The script After Effects runs: it tries each shape of the add-on until one is accepted.
write_script() { cat <<'EOF'
(function () {
    var out = [];
    var tries = ["@WORK@/AeThemeTest2.framework", "@WORK@/AeThemeTest2.framework/Versions/A/AeThemeTest2",
                 "@WORK@/AeThemeTest2.dylib", "@WORK@/AeThemeTest2"];
    for (var i = 0; i < tries.length; i++) {
        var lib = null;
        try { lib = new ExternalObject("lib:" + tries[i]); }
        catch (e) { out.push("refused: " + tries[i] + " (" + e + ")"); continue; }
        out.push("accepted: " + tries[i]);
        try { out.push("  it answered: " + lib.answer() + " (42 is right)"); } catch (e) { out.push("  asking it failed: " + e); }
        try { lib.unload(); out.push("  unloaded again"); } catch (e) { out.push("  unload failed: " + e); }
        break;
    }
    return out.join("\n");
})();
EOF
}

# The add-on. It runs the moment After Effects loads it, writes what it sees to a text file, and touches nothing.
write_source() { cat <<'EOF'
#include <dlfcn.h>
#include <mach-o/dyld.h>
#include <mach/mach.h>
#include <mach/mach_vm.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

int csops(pid_t pid, unsigned int ops, void *useraddr, size_t usersize);

/* How After Effects scripts talk to an add-on (Adobe's SoSharedLibDefs.h). */
typedef struct {
    union { long intval; double fltval; char *string; } data;
    long type;
    long filler;
} TaggedData;
enum { kTypeInteger = 123 };

long ESGetVersion(void) { return 1; }
char *ESInitialize(const TaggedData **arguments, long count) { (void)arguments; (void)count; return (char *)"answer"; }
void ESTerminate(void) {}
void ESFreeMem(void *p) { free(p); }
long answer(TaggedData *arguments, long count, TaggedData *result) {
    (void)arguments; (void)count;
    result->type = kTypeInteger;
    result->data.intval = 42;
    return 0;
}

/* The routines the Windows version recolors After Effects through, under their Mac names. */
static struct { const char *label, *symbol; void *at; } g_routines[] = {
    { "NewBrush", "_ZNK5dvaui7drawbot10OSSupplier8NewBrushERKNS0_9ColorRGBAE", 0 },
    { "NewPen", "_ZNK5dvaui7drawbot10OSSupplier6NewPenERKNS0_9ColorRGBAEf", 0 },
    { "PaintRect", "_ZN5dvaui7drawbot18OSSurfaceInterface9PaintRectERKNS0_9ColorRGBAERKN7dvacore4geom5RectTIfEE", 0 },
    { "FillPath", "_ZN5dvaui7drawbot18OSSurfaceInterface8FillPathERKNS0_14BrushInterfaceERKNS0_13PathInterfaceENS0_8FillTypeE", 0 },
    { "DrawStringImpl", "_ZN5dvaui7drawbot18OSSurfaceInterface14DrawStringImplERKNS0_14BrushInterfaceERKNS0_13FontInterfaceEPKtRKN7dvacore4geom6PointTIfEENS0_13TextAlignmentE", 0 },
    { "GetThemeColor", "_ZNK5dvaui2ui11ThemeClient13GetThemeColorEm", 0 },
    { "GetContentBackgroundColor", "_ZN5dvaui5skins9utilities25GetContentBackgroundColorEPKNS_2ui13ThemeProviderEN7dvacore7utility19RefCountedInterface12IntrusivePtrINS0_4core7SkinSetEEE", 0 },
};
static const char *g_tables[][2] = {
    { "OSSupplier", "_ZTVN5dvaui7drawbot10OSSupplierE" },
    { "OSSurfaceInterface", "_ZTVN5dvaui7drawbot18OSSurfaceInterfaceE" },
};
enum { kRoutines = sizeof g_routines / sizeof g_routines[0], kTables = sizeof g_tables / sizeof g_tables[0] };

static FILE *g_out;

/* Reads memory without any chance of a crash: a bad address gives "no" instead. */
static int peek(const void *address, void *into, size_t bytes) {
    mach_vm_size_t got = 0;
    return mach_vm_read_overwrite(mach_task_self(), (mach_vm_address_t)(uintptr_t)address, bytes,
                                  (mach_vm_address_t)(uintptr_t)into, &got) == KERN_SUCCESS && got == bytes;
}

static void letters(vm_prot_t p, char *text) {
    text[0] = (p & VM_PROT_READ) ? 'r' : '-';
    text[1] = (p & VM_PROT_WRITE) ? 'w' : '-';
    text[2] = (p & VM_PROT_EXECUTE) ? 'x' : '-';
    text[3] = 0;
}

/* Says how the memory at an address is protected (asking only; nothing is changed). */
static void protection(const void *address) {
    mach_vm_address_t start = (mach_vm_address_t)(uintptr_t)address;
    mach_vm_size_t size = 0;
    vm_region_basic_info_data_64_t info;
    mach_msg_type_number_t count = VM_REGION_BASIC_INFO_COUNT_64;
    mach_port_t object = MACH_PORT_NULL;
    char now[4], most[4];
    if (mach_vm_region(mach_task_self(), &start, &size, VM_REGION_BASIC_INFO_64, (vm_region_info_t)&info, &count, &object) != KERN_SUCCESS) {
        fprintf(g_out, "      its memory could not be asked about\n");
        return;
    }
    letters(info.protection, now);
    letters(info.max_protection, most);
    fprintf(g_out, "      its memory: now %s, at most %s\n", now, most);
}

__attribute__((constructor)) static void look_around(void) {
    const char *home = getenv("HOME");
    char path[1024];
    Dl_info me;
    uint32_t flags = 0, images, i;
    const char *dvaui = NULL;
    uintptr_t base = 0;
    void *handle;
    int r, t, slot;

    if (!home) return;
    snprintf(path, sizeof path, "%s/ae-theme-test2-inside.txt", home);
    g_out = fopen(path, "a");
    if (!g_out) return;

    fprintf(g_out, "The add-on is running inside: %s\n", getprogname());
    if (dladdr((void *)(uintptr_t)&look_around, &me) && me.dli_fname) fprintf(g_out, "  loaded from: %s\n", me.dli_fname);
    if (csops(getpid(), 0, &flags, sizeof flags) == 0)
        fprintf(g_out, "  how the program is signed: 0x%x%s%s%s%s%s\n", flags,
                (flags & 0x2) ? " signed-locally" : "", (flags & 0x10000) ? " hardened" : " not-hardened",
                (flags & 0x2000) ? " only-its-makers-libraries" : " any-library-allowed",
                (flags & 0x100) ? " hard" : "", (flags & 0x200) ? " kill" : "");

    images = _dyld_image_count();
    for (i = 0; i < images; i++) {
        const char *name = _dyld_get_image_name(i);
        const char *ending = "/dvaui.framework/Versions/A/dvaui";
        size_t length = name ? strlen(name) : 0, tail = strlen(ending);
        if (length >= tail && strcmp(name + length - tail, ending) == 0) {
            dvaui = name;
            base = (uintptr_t)_dyld_get_image_header(i);
            break;
        }
    }
    if (!dvaui) {
        fprintf(g_out, "  the drawing code (dvaui) is not loaded in this program\n");
        fclose(g_out);
        return;
    }
    fprintf(g_out, "  the drawing code is loaded: %s\n", dvaui);

    handle = dlopen(dvaui, RTLD_NOLOAD | RTLD_LAZY);
    if (!handle) fprintf(g_out, "  but it could not be opened by name: %s\n", dlerror());
    for (r = 0; handle && r < kRoutines; r++) {
        g_routines[r].at = dlsym(handle, g_routines[r].symbol);
        if (!g_routines[r].at) { fprintf(g_out, "    %s: not found\n", g_routines[r].label); continue; }
        fprintf(g_out, "    %s: found at dvaui+0x%lx\n", g_routines[r].label, (unsigned long)((uintptr_t)g_routines[r].at - base));
        protection(g_routines[r].at);
    }
    for (t = 0; handle && t < kTables; t++) {
        void **table = (void **)dlsym(handle, g_tables[t][1]);
        if (!table) { fprintf(g_out, "    table of %s: not reachable by name\n", g_tables[t][0]); continue; }
        fprintf(g_out, "    table of %s: found at dvaui+0x%lx\n", g_tables[t][0], (unsigned long)((uintptr_t)table - base));
        protection(table);
        for (slot = 0; slot < 96; slot++) {
            void *entry = NULL;
            if (!peek(table + 2 + slot, &entry, sizeof entry)) break;
            for (r = 0; r < kRoutines; r++)
                if (entry && entry == g_routines[r].at) fprintf(g_out, "      entry %d is %s\n", slot, g_routines[r].label);
        }
    }
    if (handle) dlclose(handle);
    fclose(g_out);
}
EOF
}

echo "AE Theme Studio: Mac test 2. This takes under a minute."
exec 3>&1
main 2>&1 | sed -e "s|$HOME|~|g" > "$report"
rm -rf "$work"; rm -f "$inside"
echo
echo "Done. The results are in: $report"
echo "Please send that file back. You can read it first: it is plain text."
open -R "$report" 2>/dev/null
read -r -p "Press Return to close this window."
