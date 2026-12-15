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
    public void DefaultNamesRequireFreshUnambiguousReportsAndNeverExposePaths()
    {
        var clock = new Clock();
        var registry = new RuntimeModelRegistry(clock);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var names = new DefaultModelNamesV1("plan.gguf", "base.gguf", null, null);
        var report = new WorkerModelReportV1("loaded", new("alias", "temporary.gguf"), clock.Now, 2, DefaultModels: names);
        registry.Record(first, report);
        registry.Record(first, report with { Sequence = 1, DefaultModels = null });
        Assert.Equal(names, registry.Read().DefaultModels);
        foreach (var bad in new[] { "../bad", @"C:\private\model.gguf", "bad\nname", "" })
            Assert.Throws<ArgumentException>(() => registry.Record(first, report with
            {
                Sequence = 3, DefaultModels = names with { Judge = bad }
            }));
        registry.Record(second, report with { DefaultModels = names with { Planner = "conflict.gguf", Judge = "judge.gguf" } });
        Assert.Equal(new DefaultModelNamesV1(null, "base.gguf", null, "judge.gguf"), registry.Read().DefaultModels);
        registry.Record(second, report with { Sequence = 3, DefaultModels = null });
        Assert.Null(registry.Read().DefaultModels);
        registry.Record(second, new("unloaded", null, clock.Now, 4));
        Assert.Equal(names, registry.Read().DefaultModels);
        clock.Advance(15);
        Assert.Null(registry.Read().DefaultModels);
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
    public void ActivityIsBoundToTheSameObservationAndExpiresBeforeTheLoadedModel()
    {
        var clock = new Clock();
        var registry = new RuntimeModelRegistry(clock);
        var id = Guid.NewGuid();
        var activity = new WorkerActivityV1($"run_{Guid.NewGuid():N}", "planner", "loading");
        var report = new WorkerModelReportV1("loaded", new("alias", "old.gguf"), clock.Now, 1, Activity: activity);
        registry.Record(id, report);
        Assert.Null(Assert.Single(registry.Read().Activities!).Model);
        var generating = report with { Model = new("plan", "plan.gguf"), Sequence = 2,
            Activity = activity with { Stage = "generating" } };
        registry.Record(id, generating);
        registry.Record(id, report);
        Assert.Equal("plan.gguf", Assert.Single(registry.Read().Activities!).Model!.FileName);
        clock.Advance(4);
        Assert.Empty(registry.Read().Activities!);
        Assert.Single(registry.Read().Models);
        registry.Record(id, generating with { Sequence = 3 });
        Assert.Empty(registry.Read().Activities!);
        registry.Record(id, generating with { Sequence = 4, ObservedAt = clock.Now });
        registry.Record(id, report with { Sequence = 5, Activity = null, ObservedAt = clock.Now });
        Assert.Empty(registry.Read().Activities!);
        Assert.Throws<ArgumentException>(() => registry.Record(id, generating with { State = "unknown", Model = null }));
        foreach (var invalid in new[] { activity with { Role = "other" }, activity with { RunId = "../private" },
                     activity with { Stage = "other" } })
            Assert.Throws<ArgumentException>(() => registry.Record(id, report with { Activity = invalid }));
    }

    [Theory]
    [InlineData("planning", "planner", "Planner")]
    [InlineData("executing", "worker", "Worker")]
    [InlineData("simple_execution", "worker", "Worker")]
    [InlineData("criticizing", "critic", "Critic")]
    [InlineData("judging", "judge", "Judge")]
    public async Task ChatShowsOnlyUniqueMatchingLiveRole(string phase, string role, string name)
    {
        var model = new LoadedModelV1("alias", "current.gguf", "org/current", new('a', 40), new('b', 64));
        var other = new LoadedModelV1("other", "other.gguf");
        var current = new RunActivityV1("run_a", role, "generating", model);
        RuntimeStatusV1 status = new("loaded", [other]);
        var connected = true;
        var vm = new CurrentModelViewModel(_ => connected ? Task.FromResult(status) : throw new HttpRequestException());
        vm.TrackRun("run_a", phase);
        await vm.RefreshAsync(default);
        Assert.Contains("モデル未確認", vm.ChatLabel);
        Assert.DoesNotContain("other.gguf", vm.ChatLabel);
        status = status with { Activities = [current with { Stage = "loading", Model = null }] };
        await vm.RefreshAsync(default);
        Assert.Contains("モデル準備中", vm.ChatLabel);
        status = status with { Activities = [current, current with { RunId = "run_b", Model = other }] };
        await vm.RefreshAsync(default);
        Assert.StartsWith(name, vm.ChatLabel);
        Assert.Contains("生成中 · current.gguf · org/current @ aaaaaaaa", vm.ChatLabel);
        Assert.DoesNotContain("other.gguf", vm.ChatLabel);
        connected = false;
        await vm.RefreshAsync(default);
        Assert.Contains("モデル未確認", vm.ChatLabel);
        connected = true;
        status = status with { Activities = [current, current] };
        await vm.RefreshAsync(default);
        Assert.Contains("モデル未確認", vm.ChatLabel);
        status = status with { Activities = [current with { Role = "unexpected" }] };
        await vm.RefreshAsync(default);
        Assert.Contains("モデル未確認", vm.ChatLabel);
        vm.TrackRun("run_a", "verifying");
        Assert.Contains("モデル不使用", vm.ChatLabel);
        vm.TrackRun("", "completed");
        Assert.Equal(vm.Label, vm.ChatLabel);
    }

    [Fact]
    public async Task LateResponseCannotRestoreGenerationAfterSwitchingAwayAndBack()
    {
        var pending = new TaskCompletionSource<RuntimeStatusV1>();
        var vm = new CurrentModelViewModel(_ => pending.Task);
        vm.TrackRun("run_a", "planning");
        var refresh = vm.RefreshAsync(default);
        vm.TrackRun("run_b", "planning");
        vm.TrackRun("run_a", "planning");
        pending.SetResult(new("loaded", [], [new("run_a", "planner", "generating", new("old", "late.gguf"))]));
        await refresh;
        Assert.DoesNotContain("late.gguf", vm.ChatLabel);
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
