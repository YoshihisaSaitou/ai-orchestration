using AiOrchestration.Application.Common;
using AiOrchestration.Application.Conversations;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Domain.Conversations;
using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Projects;

namespace AiOrchestration.Application.Tests;

public sealed class ConversationServiceTests
{
    [Fact]
    public async Task ProjectChatMessageAndEditUseOneApplicationBoundary()
    {
        var repository = new FakeConversationRepository();
        var service = new ConversationService(
            repository,
            new FixedClock(),
            new SequenceIdGenerator());
        var project = await service.CreateProjectAsync(new CreateProjectRequestV1("Project"), default);
        var chat = await service.CreateChatAsync(project.Id, new CreateChatRequestV1("Chat"), default);
        var message = await service.AppendMessageAsync(
            project.Id,
            chat.Id,
            new AppendMessageRequestV1("user", "original", "internal", []),
            default);

        var edited = await service.EditMessageAsync(
            project.Id,
            chat.Id,
            message.Id,
            new EditMessageRequestV1("edited", []),
            default);
        var result = await service.GetChatAsync(project.Id, chat.Id, default);

        Assert.Equal(edited.BranchId, result.ActiveBranchId);
        Assert.Equal("edited", result.ActiveConversation[^1].Content);
        Assert.Equal(message.Id, result.ActiveConversation[^1].ReplacesMessageId);
        Assert.Contains(repository.Chat.Messages, item => item.Id == message.Id && item.PublicContent == "original");
    }

    [Fact]
    public async Task RunStartUsesTheAtomicConversationRepositoryBoundary()
    {
        var repository = new FakeConversationRepository();
        var service = new ConversationService(repository, new FixedClock(), new SequenceIdGenerator());
        var project = await service.CreateProjectAsync(new CreateProjectRequestV1("Project"), default);
        var chat = await service.CreateChatAsync(project.Id, new CreateChatRequestV1("Chat"), default);

        var result = await service.AppendMessageAsync(
            chat.Id,
            0,
            new AppendMessageRequestV1("user", "run", "internal", [])
            {
                ExecutionProfile = "speed",
                ReasoningMode = "disabled",
            },
            default);

        Assert.NotNull(repository.RunStart);
        Assert.Equal(result.Response.RunId, repository.RunStart.Run.Id);
        Assert.Equal(result.Response.MessageId, repository.RunStart.Run.RequestMessageId);
        Assert.Equal("speed", repository.RunStart.Run.ExecutionProfile);
        Assert.Equal("run.accepted.v1", repository.RunStart.AcceptedEvent.EventType);
        Assert.Equal(1, repository.RunStart.AcceptedEvent.Sequence);
        Assert.Equal("queued", repository.RunStart.WorkItem.State);
    }

    [Fact]
    public async Task ChatFolderMovePreservesChatIdentityAndRejectsAnotherProjectFolder()
    {
        var repository = new FakeConversationRepository();
        var service = new ConversationService(repository, new FixedClock(), new SequenceIdGenerator());
        var project = await service.CreateProjectAsync(new CreateProjectRequestV1("Project"), default);
        var chat = await service.CreateChatAsync(project.Id, new CreateChatRequestV1("Chat"), default);
        var folder = await service.CreateChatFolderAsync(
            project.Id,
            new CreateChatFolderRequestV1("Research", 2),
            default);

        var moved = await service.MoveChatAsync(
            chat.Id,
            chat.Version,
            new MoveChatRequestV1(folder.Id),
            default);

        Assert.Equal(chat.Id, moved.Id);
        Assert.Equal(chat.ActiveBranchId, moved.ActiveBranchId);
        Assert.Equal(folder.Id, moved.ChatFolderId);
        var foreign = ChatFolder.Create("cfd_foreign", "prj_foreign", "Foreign", 0, new FixedClock().UtcNow);
        await repository.AddChatFolderAsync(foreign, default);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => service.MoveChatAsync(
            chat.Id,
            moved.Version,
            new MoveChatRequestV1(foreign.Id),
            default));
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => new(2026, 8, 24, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class SequenceIdGenerator : IEntityIdGenerator
    {
        private int _value;

        public string NewId(string prefix) => $"{prefix}_{++_value}";
    }

    private sealed class FakeConversationRepository : IConversationRepository
    {
        public Task ArchiveChatAsync(ChatConversation chat, long version, CancellationToken token) => throw new NotSupportedException();
        private Project? _project;
        private readonly List<ChatFolder> _folders = [];

        public ChatConversation Chat { get; private set; } = null!;

        public RunStartTransaction? RunStart { get; private set; }

        public Task<IReadOnlyList<ChatHistoryItemV1>> ReadHistoryAsync(string? beforeId, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ChatHistoryItemV1>>([]);

        public Task<ChatRunContextV1?> ReadChatRunContextAsync(string chatId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ChatWorkspaceV1> ReadWorkspaceAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ChatWorkspaceV1("prj_personal", []));

        public Task AddProjectAsync(Project project, CancellationToken cancellationToken)
        {
            _project = project;
            return Task.CompletedTask;
        }

        public Task<Project?> GetProjectAsync(string projectId, CancellationToken cancellationToken) =>
            Task.FromResult(_project?.Id == projectId ? _project : null);

        public Task AddChatFolderAsync(ChatFolder folder, CancellationToken cancellationToken)
        {
            _folders.Add(folder);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ChatFolder>> ListChatFoldersAsync(string projectId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ChatFolder>>([.. _folders.Where(folder => folder.ProjectId == projectId)]);

        public Task<ChatFolder?> GetChatFolderAsync(string projectId, string folderId, CancellationToken cancellationToken) =>
            Task.FromResult(_folders.SingleOrDefault(folder => folder.ProjectId == projectId && folder.Id == folderId));

        public Task<ChatFolder?> GetChatFolderByIdAsync(string folderId, CancellationToken cancellationToken) =>
            Task.FromResult(_folders.SingleOrDefault(folder => folder.Id == folderId));

        public Task SaveChatFolderAsync(ChatFolder folder, long expectedVersion, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task DeleteChatFolderAsync(ChatFolder folder, long expectedVersion, CancellationToken cancellationToken)
        {
            _folders.Remove(folder);
            return Task.CompletedTask;
        }

        public Task MoveChatsAsync(string projectId, MoveChatsRequestV1 request, CancellationToken token) => throw new NotSupportedException();

        public Task SaveMessageActionAsync(string sourceChatId, long version, ChatConversation result, CancellationToken token) =>
            throw new NotSupportedException();

        public Task AddChatAsync(ChatConversation chat, CancellationToken cancellationToken)
        {
            Chat = chat;
            return Task.CompletedTask;
        }

        public Task<ChatConversation?> GetChatAsync(string projectId, string chatId, CancellationToken cancellationToken) =>
            Task.FromResult(Chat.ProjectId == projectId && Chat.Id == chatId ? Chat : null);

        public Task<ChatConversation?> GetChatByIdAsync(string chatId, CancellationToken cancellationToken) =>
            Task.FromResult(Chat.Id == chatId ? Chat : null);

        public Task<ChatConversation?> GetChatByMessageIdAsync(string messageId, CancellationToken cancellationToken) =>
            Task.FromResult(Chat.Messages.Any(message => message.Id == messageId) ? Chat : null);

        public Task SaveChatAsync(ChatConversation chat, long expectedVersion, CancellationToken cancellationToken)
        {
            Assert.Equal(expectedVersion + 1, chat.Version);
            Chat = chat;
            return Task.CompletedTask;
        }

        public Task SaveChatAndStartRunAsync(
            ChatConversation chat,
            long expectedVersion,
            RunStartTransaction runStart,
            CancellationToken cancellationToken)
        {
            RunStart = runStart;
            return SaveChatAsync(chat, expectedVersion, cancellationToken);
        }
    }
}
