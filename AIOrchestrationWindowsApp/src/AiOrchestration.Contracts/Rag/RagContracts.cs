namespace AiOrchestration.Contracts.Rag;

public sealed record RagModelV1(string Id, string Name);
public sealed record RagSelectionV1(string Mode, string[] SourceIds, string ProfileId);
public sealed record RagImportV1(string ChatId, string Name, string Text, string ProfileId, string JobId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Document { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? VisionModelId { get; init; }
}
public sealed record RagUploadV1(string ChatId, string Name, string ProfileId, string JobId,
    string? VisionModelId, string? SourceId, int Capacity);

public sealed record RagJobV1(string JobId, string State, int Completed, int Total);
public sealed record RagSourceV1(string Id, string Name, long Version, string Hash, string ProfileId, int Chunks)
{
    public string? VisionModelId { get; init; }
}
public sealed record RagLibraryV1(RagSourceV1[] Sources, RagModelV1[] Models, bool Degraded)
{
    public RagModelV1[] VisionModels { get; init; } = [];
}
public sealed record RagQueryV1(string ChatId, string Query, string[] SourceIds, string ProfileId, int TopK = 5);
public sealed record RagHitV1(string ChunkId, string SourceId, string Name, long Version, string Hash,
    string ChunkHash, string Locator, string Text, double Score, DateTimeOffset RetrievedAt)
{
    public const string VisionLabel = "画像（AI解析・未確認）";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsVision => Locator.StartsWith(VisionLabel, StringComparison.Ordinal);
}
public sealed record WebSourceV1(string Title, string Url, string Excerpt, string Hash, string? Published);
public sealed record WebEvidenceV1(string Provider, string QueryHash, DateTimeOffset RetrievedAt,
    long DurationMs, WebSourceV1[] Sources);

public sealed record RagContextV1(string Mode, RagHitV1[] Hits)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WebEvidenceV1? Web { get; init; }
}
