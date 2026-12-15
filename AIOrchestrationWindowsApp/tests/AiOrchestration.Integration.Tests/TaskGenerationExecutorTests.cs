using System.Net;
using AiOrchestration.Contracts.Models;
using System.Runtime.CompilerServices;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Orchestrator.Worker;

namespace AiOrchestration.Integration.Tests;

public sealed class TaskGenerationExecutorTests
{
    [Fact]
    public async Task BuildsFixedPublicPromptAndReturnsBoundedGenerationResult()
    {
        var runtime = new RecordingRuntime([
            new LocalModelGenerationEvent("output_delta", "Local ", null, null),
            new LocalModelGenerationEvent("output_delta", "answer", null, null),
            new LocalModelGenerationEvent("completed", null, new LocalModelUsage(8, 2, 10), "stop"),
        ]);
        var executor = CreateExecutor(runtime);
        var startedAt = new DateTimeOffset(2026, 8, 28, 12, 0, 0, TimeSpan.Zero);

        var result = await executor.ExecuteAsync(
            "worker_generation",
            "run_generation",
            3,
            CreateAttempt(),
            startedAt,
            CancellationToken.None);

        Assert.Equal("succeeded", result.Outcome);
        Assert.Equal("task-generation-result-v1", result.ResultSchemaVersion);
        Assert.Equal("MODEL_GENERATION_COMPLETED", result.ResultCode);
        Assert.Equal("Local answer", result.PublicOutput);
        Assert.Equal("local-model", result.RuntimeModelId);
        Assert.Equal("worker-task-text-v1", result.PromptTemplateVersion);
        Assert.Equal(new WorkerTaskUsageV1(8, 2, 10), result.Usage);
        var request = Assert.Single(runtime.Requests);
        Assert.Equal("generation_atm_generation", request.RequestId);
        Assert.Equal(LocalModelReasoningMode.ModelDefault, request.ReasoningMode);
        Assert.Equal(2048, request.MaxOutputTokens);
        Assert.Null(request.JsonSchema);
        Assert.Equal(startedAt.AddSeconds(120), request.Deadline);
        Assert.Equal("system", request.Messages[0].Role);
        Assert.Contains("Do not expose private reasoning", request.Messages[0].PublicText, StringComparison.Ordinal);
        Assert.Equal(
            "Task type:\ngeneral\nObjective:\nCreate a public answer\nAcceptance criteria:\n1. Be bounded\n2. Be public",
            request.Messages[1].PublicText);
    }

    [Fact]
    public async Task UnsupportedReasoningFailsWithoutCallingRuntime()
    {
        var runtime = new RecordingRuntime([]);
        var executor = CreateExecutor(runtime);

        var result = await executor.ExecuteAsync(
            "worker_generation",
            "run_generation",
            3,
            CreateAttempt() with { ReasoningMode = "enabled" },
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal("failed", result.Outcome);
        Assert.Equal("MODEL_REASONING_MODE_UNSUPPORTED", result.ErrorCode);
        Assert.Empty(runtime.Requests);
    }

    [Fact]
    public async Task NormalizedRuntimeFailureBecomesSafeFailedResult()
    {
        var runtime = new RecordingRuntime([], new LocalModelRuntimeException(
            "MODEL_TIMEOUT",
            "safe",
            retryable: true,
            HttpStatusCode.RequestTimeout));
        var executor = CreateExecutor(runtime);

        var result = await executor.ExecuteAsync(
            "worker_generation",
            "run_generation",
            3,
            CreateAttempt(),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal("failed", result.Outcome);
        Assert.Equal("MODEL_TIMEOUT", result.ErrorCode);
        Assert.Null(result.PublicOutput);
        Assert.Null(result.Usage);
    }

    [Fact]
    public async Task CallerCancellationPropagatesWithoutCreatingTerminalResult()
    {
        var runtime = new CancellingRuntime();
        var executor = CreateExecutor(runtime);
        using var cancellation = new CancellationTokenSource();
        var execution = executor.ExecuteAsync(
            "worker_generation",
            "run_generation",
            3,
            CreateAttempt(),
            DateTimeOffset.UtcNow,
            cancellation.Token);

        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
    }

    [Fact]
    public async Task UserAgentsGiveIndependentAdviceWithinOneDeadlineAndOnlyWorkerOutputIsPublished()
    {
        static RecordingRuntime Respond(string text) => new([
            new("output_delta", text, null, null), new("completed", null, null, "stop")]);
        var first = Respond("提案A");
        var second = Respond("提案B");
        var writer = Respond("final");
        UserAgentV1[] agents = [
            new($"agent_{Guid.CreateVersion7():N}", "担当A", "check style", "default", true),
            new($"agent_{Guid.CreateVersion7():N}", "休止", "ignored", "skip", false),
            new($"agent_{Guid.CreateVersion7():N}", "担当B", "check logic", new('b', 64), true)];
        var executor = CreateExecutor(writer);
        var result = await executor.ExecuteAsync("worker", "run", 1, CreateAttempt(), DateTimeOffset.UtcNow,
            default, agents, id => CreateExecutor(id == "default" ? first : second));
        Assert.Equal("final", result.PublicOutput);
        var a = Assert.Single(first.Requests);
        var b = Assert.Single(second.Requests);
        var final = Assert.Single(writer.Requests);
        Assert.Equal(agents[0].Id, a.AgentId);
        Assert.Equal("担当B", b.AgentName);
        Assert.Equal(128, a.MaxOutputTokens);
        Assert.Equal(128, b.MaxOutputTokens);
        Assert.False(a.HasAgentAdvice);
        Assert.True(final.HasAgentAdvice);
        Assert.Null(final.AgentId);
        Assert.Equal(2048, final.MaxOutputTokens);
        Assert.Equal(a.Deadline, b.Deadline);
        Assert.Equal(a.Deadline, final.Deadline);
        Assert.Equal(a.Messages[1], b.Messages[1]);
        Assert.Contains("check style", a.Messages[0].PublicText);
        Assert.Contains("check logic", b.Messages[0].PublicText);
        Assert.DoesNotContain("提案A", b.Messages[1].PublicText);
        Assert.Contains("提案A", final.Messages[1].PublicText);
        Assert.Contains("提案B", final.Messages[1].PublicText);
        Assert.DoesNotContain("check logic", final.Messages[1].PublicText);

        var failed = await executor.ExecuteAsync("worker", "run", 1, CreateAttempt(), DateTimeOffset.UtcNow,
            default, agents, _ => CreateExecutor(Respond(" ")));
        Assert.Equal("failed", failed.Outcome);
        Assert.Null(failed.PublicOutput);
        Assert.Equal(agents[0].Id, failed.FailedRole);
        Assert.Null(result.FailedRole);
        var later = await executor.ExecuteAsync("worker", "run", 1, CreateAttempt(), DateTimeOffset.UtcNow,
            default, agents, id => CreateExecutor(Respond(id == "default" ? "ok" : " ")));
        Assert.Equal(agents[2].Id, later.FailedRole);
        var writerFailure = await CreateExecutor(Respond(" ")).ExecuteAsync("worker", "run", 1,
            CreateAttempt(), DateTimeOffset.UtcNow, default, agents, _ => CreateExecutor(Respond("ok")));
        Assert.Equal("worker", writerFailure.FailedRole);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync("worker", "run", 1,
            CreateAttempt(), DateTimeOffset.UtcNow, new CancellationToken(true), agents));
        Assert.Single(writer.Requests);
    }

    [Theory]
    [InlineData(0, 1024, 0)]
    [InlineData(1, 1024, 128)]
    [InlineData(2, 1024, 128)]
    [InlineData(3, 1024, 85)]
    [InlineData(4, 1024, 64)]
    [InlineData(4, 16, 16)]
    public async Task UserAgentsShareAllowanceAndLeaveWriterLimitIntact(int count, int limit, int expected)
    {
        var runtime = new RecordingRuntime([new("output_delta", "ok", null, null), new("completed", null, null, "stop")]);
        var agents = Enumerable.Range(1, UserAgentV1.Limit).Select(i =>
            new UserAgentV1($"agent_{Guid.CreateVersion7():N}", $"担当{i}", "check", "default", i <= count)).ToArray();
        var executor = new TaskGenerationExecutor(runtime, new(true, "local-model", limit));
        var result = await executor.ExecuteAsync("worker", "run", 1, CreateAttempt(), DateTimeOffset.UtcNow, default, agents);
        Assert.Equal("succeeded", result.Outcome);
        Assert.Equal(count + 1, runtime.Requests.Count);
        var writer = runtime.Requests[^1];
        Assert.Equal(count > 0, writer.HasAgentAdvice);
        Assert.Equal(limit, writer.MaxOutputTokens);
        Assert.All(runtime.Requests.Take(count), request =>
        {
            Assert.Equal(expected, request.MaxOutputTokens);
            Assert.Equal(writer.Deadline, request.Deadline);
        });
    }

    private static TaskGenerationExecutor CreateExecutor(ILocalModelRuntime runtime) => new(
        runtime,
        new WorkerGenerationOptions(true, "local-model", 2048, TimeSpan.FromSeconds(120)));

    private static WorkerTaskAttemptV1 CreateAttempt() => new(
        "atm_generation",
        "tsk_generation",
        "generate",
        1,
        "running",
        1,
        DateTimeOffset.UtcNow.AddSeconds(30),
        "general",
        "Create a public answer",
        ["Be bounded", "Be public"],
        "model_default");

    private sealed class RecordingRuntime(
        IReadOnlyList<LocalModelGenerationEvent> events,
        LocalModelRuntimeException? failure = null) : ILocalModelRuntime
    {
        public List<LocalModelGenerationRequest> Requests { get; } = [];

        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
            LocalModelGenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                throw failure;
            }
            foreach (var item in events)
            {
                yield return item;
            }
        }
    }

    private sealed class CancellingRuntime : ILocalModelRuntime
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
            LocalModelGenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }
}
