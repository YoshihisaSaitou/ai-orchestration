using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Presentation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace AiOrchestration.Desktop;

public sealed partial class MainWindow
{
    private readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private FolderDrag? _drag;
    private uint? _pointerId;
    private Point _dragOrigin;
    private Point _dragPosition;
    private bool _dragging;
    private TreeViewNode? _hoverNode;
    private long _hoverStart;
    private ScrollViewer? _treeScroller;

    private void ConfigureFolderTree()
    {
        FolderTree.SelectionChanged += (_, _) => UpdateCreationControls();
        Workspace.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(TrackFolderPointer), true);
        Workspace.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(UpdateFolderPointer), true);
        Workspace.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(FinishFolderPointer), true);
        Workspace.PointerCanceled += (_, _) => EndFolderDrag();
        Workspace.PointerCaptureLost += (_, e) =>
        {
            if (_dragging && ReferenceEquals(e.OriginalSource, Workspace)) EndFolderDrag();
        };
        Workspace.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (_pointerId != null && e.Key == VirtualKey.Escape)
            {
                EndFolderDrag();
                e.Handled = true;
            }
        }), true);
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated) EndFolderDrag();
        };
        _dragTimer.Tick += AdvanceFolderDrag;
    }

    private void TrackFolderPointer(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse || !ViewModel.CanSwitchChat) return;
        EndFolderDrag();
        var point = args.GetCurrentPoint(Workspace);
        if (!point.Properties.IsLeftButtonPressed) return;
        for (var element = args.OriginalSource as DependencyObject; element != null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase) return;
            var item = element is TreeViewItem treeItem ? SidebarItem(FolderTree.NodeFromContainer(treeItem)) : null;
            if (item?.Folder is { Id: not null, Version: not null } folder)
            {
                _drag = new(item.ProjectId, ViewModel.FoldersForProject(item.ProjectId), folder, []);
                break;
            }
            var chat = item?.Chat ?? (element as ListViewItem)?.Content as ChatHistoryItemV1;
            if (chat?.ProjectId is { } project)
            {
                var selection = MultiSelect.IsChecked == true ? SelectedChats() : [];
                _drag = new(project, ViewModel.FoldersForProject(project), null, selection.Contains(chat) ? selection : [chat]);
                break;
            }
        }
        if (_drag == null) return;
        _dragOrigin = point.Position;
        _pointerId = args.Pointer.PointerId;
    }

    private Rect BoundsInWorkspace(FrameworkElement element) =>
        element.TransformToVisual(Workspace).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private TreeViewNode? DropNodeAt(Point point, out FrameworkElement? anchor)
    {
        anchor = null;
        if (_drag == null || !ViewModel.CanSwitchChat || !Shell.IsPaneOpen) return null;
        if (BoundsInWorkspace(FolderToolbar).Contains(point))
        {
            anchor = RootDropZone;
            return null;
        }
        if (!BoundsInWorkspace(FolderTree).Contains(point)) return null;
        var row = VisualTreeHelper.FindElementsInHostCoordinates(point, FolderTree).OfType<TreeViewItem>().FirstOrDefault();
        if (row == null) return null;
        anchor = row;
        return FolderTree.NodeFromContainer(row);
    }

    private void UpdateFolderPointer(object sender, PointerRoutedEventArgs args)
    {
        if (_pointerId != args.Pointer.PointerId || _drag == null) return;
        var point = args.GetCurrentPoint(Workspace);
        if (!point.Properties.IsLeftButtonPressed || !ViewModel.CanSwitchChat) { EndFolderDrag(); return; }
        _dragPosition = point.Position;
        if (!_dragging)
        {
            if (Math.Abs(_dragPosition.X - _dragOrigin.X) < 6 && Math.Abs(_dragPosition.Y - _dragOrigin.Y) < 6) return;
            _dragging = Workspace.CapturePointer(args.Pointer);
            if (!_dragging) { EndFolderDrag(); return; }
            FolderTree.Visibility = Visibility.Visible;
            HistoryList.Visibility = Visibility.Collapsed;
            FolderToolbar.Opacity = 0;
            RootDropZone.Visibility = DragLayer.Visibility = Visibility.Visible;
            DragSubject.Text = _drag.Label;
            _dragTimer.Start();
        }
        args.Handled = true;
        ShowDropTarget();
    }

    private ChatSidebarItem? DropTarget(FolderDrag drag, TreeViewNode? node, FrameworkElement? anchor) =>
        anchor == RootDropZone
            ? new ChatSidebarItem("チャット", drag.ProjectId) : SidebarItem(node);

    private void ShowDropTarget()
    {
        if (_drag == null) return;
        var node = DropNodeAt(_dragPosition, out var anchor);
        var decision = _drag.Evaluate(DropTarget(_drag, node, anchor));
        var hover = decision.CanExpand && anchor != RootDropZone ? node : null;
        if (_hoverNode != hover)
        {
            _hoverNode = hover;
            _hoverStart = Environment.TickCount64;
        }

        var valid = decision.Destination != null;
        DropOutline.Visibility = valid ? Visibility.Visible : Visibility.Collapsed;
        if (valid && anchor != null)
        {
            var bounds = BoundsInWorkspace(anchor);
            if (anchor != RootDropZone) bounds.Intersect(BoundsInWorkspace(FolderTree));
            if (bounds.IsEmpty) { DropOutline.Visibility = Visibility.Collapsed; return; }
            Canvas.SetLeft(DropOutline, bounds.X);
            Canvas.SetTop(DropOutline, bounds.Y);
            DropOutline.Width = bounds.Width;
            DropOutline.Height = bounds.Height;
        }
        DragSymbol.Glyph = valid ? "\uE72A" : "\uE711";
        DragDestination.Text = decision.Message;
        DragPreview.MaxWidth = Math.Min(330, Workspace.ActualWidth);
        DragPreview.Measure(new Size(DragPreview.MaxWidth, double.PositiveInfinity));
        var size = DragPreview.DesiredSize;
        var rightOfTree = BoundsInWorkspace(FolderTree).Right + 12;
        var x = Math.Min(Math.Max(rightOfTree, _dragPosition.X + 18), Workspace.ActualWidth - size.Width - 6);
        var y = x >= rightOfTree ? _dragPosition.Y - size.Height / 2 : _dragPosition.Y + 18;
        if (y + size.Height > Workspace.ActualHeight) y = _dragPosition.Y - size.Height - 18;
        Canvas.SetLeft(DragPreview, Math.Max(0, x));
        Canvas.SetTop(DragPreview, Math.Max(0, y));
    }

    private static ScrollViewer? FindScroller(DependencyObject owner)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(owner); i++)
        {
            var child = VisualTreeHelper.GetChild(owner, i);
            if (child is ScrollViewer scroller) return scroller;
            if (FindScroller(child) is { } nested) return nested;
        }
        return null;
    }

    private void AdvanceFolderDrag(object? sender, object e)
    {
        if (!_dragging) return;
        if (!Shell.IsPaneOpen || !ViewModel.CanSwitchChat) { EndFolderDrag(); return; }
        ShowDropTarget();
        var bounds = BoundsInWorkspace(FolderTree);
        if (!bounds.Contains(_dragPosition)) return;
        _treeScroller ??= FindScroller(FolderTree);
        if (_treeScroller is { } scroll)
        {
            var offset = scroll.VerticalOffset;
            var speed = Math.Max(0, 24 - (bounds.Bottom - _dragPosition.Y))
                - Math.Max(0, 24 - (_dragPosition.Y - bounds.Top));
            var next = Math.Clamp(offset + speed, 0, scroll.ScrollableHeight);
            if (Math.Abs(next - offset) >= 0.5)
            {
                scroll.ChangeView(null, next, null, true);
                _hoverStart = Environment.TickCount64;
                return;
            }
        }
        if (_hoverNode is { IsExpanded: false } folder && folder.Children.Count > 0 &&
            Environment.TickCount64 - _hoverStart >= 550)
            folder.IsExpanded = true;
    }

    private async void FinishFolderPointer(object sender, PointerRoutedEventArgs args)
    {
        if (_pointerId != args.Pointer.PointerId || _drag is not { } drag) return;
        var point = args.GetCurrentPoint(Workspace).Position;
        var destination = _dragging
            ? drag.Evaluate(DropTarget(drag, DropNodeAt(point, out var anchor), anchor)).Destination
            : null;
        args.Handled |= _dragging;
        EndFolderDrag();
        if (destination == null) return;
        if (drag.Folder != null) await ViewModel.ReparentFolderAsync(drag.ProjectId, drag.Folder, destination);
        else await ViewModel.MoveSelectionAsync(drag.Chats, drag.ProjectId, destination);
    }

    private void EndFolderDrag()
    {
        _pointerId = null;
        _drag = null;
        if (!_dragging) return;
        _dragging = false;
        _dragTimer.Stop();
        _hoverNode = null;
        _treeScroller = null;
        FolderToolbar.Opacity = 1;
        RootDropZone.Visibility = DragLayer.Visibility = Visibility.Collapsed;
        Workspace.ReleasePointerCaptures();
        UpdateSidebarMode();
    }
}
