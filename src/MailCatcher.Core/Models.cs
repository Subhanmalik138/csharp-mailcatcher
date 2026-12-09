namespace MailCatcher.Core;

/// <summary>A decoded attachment carried by a captured message.</summary>
public sealed class AttachmentInfo
{
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public required long SizeBytes { get; init; }
    /// <summary>SHA-256 of the decoded attachment bytes, lowercase hex.</summary>
    public required string Sha256 { get; init; }
    /// <summary>Index of the part inside the MIME tree, used by the API to fetch the bytes.</summary>
    public required int PartIndex { get; init; }
}

/// <summary>A single captured email message.</summary>
public sealed class MailMessage
{
    /// <summary>Unique id, e.g. <c>20261209193000-a1b2c3d4</c>. Sortable by arrival time.</summary>
    public required string Id { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
    public required string From { get; init; }
    public required List<string> To { get; init; }
    public required List<string> Cc { get; init; }
    public required string Subject { get; init; }
    /// <summary>All headers, first value wins, case-insensitive names.</summary>
    public required Dictionary<string, string> Headers { get; init; }
    public string BodyText { get; init; } = "";
    public string BodyHtml { get; init; } = "";
    public List<AttachmentInfo> Attachments { get; init; } = new();
    /// <summary>Raw message size in bytes, as received over SMTP.</summary>
    public required long SizeBytes { get; init; }

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>First 200 characters of the plain-text body, for list views.</summary>
    public string Preview => BodyText.Length <= 200 ? BodyText : BodyText[..200];
}

/// <summary>Lightweight index entry kept in <c>index.json</c> so listing never parses .eml files.</summary>
public sealed class MailIndexEntry
{
    public required string Id { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
    public required string From { get; init; }
    public required List<string> To { get; init; }
    public required string Subject { get; init; }
    public required long SizeBytes { get; init; }
    public required int AttachmentCount { get; init; }
    public required string Preview { get; init; }
}
