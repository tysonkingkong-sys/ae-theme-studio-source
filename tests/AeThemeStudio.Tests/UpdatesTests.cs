using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

public sealed class UpdatesTests
{
    sealed class FakeServer(string body, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
    }

    static string Row(string tag, string page, bool draft = false) =>
        $"{{\"tag_name\":\"{tag}\",\"body\":\" notes for {tag} \",\"html_url\":\"{page}\",\"published_at\":\"2026-12-09T10:00:00Z\",\"draft\":{(draft ? "true" : "false")},\"prerelease\":false}}";

    [Fact]
    public async Task ListsPublishedVersionsNewestFirstAndOnlyTheProjectsOwnPages()
    {
        var own = $"https://github.com/{Updates.Repo}/releases/tag/";
        var body = "[null," + Row("v4.1.0", own + "v4.1.0") + "," + Row("v4.10", own + "v4.10") + "," + Row("v9.0.0", own + "v9.0.0", draft: true) + ","
                   + Row("v8.0.0", "https://evil.example/releases/tag/v8.0.0") + "," + Row("nightly", own + "nightly") + "]";
        var list = await Updates.ListAsync(new FakeServer(body));
        Assert.Equal(new[] { "4.10.0", "4.1.0" }, list.Select(r => r.Version.ToString()));
        Assert.Equal("notes for v4.10", list[0].Notes);
        Assert.StartsWith(own, list[0].Page);
        Assert.Equal(System.DateTimeKind.Utc, list[0].Published.Kind); // the log turns it into the reader's own date
    }

    [Fact]
    public async Task TheInstallerComesOnlyFromTheProjectsOwnDownloadsAndMustMatchItsChecksum()
    {
        var own = $"https://github.com/{Updates.Repo}/releases/";
        var sha = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("the installer"))).ToLowerInvariant();
        static string Asset(string name, string url, string digest) => $"{{\"name\":\"{name}\",\"browser_download_url\":\"{url}\",\"digest\":\"{digest}\"}}";
        string With(string tag, params string[] assets) => Row(tag, own + "tag/" + tag)[..^1] + ",\"assets\":[null," + string.Join(",", assets) + "]}";
        var body = "[" + With("v5.0.0", Asset("notes.txt", own + "download/v5.0.0/notes.txt", sha), Asset("AE-Theme-Studio-5.0.0-Setup.exe", own + "download/v5.0.0/AE-Theme-Studio-5.0.0-Setup.exe", sha)) + ","
                   + With("v4.9.0", Asset("AE-Theme-Studio-4.9.0-Setup.exe", "https://evil.example/AE-Theme-Studio-4.9.0-Setup.exe", sha)) + ","
                   + With("v4.8.0", Asset("AE-Theme-Studio-4.8.0-Setup.exe", own + "download/v4.8.0/AE-Theme-Studio-4.8.0-Setup.exe", "")) + "]";
        var list = await Updates.ListAsync(new FakeServer(body));
        Assert.EndsWith("/v5.0.0/AE-Theme-Studio-5.0.0-Setup.exe", list[0].Installer);
        Assert.Null(list[1].Installer); // hosted somewhere else
        Assert.Null(list[2].Installer); // no checksum to hold it to

        var file = Path.Combine(Path.GetTempPath(), "aets-update-test-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            await Updates.DownloadAsync(list[0], file, server: new FakeServer("the installer"));
            Assert.Equal("the installer", File.ReadAllText(file));
            await Assert.ThrowsAsync<InvalidDataException>(() => Updates.DownloadAsync(list[0], file, server: new FakeServer("something else")));
            Assert.False(File.Exists(file)); // a file that isn't the published one is never left to be run
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task AListThatCannotBeReadIsOneOfTheFailuresTheAppCatches()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Updates.ListAsync(new FakeServer("Not Found", HttpStatusCode.NotFound)));
        await Assert.ThrowsAsync<JsonException>(() => Updates.ListAsync(new FakeServer("<html>502</html>")));
        await Assert.ThrowsAsync<JsonException>(() => Updates.ListAsync(new FakeServer("{\"message\":\"rate limited\"}")));
    }
}
