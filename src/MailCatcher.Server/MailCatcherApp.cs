using MailCatcher.Core;

namespace MailCatcher.Server;

/// <summary>Builds the web inbox: REST API plus a single-page HTML inbox.</summary>
public static class MailCatcherApp
{
    public static WebApplication Create(MailStore store, int httpPort)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{httpPort}");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var app = builder.Build();
        Configure(app, store);
        return app;
    }

    /// <summary>Maps the inbox page and REST API onto an already-built app.</summary>
    public static void Configure(WebApplication app, MailStore store)
    {
        app.MapGet("/", () => Results.Content(InboxHtml.Page, "text/html"));

        app.MapGet("/api/stats", () => Results.Json(new
        {
            messages = store.Count,
            dataDir = store.DataDir,
        }));

        app.MapGet("/api/messages", () => Results.Json(store.List()));

        app.MapGet("/api/messages/{id}", (string id) =>
            store.Get(id) is { } message ? Results.Json(message) : Results.NotFound());

        app.MapGet("/api/messages/{id}/raw", (string id) =>
            store.GetRaw(id) is { } raw
                ? Results.File(raw, "message/rfc822", id + ".eml")
                : Results.NotFound());

        app.MapGet("/api/messages/{id}/attachments/{index:int}", (string id, int index) =>
        {
            var attachment = store.GetAttachment(id, index);
            return attachment is { } a
                ? Results.File(a.Bytes, a.Info.ContentType, a.Info.FileName)
                : Results.NotFound();
        });

        app.MapGet("/api/search", (string q) => Results.Json(store.Search(q)));

        app.MapDelete("/api/messages/{id}", (string id) =>
            store.Delete(id) ? Results.NoContent() : Results.NotFound());

        app.MapDelete("/api/messages", () =>
        {
            store.Clear();
            return Results.NoContent();
        });
    }
}
