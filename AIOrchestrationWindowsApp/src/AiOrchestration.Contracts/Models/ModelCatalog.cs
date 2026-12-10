namespace AiOrchestration.Contracts.Models;

public sealed record CatalogQueryV1(string Q = "", string Sort = "match", bool Gguf = true, bool Fits = false, string? Cursor = null);
public sealed record CatalogEntryV1(string RepositoryId, long Downloads, long Likes, DateTimeOffset? Updated, string? Reason = null,
    string? Commit = null, string? FilePath = null);
public sealed record CatalogPageV1(IReadOnlyList<CatalogEntryV1> Items, string? NextCursor);
public sealed record CatalogFileV1(string Path, long Bytes, string? Sha256);
public sealed record CatalogVariantV1(string Id, string Quantization, IReadOnlyList<CatalogFileV1> Files,
    long Bytes, long EstimatedRam, string Fit, bool Verifiable);
public sealed record CatalogDetailV1(string RepositoryId, string Commit, string License, bool Restricted,
    string Readme, IReadOnlyList<CatalogVariantV1> Variants, IReadOnlyList<string>? DeclaredTags = null,
    long Downloads = 0, long Likes = 0, DateTimeOffset? Updated = null);
public sealed record CatalogDownloadV1(string Commit, string VariantId, string AcceptedLicense);
public sealed record CatalogSavedV1(string Directory);
