# AE Theme Studio for Mac (beta)

The Mac app changes After Effects' **interface colors**: panels, tabs, text and the highlight color. Pictures
behind the panels, sounds, the loading splash and the layout editor are Windows-only for now.

## What works

- The theme library, the Studio with its six colors, the readability check, and the Community section.
- **Apply** recolors the After Effects that is open. From 0.3.0 it is also meant to stay on after After Effects
  restarts; that part is still being tested on real Macs.
- **Live in AE** shows your changes while you edit. **Turn off** gives After Effects its own colors back.

Nothing inside the After Effects app is changed. The colors are sent to the running After Effects, and one small
script in After Effects' own settings folder brings them back at the next start. Turn off removes it.

## Opening it the first time

The app is not signed with a paid Apple developer account, so macOS asks before it opens: right-click the app and
choose **Open** (on the newest macOS: System Settings > Privacy & Security > **Open Anyway**). macOS may also ask
whether the app may control After Effects: say OK.

The first Apply sets up a small add-on for After Effects. On a Mac with Apple's developer tools it is built on
the spot from `AE Theme for Mac/AeInterfaceTint.cpp`; without them the app uses a ready-made one when it carries
one (see `.github/workflows/mac-addon.yml`).

## If something goes wrong

Every Apply writes what happened to `ae-theme-report.txt` in your home folder. Send that file along when you
report a problem.

## Building it

On Windows, with the .NET 10 SDK: `mac\AeThemeStudio.Mac\pack.ps1` makes `mac\dist\AE-Theme-Studio-Mac-<version>.zip`.
