using AiOrchestration.Client;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Orchestrator.Worker;

public sealed record OrchestrationWorkerOptions(
    string? EndpointFilePath,
    int LeaseDurationSeconds,
    TimeSpan IdlePollInterval);

public sealed class OrchestrationWorker(
    HttpClient httpClient,
    OrchestrationWorkerOptions options,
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
                var routingVersion = workItem.RunVersion;
                if (string.Equals(workItem.RunState, "accepted", StringComparison.Ordinal))
                {
                    var started = await client.StartWorkerRoutingAsync(
                        workItem.WorkItemId,
                        new WorkerRoutingRequestV1(_workerId, workItem.RunId, workItem.RunVersion),
                        stoppingToken);
                    routingVersion = started.Value.Version;
                }

                var decision = await client.DecideWorkerRoutingAsync(
                    workItem.WorkItemId,
                    new WorkerRoutingDecisionRequestV1(_workerId, workItem.RunId, routingVersion),
                    stoppingToken);
                logger.LogInformation(
                    "Worker acquired {WorkType} and durably recorded {Route} routing for Run {RunId}; Model and Tool execution remain disabled in this slice.",
                    workItem.WorkType,
                    decision.Value.Route,
                    workItem.RunId);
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
