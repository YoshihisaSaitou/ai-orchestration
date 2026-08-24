namespace AiOrchestration.Contracts.Routing;

public sealed record RoutingFeatureV1(string Name, decimal Value);

public sealed record RoutingCandidateV1(
    string Key,
    string Route,
    decimal BaseScore,
    string SelectionSummary);

public sealed record DecideRoutingRequestV1(
    string FeatureSchemaVersion,
    IReadOnlyList<RoutingFeatureV1> Features,
    IReadOnlyList<RoutingCandidateV1> EligibleCandidates);

public sealed record ScoredRoutingCandidateV1(
    string Key,
    string Route,
    decimal Score,
    int Rank,
    string SelectionSummary);

public sealed record RoutingDecisionResponseV1(
    string PolicyVersion,
    string FeatureSchemaVersion,
    string SelectedCandidateKey,
    string Route,
    IReadOnlyList<ScoredRoutingCandidateV1> Candidates,
    IReadOnlyList<string> ReasonCodes);
