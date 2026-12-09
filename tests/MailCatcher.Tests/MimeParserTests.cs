using System.Text;
using MailCatcher.Core;

namespace MailCatcher.Tests;

public sealed class MimeParserTests
{
    private static byte[] Raw(string text) => Encoding.UTF8.GetBytes(text.Replace("\n", "\r\n"));

    [Fact]
    public void ParsesSimplePlainMessage()
    {
        var raw = Raw("""
            From: Alice <alice@example.com>
            To: bob@example.com
            Subject: Hello there
            Content-Type: text/plain; charset=utf-8

            Hi Bob, this is a test.
            """);
        var msg = MimeParser.Parse(raw);
        Assert.Equal("alice@example.com", msg.From);
        Assert.Equal(new[] { "bob@example.com" }, msg.To);
        Assert.Equal("Hello there", msg.Subject);
        Assert.Contains("Hi Bob", msg.BodyText);
        Assert.Empty(msg.Attachments);
    }

    [Fact]
    public void UnfoldsFoldedHeaders()
    {
        var raw = Raw("""
            From: alice@example.com
            Subject: a very long
             subject that wraps
             across lines

            Body.
            """);
        Assert.Equal("a very long subject that wraps across lines", MimeParser.Parse(raw).Subject);
    }

    [Fact]
    public void DecodesBase64EncodedWordSubject()
    {
        // "Hello world" in UTF-8 base64
        var raw = Raw("""
            From: alice@example.com
            Subject: =?UTF-8?B?SGVsbG8gd29ybGQ=?=

            Body.
            """);
        Assert.Equal("Hello world", MimeParser.Parse(raw).Subject);
    }

    [Fact]
    public void DecodesQuotedPrintableEncodedWordSubject()
    {
        // "Café" — é is =C3=A9 in UTF-8 quoted-printable
        var raw = Raw("""
            From: alice@example.com
            Subject: =?UTF-8?Q?Caf=C3=A9?=

            Body.
            """);
        Assert.Equal("Café", MimeParser.Parse(raw).Subject);
    }

    [Fact]
    public void ParsesMultipartWithTextHtmlAndAttachment()
    {
        var raw = Raw("""
            From: alice@example.com
            To: bob@example.com
            Subject: With files
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary="BOUNDARY"

            --BOUNDARY
            Content-Type: text/plain; charset=utf-8

            Plain part.
            --BOUNDARY
            Content-Type: text/html; charset=utf-8

            <p>HTML part.</p>
            --BOUNDARY
            Content-Type: application/pdf; name="report.pdf"
            Content-Transfer-Encoding: base64
            Content-Disposition: attachment; filename="report.pdf"

            aGVsbG8=
            --BOUNDARY--
            """);
        var msg = MimeParser.Parse(raw);
        Assert.Contains("Plain part", msg.BodyText);
        Assert.Contains("HTML part", msg.BodyHtml);
        var att = Assert.Single(msg.Attachments);
        Assert.Equal("report.pdf", att.FileName);
        Assert.Equal("application/pdf", att.ContentType);
        Assert.Equal(5, att.SizeBytes); // "hello"
        Assert.Equal("hello", Encoding.UTF8.GetString(MimeParser.ExtractAttachment(raw, 0)!));
    }

    [Fact]
    public void DecodesQuotedPrintableBody()
    {
        var raw = Raw("""
            From: alice@example.com
            Subject: QP
            Content-Type: text/plain; charset=utf-8
            Content-Transfer-Encoding: quoted-printable

            Caf=C3=A9 and a soft=
            line break.
            """);
        var body = MimeParser.Parse(raw).BodyText;
        Assert.Contains("Café", body);
        Assert.Contains("softline break", body);
    }

    [Fact]
    public void ParsesNestedMultipartAlternative()
    {
        var raw = Raw("""
            From: alice@example.com
            Subject: Nested
            Content-Type: multipart/mixed; boundary="OUTER"

            --OUTER
            Content-Type: multipart/alternative; boundary="INNER"

            --INNER
            Content-Type: text/plain

            Inner plain.
            --INNER
            Content-Type: text/html

            <b>Inner html.</b>
            --INNER--
            --OUTER--
            """);
        var msg = MimeParser.Parse(raw);
        Assert.Contains("Inner plain", msg.BodyText);
        Assert.Contains("Inner html", msg.BodyHtml);
    }

    [Fact]
    public void MissingHeadersYieldEmptyFields()
    {
        var msg = MimeParser.Parse(Raw("Just a body, no headers at all.\n"));
        Assert.Equal("", msg.From);
        Assert.Equal("", msg.Subject);
        Assert.Empty(msg.To);
    }

    [Fact]
    public void AttachmentWithoutFilenameGetsFallbackName()
    {
        var raw = Raw("""
            From: alice@example.com
            Content-Type: multipart/mixed; boundary="B"

            --B
            Content-Type: application/octet-stream
            Content-Transfer-Encoding: base64

            AAEC
            --B--
            """);
        var att = Assert.Single(MimeParser.Parse(raw).Attachments);
        Assert.StartsWith("attachment-", att.FileName);
        Assert.Equal(3, att.SizeBytes);
        Assert.Equal(64, att.Sha256.Length);
    }
}
