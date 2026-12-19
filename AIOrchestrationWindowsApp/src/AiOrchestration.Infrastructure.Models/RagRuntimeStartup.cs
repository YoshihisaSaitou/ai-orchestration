using AiOrchestration.Application.Ports;

namespace AiOrchestration.Infrastructure.Models;

internal static class RagRuntimeStartup
{
    public static async Task WaitAsync(ILocalModelRuntimeProbe runtime, string alias, CancellationToken deadline)
    {
        var request = new LocalModelProbeRequest(alias, TimeSpan.FromSeconds(2));
        while (true)
        {
            deadline.ThrowIfCancellationRequested();
            try
            {
                var probe = await runtime.ProbeAsync(request, deadline);
                if (probe.Health == "healthy" && probe.ModelId == alias) return;
            }
            catch (LocalModelRuntimeException e) when (e.Retryable &&
                (e.Code == "MODEL_TIMEOUT" || (e.Code == "MODEL_RUNTIME_UNAVAILABLE" && e.InnerException != null)))
            {
                // A single probe can expire during model loading. An exited process has no transport exception.
            }
            await Task.Delay(200, deadline);
        }
    }
}
