using AiOrchestration.Contracts.Conversations;

namespace AiOrchestration.Presentation;

public sealed class ChatSidebarItem(string title, string projectId, ChatFolderItemViewModel? folder = null, ChatHistoryItemV1? chat = null)
{
    public string Title { get; } = title;
    public string ProjectId { get; } = projectId;
    public ChatFolderItemViewModel? Folder { get; } = folder;
    public ChatHistoryItemV1? Chat { get; } = chat;
    public List<ChatSidebarItem> Children { get; } = [];
}

public sealed partial class ChatViewModel
{
    private readonly Dictionary<string, IReadOnlyList<ChatFolderItemViewModel>> _historyFolders = [];

    public string? StandaloneId { get; private set; }
    public string ActiveLocation => ChatId.Length == 0 ? string.Empty : ChatFolderSummary;

    private Task ReportOldWorkspaceHostAsync() => ShowErrorAsync("HOST_UPDATE_REQUIRED",
        "新しいチャットを開始するには Local Host を更新して再接続してください。");

    public bool HasLegacyHistory => _history.Any(row => row.ProjectId == null);

    public IReadOnlyList<ChatFolderItemViewModel> FoldersForProject(string project) =>
        project == ProjectId ? ChatFolders : _historyFolders.GetValueOrDefault(project) ?? [];

    public ChatFolderItemViewModel? CreationFolderForHistory(ChatHistoryItemV1 row)
    {
        if (row.ProjectId == null) return null;
        return row.FolderId == null ? ChatFolderItemViewModel.Unfiled
            : FoldersForProject(row.ProjectId).FirstOrDefault(folder => folder.Id == row.FolderId);
    }

    public IReadOnlyList<ChatSidebarItem> SidebarChats
    {
        get
        {
            var roots = new List<ChatSidebarItem>();
            var nodes = new Dictionary<(string Owner, string Id), ChatSidebarItem>();
            foreach (var owner in _historyFolders.Keys)
            {
                foreach (var folder in FoldersForProject(owner))
                    if (folder.Id != null)
                        nodes.Add((owner, folder.Id), new(folder.Name, owner, folder));
            }

            foreach (var node in nodes.Values)
            {
                var parentId = node.Folder!.ParentId;
                if (parentId != null && nodes.TryGetValue((node.ProjectId, parentId), out var parent))
                    parent.Children.Add(node);
                else
                    roots.Add(node);
            }

            // Keep global history order for unfiled chats, including those created by older clients.
            var unfiled = new List<ChatSidebarItem>();
            foreach (var row in _history)
            {
                if (row.ProjectId is not { } owner) continue;
                var chat = new ChatSidebarItem(row.Title, owner, chat: row);
                if (row.FolderId is not { } folderId)
                {
                    unfiled.Add(chat);
                    continue;
                }
                if (!nodes.TryGetValue((owner, folderId), out var folder))
                {
                    // A concurrent create or failed outline read must not hide the chat.
                    var label = row.FolderPath ?? row.FolderName ?? "フォルダー";
                    folder = new(label, owner, new(folderId, label, 0, null));
                    nodes.Add((owner, folderId), folder);
                    roots.Add(folder);
                }
                folder.Children.Add(chat);
            }
            roots.AddRange(unfiled);
            return roots;
        }
    }
}
