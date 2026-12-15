using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiOrchestration.Client;
using AiOrchestration.Application.Runs;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class WorkerQueueApiTests
{
    private const string Token = "worker-queue-session-token-that-is-at-least-32-bytes";

    [Fact]
    public async Task CompetingAuthenticatedWorkersAcquireOnceAndRoutingCommitsEventAndOutboxOnce()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "route this", "internal", []),
            "worker-route-start");

        var acquisitions = await Task.WhenAll(
            client.AcquireWorkerWorkAsync(new WorkerLeaseRequestV1("worker_a", 30)),
            client.AcquireWorkerWorkAsync(new WorkerLeaseRequestV1("worker_b", 30)));
        var winner = Assert.Single(acquisitions, item => item.Value.WorkItem is not null).Value.WorkItem!;
        _ = Assert.Single(acquisitions, item => item.Value.WorkItem is null);
        Assert.Equal(accepted.Value.RunId, winner.RunId);
        Assert.Equal(1, winner.AttemptCount);
        Assert.Equal("accepted", winner.RunState);

        var owner = acquisitions[0].Value.WorkItem is null ? "worker_b" : "worker_a";
        var routingRequest = new WorkerRoutingRequestV1(owner, winner.RunId, winner.RunVersion);
        var routing = await client.StartWorkerRoutingAsync(winner.WorkItemId, routingRequest);
        var replay = await client.StartWorkerRoutingAsync(winner.WorkItemId, routingRequest);
        Assert.Equal("routing", routing.Value.State);
        Assert.Equal(1, routing.Value.Version);
        Assert.Equal(routing.Value, replay.Value);
        Assert.Equal((2L, 2L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, winner.RunId));
        var staleReplay = await Assert.ThrowsAsync<LocalApiException>(() => client.StartWorkerRoutingAsync(
            winner.WorkItemId,
            routingRequest with { ExpectedRunVersion = 99 }));
        Assert.Equal("RUN_TRANSITION_CONFLICT", staleReplay.Error.Code);

        var renewed = await client.RenewWorkerLeaseAsync(
            winner.WorkItemId,
            new WorkerLeaseRequestV1(owner, 30));
        Assert.True(renewed.Value.LeaseExpiresAt >= winner.LeaseExpiresAt);
        var wrongOwner = await Assert.ThrowsAsync<LocalApiException>(() => client.RenewWorkerLeaseAsync(
            winner.WorkItemId,
            new WorkerLeaseRequestV1("worker_intruder", 30)));
        Assert.Equal(HttpStatusCode.Conflict, wrongOwner.StatusCode);
        Assert.Equal("WORK_LEASE_LOST", wrongOwner.Error.Code);
    }

    [Fact]
    public async Task ExpiredLeaseIsReacquiredAfterHostRestartWithoutLosingAcceptedRun()
    {
        using var database = new TemporaryDatabase();
        string runId;
        string workItemId;
        await using (var host = await StartHostAsync(database.ConnectionString))
        {
            using var httpClient = new HttpClient();
            var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
            var (_, chatId) = await CreateChatAsync(client);
            var accepted = await client.AppendMessageAsync(
                chatId,
                0,
                new AppendMessageRequestV1("user", "recover this", "internal", []),
                "worker-recovery-start");
            var first = (await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1("worker_before_restart", 30))).Value.WorkItem!;
            runId = accepted.Value.RunId;
            workItemId = first.WorkItemId;
            Assert.Equal(1, first.AttemptCount);
        }

        await ExpireLeaseAsync(database.ConnectionString, workItemId);
        await using var restartedHost = await StartHostAsync(database.ConnectionString);
        using var restartedHttpClient = new HttpClient();
        var restartedClient = new LocalApiClient(restartedHttpClient, GetApiAddress(restartedHost), Token);
        var recovered = (await restartedClient.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_after_restart", 30))).Value.WorkItem!;
        Assert.Equal(workItemId, recovered.WorkItemId);
        Assert.Equal(runId, recovered.RunId);
        Assert.Equal(2, recovered.AttemptCount);
        Assert.Equal("accepted", recovered.RunState);

        var routing = await restartedClient.StartWorkerRoutingAsync(
            recovered.WorkItemId,
            new WorkerRoutingRequestV1("worker_after_restart", recovered.RunId, recovered.RunVersion));
        Assert.Equal("routing", routing.Value.State);
        Assert.Equal((2L, 2L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, runId));
    }

    [Fact]
    public async Task ReacquiredRoutingWorkReplaysWithoutDuplicateTransitionAndStopsAtAttemptLimit()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "retry routing", "internal", []),
            "worker-routing-retry");
        var first = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_first", 30))).Value.WorkItem!;
        _ = await client.StartWorkerRoutingAsync(
            first.WorkItemId,
            new WorkerRoutingRequestV1("worker_first", first.RunId, first.RunVersion));

        await ExpireLeaseAsync(database.ConnectionString, first.WorkItemId);
        var second = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_second", 30))).Value.WorkItem!;
        Assert.Equal(2, second.AttemptCount);
        Assert.Equal("routing", second.RunState);
        var replay = await client.StartWorkerRoutingAsync(
            second.WorkItemId,
            new WorkerRoutingRequestV1("worker_second", second.RunId, second.RunVersion));
        Assert.Equal("routing", replay.Value.State);
        Assert.Equal((2L, 2L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, accepted.Value.RunId));

        await ExpireLeaseAsync(database.ConnectionString, second.WorkItemId);
        var third = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_third", 30))).Value.WorkItem!;
        Assert.Equal(3, third.AttemptCount);
        await ExpireLeaseAsync(database.ConnectionString, third.WorkItemId);
        var exhausted = await client.AcquireWorkerWorkAsync(new WorkerLeaseRequestV1("worker_fourth", 30));
        Assert.Null(exhausted.Value.WorkItem);
    }

    [Fact]
    public async Task RoutingDecisionPersistsConservativeComplexSelectionAndReplaysExactlyOnce()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "sensitive prompt must not enter routing features", "internal", []),
            "routing-decision-start");
        var work = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_decider", 30))).Value.WorkItem!;
        var routing = await client.StartWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingRequestV1("worker_decider", work.RunId, work.RunVersion));
        var request = new WorkerRoutingDecisionRequestV1(
            "worker_decider",
            work.RunId,
            routing.Value.Version);

        var decisions = await Task.WhenAll(
            client.DecideWorkerRoutingAsync(work.WorkItemId, request),
            client.DecideWorkerRoutingAsync(work.WorkItemId, request));
        var decision = decisions[0].Value;

        Assert.All(decisions, result => Assert.Equal(decision.DecisionId, result.Value.DecisionId));
        Assert.Equal("deterministic-routing-v1", decision.PolicyVersion);
        Assert.Equal("complexity-routing-v1", decision.FeatureSchemaVersion);
        Assert.Equal("route.complex.v1", decision.SelectedCandidateKey);
        Assert.Equal("complex", decision.Route);
        Assert.Equal("planning", decision.RunState);
        Assert.Equal(2, decision.RunVersion);
        Assert.Contains("missing_features_conservative_complex", decision.ReasonCodes);

        var currentVersionReplay = await client.DecideWorkerRoutingAsync(
            work.WorkItemId,
            request with { ExpectedRunVersion = decision.RunVersion });
        Assert.Equal(decision.DecisionId, currentVersionReplay.Value.DecisionId);
        Assert.Equal(decision.PolicyVersion, currentVersionReplay.Value.PolicyVersion);
        Assert.Equal(decision.FeatureSchemaVersion, currentVersionReplay.Value.FeatureSchemaVersion);
        Assert.Equal(decision.SelectedCandidateKey, currentVersionReplay.Value.SelectedCandidateKey);
        Assert.Equal(decision.Route, currentVersionReplay.Value.Route);
        Assert.Equal(decision.ReasonCodes, currentVersionReplay.Value.ReasonCodes);
        Assert.Equal(decision.RunState, currentVersionReplay.Value.RunState);
        Assert.Equal(decision.RunVersion, currentVersionReplay.Value.RunVersion);

        var persisted = await ReadRoutingDecisionAsync(database.ConnectionString, accepted.Value.RunId);
        Assert.Equal(("planning", "complex", decision.DecisionId, 2L), persisted.Run);
        Assert.Equal(1L, persisted.DecisionCount);
        Assert.Equal(3L, persisted.CandidateCount);
        Assert.Equal("route.complex.v1", persisted.SelectedCandidateKey);
        Assert.Equal("complex", persisted.SelectedRoute);
        Assert.Equal(
            ["routing.decision.recorded.v1", "run.route.selected.v1"],
            persisted.RoutingEvents.Select(item => item.EventType));
        Assert.All(
            persisted.RoutingEvents,
            item => Assert.Equal(item.Payload, persisted.RoutingOutbox.Single(outbox => outbox.EventType == item.EventType).Payload));
        Assert.DoesNotContain("sensitive prompt", persisted.FeatureSnapshot, StringComparison.OrdinalIgnoreCase);
        using var featureDocument = JsonDocument.Parse(persisted.FeatureSnapshot);
        var features = featureDocument.RootElement.GetProperty("features").EnumerateArray().ToArray();
        Assert.Equal(6, features.Length);
        Assert.All(features, feature =>
        {
            Assert.False(feature.GetProperty("observed").GetBoolean());
            Assert.Equal("extractor_unavailable", feature.GetProperty("missing_reason").GetString());
        });
        Assert.Equal((4L, 4L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, accepted.Value.RunId));
    }

    [Fact]
    public async Task PlanningRunReacquiresAfterHostRestartAndReplaysPersistedDecision()
    {
        using var database = new TemporaryDatabase();
        string runId;
        string workItemId;
        string decisionId;
        await using (var host = await StartHostAsync(database.ConnectionString))
        {
            using var httpClient = new HttpClient();
            var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
            var (_, chatId) = await CreateChatAsync(client);
            var accepted = await client.AppendMessageAsync(
                chatId,
                0,
                new AppendMessageRequestV1("user", "restart after decision", "internal", []),
                "routing-restart-start");
            var work = (await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1("worker_before_decision_restart", 30))).Value.WorkItem!;
            var routing = await client.StartWorkerRoutingAsync(
                work.WorkItemId,
                new WorkerRoutingRequestV1("worker_before_decision_restart", work.RunId, work.RunVersion));
            var decision = await client.DecideWorkerRoutingAsync(
                work.WorkItemId,
                new WorkerRoutingDecisionRequestV1(
                    "worker_before_decision_restart",
                    work.RunId,
                    routing.Value.Version));
            runId = accepted.Value.RunId;
            workItemId = work.WorkItemId;
            decisionId = decision.Value.DecisionId;
        }

        await ExpireLeaseAsync(database.ConnectionString, workItemId);
        await using var restartedHost = await StartHostAsync(database.ConnectionString);
        using var restartedHttpClient = new HttpClient();
        var restartedClient = new LocalApiClient(restartedHttpClient, GetApiAddress(restartedHost), Token);
        var recovered = (await restartedClient.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_after_decision_restart", 30))).Value.WorkItem!;

        Assert.Equal(workItemId, recovered.WorkItemId);
        Assert.Equal(runId, recovered.RunId);
        Assert.Equal(2, recovered.AttemptCount);
        Assert.Equal("planning", recovered.RunState);
        Assert.Equal(2, recovered.RunVersion);
        var replay = await restartedClient.DecideWorkerRoutingAsync(
            recovered.WorkItemId,
            new WorkerRoutingDecisionRequestV1(
                "worker_after_decision_restart",
                recovered.RunId,
                recovered.RunVersion));
        Assert.Equal(decisionId, replay.Value.DecisionId);
        Assert.Equal("planning", replay.Value.RunState);
        Assert.Equal((4L, 4L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, runId));
    }

    [Fact]
    public async Task UnavailableRoutingPolicyRejectsDecisionWithoutPartialWrites()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "policy unavailable", "internal", []),
            "routing-policy-unavailable");
        var work = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_no_policy", 30))).Value.WorkItem!;
        var routing = await client.StartWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingRequestV1("worker_no_policy", work.RunId, work.RunVersion));
        await DeactivateRoutingPolicyAsync(database.ConnectionString);

        var error = await Assert.ThrowsAsync<LocalApiException>(() => client.DecideWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingDecisionRequestV1("worker_no_policy", work.RunId, routing.Value.Version)));

        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Equal("ROUTING_POLICY_UNAVAILABLE", error.Error.Code);
        Assert.Equal((2L, 2L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, accepted.Value.RunId));
        var persisted = await ReadRoutingDecisionAsync(database.ConnectionString, accepted.Value.RunId);
        Assert.Equal(0L, persisted.DecisionCount);
        Assert.Equal(0L, persisted.CandidateCount);
        Assert.Equal(("routing", null, null, 1L), persisted.Run);
    }

    [Fact]
    public async Task PlanCommitCanonicalizesPersistsAndReplaysExactlyOnce()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "private plan source text", "internal", []),
            "plan-commit-start");
        var work = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_planner", 30))).Value.WorkItem!;
        var routing = await client.StartWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingRequestV1("worker_planner", work.RunId, work.RunVersion));
        var decision = await client.DecideWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingDecisionRequestV1("worker_planner", work.RunId, routing.Value.Version));
        var request = new WorkerPlanCommitRequestV1(
            "worker_planner",
            work.RunId,
            decision.Value.RunVersion,
            "task-plan-v1",
            [
                CreatePlanTask("verify", ["draft"], "Sensitive verification objective"),
                CreatePlanTask("draft", [], "Sensitive draft objective"),
            ]);

        var commits = await Task.WhenAll(
            client.CommitWorkerPlanAsync(work.WorkItemId, request),
            client.CommitWorkerPlanAsync(work.WorkItemId, request));
        var committed = commits[0].Value;

        Assert.All(commits, result => Assert.Equal(committed.PlanId, result.Value.PlanId));
        Assert.Equal("task-plan-v1", committed.PlanSchemaVersion);
        Assert.StartsWith("sha256:", committed.ContentHash, StringComparison.Ordinal);
        Assert.Equal("executing", committed.RunState);
        Assert.Equal(3, committed.RunVersion);
        Assert.Equal(["draft", "verify"], committed.Tasks.Select(task => task.TaskKey));
        Assert.Equal("ready", committed.Tasks[0].State);
        Assert.Equal("pending", committed.Tasks[1].State);
        Assert.Equal([committed.Tasks[0].TaskId], committed.Tasks[1].Dependencies);

        var reorderedReplay = request with
        {
            ExpectedRunVersion = committed.RunVersion,
            Tasks = [request.Tasks[1], request.Tasks[0]],
        };
        var replay = await client.CommitWorkerPlanAsync(work.WorkItemId, reorderedReplay);
        Assert.Equal(committed.PlanId, replay.Value.PlanId);
        Assert.Equal(committed.ContentHash, replay.Value.ContentHash);

        var persisted = await ReadPlanSnapshotAsync(database.ConnectionString, accepted.Value.RunId);
        Assert.Equal(("executing", 3L), persisted.Run);
        Assert.Equal(1L, persisted.PlanCount);
        Assert.Equal(2L, persisted.TaskCount);
        Assert.Equal(1L, persisted.DependencyCount);
        Assert.Equal(["draft", "verify"], persisted.TaskKeys);
        Assert.Equal(
            ["task.created.v1", "task.created.v1", "run.phase.changed.v1"],
            persisted.PlanEvents.Select(item => item.EventType));
        Assert.DoesNotContain("Sensitive", string.Join(string.Empty, persisted.PlanEvents.Select(item => item.Payload)), StringComparison.Ordinal);
        Assert.DoesNotContain("private plan source text", string.Join(string.Empty, persisted.PlanEvents.Select(item => item.Payload)), StringComparison.Ordinal);
        Assert.All(
            persisted.PlanEvents,
            item => Assert.Equal(item.Payload, persisted.PlanOutbox.Single(outbox =>
                outbox.EventType == item.EventType && outbox.Payload == item.Payload).Payload));
        Assert.Equal((7L, 7L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, accepted.Value.RunId));

        var changedPlan = request with
        {
            ExpectedRunVersion = committed.RunVersion,
            Tasks = [CreatePlanTask("other")],
        };
        var conflict = await Assert.ThrowsAsync<LocalApiException>(() =>
            client.CommitWorkerPlanAsync(work.WorkItemId, changedPlan));
        Assert.Equal("RUN_TRANSITION_CONFLICT", conflict.Error.Code);
        Assert.Equal((7L, 7L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, accepted.Value.RunId));
    }

    [Fact]
    public async Task InvalidCapabilitySafetyAndDagPlansFailWithoutPartialWrites()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "reject unsafe plan", "internal", []),
            "plan-reject-start");
        var work = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_plan_reject", 30))).Value.WorkItem!;
        var routing = await client.StartWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingRequestV1("worker_plan_reject", work.RunId, work.RunVersion));
        var decision = await client.DecideWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingDecisionRequestV1("worker_plan_reject", work.RunId, routing.Value.Version));
        var baseRequest = new WorkerPlanCommitRequestV1(
            "worker_plan_reject",
            work.RunId,
            decision.Value.RunVersion,
            "task-plan-v1",
            [CreatePlanTask("base")]);

        var capability = await Assert.ThrowsAsync<LocalApiException>(() => client.CommitWorkerPlanAsync(
            work.WorkItemId,
            baseRequest with
            {
                Tasks = [CreatePlanTask("tool") with { RequiredCapabilities = ["web_search"] }],
            }));
        Assert.Equal(HttpStatusCode.Conflict, capability.StatusCode);
        Assert.Equal("PLAN_CAPABILITY_UNAVAILABLE", capability.Error.Code);

        var safety = await Assert.ThrowsAsync<LocalApiException>(() => client.CommitWorkerPlanAsync(
            work.WorkItemId,
            baseRequest with { Tasks = [CreatePlanTask("danger") with { RiskLevel = "high" }] }));
        Assert.Equal(HttpStatusCode.Conflict, safety.StatusCode);
        Assert.Equal("PLAN_SAFETY_POLICY_UNAVAILABLE", safety.Error.Code);

        var cycle = await Assert.ThrowsAsync<LocalApiException>(() => client.CommitWorkerPlanAsync(
            work.WorkItemId,
            baseRequest with
            {
                Tasks = [CreatePlanTask("a", ["b"]), CreatePlanTask("b", ["a"])],
            }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, cycle.StatusCode);
        Assert.Equal("PLAN_SCHEMA_INVALID", cycle.Error.Code);
        var persisted = await ReadPlanSnapshotAsync(database.ConnectionString, accepted.Value.RunId);
        Assert.Equal(("planning", 2L), persisted.Run);
        Assert.Equal(0L, persisted.PlanCount);
        Assert.Equal(0L, persisted.TaskCount);
        Assert.Equal((4L, 4L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, accepted.Value.RunId));

        _ = await client.CancelRunAsync(accepted.Value.RunId, "cancel-before-plan");
        var cancelled = await Assert.ThrowsAsync<LocalApiException>(() => client.CommitWorkerPlanAsync(
            work.WorkItemId,
            baseRequest));
        Assert.Equal("RUN_TRANSITION_CONFLICT", cancelled.Error.Code);
        persisted = await ReadPlanSnapshotAsync(database.ConnectionString, accepted.Value.RunId);
        Assert.Equal(("cancelled", 3L), persisted.Run);
        Assert.Equal(0L, persisted.PlanCount);
        Assert.Equal((5L, 5L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, accepted.Value.RunId));
    }

    [Fact]
    public async Task ExecutingRunReacquiresAfterHostRestartAndReplaysPlan()
    {
        using var database = new TemporaryDatabase();
        string runId;
        string workItemId;
        WorkerPlanCommitRequestV1 request;
        string planId;
        await using (var host = await StartHostAsync(database.ConnectionString))
        {
            using var httpClient = new HttpClient();
            var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
            var (_, chatId) = await CreateChatAsync(client);
            var accepted = await client.AppendMessageAsync(
                chatId,
                0,
                new AppendMessageRequestV1("user", "restart plan", "internal", []),
                "plan-restart-start");
            var work = (await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1("worker_plan_before_restart", 30))).Value.WorkItem!;
            var routing = await client.StartWorkerRoutingAsync(
                work.WorkItemId,
                new WorkerRoutingRequestV1("worker_plan_before_restart", work.RunId, work.RunVersion));
            var decision = await client.DecideWorkerRoutingAsync(
                work.WorkItemId,
                new WorkerRoutingDecisionRequestV1("worker_plan_before_restart", work.RunId, routing.Value.Version));
            request = new WorkerPlanCommitRequestV1(
                "worker_plan_before_restart",
                work.RunId,
                decision.Value.RunVersion,
                "task-plan-v1",
                [CreatePlanTask("restart")]);
            var plan = await client.CommitWorkerPlanAsync(work.WorkItemId, request);
            runId = accepted.Value.RunId;
            workItemId = work.WorkItemId;
            planId = plan.Value.PlanId;
        }

        await ExpireLeaseAsync(database.ConnectionString, workItemId);
        await using var restartedHost = await StartHostAsync(database.ConnectionString);
        using var restartedHttpClient = new HttpClient();
        var restartedClient = new LocalApiClient(restartedHttpClient, GetApiAddress(restartedHost), Token);
        var recovered = (await restartedClient.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_plan_after_restart", 30))).Value.WorkItem!;
        Assert.Equal("executing", recovered.RunState);
        Assert.Equal(3, recovered.RunVersion);
        Assert.Equal(2, recovered.AttemptCount);
        var replay = await restartedClient.CommitWorkerPlanAsync(
            recovered.WorkItemId,
            request with
            {
                WorkerId = "worker_plan_after_restart",
                ExpectedRunVersion = recovered.RunVersion,
            });
        Assert.Equal(planId, replay.Value.PlanId);
        Assert.Equal((6L, 6L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, runId));
        var persisted = await ReadPlanSnapshotAsync(database.ConnectionString, runId);
        Assert.Equal(1L, persisted.PlanCount);
        Assert.Equal(1L, persisted.TaskCount);
    }

    [Fact]
    public async Task TaskAttemptsRunInCanonicalOrderReleaseDependenciesRetryAndReplayExactlyOnce()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var execution = await CreateExecutingPlanAsync(
            client,
            "worker_task_attempt",
            [CreatePlanTask("second", ["first"]), CreatePlanTask("first")]);
        var firstTaskId = execution.Tasks.Single(task => task.TaskKey == "first").TaskId;
        var secondTaskId = execution.Tasks.Single(task => task.TaskKey == "second").TaskId;
        var acquireRequest = new WorkerTaskAcquireRequestV1(
            "worker_task_attempt",
            execution.RunId,
            execution.RunVersion);

        var competing = await Task.WhenAll(
            client.AcquireWorkerTaskAsync(execution.WorkItemId, acquireRequest),
            client.AcquireWorkerTaskAsync(execution.WorkItemId, acquireRequest));
        var firstAttempt = competing[0].Value.TaskAttempt!;
        Assert.All(competing, item => Assert.Equal(firstAttempt.AttemptId, item.Value.TaskAttempt!.AttemptId));
        Assert.Equal(firstTaskId, firstAttempt.TaskId);
        Assert.Equal("first", firstAttempt.TaskKey);
        Assert.Equal(1, firstAttempt.AttemptNumber);
        Assert.Equal("running", firstAttempt.TaskState);

        var firstCompletionRequest = new WorkerTaskCompleteRequestV1(
            "worker_task_attempt",
            execution.RunId,
            firstAttempt.TaskId,
            execution.RunVersion,
            firstAttempt.TaskVersion,
            "task-result-v1",
            "succeeded",
            "completed",
            null);
        var firstCompletion = await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            firstAttempt.AttemptId,
            firstCompletionRequest);
        var firstReplay = await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            firstAttempt.AttemptId,
            firstCompletionRequest);
        Assert.Equal(firstCompletion.Value.AttemptId, firstReplay.Value.AttemptId);
        Assert.Equal(firstCompletion.Value.AttemptState, firstReplay.Value.AttemptState);
        Assert.Equal(firstCompletion.Value.TaskState, firstReplay.Value.TaskState);
        Assert.Equal(firstCompletion.Value.TaskVersion, firstReplay.Value.TaskVersion);
        Assert.Equal(firstCompletion.Value.CompletionHash, firstReplay.Value.CompletionHash);
        Assert.Equal(firstCompletion.Value.NewlyReadyTaskIds, firstReplay.Value.NewlyReadyTaskIds);
        var staleRunReplay = await Assert.ThrowsAsync<LocalApiException>(() => client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            firstAttempt.AttemptId,
            firstCompletionRequest with { ExpectedRunVersion = 99 }));
        Assert.Equal("RUN_TRANSITION_CONFLICT", staleRunReplay.Error.Code);
        Assert.Equal("succeeded", firstCompletion.Value.TaskState);
        Assert.Equal([secondTaskId], firstCompletion.Value.NewlyReadyTaskIds);
        var changedReplay = await Assert.ThrowsAsync<LocalApiException>(() => client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            firstAttempt.AttemptId,
            firstCompletionRequest with { ResultCode = "different" }));
        Assert.Equal("TASK_ATTEMPT_CONFLICT", changedReplay.Error.Code);

        var secondAttempt = (await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            acquireRequest)).Value.TaskAttempt!;
        Assert.Equal(secondTaskId, secondAttempt.TaskId);
        Assert.Equal(1, secondAttempt.AttemptNumber);
        var failed = await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            secondAttempt.AttemptId,
            new WorkerTaskCompleteRequestV1(
                "worker_task_attempt",
                execution.RunId,
                secondAttempt.TaskId,
                execution.RunVersion,
                secondAttempt.TaskVersion,
                "task-result-v1",
                "failed",
                null,
                "temporary_failure"));
        Assert.Equal("failed", failed.Value.AttemptState);
        Assert.Equal("ready", failed.Value.TaskState);

        var retryAttempt = (await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            acquireRequest)).Value.TaskAttempt!;
        Assert.NotEqual(secondAttempt.AttemptId, retryAttempt.AttemptId);
        Assert.Equal(2, retryAttempt.AttemptNumber);
        var retried = await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            retryAttempt.AttemptId,
            new WorkerTaskCompleteRequestV1(
                "worker_task_attempt",
                execution.RunId,
                retryAttempt.TaskId,
                execution.RunVersion,
                retryAttempt.TaskVersion,
                "task-result-v1",
                "succeeded",
                "completed",
                null));
        Assert.Equal("succeeded", retried.Value.TaskState);
        Assert.Null((await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            acquireRequest)).Value.TaskAttempt);

        var attempts = await ReadTaskAttemptSnapshotAsync(database.ConnectionString, execution.RunId);
        Assert.Equal(3L, attempts.Count);
        Assert.Equal(["succeeded", "failed", "succeeded"], attempts.States);
        Assert.Equal((14L, 14L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, execution.RunId));
    }

    [Fact]
    public async Task GenerationResultPersistsBoundedPublicOutputAndReplaysWithoutPublishingContent()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var execution = await CreateExecutingPlanAsync(
            client,
            "worker_generation_result",
            [CreatePlanTask("generate", objective: "Create a local public answer")]);
        var attempt = (await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            new WorkerTaskAcquireRequestV1(
                "worker_generation_result",
                execution.RunId,
                execution.RunVersion))).Value.TaskAttempt!;

        Assert.Equal("general", attempt.TaskType);
        Assert.Equal("Create a local public answer", attempt.Objective);
        Assert.Equal(["Produce a bounded result"], attempt.AcceptanceCriteria);
        Assert.Equal("model_default", attempt.ReasoningMode);

        const string publicOutput = "A bounded local answer.";
        var request = new WorkerTaskCompleteRequestV1(
            "worker_generation_result",
            execution.RunId,
            attempt.TaskId,
            execution.RunVersion,
            attempt.TaskVersion,
            "task-generation-result-v1",
            "succeeded",
            "MODEL_GENERATION_COMPLETED",
            null,
            "local-model",
            "worker-task-text-v1",
            publicOutput,
            "stop",
            new WorkerTaskUsageV1(10, 5, 15));
        var completed = await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            attempt.AttemptId,
            request);
        var replay = await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            attempt.AttemptId,
            request);

        Assert.Equal("succeeded", completed.Value.TaskState);
        Assert.NotNull(completed.Value.PublicOutputHash);
        Assert.Equal(completed.Value.CompletionHash, replay.Value.CompletionHash);
        Assert.Equal(completed.Value.PublicOutputHash, replay.Value.PublicOutputHash);
        var changed = await Assert.ThrowsAsync<LocalApiException>(() => client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            attempt.AttemptId,
            request with { PublicOutput = "A different answer." }));
        Assert.Equal("TASK_ATTEMPT_CONFLICT", changed.Error.Code);

        var persisted = await ReadGenerationResultAsync(database.ConnectionString, attempt.AttemptId);
        Assert.Equal("task-generation-result-v1", persisted.Schema);
        Assert.Equal("local-model", persisted.ModelId);
        Assert.Equal("worker-task-text-v1", persisted.Template);
        Assert.Equal(publicOutput, persisted.PublicOutput);
        Assert.Equal(completed.Value.PublicOutputHash, persisted.PublicOutputHash);
        Assert.Equal("stop", persisted.FinishReason);
        using var usage = JsonDocument.Parse(persisted.UsageJson!);
        Assert.Equal(15, usage.RootElement.GetProperty("total_tokens").GetInt32());
        Assert.DoesNotContain(publicOutput, persisted.EventPayloads, StringComparison.Ordinal);
        Assert.DoesNotContain("local-model", persisted.EventPayloads, StringComparison.Ordinal);
        Assert.DoesNotContain("Create a local public answer", persisted.EventPayloads, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GenerationResultRejectsMixedLegacyFieldsInvalidOutputAndInvalidUsageWithoutCommit()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var execution = await CreateExecutingPlanAsync(
            client,
            "worker_generation_validation",
            [CreatePlanTask("validate")]);
        var attempt = (await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            new WorkerTaskAcquireRequestV1(
                "worker_generation_validation",
                execution.RunId,
                execution.RunVersion))).Value.TaskAttempt!;
        var valid = new WorkerTaskCompleteRequestV1(
            "worker_generation_validation",
            execution.RunId,
            attempt.TaskId,
            execution.RunVersion,
            attempt.TaskVersion,
            "task-generation-result-v1",
            "succeeded",
            "MODEL_GENERATION_COMPLETED",
            null,
            "local-model",
            "worker-task-text-v1",
            "Valid output",
            "stop",
            new WorkerTaskUsageV1(2, 1, 3));

        async Task AssertInvalidAsync(WorkerTaskCompleteRequestV1 request)
        {
            var exception = await Assert.ThrowsAsync<LocalApiException>(() => client.CompleteWorkerTaskAsync(
                execution.WorkItemId,
                attempt.AttemptId,
                request));
            Assert.Equal("TASK_RESULT_SCHEMA_INVALID", exception.Error.Code);
        }

        await AssertInvalidAsync(valid with
        {
            ResultSchemaVersion = "task-result-v1",
            ResultCode = "completed",
        });
        await AssertInvalidAsync(valid with { PublicOutput = "   " });
        await AssertInvalidAsync(valid with { Usage = new WorkerTaskUsageV1(2, 1, 4) });
        await AssertInvalidAsync(valid with { RuntimeModelId = "bad\nmodel" });
        await AssertInvalidAsync(valid with
        {
            Outcome = "failed",
            ResultCode = null,
            ErrorCode = "MODEL_TIMEOUT",
        });

        var completed = await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            attempt.AttemptId,
            valid);
        Assert.Equal("succeeded", completed.Value.TaskState);
        Assert.Equal(1L, (await ReadTaskAttemptSnapshotAsync(database.ConnectionString, execution.RunId)).Count);
    }

    [Fact]
    public async Task RunOutcomeCreatesOneCandidateAndReviewWorkThenReplaysExactly()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        const string workerId = "worker_run_outcome_success";
        var execution = await CreateExecutingPlanAsync(client, workerId, [CreatePlanTask("answer")]);
        var attempt = (await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            new WorkerTaskAcquireRequestV1(workerId, execution.RunId, execution.RunVersion))).Value.TaskAttempt!;
        await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            attempt.AttemptId,
            new WorkerTaskCompleteRequestV1(
                workerId, execution.RunId, attempt.TaskId, execution.RunVersion, attempt.TaskVersion,
                "task-generation-result-v1", "succeeded", "MODEL_GENERATION_COMPLETED", null,
                "local-model", "worker-task-text-v1", "Candidate answer", "stop", new WorkerTaskUsageV1(3, 2, 5)));

        var request = new WorkerRunOutcomeRequestV1(workerId, execution.RunId, execution.RunVersion, "run-task-outcome-v1");
        var concurrent = await Task.WhenAll(
            client.CommitWorkerRunOutcomeAsync(execution.WorkItemId, request),
            client.CommitWorkerRunOutcomeAsync(execution.WorkItemId, request));
        var committed = concurrent[0];
        var replay = await client.CommitWorkerRunOutcomeAsync(execution.WorkItemId, request);

        Assert.Equal("criticizing", committed.Value.RunState);
        Assert.Equal("completed", committed.Value.WorkItemState);
        Assert.NotNull(committed.Value.AnswerCandidateId);
        Assert.Equal(committed.Value.OutcomeHash, replay.Value.OutcomeHash);
        Assert.Equal(committed.Value.AnswerCandidateId, replay.Value.AnswerCandidateId);
        Assert.Equal(concurrent[0].Value.OutcomeHash, concurrent[1].Value.OutcomeHash);
        var persisted = await ReadRunOutcomeAsync(database.ConnectionString, execution.RunId);
        Assert.Equal((1L, 1L, 1L), (persisted.CandidateCount, persisted.OutcomeCount, persisted.ReviewWorkCount));
        Assert.Equal("completed", persisted.ExecuteWorkState);
        Assert.Equal("criticizing", persisted.RunState);
        Assert.DoesNotContain("Candidate answer", persisted.EventPayloads, StringComparison.Ordinal);
        Assert.DoesNotContain("local-model", persisted.EventPayloads, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CriticGenerationFailureIsAtomicAndExactReplayDoesNotCreateReview()
    {
        using var database = new TemporaryDatabase();
        const string reviewWorkerId = "worker_critic_failure";
        CriticizingRun criticizing;
        WorkerCriticFailureRequestV1 request;
        WorkerCriticFailureResponseV1 committed;

        await using (var host = await StartHostAsync(database.ConnectionString))
        {
            using var httpClient = new HttpClient();
            var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
            criticizing = await CreateCriticizingRunAsync(client, "worker_critic_setup_failure");
            var reviewWork = (await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1(reviewWorkerId, 30, ["run.review.v1"]))).Value.WorkItem!;
            request = new WorkerCriticFailureRequestV1(
                reviewWorkerId,
                criticizing.RunId,
                reviewWork.RunVersion,
                "critic-generation-result-v1",
                "CRITIC_INVALID_OUTPUT", new("review.gguf"));

            committed = (await client.CommitWorkerCriticFailureAsync(reviewWork.WorkItemId, request)).Value;
            var replay = (await client.CommitWorkerCriticFailureAsync(reviewWork.WorkItemId, request)).Value;
            Assert.Equal(committed, replay);
            Assert.Equal("failed", committed.RunState);
            Assert.Equal("failed", committed.WorkItemState);
            Assert.Equal("CRITIC_INVALID_OUTPUT", committed.ErrorCode);
            Assert.Equal("review.gguf", (await client.GetRunAsync(criticizing.RunId)).Value.Failure?.ModelName);

            var changed = await Assert.ThrowsAsync<LocalApiException>(() =>
                client.CommitWorkerCriticFailureAsync(
                    reviewWork.WorkItemId,
                    request with { ErrorCode = "CRITIC_RUNTIME_FAILED" }));
            Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
            Assert.Equal("CRITIC_GENERATION_RESULT_CONFLICT", changed.Error.Code);
        }

        var persisted = await ReadCriticReviewSnapshotAsync(database.ConnectionString, criticizing.RunId);
        Assert.Equal("failed", persisted.RunState);
        Assert.Equal("failed", persisted.ReviewWorkState);
        Assert.Equal((0L, 0L, 0L), (persisted.ReviewCount, persisted.VerifyWorkCount, persisted.RevisionWorkCount));
        Assert.DoesNotContain("Candidate answer", persisted.EventPayloads, StringComparison.Ordinal);
        Assert.DoesNotContain("critic-result-v1", persisted.EventPayloads, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CriticAcceptedUsesExplicitReviewAcquisitionAndReplaysAfterRestart()
    {
        using var database = new TemporaryDatabase();
        const string reviewWorkerId = "worker_critic_accept";
        CriticizingRun criticizing;
        WorkerCriticResultRequestV1 request;
        WorkerCriticResultResponseV1 committed;

        await using (var host = await StartHostAsync(database.ConnectionString))
        {
            using var httpClient = new HttpClient();
            var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
            criticizing = await CreateCriticizingRunAsync(client, "worker_critic_setup_accept");

            Assert.Null((await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1("worker_default_execute_only", 30))).Value.WorkItem);
            var reviewWork = (await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1(reviewWorkerId, 30, ["run.review.v1"]))).Value.WorkItem!;
            Assert.Equal("run.review.v1", reviewWork.WorkType);
            Assert.Equal("criticizing", reviewWork.RunState);

            var context = await client.GetWorkerCriticContextAsync(
                reviewWork.WorkItemId,
                new WorkerCriticContextRequestV1(
                    reviewWorkerId,
                    criticizing.RunId,
                    reviewWork.RunVersion,
                    "critic-context-v1"));
            Assert.Equal("Candidate answer", context.Value.CandidateText);
            Assert.Equal("execute task attempts", context.Value.RequestText);
            Assert.Equal(criticizing.CandidateId, context.Value.AnswerCandidateId);
            Assert.Equal(criticizing.CandidateHash, context.Value.AnswerCandidateOutputHash);
            Assert.Equal("answer", Assert.Single(context.Value.Requirements).TaskKey);

            request = new WorkerCriticResultRequestV1(
                reviewWorkerId,
                criticizing.RunId,
                reviewWork.RunVersion,
                criticizing.CandidateId,
                criticizing.CandidateHash,
                "critic-result-v1",
                "accepted",
                [new WorkerCriticFindingV1("format_ok", "format", "warning", "FORMAT_OK", false)]);
            var concurrent = await Task.WhenAll(
                client.CommitWorkerCriticResultAsync(reviewWork.WorkItemId, request),
                client.CommitWorkerCriticResultAsync(reviewWork.WorkItemId, request));
            committed = concurrent[0].Value;
            Assert.Equal(committed, concurrent[1].Value);
            Assert.Equal("verifying", committed.RunState);
            Assert.Equal("completed", committed.WorkItemState);
            Assert.Equal("run.verify.v1", committed.NextWorkType);
            Assert.Equal(0, committed.RevisionCount);
            criticizing = criticizing with { ReviewWorkItemId = reviewWork.WorkItemId };
        }

        await using (var restartedHost = await StartHostAsync(database.ConnectionString))
        {
            using var restartedHttpClient = new HttpClient();
            var restartedClient = new LocalApiClient(restartedHttpClient, GetApiAddress(restartedHost), Token);
            var replay = await restartedClient.CommitWorkerCriticResultAsync(criticizing.ReviewWorkItemId!, request);
            Assert.Equal(committed, replay.Value);

            var differentWorker = await Assert.ThrowsAsync<LocalApiException>(() =>
                restartedClient.CommitWorkerCriticResultAsync(
                    criticizing.ReviewWorkItemId!,
                    request with { WorkerId = "worker_critic_other" }));
            Assert.Equal(HttpStatusCode.Conflict, differentWorker.StatusCode);
            Assert.Equal("CRITIC_REVIEW_CONFLICT", differentWorker.Error.Code);

            await SimulateDownstreamRunVersionAdvanceAsync(database.ConnectionString, criticizing.RunId);
            var priorVersionReplay = await restartedClient.CommitWorkerCriticResultAsync(
                criticizing.ReviewWorkItemId!,
                request with { ExpectedRunVersion = committed.RunVersion });
            Assert.Equal(committed, priorVersionReplay.Value);

            var staleVersion = await Assert.ThrowsAsync<LocalApiException>(() =>
                restartedClient.CommitWorkerCriticResultAsync(criticizing.ReviewWorkItemId!, request));
            Assert.Equal(HttpStatusCode.Conflict, staleVersion.StatusCode);
            Assert.Equal("CRITIC_REVIEW_CONFLICT", staleVersion.Error.Code);
        }

        var persisted = await ReadCriticReviewSnapshotAsync(database.ConnectionString, criticizing.RunId);
        Assert.Equal("verifying", persisted.RunState);
        Assert.Equal((1L, 1L, 0L), (persisted.ReviewCount, persisted.VerifyWorkCount, persisted.RevisionWorkCount));
        Assert.Equal("completed", persisted.ReviewWorkState);
        Assert.DoesNotContain("Candidate answer", persisted.EventPayloads, StringComparison.Ordinal);
        Assert.DoesNotContain("FORMAT_OK", persisted.EventPayloads, StringComparison.Ordinal);
        Assert.DoesNotContain("format_ok", persisted.EventPayloads, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifierCommitIsAtomicPrivateAndExactReplaySurvivesRestart()
    {
        using var database = new TemporaryDatabase();
        const string reviewWorkerId = "worker_verifier_review";
        const string verifierWorkerId = "worker_verifier_execute";
        WorkerVerifierResultRequestV1 request;
        WorkerVerifierResultResponseV1 committed;
        string verifyWorkItemId;
        string runId;

        await using (var host = await StartHostAsync(database.ConnectionString))
        {
            using var httpClient = new HttpClient();
            var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
            var criticizing = await CreateCriticizingRunAsync(
                client,
                "worker_verifier_setup",
                "2 + 3 = 5");
            var reviewWork = (await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1(reviewWorkerId, 30, ["run.review.v1"]))).Value.WorkItem!;
            var review = await client.CommitWorkerCriticResultAsync(
                reviewWork.WorkItemId,
                new WorkerCriticResultRequestV1(
                    reviewWorkerId,
                    criticizing.RunId,
                    reviewWork.RunVersion,
                    criticizing.CandidateId,
                    criticizing.CandidateHash,
                    "critic-result-v1",
                    "accepted",
                    [new WorkerCriticFindingV1("verified_next", "factual", "warning", "VERIFY_NEXT", true)]));

            Assert.Null((await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1("worker_verifier_default", 30))).Value.WorkItem);
            var verifyWork = (await client.AcquireWorkerWorkAsync(
                new WorkerLeaseRequestV1(verifierWorkerId, 30, ["run.verify.v1"]))).Value.WorkItem!;
            verifyWorkItemId = verifyWork.WorkItemId;
            runId = verifyWork.RunId;
            Assert.Equal("verifying", verifyWork.RunState);
            var context = await client.GetWorkerVerifierContextAsync(
                verifyWork.WorkItemId,
                new WorkerVerifierContextRequestV1(
                    verifierWorkerId,
                    verifyWork.RunId,
                    verifyWork.RunVersion,
                    "verification-context-v1"));
            Assert.Equal("2 + 3 = 5", context.Value.CandidateText);
            Assert.Equal(review.Value.ReviewId, context.Value.SourceReviewId);

            request = new DeterministicVerifierExecutor().Execute(verifierWorkerId, context.Value);
            var invalid = request with
            {
                Claims = [request.Claims[0] with { Method = "unsupported-v1" }],
            };
            var invalidFailure = await Assert.ThrowsAsync<LocalApiException>(() =>
                client.CommitWorkerVerifierResultAsync(verifyWork.WorkItemId, invalid));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidFailure.StatusCode);
            Assert.Equal("VERIFICATION_RESULT_SCHEMA_INVALID", invalidFailure.Error.Code);
            var wrongOwner = await Assert.ThrowsAsync<LocalApiException>(() =>
                client.CommitWorkerVerifierResultAsync(
                    verifyWork.WorkItemId,
                    request with { WorkerId = "worker_verifier_wrong_owner" }));
            Assert.Equal(HttpStatusCode.Conflict, wrongOwner.StatusCode);
            Assert.Equal("WORK_LEASE_LOST", wrongOwner.Error.Code);
            var concurrent = await Task.WhenAll(
                client.CommitWorkerVerifierResultAsync(verifyWork.WorkItemId, request),
                client.CommitWorkerVerifierResultAsync(verifyWork.WorkItemId, request));
            committed = concurrent[0].Value;
            Assert.Equal(JsonSerializer.Serialize(committed), JsonSerializer.Serialize(concurrent[1].Value));
            Assert.Equal("judging", committed.RunState);
            Assert.Equal("completed", committed.WorkItemState);
            Assert.Equal("run.judge.v1", committed.NextWorkType);
            Assert.Equal(1, committed.StatusCounts["verified"]);
            Assert.Equal(0, committed.StatusCounts["not_run"]);
        }

        await using (var restartedHost = await StartHostAsync(database.ConnectionString))
        {
            using var restartedHttpClient = new HttpClient();
            var restartedClient = new LocalApiClient(restartedHttpClient, GetApiAddress(restartedHost), Token);
            var replay = await restartedClient.CommitWorkerVerifierResultAsync(verifyWorkItemId, request);
            Assert.Equal(JsonSerializer.Serialize(committed), JsonSerializer.Serialize(replay.Value));

            var changed = request with
            {
                Claims = [request.Claims[0] with { Status = "contradicted", Observed = "6" }],
            };
            var conflict = await Assert.ThrowsAsync<LocalApiException>(() =>
                restartedClient.CommitWorkerVerifierResultAsync(verifyWorkItemId, changed));
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal("VERIFICATION_RESULT_CONFLICT", conflict.Error.Code);
        }

        await using var connection = new SqliteConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select r.state,
                   (select count(*) from app_verification_batches where run_id = r.id),
                   (select count(*) from app_claims where run_id = r.id),
                   (select count(*) from app_verifications v join app_claims c on c.id = v.claim_id where c.run_id = r.id),
                   (select count(*) from ops_work_items where run_id = r.id and work_type = 'run.judge.v1'),
                   (select group_concat(payload, '|') from app_run_events where run_id = r.id),
                   (select group_concat(event_type, '|') from app_run_events where run_id = r.id)
            from app_runs r where r.id = @run_id
            """;
        command.Parameters.AddWithValue("@run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("judging", reader.GetString(0));
        Assert.Equal((1L, 1L, 1L, 1L), (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
        var payloads = reader.GetString(5);
        Assert.DoesNotContain("2 + 3 = 5", payloads, StringComparison.Ordinal);
        Assert.DoesNotContain("decimal-arithmetic-v1", payloads, StringComparison.Ordinal);
        Assert.Contains("verification.completed.v1", reader.GetString(6), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CriticRevisionValidatesSchemaThenQueuesOneRevisionAndRejectsChangedReplay()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        const string reviewWorkerId = "worker_critic_revision";
        var criticizing = await CreateCriticizingRunAsync(client, "worker_critic_setup_revision");
        var reviewWork = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1(reviewWorkerId, 30, ["run.review.v1"]))).Value.WorkItem!;
        var blocking = new WorkerCriticFindingV1(
            "missing_evidence",
            "requirement",
            "blocking",
            "EVIDENCE_MISSING",
            true,
            "Add the missing acceptance evidence.");
        var invalid = new WorkerCriticResultRequestV1(
            reviewWorkerId,
            criticizing.RunId,
            reviewWork.RunVersion,
            criticizing.CandidateId,
            criticizing.CandidateHash,
            "critic-result-v1",
            "accepted",
            [blocking]);
        var schemaError = await Assert.ThrowsAsync<LocalApiException>(() =>
            client.CommitWorkerCriticResultAsync(reviewWork.WorkItemId, invalid));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, schemaError.StatusCode);
        Assert.Equal("CRITIC_RESULT_SCHEMA_INVALID", schemaError.Error.Code);
        var before = await ReadCriticReviewSnapshotAsync(database.ConnectionString, criticizing.RunId);
        Assert.Equal(("criticizing", 0L), (before.RunState, before.ReviewCount));

        var request = invalid with { Decision = "revision_required" };
        var committed = await client.CommitWorkerCriticResultAsync(reviewWork.WorkItemId, request);
        var replay = await client.CommitWorkerCriticResultAsync(reviewWork.WorkItemId, request);
        Assert.Equal(committed.Value, replay.Value);
        Assert.Equal("revising", committed.Value.RunState);
        Assert.Equal(1, committed.Value.RevisionCount);
        Assert.Equal("run.revision.v1", committed.Value.NextWorkType);

        var changedReplay = request with
        {
            Findings = [blocking with { Code = "DIFFERENT_EVIDENCE_GAP" }],
        };
        var conflict = await Assert.ThrowsAsync<LocalApiException>(() =>
            client.CommitWorkerCriticResultAsync(reviewWork.WorkItemId, changedReplay));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("CRITIC_REVIEW_CONFLICT", conflict.Error.Code);

        var persisted = await ReadCriticReviewSnapshotAsync(database.ConnectionString, criticizing.RunId);
        Assert.Equal("revising", persisted.RunState);
        Assert.Equal(1, persisted.RevisionCount);
        Assert.Equal((1L, 0L, 1L), (persisted.ReviewCount, persisted.VerifyWorkCount, persisted.RevisionWorkCount));
        Assert.DoesNotContain("EVIDENCE_MISSING", persisted.EventPayloads, StringComparison.Ordinal);
        Assert.DoesNotContain("Add the missing", persisted.EventPayloads, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CriticRejectedFailsRunWithoutQueuingFollowUpWork()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        const string reviewWorkerId = "worker_critic_rejected";
        var criticizing = await CreateCriticizingRunAsync(client, "worker_critic_setup_rejected");
        var reviewWork = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1(reviewWorkerId, 30, ["run.review.v1"]))).Value.WorkItem!;

        var committed = await client.CommitWorkerCriticResultAsync(
            reviewWork.WorkItemId,
            new WorkerCriticResultRequestV1(
                reviewWorkerId,
                criticizing.RunId,
                reviewWork.RunVersion,
                criticizing.CandidateId,
                criticizing.CandidateHash,
                "critic-result-v1",
                "rejected",
                [new WorkerCriticFindingV1("unsafe_output", "safety", "critical", "UNSAFE_OUTPUT", false)]));

        Assert.Equal("failed", committed.Value.RunState);
        Assert.Equal("critic_rejected", committed.Value.CompletionReason);
        Assert.Null(committed.Value.NextWorkItemId);
        var persisted = await ReadCriticReviewSnapshotAsync(database.ConnectionString, criticizing.RunId);
        Assert.Equal(("failed", "critic_rejected"), (persisted.RunState, persisted.CompletionReason));
        Assert.Equal((1L, 0L, 0L), (persisted.ReviewCount, persisted.VerifyWorkCount, persisted.RevisionWorkCount));
    }

    [Fact]
    public async Task CriticRevisionAtBudgetLimitFailsWithoutQueuingRevision()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        const string reviewWorkerId = "worker_critic_budget";
        var criticizing = await CreateCriticizingRunAsync(client, "worker_critic_setup_budget");
        await SetRevisionCountToLimitAsync(database.ConnectionString, criticizing.RunId);
        var reviewWork = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1(reviewWorkerId, 30, ["run.review.v1"]))).Value.WorkItem!;

        var committed = await client.CommitWorkerCriticResultAsync(
            reviewWork.WorkItemId,
            new WorkerCriticResultRequestV1(
                reviewWorkerId,
                criticizing.RunId,
                reviewWork.RunVersion,
                criticizing.CandidateId,
                criticizing.CandidateHash,
                "critic-result-v1",
                "revision_required",
                [new WorkerCriticFindingV1(
                    "budget_exhausted",
                    "logical",
                    "blocking",
                    "REVISION_REQUIRED",
                    false,
                    "Correct the logical inconsistency.")]));

        Assert.Equal("failed", committed.Value.RunState);
        Assert.Equal("revision_limit_exhausted", committed.Value.CompletionReason);
        Assert.Equal(new RunFailureV1("critic", "REVISION_LIMIT_EXHAUSTED"),
            (await client.GetRunAsync(criticizing.RunId)).Value.Failure);
        Assert.Null(committed.Value.NextWorkItemId);
        var persisted = await ReadCriticReviewSnapshotAsync(database.ConnectionString, criticizing.RunId);
        Assert.Equal(("failed", "revision_limit_exhausted"), (persisted.RunState, persisted.CompletionReason));
        Assert.Equal((1L, 0L, 0L), (persisted.ReviewCount, persisted.VerifyWorkCount, persisted.RevisionWorkCount));
    }

    [Fact]
    public async Task RunOutcomeFailsRunAndCancelsDependentAfterAttemptExhaustion()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        const string workerId = "worker_run_outcome_failure";
        var execution = await CreateExecutingPlanAsync(client, workerId, [
            CreatePlanTask("root") with { MaxAttempts = 1 },
            CreatePlanTask("dependent", ["root"]),
        ]);
        var attempt = (await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            new WorkerTaskAcquireRequestV1(workerId, execution.RunId, execution.RunVersion))).Value.TaskAttempt!;
        await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            attempt.AttemptId,
            new WorkerTaskCompleteRequestV1(
                workerId, execution.RunId, attempt.TaskId, execution.RunVersion, attempt.TaskVersion,
                "task-result-v1", "failed", null, "MODEL_TIMEOUT"));

        var committed = await client.CommitWorkerRunOutcomeAsync(
            execution.WorkItemId,
            new WorkerRunOutcomeRequestV1(workerId, execution.RunId, execution.RunVersion, "run-task-outcome-v1"));

        Assert.Equal("failed", committed.Value.RunState);
        Assert.Equal("failed", committed.Value.WorkItemState);
        Assert.Null(committed.Value.AnswerCandidateId);
        var persisted = await ReadRunOutcomeAsync(database.ConnectionString, execution.RunId);
        Assert.Equal((0L, 1L, 0L), (persisted.CandidateCount, persisted.OutcomeCount, persisted.ReviewWorkCount));
        Assert.Equal("failed", persisted.ExecuteWorkState);
        Assert.Equal("failed", persisted.RunState);
        Assert.Equal(["failed", "cancelled"], persisted.TaskStates);
        Assert.Equal(new RunFailureV1("worker", "MODEL_TIMEOUT", AttemptNumber: 1),
            (await client.GetRunAsync(execution.RunId)).Value.Failure);
    }

    [Fact]
    public async Task RunOutcomeRejectsMultipleTerminalCandidatesWithoutMutation()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        const string workerId = "worker_run_outcome_ambiguous";
        var execution = await CreateExecutingPlanAsync(client, workerId, [CreatePlanTask("a"), CreatePlanTask("b")]);
        for (var index = 0; index < 2; index++)
        {
            var attempt = (await client.AcquireWorkerTaskAsync(
                execution.WorkItemId,
                new WorkerTaskAcquireRequestV1(workerId, execution.RunId, execution.RunVersion))).Value.TaskAttempt!;
            await client.CompleteWorkerTaskAsync(
                execution.WorkItemId,
                attempt.AttemptId,
                new WorkerTaskCompleteRequestV1(
                    workerId, execution.RunId, attempt.TaskId, execution.RunVersion, attempt.TaskVersion,
                    "task-generation-result-v1", "succeeded", "MODEL_GENERATION_COMPLETED", null,
                    "local-model", "worker-task-text-v1", $"Candidate {index}", "stop", null));
        }

        var error = await Assert.ThrowsAsync<LocalApiException>(() => client.CommitWorkerRunOutcomeAsync(
            execution.WorkItemId,
            new WorkerRunOutcomeRequestV1(workerId, execution.RunId, execution.RunVersion, "run-task-outcome-v1")));
        Assert.Equal("RUN_ANSWER_CANDIDATE_AMBIGUOUS", error.Error.Code);
        var persisted = await ReadRunOutcomeAsync(database.ConnectionString, execution.RunId);
        Assert.Equal((0L, 0L, 0L), (persisted.CandidateCount, persisted.OutcomeCount, persisted.ReviewWorkCount));
        Assert.Equal("running", persisted.ExecuteWorkState);
        Assert.Equal("executing", persisted.RunState);
    }

    [Fact]
    public async Task RunningTaskAttemptIsReassignedAfterRestartWithoutCreatingAnotherAttempt()
    {
        using var database = new TemporaryDatabase();
        string runId;
        string workItemId;
        string attemptId;
        string taskId;
        await using (var host = await StartHostAsync(database.ConnectionString))
        {
            using var httpClient = new HttpClient();
            var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
            var execution = await CreateExecutingPlanAsync(
                client,
                "worker_attempt_before_restart",
                [CreatePlanTask("restart")]);
            var attempt = (await client.AcquireWorkerTaskAsync(
                execution.WorkItemId,
                new WorkerTaskAcquireRequestV1(
                    "worker_attempt_before_restart",
                    execution.RunId,
                    execution.RunVersion))).Value.TaskAttempt!;
            runId = execution.RunId;
            workItemId = execution.WorkItemId;
            attemptId = attempt.AttemptId;
            taskId = attempt.TaskId;
        }

        await ExpireLeaseAsync(database.ConnectionString, workItemId);
        await ExpireAttemptLeaseAsync(database.ConnectionString, attemptId);
        await using var restartedHost = await StartHostAsync(database.ConnectionString);
        using var restartedHttpClient = new HttpClient();
        var restartedClient = new LocalApiClient(restartedHttpClient, GetApiAddress(restartedHost), Token);
        var work = (await restartedClient.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_attempt_after_restart", 30))).Value.WorkItem!;
        var recovered = (await restartedClient.AcquireWorkerTaskAsync(
            work.WorkItemId,
            new WorkerTaskAcquireRequestV1(
                "worker_attempt_after_restart",
                runId,
                work.RunVersion))).Value.TaskAttempt!;
        Assert.Equal(attemptId, recovered.AttemptId);
        Assert.Equal(taskId, recovered.TaskId);
        Assert.Equal(1, recovered.AttemptNumber);
        Assert.Equal((7L, 7L), await ReadEventAndOutboxCountsAsync(database.ConnectionString, runId));

        var completed = await restartedClient.CompleteWorkerTaskAsync(
            work.WorkItemId,
            recovered.AttemptId,
            new WorkerTaskCompleteRequestV1(
                "worker_attempt_after_restart",
                runId,
                recovered.TaskId,
                work.RunVersion,
                recovered.TaskVersion,
                "task-result-v1",
                "succeeded",
                "recovered",
                null));
        Assert.Equal("succeeded", completed.Value.TaskState);
        Assert.Equal(1L, (await ReadTaskAttemptSnapshotAsync(database.ConnectionString, runId)).Count);
    }

    [Fact]
    public async Task CancellingExecutingRunCancelsTasksAndRejectsLateTaskCompletion()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var execution = await CreateExecutingPlanAsync(
            client,
            "worker_task_cancel",
            [CreatePlanTask("cancel")]);
        var attempt = (await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            new WorkerTaskAcquireRequestV1(
                "worker_task_cancel",
                execution.RunId,
                execution.RunVersion))).Value.TaskAttempt!;

        _ = await client.CancelRunAsync(execution.RunId, "cancel-executing-task");
        var late = await Assert.ThrowsAsync<LocalApiException>(() => client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            attempt.AttemptId,
            new WorkerTaskCompleteRequestV1(
                "worker_task_cancel",
                execution.RunId,
                attempt.TaskId,
                execution.RunVersion,
                attempt.TaskVersion,
                "task-result-v1",
                "succeeded",
                "late",
                null)));
        Assert.Equal("WORK_LEASE_LOST", late.Error.Code);
        var snapshot = await ReadTaskAttemptSnapshotAsync(database.ConnectionString, execution.RunId);
        Assert.Equal(["cancelled"], snapshot.States);
        Assert.Equal(["cancelled"], snapshot.TaskStates);
    }

    [Fact]
    public async Task WorkerEndpointsRequireAuthenticationValidateInputAndRejectCancelledLease()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString);
        using var rawClient = new HttpClient { BaseAddress = GetApiAddress(host) };
        using var unauthorized = await rawClient.PostAsJsonAsync(
            "worker/work-items/acquire",
            new WorkerLeaseRequestV1("worker_unauthorized", 30));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var invalid = await Assert.ThrowsAsync<LocalApiException>(() => client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker invalid", 0)));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "cancel lease", "internal", []),
            "worker-cancel-start");
        var work = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_cancelled", 30))).Value.WorkItem!;
        _ = await client.CancelRunAsync(accepted.Value.RunId, "worker-cancel-run");
        var lost = await Assert.ThrowsAsync<LocalApiException>(() => client.RenewWorkerLeaseAsync(
            work.WorkItemId,
            new WorkerLeaseRequestV1("worker_cancelled", 30)));
        Assert.Equal("WORK_LEASE_LOST", lost.Error.Code);
        Assert.Null((await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1("worker_other", 30))).Value.WorkItem);
    }

    private static async Task<(string ProjectId, string ChatId)> CreateChatAsync(LocalApiClient client)
    {
        var project = await client.CreateProjectAsync(
            new CreateProjectRequestV1("Worker queue"),
            $"project-{Guid.NewGuid():N}");
        var chat = await client.CreateChatAsync(
            project.Value.Id,
            new CreateChatRequestV1("Worker run"),
            $"chat-{Guid.NewGuid():N}");
        return (project.Value.Id, chat.Value.Id);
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

    private static async Task ExpireAttemptLeaseAsync(string connectionString, string attemptId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "update app_task_attempts set lease_expires_at = '2000-01-01T00:00:00.0000000+00:00' where id = @id";
        command.Parameters.AddWithValue("@id", attemptId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task<ExecutingPlan> CreateExecutingPlanAsync(
        LocalApiClient client,
        string workerId,
        IReadOnlyList<WorkerPlanTaskRequestV1> tasks)
    {
        var (_, chatId) = await CreateChatAsync(client);
        var accepted = await client.AppendMessageAsync(
            chatId,
            0,
            new AppendMessageRequestV1("user", "execute task attempts", "internal", []),
            $"task-attempt-{Guid.NewGuid():N}");
        var work = (await client.AcquireWorkerWorkAsync(
            new WorkerLeaseRequestV1(workerId, 30))).Value.WorkItem!;
        var routing = await client.StartWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingRequestV1(workerId, work.RunId, work.RunVersion));
        var decision = await client.DecideWorkerRoutingAsync(
            work.WorkItemId,
            new WorkerRoutingDecisionRequestV1(workerId, work.RunId, routing.Value.Version));
        var plan = await client.CommitWorkerPlanAsync(
            work.WorkItemId,
            new WorkerPlanCommitRequestV1(
                workerId,
                work.RunId,
                decision.Value.RunVersion,
                "task-plan-v1",
                tasks));
        return new ExecutingPlan(
            accepted.Value.RunId,
            work.WorkItemId,
            plan.Value.RunVersion,
            plan.Value.Tasks);
    }

    private static async Task<CriticizingRun> CreateCriticizingRunAsync(
        LocalApiClient client,
        string workerId,
        string candidateText = "Candidate answer")
    {
        var execution = await CreateExecutingPlanAsync(client, workerId, [CreatePlanTask("answer")]);
        var attempt = (await client.AcquireWorkerTaskAsync(
            execution.WorkItemId,
            new WorkerTaskAcquireRequestV1(workerId, execution.RunId, execution.RunVersion))).Value.TaskAttempt!;
        await client.CompleteWorkerTaskAsync(
            execution.WorkItemId,
            attempt.AttemptId,
            new WorkerTaskCompleteRequestV1(
                workerId,
                execution.RunId,
                attempt.TaskId,
                execution.RunVersion,
                attempt.TaskVersion,
                "task-generation-result-v1",
                "succeeded",
                "MODEL_GENERATION_COMPLETED",
                null,
                "local-model",
                "worker-task-text-v1",
                candidateText,
                "stop",
                new WorkerTaskUsageV1(3, 2, 5)));
        var outcome = await client.CommitWorkerRunOutcomeAsync(
            execution.WorkItemId,
            new WorkerRunOutcomeRequestV1(
                workerId,
                execution.RunId,
                execution.RunVersion,
                "run-task-outcome-v1"));
        return new CriticizingRun(
            execution.RunId,
            outcome.Value.RunVersion,
            outcome.Value.AnswerCandidateId!,
            outcome.Value.AnswerCandidateOutputHash!,
            null);
    }

    private static async Task SetRevisionCountToLimitAsync(string connectionString, string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "update app_runs set revision_count = max_revisions where id = @run_id";
        command.Parameters.AddWithValue("@run_id", runId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task SimulateDownstreamRunVersionAdvanceAsync(string connectionString, string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "update app_runs set version = version + 1 where id = @run_id and state = 'verifying'";
        command.Parameters.AddWithValue("@run_id", runId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task<TaskAttemptSnapshot> ReadTaskAttemptSnapshotAsync(
        string connectionString,
        string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select a.state, t.state
            from app_task_attempts a
            join app_tasks t on t.id = a.task_id
            where a.run_id = @run_id
            order by a.created_at, a.attempt_number
            """;
        command.Parameters.AddWithValue("@run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        var states = new List<string>();
        var taskStates = new List<string>();
        while (await reader.ReadAsync())
        {
            states.Add(reader.GetString(0));
            taskStates.Add(reader.GetString(1));
        }

        return new TaskAttemptSnapshot(states.Count, states, taskStates);
    }

    private static async Task<RunOutcomeSnapshot> ReadRunOutcomeAsync(string connectionString, string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select r.state,
                   coalesce((select state from ops_work_items where run_id = r.id and work_type = 'run.execute.v1'), ''),
                   (select count(*) from app_answer_candidates where run_id = r.id),
                   (select count(*) from app_run_task_outcomes where run_id = r.id),
                   (select count(*) from ops_work_items where run_id = r.id and work_type = 'run.review.v1'),
                   coalesce((select group_concat(payload, char(10)) from app_run_events where run_id = r.id), '')
            from app_runs r where r.id = @run_id
            """;
        command.Parameters.AddWithValue("@run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var runState = reader.GetString(0);
        var workState = reader.GetString(1);
        var candidateCount = reader.GetInt64(2);
        var outcomeCount = reader.GetInt64(3);
        var reviewCount = reader.GetInt64(4);
        var payloads = reader.GetString(5);
        await reader.DisposeAsync();

        await using var tasks = connection.CreateCommand();
        tasks.CommandText = "select state from app_tasks where run_id = @run_id order by plan_position";
        tasks.Parameters.AddWithValue("@run_id", runId);
        await using var taskReader = await tasks.ExecuteReaderAsync();
        var taskStates = new List<string>();
        while (await taskReader.ReadAsync())
        {
            taskStates.Add(taskReader.GetString(0));
        }
        return new RunOutcomeSnapshot(runState, workState, candidateCount, outcomeCount, reviewCount, payloads, taskStates);
    }

    private static async Task<CriticReviewSnapshot> ReadCriticReviewSnapshotAsync(
        string connectionString,
        string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select r.state,
                   r.revision_count,
                   r.completion_reason,
                   coalesce((select state from ops_work_items where run_id = r.id and work_type = 'run.review.v1'), ''),
                   (select count(*) from app_critic_reviews where run_id = r.id),
                   (select count(*) from ops_work_items where run_id = r.id and work_type = 'run.verify.v1'),
                   (select count(*) from ops_work_items where run_id = r.id and work_type = 'run.revision.v1'),
                   coalesce((select group_concat(payload, char(10)) from app_run_events where run_id = r.id), '')
            from app_runs r
            where r.id = @run_id
            """;
        command.Parameters.AddWithValue("@run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new CriticReviewSnapshot(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6),
            reader.GetString(7));
    }

    private static async Task DeactivateRoutingPolicyAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "update routing_policy_deployments set deactivated_at = '2026-08-26T00:00:00.0000000+00:00' where deactivated_at is null";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static WorkerPlanTaskRequestV1 CreatePlanTask(
        string key,
        IReadOnlyList<string>? dependencies = null,
        string? objective = null) => new(
        key,
        "general",
        $"Sensitive title {key}",
        objective ?? $"Objective {key}",
        dependencies ?? [],
        [],
        ["Produce a bounded result"],
        "low",
        2);

    private static async Task<PlanPersistenceSnapshot> ReadPlanSnapshotAsync(
        string connectionString,
        string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var counts = connection.CreateCommand();
        counts.CommandText = """
            select r.state, r.version,
                   (select count(*) from app_run_plans where run_id = @run_id),
                   (select count(*) from app_tasks where run_id = @run_id),
                   (select count(*) from app_task_dependencies d join app_tasks t on t.id = d.task_id where t.run_id = @run_id)
            from app_runs r
            where r.id = @run_id
            """;
        counts.Parameters.AddWithValue("@run_id", runId);
        await using var reader = await counts.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var run = (reader.GetString(0), reader.GetInt64(1));
        var planCount = reader.GetInt64(2);
        var taskCount = reader.GetInt64(3);
        var dependencyCount = reader.GetInt64(4);
        await reader.DisposeAsync();

        await using var tasks = connection.CreateCommand();
        tasks.CommandText = "select task_key from app_tasks where run_id = @run_id order by plan_position";
        tasks.Parameters.AddWithValue("@run_id", runId);
        await using var taskReader = await tasks.ExecuteReaderAsync();
        var taskKeys = new List<string>();
        while (await taskReader.ReadAsync())
        {
            taskKeys.Add(taskReader.GetString(0));
        }
        await taskReader.DisposeAsync();

        var events = await ReadPlanMessagesAsync(connection, "app_run_events", runId);
        var outbox = await ReadPlanMessagesAsync(connection, "ops_outbox_messages", runId);
        return new PlanPersistenceSnapshot(run, planCount, taskCount, dependencyCount, taskKeys, events, outbox);
    }

    private static async Task<IReadOnlyList<RoutingMessage>> ReadPlanMessagesAsync(
        SqliteConnection connection,
        string table,
        string runId)
    {
        var aggregateColumn = table == "app_run_events" ? "run_id" : "aggregate_id";
        var ordering = table == "app_run_events" ? "sequence" : "created_at, rowid";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select event_type, payload
            from {table}
            where {aggregateColumn} = @run_id
              and (event_type = 'task.created.v1'
                   or (event_type = 'run.phase.changed.v1' and json_extract(payload, '$.phase') = 'executing'))
            order by {ordering}
            """;
        command.Parameters.AddWithValue("@run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        var messages = new List<RoutingMessage>();
        while (await reader.ReadAsync())
        {
            messages.Add(new RoutingMessage(reader.GetString(0), reader.GetString(1)));
        }

        return messages;
    }

    private static async Task<RoutingPersistenceSnapshot> ReadRoutingDecisionAsync(
        string connectionString,
        string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var runCommand = connection.CreateCommand();
        runCommand.CommandText = "select state, route, routing_decision_id, version from app_runs where id = @run_id";
        runCommand.Parameters.AddWithValue("@run_id", runId);
        await using var runReader = await runCommand.ExecuteReaderAsync();
        Assert.True(await runReader.ReadAsync());
        var run = (
            runReader.GetString(0),
            runReader.IsDBNull(1) ? null : runReader.GetString(1),
            runReader.IsDBNull(2) ? null : runReader.GetString(2),
            runReader.GetInt64(3));
        await runReader.DisposeAsync();

        await using var decisionCommand = connection.CreateCommand();
        decisionCommand.CommandText = """
            select
                (select count(*) from routing_decisions where run_id = @run_id),
                (select count(*) from routing_candidates c join routing_decisions d on d.id = c.decision_id where d.run_id = @run_id),
                coalesce((select c.candidate_key from routing_decisions d join routing_candidates c on c.id = d.selected_candidate_id where d.run_id = @run_id), ''),
                coalesce((select c.route from routing_decisions d join routing_candidates c on c.id = d.selected_candidate_id where d.run_id = @run_id), ''),
                coalesce((select feature_snapshot from routing_decisions where run_id = @run_id), '{}')
            """;
        decisionCommand.Parameters.AddWithValue("@run_id", runId);
        await using var decisionReader = await decisionCommand.ExecuteReaderAsync();
        Assert.True(await decisionReader.ReadAsync());
        var decisionCount = decisionReader.GetInt64(0);
        var candidateCount = decisionReader.GetInt64(1);
        var selectedCandidateKey = decisionReader.GetString(2);
        var selectedRoute = decisionReader.GetString(3);
        var featureSnapshot = decisionReader.GetString(4);
        await decisionReader.DisposeAsync();

        var events = await ReadRoutingMessagesAsync(connection, "app_run_events", runId);
        var outbox = await ReadRoutingMessagesAsync(connection, "ops_outbox_messages", runId);
        return new RoutingPersistenceSnapshot(
            run,
            decisionCount,
            candidateCount,
            selectedCandidateKey,
            selectedRoute,
            featureSnapshot,
            events,
            outbox);
    }

    private static async Task<IReadOnlyList<RoutingMessage>> ReadRoutingMessagesAsync(
        SqliteConnection connection,
        string table,
        string runId)
    {
        var aggregateColumn = table == "app_run_events" ? "run_id" : "aggregate_id";
        var ordering = table == "app_run_events" ? "sequence" : "created_at, rowid";
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select event_type, payload
            from {table}
            where {aggregateColumn} = @run_id
              and event_type in ('routing.decision.recorded.v1', 'run.route.selected.v1')
            order by {ordering}
            """;
        command.Parameters.AddWithValue("@run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        var messages = new List<RoutingMessage>();
        while (await reader.ReadAsync())
        {
            messages.Add(new RoutingMessage(reader.GetString(0), reader.GetString(1)));
        }

        return messages;
    }

    private static async Task<(long Events, long Outbox)> ReadEventAndOutboxCountsAsync(
        string connectionString,
        string runId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select
                (select count(*) from app_run_events where run_id = @run_id),
                (select count(*) from ops_outbox_messages where aggregate_id = @run_id)
            """;
        command.Parameters.AddWithValue("@run_id", runId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<GenerationResultSnapshot> ReadGenerationResultAsync(
        string connectionString,
        string attemptId)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select completion_schema_version, runtime_model_id, prompt_template_version,
                   public_output, public_output_hash, usage_json, finish_reason, run_id
            from app_task_attempts
            where id = @attempt_id
            """;
        command.Parameters.AddWithValue("@attempt_id", attemptId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var schema = reader.GetString(0);
        var modelId = reader.GetString(1);
        var template = reader.GetString(2);
        var publicOutput = reader.GetString(3);
        var publicOutputHash = reader.GetString(4);
        var usageJson = reader.IsDBNull(5) ? null : reader.GetString(5);
        var finishReason = reader.GetString(6);
        var runId = reader.GetString(7);
        await reader.DisposeAsync();

        await using var events = connection.CreateCommand();
        events.CommandText = "select group_concat(payload, '') from app_run_events where run_id = @run_id";
        events.Parameters.AddWithValue("@run_id", runId);
        var eventPayloads = Convert.ToString(await events.ExecuteScalarAsync()) ?? string.Empty;
        return new GenerationResultSnapshot(
            schema,
            modelId,
            template,
            publicOutput,
            publicOutputHash,
            usageJson,
            finishReason,
            eventPayloads);
    }

    private static async Task<WebApplication> StartHostAsync(string connectionString)
    {
        var app = await LocalHostApplication.BuildAsync(new LocalHostOptions(connectionString, Token));
        await app.StartAsync();
        return app;
    }

    private static Uri GetApiAddress(WebApplication app)
    {
        var root = new Uri(app.Urls.Single());
        return new Uri(root, "/api/v1/");
    }

    private sealed record RoutingMessage(string EventType, string Payload);

    private sealed record RoutingPersistenceSnapshot(
        (string State, string? Route, string? DecisionId, long Version) Run,
        long DecisionCount,
        long CandidateCount,
        string SelectedCandidateKey,
        string SelectedRoute,
        string FeatureSnapshot,
        IReadOnlyList<RoutingMessage> RoutingEvents,
        IReadOnlyList<RoutingMessage> RoutingOutbox);

    private sealed record PlanPersistenceSnapshot(
        (string State, long Version) Run,
        long PlanCount,
        long TaskCount,
        long DependencyCount,
        IReadOnlyList<string> TaskKeys,
        IReadOnlyList<RoutingMessage> PlanEvents,
        IReadOnlyList<RoutingMessage> PlanOutbox);

    private sealed record ExecutingPlan(
        string RunId,
        string WorkItemId,
        long RunVersion,
        IReadOnlyList<WorkerPlanTaskResponseV1> Tasks);

    private sealed record TaskAttemptSnapshot(
        long Count,
        IReadOnlyList<string> States,
        IReadOnlyList<string> TaskStates);

    private sealed record GenerationResultSnapshot(
        string Schema,
        string ModelId,
        string Template,
        string PublicOutput,
        string PublicOutputHash,
        string? UsageJson,
        string FinishReason,
        string EventPayloads);

    private sealed record RunOutcomeSnapshot(
        string RunState,
        string ExecuteWorkState,
        long CandidateCount,
        long OutcomeCount,
        long ReviewWorkCount,
        string EventPayloads,
        IReadOnlyList<string> TaskStates);

    private sealed record CriticizingRun(
        string RunId,
        long RunVersion,
        string CandidateId,
        string CandidateHash,
        string? ReviewWorkItemId);

    private sealed record CriticReviewSnapshot(
        string RunState,
        int RevisionCount,
        string? CompletionReason,
        string ReviewWorkState,
        long ReviewCount,
        long VerifyWorkCount,
        long RevisionWorkCount,
        string EventPayloads);

    private sealed class TemporaryDatabase : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "ai-orchestration-worker-tests",
            Guid.NewGuid().ToString("N"));

        public TemporaryDatabase()
        {
            Directory.CreateDirectory(_directory);
            ConnectionString = SqliteSchema.CreateConnectionString(Path.Combine(_directory, "worker.db"));
        }

        public string ConnectionString { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
