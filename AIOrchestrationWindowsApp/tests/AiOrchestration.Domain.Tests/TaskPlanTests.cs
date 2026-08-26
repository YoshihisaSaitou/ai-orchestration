using AiOrchestration.Domain.Common;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Domain.Tests;

public sealed class TaskPlanTests
{
    [Fact]
    public void EquivalentInputOrdersProduceOneCanonicalTopologicalOrder()
    {
        var draft = CreateTask("draft");
        var verify = CreateTask("verify", ["draft"]);

        var first = CanonicalTaskPlan.Create("task-plan-v1", [verify, draft]);
        var replay = CanonicalTaskPlan.Create("task-plan-v1", [draft, verify]);

        Assert.Equal(["draft", "verify"], first.Tasks.Select(task => task.TaskKey));
        Assert.Equal(first.Tasks.Select(task => task.TaskKey), replay.Tasks.Select(task => task.TaskKey));
        Assert.Equal(first.Tasks[1].Dependencies, replay.Tasks[1].Dependencies);
    }

    [Fact]
    public void CycleAndExcessiveDepthAreRejected()
    {
        var cycle = Assert.Throws<DomainException>(() => CanonicalTaskPlan.Create(
            "task-plan-v1",
            [CreateTask("a", ["b"]), CreateTask("b", ["a"])]));
        Assert.Equal("PLAN_SCHEMA_INVALID", cycle.Code);

        var depth = Assert.Throws<DomainException>(() => CanonicalTaskPlan.Create(
            "task-plan-v1",
            [
                CreateTask("a"),
                CreateTask("b", ["a"]),
                CreateTask("c", ["b"]),
                CreateTask("d", ["c"]),
                CreateTask("e", ["d"]),
                CreateTask("f", ["e"]),
            ]));
        Assert.Equal("PLAN_LIMIT_EXCEEDED", depth.Code);
    }

    [Fact]
    public void CapabilityAndHighRiskPlansFailClosed()
    {
        var capability = Assert.Throws<DomainException>(() => CanonicalTaskPlan.Create(
            "task-plan-v1",
            [CreateTask("tool") with { RequiredCapabilities = ["web_search"] }]));
        Assert.Equal("PLAN_CAPABILITY_UNAVAILABLE", capability.Code);

        var safety = Assert.Throws<DomainException>(() => CanonicalTaskPlan.Create(
            "task-plan-v1",
            [CreateTask("danger") with { RiskLevel = "high" }]));
        Assert.Equal("PLAN_SAFETY_POLICY_UNAVAILABLE", safety.Code);
    }

    [Fact]
    public void MissingDependencyDuplicateKeyAndInvalidFieldsAreRejected()
    {
        Assert.Equal("PLAN_SCHEMA_INVALID", Assert.Throws<DomainException>(() => CanonicalTaskPlan.Create(
            "task-plan-v1",
            [CreateTask("a", ["missing"])] )).Code);
        Assert.Equal("PLAN_SCHEMA_INVALID", Assert.Throws<DomainException>(() => CanonicalTaskPlan.Create(
            "task-plan-v1",
            [CreateTask("same"), CreateTask("same")])).Code);
        Assert.Equal("PLAN_SCHEMA_INVALID", Assert.Throws<DomainException>(() => CanonicalTaskPlan.Create(
            "task-plan-v1",
            [CreateTask("invalid key")])).Code);
    }

    private static TaskPlanItem CreateTask(string key, IReadOnlyList<string>? dependencies = null) => new(
        key,
        "general",
        $"Title {key}",
        $"Objective {key}",
        dependencies ?? [],
        [],
        ["Produce a bounded result"],
        "low",
        2);
}
