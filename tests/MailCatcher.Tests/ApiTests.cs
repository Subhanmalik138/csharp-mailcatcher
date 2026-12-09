using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MailCatcher.Core;
using MailCatcher.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;

namespace MailCatcher.Tests;

/// <summary>
/// HTTP API tests against the real routing pipeline via TestServer — fully
/// in-memory, so they run even where TCP loopback is blocked.
/// </summary>
public sealed class ApiTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailcatcher-api-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly MailStore _store;
    private readonly WebApplication _app;
    private HttpClient _http = null!;

    public ApiTests()
    {
        _store = new MailStore(_dir);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _app = builder.Build();
        MailCatcherApp.Configure(_app, _store);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _http.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private async Task StartAsync()
    {
        await _app.StartAsync();
        _http = _app.GetTestClient();
    }

    private static byte[] Raw(string subject) =>
        Encoding.UTF8.GetBytes(
            $"From: alice@example.com\r\nTo: bob@example.com\r\nSubject: {subject}\r\nContent-Type: text/plain\r\n\r\nBody of {subject}\r\n");

    [Fact]
    public async Task InboxPageAndStats()
    {
        await StartAsync();
        var page = await _http.GetStringAsync("/");
        Assert.Contains("MailCatcher", page);
        Assert.Contains("api/messages", page);

        var stats = await _http.GetFromJsonAsync<JsonElement>("/api/stats");
        Assert.Equal(0, stats.GetProperty("messages").GetInt32());
    }

    [Fact]
    public async Task ListGetSearchDeleteFlow()
    {
        await StartAsync();
        var one = _store.Save(Raw("First"));
        var two = _store.Save(Raw("Second"));

        var list = await _http.GetFromJsonAsync<List<JsonElement>>("/api/messages");
        Assert.NotNull(list);
        Assert.Equal(2, list!.Count);

        var got = await _http.GetFromJsonAsync<JsonElement>($"/api/messages/{one.Id}");
        Assert.Equal("First", got.GetProperty("subject").GetString());
        Assert.Contains("Body of First", got.GetProperty("bodyText").GetString());

        var found = await _http.GetFromJsonAsync<List<JsonElement>>("/api/search?q=subject%3ASecond");
        Assert.Single(found!);
        Assert.Equal(two.Id, found![0].GetProperty("id").GetString());

        var raw = await _http.GetAsync($"/api/messages/{one.Id}/raw");
        Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
        Assert.Contains("Body of First", await raw.Content.ReadAsStringAsync());

        var missing = await _http.GetAsync("/api/messages/nope");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var deleted = await _http.DeleteAsync($"/api/messages/{one.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(1, _store.Count);

        var cleared = await _http.DeleteAsync("/api/messages");
        Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        Assert.Equal(0, _store.Count);
    }
}
