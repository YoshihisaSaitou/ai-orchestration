using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AiOrchestration.Client;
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
    public async Task RealWorkerProbeReachesDesktopThroughIsolatedHost()
    {
        var root = Directory.CreateTempSubdirectory("ao-status-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var token = deadline.Token;
            var modelPath = Environment.GetEnvironmentVariable("AO_TEST_STATUS_GGUF")!;
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "status.db")),
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), endpointFilePath: Path.Combine(root, "config", "endpoint.json"));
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
            await using var runtime = await LlamaCppRuntimeSession.StartAsync(new(
                Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!, modelPath, "status-test-alias",
                Path.Combine(root, "runtime"), port, ContextSize: 256, Threads: 2), token);
            using var reporter = new RuntimeStatusReporter(http, options.EndpointFilePath, runtime, runtime.Identity,
                NullLogger<RuntimeStatusReporter>.Instance);
            await reporter.StartAsync(token);
            try
            {
                var display = new CurrentModelViewModel(api.ReadRuntimeStatusAsync);
                while ((await api.ReadRuntimeStatusAsync(token)).State != "loaded") await Task.Delay(250, token);
                await display.RefreshAsync(token);
                Assert.Contains(Path.GetFileName(modelPath) + "（status-test-alias）", display.Label);
                Assert.DoesNotContain(root, display.Label);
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
