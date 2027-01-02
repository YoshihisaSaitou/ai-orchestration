using System.Text.Json.Serialization;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Contracts.Conversations;

public sealed record CreateProjectRequestV1(string Name);

public sealed record ProjectResponseV1(string Id, string Name, DateTimeOffset CreatedAt);

public sealed record ChatWorkspaceV1(string StandaloneId, IReadOnlyList<ProjectResponseV1> Projects);

public sealed record ChatHistoryItemV1(string Id, string Title, string ProjectName, string? FolderName,
    string? ProjectId = null, string? FolderId = null, string? FolderPath = null, long Version = 0);

public sealed record ChatRunContextV1(string? RunId, string? State, long LastSequence,
    [property: JsonPropertyName("failure"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunFailureV1? Failure = null)
{
    public static ChatRunContextV1 Empty { get; } = new(null, null, 0);
}

public sealed record ChatHistoryPageV1(IReadOnlyList<ChatHistoryItemV1> Items, string? NextCursor,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatWorkspaceV1? Workspace = null);

public sealed record CreateChatRequestV1(string Title,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ChatFolderId = null);

public sealed record CreateChatFolderRequestV1(string Name, int SortOrder = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParentFolderId = null);

public sealed record UpdateChatFolderRequestV1(string Name, int SortOrder,
    string? ParentFolderId = null, bool ChangeParent = false);

public sealed record ChatMoveItemV1(string Id, long Version);
public sealed record MoveChatsRequestV1(string? ChatFolderId, IReadOnlyList<ChatMoveItemV1> Items);

public sealed record MoveChatRequestV1(
    [property: JsonPropertyName("chat_folder_id")] string? ChatFolderId);

public sealed record ChatFolderResponseV1(
    string Id,
    string ProjectId,
    string Name,
    int SortOrder,
    long Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, string? ParentFolderId = null);

public sealed record ChatFolderListResponseV1(IReadOnlyList<ChatFolderResponseV1> Items, bool SupportsHierarchy = false);

public sealed record CreateSystemPromptVersionRequestV1(string ContentArtifactId, string ContentHash);

public sealed record AppendMessageRequestV1(
    string Role,
    string Content,
    string Classification,
    IReadOnlyList<ImageAttachmentReferenceV1> Attachments)
{
    [JsonPropertyName("content_format")]
    public string ContentFormat { get; init; } = "markdown";

    [JsonPropertyName("system_prompt_version_id")]
    public string? SystemPromptVersionId { get; init; }

    [JsonPropertyName("reasoning_mode")]
    public string ReasoningMode { get; init; } = "model_default";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Rag.RagSelectionV1? Rag { get; init; }

    [JsonPropertyName("web_search"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WebSearch { get; init; }

    [JsonPropertyName("execution_profile")]
    public string ExecutionProfile { get; init; } = "balanced";

    [JsonPropertyName("role_overrides")]
    public IReadOnlyDictionary<string, string> RoleOverrides { get; init; } = new Dictionary<string, string>();

    [JsonPropertyName("client_request_id")]
    public string? ClientRequestId { get; init; }
}

public sealed record EditMessageRequestV1(
    [property: JsonPropertyName("replacement_content")] string ReplacementContent,
    IReadOnlyList<ImageAttachmentReferenceV1> Attachments)
{
    [JsonPropertyName("target_branch_id")]
    public string? TargetBranchId { get; init; }

    [JsonPropertyName("expected_message_id")]
    public string? ExpectedMessageId { get; init; }

    [JsonPropertyName("system_prompt_version_id")]
    public string? SystemPromptVersionId { get; init; }

    [JsonPropertyName("reasoning_mode")]
    public string ReasoningMode { get; init; } = "model_default";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Rag.RagSelectionV1? Rag { get; init; }

    [JsonPropertyName("web_search"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WebSearch { get; init; }

    [JsonPropertyName("execution_profile")]
    public string ExecutionProfile { get; init; } = "balanced";
}

public sealed record RegenerateMessageRequestV1
{
    [JsonPropertyName("target_branch_id")]
    public string? TargetBranchId { get; init; }

    [JsonPropertyName("expected_message_id")]
    public string? ExpectedMessageId { get; init; }

    [JsonPropertyName("system_prompt_version_id")]
    public string? SystemPromptVersionId { get; init; }

    [JsonPropertyName("reasoning_mode")]
    public string ReasoningMode { get; init; } = "model_default";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Rag.RagSelectionV1? Rag { get; init; }

    [JsonPropertyName("web_search"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WebSearch { get; init; }

    [JsonPropertyName("execution_profile")]
    public string ExecutionProfile { get; init; } = "balanced";
}

public sealed record ImageAttachmentReferenceV1(
    string Id,
    string ArtifactId,
    string MediaType,
    long SizeBytes,
    int Width,
    int Height,
    int FrameCount,
    string ContentHash);

public sealed record ChatBranchResponseV1(
    string Id,
    string? ParentBranchId,
    string? BranchPointMessageId,
    string Reason,
    DateTimeOffset CreatedAt);

public sealed record SystemPromptVersionResponseV1(
    string Id,
    int VersionNumber,
    string ContentArtifactId,
    string ContentHash,
    DateTimeOffset CreatedAt)
{
    public long? ChatVersion { get; init; }
}

public sealed record MessageActionRequestV1([property: JsonPropertyName("message_id")] string MessageId);
public sealed record MessageActionResultV1([property: JsonPropertyName("chat_id")] string ChatId, long Version);

public sealed record MessageGenerationV1(
    [property: JsonPropertyName("output_tokens")] int? OutputTokens,
    [property: JsonPropertyName("elapsed_ms")] double? ElapsedMs,
    [property: JsonPropertyName("finish_reason")] string? FinishReason)
{
    [JsonPropertyName("web_search_engine"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WebSearchEngine { get; init; }
}

public sealed record ChatMessageResponseV1(
    string Id,
    string BranchId,
    string? ParentMessageId,
    string? ReplacesMessageId,
    string Role,
    string Content,
    string Classification,
    DateTimeOffset CreatedAt,
    IReadOnlyList<ImageAttachmentReferenceV1> Attachments)
{
    public long? ChatVersion { get; init; }

    [JsonPropertyName("generation"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MessageGenerationV1? Generation { get; init; }
}

public sealed record ChatResponseV1(
    string Id,
    string ProjectId,
    string Title,
    string ActiveBranchId,
    string? CurrentSystemPromptVersionId,
    long Version,
    DateTimeOffset CreatedAt,
    IReadOnlyList<ChatBranchResponseV1> Branches,
    IReadOnlyList<SystemPromptVersionResponseV1> SystemPrompts,
    IReadOnlyList<ChatMessageResponseV1> ActiveConversation)
{
    [JsonPropertyName("chat_folder_id")]
    public string? ChatFolderId { get; init; }
}

public sealed record EditMessageResponseV1(string BranchId, string ReplacementMessageId, long ChatVersion);

public sealed record RegenerateMessageResponseV1(string BranchId, long ChatVersion);
