using System.Runtime.CompilerServices;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Orchestrator.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace AiOrchestration.Integration.Tests;

public sealed class PlannerRuntimeIntegrationTests
{
    private const string Token = "planner-runtime-session-token-at-least-32-bytes";
    private const string ValidPlan = """
        {"plan_schema_version":"task-plan-v1","tasks":[{"task_key":"answer","type":"general","title":"Answer","objective":"Produce a bounded answer","dependencies":[],"required_capabilities":[],"acceptance_criteria":["Answer is bounded"],"risk_level":"low","max_attempts":2}]}
        """;

    [Fact]
    public async Task PlannerContextAndFailureAreProtectedAtomicAndReplaySafe()
    {
        using var files = new TemporaryHostFiles();
        await using var host = await LocalHostApplication.BuildAsync(new LocalHostOptions(files.ConnectionString, Token));
        await host.StartAsync();
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, new Uri(new Uri(host.Urls.Single()), "/api/v1/"), Token);
        var accepted = await CreateRunAsync(client, "protected planner request");
        var work = (await client.AcquireWorkerWorkAsync(new WorkerLeaseRequestV1("worker_planner", 30))).Value.WorkItem!;
        var routing = await client.StartWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingRequestV1("worker_planner", work.RunId, work.RunVersion));
        var decision = await client.DecideWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingDecisionRequestV1("worker_planner", work.RunId, routing.Value.Version));

        var context = await client.GetWorkerPlannerContextAsync(
            work.WorkItemId,
            new WorkerPlannerContextRequestV1(
                "worker_planner",
                work.RunId,
                decision.Value.RunVersion,
                "planner-context-v1"));
        Assert.Equal("protected planner request", context.Value.RequestText);
        Assert.Equal("model_default", context.Value.ReasoningMode);

        var request = new WorkerPlanFailureRequestV1(
            "worker_planner",
            work.RunId,
            decision.Value.RunVersion,
            "planner-generation-result-v1",
            "PLANNER_INVALID_OUTPUT", new("planning.gguf"));
        var failed = await client.CommitWorkerPlanFailureAsync(work.WorkItemId, request);
        var replay = await client.CommitWorkerPlanFailureAsync(
            work.WorkItemId,
            request with { ExpectedRunVersion = failed.Value.RunVersion });

        Assert.Equal("failed", failed.Value.RunState);
        Assert.Equal(failed.Value, replay.Value);
        var snapshot = await client.GetRunAsync(accepted.RunId);
        Assert.Equal("failed", snapshot.Value.State);
        Assert.Equal("planner_invalid_output", snapshot.Value.CompletionReason);
        Assert.Equal(new RunFailureV1("planner", "PLANNER_INVALID_OUTPUT", ModelName: "planning.gguf"), snapshot.Value.Failure);

        await using var connection = new SqliteConnection(files.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
              (select state from ops_work_items where id = @work_id),
              (select count(*) from app_run_plans where run_id = @run_id),
              (select count(*) from app_tasks where run_id = @run_id),
              (select count(*) from app_run_events where run_id = @run_id and event_type = 'run.failed.v1'),
              (select count(*) from ops_outbox_messages where aggregate_id = @run_id and event_type = 'run.failed.v1'),
              (select group_concat(payload, '') from app_run_events where run_id = @run_id)
            """;
        command.Parameters.AddWithValue("@work_id", work.WorkItemId);
        command.Parameters.AddWithValue("@run_id", work.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("failed", reader.GetString(0));
        Assert.Equal(0L, reader.GetInt64(1));
        Assert.Equal(0L, reader.GetInt64(2));
        Assert.Equal(1L, reader.GetInt64(3));
        Assert.Equal(1L, reader.GetInt64(4));
        Assert.DoesNotContain("protected planner request", reader.GetString(5), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnabledWorkerPlansAndExecutesWithoutManualPlanApi()
    {
        using var files = new TemporaryHostFiles();
        var hostOptions = new LocalHostOptions(files.ConnectionString, Token, endpointFilePath: files.EndpointPath);
        await using var host = await LocalHostApplication.BuildAsync(hostOptions);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, hostOptions);
        using var setupHttpClient = new HttpClient();
        var client = await LocalHostDiscovery.ConnectAsync(setupHttpClient, files.EndpointPath);
        var accepted = await CreateRunAsync(client, "Produce a local answer");
        var runtime = new PlannerAndTaskRuntime();
        var plannerOptions = new PlannerGenerationOptions(true, "local-model", 4096, TimeSpan.FromSeconds(30));
        var generationOptions = new WorkerGenerationOptions(true, "local-model", 2048, TimeSpan.FromSeconds(30));
        var criticOptions = new CriticGenerationOptions(false, null);
        using var workerHttpClient = new HttpClient();
        var worker = new OrchestrationWorker(
            workerHttpClient,
            new OrchestrationWorkerOptions(
                files.EndpointPath,
                4,
                TimeSpan.FromMilliseconds(20),
                generationOptions,
                plannerOptions),
            new TaskGenerationExecutor(runtime, generationOptions),
            new PlannerGenerationExecutor(runtime, plannerOptions),
            new CriticGenerationExecutor(runtime, criticOptions),
            new DeterministicVerifierExecutor(),
            NullLogger<OrchestrationWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitForStateAsync(client, accepted.RunId, "criticizing", TimeSpan.FromSeconds(10));
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(stop.Token);
            worker.Dispose();
        }

        Assert.Contains(runtime.Requests, request => request.RequestId.StartsWith("planner_", StringComparison.Ordinal));
        Assert.Contains(runtime.Requests, request => request.RequestId.StartsWith("generation_", StringComparison.Ordinal));
        await using var connection = new SqliteConnection(files.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
              (select count(*) from app_run_plans where run_id = @run_id),
              (select count(*) from app_tasks where run_id = @run_id and state = 'succeeded'),
              (select count(*) from app_answer_candidates where run_id = @run_id)
            """;
        command.Parameters.AddWithValue("@run_id", accepted.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(1L, reader.GetInt64(1));
        Assert.Equal(1L, reader.GetInt64(2));
    }

    [Fact]
    public async Task CriticEnabledWorkerAdvancesReviewWithoutManualCriticApi()
    {
        using var files = new TemporaryHostFiles();
        var hostOptions = new LocalHostOptions(files.ConnectionString, Token, endpointFilePath: files.EndpointPath);
        await using var host = await LocalHostApplication.BuildAsync(hostOptions);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, hostOptions);
        using var setupHttpClient = new HttpClient();
        var client = await LocalHostDiscovery.ConnectAsync(setupHttpClient, files.EndpointPath);
        var accepted = await CreateRunAsync(client, "Produce and review a local answer");
        var runtime = new PlannerAndTaskRuntime();
        var plannerOptions = new PlannerGenerationOptions(true, "local-model", 4096, TimeSpan.FromSeconds(30));
        var generationOptions = new WorkerGenerationOptions(true, "local-model", 2048, TimeSpan.FromSeconds(30));
        var criticOptions = new CriticGenerationOptions(true, "local-model", 2048, TimeSpan.FromSeconds(30));
        using var workerHttpClient = new HttpClient();
        var worker = new OrchestrationWorker(
            workerHttpClient,
            new OrchestrationWorkerOptions(
                files.EndpointPath,
                4,
                TimeSpan.FromMilliseconds(20),
                generationOptions,
                plannerOptions,
                criticOptions),
            new TaskGenerationExecutor(runtime, generationOptions),
            new PlannerGenerationExecutor(runtime, plannerOptions),
            new CriticGenerationExecutor(runtime, criticOptions),
            new DeterministicVerifierExecutor(),
            NullLogger<OrchestrationWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitForStateAsync(client, accepted.RunId, "verifying", TimeSpan.FromSeconds(10));
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(stop.Token);
            worker.Dispose();
        }

        Assert.Contains(runtime.Requests, request => request.RequestId.StartsWith("critic_", StringComparison.Ordinal));
        await using var connection = new SqliteConnection(files.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
              (select count(*) from app_critic_reviews where run_id = @run_id),
              (select count(*) from ops_work_items where run_id = @run_id and work_type = 'run.review.v1' and state = 'completed'),
              (select count(*) from ops_work_items where run_id = @run_id and work_type = 'run.verify.v1' and state = 'queued')
            """;
        command.Parameters.AddWithValue("@run_id", accepted.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((1L, 1L, 1L), (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
    }

    [Fact]
    public async Task UnexpectedPlannerExceptionStopsRenewalAndWorkRecoversAfterLeaseExpiry()
    {
        using var files = new TemporaryHostFiles();
        var hostOptions = new LocalHostOptions(files.ConnectionString, Token, endpointFilePath: files.EndpointPath);
        await using var host = await LocalHostApplication.BuildAsync(hostOptions);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, hostOptions);
        using var setupHttpClient = new HttpClient();
        var client = await LocalHostDiscovery.ConnectAsync(setupHttpClient, files.EndpointPath);
        var accepted = await CreateRunAsync(client, "Recover after an unexpected Planner exception");
        var runtime = new DelayedThrowingRuntime();
        var plannerOptions = new PlannerGenerationOptions(true, "local-model", 4096, TimeSpan.FromSeconds(30));
        var generationOptions = new WorkerGenerationOptions(false, null);
        var criticOptions = new CriticGenerationOptions(false, null);
        using var workerHttpClient = new HttpClient();
        var worker = new OrchestrationWorker(
            workerHttpClient,
            new OrchestrationWorkerOptions(
                files.EndpointPath,
                2,
                TimeSpan.FromMilliseconds(20),
                generationOptions,
                plannerOptions),
            new TaskGenerationExecutor(runtime, generationOptions),
            new PlannerGenerationExecutor(runtime, plannerOptions),
            new CriticGenerationExecutor(runtime, criticOptions),
            new DeterministicVerifierExecutor(),
            NullLogger<OrchestrationWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await runtime.Throwing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(stop.Token);
            worker.Dispose();
        }

        await Task.Delay(TimeSpan.FromSeconds(3));
        var recovered = await client.AcquireWorkerWorkAsync(new WorkerLeaseRequestV1("recovery_worker", 30));
        Assert.NotNull(recovered.Value.WorkItem);
        Assert.Equal(accepted.RunId, recovered.Value.WorkItem!.RunId);
        Assert.Equal("planning", recovered.Value.WorkItem.RunState);

        await using var connection = new SqliteConnection(files.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
              (select count(*) from app_run_plans where run_id = @run_id),
              (select count(*) from app_run_events where run_id = @run_id and event_type = 'run.failed.v1')
            """;
        command.Parameters.AddWithValue("@run_id", accepted.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0L, reader.GetInt64(0));
        Assert.Equal(0L, reader.GetInt64(1));
    }

    private static async Task<RunAcceptedResponseV1> CreateRunAsync(LocalApiClient client, string requestText)
    {
        var project = await client.CreateProjectAsync(
            new CreateProjectRequestV1("Planner runtime"),
            $"planner-project-{Guid.NewGuid():N}");
        var chat = await client.CreateChatAsync(
            project.Value.Id,
            new CreateChatRequestV1("Planner runtime"),
            $"planner-chat-{Guid.NewGuid():N}");
        var accepted = await client.AppendMessageAsync(
            chat.Value.Id,
            0,
            new AppendMessageRequestV1("user", requestText, "internal", []),
            $"planner-run-{Guid.NewGuid():N}");
        return accepted.Value;
    }

    private static async Task WaitForStateAsync(
        LocalApiClient client,
        string runId,
        string expectedState,
        TimeSpan timeout)
    {
        using var cancellation = new CancellationTokenSource(timeout);
        while (true)
        {
            var run = await client.GetRunAsync(runId, cancellation.Token);
            if (run.Value.State == expectedState)
            {
                return;
            }
            await Task.Delay(25, cancellation.Token);
        }
    }

    private sealed class PlannerAndTaskRuntime : ILocalModelRuntime
    {
        public List<LocalModelGenerationRequest> Requests { get; } = [];

        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
            LocalModelGenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Requests.Add(request);
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            var output = request.RequestId.StartsWith("planner_", StringComparison.Ordinal)
                ? ValidPlan
                : request.RequestId.StartsWith("critic_", StringComparison.Ordinal)
                    ? "{\"result_schema_version\":\"critic-result-v1\",\"decision\":\"accepted\",\"findings\":[{\"finding_key\":\"requirements_satisfied\",\"category\":\"requirement\",\"severity\":\"info\",\"code\":\"REQUIREMENTS_SATISFIED\",\"evidence_gap\":false,\"revision_instruction\":null}]}"
                    : "Local answer";
            yield return new LocalModelGenerationEvent(
                "output_delta",
                output,
                null,
                null);
            yield return new LocalModelGenerationEvent(
                "completed",
                null,
                new LocalModelUsage(8, 4, 12),
                "stop");
        }
    }

    private sealed class DelayedThrowingRuntime : ILocalModelRuntime
    {
        public TaskCompletionSource Throwing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
            LocalModelGenerationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1_200), cancellationToken);
            Throwing.TrySetResult();
            throw new InvalidOperationException("Injected unexpected Planner failure.");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    private sealed class TemporaryHostFiles : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "ai-orchestration-planner-tests",
            Guid.NewGuid().ToString("N"));

        public TemporaryHostFiles()
        {
            Directory.CreateDirectory(_directory);
            ConnectionString = SqliteSchema.CreateConnectionString(Path.Combine(_directory, "planner.db"));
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
