using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Conversations;
using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Projects;

namespace AiOrchestration.Application.Conversations;

public sealed class ConversationService(
    IConversationRepository repository,
    IClock clock,
    IEntityIdGenerator idGenerator,
    Rag.IRagSearch? ragSearch = null,
    Rag.IWebSearch? webSearch = null)
{
    private const int DefaultMaxRevisions = 2;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string ApplicationBuild =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";

    public async Task<ProjectResponseV1> CreateProjectAsync(
        CreateProjectRequestV1 request,
        CancellationToken cancellationToken)
    {
        var project = Project.Create(idGenerator.NewId("prj"), request.Name, clock.UtcNow);
        await repository.AddProjectAsync(project, cancellationToken);
        return new ProjectResponseV1(project.Id, project.Name, project.CreatedAt);
    }

    public async Task<ChatResponseV1> CreateChatAsync(
        string projectId,
        CreateChatRequestV1 request,
        CancellationToken cancellationToken)
    {
        _ = await repository.GetProjectAsync(projectId, cancellationToken)
            ?? throw new ResourceNotFoundException("PROJECT_NOT_FOUND", "The project was not found.");
        if (request.ChatFolderId is not null)
            _ = await repository.GetChatFolderAsync(projectId, request.ChatFolderId, cancellationToken)
                ?? throw new ResourceNotFoundException("CHAT_FOLDER_NOT_FOUND", "保存先のフォルダーが見つかりません。");
        var chat = ChatConversation.Create(
            idGenerator.NewId("cht"),
            projectId,
            request.Title,
            idGenerator.NewId("cbr"),
            clock.UtcNow, request.ChatFolderId);
        await repository.AddChatAsync(chat, cancellationToken);
        return Map(chat);
    }

    public async Task<ChatResponseV1> GetChatAsync(
        string projectId,
        string chatId,
        CancellationToken cancellationToken) =>
        Map(await LoadAsync(projectId, chatId, cancellationToken));

    public async Task<ChatResponseV1> GetChatAsync(
        string chatId,
        CancellationToken cancellationToken) =>
        Map(await LoadAsync(chatId, cancellationToken));

    public async Task<ChatRunContextV1> GetChatRunContextAsync(string chatId, CancellationToken cancellationToken) =>
        await repository.ReadChatRunContextAsync(chatId, cancellationToken)
        ?? throw new ResourceNotFoundException("CHAT_NOT_FOUND", "The chat was not found.");

    public async Task<ChatResponseV1> RenameChatAsync(string id, long version, string title, CancellationToken token)
    {
        var chat = await LoadAsync(id, token);
        EnsureExpectedVersion(chat, version);
        chat.Rename(title);
        await repository.SaveChatAsync(chat, version, token);
        return Map(chat);
    }

    public async Task<MessageActionResultV1> ChangeMessagesAsync(string chatId, long version, string messageId,
        bool fork, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var chat = await LoadAsync(chatId, token);
        EnsureExpectedVersion(chat, version);
        if (!chat.GetConversation(chat.ActiveBranchId).Any(m => m.Id == messageId && m.Role is MessageRole.User or MessageRole.Assistant))
            throw new ResourceNotFoundException("MESSAGE_NOT_FOUND", "現在の会話に対象の発言がありません。");
        if (fork)
            chat = chat.ForkThrough(messageId, clock.UtcNow, idGenerator.NewId);
        else
            chat.RemoveFromConversation(messageId, clock.UtcNow, idGenerator.NewId);
        await repository.SaveMessageActionAsync(chatId, version, chat, token);
        return new(chat.Id, chat.Version);
    }

    public async Task<bool> ArchiveChatAsync(string id, long version, CancellationToken token)
    {
        var chat = await LoadAsync(id, token);
        EnsureExpectedVersion(chat, version);
        await repository.ArchiveChatAsync(chat, version, token);
        return true;
    }

    public async Task<ChatHistoryPageV1> ListHistoryAsync(string? cursor, CancellationToken cancellationToken)
    {
        const int pageSize = 50;
        string? beforeId = null;
        if (cursor is not null)
        {
            // The emitted cursor encodes the four-byte prefix and 32 lowercase UUID digits.
            Span<byte> bytes = stackalloc byte[36];
            if (cursor.Length != 48 || !Convert.TryFromBase64String(cursor, bytes, out var count) || count != bytes.Length)
            {
                throw new ArgumentException("Invalid history cursor.");
            }
            beforeId = Encoding.UTF8.GetString(bytes);
            if (!beforeId.StartsWith("cht_", StringComparison.Ordinal)
                || !Guid.TryParseExact(beforeId.AsSpan(4), "N", out var id)
                || id.Version != 7 || id.Variant is < 8 or > 11
                || beforeId != $"cht_{id:N}")
            {
                throw new ArgumentException("Invalid history cursor.");
            }
        }
        var rows = await repository.ReadHistoryAsync(beforeId, pageSize + 1, cancellationToken);
        var next = rows.Count > pageSize
            ? Convert.ToBase64String(Encoding.UTF8.GetBytes(rows[pageSize - 1].Id))
            : null;
        return new ChatHistoryPageV1([.. rows.Take(pageSize)], next,
            cursor is null ? await repository.ReadWorkspaceAsync(cancellationToken) : null);
    }

    public async Task<ChatResponseV1> GetChatForMessageAsync(
        string messageId,
        CancellationToken cancellationToken) =>
        Map(await LoadByMessageAsync(messageId, cancellationToken));

    public async Task<ChatFolderResponseV1> CreateChatFolderAsync(
        string projectId,
        CreateChatFolderRequestV1 request,
        CancellationToken cancellationToken)
    {
        _ = await repository.GetProjectAsync(projectId, cancellationToken)
            ?? throw new ResourceNotFoundException("PROJECT_NOT_FOUND", "The project was not found.");
        var folder = ChatFolder.Create(
            idGenerator.NewId("cfd"),
            projectId,
            request.Name,
            request.SortOrder,
            clock.UtcNow, request.ParentFolderId);
        await repository.AddChatFolderAsync(folder, cancellationToken);
        return Map(folder);
    }

    public async Task<ChatFolderListResponseV1> ListChatFoldersAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        _ = await repository.GetProjectAsync(projectId, cancellationToken)
            ?? throw new ResourceNotFoundException("PROJECT_NOT_FOUND", "The project was not found.");
        return new ChatFolderListResponseV1(
            [.. (await repository.ListChatFoldersAsync(projectId, cancellationToken)).Select(Map)], SupportsHierarchy: true);
    }

    public async Task<ChatFolderResponseV1> GetChatFolderAsync(
        string folderId,
        CancellationToken cancellationToken) =>
        Map(await LoadChatFolderAsync(folderId, cancellationToken));

    public async Task<ChatFolderResponseV1> UpdateChatFolderAsync(
        string folderId,
        long expectedVersion,
        UpdateChatFolderRequestV1 request,
        CancellationToken cancellationToken)
    {
        var folder = await LoadChatFolderAsync(folderId, cancellationToken);
        EnsureExpectedVersion(folder, expectedVersion);
        folder.Update(request.Name, request.SortOrder, clock.UtcNow, request.ParentFolderId, request.ChangeParent);
        await repository.SaveChatFolderAsync(folder, expectedVersion, cancellationToken);
        return Map(folder);
    }

    public async Task<ChatFolderResponseV1> DeleteChatFolderAsync(
        string folderId,
        long expectedVersion,
        CancellationToken cancellationToken)
    {
        var folder = await LoadChatFolderAsync(folderId, cancellationToken);
        EnsureExpectedVersion(folder, expectedVersion);
        await repository.DeleteChatFolderAsync(folder, expectedVersion, cancellationToken);
        return Map(folder);
    }

    public async Task<bool> MoveChatsAsync(string projectId, MoveChatsRequestV1 request, CancellationToken token)
    {
        if (request.Items is not { Count: > 0 } || request.Items.Any(i => i is null || string.IsNullOrWhiteSpace(i.Id) || i.Version < 0)
            || request.Items.Select(i => i.Id).Distinct(StringComparer.Ordinal).Count() != request.Items.Count)
            throw new ArgumentException("移動するチャットの選択が無効です。");
        await repository.MoveChatsAsync(projectId, request, token);
        return true;
    }

    public async Task<ChatResponseV1> MoveChatAsync(
        string chatId,
        long expectedVersion,
        MoveChatRequestV1 request,
        CancellationToken cancellationToken)
    {
        var chat = await LoadAsync(chatId, cancellationToken);
        EnsureExpectedVersion(chat, expectedVersion);
        if (request.ChatFolderId is not null)
        {
            _ = await repository.GetChatFolderAsync(chat.ProjectId, request.ChatFolderId, cancellationToken)
                ?? throw new ResourceNotFoundException("CHAT_FOLDER_NOT_FOUND", "The Chat Folder was not found in this Project.");
        }

        chat.MoveToFolder(request.ChatFolderId);
        await repository.SaveChatAsync(chat, expectedVersion, cancellationToken);
        return Map(chat);
    }

    public async Task<(SystemPromptVersionResponseV1 Response, long ChatVersion)> AddSystemPromptAsync(
        string chatId,
        long expectedVersion,
        CreateSystemPromptVersionRequestV1 request,
        CancellationToken cancellationToken)
    {
        var chat = await LoadAsync(chatId, cancellationToken);
        EnsureExpectedVersion(chat, expectedVersion);
        var version = chat.AddSystemPrompt(
            idGenerator.NewId("spv"),
            request.ContentArtifactId,
            request.ContentHash,
            clock.UtcNow);
        await repository.SaveChatAsync(chat, expectedVersion, cancellationToken);
        return (Map(version) with { ChatVersion = chat.Version }, chat.Version);
    }

    public async Task<SystemPromptVersionResponseV1> AddSystemPromptAsync(
        string projectId,
        string chatId,
        CreateSystemPromptVersionRequestV1 request,
        CancellationToken cancellationToken)
    {
        var chat = await LoadAsync(projectId, chatId, cancellationToken);
        var expectedVersion = chat.Version;
        var version = chat.AddSystemPrompt(
            idGenerator.NewId("spv"),
            request.ContentArtifactId,
            request.ContentHash,
            clock.UtcNow);
        await repository.SaveChatAsync(chat, expectedVersion, cancellationToken);
        return Map(version);
    }

    public async Task<ChatMessageResponseV1> AppendMessageAsync(
        string projectId,
        string chatId,
        AppendMessageRequestV1 request,
        CancellationToken cancellationToken)
    {
        var chat = await LoadAsync(projectId, chatId, cancellationToken);
        var expectedVersion = chat.Version;
        var message = chat.AddMessage(
            idGenerator.NewId("msg"),
            ParseRole(request.Role),
            request.Content,
            request.Classification,
            [.. request.Attachments.Select(Map)],
            clock.UtcNow);
        await repository.SaveChatAsync(chat, expectedVersion, cancellationToken);
        return Map(message);
    }

    public async Task<(RunAcceptedResponseV1 Response, long ChatVersion)> AppendMessageAsync(
        string chatId,
        long expectedVersion,
        AppendMessageRequestV1 request,
        CancellationToken cancellationToken)
    {
        var chat = await LoadAsync(chatId, cancellationToken);
        EnsureExpectedVersion(chat, expectedVersion);
        if (!string.Equals(request.Role, "user", StringComparison.Ordinal))
        {
            throw new ArgumentException("The Run-start message role must be user.", nameof(request));
        }

        ValidateContentFormat(request.ContentFormat);
        ValidateSystemPrompt(chat, request.SystemPromptVersionId);
        var now = clock.UtcNow;
        var message = chat.AddMessage(
            idGenerator.NewId("msg"),
            ParseRole(request.Role),
            request.Content,
            request.Classification,
            [.. request.Attachments.Select(Map)],
            now);
        var runStart = await CreateRunStartAsync(request.Rag, request.WebSearch, cancellationToken,
            chat,
            message.Id,
            message.BranchId,
            request.SystemPromptVersionId,
            request.ReasoningMode,
            request.ExecutionProfile,
            request.ContentFormat,
            request.RoleOverrides,
            request.ClientRequestId,
            "message",
            now);
        await repository.SaveChatAndStartRunAsync(chat, expectedVersion, runStart, cancellationToken);
        return (MapAccepted(runStart.Run, chat.Version), chat.Version);
    }

    public async Task<EditMessageResponseV1> EditMessageAsync(
        string projectId,
        string chatId,
        string messageId,
        EditMessageRequestV1 request,
        CancellationToken cancellationToken)
    {
        var chat = await LoadAsync(projectId, chatId, cancellationToken);
        var expectedVersion = chat.Version;
        var result = chat.EditMessage(
            messageId,
            idGenerator.NewId("cbr"),
            idGenerator.NewId("msg"),
            request.ReplacementContent,
            [.. request.Attachments.Select(Map)],
            clock.UtcNow);
        await repository.SaveChatAsync(chat, expectedVersion, cancellationToken);
        return new EditMessageResponseV1(result.BranchId, result.ReplacementMessageId, chat.Version);
    }

    public async Task<RunAcceptedResponseV1> EditMessageAsync(
        string messageId,
        long expectedVersion,
        EditMessageRequestV1 request,
        CancellationToken cancellationToken)
    {
        var chat = await LoadByMessageAsync(messageId, cancellationToken);
        EnsureExpectedVersion(chat, expectedVersion);
        var source = RequireMessage(chat, messageId);
        ValidateMessageTarget(source, messageId, request.TargetBranchId, request.ExpectedMessageId);
        ValidateSystemPrompt(chat, request.SystemPromptVersionId);
        var now = clock.UtcNow;
        var result = chat.EditMessage(
            messageId,
            idGenerator.NewId("cbr"),
            idGenerator.NewId("msg"),
            request.ReplacementContent,
            [.. request.Attachments.Select(Map)],
            now);
        var runStart = await CreateRunStartAsync(request.Rag, request.WebSearch, cancellationToken,
            chat,
            result.ReplacementMessageId,
            result.BranchId,
            request.SystemPromptVersionId,
            request.ReasoningMode,
            request.ExecutionProfile,
            "markdown",
            new Dictionary<string, string>(),
            null,
            "edit",
            now);
        await repository.SaveChatAndStartRunAsync(chat, expectedVersion, runStart, cancellationToken);
        return MapAccepted(runStart.Run, chat.Version);
    }

    public async Task<RegenerateMessageResponseV1> RegenerateFromAsync(
        string projectId,
        string chatId,
        string messageId,
        CancellationToken cancellationToken)
    {
        var chat = await LoadAsync(projectId, chatId, cancellationToken);
        var expectedVersion = chat.Version;
        var branchId = chat.RegenerateFrom(messageId, idGenerator.NewId("cbr"), clock.UtcNow);
        await repository.SaveChatAsync(chat, expectedVersion, cancellationToken);
        return new RegenerateMessageResponseV1(branchId, chat.Version);
    }

    public async Task<RunAcceptedResponseV1> RegenerateFromAsync(
        string messageId,
        long expectedVersion,
        RegenerateMessageRequestV1 request,
        CancellationToken cancellationToken)
    {
        var chat = await LoadByMessageAsync(messageId, cancellationToken);
        EnsureExpectedVersion(chat, expectedVersion);
        var source = RequireMessage(chat, messageId);
        ValidateMessageTarget(source, messageId, request.TargetBranchId, request.ExpectedMessageId);
        ValidateSystemPrompt(chat, request.SystemPromptVersionId);
        var now = clock.UtcNow;
        var branchId = chat.RegenerateFrom(messageId, idGenerator.NewId("cbr"), now);
        var question = chat.GetConversation(branchId)[^1];
        var runStart = await CreateRunStartAsync(request.Rag, request.WebSearch, cancellationToken,
            chat,
            question.Id,
            branchId,
            request.SystemPromptVersionId,
            request.ReasoningMode,
            request.ExecutionProfile,
            "markdown",
            new Dictionary<string, string>(),
            null,
            "regeneration",
            now);
        await repository.SaveChatAndStartRunAsync(chat, expectedVersion, runStart, cancellationToken);
        return MapAccepted(runStart.Run, chat.Version);
    }

    public Task<RunAcceptedResponseV1> RegenerateFromAsync(
        string messageId,
        long expectedVersion,
        CancellationToken cancellationToken) =>
        RegenerateFromAsync(messageId, expectedVersion, new RegenerateMessageRequestV1(), cancellationToken);

    private async Task<ChatConversation> LoadAsync(
        string projectId,
        string chatId,
        CancellationToken cancellationToken) =>
        await repository.GetChatAsync(projectId, chatId, cancellationToken)
        ?? throw new ResourceNotFoundException("CHAT_NOT_FOUND", "The chat was not found in this project.");

    private async Task<ChatConversation> LoadAsync(
        string chatId,
        CancellationToken cancellationToken) =>
        await repository.GetChatByIdAsync(chatId, cancellationToken)
        ?? throw new ResourceNotFoundException("CHAT_NOT_FOUND", "The chat was not found.");

    private async Task<ChatConversation> LoadByMessageAsync(
        string messageId,
        CancellationToken cancellationToken) =>
        await repository.GetChatByMessageIdAsync(messageId, cancellationToken)
        ?? throw new ResourceNotFoundException("MESSAGE_NOT_FOUND", "The message was not found.");

    private async Task<ChatFolder> LoadChatFolderAsync(
        string folderId,
        CancellationToken cancellationToken) =>
        await repository.GetChatFolderByIdAsync(folderId, cancellationToken)
        ?? throw new ResourceNotFoundException("CHAT_FOLDER_NOT_FOUND", "The Chat Folder was not found.");

    private static void EnsureExpectedVersion(ChatConversation chat, long expectedVersion)
    {
        if (chat.Version != expectedVersion)
        {
            throw new PreconditionFailedException("The chat version does not match If-Match.");
        }
    }

    private static void EnsureExpectedVersion(ChatFolder folder, long expectedVersion)
    {
        if (folder.Version != expectedVersion)
        {
            throw new PreconditionFailedException("The Chat Folder version does not match If-Match.");
        }
    }

    private async Task<RunStartTransaction> CreateRunStartAsync(Contracts.Rag.RagSelectionV1? selection, bool searchWeb,
        CancellationToken token,
        ChatConversation chat,
        string messageId,
        string branchId,
        string? requestedSystemPromptVersionId,
        string reasoningMode,
        string executionProfile,
        string contentFormat,
        IReadOnlyDictionary<string, string> roleOverrides,
        string? clientRequestId,
        string sourceOperation,
        DateTimeOffset now)
    {
        var systemPromptVersionId = requestedSystemPromptVersionId ?? chat.CurrentSystemPromptVersionId;
        var query = searchWeb ? Rag.WebSearch.Question(RequireMessage(chat, messageId), selection) : null;
        Rag.RagSnapshot? rag = null;
        if (selection != null && selection.Mode != "OFF")
        {
            var source = RequireMessage(chat, messageId);
            if (ragSearch == null || source.Classification != "internal") throw Rag.RagException.Scope();
            rag = await ragSearch.SnapshotAsync(chat.ProjectId, chat.Id, source.PublicContent, selection, token);
        }
        var web = query == null ? null : await (webSearch ??
            throw new Rag.RagException("WEB_UNAVAILABLE", "Web検索が利用できません。", 503)).SearchAsync(query, token);
        var configId = idGenerator.NewId("cfg");
        var configJson = JsonSerializer.Serialize(
            new RunConfigSnapshotV1(
                1,
                executionProfile,
                reasoningMode,
                systemPromptVersionId,
                contentFormat,
                roleOverrides,
                clientRequestId,
                sourceOperation,
                DefaultMaxRevisions, rag, web),
            JsonOptions);
        var config = new ConfigSnapshot(
            configId,
            chat.ProjectId,
            1,
            configJson,
            $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configJson))).ToLowerInvariant()}",
            ApplicationBuild,
            now);
        var run = RunExecution.Create(
            idGenerator.NewId("run"),
            chat.ProjectId,
            chat.Id,
            branchId,
            messageId,
            systemPromptVersionId,
            reasoningMode,
            configId,
            executionProfile,
            DefaultMaxRevisions,
            now);
        var payload = JsonSerializer.Serialize(
            new RunAcceptedEventV1(run.Id, executionProfile, now.ToUniversalTime()),
            JsonOptions);
        return new RunStartTransaction(
            config,
            run,
            new RunEventRecord(
                idGenerator.NewId("evt"),
                run.Id,
                1,
                "run.accepted.v1",
                1,
                payload,
                "public",
                now),
            new OutboxMessage(
                idGenerator.NewId("obx"),
                "run",
                run.Id,
                "run.accepted.v1",
                1,
                payload,
                now,
                now),
            new WorkItem(
                idGenerator.NewId("wrk"),
                "run.execute.v1",
                run.Id,
                0,
                "queued",
                JsonSerializer.Serialize(new RunWorkPayloadV1(run.Id, chat.ProjectId), JsonOptions),
                now,
                3,
                now,
                now));
    }

    private static ChatMessage RequireMessage(ChatConversation chat, string messageId) =>
        chat.Messages.Single(message => string.Equals(message.Id, messageId, StringComparison.Ordinal));

    private static void ValidateMessageTarget(
        ChatMessage source,
        string messageId,
        string? targetBranchId,
        string? expectedMessageId)
    {
        if (targetBranchId is not null
            && !string.Equals(targetBranchId, source.BranchId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The target branch does not contain the selected message.", nameof(targetBranchId));
        }

        if (expectedMessageId is not null
            && !string.Equals(expectedMessageId, messageId, StringComparison.Ordinal))
        {
            throw new ArgumentException("The expected message does not match the selected message.", nameof(expectedMessageId));
        }
    }

    private static void ValidateSystemPrompt(ChatConversation chat, string? systemPromptVersionId)
    {
        if (systemPromptVersionId is not null
            && !chat.SystemPrompts.Any(prompt =>
                string.Equals(prompt.Id, systemPromptVersionId, StringComparison.Ordinal)))
        {
            throw new ArgumentException("The System Prompt Version does not belong to the Chat.", nameof(systemPromptVersionId));
        }
    }

    private static void ValidateContentFormat(string contentFormat)
    {
        if (!string.Equals(contentFormat, "markdown", StringComparison.Ordinal))
        {
            throw new ArgumentException("Content format must be markdown.", nameof(contentFormat));
        }
    }

    private static RunAcceptedResponseV1 MapAccepted(RunExecution run, long chatVersion) => new(
        run.RequestMessageId,
        run.Id,
        "accepted",
        $"/api/v1/runs/{run.Id}/events",
        run.ChatBranchId,
        chatVersion);

    private sealed record RunConfigSnapshotV1(
        int SchemaVersion,
        string ExecutionProfile,
        string ReasoningMode,
        string? SystemPromptVersionId,
        string ContentFormat,
        IReadOnlyDictionary<string, string> RoleOverrides,
        string? ClientRequestId,
        string SourceOperation,
        int MaxRevisions,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Rag.RagSnapshot? Rag,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Contracts.Rag.WebEvidenceV1? Web);

    private sealed record RunAcceptedEventV1(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("profile")] string Profile,
        [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt);

    private sealed record RunWorkPayloadV1(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("project_id")] string ProjectId);

    private static MessageRole ParseRole(string role) => role switch
    {
        "user" => MessageRole.User,
        "assistant" => MessageRole.Assistant,
        "system_summary" => MessageRole.SystemSummary,
        _ => throw new ArgumentException("Role must be user, assistant, or system_summary.", nameof(role)),
    };

    private static ImageAttachmentReference Map(ImageAttachmentReferenceV1 item) =>
        new(item.Id, item.ArtifactId, item.MediaType, item.SizeBytes, item.Width, item.Height, item.FrameCount, item.ContentHash);

    private static ImageAttachmentReferenceV1 Map(ImageAttachmentReference item) =>
        new(item.Id, item.ArtifactId, item.MediaType, item.SizeBytes, item.Width, item.Height, item.FrameCount, item.ContentHash);

    private static ChatMessageResponseV1 Map(ChatMessage message) =>
        new(
            message.Id,
            message.BranchId,
            message.ParentMessageId,
            message.ReplacesMessageId,
            message.Role switch
            {
                MessageRole.User => "user",
                MessageRole.Assistant => "assistant",
                _ => "system_summary",
            },
            message.PublicContent,
            message.Classification,
            message.CreatedAt,
            [.. message.Attachments.Select(Map)])
        {
            Generation = message.Generation is { } data
                ? new(data.OutputTokens, data.ElapsedMs, data.FinishReason)
                {
                    WebSearchEngine = data.WebSearchProvider switch
                    {
                        "web.duckduckgo.v1" => "DuckDuckGo",
                        "web.firecrawl.fallback.v1" or "web.firecrawl.v1" => "Firecrawl",
                        "web.exa.fallback.v1" => "Exa",
                        "web.tavily.v1" => "Tavily",
                        _ => null
                    }
                } : null
        };

    private static SystemPromptVersionResponseV1 Map(SystemPromptVersion version) =>
        new(version.Id, version.VersionNumber, version.ContentArtifactId, version.ContentHash, version.CreatedAt);

    private static ChatFolderResponseV1 Map(ChatFolder folder) =>
        new(
            folder.Id,
            folder.ProjectId,
            folder.Name,
            folder.SortOrder,
            folder.Version,
            folder.CreatedAt,
            folder.UpdatedAt, folder.ParentFolderId);

    private static ChatResponseV1 Map(ChatConversation chat) =>
        new(
            chat.Id,
            chat.ProjectId,
            chat.Title,
            chat.ActiveBranchId,
            chat.CurrentSystemPromptVersionId,
            chat.Version,
            chat.CreatedAt,
            [.. chat.Branches.Select(branch => new ChatBranchResponseV1(
                branch.Id,
                branch.ParentBranchId,
                branch.BranchPointMessageId,
                branch.Reason.ToString().ToLowerInvariant(),
                branch.CreatedAt))],
            [.. chat.SystemPrompts.Select(Map)],
            [.. chat.GetConversation(chat.ActiveBranchId).Select(Map)])
        {
            ChatFolderId = chat.ChatFolderId,
        };
}
