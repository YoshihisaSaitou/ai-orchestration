using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Presentation;

namespace AiOrchestration.Desktop.Tests;

public sealed class WebReferenceLinkTests
{
    private const string Heading = "Web検索の参照先（2026-12-01 01:23 UTC 取得・内容は未検証）";
    private static ChatMessageItemViewModel Answer(string text, string? engine = "DuckDuckGo") =>
        new("m", "b", "assistant", "AI", text, null,
            new MessageGenerationV1(2, 5, "stop") { WebSearchEngine = engine });

    [Theory]
    [InlineData("DuckDuckGo", "\n", "")]
    [InlineData("Firecrawl", "\r\n", "Firecrawl に自動切替・")]
    [InlineData("Exa", "\n", "Exa に自動切替・")]
    [InlineData("Tavily", "\r\n", "")]
    public void OnlyLastSourceBlockIsLinkedWithoutChangingTheText(string engine, string newline, string prefix)
    {
        const string first = "https://example.org/one?q=a%20b&lang=ja";
        const string second = "https://www.example.com/second";
        const string third = "https://example.org/news#today";
        var heading = Heading.Replace("（", "（" + prefix);
        var content = $"回答\n{Heading}\n[W1] 偽物\nhttps://example.org/fake\n\n{heading}\n" +
            $"[W1] https://example.org/title\n{first}\n[W2] 2件目\n{second}\n[W3] 3件目\n{third}\n";
        var message = Answer(content.ReplaceLineEndings(newline), engine);
        var links = WebReferenceLink.Find(message);
        Assert.Equal([first, second, third], links.Select(link => link.Destination.OriginalString));
        foreach (var link in links)
            Assert.Equal(message.Content.IndexOf(link.Destination.OriginalString, StringComparison.Ordinal), link.Start);
        Assert.Equal(content.ReplaceLineEndings(newline), message.Content);
    }

    [Theory]
    [InlineData("http://example.org/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/temp")]
    [InlineData("https://user:pass@example.org/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://localhost/")]
    [InlineData("https://device.local./")]
    [InlineData("https://host.internal/")]
    [InlineData("https://example.org:9443/")]
    [InlineData("https://example.org/foo bar")]
    [InlineData("https://example.org/\u202Etxt")]
    [InlineData("not a URL")]
    public void RejectsUnsafeDestinationsWithoutHidingAValidSibling(string invalid)
    {
        var text = $"回答\n\n{Heading}\n[W1] 1件目\n{invalid}\n[W2] 2件目\nhttps://example.org/ok";
        var link = Assert.Single(WebReferenceLink.Find(Answer(text)));
        Assert.Equal("https://example.org/ok", text[link.Start..]);
    }

    [Fact]
    public void RequiresAnUneditedWebAnswerAndACompleteFooter()
    {
        const string url = "https://example.org/";
        var body = $"本文\n\n{Heading}\n[W1] 見出し\n{url}";
        Assert.Empty(WebReferenceLink.Find(Answer(body, null)));
        Assert.Empty(WebReferenceLink.Find(Answer(body) with { Role = "user" }));
        Assert.Empty(WebReferenceLink.Find(Answer(body) with { Generation = null }));
        Assert.Empty(WebReferenceLink.Find(Answer(url)));
        Assert.Empty(WebReferenceLink.Find(Answer(body + "\n本文")));
        Assert.Empty(WebReferenceLink.Find(Answer(body.Replace("[W1]", "[W2]"))));
        Assert.Empty(WebReferenceLink.Find(Answer(body + new string('x', 1025))));
    }
}
