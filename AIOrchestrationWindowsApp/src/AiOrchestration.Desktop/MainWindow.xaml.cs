using System.ComponentModel;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Desktop.Presentation;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AiOrchestration.Desktop;

public sealed partial class MainWindow : Window
{
    private const double CompactWidth = 900;
    private bool? _compact;
    private readonly CancellationTokenSource _statusLifetime = new();
    private ModelSearchWindow? _modelSearch;
    private readonly Func<CancellationToken, Task<IModelSearchClient>> _catalogConnection;

    public MainWindow(Func<CancellationToken, Task<ILocalApiClient>> connectionFactory,
        Func<CancellationToken, Task<IModelSearchClient>> catalogConnection,
        Func<CancellationToken, Task<AiOrchestration.Contracts.Models.RuntimeStatusV1>> readStatus)
    {
        _catalogConnection = catalogConnection;
        CurrentModel = new(readStatus);
        ViewModel = new ChatViewModel(connectionFactory, new DispatcherQueueUiDispatcher(DispatcherQueue));
        InitializeComponent();
        Workspace.Loaded += StartStatusMonitor;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += OnClosed;
    }

    public ChatViewModel ViewModel { get; }
    public CurrentModelViewModel CurrentModel { get; }

    private async void StartStatusMonitor(object sender, RoutedEventArgs args)
    {
        Workspace.Loaded -= StartStatusMonitor;
        await CurrentModel.MonitorAsync(_statusLifetime.Token);
    }

    private void OpenModelSearch(object sender, RoutedEventArgs args)
    {
        if (_modelSearch == null)
        {
            _modelSearch = new ModelSearchWindow(_catalogConnection, CurrentModel);
            _modelSearch.Closed += (_, _) => _modelSearch = null;
        }
        _modelSearch.Activate();
    }

    private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var compact = args.NewSize.Width < CompactWidth;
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

    private async void RenameChat(object sender, RoutedEventArgs args) => await EditChatDialogAsync(false);
    private async void DeleteChat(object sender, RoutedEventArgs args) => await EditChatDialogAsync(true);

    private async Task EditChatDialogAsync(bool deleting)
    {
        if (!ViewModel.CanManageChat) return;
        var id = ViewModel.ChatId;
        var version = ViewModel.ChatVersion;
        var title = ViewModel.ActiveChatTitle;
        var entry = new TextBox { Header = "チャット名", Text = title, MaxLength = 300 };
        var dialog = new ContentDialog
        {
            XamlRoot = Workspace.XamlRoot,
            Title = deleting ? "チャットを削除しますか？" : "タイトルを変更",
            Content = deleting ? $"「{title}」を会話履歴から削除します。" : entry,
            PrimaryButtonText = deleting ? "削除" : "保存",
            CloseButtonText = "キャンセル",
            DefaultButton = deleting ? ContentDialogButton.Close : ContentDialogButton.Primary
        };
        entry.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(entry.Text);
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            await ViewModel.ChangeChatAsync(id, version, deleting ? null : entry.Text.Trim());
    }

    private void ToggleHistory(object sender, RoutedEventArgs args)
    {
        Shell.IsPaneOpen = !Shell.IsPaneOpen;
        if (Shell.IsPaneOpen)
            HistoryList.Focus(FocusState.Programmatic);
        ApplyLayout();
    }

    private async void ToggleInspector(object sender, RoutedEventArgs args)
    {
        var command = InspectorButton.IsChecked == true ? ViewModel.ShowRunPaneCommand : ViewModel.ShowConversationPaneCommand;
        await command.ExecuteAsync();
    }

    private async void OnHistoryClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not ChatHistoryItemV1 item || !ViewModel.CanSwitchChat)
            return;
        ViewModel.PendingChatId = item.Id;
        await ViewModel.LoadChatCommand.ExecuteAsync();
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
            case nameof(ChatViewModel.SelectedMessage):
                EditButton.Visibility = ViewModel.SelectedMessage is null ? Visibility.Collapsed : Visibility.Visible;
                break;
            case nameof(ChatViewModel.VisibleError):
                ErrorText.Visibility = string.IsNullOrEmpty(ViewModel.VisibleError) ? Visibility.Collapsed : Visibility.Visible;
                UpdateInspectorError();
                break;
            case nameof(ChatViewModel.FilteredHistory):
                SelectActiveHistoryItem();
                break;
            case nameof(ChatViewModel.RunId):
                RunMetadata.Visibility = string.IsNullOrEmpty(ViewModel.RunId) ? Visibility.Collapsed : Visibility.Visible;
                break;
            case nameof(ChatViewModel.ChatId):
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

    private void SelectActiveHistoryItem() =>
        HistoryList.SelectedItem = ViewModel.FilteredHistory.FirstOrDefault(item => item.Id == ViewModel.ChatId);

    private void ApplyLayout()
    {
        var inspect = ViewModel.SelectedPane == "run";
        var detailOnly = inspect && ViewModel.IsCompactLayout;
        UpdateInspectorError();
        InspectorButton.IsChecked = inspect;
        ConversationPane.Visibility = detailOnly ? Visibility.Collapsed : Visibility.Visible;
        InspectorPane.Visibility = inspect ? Visibility.Visible : Visibility.Collapsed;
        ConversationColumn.Width = detailOnly ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        InspectorColumn.Width = detailOnly ? new GridLength(1, GridUnitType.Star) : new GridLength(inspect ? 284 : 0);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _statusLifetime.Cancel();
        _statusLifetime.Dispose();
        _modelSearch?.Close();
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _ = ViewModel.DisposeAsync().AsTask();
    }
}
