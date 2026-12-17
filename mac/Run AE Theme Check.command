#!/bin/bash
# AE Theme Studio: Mac check.
#
# What this does: looks at this Mac and at After Effects, and writes what it finds to one text file,
# "ae-theme-check.txt", in your home folder. That file is all we need back.
#
# What this does NOT do: it installs nothing, changes no setting, edits no file of After Effects, does not
# start After Effects, and sends nothing anywhere (no internet). It only reads. It never asks for your password.
#
# Run it: double-click this file. The first time, macOS says it is from an unknown developer: right-click the file
# and choose Open (on the newest macOS: System Settings > Privacy & Security > Open Anyway).
# It takes a few minutes (After Effects is a few gigabytes to look through).
# If a window offers to install "developer tools", press Cancel: they are not needed.

out="$HOME/ae-theme-check.txt"

# The routines the Windows version recolors After Effects through, and the ones that hand colors to plug-in panels.
DRAW='NewBrush|NewPen|PaintRect|FillPath|DrawString|PushStateStack|PopStateStack|GetClipBounds'
THEME='GetThemeColor|GetContentBackgroundColor|UpdateSkinInfo|FillWithColor'

say()  { printf '%s\n' "$*"; }
head1() { printf '\n==== %s ====\n' "$*"; echo "  checking: $*" >&3; } # the second line is progress, shown in the window
have() { command -v "$1" >/dev/null 2>&1; }

# Apple's developer tools (nm, otool, clang) are optional. Without them macOS shows an "install" window if they
# are called, so they are only used when they are already there.
devtools=no
if xcode-select -p >/dev/null 2>&1; then devtools=yes; fi

# The words inside a program file, one per line (works without developer tools). Routine names are such words.
words_in() { LC_ALL=C tr -cs "${2:-A-Za-z0-9_}" '\n' < "$1" 2>/dev/null; }
names_in() { words_in "$1" | LC_ALL=C grep -E "_ZNK?[0-9].*($2)" | LC_ALL=C sort -u; } # file, pattern

check_app() {
    app="$1"
    appdir=$(dirname "$app")
    head1 "After Effects: $app"
    say "version: $(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$app/Contents/Info.plist" 2>/dev/null)"
    say "build:   $(/usr/libexec/PlistBuddy -c 'Print :CFBundleVersion' "$app/Contents/Info.plist" 2>/dev/null)"
    exe="$app/Contents/MacOS/$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$app/Contents/Info.plist" 2>/dev/null)"
    say "program: $(file -b "$exe" 2>/dev/null | head -4)"
    say "the folder is yours: $([ -O "$appdir" ] && echo yes || echo no); you can write there: $([ -w "$appdir" ] && echo yes || echo no); inside the app: $([ -w "$app/Contents" ] && echo yes || echo no)"

    head1 "How it is signed, and what Adobe allows it to do"
    codesign -dvv "$app" 2>&1 | grep -E 'Identifier=|TeamIdentifier|flags=|Runtime Version|Authority=Developer' | head -8
    ent=$(codesign -d --entitlements - --xml "$app" 2>/dev/null)
    [ -z "$ent" ] && ent=$(codesign -d --entitlements :- "$app" 2>/dev/null)
    if [ -z "$ent" ]; then
        say "permissions (entitlements): none could be read"
    else
        say "permissions (entitlements):"
        printf '%s\n' "$ent" | tr -d '\n' | sed -e 's/<key>/\
  /g' -e 's/<\/key>/ = /g' -e 's/<true\/>/YES/g' -e 's/<false\/>/NO/g' -e 's/<[^>]*>/ /g' | grep -v '^[[:space:]]*$' | head -40
    fi

    head1 "The drawing code (dvaui)"
    dvaui=$(find "$app/Contents" -maxdepth 6 -type f -name dvaui 2>/dev/null | head -1)
    if [ -z "$dvaui" ]; then
        say "no file named dvaui found. Things with 'dva' or 'drawbot' in their name:"
        find "$app/Contents" -maxdepth 4 \( -iname '*dvaui*' -o -iname '*drawbot*' \) 2>/dev/null | head -20
    else
        say "file: $dvaui"
        say "kind: $(file -b "$dvaui" 2>/dev/null | head -3)"
        say "size: $(stat -f '%z' "$dvaui" 2>/dev/null) bytes"
        say ""
        say "which drawing back ends it has (the Windows one is called d2d), with how often each is named:"
        words_in "$dvaui" | LC_ALL=C grep -o -E '5dvaui7drawbot[0-9]{1,2}[A-Za-z_]+' | LC_ALL=C sort | uniq -c | sort -rn | head -25
        say ""
        say "its drawing classes (their tables are one way in), up to 60:"
        words_in "$dvaui" | LC_ALL=C grep -E '^_?_ZTVN5dvaui7drawbot' | LC_ALL=C sort -u | head -60
        say ""
        say "drawing routines by name (up to 120):"
        names_in "$dvaui" "$DRAW" | grep -E 'drawbot' | head -120
        say ""
        say "theme color routines by name (up to 60):"
        names_in "$dvaui" "$THEME" | head -60
        say ""
        say "system parts it draws with:"
        words_in "$dvaui" 'A-Za-z0-9_/.' | LC_ALL=C grep -o -E '/System/Library/Frameworks/[A-Za-z]+\.framework' | LC_ALL=C sort -u | tr '\n' ' '
        say ""
        if have dyld_info; then
            say ""
            say "the same routines as the system lists them (exported = reachable from outside), up to 120:"
            dyld_info -exports "$dvaui" 2>/dev/null | grep -E "drawbot.*($DRAW)|$THEME" | head -120
        fi
        if [ "$devtools" = yes ]; then
            say ""
            say "exported, per nm (count, then up to 80):"
            nm -gU "$dvaui" 2>/dev/null | grep -c -E "drawbot.*($DRAW)|$THEME"
            nm -gU "$dvaui" 2>/dev/null | grep -E "drawbot.*($DRAW)|$THEME" | head -80
        fi
    fi

    head1 "Which other parts of After Effects call those routines (this is the slow step)"
    for f in "$app"/Contents/MacOS/* "$app"/Contents/Frameworks/*.framework/Versions/A/* "$app"/Contents/Frameworks/*.dylib; do
        [ -f "$f" ] || continue
        printf . >&3
        if words_in "$f" | LC_ALL=C grep -q -E "7drawbot.*(8NewBrush|6NewPen|9PaintRect|8FillPath)|13GetThemeColor|25GetContentBackgroundColor|14UpdateSkinInfo"; then
            say "  ${f#"$app"/Contents/}"
        fi
    done | head -80
    echo >&3

    head1 "Every part inside After Effects (names only)"
    ls "$app/Contents/Frameworks" 2>/dev/null | tr '\n' ' ' | fold -s -w 160

    head1 "Libraries a script can load (the Windows version gets into After Effects this way)"
    find "$appdir" -maxdepth 7 \( -iname '*ExternalObject*' -o -iname 'AdobeXMPScript*' \) 2>/dev/null | head -12 | while IFS= read -r f; do
        say "  $f"
        [ -d "$f" ] && say "     $(file -b "$f/Versions/A/$(basename "$f" .framework)" 2>/dev/null | head -2)"
    done
    for d in "$appdir/Scripts" "$appdir/Scripts/Startup" "$appdir/Scripts/ScriptUI Panels" "$appdir/Plug-ins"; do
        say "  $d: $([ -d "$d" ] && echo "there, you can write: $([ -w "$d" ] && echo yes || echo no)" || echo missing)"
    done

    head1 "Sounds and the loading splash"
    say "sound files (up to 30):"
    find "$appdir" -maxdepth 8 \( -iname '*.wav' -o -iname '*.aif' -o -iname '*.aiff' \) 2>/dev/null | head -30
    say ""
    say "files with 'splash' in their name (up to 40):"
    find "$app/Contents" -maxdepth 8 -iname '*splash*' 2>/dev/null | head -40

    head1 "Plug-in panel support inside After Effects"
    find "$app/Contents" -maxdepth 5 \( -iname '*csxs*' -o -iname '*CEPHtmlEngine*' -o -iname '*PlugPlug*' -o -iname '*uxp*' \) 2>/dev/null | head -20
}

main() {
    say "AE Theme Studio: Mac check, version 1"
    say "date: $(date '+%Y-%m-%d %H:%M')"

    head1 "This Mac"
    say "macOS: $(sw_vers -productVersion 2>/dev/null) ($(sw_vers -buildVersion 2>/dev/null))"
    say "chip: $(uname -m), $(sysctl -n machdep.cpu.brand_string 2>/dev/null)"
    say "running through Rosetta: $(sysctl -n sysctl.proc_translated 2>/dev/null || echo no)"
    say "system protection (SIP): $(csrutil status 2>/dev/null)"
    say "app checking (Gatekeeper): $(spctl --status 2>/dev/null)"
    say "Apple developer tools installed: $devtools $([ "$devtools" = yes ] && clang --version 2>/dev/null | head -1)"
    say ".NET installed: $(have dotnet && dotnet --version 2>/dev/null || echo no)"
    say "After Effects open right now: $(pgrep -f 'Adobe After Effects.*\.app/Contents/MacOS/' >/dev/null 2>&1 && echo yes || echo no)"

    found=no
    for app in /Applications/Adobe\ After\ Effects*/Adobe\ After\ Effects*.app; do
        [ -d "$app" ] || continue
        case "$app" in *"Render Engine"*) continue ;; esac
        found=yes
        check_app "$app"
    done
    [ "$found" = no ] && { head1 "After Effects"; say "No After Effects found in /Applications."; ls /Applications 2>/dev/null | grep -i adobe; }

    head1 "After Effects' settings files"
    for dir in "$HOME/Library/Preferences/Adobe/After Effects"/*/; do
        [ -d "$dir" ] || continue
        say "$dir"
        ls -l "$dir" 2>/dev/null | awk 'NR > 1 { size = $5; $1 = $2 = $3 = $4 = $5 = $6 = $7 = $8 = ""; sub(/^ +/, ""); printf "   %10s bytes  %s\n", size, $0 }' | head -40
    done
    newest=$(ls -d "$HOME/Library/Preferences/Adobe/After Effects"/*/ 2>/dev/null | sort -V 2>/dev/null | tail -1)
    [ -z "$newest" ] && newest=$(ls -d "$HOME/Library/Preferences/Adobe/After Effects"/*/ 2>/dev/null | tail -1)
    if [ -n "$newest" ]; then
        for f in "$newest"*Prefs.txt "$newest"*Prefs-indep-general.txt; do
            [ -f "$f" ] || continue
            say ""
            say "section names in $(basename "$f") (names only, none of your settings), up to 250:"
            LC_ALL=C grep -a -E '^\["' "$f" 2>/dev/null | head -250
        done
    fi

    head1 "Plug-in panels (CEP)"
    for n in 8 9 10 11 12 13; do
        v=$(defaults read "com.adobe.CSXS.$n" PlayerDebugMode 2>/dev/null)
        [ -n "$v" ] && say "CSXS.$n test mode (PlayerDebugMode): $v"
    done
    for dir in "/Library/Application Support/Adobe/CEP/extensions" "$HOME/Library/Application Support/Adobe/CEP/extensions"; do
        [ -d "$dir" ] || { say "$dir: missing"; continue; }
        say "$dir:"
        for ext in "$dir"/*/; do
            [ -d "$ext" ] || continue
            ports=""
            [ -f "$ext.debug" ] && ports=$(LC_ALL=C grep -a -o -E 'Name="AEFT"[^>]*Port="[0-9]+"' "$ext.debug" 2>/dev/null | grep -o -E '[0-9]+' | tr '\n' ' ')
            say "   $(basename "$ext")$([ -f "$ext.debug" ] && echo "   (.debug file, After Effects ports: ${ports:-none})")"
        done
    done

    head1 "End of check"
}

echo "Looking at this Mac and After Effects. This takes a few minutes..."
exec 3>&1
main 2>&1 | sed -e "s|$HOME|~|g" > "$out"
echo
echo "Done. The results are in: $out"
echo "Please send that file back. You can read it first: it is plain text."
open -R "$out" 2>/dev/null
read -r -p "Press Return to close this window."
