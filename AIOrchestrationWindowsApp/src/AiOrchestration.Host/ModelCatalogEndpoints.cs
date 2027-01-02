using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Host;

internal static class ModelCatalogEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapPut("/api/v1/worker/work-items/{workItemId}/model-usage", async (string workItemId,
            ModelUsageReportV1 report, SqliteConversationRepository repository, IClock clock, CancellationToken token) =>
        {
            if (report.Role is not ("planner" or "worker" or "critic" or "judge") && !UserAgentV1.ValidId(report.Role) || report.Model == null ||
                report.WorkerId is not { Length: > 0 and <= 100 } || report.RunId is not { Length: >= 5 and <= 40 })
                throw new ArgumentException("Invalid model usage report.");
            RuntimeModelRegistry.ValidateModel(report.Model);
            await repository.RecordModelUsageAsync(workItemId, report, clock, token);
            return true;
        });
        app.MapGet("/api/v1/chats/{chatId}/model-history", async (string chatId,
            SqliteConversationRepository repository, CancellationToken token) =>
            await repository.ReadModelHistoryAsync(chatId, token)
            ?? throw new ApiRequestException(404, "CHAT_NOT_FOUND", "チャットが見つかりません。"));
        app.MapGet("/api/v1/model-role-assignments", (HttpContext context,
            SqliteConversationRepository repository, CancellationToken token) =>
            ReadSettings(context, repository, null, token));
        app.MapGet("/api/v1/chats/{chatId}/model-role-assignments", (HttpContext context, string chatId,
            SqliteConversationRepository repository, CancellationToken token) =>
            ReadSettings(context, repository, chatId, token));

        static async Task<RoleModelSettingsV1> ReadSettings(HttpContext context, SqliteConversationRepository repository,
            string? chatId, CancellationToken token)
        {
            var settings = await repository.ReadRoleModelsAsync(token, chatId);
            context.Response.Headers.ETag = $"\"{settings.Version}\"";
            return settings with { SupportsToggle = true, SupportsAgentSelection = true, SupportsSingleModel = true, SupportsUserAgents = true, SupportsWebSearch = true };
        }

        app.MapPut("/api/v1/model-role-assignments", (HttpContext context, RoleModelsV1 models,
            InstalledModelLibrary library, SqliteConversationRepository repository, CancellationToken token) =>
            SaveSettings(context, models, library, repository, null, false, token));
        app.MapPut("/api/v1/chats/{chatId}/model-role-assignments", (HttpContext context, string chatId,
            ChatRoleModelUpdateV1 update, InstalledModelLibrary library, SqliteConversationRepository repository, CancellationToken token) =>
        {
            if (update.InheritGlobal != (update.Models == null))
                throw new ApiRequestException(400, "INVALID_ROLE_MODEL", "共通設定の継承または個別設定を指定してください。");
            return SaveSettings(context, update.Models ?? RoleModelsV1.Defaults, library, repository, chatId, update.InheritGlobal, token);
        });

        static async Task<RoleModelSettingsV1> SaveSettings(HttpContext context, RoleModelsV1 models,
            InstalledModelLibrary library, SqliteConversationRepository repository, string? chatId, bool inherit, CancellationToken token)
        {
            var expected = ConversationEndpoints.ReadIfMatch(context);
            // Retain missing files only for unchanged, inactive choices. The transaction rechecks the version.
            var prior = await repository.ReadRoleModelsAsync(token, chatId);
            if (prior.Version != expected)
                throw new PreconditionFailedException("設定が変更されました。再読み込みしてください。");
            var old = prior.Models;
            if (!inherit && models.UserAgents == null) models = models with { UserAgents = old.UserAgents };
            if (UserAgentV1.Validate(models.UserAgents ?? []) is { } error)
                throw new ApiRequestException(400, "INVALID_USER_AGENT", error);
            (string Id, string Previous, bool Active)[] choices =
            [
                (models.SingleModel, old.SingleModel, !models.Enabled),
                (models.Planner, old.Planner, models.Enabled && models.UsePlanner),
                (models.Worker, old.Worker, models.Enabled),
                (models.Critic, old.Critic, models.Enabled && models.UseCritic),
                (models.Judge, old.Judge, models.Enabled && models.UseJudge),
                .. (models.UserAgents ?? []).Select(agent => (agent.Model,
                    old.UserAgents?.FirstOrDefault(a => a.Id == agent.Id)?.Model ?? RoleModelsV1.Default,
                    models.Enabled && agent.Enabled))
            ];
            if (choices.Any(c => c.Id != RoleModelsV1.Default && (c.Id is not { Length: 64 } || !c.Id.All(char.IsAsciiHexDigit))))
                throw new ApiRequestException(400, "INVALID_ROLE_MODEL", "有効なモデルを指定してください。");
            var ids = choices.Where(c => c.Id != RoleModelsV1.Default && (c.Active || c.Id != c.Previous))
                .Select(c => c.Id).Distinct(StringComparer.Ordinal).ToArray();
            if (ids.Length > 0)
            {
                var available = library.List().Where(item => item.CanLoad).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
                if (!ids.All(available.Contains))
                    throw new ApiRequestException(409, "ROLE_MODEL_UNAVAILABLE", "選択したモデル本体がありません。再読み込みしてください。");
            }
            var saved = await repository.SaveRoleModelsAsync(expected, models, token, chatId, inherit);
            context.Response.Headers.ETag = $"\"{saved.Version}\"";
            return saved with { SupportsToggle = true, SupportsAgentSelection = true, SupportsSingleModel = true, SupportsUserAgents = true, SupportsWebSearch = true };
        }
        app.MapGet("/api/v1/model-installations", (Infrastructure.Models.InstalledModelLibrary library) => library.List());
        app.MapPost("/api/v1/model-installations/{id}/load", (string id, Infrastructure.Models.InstalledModelLibrary library,
            RuntimeModelRegistry workers, ModelSwitchQueue queue) =>
        {
            if (id != "default")
            {
                var item = library.List().FirstOrDefault(i => i.Id == id)
                    ?? throw new ApiRequestException(404, "INSTALLATION_NOT_FOUND", "保存済みモデルが見つかりません。");
                if (!item.CanLoad)
                    throw new ApiRequestException(409, "MODEL_WEIGHTS_REQUIRED", "画像用補助ファイルです。同じ配布元の本体GGUFをダウンロードしてください。");
            }
            var worker = workers.SingleSwitchWorker() ?? throw new ApiRequestException(409, "MODEL_WORKER_UNAVAILABLE",
                "切り替えには対応する推論Workerを1つ起動してください。");
            return queue.Submit(worker, id);
        });
        app.MapGet("/api/v1/model-runtime/selection", (ModelSwitchQueue queue) => new ModelSwitchPollV1(queue.Status()));
        var workersGroup = app.MapGroup("/api/v1/model-runtime/workers/{id:guid}");
        workersGroup.MapPost("/selection", (Guid id, ModelSwitchQueue queue) => queue.Claim(id));
        workersGroup.MapPut("/selection", (Guid id, ModelSwitchResultV1 result, ModelSwitchQueue queue) => queue.Complete(id, result));
        var group = app.MapGroup("/api/v1/model-catalog");
        group.MapGet("", (string? q, string? sort, bool? gguf, bool? fits, string? cursor, IModelCatalogPort catalog, CancellationToken token) =>
            RunAsync(ct => catalog.SearchAsync(new(q ?? "", sort ?? "match", gguf ?? true, fits ?? false, cursor), ct), token));
        group.MapGet("/{owner}/{name}", (string owner, string name, string? commit, IModelCatalogPort catalog, CancellationToken token) =>
            RunAsync(ct => catalog.GetAsync(owner + "/" + name, commit, true, ct), token));
        group.MapPost("/{owner}/{name}/download", (string owner, string name, CatalogDownloadV1 request,
            IModelDownloadPort downloads, CancellationToken token) =>
            RunAsync(ct => downloads.DownloadAsync(owner + "/" + name, request, ct), token, download: true));
    }

    private static async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken token, bool download = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (!download) deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await action(deadline.Token); }
        catch (CatalogException ex) { throw new ApiRequestException(ex.Status, ex.Code, ex.Message, ex.Retryable); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new ApiRequestException(504, "CATALOG_TIMEOUT", "カタログとの通信がタイムアウトしました。", true); }
        catch (HttpRequestException)
        { throw new ApiRequestException(502, "CATALOG_OFFLINE", "Hugging Face に接続できません。接続を確認して再試行してください。", true); }
        catch (IOException)
        { throw new ApiRequestException(503, "CATALOG_IO", "転送または保存に失敗しました。空き容量と接続を確認してください。", true); }
    }
}
