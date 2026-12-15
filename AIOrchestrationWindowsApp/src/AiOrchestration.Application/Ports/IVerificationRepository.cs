using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Ports;

public sealed record VerificationCandidateData(
    string Id,
    string RunId,
    string ProjectId,
    string PublicOutputHash,
    string PublicOutput,
    string SourceTaskId);

public sealed record PersistedVerificationBatchData(
    string Id,
    string WorkItemId,
    string RunId,
    string AnswerCandidateId,
    string VerificationHash,
    string ResponseJson,
    string CommittedByWorkerId);

public sealed record VerificationSnapshot(
    RunExecution Run,
    string WorkItemId,
    string WorkType,
    string WorkState,
    string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAt,
    VerificationCandidateData Candidate,
    string? SourceReviewId,
    string? SourceReviewDecision,
    PersistedVerificationBatchData? PersistedBatch);

public sealed record VerificationBatchData(
    string Id,
    string ProjectId,
    string RunId,
    string WorkItemId,
    string AnswerCandidateId,
    string? SourceCriticReviewId,
    string CommittedByWorkerId,
    string ContextSchemaVersion,
    string ResultSchemaVersion,
    string VerifierVersion,
    string VerificationHash,
    string ResponseJson,
    string? NextWorkItemId,
    DateTimeOffset CreatedAt);

public sealed record ClaimData(
    string Id,
    string ProjectId,
    string RunId,
    string? TaskId,
    string AnswerCandidateId,
    string VerificationBatchId,
    string ClaimKey,
    string Text,
    string ClaimType,
    DateTimeOffset CreatedAt);

public sealed record VerificationData(
    string Id,
    string VerificationBatchId,
    string ClaimId,
    string Method,
    string Status,
    string? Observed,
    DateTimeOffset VerifiedAt,
    string VerifierVersion);

public sealed record VerificationCommit(
    RunExecution Run,
    long ExpectedRunVersion,
    string WorkItemId,
    string WorkerId,
    string ExpectedCandidateId,
    string ExpectedCandidateOutputHash,
    string? ExpectedSourceReviewId,
    VerificationBatchData Batch,
    IReadOnlyList<ClaimData> Claims,
    IReadOnlyList<VerificationData> Verifications,
    WorkItem? NextWorkItem,
    IReadOnlyList<RunEventRecord> Events,
    IReadOnlyList<OutboxMessage> OutboxMessages,
    DateTimeOffset CommittedAt);

public interface IVerificationRepository
{
    Task<VerificationSnapshot?> GetVerificationSnapshotAsync(
        string workItemId,
        string runId,
        CancellationToken cancellationToken);

    Task CommitVerificationAsync(
        VerificationCommit commit,
        CancellationToken cancellationToken);
}
