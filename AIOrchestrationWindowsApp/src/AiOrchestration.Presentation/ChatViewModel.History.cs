using AiOrchestration.Contracts.Conversations;

namespace AiOrchestration.Presentation;

public sealed partial class ChatViewModel
{
    private IReadOnlyList<ChatHistoryItemV1> _history = [];
    private long _historyReadVersion;
    private string _historyQuery = string.Empty;
    private string _pendingChatId = string.Empty;
    private string _activeChatTitle = "チャット";

    public AsyncCommand RefreshHistoryCommand { get; }

    public bool CanSwitchChat => !_disposed && !IsBusy && !IsRunActive && !IsWatching && !_needsRunLookup;

    public bool CanManageChat => IsConnected && ChatId.Length > 0 && CanSwitchChat;

    public async Task ChangeChatAsync(string id, long version, string? newTitle)
    {
        if (!CanManageChat || id != ChatId || version != ChatVersion) return;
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
                    ActiveChatTitle = result.Value.Title;
                    ChatVersion = result.Value.Version;
                    StatusMessage = "チャットのタイトルを変更しました。";
                });
            }
            else
            {
                await _client!.DeleteChatAsync(id, version, token);
                await _dispatcher.EnqueueAsync(() =>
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
                    _history = _history.Where(item => item.Id != id).ToArray();
                    OnPropertyChanged(nameof(FilteredHistory));
                    OnPropertyChanged(nameof(HistoryHint));
                    StatusMessage = "チャットを削除しました。";
                });
            }
            await ReadHistorySafelyAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { await ShowErrorAsync(ex); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { if (!_disposed) await SetBusyAsync(false); }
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
                OnPropertyChanged(nameof(FilteredHistory));
                OnPropertyChanged(nameof(HistoryHint));
            }
        }
    }

    public string HistoryHint => !IsConnected || FilteredHistory.Count > 0 ? string.Empty
        : HistoryQuery.Trim().Length > 0 ? "一致する会話がありません。"
        : "＋ からチャットを作成できます。";

    public IReadOnlyList<ChatHistoryItemV1> FilteredHistory
    {
        get
        {
            var query = HistoryQuery.Trim();
            return query.Length == 0 ? _history : _history.Where(item =>
                item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || item.ProjectName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (item.FolderName ?? "未分類").Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
    }

    private async Task RefreshHistoryAsync(CancellationToken token)
    {
        await ClearErrorAsync();
        await ReadHistorySafelyAsync(token);
    }

    private async Task ReadHistorySafelyAsync(CancellationToken token)
    {
        var version = Interlocked.Increment(ref _historyReadVersion);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeCancellation.Token);
        try
        {
            var items = new List<ChatHistoryItemV1>();
            string? cursor = null;
            do
            {
                var page = (await _client!.ListHistoryAsync(cursor, linked.Token)).Value;
                items.AddRange(page.Items);
                cursor = page.NextCursor;
            } while (cursor is not null);

            await _dispatcher.EnqueueAsync(() =>
            {
                if (version != Volatile.Read(ref _historyReadVersion) || linked.IsCancellationRequested)
                {
                    return;
                }
                _history = items;
                OnPropertyChanged(nameof(FilteredHistory));
                OnPropertyChanged(nameof(HistoryHint));
            });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (version == Volatile.Read(ref _historyReadVersion) && !linked.IsCancellationRequested)
            {
                await ShowErrorAsync(exception);
            }
        }
    }
}
