using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Ports;

public sealed record CriticRequirementData(
    string TaskKey,
    string Objective,
    IReadOnlyList<string> AcceptanceCriteria);

public sealed record CriticCandidateData(
    string Id,
    string RunId,
    string ProjectId,
    string PublicOutputHash,
    string PublicOutput);

public sealed record PersistedCriticReviewData(
    string Id,
    string WorkItemId,
    string RunId,
    string AnswerCandidateId,
    string ReviewHash,
    string ResponseJson,
    string CommittedByWorkerId);

public sealed record CriticReviewSnapshot(
    RunExecution Run,
    string WorkItemId,
    string WorkType,
    string WorkState,
    string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAt,
    CriticCandidateData Candidate,
    string RequestText,
    IReadOnlyList<CriticRequirementData> Requirements,
    PersistedCriticReviewData? PersistedReview);

public sealed record CriticReviewData(
    string Id,
    string ProjectId,
    string RunId,
    string WorkItemId,
    string AnswerCandidateId,
    string CommittedByWorkerId,
    string ResultSchemaVersion,
    string Decision,
    string FindingsJson,
    string ReviewHash,
    string ResponseJson,
    string? NextWorkItemId,
    DateTimeOffset CreatedAt);

public sealed record CriticReviewCommit(
    RunExecution Run,
    long ExpectedRunVersion,
    string WorkItemId,
    string WorkerId,
    string ExpectedCandidateId,
    string ExpectedCandidateOutputHash,
    CriticReviewData Review,
    WorkItem? NextWorkItem,
    IReadOnlyList<RunEventRecord> Events,
    IReadOnlyList<OutboxMessage> OutboxMessages,
    DateTimeOffset CommittedAt);

public sealed record CriticGenerationFailureCommit(
    RunExecution Run,
    long ExpectedRunVersion,
    string WorkItemId,
    string WorkerId,
    string ErrorCode,
    RunEventRecord Event,
    OutboxMessage OutboxMessage,
    DateTimeOffset CommittedAt);

public interface ICriticReviewRepository
{
    Task<CriticReviewSnapshot?> GetCriticReviewSnapshotAsync(
        string workItemId,
        string runId,
        CancellationToken cancellationToken);

    Task CommitCriticReviewAsync(
        CriticReviewCommit commit,
        CancellationToken cancellationToken);

    Task CommitCriticGenerationFailureAsync(
        CriticGenerationFailureCommit commit,
        CancellationToken cancellationToken);
}
