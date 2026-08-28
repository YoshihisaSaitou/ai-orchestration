using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Ports;

public sealed record AnswerCandidateData(
    string Id,
    string RunId,
    string ProjectId,
    string SourceTaskId,
    string SourceAttemptId,
    string PublicOutputHash,
    string State,
    DateTimeOffset CreatedAt);

public sealed record RunTaskOutcomeData(
    string Id,
    string WorkItemId,
    string RunId,
    string CommittedByWorkerId,
    string OutcomeSchemaVersion,
    string OutcomeKind,
    string OutcomeHash,
    string? AnswerCandidateId,
    string ResponseJson,
    DateTimeOffset CreatedAt);

public sealed record RunTaskOutcomeSnapshot(
    RunExecution Run,
    IReadOnlyList<PlanTaskData> Tasks,
    IReadOnlyList<PlanDependencyData> Dependencies,
    IReadOnlyList<TaskAttemptData> LatestAttempts,
    RunTaskOutcomeData? ExistingOutcome);

public sealed record RunTaskOutcomeCommit(
    long ExpectedRunVersion,
    RunExecution Run,
    IReadOnlyList<PlanTaskData> CancelledTasks,
    AnswerCandidateData? AnswerCandidate,
    RunTaskOutcomeData Outcome,
    WorkItem? ReviewWorkItem,
    IReadOnlyList<RunEventRecord> Events,
    IReadOnlyList<OutboxMessage> OutboxMessages);

public interface IRunTaskOutcomeRepository
{
    Task<RunTaskOutcomeSnapshot> GetRunTaskOutcomeSnapshotAsync(
        string workItemId,
        string runId,
        CancellationToken cancellationToken);

    Task CommitRunTaskOutcomeAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        RunTaskOutcomeCommit commit,
        CancellationToken cancellationToken);
}
