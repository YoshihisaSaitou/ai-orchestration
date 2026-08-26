using AiOrchestration.Domain.Common;
using AiOrchestration.Domain.Routing;

namespace AiOrchestration.Domain.Tests;

public sealed class RoutingPolicyTests
{
    private readonly DeterministicRoutingPolicyV1 _policy = new();

    [Fact]
    public void SameSnapshotAndCandidateSetReplayToSameDecision()
    {
        var features = CreateFeatures(taskCount: 1, toolDependency: 1, domainBreadth: 1, verification: 1, risk: 1, contextSize: 0);
        var candidateA = EligibleRoutingCandidate.Create("a", RouteKind.Standard, 10, "A");
        var candidateB = EligibleRoutingCandidate.Create("b", RouteKind.Standard, 10, "B");

        var first = _policy.Decide(features, [candidateB, candidateA]);
        var replay = _policy.Decide(features, [candidateA, candidateB]);

        Assert.Equal("a", first.SelectedCandidateKey);
        Assert.Equal(first.PolicyVersion, replay.PolicyVersion);
        Assert.Equal(first.FeatureSchemaVersion, replay.FeatureSchemaVersion);
        Assert.Equal(first.SelectedCandidateKey, replay.SelectedCandidateKey);
        Assert.Equal(first.Route, replay.Route);
        Assert.Equal(first.Candidates, replay.Candidates);
        Assert.Equal(first.ReasonCodes, replay.ReasonCodes);
        Assert.Equal(["a", "b"], first.Candidates.Select(item => item.Key));
    }

    [Fact]
    public void MissingFeaturesUseConservativeMaximumAndSelectComplexRoute()
    {
        var features = new RoutingFeatureSnapshot(
            "complexity-routing-v1",
            [
                Missing("task_count_score", 3),
                Missing("tool_dependency_score", 2),
                Missing("domain_breadth_score", 2),
                Missing("verification_score", 2),
                Missing("risk_score", 4),
                Missing("context_size_score", 2),
            ]);

        var decision = _policy.Decide(features, CreateCandidates());

        Assert.Equal("route.complex.v1", decision.SelectedCandidateKey);
        Assert.Equal(RouteKind.Complex, decision.Route);
        Assert.Contains("missing_features_conservative_complex", decision.ReasonCodes);
    }

    [Fact]
    public void PolicyNeverFallsBackToALowerComplexityRoute()
    {
        var features = CreateFeatures(taskCount: 3, toolDependency: 2, domainBreadth: 2, verification: 2, risk: 4, contextSize: 2);
        var candidates = CreateCandidates().Where(candidate => candidate.Route != RouteKind.Complex).ToArray();

        var error = Assert.Throws<DomainException>(() => _policy.Decide(features, candidates));

        Assert.Equal("ROUTING_NO_ELIGIBLE_CANDIDATE", error.Code);
    }

    [Fact]
    public void EmptyEligibleSetFailsVisibly()
    {
        var features = new RoutingFeatureSnapshot("routing-features-v1", []);

        var error = Assert.Throws<DomainException>(() => _policy.Decide(features, []));

        Assert.Equal("ROUTING_NO_ELIGIBLE_CANDIDATE", error.Code);
    }

    private static RoutingFeatureSnapshot CreateFeatures(
        int taskCount,
        int toolDependency,
        int domainBreadth,
        int verification,
        int risk,
        int contextSize) => new(
        "complexity-routing-v1",
        [
            new RoutingFeature("task_count_score", taskCount),
            new RoutingFeature("tool_dependency_score", toolDependency),
            new RoutingFeature("domain_breadth_score", domainBreadth),
            new RoutingFeature("verification_score", verification),
            new RoutingFeature("risk_score", risk),
            new RoutingFeature("context_size_score", contextSize),
        ]);

    private static RoutingFeature Missing(string name, int conservativeValue) =>
        new(name, conservativeValue, false, "not_observed");

    private static EligibleRoutingCandidate[] CreateCandidates() =>
    [
        EligibleRoutingCandidate.Create("route.simple.v1", RouteKind.Simple, 10, "Simple"),
        EligibleRoutingCandidate.Create("route.standard.v1", RouteKind.Standard, 10, "Standard"),
        EligibleRoutingCandidate.Create("route.complex.v1", RouteKind.Complex, 10, "Complex"),
    ];
}
