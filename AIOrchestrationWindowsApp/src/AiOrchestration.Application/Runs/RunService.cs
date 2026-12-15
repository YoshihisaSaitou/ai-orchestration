using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed class RunService(
    IRunRepository repository,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<RunSnapshotResponseV1> GetAsync(
        string runId,
        CancellationToken cancellationToken)
    {
        var snapshot = Map(await LoadAsync(runId, cancellationToken));
        return snapshot.State == "failed"
            ? snapshot with { Failure = await repository.ReadRunFailureAsync(runId, cancellationToken) }
            : snapshot;
    }

    public async Task<(RunSnapshotResponseV1 Response, string ProjectId)> CancelAsync(
        string runId,
        CancellationToken cancellationToken)
    {
        var run = await LoadAsync(runId, cancellationToken);
        if (run.IsTerminal)
        {
            throw new RunTerminalException("A terminal Run cannot be cancelled.");
        }

        var expectedVersion = run.Version;
        var now = clock.UtcNow;
        run.Cancel(now);
        var payload = JsonSerializer.Serialize(
            new RunPhaseChangedEventV1(run.Id, "cancelled", now.ToUniversalTime()),
            JsonOptions);
        var runEvent = new RunEventRecord(
            idGenerator.NewId("evt"),
            run.Id,
            0,
            "run.phase.changed.v1",
            1,
            payload,
            "public",
            now);
        var outbox = new OutboxMessage(
            idGenerator.NewId("obx"),
            "run",
            run.Id,
            "run.phase.changed.v1",
            1,
            payload,
            now,
            now);
        await repository.CancelRunAsync(run, expectedVersion, runEvent, outbox, cancellationToken);
        return (Map(run), run.ProjectId);
    }

    public async Task<IReadOnlyList<RunEventV1>> GetEventsAfterAsync(
        string runId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken)
    {
        if (afterSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(afterSequence));
        }

        if (limit is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(limit));
        }

        _ = await LoadAsync(runId, cancellationToken);
        var events = await repository.GetRunEventsAfterAsync(runId, afterSequence, limit, cancellationToken);
        return [.. events.Select(item => new RunEventV1(
            item.Sequence,
            item.EventType,
            item.PayloadJson))];
    }

    private async Task<RunExecution> LoadAsync(string runId, CancellationToken cancellationToken) =>
        await repository.GetRunAsync(runId, cancellationToken)
        ?? throw new ResourceNotFoundException("RUN_NOT_FOUND", "The Run was not found.");

    private static RunSnapshotResponseV1 Map(RunExecution run) => new(
        run.Id,
        run.ProjectId,
        run.ChatId,
        run.ChatBranchId,
        run.RequestMessageId,
        run.SystemPromptVersionId,
        run.ReasoningMode,
        run.ExecutionProfile,
        FormatState(run.State),
        run.CompletionReason,
        run.CreatedAt,
        run.UpdatedAt,
        run.Version);

    private static string FormatState(RunState state) => state switch
    {
        RunState.SimpleExecution => "simple_execution",
        RunState.AwaitingApproval => "awaiting_approval",
        _ => state.ToString().ToLowerInvariant(),
    };

    private sealed record RunPhaseChangedEventV1(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("phase")] string Phase,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt);
}
