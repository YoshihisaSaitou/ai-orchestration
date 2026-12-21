using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Common;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed class PlanCommitService(
    IRunRepository runRepository,
    IPlanRepository planRepository,
    IClock clock,
    IEntityIdGenerator idGenerator)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static WorkerPlanTaskRequestV1 DirectTask() =>
        new("direct", "general", "Direct answer", "Answer the original user request.",
            [], [], ["Address the full request."], "low", 1);

    public static WorkerPlanCommitRequestV1 DirectPlan(string workerId, string runId, long version) =>
        new(workerId, runId, version, "task-plan-v1", [DirectTask()]);

    public async Task<WorkerPlanCommitResponseV1> CommitAsync(
        string workItemId,
        WorkerPlanCommitRequestV1 request,
        CancellationToken cancellationToken)
    {
        Validate(workItemId, request);
        var run = await runRepository.GetRunAsync(request.RunId, cancellationToken)
            ?? throw new ResourceNotFoundException("RUN_NOT_FOUND", "The Run was not found.");
        if (!run.UsePlanner)
        {
            request = DirectPlan(request.WorkerId, request.RunId, request.ExpectedRunVersion);
        }
        var canonical = CanonicalTaskPlan.Create(
            request.PlanSchemaVersion,
            request.Tasks.Select(Map));
        var canonicalJson = JsonSerializer.Serialize(
            new CanonicalPlanV1(
                canonical.SchemaVersion,
                canonical.Tasks.Select(task => new CanonicalTaskV1(
                    task.TaskKey,
                    task.Type,
                    task.Title,
                    task.Objective,
                    task.Dependencies,
                    task.RequiredCapabilities,
                    task.AcceptanceCriteria,
                    task.RiskLevel,
                    task.MaxAttempts)).ToArray()),
            JsonOptions);
        var contentHash = $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson))).ToLowerInvariant()}";
        var now = clock.UtcNow;
        if (run.State == RunState.Executing)
        {
            return await ReplayAsync(workItemId, request, run, contentHash, now, cancellationToken);
        }

        if (run.State != RunState.Planning || run.Version != request.ExpectedRunVersion)
        {
            throw new RunTransitionConflictException("The Run cannot accept a Plan from its current state or version.");
        }

        var planId = idGenerator.NewId("pln");
        var taskIds = canonical.Tasks.ToDictionary(
            task => task.TaskKey,
            _ => idGenerator.NewId("tsk"),
            StringComparer.Ordinal);
        var tasks = canonical.Tasks.Select((task, index) => new PlanTaskData(
            taskIds[task.TaskKey],
            planId,
            run.Id,
            run.ProjectId,
            task.TaskKey,
            task.Type,
            task.Title,
            task.Objective,
            JsonSerializer.Serialize(task.AcceptanceCriteria, JsonOptions),
            JsonSerializer.Serialize(task.RequiredCapabilities, JsonOptions),
            task.RiskLevel,
            task.Dependencies.Count == 0 ? "ready" : "pending",
            index + 1,
            0,
            task.MaxAttempts,
            now,
            now,
            0)).ToArray();
        var dependencies = canonical.Tasks
            .SelectMany(task => task.Dependencies.Select(dependency => new PlanDependencyData(
                planId,
                taskIds[task.TaskKey],
                taskIds[dependency])))
            .ToArray();
        var plan = new PlanData(planId, run.Id, canonical.SchemaVersion, contentHash, tasks.Length, now);
        var expectedVersion = run.Version;
        run.AcceptPlan(now);
        var events = CreateEvents(run, plan, tasks, dependencies, now);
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
            await planRepository.CommitPlanAsync(
                workItemId,
                request.WorkerId,
                now,
                new PlanCommit(run, expectedVersion, plan, tasks, dependencies, events, outbox),
                cancellationToken);
        }
        catch (RunTransitionConflictException)
        {
            var refreshed = await runRepository.GetRunAsync(request.RunId, cancellationToken);
            if (refreshed?.State == RunState.Executing)
            {
                return await ReplayAsync(workItemId, request, refreshed, contentHash, now, cancellationToken);
            }

            throw;
        }

        return Map(plan, tasks, dependencies, run);
    }

    private async Task<WorkerPlanCommitResponseV1> ReplayAsync(
        string workItemId,
        WorkerPlanCommitRequestV1 request,
        RunExecution run,
        string contentHash,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (request.ExpectedRunVersion != run.Version
            && request.ExpectedRunVersion != run.Version - 1)
        {
            throw new RunTransitionConflictException("The Plan replay does not match the current Run version.");
        }

        await runRepository.ValidateRunWorkLeaseAsync(
            workItemId,
            request.WorkerId,
            request.RunId,
            now,
            cancellationToken);
        var persisted = await planRepository.GetPlanAsync(run.Id, cancellationToken);
        if (persisted is null || !string.Equals(persisted.Plan.ContentHash, contentHash, StringComparison.Ordinal))
        {
            throw new RunTransitionConflictException("The persisted Plan does not match the replay request.");
        }

        return Map(persisted.Plan, persisted.Tasks, persisted.Dependencies, run);
    }

    private IReadOnlyList<RunEventRecord> CreateEvents(
        RunExecution run,
        PlanData plan,
        IReadOnlyList<PlanTaskData> tasks,
        IReadOnlyList<PlanDependencyData> dependencies,
        DateTimeOffset now)
    {
        var events = new List<RunEventRecord>(tasks.Count + 1);
        foreach (var task in tasks)
        {
            var dependencyIds = dependencies
                .Where(item => item.TaskId == task.Id)
                .Select(item => item.DependsOnTaskId)
                .Order(StringComparer.Ordinal)
                .ToArray();
            var payload = JsonSerializer.Serialize(
                new TaskCreatedEventV1(
                    run.Id,
                    plan.Id,
                    task.Id,
                    task.TaskKey,
                    task.Type,
                    task.RiskLevel,
                    task.State,
                    dependencyIds,
                    now),
                JsonOptions);
            events.Add(new RunEventRecord(
                idGenerator.NewId("evt"),
                run.Id,
                0,
                "task.created.v1",
                1,
                payload,
                "public",
                now));
        }

        var phasePayload = JsonSerializer.Serialize(
            new RunPlanPhaseChangedEventV1(run.Id, plan.Id, "executing", now),
            JsonOptions);
        events.Add(new RunEventRecord(
            idGenerator.NewId("evt"),
            run.Id,
            0,
            "run.phase.changed.v1",
            1,
            phasePayload,
            "public",
            now));
        return events;
    }

    private static WorkerPlanCommitResponseV1 Map(
        PlanData plan,
        IReadOnlyList<PlanTaskData> tasks,
        IReadOnlyList<PlanDependencyData> dependencies,
        RunExecution run) => new(
        plan.Id,
        plan.SchemaVersion,
        plan.ContentHash,
        "executing",
        run.Version,
        tasks.Select(task => new WorkerPlanTaskResponseV1(
            task.Id,
            task.TaskKey,
            task.State,
            dependencies
                .Where(item => item.TaskId == task.Id)
                .Select(item => item.DependsOnTaskId)
                .Order(StringComparer.Ordinal)
                .ToArray())).ToArray());

    private static TaskPlanItem Map(WorkerPlanTaskRequestV1 task)
    {
        if (task is null)
        {
            throw new DomainException("PLAN_SCHEMA_INVALID", "A Plan Task cannot be null.");
        }
        return new TaskPlanItem(
            task.TaskKey,
            task.Type,
            task.Title,
            task.Objective,
            task.Dependencies,
            task.RequiredCapabilities,
            task.AcceptanceCriteria,
            task.RiskLevel,
            task.MaxAttempts);
    }

    private static void Validate(string workItemId, WorkerPlanCommitRequestV1 request)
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

        if (request.Tasks is null)
        {
            throw new DomainException("PLAN_SCHEMA_INVALID", "Plan tasks are required.");
        }
    }

    private sealed record CanonicalPlanV1(
        [property: JsonPropertyName("plan_schema_version")] string PlanSchemaVersion,
        [property: JsonPropertyName("tasks")] IReadOnlyList<CanonicalTaskV1> Tasks);

    private sealed record CanonicalTaskV1(
        [property: JsonPropertyName("task_key")] string TaskKey,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("objective")] string Objective,
        [property: JsonPropertyName("dependencies")] IReadOnlyList<string> Dependencies,
        [property: JsonPropertyName("required_capabilities")] IReadOnlyList<string> RequiredCapabilities,
        [property: JsonPropertyName("acceptance_criteria")] IReadOnlyList<string> AcceptanceCriteria,
        [property: JsonPropertyName("risk_level")] string RiskLevel,
        [property: JsonPropertyName("max_attempts")] int MaxAttempts);

    private sealed record TaskCreatedEventV1(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("plan_id")] string PlanId,
        [property: JsonPropertyName("task_id")] string TaskId,
        [property: JsonPropertyName("task_key")] string TaskKey,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("risk_level")] string RiskLevel,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("dependencies")] IReadOnlyList<string> Dependencies,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt);

    private sealed record RunPlanPhaseChangedEventV1(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("plan_id")] string PlanId,
        [property: JsonPropertyName("phase")] string Phase,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt);
}
