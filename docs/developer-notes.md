# AE Theme Studio 4

A Windows app that themes Adobe After Effects. It recolors AE's own interface as AE draws it, and edits the preferences AE reads for everything else.

## What's new in v4
- **Full color themes:** six palette colors (background, panels, rows and headers, secondary text, text, accent) recolor AE's whole native UI. Text stays crisp, and footage and label colors are untouched.
- **Color theory engine** (`Core/ColorTheory.cs`):
  - **Perceptual color:** themes are designed in OKLCH (perceptual lightness, chroma and hue), so the panel, row and accent steps look even.
  - **Readability:** every theme is checked against WCAG contrast:
    - text on panels 7:1
    - secondary text, values and expression tokens 4.5:1
    - playhead and markers on the timeline rows 3:1
    - the first eight label colors clearly different from each other
  - **Colors kept:** a theme keeps its own colors. Only failing colors move, and only in lightness. Vibrance and text color are capped where they would wash text out.
- **Vibrance:** pushes a theme's colors toward rich, saturated versions and lifts dark panels into real color. Greys and white text stay as they are.
- **Text color:** AE's text, tab labels and icons take a theme color.
  - By default that's the theme's contrasting color (the playhead color, e.g. pink in Miku), because text in the same hue as the panels just reads as white. A text hue can also be picked.
  - Brightness is kept and saturation is capped, because AE also fills the selected layer-name box with the text color.
- **Presets are full looks**, inspired by Doki Theme's character packs and Discord/Spotify frosted-glass themes. Choosing a preset makes its art from its colors (cached):
  - a frosted (blurred, dimmed) wallpaper across all panels
  - sharp art around the comp
  - a badge in the viewer's corner
  - a matching **loading splash**, written into AE when it's closed and backed up like any splash (Splash tab)
- **Theme packs from a folder:** **New pack from folder…** turns a folder of pictures into a full pack (`Core/ThemePacks.cs`).
  - The biggest picture becomes the frosted wallpaper and the splash. Tall transparent cut-outs stand beside the comp. Small transparent stickers become the corner badge and panel stickers.
  - Colors are taken from the characters first, then the wallpaper. File names starting with wallpaper, splash, left, right, badge or sticker choose jobs explicitly.
- **Frosted glass:** every image layer has **Blur** and **Dim**, so busy art stays readable behind text. The processed copy is cached; the theme keeps the original.
- **Image layers:** up to 16 images (transparent PNGs work), stacked like AE layers.
  - Each has a size, pan, rotation and opacity, and a target:
    - **across all panels:** one picture over the whole window; every panel and the comp viewer show their part of it
    - **in every panel:** fitted to each
    - **in one panel:** by its tab name, picked from the panels open in AE
    - **around the comp** in the viewer
  - With **Live in AE** on, changes reach a running AE about half a second after you stop adjusting.
  - How it works: panels learn where they sit from the window being painted (dvaui's BeginPaint), and active tab names from the white tab label drawn in each panel frame (dvaui's DrawStringImpl, watched only).
- **Background images:** AE draws them itself, behind everything; nothing is layered over AE.
  - **Composition viewer:** the image fills the area around the comp. It's copied into the viewer's GPU frame right after AE's pasteboard fill (CUDA driver API), so the comp draws over it.
  - **Panels:** behind panel content (Direct2D, through each panel surface's own device context), cover-fit per panel.
  - Each has its own opacity over the theme's panel color.
- **Every element separately:** 18 interface elements can each have their own color, from panel background and scrollbar thumbs to layer rows, the work area bar and the playhead. Each one follows the palette until you change it.
  - The elements were identified by flashing each exact color AE draws and seeing what changed.
- **Extension panels follow the theme:** the colors AE reports to CEP/HTML panels (`appSkinInfo`, `ThemeColorChanged`) come from the theme. Whether a panel uses them is up to that panel.
- **Interface font (experimental):** swaps the family and scales the size of AE's UI text.
- **Viewer:** composition viewer background, grid and guide colors.
- **One preset: Snow Miku · Paper Moon.** A paper-cut winter night drawn from Snow Miku 2023's own details (the crescent moon on her broom, the gold snowflake, the pink bow).
  - Art: layered paper hills and pines with soft shadows, a gold crescent, snow at three depths and Miku flying across the moon as a paper cut-out.
  - The Timeline has its own strip (`timeline` mode): the moon through its phases, new to new, left to right across the track area, over the paper snowfield. It's the top layer, so it replaces the wallpaper there. The image's vertical middle stays empty because the time ruler is a thin window of its own that shows only that slice.
    - The moons are quiet periwinkle paper cut-outs, not gold, and the strip has no four-point sparkles. After Effects paints the whole track area as one fill, so open property rows show the art straight through: gold moons hid the gold keyframes sitting on them, and a sparkle among the rows read as an icon.
  - Image layers draw in theme-file order: the first is at the bottom. (The layout editor lists them top-first.)
  - Built in After Effects by `art/paper-moon.jsx` (modes `wall`, `art`, `splash`, `hero`). The renders live in `art/presets/snow-miku` and are carried inside the exe; the app unpacks them to `%APPDATA%\AeThemeStudio\presets\snow-miku`, so the exe works on its own and an applied theme keeps its pictures when the exe moves.
  - Hand-set palette: night ink, dusk and periwinkle panels, lilac values, ribbon-pink playhead and guides, moon-gold keyframes. Labels are named for her outfit (Ribbon, Moon, Hair, Pompom, Broom…).
- **Theme files** carry `formatVersion: 4`. Older theme files still open.
- **Updates** (`Core/Updates.cs`): on start the app reads the public releases list of `Updates.Repo` on GitHub. A newer version shows an "Update to …" button: it downloads that release's `*-Setup.exe` from the same page, holds it to the SHA-256 GitHub lists, and runs it silently with `/REOPEN=1` so the new version opens when it's done (a release without an installer opens its page in the browser instead). The "v4" badge opens the update log (the releases' notes).

| Part | What it changes | Where |
|---|---|---|
| Interface brightness | `User Interface Brightness (4) [0.0..1.0]` (finer than AE's own slider) | `Prefs-indep-general.txt` |
| Interface colors | Full palette or a single tint, plus per-element colors for 18 UI elements. Drawn natively by AE. Live while AE runs | Loaded into AE at runtime (see below); nothing in the install is patched |
| Interface font | UI font family and size (experimental) | Loaded into AE at runtime |
| Viewer | Viewer background preset, grid and guide colors | `Prefs.txt`, `Prefs-indep-general.txt` |
| Label colors and names | All 16 labels: colors, timeline bars, label menu names | `Prefs-indep-general.txt` |
| Expression editor | 13 syntax/background colors, written to the **Custom** expression theme, which is then selected | `Prefs.txt` |
| Hidden colorizing flags (experimental) | `Enable_Theme_Colorizing`, `Enable_Theme_Color_Menu`. Undocumented. Tested on AE 26.5: no visible effect (AE's Preferences don't show the shared highlight-color options, and the Window menu has no theme editor) | `Debug Database.txt` |
| Splash | The loading splash: `AE_SPLASH`, `AE_SPLASH_AT_3TO2X`, `AE_SPLASH_AT_2X` PNG resources (1x / 1.5x / 2x) | `Support Files\AfterFXLib.dll` in the AE install |
| Sounds | The WAVs AE plays when a render finishes or fails, and a few others | `Support Files\sounds` |
| Wallpaper overlay (not part of a theme) | Click-through image drawn over the AE window at low opacity. Live, no prefs touched. Set in its own window (**Wallpaper overlay…** at the top of the Library) | (runs in the app or tray) |

The Studio's inspector follows what you're changing: **Overview** (every part of the theme with its switch, and Export/Delete), **Colors** (interface colors, brightness, viewer; the interface font and the experimental flags sit under Advanced), **Labels**, **Expressions**, **Images** (the list of background images and where each goes; placing, sizing, blur and fade are in the layout editor), **Font**, **Sounds** and **Splash**.

AE's own settings only offer grey brightness levels. Interface colors go further by tinting the greys as AE paints them.

## Use

1. Install with `dist\AE-Theme-Studio-4.4.0-Setup.exe` (everything it needs is included — no .NET download and no admin prompt), or run `dist\AeThemeStudio.exe` directly (needs the .NET 10 Desktop Runtime). Hover the **v4** badge to see when the running copy was built.
   - The installer adds Start Menu and Desktop shortcuts, bundles `community.json`, and lets you double-click `.aethemepack` files to import and open them straight in AE Theme Studio.
   - Starting the app a second time brings the open window forward (also from the tray).
   - The first time it runs, a short tour lights up each part of the window in turn (themes, preview, tabs, Live in AE, Apply). **Skip** or Esc ends it; the **?** button in the title bar runs it again.
2. Pick your AE version. The After Effects that's open is picked for you, else the installed one.
   - Every version with prefs in `%APPDATA%\Adobe\After Effects` is listed. After Effects leaves old prefs folders behind after an update (26.0 next to 26.5): those chips say **old settings**, and ones with no install say **not installed**. They sit behind **Show N older** (remembered) unless one of them is the version in use.
   - If After Effects is open in another version than the one picked, Apply asks which one you mean.
3. The app opens on the **Library**: every theme as a card (what After Effects has now, the built-in ones, then yours). Click a card to open it in the **Studio**: a large picture of After Effects wearing the theme, with the inspector on the right. Tweak it there, then click **Apply to After Effects** in the title bar. **Themes** (top left) goes back to the Library; the theme stays open with your changes.
   - AE rewrites its prefs when it quits, so themes are written while AE is closed. If AE is open, the apply is queued and runs the moment AE closes.
   - The status line then lists everything that went in: interface colors, images, sounds, labels, splash and so on. The preview's caption also says how many images and sounds a theme adds, and warns in red when one of its image files is missing.
   - Each section has an **Include** switch. Sections switched off are left untouched.
   - Keys: **Ctrl+S** saves the open theme, **Esc** goes back to the Library, **Delete** removes the selected theme of yours (after asking), **Ctrl+F** goes to the search box. The search box appears once there are more than 8 cards and narrows your themes and the Community's by name.
   - Files can be dropped on the window: a theme file is imported; pictures become a new theme on the Library, and image layers of the open theme in the Studio.
4. **Save to My themes** / **Import** / **Export** share themes as `.aetheme.json` files.

### Built-in themes, packs, and the Community

- **Built-in themes** are theme packs in `art/presets/<id>/`, carried inside the exe. There is one: Snow Miku ·
  Paper Moon, built around an official illustration (cropped and scaled, never redrawn). Its colors, labels and editor colors are
  read from that art.
  - To rebuild or add one: put the source pictures and a `recipe.json` in `art/sources/<id>/`, then run
    `python tools/build_pack.py art/sources/<id>/recipe.json` (the recipe format is at the top of the script).
  - The art belongs to its studios. It's fine for your own copy; giving the app away or publishing these themes
    is at your own risk.
  - The earlier procedurally drawn themes are kept in `art/retired/` and aren't shipped.
- **A theme pack** is a folder, or that folder zipped as `.aethemepack`: `theme.json` plus every picture and
  sound it names, and `cover.jpg`, the poster on its card. [`art/PACK-FORMAT.md`](art/PACK-FORMAT.md) describes
  it and how After Effects uses each picture. **Export…** (Studio > Overview) writes one, **Import** adds one to
  My themes (unzipped into its own folder under `%APPDATA%\AeThemeStudio\themes`).
- **Export for Mac…** (Studio > Overview) saves the theme's interface colors, and only those, as a zip for After
  Effects on a Mac: the files of `mac/AE Theme for Mac` plus `theme-colors.txt` written from the theme.
  - A pack can come from a stranger, so reading one takes only JSON, JPEG, PNG and WAV files, only into its own
    folder, only up to 48 MB zipped; a path in it that points outside the pack is dropped.
- **Cards** show the theme's poster (`cover.jpg`, else its splash or biggest art). Under the pointer the card
  changes to After Effects wearing the theme (drawn the first time it's wanted; a published theme brings its own
  `preview.jpg`).
- **Community** (bottom of the Library): themes other people published. A click downloads one, adds it to My
  themes and opens it. **Publish…** (Studio > Overview) asks for a name, who it's by, and a tick that it's yours
  to share, then uploads the pack with its card pictures; it shows up for everyone at once. Right-click a
  community card to report it.
  - Published themes live on a server set by `community.json` beside the exe: a Supabase project for everyone,
    or a plain folder for a shared drive or a trial. [`tools/community/README.md`](tools/community/README.md)
    has the ten-minute setup and what the owner should keep an eye on. Without `community.json` the section says
    it isn't connected.

### Safety
- Before every apply or restore, the three prefs files are copied to `%APPDATA%\AeThemeStudio\backups\<version>\`. The first copy is kept as `original` permanently. **Backups…** restores any of them.
- **Backups… › Back to stock After Effects** takes everything out in one go (AE closed): the interface theme and its startup loader, the sounds and the loading splash, and the labels, brightness, expression and viewer colors go back to what `original` held. Only those lines are written, so other After Effects preferences changed since stay as they are.
- The prefs editor changes only the specific lines for the settings it writes. Every other byte is preserved (tested against real prefs files).
- **Shared theme files are untrusted.** Reading one (`ThemeLibrary.Read` → `Clean`):
  - refuses files over 4 MB
  - strips control characters and caps text lengths (names, label names, font, paths)
  - forces every number finite and in range
  - keeps at most 16 image layers, known sound slots only, and known interface elements with real colors only
  - Unreadable, locked or broken files are skipped in the list, never fatal.
- **The settings file AE reads** (`interface-tint-<AE major>.txt`, one per After Effects version; a version without its own yet reads the older shared `interface-tint.txt`) is built by `InterfaceTintService.BuildConfig`:
  - No value can carry a line break, so a theme can't add its own lines.
  - Every color must parse, and every number is finite.
  - `dll=` is written last.
  - The loader script in AE also refuses any library that isn't `AeInterfaceTint-<hash>.dll` in the app's own `native` folder.
- **Images sent to AE** are checked from their header first (`ThemeArt.SendablePath`):
  - Missing, empty, truncated or fake images are left out.
  - Anything over 8192 px a side or 40 MP goes as a scaled-down copy.
  - The native library refuses anything over 20,000 px before decoding.
- **Sounds** must be real WAV files under 20 MB. Every file is checked before any is swapped.
- **Native library:**
  - Layer sets are reference counted, so a live push never frees pixels a painter is still drawing.
  - The viewer's composite buffer is locked.
  - Layer numbers are finiteness-checked and clamped; zero-size placements are skipped; panel names are always terminated.
  - The diagnostic exports never write past their buffer and emit valid JSON.
- `tests/AeThemeStudio.Tests/LimitTests.cs` covers all of this with hostile input (injection attempts, NaN/∞, giant and fake images, oversized files, reserved file names, concurrent writes).

### Splash screen
- The splash is part of the theme (**Splash** tab: Include, Choose image…, shade the left side). It goes in with **Apply** while AE is closed; the tab shows what's in AE now next to the theme's own. **Restore Adobe's splash** puts Adobe's back on its own.
- The install folder comes from `HKLM\SOFTWARE\Adobe\After Effects\<major>.0\InstallPath`.
- Your image is cover-cropped to each splash size, masked with AE's own rounded-corner alpha, and optionally shaded on the left where AE draws its loading text.
- Install works on a copy of the DLL: the three resources are replaced with `UpdateResource`, then the copy must pass a check that every section except resources/relocations is byte-identical and still maps as a DLL. Only then is it swapped in. Other modifications in the DLL are preserved.
- Before the first change per DLL version, the original splash PNGs and a full copy of the DLL are saved in `%APPDATA%\AeThemeStudio\splash\<install> <file version>\original`. **Restore** writes only the original images back. It never swaps in an old DLL.
- AE must be closed. If the install folder isn't writable, the app re-runs itself elevated (`--splash-install <job.json>`) just for the DLL write.
- Creative Cloud updates replace the DLL (Adobe's splash returns). Apply the theme again afterwards.

### Interface color
- AE paints its UI through the Direct2D backend in Adobe's `dvaui.dll`. `native/AeInterfaceTint` hooks three of its exported functions in memory: `OSSupplier::NewBrush`, `OSSupplier::NewPen` and `OSSurfaceInterface::PaintRect`.
  - Dark greys (luminance ≤ 0.5, near-zero saturation) are pulled toward the chosen color with their luminance kept.
  - Text, icons, label and accent colors, and footage (drawn as images) are untouched.
- Before hooking, each function's first instructions are decoded. Only a short list of known prologue forms is accepted; anything else makes the hook refuse rather than guess. The app runs the same check on disk to show whether a version is supported:
  - AE 2025 and 2026: full support.
  - AE 2024 and earlier: partial support. They have no `PaintRect`, so panel backgrounds stay grey.
- AE loads the library as an ExtendScript `ExternalObject` from a small loader script:
  - **Live:** the script is sent to the running AE with `AfterFX.exe -r`.
  - **Every launch:** the script is installed once in AE's `Support Files\Scripts\Startup`. Admin rights are needed if AE is in Program Files.
- The color itself lives in `%APPDATA%\AeThemeStudio\interface-tint-<AE major>.txt` (`InterfaceTintService.ForAe` picks the version), so changing it never needs admin rights and each After Effects version keeps its own theme.
- A loop (GIF, video) is decoded once: the library keeps its frames in `%APPDATA%\AeThemeStudio\loops\<hash>.frames` and reads them back at later starts and live pushes (about 30 ms instead of seconds). The hash covers the file's path, size and time; a cache unused for a week is deleted.
- **Per-element colors** use an exact-color override table in the library: one RGBA value AE draws maps to one new color, checked before the palette gradient. The element catalog (`Core/InterfaceElements.cs`) was measured on AE 2026 Darkest. On other builds or brightness settings, the gradient still themes everything; only per-element precision is lost.
- **Extension panels:** `csxsmanager.dll`'s imports of `GetContentBackgroundColor` and `ThemeClient::GetThemeColor` are redirected (import-table patch, csxsmanager only), then `CSXSManager::UpdateSkinInfo()` pushes the colors to open panels.
- **Extension panels that ignore AE's colors** (`Core/PluginPanels.cs`): while Live in AE is on, each panel that ships a `.debug` file is reached on its local debugging port (it only listens while Adobe's `PlayerDebugMode` is on; the app never sets that). Its page gets a script that swaps every grey in its style rules, inline styles and SVG attributes for the color AE's own grey of that lightness gets (`InterfaceTint.Apply`), and keeps doing so as the page changes. Switching Live off, Apply, or closing the app puts the panels back; nothing is written to disk. Canvas drawings and picture icons stay as they are, and two panels that name the same port can't both be reached.
- **Viewer pasteboard** (the area around the comp):
  - AE doesn't paint it with a UI brush. `aedisplay.dll` fills the viewer's GPU frame with `GF::FillWithColor`, a delay-loaded import from `GPUFoundation.dll`, using the panel grey.
  - Only aedisplay's import is redirected, so renders never go through it. Only AE's exact interface greys are recolored, and the color is written back in the frame's BGRA order.
  - Measured route: the viewer's Direct3D 12 clears and the `DrawVideoFrame` background are black; the grey is this fill.
- **Extension panels that hardcode their colors** (Color Deck, PrimeTools) can't follow a theme. They never read AE's colors, and editing their files would break CEP's signature check.
- **Fonts:** `IDWriteFactory::CreateTextFormat` (DirectWrite, function-table slot 15) and dvaui's import of `CreateFontIndirectW` (GDI) get the family swapped and the size scaled.
- To undo, use **Remove loader**, or delete `AeThemeStudio Interface Color.jsx` from the Startup folder, then restart AE.
- Build the library with `native/build.ps1` (Visual Studio C++ tools). It's copied into `src/AeThemeStudio/Native` and embedded in the exe.

### Preview, Live in AE, and unsaved changes
- **Two views** share the window (`MainWindow.xaml`): the **Library**, a gallery of theme cards, and the **Studio**, one theme with a canvas (the picture of After Effects) and an inspector (its parts). `ShowStudio` / `ShowLibrary` switch between them. A card's picture is the theme's splash or biggest art, loaded in the background and cached in `%APPDATA%\AeThemeStudio\thumbs`.
- **The window draws its own title bar** (`WindowChrome`): the app's name in the Library, the way back and the theme's name in the Studio, then the After Effects status, Live in AE, Save, Apply and the window buttons. The status line and **Backups…** are in a bar along the bottom. The app's icon is `app.ico`.
- **The canvas** takes all the room left of the inspector (`SizePreview` fits the workspace's shape into it); under it is a strip with every image the theme adds, and the layout editor.
- The preview itself: After Effects drawn in the selected theme. It uses its interface colors (or your current ones), a sketch of each panel's text, rows and values, and every image placed exactly where AE will draw it. It's drawn on your measured workspace when the layout editor has read it (`Controls/ThemePreview.cs`) and redraws as you edit. Next to it is a list of each image the theme adds and what it's for.
- **Live in AE** (title bar of the Studio, and the same switch in the layout editor): while on, the theme on screen goes into the running AE half a second after each change: interface colors, font, images and sounds. Labels, brightness and the splash still go in with Apply.
  - Clicking through themes with it on shows each one in AE. Switching it off puts back exactly what AE had when it was switched on. If AE is busy, the switch stays off and the old look is kept to put back next time.
  - It starts off, so nothing reaches AE until asked. Apply makes the theme AE's own and switches it off without putting anything back. Quitting the app switches it off first.
- **Unsaved changes:** an **Edited** badge next to the name shows the theme differs from how it was loaded or last saved (compared as its saved JSON, `ThemeLibrary.Fingerprint`). Picking another theme or quitting asks: Save to My themes, Don't save, or Cancel.
- **Apply** always says the same thing. With AE open it asks to finish when AE closes; a queued apply shows in a banner above the status bar, with its own **Cancel**.
  - While After Effects shows a dialog (Preferences, an alert) it drops scripts, each with an error box of its own. The app sees the dialog and says to close it instead of sending.
  - The loader tells the app when it starts running, so a slow one (big images) is waited for rather than sent twice. After Effects warns about a second script that arrives while one is running.
- A live update AE misses while busy is sent once more after 6 seconds.
### Image layout editor
**Background images → Layout editor…** opens a to-scale copy of your After Effects workspace for placing your own images. The editor itself is laid out and colored like After Effects:
- a menu bar, and a Tools bar with Selection, Hand, Zoom and Rotation (V/H/Z/W) and Snapping
- a **Project** panel for assets, with a preview and Name/Type/Size columns
- the **Composition** panel, with AE's magnification menu
- **Effect Controls**, with twirl-down groups and blue scrubbable values (Position in pixels, Scale %, Rotation `0x+0.0°`, Opacity)
- a **Timeline** of the layers, with show/lock switches, label colors by where each image lives, layer numbers, layer bars and a playhead

AE's shortcuts work too: Ctrl+D, Ctrl+[ / ], Ctrl+L, `.` `,` `/`, Shift+`/`.

**Docking.** The panels dock like After Effects' (`Controls/DockHost.cs`):
- Drag a panel's tab, and a drop zone shows where it will land. The middle of a panel (or its tab row) adds it as a tab; an edge splits that panel; the window's edge docks it across the whole window.
- Drop a tab outside the window to float the panel in its own window. Drag a floating panel by its tab row back over a panel to dock it again, or use its ≡ › Dock Panel.
- Each panel's ≡ menu has Close Panel, Undock Panel, Close Other Panels in Group, and Maximize Panel. `` ` `` or double-clicking a tab maximizes the panel under the pointer.
- **Window** turns panels on and off and switches workspaces (Standard, Minimal, Big Canvas). The toolbar has the same workspace switches.
- The arrangement, including floating panels, is remembered.
- Panels: Project, Composition, Effect Controls, Timeline, Panels, Align, Effects & Presets, Info.

**Styling each panel.** The **Panels** panel lists **All Panels**, the **Composition Viewer**, and every panel of your workspace as measured from AE (your own extension panels included). Pick one there, or click its tab strip or an empty spot of it in the Composition panel, and Effect Controls shows that panel's controls:
- **Background:** None, Color, Gradient (two colors and a direction) or Image. It has opacity, plus blur and dim for images, and the theme's colors as swatches.
- **Stickers in This Panel:** select one, or Add Sticker (it lands in the panel's corner).
- **Panel:** Copy Style to All Panels, Select Background Layer (to move or scale it like any layer), Clear This Panel.

After Effects draws an image into a named panel, so a color or gradient is a small generated image shaped like the panel (`Core/PanelFills.cs`; the colors are kept in its file name). It's placed as that panel's background layer (`Role = panel-background`), under the stickers and above the All Panels background. A panel's style shows whenever its tab is the front tab. The **Timeline** is special: its tab carries the open comp's name, so the library finds it by the grey it paints its track area with (`#393939`). A Timeline style applies to every timeline, whatever comp is open, and to the empty Timeline (tab "(none)").

**Render Queue** is listed too. It usually shares the Timeline's place, and its style shows while its tab is in front.

**Sounds.** The editor's **Audio** panel covers every sound After Effects plays:

| Sound | AE's file |
|---|---|
| Render Finished | `rnd_okay.wav` |
| Render Failed | `rnd_fail.wav` |
| Snapshot (the viewer's camera button) | `snap.wav` |
| Roto Brush Stroke / Background Stroke | `samurai_fg.wav` / `samurai_bg.wav` ("Samurai" is AE's internal name for Roto Brush) |
| Refine Edge Stroke / Erase Stroke | `hairbrush_fg.wav` / `hairbrush_bg.wav` ("HairBrush" is the Refine Edge brush) |

AE reads the file each time, so each sound can be AE's own, a built-in made by the app, or your own WAV:
- Built-ins for renders: Chime, Sparkle, Level Up, Coin, Bloop, Mini Fanfare, Buzz, Sad Descend, Error Blips.
- Built-ins for tools: Camera Shutter, Swish, Soft Tick, Pop.
- Paper Moon's set (the preset uses all of them): Music Box and Music Box Wind-Down for renders, an original phrase on music-box tines in a small reverb room; Paper Snip for snapshots; Powder Brush and Frost Shimmer (each with a softer variant for Alt strokes) for Roto Brush and Refine Edge.
- `--apply-sounds <theme file | preset name>` puts a theme's sounds into AE, even while it's open.

Each sound has a ▶ preview, and with Live on a new choice is in AE immediately. Every file is checked before anything changes. The originals are kept in `%APPDATA%\AeThemeStudio\sounds\original` and put back for "After Effects default" or **Restore After Effects' Sounds** (`Core/RenderSounds.cs`). Sounds are saved with a theme and applied with it.

### Command line
- `AeThemeStudio.exe --layout-editor` opens straight into the image layout editor.
- `AeThemeStudio.exe --tray` starts in the tray (e.g. from Startup) so the wallpaper overlay is ready when AE opens.
- `AeThemeStudio.exe --snapshot <dir> [theme name]` renders each tab to PNG and exits (for docs/dev).

## Design tokens
The app's look comes from `Themes/Styles.xaml`; XAML uses these names, not raw values.
- **Text sizes (5):** `TextSmall` 11 (badges, thumbnail captions), `TextCaption` 12, `TextBody` 14 (Windows' own body size), `TextHeading` 15, `TextTitle` 26. Buttons and dropdowns are at least 32 tall, text boxes 30; spacing is in steps of 4. Headings use `DisplayFont` (Segoe UI Variable Display); icons are glyphs of `IconFont` (Segoe Fluent Icons, or MDL2 on Windows 10).
- **Corners (4):** `RadiusSmall` 6 (controls, thumbnails), `RadiusMedium` 10 (cards, panels, banners, pop-ups), `RadiusLarge` 14 (theme cards in the Library), `RadiusRound` (pills: chips, switches, badges, the status pill).
- **Colors:** neutral dark greys with no color of their own, each step lighter than the one under it, from the frame up (`Rail` for the title bar and status bar, `Bg` for the Library and the Studio's canvas, `Panel` for cards, `Raised`, `Hover`), lines (`Line`, `Hairline`, `FieldLine`), text (`Text`, `Muted`, `Faint`), `Accent`, `AccentSoft`, `Danger`, `Good`, `Warn`, plus one-job colors (`OnAccent`, `AccentHover`, `WarnSoft`, `Subtle`, `Wash`, `Field`, `ThumbBack`, `Well`, `SwatchEdge`, `ScrollThumbBrush`).
- **The accent follows the theme on screen** (`AppAccent.cs`): the theme's accent color, lightened and toned down so it reads on the dark surfaces without glaring (`AccentTone.Readable`, checked for contrast in the tests), or the default violet for a theme with no interface colors. So `Accent`, `AccentSoft` and `AccentHover` are looked up with `DynamicResource`, and every window calls `WindowLook.Apply(this)` in its constructor, which also gives it the dark title bar.
- **Motion** (`Motion.cs`): three durations, Windows' own control timings (`Fast` 83 ms for hover and press, `Base` 167 ms for a control changing state, `Slow` 250 ms for content arriving; things arriving start fast and slow to a stop) and a handful of shared moves (`Enter`, `Pop`, `FadeTo`, `Flash`, `Dim`). Styles use the durations with `{x:Static m:Motion.Fast}`. All of it is off when Windows has animations switched off, and for `--snapshot` renders.
  - What moves: buttons wash and dip, switches slide, tabs and chips fade between states, a tab's page and a newly picked theme fade in, the accent glides to the new theme's color, the status line and the status bar's edge answer an apply or a save, the Library and the Studio fade in as you move between them, and the window behind a dialog dims.
- **Loaders** (`Controls/Loader.cs`): one small animated mark per kind of waiting, drawn in the text color around it like an icon. `--snapshot` also writes `loaders.png`, a sheet of each one through its loop, and `page<N>-<tab>.png`, each tab's whole page however far it scrolls.
  - `Ring`: working on it. On the preview while a newly picked theme is drawn, and in the Apply button ("Applying…") until the apply is done.
  - `Dots`: waiting for After Effects to answer. In place of the status icon while a theme is being sent.
  - `Pulse`: a picture will show up here. On theme cards and image thumbnails until they've loaded; the picture then fades in.
  - `Signal`: connected and sending. In the status pill while Live in AE is on.
  - `Clock`: waiting for something else first. In the banner of an apply queued until After Effects closes.
- **Short first, detail on request.** A section's caption is one line; the longer explanation sits behind the (i) beside its title (`local:Hint.Text`, shown on hover, keyboard focus or a click). Options most themes don't need are folded away: **Fine-tune** (vibrance and tinted text) under the palette, **Advanced** (the experimental flags) at the end of Colors, and **How the splash is changed** under Splash.
- The layout editor copies After Effects' own look, so it keeps its own `Ae…` palette in its window resources (`AeGap`, `AePanel`, `AeText`, `AeSelect`, `AeEdge` and so on).
- Raw colors left on purpose: drawings of After Effects (the wallpaper window's mock, the label timeline preview, the miniature AE in the Colors tab), the color picker's hue spectrum, and the brightness slider's gradient.

## Build

```
dotnet build AeThemeStudio.slnx
dotnet test AeThemeStudio.slnx
dotnet publish src/AeThemeStudio -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist
powershell -ExecutionPolicy Bypass -File installer\build.ps1
powershell -ExecutionPolicy Bypass -File installer\test-installer.ps1
```

Layout: `src/AeThemeStudio/Core` (prefs parsing, apply/backup, presets, theme files), `Overlay` (wallpaper + tray), `Controls` (color picker), `ViewModels`. Tests in `tests/`, Windows user installer (Inno Setup 6) in `installer/`.
