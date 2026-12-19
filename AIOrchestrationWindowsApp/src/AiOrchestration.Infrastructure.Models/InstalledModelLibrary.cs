using System.Text.Json;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Infrastructure.Models;

public sealed class InstalledModelLibrary(string root)
{
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AiOrchestration", "models");
    private sealed record Manifest(string Repository, string Commit, string License, DateTimeOffset AcceptedAt, CatalogVariantV1 Variant);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public IReadOnlyList<InstalledModelV1> List()
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root).Select(Path.GetFileName)
            .Select(id => Read(id)?.Item).OfType<InstalledModelV1>()
            .OrderBy(x => x.Repository, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.FileName).ThenBy(x => x.Revision).ToArray();
    }

    public async Task<(string File, InstalledModelV1 Item)> ResolveAsync(string id, CancellationToken token)
    {
        var entry = Read(id) ?? throw new InvalidDataException("保存済みモデルを確認できません。");
        if (!entry.Item.CanLoad) throw new InvalidDataException("画像用補助ファイルにはモデル本体が必要です。");
        var dir = Path.Combine(root, id);
        if (!await HubDownload.VerifyExistingAsync(dir, entry.Files, token))
            throw new InvalidDataException("保存済みモデルのハッシュが一致しません。");
        return (Path.Combine(dir, entry.Files[0].Path), entry.Item);
    }

    internal async Task<(string Model, string Projector, InstalledModelV1 Item)> ResolveVisionAsync(string id, CancellationToken token)
    {
        var entry = Read(id) ?? throw new InvalidDataException();
        var dir = Path.Combine(root, id);
        if (!entry.Item.IsVision || !await HubDownload.VerifyExistingAsync(dir, entry.Files, token))
            throw new InvalidDataException();
        return (Path.Combine(dir, entry.Files[0].Path), Path.Combine(dir, entry.Files[1].Path), entry.Item);
    }

    private (InstalledModelV1 Item, IReadOnlyList<CatalogFileV1> Files)? Read(string? id)
    {
        if (!HubCatalog.Hex(id, 64)) return null;
        try
        {
            var dir = Path.Combine(root, id!);
            var file = new FileInfo(Path.Combine(dir, "manifest.json"));
            if (!file.Exists || file.Length > 4 * 1024 * 1024 || Linked(file) || Linked(file.Directory!) || Linked(new DirectoryInfo(root))) return null;
            using var stream = file.OpenRead();
            var m = JsonSerializer.Deserialize<Manifest>(stream, Json);
            if (m?.Variant is not { Verifiable: true, Files.Count: > 0 } v || !HubCatalog.Hex(m.Commit, 40)
                || string.IsNullOrWhiteSpace(m.Repository) || string.IsNullOrWhiteSpace(m.License) || m.License == "unknown"
                || m.AcceptedAt == default || string.IsNullOrWhiteSpace(v.Id) || HubDownload.InstallationId(m.Repository, m.Commit, v.Id) != id)
                return null;
            foreach (var part in v.Files)
            {
                if (part?.Path == null || !GgufVariants.SafePath(part.Path) || !part.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                    || part.Bytes is <= 0 or > (1L << 42) || !HubCatalog.Hex(part.Sha256, 64)) return null;
                var weight = new FileInfo(Path.Combine(dir, part.Path));
                if (!weight.Exists || Linked(weight) || weight.Length != part.Bytes) return null;
                for (var parent = weight.Directory; parent != null && parent.FullName != dir; parent = parent.Parent)
                    if (Linked(parent)) return null;
            }
            var bytes = v.Files.Sum(f => f.Bytes);
            return (new(id!, m.Repository, m.Commit, v.Files[0].Path, v.Quantization, bytes,
                !v.Files.Any(part => GgufVariants.IsProjector(part.Path)))
            {
                IsVision = v.Files.Count == 2 && v.Id == "vision:" + v.Files[0].Path &&
                    !GgufVariants.IsProjector(v.Files[0].Path) &&
                    GgufVariants.ProjectorFor(v.Files[0].Path).Equals(v.Files[1].Path, StringComparison.OrdinalIgnoreCase)
            }, v.Files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or OverflowException) { return null; }
    }

    private static bool Linked(FileSystemInfo item) => (item.Attributes & FileAttributes.ReparsePoint) != 0;
}

