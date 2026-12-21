using System.Net;
using System.Net.Sockets;
using AiOrchestration.Application.Ports;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Orchestrator.Worker;
using Microsoft.Extensions.Configuration;

namespace AiOrchestration.Integration.Tests;

public sealed class WorkerModelAssignmentTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(4, 4)]
    [InlineData(6, 6)]
    [InlineData(8, 8)]
    [InlineData(32, 8)]
    public void AutomaticInputThreadsRespectAvailableProcessorsAndCap(int processors, int expected) =>
        Assert.Equal(expected, SwitchableRuntime.DefaultBatchThreads(processors));

    private static IConfiguration Settings(params (string Role, string Path)[] paths) =>
        new ConfigurationBuilder().AddInMemoryCollection(paths.ToDictionary(
            entry => $"OrchestrationWorker:{entry.Role}:ModelPath", entry => (string?)entry.Path)).Build();

    [Fact]
    public void ResolvesEnabledRolesByIdAndKeepsSharedConfigurationSwitchable()
    {
        var common = typeof(WorkerModelAssignmentTests).Assembly.Location;
        var other = typeof(SwitchableRuntime).Assembly.Location;
        var config = Settings(("Runtime", common), ("Judge", other));
        var shared = WorkerModelAssignments.Resolve(config,
            ("Planner", true, "a"), ("Generation", true, "a"), ("Judge", false, null));
        Assert.False(shared.IsFixed);
        Assert.Equal(common, shared.InitialPath);
        Assert.Equal(Path.GetFileName(common), shared.DefaultModels.Worker);
        Assert.Equal(shared.DefaultModels.Worker, shared.DefaultModels.Planner);
        Assert.Null(shared.DefaultModels.Judge);

        var fixedModels = WorkerModelAssignments.Resolve(config,
            ("Planner", false, null), ("Generation", true, "a"), ("Critic", true, "A"), ("Judge", true, "A"));
        Assert.True(fixedModels.IsFixed);
        Assert.Equal("a", fixedModels.InitialId);
        Assert.Equal(common, fixedModels.InitialPath);
        Assert.Equal(Path.GetFileName(common), fixedModels.DefaultModels.Worker);
        Assert.Equal(Path.GetFileName(other), fixedModels.DefaultModels.Critic);
        Assert.Equal(fixedModels.DefaultModels.Critic, fixedModels.DefaultModels.Judge);
        Assert.Null(fixedModels.DefaultModels.Planner);
        Assert.True(fixedModels.TryResolve("A", out var actual));
        Assert.Equal(other, actual);
        Assert.False(fixedModels.TryResolve("missing", out _));
    }

    [Fact]
    public void RejectsAmbiguousOrUnavailableFilesBeforeStartingAnyChild()
    {
        var first = typeof(WorkerModelAssignmentTests).Assembly.Location;
        var second = typeof(SwitchableRuntime).Assembly.Location;
        Assert.Throws<InvalidOperationException>(() => WorkerModelAssignments.Resolve(
            Settings(("Planner", first), ("Generation", second)), ("Planner", true, "a"), ("Generation", true, "a")));
        Assert.Throws<InvalidOperationException>(() => WorkerModelAssignments.Resolve(
            Settings(("Runtime", first)), ("Planner", true, "a"), ("Judge", true, "b")));
        Assert.Throws<InvalidOperationException>(() => WorkerModelAssignments.Resolve(
            Settings(("Runtime", first)), ("Judge", true, new string('x', 201))));
        Assert.Throws<InvalidOperationException>(() => WorkerModelAssignments.Resolve(
            Settings(("Runtime", first), ("Critic", "relative.gguf")), ("Critic", true, "a")));
        Assert.Throws<FileNotFoundException>(() => WorkerModelAssignments.Resolve(
            Settings(("Planner", first), ("Judge", second + ".missing")), ("Planner", true, "a"), ("Judge", true, "b")));
    }

    [LiveRoleModelsFact]
    public async Task SwitchesActualFilesReusesSessionAndRecoversAfterFailedLoad()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("ao-roles-");
        try
        {
            var first = Environment.GetEnvironmentVariable("AO_TEST_STATUS_GGUF")!;
            var second = Environment.GetEnvironmentVariable("AO_TEST_SWITCH_GGUF")!;
            var broken = Path.Combine(root.FullName, "broken.gguf");
            await File.WriteAllTextAsync(broken, "invalid", token);
            var models = WorkerModelAssignments.Resolve(
                Settings(("Planner", first), ("Generation", second), ("Critic", broken)),
                ("Planner", true, "plan"), ("Generation", true, "write"), ("Critic", true, "broken"), ("Judge", true, "plan"));
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var launch = new LlamaCppRuntimeLaunchOptions(Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!,
                models.InitialPath, models.InitialId, Path.Combine(root.FullName, "runtime"), port, ContextSize: 512, Threads: 2);
            await using var runtime = new SwitchableRuntime(launch, new InstalledModelLibrary(root.FullName),
                TimeSpan.FromSeconds(30), models);
            await runtime.StartAsync(token);
            Assert.False(runtime.CanSwitch);
            var initial = runtime.Current!;
            Assert.Equal("plan", initial.Identity.ModelId);
            Assert.Equal(Path.GetFileName(first), initial.Identity.FileName);

            async Task Generate(string id, CancellationToken ct, DateTimeOffset? deadline = null)
            {
                var request = new LocalModelGenerationRequest("role_test", id, [new("user", "Say hello")],
                    LocalModelReasoningMode.ModelDefault, 8, null, deadline ?? DateTimeOffset.UtcNow.AddSeconds(45))
                    { RunId = $"run_{Guid.NewGuid():N}" };
                var completed = false;
                await foreach (var item in runtime.GenerateAsync(request, ct))
                {
                    Assert.Equal(request.RunId, runtime.Activity?.RunId);
                    Assert.Equal("worker", runtime.Activity?.Role);
                    Assert.Equal("generating", runtime.Activity?.Stage);
                    Assert.Equal(id, runtime.Current?.Identity.ModelId);
                    completed |= item.Type == "completed";
                }
                Assert.Null(runtime.Activity);
                Assert.True(completed);
            }

            await Generate("plan", token);
            await using (var stream = runtime.GenerateAsync(new("held", "plan", [new("user", "Hello")],
                LocalModelReasoningMode.ModelDefault, 8, null, DateTimeOffset.UtcNow.AddSeconds(45))
                { RunId = $"run_{Guid.NewGuid():N}", OutputFormat = RoleOutputFormat.Planner }, token).GetAsyncEnumerator())
            {
                Assert.True(await stream.MoveNextAsync());
                using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
                var competing = Generate("write", waiting.Token);
                Assert.False(competing.IsCompleted);
                waiting.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => competing);
                Assert.Equal("planner", runtime.Activity?.Role);
            }
            Assert.Null(runtime.Activity);
            Assert.Same(initial, runtime.Current);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Generate("write", new CancellationToken(true)));
            var expired = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => Generate("write", token, DateTimeOffset.UnixEpoch));
            Assert.Equal("MODEL_TIMEOUT", expired.Code);
            await Assert.ThrowsAsync<LocalModelRuntimeException>(() => Generate("unknown", token));
            Assert.Same(initial, runtime.Current);
            await Generate("write", token);
            Assert.Equal("stopped", initial.State);
            var writer = runtime.Current!;
            Assert.Equal("write", writer.Identity.ModelId);
            Assert.Equal(Path.GetFileName(second), writer.Identity.FileName);
            Assert.Equal(Path.GetFileName(first), runtime.DefaultModels.Planner);
            Assert.Equal(Path.GetFileName(second), runtime.DefaultModels.Worker);
            Assert.Equal(Path.GetFileName(first), runtime.DefaultModels.Judge);
            await Generate("write", token);
            Assert.Same(writer, runtime.Current);
            var error = await Assert.ThrowsAsync<LocalModelRuntimeException>(() => Generate("broken", token));
            Assert.DoesNotContain(root.FullName, error.Message);
            Assert.Null(runtime.Current);
            Assert.Null(runtime.Activity);
            Assert.Equal("stopped", writer.State);
            await Generate("plan", token);
            Assert.Equal("plan", runtime.Current!.Identity.ModelId);
            Assert.NotSame(initial, runtime.Current);
        }
        finally { root.Delete(recursive: true); }
    }
}

public sealed class LiveRoleModelsFactAttribute : FactAttribute
{
    public LiveRoleModelsFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER") == null ||
            Environment.GetEnvironmentVariable("AO_TEST_STATUS_GGUF") == null ||
            Environment.GetEnvironmentVariable("AO_TEST_SWITCH_GGUF") == null)
            Skip = "Set AO_TEST_STATUS_SERVER, AO_TEST_STATUS_GGUF and AO_TEST_SWITCH_GGUF for a two-model run.";
    }
}
