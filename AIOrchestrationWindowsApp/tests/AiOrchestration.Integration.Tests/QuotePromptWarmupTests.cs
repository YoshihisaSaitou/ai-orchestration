using System.Runtime.CompilerServices;
using System.Text.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Orchestrator.Worker;

namespace AiOrchestration.Integration.Tests;

public sealed class QuotePromptWarmupTests
{
    private static readonly WorkerGenerationOptions Enabled = new(true, "local") { EnableQuoteWarmup = true };

    [Theory]
    [InlineData(false, true, true, true, "local")]
    [InlineData(true, false, true, true, "local")]
    [InlineData(true, true, false, true, "local")]
    [InlineData(true, true, true, false, "local")]
    [InlineData(true, true, true, true, "another")]
    public async Task IneligibleFirstPollSkipsPreparationForThisProcess(bool idle, bool generate, bool warm,
        bool cache, string model)
    {
        var runtime = new Probe();
        var warmup = new QuotePromptWarmup();
        await warmup.OnPollAsync(idle, Enabled with { Enabled = generate, EnableQuoteWarmup = warm },
            runtime, model, cache, default);
        await warmup.OnPollAsync(true, Enabled, runtime, "local", true, default);
        await warmup.StopAsync();
        Assert.Empty(runtime.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyStaticPrefixIsPreparedOnceEvenAfterFailure(bool fail)
    {
        var runtime = new Probe(fail: fail);
        var warmup = new QuotePromptWarmup();
        var before = DateTimeOffset.UtcNow;
        await warmup.OnPollAsync(true, Enabled, runtime, "local", true, default);
        await warmup.OnPollAsync(true, Enabled, runtime, "local", true, default);
        await warmup.StopAsync();
        var request = Assert.Single(runtime.Calls);
        Assert.True(request.IsPromptWarmup);
        Assert.Null(request.AgentId);
        Assert.Null(request.RunId);
        Assert.Equal(1, request.MaxOutputTokens);
        Assert.InRange(request.Deadline, before.AddSeconds(10), DateTimeOffset.UtcNow.AddSeconds(10));
        Assert.Equal(2, request.Messages.Count);
        Assert.Equal(TaskGenerationExecutor.QuoteSystemPrompt, request.Messages[0].PublicText);
        Assert.Contains("Tip:", request.Messages[0].PublicText);
        Assert.Contains("Check:", request.Messages[0].PublicText);
        var prefix = request.Messages[1].PublicText;
        using var json = JsonDocument.Parse(prefix);
        var task = PlanCommitService.DirectTask();
        Assert.Equal(task.Type, json.RootElement.GetProperty("task").GetString());
        Assert.Equal(task.AcceptanceCriteria, json.RootElement.GetProperty("criteria").Deserialize<string[]>());
        Assert.Equal(string.Empty, json.RootElement.GetProperty("question").GetString());
        Assert.Equal(3, json.RootElement.EnumerateObject().Count());
        var real = TaskGenerationExecutor.QuoteObjective(task.Type, task.AcceptanceCriteria, "別の質問");
        const string fixedPart = """{"task":"general","criteria":["Address the full request."],"question":""";
        Assert.Equal(fixedPart + "\"\"}", prefix);
        Assert.Equal(fixedPart + "\"別の質問\"}", real);
    }

    [Theory]
    [InlineData("work")]
    [InlineData("switch")]
    [InlineData("shutdown")]
    public async Task PendingPreparationIsCancelledAndDrainedBeforeRealWorkOrShutdown(string action)
    {
        var runtime = new Probe(block: true);
        var warmup = new QuotePromptWarmup();
        using var stop = new CancellationTokenSource();
        await warmup.OnPollAsync(true, Enabled, runtime, "local", true, stop.Token);
        await warmup.OnPollAsync(true, Enabled, runtime, "local", true, stop.Token);
        Assert.False(runtime.Finished);
        if (action == "shutdown") stop.Cancel();
        if (action == "work") await warmup.OnPollAsync(false, Enabled, runtime, "local", true, stop.Token);
        else await warmup.StopAsync();
        Assert.True(runtime.Finished);
        await warmup.OnPollAsync(true, Enabled, runtime, "local", true, default);
        await warmup.StopAsync();
        Assert.Single(runtime.Calls);
    }

    private sealed class Probe(bool fail = false, bool block = false) : ILocalModelRuntime
    {
        public List<LocalModelGenerationRequest> Calls { get; } = [];
        public bool Finished { get; private set; }
        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(LocalModelGenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Calls.Add(request);
            try
            {
                if (fail) throw new LocalModelRuntimeException("MODEL_TIMEOUT", "timeout", true);
                if (block) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                yield return new("output_delta", "discard", null, null);
                yield return new("completed", null, null, "length");
            }
            finally { Finished = true; }
        }
    }
}
