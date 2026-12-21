using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Domain.Conversations;
using AiOrchestration.Domain.Orchestration;
using AiOrchestration.Domain.Projects;

namespace AiOrchestration.Application.Ports;

public interface IConversationRepository
{
    Task AddProjectAsync(Project project, CancellationToken cancellationToken);

    Task<ChatWorkspaceV1> ReadWorkspaceAsync(CancellationToken cancellationToken);

    Task<Project?> GetProjectAsync(string projectId, CancellationToken cancellationToken);

    Task AddChatFolderAsync(ChatFolder folder, CancellationToken cancellationToken);

    Task<IReadOnlyList<ChatFolder>> ListChatFoldersAsync(string projectId, CancellationToken cancellationToken);

    Task<ChatFolder?> GetChatFolderAsync(string projectId, string folderId, CancellationToken cancellationToken);

    Task<ChatFolder?> GetChatFolderByIdAsync(string folderId, CancellationToken cancellationToken);

    Task SaveChatFolderAsync(ChatFolder folder, long expectedVersion, CancellationToken cancellationToken);

    Task DeleteChatFolderAsync(ChatFolder folder, long expectedVersion, CancellationToken cancellationToken);

    Task<IReadOnlyList<ChatHistoryItemV1>> ReadHistoryAsync(string? beforeId, int limit, CancellationToken cancellationToken);

    Task<ChatRunContextV1?> ReadChatRunContextAsync(string chatId, CancellationToken cancellationToken);

    Task ArchiveChatAsync(ChatConversation chat, long expectedVersion, CancellationToken token);

    Task MoveChatsAsync(string projectId, MoveChatsRequestV1 request, CancellationToken token);

    Task AddChatAsync(ChatConversation chat, CancellationToken cancellationToken);

    Task SaveMessageActionAsync(string sourceChatId, long version, ChatConversation result, CancellationToken token);

    Task<ChatConversation?> GetChatAsync(
        string projectId,
        string chatId,
        CancellationToken cancellationToken);

    Task<ChatConversation?> GetChatByIdAsync(
        string chatId,
        CancellationToken cancellationToken);

    Task<ChatConversation?> GetChatByMessageIdAsync(
        string messageId,
        CancellationToken cancellationToken);

    Task SaveChatAsync(
        ChatConversation chat,
        long expectedVersion,
        CancellationToken cancellationToken);

    Task SaveChatAndStartRunAsync(
        ChatConversation chat,
        long expectedVersion,
        RunStartTransaction runStart,
        CancellationToken cancellationToken);
}
