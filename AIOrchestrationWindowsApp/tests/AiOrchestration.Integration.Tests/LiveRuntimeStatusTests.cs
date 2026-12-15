using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Orchestrator.Worker;
using AiOrchestration.Presentation;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiOrchestration.Integration.Tests;

public sealed class LiveStatusFactAttribute : FactAttribute
{
    public LiveStatusFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER") == null ||
            Environment.GetEnvironmentVariable("AO_TEST_STATUS_GGUF") == null)
            Skip = "Set AO_TEST_STATUS_SERVER and AO_TEST_STATUS_GGUF to run the native runtime status test.";
    }
}

public sealed class LiveRuntimeStatusTests
{
    [LiveStatusFact]
    public Task ManagedUserAgentCompletesWithAdviceBeforeWorkerAndVerification() => RunAdviserAsync(false);

    [LiveStatusFact]
    public Task FailureRetainsManagedAdviserSessionAfterInterruptedGeneration() => RunAdviserAsync(true);

    private sealed class InterruptedRuntime(ILocalModelRuntime runtime) : ILocalModelRuntime
    {
        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(LocalModelGenerationRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await using var stream = runtime.GenerateAsync(request, cancellationToken).GetAsyncEnumerator();
            if (await stream.MoveNextAsync()) throw new LocalModelRuntimeException("MODEL_TIMEOUT", "test", false);
            yield break;
        }
    }

    private static async Task RunAdviserAsync(bool interrupt)
    {
        var root = Directory.CreateTempSubdirectory("ao-adviser-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var token = deadline.Token;
            var model = Environment.GetEnvironmentVariable("AO_TEST_STATUS_GGUF")!;
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "test.db")),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                endpointFilePath: Path.Combine(root, "config", "endpoint.json"), modelDirectory: Path.Combine(root, "models"));
            await using var host = await LocalHostApplication.BuildAsync(options, cancellationToken: token);
            await host.StartAsync(token);
            await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options, token);
            using var http = new HttpClient();
            var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, token);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            await using var runtime = new SwitchableRuntime(new(
                Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!, model, "advice-test",
                Path.Combine(root, "runtime"), port, ContextSize: 4096, Threads: 4),
                new InstalledModelLibrary(options.ModelDirectory), TimeSpan.FromSeconds(60));
            await runtime.StartAsync(token);
            var generation = new WorkerGenerationOptions(true, "advice-test", 1024);
            using var worker = new OrchestrationWorker(http,
                new(options.EndpointFilePath, 30, TimeSpan.FromMilliseconds(100), generation, Verifier: new(true)),
                new(interrupt ? new InterruptedRuntime(runtime) : runtime, generation),
                new(runtime, new(false, null)), new(runtime, new(false, null)),
                new(), NullLogger<OrchestrationWorker>.Instance, switchable: runtime);

            var project = (await api.CreateProjectAsync(new("Advice"), "advice-project")).Value;
            var chat = (await api.CreateChatAsync(project.Id, new("Advice"), "advice-chat")).Value;
            var adviser = new UserAgentV1($"agent_{Guid.CreateVersion7():N}", "専門家",
                "専門家として課題と効果、デメリットを検討して提案してください。", "default", true);
            await api.SaveChatRoleModelsAsync(chat.Id, 0, new(false, RoleModelsV1.Defaults with
            {
                UsePlanner = false, UseCritic = false, UseJudge = false, UserAgents = [adviser]
            }), token);
            var run = (await api.AppendMessageAsync(chat.Id, 0, new("user",
                "日本の地方都市の人口減少への対策を、経済と教育の両面から比較して短く提案してください。", "internal", []), "advice-run")).Value;
            await worker.StartAsync(token);
            try
            {
                while ((await api.GetRunAsync(run.RunId, token)).Value.State is not ("completed" or "failed" or "cancelled"))
                    await Task.Delay(150, token);
            }
            finally { await worker.StopAsync(CancellationToken.None); }
            var history = Assert.Single(await api.ReadModelHistoryAsync(chat.Id, token));
            Assert.Contains(history.Models, m => m.Role == adviser.Id);
            if (interrupt)
            {
                Assert.Equal("failed", history.State);
                Assert.Equal("MODEL_TIMEOUT", history.Failure?.Code);
                Assert.Equal(adviser.Name, history.Failure?.AgentName);
                Assert.Equal(Path.GetFileName(model), history.Failure?.ModelName);
                Assert.DoesNotContain(history.Models, m => m.Role == "worker");
                return;
            }
            Assert.Contains(history.Models, m => m.Role == "worker");
            if (!history.Verified)
            {
                using var repository = new SqliteConversationRepository(options.ConnectionString);
                var events = await repository.GetRunEventsAfterAsync(run.RunId, 0, 100, token);
                var lastTask = events.Last(e => e.EventType == "task.state.changed.v1");
                using var payload = System.Text.Json.JsonDocument.Parse(lastTask.PayloadJson);
                var attempt = payload.RootElement.GetProperty("attempt_id").GetString();
                var code = attempt == null ? null : (await repository.GetCompletionSnapshotAsync(attempt, token))?.Attempt.ErrorCode;
                Assert.Fail($"Expected verification, got {history.State}. Last task error: {code ?? "none"}");
            }
            Assert.Equal("completed", history.State);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [LiveStatusFact]
    public async Task RealWorkerProbeReachesDesktopThroughIsolatedHost()
    {
        var root = Directory.CreateTempSubdirectory("ao-status-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var token = deadline.Token;
            var modelPath = Environment.GetEnvironmentVariable("AO_TEST_STATUS_GGUF")!;
            var models = Directory.CreateDirectory(Path.Combine(root, "models")).FullName;
            var otherModel = Environment.GetEnvironmentVariable("AO_TEST_SWITCH_GGUF");
            var adviserId = RoleModelsV1.Default;
            if (!string.IsNullOrEmpty(otherModel))
            {
                using var file = File.OpenRead(otherModel);
                adviserId = await InstalledModelSwitchTests.InstallAsync(models, "adviser.gguf", file);
            }
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "status.db")),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), endpointFilePath: Path.Combine(root, "config", "endpoint.json"), modelDirectory: models);
            await using var host = await LocalHostApplication.BuildAsync(options, cancellationToken: token);
            await host.StartAsync(token);
            await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options, token);
            using var http = new HttpClient();
            var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, token);
            Assert.Equal("unknown", (await api.ReadRuntimeStatusAsync(token)).State);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            await using var runtime = new SwitchableRuntime(new(
                Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!, modelPath, "status-test-alias",
                Path.Combine(root, "runtime"), port, ContextSize: 2048, Threads: 2),
                new InstalledModelLibrary(models), TimeSpan.FromSeconds(30));
            await runtime.StartAsync(token);
            using var reporter = new RuntimeStatusReporter(http, options.EndpointFilePath, null, null,
                NullLogger<RuntimeStatusReporter>.Instance, runtime);
            await reporter.StartAsync(token);
            try
            {
                var display = new CurrentModelViewModel(api.ReadRuntimeStatusAsync);
                while ((await api.ReadRuntimeStatusAsync(token)).State != "loaded") await Task.Delay(250, token);
                await display.RefreshAsync(token);
                Assert.Contains(Path.GetFileName(modelPath) + "（status-test-alias）", display.Label);
                Assert.DoesNotContain(root, display.Label);

                var runId = $"run_{Guid.NewGuid():N}";
                display.TrackRun(runId, "executing");
                var request = new LocalModelGenerationRequest("live_status", "status-test-alias",
                    [new("user", "Say hello")], LocalModelReasoningMode.ModelDefault, 8, null,
                    DateTimeOffset.UtcNow.AddSeconds(45)) { RunId = runId };
                await using (var stream = runtime.GenerateAsync(request, token).GetAsyncEnumerator())
                {
                    Assert.True(await stream.MoveNextAsync());
                    while ((await api.ReadRuntimeStatusAsync(token)).Activities?.Count != 1)
                        await Task.Delay(100, token);
                    await display.RefreshAsync(token);
                    Assert.Contains("Worker（回答生成） · 生成中 · " + Path.GetFileName(modelPath), display.ChatLabel);
                    Assert.DoesNotContain(root, display.ChatLabel);
                }
                while ((await api.ReadRuntimeStatusAsync(token)).Activities?.Count != 0)
                    await Task.Delay(100, token);
                await display.RefreshAsync(token);
                Assert.Contains("モデル未確認", display.ChatLabel);

                var adviser = request with { AgentId = $"agent_{Guid.CreateVersion7():N}", AgentName = "読者" };
                await using (var stream = runtime.GenerateAsync(adviser, token).GetAsyncEnumerator())
                {
                    Assert.True(await stream.MoveNextAsync());
                    while ((await api.ReadRuntimeStatusAsync(token)).Activities?.SingleOrDefault()?.AgentName != "読者")
                        await Task.Delay(100, token);
                    await display.RefreshAsync(token);
                    Assert.Contains("自作・読者 · 生成中 · " + Path.GetFileName(modelPath), display.ChatLabel);
                }

                // Run the real leased Worker with no Desktop polling the live status.
                var project = (await api.CreateProjectAsync(new("History"), "history-project")).Value;
                var chat = (await api.CreateChatAsync(project.Id, new("History"), "history-chat")).Value;
                using var editor = new RoleModelsViewModel(_ => Task.FromResult<IRoleModelClient>(api), chat.Id, "History", display);
                await editor.ReloadAsync();
                Assert.True(editor.UseGlobal);
                Assert.Equal(Path.GetFileName(modelPath), editor.Worker!.Detail);
                editor.UseGlobal = false;
                editor.UsePlanner = editor.UseCritic = editor.UseJudge = editor.UseRoleModels = false;
                Assert.Equal(Path.GetFileName(modelPath), editor.SingleModel!.Detail);
                Assert.True(await editor.SaveAsync());
                using var summary = new ChatRoleSummaryViewModel(_ => Task.FromResult<IRoleModelClient>(api), display);
                await summary.RefreshAsync(chat.Id);
                Assert.Contains($"Worker　{Path.GetFileName(modelPath)}（既定）", summary.Details);
                Assert.DoesNotContain(root, summary.Details);
                Assert.Equal(RoleModelsV1.Defaults, (await api.ReadRoleModelsAsync(token)).Models);
                var accepted = (await api.AppendMessageAsync(chat.Id, 0,
                    new("user", "Generate locally", "internal", []), "history-run")).Value;
                var generation = new WorkerGenerationOptions(true, "status-test-alias", 16);
                using var worker = new OrchestrationWorker(http,
                    new(options.EndpointFilePath, 30, TimeSpan.FromMilliseconds(100), generation, Verifier: new(true)),
                    new(runtime, generation), new(runtime, new(false, null)), new(runtime, new(false, null)),
                    new(), NullLogger<OrchestrationWorker>.Instance, switchable: runtime);
                await worker.StartAsync(token);
                try
                {
                    while ((await api.GetRunAsync(accepted.RunId, token)).Value.State is not ("completed" or "failed"))
                        await Task.Delay(100, token);
                    await summary.BeginEditAsync();
                    var draft = summary.Editor!;
                    draft.UseRoleModels = true;
                    foreach (var name in new[] { "校正", "読者" })
                    {
                        draft.AddAgent();
                        draft.Agents.Last().Name = name;
                        draft.Agents.Last().Instructions = "Suggest one short word.";
                    }
                    draft.Agents[0].Model = draft.WorkerChoices.Single(m => m.Id == adviserId);
                    Assert.True(await summary.SaveEditAsync());
                    Assert.Contains("自作・読者", summary.Details);
                    var version = (await api.GetChatAsync(chat.Id)).Value.Version;
                    var next = (await api.AppendMessageAsync(chat.Id, version,
                        new("user", "Give one greeting", "internal", []), "agent-run")).Value;
                    while ((await api.GetRunAsync(next.RunId, token)).Value.State is not ("completed" or "failed"))
                        await Task.Delay(100, token);
                    var agentRun = (await api.ReadModelHistoryAsync(chat.Id, token)).Single(r => r.RunId == next.RunId);
                    Assert.True(agentRun.Verified);
                    var details = ModelHistoryItem.FromRun(agentRun).Details;
                    Assert.Contains("自作・校正 · " + (adviserId == "default" ? Path.GetFileName(modelPath) : "adviser.gguf"), details);
                    Assert.Contains("自作・読者 · " + Path.GetFileName(modelPath), details);
                    Assert.Contains("Worker（回答生成） · " + Path.GetFileName(modelPath), details);
                }
                finally { await worker.StopAsync(CancellationToken.None); }
                var recorded = (await api.ReadModelHistoryAsync(chat.Id, token)).Single(r => r.RunId == accepted.RunId);
                Assert.True(recorded.Verified);
                Assert.Equal(["Planner", "Critic", "Judge"], recorded.SkippedRoles ?? []);
                Assert.Contains("設定で省略 · Planner、Critic、Judge", ModelHistoryItem.FromRun(recorded).Details);
                var used = Assert.Single(recorded.Models);
                Assert.Equal("worker", used.Role);
                Assert.Equal(Path.GetFileName(modelPath), used.FileName);
            }
            finally { await reporter.StopAsync(CancellationToken.None); }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }
}
