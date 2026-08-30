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
        app.MapPost("/api/v1/worker/work-items/{workItemId}/tasks/acquire", AcquireTaskAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/task-attempts/{attemptId}/complete", CompleteTaskAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/run-outcome", CommitRunOutcomeAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/critic/context", GetCriticContextAsync);
        app.MapPost("/api/v1/worker/work-items/{workItemId}/critic/result", CommitCriticResultAsync);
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

    private static async Task<IResult> AcquireTaskAsync(
        string workItemId,
        WorkerTaskAcquireRequestV1 request,
        TaskAttemptService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.AcquireAsync(workItemId, request, cancellationToken));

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
        CriticReviewService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.GetContextAsync(workItemId, request, cancellationToken));

    private static async Task<IResult> CommitCriticResultAsync(
        string workItemId,
        WorkerCriticResultRequestV1 request,
        CriticReviewService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.CommitAsync(workItemId, request, cancellationToken));
}
