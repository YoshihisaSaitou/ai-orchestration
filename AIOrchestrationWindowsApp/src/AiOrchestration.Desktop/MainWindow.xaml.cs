using System.ComponentModel;
using AiOrchestration.Client;
using AiOrchestration.Desktop.Presentation;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;

namespace AiOrchestration.Desktop;

public sealed partial class MainWindow : Window
{
    private const double CompactLayoutThreshold = 900;

    public MainWindow(Func<CancellationToken, Task<ILocalApiClient>> connectionFactory)
    {
        InitializeComponent();
        ViewModel = new ChatViewModel(
            connectionFactory,
            new DispatcherQueueUiDispatcher(DispatcherQueue));
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += OnClosed;
    }

    public ChatViewModel ViewModel { get; }

    private void OnChatWorkspaceSizeChanged(object sender, SizeChangedEventArgs args) =>
        ViewModel.SetCompactLayout(args.NewSize.Width < CompactLayoutThreshold);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ChatViewModel.IsCompactLayout) or nameof(ChatViewModel.SelectedPane))
        {
            ApplyResponsiveLayout();
        }
    }

    private void ApplyResponsiveLayout()
    {
        CompactPaneSwitcher.Visibility = ViewModel.IsCompactLayout
            ? Visibility.Visible
            : Visibility.Collapsed;
        SplitPaneGrid.ColumnSpacing = ViewModel.IsCompactLayout ? 0 : 16;

        if (!ViewModel.IsCompactLayout)
        {
            ConversationColumn.Width = new GridLength(3, GridUnitType.Star);
            RunInspectorColumn.Width = new GridLength(2, GridUnitType.Star);
            ConversationPane.Visibility = Visibility.Visible;
            RunInspectorPane.Visibility = Visibility.Visible;
            return;
        }

        var showConversation = ViewModel.SelectedPane == "conversation";
        ConversationColumn.Width = showConversation
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(0);
        RunInspectorColumn.Width = showConversation
            ? new GridLength(0)
            : new GridLength(1, GridUnitType.Star);
        ConversationPane.Visibility = showConversation ? Visibility.Visible : Visibility.Collapsed;
        RunInspectorPane.Visibility = showConversation ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _ = ViewModel.DisposeAsync().AsTask();
    }
}
