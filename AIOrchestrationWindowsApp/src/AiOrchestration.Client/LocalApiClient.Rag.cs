using System.Text;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Client;

public interface IRagClient
{
    Task<RagLibraryV1> LibraryAsync(string project, string chat, CancellationToken token);
    Task<RagHitV1[]> SearchAsync(string project, RagQueryV1 query, CancellationToken token);
    Task<RagSourceV1> ImportAsync(string project, RagImportV1 input, RagSourceV1? original, CancellationToken token);
    Task<RagJobV1> ProgressAsync(string job, CancellationToken token);
    Task RemoveAsync(string chat, RagSourceV1 source, CancellationToken token);
    Task RebuildAsync(string project, string chat, CancellationToken token);
}

public interface IRagUploadClient
{
    Task<RagSourceV1> UploadAsync(string project, RagUploadV1 metadata, long? version, Stream stream, CancellationToken token);
}

public sealed partial class LocalApiClient : IRagClient, IRagUploadClient
{
    public async Task<RagLibraryV1> LibraryAsync(string project, string chat, CancellationToken token) =>
        (await SendAsync<RagLibraryV1>(HttpMethod.Get, $"projects/{Escape(project)}/rag/sources?chatId={Escape(chat)}",
            null, null, null, token)).Value;
    public async Task<RagHitV1[]> SearchAsync(string project, RagQueryV1 query, CancellationToken token) =>
        (await SendAsync<RagHitV1[]>(HttpMethod.Post, $"projects/{Escape(project)}/rag/search", query, null, null, token)).Value;
    public async Task<RagSourceV1> UploadAsync(string project, RagUploadV1 metadata, long? version,
        Stream stream, CancellationToken token)
    {
        using var content = new StreamContent(stream, 128 * 1024);
        content.Headers.ContentType = new("application/octet-stream");
        content.Headers.Add("X-Rag-Upload", Convert.ToBase64String(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(metadata, JsonOptions)));
        return (await SendAsync<RagSourceV1>(HttpMethod.Post, $"projects/{Escape(project)}/rag/upload",
            content, metadata.JobId, version, token)).Value;
    }

    public async Task<RagSourceV1> ImportAsync(string project, RagImportV1 input, RagSourceV1? original, CancellationToken token) =>
        (await SendAsync<RagSourceV1>(HttpMethod.Post, original == null ? $"projects/{Escape(project)}/rag/sources" :
            $"rag/sources/{Escape(original.Id)}/ingestions", input, input.JobId, original?.Version, token)).Value;
    public async Task<RagJobV1> ProgressAsync(string job, CancellationToken token) =>
        (await SendAsync<RagJobV1>(HttpMethod.Get, $"rag/ingestions/{Escape(job)}", null, null, null, token)).Value;
    public Task RemoveAsync(string chat, RagSourceV1 source, CancellationToken token) =>
        SendAsync<bool>(HttpMethod.Delete, $"rag/sources/{Escape(source.Id)}?chatId={Escape(chat)}",
            null, null, source.Version, token);
    public Task RebuildAsync(string project, string chat, CancellationToken token) =>
        SendAsync<bool>(HttpMethod.Post, $"projects/{Escape(project)}/rag/rebuild?chatId={Escape(chat)}", null, null, null, token);
}

public static class RagFileReader
{
    public static IEnumerable<(string Path, string Name)> Select(string path, bool folder, CancellationToken token, int capacity = RagFiles.Large)
    {
        var root = Path.GetFullPath(path);
        if (root.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException();
        CheckPath(root);
        if (!folder)
        {
            if (!RagFiles.Allowed(Path.GetFileName(root))) throw new InvalidDataException();
            yield return (root, Path.GetFileName(root));
            yield break;
        }
        var parent = Directory.GetParent(root)?.FullName ?? throw new InvalidDataException();
        var pending = new Stack<string>();
        pending.Push(root);
        int count = 0, visited = 0;
        long total = 0;
        while (pending.TryPop(out var dir))
        {
            CheckPath(dir);
            foreach (var file in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 10000) throw new InvalidDataException();
                if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0 ||
                    file.Name.StartsWith('.') || file.Name.ToLowerInvariant() is "bin" or "obj" or "node_modules") continue;
                if (file is DirectoryInfo) { pending.Push(file.FullName); continue; }
                var name = Path.GetRelativePath(parent, file.FullName).Replace('\\', '/');
                if (!RagFiles.Allowed(name)) continue;
                if (++count > RagFiles.MaxFiles || (total += ((FileInfo)file).Length) > RagFiles.BatchLimit(capacity)) throw new InvalidDataException();
                yield return (file.FullName, name);
            }
        }
    }

    private static void CheckPath(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            throw new InvalidDataException();
        for (string? current = path; current != null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    public static FileStream OpenImport(string path, string name, int capacity)
    {
        CheckPath(path);
        if (!RagFiles.Allowed(name)) throw new InvalidDataException();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            if (stream.Length < 1 || stream.Length > RagFiles.FileLimit(name, capacity)) throw new InvalidDataException();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public static async Task<RagImportV1> ReadImportAsync(string path, string name, string chat, string profile, CancellationToken token)
    {
        var job = Guid.NewGuid().ToString("N");
        if (!RagFiles.IsDocument(name))
            return new(chat, name, await ReadAsync(path, token), profile, job);
        return new(chat, name, "", profile, job)
        {
            Document = await ReadBytesAsync(path, RagFiles.FileLimit(name), token)
        };
    }

    public static async Task<string> ReadAsync(string path, CancellationToken token)
    {
        var bytes = await ReadBytesAsync(path, RagFiles.MaxBytes, token);
        return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
    }

    private static async Task<byte[]> ReadBytesAsync(string path, int limit, CancellationToken token)
    {
        CheckPath(path);
        await using var stream = File.OpenRead(path);
        if (stream.Length < 1 || stream.Length > limit) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }
}
