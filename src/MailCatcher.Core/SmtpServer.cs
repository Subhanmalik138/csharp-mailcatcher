using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace MailCatcher.Core;

/// <summary>SMTP listener configuration.</summary>
public sealed class SmtpOptions
{
    public string Host { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 1025;
    /// <summary>Maximum accepted message size, default 10 MiB (advertised via SIZE).</summary>
    public long MaxMessageBytes { get; init; } = 10L * 1024 * 1024;
    public int MaxRecipients { get; init; } = 100;
}

/// <summary>
/// Hand-rolled SMTP server (RFC 5321). Accepts mail from any client, parses
/// it and stores it in a <see cref="MailStore"/> — nothing is ever relayed
/// onward, so it is safe to point a development app at it.
/// </summary>
public sealed class SmtpServer
{
    private readonly MailStore _store;
    private readonly SmtpOptions _options;
    private readonly Action<string>? _log;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public SmtpServer(MailStore store, SmtpOptions? options = null, Action<string>? log = null)
    {
        _store = store;
        _options = options ?? new SmtpOptions();
        _log = log;
    }

    public int Port => _options.Port;
    /// <summary>Actual bound port (differs from <see cref="Port"/> when 0 was requested).</summary>
    public int LocalPort => _listener is null ? _options.Port : ((IPEndPoint)_listener.LocalEndpoint).Port;
    public bool IsRunning => _acceptLoop is { IsCompleted: false };

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _listener = new TcpListener(IPAddress.Parse(_options.Host), _options.Port);
        _listener.Start();
        _log?.Invoke($"SMTP listening on {_options.Host}:{_options.Port}");
        _acceptLoop = AcceptLoopAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        _listener?.Stop();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop; } catch (OperationCanceledException) { }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var _ = client;
        try
        {
            await HandleConnectionAsync(client.GetStream(), ct);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { /* client went away mid-conversation */ }
        catch (Exception ex)
        {
            _log?.Invoke($"SMTP error from {client.Client.RemoteEndPoint?.ToString() ?? "?"}: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs one SMTP conversation over any duplex stream. The TCP listener is
    /// just one caller; tests drive this over Unix-domain sockets, where the
    /// sandbox's TCP block does not apply.
    /// </summary>
    public async Task HandleConnectionAsync(Stream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        await using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\r\n",
        };

        await writer.WriteLineAsync("220 localhost MailCatcher ESMTP ready");
        var session = new Session(_store, _options, _log);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break; // client disconnected
            if (await session.HandleLineAsync(line, reader, writer, ct)) break; // QUIT
        }
    }

    /// <summary>One SMTP conversation: greeting, envelope, DATA, done.</summary>
    private sealed class Session
    {
        private static readonly Regex MailFrom = new(
            @"^MAIL\s+FROM:\s*<([^>]*)>(.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RcptTo = new(
            @"^RCPT\s+TO:\s*<([^>]*)>$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex SizeParam = new(
            @"\bSIZE=(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly MailStore _store;
        private readonly SmtpOptions _options;
        private readonly Action<string>? _log;

        private bool _greeted;
        private string? _mailFrom;
        private readonly List<string> _recipients = new();

        public Session(MailStore store, SmtpOptions options, Action<string>? log)
        {
            _store = store;
            _options = options;
            _log = log;
        }

        /// <summary>Handles one command line. Returns true when the session should end (QUIT).</summary>
        public async Task<bool> HandleLineAsync(string line, StreamReader reader, StreamWriter writer, CancellationToken ct)
        {
            var space = line.IndexOf(' ');
            var verb = (space < 0 ? line : line[..space]).ToUpperInvariant();
            var arg = space < 0 ? "" : line[(space + 1)..].Trim();

            switch (verb)
            {
                case "EHLO":
                    _greeted = true;
                    await writer.WriteLineAsync($"250-localhost greets {arg}");
                    await writer.WriteLineAsync($"250-SIZE {_options.MaxMessageBytes}");
                    await writer.WriteLineAsync("250-8BITMIME");
                    await writer.WriteLineAsync("250 PIPELINING");
                    return false;

                case "HELO":
                    _greeted = true;
                    await writer.WriteLineAsync($"250 localhost greets {arg}");
                    return false;

                case "MAIL":
                {
                    if (!_greeted) { await writer.WriteLineAsync("503 Bad sequence: say HELO/EHLO first"); return false; }
                    var m = MailFrom.Match(line);
                    if (!m.Success) { await writer.WriteLineAsync("501 Syntax error in MAIL FROM"); return false; }
                    var size = SizeParam.Match(m.Groups[2].Value);
                    if (size.Success && long.TryParse(size.Groups[1].Value, out var declared)
                        && declared > _options.MaxMessageBytes)
                    {
                        await writer.WriteLineAsync("552 Message size exceeds fixed limit");
                        return false;
                    }
                    _mailFrom = m.Groups[1].Value.Trim();
                    _recipients.Clear();
                    await writer.WriteLineAsync("250 OK");
                    return false;
                }

                case "RCPT":
                {
                    if (_mailFrom is null) { await writer.WriteLineAsync("503 Bad sequence: MAIL FROM first"); return false; }
                    var m = RcptTo.Match(line);
                    if (!m.Success) { await writer.WriteLineAsync("501 Syntax error in RCPT TO"); return false; }
                    if (_recipients.Count >= _options.MaxRecipients)
                    {
                        await writer.WriteLineAsync("452 Too many recipients");
                        return false;
                    }
                    _recipients.Add(m.Groups[1].Value.Trim());
                    await writer.WriteLineAsync("250 OK");
                    return false;
                }

                case "DATA":
                {
                    if (_mailFrom is null || _recipients.Count == 0)
                    {
                        await writer.WriteLineAsync("503 Bad sequence: MAIL FROM and RCPT TO first");
                        return false;
                    }
                    await writer.WriteLineAsync("354 End data with <CRLF>.<CRLF>");
                    var raw = await ReadDataAsync(reader, writer, ct);
                    if (raw is null) return false; // oversize, already rejected
                    var message = _store.Save(raw, _recipients.ToList());
                    _log?.Invoke($"Captured {message.Id} from {message.From} ({raw.Length} bytes)");
                    Reset();
                    await writer.WriteLineAsync($"250 OK queued as {message.Id}");
                    return false;
                }

                case "RSET":
                    Reset();
                    await writer.WriteLineAsync("250 OK");
                    return false;

                case "NOOP":
                    await writer.WriteLineAsync("250 OK");
                    return false;

                case "VRFY":
                    await writer.WriteLineAsync("252 Cannot VRFY user, but will accept message");
                    return false;

                case "HELP":
                    await writer.WriteLineAsync("214 EHLO HELO MAIL RCPT DATA RSET NOOP VRFY QUIT");
                    return false;

                case "QUIT":
                    await writer.WriteLineAsync("221 localhost closing connection");
                    return true;

                default:
                    await writer.WriteLineAsync("500 Syntax error, command unrecognized");
                    return false;
            }
        }

        private void Reset()
        {
            _mailFrom = null;
            _recipients.Clear();
        }

        /// <summary>Reads DATA until a lone "." line, dot-unstuffing as it goes. Null if oversize.</summary>
        private async Task<byte[]?> ReadDataAsync(StreamReader reader, StreamWriter writer, CancellationToken ct)
        {
            var lines = new List<string>();
            long bytes = 0;
            while (true)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line is null) return null; // client vanished mid-DATA
                if (line == ".") break;
                if (line.StartsWith("..", StringComparison.Ordinal)) line = line[1..];
                bytes += Encoding.UTF8.GetByteCount(line) + 2;
                if (bytes > _options.MaxMessageBytes)
                {
                    // Drain until the terminator so the client can finish cleanly.
                    while (await reader.ReadLineAsync(ct) is string rest && rest != ".") { }
                    await writer.WriteLineAsync("552 Message size exceeds fixed limit");
                    return null;
                }
                lines.Add(line);
            }
            var text = string.Join("\r\n", lines);
            if (text.Length > 0) text += "\r\n";
            return Encoding.UTF8.GetBytes(text);
        }
    }
}
