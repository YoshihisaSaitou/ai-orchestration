using System.Runtime.CompilerServices;
using AiOrchestration.Application.Ports;
using AiOrchestration.Application.Runs;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Contracts.Models;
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
    [Fact]
    public async Task AdviserHistoryOverlapsWriterButReportsStayOrderedAndWriterWaits()
    {
        var adviser = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<string>();
        var usage = new LeaseModelUsage((activity, model, _) =>
        {
            sent.Add(model.FileName);
            if (activity.AgentName != null) return adviser.Task;
            writerSent.SetResult();
            return writer.Task;
        });
        bool generating = false;
        var operation = usage.RunAsync(async token =>
        {
            await usage.ReportAsync(new("run", "agent_a", "generating", "校正"), new("a", "a.gguf"), token);
            generating = true;
            await usage.ReportAsync(new("run", "worker", "generating"), new("b", "b.gguf"), token);
            return 42;
        }, default);

        Assert.True(generating);
        Assert.Equal("a.gguf", Assert.Single(sent));
        adviser.SetResult();
        await writerSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "a.gguf", "b.gguf" }, sent);
        Assert.False(operation.IsCompleted);
        writer.SetResult();
        Assert.Equal(42, await operation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LeaseWaitsForLastAdviserReportEvenWithoutWriter(bool fail)
    {
        var report = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var usage = new LeaseModelUsage((_, _, _) => report.Task);
        var operation = usage.RunAsync(async token =>
        {
            await usage.ReportAsync(new("run", "agent_a", "generating", "校正"), new("a", "a.gguf"), token);
            if (fail) throw new InvalidOperationException();
            return 42;
        }, default);
        Assert.False(operation.IsCompleted);
        report.SetResult();
        if (fail) await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
        else Assert.Equal(42, await operation);
    }

    [Fact]
    public async Task LeaseCancellationStopsPendingAdviserReportAndPreventsNextSend()
    {
        using var cancellation = new CancellationTokenSource();
        var reports = 0;
        var usage = new LeaseModelUsage((_, _, token) =>
        {
            reports++;
            return Task.Delay(Timeout.Infinite, token);
        });
        var operation = usage.RunAsync(async token =>
        {
            await usage.ReportAsync(new("run", "agent_a", "generating", "校正"), new("a", "a.gguf"), token);
            await usage.ReportAsync(new("run", "worker", "generating"), new("b", "b.gguf"), token);
            return 42;
        }, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(1, reports);
    }

    [Theory]
    [InlineData(true, true, 1000, 250)]
    [InlineData(true, false, 1000, 1000)]
    [InlineData(false, true, 1000, 1000)]
    [InlineData(null, true, 1000, 1000)]
    [InlineData(true, true, 50, 50)]
    public void OnlyHealthyGenerationPollsUseShorterDelay(bool? generate, bool fast, int interval, int expected)
    {
        var options = new OrchestrationWorkerOptions(null, 30, TimeSpan.FromMilliseconds(interval),
            generate is bool enabled ? new WorkerGenerationOptions(enabled, "model") : null)
        {
            FastQueuePolling = fast
        };
        Assert.Equal(TimeSpan.FromMilliseconds(expected), options.EmptyQueueDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(interval), options.IdlePollInterval);
    }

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
        var usage = new ModelUsageReportV1("verifier_setup", executeWork.RunId, "planner",
            new("alias", "planned.gguf", "org/planner", new('a', 40), new('b', 64)));
        Task Record(ModelUsageReportV1 body) => client.RecordModelUsageAsync(executeWork.WorkItemId, body, default);
        var otherChat = await client.CreateChatAsync(project.Value.Id, new("Other"), "history-other-chat");
        Assert.Empty(await client.ReadModelHistoryAsync(otherChat.Value.Id, default));
        Assert.Empty(Assert.Single(await client.ReadModelHistoryAsync(chat.Value.Id, default)).Models);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await Assert.ThrowsAsync<LocalApiException>(
            () => client.ReadModelHistoryAsync("cht_absent", default))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await Assert.ThrowsAsync<LocalApiException>(
            () => Record(usage with { Model = new("alias", "../file.gguf") }))).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Assert.ThrowsAsync<LocalApiException>(
            () => Record(usage with { WorkerId = "other" }))).StatusCode);
        await Assert.ThrowsAsync<LocalApiException>(() => Record(usage with { Role = "judge" }));
        await Task.WhenAll(Record(usage), Record(usage));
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
        await Assert.ThrowsAsync<LocalApiException>(() => Record(usage));
        await Record(usage with { Role = "worker", Model = new("alias", "writer.gguf") });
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
        await client.RecordModelUsageAsync(reviewWork.WorkItemId,
            new("verifier_review", reviewWork.RunId, "critic", new("alias", "review.gguf")), default);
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
        var judgeUse = new ModelUsageReportV1("judge", judge.RunId, "judge", new("alias", "judge.gguf"));
        await client.RecordModelUsageAsync(judge.WorkItemId, judgeUse, default);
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
        var result = new JudgeResultV1("judge", judge.RunId, judge.RunVersion, scores, null, new("final-judge.gguf"));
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
            var snapshot = (await client.GetRunAsync(judge.RunId)).Value;
            if (judgeDecision == "accepted") Assert.Null(snapshot.Failure);
            else Assert.Equal("final-judge.gguf", snapshot.Failure?.ModelName);
            Assert.Equal(committed.Value, (await client.CommitJudgeAsync(judge.WorkItemId, result, default)).Value);
            await Assert.ThrowsAsync<LocalApiException>(() => client.CommitJudgeAsync(judge.WorkItemId,
                result with { Scores = result.Scores! with { Coverage = 0.5m } }, default));
        }
        await Assert.ThrowsAsync<LocalApiException>(() => client.RecordModelUsageAsync(judge.WorkItemId, judgeUse, default));
        var run = Assert.Single(await client.ReadModelHistoryAsync(chat.Value.Id, default));
        Assert.Equal(judge.RunId, run.RunId);
        Assert.True(run.Verified);
        Assert.Equal(judgeDecision switch { "accepted" => "completed", "cancelled" => "cancelled", _ => "failed" }, run.State);
        Assert.Equal(["planner", "worker", "critic", "judge"], run.Models.Select(m => m.Role));
        Assert.Equal(["planned.gguf", "writer.gguf", "review.gguf", "judge.gguf"], run.Models.Select(m => m.FileName));
        Assert.Equal("org/planner", run.Models[0].Repository);
        Assert.Equal(new string('a', 40), run.Models[0].Revision);
        Assert.Empty(await client.ReadModelHistoryAsync(otherChat.Value.Id, default));
        using var reopened = new SqliteConversationRepository(files.ConnectionString);
        Assert.Equal(run.Models.ToArray(), Assert.Single((await reopened.ReadModelHistoryAsync(chat.Value.Id, default))!).Models.ToArray());
        var history = (await client.GetChatAsync(chat.Value.Id)).Value;
        var replies = history.ActiveConversation.Where(m => m.Role == "assistant").ToArray();
        if (judgeDecision == "accepted")
        {
            Assert.Equal("9 / 3 = 3", Assert.Single(replies).Content);
            Assert.True(replies[0].Generation is { OutputTokens: 3, ElapsedMs: >= 0, FinishReason: "stop" });
        }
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

    [Theory]
    [InlineData(false, false, false, "9 / 3 = 3", "completed")]
    [InlineData(true, false, false, "9 / 3 = 3", "completed")]
    [InlineData(false, true, false, "9 / 3 = 3", "completed")]
    [InlineData(true, true, false, "9 / 3 = 3", "completed")]
    [InlineData(false, false, true, "9 / 3 = 3", "completed")]
    [InlineData(true, false, true, "9 / 3 = 3", "completed")]
    [InlineData(false, true, true, "9 / 3 = 3", "completed")]
    [InlineData(true, true, true, "9 / 3 = 3", "completed")]
    [InlineData(false, false, false, "9 / 3 = 4", "failed")]
    [InlineData(false, true, false, "9 / 0 = 4", "failed")]
    [InlineData(false, false, false, "ordinary answer", "completed")]
    [InlineData(true, false, false, "ordinary answer", "cancelled")]
    public Task OptionalAgentsFollowTheFrozenRunChoices(bool planner, bool critic, bool judge, string answer, string expected) =>
        CheckRunAsync(planner, critic, judge, answer, expected);

    [RagLocalFact]
    public async Task RagRealRetrievalAndBothPublicationPaths()
    {
        await CheckRunAsync(false, false, false, "日次保存は7世代です。 [1]", "completed", true);
        await CheckRunAsync(true, true, true, "日次保存は7世代です。 [1]", "completed", true);
        await CheckRunAsync(false, false, false, "日次保存は7世代です。 [1]", "completed", true, remove: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task RetainedRepliesKeepGenerationAfterForkRemovalAndUpgrade(bool judge) =>
        CheckRunAsync(false, false, judge, "9 / 3 = 3", "completed", checkCopies: true);

    [Theory]
    [InlineData(false, "web.duckduckgo.v1", "DuckDuckGo")]
    [InlineData(true, "web.firecrawl.fallback.v1", "Firecrawl")]
    [InlineData(false, "web.exa.fallback.v1", "Exa")]
    [InlineData(true, "web.firecrawl.v1", "Firecrawl")]
    [InlineData(false, "web.tavily.v1", "Tavily")]
    [InlineData(false, "unknown", null)]
    public Task WebSearchFreezesEvidenceAndPublishesSourcesWithOrWithoutJudge(bool judge, string provider, string? engine) =>
        CheckRunAsync(false, judge, judge, "発表済みです [W1]", "completed",
            checkCopies: engine == "DuckDuckGo", provider: provider, engine: engine);

    private sealed class Search(string? provider) : Application.Rag.IWebSearch
    {
        public int Calls;
        public Task<WebEvidenceV1> SearchAsync(string query, CancellationToken token)
        {
            Assert.Equal("最新の発表は？", query);
            Calls++;
            return Task.FromResult(new WebEvidenceV1(provider!, "hash", DateTimeOffset.UnixEpoch, 1,
                [new("発表", "https://example.org/news", "発表済みです", "hash", null)]));
        }
    }

    private static async Task CheckRunAsync(bool planner, bool critic, bool judge, string answer, string expected,
        bool rag = false, bool remove = false, bool checkCopies = false, string? provider = null, string? engine = null)
    {
        var web = provider != null;
        var search = new Search(provider);
        using var files = new TemporaryHostFiles();
        var options = new LocalHostOptions(files.ConnectionString, Token, endpointFilePath: files.EndpointPath);
        await using var host = await LocalHostApplication.BuildAsync(options, rag ?
            ["--Rag:ExecutablePath", Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!] : null, webSearch: search);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient();
        var api = await LocalHostDiscovery.ConnectAsync(http, files.EndpointPath);
        var roles = RoleModelsV1.Defaults with { Enabled = false, UsePlanner = planner, UseCritic = critic, UseJudge = judge };
        Assert.True((await api.SaveRoleModelsAsync(0, roles, default)).SupportsAgentSelection);
        var project = (await api.CreateProjectAsync(new("Roles"), "roles-project")).Value;
        var chat = (await api.CreateChatAsync(project.Id, new("Roles"), "roles-chat")).Value;
        var prompt = web ? "最新の発表は？" : "Original request " + new string('x', 4040);
        RagSelectionV1? selection = null;
        RagSourceV1? selected = null;
        if (rag)
        {
            prompt = "日次保存は何世代ですか？";
            var model = (await api.LibraryAsync(project.Id, chat.Id, default)).Models.Single(x => x.Name.Contains("接続試験"));
            var upload = new RagImportV1(chat.Id, "backup.md", "日次保存は7世代です。", model.Id, Guid.NewGuid().ToString("N"));
            var source = await api.ImportAsync(project.Id, upload, null, default);
            Assert.Equal(source, await api.ImportAsync(project.Id, upload, null, default));
            Assert.Equal("completed", (await api.ProgressAsync(upload.JobId, default)).State);
            var result = await api.SearchAsync(project.Id, new(chat.Id, prompt, [source.Id], model.Id), default);
            Assert.Equal("backup.md", Assert.Single(result).Name);
            selected = source;
            selection = new("STRICT", [source.Id], model.Id);
        }
        var message = new AppendMessageRequestV1("user", prompt, "internal", []) { Rag = selection, WebSearch = web };
        var id = (await api.AppendMessageAsync(chat.Id, 0, message, "roles-request")).Value.RunId;
        if (web) Assert.Equal(id, (await api.AppendMessageAsync(chat.Id, 0, message, "roles-request")).Value.RunId);
        Assert.Equal(web ? 1 : 0, search.Calls);
        await api.SaveRoleModelsAsync(1, RoleModelsV1.Defaults, default);
        if (!planner || !critic || !judge)
            Assert.Null((await api.AcquireWorkerWorkAsync(new("legacy", 30, SupportsRoleModels: true))).Value.WorkItem);

        const string owner = "roles_worker";
        async Task<WorkerWorkItemV1> Acquire(string type) =>
            (await api.AcquireWorkerWorkAsync(new(owner, 30, [type], SupportsAgentSelection: true))).Value.WorkItem!;
        var work = await Acquire("run.execute.v1");
        if (!planner || !critic || !judge) Assert.Equal(roles, work.RoleModels);
        var route = await api.StartWorkerRoutingAsync(work.WorkItemId, new(owner, id, work.RunVersion));
        var decision = await api.DecideWorkerRoutingAsync(work.WorkItemId, new(owner, id, route.Value.Version));
        var plan = (await api.CommitWorkerPlanAsync(work.WorkItemId, new(owner, id, decision.Value.RunVersion,
            "task-plan-v1", [new("answer", "general", "Answer", "Planned task", [], [], ["Return text"], "low", 1)]))).Value;
        var task = (await api.AcquireWorkerTaskAsync(work.WorkItemId, new(owner, id, plan.RunVersion))).Value.TaskAttempt!;
        Assert.Equal(planner ? "Planned task" : prompt, task.Objective);
        if (rag) Assert.Equal("backup.md", Assert.Single(task.Rag!.Hits).Name);
        else if (web) Assert.Equal("発表済みです", Assert.Single(task.Rag!.Web!.Sources).Excerpt);
        else Assert.Null(task.Rag);
        await api.CompleteWorkerTaskAsync(work.WorkItemId, task.AttemptId, new(owner, id, task.TaskId, plan.RunVersion,
            task.TaskVersion, "task-generation-result-v1", "succeeded", "MODEL_GENERATION_COMPLETED", null,
            "local-model", "worker-task-text-v1", answer, "stop", new(3, 3, 6)));
        var outcome = (await api.CommitWorkerRunOutcomeAsync(work.WorkItemId, new(owner, id, plan.RunVersion, "run-task-outcome-v1"))).Value;
        Assert.Equal(critic ? "criticizing" : "verifying", outcome.RunState);
        if (critic)
        {
            var review = await Acquire("run.review.v1");
            if (rag || web)
            {
                var data = (await api.GetWorkerCriticContextAsync(review.WorkItemId,
                    new(owner, id, review.RunVersion, "critic-context-v1"))).Value;
                if (web) Assert.Equal(task.Rag!.Web!.Sources, data.Rag!.Web!.Sources);
                else Assert.Equal(task.Rag!.Hits.Single().ChunkId, Assert.Single(data.Rag!.Hits).ChunkId);
            }
            await api.CommitWorkerCriticResultAsync(review.WorkItemId, new(owner, id, review.RunVersion,
                outcome.AnswerCandidateId!, outcome.AnswerCandidateOutputHash!, "critic-result-v1", "accepted",
                [new("verify", "factual", "warning", "VERIFY", true)]));
        }
        if (remove) await api.RemoveAsync(chat.Id, selected!, default);
        var verify = await Acquire("run.verify.v1");
        var context = (await api.GetWorkerVerifierContextAsync(verify.WorkItemId,
            new(owner, id, verify.RunVersion, "verification-context-v1"), default)).Value;
        Assert.Equal(critic, context.SourceReviewId != null);
        var request = new DeterministicVerifierExecutor().Execute(owner, context);
        if (expected == "cancelled")
        {
            await api.CancelRunAsync(id, "cancel-before-verification");
            await Assert.ThrowsAsync<LocalApiException>(() => api.CommitWorkerVerifierResultAsync(verify.WorkItemId, request, default));
        }
        else
        {
            if (expected == "failed")
            {
                var forged = request with { Claims = [request.Claims[0] with { Status = "verified" }] };
                await Assert.ThrowsAsync<LocalApiException>(() => api.CommitWorkerVerifierResultAsync(verify.WorkItemId, forged, default));
            }
            var result = (await api.CommitWorkerVerifierResultAsync(verify.WorkItemId, request, default)).Value;
            var replay = (await api.CommitWorkerVerifierResultAsync(verify.WorkItemId, request, default)).Value;
            Assert.Equal(result.VerificationBatchId, replay.VerificationBatchId);
            Assert.Equal(judge ? "run.judge.v1" : null, result.NextWorkType);
            if (judge)
            {
                var final = await Acquire("run.judge.v1");
                var input = (await api.ReadJudgeContextAsync(final.WorkItemId, new(owner, id, final.RunVersion), default)).Value;
                Assert.Equal(!critic, input.Findings.Contains("skipped", StringComparison.Ordinal));
                if (web) Assert.Equal(task.Rag!.Web!.Sources, input.Rag!.Web!.Sources);
                if (rag) Assert.Equal(task.Rag!.Hits.Single().ChunkId, Assert.Single(input.Rag!.Hits).ChunkId);
                await api.CommitJudgeAsync(final.WorkItemId, new(owner, id, final.RunVersion, new(1, 1, 1, true, true), null), default);
            }
        }
        if (planner && critic && judge && !rag)
        {
            // Reapply the upgrade to a populated batch with both links and a dependent claim.
            await using var connection = new SqliteConnection(files.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = SqliteConversationRepositoryTests.RemoveRagMigration + """
                drop index ix_role_settings_scope_version;
                alter table app_role_model_settings drop column inherit_global;
                alter table app_role_model_settings drop column chat_id;
                delete from app_schema_migrations where migration_id in ('018_optional_agents', '019_chat_role_settings', '020_user_agents');
                pragma user_version = 17;
                """;
            await command.ExecuteNonQueryAsync();
            Assert.Equal(24, (await SqliteSchema.InitializeAsync(files.ConnectionString)).UserVersion);
            command.CommandText = """
                select count(*) from app_verification_batches b
                join app_critic_reviews cr on cr.id = b.source_critic_review_id
                join ops_work_items w on w.id = b.next_work_item_id and w.work_type = 'run.judge.v1'
                join app_claims c on c.verification_batch_id = b.id
                """;
            Assert.Equal(1L, await command.ExecuteScalarAsync());
            command.CommandText = "pragma foreign_key_check";
            Assert.Null(await command.ExecuteScalarAsync());
        }
        var run = Assert.Single(await api.ReadModelHistoryAsync(chat.Id, default));
        Assert.Equal(expected, run.State);
        Assert.Equal(expected != "cancelled", run.Verified);
        Assert.Equal(!planner, run.SkippedRoles?.Contains("Planner") == true);
        Assert.Equal(!critic, run.SkippedRoles?.Contains("Critic") == true);
        Assert.Equal(!judge, run.SkippedRoles?.Contains("Judge") == true);
        var replies = (await api.GetChatAsync(chat.Id)).Value.ActiveConversation.Where(m => m.Role == "assistant");
        if (expected == "completed")
            Assert.True(Assert.Single(replies).Generation is { OutputTokens: 3, ElapsedMs: >= 0, FinishReason: "stop" });
        if (remove)
            Assert.Equal(Application.Rag.RagEvidence.Unknown, Assert.Single(replies).Content);
        else if (rag)
        {
            var body = Assert.Single(replies).Content;
            Assert.Contains("原文一致", body);
            Assert.Contains("backup.md", body);
            using var db = new SqliteConnection(files.ConnectionString);
            await db.OpenAsync();
            using var query = db.CreateCommand();
            query.CommandText = "select count(*) from rag_citations where verification='verified' and relation='supports'";
            Assert.Equal(1L, await query.ExecuteScalarAsync());
        }
        else if (web)
        {
            var body = Assert.Single(replies).Content;
            Assert.Contains(answer, body);
            Assert.Contains("https://example.org/news", body);
            Assert.Contains("未検証", body);
            Assert.Equal(1, search.Calls);
        }
        else if (expected == "completed") Assert.Equal(answer, Assert.Single(replies).Content);
        else Assert.Empty(replies);
        if (expected == "completed") Assert.Equal(engine, Assert.Single(replies).Generation?.WebSearchEngine);
        if (checkCopies) await CheckRetainedRepliesAsync(api, chat.Id, files.ConnectionString);
        await host.StopAsync();
    }

    private static async Task CheckRetainedRepliesAsync(LocalApiClient api, string chatId, string connectionString)
    {
        var source = (await api.GetChatAsync(chatId)).Value;
        var answer = source.ActiveConversation.Last();
        Assert.NotNull(answer.Generation);
        Assert.Null(source.ActiveConversation.First().Generation);

        async Task<ChatResponseV1> Change(ChatResponseV1 chat, bool fork, string key)
        {
            var target = fork ? chat.ActiveConversation.Last() : chat.ActiveConversation.First();
            var result = (await api.ChangeMessagesAsync(chat.Id, chat.Version, target.Id, fork, key, default)).Value;
            var changed = (await api.GetChatAsync(result.ChatId)).Value;
            var copy = changed.ActiveConversation.Last();
            Assert.NotEqual(chat.ActiveConversation.Last().Id, copy.Id);
            Assert.Equal(answer.Content, copy.Content);
            Assert.Equal(answer.Generation, copy.Generation);
            return changed;
        }

        var fork = await Change(source, true, "copy");
        Assert.Empty(await api.ReadModelHistoryAsync(fork.Id, default));
        var removed = await Change(fork, false, "remove-in-copy");
        Assert.Single(removed.ActiveConversation);
        var orphan = await Assert.ThrowsAsync<LocalApiException>(() => api.RegenerateMessageAsync(
            removed.ActiveConversation.Single().Id, removed.Version, "no-question"));
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, orphan.StatusCode);
        Assert.Equal("REGENERATION_QUESTION_MISSING", orphan.Error.Code);
        Assert.Equal(removed.Version, (await api.GetChatAsync(removed.Id)).Version);
        Assert.Empty(await api.ReadModelHistoryAsync(removed.Id, default));
        var nested = await Change(removed, true, "copy-again");
        var direct = await Change(source, false, "remove-in-original");
        var missing = await Change(direct, true, "expired-fork");
        using (var repository = new SqliteConversationRepository(connectionString))
        {
            var editable = (await repository.GetChatAsync(source.ProjectId, nested.Id, default))!;
            editable.EditMessage(nested.ActiveConversation.Single().Id, "cbr_test", "msg_edited", "edited", [], DateTimeOffset.UtcNow);
            Assert.Null(Assert.Single(editable.GetConversation(editable.ActiveBranchId)).Generation);
        }

        // Simulate an old database with no source table and one expired fork record.
        await using var db = new SqliteConnection(connectionString);
        await db.OpenAsync();
        await using var sql = db.CreateCommand();
        sql.CommandText = "select count(*) from app_message_generation_sources where source_message_id = @original";
        sql.Parameters.AddWithValue("@original", answer.Id);
        Assert.Equal(5L, await sql.ExecuteScalarAsync());
        sql.CommandText = SqliteConversationRepositoryTests.RemoveGenerationSourcesMigration + """
            delete from ops_idempotency_records where idempotency_key = 'expired-fork';
            """;
        await sql.ExecuteNonQueryAsync();
        Assert.Equal(24, (await SqliteSchema.InitializeAsync(connectionString)).UserVersion);
        Assert.Equal("ok", (await SqliteSchema.InitializeAsync(connectionString)).IntegrityResult);
        sql.CommandText = "pragma foreign_key_check";
        Assert.Null(await sql.ExecuteScalarAsync());
        using var reopened = new SqliteConversationRepository(connectionString);
        foreach (var item in new[] { removed, nested, direct, missing })
        {
            var saved = (await reopened.GetChatAsync(source.ProjectId, item.Id, default))!;
            var reply = Assert.Single(saved.GetConversation(saved.ActiveBranchId));
            if (item.Id == missing.Id) Assert.Null(reply.Generation);
            else
            {
                Assert.Equal(answer.Id, reply.Generation?.SourceMessageId);
                Assert.Equal(answer.Generation, (await api.GetChatAsync(item.Id)).Value.ActiveConversation.Single().Generation);
            }
        }

        // A second candidate at the exact same instant must not be chosen by row order.
        sql.CommandText = SqliteConversationRepositoryTests.RemoveGenerationSourcesMigration + """
            insert into app_messages(id, chat_id, branch_id, parent_message_id, role, public_content, classification, created_at)
            select 'msg_ambiguous', chat_id, branch_id, parent_message_id, role, public_content, classification, created_at
            from app_messages where id = @original;
            """;
        await sql.ExecuteNonQueryAsync();
        await SqliteSchema.InitializeAsync(connectionString);
        Assert.Null((await api.GetChatAsync(nested.Id)).Value.ActiveConversation.Single().Generation);
    }

    [Fact]
    public async Task UserAgentSettingsAreFrozenLeasedAndReportedByStableIdentity()
    {
        using var files = new TemporaryHostFiles();
        var options = new LocalHostOptions(files.ConnectionString, Token, endpointFilePath: files.EndpointPath);
        await using var host = await LocalHostApplication.BuildAsync(options);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient();
        var api = await LocalHostDiscovery.ConnectAsync(http, files.EndpointPath);
        var project = (await api.CreateProjectAsync(new("Agents"), "agents-project")).Value;
        var chat = (await api.CreateChatAsync(project.Id, new("Agents"), "agents-chat")).Value;
        var a = new UserAgentV1($"agent_{Guid.CreateVersion7():N}", "校正", "private-A", "default", true);
        var b = a with { Id = $"agent_{Guid.CreateVersion7():N}", Name = "読者", Instructions = "private-B" };
        var off = b with { Id = $"agent_{Guid.CreateVersion7():N}", Name = "停止", Enabled = false };
        foreach (var invalid in new UserAgentV1[][] {
            [a, b with { Name = a.Name }], [a with { Id = "worker" }], [a, b with { Id = a.Id }],
            [a with { Instructions = " " }], [a with { Instructions = new string('a', 1001) }],
            [a with { Name = "bad/path" }], [a with { Model = "bad" }], [a, b, off, b, a] })
        {
            var error = await Assert.ThrowsAsync<LocalApiException>(() =>
                api.SaveRoleModelsAsync(0, RoleModelsV1.Defaults with { UserAgents = invalid }, default));
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, error.StatusCode);
        }
        var settings = RoleModelsV1.Defaults with { UserAgents = [a, b, off] };
        Assert.True((await api.SaveRoleModelsAsync(0, settings, default)).SupportsUserAgents);
        var inherited = await api.ReadChatRoleModelsAsync(chat.Id, default);
        Assert.True(inherited.InheritsGlobal);
        Assert.Equal(settings.UserAgents, inherited.Models.UserAgents);
        var preserved = await api.SaveChatRoleModelsAsync(chat.Id, inherited.Version, new(false, RoleModelsV1.Defaults), default);
        Assert.Equal(settings.UserAgents, preserved.Models.UserAgents);
        var id = (await api.AppendMessageAsync(chat.Id, 0,
            new("user", new string('x', 4040), "internal", []), "agents-request")).Value.RunId;
        await api.SaveChatRoleModelsAsync(chat.Id, preserved.Version, new(false, settings with { UserAgents = [] }), default);
        Assert.Empty((await api.ReadChatRoleModelsAsync(chat.Id, default)).Models.UserAgents!);
        Assert.Null((await api.AcquireWorkerWorkAsync(new("old", 30, SupportsRoleModels: true, SupportsAgentSelection: true))).Value.WorkItem);
        const string owner = "agents_worker";
        var work = (await api.AcquireWorkerWorkAsync(new(owner, 30, SupportsAgentSelection: true, SupportsUserAgents: true))).Value.WorkItem!;
        Assert.Equal([a, b], work.RoleModels!.UserAgents!);
        var route = await api.StartWorkerRoutingAsync(work.WorkItemId, new(owner, id, work.RunVersion));
        var decision = await api.DecideWorkerRoutingAsync(work.WorkItemId, new(owner, id, route.Value.Version));
        var plan = (await api.CommitWorkerPlanAsync(work.WorkItemId, new(owner, id, decision.Value.RunVersion,
            "task-plan-v1", [new("answer", "general", "Answer", "Planned task", [], [], ["Return text"], "low", 1)]))).Value;
        await api.AcquireWorkerTaskAsync(work.WorkItemId, new(owner, id, plan.RunVersion));
        Task Record(string role) => api.RecordModelUsageAsync(work.WorkItemId, new(owner, id, role, new("main", "test.gguf")), default);
        await Assert.ThrowsAsync<LocalApiException>(() => Record(off.Id));
        await Record(a.Id);
        await Record(a.Id);
        await Record(b.Id);
        await Record("worker");
        var history = Assert.Single(await api.ReadModelHistoryAsync(chat.Id, default));
        Assert.Equal(3, history.Models.Count);
        Assert.Contains(history.Models, m => m.AgentName == a.Name && m.Role == a.Id);
        Assert.Contains(history.Models, m => m.AgentName == b.Name && m.Role == b.Id);
        Assert.DoesNotContain("private-", System.Text.Json.JsonSerializer.Serialize(history));
        await using var connection = new SqliteConnection(files.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = SqliteConversationRepositoryTests.RemoveRagMigration + """
            delete from app_run_model_usage where role <> 'worker';
            delete from app_schema_migrations where migration_id = '020_user_agents';
            pragma user_version = 19;
            """;
        await command.ExecuteNonQueryAsync();
        Assert.Equal(24, (await SqliteSchema.InitializeAsync(files.ConnectionString)).UserVersion);
        Assert.Equal("worker", Assert.Single(Assert.Single(await api.ReadModelHistoryAsync(chat.Id, default)).Models).Role);
    }

    [Theory]
    [InlineData(true, "legacy", null)]
    [InlineData(false, "legacy", "prior.gguf")]
    [InlineData(false, "ambiguous", null)]
    [InlineData(false, "no-session", null)]
    [InlineData(false, "exact", "final.gguf")]
    public async Task FailureDetailsFollowLastAttemptAndFrozenSettingsAcrossReload(bool legacy, string source, string? expectedFile)
    {
        using var files = new TemporaryHostFiles();
        var options = new LocalHostOptions(files.ConnectionString, Token, endpointFilePath: files.EndpointPath);
        await using var host = await LocalHostApplication.BuildAsync(options);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient();
        var api = await LocalHostDiscovery.ConnectAsync(http, files.EndpointPath);
        var project = (await api.CreateProjectAsync(new("Agents"), "failure-project")).Value;
        var chat = (await api.CreateChatAsync(project.Id, new("Agents"), "failure-chat")).Value;
        var agent = new UserAgentV1($"agent_{Guid.CreateVersion7():N}", "校正", "private-A", "default", true);
        var off = agent with { Id = $"agent_{Guid.CreateVersion7():N}", Name = "停止", Enabled = false };
        var settings = RoleModelsV1.Defaults with { UserAgents = [agent, off] };
        var saved = await api.SaveRoleModelsAsync(0, settings, default);
        var id = (await api.AppendMessageAsync(chat.Id, 0,
            new("user", new string('x', 4040), "internal", []), "failure-request")).Value.RunId;
        await api.SaveRoleModelsAsync(saved.Version, RoleModelsV1.Defaults, default);
        const string owner = "failure_worker";
        var work = (await api.AcquireWorkerWorkAsync(new(owner, 30, SupportsAgentSelection: true, SupportsUserAgents: true))).Value.WorkItem!;
        var route = await api.StartWorkerRoutingAsync(work.WorkItemId, new(owner, id, work.RunVersion));
        var decision = await api.DecideWorkerRoutingAsync(work.WorkItemId, new(owner, id, route.Value.Version));
        var plan = (await api.CommitWorkerPlanAsync(work.WorkItemId, new(owner, id, decision.Value.RunVersion,
            "task-plan-v1", [new("answer", "general", "Answer", "Planned task", [], [], ["Return text"], "low", 2)]))).Value;
        Task Record(string role, string file) =>
            api.RecordModelUsageAsync(work.WorkItemId, new(owner, id, role, new("main", file)), default);
        await Record("worker", "writer.gguf");
        await Record(agent.Id, "prior.gguf");
        if (source == "ambiguous") await Record(agent.Id, "other.gguf");
        for (int i = 1; i <= 2; i++)
        {
            var attempt = (await api.AcquireWorkerTaskAsync(work.WorkItemId, new(owner, id, plan.RunVersion))).Value.TaskAttempt!;
            var request = new WorkerTaskCompleteRequestV1(owner, id, attempt.TaskId, plan.RunVersion, attempt.TaskVersion,
                "task-generation-result-v1", "failed", null, i == 1 ? "MODEL_INVALID_OUTPUT" : legacy ? "PRIVATE_ERROR" : "MODEL_TIMEOUT",
                "local-model", "worker-task-text-v1", FailedRole: i == 1 ? "worker" : legacy ? null : agent.Id,
                GenerationModel: i == 1 ? new("writer.gguf") : source switch
                {
                    "exact" => new("final.gguf"),
                    "no-session" => new GenerationModelV1(FileName: null),
                    _ => null
                });
            Task<LocalApiResponse<WorkerTaskCompleteResponseV1>> Complete(WorkerTaskCompleteRequestV1 result) =>
                api.CompleteWorkerTaskAsync(work.WorkItemId, attempt.AttemptId, result);
            foreach (var invalid in new[] { request with { FailedRole = agent.Id, GenerationModel = new("invalid/path") },
                request with { FailedRole = off.Id }, request with { FailedRole = "critic" },
                request with { FailedRole = agent.Id, Outcome = "succeeded", ErrorCode = null,
                    ResultCode = "MODEL_GENERATION_COMPLETED", PublicOutput = "test", FinishReason = "stop" } })
            {
                var rejected = await Assert.ThrowsAsync<LocalApiException>(() => Complete(invalid));
                Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
            }
            var result = (await Complete(request)).Value;
            Assert.Equal(request.FailedRole, result.FailedRole);
            Assert.Equal(request.GenerationModel, result.GenerationModel);
            if (request.FailedRole != null)
                Assert.Equal(System.Net.HttpStatusCode.Conflict, (await Assert.ThrowsAsync<LocalApiException>(() =>
                    Complete(request with { GenerationModel = new("changed.gguf") }))).StatusCode);
            Assert.Equal(result.CompletionHash, (await Complete(request)).Value.CompletionHash);
            var conflict = await Assert.ThrowsAsync<LocalApiException>(() =>
                Complete(request with { FailedRole = i == 1 ? agent.Id : "worker" }));
            Assert.Equal(System.Net.HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Null((await api.GetRunAsync(id)).Value.Failure);
        }
        await api.CommitWorkerRunOutcomeAsync(work.WorkItemId, new(owner, id, plan.RunVersion, "run-task-outcome-v1"));
        var expected = legacy ? new RunFailureV1("unknown", "TASK_ATTEMPTS_EXHAUSTED", AttemptNumber: 2)
            : new RunFailureV1("user_agent", "MODEL_TIMEOUT", agent.Name, 2, expectedFile);
        Assert.Equal(expected, (await api.GetRunAsync(id)).Value.Failure);
        Assert.Equal(expected, (await api.GetChatRunContextAsync(chat.Id)).Value.Failure);
        var history = Assert.Single(await api.ReadModelHistoryAsync(chat.Id, default));
        Assert.Equal(expected, history.Failure);
        Assert.DoesNotContain("private", System.Text.Json.JsonSerializer.Serialize(history), StringComparison.OrdinalIgnoreCase);
        using var reopened = new SqliteConversationRepository(files.ConnectionString);
        Assert.Equal(expected, await reopened.ReadRunFailureAsync(id, default));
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
