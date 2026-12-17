using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace AeThemeStudio.Core;

/// <summary>
/// Interface color: tints AE's own panels, tabs and toolbars.
///
/// The work is done inside After Effects by AeInterfaceTint.dll (native/AeInterfaceTint), which hooks the three
/// Direct2D functions in dvaui.dll that AE paints its UI with. AE loads it as an ExtendScript ExternalObject from
/// a small loader script: either sent to a running AE with <c>AfterFX.exe -s</c>, or run at every launch from
/// AE's Scripts\Startup folder. The loader reads the color from %APPDATA%\AeThemeStudio\interface-tint-&lt;AE
/// version&gt;.txt, so changing the color never needs admin rights and each AE version keeps its own theme. Nothing in AE's install is patched; restarting AE without the
/// loader brings back AE's own colors.
/// </summary>
public static class InterfaceTintService
{
    public const string StartupScriptName = "AeThemeStudio Interface Color.jsx";
    const string ResourceName = "AeThemeStudio.Native.AeInterfaceTint.dll";

    /// <summary>
    /// The After Effects version the settings are read and written for ("26" for AE 2026, set with
    /// <see cref="ForAe"/>): each version has its own file, so a theme applied to one never shows up in another.
    /// A version with no file of its own yet reads the one every version shared before (interface-tint.txt).
    /// </summary>
    public static string? AeMajor { get; private set; }

    /// <summary>Points the settings at one After Effects version ("26.5"), or with null at the shared file.</summary>
    public static void ForAe(string? version) => AeMajor = version?.Split('.')[0];

    static string SharedConfigPath => Path.Combine(AppPaths.DataDir, "interface-tint.txt");
    static string ConfigPath => AeMajor == null ? SharedConfigPath : Path.Combine(AppPaths.DataDir, $"interface-tint-{AeMajor}.txt");
    static string StatusPath => Path.Combine(AppPaths.DataDir, "interface-tint-status.json");
    static string LiveScriptPath => Path.Combine(AppPaths.DataDir, "interface-tint-apply.jsx");
    /// <summary>Written by the loader the moment AE starts running it: "AE got the request and is working on it".</summary>
    static string StartedPath => Path.Combine(AppPaths.DataDir, "interface-tint-started.txt");

    // ------------------------------------------------------------------ Settings (read by the loader in AE)

    static Dictionary<string, string> ReadValues()
    {
        var path = File.Exists(ConfigPath) ? ConfigPath : SharedConfigPath;
        if (!File.Exists(path)) return new Dictionary<string, string>();
        return File.ReadAllLines(path)
            .Where(l => !l.StartsWith('#'))
            .Select(l => l.Split('=', 2))
            .Where(p => p.Length == 2)
            .GroupBy(p => p[0].Trim())
            .ToDictionary(g => g.Key, g => g.Last()[1].Trim());
    }

    /// <summary>The interface font AE will use, or null for AE's own.</summary>
    public static UiFonts? ReadFonts()
    {
        try
        {
            var values = ReadValues();
            var fonts = new UiFonts
            {
                Family = values.GetValueOrDefault("font") ?? "",
                Scale = double.TryParse(values.GetValueOrDefault("fontScale"), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? Math.Clamp(s, 0.8, 1.3) : 1.0,
            };
            return fonts.IsDefault ? null : fonts;
        }
        catch (IOException) { return null; }
    }

    /// <summary>Most image layers the native library takes.</summary>
    public const int MaxLayers = 16;

    /// <summary>The background images AE will use (empty paths when none).</summary>
    public static PanelBackgrounds ReadBackgrounds()
    {
        try
        {
            var values = ReadValues();
            double Opacity(string key, double fallback) =>
                double.TryParse(values.GetValueOrDefault(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? Math.Clamp(v, 0, 1) : fallback;
            var layers = new List<ImageLayer>();
            for (var i = 1; i <= MaxLayers; i++)
            {
                if (values.GetValueOrDefault("layer" + i) is not { Length: > 0 } spec || ImageLayer.FromSpec(spec) is not { } layer) continue;
                if (values.GetValueOrDefault("layerSrc" + i)?.Split('|') is { Length: >= 3 } src)
                {
                    layer.Path = src[0];
                    layer.Blur = double.TryParse(src[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : 0;
                    layer.Dim = double.TryParse(src[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
                    if (src.Length >= 4 && !string.IsNullOrWhiteSpace(src[3])) layer.Role = src[3];
                }
                layers.Add(layer);
            }
            var backgrounds = new PanelBackgrounds
            {
                ViewerImage = values.GetValueOrDefault("viewerImage") is { Length: > 0 } vi ? vi : null,
                ViewerOpacity = Opacity("viewerOpacity", 0.6),
                PanelImage = values.GetValueOrDefault("panelImage") is { Length: > 0 } pi ? pi : null,
                PanelOpacity = Opacity("panelOpacity", 0.25),
            };
            return new PanelBackgrounds { Layers = layers.Count > 0 ? layers : backgrounds.AllLayers() };
        }
        catch (IOException) { return new PanelBackgrounds(); }
    }

    /// <summary>The tint AE will use: null when off.</summary>
    public static InterfaceTint? ReadConfig()
    {
        try
        {
            var values = ReadValues();
            if (values.GetValueOrDefault("enabled") != "1") return null;
            // "palette"/"color" are what AE gets (vibrance applied); "basePalette"/"baseColor" are the picked colors.
            var color = ColorUtil.Normalize(values.GetValueOrDefault("baseColor") ?? values.GetValueOrDefault("color") ?? "");
            if (color == null || !double.TryParse(values.GetValueOrDefault("strength"), NumberStyles.Float, CultureInfo.InvariantCulture, out var strength))
                return null;
            var paletteText = values.GetValueOrDefault("basePalette") ?? values.GetValueOrDefault("palette");
            var palette = paletteText is { Length: > 0 } p ? InterfacePalette.FromArray(p.Split(',')) : null;
            var vibrance = double.TryParse(values.GetValueOrDefault("vibrance"), NumberStyles.Float, CultureInfo.InvariantCulture, out var vib) ? Math.Clamp(vib, 0, 1) : 0;
            var textColor = double.TryParse(values.GetValueOrDefault("textColor"), NumberStyles.Float, CultureInfo.InvariantCulture, out var tc) ? Math.Clamp(tc, 0, 1) : 0;
            var elements = values.GetValueOrDefault("elements") is { Length: > 0 } el
                ? el.Split(';').Select(x => x.Split('=', 2)).Where(x => x.Length == 2 && ColorUtil.Normalize(x[1]) != null)
                    .ToDictionary(x => x[0], x => ColorUtil.Normalize(x[1])!)
                : null;
            return new InterfaceTint { Color = color, Strength = Math.Clamp(strength, 0, 1), Palette = palette, Elements = elements, Vibrance = vibrance, TextColor = textColor,
                TextHue = ColorUtil.Normalize(values.GetValueOrDefault("textHue")) };
        }
        catch (IOException) { return null; }
    }

    /// <summary>
    /// Writes the interface settings (tint null = AE's colors, fonts null = AE's font) and makes sure the native
    /// library they point to exists.
    /// </summary>
    public static void WriteConfig(InterfaceTint? tint, UiFonts? fonts, PanelBackgrounds? backgrounds = null)
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        backgrounds ??= ReadBackgrounds(); // null = keep the images set now
        var text = BuildConfig(tint, fonts, backgrounds, EnsureLibrary(), l => ThemeArt.SendablePath(l.Path, l.Blur, l.Dim));
        // A temp file of its own (two writers at once, e.g. the main window and the layout editor, never share
        // one), then swapped in whole so the loader never reads half a file.
        var temp = $"{ConfigPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, ConfigPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The settings file's text. The file is line-based ("key=value") and the loader lets a later line win, so no
    /// value may carry a line break: a theme file could otherwise add its own lines, "dll=" among them, and get
    /// After Effects to load any library. Every value goes through <see cref="ConfigValue"/>, colors must parse,
    /// and "dll" is written last so nothing can follow it. <paramref name="processed"/> gives the image file AE
    /// gets for a layer (frosted blur / dim baked in, giant images scaled down), or null to leave the layer out
    /// (missing or not an image).
    /// </summary>
    internal static string BuildConfig(InterfaceTint? tint, UiFonts? fonts, PanelBackgrounds backgrounds, string dll, Func<ImageLayer, string?> processed)
    {
        static string N(double v, string format) => (double.IsFinite(v) ? v : 0).ToString(format, CultureInfo.InvariantCulture);
        static string Hex(string? s, string fallback = "") => ColorUtil.Normalize(s) ?? fallback;
        static string Palette(InterfacePalette? p) =>
            p == null || p.ToArray().Any(c => ColorUtil.Normalize(c) == null) ? "" : string.Join(",", p.ToArray().Select(c => ColorUtil.Normalize(c)!));

        // AE gets the processed image; the original and its settings are kept alongside ("layerSrcN=path|blur|dim")
        // so the editor shows what was picked.
        var layerLines = backgrounds.AllLayers().Where(l => l != null && !l.Hidden && ConfigValue(l.Path).Length > 0)
            .Select(l => (l, path: processed(l))).Where(x => x.path != null).Take(MaxLayers)
            .SelectMany((x, i) =>
            {
                var l = x.l;
                var sent = l.Clone();
                sent.Path = x.path!;
                var role = ConfigValue(l.Role).Replace("|", "");
                return new[]
                {
                    $"layer{i + 1}={ConfigValue(sent.ToSpec())}",
                    $"layerSrc{i + 1}={ConfigValue(l.Path).Replace("|", "")}|{N(l.Blur, "0.##")}|{N(l.Dim, "0.###")}{(role.Length > 0 ? "|" + role : "")}",
                };
            });
        tint = Sanitize(tint);
        var on = tint is { Strength: > 0 };
        var sent = on ? tint!.Effective() : null; // vibrance applied
        var elements = tint?.Elements?
            .Where(e => InterfaceElements.Find(e.Key) != null && ColorUtil.Normalize(e.Value) != null)
            .Select(e => $"{e.Key}={ColorUtil.Normalize(e.Value)}");
        var lines = new[] {
            "# Written by AE Theme Studio. Read by its loader script inside After Effects.",
            "enabled=" + (on ? "1" : "0"),
            "color=" + Hex(sent?.Color, "#808080"),
            "strength=" + N(Math.Clamp(tint?.Strength ?? 0, 0, 1), "0.###"),
            "palette=" + Palette(sent?.Palette),
            "vibrance=" + N(Math.Clamp(tint?.Vibrance ?? 0, 0, 1), "0.###"),
            "textColor=" + N(Math.Clamp(tint?.TextColor ?? 0, 0, 1), "0.###"),
            "textHue=" + Hex(tint?.TextHue),
            "baseColor=" + Hex(tint?.Color, "#808080"),
            "basePalette=" + Palette(tint?.Palette),
            "elements=" + (elements == null ? "" : string.Join(";", elements)),
            "overrides=" + (on ? ConfigValue(InterfaceElements.BuildOverrides(tint!), int.MaxValue) : ""),
            "font=" + ConfigValue(fonts?.Family),
            "fontScale=" + N(Math.Clamp(fonts?.Scale is { } s && double.IsFinite(s) ? s : 1.0, 0.8, 1.3), "0.###"),
            "animationFps=" + N(Math.Clamp(double.IsFinite(backgrounds.AnimationFps) ? backgrounds.AnimationFps : 12, 0, 30), "0"),
        }.Concat(layerLines).Append("dll=" + ConfigValue(dll)).Append("");
        return string.Join("\r\n", lines);
    }

    /// <summary>
    /// A theme's interface colors as a zip for After Effects on a Mac: the files of "mac/AE Theme for Mac" with
    /// theme-colors.txt written from the theme (the palette and override lines of <see cref="BuildConfig"/>).
    /// Null when the theme has no full set of interface colors to send.
    /// </summary>
    internal static byte[]? BuildMacZip(string? name, InterfaceTint? tint)
    {
        tint = Sanitize(tint);
        if (tint is not { Strength: > 0, Palette: not null }) return null;
        var colors = string.Join("\n",
            "# The interface colors of one AE Theme Studio theme, as the Windows app sends them to After Effects.",
            "name=" + ConfigValue(name, 80),
            "strength=" + tint.Strength.ToString("0.###", CultureInfo.InvariantCulture),
            "palette=" + string.Join(",", tint.Effective().Palette!.ToArray().Select(c => ColorUtil.Normalize(c))),
            "overrides=" + InterfaceElements.BuildOverrides(tint),
            "");
        var assembly = Assembly.GetExecutingAssembly();
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string file, byte[] bytes)
            {
                var entry = zip.CreateEntry("AE Theme for Mac/" + file);
                // Unix permissions: the two double-click files must arrive runnable (0755), the rest 0644.
                entry.ExternalAttributes = unchecked((int)((file.EndsWith(".command", StringComparison.Ordinal) ? 0x81EDu : 0x81A4u) << 16));
                using var s = entry.Open();
                s.Write(bytes);
            }
            foreach (var resource in assembly.GetManifestResourceNames().Where(r => r.StartsWith("Mac/", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                using var source = assembly.GetManifestResourceStream(resource)!;
                using var copy = new MemoryStream();
                source.CopyTo(copy);
                Add(resource["Mac/".Length..], copy.ToArray());
            }
            Add("theme-colors.txt", new UTF8Encoding(false).GetBytes(colors));
        }
        // ZipArchive on Windows marks its entries "made on Windows", and a Mac then ignores the permissions above.
        // Each entry of the zip's directory is marked "made on Unix" (3) instead.
        var data = stream.ToArray();
        var end = data.Length - 22; // the end record: no zip comment is written
        for (int at = BitConverter.ToInt32(data, end + 16), left = BitConverter.ToUInt16(data, end + 10); left > 0; left--)
        {
            data[at + 5] = 3;
            at += 46 + BitConverter.ToUInt16(data, at + 28) + BitConverter.ToUInt16(data, at + 30) + BitConverter.ToUInt16(data, at + 32);
        }
        return data;
    }

    /// <summary>A value as one config line can hold it: no line breaks or other control characters, trimmed, capped.</summary>
    internal static string ConfigValue(string? value, int max = 4096)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, max));
        foreach (var c in value)
        {
            if (sb.Length >= max) break;
            if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// A copy of a tint that's safe to send: null if its color doesn't parse; numbers finite and in range; a palette
    /// with any bad color dropped; elements that aren't known ids or colors dropped; a bad text hue cleared.
    /// </summary>
    internal static InterfaceTint? Sanitize(InterfaceTint? tint)
    {
        if (tint == null || ColorUtil.Normalize(tint.Color) is not { } color) return null;
        static double Unit(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0;
        var t = tint.Clone();
        t.Color = color;
        t.Strength = Unit(t.Strength);
        t.Vibrance = Unit(t.Vibrance);
        t.TextColor = Unit(t.TextColor);
        t.TextHue = ColorUtil.Normalize(t.TextHue);
        if (t.Palette != null && t.Palette.ToArray().Any(c => ColorUtil.Normalize(c) == null)) t.Palette = null;
        else if (t.Palette != null) t.Palette = InterfacePalette.FromArray(t.Palette.ToArray().Select(c => ColorUtil.Normalize(c)!).ToList());
        if (t.Elements != null)
            t.Elements = t.Elements.Where(e => InterfaceElements.Find(e.Key) != null && ColorUtil.Normalize(e.Value) != null)
                .ToDictionary(e => e.Key, e => ColorUtil.Normalize(e.Value)!);
        return t;
    }

    /// <summary>
    /// Extracts the embedded native library to %APPDATA%\AeThemeStudio\native. The file name carries a content
    /// hash, so a newer build never has to overwrite a copy a running AE still has loaded.
    /// </summary>
    public static string EnsureLibrary()
    {
        var bytes = LibraryBytes();
        var hash = Convert.ToHexString(SHA256.HashData(bytes))[..10].ToLowerInvariant();
        var dir = Path.Combine(AppPaths.DataDir, "native");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"AeInterfaceTint-{hash}.dll");
        if (!File.Exists(path) || new FileInfo(path).Length != bytes.Length)
        {
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        return path;
    }

    static byte[] LibraryBytes()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The interface color library is missing from this build.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    // ------------------------------------------------------------------ Loader script

    /// <summary>ES3 loader: reads the settings, loads the library, applies or turns off the tint, writes a status file.</summary>
    public static string LoaderScript() => """
        // AE Theme Studio: interface color loader. Safe to delete; AE then shows its own colors after a restart.
        (function () {
            var base = Folder.userData.fsName + "\\AeThemeStudio\\";
            function readText(path) {
                var f = new File(path);
                if (!f.exists) return null;
                f.encoding = "UTF-8";
                if (!f.open("r")) return null;
                var t = f.read();
                f.close();
                return t;
            }
            function writeText(path, text) {
                var f = new File(path);
                f.encoding = "UTF-8";
                if (f.open("w")) { f.write(text); f.close(); }
            }
            function quote(s) { return "\"" + String(s).replace(/\\/g, "\\\\").replace(/"/g, "\\\"").replace(/[\r\n\t]/g, " ") + "\""; }

            // First thing: tell the app the request arrived, so it waits for the answer instead of asking again
            // (After Effects warns about a second script sent while one is still running).
            try { writeText(base + "interface-tint-started.txt", String(new Date().getTime())); } catch (es) { }

            var status;
            try {
                // Each After Effects version has its own settings; one with none yet reads the file they all shared before.
                var text = readText(base + "interface-tint-" + parseInt(app.version, 10) + ".txt");
                if (text === null) text = readText(base + "interface-tint.txt");
                if (text === null) throw new Error("no settings file");
                var cfg = {}, lines = text.split(/\r?\n/);
                for (var i = 0; i < lines.length; i++) {
                    var eq = lines[i].indexOf("=");
                    if (eq > 0 && lines[i].charAt(0) !== "#") cfg[lines[i].substring(0, eq)] = lines[i].substring(eq + 1);
                }
                var dll = new File(cfg.dll);
                if (!dll.exists) throw new Error("library not found: " + cfg.dll);
                // Only the app's own library, from its own folder: the settings file must never be able to point
                // After Effects at another DLL. ("native" itself is a reserved word in ExtendScript.)
                var libDir = new Folder(base + "native");
                if (!dll.parent || dll.parent.fsName.toLowerCase() !== libDir.fsName.toLowerCase() ||
                    !/^AeInterfaceTint-[0-9a-f]{10}\.dll$/i.test(dll.name)) throw new Error("refused library outside the app folder: " + cfg.dll);
                var lib = new ExternalObject("lib:" + dll.fsName);
                var hex = String(cfg.color || "#808080").replace("#", "");
                var strength = parseFloat(cfg.strength) || 0;
                if (cfg.enabled === "1" && strength > 0 && cfg.palette) {
                    status = lib.palette(strength, cfg.palette);
                } else if (cfg.enabled === "1" && strength > 0) {
                    status = lib.apply(parseInt(hex.substr(0, 2), 16) / 255, parseInt(hex.substr(2, 2), 16) / 255,
                                       parseInt(hex.substr(4, 2), 16) / 255, strength);
                } else {
                    status = lib.off();
                }
                if (cfg.enabled === "1" && strength > 0) status = lib.overrides(cfg.overrides || "");
                var fontScale = parseFloat(cfg.fontScale) || 1;
                // Always, so a theme without a font puts AE's own back (a previous theme's font would stick).
                try { status = lib.fonts(cfg.font || "", fontScale); } catch (ef) { /* older library without fonts */ }
                var layers = [];
                for (var key in cfg) {
                    if (/^layer\d+$/.test(key)) layers.push([parseInt(key.substring(5), 10), cfg[key]]);
                }
                layers.sort(function (a, b) { return a[0] - b[0]; });
                var spec = [];
                for (var li = 0; li < layers.length; li++) spec.push(layers[li][1]);
                try { // no layers clears the images
                    if (cfg.panelKeys) lib.panelKeys(cfg.panelKeys);
                    status = lib.layers(spec.join("\n"));
                } catch (eb) { /* older library without image layers */ }
                // How fast loops (GIFs, videos) play; 12 a second when the settings don't say.
                try { status = lib.animate(cfg.animationFps === undefined ? 12 : (parseFloat(cfg.animationFps) || 0)); } catch (ea) { /* older library */ }
            } catch (e) {
                status = "{\"error\":" + quote(e.message || e) + "}";
            }
            writeText(base + "interface-tint-status.json", status);
        })();
        """;

    // ------------------------------------------------------------------ Live apply

    public sealed record Status(bool Ok, string Message, int ActiveHooks = 0);

    public const string NoAnswerMessage =
        "After Effects didn't answer. It may be busy (rendering, or opening a project): try again in a moment. The theme still loads the next time After Effects starts.";

    public const string DialogOpenMessage =
        "After Effects has a dialog open, so it can't take the theme right now. Close the dialog in After Effects, then try again.";

    // One script at a time: After Effects shows a warning (and drops the script) when a second one arrives while
    // the first is still running, so every "AfterFX.exe -r" this app sends waits its turn here.
    static readonly System.Threading.SemaphoreSlim ScriptGate = new(1, 1);

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool LockSetForegroundWindow(uint code);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    /// <summary>
    /// While this app is in front, stops other programs from taking the foreground until disposed. "AfterFX.exe -r"
    /// brings After Effects to the front when it runs a script, which pulled AE over the app on every Try and Apply
    /// and sent the next click into AE. The person can still switch windows themselves at any time.
    /// </summary>
    sealed class ForegroundHold : IDisposable
    {
        readonly bool _locked;
        public ForegroundHold()
        {
            var front = GetForegroundWindow();
            if (front != IntPtr.Zero && GetWindowThreadProcessId(front, out var pid) != 0 && pid == (uint)Environment.ProcessId)
                _locked = LockSetForegroundWindow(1 /* LSFW_LOCK */);
        }
        public void Dispose()
        {
            if (_locked) LockSetForegroundWindow(2 /* LSFW_UNLOCK */);
        }
    }

    /// <summary>
    /// True: never send anything to After Effects (the automated tests set it, so a test run can't reach into an
    /// After Effects that happens to be open, mid-startup or mid-render). Setting the AETHEMESTUDIO_OFFLINE
    /// environment variable starts the app that way, for trying it beside an After Effects that is in use.
    /// </summary>
    public static bool Offline { get; set; } = Environment.GetEnvironmentVariable("AETHEMESTUDIO_OFFLINE") is { Length: > 0 };

    /// <summary>
    /// What AfterFX.exe is told. Not "-r &lt;file&gt;": After Effects drops that without a word when the path is in
    /// quotes, which a path with a space (a Windows user name like "First Last") needs. Spelled with % codes the
    /// path has nothing to quote, and "-s" in quotes does arrive (measured on After Effects 26.5).
    /// </summary>
    internal static string ScriptArguments(string script) =>
        $"-s \"$.evalFile(decodeURIComponent('{Uri.EscapeDataString(script.Replace('\\', '/'))}'))\"";

    static async Task<bool> SendScript(string exe, string script)
    {
        if (Offline) return false;
        using var process = Process.Start(new ProcessStartInfo(exe, ScriptArguments(script)) { UseShellExecute = false, CreateNoWindow = true });
        if (process == null) return false;
        // The launcher hands the script to the running After Effects and exits. One that hangs (a busy AE) is left
        // alone after a while, not waited for: otherwise every later Apply and Live push would wait behind it.
        using var patience = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(patience.Token); }
        catch (OperationCanceledException) { }
        return true;
    }

    /// <summary>
    /// Sends the loader to the running AE (AfterFX.exe -r) and waits for its status file. The loader says when it
    /// starts, so a slow one (big images to load) is waited for; it's only sent again if AE never picked it up.
    /// </summary>
    public static async Task<Status> ApplyLiveAsync(string supportFilesDir, TimeSpan? timeout = null)
    {
        var exe = Path.Combine(supportFilesDir, "AfterFX.exe");
        if (!File.Exists(exe)) return new Status(false, "AfterFX.exe wasn't found next to this AE install.");
        // A script sent while AE shows a dialog is dropped, with an error box of AE's own on top.
        if (AeInstallation.HasOpenDialog()) return new Status(false, DialogOpenMessage);
        Directory.CreateDirectory(AppPaths.DataDir);

        await ScriptGate.WaitAsync();
        using var hold = new ForegroundHold();
        try
        {
            // AE won't run a script saved with a UTF-8 byte order mark.
            await File.WriteAllTextAsync(LiveScriptPath, LoaderScript(), new UTF8Encoding(false));
            var started = DateTime.UtcNow;
            foreach (var stale in new[] { StatusPath, StartedPath })
            {
                try { File.Delete(stale); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!await SendScript(exe, LiveScriptPath)) return new Status(false, "Couldn't start AfterFX.exe.");

            var wait = timeout ?? TimeSpan.FromSeconds(20);
            var deadline = started + wait;
            bool resent = false, running = false;
            while (DateTime.UtcNow < deadline)
            {
                if (ReadStatus() is { } status && File.GetLastWriteTimeUtc(StatusPath) >= started.AddSeconds(-1)) return status;
                if (!running && File.Exists(StartedPath))
                {
                    // AE is running the loader (decoding a theme's images can take a while): give it time, don't ask again.
                    running = true;
                    var extended = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(40, wait.TotalSeconds));
                    if (extended > deadline) deadline = extended;
                }
                // A busy AE can miss the request altogether: if it never started after a few seconds, ask once more.
                if (!resent && !running && DateTime.UtcNow > started + TimeSpan.FromSeconds(6))
                {
                    if (AeInstallation.HasOpenDialog()) return new Status(false, DialogOpenMessage);
                    resent = true;
                    await SendScript(exe, LiveScriptPath);
                }
                await Task.Delay(250);
            }
            if (AeInstallation.HasOpenDialog()) return new Status(false, DialogOpenMessage);
            return new Status(false, NoAnswerMessage);
        }
        finally { ScriptGate.Release(); }
    }

    /// <summary>
    /// Names of the panels open in the running AE (their active tab names, as the interface library saw them
    /// being drawn). Empty if AE isn't running or the library isn't loaded.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ReadPanelNamesAsync(string supportFilesDir)
    {
        if (await ReadPanelLayoutAsync(supportFilesDir) is not { } json) return Array.Empty<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray()
                .Select(e => e.GetProperty("title").GetString() ?? "")
                .Where(t => t.Length > 0 && !t.StartsWith("DroverLord", StringComparison.Ordinal))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// The panels of the running AE as the interface library saw them being drawn (its panels() export): JSON
    /// [{"title","class","x","y","w","h"}, ...] with positions relative to AE's main window. Null if AE isn't
    /// running, the library isn't loaded, or AE didn't answer.
    /// </summary>
    public static async Task<string?> ReadPanelLayoutAsync(string supportFilesDir)
    {
        var exe = Path.Combine(supportFilesDir, "AfterFX.exe");
        var dll = ReadValues().GetValueOrDefault("dll");
        if (!File.Exists(exe) || string.IsNullOrEmpty(dll) || !File.Exists(dll) || AeInstallation.HasOpenDialog()) return null;
        var output = Path.Combine(AppPaths.DataDir, "interface-panels.json");
        var script = Path.Combine(AppPaths.DataDir, "interface-panels.jsx");
        static string Js(string s) => s.Replace("\\", "/").Replace("'", "\\'");
        await File.WriteAllTextAsync(script,
            $"(function () {{ var lib = new ExternalObject('lib:{Js(dll)}'); var r = lib.panels(); var f = new File('{Js(output)}'); " +
            "f.encoding = 'UTF-8'; if (f.open('w')) { f.write(String(r)); f.close(); } })();", new UTF8Encoding(false));
        await ScriptGate.WaitAsync();
        using var hold = new ForegroundHold();
        try
        {
            try { File.Delete(output); } catch (IOException) { }
            await SendScript(exe, script);
            for (var i = 0; i < 40 && !File.Exists(output); i++) await Task.Delay(100);
            try { return File.Exists(output) ? await File.ReadAllTextAsync(output) : null; }
            catch (IOException) { return null; }
        }
        finally { ScriptGate.Release(); }
    }

    /// <summary>Parses the status the loader last wrote, or null if there is none.</summary>
    public static Status? ReadStatus()
    {
        try
        {
            if (!File.Exists(StatusPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(StatusPath));
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var error)) return new Status(false, error.GetString() ?? "unknown error");
            var active = root.GetProperty("active").GetInt32();
            var hooks = root.GetProperty("hooks").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString());
            var strength = root.GetProperty("strength").GetDouble();
            var images = hooks.GetValueOrDefault("Backgrounds");
            if (images is not null and not "ok" and not "none")
                return new Status(false, "background image: " + images + ".", active);
            if (strength == 0) return new Status(true, "After Effects is showing its own colors.", active);
            // The app only gets this far when AE's files on disk checked out (CheckCompatibility), so code it can't
            // recognize in the running AE was patched there already: by the copy of this library from before an
            // app update, which stays loaded until AE restarts.
            if ((hooks.GetValueOrDefault("NewBrush") ?? "").Contains("unrecognized code", StringComparison.Ordinal))
                return new Status(false, "After Effects still has the previous version of this app's library loaded (the app was updated while AE was open). " +
                    "Restart After Effects once: the theme loads by itself when it starts.", active);
            if (hooks.GetValueOrDefault("NewBrush") != "ok" || hooks.GetValueOrDefault("NewPen") != "ok")
                return new Status(false,"couldn't hook AE's drawing (" + string.Join(", ", hooks.Where(h => h.Value != "ok").Select(h => $"{h.Key}: {h.Value}")) + ").", active);
            return new Status(true, hooks.GetValueOrDefault("PaintRect") == "ok"
                ? "Interface colors are active in After Effects."
                : "Interface colors are active, except panel backgrounds (this AE version paints those another way).", active);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ Startup loader

    public static string StartupScriptPath(string supportFilesDir) => Path.Combine(supportFilesDir, "Scripts", "Startup", StartupScriptName);

    public static bool IsStartupInstalled(string supportFilesDir)
    {
        var path = StartupScriptPath(supportFilesDir);
        return File.Exists(path) && File.ReadAllText(path) == LoaderScript();
    }

    /// <summary>Writes (or with <paramref name="install"/> false, deletes) the startup loader. Throws if the folder isn't writable.</summary>
    public static void SetStartup(string supportFilesDir, bool install)
    {
        var path = StartupScriptPath(supportFilesDir);
        if (install)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, LoaderScript(), new UTF8Encoding(false));
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    public const string ElevatedArgument = "--startup-loader";

    /// <summary>
    /// Installs or removes the startup loader, relaunching this app elevated when AE's folder needs admin rights.
    /// Returns null on success, otherwise a message.
    /// </summary>
    public static async Task<string?> SetStartupAsync(string supportFilesDir, bool install)
    {
        if (CanWriteStartup(supportFilesDir))
        {
            try
            {
                SetStartup(supportFilesDir, install);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return ex.Message;
            }
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                ArgumentList = { ElevatedArgument, install ? "install" : "remove", supportFilesDir },
                UseShellExecute = true,
                Verb = "runas",
            })!;
            await process.WaitForExitAsync();
            return process.ExitCode == 0 ? null : "The admin helper couldn't write to After Effects' Scripts folder.";
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "Admin permission was declined.";
        }
    }

    /// <summary>Elevated side of <see cref="SetStartupAsync"/>. Only touches the loader file inside a real AE install.</summary>
    public static int ExecuteElevated(string[] args)
    {
        if (args.Length != 3 || args[0] != ElevatedArgument || args[1] is not ("install" or "remove")) return 2;
        var dir = args[2];
        if (!File.Exists(Path.Combine(dir, "AfterFX.exe")) || !File.Exists(Path.Combine(dir, "dvaui.dll"))) return 3;
        try
        {
            SetStartup(dir, args[1] == "install");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 1;
        }
    }

    public static bool CanWriteStartup(string supportFilesDir)
    {
        var dir = Path.GetDirectoryName(StartupScriptPath(supportFilesDir))!;
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".aets-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ Compatibility

    /// <summary>The functions the library hooks (keep in sync with native/AeInterfaceTint/AeInterfaceTint.cpp).</summary>
    static readonly (string name, string export, bool required)[] Hooks =
    {
        ("NewBrush", "?NewBrush@OSSupplier@d2d@drawbot@dvaui@@UEBAPEAUBrushInterface@34@AEBVColorRGBA@34@@Z", true),
        ("NewPen", "?NewPen@OSSupplier@d2d@drawbot@dvaui@@UEBAPEAUPenInterface@34@AEBVColorRGBA@34@M@Z", true),
        ("PaintRect", "?PaintRect@OSSurfaceInterface@d2d@drawbot@dvaui@@UEAAXAEBVColorRGBA@34@AEBV?$RectT@M@geom@dvacore@@@Z", false),
        ("GdiText", "?DrawGdiString@OSSurfaceInterface@d2d@drawbot@dvaui@@QEAAXAEBVColorRGBA@34@AEBUFontInterface@34@PEB_WAEBV?$RectT@M@geom@dvacore@@@Z", false),
    };

    public enum Support { Full, Partial, None }

    public sealed record Compatibility(Support Support, string Detail);

    /// <summary>
    /// Reads this AE version's dvaui.dll from disk and runs the same prologue check the library does before
    /// hooking, so the app can say up front whether the interface color will work.
    /// </summary>
    public static Compatibility CheckCompatibility(string supportFilesDir)
    {
        var dvaui = Path.Combine(supportFilesDir, "dvaui.dll");
        if (!File.Exists(dvaui)) return new Compatibility(Support.None, "dvaui.dll wasn't found in this install.");
        try
        {
            var bytes = File.ReadAllBytes(dvaui);
            var exports = PeExports.Read(bytes);
            var missing = new List<string>();
            foreach (var (name, export, required) in Hooks)
            {
                var problem = !exports.TryGetValue(export, out var rva) ? "not in this version"
                    : !PrologueDecoder.CanRelocate(bytes, PeExports.RvaToOffset(bytes, rva)) ? "built differently in this version"
                    : null;
                if (problem == null) continue;
                if (required) return new Compatibility(Support.None, $"{name} is {problem}, so this AE version isn't supported.");
                missing.Add(name);
            }
            return !missing.Contains("PaintRect")
                ? new Compatibility(Support.Full, "Supported: panels, tabs, headers, controls and text can all be recolored.")
                : new Compatibility(Support.Partial, "Partly supported: tabs, headers, controls and text are recolored, but this version paints panel backgrounds another way, so those stay grey.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return new Compatibility(Support.None, ex.Message);
        }
    }
}

/// <summary>
/// The prologue instructions the native hook knows how to move (mirror of DecodeInsn in AeInterfaceTint.cpp).
/// </summary>
static class PrologueDecoder
{
    /// <summary>True when whole known instructions cover the 14 bytes the hook's jump needs.</summary>
    public static bool CanRelocate(byte[] code, int offset)
    {
        if (offset < 0) return false;
        var moved = 0;
        while (moved < 14)
        {
            if (offset + moved + 16 > code.Length) return false;
            var length = Length(code.AsSpan(offset + moved));
            if (length <= 0) return false;
            moved += length;
        }
        return true;
    }

    static int ModRmLength(ReadOnlySpan<byte> m)
    {
        int mod = m[0] >> 6, rm = m[0] & 7;
        if (mod == 3) return 1;
        var length = 1;
        if (rm == 4)
        {
            length++;
            if (mod == 0 && (m[1] & 7) == 5) return -1;
        }
        if (mod == 0 && rm == 5) return -1;
        if (mod == 1) length += 1;
        else if (mod == 2) length += 4;
        return length;
    }

    /// <summary>Instruction length, or -1 if it isn't one the hook can move.</summary>
    static int Length(ReadOnlySpan<byte> p)
    {
        if (p[0] == 0xC5)
        {
            if (p[2] is not (0x10 or 0x11 or 0x28 or 0x29)) return -1;
            var m = ModRmLength(p[3..]);
            return m < 0 ? -1 : 3 + m;
        }
        var i = 0;
        var rexW = false;
        if ((p[0] & 0xF0) == 0x40)
        {
            rexW = (p[0] & 8) != 0;
            i = 1;
        }
        var op = p[i];
        if (op is >= 0x50 and <= 0x57) return i + 1;
        if (op is >= 0xB8 and <= 0xBF) return i + (rexW ? 9 : 5);
        if (op == 0x83 && (p[i + 1] & 0xF8) == 0xE8 && (p[i + 1] & 7) == 4) return i + 3;
        if (op == 0x81 && (p[i + 1] & 0xF8) == 0xE8 && (p[i + 1] & 7) == 4) return i + 6;
        if (op is 0x89 or 0x8B)
        {
            var modrm = p[i + 1];
            if ((modrm & 0xC7) == 0x05)
                return op == 0x8B && p[0] == 0x48 && i == 1 && ((modrm >> 3) & 7) == 0 ? 7 : -1; // mov rax,[rip+x] only
            var m = ModRmLength(p[(i + 1)..]);
            return m < 0 ? -1 : i + 1 + m;
        }
        return -1;
    }
}

/// <summary>
/// AE interface colors. With no <see cref="Palette"/> it's a tint: dark greys move toward <see cref="Color"/>.
/// With a palette, every grey is remapped onto the palette and AE's blue accent becomes the palette's accent.
/// <see cref="Strength"/> (0..1) blends from AE's own colors to the result.
/// </summary>
public sealed class InterfaceTint
{
    public string Color { get; set; } = "#8A5CF6";
    public double Strength { get; set; } = 0.6;
    public InterfacePalette? Palette { get; set; }

    /// <summary>Per-element colors (<see cref="InterfaceElements"/> ids → "#RRGGBB"). Elements not listed follow the palette.</summary>
    public Dictionary<string, string>? Elements { get; set; }

    /// <summary>0 = the colors as picked; 1 = much more saturated, with dark backgrounds lifted into real color.</summary>
    public double Vibrance { get; set; }

    /// <summary>0 = text, tab labels and icons stay white/grey; 1 = they take on the theme's accent hue (brightness kept).</summary>
    public double TextColor { get; set; }

    /// <summary>
    /// The color whose hue text takes ("#RRGGBB"). Null = the playhead color (a contrasting theme color), else the accent.
    /// Text in the same hue as the panels would read as plain white, so a contrasting hue works best.
    /// </summary>
    public string? TextHue { get; set; }

    public InterfaceTint Clone() => new()
    {
        Color = Color,
        Strength = Strength,
        Palette = Palette?.Clone(),
        Elements = Elements == null ? null : new Dictionary<string, string>(Elements),
        Vibrance = Vibrance,
        TextColor = TextColor,
        TextHue = TextHue,
    };

    /// <summary>The hue source actually used for text.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string TextHueSource =>
        ColorUtil.Normalize(TextHue) ?? ColorUtil.Normalize(Elements?.GetValueOrDefault("playhead")) ?? Palette?.Accent ?? Color;

    /// <summary>The text-like elements <see cref="TextColor"/> colors, with how much of the color each one takes.</summary>
    static readonly (string id, double weight)[] TextElements = { ("text", 0.55), ("tab-text", 0.7), ("switch-icons", 0.75) };
    // "text" is capped lowest: AE also fills the selected layer-name box and some buttons with it, under dark text.

    /// <summary>The colors actually sent to AE: a copy with <see cref="Vibrance"/> and <see cref="TextColor"/> applied (and set back to 0).</summary>
    public InterfaceTint Effective()
    {
        if (Vibrance <= 0 && TextColor <= 0) return this;
        var e = Clone();
        e.Vibrance = 0;
        e.TextColor = 0;

        var a = Math.Clamp(Vibrance, 0, 1);
        if (a > 0)
        {
            e.Color = Vivid(Color, a);
            if (e.Palette is { } p)
            {
                p.Background = Vivid(p.Background, a);
                p.Panel = Vivid(p.Panel, a);
                p.Surface = Vivid(p.Surface, a);
                p.TextDim = Vivid(p.TextDim, a);
                p.Text = Vivid(p.Text, a);
                p.Accent = Vivid(p.Accent, a);
            }
            if (e.Elements != null)
                foreach (var key in e.Elements.Keys.ToList())
                    if (ColorUtil.Normalize(e.Elements[key]) is { } hex) e.Elements[key] = Vivid(hex, a);
        }

        var t = Math.Clamp(TextColor, 0, 1);
        if (t > 0)
        {
            var source = ColorUtil.ParseHex(TextHueSource);
            ColorUtil.RgbToHsv(source.r, source.g, source.b, out var hue, out var sourceSat, out _);
            if (sourceSat >= 0.08)
            {
                // Only the text elements themselves: the palette's text color also drives light fills (selected
                // rows, buttons), and coloring those too would put colored text on the same color.
                var elements = e.Elements ?? new Dictionary<string, string>();
                foreach (var (id, weight) in TextElements)
                {
                    var element = InterfaceElements.Find(id)!;
                    var current = elements.TryGetValue(id, out var hex) ? hex
                        : e.Palette != null ? element.Default(e.Palette)
                        : "#" + element.AeColors[0][..6];
                    elements[id] = Colorize(current, hue, t * weight);
                }
                e.Elements = elements;
            }
        }
        return e;
    }

    /// <summary>Gives a light color the hue at (at least) the given saturation, keeping its brightness.</summary>
    public static string Colorize(string hex, double hue, double saturation)
    {
        var (r, g, b) = ColorUtil.ParseHex(hex);
        ColorUtil.RgbToHsv(r, g, b, out _, out var s, out var v);
        var (nr, ng, nb) = ColorUtil.HsvToRgb(hue, Math.Clamp(Math.Max(s, saturation), 0, 1), v);
        return ColorUtil.ToHex(nr, ng, nb);
    }

    /// <summary>
    /// Vibrance for one color: greys stay neutral; saturation moves toward full; dark colors (backgrounds) are
    /// brightened in proportion, so their order (frame &lt; panel &lt; rows) is kept; light colors (text) only gain a little saturation.
    /// </summary>
    public static string Vivid(string hex, double amount)
    {
        var (r, g, b) = ColorUtil.ParseHex(hex);
        ColorUtil.RgbToHsv(r, g, b, out var h, out var s, out var v);
        // Greys and near-white text stay as they are (readability).
        if (s < 0.05 || amount <= 0 || (v >= 0.85 && s < 0.15)) return ColorUtil.ToHex(r, g, b);
        if (v < 0.6)
        {
            s += (1 - s) * amount * 0.65;
            v = Math.Min(v * (1 + amount * 1.2), Math.Max(v, 0.72));
        }
        else
        {
            s += (1 - s) * amount * 0.3;
        }
        var (nr, ng, nb) = ColorUtil.HsvToRgb(h, Math.Clamp(s, 0, 1), Math.Clamp(v, 0, 1));
        return ColorUtil.ToHex(nr, ng, nb);
    }

    /// <summary>Same math as the native library (override table, then MapColor in AeInterfaceTint.cpp), for previews.</summary>
    public (byte r, byte g, byte b) Apply(byte r, byte g, byte b)
    {
        if (Vibrance > 0 || TextColor > 0) return Effective().Apply(r, g, b);
        if (Strength <= 0) return (r, g, b);
        if (InterfaceElements.Override(this, r, g, b) is { } exact) return exact;
        var c = (r / 255.0, g / 255.0, b / 255.0);
        var grey = Math.Abs(c.Item1 - c.Item2) + Math.Abs(c.Item2 - c.Item3) <= 0.06;
        var lum = Lum(c);
        (double r, double g, double b) target;
        if (Palette == null)
        {
            if (!grey || lum > 0.5) return (r, g, b);
            var tint = Rgb(Color);
            target = Scale(tint, lum / Math.Max(Lum(tint), 0.01));
        }
        else if (grey)
        {
            var anchors = Palette.Anchors();
            var i = 1;
            while (i < anchors.Length - 1 && lum > anchors[i].lum) i++;
            var t = Math.Clamp((lum - anchors[i - 1].lum) / (anchors[i].lum - anchors[i - 1].lum), 0, 1);
            target = Mix(anchors[i - 1].color, anchors[i].color, t);
        }
        else if (IsAccentBlue(c, out var v))
        {
            target = Scale(Rgb(Palette.Accent), v / 0.9);
        }
        else
        {
            return (r, g, b);
        }
        byte Blend(double from, double to) => (byte)Math.Round(255 * Math.Clamp(from + (to - from) * Strength, 0, 1));
        return (Blend(c.Item1, target.r), Blend(c.Item2, target.g), Blend(c.Item3, target.b));
    }

    static bool IsAccentBlue((double r, double g, double b) c, out double v)
    {
        double max = Math.Max(c.r, Math.Max(c.g, c.b)), min = Math.Min(c.r, Math.Min(c.g, c.b)), d = max - min;
        v = max;
        var s = max > 0 ? d / max : 0;
        if (d <= 0) return false;
        double h = max == c.r ? 60 * (((c.g - c.b) / d % 6 + 6) % 6) : max == c.g ? 60 * ((c.b - c.r) / d + 2) : 60 * ((c.r - c.g) / d + 4);
        return h is >= 200 and <= 225 && s > 0.55 && v > 0.45;
    }

    internal static (double r, double g, double b) Rgb(string hex)
    {
        var (r, g, b) = ColorUtil.ParseHex(hex);
        return (r / 255.0, g / 255.0, b / 255.0);
    }

    internal static (double r, double g, double b) Mix((double r, double g, double b) a, (double r, double g, double b) b, double t) =>
        (a.r + (b.r - a.r) * t, a.g + (b.g - a.g) * t, a.b + (b.b - a.b) * t);

    internal static (double r, double g, double b) Scale((double r, double g, double b) a, double k) =>
        (Math.Min(a.r * k, 1), Math.Min(a.g * k, 1), Math.Min(a.b * k, 1));

    static double Lum((double r, double g, double b) c) => 0.2126 * c.r + 0.7152 * c.g + 0.0722 * c.b;
}

/// <summary>A full interface color theme. Values are "#RRGGBB".</summary>
public sealed class InterfacePalette
{
    public string Background { get; set; } = "#16161E";
    public string Panel { get; set; } = "#1E1E28";
    public string Surface { get; set; } = "#2A2A36";
    public string TextDim { get; set; } = "#80809A";
    public string Text { get; set; } = "#E4E4EF";
    public string Accent { get; set; } = "#8A5CF6";

    public InterfacePalette Clone() => (InterfacePalette)MemberwiseClone();

    /// <summary>The six colors in the order the native library takes them.</summary>
    public string[] ToArray() => new[] { Background, Panel, Surface, TextDim, Text, Accent };

    public static InterfacePalette? FromArray(IReadOnlyList<string> colors)
    {
        if (colors.Count != 6 || colors.Any(c => ColorUtil.Normalize(c) == null)) return null;
        var c = colors.Select(x => ColorUtil.Normalize(x)!).ToArray();
        return new InterfacePalette { Background = c[0], Panel = c[1], Surface = c[2], TextDim = c[3], Text = c[4], Accent = c[5] };
    }

    /// <summary>Luminance anchors matching BuildPalette in AeInterfaceTint.cpp (measured AE 2026 Darkest greys).</summary>
    internal (double lum, (double r, double g, double b) color)[] Anchors()
    {
        var bg = InterfaceTint.Rgb(Background);
        var surface = InterfaceTint.Rgb(Surface);
        var dim = InterfaceTint.Rgb(TextDim);
        var text = InterfaceTint.Rgb(Text);
        return new[]
        {
            (0.0, InterfaceTint.Scale(bg, 0.7)),
            (0.114, bg),
            (0.196, InterfaceTint.Rgb(Panel)),
            (0.255, surface),
            (0.33, InterfaceTint.Mix(surface, dim, 0.35)),
            (0.565, dim),
            (0.92, text),
            (1.0, InterfaceTint.Mix(text, (1.0, 1.0, 1.0), 0.6)),
        };
    }
}

/// <summary>Minimal PE export table reader (names → RVAs).</summary>
static class PeExports
{
    public static Dictionary<string, int> Read(byte[] b)
    {
        var pe = BitConverter.ToInt32(b, 0x3C);
        if (BitConverter.ToUInt32(b, pe) != 0x00004550) throw new InvalidDataException("Not a PE file.");
        var optional = pe + 24;
        if (BitConverter.ToUInt16(b, optional) != 0x20B) throw new InvalidDataException("Not a 64-bit DLL.");
        var exportRva = BitConverter.ToInt32(b, optional + 112);
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (exportRva == 0) return result;
        var dir = RvaToOffset(b, exportRva);
        var names = BitConverter.ToInt32(b, dir + 24);
        var functions = RvaToOffset(b, BitConverter.ToInt32(b, dir + 28));
        var nameTable = RvaToOffset(b, BitConverter.ToInt32(b, dir + 32));
        var ordinals = RvaToOffset(b, BitConverter.ToInt32(b, dir + 36));
        for (var i = 0; i < names; i++)
        {
            var nameOffset = RvaToOffset(b, BitConverter.ToInt32(b, nameTable + i * 4));
            var end = Array.IndexOf(b, (byte)0, nameOffset);
            var name = Encoding.ASCII.GetString(b, nameOffset, end - nameOffset);
            var ordinal = BitConverter.ToUInt16(b, ordinals + i * 2);
            result[name] = BitConverter.ToInt32(b, functions + ordinal * 4);
        }
        return result;
    }

    public static int RvaToOffset(byte[] b, int rva)
    {
        var pe = BitConverter.ToInt32(b, 0x3C);
        int count = BitConverter.ToUInt16(b, pe + 6), optionalSize = BitConverter.ToUInt16(b, pe + 20);
        var section = pe + 24 + optionalSize;
        for (var i = 0; i < count; i++, section += 40)
        {
            int virtualAddress = BitConverter.ToInt32(b, section + 12);
            int size = Math.Max(BitConverter.ToInt32(b, section + 8), BitConverter.ToInt32(b, section + 16));
            if (rva >= virtualAddress && rva < virtualAddress + size) return rva - virtualAddress + BitConverter.ToInt32(b, section + 20);
        }
        return -1;
    }
}
