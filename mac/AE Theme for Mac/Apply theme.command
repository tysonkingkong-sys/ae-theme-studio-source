#!/bin/bash
# AE Theme Studio for Mac, first version: interface colors only.
#
# What this does: gives the After Effects that is open the colors in "theme-colors.txt" (panels, text, lines).
# The first time it sets up a small add-on and keeps it in your Library folder, under Application
# Support/AeThemeStudio: built from AeInterfaceTint.cpp with Apple's developer tools, or without those tools
# the ready-made AeInterfaceTint.dylib if it came along. It then asks After Effects to load the add-on.
# The colors live in After Effects' memory. So that they come back when After Effects is opened again, one small
# script is put in After Effects' settings folder for your user (its Scripts/Startup folder); "Turn off" takes it
# out again. Nothing inside the After Effects app is changed.
#
# Before you run it: have After Effects open, with your work SAVED and no dialog on screen.
# macOS may ask whether Terminal may control After Effects: say OK. No internet, no password.
# What happened is written to "ae-theme-report.txt" in your home folder.
#
# Run it: double-click this file. The first time, macOS says it is from an unknown developer: right-click the file
# and choose Open (on the newest macOS: System Settings > Privacy & Security > Open Anyway).

mode=${1:-on}   # "Turn off.command" runs this same file with "off"
live=$2         # "live", from the app while a theme is being edited: only shows it (nothing kept or removed, After Effects stays behind)
prefs="$HOME/Library/Preferences/Adobe/After Effects"      # After Effects' settings, one folder per version
kept="Scripts/Startup/AeThemeStudio Interface Color.jsx"   # in such a folder: the script After Effects runs when it starts
here="$(cd "$(dirname "$0")" && pwd)"
support="$HOME/Library/Application Support/AeThemeStudio"
report="$HOME/ae-theme-report.txt"

say()  { printf '%s\n' "$*"; }
step() { printf '\n==== %s ====\n' "$*"; echo "  $*" >&3; }  # the second line is progress, shown in the window
tell() { echo "  >>> $*" >&3; say ">>> $*"; }                # the outcome, in the window and in the report
value() { LC_ALL=C grep -a "^$1=" "$here/theme-colors.txt" 2>/dev/null | head -1 | cut -d= -f2- | tr -d '\r'; }

main() {
    say "AE Theme Studio for Mac, version 1 ($mode)"
    say "date: $(date '+%Y-%m-%d %H:%M')"
    say "macOS: $(sw_vers -productVersion 2>/dev/null), chip: $(uname -m)"

    # Off: first of all, nothing brings the theme back at the next start (whether or not After Effects is open now).
    [ "$mode" = off ] && [ -z "$live" ] && rm -f "$prefs"/*/"$kept"

    step "Finding the open After Effects"
    exe=$(ps -axo comm= 2>/dev/null | grep -E '/Adobe After Effects[^/]*\.app/Contents/MacOS/After Effects$' | head -1)
    if [ -z "$exe" ]; then
        if [ "$mode" = off ]; then tell "After Effects is not open. It will have its own colors when it next starts."
        else tell "After Effects is not open. Open it, wait until it has finished starting, and run this again."; fi
        return
    fi
    app=${exe%/Contents/MacOS/After Effects}
    version=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$app/Contents/Info.plist" 2>/dev/null)
    say "open: $app, version $version"

    step "The add-on"
    source="$here/AeInterfaceTint.cpp"
    [ -f "$source" ] || { tell "AeInterfaceTint.cpp is missing: keep all the files of the zip in one folder."; return; }
    # One folder per version of the add-on, so a newer one never replaces a file After Effects has loaded.
    fw="$support/native/$(shasum -a 256 "$source" | cut -c1-10)/AeInterfaceTint.framework"
    if [ -f "$fw/Versions/A/AeInterfaceTint" ]; then
        say "already built: $fw"
    elif [ "$mode" = off ]; then
        tell "This version was never switched on. If After Effects still shows theme colors, quit and reopen it."
        return
    else
        # Without Apple's developer tools: the add-on built ahead of time from this same AeInterfaceTint.cpp, if it came along.
        ready="$here/AeInterfaceTint.dylib"
        if xcode-select -p >/dev/null 2>&1; then ready=
        elif [ ! -f "$ready" ]; then
            tell "Apple's developer tools are not installed, so the add-on cannot be built on this Mac."
            return
        fi
        mkdir -p "$fw/Versions/A/Resources" || { tell "Could not make $fw"; return; }
        flags="-std=c++17 -mmacosx-version-min=11.0 -dynamiclib -O2"
        if [ -n "$ready" ]; then
            cp "$ready" "$fw/Versions/A/AeInterfaceTint" && say "ready-made add-on used"
        elif ! clang++ -arch arm64 -arch x86_64 $flags -o "$fw/Versions/A/AeInterfaceTint" "$source" 2>&1; then
            say "building for both chips failed; building for this chip only:"
            clang++ $flags -o "$fw/Versions/A/AeInterfaceTint" "$source" 2>&1
        fi
        if [ ! -f "$fw/Versions/A/AeInterfaceTint" ]; then
            rm -rf "$(dirname "$fw")"
            tell "The add-on could not be built. Please send ae-theme-report.txt: it says why."
            return
        fi
        ln -s A "$fw/Versions/Current"
        ln -s Versions/Current/AeInterfaceTint "$fw/AeInterfaceTint"
        ln -s Versions/Current/Resources "$fw/Resources"
        cat > "$fw/Versions/A/Resources/Info.plist" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleExecutable</key><string>AeInterfaceTint</string>
<key>CFBundleIdentifier</key><string>studio.aetheme.interfacetint</string>
<key>CFBundleName</key><string>AeInterfaceTint</string>
<key>CFBundlePackageType</key><string>FMWK</string>
<key>CFBundleVersion</key><string>1</string>
</dict></plist>
EOF
        say "built: $(file -b "$fw/Versions/A/AeInterfaceTint" 2>/dev/null | head -1)"
    fi

    # The script After Effects runs. The colors are checked first: only color codes may go into it.
    name=$(value name); strength=$(value strength); palette=$(value palette); overrides=$(value overrides)
    if [ "$mode" = on ]; then
        step "Sending the colors of: ${name:-the theme}"
        number='^[0-9.]+$'; six='^(#[0-9A-Fa-f]{6},){5}#[0-9A-Fa-f]{6}$'; pairs='^[0-9A-Fa-f=;]*$'
        if ! [[ "$strength" =~ $number && "$palette" =~ $six && "$overrides" =~ $pairs ]]; then
            tell "theme-colors.txt is missing or is not a colors file of AE Theme Studio."
            return
        fi
        calls="lib.palette($strength, \"$palette\"); lib.overrides(\"$overrides\");"
    else
        step "Turning the theme off"
        calls="lib.colors(); lib.off();"
    fi
    # Whatever goes wrong in it stays silent (After Effects also runs a copy when it starts): no status file says it failed.
    printf '(function () { try { var lib = new ExternalObject("lib:%s"); %s } catch (e) { } })();\n' "$fw" "$calls" > "$support/send.jsx"
    rm -f "$support/status.txt"
    if ! osascript -e "tell application \"$app\" to DoScriptFile \"$support/send.jsx\"" 2>&1; then
        say "that way of asking failed; asking the other way:"
        osascript -e "tell application \"$app\" to DoScript \"\$.evalFile('$support/send.jsx')\"" 2>&1
    fi
    for wait in $(seq 25); do [ -f "$support/status.txt" ] && break; sleep 0.2; done

    step "What the add-on reports"
    if [ ! -f "$support/status.txt" ]; then
        tell "After Effects did not load the add-on. Please send ae-theme-report.txt."
        return
    fi
    cat "$support/status.txt"
    problem=$(value_of error)
    if [ -n "$problem" ]; then
        tell "It did not work: $problem"
    elif [ -n "$live" ]; then
        tell "After Effects shows what is being edited."
    elif [ "$mode" = on ]; then
        # Stays on: After Effects runs the scripts in its settings folder's Scripts/Startup each time it starts.
        folder="$prefs/$(echo "$version" | cut -d. -f1,2)"
        if [ -n "$version" ] && [ -d "$folder" ] && mkdir -p "$folder/Scripts/Startup" && cp "$support/send.jsx" "$folder/$kept"; then
            say "kept for the next start: $folder/$kept"
            tell "After Effects should now be wearing ${name:-the theme}, also after it is closed and opened again."
        else
            say "not kept for the next start: no settings folder for version \"$version\" (there are: $(ls "$prefs" 2>/dev/null | tr '\n' ' '))"
            tell "After Effects should now be wearing ${name:-the theme}, until you quit After Effects."
        fi
        osascript -e "tell application \"$app\" to activate" 2>&1
        tell "To go back to After Effects' own colors: double-click \"Turn off\"."
    else
        tell "After Effects has its own colors again. If some color stays, quit and reopen After Effects."
    fi
    say; say "other places After Effects draws from (read only):"; cat "$support/slots.txt" 2>/dev/null
    [ "$mode" = off ] && { say; say "colors After Effects drew with (color, then how often as brush, pen, rectangle):"; sort -k2,2nr "$support/colors.txt" 2>/dev/null | head -150; }

    step "End"
}
value_of() { LC_ALL=C grep -a "^$1=" "$support/status.txt" 2>/dev/null | head -1 | cut -d= -f2-; }

echo "AE Theme Studio for Mac."
exec 3>&1
main 2>&1 | sed -e "s|$HOME|~|g" > "$report"
echo
echo "The details are in: $report"
echo "Please send that file back with your screenshot."
read -r -p "Press Return to close this window."
