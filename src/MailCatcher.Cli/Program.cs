using System.Runtime.InteropServices;
using System.Text.Json;
using MailCatcher.Core;
using MailCatcher.Server;

/// <summary>
/// mailcatcher — local SMTP server + web inbox for development.
/// Usage: mailcatcher serve | list | show &lt;id&gt; | search &lt;query&gt; | clear | export &lt;id&gt; &lt;path&gt;
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        try
        {
            return args[0] switch
            {
                "serve" => await ServeAsync(args[1..]),
                "list" => List(args[1..]),
                "show" => Show(args[1..]),
                "search" => Search(args[1..]),
                "clear" => Clear(args[1..]),
                "export" => Export(args[1..]),
                _ => Unknown(args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    // ----- serve -----

    private static async Task<int> ServeAsync(string[] args)
    {
        var opts = ParseOptions(args);
        var store = new MailStore(ResolveDataDir(opts));
        var smtp = new SmtpServer(store, new SmtpOptions
        {
            Host = Get(opts, "host", "127.0.0.1"),
            Port = int.Parse(Get(opts, "smtp-port", "1025")),
            MaxMessageBytes = 10L * 1024 * 1024,
        }, msg => Console.WriteLine($"[smtp] {msg}"));

        var httpPort = int.Parse(Get(opts, "http-port", "1080"));
        var app = MailCatcherApp.Create(store, httpPort);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        // SIGTERM (e.g. from `timeout`, Docker stop, systemd) is not covered
        // by CancelKeyPress — without this, `serve` ignores it and hangs.
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            cts.Cancel();
        });

        Console.WriteLine("Starting SMTP server...");
        await smtp.StartAsync(cts.Token);
        Console.WriteLine("Starting web inbox...");
        await app.StartAsync(cts.Token);
        Console.WriteLine($"MailCatcher running — SMTP on 127.0.0.1:{smtp.Port}, inbox at http://127.0.0.1:{httpPort}");
        Console.WriteLine($"Data directory: {store.DataDir}");
        Console.WriteLine("Press Ctrl+C to stop.");

        try { await Task.Delay(Timeout.Infinite, cts.Token); }
        catch (OperationCanceledException) { }
        await smtp.StopAsync();
        await app.StopAsync();
        return 0;
    }

    // ----- list / show / search -----

    private static int List(string[] args)
    {
        var opts = ParseOptions(args);
        var store = new MailStore(ResolveDataDir(opts));
        var messages = store.List();
        if (HasFlag(opts, "json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(messages, Json));
            return 0;
        }
        PrintTable(messages);
        return 0;
    }

    private static int Show(string[] args)
    {
        var (opts, positional) = Split(args);
        if (positional.Count == 0) return Usage("show <id> [--data-dir <dir>] [--raw]");
        var store = new MailStore(ResolveDataDir(opts));
        var id = positional[0];
        if (HasFlag(opts, "raw"))
        {
            var raw = store.GetRaw(id);
            if (raw is null) return NotFound(id);
            Console.OpenStandardOutput().Write(raw, 0, raw.Length);
            return 0;
        }
        var message = store.Get(id);
        if (message is null) return NotFound(id);
        Console.WriteLine($"From:    {message.From}");
        Console.WriteLine($"To:      {string.Join(", ", message.To)}");
        if (message.Cc.Count > 0) Console.WriteLine($"Cc:      {string.Join(", ", message.Cc)}");
        Console.WriteLine($"Subject: {message.Subject}");
        Console.WriteLine($"Date:    {message.ReceivedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine($"Size:    {message.SizeBytes} bytes");
        if (message.HasAttachments)
        {
            Console.WriteLine("Attachments:");
            foreach (var a in message.Attachments)
                Console.WriteLine($"  [{a.PartIndex}] {a.FileName} ({a.ContentType}, {a.SizeBytes} bytes, sha256 {a.Sha256[..12]}...)");
        }
        Console.WriteLine();
        Console.WriteLine(message.BodyText);
        return 0;
    }

    private static int Search(string[] args)
    {
        var (opts, positional) = Split(args);
        if (positional.Count == 0) return Usage("search <query> [--data-dir <dir>] [--json]");
        var store = new MailStore(ResolveDataDir(opts));
        var query = string.Join(" ", positional);
        var results = store.Search(query);
        if (HasFlag(opts, "json"))
        {
            Console.WriteLine(JsonSerializer.Serialize(results, Json));
            return 0;
        }
        Console.WriteLine($"{results.Count} match(es) for \"{query}\":");
        PrintTable(results);
        return 0;
    }

    // ----- clear / export -----

    private static int Clear(string[] args)
    {
        var opts = ParseOptions(args);
        var store = new MailStore(ResolveDataDir(opts));
        if (!HasFlag(opts, "yes"))
        {
            Console.Write($"Delete all {store.Count} captured message(s) from {store.DataDir}? [y/N] ");
            if (Console.ReadLine()?.Trim().ToLowerInvariant() != "y") return 0;
        }
        store.Clear();
        Console.WriteLine("Inbox cleared.");
        return 0;
    }

    private static int Export(string[] args)
    {
        var (opts, positional) = Split(args);
        if (positional.Count < 2) return Usage("export <id> <path> [--data-dir <dir>]");
        var store = new MailStore(ResolveDataDir(opts));
        var raw = store.GetRaw(positional[0]);
        if (raw is null) return NotFound(positional[0]);
        File.WriteAllBytes(positional[1], raw);
        Console.WriteLine($"Wrote {raw.Length} bytes to {positional[1]}");
        return 0;
    }

    // ----- helpers -----

    private static void PrintTable(IReadOnlyList<MailIndexEntry> messages)
    {
        if (messages.Count == 0)
        {
            Console.WriteLine("Inbox is empty. Run `mailcatcher serve` and send a test message.");
            return;
        }
        Console.WriteLine($"{"ID",-24} {"Received",-19} {"From",-28} {"Subject"}");
        Console.WriteLine(new string('-', 110));
        foreach (var m in messages)
        {
            var from = Truncate(m.From, 28);
            var subject = m.Subject.Length == 0 ? "(no subject)" : m.Subject;
            if (m.AttachmentCount > 0) subject += $"  [{m.AttachmentCount} attachment(s)]";
            Console.WriteLine($"{m.Id,-24} {m.ReceivedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss} {from,-28} {subject}");
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..(max - 1)] + "…";

    private static int NotFound(string id)
    {
        Console.Error.WriteLine($"error: no message with id '{id}'");
        return 2;
    }

    private static int Usage(string usage)
    {
        Console.Error.WriteLine($"usage: mailcatcher {usage}");
        return 1;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"error: unknown command '{command}'");
        PrintHelp();
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            mailcatcher — local SMTP server and web inbox for development.

            Usage:
              mailcatcher serve [--smtp-port 1025] [--http-port 1080] [--host 127.0.0.1] [--data-dir <dir>]
                  Start the SMTP server and the web inbox. Ctrl+C stops.
              mailcatcher list [--data-dir <dir>] [--json]
              mailcatcher show <id> [--data-dir <dir>] [--raw]
              mailcatcher search <query> [--data-dir <dir>] [--json]
                  Query tokens: free text, from:alice, to:bob, subject:hello, has:attachment
              mailcatcher clear [--data-dir <dir>] [--yes]
              mailcatcher export <id> <path> [--data-dir <dir>]

            The data directory defaults to ./maildata, or $MAILCATCHER_DATA when set.
            Send test mail with any SMTP client pointed at 127.0.0.1:1025, then open
            http://127.0.0.1:1080 in a browser. No mail ever leaves this machine.
            """);
    }

    private static string ResolveDataDir(Dictionary<string, string> opts) =>
        Get(opts, "data-dir", Environment.GetEnvironmentVariable("MAILCATCHER_DATA") ?? "maildata");

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            var key = args[i][2..];
            opts[key] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i]
                : "true";
        }
        return opts;
    }

    private static (Dictionary<string, string> Opts, List<string> Positional) Split(string[] args)
    {
        var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var key = args[i][2..];
                opts[key] = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                    ? args[++i]
                    : "true";
            }
            else positional.Add(args[i]);
        }
        return (opts, positional);
    }

    private static string Get(Dictionary<string, string> opts, string key, string fallback) =>
        opts.TryGetValue(key, out var value) ? value : fallback;

    private static bool HasFlag(Dictionary<string, string> opts, string key) =>
        opts.ContainsKey(key);
}
