#!/bin/bash
# AE Theme Studio: After Effects settings check (Mac).
#
# What this does: reads two of After Effects' settings files and writes what it finds to one text file,
# "ae-settings-report.txt", in your home folder. That file is all we need back.
# It reports how the files are laid out, the names of their sections, and only these entries: label colors and
# names, expression editor colors, grid and guide color, viewer background, interface brightness.
# Nothing else from the files is copied: no recent files, no folders, no account details.
#
# What this does NOT do: it changes nothing, installs nothing, does not start or touch After Effects, and sends
# nothing anywhere (no internet). It only reads. It never asks for your password.
#
# Run it: double-click this file. The first time, macOS says it is from an unknown developer: right-click the file
# and choose Open (on the newest macOS: System Settings > Privacy & Security > Open Anyway). It takes a second.

export LC_ALL=C
out="$HOME/ae-settings-report.txt"
root="$HOME/Library/Preferences/Adobe/After Effects"
tab=$'\t'

# Lines of a settings file, whichever way it ends its lines.
lines() { tr '\r' '\n' < "$1" | grep -v '^$' | sed "s/$tab/<TAB>/g"; }

# Every section whose name starts with $2, whole.
section() {
    lines "$1" | awk -v want="[\"$2" '
        substr($0, 1, 2) == "[\"" { on = (index($0, want) == 1) }
        on { print "    " $0; found = 1 }
        END { if (!found) print "    (no section starting with " want ")" }'
}

# The lines holding $2, wherever they are, with the section each sits in.
entry() {
    lines "$1" | awk -v want="$2" '
        substr($0, 1, 2) == "[\"" { sec = $0 }
        index($0, want) { print "    " sec "  " $0; found = 1 }
        END { if (!found) print "    (no line with " want ")" }'
}

file() {
    echo
    echo "==== $(basename "$1") ===="
    if [ ! -f "$1" ]; then echo "  not there"; return; fi
    echo "  bytes: $(wc -c < "$1" | tr -d ' ')   can be written: $([ -w "$1" ] && echo yes || echo no)"
    echo "  line ends: LF $(tr -cd '\n' < "$1" | wc -c | tr -d ' ')   CR $(tr -cd '\r' < "$1" | wc -c | tr -d ' ')"
    echo "  bytes that are not plain English letters: $(tr -d '\000-\177' < "$1" | wc -c | tr -d ' ')   ends with a line end: $(tail -c 1 "$1" | od -An -c | tr -d ' ')"
    echo "  first 120 bytes:"
    head -c 120 "$1" | od -c | sed 's/^/    /'
    echo "  section names:"
    lines "$1" | grep '^\["' | sed 's/^/    /'
}

main() {
    echo "AE Theme Studio settings check, $(date '+%Y-%m-%d %H:%M')"
    echo "macOS $(sw_vers -productVersion 2>/dev/null)"
    echo
    echo "==== After Effects running now ===="
    ps -axo comm | grep -i 'After Effects' | grep -v grep | sed 's/^/  /'
    echo
    echo "==== Settings folders ===="
    if [ ! -d "$root" ]; then echo "  no folder $root"; return; fi
    ls "$root" | sed 's/^/  /'
    version=$(ls "$root" | grep -E '^[0-9]+\.[0-9]+$' | sort -t. -k1,1n -k2,2n | tail -1)
    if [ -z "$version" ]; then echo "  no version folder"; return; fi
    dir="$root/$version"
    echo
    echo "==== Files in $version (names only) ===="
    ls "$dir" | sed 's/^/  /'

    general="$dir/Adobe After Effects $version Prefs-indep-general.txt"
    main="$dir/Adobe After Effects $version Prefs.txt"

    file "$general"
    if [ -f "$general" ]; then
        echo "  labels:"
        section "$general" "Label Preference Color Section"
        section "$general" "Label Preference Text Section"
        echo "  grid, guides, brightness:"
        entry "$general" "Pref_GRID_COLOR"
        entry "$general" "Pref_GUIDE_COLOR"
        entry "$general" "User Interface Brightness"
    fi

    file "$main"
    if [ -f "$main" ]; then
        echo "  expression editor:"
        section "$main" "Expression Editor"
        echo "  viewer background:"
        entry "$main" "Current Panel Back Color"
    fi

    echo
    echo "==== Debug Database.txt ===="
    if [ -f "$dir/Debug Database.txt" ]; then
        echo "  bytes: $(wc -c < "$dir/Debug Database.txt" | tr -d ' ')"
        entry "$dir/Debug Database.txt" "Enable_Theme_Color"
    else
        echo "  not there"
    fi
    echo
    echo "==== End of check ===="
}

main 2>&1 | sed -e "s|$HOME|~|g" > "$out"
echo "Done. The results are in: $out"
echo "Please send that file back. You can read it first: it is plain text."
open -R "$out" 2>/dev/null
read -r -p "Press Return to close this window."
