using AiOrchestration.Domain.Common;
using AiOrchestration.Domain.Routing;

namespace AiOrchestration.Domain.Orchestration;

public enum RunState
{
    Accepted,
    Routing,
    SimpleExecution,
    Planning,
    Executing,
    Criticizing,
    Revising,
    Verifying,
    Judging,
    AwaitingApproval,
    Paused,
    Completed,
    Failed,
    Cancelled,
}

public sealed class RunExecution
{
    private RunExecution(
        string id,
        string projectId,
        string chatId,
        string chatBranchId,
        string requestMessageId,
        string? systemPromptVersionId,
        string reasoningMode,
        string configSnapshotId,
        string executionProfile,
        RunState state,
        RouteKind? route,
        string? routingDecisionId,
        string? completionReason,
        int revisionCount,
        int maxRevisions,
        DateTimeOffset? deadlineAt,
        DateTimeOffset? startedAt,
        DateTimeOffset? completedAt,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        long version)
    {
        Id = EntityIds.Require(id, "run", nameof(id));
        ProjectId = EntityIds.Require(projectId, "prj", nameof(projectId));
        ChatId = EntityIds.Require(chatId, "cht", nameof(chatId));
        ChatBranchId = EntityIds.Require(chatBranchId, "cbr", nameof(chatBranchId));
        RequestMessageId = EntityIds.Require(requestMessageId, "msg", nameof(requestMessageId));
        SystemPromptVersionId = systemPromptVersionId is null
            ? null
            : EntityIds.Require(systemPromptVersionId, "spv", nameof(systemPromptVersionId));
        ReasoningMode = ValidateReasoningMode(reasoningMode);
        ConfigSnapshotId = EntityIds.Require(configSnapshotId, "cfg", nameof(configSnapshotId));
        ExecutionProfile = ValidateExecutionProfile(executionProfile);
        State = state;
        Route = route;
        RoutingDecisionId = routingDecisionId is null
            ? null
            : EntityIds.Require(routingDecisionId, "rtd", nameof(routingDecisionId));
        CompletionReason = completionReason;
        RevisionCount = revisionCount >= 0 ? revisionCount : throw new ArgumentOutOfRangeException(nameof(revisionCount));
        MaxRevisions = maxRevisions >= 0 ? maxRevisions : throw new ArgumentOutOfRangeException(nameof(maxRevisions));
        DeadlineAt = deadlineAt;
        StartedAt = startedAt;
        CompletedAt = completedAt;
        CreatedAt = createdAt.ToUniversalTime();
        UpdatedAt = updatedAt.ToUniversalTime();
        Version = version >= 0 ? version : throw new ArgumentOutOfRangeException(nameof(version));
    }

    public string Id { get; }

    public string ProjectId { get; }

    public string ChatId { get; }

    public string ChatBranchId { get; }

    public string RequestMessageId { get; }

    public string? SystemPromptVersionId { get; }

    public string ReasoningMode { get; }

    public string ConfigSnapshotId { get; }

    public string ExecutionProfile { get; }

    public RunState State { get; private set; }

    public RouteKind? Route { get; private set; }

    public string? RoutingDecisionId { get; private set; }

    public string? CompletionReason { get; private set; }

    public int RevisionCount { get; private set; }

    public int MaxRevisions { get; }

    public DateTimeOffset? DeadlineAt { get; }

    public DateTimeOffset? StartedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public long Version { get; private set; }

    public bool UsePlanner { get; private init; } = true;
    public bool UseCritic { get; private init; } = true;
    public bool UseJudge { get; private init; } = true;

    public bool IsTerminal => State is RunState.Completed or RunState.Failed or RunState.Cancelled;

    public static RunExecution Create(
        string id,
        string projectId,
        string chatId,
        string chatBranchId,
        string requestMessageId,
        string? systemPromptVersionId,
        string reasoningMode,
        string configSnapshotId,
        string executionProfile,
        int maxRevisions,
        DateTimeOffset createdAt) => new(
            id,
            projectId,
            chatId,
            chatBranchId,
            requestMessageId,
            systemPromptVersionId,
            reasoningMode,
            configSnapshotId,
            executionProfile,
            RunState.Accepted,
            null,
            null,
            null,
            0,
            maxRevisions,
            null,
            null,
            null,
            createdAt,
            createdAt,
            0);

    public static RunExecution Restore(
        string id,
        string projectId,
        string chatId,
        string chatBranchId,
        string requestMessageId,
        string? systemPromptVersionId,
        string reasoningMode,
        string configSnapshotId,
        string executionProfile,
        RunState state,
        RouteKind? route,
        string? routingDecisionId,
        string? completionReason,
        int revisionCount,
        int maxRevisions,
        DateTimeOffset? deadlineAt,
        DateTimeOffset? startedAt,
        DateTimeOffset? completedAt,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt,
        long version,
        bool usePlanner = true,
        bool useCritic = true,
        bool useJudge = true) => new(
            id,
            projectId,
            chatId,
            chatBranchId,
            requestMessageId,
            systemPromptVersionId,
            reasoningMode,
            configSnapshotId,
            executionProfile,
            state,
            route,
            routingDecisionId,
            completionReason,
            revisionCount,
            maxRevisions,
            deadlineAt,
            startedAt,
            completedAt,
            createdAt,
            updatedAt,
            version) { UsePlanner = usePlanner, UseCritic = useCritic, UseJudge = useJudge };

    public void Cancel(DateTimeOffset cancelledAt)
    {
        if (IsTerminal)
        {
            throw new InvalidOperationException("A terminal Run cannot be cancelled.");
        }

        State = RunState.Cancelled;
        CompletionReason = "user_requested";
        CompletedAt = cancelledAt.ToUniversalTime();
        UpdatedAt = cancelledAt.ToUniversalTime();
        Version++;
    }

    public void StartRouting(DateTimeOffset startedAt)
    {
        if (State != RunState.Accepted)
        {
            throw new InvalidOperationException("Only an accepted Run can start routing.");
        }

        var timestamp = startedAt.ToUniversalTime();
        State = RunState.Routing;
        StartedAt = timestamp;
        UpdatedAt = timestamp;
        Version++;
    }

    public void ApplyRoutingDecision(string decisionId, RouteKind route, DateTimeOffset decidedAt)
    {
        if (State != RunState.Routing)
        {
            throw new InvalidOperationException("Only a routing Run can apply a Routing Decision.");
        }

        RoutingDecisionId = EntityIds.Require(decisionId, "rtd", nameof(decisionId));
        Route = route;
        State = route == RouteKind.Simple ? RunState.SimpleExecution : RunState.Planning;
        UpdatedAt = decidedAt.ToUniversalTime();
        Version++;
    }

    public void AcceptPlan(DateTimeOffset acceptedAt)
    {
        if (State != RunState.Planning)
        {
            throw new InvalidOperationException("Only a planning Run can accept a Task Plan.");
        }

        State = RunState.Executing;
        UpdatedAt = acceptedAt.ToUniversalTime();
        Version++;
    }

    public void FailPlanning(string completionReason, DateTimeOffset failedAt)
    {
        if (State != RunState.Planning)
        {
            throw new InvalidOperationException("Only a planning Run can fail from Planner generation.");
        }

        if (completionReason is not "planner_invalid_output"
            and not "planner_runtime_failed"
            and not "planner_reasoning_mode_unsupported")
        {
            throw new ArgumentException("The Planner failure reason is invalid.", nameof(completionReason));
        }

        var timestamp = failedAt.ToUniversalTime();
        State = RunState.Failed;
        CompletionReason = completionReason;
        CompletedAt = timestamp;
        UpdatedAt = timestamp;
        Version++;
    }

    public void StartVerificationWithoutCritic(DateTimeOffset now)
    {
        if (State != RunState.Executing || UseCritic)
        {
            throw new InvalidOperationException("This Run cannot skip Critic.");
        }

        State = RunState.Verifying;
        UpdatedAt = now.ToUniversalTime();
        Version++;
    }

    public void CompleteWithoutJudge(bool accepted, DateTimeOffset now)
    {
        if (State != RunState.Verifying || UseJudge)
        {
            throw new InvalidOperationException("This Run cannot skip Judge.");
        }

        State = accepted ? RunState.Completed : RunState.Failed;
        CompletionReason = accepted ? "judge_skipped" : "verification_failed";
        CompletedAt = UpdatedAt = now.ToUniversalTime();
        Version++;
    }

    public void StartCriticizing(DateTimeOffset startedAt)
    {
        if (State != RunState.Executing)
        {
            throw new InvalidOperationException("Only an executing Run can start criticizing.");
        }

        State = RunState.Criticizing;
        UpdatedAt = startedAt.ToUniversalTime();
        Version++;
    }

    public void FailTaskExecution(DateTimeOffset failedAt)
    {
        if (State != RunState.Executing)
        {
            throw new InvalidOperationException("Only an executing Run can fail from Task execution.");
        }

        var timestamp = failedAt.ToUniversalTime();
        State = RunState.Failed;
        CompletionReason = "task_attempts_exhausted";
        CompletedAt = timestamp;
        UpdatedAt = timestamp;
        Version++;
    }

    public void AcceptCritique(DateTimeOffset acceptedAt)
    {
        RequireCriticizing();
        State = RunState.Verifying;
        UpdatedAt = acceptedAt.ToUniversalTime();
        Version++;
    }

    public void RequireRevision(DateTimeOffset requiredAt)
    {
        RequireCriticizing();
        if (RevisionCount >= MaxRevisions)
        {
            throw new InvalidOperationException("The Run revision budget is exhausted.");
        }

        RevisionCount++;
        State = RunState.Revising;
        UpdatedAt = requiredAt.ToUniversalTime();
        Version++;
    }

    public void FailCritique(string completionReason, DateTimeOffset failedAt)
    {
        RequireCriticizing();
        if (completionReason is not "critic_rejected" and not "revision_limit_exhausted")
        {
            throw new ArgumentException("The Critic failure reason is invalid.", nameof(completionReason));
        }

        var timestamp = failedAt.ToUniversalTime();
        State = RunState.Failed;
        CompletionReason = completionReason;
        CompletedAt = timestamp;
        UpdatedAt = timestamp;
        Version++;
    }

    public void FailCriticGeneration(string completionReason, DateTimeOffset failedAt)
    {
        RequireCriticizing();
        if (completionReason is not "critic_context_too_large"
            and not "critic_invalid_output"
            and not "critic_runtime_failed")
        {
            throw new ArgumentException("The Critic generation failure reason is invalid.", nameof(completionReason));
        }

        var timestamp = failedAt.ToUniversalTime();
        State = RunState.Failed;
        CompletionReason = completionReason;
        CompletedAt = timestamp;
        UpdatedAt = timestamp;
        Version++;
    }

    public void CompleteVerification(DateTimeOffset verifiedAt)
    {
        if (State != RunState.Verifying)
        {
            throw new InvalidOperationException("Only a verifying Run can complete verification.");
        }

        State = RunState.Judging;
        UpdatedAt = verifiedAt.ToUniversalTime();
        Version++;
    }

    private void RequireCriticizing()
    {
        if (State != RunState.Criticizing)
        {
            throw new InvalidOperationException("Only a criticizing Run can apply a Critic result.");
        }
    }

    private static string ValidateReasoningMode(string value) => value switch
    {
        "model_default" or "enabled" or "disabled" => value,
        _ => throw new ArgumentException("Reasoning mode must be model_default, enabled, or disabled.", nameof(value)),
    };

    private static string ValidateExecutionProfile(string value) => value switch
    {
        "quality" or "balanced" or "speed" or "low_resource" => value,
        _ => throw new ArgumentException("Execution profile must be quality, balanced, speed, or low_resource.", nameof(value)),
    };
}

public sealed record ConfigSnapshot(
    string Id,
    string ProjectId,
    int SchemaVersion,
    string ConfigJson,
    string ConfigHash,
    string ApplicationBuild,
    DateTimeOffset CreatedAt);

public sealed record RunEventRecord(
    string Id,
    string RunId,
    long Sequence,
    string EventType,
    int EventVersion,
    string PayloadJson,
    string Classification,
    DateTimeOffset CreatedAt);

public sealed record OutboxMessage(
    string Id,
    string AggregateType,
    string AggregateId,
    string EventType,
    int EventVersion,
    string PayloadJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset AvailableAt);

public sealed record OutboxDispatchMessage(
    string Id,
    string AggregateType,
    string AggregateId,
    string EventType,
    int EventVersion,
    string PayloadJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset AvailableAt,
    int AttemptCount);

public sealed record WorkItem(
    string Id,
    string WorkType,
    string RunId,
    int Priority,
    string State,
    string PayloadJson,
    DateTimeOffset AvailableAt,
    int MaxAttempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record RunWorkLease(
    string WorkItemId,
    string WorkType,
    string RunId,
    string PayloadJson,
    int AttemptCount,
    int MaxAttempts,
    string WorkerId,
    DateTimeOffset LeaseExpiresAt,
    RunState RunState,
    long RunVersion,
    string? RoleModelsJson = null);

public sealed record RunStartTransaction(
    ConfigSnapshot ConfigSnapshot,
    RunExecution Run,
    RunEventRecord AcceptedEvent,
    OutboxMessage OutboxMessage,
    WorkItem WorkItem);
