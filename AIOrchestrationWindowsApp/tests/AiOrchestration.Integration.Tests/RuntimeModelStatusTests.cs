using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Host;
using AiOrchestration.Orchestrator.Worker;
using AiOrchestration.Presentation;

namespace AiOrchestration.Integration.Tests;

public sealed class RuntimeModelStatusTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        private long elapsed;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => elapsed;
        public void Advance(int seconds)
        {
            Now = Now.AddSeconds(seconds);
            elapsed += TimeSpan.FromSeconds(seconds).Ticks;
        }
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Probe(string health, string listed) : ILocalModelRuntimeProbe
    {
        public Task<LocalModelRuntimeProbe> ProbeAsync(LocalModelProbeRequest request, CancellationToken token) =>
            Task.FromResult(new LocalModelRuntimeProbe(health, listed, "v1", null, new(false, false, false, [], 0), null));
    }

    [Fact]
    public async Task HealthyRuntimeMustConfirmExpectedAliasBeforeFileNameIsReported()
    {
        var id = new LoadedModelV1("worker-alias", "actual-model.gguf");
        Assert.Equal(id, (await RuntimeStatusReporter.ObserveAsync(new Probe("healthy", id.ModelId), id, default)).Model);
        foreach (var probe in new[] { new Probe("healthy", "other"), new Probe("unavailable", id.ModelId) })
        {
            var report = await RuntimeStatusReporter.ObserveAsync(probe, id, default);
            Assert.Null(report.Model);
            Assert.Equal("unknown", report.State);
        }
        Assert.Equal("unloaded", (await RuntimeStatusReporter.ObserveAsync(null, null, default)).State);
    }

    [Fact]
    public void WorkerReportsExpireIndependentlyAndLateReportsCannotReviveStaleNames()
    {
        var clock = new Clock();
        var registry = new RuntimeModelRegistry(clock);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var model = new LoadedModelV1("alias", "test.gguf");
        var loaded = new WorkerModelReportV1("loaded", model, clock.Now, 1);
        registry.Record(first, loaded);
        registry.Record(second, loaded);
        Assert.Equal(model, Assert.Single(registry.Read().Models));
        clock.Advance(1);
        registry.Record(second, new("unknown", null, clock.Now, 2));
        registry.Record(second, loaded);
        Assert.Equal("partial", registry.Read().State);
        clock.Advance(14);
        Assert.Empty(registry.Read().Models);
        registry.Record(first, loaded);
        Assert.Equal("unknown", registry.Read().State);
        registry.Record(first, new("unloaded", null, clock.Now, 2));
        clock.Advance(1);
        Assert.Equal("unloaded", registry.Read().State);
    }

    [Fact]
    public void WallClockRollbackDoesNotExtendLeaseOrRejectNewWorkerObservations()
    {
        var clock = new Clock();
        var registry = new RuntimeModelRegistry(clock);
        var id = Guid.NewGuid();
        registry.Record(id, new("loaded", new("alias", "model.gguf"), clock.Now, 1));
        clock.Now = clock.Now.AddHours(-1);
        registry.Record(id, new("unloaded", null, clock.Now, 2));
        Assert.Equal("unloaded", registry.Read().State);
        clock.Advance(15);
        Assert.Equal("unknown", registry.Read().State);
    }

    [Fact]
    public void SlowClaimRemainsLiveAndLateResultsCannotRewriteTerminalState()
    {
        var clock = new Clock();
        var workers = new RuntimeModelRegistry(clock);
        var worker = Guid.NewGuid();
        var queue = new ModelSwitchQueue(clock, workers);
        var request = queue.Submit(worker, "one");
        Assert.Equal(request.RequestId, queue.Claim(worker).Request!.RequestId);
        clock.Advance(1000);
        workers.Record(worker, new("unloaded", null, clock.Now, 1, true));
        Assert.Equal("loading", queue.Status()!.State);
        Assert.Throws<ApiRequestException>(() => queue.Submit(worker, "two"));
        Assert.True(queue.Complete(worker, new(request.RequestId, true, "loaded")));
        Assert.False(queue.Complete(worker, new(request.RequestId, false, "late")));
        Assert.Equal("loaded", queue.Status()!.State);
        var stale = queue.Submit(worker, "two");
        queue.Claim(worker);
        clock.Advance(1000);
        Assert.Equal("unconfirmed", queue.Status()!.State);
        var replacement = Guid.NewGuid();
        var retry = queue.Submit(replacement, "three");
        Assert.False(queue.Complete(worker, new(stale.RequestId, true, "loaded")));
        Assert.Equal(retry.RequestId, queue.Status()!.RequestId);
    }

    [Fact]
    public async Task SameFileNameShowsDistinctInstalledRevisions()
    {
        var clock = new Clock();
        var registry = new RuntimeModelRegistry(clock);
        foreach (var digit in "ab")
            registry.Record(Guid.NewGuid(), new("loaded", new("alias", "model.gguf", "org/model", new(digit, 40),
                new(digit, 64)), clock.Now, 1));
        var display = new CurrentModelViewModel(_ => Task.FromResult(registry.Read()));
        await display.RefreshAsync(default);
        Assert.Contains("org/model @ aaaaaaaa", display.Label);
        Assert.Contains("org/model @ bbbbbbbb", display.Label);
    }

    [Fact]
    public async Task DisplayClearsPriorIdentityWhenHostDisconnects()
    {
        var connected = true;
        var vm = new CurrentModelViewModel(_ => connected
            ? Task.FromResult(new RuntimeStatusV1("loaded", [new("alias", "active.gguf")])) : throw new HttpRequestException());
        await vm.RefreshAsync(default);
        Assert.Contains("active.gguf（alias）", vm.Label);
        connected = false;
        await vm.RefreshAsync(default);
        Assert.DoesNotContain("active.gguf", vm.Label);
        Assert.Contains("Host", vm.Label);
    }
}
