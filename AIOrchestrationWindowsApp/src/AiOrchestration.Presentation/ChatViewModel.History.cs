using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;

namespace AiOrchestration.Presentation;

public sealed record ChatEditTarget(string Id, string Title, long Version, string ProjectId, string? FolderId);

public sealed partial class ChatViewModel
{
    private IReadOnlyList<ChatHistoryItemV1> _history = [];
    private long _historyReadVersion;
    private string _historyQuery = string.Empty;
    private string _pendingChatId = string.Empty;
    private string _activeChatTitle = "チャット";
    private int _chatEditInProgress;

    public AsyncCommand RefreshHistoryCommand { get; }

    public bool CanSwitchChat => !_disposed && !IsBusy && !IsRunActive && !IsWatching && !_needsRunLookup;

    public bool CanManageChat => IsConnected && ChatId.Length > 0 && CanSwitchChat;

    public async Task ChangeMessagesAsync(ChatMessageItemViewModel message, bool fork)
    {
        if (!CanManageChat || !message.IsEditable || !Messages.Contains(message)) return;
        var token = _lifetimeCancellation.Token;
        var id = ChatId;
        var version = ChatVersion;
        await SetBusyAsync(true);
        var committed = false;
        try
        {
            await ClearErrorAsync();
            var result = (await _client!.ChangeMessagesAsync(id, version, message.Id, fork, NewIdempotencyKey(), token)).Value;
            committed = true;
            var chat = (await _client.GetChatAsync(result.ChatId, token)).Value;
            var folders = (await _client.ListChatFoldersAsync(chat.ProjectId, token)).Value;
            var run = (await _client.GetChatRunContextAsync(chat.Id, token)).Value;
            await _dispatcher.EnqueueAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                var draft = Prompt;
                if (fork) HistoryQuery = string.Empty;
                ApplyWorkspace(chat, folders, run);
                Prompt = draft;
                StatusMessage = fork ? "新しいチャットに分岐しました。" : "メッセージを削除しました。";
            });
            if (run.RunId is not null && IsRunActive) await ReplaceWatcherAsync(run.RunId, run.LastSequence);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (committed || ex is HttpRequestException or OperationCanceledException)
                await ShowErrorAsync("CHAT_RELOAD_REQUIRED", "履歴を更新し、操作結果を確認してから続けてください。");
            else
                await ShowErrorAsync(ex);
        }
        finally { if (!_disposed) await SetBusyAsync(false); }
        if (committed && !_disposed) await ReadHistorySafelyAsync(token);
    }

    public async Task EditChatAsync(string id, Func<ChatEditTarget, Task> showDialogAsync)
    {
        if (!IsConnected || !CanSwitchChat || string.IsNullOrEmpty(id)) return;
        if (Interlocked.CompareExchange(ref _chatEditInProgress, 1, 0) != 0) return;
        var token = _lifetimeCancellation.Token;
        try
        {
            await ClearErrorAsync();
            var target = id == ChatId ? new ChatEditTarget(id, ActiveChatTitle, ChatVersion, ProjectId, ChatFolderId)
                : await ReadChatEditTargetAsync(id, token);
            if (!token.IsCancellationRequested) await showDialogAsync(target);
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) await ShowErrorAsync(ex); }
        finally { Interlocked.Exchange(ref _chatEditInProgress, 0); }
    }

    private async Task<ChatEditTarget> ReadChatEditTargetAsync(string id, CancellationToken token)
    {
        await SetBusyAsync(true);
        try
        {
            var chat = (await _client!.GetChatAsync(id, token)).Value;
            return new(chat.Id, chat.Title, chat.Version, chat.ProjectId, chat.ChatFolderId);
        }
        finally { if (!_disposed) await SetBusyAsync(false); }
    }

    public Task MoveHistoryChatAsync(string id,
        Func<ChatEditTarget, IReadOnlyList<ChatFolderItemViewModel>, Task<ChatFolderItemViewModel?>> chooseFolderAsync) =>
        EditChatAsync(id, async target =>
        {
            var token = _lifetimeCancellation.Token;
            await SetBusyAsync(true);
            try
            {
                var folders = (await _client!.ListChatFoldersAsync(target.ProjectId, token)).Value;
                var choices = CreateFolderChoices(folders);
                token.ThrowIfCancellationRequested();
                var selected = await chooseFolderAsync(target, choices);
                if (selected is null || selected.Id == target.FolderId || !choices.Contains(selected)) return;

                token.ThrowIfCancellationRequested();
                await MoveChatToFolderAsync(target.Id, target.Version, selected, token, choices);
            }
            finally { if (!_disposed) await SetBusyAsync(false); }
        });

    public async Task ChangeChatAsync(string id, long version, string? newTitle)
    {
        if (!IsConnected || !CanSwitchChat || string.IsNullOrEmpty(id)) return;
        var token = _lifetimeCancellation.Token;
        await SetBusyAsync(true);
        try
        {
            await ClearErrorAsync();
            if (newTitle != null)
            {
                var result = await _client!.RenameChatAsync(id, version, newTitle, token);
                await _dispatcher.EnqueueAsync(() =>
                {
                    if (ChatId == id)
                    {
                        ActiveChatTitle = result.Value.Title;
                        ChatVersion = result.Value.Version;
                    }
                    _history = _history.Select(item => item.Id == id ? item with { Title = result.Value.Title, Version = result.Value.Version } : item).ToArray();
                    StatusMessage = "チャットのタイトルを変更しました。";
                });
            }
            else
            {
                await _client!.DeleteChatAsync(id, version, token);
                await _dispatcher.EnqueueAsync(() =>
                {
                    if (ChatId == id) ClearDeletedChat();
                    _history = _history.Where(item => item.Id != id).ToArray();
                    StatusMessage = "チャットを削除しました。";
                });
            }
            await _dispatcher.EnqueueAsync(() =>
            {
                OnPropertyChanged(nameof(SidebarChats));
                OnPropertyChanged(nameof(FilteredHistory));
                OnPropertyChanged(nameof(HistoryHint));
            });
            await ReadHistorySafelyAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { await ShowErrorAsync(ex); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (!_disposed) await SetBusyAsync(false); }
    }

    private void ClearDeletedChat()
    {
        ChatId = ActiveBranchId = PendingChatId = RunId = RunState = Prompt = EditContent = string.Empty;
        ChatVersion = LastAppliedSequence = 0;
        ActiveChatTitle = "チャット";
        RunStateLabel = "未実行";
        ChatFolderId = null;
        SelectedMessage = null;
        SelectedSystemPromptVersion = null;
        SystemPromptVersions.Clear();
        Messages.Clear();
        RunEvents.Clear();
    }

    public string ActiveChatTitle
    {
        get => _activeChatTitle;
        private set => SetProperty(ref _activeChatTitle, value);
    }

    public string PendingChatId
    {
        get => _pendingChatId;
        set
        {
            if (SetProperty(ref _pendingChatId, value))
                LoadChatCommand.RaiseCanExecuteChanged();
        }
    }

    public string HistoryQuery
    {
        get => _historyQuery;
        set
        {
            if (SetProperty(ref _historyQuery, value))
            {
                if (!string.IsNullOrWhiteSpace(value)) _browsedFolder = null;
                OnPropertyChanged(nameof(BrowsingLabel));
                OnPropertyChanged(nameof(HasBrowsedFolder));
                OnPropertyChanged(nameof(FilteredHistory));
                OnPropertyChanged(nameof(HistoryHint));
            }
        }
    }

    public string HistoryHint => !IsConnected || FilteredHistory.Count > 0 ? string.Empty
        : HistoryQuery.Trim().Length > 0 ? "一致する会話がありません。"
        : _browsedFolder is not null ? "このフォルダーに会話はありません。" : "「新しいチャット」で会話を始めましょう。";

    public IReadOnlyList<ChatHistoryItemV1> FilteredHistory
    {
        get
        {
            var query = HistoryQuery.Trim();
            if (query.Length == 0)
                return _browsedFolder is null ? _history : _history.Where(item =>
                    item.ProjectId == ProjectId && item.FolderId == _browsedFolder.Id).ToArray();
            return _history.Where(item =>
                item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || HistoryLocation(item).Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
    }

    private async Task RefreshHistoryAsync(CancellationToken token)
    {
        await ClearErrorAsync();
        if (!_disposed) await ReadHistoryAsync(token, connectingClient: null, refreshActiveOutline: true);
    }

    private Task ReadHistorySafelyAsync(CancellationToken token) =>
        _disposed ? Task.CompletedTask : ReadHistoryAsync(token, connectingClient: null);

    private async Task ReadHistoryAsync(CancellationToken token, ILocalApiClient? connectingClient, bool refreshActiveOutline = false)
    {
        var version = Interlocked.Increment(ref _historyReadVersion);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeCancellation.Token);
        try
        {
            var items = new List<ChatHistoryItemV1>();
            ChatWorkspaceV1? workspace = null;
            string? cursor = null;
            do
            {
                var page = (await (connectingClient ?? _client!).ListHistoryAsync(cursor, linked.Token)).Value;
                if (cursor is null) workspace = page.Workspace;
                items.AddRange(page.Items);
                cursor = page.NextCursor;
            } while (cursor is not null);

            var outlines = new Dictionary<string, IReadOnlyList<ChatFolderItemViewModel>>();
            var client = connectingClient ?? _client!;
            var incompleteOutline = false;
            var activeProject = ProjectId;
            var projects = items.Select(row => row.ProjectId).OfType<string>().ToHashSet();
            if (workspace != null)
            {
                projects.Add(workspace.StandaloneId);
                projects.UnionWith(workspace.Projects.Select(project => project.Id));
            }
            if (refreshActiveOutline && activeProject.Length > 0) projects.Add(activeProject);
            else projects.Remove(activeProject);
            // Only initial connection batches independent reads. Refresh keeps its existing order.
            foreach (var batch in projects.Chunk(connectingClient is null ? 1 : 4))
            {
                linked.Token.ThrowIfCancellationRequested();
                var results = await Task.WhenAll(batch.Select(ReadOutlineAsync));
                for (var i = 0; i < batch.Length; i++)
                {
                    if (results[i] is { } folders)
                        outlines[batch[i]] = CreateFolderChoices(folders);
                    else
                        incompleteOutline = true;
                }
            }

            async Task<ChatFolderListResponseV1?> ReadOutlineAsync(string project)
            {
                try
                {
                    return (await client.ListChatFoldersAsync(project, linked.Token).ConfigureAwait(false)).Value;
                }
                catch (Exception ex) when (!linked.IsCancellationRequested &&
                    (ex is HttpRequestException or OperationCanceledException ||
                     ex is LocalApiException { StatusCode: System.Net.HttpStatusCode.NotFound }))
                {
                    // A missing or timed-out outline must not hide the rest of the history.
                    return null;
                }
            }

            await _dispatcher.EnqueueAsync(() =>
            {
                if (version != Volatile.Read(ref _historyReadVersion) || linked.IsCancellationRequested)
                {
                    return;
                }
                foreach (var id in _historyFolders.Keys.Where(id => id != activeProject && !projects.Contains(id)).ToArray())
                    _historyFolders.Remove(id);
                foreach (var outline in outlines) _historyFolders[outline.Key] = outline.Value;
                _history = items;
                StandaloneId = workspace?.StandaloneId;
                OnPropertyChanged(nameof(StandaloneId));
                if (refreshActiveOutline && activeProject == ProjectId && outlines.TryGetValue(activeProject, out var activeChoices))
                {
                    var selected = SelectedChatFolder;
                    var name = ChatFolderName;
                    var edited = name != (selected?.Id is null ? string.Empty : selected.Name);
                    ApplyFolderChoices(activeChoices, selected?.Id, invalidateHistoryReads: false);
                    if (edited) ChatFolderName = name;
                }
                else OnPropertyChanged(nameof(SidebarChats));
                OnPropertyChanged(nameof(FilteredHistory));
                OnPropertyChanged(nameof(HistoryHint));
            });
            if (incompleteOutline && version == Volatile.Read(ref _historyReadVersion) && !linked.IsCancellationRequested)
                await ShowErrorAsync("FOLDER_LIST_INCOMPLETE", "一部のフォルダーを取得できませんでした。「履歴を更新」で再取得してください。");
        }
        catch (OperationCanceledException) when (connectingClient is null && linked.IsCancellationRequested)
        {
            // A cancelled refresh leaves the last published list in place.
        }
        catch (OperationCanceledException) when (connectingClient is null)
        {
            if (version == Volatile.Read(ref _historyReadVersion) && !linked.IsCancellationRequested)
                await ShowErrorAsync("HISTORY_TIMEOUT", "履歴の取得がタイムアウトしました。「履歴を更新」で再取得してください。");
        }
        catch (Exception exception) when (connectingClient is null)
        {
            if (version == Volatile.Read(ref _historyReadVersion) && !linked.IsCancellationRequested)
            {
                await ShowErrorAsync(exception);
            }
        }
    }
}
