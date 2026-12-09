using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MailCatcher.Core;

/// <summary>Result of parsing one raw message.</summary>
public sealed class ParsedMessage
{
    public required string From { get; init; }
    public required List<string> To { get; init; }
    public required List<string> Cc { get; init; }
    public required string Subject { get; init; }
    public required Dictionary<string, string> Headers { get; init; }
    public string BodyText { get; set; } = "";
    public string BodyHtml { get; set; } = "";
    public List<AttachmentInfo> Attachments { get; init; } = new();
    /// <summary>Decoded attachment bytes, keyed by part index.</summary>
    public Dictionary<int, byte[]> AttachmentBytes { get; init; } = new();
}

/// <summary>
/// Hand-rolled MIME parser (RFC 5322 / 2045 / 2047). No dependencies:
/// header unfolding, encoded-words, multipart trees, base64 and
/// quoted-printable bodies, attachment inventory with SHA-256.
/// </summary>
public static class MimeParser
{
    private static readonly Regex EncodedWord = new(
        @"=\?([^?]+)\?([BbQq])\?([^?]*)\?=", RegexOptions.Compiled);

    private static readonly Regex AddressAngle = new(@"<([^<>]+)>", RegexOptions.Compiled);

    public static ParsedMessage Parse(byte[] raw)
    {
        // Latin-1 round-trips every byte, so header parsing never corrupts data.
        var text = Encoding.Latin1.GetString(raw);
        var (head, body) = SplitHeadBody(text);
        var headers = ParseHeaders(head);

        var from = FirstAddress(GetHeader(headers, "From"));
        var to = AllAddresses(GetHeader(headers, "To"));
        var cc = AllAddresses(GetHeader(headers, "Cc"));
        var subject = DecodeEncodedWords(GetHeader(headers, "Subject"));

        var result = new ParsedMessage
        {
            From = from,
            To = to,
            Cc = cc,
            Subject = subject,
            Headers = headers.ToDictionary(
                h => h.Key, h => DecodeEncodedWords(h.Value),
                StringComparer.OrdinalIgnoreCase),
        };

        var root = ParsePart(body,
            GetHeader(headers, "Content-Type"),
            GetHeader(headers, "Content-Transfer-Encoding"),
            GetHeader(headers, "Content-Disposition"));
        CollectParts(root, result);
        return result;
    }

    /// <summary>Re-parse just to extract one attachment's decoded bytes.</summary>
    public static byte[]? ExtractAttachment(byte[] raw, int partIndex)
    {
        var parsed = Parse(raw);
        return parsed.AttachmentBytes.TryGetValue(partIndex, out var bytes) ? bytes : null;
    }

    // ----- structure -----

    private sealed class Part
    {
        public required string ContentType { get; init; }
        public string ContentDisposition { get; init; } = "";
        public string FileName { get; init; } = "";
        public required byte[] Data { get; init; }
        public List<Part> Children { get; init; } = new();
    }

    private static void CollectParts(Part part, ParsedMessage result)
    {
        if (part.Children.Count > 0)
        {
            foreach (var child in part.Children) CollectParts(child, result);
            return;
        }

        var type = part.ContentType;
        if (type.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase))
        {
            if (result.BodyText.Length == 0) result.BodyText = DecodeText(part.Data);
        }
        else if (type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            if (result.BodyHtml.Length == 0) result.BodyHtml = DecodeText(part.Data);
        }
        else if (IsAttachment(part))
        {
            var index = result.Attachments.Count;
            var name = part.FileName.Length > 0 ? part.FileName : "attachment-" + (index + 1);
            result.Attachments.Add(new AttachmentInfo
            {
                FileName = name,
                ContentType = type,
                SizeBytes = part.Data.LongLength,
                Sha256 = Convert.ToHexString(SHA256.HashData(part.Data)).ToLowerInvariant(),
                PartIndex = index,
            });
            result.AttachmentBytes[index] = part.Data;
        }
    }

    private static bool IsAttachment(Part part) =>
        part.ContentDisposition.StartsWith("attachment", StringComparison.OrdinalIgnoreCase)
        || part.FileName.Length > 0
        || (!part.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            && !part.ContentType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase));

    private static Part ParsePart(string rawText, string contentTypeHeader, string encodingHeader, string dispositionHeader)
    {
        var contentType = ParseContentType(contentTypeHeader);
        var mediaType = contentType.MainValue;
        if (mediaType.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)
            && contentType.Parameters.TryGetValue("boundary", out var boundary))
        {
            var children = SplitMultipart(rawText, boundary)
                .Select(chunk =>
                {
                    var (h, b) = SplitHeadBody(chunk);
                    var headers = ParseHeaders(h);
                    return ParsePart(b, GetHeader(headers, "Content-Type"),
                        GetHeader(headers, "Content-Transfer-Encoding"),
                        GetHeader(headers, "Content-Disposition"));
                })
                .ToList();
            return new Part { ContentType = mediaType, Data = Array.Empty<byte>(), Children = children };
        }

        var decoded = DecodeBody(rawText, encodingHeader);
        var disposition = ParseHeaderValue(dispositionHeader);
        var fileName = disposition.Parameters.TryGetValue("filename", out var f) ? f
            : contentType.Parameters.TryGetValue("name", out var n) ? n : "";
        return new Part
        {
            ContentType = mediaType,
            ContentDisposition = disposition.MainValue,
            FileName = fileName,
            Data = decoded,
        };
    }

    private static string DecodeText(byte[] data)
    {
        // Bodies are decoded as UTF-8 with a Latin-1 fallback; both are lossless
        // enough for a dev inbox, and the raw .eml is always one click away.
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(data);
        }
    }

    // ----- headers -----

    private static (string Head, string Body) SplitHeadBody(string text)
    {
        var idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (idx >= 0) return (text[..idx], text[(idx + 4)..]);
        idx = text.IndexOf("\n\n", StringComparison.Ordinal);
        return idx >= 0 ? (text[..idx], text[(idx + 2)..]) : (text, "");
    }

    private static Dictionary<string, string> ParseHeaders(string head)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? current = null;
        foreach (var line in head.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0) continue;
            if ((trimmed[0] is ' ' or '\t') && current is not null)
            {
                headers[current] += " " + trimmed.Trim();
                continue;
            }
            var colon = trimmed.IndexOf(':');
            if (colon <= 0) continue;
            current = trimmed[..colon].Trim();
            var value = trimmed[(colon + 1)..].Trim();
            if (!headers.ContainsKey(current)) headers[current] = value;
        }
        return headers;
    }

    private static string GetHeader(Dictionary<string, string> headers, string name) =>
        headers.TryGetValue(name, out var value) ? value : "";

    // ----- encoded words (RFC 2047) -----

    public static string DecodeEncodedWords(string value) =>
        EncodedWord.Replace(value, m =>
        {
            var charset = m.Groups[1].Value;
            var encoding = m.Groups[2].Value;
            var text = m.Groups[3].Value;
            try
            {
                var bytes = encoding.Equals("B", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromBase64String(text)
                    : DecodeQuotedPrintableAscii(text.Replace('_', ' '));
                var enc = Encoding.GetEncoding(charset);
                return enc.GetString(bytes);
            }
            catch
            {
                return m.Value; // leave undecodable words untouched
            }
        });

    // ----- addresses -----

    private static string FirstAddress(string header)
    {
        var match = AddressAngle.Match(header);
        if (match.Success) return match.Groups[1].Value.Trim();
        var bare = header.Split(',')[0].Trim().Trim('"');
        return bare;
    }

    private static List<string> AllAddresses(string header)
    {
        if (string.IsNullOrWhiteSpace(header)) return new List<string>();
        var found = AddressAngle.Matches(header).Select(m => m.Groups[1].Value.Trim()).ToList();
        if (found.Count > 0) return found;
        return header.Split(',').Select(a => a.Trim().Trim('"'))
            .Where(a => a.Length > 0).ToList();
    }

    // ----- structured header values (e.g. Content-Type, Content-Disposition) -----

    private sealed record HeaderValue(string MainValue, Dictionary<string, string> Parameters);

    /// <summary>Splits <c>text/plain; charset=utf-8</c> into its main value and parameters.</summary>
    private static HeaderValue ParseHeaderValue(string header)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(header))
            return new HeaderValue("", parameters);

        var parts = SplitSemicolons(header);
        var main = parts[0].Trim().ToLowerInvariant();
        foreach (var part in parts.Skip(1))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim().ToLowerInvariant();
            var val = part[(eq + 1)..].Trim().Trim('"');
            parameters[key] = val;
        }
        return new HeaderValue(main, parameters);
    }

    private static HeaderValue ParseContentType(string header)
    {
        var parsed = ParseHeaderValue(header);
        var mediaType = parsed.MainValue.Length == 0 ? "text/plain" : parsed.MainValue;
        return new HeaderValue(mediaType, parsed.Parameters);
    }

    private static List<string> SplitSemicolons(string header)
    {
        // Quoted strings may contain ';' — split only outside quotes.
        var parts = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var c in header)
        {
            if (c == '"') inQuotes = !inQuotes;
            if (c == ';' && !inQuotes) { parts.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }
        parts.Add(current.ToString());
        return parts;
    }

    // ----- multipart -----

    private static List<string> SplitMultipart(string body, string boundary)
    {
        var chunks = new List<string>();
        var delimiter = "--" + boundary;
        var lines = body.Split('\n');
        StringBuilder? current = null;
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line == delimiter || line == delimiter + "--")
            {
                if (current is not null) { chunks.Add(current.ToString()); current = null; }
                if (line == delimiter + "--") break;
                current = new StringBuilder();
                continue;
            }
            current?.AppendLine(line);
        }
        if (current is not null) chunks.Add(current.ToString());
        return chunks;
    }

    // ----- transfer encodings -----

    private static byte[] DecodeBody(string text, string encodingHeader)
    {
        var encoding = encodingHeader.Trim().ToLowerInvariant();
        return encoding switch
        {
            "base64" => DecodeBase64Lenient(text),
            "quoted-printable" => DecodeQuotedPrintable(text),
            _ => Encoding.Latin1.GetBytes(text),
        };
    }

    private static byte[] DecodeBase64Lenient(string text)
    {
        var clean = new string(text.Where(c => char.IsLetterOrDigit(c) || c is '+' or '/' or '=').ToArray());
        try { return Convert.FromBase64String(clean); }
        catch { return Encoding.Latin1.GetBytes(text); }
    }

    private static byte[] DecodeQuotedPrintable(string text)
    {
        var bytes = new List<byte>();
        var latin1 = Encoding.Latin1.GetBytes(text);
        for (var i = 0; i < latin1.Length; i++)
        {
            var b = latin1[i];
            if (b == (byte)'=')
            {
                if (i + 1 < latin1.Length && latin1[i + 1] == (byte)'\r' && i + 2 < latin1.Length && latin1[i + 2] == (byte)'\n')
                {
                    i += 2; // soft line break
                }
                else if (i + 1 < latin1.Length && latin1[i + 1] == (byte)'\n')
                {
                    i += 1; // soft line break (LF only)
                }
                else if (i + 2 < latin1.Length && IsHex(latin1[i + 1]) && IsHex(latin1[i + 2]))
                {
                    bytes.Add(Convert.ToByte(Encoding.ASCII.GetString(latin1, i + 1, 2), 16));
                    i += 2;
                }
                else
                {
                    bytes.Add(b); // stray '=', keep literally
                }
            }
            else bytes.Add(b);
        }
        return bytes.ToArray();
    }

    private static byte[] DecodeQuotedPrintableAscii(string text) => DecodeQuotedPrintable(text);

    private static bool IsHex(byte b) =>
        b is >= (byte)'0' and <= (byte)'9' or >= (byte)'A' and <= (byte)'F' or >= (byte)'a' and <= (byte)'f';
}
