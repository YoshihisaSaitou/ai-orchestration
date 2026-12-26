using System.Security.Cryptography;
using System.Text;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Application.Rag;

public sealed record RagPiece(string Text, string Locator, string Terms, string Hash);
public sealed record RagVector(string Hash, float[] Vector);
public sealed record RagCandidate(RagHitV1 Hit, double Similarity, int? KeywordRank);
public sealed record RagSnapshot(string Mode, string ProfileId, string[] SourceIds, string[] ChunkIds, DateTimeOffset RetrievedAt);

public interface IRagStorage
{
    Task<string> ScopeAsync(string chatId, CancellationToken token);
    Task<(RagSourceV1[] Sources, bool Degraded)> ListAsync(string project, CancellationToken token);
    Task<HashSet<string>> PrepareVectorsAsync(string project, RagImportV1 input, string? source, CancellationToken token);
    Task StageVectorsAsync(string project, RagImportV1 input, IReadOnlyList<RagVector> vectors, CancellationToken token);
    Task<RagSourceV1> SaveAsync(string project, RagImportV1 input, string? id, long version, string hash, RagPiece[] pieces, CancellationToken token);
    Task DeleteAsync(string project, string id, long version, CancellationToken token);
    Task RebuildAsync(CancellationToken token);
    Task ValidateSearchAsync(string project, RagQueryV1 query, CancellationToken token);
    IAsyncEnumerable<RagCandidate> FindAsync(string project, RagQueryV1 query, string match, float[] queryVector,
        DateTimeOffset now, CancellationToken token, bool strict = false);
    Task<RagContextV1?> ContextAsync(string runId, CancellationToken token);
}

public interface IRagVision
{
    RagModelV1[] Models();
    Task<string> DescribeAsync(string id, byte[] jpeg, CancellationToken token);
}

public interface IRagEmbedding
{
    RagModelV1[] Models();
    Task<float[]> EmbedAsync(string profile, string text, CancellationToken token);
    Task<float[]> EmbedQueryAsync(string profile, string query, CancellationToken token) =>
        EmbedAsync(profile, query, token);
}

public interface IRagSearch
{
    Task<RagSnapshot> SnapshotAsync(string project, string chat, string query, RagSelectionV1 selection, CancellationToken token);
}

public sealed class RagException(string code, string message, int status = 422) : Exception(message)
{
    public string Code => code;
    public int Status => status;
    public static RagException Scope() => new("RAG_SCOPE", "この会話で参照できない資料またはモデルです。", 403);
    public static RagException Index() => new("RAG_DEGRADED", "検索索引を再構築してください。", 503);
    public static RagException Model() => new("RAG_MODEL", "埋め込みモデルの設定、メモリ、対応形式を確認してください。", 503);
    public static RagException VisionModel() => new("RAG_VISION_MODEL", "画像解析用のモデル本体、補助ファイルと実行設定を確認してください。", 503);
    public static RagException VisionOutput() => new("RAG_VISION_OUTPUT", "画像の説明を取得できませんでした。画像またはモデルを変更してください。");
    public static RagException InvalidData() => new("RAG_DATA", "資料または埋め込みの整合性を確認できません。再登録してください。");
    public static RagException Conflict() => new("RAG_CONFLICT", "資料が変更されています。一覧を更新してください。", 412);
}

public static class RagDigest
{
    public static string SourceHash(RagImportV1 input) => input.Document is { } bytes
        ? Convert.ToHexStringLower(SHA256.HashData(bytes)) : Hash(input.Text);
    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
