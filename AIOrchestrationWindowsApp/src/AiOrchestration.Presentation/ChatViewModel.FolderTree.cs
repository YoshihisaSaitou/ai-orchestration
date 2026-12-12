using AiOrchestration.Contracts.Conversations;

namespace AiOrchestration.Presentation;

public sealed partial class ChatViewModel
{
    private ChatFolderItemViewModel? _browsedFolder;

    private Task ReportOldFolderHostAsync() => ShowErrorAsync("HOST_UPDATE_REQUIRED",
        "フォルダーの階層操作には新しい Local Host が必要です。Host を更新して再接続してください。");

    public ChatFolderItemViewModel? BrowsedFolder => _browsedFolder;
    public bool HasBrowsedFolder => _browsedFolder is not null;
    public bool CanOrganizeFolders => IsConnected && CanSwitchChat && ProjectId.Length > 0;
    public static string HistoryLocation(string? path, string? name) => path ?? name ?? "未分類";
    public string BrowsingLabel => _browsedFolder?.Path ?? "すべての会話";
    public static string HistoryLocation(ChatHistoryItemV1 row) =>
        HistoryLocation(row.FolderPath, row.FolderName);

    public void BrowseFolder(ChatFolderItemViewModel? folder)
    {
        if (folder is not null) HistoryQuery = string.Empty;
        SetBrowsedFolder(folder);
    }

    private void SetBrowsedFolder(ChatFolderItemViewModel? folder)
    {
        _browsedFolder = folder;
        OnPropertyChanged(nameof(BrowsingLabel));
        OnPropertyChanged(nameof(HasBrowsedFolder));
        OnPropertyChanged(nameof(FilteredHistory));
        OnPropertyChanged(nameof(HistoryHint));
    }

    public Task CreateChatHereAsync(ChatFolderItemViewModel folder, string title) =>
        IsConnected && CanSwitchChat && ChatFolders.Contains(folder)
            ? CreateConversationAsync(_lifetimeCancellation.Token, ProjectId, folder.Id, title)
            : Task.CompletedTask;

    public Task CreateFolderHereAsync(ChatFolderItemViewModel? parent, string name) =>
        CreateFolderHereAsync(ProjectId, parent, name);

    public Task CreateChatHereAsync(string project, ChatFolderItemViewModel folder, string title) =>
        IsConnected && CanSwitchChat && project.Length > 0
            ? CreateConversationAsync(_lifetimeCancellation.Token, project, folder.Id, title)
            : Task.CompletedTask;

    public Task CreateFolderHereAsync(string project, ChatFolderItemViewModel? parent, string name) =>
        RunOrganizationActionAsync(async token =>
        {
            if (project.Length == 0) return;
            var outline = (await _client!.ListChatFoldersAsync(project, token)).Value;
            if (parent?.Id is not null && !outline.SupportsHierarchy)
            {
                await ReportOldFolderHostAsync();
                return;
            }
            if (parent?.Id is not null && !outline.Items.Any(f => f.Id == parent.Id)) return;
            var folder = (await _client!.CreateChatFolderAsync(project,
                new(name.Trim(), ParentFolderId: parent?.Id), NewIdempotencyKey(), token)).Value;
            var updated = (await _client.ListChatFoldersAsync(project, token)).Value;
            await _dispatcher.EnqueueAsync(() =>
            {
                if (project == ProjectId) ApplyFolders(updated, folder.Id);
                else
                {
                    Interlocked.Increment(ref _historyReadVersion);
                    _historyFolders[project] = CreateFolderChoices(updated);
                    OnPropertyChanged(nameof(SidebarChats));
                }
                StatusMessage = $"「{folder.Name}」を作成しました。";
            });
        });

    public Task ReparentFolderAsync(ChatFolderItemViewModel folder, ChatFolderItemViewModel parent) =>
        ReparentFolderAsync(ProjectId, folder, parent);

    public Task ReparentFolderAsync(string project, ChatFolderItemViewModel folder, ChatFolderItemViewModel parent) =>
        RunOrganizationActionAsync(async token =>
        {
            var server = (await _client!.ListChatFoldersAsync(project, token)).Value;
            if (!server.SupportsHierarchy)
            {
                await ReportOldFolderHostAsync();
                return;
            }
            if (folder.Id is null || folder.Version is null || folder.ParentId == parent.Id ||
                !FoldersForProject(project).Contains(folder) || !FoldersForProject(project).Contains(parent)) return;
            await _client!.UpdateChatFolderAsync(folder.Id, folder.Version.Value,
                new(folder.Name, folder.SortOrder, parent.Id, ChangeParent: true), token);
            if (project == ProjectId) await RefreshChatFoldersCoreAsync(folder.Id, token);
            await ReadHistorySafelyAsync(token);
            await _dispatcher.EnqueueAsync(() => StatusMessage = $"「{folder.Name}」を移動しました。");
        });

    public Task MoveSelectionAsync(IReadOnlyList<ChatHistoryItemV1> rows, string projectId,
        ChatFolderItemViewModel destination) => RunOrganizationActionAsync(token => MoveSelectionCoreAsync(rows, projectId, destination, token));

    public Task ChooseAndMoveSelectionAsync(IReadOnlyList<ChatHistoryItemV1> rows,
        Func<IReadOnlyList<ChatFolderItemViewModel>, Task<ChatFolderItemViewModel?>> choose) => RunOrganizationActionAsync(async token =>
    {
        if (rows.Count == 0) return;
        var project = rows[0].ProjectId;
        if (project is null)
        {
            await ReportOldFolderHostAsync();
            return;
        }
        if (rows.Any(r => r.ProjectId != project))
        {
            await ShowErrorAsync("CHAT_PROJECT_MISMATCH", "保存先が異なるため、一緒に移動できません。");
            return;
        }
        var choices = CreateFolderChoices((await _client!.ListChatFoldersAsync(project, token)).Value);
        var destination = await choose(choices);
        if (destination is not null && choices.Contains(destination))
            await MoveSelectionCoreAsync(rows, project, destination, token);
    });

    private async Task MoveSelectionCoreAsync(IReadOnlyList<ChatHistoryItemV1> rows, string projectId,
        ChatFolderItemViewModel destination, CancellationToken token)
    {
        if (rows.Count == 0) return;
        if (rows.Any(row => row.ProjectId != projectId))
        {
            await ShowErrorAsync("CHAT_PROJECT_MISMATCH", "保存先が異なるため、一緒に移動できません。");
            return;
        }
        var openRow = rows.FirstOrDefault(row => row.Id == ChatId);
        if (openRow is not null && openRow.Version != ChatVersion)
        {
            await ShowErrorAsync("PRECONDITION_FAILED", openRow.Version < ChatVersion
                ? "履歴を更新して、移動する会話を選び直してください。"
                : "開いている会話は別の操作で更新されました。下書きを控えて会話を開き直してください。");
            return;
        }
        var items = rows.Select(row => new ChatMoveItemV1(row.Id, row.Version)).ToArray();
        await _client!.MoveChatsAsync(projectId, new(destination.Id, items), NewIdempotencyKey(), token);
        var selectedIds = rows.Select(r => r.Id).ToHashSet();
        await _dispatcher.EnqueueAsync(() =>
        {
            if (selectedIds.Contains(ChatId) && ChatFolderId != destination.Id)
            {
                ChatVersion++;
                ChatFolderId = destination.Id;
            }
            var versions = items.ToDictionary(i => i.Id, i => i.Version);
            _history = _history.Select(row => selectedIds.Contains(row.Id)
                ? row with { FolderId = destination.Id, FolderName = destination.Id is null ? null : destination.Name,
                    FolderPath = destination.Id is null ? null : destination.Path,
                    Version = versions[row.Id] + (row.FolderId == destination.Id ? 0 : 1) }
                : row).ToArray();
            OnPropertyChanged(nameof(SidebarChats));
            OnPropertyChanged(nameof(FilteredHistory));
            OnPropertyChanged(nameof(HistoryHint));
            StatusMessage = $"{rows.Count}件の会話の保存先を「{destination.Path}」にしました。";
        });
        await ReadHistorySafelyAsync(token);
    }

    private async Task RunOrganizationActionAsync(Func<CancellationToken, Task> action)
    {
        if (!IsConnected || !CanSwitchChat) return;
        var token = _lifetimeCancellation.Token;
        await SetBusyAsync(true);
        try
        {
            await ClearErrorAsync();
            await action(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { await ShowErrorAsync(ex); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (!_disposed) await SetBusyAsync(false); }
    }
}
