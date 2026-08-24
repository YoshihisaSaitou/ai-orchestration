using AiOrchestration.Domain.Orchestration;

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
