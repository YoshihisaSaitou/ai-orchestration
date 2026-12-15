using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed class VerifierService(
    IVerificationRepository repository,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] AllStatuses = ["verified", "contradicted", "unknown", "error", "not_run"];

    public async Task<WorkerVerifierContextResponseV1> GetContextAsync(
        string workItemId,
        WorkerVerifierContextRequestV1 request,
        CancellationToken cancellationToken)
    {
        ValidateEnvelope(workItemId, request.WorkerId, request.RunId, request.ExpectedRunVersion);
        if (request.ContextSchemaVersion != "verification-context-v1")
        {
            throw new ArgumentException("context_schema_version must be verification-context-v1.", nameof(request));
        }

        var snapshot = await repository.GetVerificationSnapshotAsync(workItemId, request.RunId, cancellationToken)
            ?? throw new VerificationConflictException("VERIFICATION_CONTEXT_CONFLICT", "The verification context is unavailable.");
        EnsureActiveContext(snapshot, request.WorkerId, request.ExpectedRunVersion, clock.UtcNow);
        return new WorkerVerifierContextResponseV1(
            "verification-context-v1",
            snapshot.Run.Id,
            snapshot.Run.Version,
            snapshot.Candidate.Id,
            snapshot.Candidate.PublicOutputHash,
            snapshot.Candidate.PublicOutput,
            snapshot.SourceReviewId);
    }

    public async Task<WorkerVerifierResultResponseV1> CommitAsync(
        string workItemId,
        WorkerVerifierResultRequestV1 request,
        CancellationToken cancellationToken)
    {
        var claims = ValidateAndCanonicalize(workItemId, request);
        var verificationHash = CreateHash(workItemId, request, claims);
        var snapshot = await repository.GetVerificationSnapshotAsync(workItemId, request.RunId, cancellationToken)
            ?? throw new VerificationConflictException("VERIFICATION_CONTEXT_CONFLICT", "The verification context is unavailable.");
        EnsureCandidate(snapshot, request, claims);
        if (snapshot.PersistedBatch is not null)
        {
            return Replay(snapshot, request, verificationHash);
        }

        EnsureActiveContext(snapshot, request.WorkerId, request.ExpectedRunVersion, clock.UtcNow);
        var now = clock.UtcNow;
        var expectedVersion = snapshot.Run.Version;
        if (snapshot.Run.UseJudge)
        {
            snapshot.Run.CompleteVerification(now);
        }
        else
        {
            if (claims[0] != DeterministicVerifierExecutor.Verify(snapshot.Candidate.PublicOutput))
            {
                throw new VerificationResultSchemaException("Verification does not match the candidate.");
            }
            snapshot.Run.CompleteWithoutJudge(claims[0].Status is "verified" or "not_run", now);
        }
        var phase = snapshot.Run.State.ToString().ToLowerInvariant();
        var batchId = idGenerator.NewId("vbt");
        var nextWork = snapshot.Run.UseJudge ? new WorkItem(
            idGenerator.NewId("wrk"),
            "run.judge.v1",
            snapshot.Run.Id,
            0,
            "queued",
            JsonSerializer.Serialize(new
            {
                run_id = snapshot.Run.Id,
                source_verification_batch_id = batchId,
                answer_candidate_id = snapshot.Candidate.Id,
            }, JsonOptions),
            now,
            3,
            now,
            now) : null;
        var counts = AllStatuses.ToDictionary(
            status => status,
            status => claims.Count(item => item.Status == status),
            StringComparer.Ordinal);
        var response = new WorkerVerifierResultResponseV1(
            batchId,
            verificationHash,
            phase,
            snapshot.Run.Version,
            "completed",
            nextWork?.Id,
            nextWork?.WorkType,
            counts);
        var batch = new VerificationBatchData(
            batchId,
            snapshot.Run.ProjectId,
            snapshot.Run.Id,
            workItemId,
            snapshot.Candidate.Id,
            snapshot.SourceReviewId,
            request.WorkerId,
            "verification-context-v1",
            "verification-result-v1",
            DeterministicVerifierExecutor.VerifierVersion,
            verificationHash,
            JsonSerializer.Serialize(response, JsonOptions),
            nextWork?.Id,
            now);
        var persistedClaims = claims.Select(item => new ClaimData(
            idGenerator.NewId("clm"),
            snapshot.Run.ProjectId,
            snapshot.Run.Id,
            snapshot.Candidate.SourceTaskId,
            snapshot.Candidate.Id,
            batchId,
            item.ClaimKey,
            item.ClaimText,
            item.ClaimType,
            now)).ToArray();
        var verifications = persistedClaims.Zip(claims, (claim, item) => new VerificationData(
            idGenerator.NewId("vrf"),
            batchId,
            claim.Id,
            item.Method,
            item.Status,
            item.Observed,
            now,
            request.VerifierVersion)).ToArray();
        var verificationPayload = JsonSerializer.Serialize(new
        {
            run_id = snapshot.Run.Id,
            verification_batch_id = batchId,
            answer_candidate_id = snapshot.Candidate.Id,
            status_counts = counts,
            occurred_at = now,
        }, JsonOptions);
        var phasePayload = JsonSerializer.Serialize(new
        {
            run_id = snapshot.Run.Id,
            phase,
            occurred_at = now,
        }, JsonOptions);
        var types = new[] { "verification.completed.v1", snapshot.Run.UseJudge ? "run.phase.changed.v1" : $"run.{phase}.v1" };
        var payloads = new[] { verificationPayload, phasePayload };
        var events = types.Select((type, index) => new RunEventRecord(
            idGenerator.NewId("evt"), snapshot.Run.Id, 0, type, 1, payloads[index], "public", now)).ToArray();
        var outbox = types.Select((type, index) => new OutboxMessage(
            idGenerator.NewId("obx"), "run", snapshot.Run.Id, type, 1, payloads[index], now, now)).ToArray();

        try
        {
            await repository.CommitVerificationAsync(new VerificationCommit(
                snapshot.Run,
                expectedVersion,
                workItemId,
                request.WorkerId,
                snapshot.Candidate.Id,
                snapshot.Candidate.PublicOutputHash,
                snapshot.SourceReviewId,
                batch,
                persistedClaims,
                verifications,
                nextWork,
                events,
                outbox,
                now), cancellationToken);
            return response;
        }
        catch (WorkLeaseLostException)
        {
            var replay = await repository.GetVerificationSnapshotAsync(workItemId, request.RunId, cancellationToken);
            if (replay?.PersistedBatch is not null)
            {
                return Replay(replay, request, verificationHash);
            }
            throw;
        }
    }

    private static IReadOnlyList<WorkerVerificationClaimV1> ValidateAndCanonicalize(
        string workItemId,
        WorkerVerifierResultRequestV1 request)
    {
        ValidateEnvelope(workItemId, request.WorkerId, request.RunId, request.ExpectedRunVersion);
        if (!IsEntityId(request.AnswerCandidateId, "ans")
            || !IsHash(request.AnswerCandidateOutputHash)
            || request.ResultSchemaVersion != "verification-result-v1"
            || request.VerifierVersion != DeterministicVerifierExecutor.VerifierVersion
            || request.Claims is null
            || request.Claims.Count != 1)
        {
            throw new VerificationResultSchemaException("The verification result envelope is invalid.");
        }

        var claim = request.Claims[0];
        if (claim.ClaimKey != "candidate"
            || claim.ClaimText.Length is < 1 or > 32768
            || string.IsNullOrWhiteSpace(claim.ClaimText)
            || claim.Observed is not null && (claim.Observed.Length is < 1 or > 1000 || string.IsNullOrWhiteSpace(claim.Observed))
            || !IsAllowedCombination(claim))
        {
            throw new VerificationResultSchemaException("The verification claim is invalid.");
        }
        return [claim];
    }

    private static bool IsAllowedCombination(WorkerVerificationClaimV1 claim) =>
        claim switch
        {
            { ClaimType: "arithmetic", Method: "decimal-arithmetic-v1", Status: "verified" or "contradicted" or "error", Observed: not null } => true,
            { ClaimType: "json", Method: "json-syntax-v1", Status: "verified" or "contradicted", Observed: not null } => true,
            { ClaimType: "text", Method: "unsupported-v1", Status: "not_run", Observed: null } => true,
            _ => false,
        };

    private static void EnsureCandidate(
        VerificationSnapshot snapshot,
        WorkerVerifierResultRequestV1 request,
        IReadOnlyList<WorkerVerificationClaimV1> claims)
    {
        if (snapshot.Candidate.Id != request.AnswerCandidateId
            || snapshot.Candidate.PublicOutputHash != request.AnswerCandidateOutputHash
            || claims[0].ClaimText != snapshot.Candidate.PublicOutput)
        {
            throw new VerificationConflictException("VERIFICATION_CONTEXT_CONFLICT", "The answer candidate identity, hash, or claim text changed.");
        }
    }

    private static void EnsureActiveContext(
        VerificationSnapshot snapshot,
        string workerId,
        long expectedRunVersion,
        DateTimeOffset now)
    {
        if (snapshot.WorkType != "run.verify.v1"
            || snapshot.WorkState != "running"
            || snapshot.LeaseOwner != workerId
            || snapshot.LeaseExpiresAt is null
            || snapshot.LeaseExpiresAt <= now)
        {
            throw new WorkLeaseLostException("The Verify work Lease is missing, expired, terminal, or owned by another Worker.");
        }
        if (snapshot.Run.State != RunState.Verifying
            || snapshot.Run.Version != expectedRunVersion
            || (snapshot.Run.UseCritic ? snapshot.SourceReviewDecision != "accepted" : snapshot.SourceReviewId is not null))
        {
            throw new VerificationConflictException("VERIFICATION_CONTEXT_CONFLICT", "The Run cannot accept a verification result from its current context.");
        }
    }

    private static WorkerVerifierResultResponseV1 Replay(
        VerificationSnapshot snapshot,
        WorkerVerifierResultRequestV1 request,
        string verificationHash)
    {
        var persisted = snapshot.PersistedBatch!;
        if (persisted.VerificationHash != verificationHash
            || persisted.AnswerCandidateId != request.AnswerCandidateId
            || persisted.CommittedByWorkerId != request.WorkerId
            || request.ExpectedRunVersion != snapshot.Run.Version
                && request.ExpectedRunVersion != snapshot.Run.Version - 1)
        {
            throw new VerificationConflictException("VERIFICATION_RESULT_CONFLICT", "The persisted verification does not match the replay request.");
        }
        return JsonSerializer.Deserialize<WorkerVerifierResultResponseV1>(persisted.ResponseJson, JsonOptions)
            ?? throw new VerificationConflictException("VERIFICATION_RESULT_CONFLICT", "The persisted verification response is invalid.");
    }

    private static string CreateHash(
        string workItemId,
        WorkerVerifierResultRequestV1 request,
        IReadOnlyList<WorkerVerificationClaimV1> claims)
    {
        var canonical = JsonSerializer.Serialize(new CanonicalVerification(
            "verification-result-v1",
            workItemId,
            request.RunId,
            request.AnswerCandidateId,
            request.AnswerCandidateOutputHash,
            request.VerifierVersion,
            claims), JsonOptions);
        return $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
    }

    private static void ValidateEnvelope(string workItemId, string workerId, string runId, long version)
    {
        if (!IsEntityId(workItemId, "wrk") || !IsCode(workerId) || !IsEntityId(runId, "run") || version < 0)
        {
            throw new ArgumentException("The Verify work, Worker, Run, or version is invalid.");
        }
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

    private sealed record CanonicalVerification(
        [property: JsonPropertyName("schema_version")] string SchemaVersion,
        [property: JsonPropertyName("work_item_id")] string WorkItemId,
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("answer_candidate_id")] string AnswerCandidateId,
        [property: JsonPropertyName("answer_candidate_output_hash")] string AnswerCandidateOutputHash,
        [property: JsonPropertyName("verifier_version")] string VerifierVersion,
        [property: JsonPropertyName("claims")] IReadOnlyList<WorkerVerificationClaimV1> Claims);
}
