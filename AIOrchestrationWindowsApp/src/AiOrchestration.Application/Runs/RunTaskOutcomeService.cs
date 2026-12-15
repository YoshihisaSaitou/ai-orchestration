using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed class RunTaskOutcomeService(
    IRunTaskOutcomeRepository repository,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<WorkerRunOutcomeResponseV1> CommitAsync(
        string workItemId,
        WorkerRunOutcomeRequestV1 request,
        CancellationToken cancellationToken)
    {
        Validate(workItemId, request);
        var snapshot = await repository.GetRunTaskOutcomeSnapshotAsync(
            workItemId,
            request.RunId,
            cancellationToken);

        if (snapshot.ExistingOutcome is not null)
        {
            if (!string.Equals(snapshot.ExistingOutcome.CommittedByWorkerId, request.WorkerId, StringComparison.Ordinal)
                || (request.ExpectedRunVersion != snapshot.Run.Version
                    && request.ExpectedRunVersion != snapshot.Run.Version - 1))
            {
                throw new RunOutcomeConflictException("RUN_OUTCOME_CONFLICT", "The persisted Run outcome does not match the replay request.");
            }

            return JsonSerializer.Deserialize<WorkerRunOutcomeResponseV1>(
                snapshot.ExistingOutcome.ResponseJson,
                JsonOptions) ?? throw new RunOutcomeConflictException("RUN_OUTCOME_CONFLICT", "The persisted Run outcome response is invalid.");
        }

        if (snapshot.Run.State != RunState.Executing || snapshot.Run.Version != request.ExpectedRunVersion)
        {
            throw new RunOutcomeConflictException("RUN_OUTCOME_CONFLICT", "The Run cannot fold Task outcomes from its current state or version.");
        }

        if (snapshot.Tasks.Count == 0
            || snapshot.Tasks.Any(task => task.State is "running" or "ready"))
        {
            throw new RunOutcomeConflictException("RUN_OUTCOME_NOT_READY", "The Run still has executable or running Tasks.");
        }

        return snapshot.Tasks.Any(task => task.State == "failed")
            ? await CommitFailureAsync(workItemId, request, snapshot, cancellationToken)
            : await CommitSuccessAsync(workItemId, request, snapshot, cancellationToken);
    }

    private async Task<WorkerRunOutcomeResponseV1> CommitSuccessAsync(
        string workItemId,
        WorkerRunOutcomeRequestV1 request,
        RunTaskOutcomeSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (snapshot.Tasks.Any(task => task.State != "succeeded"))
        {
            throw new RunOutcomeConflictException("RUN_OUTCOME_NOT_READY", "The Run has incomplete Tasks.");
        }

        var dependedOnIds = snapshot.Dependencies
            .Select(item => item.DependsOnTaskId)
            .ToHashSet(StringComparer.Ordinal);
        var sinks = snapshot.Tasks.Where(task => !dependedOnIds.Contains(task.Id)).ToArray();
        if (sinks.Length != 1)
        {
            throw new RunOutcomeConflictException("RUN_ANSWER_CANDIDATE_AMBIGUOUS", "The completed Plan must have exactly one terminal Task.");
        }

        var sourceTask = sinks[0];
        var sourceAttempt = snapshot.LatestAttempts.SingleOrDefault(item => item.TaskId == sourceTask.Id);
        if (sourceAttempt is null
            || sourceAttempt.State != "succeeded"
            || sourceAttempt.CompletionSchemaVersion != "task-generation-result-v1"
            || sourceAttempt.ResultCode != "MODEL_GENERATION_COMPLETED"
            || sourceAttempt.PublicOutput is null
            || sourceAttempt.PublicOutputHash is null)
        {
            throw new RunOutcomeConflictException("RUN_ANSWER_CANDIDATE_UNAVAILABLE", "The terminal Task has no valid public generation result.");
        }

        var now = clock.UtcNow;
        var expectedVersion = snapshot.Run.Version;
        if (snapshot.Run.UseCritic)
        {
            snapshot.Run.StartCriticizing(now);
        }
        else
        {
            snapshot.Run.StartVerificationWithoutCritic(now);
        }
        var phase = snapshot.Run.UseCritic ? "criticizing" : "verifying";
        var candidate = new AnswerCandidateData(
            idGenerator.NewId("ans"),
            snapshot.Run.Id,
            snapshot.Run.ProjectId,
            sourceTask.Id,
            sourceAttempt.Id,
            sourceAttempt.PublicOutputHash,
            "proposed",
            now);
        var hash = CreateHash(snapshot, "review_pending", sourceAttempt.Id);
        var response = new WorkerRunOutcomeResponseV1(
            phase,
            snapshot.Run.Version,
            "completed",
            hash,
            candidate.Id,
            candidate.PublicOutputHash);
        var outcome = CreateOutcome(workItemId, request, "review_pending", hash, candidate.Id, response, now);
        var reviewWork = new WorkItem(
            idGenerator.NewId("wrk"),
            snapshot.Run.UseCritic ? "run.review.v1" : "run.verify.v1",
            snapshot.Run.Id,
            0,
            "queued",
            JsonSerializer.Serialize(new { run_id = snapshot.Run.Id, answer_candidate_id = candidate.Id }, JsonOptions),
            now,
            3,
            now,
            now);
        var payloads = new[]
        {
            JsonSerializer.Serialize(new
            {
                run_id = snapshot.Run.Id,
                answer_candidate_id = candidate.Id,
                source_task_id = sourceTask.Id,
                source_attempt_id = sourceAttempt.Id,
                public_output_hash = candidate.PublicOutputHash,
                occurred_at = now,
            }, JsonOptions),
            JsonSerializer.Serialize(new { run_id = snapshot.Run.Id, phase, occurred_at = now }, JsonOptions),
        };
        var types = new[] { "answer.candidate.created.v1", "run.phase.changed.v1" };
        var events = CreateEvents(snapshot.Run.Id, types, payloads, now);
        var outbox = CreateOutbox(snapshot.Run.Id, types, payloads, now);
        return await CommitOrReplayAsync(
            workItemId,
            request,
            now,
            new RunTaskOutcomeCommit(expectedVersion, snapshot.Run, [], candidate, outcome, reviewWork, events, outbox),
            response,
            cancellationToken);
    }

    private async Task<WorkerRunOutcomeResponseV1> CommitFailureAsync(
        string workItemId,
        WorkerRunOutcomeRequestV1 request,
        RunTaskOutcomeSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (snapshot.Tasks.Any(task => task.State == "running"))
        {
            throw new RunOutcomeConflictException("RUN_OUTCOME_NOT_READY", "The Run still has a running Task.");
        }

        var now = clock.UtcNow;
        var expectedVersion = snapshot.Run.Version;
        var cancelled = snapshot.Tasks
            .Where(task => task.State is "pending" or "ready")
            .Select(task => task with { State = "cancelled", UpdatedAt = now, Version = task.Version + 1 })
            .ToArray();
        snapshot.Run.FailTaskExecution(now);
        var hash = CreateHash(snapshot, "failed", "TASK_ATTEMPTS_EXHAUSTED");
        var response = new WorkerRunOutcomeResponseV1(
            "failed",
            snapshot.Run.Version,
            "failed",
            hash,
            null,
            null);
        var outcome = CreateOutcome(workItemId, request, "failed", hash, null, response, now);
        var types = cancelled.Select(_ => "task.state.changed.v1").Append("run.failed.v1").ToArray();
        var payloads = cancelled.Select(task => JsonSerializer.Serialize(new
            {
                run_id = task.RunId,
                task_id = task.Id,
                task_key = task.TaskKey,
                state = "cancelled",
                attempt_id = (string?)null,
                attempt_number = (int?)null,
                occurred_at = now,
            }, JsonOptions))
            .Append(JsonSerializer.Serialize(new
            {
                run_id = snapshot.Run.Id,
                state = "failed",
                error_code = "TASK_ATTEMPTS_EXHAUSTED",
                occurred_at = now,
            }, JsonOptions))
            .ToArray();
        var events = CreateEvents(snapshot.Run.Id, types, payloads, now);
        var outbox = CreateOutbox(snapshot.Run.Id, types, payloads, now);
        return await CommitOrReplayAsync(
            workItemId,
            request,
            now,
            new RunTaskOutcomeCommit(expectedVersion, snapshot.Run, cancelled, null, outcome, null, events, outbox),
            response,
            cancellationToken);
    }

    private async Task<WorkerRunOutcomeResponseV1> CommitOrReplayAsync(
        string workItemId,
        WorkerRunOutcomeRequestV1 request,
        DateTimeOffset now,
        RunTaskOutcomeCommit commit,
        WorkerRunOutcomeResponseV1 response,
        CancellationToken cancellationToken)
    {
        try
        {
            await repository.CommitRunTaskOutcomeAsync(
                workItemId,
                request.WorkerId,
                now,
                commit,
                cancellationToken);
            return response;
        }
        catch (WorkLeaseLostException)
        {
            var replay = await repository.GetRunTaskOutcomeSnapshotAsync(workItemId, request.RunId, cancellationToken);
            if (replay.ExistingOutcome is not null
                && replay.ExistingOutcome.CommittedByWorkerId == request.WorkerId
                && replay.ExistingOutcome.OutcomeHash == response.OutcomeHash)
            {
                return JsonSerializer.Deserialize<WorkerRunOutcomeResponseV1>(
                    replay.ExistingOutcome.ResponseJson,
                    JsonOptions) ?? throw new RunOutcomeConflictException("RUN_OUTCOME_CONFLICT", "The persisted Run outcome response is invalid.");
            }

            throw;
        }
    }

    private RunTaskOutcomeData CreateOutcome(
        string workItemId,
        WorkerRunOutcomeRequestV1 request,
        string kind,
        string hash,
        string? candidateId,
        WorkerRunOutcomeResponseV1 response,
        DateTimeOffset now) => new(
            idGenerator.NewId("rto"),
            workItemId,
            request.RunId,
            request.WorkerId,
            request.OutcomeSchemaVersion,
            kind,
            hash,
            candidateId,
            JsonSerializer.Serialize(response, JsonOptions),
            now);

    private IReadOnlyList<RunEventRecord> CreateEvents(
        string runId,
        IReadOnlyList<string> types,
        IReadOnlyList<string> payloads,
        DateTimeOffset now) => types.Select((type, index) => new RunEventRecord(
            idGenerator.NewId("evt"), runId, 0, type, 1, payloads[index], "public", now)).ToArray();

    private IReadOnlyList<OutboxMessage> CreateOutbox(
        string runId,
        IReadOnlyList<string> types,
        IReadOnlyList<string> payloads,
        DateTimeOffset now) => types.Select((type, index) => new OutboxMessage(
            idGenerator.NewId("obx"), "run", runId, type, 1, payloads[index], now, now)).ToArray();

    private static string CreateHash(RunTaskOutcomeSnapshot snapshot, string kind, string authority) => Hash(new CanonicalOutcomeV1(
        "run-task-outcome-v1",
        snapshot.Run.Id,
        kind,
        authority,
        snapshot.Tasks.Select(task => new CanonicalTaskV1(
            task.Id,
            task.State,
            task.Version,
            snapshot.LatestAttempts.SingleOrDefault(attempt => attempt.TaskId == task.Id)?.Id,
            snapshot.LatestAttempts.SingleOrDefault(attempt => attempt.TaskId == task.Id)?.CompletionHash)).ToArray()));

    private static string Hash<T>(T value) =>
        $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions)))).ToLowerInvariant()}";

    private static void Validate(string workItemId, WorkerRunOutcomeRequestV1 request)
    {
        if (string.IsNullOrWhiteSpace(workItemId) || workItemId.Length > 40
            || string.IsNullOrWhiteSpace(request.RunId) || request.RunId.Length > 40
            || string.IsNullOrWhiteSpace(request.WorkerId) || request.WorkerId.Length > 100
            || request.WorkerId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_')
            || request.ExpectedRunVersion < 0
            || request.OutcomeSchemaVersion != "run-task-outcome-v1")
        {
            throw new ArgumentException("The Run outcome request is invalid.", nameof(request));
        }
    }

    private sealed record CanonicalOutcomeV1(
        [property: JsonPropertyName("outcome_schema_version")] string SchemaVersion,
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("outcome_kind")] string OutcomeKind,
        [property: JsonPropertyName("authority")] string Authority,
        [property: JsonPropertyName("tasks")] IReadOnlyList<CanonicalTaskV1> Tasks);

    private sealed record CanonicalTaskV1(
        [property: JsonPropertyName("task_id")] string TaskId,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("version")] long Version,
        [property: JsonPropertyName("attempt_id")] string? AttemptId,
        [property: JsonPropertyName("completion_hash")] string? CompletionHash);
}
