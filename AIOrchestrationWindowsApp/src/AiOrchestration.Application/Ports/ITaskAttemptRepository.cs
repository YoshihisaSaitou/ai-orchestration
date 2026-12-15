using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Ports;

public sealed record TaskAttemptData(
    string Id,
    string WorkItemId,
    string TaskId,
    string RunId,
    string ProjectId,
    int AttemptNumber,
    string State,
    string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAt,
    string? CompletionSchemaVersion,
    string? CompletionHash,
    string? CompletionResponseJson,
    string? ResultCode,
    string? ErrorCode,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long Version,
    string? RuntimeModelId = null,
    string? PromptTemplateVersion = null,
    string? PublicOutput = null,
    string? PublicOutputHash = null,
    string? UsageJson = null,
    string? FinishReason = null);

public sealed record TaskAttemptAcquisitionSnapshot(
    RunExecution Run,
    DateTimeOffset WorkLeaseExpiresAt,
    TaskAttemptData? RunningAttempt,
    PlanTaskData? RunningTask,
    PlanTaskData? NextReadyTask);

public sealed record TaskAttemptCompletionSnapshot(
    RunExecution Run,
    TaskAttemptData Attempt,
    PlanTaskData Task,
    IReadOnlyList<PlanTaskData> DependentsReadyOnSuccess);

public sealed record TaskAttemptAcquireCommit(
    long ExpectedRunVersion,
    PlanTaskData Task,
    long ExpectedTaskVersion,
    TaskAttemptData Attempt,
    RunEventRecord Event,
    OutboxMessage OutboxMessage);

public sealed record TaskAttemptCompleteCommit(
    long ExpectedRunVersion,
    PlanTaskData Task,
    long ExpectedTaskVersion,
    TaskAttemptData Attempt,
    long ExpectedAttemptVersion,
    IReadOnlyList<PlanTaskData> NewlyReadyTasks,
    IReadOnlyList<RunEventRecord> Events,
    IReadOnlyList<OutboxMessage> OutboxMessages,
    string? FailedRole = null);

public interface ITaskAttemptRepository
{
    Task<TaskAttemptAcquisitionSnapshot> GetAcquisitionSnapshotAsync(
        string workItemId,
        string workerId,
        string runId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task AcquireTaskAttemptAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        TaskAttemptAcquireCommit commit,
        CancellationToken cancellationToken);

    Task<TaskAttemptData> ReassignTaskAttemptAsync(
        string workItemId,
        string workerId,
        string runId,
        string attemptId,
        long expectedAttemptVersion,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task<TaskAttemptCompletionSnapshot?> GetCompletionSnapshotAsync(
        string attemptId,
        CancellationToken cancellationToken);

    Task CompleteTaskAttemptAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        TaskAttemptCompleteCommit commit,
        CancellationToken cancellationToken);
}
