using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;

namespace AiOrchestration.Orchestrator.Worker;

// The worker loop owns this state. Only the fixed request runs in the background.
internal sealed class QuotePromptWarmup
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private bool polled;
    private CancellationTokenSource? cancellation;
    private Task? pending;

    internal ValueTask OnPollAsync(bool idle, WorkerGenerationOptions? options, ILocalModelRuntime? session,
        string? loadedModel, bool cacheEnabled, CancellationToken stopping)
    {
        var first = !polled;
        polled = true;
        if (!idle || pending is { IsCompleted: true }) return StopAsync();
        if (!first || !cacheEnabled || session == null || stopping.IsCancellationRequested ||
            options is not { Enabled: true, EnableQuoteWarmup: true, ModelId: not null } ||
            options.ModelId != loadedModel) return ValueTask.CompletedTask;

        cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        cancellation.CancelAfter(Limit);
        pending = PrepareAsync(session, options.ModelId, cancellation.Token);
        return ValueTask.CompletedTask;
    }

    internal async ValueTask StopAsync()
    {
        if (pending == null) return;
        var work = pending;
        using var source = cancellation!;
        pending = null;
        cancellation = null;
        if (!work.IsCompleted) source.Cancel();
        await work;
    }

    private static async Task PrepareAsync(ILocalModelRuntime session, string modelId, CancellationToken token)
    {
        var task = PlanCommitService.DirectTask();
        var prefix = TaskGenerationExecutor.QuoteObjective(task.Type, task.AcceptanceCriteria, string.Empty);
        var request = new LocalModelGenerationRequest("quote-warmup", modelId,
            [new("system", TaskGenerationExecutor.QuoteSystemPrompt), new("user", prefix)],
            LocalModelReasoningMode.ModelDefault, 1, null, DateTimeOffset.UtcNow.Add(Limit))
        {
            IsPromptWarmup = true
        };
        try
        {
            // Use the already loaded session directly. Never switch models or publish a result.
            await foreach (var _ in session.GenerateAsync(request, token)) { }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // This optional request has no Run to fail or retry. Do not log provider content.
            Console.Error.WriteLine($"Quote prompt preparation skipped ({error.GetType().Name}).");
        }
    }
}
