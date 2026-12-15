using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Client;

public interface IRoleModelClient
{
    Task<InstalledModelV1[]> InstalledAsync(CancellationToken token);
    Task<RoleModelSettingsV1> ReadRoleModelsAsync(CancellationToken token);
    Task<RoleModelSettingsV1> ReadChatRoleModelsAsync(string chatId, CancellationToken token) =>
        throw new NotSupportedException();
    Task<RoleModelSettingsV1> SaveChatRoleModelsAsync(string chatId, long version, ChatRoleModelUpdateV1 update, CancellationToken token) =>
        throw new NotSupportedException();
    Task<RoleModelSettingsV1> SaveRoleModelsAsync(long version, RoleModelsV1 models, CancellationToken token);
}

public interface IModelSearchClient : IRoleModelClient
{
    Task<RunModelHistoryV1[]> ReadModelHistoryAsync(string chatId, CancellationToken token);
    Task<ModelSwitchV1> LoadInstalledAsync(string id, CancellationToken token);
    Task<ModelSwitchPollV1> SelectionAsync(CancellationToken token);
    Task<CatalogPageV1> SearchAsync(CatalogQueryV1 query, CancellationToken token);
    Task<CatalogDetailV1> DetailAsync(string repository, CancellationToken token, string? commit = null);
    Task<CatalogSavedV1> DownloadAsync(string repository, CatalogDownloadV1 selection, CancellationToken token);
}

public sealed partial class LocalApiClient : IModelSearchClient
{
    public async Task<RunModelHistoryV1[]> ReadModelHistoryAsync(string chatId, CancellationToken token) =>
        (await SendAsync<RunModelHistoryV1[]>(HttpMethod.Get, $"chats/{Uri.EscapeDataString(chatId)}/model-history",
            null, null, null, token)).Value;

    public Task RecordModelUsageAsync(string workItemId, ModelUsageReportV1 report, CancellationToken token) =>
        SendAsync<bool>(HttpMethod.Put, $"worker/work-items/{Uri.EscapeDataString(workItemId)}/model-usage",
            report, null, null, token);

    public async Task<RoleModelSettingsV1> ReadChatRoleModelsAsync(string chatId, CancellationToken token) =>
        (await SendAsync<RoleModelSettingsV1>(HttpMethod.Get, $"chats/{Escape(chatId)}/model-role-assignments",
            null, null, null, token)).Value;

    public async Task<RoleModelSettingsV1> SaveChatRoleModelsAsync(string chatId, long version, ChatRoleModelUpdateV1 update, CancellationToken token) =>
        (await SendAsync<RoleModelSettingsV1>(HttpMethod.Put, $"chats/{Escape(chatId)}/model-role-assignments",
            update, null, version, token)).Value;

    public async Task<RoleModelSettingsV1> ReadRoleModelsAsync(CancellationToken token) =>
        (await SendAsync<RoleModelSettingsV1>(HttpMethod.Get, "model-role-assignments", null, null, null, token)).Value;

    public async Task<RoleModelSettingsV1> SaveRoleModelsAsync(long version, RoleModelsV1 models, CancellationToken token) =>
        (await SendAsync<RoleModelSettingsV1>(HttpMethod.Put, "model-role-assignments", models, null, version, token)).Value;

    public async Task<InstalledModelV1[]> InstalledAsync(CancellationToken token) =>
        (await SendAsync<InstalledModelV1[]>(HttpMethod.Get, "model-installations", null, null, null, token)).Value;
    public async Task<ModelSwitchV1> LoadInstalledAsync(string id, CancellationToken token) =>
        (await SendAsync<ModelSwitchV1>(HttpMethod.Post, $"model-installations/{Escape(id)}/load", null, null, null, token)).Value;
    public async Task<ModelSwitchPollV1> SelectionAsync(CancellationToken token) =>
        (await SendAsync<ModelSwitchPollV1>(HttpMethod.Get, "model-runtime/selection", null, null, null, token)).Value;
    public async Task<ModelSwitchPollV1> ClaimSelectionAsync(Guid worker, CancellationToken token) =>
        (await SendAsync<ModelSwitchPollV1>(HttpMethod.Post, $"model-runtime/workers/{worker:D}/selection", null, null, null, token)).Value;
    public Task CompleteSelectionAsync(Guid worker, ModelSwitchResultV1 result, CancellationToken token) =>
        SendAsync<bool>(HttpMethod.Put, $"model-runtime/workers/{worker:D}/selection", result, null, null, token);

    public async Task<RuntimeStatusV1> ReadRuntimeStatusAsync(CancellationToken token) =>
        (await SendAsync<RuntimeStatusV1>(HttpMethod.Get, "model-runtime/status", null, null, null, token)).Value;

    public Task ReportWorkerModelAsync(Guid instance, WorkerModelReportV1 report, CancellationToken token) =>
        SendAsync<bool>(HttpMethod.Put, $"model-runtime/workers/{instance:D}", report, null, null, token);

    public async Task<CatalogPageV1> SearchAsync(CatalogQueryV1 query, CancellationToken token)
    {
        var path = $"model-catalog?q={Uri.EscapeDataString(query.Q)}&sort={Escape(query.Sort)}&gguf={query.Gguf}&fits={query.Fits}";
        if (query.Cursor != null) path += "&cursor=" + Escape(query.Cursor);
        return (await SendAsync<CatalogPageV1>(HttpMethod.Get, path, null, null, null, token)).Value;
    }

    public async Task<CatalogDetailV1> DetailAsync(string repository, CancellationToken token, string? commit = null) =>
        (await SendAsync<CatalogDetailV1>(HttpMethod.Get, CatalogPath(repository) + (commit == null ? "" : "?commit=" + Escape(commit)), null, null, null, token)).Value;

    public async Task<CatalogSavedV1> DownloadAsync(string repository, CatalogDownloadV1 selection, CancellationToken token) =>
        (await SendAsync<CatalogSavedV1>(HttpMethod.Post, CatalogPath(repository) + "/download", selection, null, null, token)).Value;

    private static string CatalogPath(string repository)
    {
        var parts = repository.Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0 || p is "." or ".."))
            throw new ArgumentException("リポジトリIDが無効です。");
        return "model-catalog/" + Escape(parts[0]) + "/" + Escape(parts[1]);
    }
}
