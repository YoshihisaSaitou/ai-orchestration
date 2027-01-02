namespace AiOrchestration.Presentation;

public sealed record WebReferenceLink(int Start, Uri Destination)
{
    // RagEvidence appends a final heading followed by [Wn] title / URL pairs.
    // Keep offsets in the original text so selection and copying preserve line endings.
    public static IReadOnlyList<WebReferenceLink> Find(ChatMessageItemViewModel message)
    {
        if (!message.HasWebSearch) return [];

        const string heading = "\nWeb検索の参照先（";
        var body = message.Content;
        var start = body.LastIndexOf(heading, StringComparison.Ordinal);
        if (start < 0) return [];
        var lines = body[(start + 1)..].TrimEnd('\r', '\n').Split('\n', 8);
        if (lines.Length is not (3 or 5 or 7) ||
            !lines[0].TrimEnd('\r').EndsWith(" UTC 取得・内容は未検証）", StringComparison.Ordinal))
            return [];

        var links = new List<WebReferenceLink>();
        var offset = start + 1 + lines[0].Length + 1;
        for (var i = 1; i < lines.Length; i += 2)
        {
            if (!lines[i].StartsWith($"[W{i / 2 + 1}] ", StringComparison.Ordinal)) return [];
            offset += lines[i].Length + 1;
            var url = lines[i + 1].TrimEnd('\r');
            if (TryGetDestination(url) is { } destination)
                links.Add(new(offset, destination));
            offset += lines[i + 1].Length + 1;
        }
        return links;
    }

    private static Uri? TryGetDestination(string url)
    {
        if (url.Length > 1024 || url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.HostNameType != UriHostNameType.Dns || uri.IsLoopback)
            return null;

        var host = uri.IdnHost.TrimEnd('.');
        if (!host.Contains('.') || host is "home.arpa" ||
            new[] { ".local", ".localhost", ".internal", ".home.arpa", ".onion" }
                .Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            return null;
        return uri;
    }
}
