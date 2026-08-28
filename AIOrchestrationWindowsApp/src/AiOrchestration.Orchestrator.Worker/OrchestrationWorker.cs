using AiOrchestration.Client;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Orchestrator.Worker;

public sealed record OrchestrationWorkerOptions(
    string? EndpointFilePath,
    int LeaseDurationSeconds,
    TimeSpan IdlePollInterval,
    WorkerGenerationOptions? Generation = null);

public sealed class OrchestrationWorker(
    HttpClient httpClient,
    OrchestrationWorkerOptions options,
    TaskGenerationExecutor generationExecutor,
    ILogger<OrchestrationWorker> logger) : BackgroundService
{
    private readonly string _workerId = $"worker_{Guid.CreateVersion7():N}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var client = await LocalHostDiscovery.ConnectAsync(
                    httpClient,
                    options.EndpointFilePath,
                    stoppingToken);
                var request = new WorkerLeaseRequestV1(_workerId, options.LeaseDurationSeconds);
                var acquired = await client.AcquireWorkerWorkAsync(request, stoppingToken);
                if (acquired.Value.WorkItem is null)
                {
                    await Task.Delay(options.IdlePollInterval, stoppingToken);
                    continue;
                }

                var workItem = acquired.Value.WorkItem;
                if (string.Equals(workItem.RunState, "executing", StringComparison.Ordinal))
                {
                    if (options.Generation?.Enabled != true)
                    {
                        logger.LogWarning(
                            "Worker generation is disabled for executing Run {RunId}; retaining the Lease without acquiring a Task.",
                            workItem.RunId);
                        await HoldLeaseAsync(client, workItem.WorkItemId, request, stoppingToken);
                        continue;
                    }

                    await ExecuteTasksAsync(client, workItem, request, stoppingToken);
                    continue;
                }

                var routingVersion = workItem.RunVersion;
                if (string.Equals(workItem.RunState, "accepted", StringComparison.Ordinal))
                {
                    var started = await client.StartWorkerRoutingAsync(
                        workItem.WorkItemId,
                        new WorkerRoutingRequestV1(_workerId, workItem.RunId, workItem.RunVersion),
                        stoppingToken);
                    routingVersion = started.Value.Version;
                }

                if (string.Equals(workItem.RunState, "accepted", StringComparison.Ordinal)
                    || string.Equals(workItem.RunState, "routing", StringComparison.Ordinal))
                {
                    var decision = await client.DecideWorkerRoutingAsync(
                        workItem.WorkItemId,
                        new WorkerRoutingDecisionRequestV1(_workerId, workItem.RunId, routingVersion),
                        stoppingToken);
                    logger.LogInformation(
                        "Worker acquired {WorkType} and durably recorded {Route} routing for Run {RunId}; Planner generation remains disabled in this slice.",
                        workItem.WorkType,
                        decision.Value.Route,
                        workItem.RunId);
                }
                await HoldLeaseAsync(client, workItem.WorkItemId, request, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (LocalApiException exception) when (exception.Error.Code == "WORK_LEASE_LOST")
            {
                logger.LogWarning("Worker lost its current lease and will return to acquisition.");
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    "Worker Queue connection or processing failed with {ExceptionType}; retrying after the bounded poll interval.",
                    exception.GetType().Name);
                await Task.Delay(options.IdlePollInterval, stoppingToken);
            }
        }
    }

    private async Task ExecuteTasksAsync(
        LocalApiClient client,
        WorkerWorkItemV1 workItem,
        WorkerLeaseRequestV1 leaseRequest,
        CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var acquired = await client.AcquireWorkerTaskAsync(
                workItem.WorkItemId,
                new WorkerTaskAcquireRequestV1(_workerId, workItem.RunId, workItem.RunVersion),
                stoppingToken);
            var attempt = acquired.Value.TaskAttempt;
            if (attempt is null)
            {
                var outcome = await client.CommitWorkerRunOutcomeAsync(
                    workItem.WorkItemId,
                    new WorkerRunOutcomeRequestV1(
                        _workerId,
                        workItem.RunId,
                        workItem.RunVersion,
                        "run-task-outcome-v1"),
                    stoppingToken);
                logger.LogInformation(
                    "Worker committed post-Task outcome {RunState} for Run {RunId}; answer content remains excluded from logs.",
                    outcome.Value.RunState,
                    workItem.RunId);
                return;
            }

            var completion = await GenerateWithLeaseAsync(
                client,
                workItem,
                leaseRequest,
                attempt,
                stoppingToken);
            var committed = await client.CompleteWorkerTaskAsync(
                workItem.WorkItemId,
                attempt.AttemptId,
                completion,
                stoppingToken);
            logger.LogInformation(
                "Worker committed {Outcome} for Task Attempt {AttemptId} in Run {RunId}; public output content remains excluded from logs.",
                committed.Value.AttemptState,
                committed.Value.AttemptId,
                workItem.RunId);
        }
    }

    private async Task<WorkerTaskCompleteRequestV1> GenerateWithLeaseAsync(
        LocalApiClient client,
        WorkerWorkItemV1 workItem,
        WorkerLeaseRequestV1 leaseRequest,
        WorkerTaskAttemptV1 attempt,
        CancellationToken stoppingToken)
    {
        using var generationCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var generation = generationExecutor.ExecuteAsync(
            _workerId,
            workItem.RunId,
            workItem.RunVersion,
            attempt,
            DateTimeOffset.UtcNow,
            generationCancellation.Token);
        var renewal = RenewDuringGenerationAsync(
            client,
            workItem.WorkItemId,
            leaseRequest,
            generationCancellation.Token);

        var completed = await Task.WhenAny(generation, renewal);
        if (completed == renewal)
        {
            generationCancellation.Cancel();
            try
            {
                await generation;
            }
            catch (OperationCanceledException) when (generationCancellation.IsCancellationRequested)
            {
            }
            await renewal;
            throw new InvalidOperationException("Lease renewal ended without a terminal outcome.");
        }

        var result = await generation;
        generationCancellation.Cancel();
        try
        {
            await renewal;
        }
        catch (OperationCanceledException) when (generationCancellation.IsCancellationRequested)
        {
        }
        return result;
    }

    private async Task RenewDuringGenerationAsync(
        LocalApiClient client,
        string workItemId,
        WorkerLeaseRequestV1 request,
        CancellationToken cancellationToken)
    {
        var renewalInterval = TimeSpan.FromSeconds(Math.Max(1, options.LeaseDurationSeconds / 2));
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(renewalInterval, cancellationToken);
            await client.RenewWorkerLeaseAsync(workItemId, request, cancellationToken);
        }
    }

    private async Task HoldLeaseAsync(
        LocalApiClient client,
        string workItemId,
        WorkerLeaseRequestV1 request,
        CancellationToken cancellationToken)
    {
        var renewalInterval = TimeSpan.FromSeconds(Math.Max(1, options.LeaseDurationSeconds / 2));
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(renewalInterval, cancellationToken);
            await client.RenewWorkerLeaseAsync(workItemId, request, cancellationToken);
        }
    }
}
