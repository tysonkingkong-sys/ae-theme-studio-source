using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AeThemeStudio.Core;
using Xunit;

namespace AeThemeStudio.Tests;

/// <summary>
/// The public Community store's client against a server that misbehaves in every way a server can: errors, junk,
/// the wrong shape of answer, absurd sizes, never answering. The app shows whatever goes wrong as a note; these are
/// the only kinds of failure it knows how to show, so nothing else may come out.
/// </summary>
public sealed class HostileServerTests
{
    sealed class FakeServer : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Reply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Asked.Add(request.Method + " " + request.RequestUri);
            return Reply(request, cancel);
        }
    }

    static (SupabaseCommunityStore store, FakeServer server) Store()
    {
        var server = new FakeServer();
        return (new SupabaseCommunityStore(new Uri("https://example.supabase.co"), "sb_publishable_test", server), server);
    }

    static HttpResponseMessage Text(string body, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>The failures the app's Community section catches and shows as a note.</summary>
    static bool Shown(Exception ex) => ex is HttpRequestException or IOException or JsonException or TaskCanceledException or UnauthorizedAccessException or InvalidDataException;

    public static IEnumerable<object[]> BadListings() => new[]
    {
        "", "   ", "null", "42", "\"hello\"", "{}", "{\"message\":\"rate limited\"}", "<html>502 Bad Gateway</html>", "[null]", "[null, null, 7, \"x\", []]",
        "[{}]", "[{\"id\":null,\"name\":null,\"author\":null,\"pack_path\":null,\"cover_path\":null}]",
        "[{\"id\":5,\"name\":[],\"pack_bytes\":\"big\",\"created_at\":\"never\"}]",
        "[{\"id\":\"a\",\"name\":\"ok\",\"pack_path\":\"../../../etc/passwd\",\"cover_path\":\"https://evil.example/x.jpg\",\"pack_bytes\":-1,\"created_at\":\"2026-12-01T00:00:00Z\"}]",
        "[{\"id\":\"a\",\"name\":\"" + new string('N', 200_000) + "\",\"author\":\"\\u0000\\u202E\",\"pack_path\":\"p\",\"cover_path\":\"c\",\"pack_bytes\":9999999999999,\"created_at\":\"2026-12-01T00:00:00Z\"}]",
        "[" + string.Join(",", Enumerable.Range(0, 20_000).Select(i => "{\"id\":\"" + i + "\",\"name\":\"n\",\"pack_path\":\"p\",\"cover_path\":\"c\",\"pack_bytes\":1,\"created_at\":\"2026-12-01T00:00:00Z\"}")) + "]",
        "[{\"id\":\"a\"", "\uFEFF[]",
    }.Select(body => new object[] { body });

    [Theory]
    [MemberData(nameof(BadListings))]
    public async Task ABadListingIsANoteOrAListNeverACrash(string body)
    {
        var (store, server) = Store();
        server.Reply = (_, _) => Task.FromResult(Text(body));
        IReadOnlyList<CommunityTheme> themes;
        try { themes = await store.ListAsync(); }
        catch (Exception ex) when (Shown(ex)) { return; }
        // What did come back can be put on cards as it is.
        foreach (var theme in themes.Take(500).Select(t => t.Tidy()))
        {
            Assert.InRange(theme.Name.Length, 1, CommunityTheme.MaxName);
            Assert.True(theme.Author.Length <= CommunityTheme.MaxAuthor);
            Assert.NotNull(theme.CoverUrl);
            Assert.NotNull(theme.PackUrl);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.MovedPermanently)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task EveryErrorCodeIsANote(HttpStatusCode code)
    {
        var (store, server) = Store();
        server.Reply = (_, _) => Task.FromResult(Text("<html>" + new string('x', 50_000) + "</html>", code));
        var theme = new CommunityTheme("id", "n", "a", "https://example.supabase.co/storage/v1/object/public/themes/x/cover.jpg", null,
            "https://example.supabase.co/storage/v1/object/public/themes/x/pack.aethemepack", 1, DateTime.UtcNow);
        var target = Path.Combine(Path.GetTempPath(), "aets-dl-" + Guid.NewGuid().ToString("N") + ".aethemepack");
        foreach (var call in new Func<Task>[]
                 {
                     () => store.ListAsync(), () => store.DownloadAsync(theme, target), () => store.ReportAsync(theme),
                     () => store.PublishAsync(typeof(HostileServerTests).Assembly.Location, "n", "a", new byte[10], new byte[10]),
                 })
        {
            try { await call(); }
            catch (Exception ex) when (Shown(ex)) { Assert.True(ex.Message.Length < 600, "the note would be " + ex.Message.Length + " characters"); }
        }
        Assert.Null(await store.PictureAsync(theme.CoverUrl) is { Length: > 0 } bytes && code != HttpStatusCode.OK && (int)code >= 300 ? bytes : null);
        if (File.Exists(target)) File.Delete(target);
    }

    [Theory]
    [InlineData(SupabaseCommunityStore.MaxPublishBytes, true)]
    [InlineData(SupabaseCommunityStore.MaxPublishBytes + 1, false)]
    [InlineData(ThemePack.MaxPackBytes, false)]
    public async Task AThemeTheServerWontListIsNeverUploaded(long bytes, bool goesUp)
    {
        var (store, server) = Store();
        server.Reply = (_, _) => Task.FromResult(Text("[]"));
        var pack = Path.Combine(Path.GetTempPath(), "aets-big-" + Guid.NewGuid().ToString("N") + ".aethemepack");
        try
        {
            using (var file = File.Create(pack)) file.SetLength(bytes);
            var ex = await Record.ExceptionAsync(() => store.PublishAsync(pack, "n", "a", new byte[10], null));
            Assert.True(ex != null && Shown(ex), ex?.GetType().Name);
            if (goesUp) Assert.NotEmpty(server.Asked);
            else
            {
                Assert.Empty(server.Asked); // refused here, before a byte went anywhere
                Assert.Contains("16 MB", ex!.Message);
            }
        }
        finally { File.Delete(pack); }
    }

    [Fact]
    public async Task AServerThatNeverAnswersIsGivenUpOn()
    {
        var (store, server) = Store();
        server.Reply = async (_, cancel) => { await Task.Delay(Timeout.Infinite, cancel); return Text("[]"); };
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var ex = await Record.ExceptionAsync(() => store.ListAsync(patience.Token));
        Assert.True(ex != null && Shown(ex), ex?.GetType().Name);
    }

    [Fact]
    public async Task ADownloadBiggerThanAPackMayBeIsCutOff()
    {
        var (store, server) = Store();
        // The server claims nothing about the size and then never stops sending.
        server.Reply = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Endless()) });
        var theme = new CommunityTheme("id", "n", "a", "c", null, "https://example.supabase.co/storage/v1/object/public/themes/x/pack.aethemepack", 1, DateTime.UtcNow);
        var target = Path.Combine(Path.GetTempPath(), "aets-dl-" + Guid.NewGuid().ToString("N") + ".aethemepack");
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => store.DownloadAsync(theme, target));
            Assert.True(new FileInfo(target).Length <= ThemePack.MaxPackBytes + 200_000);
        }
        finally { if (File.Exists(target)) File.Delete(target); }
    }

    [Theory]
    [InlineData("https://evil.example/storage/v1/object/public/themes/x/pack.aethemepack")]
    [InlineData("http://example.supabase.co/storage/v1/object/public/themes/x/pack.aethemepack")]
    [InlineData("https://example.supabase.co/rest/v1/themes")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("")]
    [InlineData("not an address")]
    public async Task AListingCannotSendTheAppSomewhereElse(string address)
    {
        var (store, server) = Store();
        var theme = new CommunityTheme("id", "n", "a", address, null, address, 1, DateTime.UtcNow);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.DownloadAsync(theme, Path.Combine(Path.GetTempPath(), "never.aethemepack")));
        Assert.Null(await store.PictureAsync(address));
        Assert.Empty(server.Asked); // nothing was even asked for
    }

    sealed class Endless : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Array.Clear(buffer, offset, count); return count; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
