using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed class CriticReviewService(
    ICriticReviewRepository repository,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] Categories = ["requirement", "factual", "logical", "format", "safety"];
    private static readonly string[] Severities = ["info", "warning", "blocking", "critical"];
    private static readonly IReadOnlyDictionary<string, string> GenerationFailureReasons =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CRITIC_CONTEXT_TOO_LARGE"] = "critic_context_too_large",
            ["CRITIC_INVALID_OUTPUT"] = "critic_invalid_output",
            ["CRITIC_RUNTIME_FAILED"] = "critic_runtime_failed",
        };

    public async Task<WorkerCriticContextResponseV1> GetContextAsync(
        string workItemId,
        WorkerCriticContextRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateContextRequest(workItemId, request);
        var snapshot = await repository.GetCriticReviewSnapshotAsync(workItemId, request.RunId, cancellationToken)
            ?? throw new CriticReviewConflictException("CRITIC_CONTEXT_CONFLICT", "The Critic review context is unavailable.");
        EnsureActiveContext(snapshot, request.WorkerId, request.ExpectedRunVersion, clock.UtcNow);
        return new WorkerCriticContextResponseV1(
            "critic-context-v1",
            snapshot.Run.Id,
            snapshot.Run.Version,
            snapshot.Candidate.Id,
            snapshot.Candidate.PublicOutputHash,
            snapshot.RequestText,
            snapshot.Candidate.PublicOutput,
            snapshot.Requirements.Select(item => new WorkerCriticRequirementV1(
                item.TaskKey,
                item.Objective,
                item.AcceptanceCriteria)).ToArray(),
            snapshot.Run.RevisionCount,
            snapshot.Run.MaxRevisions);
    }

    public async Task<WorkerCriticResultResponseV1> CommitAsync(
        string workItemId,
        WorkerCriticResultRequestV1 request,
        CancellationToken cancellationToken)
    {
        request.GenerationModel?.Validate();
        var findings = ValidateAndCanonicalize(workItemId, request);
        var snapshot = await repository.GetCriticReviewSnapshotAsync(workItemId, request.RunId, cancellationToken)
            ?? throw new CriticReviewConflictException("CRITIC_CONTEXT_CONFLICT", "The Critic review context is unavailable.");
        EnsureCandidate(snapshot, request);
        var findingsJson = JsonSerializer.Serialize(findings, JsonOptions);
        var reviewHash = CreateHash(workItemId, request, findings);

        if (snapshot.PersistedReview is not null)
        {
            return Replay(snapshot, request, reviewHash);
        }

        EnsureActiveContext(snapshot, request.WorkerId, request.ExpectedRunVersion, clock.UtcNow);
        var now = clock.UtcNow;
        var expectedVersion = snapshot.Run.Version;
        string? nextWorkType = null;
        switch (request.Decision)
        {
            case "accepted":
                snapshot.Run.AcceptCritique(now);
                nextWorkType = "run.verify.v1";
                break;
            case "revision_required" when snapshot.Run.RevisionCount < snapshot.Run.MaxRevisions:
                snapshot.Run.RequireRevision(now);
                nextWorkType = "run.revision.v1";
                break;
            case "revision_required":
                snapshot.Run.FailCritique("revision_limit_exhausted", now);
                break;
            case "rejected":
                snapshot.Run.FailCritique("critic_rejected", now);
                break;
            default:
                throw new CriticResultSchemaException("The Critic decision is invalid.");
        }

        var reviewId = idGenerator.NewId("crv");
        WorkItem? nextWork = null;
        if (nextWorkType is not null)
        {
            nextWork = new WorkItem(
                idGenerator.NewId("wrk"),
                nextWorkType,
                snapshot.Run.Id,
                0,
                "queued",
                JsonSerializer.Serialize(new
                {
                    run_id = snapshot.Run.Id,
                    source_review_id = reviewId,
                    answer_candidate_id = snapshot.Candidate.Id,
                }, JsonOptions),
                now,
                3,
                now,
                now);
        }

        var response = new WorkerCriticResultResponseV1(
            reviewId,
            reviewHash,
            request.Decision,
            FormatState(snapshot.Run.State),
            snapshot.Run.Version,
            snapshot.Run.RevisionCount,
            "completed",
            nextWork?.Id,
            nextWork?.WorkType,
            snapshot.Run.CompletionReason);
        var responseJson = JsonSerializer.Serialize(response, JsonOptions);
        var review = new CriticReviewData(
            reviewId,
            snapshot.Run.ProjectId,
            snapshot.Run.Id,
            workItemId,
            snapshot.Candidate.Id,
            request.WorkerId,
            "critic-result-v1",
            request.Decision,
            findingsJson,
            reviewHash,
            responseJson,
            nextWork?.Id,
            now);

        var blockingCount = findings.Count(item => item.Severity == "blocking");
        var criticalCount = findings.Count(item => item.Severity == "critical");
        var firstPayload = JsonSerializer.Serialize(new
        {
            run_id = snapshot.Run.Id,
            review_id = reviewId,
            answer_candidate_id = snapshot.Candidate.Id,
            decision = request.Decision,
            finding_count = findings.Count,
            blocking_count = blockingCount,
            critical_count = criticalCount,
            occurred_at = now,
        }, JsonOptions);
        var terminal = snapshot.Run.State == RunState.Failed;
        var secondType = terminal ? "run.failed.v1" : "run.phase.changed.v1";
        var secondPayload = terminal
            ? JsonSerializer.Serialize(new
            {
                run_id = snapshot.Run.Id,
                state = "failed",
                error_code = snapshot.Run.CompletionReason?.ToUpperInvariant(),
                generation_model = request.GenerationModel,
                occurred_at = now,
            }, JsonOptions)
            : JsonSerializer.Serialize(new
            {
                run_id = snapshot.Run.Id,
                phase = FormatState(snapshot.Run.State),
                occurred_at = now,
            }, JsonOptions);
        var eventTypes = new[] { "critic.review.recorded.v1", secondType };
        var payloads = new[] { firstPayload, secondPayload };
        var events = eventTypes.Select((type, index) => new RunEventRecord(
            idGenerator.NewId("evt"),
            snapshot.Run.Id,
            0,
            type,
            1,
            payloads[index],
            "public",
            now)).ToArray();
        var outbox = eventTypes.Select((type, index) => new OutboxMessage(
            idGenerator.NewId("obx"),
            "run",
            snapshot.Run.Id,
            type,
            1,
            payloads[index],
            now,
            now)).ToArray();
        var commit = new CriticReviewCommit(
            snapshot.Run,
            expectedVersion,
            workItemId,
            request.WorkerId,
            snapshot.Candidate.Id,
            snapshot.Candidate.PublicOutputHash,
            review,
            nextWork,
            events,
            outbox,
            now);
        try
        {
            await repository.CommitCriticReviewAsync(commit, cancellationToken);
            return response;
        }
        catch (WorkLeaseLostException)
        {
            var replay = await repository.GetCriticReviewSnapshotAsync(workItemId, request.RunId, cancellationToken);
            if (replay?.PersistedReview is not null)
            {
                return Replay(replay, request, reviewHash);
            }
            throw;
        }
    }

    public async Task<WorkerCriticFailureResponseV1> FailGenerationAsync(
        string workItemId,
        WorkerCriticFailureRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateWorkAndRun(workItemId, request.WorkerId, request.RunId, request.ExpectedRunVersion);
        if (!string.Equals(request.ResultSchemaVersion, "critic-generation-result-v1", StringComparison.Ordinal))
        {
            throw new ArgumentException("result_schema_version must be critic-generation-result-v1.", nameof(request));
        }
        request.GenerationModel?.Validate();
        if (!GenerationFailureReasons.TryGetValue(request.ErrorCode, out var completionReason))
        {
            throw new ArgumentException("error_code is not an allowed Critic generation failure code.", nameof(request));
        }

        var snapshot = await repository.GetCriticReviewSnapshotAsync(workItemId, request.RunId, cancellationToken)
            ?? throw new CriticReviewConflictException(
                "CRITIC_GENERATION_RESULT_CONFLICT",
                "The Critic generation failure context is unavailable.");
        if (snapshot.Run.State == RunState.Failed)
        {
            return ReplayGenerationFailure(snapshot, request, completionReason);
        }

        EnsureActiveContext(snapshot, request.WorkerId, request.ExpectedRunVersion, clock.UtcNow);
        var now = clock.UtcNow;
        var expectedVersion = snapshot.Run.Version;
        snapshot.Run.FailCriticGeneration(completionReason, now);
        var payload = JsonSerializer.Serialize(new
        {
            run_id = snapshot.Run.Id,
            state = "failed",
            error_code = request.ErrorCode,
            generation_model = request.GenerationModel,
            occurred_at = now,
        }, JsonOptions);
        var runEvent = new RunEventRecord(
            idGenerator.NewId("evt"),
            snapshot.Run.Id,
            0,
            "run.failed.v1",
            1,
            payload,
            "public",
            now);
        var outbox = new OutboxMessage(
            idGenerator.NewId("obx"),
            "run",
            snapshot.Run.Id,
            runEvent.EventType,
            runEvent.EventVersion,
            payload,
            now,
            now);
        var commit = new CriticGenerationFailureCommit(
            snapshot.Run,
            expectedVersion,
            workItemId,
            request.WorkerId,
            request.ErrorCode,
            runEvent,
            outbox,
            now);
        try
        {
            await repository.CommitCriticGenerationFailureAsync(commit, cancellationToken);
        }
        catch (WorkLeaseLostException)
        {
            var replay = await repository.GetCriticReviewSnapshotAsync(workItemId, request.RunId, cancellationToken);
            if (replay?.Run.State == RunState.Failed)
            {
                return ReplayGenerationFailure(replay, request, completionReason);
            }
            throw;
        }

        return GenerationFailureResponse(snapshot.Run, request.ErrorCode);
    }

    private static void EnsureActiveContext(
        CriticReviewSnapshot snapshot,
        string workerId,
        long expectedRunVersion,
        DateTimeOffset now)
    {
        if (snapshot.WorkType != "run.review.v1"
            || snapshot.WorkState != "running"
            || snapshot.LeaseOwner != workerId
            || snapshot.LeaseExpiresAt is null
            || snapshot.LeaseExpiresAt <= now)
        {
            throw new WorkLeaseLostException("The Critic review Lease is missing, expired, terminal, or owned by another Worker.");
        }

        if (snapshot.Run.State != RunState.Criticizing || snapshot.Run.Version != expectedRunVersion)
        {
            throw new CriticReviewConflictException("CRITIC_CONTEXT_CONFLICT", "The Run cannot accept a Critic result from its current state or version.");
        }
    }

    private static void EnsureCandidate(CriticReviewSnapshot snapshot, WorkerCriticResultRequestV1 request)
    {
        if (snapshot.Candidate.Id != request.AnswerCandidateId
            || snapshot.Candidate.PublicOutputHash != request.AnswerCandidateOutputHash)
        {
            throw new CriticReviewConflictException("CRITIC_CONTEXT_CONFLICT", "The answer candidate identity or output hash changed.");
        }
    }

    private static WorkerCriticResultResponseV1 Replay(
        CriticReviewSnapshot snapshot,
        WorkerCriticResultRequestV1 request,
        string reviewHash)
    {
        var persisted = snapshot.PersistedReview!;
        var response = JsonSerializer.Deserialize<WorkerCriticResultResponseV1>(persisted.ResponseJson, JsonOptions)
            ?? throw new CriticReviewConflictException("CRITIC_REVIEW_CONFLICT", "The persisted Critic response is invalid.");
        if (persisted.ReviewHash != reviewHash
            || persisted.AnswerCandidateId != request.AnswerCandidateId
            || !string.Equals(persisted.CommittedByWorkerId, request.WorkerId, StringComparison.Ordinal)
            || request.ExpectedRunVersion != snapshot.Run.Version
                && request.ExpectedRunVersion != snapshot.Run.Version - 1)
        {
            throw new CriticReviewConflictException("CRITIC_REVIEW_CONFLICT", "The persisted Critic review does not match the replay request.");
        }
        return response;
    }

    private static WorkerCriticFailureResponseV1 ReplayGenerationFailure(
        CriticReviewSnapshot snapshot,
        WorkerCriticFailureRequestV1 request,
        string completionReason)
    {
        if (!string.Equals(snapshot.Run.CompletionReason, completionReason, StringComparison.Ordinal)
            || request.ExpectedRunVersion != snapshot.Run.Version
                && request.ExpectedRunVersion != snapshot.Run.Version - 1)
        {
            throw new CriticReviewConflictException(
                "CRITIC_GENERATION_RESULT_CONFLICT",
                "The persisted Critic generation failure does not match the replay request.");
        }

        return GenerationFailureResponse(snapshot.Run, request.ErrorCode);
    }

    private static WorkerCriticFailureResponseV1 GenerationFailureResponse(
        RunExecution run,
        string errorCode) =>
        new("failed", run.Version, "failed", errorCode);

    internal static bool IsValidGeneratedResult(
        string workItemId,
        WorkerCriticResultRequestV1 request)
    {
        try
        {
            ValidateAndCanonicalize(workItemId, request);
            return true;
        }
        catch (Exception exception) when (exception is CriticResultSchemaException or ArgumentException)
        {
            return false;
        }
    }

    private static IReadOnlyList<WorkerCriticFindingV1> ValidateAndCanonicalize(
        string workItemId,
        WorkerCriticResultRequestV1 request)
    {
        ValidateWorkAndRun(workItemId, request.WorkerId, request.RunId, request.ExpectedRunVersion);
        if (!IsEntityId(request.AnswerCandidateId, "ans")
            || !IsHash(request.AnswerCandidateOutputHash)
            || request.ResultSchemaVersion != "critic-result-v1"
            || request.Decision is not "accepted" and not "revision_required" and not "rejected"
            || request.Findings is null
            || request.Findings.Count is < 1 or > 16)
        {
            throw new CriticResultSchemaException("The Critic result envelope is invalid.");
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var finding in request.Findings)
        {
            if (!IsCode(finding.FindingKey)
                || !keys.Add(finding.FindingKey)
                || !Categories.Contains(finding.Category, StringComparer.Ordinal)
                || !Severities.Contains(finding.Severity, StringComparer.Ordinal)
                || !IsCode(finding.Code)
                || finding.RevisionInstruction is not null
                    && (finding.RevisionInstruction.Length is < 1 or > 1000
                        || string.IsNullOrWhiteSpace(finding.RevisionInstruction)))
            {
                throw new CriticResultSchemaException("A Critic finding is invalid.");
            }
        }

        var blocking = request.Findings.Where(item => item.Severity == "blocking").ToArray();
        var criticalSafety = request.Findings.Where(item => item.Severity == "critical" && item.Category == "safety").ToArray();
        var anyCritical = request.Findings.Any(item => item.Severity == "critical");
        if (request.Decision == "accepted" && (blocking.Length != 0 || anyCritical)
            || request.Decision == "revision_required"
                && (blocking.Length == 0 || anyCritical || blocking.Any(item => item.RevisionInstruction is null))
            || request.Decision == "rejected" && criticalSafety.Length == 0)
        {
            throw new CriticResultSchemaException("The Critic decision does not match its findings.");
        }

        return request.Findings.OrderBy(item => item.FindingKey, StringComparer.Ordinal).ToArray();
    }

    private static void ValidateContextRequest(string workItemId, WorkerCriticContextRequestV1 request)
    {
        ValidateWorkAndRun(workItemId, request.WorkerId, request.RunId, request.ExpectedRunVersion);
        if (request.ContextSchemaVersion != "critic-context-v1")
        {
            throw new ArgumentException("context_schema_version must be critic-context-v1.", nameof(request));
        }
    }

    private static void ValidateWorkAndRun(string workItemId, string workerId, string runId, long version)
    {
        if (!IsEntityId(workItemId, "wrk") || !IsCode(workerId) || !IsEntityId(runId, "run") || version < 0)
        {
            throw new ArgumentException("The Critic work, Worker, Run, or version is invalid.");
        }
    }

    private static string CreateHash(
        string workItemId,
        WorkerCriticResultRequestV1 request,
        IReadOnlyList<WorkerCriticFindingV1> findings)
    {
        var canonical = JsonSerializer.Serialize(new CanonicalCriticReview(
            "critic-result-v1",
            workItemId,
            request.RunId,
            request.AnswerCandidateId,
            request.AnswerCandidateOutputHash,
            request.Decision,
            findings), JsonOptions);
        return $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
    }

    private static bool IsEntityId(string? value, string prefix) => value is not null
        && value.Length is >= 5 and <= 40
        && value.StartsWith(prefix + "_", StringComparison.Ordinal);

    private static bool IsHash(string? value) => value is not null
        && value.Length == 71
        && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.AsSpan(7).IndexOfAnyExcept("0123456789abcdef") < 0;

    private static bool IsCode(string? value) => value is not null
        && value.Length is >= 1 and <= 100
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static string FormatState(RunState state) => state switch
    {
        RunState.SimpleExecution => "simple_execution",
        RunState.AwaitingApproval => "awaiting_approval",
        _ => state.ToString().ToLowerInvariant(),
    };

    private sealed record CanonicalCriticReview(
        [property: JsonPropertyName("schema_version")] string SchemaVersion,
        [property: JsonPropertyName("work_item_id")] string WorkItemId,
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("answer_candidate_id")] string AnswerCandidateId,
        [property: JsonPropertyName("answer_candidate_output_hash")] string AnswerCandidateOutputHash,
        [property: JsonPropertyName("decision")] string Decision,
        [property: JsonPropertyName("findings")] IReadOnlyList<WorkerCriticFindingV1> Findings);
}
