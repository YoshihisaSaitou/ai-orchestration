using AiOrchestration.Domain.Common;

namespace AiOrchestration.Domain.Conversations;

public sealed class ChatConversation
{
    private readonly List<ChatBranch> _branches;
    private readonly List<ChatMessage> _messages;
    private readonly List<SystemPromptVersion> _systemPrompts;

    private ChatConversation(
        string id,
        string projectId,
        string title,
        string activeBranchId,
        string? currentSystemPromptVersionId,
        long version,
        DateTimeOffset createdAt,
        IEnumerable<ChatBranch> branches,
        IEnumerable<ChatMessage> messages,
        IEnumerable<SystemPromptVersion> systemPrompts,
        string? chatFolderId)
    {
        Id = EntityIds.Require(id, "cht", nameof(id));
        ProjectId = EntityIds.Require(projectId, "prj", nameof(projectId));
        Title = NormalizeTitle(title);
        ActiveBranchId = EntityIds.Require(activeBranchId, "cbr", nameof(activeBranchId));
        CurrentSystemPromptVersionId = currentSystemPromptVersionId;
        ChatFolderId = chatFolderId is null ? null : EntityIds.Require(chatFolderId, "cfd", nameof(chatFolderId));
        Version = version;
        CreatedAt = createdAt.ToUniversalTime();
        _branches = [.. branches];
        _messages = [.. messages];
        _systemPrompts = [.. systemPrompts];
        ValidateSnapshot();
    }

    public string Id { get; }

    public string ProjectId { get; }

    public string Title { get; private set; }

    public void Rename(string title)
    {
        Title = NormalizeTitle(title);
        Version++;
    }

    public string ActiveBranchId { get; private set; }

    public string? CurrentSystemPromptVersionId { get; private set; }

    public string? ChatFolderId { get; private set; }

    public long Version { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    public IReadOnlyList<ChatBranch> Branches => _branches;

    public IReadOnlyList<ChatMessage> Messages => _messages;

    public IReadOnlyList<SystemPromptVersion> SystemPrompts => _systemPrompts;

    public static ChatConversation Create(
        string id,
        string projectId,
        string title,
        string initialBranchId,
        DateTimeOffset createdAt, string? chatFolderId = null)
    {
        var branch = new ChatBranch(
            EntityIds.Require(initialBranchId, "cbr", nameof(initialBranchId)),
            EntityIds.Require(id, "cht", nameof(id)),
            null,
            null,
            BranchReason.Initial,
            createdAt.ToUniversalTime());

        return new ChatConversation(
            id,
            projectId,
            title,
            branch.Id,
            null,
            0,
            createdAt,
            [branch],
            [],
            [],
            chatFolderId);
    }

    public static ChatConversation Restore(
        string id,
        string projectId,
        string title,
        string activeBranchId,
        string? currentSystemPromptVersionId,
        long version,
        DateTimeOffset createdAt,
        IEnumerable<ChatBranch> branches,
        IEnumerable<ChatMessage> messages,
        IEnumerable<SystemPromptVersion> systemPrompts,
        string? chatFolderId = null) =>
        new(
            id,
            projectId,
            title,
            activeBranchId,
            currentSystemPromptVersionId,
            version,
            createdAt,
            branches,
            messages,
            systemPrompts,
            chatFolderId);

    public void MoveToFolder(string? chatFolderId)
    {
        var normalized = chatFolderId is null ? null : EntityIds.Require(chatFolderId, "cfd", nameof(chatFolderId));
        if (string.Equals(ChatFolderId, normalized, StringComparison.Ordinal))
        {
            return;
        }

        ChatFolderId = normalized;
        Version++;
    }

    public SystemPromptVersion AddSystemPrompt(
        string versionId,
        string contentArtifactId,
        string contentHash,
        DateTimeOffset createdAt)
    {
        EntityIds.Require(versionId, "spv", nameof(versionId));
        EntityIds.Require(contentArtifactId, "art", nameof(contentArtifactId));
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);

        var prompt = new SystemPromptVersion(
            versionId,
            Id,
            _systemPrompts.Count == 0 ? 1 : _systemPrompts.Max(item => item.VersionNumber) + 1,
            contentArtifactId,
            contentHash,
            createdAt.ToUniversalTime());
        _systemPrompts.Add(prompt);
        CurrentSystemPromptVersionId = prompt.Id;
        Version++;
        return prompt;
    }

    public ChatMessage AddMessage(
        string messageId,
        MessageRole role,
        string publicContent,
        string classification,
        IReadOnlyList<ImageAttachmentReference> attachments,
        DateTimeOffset createdAt)
    {
        EnsureBranchExists(ActiveBranchId);
        foreach (var attachment in attachments)
        {
            attachment.Validate();
        }

        var parentId = GetConversation(ActiveBranchId).LastOrDefault()?.Id;
        var message = CreateMessage(
            messageId,
            ActiveBranchId,
            parentId,
            null,
            role,
            publicContent,
            classification,
            attachments,
            createdAt);
        _messages.Add(message);
        Version++;
        return message;
    }

    public EditMessageResult EditMessage(
        string targetMessageId,
        string newBranchId,
        string replacementMessageId,
        string replacementContent,
        IReadOnlyList<ImageAttachmentReference> attachments,
        DateTimeOffset createdAt)
    {
        var target = GetEditableMessage(targetMessageId);
        var branch = CreateDerivedBranch(newBranchId, target.BranchId, PreviousMessage(target)?.Id, BranchReason.Edit, createdAt);
        foreach (var attachment in attachments)
        {
            attachment.Validate();
        }

        var replacement = CreateMessage(
            replacementMessageId,
            branch.Id,
            branch.BranchPointMessageId,
            target.Id,
            target.Role,
            replacementContent,
            target.Classification,
            attachments,
            createdAt);
        _messages.Add(replacement);
        ActiveBranchId = branch.Id;
        Version++;
        return new EditMessageResult(branch.Id, replacement.Id);
    }

    public ChatConversation ForkThrough(string messageId, DateTimeOffset now, Func<string, string> newId)
    {
        var (messages, index) = ActiveTarget(messageId);
        var title = Title.Length <= 295 ? Title : Title[..(char.IsHighSurrogate(Title[294]) ? 294 : 295)];
        var fork = Create(newId("cht"), ProjectId, $"{title}（分岐）", newId("cbr"), now, ChatFolderId);
        fork.CopyMessages(messages.Take(index + 1), null, newId);
        return fork;
    }

    public void RemoveFromConversation(string messageId, DateTimeOffset now, Func<string, string> newId)
    {
        var (messages, index) = ActiveTarget(messageId);
        var previous = index == 0 ? null : messages[index - 1].Id;
        var branch = new ChatBranch(newId("cbr"), Id, ActiveBranchId, previous, BranchReason.Fork, now.ToUniversalTime());
        _branches.Add(branch);
        ActiveBranchId = branch.Id;
        CopyMessages(messages.Skip(index + 1), previous, newId);
        Version++;
    }

    private (List<ChatMessage> Messages, int Index) ActiveTarget(string messageId)
    {
        var messages = GetConversation(ActiveBranchId).ToList();
        var index = messages.FindIndex(m => m.Id == messageId && m.Role is MessageRole.User or MessageRole.Assistant);
        if (index < 0) throw new DomainException("MESSAGE_NOT_FOUND", "Message not in the active conversation.");
        return (messages, index);
    }

    private void CopyMessages(IEnumerable<ChatMessage> messages, string? parent, Func<string, string> newId)
    {
        // Copy the original measurement, not the Run. Preserve ordering even for equal timestamps.
        DateTimeOffset? previousTime = null;
        foreach (var source in messages)
        {
            var time = source.CreatedAt;
            if (previousTime is { } last && time <= last) time = last.AddTicks(1);
            var copy = source with
            {
                Id = newId("msg"), ChatId = Id, BranchId = ActiveBranchId, ParentMessageId = parent,
                ReplacesMessageId = null, CreatedAt = time,
                Attachments = [.. source.Attachments.Select(a => a with { Id = newId("att") })]
            };
            _messages.Add(copy);
            parent = copy.Id;
            previousTime = time;
        }
    }

    public string RegenerateFrom(string targetMessageId, string newBranchId, DateTimeOffset createdAt)
    {
        var target = GetEditableMessage(targetMessageId);
        var question = target.Role == MessageRole.User ? target : PreviousMessage(target);
        if (question?.Role != MessageRole.User)
        {
            throw new DomainException("REGENERATION_QUESTION_MISSING",
                "この回答の直前に質問がありません。質問を入力して送信してください。");
        }

        var branch = CreateDerivedBranch(newBranchId, target.BranchId, question.Id, BranchReason.Regenerate, createdAt);
        ActiveBranchId = branch.Id;
        Version++;
        return branch.Id;
    }

    public IReadOnlyList<ChatMessage> GetConversation(string branchId)
    {
        var branch = EnsureBranchExists(branchId);
        var result = new List<ChatMessage>();
        if (branch.ParentBranchId is not null)
        {
            var parent = GetConversation(branch.ParentBranchId);
            if (branch.BranchPointMessageId is not null)
            {
                var index = parent.ToList().FindIndex(item => item.Id == branch.BranchPointMessageId);
                if (index < 0)
                {
                    throw new DomainException("CHAT_BRANCH_POINT_INVALID", "The branch point is not present in the parent conversation.");
                }

                result.AddRange(parent.Take(index + 1));
            }
        }

        result.AddRange(_messages.Where(item => item.BranchId == branch.Id).OrderBy(item => item.CreatedAt).ThenBy(item => item.Id, StringComparer.Ordinal));
        return result;
    }

    private ChatMessage? PreviousMessage(ChatMessage target)
    {
        // Older regenerated answers can point to the replaced answer outside the visible branch.
        return GetConversation(target.BranchId).TakeWhile(message => message.Id != target.Id).LastOrDefault();
    }

    private ChatBranch CreateDerivedBranch(
        string newBranchId,
        string parentBranchId,
        string? branchPointMessageId,
        BranchReason reason,
        DateTimeOffset createdAt)
    {
        EntityIds.Require(newBranchId, "cbr", nameof(newBranchId));
        if (_branches.Any(item => item.Id == newBranchId))
        {
            throw new DomainException("CHAT_BRANCH_ALREADY_EXISTS", "The branch identifier already exists.");
        }

        var branch = new ChatBranch(
            newBranchId,
            Id,
            parentBranchId,
            branchPointMessageId,
            reason,
            createdAt.ToUniversalTime());
        _branches.Add(branch);
        return branch;
    }

    private ChatMessage GetEditableMessage(string messageId)
    {
        var target = _messages.SingleOrDefault(item => item.Id == messageId)
            ?? throw new DomainException("MESSAGE_NOT_FOUND", "The message was not found in this chat.");
        if (target.Role is not (MessageRole.User or MessageRole.Assistant))
        {
            throw new DomainException("MESSAGE_ROLE_NOT_EDITABLE", "Only user and assistant messages can be edited or regenerated.");
        }

        return target;
    }

    private ChatMessage CreateMessage(
        string messageId,
        string branchId,
        string? parentMessageId,
        string? replacesMessageId,
        MessageRole role,
        string publicContent,
        string classification,
        IReadOnlyList<ImageAttachmentReference> attachments,
        DateTimeOffset createdAt)
    {
        EntityIds.Require(messageId, "msg", nameof(messageId));
        if (_messages.Any(item => item.Id == messageId))
        {
            throw new DomainException("MESSAGE_ALREADY_EXISTS", "The message identifier already exists.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(publicContent);
        ArgumentException.ThrowIfNullOrWhiteSpace(classification);
        if (classification is not ("public" or "internal" or "confidential" or "restricted"))
        {
            throw new DomainException("DATA_CLASSIFICATION_INVALID", "Message classification is not supported.");
        }

        return new ChatMessage(
            messageId,
            Id,
            branchId,
            parentMessageId,
            replacesMessageId,
            role,
            publicContent,
            classification,
            createdAt.ToUniversalTime(),
            [.. attachments]);
    }

    private ChatBranch EnsureBranchExists(string branchId) =>
        _branches.SingleOrDefault(item => item.Id == branchId)
        ?? throw new DomainException("CHAT_BRANCH_NOT_FOUND", "The chat branch was not found.");

    private void ValidateSnapshot()
    {
        if (_branches.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != _branches.Count
            || _messages.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != _messages.Count
            || _systemPrompts.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != _systemPrompts.Count)
        {
            throw new DomainException("CHAT_RECORD_DUPLICATE", "Conversation record identifiers must be unique within a chat.");
        }

        if (_branches.Count == 0 || _branches.All(item => item.Id != ActiveBranchId))
        {
            throw new DomainException("CHAT_ACTIVE_BRANCH_INVALID", "The active branch must exist.");
        }

        if (_branches.Any(item => item.ChatId != Id) || _messages.Any(item => item.ChatId != Id) || _systemPrompts.Any(item => item.ChatId != Id))
        {
            throw new DomainException("CHAT_SCOPE_MISMATCH", "All conversation records must belong to the same chat.");
        }

        var branchIds = _branches.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var messageIds = _messages.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (_branches.Any(item =>
                item.ParentBranchId is not null && !branchIds.Contains(item.ParentBranchId)
                || item.BranchPointMessageId is not null && !messageIds.Contains(item.BranchPointMessageId))
            || _messages.Any(item =>
                !branchIds.Contains(item.BranchId)
                || item.ParentMessageId is not null && !messageIds.Contains(item.ParentMessageId)
                || item.ReplacesMessageId is not null && !messageIds.Contains(item.ReplacesMessageId)))
        {
            throw new DomainException("CHAT_REFERENCE_INVALID", "Conversation references must remain inside the same chat.");
        }

        foreach (var attachment in _messages.SelectMany(item => item.Attachments))
        {
            attachment.Validate();
        }

        if (CurrentSystemPromptVersionId is not null && _systemPrompts.All(item => item.Id != CurrentSystemPromptVersionId))
        {
            throw new DomainException("SYSTEM_PROMPT_VERSION_INVALID", "The current system prompt version must exist.");
        }
    }

    private static string NormalizeTitle(string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var normalized = title.Trim();
        if (normalized.Length > 300)
        {
            throw new DomainException("CHAT_TITLE_TOO_LONG", "Chat title cannot exceed 300 characters.");
        }

        return normalized;
    }
}
