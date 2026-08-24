using AiOrchestration.Domain.Common;

namespace AiOrchestration.Domain.Routing;

public enum RouteKind
{
    Simple,
    Standard,
    Complex,
}

public sealed record RoutingFeature(string Name, decimal Value);

public sealed class RoutingFeatureSnapshot
{
    public RoutingFeatureSnapshot(string schemaVersion, IEnumerable<RoutingFeature> features)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaVersion);
        SchemaVersion = schemaVersion;
        Features = [.. features.OrderBy(item => item.Name, StringComparer.Ordinal)];
        if (Features.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != Features.Count)
        {
            throw new DomainException("ROUTING_FEATURE_DUPLICATE", "Routing feature names must be unique.");
        }
    }

    public string SchemaVersion { get; }

    public IReadOnlyList<RoutingFeature> Features { get; }
}

public sealed class EligibleRoutingCandidate
{
    private EligibleRoutingCandidate(
        string key,
        RouteKind route,
        decimal baseScore,
        string selectionSummary)
    {
        Key = key;
        Route = route;
        BaseScore = baseScore;
        SelectionSummary = selectionSummary;
    }

    public string Key { get; }

    public RouteKind Route { get; }

    public decimal BaseScore { get; }

    public string SelectionSummary { get; }

    public static EligibleRoutingCandidate Create(
        string key,
        RouteKind route,
        decimal baseScore,
        string selectionSummary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectionSummary);
        return new EligibleRoutingCandidate(key, route, baseScore, selectionSummary);
    }
}

public sealed record ScoredRoutingCandidate(
    string Key,
    RouteKind Route,
    decimal Score,
    int Rank,
    string SelectionSummary);

public sealed record RoutingDecision(
    string PolicyVersion,
    string FeatureSchemaVersion,
    string SelectedCandidateKey,
    RouteKind Route,
    IReadOnlyList<ScoredRoutingCandidate> Candidates,
    IReadOnlyList<string> ReasonCodes);

public interface IRoutingPolicy
{
    string Version { get; }

    RoutingDecision Decide(
        RoutingFeatureSnapshot features,
        IReadOnlyList<EligibleRoutingCandidate> candidates);
}

public sealed class DeterministicRoutingPolicyV1 : IRoutingPolicy
{
    public const string PolicyVersion = "deterministic-routing-v1";

    public string Version => PolicyVersion;

    public RoutingDecision Decide(
        RoutingFeatureSnapshot features,
        IReadOnlyList<EligibleRoutingCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            throw new DomainException("ROUTING_NO_ELIGIBLE_CANDIDATE", "At least one hard-filtered eligible candidate is required.");
        }

        if (candidates.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != candidates.Count)
        {
            throw new DomainException("ROUTING_CANDIDATE_DUPLICATE", "Routing candidate keys must be unique.");
        }

        var ranked = candidates
            .OrderByDescending(item => item.BaseScore)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .Select((item, index) => new ScoredRoutingCandidate(
                item.Key,
                item.Route,
                item.BaseScore,
                index + 1,
                item.SelectionSummary))
            .ToArray();
        var selected = ranked[0];
        return new RoutingDecision(
            Version,
            features.SchemaVersion,
            selected.Key,
            selected.Route,
            ranked,
            ["highest_score", "stable_candidate_key_tie_break"]);
    }
}
