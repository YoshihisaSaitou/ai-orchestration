// From AIOrchestrationWindowsApp in PowerShell after restoring the solution:
// dotnet build src/AiOrchestration.Desktop --no-restore -m:1 -p:OutputPath=bin/ChatOnlyNative/ "-p:CustomAfterMicrosoftCommonTargets=$PWD/tests/WinUI/FolderTitles.targets"
// & ./src/AiOrchestration.Desktop/bin/ChatOnlyNative/AiOrchestration.Desktop.exe | Out-Host
// Check $LASTEXITCODE (0 = pass). Requires an interactive Windows desktop.
// Pass --interactive to inspect the resize grip with fixture data instead of running assertions.
using System.Net;
using System.Net.Http.Json;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AiOrchestration.Desktop;

public partial class App : Application
{
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        using var http = new HttpClient(new History());
        var client = new LocalApiClient(http, new Uri("http://127.0.0.1/api/v1/"), "fixture");
        var window = new MainWindow(_ => Task.FromResult<ILocalApiClient>(client),
            _ => throw new NotSupportedException(), _ => Task.FromResult(new Contracts.Models.RuntimeStatusV1("ready", [])));
        window.Title = "Folder title regression";
        window.Activate();
        if (Environment.GetCommandLineArgs().Contains("--interactive"))
        {
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            await closed.Task;
            return;
        }
        try
        {
            await window.CheckTitlesAsync().WaitAsync(TimeSpan.FromSeconds(20));
            await window.CheckHistoryWidthAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Console.WriteLine("PASS - repeated folder expansion and history resizing");
        }
        catch (Exception error)
        {
            Console.WriteLine($"FAIL - {error}");
            Environment.ExitCode = 1;
        }
        finally { window.Close(); }
    }

    private sealed class History : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object data = request.RequestUri!.AbsolutePath switch
            {
                "/api/v1/chats" => new ChatHistoryPageV1([
                    new("cht_a", "仕様確認", "案件", "資料", "prj_a", "cfd_b"),
                    new("cht_b", "設計案", "案件", "調査", "prj_a", "cfd_a"),
                    new("cht_c", "未分類の会話", "案件", null, "prj_a"),
                    new("cht_d", "単独の会話", "通常チャット", null, "prj_s")], null,
                    new("prj_s", [new("prj_a", "案件", default)])),
                "/api/v1/projects/prj_s/chat-folders" => new ChatFolderListResponseV1([], true),
                "/api/v1/projects/prj_a/chat-folders" => new ChatFolderListResponseV1([
                    new("cfd_a", "prj_a", "調査", 0, 1, default, default),
                    new("cfd_b", "prj_a", "資料", 0, 1, default, default, "cfd_a")], true),
                _ => throw new InvalidOperationException(request.RequestUri.AbsolutePath)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data) });
        }
    }
}

public sealed partial class MainWindow
{
    internal async Task CheckTitlesAsync()
    {
        while (FolderTree.RootNodes.Count == 0) await NextFrame();
        Shell.IsPaneOpen = true;
        await NextFrame();
        if (FolderTree.RootNodes.Count != 3 ||
            SidebarItem(FolderTree.RootNodes[0])?.Folder?.Id != "cfd_a" ||
            SidebarItem(FolderTree.RootNodes[1])?.Chat?.Id != "cht_c" ||
            SidebarItem(FolderTree.RootNodes[2])?.Chat?.Id != "cht_d")
            throw new InvalidOperationException("Expected one folder and both unfiled chats at the top level.");
        if (Descendants(Workspace).OfType<FrameworkElement>().Any(element =>
            AutomationProperties.GetName(element).Contains("プロジェクト", StringComparison.Ordinal) ||
            element is Button { Content: "新しいプロジェクト" }))
            throw new InvalidOperationException("Project controls are still present.");
        ViewModel.Prompt = "下書き";
        FolderTree.SelectedNode = FolderTree.RootNodes[1];
        if (CreationLocation()?.Project != "prj_a")
            throw new InvalidOperationException("A legacy row must keep its folder creation scope.");
        FolderTree.SelectedNode = null;
        if (CreationLocation()?.Project != "prj_s")
            throw new InvalidOperationException("No selection should default to standalone storage.");
        for (int i = 0; i < 40; i++)
        {
            if (i == 20)
            {
                MultiSelect.IsChecked = true;
                ToggleMultiSelect(MultiSelect, new RoutedEventArgs());
            }
            var parent = FolderTree.RootNodes[0];
            var child = parent.Children[0];
            var target = i % 2 == 0 ? child : parent;
            target.IsExpanded = false;
            FolderTree.UpdateLayout();
            await NextFrame();
            parent.IsExpanded = true;
            child.IsExpanded = true;
            FolderTree.UpdateLayout();
            await NextFrame();
            FolderTree.UpdateLayout();
            if (i == 20)
            {
                // Set the control, as a user toggle does, so broken bindings surface on reuse.
                CheckBoxFor(child.Children[0]).IsChecked = true;
                await NextFrame();
            }
            if (i >= 20 && (CheckBoxFor(child.Children[0]).IsChecked != true ||
                CheckBoxFor(parent.Children[1]).IsChecked != false || CheckBoxFor(FolderTree.RootNodes[1]).IsChecked != false ||
                SelectedChats() is not [{ Id: "cht_a" }]))
                throw new InvalidOperationException($"Cycle {i + 1}: checked rows and selected IDs must agree");

            Check(FolderTree.RootNodes[2], "単独の会話");
            if (ViewModel.Prompt != "下書き") throw new InvalidOperationException("Lost draft.");
            Check(parent, "調査");
            Check(child, "資料");
            Check(child.Children[0], "仕様確認");
            Check(parent.Children[1], "設計案");
            Check(FolderTree.RootNodes[1], "未分類の会話");

            CheckBox CheckBoxFor(TreeViewNode node) =>
                Descendants((TreeViewItem)FolderTree.ContainerFromNode(node)).OfType<CheckBox>()
                    .Single(box => box.Visibility == Visibility.Visible && AutomationProperties.GetName(box).EndsWith("を選択", StringComparison.Ordinal));

            void Check(TreeViewNode node, string title)
            {
                if (FolderTree.ContainerFromNode(node) is not TreeViewItem row ||
                    !Descendants(row).OfType<TextBlock>().Any(t => t.Text == title && t.ActualWidth > 0) ||
                    !AutomationProperties.GetName(row).StartsWith(title, StringComparison.Ordinal) ||
                    !Descendants(row).OfType<Button>().Any(b => AutomationProperties.GetName(b) == title + "の操作"))
                    throw new InvalidOperationException($"Cycle {i + 1}: missing title or actions for {SidebarItem(node)?.Chat?.Id ?? SidebarItem(node)?.Folder?.Id ?? "project"} (data intact: {SidebarItem(node)?.Title == title})");
            }
        }
    }

    internal async Task CheckHistoryWidthAsync()
    {
        Workspace.Width = 1100;
        await NextFrame();
        Workspace.UpdateLayout();
        if (Shell.OpenPaneLength != 268 || HistoryGrip.Visibility != Visibility.Visible ||
            !HistoryGrip.IsTabStop || AutomationProperties.GetName(HistoryGrip) != "チャット履歴の幅" ||
            !HistoryGrip.Focus(FocusState.Keyboard))
            throw new InvalidOperationException("Expected a focusable history grip on the inline pane.");

        var originalWidth = FolderTree.ActualWidth;
        ResizeHistoryBy(160);
        Workspace.UpdateLayout();
        var grip = BoundsInWorkspace(HistoryGrip);
        if (Shell.OpenPaneLength != 428 || Math.Abs(grip.Right - 428) > 1 || grip.Height < Workspace.ActualHeight - 1 ||
            Math.Abs(FolderTree.ActualWidth - originalWidth - 160) > 1 || SelectedChats() is not [{ Id: "cht_a" }])
            throw new InvalidOperationException($"Expected the tree and grip to follow the pane. Grip {grip}, tree {originalWidth} -> {FolderTree.ActualWidth}.");

        ToggleHistory(HistoryButton, new RoutedEventArgs());
        if (HistoryGrip.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Hidden grip still active.");
        ToggleHistory(HistoryButton, new RoutedEventArgs());
        ViewModel.HistoryQuery = "未分類";
        ResizeHistoryBy(8);
        Workspace.UpdateLayout();
        if (HistoryList.Visibility != Visibility.Visible || Shell.OpenPaneLength != 436 ||
            Math.Abs(HistoryList.ActualWidth - originalWidth - 168) > 1)
            throw new InvalidOperationException("Search must share the resized pane.");

        Workspace.Width = 900;
        await NextFrame();
        await ViewModel.ShowRunPaneCommand.ExecuteAsync();
        Workspace.UpdateLayout();
        if (Shell.OpenPaneLength != 268 || ConversationPane.ActualWidth < 347 || InspectorPane.ActualWidth != 284)
            throw new InvalidOperationException("Inspector must leave room for the conversation.");
        Workspace.Width = 899;
        await NextFrame();
        Workspace.UpdateLayout();
        if (Shell.DisplayMode != SplitViewDisplayMode.Overlay || HistoryGrip.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Expected original compact layout.");
        Workspace.Width = 1100;
        await NextFrame();
        Workspace.UpdateLayout();
        if (Shell.OpenPaneLength != 436 || HistoryGrip.Visibility != Visibility.Visible ||
            ViewModel.HistoryQuery != "未分類" || ViewModel.Prompt != "下書き")
            throw new InvalidOperationException("Wide layout must restore width, search and draft.");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject element)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = VisualTreeHelper.GetChild(element, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static Task NextFrame()
    {
        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CompositionTarget.Rendering += Render;
        return frame.Task;

        void Render(object? sender, object args)
        {
            CompositionTarget.Rendering -= Render;
            frame.SetResult();
        }
    }
}
