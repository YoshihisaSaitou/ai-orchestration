using AiOrchestration.Contracts.Routing;
using AiOrchestration.Domain.Routing;

namespace AiOrchestration.Application.Routing;

public sealed class RoutingService(IRoutingPolicy policy)
{
    public RoutingDecisionResponseV1 Decide(DecideRoutingRequestV1 request)
    {
        var features = new RoutingFeatureSnapshot(
            request.FeatureSchemaVersion,
            request.Features.Select(item => new RoutingFeature(item.Name, item.Value)));
        var candidates = request.EligibleCandidates
            .Select(item => EligibleRoutingCandidate.Create(
                item.Key,
                ParseRoute(item.Route),
                item.BaseScore,
                item.SelectionSummary))
            .ToArray();
        var decision = policy.Decide(features, candidates);
        return new RoutingDecisionResponseV1(
            decision.PolicyVersion,
            decision.FeatureSchemaVersion,
            decision.SelectedCandidateKey,
            FormatRoute(decision.Route),
            [.. decision.Candidates.Select(item => new ScoredRoutingCandidateV1(
                item.Key,
                FormatRoute(item.Route),
                item.Score,
                item.Rank,
                item.SelectionSummary))],
            decision.ReasonCodes);
    }

    private static RouteKind ParseRoute(string route) => route switch
    {
        "simple" => RouteKind.Simple,
        "standard" => RouteKind.Standard,
        "complex" => RouteKind.Complex,
        _ => throw new ArgumentException("Route must be simple, standard, or complex.", nameof(route)),
    };

    private static string FormatRoute(RouteKind route) => route.ToString().ToLowerInvariant();
}
