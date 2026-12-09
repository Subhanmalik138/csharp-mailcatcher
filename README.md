# MailCatcher

Local SMTP server and web inbox for development. Point your app at it instead of a real mail server and read every message it sends in a browser — **no mail ever leaves your machine**.

If you have ever pointed a staging app at a real SMTP server by mistake, or waited on a flaky sandbox inbox to test a password-reset email, you know the problem MailCatcher solves: a fake mail server that runs on your own box, captures everything, and shows it instantly.

```bash
dotnet run --project src/MailCatcher.Cli -- serve
# SMTP on 127.0.0.1:1025, inbox at http://127.0.0.1:1080
```

Then send mail to it from anything — your app, `swaks`, a raw `telnet` session — and watch it appear in the inbox.

## Features

- **Hand-rolled SMTP server (RFC 5321)** — `EHLO/HELO`, `MAIL FROM`, `RCPT TO`, `DATA`, `RSET`, `NOOP`, `VRFY`, `QUIT`. Envelope validation with proper 503/501/500/552 replies, per-message size limits, dot-unstuffing, multiple recipients, concurrent clients.
- **Real MIME parser (RFC 5322 / 2045 / 2047)** — header unfolding, encoded-words (`=?UTF-8?B?...?=` and `?Q?`), nested multipart trees, base64 and quoted-printable bodies, attachment inventory with SHA-256.
- **Durable message store** — one raw `.eml` file per message plus a `index.json` for fast listing. Writes are atomic (temp file + move) and serialised, so a crash mid-write never corrupts the inbox; a torn index is rebuilt from the `.eml` files on startup.
- **Field-aware search** — free text plus `from:alice`, `to:bob`, `subject:hello`, `has:attachment` (AND-combined).
- **Web inbox** — single self-contained page: message list, full view, attachments, raw `.eml` download, delete, auto-refresh.
- **REST API** — `GET /api/messages`, `GET /api/messages/{id}`, `GET /api/messages/{id}/raw`, `GET /api/messages/{id}/attachments/{n}`, `GET /api/search?q=...`, `DELETE /api/messages/{id}`, `DELETE /api/messages`, `GET /api/stats`.
- **CLI** — `serve`, `list`, `show <id>`, `search <query>`, `clear`, `export <id> <path>`, all with `--json` where it makes sense and `--data-dir` everywhere.

## Design decisions

1. **Zero NuGet dependencies in the application code.** The SMTP wire protocol, MIME parsing, quoted-printable/base64 decoding and the store are all hand-rolled on the base class library. That is the point of the project: the interesting parts are the protocols, not a framework. (xUnit is the only package, for tests.)
2. **Store the raw bytes, parse on demand.** The `.eml` file is the source of truth; the index only caches what list views need. If the parser ever improves, old messages get the new behaviour for free, and nothing is ever lost to a parsing bug.
3. **SMTP and HTTP are separate processes in one binary.** The SMTP listener and the Kestrel inbox share one `MailStore` instance in `serve` mode, but the store is just files on disk — the CLI can inspect the same inbox while the server runs.
4. **Fail like a real server.** Bad command sequences get 503, unknown verbs 500, oversize messages 552 — because the fastest way to find out your app mishandles SMTP errors is a fake server that actually sends them.

## Quick start

```bash
# Build
dotnet build MailCatcher.sln -c Release

# Run the server + inbox (SMTP :1025, web :1080, data in ./maildata)
dotnet run --project src/MailCatcher.Cli -- serve

# Send a test message (any SMTP client works; here is swaks)
swaks --to bob@example.com --from alice@example.com \
      --server 127.0.0.1 --port 1025 \
      --header "Subject: Hello from MailCatcher" --body "It works."

# Or with plain telnet
telnet 127.0.0.1 1025
```

Open http://127.0.0.1:1080 to read it. Data directory defaults to `./maildata`, or set `$MAILCATCHER_DATA` / `--data-dir`.

## CLI reference

```bash
mailcatcher serve [--smtp-port 1025] [--http-port 1080] [--host 127.0.0.1] [--data-dir <dir>]
mailcatcher list [--data-dir <dir>] [--json]
mailcatcher show <id> [--data-dir <dir>] [--raw]
mailcatcher search <query> [--data-dir <dir>] [--json]
mailcatcher clear [--data-dir <dir>] [--yes]
mailcatcher export <id> <path> [--data-dir <dir>]
```

Exit codes: `0` success, `1` usage/runtime error, `2` message not found.

## Running the tests

```bash
dotnet test MailCatcher.sln
```

26 tests: MIME parsing (encoded-words, folding, nested multipart, quoted-printable, attachments), store round-trips and crash recovery, live SMTP sessions over Unix-domain sockets (envelope validation, dot-stuffing, oversize rejection), and the HTTP API end to end via TestServer.

## Tech stack

- **C# 12 / .NET 8** — no third-party runtime dependencies
- **Kestrel** (ASP.NET Core minimal APIs) for the inbox and REST API
- **xUnit** for tests; SMTP sessions run over Unix-domain sockets and the HTTP API via TestServer, so the whole suite runs anywhere, including sandboxes where TCP loopback is blocked

## Project layout

```
src/
  MailCatcher.Core/     # SMTP server, MIME parser, message store, search
  MailCatcher.Server/   # Kestrel inbox + REST API
  MailCatcher.Cli/      # serve / list / show / search / clear / export
tests/
  MailCatcher.Tests/    # xUnit: parser, store, SMTP sessions, HTTP API
```

## What it is not

- Not a relay: it accepts mail and keeps it. Nothing is forwarded, so it can never be abused to send spam.
- Not a TLS endpoint: there is no `STARTTLS` — it is a local development tool, and mail on loopback does not need transport encryption.
- Not a replacement for a real mailbox: no IMAP/POP3, no authentication, no spam filtering. It captures mail so you can inspect it, nothing more.

## License

MIT — see [LICENSE](LICENSE).
