using System.ComponentModel;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AiOrchestration.Desktop;

// Nodes outlive their recycled TreeViewItem containers. Only the template owns visuals.
[Microsoft.UI.Xaml.Data.Bindable]
public sealed partial class SidebarRow(ChatSidebarItem item, bool multiple, bool isChecked,
    Action<string, bool> selectionChanged) : INotifyPropertyChanged
{
    public ChatSidebarItem Item { get; } = item;
    public string Title => Item.Title;
    public string Glyph => Item.Chat != null ? "\uE8BD" : "\uE8B7";
    public string ToolTip => Item.Chat is { } chat ? ChatViewModel.HistoryLocation(chat) : Title;
    public string AccessibleName => Item.Chat != null ? $"{Title}、{ToolTip}" : Title;
    public string MenuName => $"{Title}の操作";
    public string CheckName => $"{Title}を選択";
    public Visibility CheckVisibility => multiple && Item.Chat != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IconVisibility => CheckVisibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    public bool IsChecked
    {
        get => isChecked;
        set
        {
            if (value == isChecked || Item.Chat is not { } chat) return;
            isChecked = value;
            selectionChanged(chat.Id, value);
            PropertyChanged?.Invoke(this, new(nameof(IsChecked)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class MainWindow
{
    private readonly HashSet<string> _checkedChats = [];
    private Dictionary<(string Project, string? Folder, string? Chat), TreeViewNode> _sidebarNodes = [];

    private static ChatSidebarItem? SidebarItem(TreeViewNode? node) =>
        (node?.Content as SidebarRow)?.Item;

    private bool UsesHistoryList => ViewModel.HasLegacyHistory || !string.IsNullOrWhiteSpace(ViewModel.HistoryQuery);

    private void UpdateSidebarMode()
    {
        if (_dragging)
        {
            if (ViewModel.CanSwitchChat) return;
            EndFolderDrag();
        }
        UpdateCreationControls();
        FolderTree.Visibility = UsesHistoryList ? Visibility.Collapsed : Visibility.Visible;
        HistoryList.Visibility = UsesHistoryList ? Visibility.Visible : Visibility.Collapsed;
        SidebarHint.Text = UsesHistoryList ? ViewModel.HistoryHint
            : FolderTree.RootNodes.Count != 0 || !ViewModel.IsConnected ? string.Empty
            : "「新しいチャット」で会話を始めましょう。";
    }

    private void SelectActiveTreeNode()
    {
        if (MultiSelect.IsChecked == true) return;
        // ChatId changes before a newly forked chat arrives in the refreshed history.
        _sidebarNodes.TryGetValue((ViewModel.ProjectId, null, ViewModel.ChatId), out var active);
        for (var parent = active?.Parent; parent != null; parent = parent.Parent)
            parent.IsExpanded = true;
        FolderTree.SelectedNode = active;
    }

    private void RebuildFolderTree()
    {
        EndFolderDrag();
        var old = _sidebarNodes.ToDictionary(pair => pair.Key, pair =>
            (pair.Value.IsExpanded, ParentFolderId: SidebarItem(pair.Value.Parent)?.Folder?.Id));
        var selected = SidebarItem(FolderTree.SelectedNode);
        var moved = new List<TreeViewNode>();
        var available = new HashSet<string>();
        _sidebarNodes = [];
        FolderTree.RootNodes.Clear();
        foreach (var root in ViewModel.SidebarChats) Add(root, null);
        _checkedChats.IntersectWith(available);
        if (selected != null && _sidebarNodes.TryGetValue((selected.ProjectId, selected.Folder?.Id, selected.Chat?.Id), out var retained))
            FolderTree.SelectedNode = retained;
        else
            SelectActiveTreeNode();
        foreach (var node in moved)
            for (var parent = node.Parent; parent != null; parent = parent.Parent) parent.IsExpanded = true;
        UpdateMoveCount();
        UpdateSidebarMode();

        void Add(ChatSidebarItem item, TreeViewNode? parent)
        {
            var key = (item.ProjectId, item.Folder?.Id, item.Chat?.Id);
            var existed = old.TryGetValue(key, out var previous);
            var row = new SidebarRow(item, MultiSelect.IsChecked == true,
                item.Chat is { } chat && _checkedChats.Contains(chat.Id), SetChatChecked);
            var node = new TreeViewNode { Content = row };
            _sidebarNodes.Add(key, node);
            if (parent == null) FolderTree.RootNodes.Add(node);
            else parent.Children.Add(node);
            if (item.Chat is { } leaf) available.Add(leaf.Id);
            if ((existed && previous.ParentFolderId != SidebarItem(parent)?.Folder?.Id) ||
                (!existed && item.Chat is { } created && created.Id == ViewModel.ChatId))
                moved.Add(node);
            foreach (var child in item.Children) Add(child, node);
            node.IsExpanded = existed && previous.IsExpanded;
        }
    }

    private void OnSidebarRowLoaded(object sender, RoutedEventArgs args) => SetSidebarName((FrameworkElement)sender);

    private void OnSidebarRowChanged(FrameworkElement sender, DataContextChangedEventArgs args) => SetSidebarName(sender);

    private void SetSidebarName(FrameworkElement element)
    {
        if (element.DataContext is TreeViewNode { Content: SidebarRow row } && FolderContainer(element) is { } container)
            AutomationProperties.SetName(container, row.AccessibleName);
    }

    private void OnSidebarMenu(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: TreeViewNode { Content: SidebarRow row } } button)
            ShowSidebarMenu(button, row.Item);
    }

    private void SetChatChecked(string id, bool value)
    {
        if (value) _checkedChats.Add(id);
        else _checkedChats.Remove(id);
        UpdateMoveCount();
    }

    private async void OnFolderInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        var node = args.InvokedItem as TreeViewNode ?? sender.SelectedNode;
        if (node?.Content is not SidebarRow row) return;
        var item = row.Item;
        if (item.Chat is { } chat)
        {
            if (MultiSelect.IsChecked == true)
            {
                row.IsChecked = !row.IsChecked;
            }
            else
            {
                FolderTree.SelectedNode = node;
                await OpenHistoryItemAsync(chat);
                SelectActiveTreeNode();
            }
        }
        else
        {
            node.IsExpanded = !node.IsExpanded;
            ViewModel.BrowseFolder(item.ProjectId == ViewModel.ProjectId ? item.Folder : null);
        }
    }

    private (string Project, ChatFolderItemViewModel Folder)? CreationLocation()
    {
        if (UsesHistoryList)
        {
            if (HistoryList.SelectedItems.Count != 1 || HistoryList.SelectedItem is not ChatHistoryItemV1 row ||
                row.ProjectId == null || ViewModel.CreationFolderForHistory(row) is not { } folder) return null;
            return (row.ProjectId, folder);
        }
        var item = SidebarItem(FolderTree.SelectedNode);
        if (item?.Chat is { } chat)
            return ViewModel.CreationFolderForHistory(chat) is { } location ? (item.ProjectId, location) : null;
        if (item?.Folder is { } selected) return (item.ProjectId, selected);
        return ViewModel.StandaloneId is { } id ? (id, ChatFolderItemViewModel.Unfiled) : null;
    }

    private void UpdateCreationControls()
    {
        if (HistoryList == null || CreateSelectedButton == null || NewFolderButton == null || NewHereButton == null) return;
        var location = CreationLocation();
        var canCreate = ViewModel.IsConnected && ViewModel.CanSwitchChat && location.HasValue;
        NewFolderButton.IsEnabled = CreateSelectedButton.IsEnabled = canCreate;
        NewHereButton.Visibility = !UsesHistoryList && ViewModel.HasBrowsedFolder ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void NewRootFolder(object sender, RoutedEventArgs args)
    {
        if (CreationLocation() is { } location) await NameFolderAsync(location.Project, location.Folder);
    }

    private async void CreateAtSelection(object sender, RoutedEventArgs args)
    {
        if (CreationLocation() is { } location)
            await ViewModel.CreateChatHereAsync(location.Project, location.Folder, ViewModel.ChatTitle);
    }

    private async Task NameFolderAsync(string project, ChatFolderItemViewModel? parent)
    {
        var name = await ReadNameAsync(parent?.Id is null ? "新しいフォルダー" : $"「{parent.Path}」にサブフォルダーを作成", "フォルダー名", 200);
        if (name is not null) await ViewModel.CreateFolderHereAsync(project, parent, name);
    }

    private async Task<string?> ReadNameAsync(string title, string label, int maxLength)
    {
        var name = new TextBox { Header = label, MaxLength = maxLength };
        var dialog = new ContentDialog
        {
            XamlRoot = Workspace.XamlRoot, Title = title, Content = name, PrimaryButtonText = "作成",
            CloseButtonText = "キャンセル", DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? name.Text.Trim() : null;
    }

    private async void NewChatInBrowsedFolder(object sender, RoutedEventArgs args)
    {
        if (ViewModel.BrowsedFolder is { } folder) await StartChatHereAsync(ViewModel.ProjectId, folder);
    }

    private async Task StartChatHereAsync(string project, ChatFolderItemViewModel folder)
    {
        var name = await ReadNameAsync($"「{folder.Path}」でチャットを開始", "チャット名", 300);
        if (name is not null) await ViewModel.CreateChatHereAsync(project, folder, name);
    }

    private void OnHistoryContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is ChatHistoryItemV1 row)
            AutomationProperties.SetName(args.ItemContainer, $"{row.Title}、{ChatViewModel.HistoryLocation(row)}");
    }

    private void ShowSidebarMenu(FrameworkElement anchor, ChatSidebarItem item)
    {
        if (item.Chat != null) ShowHistoryMenu(anchor, item.Chat.Id, new FlyoutShowOptions());
        else if (item.Folder != null) ShowFolderMenu(anchor, item.ProjectId, item.Folder);
    }

    private TreeViewItem? FolderContainer(object source)
    {
        for (var element = source as DependencyObject; element is not null && element != FolderTree; element = VisualTreeHelper.GetParent(element))
            if (element is TreeViewItem item) return item;
        return null;
    }

    private void OnFolderContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (FolderContainer(args.OriginalSource) is not { } container ||
            SidebarItem(FolderTree.NodeFromContainer(container)) is not { } item) return;
        args.Handled = true;
        ShowSidebarMenu(container, item);
    }

    private void ShowFolderMenu(FrameworkElement anchor, string project, ChatFolderItemViewModel folder)
    {
        if (!ViewModel.CanSwitchChat) return;
        var menu = new MenuFlyout();
        var chat = new MenuFlyoutItem { Text = "このフォルダーでチャットを開始" };
        chat.Click += async (_, _) => await StartChatHereAsync(project, folder);
        menu.Items.Add(chat);
        var child = new MenuFlyoutItem { Text = "サブフォルダーを作成" };
        child.Click += async (_, _) => await NameFolderAsync(project, folder);
        menu.Items.Add(child);
        if (folder.Id is not null && ViewModel.FoldersForProject(project).Contains(folder))
        {
            var move = new MenuFlyoutItem { Text = "フォルダーを移動" };
            move.Click += async (_, _) =>
            {
                var folders = ViewModel.FoldersForProject(project);
                var drag = new FolderDrag(project, folders, folder, []);
                var choices = folders.Where(f => drag.Evaluate(new(f.Name, project, f)).Destination != null).ToList();
                var parent = await ChooseDestinationAsync("フォルダーを移動", choices, true);
                if (parent is not null) await ViewModel.ReparentFolderAsync(project, folder, parent);
            };
            menu.Items.Add(move);
        }
        menu.ShowAt(anchor);
    }

    private async Task<ChatFolderItemViewModel?> ChooseDestinationAsync(string title,
        IReadOnlyList<ChatFolderItemViewModel> choices, bool choosingParent = false)
    {
        var picker = new ComboBox { Header = "移動先", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var folder in choices)
            picker.Items.Add(new ComboBoxItem { Content = choosingParent && folder.Id is null ? "最上位" : folder.Path, Tag = folder });
        var dialog = new ContentDialog
        {
            XamlRoot = Workspace.XamlRoot, Title = title, Content = picker, CloseButtonText = "キャンセル",
            PrimaryButtonText = "移動", IsPrimaryButtonEnabled = false
        };
        picker.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = picker.SelectedItem is not null;
        return await dialog.ShowAsync() == ContentDialogResult.Primary
            ? (picker.SelectedItem as ComboBoxItem)?.Tag as ChatFolderItemViewModel : null;
    }

    private void ToggleMultiSelect(object sender, RoutedEventArgs args)
    {
        bool multiple = MultiSelect.IsChecked == true;
        HistoryList.IsItemClickEnabled = !multiple;
        HistoryList.SelectionMode = multiple ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        if (multiple) HistoryList.SelectedItems.Clear();
        else HistoryList.SelectedItem = null;
        _checkedChats.Clear();
        MoveSelectionButton.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        RebuildFolderTree();
        if (!multiple) SelectActiveHistoryItem();
    }

    private IReadOnlyList<ChatHistoryItemV1> SelectedChats() => UsesHistoryList
        ? HistoryList.SelectedItems.OfType<ChatHistoryItemV1>().ToArray()
        : _sidebarNodes.Values.Select(node => SidebarItem(node)?.Chat)
            .OfType<ChatHistoryItemV1>().Where(chat => _checkedChats.Contains(chat.Id)).ToArray();

    private void OnHistorySelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        UpdateMoveCount();
        UpdateCreationControls();
    }

    private void UpdateMoveCount()
    {
        if (MoveSelectionButton == null) return;
        var count = UsesHistoryList ? HistoryList.SelectedItems.Count : _checkedChats.Count;
        MoveSelectionButton.IsEnabled = count > 0;
        MoveSelectionButton.Content = $"選択を移動（{count}件）";
    }

    private async void MoveSelection(object sender, RoutedEventArgs args)
    {
        var rows = SelectedChats();
        await ViewModel.ChooseAndMoveSelectionAsync(rows, choices => ChooseDestinationAsync($"{rows.Count}件の会話を移動", choices));
    }
}
