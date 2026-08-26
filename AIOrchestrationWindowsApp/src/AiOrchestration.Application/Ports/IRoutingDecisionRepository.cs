using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Routing;

namespace AiOrchestration.Application.Ports;

public sealed record ActiveRoutingPolicy(
    string DeploymentId,
    string PolicyVersionId,
    string PolicyVersion,
    string PolicyType,
    string FeatureSchemaId,
    string FeatureSchemaVersion);

public sealed record RoutingDecisionData(
    string Id,
    string RunId,
    string PolicyVersionId,
    string PolicyVersion,
    string FeatureSchemaId,
    string FeatureSchemaVersion,
    string FeatureSnapshotJson,
    string SelectedCandidateId,
    string SelectedCandidateKey,
    RouteKind Route,
    IReadOnlyList<string> ReasonCodes,
    DateTimeOffset CreatedAt);

public sealed record RoutingCandidateData(
    string Id,
    string DecisionId,
    string CandidateKey,
    RouteKind Route,
    string HardFilterStatus,
    string HardFilterReasonsJson,
    string ScoreJson,
    int Rank,
    DateTimeOffset CreatedAt);

public sealed record RoutingDecisionCommit(
    ActiveRoutingPolicy ActivePolicy,
    RunExecution Run,
    long ExpectedRunVersion,
    RoutingDecisionData Decision,
    IReadOnlyList<RoutingCandidateData> Candidates,
    IReadOnlyList<RunEventRecord> Events,
    IReadOnlyList<OutboxMessage> OutboxMessages);

public interface IRoutingDecisionRepository
{
    Task<ActiveRoutingPolicy> GetActiveRoutingPolicyAsync(CancellationToken cancellationToken);

    Task<RoutingDecisionData?> GetActiveRoutingDecisionAsync(
        string runId,
        CancellationToken cancellationToken);

    Task CommitRoutingDecisionAsync(
        string workItemId,
        string workerId,
        DateTimeOffset now,
        RoutingDecisionCommit commit,
        CancellationToken cancellationToken);
}
