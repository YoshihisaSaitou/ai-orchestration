using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Routing;

namespace AiOrchestration.Domain.Tests;

public sealed class RunExecutionTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NewRunIsAcceptedAndCancellationCreatesATerminalVersion()
    {
        var run = CreateRun();

        Assert.Equal(RunState.Accepted, run.State);
        Assert.False(run.IsTerminal);
        Assert.Equal(0, run.Version);

        run.Cancel(Now.AddMinutes(1));

        Assert.Equal(RunState.Cancelled, run.State);
        Assert.True(run.IsTerminal);
        Assert.Equal("user_requested", run.CompletionReason);
        Assert.Equal(1, run.Version);
        Assert.Equal(Now.AddMinutes(1), run.CompletedAt);
    }

    [Fact]
    public void TerminalRunRejectsASecondCancellation()
    {
        var run = CreateRun();
        run.Cancel(Now.AddMinutes(1));

        Assert.Throws<InvalidOperationException>(() => run.Cancel(Now.AddMinutes(2)));
        Assert.Equal(1, run.Version);
        Assert.Equal(Now.AddMinutes(1), run.CompletedAt);
    }

    [Fact]
    public void ComplexRoutingDecisionMovesRunToPlanningAndRecordsDecision()
    {
        var run = CreateRun();
        run.StartRouting(Now.AddMinutes(1));

        run.ApplyRoutingDecision("rtd_test", RouteKind.Complex, Now.AddMinutes(2));

        Assert.Equal(RunState.Planning, run.State);
        Assert.Equal(RouteKind.Complex, run.Route);
        Assert.Equal("rtd_test", run.RoutingDecisionId);
        Assert.Equal(2, run.Version);
    }

    [Fact]
    public void SimpleRoutingDecisionMovesRunDirectlyToSimpleExecution()
    {
        var run = CreateRun();
        run.StartRouting(Now.AddMinutes(1));

        run.ApplyRoutingDecision("rtd_simple", RouteKind.Simple, Now.AddMinutes(2));

        Assert.Equal(RunState.SimpleExecution, run.State);
        Assert.Equal(RouteKind.Simple, run.Route);
        Assert.Equal(2, run.Version);
    }

    [Fact]
    public void AcceptedPlanMovesPlanningRunToExecuting()
    {
        var run = CreateRun();
        run.StartRouting(Now.AddMinutes(1));
        run.ApplyRoutingDecision("rtd_plan", RouteKind.Complex, Now.AddMinutes(2));

        run.AcceptPlan(Now.AddMinutes(3));

        Assert.Equal(RunState.Executing, run.State);
        Assert.Equal(3, run.Version);
        Assert.Equal(Now.AddMinutes(3), run.UpdatedAt);
    }

    [Fact]
    public void PlannerFailureTerminatesOnlyPlanningRunWithAllowedReason()
    {
        var run = CreateRun();
        run.StartRouting(Now.AddMinutes(1));
        run.ApplyRoutingDecision("rtd_plan_failure", RouteKind.Complex, Now.AddMinutes(2));

        run.FailPlanning("planner_invalid_output", Now.AddMinutes(3));

        Assert.Equal(RunState.Failed, run.State);
        Assert.Equal("planner_invalid_output", run.CompletionReason);
        Assert.Equal(Now.AddMinutes(3), run.CompletedAt);
        Assert.Equal(3, run.Version);
    }

    [Theory]
    [InlineData("critic_context_too_large")]
    [InlineData("critic_invalid_output")]
    [InlineData("critic_runtime_failed")]
    public void CriticGenerationFailureTerminatesOnlyCriticizingRunWithAllowedReason(string reason)
    {
        var run = CreateRun();
        run.StartRouting(Now.AddMinutes(1));
        run.ApplyRoutingDecision("rtd_critic_failure", RouteKind.Complex, Now.AddMinutes(2));
        run.AcceptPlan(Now.AddMinutes(3));
        run.StartCriticizing(Now.AddMinutes(4));

        run.FailCriticGeneration(reason, Now.AddMinutes(5));

        Assert.Equal(RunState.Failed, run.State);
        Assert.Equal(reason, run.CompletionReason);
        Assert.Equal(Now.AddMinutes(5), run.CompletedAt);
        Assert.Equal(5, run.Version);
    }

    [Fact]
    public void CriticGenerationFailureRejectsUnapprovedReason()
    {
        var run = CreateRun();
        run.StartRouting(Now.AddMinutes(1));
        run.ApplyRoutingDecision("rtd_critic_failure_invalid", RouteKind.Complex, Now.AddMinutes(2));
        run.AcceptPlan(Now.AddMinutes(3));
        run.StartCriticizing(Now.AddMinutes(4));

        Assert.Throws<ArgumentException>(() => run.FailCriticGeneration("critic_rejected", Now.AddMinutes(5)));
        Assert.Equal(RunState.Criticizing, run.State);
        Assert.Equal(4, run.Version);
    }

    [Fact]
    public void CompletedVerificationMovesOnlyVerifyingRunToJudging()
    {
        var run = CreateRun();
        run.StartRouting(Now.AddMinutes(1));
        run.ApplyRoutingDecision("rtd_verifier", RouteKind.Complex, Now.AddMinutes(2));
        run.AcceptPlan(Now.AddMinutes(3));
        run.StartCriticizing(Now.AddMinutes(4));
        run.AcceptCritique(Now.AddMinutes(5));

        run.CompleteVerification(Now.AddMinutes(6));

        Assert.Equal(RunState.Judging, run.State);
        Assert.Equal(6, run.Version);
        Assert.Equal(Now.AddMinutes(6), run.UpdatedAt);
        Assert.Throws<InvalidOperationException>(() => run.CompleteVerification(Now.AddMinutes(7)));
    }

    private static RunExecution CreateRun() => RunExecution.Create(
        "run_test",
        "prj_test",
        "cht_test",
        "cbr_test",
        "msg_test",
        null,
        "model_default",
        "cfg_test",
        "balanced",
        2,
        Now);
}
