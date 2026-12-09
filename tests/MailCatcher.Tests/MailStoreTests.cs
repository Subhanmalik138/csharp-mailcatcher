using System.Text;
using MailCatcher.Core;

namespace MailCatcher.Tests;

public sealed class MailStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mailcatcher-tests-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static byte[] Raw(string from, string subject, string body) =>
        Encoding.UTF8.GetBytes(
            $"From: {from}\r\nTo: bob@example.com\r\nSubject: {subject}\r\nContent-Type: text/plain\r\n\r\n{body}\r\n");

    [Fact]
    public void SaveListGetRoundTrip()
    {
        var store = new MailStore(_dir);
        var saved = store.Save(Raw("alice@example.com", "Hello", "Test body here"));
        Assert.Equal(1, store.Count);
        var listed = Assert.Single(store.List());
        Assert.Equal(saved.Id, listed.Id);
        Assert.Equal("Hello", listed.Subject);
        Assert.Equal("alice@example.com", listed.From);
        Assert.Contains("Test body", listed.Preview);

        var loaded = store.Get(saved.Id);
        Assert.NotNull(loaded);
        Assert.Contains("Test body here", loaded!.BodyText);
        Assert.NotNull(store.GetRaw(saved.Id));
    }

    [Fact]
    public void ListIsNewestFirst()
    {
        var store = new MailStore(_dir);
        var first = store.Save(Raw("a@example.com", "First", "one"));
        var second = store.Save(Raw("a@example.com", "Second", "two"));
        var list = store.List();
        Assert.Equal(second.Id, list[0].Id);
        Assert.Equal(first.Id, list[1].Id);
    }

    [Fact]
    public void SearchByFieldAndFreeText()
    {
        var store = new MailStore(_dir);
        store.Save(Raw("alice@example.com", "Invoice for March", "Please find the invoice attached"));
        store.Save(Raw("carol@example.com", "Lunch plans", "Tacos on Friday"));

        Assert.Single(store.Search("from:alice"));
        Assert.Single(store.Search("subject:invoice"));
        Assert.Single(store.Search("tacos"));
        Assert.Single(store.Search("alice invoice"));
        Assert.Empty(store.Search("alice tacos")); // AND semantics
        Assert.Empty(store.Search("from:nobody"));
    }

    [Fact]
    public void SearchHasAttachment()
    {
        var store = new MailStore(_dir);
        store.Save(Raw("a@example.com", "Plain", "no files"));
        var withFile = Encoding.UTF8.GetBytes(
            "From: a@example.com\r\nSubject: Files\r\nContent-Type: multipart/mixed; boundary=\"B\"\r\n\r\n" +
            "--B\r\nContent-Type: text/plain\r\n\r\nsee attached\r\n" +
            "--B\r\nContent-Type: application/pdf; name=\"x.pdf\"\r\nContent-Transfer-Encoding: base64\r\nContent-Disposition: attachment; filename=\"x.pdf\"\r\n\r\naGk=\r\n--B--\r\n");
        store.Save(withFile);

        var hits = store.Search("has:attachment");
        Assert.Single(hits);
        Assert.Equal("Files", hits[0].Subject);
    }

    [Fact]
    public void DeleteAndClear()
    {
        var store = new MailStore(_dir);
        var a = store.Save(Raw("a@example.com", "A", "a"));
        store.Save(Raw("a@example.com", "B", "b"));
        Assert.True(store.Delete(a.Id));
        Assert.False(store.Delete(a.Id));
        Assert.Equal(1, store.Count);
        Assert.Null(store.Get(a.Id));

        store.Clear();
        Assert.Equal(0, store.Count);
        Assert.Empty(store.List());
    }

    [Fact]
    public void IndexSurvivesNewStoreInstance()
    {
        var first = new MailStore(_dir);
        var saved = first.Save(Raw("a@example.com", "Persistent", "still here"));
        var second = new MailStore(_dir);
        Assert.Equal(1, second.Count);
        Assert.Equal(saved.Id, second.List()[0].Id);
    }

    [Fact]
    public void CorruptIndexIsRebuiltFromEmlFiles()
    {
        var store = new MailStore(_dir);
        var saved = store.Save(Raw("a@example.com", "Rebuild me", "body"));
        File.WriteAllText(Path.Combine(_dir, "index.json"), "{ not json !!!");
        var rebuilt = new MailStore(_dir);
        Assert.Equal(1, rebuilt.Count);
        Assert.Equal(saved.Id, rebuilt.List()[0].Id);
    }

    [Fact]
    public void ConcurrentSavesDoNotLoseMessages()
    {
        var store = new MailStore(_dir);
        Parallel.For(0, 20, i => store.Save(Raw($"s{i}@example.com", $"Msg {i}", $"body {i}")));
        Assert.Equal(20, store.Count);
        Assert.Equal(20, store.List().Select(e => e.Id).Distinct().Count());
    }

    [Fact]
    public void SearchQueryParsing()
    {
        var tokens = SearchQuery.Parse("from:alice hello has:attachment subject:hi");
        Assert.Equal(4, tokens.Count);
        Assert.Equal(("from", "alice"), (tokens[0].Field, tokens[0].Value));
        Assert.Equal((null, "hello"), (tokens[1].Field, tokens[1].Value));
        Assert.Equal(("has", "attachment"), (tokens[2].Field, tokens[2].Value));
        Assert.Equal(("subject", "hi"), (tokens[3].Field, tokens[3].Value));
    }
}
