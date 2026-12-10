using System.Runtime.CompilerServices;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Integration.Tests;

public sealed class CriticGenerationExecutorTests
{
    private const string ValidAccepted = """
        {"result_schema_version":"critic-result-v1","decision":"accepted","findings":[{"finding_key":"requirements_satisfied","category":"requirement","severity":"info","code":"REQUIREMENTS_SATISFIED","evidence_gap":false,"revision_instruction":null}]}
        """;

    [Fact]
    public async Task ValidOutputBecomesBoundedCriticResult()
    {
        var runtime = new SequenceRuntime([Events(ValidAccepted)]);
        var startedAt = new DateTimeOffset(2026, 9, 1, 1, 0, 0, TimeSpan.Zero);

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_critic",
            "wrk_critic123",
            Context(),
            startedAt,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Null(result.ErrorCode);
        Assert.Equal("accepted", result.Result!.Decision);
        Assert.Equal("ans_critic123", result.Result.AnswerCandidateId);
        var request = Assert.Single(runtime.Requests);
        Assert.Equal("critic_run_critic123_initial", request.RequestId);
        Assert.Equal(startedAt.AddSeconds(120), request.Deadline);
        Assert.Null(request.JsonSchema);
        Assert.Contains("Return one JSON object only", request.Messages[0].PublicText, StringComparison.Ordinal);
        Assert.DoesNotContain(request.Messages, message => message.PublicText.Contains("private reasoning", StringComparison.OrdinalIgnoreCase)
            && message.Role != "system");
    }

    [Fact]
    public async Task InvalidOutputGetsExactlyOneRepairWithinSameDeadline()
    {
        var runtime = new SequenceRuntime([Events("not-json"), Events(ValidAccepted)]);

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_critic",
            "wrk_critic123",
            Context(),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(2, runtime.Requests.Count);
        Assert.Equal("critic_run_critic123_repair", runtime.Requests[1].RequestId);
        Assert.Equal(runtime.Requests[0].Deadline, runtime.Requests[1].Deadline);
        Assert.Contains(runtime.Requests[1].Messages, message => message.Role == "assistant" && message.PublicText == "not-json");
        Assert.Contains(runtime.Requests[1].Messages, message => message.PublicText.Contains("previous response failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SecondInvalidOutputReturnsSafeFailureWithoutResult()
    {
        var invalidDecision = ValidAccepted.Replace("\"accepted\"", "\"revision_required\"", StringComparison.Ordinal);
        var runtime = new SequenceRuntime([Events("```json\n{}\n```"), Events(invalidDecision)]);

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_critic",
            "wrk_critic123",
            Context(),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Null(result.Result);
        Assert.Equal("CRITIC_INVALID_OUTPUT", result.ErrorCode);
        Assert.Equal(2, runtime.Requests.Count);
    }

    [Fact]
    public async Task OversizedContextFailsBeforeRuntimeInvocation()
    {
        var runtime = new SequenceRuntime([]);
        var requirements = Enumerable.Range(0, 4)
            .Select(index => new WorkerCriticRequirementV1(
                $"task_{index}",
                new string('o', 20_000),
                [new string('a', 8_000)]))
            .ToArray();

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_critic",
            "wrk_critic123",
            Context() with
            {
                RequestText = new string('r', 16_000),
                CandidateText = new string('c', 16_000),
                Requirements = requirements,
            },
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal("CRITIC_CONTEXT_TOO_LARGE", result.ErrorCode);
        Assert.Empty(runtime.Requests);
    }

    [Fact]
    public async Task ExactInitialAggregateBoundaryRemainsRepairableWithinRuntimeTotalLimit()
    {
        var probeRuntime = new SequenceRuntime([Events(ValidAccepted)]);
        var context = Context();
        _ = await CreateExecutor(probeRuntime).ExecuteAsync(
            "worker_critic",
            "wrk_critic123",
            context,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var probeMessages = Assert.Single(probeRuntime.Requests).Messages;
        var remaining = checked(98_304 - probeMessages.Sum(message => message.PublicText.Length));
        var candidateAddition = Math.Min(remaining, 32_768 - probeMessages[2].PublicText.Length);
        remaining -= candidateAddition;
        var requestAddition = Math.Min(remaining, 32_768 - probeMessages[1].PublicText.Length);
        remaining -= requestAddition;
        var requirementAddition = Math.Min(remaining, 32_768 - probeMessages[3].PublicText.Length);
        remaining -= requirementAddition;
        Assert.Equal(0, remaining);
        var requirement = Assert.Single(context.Requirements);
        var boundaryContext = context with
        {
            RequestText = context.RequestText + new string('r', requestAddition),
            CandidateText = context.CandidateText + new string('c', candidateAddition),
            Requirements =
            [
                requirement with
                {
                    Objective = requirement.Objective + new string('o', requirementAddition),
                },
            ],
        };
        var runtime = new SequenceRuntime([Events("not-json"), Events(ValidAccepted)]);

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_critic",
            "wrk_critic123",
            boundaryContext,
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(98_304, runtime.Requests[0].Messages.Sum(message => message.PublicText.Length));
        Assert.InRange(runtime.Requests[1].Messages.Count, 1, 64);
        Assert.InRange(runtime.Requests[1].Messages.Sum(message => message.PublicText.Length), 1, 131_072);
        Assert.All(
            runtime.Requests[1].Messages,
            message => Assert.InRange(message.PublicText.Length, 1, 32_768));
    }

    [Fact]
    public async Task RuntimeFailureIsNormalized()
    {
        var runtime = new SequenceRuntime([], new LocalModelRuntimeException(
            "PROVIDER_PRIVATE_DETAIL",
            "private detail",
            retryable: true));

        var result = await CreateExecutor(runtime).ExecuteAsync(
            "worker_critic",
            "wrk_critic123",
            Context(),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal("CRITIC_RUNTIME_FAILED", result.ErrorCode);
    }

    [Fact]
    public async Task CancellationPropagatesWithoutTerminalResult()
    {
        var runtime = new BlockingRuntime();
        using var cancellation = new CancellationTokenSource();
        var execution = CreateExecutor(runtime).ExecuteAsync(
            "worker_critic",
            "wrk_critic123",
            Context(),
            DateTimeOffset.UtcNow,
            cancellation.Token);

        await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
    }

    private static CriticGenerationExecutor CreateExecutor(ILocalModelRuntime runtime) => new(
        runtime,
        new CriticGenerationOptions(true, "local-model", 2048, TimeSpan.FromSeconds(120)));

    private static WorkerCriticContextResponseV1 Context() => new(
        "critic-context-v1",
        "run_critic123",
        4,
        "ans_critic123",
        "sha256:" + new string('a', 64),
        "Answer the request",
        "A bounded candidate",
        [new WorkerCriticRequirementV1("answer", "Produce an answer", ["The answer is bounded"])],
        0,
        2);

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
