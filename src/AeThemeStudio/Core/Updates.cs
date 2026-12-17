using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AeThemeStudio.Core;

/// <summary>
/// One published version of the app: its number, what changed, its page, and (when the release carries one) its
/// installer with the SHA-256 GitHub lists for it.
/// </summary>
public sealed record Release(Version Version, string Notes, string Page, DateTime Published, string? Installer = null, string? Sha256 = null);

/// <summary>
/// The app's published versions, newest first, read from the project's public GitHub releases page (only the
/// project's owner can publish there). The app reads the list, and downloads a release's installer only from
/// that page and only when the user presses Update.
/// </summary>
public static class Updates
{
    public const string Repo = "tysonkingkong-sys/ae-theme-studio-releases";

    public static Version Current { get; } = Three(typeof(Updates).Assembly.GetName().Version ?? new Version(0, 0));

    static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(15) };

    // "4.1" and "4.1.0.0" are both 4.1.0, so a release and the build it came from compare as equal.
    static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    sealed class Row
    {
        public string? tag_name { get; set; }
        public string? body { get; set; }
        public string? html_url { get; set; }
        public DateTime published_at { get; set; }
        public bool draft { get; set; }
        public bool prerelease { get; set; }
        public List<Asset?>? assets { get; set; }
    }

    sealed class Asset
    {
        public string? name { get; set; }
        public string? browser_download_url { get; set; }
        public string? digest { get; set; }
    }

    /// <summary>Throws HttpRequestException, TaskCanceledException or JsonException when the list can't be read.</summary>
    public static async Task<IReadOnlyList<Release>> ListAsync(HttpMessageHandler? server = null, CancellationToken cancel = default)
    {
        var http = server == null ? Shared : new HttpClient(server);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repo}/releases?per_page=30");
        request.Headers.UserAgent.ParseAdd("AeThemeStudio"); // GitHub refuses requests without one
        using var response = await http.SendAsync(request, cancel);
        response.EnsureSuccessStatusCode();
        var rows = JsonSerializer.Deserialize<List<Row?>>(await response.Content.ReadAsStringAsync(cancel)) ?? new();
        var releases = new List<Release>();
        foreach (var row in rows)
        {
            if (row == null || row.draft || row.prerelease) continue;
            // Only this project's own pages are ever opened.
            if (row.html_url?.StartsWith($"https://github.com/{Repo}/releases/", StringComparison.OrdinalIgnoreCase) != true) continue;
            if (!Version.TryParse(row.tag_name?.TrimStart('v', 'V'), out var version)) continue;
            // The installer is taken only from this project's own downloads, and only with a checksum to hold it to.
            var setup = row.assets?.FirstOrDefault(a => a?.name?.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase) == true
                && a.browser_download_url?.StartsWith($"https://github.com/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase) == true
                && a.digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true);
            releases.Add(new Release(Three(version), row.body?.Trim() ?? "", row.html_url, row.published_at, setup?.browser_download_url, setup?.digest?[7..]));
        }
        return releases.OrderByDescending(r => r.Version).ToList();
    }

    /// <summary>
    /// Downloads a release's installer to a file, reporting how far along it is (0..1). A file that doesn't match
    /// the checksum GitHub lists is deleted and reported as InvalidDataException; a download that fails throws
    /// HttpRequestException, TaskCanceledException or IOException.
    /// </summary>
    public static async Task DownloadAsync(Release release, string toFile, IProgress<double>? progress = null, HttpMessageHandler? server = null, CancellationToken cancel = default)
    {
        var http = server == null ? Shared : new HttpClient(server);
        using var request = new HttpRequestMessage(HttpMethod.Get, release.Installer);
        request.Headers.UserAgent.ParseAdd("AeThemeStudio");
        // Headers first: the 15 seconds are for reaching the server, not for the whole file.
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? 0;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var from = await response.Content.ReadAsStreamAsync(cancel))
        await using (var to = File.Create(toFile))
        {
            var buffer = new byte[81920];
            long done = 0;
            for (int n; (n = await from.ReadAsync(buffer, cancel)) > 0;)
            {
                await to.WriteAsync(buffer.AsMemory(0, n), cancel);
                sha.AppendData(buffer, 0, n);
                if (total > 0) progress?.Report((double)(done += n) / total);
            }
        }
        if (Convert.ToHexString(sha.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase)) return;
        File.Delete(toFile);
        throw new InvalidDataException("The downloaded installer doesn't match the one that was published.");
    }
}
