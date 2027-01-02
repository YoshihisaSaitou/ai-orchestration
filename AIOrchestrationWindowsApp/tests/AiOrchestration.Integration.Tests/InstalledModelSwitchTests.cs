using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Presentation;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Orchestrator.Worker;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class InstalledModelSwitchTests
{
    internal static async Task<string> InstallAsync(string root, string name, Stream input)
    {
        const string repository = "test/installed";
        var commit = new string('a', 40);
        var id = HubDownload.InstallationId(repository, commit, name);
        var dir = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
        var path = Path.Combine(dir, name);
        await using (var output = File.Create(path)) await input.CopyToAsync(output);
        await using var file = File.OpenRead(path);
        var sha = Convert.ToHexString(await SHA256.HashDataAsync(file));
        var bytes = file.Length;
        var variant = new CatalogVariantV1(name, "Q8_0", [new(name, bytes, sha)], bytes, bytes, "fits", true);
        await File.WriteAllTextAsync(Path.Combine(dir, "manifest.json"),
            JsonSerializer.Serialize(new { repository, Commit = commit, License = "test", acceptedAt = DateTimeOffset.UtcNow, variant }));
        return id;
    }

    [Fact]
    public async Task OfflineLibrarySkipsIncompleteEntriesAndRejectsCorruptedWeights()
    {
        var root = Directory.CreateTempSubdirectory("ao-library-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".partial"));
            Directory.CreateDirectory(Path.Combine(root, new string('a', 64)));
            using var input = new MemoryStream(Encoding.UTF8.GetBytes("model"));
            var id = await InstallAsync(root, "model.gguf", input);
            var library = new InstalledModelLibrary(root);
            Assert.Equal(id, Assert.Single(library.List()).Id);
            using var projection = new MemoryStream(Encoding.UTF8.GetBytes("projector"));
            var auxiliary = await InstallAsync(root, "gemma-test-mmproj.gguf", projection);
            Assert.False(library.List().Single(item => item.Id == auxiliary).CanLoad);
            await Assert.ThrowsAsync<InvalidDataException>(() => library.ResolveAsync(auxiliary, default));
            var loaded = await library.ResolveAsync(id, default);
            await File.WriteAllTextAsync(loaded.File, "other");
            await Assert.ThrowsAsync<InvalidDataException>(() => library.ResolveAsync(id, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => library.ResolveAsync("../invalid", default));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SingleModelIsFrozenAtSendAndExpandedOnlyForEnabledAgents()
    {
        var root = Directory.CreateTempSubdirectory("ao-single-").FullName;
        try
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes("model"));
            var id = await InstallAsync(root, "one.gguf", input);
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "test.db")),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                endpointFilePath: Path.Combine(root, "config", "endpoint.json"), modelDirectory: root);
            var one = RoleModelsV1.Defaults with { Enabled = false, SingleModel = id };
            using var http = new HttpClient();
            string chat;
            await using (var host = await LocalHostApplication.BuildAsync(options))
            {
                await host.StartAsync();
                await using var endpoint = await LocalHostEndpointPublisher.PublishAsync(host, options);
                var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, default);
                Assert.True((await api.ReadRoleModelsAsync(default)).SupportsSingleModel);
                foreach (var invalid in new[] { "../bad", new string('e', 64) })
                {
                    var error = await Assert.ThrowsAsync<LocalApiException>(() =>
                        api.SaveRoleModelsAsync(0, one with { SingleModel = invalid }, default));
                    Assert.Equal(invalid.Length == 64 ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, error.StatusCode);
                }
                var project = (await api.CreateProjectAsync(new("Model"), "one-project")).Value.Id;
                chat = (await api.CreateChatAsync(project, new("Single"), "one-chat")).Value.Id;
                await api.SaveRoleModelsAsync(0, one, default);
                var inherited = await api.ReadChatRoleModelsAsync(chat, default);
                Assert.True(inherited.InheritsGlobal && inherited.SupportsSingleModel);
                Assert.Equal(one, inherited.Models);
                await api.AppendMessageAsync(chat, 0, new("user", "First", "internal", []), "one-first");
                await api.SaveChatRoleModelsAsync(chat, inherited.Version, new(false, one with { UsePlanner = false, UseJudge = false }), default);
                await host.StopAsync();
            }
            await using (var host = await LocalHostApplication.BuildAsync(options))
            {
                await host.StartAsync();
                await using var endpoint = await LocalHostEndpointPublisher.PublishAsync(host, options);
                var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, default);
                var local = await api.ReadChatRoleModelsAsync(chat, default);
                Assert.False(local.InheritsGlobal);
                Assert.Equal(id, local.Models.SingleModel);
                var worker = new WorkerLeaseRequestV1("one_worker", 30, SupportsRoleModels: true, SupportsAgentSelection: true);
                var legacy = worker with { SupportsRoleModels = false };
                Assert.Null((await api.AcquireWorkerWorkAsync(legacy)).Value.WorkItem);
                var first = (await api.AcquireWorkerWorkAsync(worker)).Value.WorkItem!;
                Assert.Equal(one with { Planner = id, Worker = id, Critic = id, Judge = id }, first.RoleModels);
                await api.CancelRunAsync(first.RunId, "one-cancel-first");
                async Task Send(string key) => await api.AppendMessageAsync(chat, (await api.GetChatAsync(chat)).Value.Version,
                    new("user", "Next", "internal", []), key);
                await Send("one-second");
                Assert.Null((await api.AcquireWorkerWorkAsync(legacy)).Value.WorkItem);
                var second = (await api.AcquireWorkerWorkAsync(worker)).Value.WorkItem!;
                Assert.Equal(local.Models with { Worker = id, Critic = id }, second.RoleModels);
                await api.CancelRunAsync(second.RunId, "one-cancel-second");
                File.Delete(Path.Combine(root, id, "one.gguf"));
                var inactive = one with { Enabled = true };
                var saved = await api.SaveChatRoleModelsAsync(chat, local.Version, new(false, inactive), default);
                Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveChatRoleModelsAsync(chat, saved.Version, new(false, one), default))).StatusCode);
                await Send("one-third");
                var last = (await api.AcquireWorkerWorkAsync(legacy)).Value.WorkItem!;
                Assert.Null(last.RoleModels);
                Assert.Equal(inactive, (await api.ReadChatRoleModelsAsync(chat, default)).Models);
            }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ChatRoleScopeSurvivesRestartAndFreezesTheEffectiveModelsAtSend()
    {
        var root = Directory.CreateTempSubdirectory("ao-chat-roles-").FullName;
        try
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes("model"));
            var first = await InstallAsync(root, "first.gguf", input);
            input.Position = 0;
            var second = await InstallAsync(root, "second.gguf", input);
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "test.db")),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                endpointFilePath: Path.Combine(root, "config", "endpoint.json"), modelDirectory: root);
            var shared = RoleModelsV1.Defaults with { Worker = first, UseJudge = false };
            var custom = new RoleModelsV1(first, second, first, second) { UseCritic = false };
            using var http = new HttpClient();
            string a, b, runA;
            await using (var host = await LocalHostApplication.BuildAsync(options))
            {
                await host.StartAsync();
                await using var endpoint = await LocalHostEndpointPublisher.PublishAsync(host, options);
                var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, default);
                var project = (await api.CreateProjectAsync(new("Chats"), "scope-project")).Value.Id;
                a = (await api.CreateChatAsync(project, new("Same title"), "scope-chat-a")).Value.Id;
                b = (await api.CreateChatAsync(project, new("Same title"), "scope-chat-b")).Value.Id;
                Assert.True((await api.ReadChatRoleModelsAsync(a, default)).InheritsGlobal);
                var global = await api.SaveRoleModelsAsync(0, shared, default);
                Assert.Equal(shared, (await api.ReadChatRoleModelsAsync(a, default)).Models);
                Assert.Equal(HttpStatusCode.PreconditionFailed, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveChatRoleModelsAsync(a, 0, new(false, custom), default))).StatusCode);
                Assert.Equal(HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveChatRoleModelsAsync(a, global.Version, new(true, custom), default))).StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveChatRoleModelsAsync(a, global.Version, new(false, custom with { Worker = new string('c', 64) }), default))).StatusCode);
                var local = await api.SaveChatRoleModelsAsync(a, global.Version, new(false, custom), default);
                Assert.False(local.InheritsGlobal);
                Assert.Equal(shared, local.GlobalModels);
                Assert.Equal(global, await api.ReadRoleModelsAsync(default));
                var other = await api.ReadChatRoleModelsAsync(b, default);
                Assert.Equal(global.Version, other.Version);
                Assert.True(other.InheritsGlobal);
                Assert.Equal(shared, other.Models);
                Assert.Equal(HttpStatusCode.PreconditionFailed, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveChatRoleModelsAsync(a, global.Version, new(true), default))).StatusCode);
                runA = (await api.AppendMessageAsync(a, 0, new("user", "A", "internal", []), "scope-run-a")).Value.RunId;
                await host.StopAsync();
            }

            await using (var host = await LocalHostApplication.BuildAsync(options))
            {
                await host.StartAsync();
                await using var endpoint = await LocalHostEndpointPublisher.PublishAsync(host, options);
                var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, default);
                using var summary = new ChatRoleSummaryViewModel(_ => Task.FromResult<IRoleModelClient>(api));
                await summary.RefreshAsync(a);
                Assert.Contains("個別設定", summary.Heading);
                Assert.Contains("Planner　first.gguf", summary.Details);
                Assert.Contains("Worker・Judge　second.gguf", summary.Details);
                await summary.RefreshAsync(b);
                Assert.Contains("共通設定", summary.Heading);
                Assert.Contains("Worker　first.gguf", summary.Details);
                Assert.DoesNotContain("second.gguf", summary.Details);

                var local = await api.ReadChatRoleModelsAsync(a, default);
                Assert.Equal(custom, local.Models);
                var noOverrides = await api.SaveChatRoleModelsAsync(a, local.Version, new(false, RoleModelsV1.Defaults), default);
                var lease = new WorkerLeaseRequestV1("scope_worker", 30, SupportsRoleModels: true, SupportsAgentSelection: true);
                var frozen = (await api.AcquireWorkerWorkAsync(lease)).Value.WorkItem!;
                Assert.Equal(runA, frozen.RunId);
                Assert.Equal(custom with { Critic = "default" }, frozen.RoleModels);
                await api.CancelRunAsync(runA, "scope-cancel-a");
                Assert.Contains("Critic", Assert.Single(await api.ReadModelHistoryAsync(a, default)).SkippedRoles!);
                var version = (await api.GetChatAsync(a)).Value.Version;
                await api.AppendMessageAsync(a, version, new("user", "A2", "internal", []), "scope-run-a2");
                var unassigned = (await api.AcquireWorkerWorkAsync(lease)).Value.WorkItem!;
                Assert.Null(unassigned.RoleModels);
                await api.CancelRunAsync(unassigned.RunId, "scope-cancel-a2");
                await api.AppendMessageAsync(b, 0, new("user", "B", "internal", []), "scope-run-b");
                var inherited = (await api.AcquireWorkerWorkAsync(lease)).Value.WorkItem!;
                Assert.Equal(shared, inherited.RoleModels);
                await api.CancelRunAsync(inherited.RunId, "scope-cancel-b");
                var changed = shared with { UsePlanner = false };
                await summary.BeginEditAsync();
                var draft = summary.Editor!;
                Assert.False(draft.CanSave);
                draft.Worker = draft.WorkerChoices.Single(x => x.Id == second);
                var updated = await api.SaveRoleModelsAsync(1, changed, default);
                Assert.False(await summary.SaveEditAsync());
                Assert.Contains("再読み込み", draft.Message);
                Assert.Same(draft, summary.Editor);
                Assert.Equal(changed, (await api.ReadChatRoleModelsAsync(b, default)).Models);
                Assert.Equal(RoleModelsV1.Defaults, (await api.ReadChatRoleModelsAsync(a, default)).Models);
                Assert.Equal(HttpStatusCode.PreconditionFailed, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveChatRoleModelsAsync(a, noOverrides.Version, new(true), default))).StatusCode);
                var restored = await api.SaveChatRoleModelsAsync(a, updated.Version, new(true), default);
                Assert.True(restored.InheritsGlobal);
                Assert.Equal(changed, restored.Models);
                await api.SaveRoleModelsAsync(updated.Version, shared, default);
                Assert.Equal(shared, (await api.ReadChatRoleModelsAsync(a, default)).Models);
                await draft.ReloadAsync();
                Assert.False(draft.CanSave);
                draft.UsePlanner = false;
                draft.UseRoleModels = false;
                draft.SingleModel = draft.Choices.Single(x => x.Id == second);
                Assert.True(await summary.SaveEditAsync());
                Assert.Null(summary.Editor);
                Assert.Contains("個別設定 · 単一モデル", summary.Heading);
                Assert.Contains("Worker・Critic　second.gguf", summary.Details);
                Assert.Contains("省略　Planner・Judge", summary.Details);
                Assert.Equal(shared, (await api.ReadRoleModelsAsync(default)).Models);
                Assert.Equal(shared, (await api.ReadChatRoleModelsAsync(a, default)).Models);
                var edited = await api.ReadChatRoleModelsAsync(b, default);
                Assert.False(edited.InheritsGlobal);
                Assert.Equal(first, edited.Models.Worker);
                Assert.Equal(second, edited.Models.SingleModel);
                await api.AppendMessageAsync(b, (await api.GetChatAsync(b)).Value.Version,
                    new("user", "B2", "internal", []), "scope-run-b2");
                var next = (await api.AcquireWorkerWorkAsync(lease)).Value.WorkItem!;
                Assert.Equal(edited.Models.ForExecution(), next.RoleModels);
                await api.CancelRunAsync(next.RunId, "scope-cancel-b2");

                await api.DeleteChatAsync(a, (await api.GetChatAsync(a)).Value.Version, default);
                Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.ReadChatRoleModelsAsync(a, default))).StatusCode);
                Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveChatRoleModelsAsync(a, restored.Version, new(false, custom), default))).StatusCode);
            }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RoleSettingsRejectInvalidSelectionsAndKeepRunSnapshotAcrossHostRestart()
    {
        var root = Directory.CreateTempSubdirectory("ao-role-api-").FullName;
        try
        {
            using var input = new MemoryStream(Encoding.UTF8.GetBytes("model"));
            var id = await InstallAsync(root, "main.gguf", input);
            using var projection = new MemoryStream(Encoding.UTF8.GetBytes("auxiliary"));
            var auxiliary = await InstallAsync(root, "model-mmproj.gguf", projection);
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "test.db")),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                endpointFilePath: Path.Combine(root, "config", "endpoint.json"), modelDirectory: root);
            var selected = new RoleModelsV1(id, "default", id, id);
            string historyChat;
            using var http = new HttpClient();
            await using (var host = await LocalHostApplication.BuildAsync(options))
            {
                await host.StartAsync();
                await using var endpoint = await LocalHostEndpointPublisher.PublishAsync(host, options);
                var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, default);
                Assert.Equal(new RoleModelSettingsV1(0, RoleModelsV1.Defaults, true, true, SupportsSingleModel: true, SupportsUserAgents: true, SupportsWebSearch: true), await api.ReadRoleModelsAsync(default));
                foreach (var invalid in new[] { "../model.gguf", auxiliary, new string('f', 64) })
                {
                    var error = await Assert.ThrowsAsync<LocalApiException>(() =>
                        api.SaveRoleModelsAsync(0, selected with { Worker = invalid }, default));
                    Assert.Equal(invalid.Length == 64 ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, error.StatusCode);
                }
                Assert.Equal(1, (await api.SaveRoleModelsAsync(0, selected, default)).Version);
                var conflict = await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveRoleModelsAsync(0, RoleModelsV1.Defaults, default));
                Assert.Equal(HttpStatusCode.PreconditionFailed, conflict.StatusCode);
                var project = await api.CreateProjectAsync(new CreateProjectRequestV1("Models"), "role-project");
                var chat = await api.CreateChatAsync(project.Value.Id, new CreateChatRequestV1("Roles"), "role-chat");
                historyChat = chat.Value.Id;
                await api.AppendMessageAsync(chat.Value.Id, 0, new AppendMessageRequestV1("user", "Hello", "internal", []), "role-start");
                // The pending Run keeps its prior assignments even after disabling and restarting.
                File.Delete(Path.Combine(root, id, "main.gguf"));
                var disabled = selected with { Enabled = false };
                var invalidOff = await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveRoleModelsAsync(1, disabled with { Worker = id }, default));
                Assert.Equal(HttpStatusCode.Conflict, invalidOff.StatusCode);
                var off = await api.SaveRoleModelsAsync(1, disabled, default);
                Assert.Equal(disabled, off.Models);
                Assert.True(off.SupportsToggle);
                var stale = await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveRoleModelsAsync(1, disabled, default));
                Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
                var missing = await Assert.ThrowsAsync<LocalApiException>(() =>
                    api.SaveRoleModelsAsync(2, selected, default));
                Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
                input.Position = 0;
                Assert.Equal(id, await InstallAsync(root, "main.gguf", input));
                await host.StopAsync();
            }
            await using (var host = await LocalHostApplication.BuildAsync(options))
            {
                await host.StartAsync();
                await using var endpoint = await LocalHostEndpointPublisher.PublishAsync(host, options);
                var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, default);
                Assert.Equal(new RoleModelSettingsV1(2, selected with { Enabled = false }, true, true, SupportsSingleModel: true, SupportsUserAgents: true, SupportsWebSearch: true), await api.ReadRoleModelsAsync(default));
                Assert.Null((await api.AcquireWorkerWorkAsync(new("old_worker", 30))).Value.WorkItem);
                var work = (await api.AcquireWorkerWorkAsync(new("new_worker", 30, SupportsRoleModels: true))).Value.WorkItem!;
                Assert.Equal(selected, work.RoleModels);
                Assert.Equal(1, work.AttemptCount);
                var routing = await api.StartWorkerRoutingAsync(work.WorkItemId, new("new_worker", work.RunId, work.RunVersion));
                await api.DecideWorkerRoutingAsync(work.WorkItemId, new("new_worker", work.RunId, routing.Value.Version));
                await api.RecordModelUsageAsync(work.WorkItemId, new("new_worker", work.RunId, "planner",
                    new("installed-" + id, "main.gguf")), default);
                await api.CancelRunAsync(work.RunId, "history-cancel");
                await host.StopAsync();
            }
            await using (var host = await LocalHostApplication.BuildAsync(options))
            {
                await host.StartAsync();
                await using var endpoint = await LocalHostEndpointPublisher.PublishAsync(host, options);
                var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, default);
                var current = await api.GetChatAsync(historyChat);
                var next = await api.AppendMessageAsync(historyChat, current.Value.Version,
                    new("user", "Next", "internal", []), "role-next");
                var restored = await api.SaveRoleModelsAsync(2, selected, default);
                Assert.Equal(selected, restored.Models);
                var unassigned = (await api.AcquireWorkerWorkAsync(new("legacy", 30))).Value.WorkItem!;
                Assert.Equal(next.Value.RunId, unassigned.RunId);
                Assert.Null(unassigned.RoleModels);
                await api.CancelRunAsync(unassigned.RunId, "cancel-off");
                var runs = await api.ReadModelHistoryAsync(historyChat, default);
                Assert.Equal(2, runs.Length);
                Assert.Equal(next.Value.RunId, runs[0].RunId);
                Assert.Empty(runs[0].Models);
                Assert.Equal("cancelled", runs[1].State);
                Assert.Equal("main.gguf", Assert.Single(runs[1].Models).FileName);
                var reopened = await api.GetChatAsync(historyChat);
                await api.AppendMessageAsync(historyChat, reopened.Value.Version,
                    new("user", "After restoring", "internal", []), "role-restored");
                var active = (await api.AcquireWorkerWorkAsync(new("updated", 30, SupportsRoleModels: true))).Value.WorkItem!;
                Assert.Equal(selected, active.RoleModels);
            }
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }

    [LiveStatusFact]
    public async Task SwitchesRealSessionRestoresOnFailureAndRemembersSelection()
    {
        var root = Directory.CreateTempSubdirectory("ao-switch-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var token = deadline.Token;
            var model = Environment.GetEnvironmentVariable("AO_TEST_STATUS_GGUF")!;
            var libraryPath = Path.Combine(root, "models");
            using var weight = File.OpenRead(Environment.GetEnvironmentVariable("AO_TEST_SWITCH_GGUF") ?? model);
            const string fileName = "second-model.gguf";
            var id = await InstallAsync(libraryPath, fileName, weight);
            using var invalid = new MemoryStream(Encoding.UTF8.GetBytes("invalid gguf"));
            var bad = await InstallAsync(libraryPath, "broken.gguf", invalid);
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "test.db")),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), endpointFilePath: Path.Combine(root, "config", "endpoint.json"),
                modelDirectory: libraryPath);
            await using var host = await LocalHostApplication.BuildAsync(options, cancellationToken: token);
            await host.StartAsync(token);
            await using var endpoint = await LocalHostEndpointPublisher.PublishAsync(host, options, token);
            using var http = new HttpClient();
            var api = await LocalHostDiscovery.ConnectAsync(http, options.EndpointFilePath, token);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var launch = new LlamaCppRuntimeLaunchOptions(Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!,
                model, "switch-test", Path.Combine(root, "runtime"), port, ContextSize: 256, Threads: 2);
            var library = new InstalledModelLibrary(libraryPath);
            var sharedConfig = new Microsoft.Extensions.Configuration.ConfigurationManager();
            sharedConfig["OrchestrationWorker:Runtime:ModelPath"] = model;
            var sharedRoles = WorkerModelAssignments.Resolve(sharedConfig,
                ("Generation", true, launch.ModelId), ("Planner", true, launch.ModelId), ("Critic", false, null));
            await using var runtime = new SwitchableRuntime(launch, library, TimeSpan.FromSeconds(30), sharedRoles);
            await runtime.StartAsync(token);
            Assert.Equal(2, (await api.InstalledAsync(token)).Length);
            long seq = 0;
            async Task<string> Select(string target)
            {
                await api.ReportWorkerModelAsync(runtime.Instance, new("loaded", runtime.Current!.Identity, DateTimeOffset.UtcNow, ++seq, true), token);
                var request = await api.LoadInstalledAsync(target, token);
                await runtime.ProcessSelectionAsync(api, token);
                var result = (await api.SelectionAsync(token)).Request!;
                Assert.Equal(request.RequestId, result.RequestId);
                return result.State;
            }
            using var editor = new RoleModelsViewModel(_ => Task.FromResult<IRoleModelClient>(api));
            await editor.ReloadAsync();
            editor.UseRoleModels = false;
            editor.SingleModel = editor.Choices.Single(x => x.Id == id);
            Assert.True(await editor.SaveAsync());
            var project = (await api.CreateProjectAsync(new("Single model"), "single-project")).Value;
            var chat = (await api.CreateChatAsync(project.Id, new("Single model"), "single-chat")).Value;
            await api.AppendMessageAsync(chat.Id, 0, new("user", "Hi", "internal", []), "single-message");
            var lease = (await api.AcquireWorkerWorkAsync(new("single_worker", 30, SupportsRoleModels: true))).Value.WorkItem!;
            Assert.Equal(id, lease.RoleModels!.Planner);
            Assert.Equal(id, lease.RoleModels.Worker);
            var installed = new SwitchableRuntime.InstalledRuntime(runtime, lease.RoleModels.Worker);
            await api.CancelRunAsync(lease.RunId, "single-cancel");
            async Task Generate(ILocalModelRuntime target)
            {
                var complete = false;
                await foreach (var item in target.GenerateAsync(new("role", launch.ModelId, [new("user", "Hi")],
                    LocalModelReasoningMode.ModelDefault, 4, null, DateTimeOffset.UtcNow.AddSeconds(60)), token))
                    complete |= item.Type == "completed";
                Assert.True(complete);
            }
            await Generate(installed);
            var session = runtime.Current!;
            Assert.Equal(id, session.Identity.InstallationId);
            Assert.Equal(installed.ModelId, session.Identity.ModelId);
            Assert.Equal(Path.GetFileName(model), runtime.DefaultModels.Worker);
            await Generate(installed);
            Assert.Same(session, runtime.Current);
            await Assert.ThrowsAsync<LocalModelRuntimeException>(() =>
                Generate(new SwitchableRuntime.InstalledRuntime(runtime, new string('0', 64))));
            editor.UseRoleModels = true;
            editor.Reset();
            Assert.True(await editor.SaveAsync());
            await Generate(runtime);
            Assert.Equal(Path.GetFileName(model), runtime.Current!.Identity.FileName);
            Assert.Null(runtime.Current.Identity.InstallationId);
            Assert.Equal("loaded", await Select(id));
            Assert.Equal(fileName, runtime.DefaultModels.Planner);
            Assert.Null(runtime.DefaultModels.Critic);
            Assert.Equal(fileName, runtime.Current!.Identity.FileName);
            Assert.Equal(fileName, runtime.DefaultModels.Worker);
            var events = new List<string>();
            await foreach (var item in runtime.GenerateAsync(new("test", "switch-test", [new("user", "Hi")],
                LocalModelReasoningMode.ModelDefault, 4, null, DateTimeOffset.UtcNow.AddSeconds(30)), token)) events.Add(item.Type);
            Assert.Contains("completed", events);
            Assert.Equal("failed", await Select(bad));
            Assert.Equal(fileName, runtime.Current!.Identity.FileName);
            Assert.Equal(fileName, runtime.DefaultModels.Worker);
            await runtime.DisposeAsync();
            // A fixed role must ignore the persisted interactive selection without replacing it.
            var config = new Microsoft.Extensions.Configuration.ConfigurationManager();
            config["OrchestrationWorker:Planner:ModelPath"] = model;
            var pinned = WorkerModelAssignments.Resolve(config, ("Planner", true, launch.ModelId));
            await using (var fixedRuntime = new SwitchableRuntime(launch, library, TimeSpan.FromSeconds(30), pinned))
            {
                await fixedRuntime.StartAsync(token);
                Assert.False(fixedRuntime.CanSwitch);
                Assert.Equal(Path.GetFileName(model), fixedRuntime.Current!.Identity.FileName);
            }
            await using var restarted = new SwitchableRuntime(launch, library, TimeSpan.FromSeconds(30), sharedRoles);
            await restarted.StartAsync(token);
            Assert.Equal(fileName, restarted.Current!.Identity.FileName);
            Assert.Equal(id, restarted.Current.Identity.InstallationId);
            Assert.Equal(fileName, restarted.DefaultModels.Planner);
            // Reuse the same request path with the restarted instance after releasing the old reporter.
            await api.ReportWorkerModelAsync(runtime.Instance, new("unloaded", null, DateTimeOffset.UtcNow, ++seq, false), token);
            await api.ReportWorkerModelAsync(restarted.Instance, new("loaded", restarted.Current.Identity, DateTimeOffset.UtcNow, 1, true), token);
            await api.LoadInstalledAsync("default", token);
            await restarted.ProcessSelectionAsync(api, token);
            Assert.Equal("loaded", (await api.SelectionAsync(token)).Request!.State);
            Assert.Equal(Path.GetFileName(model), restarted.Current!.Identity.FileName);
            Assert.Equal(Path.GetFileName(model), restarted.DefaultModels.Worker);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }
}

