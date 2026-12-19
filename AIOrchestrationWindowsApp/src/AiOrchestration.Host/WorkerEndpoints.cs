using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Rag;
using AiOrchestration.Application.Routing;
using AiOrchestration.Application.Runs;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Host;

public static class WorkerEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/v1/worker/work-items/acquire", AcquireAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/lease", RenewAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/routing", StartRoutingAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/routing/decision", DecideRoutingAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/plan", CommitPlanAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/planner/context", GetPlannerContextAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/plan/failure", CommitPlanFailureAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/tasks/acquire", AcquireTaskAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/task-attempts/{attemptId}/complete", CompleteTaskAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/run-outcome", CommitRunOutcomeAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/critic/context", GetCriticContextAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/critic/result", CommitCriticResultAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/critic/failure", CommitCriticFailureAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/judge/context",
            async (string workItemId, WorkerRoutingRequestV1 request, IJudgeRepository repo, IRagStorage store, CancellationToken ct) =>
            {
                var context = await repo.ReadJudgeContextAsync(workItemId, request, ct);
                var rag = await store.ContextAsync(request.RunId, ct);
                return rag == null ? context : context with { Rag = rag };
            });
        app.MapPost("/api/v1/worker/work-items/{workItemId}/judge/result",
            CommitJudgeResultAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/verifier/context", GetVerifierContextAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/verifier/result", CommitVerifierResultAsync);
    }

    private static async Task<IResult> CommitJudgeResultAsync(string workItemId, HttpRequest http,
        IJudgeRepository repository, CancellationToken cancellationToken)
    {
        JudgeResultV1? result;
        try
        {
            result = await http.ReadFromJsonAsync<JudgeResultV1>(JudgeJson.Strict, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            throw new ArgumentException("Invalid Judge result JSON.");
        }
        if (result is null) throw new ArgumentException("Judge result is required.");
        return Results.Ok(await repository.CommitJudgeAsync(workItemId, result, cancellationToken));
    }

    private static async Task<IResult> AcquireAsync(
        WorkerLeaseRequestV1 request,
        WorkerQueueService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.AcquireAsync(request, cancellationToken));

    private static async Task<IResult> RenewAsync(
        string workItemId,
        WorkerLeaseRequestV1 request,
        WorkerQueueService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.RenewAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> StartRoutingAsync(
        string workItemId,
        WorkerRoutingRequestV1 request,
        WorkerQueueService service,
        CancellationToken cancellationToken)
    {
        var run = await service.StartRoutingAsync(workItemId, request, cancellationToken);
        return Results.Ok(run);
    }

    private static async Task<IResult> DecideRoutingAsync(
        string workItemId,
        WorkerRoutingDecisionRequestV1 request,
        RoutingDecisionService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.DecideAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> CommitPlanAsync(
        string workItemId,
        WorkerPlanCommitRequestV1 request,
        PlanCommitService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.CommitAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> GetPlannerContextAsync(
        string workItemId,
        WorkerPlannerContextRequestV1 request,
        PlannerService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.GetContextAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> CommitPlanFailureAsync(
        string workItemId,
        WorkerPlanFailureRequestV1 request,
        PlannerService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.FailAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> AcquireTaskAsync(
        string workItemId,
        WorkerTaskAcquireRequestV1 request,
        TaskAttemptService service, IRagStorage storage,
        CancellationToken cancellationToken)
    {
        var result = await service.AcquireAsync(workItemId, request, cancellationToken);
        if (result.TaskAttempt is not { } attempt) return Results.Ok(result);
        var rag = await storage.ContextAsync(request.RunId, cancellationToken);
        return Results.Ok(result with { TaskAttempt = attempt with { Rag = rag } });
    }

    private static async Task<IResult> CompleteTaskAsync(
        string workItemId,
        string attemptId,
        WorkerTaskCompleteRequestV1 request,
        TaskAttemptService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.CompleteAsync(workItemId, attemptId, request, cancellationToken));

    private static async Task<IResult> CommitRunOutcomeAsync(
        string workItemId,
        WorkerRunOutcomeRequestV1 request,
        RunTaskOutcomeService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.CommitAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> GetCriticContextAsync(
        string workItemId,
        WorkerCriticContextRequestV1 request,
        CriticReviewService service, IRagStorage storage,
        CancellationToken cancellationToken)
    {
        var context = await service.GetContextAsync(workItemId, request, cancellationToken);
        var rag = await storage.ContextAsync(context.RunId, cancellationToken);
        return Results.Ok(rag == null ? context : context with { Rag = rag });
    }

    private static async Task<IResult> CommitCriticResultAsync(
        string workItemId,
        WorkerCriticResultRequestV1 request,
        CriticReviewService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.CommitAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> CommitCriticFailureAsync(
        string workItemId,
        WorkerCriticFailureRequestV1 request,
        CriticReviewService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.FailGenerationAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> GetVerifierContextAsync(
        string workItemId,
        WorkerVerifierContextRequestV1 request,
        VerifierService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.GetContextAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> CommitVerifierResultAsync(
        string workItemId,
        WorkerVerifierResultRequestV1 request,
        VerifierService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.CommitAsync(workItemId, request, cancellationToken));
}
