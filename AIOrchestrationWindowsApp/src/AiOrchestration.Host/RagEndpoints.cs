using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Infrastructure.Rag;

namespace AiOrchestration.Host;

internal static class RagEndpoints
{
    public static void Register(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<IRagStorage>(s => s.GetRequiredService<SqliteConversationRepository>());
        var executable = builder.Configuration["Rag:ExecutablePath"] ?? builder.Configuration["OrchestrationWorker:Runtime:ExecutablePath"];
#if DEBUG
        executable ??= typeof(RagEndpoints).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "DevelopmentRagRuntime")?.Value;
#endif
        builder.Services.AddSingleton<IRagEmbedding>(s => new LocalRagEmbedding(s.GetRequiredService<InstalledModelLibrary>(),
            string.IsNullOrWhiteSpace(executable) ? null : Path.GetFullPath(executable, builder.Environment.ContentRootPath)));
        builder.Services.AddSingleton<IRagVision>(s => new LocalRagVision(s.GetRequiredService<InstalledModelLibrary>(),
            string.IsNullOrWhiteSpace(executable) ? null : Path.GetFullPath(executable, builder.Environment.ContentRootPath)));
        builder.Services.AddSingleton<RagService>();
        builder.Services.AddSingleton<IRagSearch>(s => s.GetRequiredService<RagService>());
    }

    // Reserve at most one large request body. Other endpoints keep Kestrel's normal limits.
    private static readonly SemaphoreSlim UploadSlot = new(1, 1);

    private static async Task<IResult> UploadAsync(HttpContext http, string projectId, RagService rag,
        IdempotencyExecutor once)
    {
        static RagException Invalid() => new("RAG_FILE", "ファイルの形式・容量・文字コードを確認してください。");
        var request = http.Request;
        var ct = http.RequestAborted;
        var header = request.Headers["X-Rag-Upload"];
        if (request.ContentType != "application/octet-stream" || header.Count != 1 ||
            header[0] is not { Length: > 0 and <= 8192 } encoded ||
            request.ContentLength is not long length || length < 1) throw Invalid();
        RagUploadV1 info;
        try
        {
            info = JsonSerializer.Deserialize<RagUploadV1>(Convert.FromBase64String(encoded), JsonSerializerOptions.Web)
                ?? throw Invalid();
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { throw Invalid(); }
        if (!RagFiles.Allowed(info.Name) || info.Capacity is < 0 or > RagFiles.Large ||
            length > RagFiles.FileLimit(info.Name, info.Capacity) || string.IsNullOrWhiteSpace(info.ChatId) ||
            !Guid.TryParseExact(info.JobId, "N", out _) || string.IsNullOrWhiteSpace(info.ProfileId))
            throw Invalid();
        await rag.ScopeAsync(projectId, info.ChatId, ct);
        long version = info.SourceId == null ? 0 : ConversationEndpoints.ReadIfMatch(http);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = length;
        await UploadSlot.WaitAsync(ct);
        try
        {
            var memory = GC.GetGCMemoryInfo();
            if (memory.HighMemoryLoadThresholdBytes > 0 &&
                memory.MemoryLoadBytes + length * 2 > memory.HighMemoryLoadThresholdBytes)
                throw new RagException("RAG_MEMORY", "空きメモリが不足しています。空きを増やして再開してください。", 503);
            var bytes = GC.AllocateUninitializedArray<byte>((int)length);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int offset = 0; offset < bytes.Length;)
            {
                var count = await request.Body.ReadAsync(bytes.AsMemory(offset, Math.Min(128 * 1024, bytes.Length - offset)), ct);
                if (count == 0) throw Invalid();
                hash.AppendData(bytes, offset, count);
                offset += count;
            }
            var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
            bool document = RagFiles.IsDocument(info.Name);
            string text;
            try { text = document ? "" : new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { throw Invalid(); }
            var input = new RagImportV1(info.ChatId, info.Name, text, info.ProfileId, info.JobId)
                { Document = document ? bytes : null, VisionModelId = info.VisionModelId };
            return await once.ExecuteAsync(http, projectId, new { info, digest }, info.SourceId == null ? 201 : 200,
                token => rag.ImportAsync(projectId, input, info.SourceId, version, token, info.Capacity), r => r.Version);
        }
        finally { UploadSlot.Release(); }
    }

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/v1/projects/{projectId}/rag");
        group.MapPost("/upload", UploadAsync);
        group.MapGet("/sources", (string projectId, string chatId, RagService rag, CancellationToken ct) =>
            rag.ListAsync(projectId, chatId, ct));
        group.MapPost("/search", (string projectId, RagQueryV1 input, RagService rag, CancellationToken ct) =>
            rag.SearchAsync(projectId, input, ct));
        group.MapPost("/rebuild", async (string projectId, string chatId, RagService rag, IRagStorage store, CancellationToken ct) =>
        {
            await rag.ScopeAsync(projectId, chatId, ct);
            await store.RebuildAsync(ct);
            return true;
        });
        group.MapPost("/sources", async (HttpContext http, string projectId, RagImportV1 input,
            RagService rag, IdempotencyExecutor once) =>
        {
            await rag.ScopeAsync(projectId, input.ChatId, http.RequestAborted);
            return await once.ExecuteAsync(http, projectId, input, 201,
                ct => rag.ImportAsync(projectId, input, null, 0, ct), result => result.Version);
        });
        app.MapPost("/api/v1/rag/sources/{sourceId}/ingestions", async (HttpContext http, string sourceId,
            RagImportV1 input, RagService rag, IRagStorage store, IdempotencyExecutor once) =>
        {
            var project = await store.ScopeAsync(input.ChatId, http.RequestAborted);
            var version = ConversationEndpoints.ReadIfMatch(http);
            return await once.ExecuteAsync(http, project, input, 200,
                ct => rag.ImportAsync(project, input, sourceId, version, ct), result => result.Version);
        });
        app.MapGet("/api/v1/rag/ingestions/{jobId}", (string jobId, RagService rag) => rag.Job(jobId));
        app.MapDelete("/api/v1/rag/sources/{sourceId}", async (HttpContext http, string sourceId, string chatId,
            IRagStorage store, CancellationToken ct) =>
        {
            await store.DeleteAsync(await store.ScopeAsync(chatId, ct), sourceId, ConversationEndpoints.ReadIfMatch(http), ct);
            return true;
        });
    }
}
