using AiOrchestration.Application.Ports;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Orchestrator.Worker;

public sealed class RuntimeStatusReporter(HttpClient http, string? endpointFile,
    ILocalModelRuntimeProbe? runtime, LoadedModelV1? identity, ILogger<RuntimeStatusReporter> logger, SwitchableRuntime? switchable = null) : BackgroundService
{
    private readonly Guid instance = switchable?.Instance ?? Guid.NewGuid();

    public static async Task<WorkerModelReportV1> ObserveAsync(ILocalModelRuntimeProbe? probe,
        LoadedModelV1? identity, CancellationToken token)
    {
        if (probe == null || identity == null) return new("unloaded", null, DateTimeOffset.UtcNow);
        try
        {
            var observation = await probe.ProbeAsync(new(identity.ModelId, TimeSpan.FromSeconds(2)), token);
            if (observation.Health == "healthy" && observation.ModelId == identity.ModelId)
                return new("loaded", identity, DateTimeOffset.UtcNow);
        }
        catch (LocalModelRuntimeException) { /* An unavailable runtime is reported below. */ }
        return new("unknown", null, DateTimeOffset.UtcNow);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        long sequence = 0;
        do
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                var client = await LocalHostDiscovery.ConnectAsync(http, endpointFile, deadline.Token);
                var session = switchable?.Current;
                var report = await ObserveAsync(session ?? runtime, session?.Identity ?? identity, deadline.Token);
                await client.ReportWorkerModelAsync(instance, report with { Sequence = ++sequence, CanSwitch = switchable != null }, deadline.Token);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug("Worker model status update failed ({Type}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
