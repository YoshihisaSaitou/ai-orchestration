using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Host;

internal static class ModelCatalogEndpoints
{
    public static void Map(WebApplication app)
    {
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
