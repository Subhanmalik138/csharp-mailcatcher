using System.Net.Sockets;
using System.Text;
using MailCatcher.Core;

namespace MailCatcher.Tests;

/// <summary>
/// Live SMTP sessions over Unix-domain sockets. The protocol logic is
/// identical to the TCP path — <see cref="SmtpServer.HandleConnectionAsync"/>
/// is transport-agnostic — but Unix sockets work in sandboxes where TCP
/// loopback is blocked, so these tests run anywhere.
/// </summary>
public sealed class SmtpServerTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailcatcher-smtp-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly MailStore _store;
    private readonly SmtpServer _server;
    private readonly List<SmtpConnection> _connections = new();

    public SmtpServerTests()
    {
        _store = new MailStore(_dir);
        _server = new SmtpServer(_store, new SmtpOptions { Port = 0 });
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var conn in _connections) await conn.DisposeAsync();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private sealed class SmtpConnection : IAsyncDisposable
    {
        private readonly Socket _client;
        private readonly NetworkStream _stream;
        private readonly Task _serverTask;

        public StreamReader Reader { get; }
        public StreamWriter Writer { get; }

        public SmtpConnection(Socket client, NetworkStream stream, Task serverTask)
        {
            _client = client;
            _stream = stream;
            _serverTask = serverTask;
            Reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            Writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { AutoFlush = true, NewLine = "\r\n" };
        }

        public async Task<string> SendAsync(string command)
        {
            await Writer.WriteLineAsync(command);
            return (await Reader.ReadLineAsync())!;
        }

        /// <summary>Drains EHLO's multi-line 250- reply, returning the final line.</summary>
        public async Task<string> DrainEhloAsync()
        {
            string? line;
            do { line = await Reader.ReadLineAsync(); } while (line is not null && line.StartsWith("250-"));
            return line!;
        }

        public async ValueTask DisposeAsync()
        {
            Reader.Dispose();
            Writer.Dispose();
            _stream.Dispose();
            _client.Dispose();
            await _serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private async Task<SmtpConnection> ConnectAsync(SmtpServer server)
    {
        var socketPath = Path.Combine(Path.GetTempPath(), "mc-" + Guid.NewGuid().ToString("N")[..8] + ".sock");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(socketPath));
        listener.Listen(1);

        var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(socketPath));
        var serverSide = await listener.AcceptAsync();
        File.Delete(socketPath);

        var serverTask = server.HandleConnectionAsync(new NetworkStream(serverSide, ownsSocket: true), CancellationToken.None);
        var conn = new SmtpConnection(client, new NetworkStream(client, ownsSocket: false), serverTask);
        _connections.Add(conn);
        Assert.StartsWith("220", await conn.Reader.ReadLineAsync());
        return conn;
    }

    private Task<SmtpConnection> ConnectAsync() => ConnectAsync(_server);

    [Fact]
    public async Task FullSessionStoresMessage()
    {
        var conn = await ConnectAsync();
        await conn.SendAsync("EHLO test.client");
        Assert.StartsWith("250", await conn.DrainEhloAsync());

        Assert.StartsWith("250", await conn.SendAsync("MAIL FROM:<alice@example.com>"));
        Assert.StartsWith("250", await conn.SendAsync("RCPT TO:<bob@example.com>"));
        Assert.StartsWith("250", await conn.SendAsync("RCPT TO:<carol@example.com>"));
        Assert.StartsWith("354", await conn.SendAsync("DATA"));
        await conn.Writer.WriteLineAsync("From: alice@example.com");
        await conn.Writer.WriteLineAsync("To: bob@example.com");
        await conn.Writer.WriteLineAsync("Subject: Via SMTP");
        await conn.Writer.WriteLineAsync("");
        await conn.Writer.WriteLineAsync("Hello over SMTP.");
        var queued = await conn.SendAsync(".");
        Assert.StartsWith("250 OK queued as ", queued);
        Assert.StartsWith("221", await conn.SendAsync("QUIT"));

        Assert.Equal(1, _store.Count);
        var saved = _store.List()[0];
        Assert.Equal("Via SMTP", saved.Subject);
        Assert.Equal("alice@example.com", saved.From);
        Assert.Equal(new[] { "bob@example.com", "carol@example.com" }, _store.Get(saved.Id)!.To);
    }

    [Fact]
    public async Task BadSequenceIsRejected()
    {
        var conn = await ConnectAsync();
        Assert.StartsWith("503", await conn.SendAsync("MAIL FROM:<a@b.com>")); // no HELO yet
        Assert.StartsWith("250", await conn.SendAsync("HELO x"));
        Assert.StartsWith("503", await conn.SendAsync("RCPT TO:<b@c.com>")); // no MAIL yet
        Assert.StartsWith("503", await conn.SendAsync("DATA")); // no envelope
    }

    [Fact]
    public async Task UnknownCommandReturns500()
    {
        var conn = await ConnectAsync();
        Assert.StartsWith("500", await conn.SendAsync("FROBNICATE"));
        Assert.StartsWith("250", await conn.SendAsync("NOOP"));
        Assert.StartsWith("252", await conn.SendAsync("VRFY bob"));
        Assert.StartsWith("214", await conn.SendAsync("HELP"));
    }

    [Fact]
    public async Task DotStuffingIsUndone()
    {
        var conn = await ConnectAsync();
        await conn.SendAsync("EHLO x");
        await conn.DrainEhloAsync();
        await conn.SendAsync("MAIL FROM:<a@b.com>");
        await conn.SendAsync("RCPT TO:<c@d.com>");
        await conn.SendAsync("DATA");
        await conn.Writer.WriteLineAsync("Subject: Dots");
        await conn.Writer.WriteLineAsync("");
        await conn.Writer.WriteLineAsync("..starts with a dot");
        await conn.Writer.WriteLineAsync("..and another");
        Assert.StartsWith("250", await conn.SendAsync("."));
        var body = _store.Get(_store.List()[0].Id)!.BodyText;
        Assert.Contains(".starts with a dot", body);
        Assert.DoesNotContain("..starts", body);
    }

    [Fact]
    public async Task RsetClearsEnvelopeForSecondMessage()
    {
        var conn = await ConnectAsync();
        await conn.SendAsync("EHLO x");
        await conn.DrainEhloAsync();
        await conn.SendAsync("MAIL FROM:<a@b.com>");
        await conn.SendAsync("RCPT TO:<c@d.com>");
        Assert.StartsWith("250", await conn.SendAsync("RSET"));
        Assert.StartsWith("503", await conn.SendAsync("DATA")); // envelope was cleared
        await conn.SendAsync("MAIL FROM:<a@b.com>");
        await conn.SendAsync("RCPT TO:<c@d.com>");
        Assert.StartsWith("354", await conn.SendAsync("DATA"));
        await conn.Writer.WriteLineAsync("Subject: Second");
        await conn.Writer.WriteLineAsync("");
        await conn.Writer.WriteLineAsync("ok");
        Assert.StartsWith("250", await conn.SendAsync("."));
        Assert.Equal(1, _store.Count);
    }

    [Fact]
    public async Task OversizeMessageIsRejectedWith552()
    {
        var smallDir = _dir + "-small";
        var store = new MailStore(smallDir);
        var server = new SmtpServer(store, new SmtpOptions { Port = 0, MaxMessageBytes = 100 });
        try
        {
            var conn = await ConnectAsync(server);
            await conn.SendAsync("EHLO x");
            await conn.DrainEhloAsync();
            // Declared SIZE above the limit is rejected up front...
            Assert.StartsWith("552", await conn.SendAsync("MAIL FROM:<a@b.com> SIZE=999999"));
            // ...and overshooting during DATA is rejected too:
            await conn.SendAsync("MAIL FROM:<a@b.com>");
            await conn.SendAsync("RCPT TO:<c@d.com>");
            Assert.StartsWith("354", await conn.SendAsync("DATA"));
            await conn.Writer.WriteLineAsync(new string('x', 200));
            Assert.StartsWith("552", await conn.SendAsync("."));
            Assert.Equal(0, store.Count);
        }
        finally
        {
            if (Directory.Exists(smallDir)) Directory.Delete(smallDir, recursive: true);
        }
    }
}
