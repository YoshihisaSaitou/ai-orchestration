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

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/v1/projects/{projectId}/rag");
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
