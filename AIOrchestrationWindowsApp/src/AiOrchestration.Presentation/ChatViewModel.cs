using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Presentation;

public sealed partial class ChatViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private const int MaxReconnectAttempts = 3;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromMilliseconds(250);
    private static readonly IReadOnlyDictionary<string, string> StateLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["accepted"] = "受付・計画中",
            ["routing"] = "受付・計画中",
            ["planning"] = "受付・計画中",
            ["simple_execution"] = "実行中",
            ["executing"] = "実行中",
            ["revising"] = "実行中",
            ["criticizing"] = "Review・検証中",
            ["verifying"] = "Review・検証中",
            ["judging"] = "Review・検証中",
            ["awaiting_approval"] = "承認待ち",
            ["paused"] = "一時停止",
            ["completed"] = "完了",
            ["failed"] = "失敗",
            ["cancelled"] = "キャンセル",
        };

    private readonly Func<CancellationToken, Task<ILocalApiClient>> _connectionFactory;
    private readonly IUiDispatcher _dispatcher;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly CancellationTokenSource _lifetimeCancellation = new();
    private ILocalApiClient? _client;
    private CancellationTokenSource? _streamCancellation;
    private Task? _streamTask;
    private string _connectionStatus = "未接続";
    private string _chatTitle = "新しいチャット";
    private string _projectId = string.Empty;
    private string _chatId = string.Empty;
    private string? _chatFolderId;
    private string _chatFolderName = string.Empty;
    private string _activeBranchId = string.Empty;
    private string _prompt = string.Empty;
    private string _editContent = string.Empty;
    private string _reasoningMode = "model_default";
    private string _executionProfile = "balanced";
    private string _runId = string.Empty;
    private string _runState = string.Empty;
    private string _runStateLabel = "未実行";
    private string _statusMessage = "Local Hostへ接続してください。";
    private string _errorCode = string.Empty;
    private string _errorMessage = string.Empty;
    private long _chatVersion;
    private long _lastAppliedSequence;
    private bool _isConnected;
    private bool _isBusy;
    private bool _isWatching;
    private bool _needsRunLookup;
    private bool _isCompactLayout;
    private string _selectedPane = "conversation";
    private ChatMessageItemViewModel? _selectedMessage;
    private SystemPromptVersionItemViewModel? _selectedSystemPromptVersion;
    private ChatFolderItemViewModel? _selectedChatFolder;
    private bool _disposed;

    public ChatViewModel(
        Func<CancellationToken, Task<ILocalApiClient>> connectionFactory,
        IUiDispatcher dispatcher,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _delay = delay ?? Task.Delay;

        RefreshHistoryCommand = CreateCommand(RefreshHistoryAsync, () => IsConnected && !_disposed && !IsBusy);
        ConnectCommand = CreateCommand(ConnectAsync, () => !_disposed && !IsConnected && !IsBusy);
        QuickChatCommand = CreateCommand(token => CreateConversationAsync(token, title: "新しいチャット"), () => CanSwitchChat);
        CreateConversationCommand = CreateCommand(token => CreateConversationAsync(token), () => CanSwitchChat);
        LoadChatCommand = CreateCommand(LoadChatAsync, () => CanSwitchChat && !string.IsNullOrWhiteSpace(PendingChatId));
        SendMessageCommand = CreateCommand(
            SendMessageAsync,
            () => CanSwitchChat
                && IsConnected
                && !string.IsNullOrWhiteSpace(ChatId)
                && !string.IsNullOrWhiteSpace(Prompt));
        CancelRunCommand = new AsyncCommand(
            () => !_disposed && IsConnected && !IsBusy && IsRunActive ? RunId : null,
            CancelRunAsync,
            exception => _ = ShowUnexpectedErrorAsync(exception));
        ReconnectEventsCommand = CreateCommand(
            ReconnectEventsAsync,
            () => !_disposed && IsConnected && !IsBusy && (IsRunActive || _needsRunLookup) && !IsWatching);
        EditMessageCommand = CreateCommand(
            EditMessageAsync,
            () => CanMutateSelectedMessage() && !string.IsNullOrWhiteSpace(EditContent));
        RegenerateMessageCommand = CreateCommand(
            RegenerateMessageAsync,
            CanMutateSelectedMessage);
        ShowConversationPaneCommand = CreateCommand(
            _ => SelectPaneAsync("conversation"),
            () => !_disposed && SelectedPane != "conversation");
        ShowRunPaneCommand = CreateCommand(
            _ => SelectPaneAsync("run"),
            () => !_disposed && SelectedPane != "run");
        RefreshChatFoldersCommand = CreateCommand(
            RefreshChatFoldersAsync,
            () => CanManageChatFolders());
        CreateChatFolderCommand = CreateCommand(
            CreateChatFolderAsync,
            () => CanManageChatFolders() && !string.IsNullOrWhiteSpace(ChatFolderName));
        RenameChatFolderCommand = CreateCommand(
            RenameChatFolderAsync,
            () => CanManageSelectedChatFolder() && !string.IsNullOrWhiteSpace(ChatFolderName));
        DeleteChatFolderCommand = CreateCommand(
            DeleteChatFolderAsync,
            CanManageSelectedChatFolder);
        MoveChatCommand = CreateCommand(
            MoveChatAsync,
            () => CanManageChatFolders() && !string.IsNullOrWhiteSpace(ChatId) && SelectedChatFolder is not null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ChatMessageItemViewModel> Messages { get; } = [];

    public ObservableCollection<RunEventItemViewModel> RunEvents { get; } = [];

    public ObservableCollection<SystemPromptVersionItemViewModel> SystemPromptVersions { get; } = [];

    public ObservableCollection<ChatFolderItemViewModel> ChatFolders { get; } = [];

    public IReadOnlyList<string> ReasoningModes { get; } = ["model_default", "enabled", "disabled"];

    public IReadOnlyList<string> ExecutionProfiles { get; } = ["quality", "balanced", "speed", "low_resource"];

    public AsyncCommand ConnectCommand { get; }

    public AsyncCommand QuickChatCommand { get; }

    public AsyncCommand CreateConversationCommand { get; }

    public AsyncCommand LoadChatCommand { get; }

    public AsyncCommand SendMessageCommand { get; }

    public AsyncCommand CancelRunCommand { get; }

    public AsyncCommand ReconnectEventsCommand { get; }

    public AsyncCommand EditMessageCommand { get; }

    public AsyncCommand RegenerateMessageCommand { get; }

    public AsyncCommand ShowConversationPaneCommand { get; }

    public AsyncCommand ShowRunPaneCommand { get; }

    public AsyncCommand RefreshChatFoldersCommand { get; }

    public AsyncCommand CreateChatFolderCommand { get; }

    public AsyncCommand RenameChatFolderCommand { get; }

    public AsyncCommand DeleteChatFolderCommand { get; }

    public AsyncCommand MoveChatCommand { get; }

    public string ConnectionStatus
    {
        get => _connectionStatus;
        private set => SetProperty(ref _connectionStatus, value);
    }

    public string ChatTitle
    {
        get => _chatTitle;
        set => SetProperty(ref _chatTitle, value);
    }

    public string ProjectId
    {
        get => _projectId;
        private set => SetProperty(ref _projectId, value);
    }

    public string ChatId
    {
        get => _chatId;
        private set
        {
            if (SetProperty(ref _chatId, value))
            {
                OnPropertyChanged(nameof(HasChat));
                OnPropertyChanged(nameof(KnowledgeLabel));
                RefreshCommands();
            }
        }
    }

    public Func<string, bool>? SearchEnabledFor { get; init; }

    private readonly Dictionary<string, RagSelectionV1> _knowledge = new();
    public RagSelectionV1? Knowledge => _knowledge.GetValueOrDefault(ChatId);
    public string KnowledgeLabel => Knowledge is { } k ? $"資料 {k.SourceIds.Length}件 · {k.Mode}" : "ナレッジ";

    public void SetKnowledge(string chatId, RagSelectionV1? selection)
    {
        if (selection == null) _knowledge.Remove(chatId);
        else _knowledge[chatId] = selection;
        OnPropertyChanged(nameof(KnowledgeLabel));
    }

    public bool HasChat => ChatId.Length > 0;

    public long ChatVersion
    {
        get => _chatVersion;
        private set => SetProperty(ref _chatVersion, value);
    }

    public string? ChatFolderId
    {
        get => _chatFolderId;
        private set
        {
            if (SetProperty(ref _chatFolderId, value))
            {
                OnPropertyChanged(nameof(ChatFolderSummary));
            }
        }
    }

    public string ChatFolderSummary => ChatFolderId is null
        ? "未分類"
        : ChatFolders.FirstOrDefault(item => item.Id == ChatFolderId)?.Path ?? ChatFolderId;

    public string ChatFolderName
    {
        get => _chatFolderName;
        set
        {
            if (SetProperty(ref _chatFolderName, value))
            {
                RefreshCommands();
            }
        }
    }

    public ChatFolderItemViewModel? SelectedChatFolder
    {
        get => _selectedChatFolder;
        set
        {
            if (SetProperty(ref _selectedChatFolder, value))
            {
                ChatFolderName = value?.Id is null ? string.Empty : value.Name;
                RefreshCommands();
            }
        }
    }

    public string ActiveBranchId
    {
        get => _activeBranchId;
        private set
        {
            if (SetProperty(ref _activeBranchId, value))
            {
                OnPropertyChanged(nameof(ActiveBranchSummary));
            }
        }
    }

    public string ActiveBranchSummary => string.IsNullOrWhiteSpace(ActiveBranchId)
        ? "Branch未選択"
        : $"Active Branch: {ActiveBranchId}";

    public string Prompt
    {
        get => _prompt;
        set
        {
            if (SetProperty(ref _prompt, value))
            {
                RefreshCommands();
            }
        }
    }

    public string EditContent
    {
        get => _editContent;
        set
        {
            if (SetProperty(ref _editContent, value))
            {
                RefreshCommands();
            }
        }
    }

    public ChatMessageItemViewModel? SelectedMessage
    {
        get => _selectedMessage;
        set
        {
            if (SetProperty(ref _selectedMessage, value))
            {
                EditContent = value?.Content ?? string.Empty;
                RefreshCommands();
            }
        }
    }

    public SystemPromptVersionItemViewModel? SelectedSystemPromptVersion
    {
        get => _selectedSystemPromptVersion;
        set => SetProperty(ref _selectedSystemPromptVersion, value);
    }

    public string ReasoningMode
    {
        get => _reasoningMode;
        set => SetProperty(ref _reasoningMode, value);
    }

    public string ExecutionProfile
    {
        get => _executionProfile;
        set => SetProperty(ref _executionProfile, value);
    }

    public string RunId
    {
        get => _runId;
        private set
        {
            if (SetProperty(ref _runId, value)) RunFailure = string.Empty;
        }
    }

    private string _runFailure = string.Empty;
    public string RunFailure
    {
        get => _runFailure;
        private set
        {
            if (SetProperty(ref _runFailure, value)) OnPropertyChanged(nameof(HasRunFailure));
        }
    }
    public bool HasRunFailure => RunFailure.Length > 0;

    public string RunState
    {
        get => _runState;
        private set
        {
            if (SetProperty(ref _runState, value))
            {
                if (value != "failed") RunFailure = string.Empty;
                RunStateLabel = MapStateLabel(value);
                OnPropertyChanged(nameof(IsRunActive));
                RefreshCommands();
            }
        }
    }

    public string RunStateLabel
    {
        get => _runStateLabel;
        private set => SetProperty(ref _runStateLabel, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public void ReportWebReferenceFailure() =>
        StatusMessage = "参照先を開けませんでした。既定のブラウザの設定を確認してください。";

    public void ReportCopyResult(bool copied) =>
        StatusMessage = copied ? "本文をコピーしました。" : "コピーできませんでした。もう一度お試しください。";

    public string ErrorCode
    {
        get => _errorCode;
        private set => SetProperty(ref _errorCode, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public string VisibleError => string.IsNullOrEmpty(ErrorMessage)
        ? string.Empty
        : $"{ErrorCode}: {ErrorMessage}";

    public long LastAppliedSequence
    {
        get => _lastAppliedSequence;
        private set => SetProperty(ref _lastAppliedSequence, value);
    }

    public bool IsConnected
    {
        get => _isConnected;
        private set
        {
            if (SetProperty(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(NeedsConnection));
                OnPropertyChanged(nameof(HistoryHint));
                RefreshCommands();
            }
        }
    }

    public bool NeedsConnection => !IsConnected;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshCommands();
            }
        }
    }

    public bool IsWatching
    {
        get => _isWatching;
        private set
        {
            if (SetProperty(ref _isWatching, value))
            {
                RefreshCommands();
            }
        }
    }

    public bool IsCompactLayout
    {
        get => _isCompactLayout;
        private set
        {
            if (SetProperty(ref _isCompactLayout, value))
            {
                RefreshCommands();
            }
        }
    }

    public string SelectedPane
    {
        get => _selectedPane;
        private set
        {
            if (SetProperty(ref _selectedPane, value))
            {
                RefreshCommands();
            }
        }
    }

    public bool IsRunActive => !string.IsNullOrWhiteSpace(RunId) && !IsTerminal(RunState);

    internal Task CurrentStreamTask => _streamTask ?? Task.CompletedTask;

    public void SetCompactLayout(bool value)
    {
        IsCompactLayout = value;
        OnPropertyChanged(nameof(SelectedPane));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RefreshCommands();
        _lifetimeCancellation.Cancel();
        await StopWatchingAsync();
        _lifetimeCancellation.Dispose();
    }

    private AsyncCommand CreateCommand(Func<CancellationToken, Task> execute, Func<bool> canExecute) =>
        new(execute, canExecute, exception => _ = ShowUnexpectedErrorAsync(exception));

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _lifetimeCancellation.Token);
        await SetBusyAsync(true, "Local Hostへ接続しています…");
        await ClearErrorAsync();
        await _dispatcher.EnqueueAsync(() => ConnectionStatus = "接続中");
        try
        {
            var client = await _connectionFactory(linked.Token);
            await ReadHistoryAsync(linked.Token, client);
            linked.Token.ThrowIfCancellationRequested();
            await _dispatcher.EnqueueAsync(() =>
            {
                _client = client;
                IsConnected = true;
                ConnectionStatus = "接続済み";
                StatusMessage = "接続しました。会話履歴を開くか、「新しいチャット」を選んでください。";
            });
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            if (!_lifetimeCancellation.IsCancellationRequested)
            {
                await ShowErrorAsync("OPERATION_CANCELLED", "接続をキャンセルしました。");
                await _dispatcher.EnqueueAsync(() => ConnectionStatus = "接続失敗");
            }
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(exception);
            await _dispatcher.EnqueueAsync(() => ConnectionStatus = "接続失敗");
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task CreateConversationAsync(CancellationToken commandToken, string? targetProjectId = null,
        string? folderId = null, string? title = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(commandToken, _lifetimeCancellation.Token);
        var cancellationToken = linked.Token;
        if (!await EnsureConnectedAsync(cancellationToken))
        {
            return;
        }

        title ??= ChatTitle;
        if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > 300)
        {
            await ShowErrorAsync("CHAT_INPUT_INVALID", "チャット名は1～300文字で入力してください。");
            return;
        }

        await SetBusyAsync(true, "チャットを作成しています…");
        await ClearErrorAsync();
        try
        {
            var projectId = targetProjectId ?? StandaloneId;
            if (projectId is null)
            {
                await ReportOldWorkspaceHostAsync();
                return;
            }
            // Fetch related data before creating the chat so a failed read cannot leave a duplicate on retry.
            var folders = (await _client!.ListChatFoldersAsync(projectId, cancellationToken)).Value;
            if (folderId is not null && !folders.SupportsHierarchy)
            {
                await ReportOldFolderHostAsync();
                return;
            }
            var chat = await _client!.CreateChatAsync(
                projectId,
                new CreateChatRequestV1(title.Trim(), folderId),
                NewIdempotencyKey(),
                cancellationToken);
            await _dispatcher.EnqueueAsync(() =>
            {
                if (_disposed) return;
                HistoryQuery = string.Empty;
                BrowseFolder(null);
                ChatTitle = "新しいチャット";
                ApplyWorkspace(chat.Value, folders, ChatRunContextV1.Empty);
                StatusMessage = "新しいチャットを作成しました。";
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException)
        {
            await ShowErrorAsync("LOCAL_HOST_TIMEOUT", "チャット作成の応答がありません。履歴を更新して作成結果を確認してください。");
            return;
        }
        catch (Exception exception)
        {
            await ShowErrorAsync(exception);
            return;
        }
        finally
        {
            if (!_disposed) await SetBusyAsync(false);
        }
        await ReadHistorySafelyAsync(cancellationToken);
    }

    private async Task LoadChatAsync(CancellationToken commandToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(commandToken, _lifetimeCancellation.Token);
        var cancellationToken = linked.Token;
        if (!await EnsureConnectedAsync(cancellationToken))
        {
            return;
        }

        await SetBusyAsync(true, "Chatを読み込んでいます…");
        await ClearErrorAsync();
        try
        {
            var chatId = PendingChatId.Trim();
            var run = (await _client!.GetChatRunContextAsync(chatId, cancellationToken)).Value;
            var chat = (await _client.GetChatAsync(chatId, cancellationToken)).Value;
            var folders = (await _client.ListChatFoldersAsync(chat.ProjectId, cancellationToken)).Value;

            await _dispatcher.EnqueueAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ApplyWorkspace(chat, folders, run);
                StatusMessage = "Chatを読み込みました。";
            });
            if (run.RunId is not null && IsRunActive)
            {
                await ReplaceWatcherAsync(run.RunId, run.LastSequence);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!_disposed)
            {
                await _dispatcher.EnqueueAsync(() => StatusMessage = "Chatの読み込みをキャンセルしました。");
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task SendMessageAsync(CancellationToken cancellationToken)
    {
        if (!await EnsureConnectedAsync(cancellationToken))
        {
            return;
        }

        var content = Prompt.Trim();
        if (content.Length == 0)
        {
            await ShowErrorAsync("MESSAGE_REQUIRED", "送信するメッセージを入力してください。");
            return;
        }

        var search = SearchEnabledFor?.Invoke(ChatId) == true;
        await SetBusyAsync(true, search ? "Web検索中…" : "Runを開始しています…");
        await ClearErrorAsync();
        try
        {
            var request = new AppendMessageRequestV1("user", content, "internal", [])
            {
                WebSearch = search,
                Rag = Knowledge,
                SystemPromptVersionId = SelectedSystemPromptVersion?.Id,
                ReasoningMode = ReasoningMode,
                ExecutionProfile = ExecutionProfile,
                ClientRequestId = $"desktop_{Guid.CreateVersion7():N}",
            };
            var response = await _client!.AppendMessageAsync(
                ChatId,
                ChatVersion,
                request,
                NewIdempotencyKey(),
                cancellationToken);
            await _dispatcher.EnqueueAsync(() =>
            {
                ChatVersion = response.Value.ChatVersion;
                ActiveBranchId = response.Value.BranchId;
                ApplyAcceptedRun(response.Value);
                Messages.Add(new ChatMessageItemViewModel(
                    response.Value.MessageId,
                    response.Value.BranchId,
                    "user",
                    "あなた",
                    content,
                    null));
                Prompt = string.Empty;
                StatusMessage = "Runを受け付けました。進捗を監視しています。";
            });
            await ReplaceWatcherAsync(response.Value.RunId, 0);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task RefreshChatFoldersAsync(CancellationToken cancellationToken)
    {
        await SetBusyAsync(true, "フォルダーを更新しています…");
        await ClearErrorAsync();
        try
        {
            await RefreshChatFoldersCoreAsync(SelectedChatFolder?.Id ?? ChatFolderId, cancellationToken);
            await _dispatcher.EnqueueAsync(() => StatusMessage = "フォルダー一覧を更新しました。");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task CreateChatFolderAsync(CancellationToken cancellationToken)
    {
        var name = ChatFolderName.Trim();
        await SetBusyAsync(true, "フォルダーを作成しています…");
        await ClearErrorAsync();
        try
        {
            var response = await _client!.CreateChatFolderAsync(
                ProjectId,
                new CreateChatFolderRequestV1(name),
                NewIdempotencyKey(),
                cancellationToken);
            await RefreshChatFoldersCoreAsync(response.Value.Id, cancellationToken);
            await _dispatcher.EnqueueAsync(() => StatusMessage = "フォルダーを作成しました。");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task RenameChatFolderAsync(CancellationToken cancellationToken)
    {
        var selected = SelectedChatFolder!;
        var name = ChatFolderName.Trim();
        await SetBusyAsync(true, "フォルダー名を変更しています…");
        await ClearErrorAsync();
        try
        {
            var response = await _client!.UpdateChatFolderAsync(
                selected.Id!,
                selected.Version!.Value,
                new UpdateChatFolderRequestV1(name, selected.SortOrder),
                cancellationToken);
            await RefreshChatFoldersCoreAsync(response.Value.Id, cancellationToken);
            await _dispatcher.EnqueueAsync(() => StatusMessage = "フォルダー名を変更しました。");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
            return;
        }
        finally
        {
            await SetBusyAsync(false);
        }
        await ReadHistorySafelyAsync(cancellationToken);
    }

    private async Task DeleteChatFolderAsync(CancellationToken cancellationToken)
    {
        var selected = SelectedChatFolder!;
        await SetBusyAsync(true, "空のフォルダーを削除しています…");
        await ClearErrorAsync();
        try
        {
            _ = await _client!.DeleteChatFolderAsync(selected.Id!, selected.Version!.Value, cancellationToken);
            await RefreshChatFoldersCoreAsync(null, cancellationToken);
            await _dispatcher.EnqueueAsync(() => StatusMessage = "空のフォルダーを削除しました。");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task MoveChatAsync(CancellationToken cancellationToken)
    {
        var selected = SelectedChatFolder!;
        await SetBusyAsync(true, "チャットを移動しています…");
        await ClearErrorAsync();
        try
        {
            await MoveChatToFolderAsync(ChatId, ChatVersion, selected, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
            return;
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task MoveChatToFolderAsync(string chatId, long version, ChatFolderItemViewModel selected,
        CancellationToken cancellationToken, IReadOnlyList<ChatFolderItemViewModel>? choices = null)
    {
        var chat = (await _client!.MoveChatAsync(chatId, version, new MoveChatRequestV1(selected.Id), cancellationToken)).Value;
        await _dispatcher.EnqueueAsync(() =>
        {
            if (chatId == ChatId)
            {
                var previousFolderId = ChatFolderId;
                ChatVersion = chat.Version;
                ChatFolderId = chat.ChatFolderId;
                if (choices is not null)
                {
                    var selectedId = SelectedChatFolder?.Id;
                    var nameDraft = ChatFolderName;
                    var nameEdited = nameDraft != (selectedId is null ? string.Empty : SelectedChatFolder!.Name);
                    var followChat = selectedId == previousFolderId && !nameEdited;
                    ApplyFolderChoices(choices, followChat ? chat.ChatFolderId : selectedId);
                    if (nameEdited) ChatFolderName = nameDraft;
                }
            }
            var folderName = selected.Id is null ? null : selected.Name;
            _history = _history.Select(item => item.Id == chatId ? item with { FolderName = folderName, FolderId = selected.Id, FolderPath = selected.Id is null ? null : selected.Path, Version = chat.Version } : item).ToArray();
            OnPropertyChanged(nameof(SidebarChats));
            OnPropertyChanged(nameof(FilteredHistory));
            OnPropertyChanged(nameof(HistoryHint));
            StatusMessage = $"チャットを「{selected.Name}」へ移動しました。";
        });
        await ReadHistorySafelyAsync(cancellationToken);
    }

    private async Task RefreshChatFoldersCoreAsync(string? selectedFolderId, CancellationToken cancellationToken)
    {
        var response = await _client!.ListChatFoldersAsync(ProjectId, cancellationToken);
        await _dispatcher.EnqueueAsync(() => ApplyFolders(response.Value, selectedFolderId));
    }

    private static IReadOnlyList<ChatFolderItemViewModel> CreateFolderChoices(ChatFolderListResponseV1 folders)
    {
        var byId = folders.Items.ToDictionary(f => f.Id);
        var choices = new List<ChatFolderItemViewModel> { ChatFolderItemViewModel.Unfiled };
        foreach (var folder in folders.Items)
        {
            var names = new Stack<string>();
            for (var ancestor = folder; ancestor != null; ancestor = ancestor.ParentFolderId is null ? null : byId[ancestor.ParentFolderId])
                names.Push(ancestor.Name);
            choices.Add(new(folder.Id, folder.Name, folder.SortOrder, folder.Version, folder.ParentFolderId, string.Join(" › ", names)));
        }
        return choices;
    }

    private void ApplyFolders(ChatFolderListResponseV1 folders, string? selectedFolderId)
    {
        ApplyFolderChoices(CreateFolderChoices(folders), selectedFolderId);
    }

    private void ApplyFolderChoices(IReadOnlyList<ChatFolderItemViewModel> choices, string? selectedFolderId, bool invalidateHistoryReads = true)
    {
        if (invalidateHistoryReads) Interlocked.Increment(ref _historyReadVersion);
        if (ProjectId.Length > 0) _historyFolders[ProjectId] = choices;
        ChatFolders.Clear();
        foreach (var folder in choices) ChatFolders.Add(folder);
        SelectedChatFolder = ChatFolders.FirstOrDefault(item => item.Id == selectedFolderId) ?? ChatFolderItemViewModel.Unfiled;
        if (_browsedFolder is not null)
            SetBrowsedFolder(choices.FirstOrDefault(f => f.Id == _browsedFolder.Id));
        OnPropertyChanged(nameof(ChatFolderSummary));
        OnPropertyChanged(nameof(ChatFolders));
        OnPropertyChanged(nameof(SidebarChats));
    }

    private async Task EditMessageAsync(CancellationToken cancellationToken)
    {
        if (!await EnsureConnectedAsync(cancellationToken))
        {
            return;
        }

        var target = SelectedMessage;
        var replacement = EditContent.Trim();
        if (target is null || !target.IsEditable || replacement.Length == 0)
        {
            await ShowErrorAsync("EDIT_INPUT_INVALID", "編集対象と置換後のメッセージを指定してください。");
            return;
        }

        var search = target.Role == "user" && SearchEnabledFor?.Invoke(ChatId) == true;
        await SetBusyAsync(true, "編集メッセージから新しいBranchを作成しています…");
        await ClearErrorAsync();
        try
        {
            var request = new EditMessageRequestV1(replacement, [])
            {
                TargetBranchId = target.BranchId,
                ExpectedMessageId = target.Id,
                WebSearch = search,
                Rag = Knowledge,
                SystemPromptVersionId = SelectedSystemPromptVersion?.Id,
                ReasoningMode = ReasoningMode,
                ExecutionProfile = ExecutionProfile,
            };
            var response = await _client!.EditMessageAsync(
                target.Id,
                ChatVersion,
                request,
                NewIdempotencyKey(),
                cancellationToken);

            await _dispatcher.EnqueueAsync(() =>
            {
                var source = Messages.ToList();
                var targetIndex = source.IndexOf(target);
                if (targetIndex < 0)
                {
                    throw new InvalidOperationException("The selected message is no longer in the active conversation.");
                }

                var replacementItem = new ChatMessageItemViewModel(
                    response.Value.MessageId,
                    response.Value.BranchId,
                    target.Role,
                    target.DisplayRole,
                    replacement,
                    target.Id);
                Messages.Clear();
                foreach (var message in source.Take(targetIndex))
                {
                    Messages.Add(message);
                }

                Messages.Add(replacementItem);
                ChatVersion = response.Value.ChatVersion;
                ActiveBranchId = response.Value.BranchId;
                SelectedMessage = replacementItem;
                ApplyAcceptedRun(response.Value);
                StatusMessage = "編集を受け付け、新しいBranchへ切り替えました。";
            });
            await ReplaceWatcherAsync(response.Value.RunId, 0);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task RegenerateMessageAsync(CancellationToken cancellationToken)
    {
        if (!await EnsureConnectedAsync(cancellationToken))
        {
            return;
        }

        var target = SelectedMessage;
        if (target is null || !target.IsEditable)
        {
            await ShowErrorAsync("REGENERATION_TARGET_INVALID", "再生成するメッセージを選択してください。");
            return;
        }

        var search = SearchEnabledFor?.Invoke(ChatId) == true;
        await SetBusyAsync(true, "選択メッセージから新しいBranchを再生成しています…");
        await ClearErrorAsync();
        try
        {
            var request = new RegenerateMessageRequestV1
            {
                TargetBranchId = target.BranchId,
                ExpectedMessageId = target.Id,
                WebSearch = search,
                Rag = Knowledge,
                SystemPromptVersionId = SelectedSystemPromptVersion?.Id,
                ReasoningMode = ReasoningMode,
                ExecutionProfile = ExecutionProfile,
            };
            var response = await _client!.RegenerateMessageAsync(
                target.Id,
                ChatVersion,
                request,
                NewIdempotencyKey(),
                cancellationToken);

            await _dispatcher.EnqueueAsync(() =>
            {
                var source = Messages.ToList();
                var targetIndex = source.IndexOf(target);
                if (targetIndex < 0)
                {
                    throw new InvalidOperationException("The selected message is no longer in the active conversation.");
                }

                Messages.Clear();
                foreach (var message in source.Take(target.IsAnswer ? targetIndex : targetIndex + 1))
                {
                    Messages.Add(message);
                }

                ChatVersion = response.Value.ChatVersion;
                ActiveBranchId = response.Value.BranchId;
                SelectedMessage = null;
                ApplyAcceptedRun(response.Value);
                StatusMessage = "再生成を受け付け、新しいBranchへ切り替えました。";
            });
            await ReplaceWatcherAsync(response.Value.RunId, 0);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception);
        }
        finally
        {
            await SetBusyAsync(false);
        }
    }

    private async Task CancelRunAsync(string targetRunId, CancellationToken cancellationToken)
    {
        if (_client is null || _disposed)
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCancellation.Token);
        try
        {
            await _dispatcher.EnqueueAsync(() =>
            {
                if (!_disposed && RunId == targetRunId)
                {
                    ClearError();
                    StatusMessage = "Runをキャンセルしています…";
                }
            });
            var response = await _client.CancelRunAsync(targetRunId, NewIdempotencyKey(), linked.Token);
            // The stream may already have handed off to the next Run while the request was in flight.
            await _dispatcher.EnqueueAsync(() =>
            {
                if (!_disposed && RunId == targetRunId && IsRunActive)
                {
                    ApplyRunSnapshot(response.Value);
                }
            });
            if (!_disposed && RunId == targetRunId && _needsRunLookup && !IsWatching)
            {
                await ReplaceWatcherAsync(targetRunId, LastAppliedSequence);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await ShowErrorAsync(exception, targetRunId);
        }
    }

    private async Task ReconnectEventsAsync(CancellationToken cancellationToken)
    {
        if (_client is null || !(IsRunActive || _needsRunLookup))
        {
            return;
        }

        await ClearErrorAsync();
        await _dispatcher.EnqueueAsync(() => StatusMessage = $"sequence {LastAppliedSequence} から再接続しています…");
        await ReplaceWatcherAsync(RunId, LastAppliedSequence);
    }

    private async Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_client is not null && IsConnected)
        {
            return true;
        }

        await ConnectAsync(cancellationToken);
        return _client is not null && IsConnected;
    }

    private async Task ReplaceWatcherAsync(string runId, long afterSequence)
    {
        await StopWatchingAsync();
        if (_disposed)
        {
            return;
        }

        _streamCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
        _streamTask = WatchRunAsync(runId, afterSequence, _streamCancellation.Token);
    }

    private async Task StopWatchingAsync()
    {
        var cancellation = _streamCancellation;
        var streamTask = _streamTask;
        _streamCancellation = null;
        _streamTask = null;
        if (cancellation is null)
        {
            return;
        }

        await cancellation.CancelAsync();
        if (streamTask is not null)
        {
            try
            {
                await streamTask;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
        }

        cancellation.Dispose();
    }

    private async Task WatchRunAsync(string runId, long cursor, CancellationToken cancellationToken)
    {
        await _dispatcher.EnqueueAsync(() => IsWatching = true);
        var reconnectAttempt = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (_needsRunLookup)
                    {
                        var chatId = ChatId;
                        var next = (await _client!.GetChatRunContextAsync(chatId, cancellationToken)).Value;
                        var chat = (await _client.GetChatAsync(chatId, cancellationToken)).Value;
                        await _dispatcher.EnqueueAsync(() =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (ChatId != chatId) return;
                            if (chat.Version >= ChatVersion)
                            {
                                ActiveBranchId = chat.ActiveBranchId;
                                ChatVersion = chat.Version;
                                SelectedMessage = null;
                                ApplyConversationMessages(chat);
                            }
                            if (next.RunId == RunId && next.State == "failed" && RunState == "failed"
                                && (next.Failure != null || !HasRunFailure))
                                RunFailure = RunFailureText.Format(next.Failure);
                            if (next.RunId is not null && next.State is not null && !IsTerminal(next.State))
                            {
                                runId = next.RunId;
                                cursor = next.LastSequence;
                                RunEvents.Clear();
                                LastAppliedSequence = cursor;
                                RunId = runId;
                                RunState = next.State;
                                StatusMessage = $"Runの状態: {RunStateLabel}";
                            }
                            _needsRunLookup = false;
                            RefreshCommands();
                        });
                        if (!IsRunActive)
                        {
                            return;
                        }
                        reconnectAttempt = 0;
                    }
                    await foreach (var runEvent in _client!.WatchRunEventsAsync(runId, cursor, cancellationToken))
                    {
                        if (runEvent.Sequence <= cursor)
                        {
                            continue;
                        }

                        cursor = runEvent.Sequence;
                        reconnectAttempt = 0;
                        await ApplyRunEventAsync(runEvent);
                    }

                    var snapshot = await _client.GetRunAsync(runId, cancellationToken);
                    await _dispatcher.EnqueueAsync(() => ApplyRunSnapshot(snapshot.Value));
                    if (_needsRunLookup)
                    {
                        continue;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (IsRetryableStreamFailure(exception))
                {
                    reconnectAttempt++;
                    if (reconnectAttempt > MaxReconnectAttempts)
                    {
                        await ShowErrorAsync(
                            "RUN_STREAM_RECONNECT_EXHAUSTED",
                            _needsRunLookup
                                ? "このChatに未完了のRunがあるか確認できません。進捗へ再接続してください。"
                                : $"進捗接続を再開できません。RunはHost上で継続しています。最後のsequence: {cursor}");
                        return;
                    }

                    await _dispatcher.EnqueueAsync(() =>
                        StatusMessage = $"進捗接続が切断されました。sequence {cursor} から再接続します（{reconnectAttempt}/{MaxReconnectAttempts}）。");
                    await _delay(ReconnectDelay * reconnectAttempt, cancellationToken);
                    continue;
                }
                catch (Exception exception)
                {
                    await ShowErrorAsync(exception);
                    return;
                }

                reconnectAttempt++;
                if (reconnectAttempt > MaxReconnectAttempts)
                {
                    await ShowErrorAsync(
                        "RUN_STREAM_RECONNECT_EXHAUSTED",
                        $"進捗接続を再開できません。RunはHost上で継続しています。最後のsequence: {cursor}");
                    return;
                }

                await _delay(ReconnectDelay * reconnectAttempt, cancellationToken);
            }
        }
        finally
        {
            await _dispatcher.EnqueueAsync(() => IsWatching = false);
        }
    }

    private void ApplyWorkspace(ChatResponseV1 chat, ChatFolderListResponseV1 folders, ChatRunContextV1 run)
    {
        if (ChatId.Length > 0 && ChatId != chat.Id)
        {
            Prompt = string.Empty;
        }
        if (ChatId != chat.Id || RunId != run.RunId)
        {
            RunEvents.Clear();
        }
        RunId = run.RunId ?? string.Empty;
        RunState = run.State ?? string.Empty;
        if (RunState == "failed") RunFailure = RunFailureText.Format(run.Failure);
        if (run.RunId is null)
        {
            RunStateLabel = "未実行";
        }
        LastAppliedSequence = run.LastSequence;
        ActiveChatTitle = chat.Title;
        if (ProjectId != chat.ProjectId) BrowseFolder(null);
        ProjectId = chat.ProjectId;
        ChatId = chat.Id;
        ChatVersion = chat.Version;
        ChatFolderId = chat.ChatFolderId;
        ActiveBranchId = chat.ActiveBranchId;

        SystemPromptVersions.Clear();
        var defaultPrompt = new SystemPromptVersionItemViewModel(
            null,
            0,
            "Chat既定（System Promptなし）",
            string.Empty,
            string.Empty);
        SystemPromptVersions.Add(defaultPrompt);
        foreach (var promptVersion in chat.SystemPrompts.OrderBy(item => item.VersionNumber))
        {
            SystemPromptVersions.Add(new SystemPromptVersionItemViewModel(
                promptVersion.Id,
                promptVersion.VersionNumber,
                $"Version {promptVersion.VersionNumber} · {promptVersion.ContentArtifactId}",
                promptVersion.ContentArtifactId,
                promptVersion.ContentHash));
        }

        SelectedSystemPromptVersion = SystemPromptVersions.FirstOrDefault(
            item => item.Id == chat.CurrentSystemPromptVersionId) ?? defaultPrompt;
        ApplyConversationMessages(chat);
        SelectedMessage = null;
        ApplyFolders(folders, chat.ChatFolderId);
        RefreshCommands();
    }

    private void ApplyConversationMessages(ChatResponseV1 chat)
    {
        Messages.Clear();
        foreach (var message in chat.ActiveConversation)
        {
            Messages.Add(new ChatMessageItemViewModel(
                message.Id,
                message.BranchId,
                message.Role,
                DisplayRole(message.Role),
                message.Content,
                message.ReplacesMessageId,
                message.Generation));
        }
    }

    private void ApplyAcceptedRun(RunAcceptedResponseV1 response)
    {
        RunId = response.RunId;
        RunState = response.State;
        LastAppliedSequence = 0;
        RunEvents.Clear();
    }

    private void ApplyRunSnapshot(RunSnapshotResponseV1 snapshot)
    {
        if (snapshot.RunId != RunId || (_needsRunLookup && !IsTerminal(snapshot.State)))
        {
            return;
        }
        _needsRunLookup = IsTerminal(snapshot.State);
        RunState = snapshot.State;
        if (RunState == "failed") RunFailure = RunFailureText.Format(snapshot.Failure);
        StatusMessage = IsTerminal(snapshot.State)
            ? $"Runは{MapStateLabel(snapshot.State)}です。"
            : $"Runの状態: {MapStateLabel(snapshot.State)}";
    }

    private Task ApplyRunEventAsync(RunEventV1 runEvent) => _dispatcher.EnqueueAsync(() =>
    {
        if (runEvent.Sequence <= LastAppliedSequence)
        {
            return;
        }

        LastAppliedSequence = runEvent.Sequence;
        RunEvents.Add(new RunEventItemViewModel(
            runEvent.Sequence,
            runEvent.EventType,
            DescribeEvent(runEvent)));
        var phase = runEvent.EventType switch
        {
            "run.route.selected.v1" => TryReadPhase(runEvent.Data, "run_state"),
            "run.failed.v1" => "failed",
            "run.completed.v1" => "completed",
            "run.cancelled.v1" => "cancelled",
            _ => TryReadPhase(runEvent.Data)
        };
        if (phase is not null && (!_needsRunLookup || IsTerminal(phase)))
        {
            _needsRunLookup = IsTerminal(phase);
            RunState = phase;
        }

        StatusMessage = $"sequence {runEvent.Sequence}: {DescribeEvent(runEvent)}";
    });

    private Task SetBusyAsync(bool value, string? status = null) => _dispatcher.EnqueueAsync(() =>
    {
        IsBusy = value;
        if (status is not null)
        {
            StatusMessage = status;
        }
    });

    private Task ClearErrorAsync() => _dispatcher.EnqueueAsync(ClearError);

    private void ClearError()
    {
        ErrorCode = string.Empty;
        ErrorMessage = string.Empty;
        OnPropertyChanged(nameof(VisibleError));
    }

    private Task ShowUnexpectedErrorAsync(Exception exception) => ShowErrorAsync(exception);

    private Task ShowErrorAsync(Exception exception, string? targetRunId = null)
    {
        var (code, message) = exception switch
        {
            LocalApiException api => (api.Error.Code, api.Error.Message),
            LocalHostDiscoveryException discovery => (discovery.Code, discovery.Message),
            HttpRequestException => ("LOCAL_HOST_UNAVAILABLE", "Local Hostへ接続できません。起動状態を確認してください。"),
            _ => ("DESKTOP_UNEXPECTED_ERROR", "予期しないエラーが発生しました。再試行してください。"),
        };
        return ShowErrorAsync(code, message, targetRunId);
    }

    private Task ShowErrorAsync(string code, string message, string? targetRunId = null) => _dispatcher.EnqueueAsync(() =>
    {
        if (targetRunId is not null && (_disposed || RunId != targetRunId))
            return;
        ErrorCode = code;
        ErrorMessage = message;
        StatusMessage = message;
        OnPropertyChanged(nameof(VisibleError));
    });

    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(CanSwitchChat));
        OnPropertyChanged(nameof(CanManageChat));
        OnPropertyChanged(nameof(CanOrganizeFolders));
        RefreshHistoryCommand.RaiseCanExecuteChanged();
        ConnectCommand.RaiseCanExecuteChanged();
        QuickChatCommand.RaiseCanExecuteChanged();
        CreateConversationCommand.RaiseCanExecuteChanged();
        LoadChatCommand.RaiseCanExecuteChanged();
        SendMessageCommand.RaiseCanExecuteChanged();
        CancelRunCommand.RaiseCanExecuteChanged();
        ReconnectEventsCommand.RaiseCanExecuteChanged();
        EditMessageCommand.RaiseCanExecuteChanged();
        RegenerateMessageCommand.RaiseCanExecuteChanged();
        ShowConversationPaneCommand.RaiseCanExecuteChanged();
        ShowRunPaneCommand.RaiseCanExecuteChanged();
        RefreshChatFoldersCommand.RaiseCanExecuteChanged();
        CreateChatFolderCommand.RaiseCanExecuteChanged();
        RenameChatFolderCommand.RaiseCanExecuteChanged();
        DeleteChatFolderCommand.RaiseCanExecuteChanged();
        MoveChatCommand.RaiseCanExecuteChanged();
    }

    private bool CanMutateSelectedMessage() =>
        CanSwitchChat
        && IsConnected
        && !string.IsNullOrWhiteSpace(ChatId)
        && SelectedMessage?.IsEditable == true;

    private bool CanManageChatFolders() =>
        !_disposed
        && IsConnected
        && !IsBusy
        && !string.IsNullOrWhiteSpace(ProjectId);

    private bool CanManageSelectedChatFolder() =>
        CanManageChatFolders()
        && SelectedChatFolder?.Id is not null
        && SelectedChatFolder.Version is not null;

    private Task SelectPaneAsync(string pane) => _dispatcher.EnqueueAsync(() => SelectedPane = pane);

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        if (propertyName is nameof(ChatId) or nameof(ChatFolderSummary))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveLocation)));
    }

    private static bool IsTerminal(string state) =>
        state is "completed" or "failed" or "cancelled";

    private static bool IsRetryableStreamFailure(Exception exception) => exception switch
    {
        HttpRequestException => true,
        IOException => true,
        LocalApiException api => api.Error.Retryable,
        _ => false,
    };

    private static string MapStateLabel(string state) =>
        StateLabels.TryGetValue(state, out var label) ? label : "状態不明";

    private static string DisplayRole(string role) => role switch
    {
        "user" => "あなた",
        "assistant" => "Assistant",
        "system" => "System",
        _ => role,
    };

    private static string DescribeEvent(RunEventV1 runEvent) => runEvent.EventType switch
    {
        "run.accepted.v1" => "Runを受け付けました。",
        "run.phase.changed.v1" => $"Run状態が{MapStateLabel(TryReadPhase(runEvent.Data) ?? string.Empty)}へ変わりました。",
        "run.completed.v1" => "Runが完了しました。",
        "run.failed.v1" => "Runが失敗しました。",
        "agent.output.delta.v1" => "公開回答を受信しました。",
        _ => runEvent.EventType,
    };

    private static string? TryReadPhase(string json, string field = "phase")
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty(field, out var phase) && phase.ValueKind == JsonValueKind.String
                ? phase.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string NewIdempotencyKey() => $"desktop-{Guid.CreateVersion7():N}";
}

public sealed record ChatMessageItemViewModel(
    string Id,
    string BranchId,
    string Role,
    string DisplayRole,
    string Content,
    string? ReplacesMessageId,
    MessageGenerationV1? Generation = null)
{
    public bool IsEditable => Role is "user" or "assistant";
    public bool IsAnswer => Role == "assistant";
    public bool HasWebSearch => IsAnswer && !string.IsNullOrWhiteSpace(Generation?.WebSearchEngine);
    public string WebSearchLabel => HasWebSearch ? $"Web検索（{Generation!.WebSearchEngine}）" : string.Empty;
    private double? Seconds => Generation?.ElapsedMs is > 0 and < double.PositiveInfinity ? Generation.ElapsedMs / 1000 : null;
    public string Speed => Seconds is > 0 && Generation?.OutputTokens is >= 0
        ? FormattableString.Invariant($"{Generation.OutputTokens.Value / Seconds.Value:F2} トークン/秒") : "— トークン/秒";
    public string Tokens => Generation?.OutputTokens is >= 0 ? $"{Generation.OutputTokens} トークン" : "— トークン";
    public string Duration => Seconds is { } seconds ? FormattableString.Invariant($"{seconds:F2}s") : "— s";
    public string StopReason => "停止理由: " + (Generation?.FinishReason switch
    {
        "eos" or "eos_token" => "EOSトークン検出",
        "stop" => "正常終了",
        "length" => "トークン上限",
        "content_filter" => "フィルター",
        "tool_calls" => "ツール呼び出し",
        _ => "—"
    });
}

public sealed record SystemPromptVersionItemViewModel(
    string? Id,
    int VersionNumber,
    string DisplayName,
    string ContentArtifactId,
    string ContentHash);

public sealed record RunEventItemViewModel(long Sequence, string EventType, string Description);

public sealed record ChatFolderItemViewModel(string? Id, string Name, int SortOrder, long? Version,
    string? ParentId = null, string? FullPath = null)
{
    public string Path => FullPath ?? Name;
    public override string ToString() => Name;
    public static ChatFolderItemViewModel Unfiled { get; } = new(null, "未分類", 0, null);
}
