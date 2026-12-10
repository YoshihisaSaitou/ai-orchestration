using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Orchestrator.Worker;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class InstalledModelSwitchTests
{
    private static async Task<string> InstallAsync(string root, string name, Stream input)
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
            await using var runtime = new SwitchableRuntime(launch, library, TimeSpan.FromSeconds(30));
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
            Assert.Equal("loaded", await Select(id));
            Assert.Equal(fileName, runtime.Current!.Identity.FileName);
            var events = new List<string>();
            await foreach (var item in runtime.GenerateAsync(new("test", "switch-test", [new("user", "Hi")],
                LocalModelReasoningMode.ModelDefault, 4, null, DateTimeOffset.UtcNow.AddSeconds(30)), token)) events.Add(item.Type);
            Assert.Contains("completed", events);
            Assert.Equal("failed", await Select(bad));
            Assert.Equal(fileName, runtime.Current!.Identity.FileName);
            await runtime.DisposeAsync();
            await using var restarted = new SwitchableRuntime(launch, library, TimeSpan.FromSeconds(30));
            await restarted.StartAsync(token);
            Assert.Equal(fileName, restarted.Current!.Identity.FileName);
            Assert.Equal(id, restarted.Current.Identity.InstallationId);
            // Reuse the same request path with the restarted instance after releasing the old reporter.
            await api.ReportWorkerModelAsync(runtime.Instance, new("unloaded", null, DateTimeOffset.UtcNow, ++seq, false), token);
            await api.ReportWorkerModelAsync(restarted.Instance, new("loaded", restarted.Current.Identity, DateTimeOffset.UtcNow, 1, true), token);
            await api.LoadInstalledAsync("default", token);
            await restarted.ProcessSelectionAsync(api, token);
            Assert.Equal("loaded", (await api.SelectionAsync(token)).Request!.State);
            Assert.Equal(Path.GetFileName(model), restarted.Current!.Identity.FileName);
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }
}

