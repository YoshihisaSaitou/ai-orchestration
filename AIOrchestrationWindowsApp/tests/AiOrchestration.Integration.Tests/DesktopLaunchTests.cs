using AiOrchestration.Host;

namespace AiOrchestration.Integration.Tests;

public sealed class DesktopLaunchTests
{
    private static string[] NewLaunch() => ["--parallel-start", Guid.NewGuid().ToString("B")];

    [Fact]
    public void OnlyMatchingHostReceivesSingleActivation()
    {
        var args = NewLaunch();
        using var desktop = DesktopLaunch.Parse(args)!;
        using var other = DesktopLaunch.Parse(NewLaunch())!;
        Assert.True(desktop.Activate());
        desktop.CancelUnused();
        using var host = DesktopLaunch.Parse(args)!;
        Assert.True(host.WaitForActivation(TimeSpan.Zero));
        Assert.False(other.WaitForActivation(TimeSpan.Zero));
        Assert.False(desktop.Activate());
    }

    [Fact]
    public void RejectedDiscoveryCannotActivateOnRetry()
    {
        var args = NewLaunch();
        using var host = DesktopLaunch.Parse(args)!;
        using var desktop = DesktopLaunch.Parse(args)!;
        desktop.CancelUnused();
        Assert.False(desktop.Activate());
        Assert.False(host.WaitForActivation(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void DirectOrMalformedLaunchDoesNotEnterParallelMode()
    {
        Assert.Null(DesktopLaunch.Parse([]));
        Assert.Null(DesktopLaunch.Parse(["--parallel-start"]));
        Assert.Null(DesktopLaunch.Parse(["--parallel-start", "invalid"]));
        Assert.Null(DesktopLaunch.Parse(["--parallel-start", Guid.Empty.ToString("B")]));
    }
}
