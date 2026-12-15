using System.Text.Json;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed class PlannerService(
    IPlanRepository repository,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, string> CompletionReasons =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PLANNER_INVALID_OUTPUT"] = "planner_invalid_output",
            ["PLANNER_RUNTIME_FAILED"] = "planner_runtime_failed",
            ["PLANNER_REASONING_MODE_UNSUPPORTED"] = "planner_reasoning_mode_unsupported",
        };

    public async Task<WorkerPlannerContextResponseV1> GetContextAsync(
        string workItemId,
        WorkerPlannerContextRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateCommon(workItemId, request.WorkerId, request.RunId, request.ExpectedRunVersion);
        if (!string.Equals(request.ContextSchemaVersion, "planner-context-v1", StringComparison.Ordinal))
        {
            throw new ArgumentException("context_schema_version must be planner-context-v1.", nameof(request));
        }

        var snapshot = await repository.GetPlannerContextSnapshotAsync(workItemId, request.RunId, cancellationToken)
            ?? throw new PlannerConflictException("PLANNER_CONTEXT_CONFLICT", "The Planner context is unavailable.");
        EnsureActive(snapshot, request.WorkerId, request.ExpectedRunVersion, clock.UtcNow, "PLANNER_CONTEXT_CONFLICT");
        return new WorkerPlannerContextResponseV1(
            "planner-context-v1",
            snapshot.Run.Id,
            snapshot.Run.Version,
            snapshot.RequestText,
            snapshot.Run.ReasoningMode);
    }

    public async Task<WorkerPlanFailureResponseV1> FailAsync(
        string workItemId,
        WorkerPlanFailureRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateCommon(workItemId, request.WorkerId, request.RunId, request.ExpectedRunVersion);
        if (!string.Equals(request.ResultSchemaVersion, "planner-generation-result-v1", StringComparison.Ordinal))
        {
            throw new ArgumentException("result_schema_version must be planner-generation-result-v1.", nameof(request));
        }

        request.GenerationModel?.Validate();
        if (!CompletionReasons.TryGetValue(request.ErrorCode, out var completionReason))
        {
            throw new ArgumentException("error_code is not an allowed Planner failure code.", nameof(request));
        }

        var snapshot = await repository.GetPlannerContextSnapshotAsync(workItemId, request.RunId, cancellationToken)
            ?? throw new PlannerConflictException("PLANNER_RESULT_CONFLICT", "The Planner failure context is unavailable.");
        if (snapshot.Run.State == RunState.Failed)
        {
            return Replay(snapshot, request, completionReason);
        }

        EnsureActive(snapshot, request.WorkerId, request.ExpectedRunVersion, clock.UtcNow, "PLANNER_RESULT_CONFLICT");
        var now = clock.UtcNow;
        var expectedVersion = snapshot.Run.Version;
        snapshot.Run.FailPlanning(completionReason, now);
        var payload = JsonSerializer.Serialize(new
        {
            run_id = snapshot.Run.Id,
            state = "failed",
            error_code = request.ErrorCode,
            generation_model = request.GenerationModel,
            occurred_at = now,
        }, JsonOptions);
        var runEvent = new RunEventRecord(
            idGenerator.NewId("evt"),
            snapshot.Run.Id,
            0,
            "run.failed.v1",
            1,
            payload,
            "public",
            now);
        var outbox = new OutboxMessage(
            idGenerator.NewId("obx"),
            "run",
            snapshot.Run.Id,
            runEvent.EventType,
            runEvent.EventVersion,
            payload,
            now,
            now);
        var commit = new PlannerFailureCommit(
            snapshot.Run,
            expectedVersion,
            workItemId,
            request.WorkerId,
            request.ErrorCode,
            runEvent,
            outbox,
            now);
        try
        {
            await repository.CommitPlannerFailureAsync(commit, cancellationToken);
        }
        catch (WorkLeaseLostException)
        {
            var replay = await repository.GetPlannerContextSnapshotAsync(workItemId, request.RunId, cancellationToken);
            if (replay?.Run.State == RunState.Failed)
            {
                return Replay(replay, request, completionReason);
            }
            throw;
        }

        return Response(snapshot.Run, request.ErrorCode);
    }

    private static void EnsureActive(
        PlannerContextSnapshot snapshot,
        string workerId,
        long expectedRunVersion,
        DateTimeOffset now,
        string conflictCode)
    {
        if (snapshot.WorkType != "run.execute.v1"
            || snapshot.WorkState != "running"
            || snapshot.LeaseOwner != workerId
            || snapshot.LeaseExpiresAt is null
            || snapshot.LeaseExpiresAt <= now)
        {
            throw new WorkLeaseLostException("The Planner Lease is missing, expired, terminal, or owned by another Worker.");
        }

        if (snapshot.Run.State != RunState.Planning || snapshot.Run.Version != expectedRunVersion)
        {
            throw new PlannerConflictException(conflictCode, "The Run cannot accept Planner activity from its current state or version.");
        }
    }

    private static WorkerPlanFailureResponseV1 Replay(
        PlannerContextSnapshot snapshot,
        WorkerPlanFailureRequestV1 request,
        string completionReason)
    {
        if (!string.Equals(snapshot.Run.CompletionReason, completionReason, StringComparison.Ordinal)
            || request.ExpectedRunVersion != snapshot.Run.Version
                && request.ExpectedRunVersion != snapshot.Run.Version - 1)
        {
            throw new PlannerConflictException("PLANNER_RESULT_CONFLICT", "The persisted Planner failure does not match the replay request.");
        }

        return Response(snapshot.Run, request.ErrorCode);
    }

    private static WorkerPlanFailureResponseV1 Response(RunExecution run, string errorCode) =>
        new("failed", run.Version, "failed", errorCode);

    private static void ValidateCommon(
        string workItemId,
        string workerId,
        string runId,
        long expectedRunVersion)
    {
        if (string.IsNullOrWhiteSpace(workItemId) || workItemId.Length > 40)
        {
            throw new ArgumentException("work_item_id is invalid.", nameof(workItemId));
        }

        if (string.IsNullOrEmpty(workerId)
            || workerId.Length > 100
            || workerId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
        {
            throw new ArgumentException("worker_id is invalid.", nameof(workerId));
        }

        if (string.IsNullOrWhiteSpace(runId) || expectedRunVersion < 0)
        {
            throw new ArgumentException("run_id and a non-negative expected_run_version are required.", nameof(runId));
        }
    }
}
