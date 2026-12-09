using System.Text.Json;

namespace MailCatcher.Core;

/// <summary>
/// Durable message store backed by one raw <c>.eml</c> file per message plus a
/// single <c>index.json</c> for fast listing. Writes are atomic (temp file +
/// move) and serialised by a lock, so a crash mid-write can never corrupt the
/// index or leave a half-written message behind.
/// </summary>
public sealed class MailStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly string _dataDir;
    private readonly string _messagesDir;
    private readonly string _indexPath;
    private readonly object _gate = new();
    private List<MailIndexEntry> _index;

    public MailStore(string dataDir)
    {
        _dataDir = Path.GetFullPath(dataDir);
        _messagesDir = Path.Combine(_dataDir, "messages");
        _indexPath = Path.Combine(_dataDir, "index.json");
        Directory.CreateDirectory(_messagesDir);
        _index = LoadIndex();
    }

    public string DataDir => _dataDir;
    public int Count { get { lock (_gate) return _index.Count; } }

    /// <summary>
    /// Parse, store and index one raw message. Returns the stored message.
    /// When the SMTP envelope recipients are known, pass them in: the inbox
    /// shows who the mail was actually sent to, which is what matters for
    /// BCC — BCC recipients never appear in the headers.
    /// </summary>
    public MailMessage Save(byte[] raw, List<string>? envelopeRecipients = null)
    {
        var parsed = MimeParser.Parse(raw);
        var id = NewId();
        var message = new MailMessage
        {
            Id = id,
            ReceivedAt = DateTimeOffset.UtcNow,
            From = parsed.From,
            To = envelopeRecipients ?? parsed.To,
            Cc = parsed.Cc,
            Subject = parsed.Subject,
            Headers = parsed.Headers,
            BodyText = parsed.BodyText,
            BodyHtml = parsed.BodyHtml,
            Attachments = parsed.Attachments,
            SizeBytes = raw.LongLength,
        };

        lock (_gate)
        {
            // Raw bytes first: if the process dies here, the index is untouched
            // and the orphaned .eml is simply never listed.
            WriteAtomic(Path.Combine(_messagesDir, id + ".eml"), raw);
            _index.Insert(0, ToEntry(message));
            WriteAtomic(_indexPath, JsonSerializer.SerializeToUtf8Bytes(_index, Json));
        }
        return message;
    }

    /// <summary>Newest first, from the index only — no .eml parsing.</summary>
    public IReadOnlyList<MailIndexEntry> List()
    {
        lock (_gate) return _index.ToList();
    }

    public MailMessage? Get(string id)
    {
        var raw = GetRaw(id);
        if (raw is null) return null;
        var parsed = MimeParser.Parse(raw);
        var entry = List().FirstOrDefault(e => e.Id == id);
        return new MailMessage
        {
            Id = id,
            ReceivedAt = entry?.ReceivedAt ?? DateTimeOffset.UtcNow,
            From = parsed.From,
            // The index holds the envelope recipients (BCC-correct); the raw
            // headers only know what the sender chose to disclose.
            To = entry?.To ?? parsed.To,
            Cc = parsed.Cc,
            Subject = parsed.Subject,
            Headers = parsed.Headers,
            BodyText = parsed.BodyText,
            BodyHtml = parsed.BodyHtml,
            Attachments = parsed.Attachments,
            SizeBytes = raw.LongLength,
        };
    }

    public byte[]? GetRaw(string id)
    {
        var path = Path.Combine(_messagesDir, SafeId(id) + ".eml");
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>Decoded attachment bytes for <paramref name="partIndex"/> (see <see cref="AttachmentInfo.PartIndex"/>).</summary>
    public (byte[] Bytes, AttachmentInfo Info)? GetAttachment(string id, int partIndex)
    {
        var message = Get(id);
        var info = message?.Attachments.FirstOrDefault(a => a.PartIndex == partIndex);
        if (message is null || info is null) return null;
        var bytes = MimeParser.ExtractAttachment(GetRaw(id)!, partIndex);
        return bytes is null ? null : (bytes, info);
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            var entry = _index.FirstOrDefault(e => e.Id == id);
            if (entry is null) return false;
            _index.Remove(entry);
            WriteAtomic(_indexPath, JsonSerializer.SerializeToUtf8Bytes(_index, Json));
            var path = Path.Combine(_messagesDir, SafeId(id) + ".eml");
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _index.Clear();
            WriteAtomic(_indexPath, JsonSerializer.SerializeToUtf8Bytes(_index, Json));
            foreach (var file in Directory.EnumerateFiles(_messagesDir, "*.eml"))
                File.Delete(file);
        }
    }

    /// <summary>
    /// Field-aware search. Tokens: free text (subject/from/to/preview/body),
    /// <c>from:alice</c>, <c>to:bob</c>, <c>subject:hello</c>,
    /// <c>has:attachment</c>. All tokens must match (AND).
    /// </summary>
    public IReadOnlyList<MailIndexEntry> Search(string query)
    {
        var tokens = SearchQuery.Parse(query);
        lock (_gate)
        {
            return _index.Where(e => tokens.All(t => Matches(e, t))).ToList();
        }
    }

    private bool Matches(MailIndexEntry entry, SearchToken token)
    {
        var haystack = token.Field switch
        {
            "from" => entry.From,
            "to" => string.Join(" ", entry.To),
            "subject" => entry.Subject,
            _ => entry.Subject + " " + entry.From + " " + string.Join(" ", entry.To) + " " + entry.Preview,
        };
        if (token.Field == "has")
            return token.Value == "attachment" ? entry.AttachmentCount > 0 : false;
        if (haystack.Contains(token.Value, StringComparison.OrdinalIgnoreCase)) return true;
        // Free-text tokens also match the full body, not just the preview.
        if (token.Field is null)
        {
            var raw = GetRaw(entry.Id);
            if (raw is not null && MimeParser.Parse(raw).BodyText.Contains(token.Value, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private List<MailIndexEntry> LoadIndex()
    {
        if (!File.Exists(_indexPath)) return new List<MailIndexEntry>();
        try
        {
            return JsonSerializer.Deserialize<List<MailIndexEntry>>(File.ReadAllBytes(_indexPath), Json)
                   ?? new List<MailIndexEntry>();
        }
        catch (JsonException)
        {
            // Torn write from a previous crash: rebuild the index from the .eml files.
            var rebuilt = new List<MailIndexEntry>();
            foreach (var file in Directory.EnumerateFiles(_messagesDir, "*.eml").OrderByDescending(f => f))
            {
                try
                {
                    var parsed = MimeParser.Parse(File.ReadAllBytes(file));
                    var id = Path.GetFileNameWithoutExtension(file);
                    rebuilt.Add(new MailIndexEntry
                    {
                        Id = id,
                        ReceivedAt = File.GetCreationTimeUtc(file),
                        From = parsed.From,
                        To = parsed.To,
                        Subject = parsed.Subject,
                        SizeBytes = new FileInfo(file).Length,
                        AttachmentCount = parsed.Attachments.Count,
                        Preview = parsed.BodyText.Length <= 200 ? parsed.BodyText : parsed.BodyText[..200],
                    });
                }
                catch { /* skip one corrupt message rather than losing the whole inbox */ }
            }
            WriteAtomic(_indexPath, JsonSerializer.SerializeToUtf8Bytes(rebuilt, Json));
            return rebuilt;
        }
    }

    private static MailIndexEntry ToEntry(MailMessage m) => new()
    {
        Id = m.Id,
        ReceivedAt = m.ReceivedAt,
        From = m.From,
        To = m.To,
        Subject = m.Subject,
        SizeBytes = m.SizeBytes,
        AttachmentCount = m.Attachments.Count,
        Preview = m.Preview,
    };

    private static string NewId() =>
        DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];

    private static string SafeId(string id) =>
        new string(id.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>A single parsed search token: optional field + value.</summary>
public sealed record SearchToken(string? Field, string Value);

/// <summary>Parses <c>from:alice hello has:attachment</c> style queries.</summary>
public static class SearchQuery
{
    public static List<SearchToken> Parse(string query)
    {
        var tokens = new List<SearchToken>();
        foreach (var raw in query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = raw.IndexOf(':');
            if (colon > 0 && raw[..colon] is "from" or "to" or "subject" or "has")
                tokens.Add(new SearchToken(raw[..colon].ToLowerInvariant(), raw[(colon + 1)..]));
            else
                tokens.Add(new SearchToken(null, raw));
        }
        return tokens;
    }
}
