using System.Runtime.CompilerServices;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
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
        var plannerOptions = new PlannerGenerationOptions(false, null);
        var criticOptions = new CriticGenerationOptions(false, null);
        using var workerHttpClient = new HttpClient();
        var worker = new OrchestrationWorker(
            workerHttpClient,
            new OrchestrationWorkerOptions(files.EndpointPath, 2, TimeSpan.FromMilliseconds(50), generationOptions),
            new TaskGenerationExecutor(runtime, generationOptions),
            new PlannerGenerationExecutor(runtime, plannerOptions),
            new CriticGenerationExecutor(runtime, criticOptions),
            new DeterministicVerifierExecutor(),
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

    [Theory]
    [InlineData("accepted")]
    [InlineData("rejected")]
    [InlineData("low_coverage")]
    [InlineData("low_support")]
    [InlineData("low_consistency")]
    [InlineData("wrong_format")]
    [InlineData("cancelled")]
    public async Task VerifiedCandidateIsPublishedOnlyForAcceptedActiveJudge(string judgeDecision)
    {
        using var files = new TemporaryHostFiles();
        var hostOptions = new LocalHostOptions(files.ConnectionString, Token, endpointFilePath: files.EndpointPath);
        await using var host = await LocalHostApplication.BuildAsync(hostOptions);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, hostOptions);
        using var setupHttpClient = new HttpClient();
        var client = await LocalHostDiscovery.ConnectAsync(setupHttpClient, files.EndpointPath);
        var project = await client.CreateProjectAsync(
            new CreateProjectRequestV1("Verifier Worker"),
            "verifier-worker-project");
        var chat = await client.CreateChatAsync(
            project.Value.Id,
            new CreateChatRequestV1("Verifier Worker"),
            "verifier-worker-chat");
        var accepted = await client.AppendMessageAsync(
            chat.Value.Id,
            0,
            new AppendMessageRequestV1("user", "Verify the generated arithmetic", "internal", []),
            "verifier-worker-run");
        var executeWork = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("verifier_setup", 30))).Value.WorkItem!;
        var routing = await client.StartWorkerRoutingAsync(
            executeWork.WorkItemId,
            new WorkerRoutingRequestV1("verifier_setup", executeWork.RunId, executeWork.RunVersion));
        var decision = await client.DecideWorkerRoutingAsync(
            executeWork.WorkItemId,
            new WorkerRoutingDecisionRequestV1("verifier_setup", executeWork.RunId, routing.Value.Version));
        var plan = await client.CommitWorkerPlanAsync(
            executeWork.WorkItemId,
            new WorkerPlanCommitRequestV1(
                "verifier_setup",
                executeWork.RunId,
                decision.Value.RunVersion,
                "task-plan-v1",
                [new WorkerPlanTaskRequestV1(
                    "answer", "general", "Answer", "Return arithmetic", [], [],
                    ["Return a complete equation"], "low", 2)]));
        var attempt = (await client.AcquireWorkerTaskAsync(
            executeWork.WorkItemId,
            new WorkerTaskAcquireRequestV1("verifier_setup", executeWork.RunId, plan.Value.RunVersion))).Value.TaskAttempt!;
        await client.CompleteWorkerTaskAsync(
            executeWork.WorkItemId,
            attempt.AttemptId,
            new WorkerTaskCompleteRequestV1(
                "verifier_setup", executeWork.RunId, attempt.TaskId, plan.Value.RunVersion,
                attempt.TaskVersion, "task-generation-result-v1", "succeeded",
                "MODEL_GENERATION_COMPLETED", null, "local-model", "worker-task-text-v1",
                "9 / 3 = 3", "stop", new WorkerTaskUsageV1(3, 3, 6)));
        var outcome = await client.CommitWorkerRunOutcomeAsync(
            executeWork.WorkItemId,
            new WorkerRunOutcomeRequestV1(
                "verifier_setup", executeWork.RunId, plan.Value.RunVersion, "run-task-outcome-v1"));
        var reviewWork = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("verifier_review", 30, ["run.review.v1"]))).Value.WorkItem!;
        _ = await client.CommitWorkerCriticResultAsync(
            reviewWork.WorkItemId,
            new WorkerCriticResultRequestV1(
                "verifier_review", executeWork.RunId, reviewWork.RunVersion,
                outcome.Value.AnswerCandidateId!, outcome.Value.AnswerCandidateOutputHash!,
                "critic-result-v1", "accepted",
                [new WorkerCriticFindingV1("verify", "factual", "warning", "VERIFY", true)]));

        var runtime = new BlockingRuntime();
        var generationOptions = new WorkerGenerationOptions(false, null);
        var plannerOptions = new PlannerGenerationOptions(false, null);
        var criticOptions = new CriticGenerationOptions(false, null);
        using var workerHttpClient = new HttpClient();
        var worker = new OrchestrationWorker(
            workerHttpClient,
            new OrchestrationWorkerOptions(
                files.EndpointPath,
                2,
                TimeSpan.FromMilliseconds(50),
                generationOptions,
                plannerOptions,
                criticOptions,
                new VerifierExecutionOptions(true)),
            new TaskGenerationExecutor(runtime, generationOptions),
            new PlannerGenerationExecutor(runtime, plannerOptions),
            new CriticGenerationExecutor(runtime, criticOptions),
            new DeterministicVerifierExecutor(),
            NullLogger<OrchestrationWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var snapshot = await client.GetRunAsync(accepted.Value.RunId, timeout.Token);
                if (snapshot.Value.State == "judging")
                {
                    break;
                }
                await Task.Delay(50, timeout.Token);
            }
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await worker.StopAsync(stop.Token);
            worker.Dispose();
        }

        Assert.False(runtime.Started.Task.IsCompleted);
        var judge = (await client.AcquireWorkerWorkAsync(new("judge", 30, ["run.judge.v1"]))).Value.WorkItem!;
        var context = await client.ReadJudgeContextAsync(judge.WorkItemId, new("judge", judge.RunId, judge.RunVersion), default);
        Assert.Equal("verified", context.Value.Verification);
        Assert.Equal("9 / 3 = 3", context.Value.Candidate);
        var scores = new JudgeScoresV1(0.90m, 0.85m, 0.85m, true, true);
        scores = judgeDecision switch
        {
            "low_coverage" => scores with { Coverage = 0.89m },
            "low_support" => scores with { Support = 0.84m },
            "low_consistency" => scores with { Consistency = 0.84m },
            "wrong_format" => scores with { Format = false },
            "rejected" => scores with { Safety = false },
            _ => scores,
        };
        var result = new JudgeResultV1("judge", judge.RunId, judge.RunVersion, scores, null);
        if (judgeDecision == "accepted")
        {
            var json = System.Text.Json.JsonSerializer.Serialize(result, JudgeJson.Strict);
            var ambiguous = json.Replace("\"safety\":true", "\"safety\":false,\"safety\":true", StringComparison.Ordinal);
            Assert.NotEqual(json, ambiguous);
            using var raw = new HttpRequestMessage(HttpMethod.Post,
                new Uri(new Uri(host.Urls.Single()), $"/api/v1/worker/work-items/{judge.WorkItemId}/judge/result"));
            raw.Headers.Authorization = new("Bearer", Token);
            raw.Content = new StringContent(ambiguous, System.Text.Encoding.UTF8, "application/json");
            using var rejected = await setupHttpClient.SendAsync(raw);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        if (judgeDecision == "cancelled")
        {
            await client.CancelRunAsync(judge.RunId, "cancel-before-judge");
            await Assert.ThrowsAsync<LocalApiException>(() => client.CommitJudgeAsync(judge.WorkItemId, result, default));
        }
        else
        {
            var committed = await client.CommitJudgeAsync(judge.WorkItemId, result, default);
            Assert.Equal(judgeDecision == "accepted" ? "completed" : "failed", committed.Value.State);
            Assert.Equal(committed.Value, (await client.CommitJudgeAsync(judge.WorkItemId, result, default)).Value);
            await Assert.ThrowsAsync<LocalApiException>(() => client.CommitJudgeAsync(judge.WorkItemId,
                result with { Scores = result.Scores! with { Coverage = 0.5m } }, default));
        }
        var history = (await client.GetChatAsync(chat.Value.Id)).Value;
        var replies = history.ActiveConversation.Where(m => m.Role == "assistant").ToArray();
        if (judgeDecision == "accepted")
            Assert.Equal("9 / 3 = 3", Assert.Single(replies).Content);
        else
            Assert.Empty(replies);

        await using var connection = new SqliteConnection(files.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select v.status,
                   (select count(*) from app_verification_batches where run_id = @run_id),
                   (select count(*) from ops_work_items where run_id = @run_id and work_type = 'run.judge.v1')
            from app_verifications v
            join app_claims c on c.id = v.claim_id
            where c.run_id = @run_id
            """;
        command.Parameters.AddWithValue("@run_id", accepted.Value.RunId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("verified", reader.GetString(0));
        Assert.Equal((1L, 1L), (reader.GetInt64(1), reader.GetInt64(2)));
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
