using System.Runtime.CompilerServices;
using AiOrchestration.Application.Ports;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Orchestrator.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiOrchestration.Integration.Tests;

public sealed class OrchestrationWorkerGenerationTests
{
    private const string Token = "worker-generation-session-token-at-least-32-bytes";

    [Fact]
    public async Task RunCancellationCancelsGenerationAndPreventsLateTerminalCommit()
    {
        using var files = new TemporaryHostFiles();
        var options = new LocalHostOptions(files.ConnectionString, Token, endpointFilePath: files.EndpointPath);
        await using var host = await LocalHostApplication.BuildAsync(options);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var setupHttpClient = new HttpClient();
        var client = await LocalHostDiscovery.ConnectAsync(setupHttpClient, files.EndpointPath);
        var project = await client.CreateProjectAsync(
            new CreateProjectRequestV1("Worker generation cancellation"),
            "worker-generation-project");
        var chat = await client.CreateChatAsync(
            project.Value.Id,
            new CreateChatRequestV1("Worker generation cancellation"),
            "worker-generation-chat");
        var accepted = await client.AppendMessageAsync(
            chat.Value.Id,
            0,
            new AppendMessageRequestV1("user", "Generate locally", "internal", []),
            "worker-generation-run");
        var work = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("setup_worker", 30))).Value.WorkItem!;
        var routing = await client.StartWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingRequestV1("setup_worker", work.RunId, work.RunVersion));
        var decision = await client.DecideWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingDecisionRequestV1("setup_worker", work.RunId, routing.Value.Version));
        _ = await client.CommitWorkerPlanAsync(
            work.WorkItemId,
            new WorkerPlanCommitRequestV1(
                "setup_worker",
                work.RunId,
                decision.Value.RunVersion,
                "task-plan-v1",
                [new WorkerPlanTaskRequestV1(
                    "generate",
                    "general",
                    "Generate",
                    "Create a public answer",
                    [],
                    [],
                    ["Return bounded text"],
                    "low",
                    2)]));
        await ExpireLeaseAsync(files.ConnectionString, work.WorkItemId);

        var runtime = new BlockingRuntime();
        var generationOptions = new WorkerGenerationOptions(true, "local-model", 2048, TimeSpan.FromSeconds(120));
        using var workerHttpClient = new HttpClient();
        var worker = new OrchestrationWorker(
            workerHttpClient,
            new OrchestrationWorkerOptions(files.EndpointPath, 2, TimeSpan.FromMilliseconds(50), generationOptions),
            new TaskGenerationExecutor(runtime, generationOptions),
            NullLogger<OrchestrationWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await runtime.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await client.CancelRunAsync(accepted.Value.RunId, "cancel-worker-generation");
            await runtime.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(stop.Token);
            worker.Dispose();
        }

        await using var connection = new SqliteConnection(files.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "select state, completion_schema_version from app_task_attempts where run_id = @run_id";
        command.Parameters.AddWithValue("@run_id", accepted.Value.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("cancelled", reader.GetString(0));
        Assert.Equal("task-result-v1", reader.GetString(1));
    }

    private static async Task ExpireLeaseAsync(string connectionString, string workItemId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "update ops_work_items set lease_expires_at = '2000-01-01T00:00:00.0000000+00:00' where id = @id";
        command.Parameters.AddWithValue("@id", workItemId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private sealed class BlockingRuntime : ILocalModelRuntime
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
            LocalModelGenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled.TrySetResult();
                throw;
            }
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    private sealed class TemporaryHostFiles : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "ai-orchestration-worker-generation-tests",
            Guid.NewGuid().ToString("N"));

        public TemporaryHostFiles()
        {
            Directory.CreateDirectory(_directory);
            ConnectionString = SqliteSchema.CreateConnectionString(Path.Combine(_directory, "worker-generation.db"));
            EndpointPath = Path.Combine(_directory, "endpoint.json");
        }

        public string ConnectionString { get; }
        public string EndpointPath { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }
}
