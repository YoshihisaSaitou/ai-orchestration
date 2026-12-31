using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Training;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Infrastructure.Persistence;

namespace AiOrchestration.Host;

public sealed class TrainingService(SqliteConversationRepository db, ITrainingEngine engine, IClock clock) : BackgroundService
{
    private readonly object gate = new();
    private (string Id, CancellationTokenSource Source)? active;

    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/training", async (TrainingService service, CancellationToken token) =>
            await service.ReadAsync(token));
        app.MapPost("/api/v1/training", (HttpContext context, TrainingRequestV1 request,
            TrainingService service, IdempotencyExecutor executor) =>
            executor.ExecuteAsync(context, "local-training", request, 202, ct => service.StartJobAsync(request, ct)));
        app.MapPost("/api/v1/training/{id}/cancel", async (string id, TrainingService service, CancellationToken token) =>
            await service.CancelJobAsync(id, token));
    }

    private async Task<TrainingOverviewV1> ReadAsync(CancellationToken token) =>
        new(engine.Bases(), await db.TrainingJobsAsync(token), engine.Configured);

    public async Task<TrainingJobV1> StartJobAsync(TrainingRequestV1 request, CancellationToken token)
    {
        var parent = request.ParentId == null ? null : (await db.TrainingJobsAsync(token, request.ParentId)).SingleOrDefault();
        var (job, input) = TrainingPlan.Create(request, parent, clock.UtcNow);
        if (!engine.Bases().Contains(request.BaseModel)) throw new ArgumentException("学習用ベースがありません。");
        await engine.SaveAsync(job, input, token);
        await db.StoreTrainingAsync(job, null, token);
        return job;
    }

    public async Task<TrainingJobV1> CancelJobAsync(string id, CancellationToken token)
    {
        while (true)
        {
            var job = (await db.TrainingJobsAsync(token, id)).SingleOrDefault()
                ?? throw new ApiRequestException(404, "TRAINING_NOT_FOUND", "履歴がありません。");
            if (job.State is not ("running" or "queued")) return job;
            var cancelled = job with { State = "cancelled" };
            if (!await db.StoreTrainingAsync(cancelled, job.State, token)) continue;
            lock (gate)
                if (active is { } current && current.Id == id) current.Source.Cancel();
            return cancelled;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try
            {
                foreach (var prior in await db.TrainingJobsAsync(stoppingToken, interrupted: true))
                    await ReconcileAsync(prior, "学習が中断されました。", stoppingToken);
                var queued = (await db.TrainingJobsAsync(stoppingToken, ready: clock.UtcNow)).SingleOrDefault();
                if (queued != null) await RunAsync(queued, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is SqlitePersistenceException or IOException or UnauthorizedAccessException)
            {
                // Keep interrupted jobs durable until storage is available for reconciliation.
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task ReconcileAsync(TrainingJobV1 job, string reason, CancellationToken token)
    {
        var published = job.State == "publishing" && await engine.IsPublishedAsync(job, token);
        var result = published ? job with { State = "succeeded", Progress = 100 } :
            job with { State = "failed", Error = reason, InstallationId = null };
        await db.StoreTrainingAsync(result, job.State, token);
    }

    public async Task RunAsync(TrainingJobV1 queued, CancellationToken stoppingToken)
    {
        if (queued.State != "queued" || queued.Due > clock.UtcNow) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromHours(24));
        var job = queued with { State = "running" };
        lock (gate)
        {
            if (active != null) return;
            active = (job.Id, timeout);
        }
        try
        {
            if (!await db.StoreTrainingAsync(job, "queued", timeout.Token)) return;
            var ready = await engine.PrepareAsync(job, async percent =>
            {
                job = job with { Progress = percent };
                if (!await db.StoreTrainingAsync(job, "running", timeout.Token)) timeout.Cancel();
            }, timeout.Token);
            var publishing = ready with { State = "publishing", Progress = 99 };
            if (!await db.StoreTrainingAsync(publishing, "running", timeout.Token)) return;
            job = publishing;
            engine.Publish(job);
            await db.StoreTrainingAsync(job with { State = "succeeded", Progress = 100 }, "publishing", CancellationToken.None);
        }
        catch (Exception ex)
        {
            var reason = ex switch
            {
                OperationCanceledException => "制限時間超過または中断",
                TrainingFailure failure => failure.Message,
                _ => "学習に失敗しました。ファイル、空き容量と学習環境を確認してください。"
            };
            await ReconcileAsync(job, reason, CancellationToken.None);
        }
        finally { lock (gate) active = null; }
    }
}
