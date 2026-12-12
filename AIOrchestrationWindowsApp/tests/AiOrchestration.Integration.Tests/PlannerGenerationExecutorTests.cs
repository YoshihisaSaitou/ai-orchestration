using System.Runtime.CompilerServices;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Integration.Tests;

public sealed class PlannerGenerationExecutorTests
{
    private const string ValidPlan = """
        {"plan_schema_version":"task-plan-v1","tasks":[{"task_key":"answer","type":"general","title":"Answer","objective":"Produce a bounded answer","dependencies":[],"required_capabilities":[],"acceptance_criteria":["Answer is bounded"],"risk_level":"low","max_attempts":2}]}
        """;

    [Fact]
    public async Task ValidOutputBecomesCanonicalPlanWithoutRuntimeSchema()
    {
        var runtime = new SequenceRuntime([Events(ValidPlan)]);
        var startedAt = new DateTimeOffset(2026, 8, 30, 1, 0, 0, TimeSpan.Zero);

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_planner",
            Context(),
            startedAt,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.ErrorCode);
        Assert.Equal("task-plan-v1", result.Plan!.PlanSchemaVersion);
        Assert.Equal("answer", Assert.Single(result.Plan.Tasks).TaskKey);
        var request = Assert.Single(runtime.Requests);
        Assert.Equal("planner_run_planner_initial", request.RequestId);
        Assert.Null(request.JsonSchema);
        Assert.Equal(startedAt.AddSeconds(120), request.Deadline);
        Assert.Contains("Return one JSON object only", request.Messages[0].PublicText, StringComparison.Ordinal);
        Assert.Contains("Plan this request", request.Messages[1].PublicText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidOutputGetsExactlyOneRepairWithinSameDeadline()
    {
        var runtime = new SequenceRuntime([Events("not-json"), Events(ValidPlan)]);
        var startedAt = DateTimeOffset.UtcNow;

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_planner",
            Context(),
            startedAt,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(2, runtime.Requests.Count);
        Assert.Equal("planner_run_planner_repair", runtime.Requests[1].RequestId);
        Assert.All(runtime.Requests, request => Assert.Equal(RoleOutputFormat.Planner, request.OutputFormat));
        Assert.Equal(runtime.Requests[0].Deadline, runtime.Requests[1].Deadline);
        Assert.Contains("previous response failed", runtime.Requests[1].Messages[1].PublicText, StringComparison.Ordinal);
        Assert.Contains("not-json", runtime.Requests[1].Messages[1].PublicText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SecondInvalidOutputReturnsSafeFailureWithoutPlan()
    {
        var withUnknownField = ValidPlan.TrimEnd('}', '\r', '\n') + ",\"unknown\":true}";
        var runtime = new SequenceRuntime([Events("```json\n{}\n```"), Events(withUnknownField)]);

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_planner",
            Context(),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Null(result.Plan);
        Assert.Equal("PLANNER_INVALID_OUTPUT", result.ErrorCode);
        Assert.Equal(2, runtime.Requests.Count);
    }

    [Fact]
    public async Task RepairPromptTruncatesInvalidOutputToRuntimeMessageLimit()
    {
        var runtime = new SequenceRuntime([Events(new string('x', 65_536)), Events(ValidPlan)]);

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_planner",
            Context(),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(2, runtime.Requests.Count);
        Assert.All(
            runtime.Requests.SelectMany(request => request.Messages),
            message => Assert.InRange(message.PublicText.Length, 1, 32_768));
        Assert.Equal(32_768, runtime.Requests[1].Messages[1].PublicText.Length);
    }

    [Fact]
    public async Task UnrepresentableInitialRequestFailsSafelyWithoutCallingRuntime()
    {
        var runtime = new SequenceRuntime([]);

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_planner",
            Context() with { RequestText = new string('x', 32_768) },
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("PLANNER_INVALID_OUTPUT", result.ErrorCode);
        Assert.Empty(runtime.Requests);
    }

    [Fact]
    public async Task RuntimeAndReasoningFailuresAreNormalized()
    {
        var failedRuntime = new SequenceRuntime([], new LocalModelRuntimeException(
            "PROVIDER_PRIVATE_DETAIL",
            "private detail",
            retryable: true));
        var runtimeFailure = await CreateExecutor(failedRuntime).ExecuteAsync(
            "worker_planner",
            Context(),
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var unsupportedRuntime = new SequenceRuntime([]);
        var reasoningFailure = await CreateExecutor(unsupportedRuntime).ExecuteAsync(
            "worker_planner",
            Context() with { ReasoningMode = "enabled" },
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal("PLANNER_RUNTIME_FAILED", runtimeFailure.ErrorCode);
        Assert.Equal("PLANNER_REASONING_MODE_UNSUPPORTED", reasoningFailure.ErrorCode);
        Assert.Empty(unsupportedRuntime.Requests);
    }

    [Fact]
    public async Task CancellationPropagatesWithoutTerminalResult()
    {
        var runtime = new BlockingRuntime();
        using var cancellation = new CancellationTokenSource();
        var execution = CreateExecutor(runtime).ExecuteAsync(
            "worker_planner",
            Context(),
            DateTimeOffset.UtcNow,
            cancellation.Token);

        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
    }

    private static PlannerGenerationExecutor CreateExecutor(ILocalModelRuntime runtime) => new(
        runtime,
        new PlannerGenerationOptions(true, "local-model", 4096, TimeSpan.FromSeconds(120)));

    private static WorkerPlannerContextResponseV1 Context() => new(
        "planner-context-v1",
        "run_planner",
        2,
        "Plan this request",
        "model_default");

    private static IReadOnlyList<LocalModelGenerationEvent> Events(string output) =>
    [
        new("output_delta", output, null, null),
        new("completed", null, new LocalModelUsage(8, 4, 12), "stop"),
    ];

    private sealed class SequenceRuntime(
        IReadOnlyList<IReadOnlyList<LocalModelGenerationEvent>> sequences,
        LocalModelRuntimeException? failure = null) : ILocalModelRuntime
    {
        public List<LocalModelGenerationRequest> Requests { get; } = [];

        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
            LocalModelGenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var index = Requests.Count;
            Requests.Add(request);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                throw failure;
            }
            foreach (var item in sequences[index])
            {
                yield return item;
            }
        }
    }

    private sealed class BlockingRuntime : ILocalModelRuntime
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
