using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Ports;

public sealed record PlanData(
    string Id,
    string RunId,
    string SchemaVersion,
    string ContentHash,
    int TaskCount,
    DateTimeOffset CreatedAt);

public sealed record PlanTaskData(
    string Id,
    string PlanId,
    string RunId,
    string ProjectId,
    string TaskKey,
    string Type,
    string Title,
    string Objective,
    string AcceptanceCriteriaJson,
    string RequiredCapabilitiesJson,
    string RiskLevel,
    string State,
    int PlanPosition,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long Version);

public sealed record PlanDependencyData(
    string PlanId,
    string TaskId,
    string DependsOnTaskId);

public sealed record PersistedPlan(
    PlanData Plan,
    IReadOnlyList<PlanTaskData> Tasks,
    IReadOnlyList<PlanDependencyData> Dependencies);

public sealed record PlanCommit(
    RunExecution Run,
    long ExpectedRunVersion,
    PlanData Plan,
    IReadOnlyList<PlanTaskData> Tasks,
    IReadOnlyList<PlanDependencyData> Dependencies,
    IReadOnlyList<RunEventRecord> Events,
    IReadOnlyList<OutboxMessage> OutboxMessages);

public sealed record PlannerContextSnapshot(
    RunExecution Run,
    string WorkItemId,
    string WorkType,
    string WorkState,
    string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAt,
    string RequestText);

public sealed record PlannerFailureCommit(
    RunExecution Run,
    long ExpectedRunVersion,
    string WorkItemId,
    string WorkerId,
    string ErrorCode,
    RunEventRecord Event,
    OutboxMessage OutboxMessage,
    DateTimeOffset CommittedAt);

public interface IPlanRepository
{
    Task<PersistedPlan?> GetPlanAsync(string runId, CancellationToken cancellationToken);

    Task<PlannerContextSnapshot?> GetPlannerContextSnapshotAsync(
        string workItemId,
        string runId,
        CancellationToken cancellationToken);

    Task CommitPlanAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        PlanCommit commit,
        CancellationToken cancellationToken);

    Task CommitPlannerFailureAsync(
        PlannerFailureCommit commit,
        CancellationToken cancellationToken);
}
