using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AeThemeStudio.Core;

/// <summary>
/// Plug-in panels (CEP extensions such as Flow or Motion) are web pages inside After Effects that paint their own
/// greys, so the interface colors never reach them. A panel that ships a .debug file listens on a local port while
/// Adobe's PlayerDebugMode is on. Through that port its page is handed a script that swaps every grey in its style
/// sheets, inline styles and SVG attributes for the color After Effects' own grey of that lightness gets, and keeps
/// doing so as the page changes. Nothing is written to disk: reloading the panel, or sending null, puts it back.
/// </summary>
public static class PluginPanels
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(1) };
    static int _latest;

    static readonly string[] ExtensionFolders =
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86), "Adobe", "CEP", "extensions"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "Adobe", "CEP", "extensions"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Adobe", "CEP", "extensions"),
    };

    /// <summary>The After Effects ports named in the .debug files of the extensions under these folders.</summary>
    internal static int[] Ports(IEnumerable<string> folders) => folders
        .Where(Directory.Exists)
        .SelectMany(Directory.EnumerateDirectories)
        .Select(extension => Path.Combine(extension, ".debug"))
        .Where(File.Exists)
        .SelectMany(file => Regex.Matches(File.ReadAllText(file), "<Host\\s+Name=\"AEFT\"\\s+Port=\"(\\d{1,5})\""))
        .Select(match => int.Parse(match.Groups[1].Value))
        .Distinct()
        .ToArray();

    /// <summary>
    /// Shows <paramref name="tint"/> in every plug-in panel that can be reached; null puts the panels back. The
    /// newest call wins, and a panel that doesn't answer is skipped.
    /// </summary>
    public static async Task ColorAsync(InterfaceTint? tint)
    {
        if (InterfaceTintService.Offline) return;
        // What each grey (0..255) becomes, as "rrggbb" after "rrggbb": the mapping After Effects' own greys get.
        var greys = tint == null ? "null" : "'" + string.Concat(Enumerable.Range(0, 256).Select(grey =>
        {
            var (r, g, b) = tint.Apply((byte)grey, (byte)grey, (byte)grey);
            return $"{r:x2}{g:x2}{b:x2}";
        })) + "'";
        var mine = Interlocked.Increment(ref _latest);
        await Task.WhenAll(Ports(ExtensionFolders).Select(port => SendAsync(port, $"({Script})({greys})", mine)));
    }

    /// <summary>Runs the script in each extension page behind one port, unless a newer call has started since.</summary>
    static async Task SendAsync(int port, string script, int mine)
    {
        try
        {
            using var pages = JsonDocument.Parse(await Http.GetStringAsync($"http://127.0.0.1:{port}/json"));
            foreach (var page in pages.RootElement.EnumerateArray())
            {
                // Only an extension's own page, and only on this PC: the port could belong to some other program.
                // A page with developer tools attached has no address to connect to.
                if (!(page.TryGetProperty("url", out var url) && url.GetString() is { } address && address.StartsWith("file:///") && address.Contains("/CEP/extensions/"))) continue;
                if (!(page.TryGetProperty("webSocketDebuggerUrl", out var socket) && Uri.TryCreate(socket.GetString(), UriKind.Absolute, out var uri) && uri.IsLoopback)) continue;
                if (mine != _latest) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(uri, timeout.Token);
                var call = JsonSerializer.SerializeToUtf8Bytes(new { id = 1, method = "Runtime.evaluate", @params = new { expression = script } });
                await ws.SendAsync(call, WebSocketMessageType.Text, true, timeout.Token);
                // The answer says the script ran; what it holds doesn't matter.
                var buffer = new byte[4096];
                while (!(await ws.ReceiveAsync(buffer, timeout.Token)).EndOfMessage) { }
            }
        }
        catch (Exception e) when (e is HttpRequestException or WebSocketException or OperationCanceledException or JsonException or IOException or InvalidOperationException)
        {
            // Nothing listens on that port, or the panel closed meanwhile: it just isn't colored.
        }
    }

    /// <summary>
    /// The script a panel runs, as a function of the grey table (or null). It first undoes its last run, so a new
    /// table always starts from the panel's own colors. It rewrites the panel's style rules rather than its
    /// elements, so hover and selected states keep working.
    /// </summary>
    const string Script = """
        greys => {
            const old = window.__aeTheme, state = { done: new WeakMap() };
            const NAMES = { white: 255, black: 0, gray: 128, grey: 128, silver: 192, lightgray: 211, lightgrey: 211, darkgray: 169, darkgrey: 169, dimgray: 105, dimgrey: 105, gainsboro: 220, whitesmoke: 245 };
            const TOKEN = /url\([^)]*\)|#[0-9a-f]{3,8}\b|rgba?\([^()]*\)|\b(?:white|black|gr[ae]y|silver|(?:light|dark|dim)gr[ae]y|gainsboro|whitesmoke)\b/gi;
            const COLORED = /color|background|border|outline|shadow|fill|stroke|^--/;
            const ATTRIBUTES = ['fill', 'stroke', 'stop-color'];
            // One color in a value: a grey becomes the table's color for it, anything else stays.
            const swap = named => token => {
                const t = token.toLowerCase();
                let r, g, b, a = 1;
                if (t[0] === '#') {
                    const hex = t.length < 6 ? t.slice(1).replace(/./g, '$&$&') : t.slice(1);
                    if (hex.length !== 6 && hex.length !== 8) return token;
                    [r, g, b] = [0, 2, 4].map(i => parseInt(hex.substr(i, 2), 16));
                    if (hex.length === 8) a = parseInt(hex.substr(6), 16) / 255;
                } else if (t.startsWith('rgb')) {
                    const n = /[%a-z]/.test(t.slice(4)) ? null : t.match(/[\d.]+/g);
                    if (!n || n.length < 3) return token;
                    [r, g, b] = n.map(Number);
                    if (n.length > 3) a = Number(n[3]);
                } else if (named && !t.startsWith('url')) {
                    r = g = b = NAMES[t];
                } else {
                    return token;
                }
                if (a === 0 || Math.abs(r - g) + Math.abs(g - b) > 15) return token;
                const at = Math.round((r + g + b) / 3) * 6, c = [0, 2, 4].map(i => parseInt(greys.substr(at + i, 2), 16));
                return a < 1 ? `rgba(${c}, ${a})` : `rgb(${c})`;
            };
            // Every place a panel keeps a color: its style rules, inline styles and SVG attributes.
            const walk = visit => {
                const style = s => {
                    for (let i = 0; i < s.length; i++)
                        if (COLORED.test(s[i])) visit(s, s[i], n => s.getPropertyValue(n), (n, v) => s.setProperty(n, v, s.getPropertyPriority(n)), !s[i].startsWith('--'));
                };
                const rules = sheet => {
                    try {
                        for (const rule of sheet.cssRules) {
                            if (rule.style) style(rule.style);
                            if (rule.cssRules) rules(rule);
                            if (rule.styleSheet) rules(rule.styleSheet);
                        }
                    } catch (e) { }   // a sheet from another site can't be read
                };
                for (const sheet of document.styleSheets) rules(sheet);
                for (const el of document.querySelectorAll('[style], [fill], [stroke], [stop-color]')) {
                    if (el.style) style(el.style);
                    for (const a of ATTRIBUTES) if (el.hasAttribute(a)) visit(el, a, n => el.getAttribute(n), (n, v) => el.setAttribute(n, v), true);
                }
            };
            if (old) {
                old.stop();
                // Only what still holds this script's color goes back; what the panel changed since is the panel's.
                walk((key, name, get, set) => {
                    const was = old.done.get(key)?.get(name);
                    if (was && get(name) === was[1]) set(name, was[0]);
                });
                delete window.__aeTheme;
            }
            if (!greys) return;
            const pass = () => walk((key, name, get, set, named) => {
                const now = get(name), seen = state.done.get(key);
                if (!now || seen?.get(name)?.[1] === now) return;   // empty, or this script's own color
                const next = now.replace(TOKEN, swap(named));
                if (next === now) return;
                set(name, next);
                (seen || state.done.set(key, new Map()).get(key)).set(name, [now, get(name)]);
            });
            // Once per frame at most, before the frame is drawn; the timer catches a sheet that loads without a change to the page.
            let queued = 0;
            const watch = new MutationObserver(() => queued ||= requestAnimationFrame(() => { queued = 0; pass(); }));
            pass();
            watch.observe(document, { subtree: true, childList: true, attributes: true, attributeFilter: ['style', ...ATTRIBUTES] });
            const timer = setInterval(pass, 2000);
            state.stop = () => { watch.disconnect(); clearInterval(timer); cancelAnimationFrame(queued); };
            window.__aeTheme = state;
        }
        """;
}
