using System.ComponentModel;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Desktop.Presentation;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace AiOrchestration.Desktop;

public sealed partial class MainWindow : Window
{
    private readonly HistoryPaneLayout _historyLayout = new();
    private bool? _compact;
    private readonly CancellationTokenSource _statusLifetime = new();
    private ModelSearchWindow? _modelSearch;
    private TrainingWindow? _training;
    private readonly Func<CancellationToken, Task<IModelSearchClient>> _catalogConnection;

    public MainWindow(Func<CancellationToken, Task<ILocalApiClient>> connectionFactory,
        Func<CancellationToken, Task<IModelSearchClient>> catalogConnection,
        Func<CancellationToken, Task<AiOrchestration.Contracts.Models.RuntimeStatusV1>> readStatus)
    {
        _catalogConnection = catalogConnection;
        CurrentModel = new(readStatus);
        RoleSummary = new(async token => await _catalogConnection(token), CurrentModel);
        ViewModel = new ChatViewModel(connectionFactory, new DispatcherQueueUiDispatcher(DispatcherQueue))
        {
            SearchEnabledFor = RoleSummary.SearchEnabledFor
        };
        InitializeComponent();
        WindowIcon.Apply(AppWindow);
        ConfigureFolderTree();
        Workspace.Loaded += StartStatusMonitor;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        RoleSummary.PropertyChanged += OnInlineEditorChanged;
        Closed += OnClosed;
    }

    public ChatViewModel ViewModel { get; }
    public CurrentModelViewModel CurrentModel { get; }
    public ChatRoleSummaryViewModel RoleSummary { get; }

    private void OnInlineEditorChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(ChatRoleSummaryViewModel.Editor)) return;
        // A recycled ComboBox can push its old selection into the next two-way binding.
        InlineRoles.Child = RoleSummary.Editor is { } editor ? new ContentPresenter
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ContentTemplate = (DataTemplate)Workspace.Resources["InlineRoleEditor"],
            Content = editor
        } : null;
    }

    private async void EditInlineRoles(object sender, RoutedEventArgs args) =>
        await RoleSummary.BeginEditAsync();

    private async void SaveInlineRoles(object sender, RoutedEventArgs args)
    {
        var chatId = ViewModel.ChatId;
        if (await RoleSummary.SaveEditAsync() && ViewModel.ChatId == chatId && !RoleSummary.IsEditing)
            EditRolesButton.Focus(FocusState.Programmatic);
    }

    private void CancelInlineRoles(object sender, RoutedEventArgs args)
    {
        RoleSummary.CancelEdit();
        EditRolesButton.Focus(FocusState.Programmatic);
    }

    private async void ReloadInlineRoles(object sender, RoutedEventArgs args)
    {
        if (RoleSummary.Editor is { } editor) await editor.ReloadAsync();
    }

    private async void RefreshRoleSummary(object sender, RoutedEventArgs args)
    {
        var token = _statusLifetime.Token;
        try
        {
            await Task.WhenAll(RoleSummary.RefreshAsync(ViewModel.ChatId), CurrentModel.RefreshAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async void StartStatusMonitor(object sender, RoutedEventArgs args)
    {
        Workspace.Loaded -= StartStatusMonitor;
        var lifetime = _statusLifetime.Token;
        try
        {
            await ViewModel.ConnectCommand.ExecuteAsync(lifetime);
        }
        finally
        {
            Program.EndStartup();
        }
#if DEBUG
        if (!lifetime.IsCancellationRequested && ViewModel.IsConnected &&
            Environment.GetEnvironmentVariable("AO_STARTUP_TIMING") == "1")
        {
            Program.Launch?.ReportConnected();
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var elapsed = DateTime.UtcNow - process.StartTime.ToUniversalTime();
            try { Console.WriteLine($"desktop_connected_ms={elapsed.Ticks / TimeSpan.TicksPerMillisecond}"); }
            catch (IOException) { /* A closed diagnostic pipe must not stop the status monitor. */ }
        }
#endif
        if (!lifetime.IsCancellationRequested)
            await CurrentModel.MonitorAsync(lifetime);
    }

    private async void OpenModelHistory(object sender, RoutedEventArgs args)
    {
        var chatId = ViewModel.ChatId;
        if (chatId.Length == 0) return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_statusLifetime.Token);
        var dialog = new ContentDialog
        {
            XamlRoot = Workspace.XamlRoot,
            Title = "モデル履歴",
            CloseButtonText = "閉じる",
            Content = "履歴を読み込んでいます…"
        };
        dialog.Closed += (_, _) => lifetime.Cancel();
        var shown = dialog.ShowAsync();
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            var api = await _catalogConnection(deadline.Token);
            var runs = await api.ReadModelHistoryAsync(chatId, deadline.Token);
            if (lifetime.IsCancellationRequested) return;
            if (ViewModel.ChatId != chatId) dialog.Hide();
            else dialog.Content = runs.Length == 0 ? "このチャットにはまだ実行履歴がありません。" : CreateModelHistoryList(runs);
        }
        catch (Exception)
        {
            if (!lifetime.IsCancellationRequested)
                dialog.Content = "モデル履歴を取得できません。Hostとの接続を確認して、もう一度開いてください。";
        }
        await shown;
    }

    private ListView CreateModelHistoryList(IReadOnlyList<AiOrchestration.Contracts.Models.RunModelHistoryV1> runs)
    {
        var list = new ListView
        {
            ItemsSource = runs.Select(ModelHistoryItem.FromRun).ToArray(),
            SelectionMode = ListViewSelectionMode.None,
            ItemTemplate = (DataTemplate)Workspace.Resources["ModelHistoryEntry"],
            MaxHeight = Math.Clamp(Workspace.ActualHeight - 210, 120, 520),
            MaxWidth = 460
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, "実行ごとの使用モデル");
        return list;
    }

    private async void OpenRoleModels(object sender, RoutedEventArgs args) => await ShowRoleModelsAsync();

    private async void OpenChatRoles(object sender, RoutedEventArgs args)
    {
        if (ViewModel.HasChat) await ShowRoleModelsAsync(ViewModel.ChatId, ViewModel.ActiveChatTitle);
    }

    private async Task ShowRoleModelsAsync(string? chatId = null, string? chatTitle = null)
    {
        using var editor = new RoleModelsViewModel(async token => await _catalogConnection(token), chatId, chatTitle, CurrentModel);
        var dialog = new RoleModelsDialog(editor) { XamlRoot = Workspace.XamlRoot };
        await dialog.ShowAsync();
        await RoleSummary.RefreshAsync(ViewModel.ChatId);
    }

    private readonly Dictionary<string, KnowledgeViewModel> _knowledgeEditors = new();
    private int _capacity = AiOrchestration.Contracts.Rag.RagFiles.Large;

    private async void OpenKnowledge(object sender, RoutedEventArgs args)
    {
        if (!ViewModel.HasChat) return;
        var chat = ViewModel.ChatId;
        if (!_knowledgeEditors.TryGetValue(chat, out var editor))
        {
            editor = new KnowledgeViewModel(async token => (IRagClient)await _catalogConnection(token),
                ViewModel.ProjectId, chat, ViewModel.Knowledge) { Capacity = _capacity };
            _knowledgeEditors.Add(chat, editor);
        }
        var dialog = new KnowledgeDialog(editor, this) { XamlRoot = Workspace.XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            ViewModel.SetKnowledge(chat, dialog.Selection);
        _capacity = editor.Capacity;
        if (!editor.Busy)
        {
            _knowledgeEditors.Remove(chat);
            editor.Dispose();
        }
    }

    private void OpenTraining(object sender, RoutedEventArgs args)
    {
        if (_training == null)
        {
            _training = new TrainingWindow(async token => (ITrainingClient)await _catalogConnection(token),
                () => ViewModel.Messages.ToArray());
            _training.Closed += (_, _) => _training = null;
        }
        _training.Activate();
    }

    private void OpenModelSearch(object sender, RoutedEventArgs args)
    {
        if (_modelSearch == null)
        {
            _modelSearch = new ModelSearchWindow(_catalogConnection, CurrentModel);
            _modelSearch.Closed += async (_, _) =>
            {
                _modelSearch = null;
                await RoleSummary.RefreshAsync(ViewModel.ChatId);
            };
        }
        _modelSearch.Activate();
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < HistoryPaneLayout.CompactWidth;
        if (_compact != compact)
        {
            _compact = compact;
            Shell.DisplayMode = compact ? SplitViewDisplayMode.Overlay : SplitViewDisplayMode.Inline;
            Shell.IsPaneOpen = !compact;
            ViewModel.SetCompactLayout(compact);
        }
        InspectorLabel.Visibility = args.NewSize.Width < 520 ? Visibility.Collapsed : Visibility.Visible;
        ApplyLayout();
    }

    private async void RenameChat(object sender, RoutedEventArgs args) => await EditChatDialogAsync(ViewModel.ChatId, false);
    private async void DeleteChat(object sender, RoutedEventArgs args) => await EditChatDialogAsync(ViewModel.ChatId, true);

    private void OnHistoryMenuClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ChatHistoryItemV1 item } button)
            ShowHistoryMenu(button, item.Id, new FlyoutShowOptions());
    }

    private void OnHistoryContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        var source = args.OriginalSource as DependencyObject;
        while (source is not null && source != HistoryList && source is not ListViewItem)
            source = VisualTreeHelper.GetParent(source);
        if (source is not ListViewItem { Content: ChatHistoryItemV1 item } row) return;

        var options = new FlyoutShowOptions();
        if (args.TryGetPosition(row, out var point)) options.Position = point;
        args.Handled = true;
        ShowHistoryMenu(row, item.Id, options);
    }

    private void ShowHistoryMenu(FrameworkElement anchor, string id, FlyoutShowOptions options)
    {
        var menu = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = "タイトルを変更" };
        var move = new MenuFlyoutItem { Text = "フォルダーへ移動" };
        var delete = new MenuFlyoutItem { Text = "チャットを削除" };
        rename.Click += async (_, _) => await EditChatDialogAsync(id, false);
        move.Click += async (_, _) => await ViewModel.MoveHistoryChatAsync(id, ChooseFolderAsync);
        delete.Click += async (_, _) => await EditChatDialogAsync(id, true);
        menu.Items.Add(rename);
        menu.Items.Add(move);
        menu.Items.Add(delete);
        menu.ShowAt(anchor, options);
    }

    private async Task<ChatFolderItemViewModel?> ChooseFolderAsync(
        ChatEditTarget target, IReadOnlyList<ChatFolderItemViewModel> folders)
    {
        var picker = new ComboBox
        {
            Header = "移動先",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(ChatFolderItemViewModel.Path),
            ItemsSource = folders,
            SelectedItem = folders.FirstOrDefault(folder => folder.Id == target.FolderId),
        };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock { Text = target.Title, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(picker);
        if (folders.Count == 1 && target.FolderId is null)
            content.Children.Add(new TextBlock { Text = "移動先は「フォルダーを管理」から作成できます。", TextWrapping = TextWrapping.Wrap });

        var dialog = new ContentDialog
        {
            XamlRoot = Workspace.XamlRoot,
            Title = "フォルダーへ移動",
            Content = content,
            PrimaryButtonText = "移動",
            CloseButtonText = "キャンセル",
            IsPrimaryButtonEnabled = false,
        };
        picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
            picker.SelectedItem is ChatFolderItemViewModel selected && selected.Id != target.FolderId;
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? picker.SelectedItem as ChatFolderItemViewModel : null;
    }

    private Task EditChatDialogAsync(string id, bool deleting) =>
        ViewModel.EditChatAsync(id, target => ShowChatDialogAsync(target, deleting));

    private async Task ShowChatDialogAsync(ChatEditTarget target, bool deleting)
    {
        var entry = new TextBox { Header = "チャット名", Text = target.Title, MaxLength = 300 };
        var dialog = new ContentDialog
        {
            XamlRoot = Workspace.XamlRoot,
            Title = deleting ? "チャットを削除しますか？" : "タイトルを変更",
            Content = deleting ? $"「{target.Title}」を会話履歴から削除します。" : entry,
            PrimaryButtonText = deleting ? "削除" : "保存",
            CloseButtonText = "キャンセル",
            DefaultButton = deleting ? ContentDialogButton.Close : ContentDialogButton.Primary
        };
        entry.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await ViewModel.ChangeChatAsync(target.Id, target.Version, deleting ? null : entry.Text.Trim());
    }

    private void ToggleHistory(object sender, RoutedEventArgs args)
    {
        Shell.IsPaneOpen = !Shell.IsPaneOpen;
        if (Shell.IsPaneOpen)
            (UsesHistoryList ? (Control)HistoryList : FolderTree).Focus(FocusState.Programmatic);
        ApplyLayout();
    }

    private void ResizeHistory(object sender, DragDeltaEventArgs args) => ResizeHistoryBy(args.HorizontalChange);

    private void OnHistoryGripKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
        ResizeHistoryBy(args.Key == VirtualKey.Left ? -8 : 8);
        args.Handled = true;
    }

    private void ResizeHistoryBy(double delta)
    {
        if (Shell.IsPaneOpen && !ViewModel.IsCompactLayout)
            Shell.OpenPaneLength = _historyLayout.ResizeBy(delta, Workspace.ActualWidth, ViewModel.SelectedPane == "run");
    }

    private async void ToggleInspector(object sender, RoutedEventArgs args)
    {
        var command = InspectorButton.IsChecked == true ? ViewModel.ShowRunPaneCommand : ViewModel.ShowConversationPaneCommand;
        await command.ExecuteAsync();
    }

    private async void OnHistoryClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is ChatHistoryItemV1 item) await OpenHistoryItemAsync(item);
    }

    private async Task OpenHistoryItemAsync(ChatHistoryItemV1 item)
    {
        if (!ViewModel.CanSwitchChat) return;
        if (ViewModel.ChatId != item.Id)
        {
            ViewModel.PendingChatId = item.Id;
            await ViewModel.LoadChatCommand.ExecuteAsync();
        }
        SelectActiveHistoryItem();
        if (_compact == true && ViewModel.ChatId == item.Id)
        {
            Shell.IsPaneOpen = false;
            HistoryButton.Focus(FocusState.Programmatic);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(ChatViewModel.SelectedPane):
                ApplyLayout();
                break;
            case nameof(ChatViewModel.ActiveBranchId):
                EditButton.Flyout.Hide();
                break;
            case nameof(ChatViewModel.SelectedMessage):
                EditButton.Visibility = ViewModel.SelectedMessage is null ? Visibility.Collapsed : Visibility.Visible;
                break;
            case nameof(ChatViewModel.VisibleError):
                ErrorText.Visibility = string.IsNullOrEmpty(ViewModel.VisibleError) ? Visibility.Collapsed : Visibility.Visible;
                UpdateInspectorError();
                break;
            case nameof(ChatViewModel.SidebarChats):
                RebuildFolderTree();
                break;
            case nameof(ChatViewModel.CanSwitchChat):
            case nameof(ChatViewModel.IsConnected):
            case nameof(ChatViewModel.HistoryHint):
                UpdateSidebarMode();
                break;
            case nameof(ChatViewModel.FilteredHistory):
                UpdateSidebarMode();
                UpdateMoveCount();
                SelectActiveHistoryItem();
                break;
            case nameof(ChatViewModel.RunId):
            case nameof(ChatViewModel.RunState):
                CurrentModel.TrackRun(ViewModel.IsRunActive ? ViewModel.RunId : "", ViewModel.RunState);
                RunMetadata.Visibility = string.IsNullOrEmpty(ViewModel.RunId) ? Visibility.Collapsed : Visibility.Visible;
                break;
            case nameof(ChatViewModel.ChatId):
                _ = RoleSummary.RefreshAsync(ViewModel.ChatId);
                SelectActiveTreeNode();
                SelectActiveHistoryItem();
                CreateFlyout.Hide();
                IdFlyout.Hide();
                if (_compact == true)
                    Shell.IsPaneOpen = false;
                break;
        }
    }

    private void UpdateInspectorError() =>
        InspectorError.Visibility = ViewModel.IsCompactLayout && ViewModel.SelectedPane == "run"
            && !string.IsNullOrEmpty(ViewModel.VisibleError) ? Visibility.Visible : Visibility.Collapsed;

    private void SelectActiveHistoryItem()
    {
        if (MultiSelect.IsChecked != true)
            HistoryList.SelectedItem = ViewModel.FilteredHistory.FirstOrDefault(item => item.Id == ViewModel.ChatId);
    }

    private void ApplyLayout()
    {
        var inspect = ViewModel.SelectedPane == "run";
        var detailOnly = inspect && ViewModel.IsCompactLayout;
        var canResize = Shell.IsPaneOpen && !ViewModel.IsCompactLayout;
        if (!canResize && HistoryGrip.IsDragging) HistoryGrip.CancelDrag();
        HistoryGrip.Visibility = canResize ? Visibility.Visible : Visibility.Collapsed;
        Shell.OpenPaneLength = _historyLayout.WidthFor(Workspace.ActualWidth, inspect);
        UpdateInspectorError();
        InspectorButton.IsChecked = inspect;
        ConversationPane.Visibility = detailOnly ? Visibility.Collapsed : Visibility.Visible;
        InspectorPane.Visibility = inspect ? Visibility.Visible : Visibility.Collapsed;
        ConversationColumn.Width = detailOnly ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        InspectorColumn.Width = detailOnly ? new GridLength(1, GridUnitType.Star) : new GridLength(inspect ? HistoryPaneLayout.InspectorWidth : 0);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        EndFolderDrag();
        foreach (var editor in _knowledgeEditors.Values) editor.Dispose();
        _statusLifetime.Cancel();
        _statusLifetime.Dispose();
        RoleSummary.PropertyChanged -= OnInlineEditorChanged;
        RoleSummary.Dispose();
        _modelSearch?.Close();
        _training?.Close();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _ = ViewModel.DisposeAsync().AsTask();
    }
}
