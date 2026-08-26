using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Routing;

namespace AiOrchestration.Application.Routing;

public sealed class RoutingDecisionService(
    IRunRepository runRepository,
    IRoutingDecisionRepository routingRepository,
    IRoutingPolicy policy,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private const string FeatureSchemaVersion = "complexity-routing-v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WorkerRoutingDecisionResponseV1> DecideAsync(
        string workItemId,
        WorkerRoutingDecisionRequestV1 request,
        CancellationToken cancellationToken)
    {
        Validate(workItemId, request);
        var run = await runRepository.GetRunAsync(request.RunId, cancellationToken)
            ?? throw new ResourceNotFoundException("RUN_NOT_FOUND", "The Run was not found.");
        var now = clock.UtcNow;
        if (run.State is RunState.SimpleExecution or RunState.Planning)
        {
            return await ReplayAsync(workItemId, request, run, now, cancellationToken);
        }

        if (run.State != RunState.Routing || run.Version != request.ExpectedRunVersion)
        {
            throw new RunTransitionConflictException("The Run cannot record a Routing Decision from its current state or version.");
        }

        var activePolicy = await routingRepository.GetActiveRoutingPolicyAsync(cancellationToken);
        if (!string.Equals(activePolicy.PolicyType, "deterministic", StringComparison.Ordinal)
            || !string.Equals(activePolicy.PolicyVersion, policy.Version, StringComparison.Ordinal)
            || !string.Equals(activePolicy.FeatureSchemaVersion, FeatureSchemaVersion, StringComparison.Ordinal))
        {
            throw new ResourceConflictException(
                "ROUTING_POLICY_UNAVAILABLE",
                "The active Routing Policy or Feature Schema is unavailable or unsupported.");
        }

        var features = CreateConservativeFeatures(activePolicy.FeatureSchemaVersion);
        var decision = policy.Decide(features, CreateRouteCandidates());
        var decisionId = idGenerator.NewId("rtd");
        var candidateData = decision.Candidates
            .Select(item => new RoutingCandidateData(
                idGenerator.NewId("rtc"),
                decisionId,
                item.Key,
                item.Route,
                "eligible",
                "[]",
                JsonSerializer.Serialize(new CandidateScoreV1(item.Score, item.Rank), JsonOptions),
                item.Rank,
                now))
            .ToArray();
        var selectedCandidate = candidateData.Single(item => item.CandidateKey == decision.SelectedCandidateKey);
        var decisionData = new RoutingDecisionData(
            decisionId,
            run.Id,
            activePolicy.PolicyVersionId,
            activePolicy.PolicyVersion,
            activePolicy.FeatureSchemaId,
            activePolicy.FeatureSchemaVersion,
            SerializeFeatureSnapshot(features),
            selectedCandidate.Id,
            selectedCandidate.CandidateKey,
            decision.Route,
            decision.ReasonCodes,
            now);

        var expectedVersion = run.Version;
        run.ApplyRoutingDecision(decisionId, decision.Route, now);
        var events = CreateEvents(run, decisionData, now);
        var outbox = events.Select(item => new OutboxMessage(
            idGenerator.NewId("obx"),
            "run",
            run.Id,
            item.EventType,
            item.EventVersion,
            item.PayloadJson,
            now,
            now)).ToArray();
        try
        {
            await routingRepository.CommitRoutingDecisionAsync(
                workItemId,
                request.WorkerId,
                now,
                new RoutingDecisionCommit(
                    activePolicy,
                    run,
                    expectedVersion,
                    decisionData,
                    candidateData,
                    events,
                    outbox),
                cancellationToken);
        }
        catch (RunTransitionConflictException)
        {
            var refreshed = await runRepository.GetRunAsync(request.RunId, cancellationToken);
            if (refreshed?.State is RunState.SimpleExecution or RunState.Planning)
            {
                return await ReplayAsync(workItemId, request, refreshed, now, cancellationToken);
            }

            throw;
        }

        return Map(decisionData, run);
    }

    private async Task<WorkerRoutingDecisionResponseV1> ReplayAsync(
        string workItemId,
        WorkerRoutingDecisionRequestV1 request,
        RunExecution run,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (request.ExpectedRunVersion != run.Version
            && request.ExpectedRunVersion != run.Version - 1)
        {
            throw new RunTransitionConflictException("The Routing Decision replay does not match the current Run version.");
        }

        await runRepository.ValidateRunWorkLeaseAsync(
            workItemId,
            request.WorkerId,
            request.RunId,
            now,
            cancellationToken);
        var decision = await routingRepository.GetActiveRoutingDecisionAsync(run.Id, cancellationToken);
        if (decision is null
            || !string.Equals(decision.Id, run.RoutingDecisionId, StringComparison.Ordinal)
            || decision.Route != run.Route)
        {
            throw new RunTransitionConflictException("The Run and persisted Routing Decision do not match.");
        }

        return Map(decision, run);
    }

    private static RoutingFeatureSnapshot CreateConservativeFeatures(string schemaVersion) => new(
        schemaVersion,
        [
            new RoutingFeature("task_count_score", 3, false, "extractor_unavailable"),
            new RoutingFeature("tool_dependency_score", 2, false, "extractor_unavailable"),
            new RoutingFeature("domain_breadth_score", 2, false, "extractor_unavailable"),
            new RoutingFeature("verification_score", 2, false, "extractor_unavailable"),
            new RoutingFeature("risk_score", 4, false, "extractor_unavailable"),
            new RoutingFeature("context_size_score", 2, false, "extractor_unavailable"),
        ]);

    private static IReadOnlyList<EligibleRoutingCandidate> CreateRouteCandidates() =>
        [
            EligibleRoutingCandidate.Create("route.simple.v1", RouteKind.Simple, 0, "Built-in simple route."),
            EligibleRoutingCandidate.Create("route.standard.v1", RouteKind.Standard, 0, "Built-in standard route."),
            EligibleRoutingCandidate.Create("route.complex.v1", RouteKind.Complex, 0, "Built-in complex route."),
        ];

    private static string SerializeFeatureSnapshot(RoutingFeatureSnapshot snapshot) =>
        JsonSerializer.Serialize(
            new FeatureSnapshotV1(
                1,
                snapshot.SchemaVersion,
                snapshot.Features.Select(item => new FeatureValueV1(
                    item.Name,
                    item.Value,
                    item.Observed,
                    item.MissingReason)).ToArray()),
            JsonOptions);

    private IReadOnlyList<RunEventRecord> CreateEvents(
        RunExecution run,
        RoutingDecisionData decision,
        DateTimeOffset now)
    {
        var decisionPayload = JsonSerializer.Serialize(
            new RoutingDecisionRecordedEventV1(
                run.Id,
                decision.Id,
                decision.PolicyVersion,
                decision.FeatureSchemaVersion,
                decision.ReasonCodes,
                now),
            JsonOptions);
        var routePayload = JsonSerializer.Serialize(
            new RunRouteSelectedEventV1(
                run.Id,
                decision.Id,
                FormatRoute(decision.Route),
                decision.ReasonCodes,
                FormatState(run.State),
                new RunBudgetV1(run.MaxRevisions),
                now),
            JsonOptions);
        return
        [
            new RunEventRecord(
                idGenerator.NewId("evt"), run.Id, 0, "routing.decision.recorded.v1", 1,
                decisionPayload, "public", now),
            new RunEventRecord(
                idGenerator.NewId("evt"), run.Id, 0, "run.route.selected.v1", 1,
                routePayload, "public", now),
        ];
    }

    private static WorkerRoutingDecisionResponseV1 Map(RoutingDecisionData decision, RunExecution run) => new(
        decision.Id,
        decision.PolicyVersion,
        decision.FeatureSchemaVersion,
        decision.SelectedCandidateKey,
        FormatRoute(decision.Route),
        decision.ReasonCodes,
        FormatState(run.State),
        run.Version);

    private static void Validate(string workItemId, WorkerRoutingDecisionRequestV1 request)
    {
        if (string.IsNullOrWhiteSpace(workItemId) || workItemId.Length > 40)
        {
            throw new ArgumentException("work_item_id is invalid.", nameof(workItemId));
        }

        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.WorkerId)
            || request.WorkerId.Length > 100
            || request.WorkerId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
        {
            throw new ArgumentException("worker_id is invalid.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.RunId) || request.ExpectedRunVersion < 0)
        {
            throw new ArgumentException("run_id and a non-negative expected_run_version are required.", nameof(request));
        }
    }

    private static string FormatRoute(RouteKind route) => route.ToString().ToLowerInvariant();

    private static string FormatState(RunState state) => state switch
    {
        RunState.SimpleExecution => "simple_execution",
        RunState.AwaitingApproval => "awaiting_approval",
        _ => state.ToString().ToLowerInvariant(),
    };

    private sealed record FeatureSnapshotV1(
        [property: JsonPropertyName("schema_version")] int SchemaVersion,
        [property: JsonPropertyName("feature_schema_version")] string FeatureSchemaVersion,
        [property: JsonPropertyName("features")] IReadOnlyList<FeatureValueV1> Features);

    private sealed record FeatureValueV1(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("value")] decimal Value,
        [property: JsonPropertyName("observed")] bool Observed,
        [property: JsonPropertyName("missing_reason")] string? MissingReason);

    private sealed record CandidateScoreV1(
        [property: JsonPropertyName("score")] decimal Score,
        [property: JsonPropertyName("rank")] int Rank);

    private sealed record RoutingDecisionRecordedEventV1(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("decision_id")] string DecisionId,
        [property: JsonPropertyName("policy_version")] string PolicyVersion,
        [property: JsonPropertyName("feature_schema_version")] string FeatureSchemaVersion,
        [property: JsonPropertyName("reason_codes")] IReadOnlyList<string> ReasonCodes,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt);

    private sealed record RunRouteSelectedEventV1(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("decision_id")] string DecisionId,
        [property: JsonPropertyName("route")] string Route,
        [property: JsonPropertyName("reason_codes")] IReadOnlyList<string> ReasonCodes,
        [property: JsonPropertyName("run_state")] string RunState,
        [property: JsonPropertyName("budget")] RunBudgetV1 Budget,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt);

    private sealed record RunBudgetV1(
        [property: JsonPropertyName("max_revisions")] int MaxRevisions);
}
