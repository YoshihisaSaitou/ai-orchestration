using System.Security.Cryptography;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Infrastructure.Rag;

// Keep only placement metadata and captions. Render one picture at a time while its document is open.
internal sealed class DocumentVisuals(string modelId, Func<byte[], int, int, Task<string>> describe)
{
    private readonly List<(string Location, Picture Image)> _items = [];

    internal sealed class Picture(Func<CancellationToken, Task<byte[]>> render)
    {
        public Task<byte[]> RenderAsync(CancellationToken token) => render(token);
        public string? Caption { get; set; }
    }

    public void Add(string location, Picture image)
    {
        if (_items.Count >= 64)
            throw new RagException("RAG_DOCUMENT_LIMIT", "AI 解析する図は 1 文書 64 点までです。文書を分割してください。");
        _items.Add((location, image));
    }

    public async Task AnalyzeAsync(Action<DocumentExtractor.Block> add, CancellationToken token)
    {
        var captions = new Dictionary<string, string>();
        for (int i = 0; i < _items.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (location, image) = _items[i];
            image.Caption ??= await CaptionAsync(image, i);
            var label = $"{RagHitV1.VisionLabel} {modelId[..Math.Min(12, modelId.Length)]}";
            if (location != "") label += $" · {location} · 図 {i + 1}";
            add(new(image.Caption, label, null));
        }

        async Task<string> CaptionAsync(Picture image, int index)
        {
            var jpeg = await image.RenderAsync(token);
            var key = Convert.ToHexString(SHA256.HashData(jpeg));
            if (captions.TryGetValue(key, out var cached)) return cached;
            token.ThrowIfCancellationRequested();
            var text = await describe(jpeg, index, _items.Count);
            if (string.IsNullOrWhiteSpace(text) || text.Length > 4000 || text.Contains('\0'))
                throw RagException.VisionOutput();
            return captions[key] = text.Trim();
        }
    }
}
