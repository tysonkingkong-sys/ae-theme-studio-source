# AE Theme Studio

A free app that gives Adobe After Effects a new look: its colors, pictures behind the panels, sounds and the
loading splash. Made by **yuhframer**.

After Effects draws the new colors itself, so text stays crisp and your footage is never touched. Everything the
app changes is backed up first and can be undone from **Backups & reset…**.

## Get it

- **Windows:** download the newest `AE-Theme-Studio-…-Setup.exe` from the
  [releases page](https://github.com/tysonkingkong-sys/ae-theme-studio-releases/releases/latest) and run it.
  Nothing else to install, and no admin prompt. The app updates itself from the same page.
- **Mac (beta, interface colors only):** see [mac/](mac/).

The app looks at your After Effects version and says up front which parts it can change there. Recoloring the
whole interface is built and measured on After Effects 2026.

## What it does

- **Full color themes.** Six colors (background, panels, rows and headers, secondary text, text, accent) recolor
  the whole After Effects window. Every one of 18 interface parts can also have a color of its own.
- **Readable by design.** Each theme is checked for contrast, and one click fixes the colors that fail.
- **Pictures.** Up to 16 image layers behind the panels and around the composition, each with blur and dim so
  text stays readable.
- **Live in AE.** See changes in an open After Effects about half a second after you make them.
- **A theme from your pictures.** Pick a few pictures and the app builds the colors, wallpaper and splash from them.
  Or take only the colors from one picture.
- **Quick start.** Change just the highlight color, switch to a light look, or make the text bigger.
- **More to change:** label colors, expression editor colors, the composition viewer, the interface font, the
  sounds After Effects plays when a render ends, and the loading splash.
- **Share.** Publish a theme to the Community section, export it as one file, export its colors for a Mac, or save
  a picture of it.

## Build it yourself

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
dotnet build AeThemeStudio.slnx
dotnet test AeThemeStudio.slnx
```

The installer is built with [Inno Setup 6](https://jrsoftware.org/isinfo.php):

```
powershell -ExecutionPolicy Bypass -File installer\build.ps1
```

| Folder | What is in it |
| --- | --- |
| `src/AeThemeStudio` | The Windows app (WPF) |
| `native/AeInterfaceTint` | The small library that recolors After Effects from the inside |
| `mac/` | The Mac app (Avalonia) and the Mac add-on |
| `tests/` | The tests |
| `installer/` | The Windows installer |
| `tools/community` | How to set up a Community server of your own |
| `docs/developer-notes.md` | How each part works, in detail |

The Community section needs a `community.json` next to the app. This copy of the source has none, so a build of
your own starts with the Community switched off. [tools/community](tools/community/README.md) says how to connect
one.

## License

Copyright © 2026 yuhframer.

AE Theme Studio is free software: you can redistribute it and modify it under the terms of the
[GNU General Public License, version 3](LICENSE). If you pass on a changed version, it has to stay under the same
license and keep this credit. It comes with no warranty.

**The artwork is not part of that license.** The pictures in [art/presets/snow-miku](art/presets/snow-miku) show
Hatsune Miku, a character of Crypton Future Media, INC. They belong to their owners and are included only so the
built-in theme works. See the [notice](art/presets/snow-miku/NOTICE.md) there.

AE Theme Studio is not made or endorsed by Adobe. Adobe and After Effects are trademarks of Adobe.
