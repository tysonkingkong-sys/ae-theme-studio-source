using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AeThemeStudio.Core;

/// <summary>A theme someone published: enough to show its card, and where its pack is.</summary>
public sealed record CommunityTheme(string Id, string Name, string Author, string CoverUrl, string? PreviewUrl, string PackUrl, long PackBytes, DateTime Published)
{
    public const int MaxName = 80, MaxAuthor = 60;

    /// <summary>
    /// A name or a byline as it may be shown and published: one line, no control or text-direction characters, and
    /// no longer than a card can hold. Anyone can publish, so what comes back from a store is cleaned the same way.
    /// </summary>
    public static string Label(string? text, int max)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in text ?? "")
        {
            if (sb.Length >= max) break;
            if (char.IsControl(c) || c is (>= (char)0x202A and <= (char)0x202E) or (>= (char)0x2066 and <= (char)0x2069)) continue;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>This entry with its name and byline cleaned for showing.</summary>
    public CommunityTheme Tidy() => this with { Name = Label(Name, MaxName) is { Length: > 0 } name ? name : "Untitled", Author = Label(Author, MaxAuthor) };
}

/// <summary>
/// Where published themes live. The app only needs four things from it: list them, add one, fetch one's pack,
/// and take a report about one. Two stores exist: a hosted one (Supabase) for everybody, and a plain folder
/// (a shared drive, or a local folder for trying things out).
/// </summary>
public interface ICommunityStore
{
    /// <summary>What to call the store in messages ("the community server", "the shared folder").</summary>
    string Name { get; }

    Task<IReadOnlyList<CommunityTheme>> ListAsync(CancellationToken cancel = default);

    /// <summary>Publishes a pack file with its card pictures (JPEG bytes). It shows up in everyone's list at once.</summary>
    Task<CommunityTheme> PublishAsync(string packFile, string name, string author, byte[] cover, byte[]? preview, CancellationToken cancel = default);

    /// <summary>Fetches a theme's pack into a file.</summary>
    Task DownloadAsync(CommunityTheme theme, string toFile, CancellationToken cancel = default);

    /// <summary>Tells whoever runs the store that a theme shouldn't be there.</summary>
    Task ReportAsync(CommunityTheme theme, CancellationToken cancel = default);

    /// <summary>The bytes of a card picture (a cover or a preview address from <see cref="ListAsync"/>).</summary>
    Task<byte[]?> PictureAsync(string address, CancellationToken cancel = default);
}

/// <summary>
/// Which store the app uses: community.json beside the exe, else in %APPDATA%\AeThemeStudio. Without one the
/// Community section says it isn't connected. Shapes:
/// <code>{ "kind": "supabase", "url": "https://xyz.supabase.co", "key": "sb_publishable_..." }</code>
/// <code>{ "kind": "folder", "path": "D:\\Shared\\AE themes" }</code>
/// The key is the project's publishable key, the public one meant to ship inside apps (the older "anon" key works
/// too); what it may do is set by the policies in tools/community/supabase.sql.
/// </summary>
public sealed class CommunityConfig
{
    public string Kind { get; set; } = "";
    public string? Url { get; set; }
    public string? Key { get; set; }
    public string? Path { get; set; }

    public const string FileName = "community.json";

    public static ICommunityStore? Open()
    {
        foreach (var file in Candidates())
        {
            try
            {
                if (!File.Exists(file)) continue;
                var config = JsonSerializer.Deserialize<CommunityConfig>(File.ReadAllText(file), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (config?.Create() is { } store) return store;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
        return null;
    }

    static IEnumerable<string> Candidates()
    {
        if (Environment.ProcessPath is { } exe && System.IO.Path.GetDirectoryName(exe) is { } beside)
            yield return System.IO.Path.Combine(beside, FileName);
        yield return System.IO.Path.Combine(AppPaths.DataDir, FileName);
    }

    public ICommunityStore? Create() => Kind.ToLowerInvariant() switch
    {
        "supabase" when Uri.TryCreate(Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && !string.IsNullOrWhiteSpace(Key)
            => new SupabaseCommunityStore(url, Key!.Trim()),
        "folder" when !string.IsNullOrWhiteSpace(Path) => new FolderCommunityStore(Path!),
        _ => null,
    };
}

/// <summary>
/// Published themes in a folder: index.json lists them, and each theme's files sit in a folder named by its id.
/// Good for a studio's shared drive, and for trying publishing without a server.
/// </summary>
public sealed class FolderCommunityStore : ICommunityStore
{
    readonly string _dir;
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public FolderCommunityStore(string dir) => _dir = dir;

    public string Name => "the shared folder";

    string IndexFile => Path.Combine(_dir, "index.json");

    List<CommunityTheme> ReadIndex()
    {
        if (!File.Exists(IndexFile)) return new List<CommunityTheme>();
        return JsonSerializer.Deserialize<List<CommunityTheme>>(File.ReadAllText(IndexFile), Json) ?? new List<CommunityTheme>();
    }

    public Task<IReadOnlyList<CommunityTheme>> ListAsync(CancellationToken cancel = default) => Task.Run<IReadOnlyList<CommunityTheme>>(() =>
        ReadIndex().OrderByDescending(t => t.Published).ToList(), cancel);

    public Task<CommunityTheme> PublishAsync(string packFile, string name, string author, byte[] cover, byte[]? preview, CancellationToken cancel = default) => Task.Run(() =>
    {
        var id = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(_dir, id);
        Directory.CreateDirectory(folder);
        File.Copy(packFile, Path.Combine(folder, "pack" + ThemePack.Extension));
        File.WriteAllBytes(Path.Combine(folder, ThemePack.CoverFile), cover);
        if (preview != null) File.WriteAllBytes(Path.Combine(folder, ThemePack.PreviewFile), preview);
        var theme = new CommunityTheme(id, name, author, $"{id}/{ThemePack.CoverFile}", preview == null ? null : $"{id}/{ThemePack.PreviewFile}",
            $"{id}/pack{ThemePack.Extension}", new FileInfo(packFile).Length, DateTime.UtcNow);
        var index = ReadIndex();
        index.Add(theme);
        File.WriteAllText(IndexFile, JsonSerializer.Serialize(index, Json), new UTF8Encoding(false));
        return theme;
    }, cancel);

    string Resolve(string address)
    {
        var root = Path.GetFullPath(_dir);
        var full = Path.GetFullPath(Path.Combine(root, address));
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("That file isn't in the shared folder.");
        return full;
    }

    public Task DownloadAsync(CommunityTheme theme, string toFile, CancellationToken cancel = default) => Task.Run(() =>
        File.Copy(Resolve(theme.PackUrl), toFile, overwrite: true), cancel);

    public Task ReportAsync(CommunityTheme theme, CancellationToken cancel = default) => Task.Run(() =>
        File.AppendAllText(Path.Combine(_dir, "reports.txt"), $"{DateTime.UtcNow:u}\t{theme.Id}\t{theme.Name}{Environment.NewLine}"), cancel);

    public Task<byte[]?> PictureAsync(string address, CancellationToken cancel = default) => Task.Run(() =>
    {
        try { return (byte[]?)File.ReadAllBytes(Resolve(address)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }, cancel);
}

/// <summary>
/// Published themes on a Supabase project (tools/community/supabase.sql sets it up): a "themes" table that
/// anyone may read and add to, and a public "themes" storage bucket for the packs and card pictures. Nobody can
/// change or delete through the app's key; the project's owner hides a theme from the dashboard.
/// </summary>
public sealed class SupabaseCommunityStore : ICommunityStore
{
    const string Bucket = "themes";
    readonly Uri _base;
    readonly string _key;
    static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(60) };
    readonly HttpClient _http;

    public SupabaseCommunityStore(Uri projectUrl, string anonKey) : this(projectUrl, anonKey, null) { }

    /// <summary>Tests pass a handler that plays the server (so every bad answer a server can give is tried without one).</summary>
    internal SupabaseCommunityStore(Uri projectUrl, string anonKey, HttpMessageHandler? server)
    {
        _base = new Uri(projectUrl.GetLeftPart(UriPartial.Authority) + "/");
        _key = anonKey;
        _http = server == null ? Shared : new HttpClient(server) { Timeout = TimeSpan.FromSeconds(10) };
    }

    public string Name => "the community server";

    HttpRequestMessage Request(HttpMethod method, string relative)
    {
        var request = new HttpRequestMessage(method, new Uri(_base, relative));
        // A publishable key (sb_publishable_...) goes in the apikey header and nowhere else. The older anon key is
        // a JWT ("eyJ..."), which Supabase also wants as the bearer token.
        request.Headers.Add("apikey", _key);
        if (_key.StartsWith("eyJ", StringComparison.Ordinal)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        return request;
    }

    static async Task<string> Body(HttpResponseMessage response, string doing, CancellationToken cancel)
    {
        var text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{doing} didn't work: the server answered {(int)response.StatusCode} {response.ReasonPhrase}. {Short(text)}");
        return text;
    }

    static string Short(string text) => text.Length > 200 ? text[..200] + "…" : text;

    string PublicUrl(string path) => new Uri(_base, $"storage/v1/object/public/{Bucket}/{path}").ToString();

    sealed class Row
    {
        public string id { get; set; } = "";
        public string name { get; set; } = "";
        public string? author { get; set; }
        public string pack_path { get; set; } = "";
        public string cover_path { get; set; } = "";
        public string? preview_path { get; set; }
        public long pack_bytes { get; set; }
        public DateTime created_at { get; set; }
    }

    static bool Usable(Row? row) =>
        row != null && !string.IsNullOrWhiteSpace(row.id) && !string.IsNullOrWhiteSpace(row.pack_path) && !string.IsNullOrWhiteSpace(row.cover_path);

    CommunityTheme FromRow(Row row) => new(row.id, row.name ?? "", row.author ?? "", PublicUrl(row.cover_path),
        string.IsNullOrEmpty(row.preview_path) ? null : PublicUrl(row.preview_path), PublicUrl(row.pack_path), row.pack_bytes, row.created_at);

    public async Task<IReadOnlyList<CommunityTheme>> ListAsync(CancellationToken cancel = default)
    {
        using var request = Request(HttpMethod.Get,
            "rest/v1/themes?select=id,name,author,pack_path,cover_path,preview_path,pack_bytes,created_at&hidden=eq.false&order=created_at.desc&limit=120");
        using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
        var rows = JsonSerializer.Deserialize<List<Row>>(await Body(response, "Reading the community's themes", cancel).ConfigureAwait(false)) ?? new List<Row>();
        // Whatever the server sends, only entries that can actually be shown and fetched become themes.
        return rows.Where(Usable).Select(FromRow).ToList();
    }

    async Task Upload(string path, byte[] bytes, string type, CancellationToken cancel)
    {
        using var request = Request(HttpMethod.Post, $"storage/v1/object/{Bucket}/{path}");
        request.Headers.Add("x-upsert", "false");
        request.Content = new ByteArrayContent(bytes);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
        await Body(response, "Uploading the theme", cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// The biggest pack the server lists (the check on pack_bytes in tools/community/supabase.sql). Smaller than
    /// the biggest pack the app can make, so it's asked here, before anything is uploaded: files that go up for a
    /// theme the server then refuses to list stay in its storage with nobody able to remove them.
    /// </summary>
    public const long MaxPublishBytes = 16L * 1024 * 1024;

    public async Task<CommunityTheme> PublishAsync(string packFile, string name, string author, byte[] cover, byte[]? preview, CancellationToken cancel = default)
    {
        var size = new FileInfo(packFile).Length;
        if (size > MaxPublishBytes)
            throw new InvalidDataException($"with its pictures and sounds this theme is {Math.Ceiling(size / 1048576.0):0} MB, and the community takes themes up to {MaxPublishBytes / 1048576} MB. " +
                                           "Use fewer or smaller images, or use Export… and send the file yourself.");
        // A folder of its own per theme, under a name nobody can guess in advance or collide with.
        var folder = Guid.NewGuid().ToString("N");
        var pack = await File.ReadAllBytesAsync(packFile, cancel).ConfigureAwait(false);
        await Upload($"{folder}/pack{ThemePack.Extension}", pack, "application/zip", cancel).ConfigureAwait(false);
        await Upload($"{folder}/{ThemePack.CoverFile}", cover, "image/jpeg", cancel).ConfigureAwait(false);
        if (preview != null) await Upload($"{folder}/{ThemePack.PreviewFile}", preview, "image/jpeg", cancel).ConfigureAwait(false);

        using var request = Request(HttpMethod.Post, "rest/v1/themes?select=id,name,author,pack_path,cover_path,preview_path,pack_bytes,created_at");
        request.Headers.Add("Prefer", "return=representation");
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            name,
            author,
            pack_path = $"{folder}/pack{ThemePack.Extension}",
            cover_path = $"{folder}/{ThemePack.CoverFile}",
            preview_path = preview == null ? null : $"{folder}/{ThemePack.PreviewFile}",
            pack_bytes = pack.LongLength,
        }), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
        var rows = JsonSerializer.Deserialize<List<Row>>(await Body(response, "Publishing the theme", cancel).ConfigureAwait(false));
        return FromRow(rows?.FirstOrDefault(Usable) ?? throw new HttpRequestException("Publishing the theme didn't work: the server sent nothing back."));
    }

    /// <summary>Only addresses on this project's own storage are fetched: a listing can't point the app somewhere else.</summary>
    Uri OwnAddress(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Host != _base.Host || uri.Scheme != Uri.UriSchemeHttps
            || !uri.AbsolutePath.StartsWith($"/storage/v1/object/public/{Bucket}/", StringComparison.Ordinal))
            throw new InvalidDataException("That address isn't on the community server.");
        return uri;
    }

    public async Task DownloadAsync(CommunityTheme theme, string toFile, CancellationToken cancel = default)
    {
        using var response = await _http.GetAsync(OwnAddress(theme.PackUrl), HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Downloading the theme didn't work: the server answered {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > ThemePack.MaxPackBytes) throw new InvalidDataException("That theme is bigger than a theme pack may be.");
        await using var from = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        await using var to = File.Create(toFile);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await from.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > ThemePack.MaxPackBytes) throw new InvalidDataException("That theme is bigger than a theme pack may be.");
            await to.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
        }
    }

    public async Task ReportAsync(CommunityTheme theme, CancellationToken cancel = default)
    {
        using var request = Request(HttpMethod.Post, "rest/v1/rpc/report_theme");
        request.Content = new StringContent(JsonSerializer.Serialize(new { theme_id = theme.Id }), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
        await Body(response, "Reporting the theme", cancel).ConfigureAwait(false);
    }

    public async Task<byte[]?> PictureAsync(string address, CancellationToken cancel = default)
    {
        try
        {
            using var response = await _http.GetAsync(OwnAddress(address), HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 4 * 1024 * 1024) return null;
            return await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TaskCanceledException) { return null; }
    }
}
