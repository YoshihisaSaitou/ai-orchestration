using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Infrastructure.Models;

public sealed class LocalRagEmbedding(InstalledModelLibrary library, string? executable) : IRagEmbedding, IAsyncDisposable
{
    internal const string QwenRepository = "Qwen/Qwen3-Embedding-0.6B-GGUF";
    private static bool IsQwenEmbedding(string? repository) =>
        string.Equals(repository, QwenRepository, StringComparison.OrdinalIgnoreCase);

    private const string TestModel = "qwen2.5-0.5b-instruct-q4_k_m.gguf";
    private const string TestHash = "74a4da8c9fdbcd15bd1f6d01d621410d31c6fc00986f5eb687824e7b93d7a9db";
    private const string TestProfile = "mean-" + TestHash;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LlamaCppRuntimeSession? _session;
    private string? _current;
    private string? Fixture => string.IsNullOrWhiteSpace(executable) ? null :
        Path.Combine(Path.GetDirectoryName(executable)!, TestModel);

    public RagModelV1[] Models()
    {
        if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable)) return [];
        var models = Profiles(library.List()).ToList();
        if (File.Exists(Fixture)) models.Add(new(TestProfile, "Qwen2.5 0.5B（接続試験用）"));
        return models.ToArray();
    }

    internal static IEnumerable<RagModelV1> Profiles(IEnumerable<InstalledModelV1> installed) =>
        installed.Where(m => m.CanLoad)
            .OrderByDescending(m => IsQwenEmbedding(m.Repository))
            .ThenByDescending(m => m.Repository.Contains("bge-m3", StringComparison.OrdinalIgnoreCase))
            .Select(m => new RagModelV1(Pooling(m.Repository) + "-" + m.Id,
                IsQwenEmbedding(m.Repository) ? $"日本語対応・検索専用 · {m.FileName}" : m.FileName));

    private static string Pooling(string name) =>
        name.Contains("bge", StringComparison.OrdinalIgnoreCase) ? "cls" :
        name.Contains("Qwen3-Embedding", StringComparison.OrdinalIgnoreCase) ? "last" : "mean";

    public Task<float[]> EmbedAsync(string profile, string text, CancellationToken token) =>
        EmbedCoreAsync(profile, text, false, token);

    public Task<float[]> EmbedQueryAsync(string profile, string query, CancellationToken token) =>
        EmbedCoreAsync(profile, query, true, token);

    internal static string FormatInput(string? repository, string text, bool query) =>
        query && IsQwenEmbedding(repository)
            ? "Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery: " + text
            : text;

    private async Task<float[]> EmbedCoreAsync(string profile, string text, bool query, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            if (_current != profile || _session == null)
            {
                if (!Models().Any(m => m.Id == profile)) throw RagException.Model();
                await StopAsync();
                await LoadAsync(profile, deadline.Token);
                _current = profile;
            }
            // Use the verified session identity, never a filename or a caller-supplied repository.
            var repository = _session!.Identity.Repository;
            var vector = await _session.EmbedAsync(FormatInput(repository, text, query), deadline.Token);
            if (IsQwenEmbedding(repository) && vector.Length != 1024) throw RagException.Model();
            return vector;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await StopAsync();
            token.ThrowIfCancellationRequested();
            throw RagException.Model();
        }
        finally { _gate.Release(); }
    }

    private async Task LoadAsync(string profile, CancellationToken token)
    {
        var split = profile.IndexOf('-');
        InstalledModelV1? installation = null;
        string path;
        long bytes;
        if (profile == TestProfile)
        {
            path = Fixture!;
            await using var file = File.OpenRead(path);
            bytes = file.Length;
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token)) != TestHash) throw RagException.Model();
        }
        else
        {
            var resolved = await library.ResolveAsync(profile[(split + 1)..], token);
            path = resolved.File;
            installation = resolved.Item;
            bytes = resolved.Item.Bytes;
        }
        if (HubCatalog.AvailablePhysicalMemory() < bytes + 2L * 1024 * 1024 * 1024) throw RagException.Model();
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        var credentials = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AiOrchestration", "runtime");
        _session = await LlamaCppRuntimeSession.StartAsync(new(executable!, path, "rag-embedding", credentials, port,
            Installation: installation, EmbeddingPooling: profile[..split]), token);
        await RagRuntimeStartup.WaitAsync(_session, "rag-embedding", token);
    }

    private async Task StopAsync()
    {
        var session = _session;
        _session = null;
        if (session != null) await session.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try { await StopAsync(); }
        finally { _gate.Dispose(); }
    }
}
