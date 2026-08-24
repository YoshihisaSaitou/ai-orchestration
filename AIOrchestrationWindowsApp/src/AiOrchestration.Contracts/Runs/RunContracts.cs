using System.Text.Json.Serialization;

namespace AiOrchestration.Contracts.Runs;

public sealed record RunAcceptedResponseV1(
    [property: JsonPropertyName("message_id")] string MessageId,
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("events_url")] string EventsUrl,
    [property: JsonPropertyName("branch_id")] string BranchId,
    [property: JsonPropertyName("chat_version")] long ChatVersion);

public sealed record RunSnapshotResponseV1(
    [property: JsonPropertyName("run_id")] string RunId,
    [property: JsonPropertyName("project_id")] string ProjectId,
    [property: JsonPropertyName("chat_id")] string ChatId,
    [property: JsonPropertyName("branch_id")] string BranchId,
    [property: JsonPropertyName("request_message_id")] string RequestMessageId,
    [property: JsonPropertyName("system_prompt_version_id")] string? SystemPromptVersionId,
    [property: JsonPropertyName("reasoning_mode")] string ReasoningMode,
    [property: JsonPropertyName("execution_profile")] string ExecutionProfile,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("completion_reason")] string? CompletionReason,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt,
    [property: JsonPropertyName("version")] long Version);

public sealed record RunEventV1(
    long Sequence,
    string EventType,
    string Data);
