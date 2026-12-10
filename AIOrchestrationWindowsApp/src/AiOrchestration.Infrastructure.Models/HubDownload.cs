using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Infrastructure.Models;

public sealed class HubDownload(IModelCatalogPort catalog, HubTransport hub, string root) : IModelDownloadPort
{
    private readonly SemaphoreSlim writer = new(1);
    public async Task<CatalogSavedV1> DownloadAsync(string repository, CatalogDownloadV1 request, CancellationToken token)
    {
        if (!HubCatalog.Hex(request.Commit, 40)) throw new ArgumentException("commit ID を指定してください。");
        if (!await writer.WaitAsync(0, token)) throw new CatalogException("MODEL_DOWNLOAD_BUSY", "別のダウンロードを実行中です。", 409, true);
        try
        {
            using var metadata = CancellationTokenSource.CreateLinkedTokenSource(token);
            metadata.CancelAfter(TimeSpan.FromSeconds(30));
            var info = await catalog.GetAsync(repository, request.Commit, false, metadata.Token);
            var variant = info.Variants.FirstOrDefault(v => v.Id == request.VariantId)
                ?? throw new ArgumentException("指定した配布版がありません。");
            if (info.Restricted || string.IsNullOrWhiteSpace(request.AcceptedLicense) || info.License == "unknown" ||
                request.AcceptedLicense != info.License || !variant.Verifiable)
                throw new CatalogException("MODEL_DOWNLOAD_RESTRICTED", "公開範囲、ライセンス、または検証情報を確認してください。", 403);
            var identity = InstallationId(repository, info.Commit, variant.Id);
            var target = Path.Combine(root, identity);
            if (Directory.Exists(target))
            {
                if (File.Exists(Path.Combine(target, "manifest.json")) &&
                    await VerifyExistingAsync(target, variant.Files, token)) return new(target);
                Quarantine(target);
            }
            var staging = Path.Combine(root, ".partial", identity);
            Directory.CreateDirectory(staging);
            var needed = variant.Files.Sum(f => Math.Max(0, f.Bytes - ExistingLength(Path.Combine(staging, f.Path))));
            if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!).AvailableFreeSpace < needed)
                throw new CatalogException("MODEL_DISK_SPACE", "保存先の空き容量が不足しています。", 409);

            foreach (var file in variant.Files)
            {
                token.ThrowIfCancellationRequested();
                var local = Path.Combine(staging, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                var offset = ExistingLength(local);
                if (offset < file.Bytes)
                    await CopyFileAsync(repository, info.Commit, file, local, offset, token);
                await using var input = File.OpenRead(local);
                var digest = await SHA256.HashDataAsync(input, token);
                if (input.Length != file.Bytes || !Convert.ToHexString(digest).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    input.Close();
                    Quarantine(staging);
                    throw new CatalogException("MODEL_CHECKSUM", "サイズまたは SHA-256 の照合に失敗し、ファイルを隔離しました。", 422);
                }
            }
            await File.WriteAllTextAsync(Path.Combine(staging, "manifest.json"), JsonSerializer.Serialize(new
            {
                repository, info.Commit, info.License, acceptedAt = DateTimeOffset.UtcNow,
                source = "https://huggingface.co/" + repository, variant
            }), token);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, target);
            return new(target);
        }
        finally { writer.Release(); }
    }

    internal static string InstallationId(string repository, string commit, string variant) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{repository}\n{commit}\n{variant}")));

    private static long ExistingLength(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private void Quarantine(string directory)
    {
        var quarantine = Path.Combine(root, ".quarantine");
        Directory.CreateDirectory(quarantine);
        Directory.Move(directory, Path.Combine(quarantine, Guid.NewGuid().ToString("N")));
    }

    internal static async Task<bool> VerifyExistingAsync(string directory, IReadOnlyList<CatalogFileV1> files, CancellationToken token)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(directory, file.Path);
            if (ExistingLength(path) != file.Bytes) return false;
            await using var input = File.OpenRead(path);
            var hash = await SHA256.HashDataAsync(input, token);
            if (!Convert.ToHexString(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private async Task CopyFileAsync(string repo, string commit, CatalogFileV1 file, string local, long offset, CancellationToken token)
    {
        var path = repo + "/resolve/" + commit + "/" + string.Join("/", file.Path.Split('/').Select(Uri.EscapeDataString));
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timeout = TimeSpan.FromMinutes(2);
        stall.CancelAfter(timeout);
        using var response = await hub.OpenAsync(path, true, stall.Token, offset);
        var partial = response.StatusCode == HttpStatusCode.PartialContent;
        var range = response.Content.Headers.ContentRange;
        if (partial && (range?.From != offset || range.To != file.Bytes - 1 || range.Length != file.Bytes))
            throw HubTransport.InvalidData("再開位置を検証できません。");
        if (!partial) offset = 0;
        if (response.Content.Headers.ContentType?.MediaType is not ("application/octet-stream" or "binary/octet-stream" or "application/gguf") ||
            response.Content.Headers.ContentLength is long length && length != file.Bytes - offset)
            throw HubTransport.InvalidData("配布ファイルの種類またはサイズが一致しません。");
        await using var stream = await response.Content.ReadAsStreamAsync(stall.Token);
        await using var output = new FileStream(local, partial ? FileMode.Append : FileMode.Create, FileAccess.Write,
            FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] buffer = new byte[65536];
        int n;
        while ((n = await stream.ReadAsync(buffer, stall.Token)) > 0)
        {
            if (output.Position + n > file.Bytes) throw HubTransport.InvalidData("受信サイズが宣言値を超えました。");
            await output.WriteAsync(buffer.AsMemory(0, n), stall.Token);
            stall.CancelAfter(timeout);
        }
        if (output.Position != file.Bytes) throw new CatalogException("HUB_INCOMPLETE", "転送が途中で終了しました。再試行できます。", 502, true);
    }
}
