using AiOrchestration.Contracts.Conversations;

namespace AiOrchestration.Presentation;

public sealed record FolderDrop(ChatFolderItemViewModel? Destination, string Message, bool CanExpand = false);

public sealed class FolderDrag
{
    private readonly Dictionary<string, ChatFolderItemViewModel> _folders;
    private readonly HashSet<string?> _conflictingParents = [];

    public FolderDrag(string projectId, IReadOnlyList<ChatFolderItemViewModel> folders,
        ChatFolderItemViewModel? folder, IReadOnlyList<ChatHistoryItemV1> chats)
    {
        ProjectId = projectId;
        Folder = folder;
        Chats = chats;
        _folders = folders.Where(f => f.Id != null).ToDictionary(f => f.Id!);
        if (folder != null)
        {
            // SQLite lower(name) folds ASCII only.
            foreach (var sibling in folders.Where(f => f.Id != null && f.Id != folder.Id))
                if (SameName(sibling.Name, folder.Name)) _conflictingParents.Add(sibling.ParentId);
        }
    }

    public string ProjectId { get; }
    public ChatFolderItemViewModel? Folder { get; }
    public IReadOnlyList<ChatHistoryItemV1> Chats { get; }
    public string Label => Folder?.Name ?? (Chats.Count == 1 ? Chats[0].Title : $"チャット {Chats.Count}件");

    private static bool SameName(string left, string right)
    {
        static char Fold(char c) => c is >= 'A' and <= 'Z' ? char.ToLowerInvariant(c) : c;
        return left.Length == right.Length && left.Select(Fold).SequenceEqual(right.Select(Fold));
    }

    public FolderDrop Evaluate(ChatSidebarItem? target)
    {
        if (Chats.Any(row => row.ProjectId != ProjectId))
            return new(null, "保存先が異なるため、一緒に移動できません");
        if (target == null) return new(null, "移動先のフォルダーに重ねてください");
        if (target.ProjectId != ProjectId) return new(null, "保存先が異なるため、この場所には移動できません");
        if (target.Chat != null) return new(null, "チャットには移動できません");

        var destination = target.Folder ?? ChatFolderItemViewModel.Unfiled;
        if (destination.Id != null && !_folders.ContainsKey(destination.Id))
            return new(null, "履歴を更新してください");
        if (Folder != null)
        {
            for (var current = destination; current.Id != null;)
            {
                if (current.Id == Folder.Id) return new(null, "自身や配下のフォルダーには移動できません");
                if (current.ParentId == null) break;
                if (!_folders.TryGetValue(current.ParentId, out var parent)) return new(null, "履歴を更新してください");
                current = parent;
            }
            if (_conflictingParents.Contains(destination.Id))
                return new(null, "同じ名前のフォルダーがあります", true);
        }
        if (Folder != null ? Folder.ParentId == destination.Id : Chats.All(row => row.FolderId == destination.Id))
            return new(null, "現在の保存先です", true);
        return new(destination, destination.Id == null ? $"{target.Title} の直下へ" : $"{destination.Path} へ", true);
    }
}
