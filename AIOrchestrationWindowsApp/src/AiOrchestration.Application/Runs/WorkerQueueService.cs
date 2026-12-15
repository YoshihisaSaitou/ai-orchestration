using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed class WorkerQueueService(
    IRunRepository repository,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private const int MinimumLeaseSeconds = 1;
    private const int MaximumLeaseSeconds = 300;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WorkerAcquireResponseV1> AcquireAsync(
        WorkerLeaseRequestV1 request,
        CancellationToken cancellationToken)
    {
        Validate(request);
        var workTypes = request.WorkTypes is null or { Count: 0 }
            ? new[] { "run.execute.v1" }
            : request.WorkTypes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var now = clock.UtcNow;
        var lease = await repository.TryAcquireRunWorkAsync(
            request.WorkerId,
            workTypes,
            request.SupportsRoleModels,
            request.SupportsAgentSelection,
            request.SupportsUserAgents,
            now,
            now.AddSeconds(request.LeaseDurationSeconds),
            cancellationToken);
        return new WorkerAcquireResponseV1(lease is null ? null : Map(lease));
    }

    public async Task<WorkerWorkItemV1> RenewAsync(
        string workItemId,
        WorkerLeaseRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateWorkItemId(workItemId);
        Validate(request);
        var now = clock.UtcNow;
        var lease = await repository.RenewRunWorkLeaseAsync(
            workItemId,
            request.WorkerId,
            now,
            now.AddSeconds(request.LeaseDurationSeconds),
            cancellationToken);
        return Map(lease);
    }

    public async Task<RunSnapshotResponseV1> StartRoutingAsync(
        string workItemId,
        WorkerRoutingRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateWorkItemId(workItemId);
        ValidateWorkerId(request.WorkerId);
        if (string.IsNullOrWhiteSpace(request.RunId))
        {
            throw new ArgumentException("run_id is required.", nameof(request));
        }

        if (request.ExpectedRunVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "expected_run_version must be non-negative.");
        }

        var run = await repository.GetRunAsync(request.RunId, cancellationToken)
            ?? throw new ResourceNotFoundException("RUN_NOT_FOUND", "The Run was not found.");
        var now = clock.UtcNow;
        if (run.State == RunState.Routing)
        {
            if (request.ExpectedRunVersion != run.Version
                && request.ExpectedRunVersion != run.Version - 1)
            {
                throw new RunTransitionConflictException("The routing replay does not match the current Run version.");
            }

            await repository.ValidateRunWorkLeaseAsync(
                workItemId,
                request.WorkerId,
                request.RunId,
                now,
                cancellationToken);
            return Map(run);
        }

        if (run.State != RunState.Accepted || run.Version != request.ExpectedRunVersion)
        {
            throw new RunTransitionConflictException("The Run cannot transition to routing from its current state or version.");
        }

        var expectedVersion = run.Version;
        run.StartRouting(now);
        var payload = JsonSerializer.Serialize(
            new RunPhaseChangedEventV1(run.Id, "routing", now.ToUniversalTime()),
            JsonOptions);
        var routingEvent = new RunEventRecord(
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
        await repository.StartRunRoutingAsync(
            workItemId,
            request.WorkerId,
            run,
            expectedVersion,
            now,
            routingEvent,
            outbox,
            cancellationToken);
        return Map(run);
    }

    private static void Validate(WorkerLeaseRequestV1 request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateWorkerId(request.WorkerId);
        if (request.LeaseDurationSeconds is < MinimumLeaseSeconds or > MaximumLeaseSeconds)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                $"lease_duration_seconds must be between {MinimumLeaseSeconds} and {MaximumLeaseSeconds}.");
        }

        if (request.WorkTypes is { Count: > 4 }
            || request.WorkTypes is not null && request.WorkTypes.Any(
                workType => workType is not "run.execute.v1" and not "run.review.v1" and not "run.verify.v1" and not "run.judge.v1"))
        {
            throw new ArgumentException("work_types may contain only run.execute.v1, run.review.v1, run.verify.v1, and run.judge.v1.", nameof(request));
        }
    }

    private static void ValidateWorkerId(string workerId)
    {
        if (string.IsNullOrEmpty(workerId)
            || workerId.Length > 100
            || workerId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
        {
            throw new ArgumentException("worker_id must contain 1-100 ASCII letters, digits, dots, hyphens, or underscores.", nameof(workerId));
        }
    }

    private static void ValidateWorkItemId(string workItemId)
    {
        if (string.IsNullOrWhiteSpace(workItemId) || workItemId.Length > 40)
        {
            throw new ArgumentException("work_item_id is invalid.", nameof(workItemId));
        }
    }

    private static WorkerWorkItemV1 Map(RunWorkLease lease) => new(
        lease.WorkItemId,
        lease.WorkType,
        lease.RunId,
        JsonSerializer.Deserialize<JsonElement>(lease.PayloadJson, JsonOptions),
        lease.AttemptCount,
        lease.MaxAttempts,
        lease.LeaseExpiresAt,
        FormatState(lease.RunState),
        lease.RunVersion,
        ExecutionModels(lease));

    private static Contracts.Models.RoleModelsV1? ExecutionModels(RunWorkLease lease)
    {
        if (lease.RoleModelsJson == null) return null;
        var models = JsonSerializer.Deserialize<Contracts.Models.RoleModelsV1>(lease.RoleModelsJson)!.ForExecution();
        return lease.WorkType == "run.execute.v1" ? models : models with { UserAgents = null };
    }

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
