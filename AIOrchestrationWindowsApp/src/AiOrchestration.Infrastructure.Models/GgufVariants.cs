using System.Text.Json;
using System.Text.RegularExpressions;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Infrastructure.Models;

internal static partial class GgufVariants
{
    [GeneratedRegex(@"^(?<base>.+)-(?<part>\d{5})-of-(?<count>\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Shard();
    [GeneratedRegex(@"(?:^|[./_-])(?<q>(?:I?Q\d[A-Z0-9_]*|BF16|F16|F32|MXFP4))(?=[.-]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Quant();
    [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();
    [GeneratedRegex(@"(?:^|[-_.])mmproj(?:$|[-_.])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProjectorName();
    internal static bool IsProjector(string path) => path.Split('/').Any(segment =>
        segment.StartsWith("mmproj", StringComparison.OrdinalIgnoreCase) || ProjectorName().IsMatch(segment));

    internal static string ProjectorFor(string model) => model.Insert(model.LastIndexOf('/') + 1, "mmproj-");
    internal static long VisionRam(long bytes) => bytes + bytes / 4 + (2L << 30);

    internal static bool SafePath(string path) => path.Length is > 0 and <= 512 && path.Split('/').All(s =>
        s.Length is > 0 and <= 200 && !s.EndsWith('.') && !s.EndsWith(' ') &&
        !DeviceName().IsMatch(s) && s.All(c => c >= ' ' && !"\\:*?\"<>|".Contains(c)));

    internal static IReadOnlyList<CatalogVariantV1> Parse(JsonElement siblings, long available)
    {
        var projectors = new Dictionary<string, CatalogFileV1?>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<(string Key, int Number, int Count, CatalogFileV1 File)>();
        foreach (var entry in siblings.EnumerateArray())
        {
            var path = HubCatalog.String(entry, "rfilename");
            if (path is null || !SafePath(path) || !path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;
            if (!entry.TryGetProperty("size", out var size) || !size.TryGetInt64(out var bytes) || bytes is <= 0 or > (1L << 42)) continue;
            var sha = entry.TryGetProperty("lfs", out var lfs) ? HubCatalog.String(lfs, "sha256") : null;
            var file = new CatalogFileV1(path, bytes, sha);
            if (IsProjector(path))
            {
                if (!projectors.TryAdd(path, file)) projectors[path] = null;
                continue;
            }
            var match = Shard().Match(path);
            parts.Add(match.Success
                ? (match.Groups["base"].Value, int.Parse(match.Groups["part"].Value), int.Parse(match.Groups["count"].Value), file)
                : (path, 1, 1, file));
        }
        var variants = new List<CatalogVariantV1>();
        foreach (var group in parts.GroupBy(x => x.Key, StringComparer.Ordinal))
        {
            var ordered = group.OrderBy(x => x.Number).ToArray();
            if (ordered.Where((x, i) => x.Count != ordered.Length || x.Number != i + 1).Any()) continue;
            var files = ordered.Select(x => x.File).ToArray();
            var bytes = files.Sum(f => f.Bytes);
            var ram = bytes + bytes / 4 + (1L << 30);
            var quant = Quant().Match(group.Key);
            variants.Add(new(group.Key, quant.Success ? quant.Groups["q"].Value.ToUpperInvariant() : "不明",
                files, bytes, ram, available <= 0 ? "unknown" : ram <= available ? "fits" : "large",
                files.All(f => HubCatalog.Hex(f.Sha256, 64))));
            if (files.Length == 1 && group.Key == files[0].Path && variants[^1].Verifiable &&
                projectors.GetValueOrDefault(ProjectorFor(group.Key)) is { } projector && HubCatalog.Hex(projector.Sha256, 64))
            {
                bytes += projector.Bytes;
                ram = VisionRam(bytes);
                variants.Add(new("vision:" + group.Key, variants[^1].Quantization, [files[0], projector],
                    bytes, ram, available <= 0 ? "unknown" : ram <= available ? "fits" : "large", true));
            }
        }
        return variants.OrderBy(v => v.Bytes).ThenBy(v => v.Id, StringComparer.Ordinal).ToArray();
    }
}
