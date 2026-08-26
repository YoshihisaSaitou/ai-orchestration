using AiOrchestration.Domain.Common;

namespace AiOrchestration.Domain.Routing;

public enum RouteKind
{
    Simple,
    Standard,
    Complex,
}

public sealed record RoutingFeature(
    string Name,
    decimal Value,
    bool Observed = true,
    string? MissingReason = null);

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

        if (Features.Any(item => string.IsNullOrWhiteSpace(item.Name)
            || (!item.Observed && string.IsNullOrWhiteSpace(item.MissingReason))))
        {
            throw new DomainException("ROUTING_FEATURE_INVALID", "Routing features require a name and missing reason when unobserved.");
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
    private static readonly IReadOnlyDictionary<string, decimal> FeatureMaximums =
        new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            ["task_count_score"] = 3,
            ["tool_dependency_score"] = 2,
            ["domain_breadth_score"] = 2,
            ["verification_score"] = 2,
            ["risk_score"] = 4,
            ["context_size_score"] = 2,
        };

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

        var total = ValidateAndSumFeatures(features);
        var targetRoute = total switch
        {
            <= 3 => RouteKind.Simple,
            <= 7 => RouteKind.Standard,
            _ => RouteKind.Complex,
        };
        var selectable = candidates
            .Where(item => item.Route >= targetRoute)
            .OrderBy(item => item.Route)
            .ThenByDescending(item => item.BaseScore)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .ToArray();
        if (selectable.Length == 0)
        {
            throw new DomainException(
                "ROUTING_NO_ELIGIBLE_CANDIDATE",
                "No eligible candidate satisfies the target route or a safer higher-complexity fallback.");
        }

        var selected = selectable[0];
        var ranked = candidates
            .OrderBy(item => item.Key == selected.Key ? 0 : 1)
            .ThenBy(item => item.Route)
            .ThenByDescending(item => item.BaseScore)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .Select((item, index) => new ScoredRoutingCandidate(
                item.Key,
                item.Route,
                item.BaseScore,
                index + 1,
                item.SelectionSummary))
            .ToArray();
        var selectedScore = ranked[0];
        var reasons = new List<string>
        {
            targetRoute switch
            {
                RouteKind.Simple => "complexity_score_0_to_3",
                RouteKind.Standard => "complexity_score_4_to_7",
                _ => "complexity_score_8_or_more",
            },
            "stable_candidate_key_tie_break",
        };
        if (features.Features.Any(item => !item.Observed))
        {
            reasons.Add("missing_features_conservative_complex");
        }

        if (selected.Route > targetRoute)
        {
            reasons.Add("higher_complexity_fallback");
        }

        return new RoutingDecision(
            Version,
            features.SchemaVersion,
            selectedScore.Key,
            selectedScore.Route,
            ranked,
            reasons);
    }

    private static decimal ValidateAndSumFeatures(RoutingFeatureSnapshot features)
    {
        if (features.Features.Count != FeatureMaximums.Count)
        {
            throw new DomainException("ROUTING_FEATURE_SCHEMA_MISMATCH", "The routing feature set does not match the active schema.");
        }

        decimal total = 0;
        foreach (var feature in features.Features)
        {
            if (!FeatureMaximums.TryGetValue(feature.Name, out var maximum)
                || feature.Value < 0
                || feature.Value > maximum)
            {
                throw new DomainException("ROUTING_FEATURE_SCHEMA_MISMATCH", "A routing feature is unknown or outside its allowed range.");
            }

            total += feature.Value;
        }

        return total;
    }
}
