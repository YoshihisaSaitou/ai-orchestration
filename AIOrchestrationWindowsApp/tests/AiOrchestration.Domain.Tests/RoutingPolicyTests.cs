using AiOrchestration.Domain.Common;
using AiOrchestration.Domain.Routing;

namespace AiOrchestration.Domain.Tests;

public sealed class RoutingPolicyTests
{
    private readonly DeterministicRoutingPolicyV1 _policy = new();

    [Fact]
    public void SameSnapshotAndCandidateSetReplayToSameDecision()
    {
        var features = new RoutingFeatureSnapshot(
            "routing-features-v1",
            [new RoutingFeature("risk", 0), new RoutingFeature("task_count", 1)]);
        var candidateA = EligibleRoutingCandidate.Create("a", RouteKind.Simple, 10, "A");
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
    public void EmptyEligibleSetFailsVisibly()
    {
        var features = new RoutingFeatureSnapshot("routing-features-v1", []);

        var error = Assert.Throws<DomainException>(() => _policy.Decide(features, []));

        Assert.Equal("ROUTING_NO_ELIGIBLE_CANDIDATE", error.Code);
    }
}
