// From AIOrchestrationWindowsApp in PowerShell after restoring the solution:
// dotnet build src/AiOrchestration.Desktop --no-restore -m:1 -p:OutputPath=bin/ChatOnlyNative/ "-p:CustomAfterMicrosoftCommonTargets=$PWD/tests/WinUI/FolderTitles.targets"
// & ./src/AiOrchestration.Desktop/bin/ChatOnlyNative/AiOrchestration.Desktop.exe | Out-Host
// Check $LASTEXITCODE (0 = pass). Requires an interactive Windows desktop.
// Pass --interactive to inspect the resize grip with fixture data instead of running assertions.
using System.Net;
using System.Net.Http.Json;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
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
            _ => Task.FromResult<IModelSearchClient>(client), _ => Task.FromResult(new Contracts.Models.RuntimeStatusV1(
                "loaded", [new("fixture", "planner.gguf")],
                [new("run_fixture", "planner", "generating", new("fixture", "planner.gguf"))],
                new("plan.gguf", "common.gguf", "common.gguf", "common.gguf"))));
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
            await window.CheckModelHistoryAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await window.CheckSummaryAsync().WaitAsync(TimeSpan.FromSeconds(10));
            window.CheckMessageSelection();
            await window.CheckInlineEditingAsync().WaitAsync(TimeSpan.FromSeconds(12));
            await window.CheckMessageTransitionsAsync().WaitAsync(TimeSpan.FromSeconds(10));
            window.CurrentModel.TrackRun("run_fixture", "planning");
            await window.CurrentModel.RefreshAsync(default);
            var label = (TextBlock)((FrameworkElement)window.Content).FindName("ChatActivity");
            if (label?.Text != "Planner（計画） · 生成中 · planner.gguf（fixture）" || label.ActualWidth <= 0)
                throw new InvalidOperationException($"Active role not visible: {label?.Text}");
            window.CurrentModel.TrackRun("run_fixture", "verifying");
            if (!label.Text.Contains("モデル不使用") || label.Text.Contains("planner.gguf"))
                throw new InvalidOperationException("Stale model shown during verification.");
            window.CurrentModel.TrackRun("", "cancelled");
            if (!label.Text.StartsWith("利用中モデル")) throw new InvalidOperationException("Activity did not clear.");
            Console.WriteLine("PASS - repeated folder expansion, history resizing, chat role summary and chat activity");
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
        private bool forked;
        private RoleModelSettingsV1 chat = new(1, RoleModelsV1.Defaults, true, true, true, RoleModelsV1.Defaults, true);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Put)
            {
                var update = await request.Content!.ReadFromJsonAsync<ChatRoleModelUpdateV1>(token);
                if (request.RequestUri!.AbsolutePath != "/api/v1/chats/cht_c/model-role-assignments" ||
                    request.Headers.IfMatch.Single().Tag != $"\"{chat.Version}\"" ||
                    update is not { InheritGlobal: false, Models: { } models })
                    throw new InvalidOperationException("Invalid chat write.");
                chat = chat with { Models = models, Version = chat.Version + 1, InheritsGlobal = false };
            }
            if (request.RequestUri!.AbsolutePath == "/api/v1/chats/cht_c/forks" && request.Method == HttpMethod.Post)
            {
                forked = true;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new MessageActionResultV1("cht_fork", 1)) };
            }
            if (request.RequestUri.AbsolutePath == "/api/v1/runs/run_edit/events")
                await Task.Delay(Timeout.Infinite, token); // keep the fake run active until window disposal
            object data = request.RequestUri.AbsolutePath switch
            {
                "/api/v1/messages/msg_1/edits" => new Contracts.Runs.RunAcceptedResponseV1(
                    "msg_edit", "run_edit", "queued", "/runs/run_edit/events", "branch_edit", 2),
                "/api/v1/chats/cht_fork/current-run" or "/api/v1/chats/cht_a/current-run" or "/api/v1/chats/cht_c/current-run" => new ChatRunContextV1(null, null, 0),
                "/api/v1/chats/cht_fork" or "/api/v1/chats/cht_a" or "/api/v1/chats/cht_c" => new ChatResponseV1(
                    request.RequestUri.Segments.Last(), "prj_a", "共通のタイトル", "branch", null, 1, default, [], [],
                    [new("msg_1", "branch", null, null, "user", "質問です", "public", default, []),
                     new("msg_2", "branch", "msg_1", null, "assistant", "回答です\n\nWeb検索の参照先（2026-12-01 01:23 UTC 取得・内容は未検証）\n[W1] 公式情報\nhttps://example.org/news?q=first&lang=ja", "public", default, [])
                     { Generation = new(1588, 191800, "eos") { WebSearchEngine = "DuckDuckGo" } }]),
                "/api/v1/chats/cht_a/model-role-assignments" => new RoleModelSettingsV1(1,
                    RoleModelsV1.Defaults with { Enabled = false, SingleModel = new('a', 64), UseJudge = false },
                    true, true, false, RoleModelsV1.Defaults, true),
                "/api/v1/chats/cht_fork/model-role-assignments" or "/api/v1/chats/cht_c/model-role-assignments" => chat,
                "/api/v1/model-installations" => new InstalledModelV1[] {
                    new(new('a', 64), "org/repo", new('b', 40), new string('x', 150) + ".gguf", "Q4", 100) },
                "/api/v1/chats" => new ChatHistoryPageV1([
                    .. forked ? new ChatHistoryItemV1[] { new("cht_fork", "未分類の会話（分岐）", "案件", null, "prj_a") } : [],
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
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
        }
    }
}

public sealed partial class MainWindow
{
    internal async Task CheckSummaryAsync()
    {
        Workspace.Width = 900;
        await NextFrame();
        ViewModel.PendingChatId = "cht_a";
        await ViewModel.LoadChatCommand.ExecuteAsync();
        await NextFrame();
        Workspace.UpdateLayout();
        if (!RoleSummary.Heading.Contains("個別設定 · 単一モデル") || !RoleSummaryText.Text.Contains(".gguf") ||
            !RoleSummaryText.Text.Contains("省略　Judge") || RoleSummaryText.ActualWidth <= 0 ||
            RoleSummaryScroll.ActualHeight > 112 || RoleSummaryScroll.ScrollableWidth > 0 ||
            AutomationProperties.GetName(RefreshRolesButton) != "次回のAI設定を更新" ||
            !RoleSummaryScroll.Focus(FocusState.Keyboard) || !RefreshRolesButton.Focus(FocusState.Keyboard))
            throw new InvalidOperationException($"Summary not accessible: {RoleSummary.Heading} {RoleSummaryText.Text} {ViewModel.VisibleError}");

        ViewModel.PendingChatId = "cht_c";
        await ViewModel.LoadChatCommand.ExecuteAsync();
        await NextFrame();
        if (!RoleSummary.Heading.Contains("共通設定") || !RoleSummaryText.Text.Contains("Planner　plan.gguf（既定）") ||
            !RoleSummaryText.Text.Contains("Worker・Critic・Judge　common.gguf（既定）") ||
            RoleSummaryText.Text.Contains("planner.gguf") || RoleSummaryText.Text.Contains(new string('x', 150)))
            throw new InvalidOperationException($"Wrong summary after switching: {RoleSummaryText.Text}");
    }

    internal void CheckMessageSelection()
    {
        Workspace.UpdateLayout();
        var list = Descendants(ConversationPane).OfType<ListView>()
            .Single(view => AutomationProperties.GetName(view) == "会話メッセージ");
        var draft = ViewModel.Prompt;
        if (ViewModel.Messages.Count != 2) throw new InvalidOperationException("Missing conversation fixture.");
        var engine = Descendants(list).OfType<TextBlock>().Single(t => t.Text == "Web検索（DuckDuckGo）");
        if (engine.ActualWidth <= 0 || engine.ActualHeight <= 0 || !ReferenceEquals(engine.DataContext, ViewModel.Messages.Last()))
            throw new InvalidOperationException("Web search engine is not visible on the assistant reply.");
        Console.WriteLine("PASS - search engine visible on the assistant reply");
        var metrics = Descendants(list).OfType<MessageMetricsPanel>().Single(p => p.Visibility == Visibility.Visible);
        var values = Descendants(metrics).OfType<TextBlock>()
            .Where(t => t.Style == (Style)Workspace.Resources["MetricValue"]).Select(t => t.Text).ToArray();
        if (!values.SequenceEqual(["8.28 トークン/秒", "1588 トークン", "191.80s", "停止理由: EOSトークン検出"]))
            throw new InvalidOperationException($"Generation metrics: {string.Join(", ", values)}");
        metrics.Width = 220;
        Workspace.UpdateLayout();
        if (metrics.ActualHeight < 50 || metrics.Children.Any(c => c.ActualSize.X > 220))
            throw new InvalidOperationException("Metrics should wrap at narrow widths.");
        metrics.Width = double.NaN;
        Workspace.UpdateLayout();
        foreach (var message in ViewModel.Messages)
        {
            var body = Descendants(list).OfType<TextBlock>().Single(text =>
                ReferenceEquals(text.DataContext, message) && text.IsTextSelectionEnabled);
            if (message.HasWebSearch)
            {
                var link = body.Inlines.OfType<Hyperlink>().Single();
                const string url = "https://example.org/news?q=first&lang=ja";
                if (link.Inlines.OfType<Run>().Single().Text != url ||
                    !AutomationProperties.GetName(link).Contains(url) || !link.Focus(FocusState.Keyboard))
                    throw new InvalidOperationException("Source link text, accessible name or keyboard focus missing.");
                var launched = new List<string>();
                _openWebReference = uri =>
                {
                    launched.Add(uri.OriginalString);
                    return Task.FromResult(false);
                };
                var peer = FrameworkElementAutomationPeer.CreatePeerForElement(body) ?? new TextBlockAutomationPeer(body);
                var source = peer.GetChildren().Single(p => p.GetAutomationControlType() == AutomationControlType.Hyperlink);
                ((IInvokeProvider)source.GetPattern(PatternInterface.Invoke)).Invoke();
                if (!launched.SequenceEqual([url]) || !ViewModel.StatusMessage.Contains("開けませんでした"))
                    throw new InvalidOperationException("Expected one explicit browser request and a failure notice.");
                Console.WriteLine("PASS - Web reference focus, name, explicit URL and launch failure");
            }
            else if (body.Inlines.OfType<Hyperlink>().Any())
                throw new InvalidOperationException("Unexpected link in a user message.");
            var actions = Descendants(body.Parent).OfType<Button>().Where(b => b.ActualWidth > 0).ToArray();
            if (!actions.TakeLast(4).Select(b => AutomationProperties.GetName(b))
                .SequenceEqual(["ここから分岐", "本文をコピー", "編集", "削除"]) || !actions[^3].Focus(FocusState.Keyboard))
                throw new InvalidOperationException("Message actions missing or keyboard focus unavailable.");
            if (!body.IsTextSelectionEnabled) throw new InvalidOperationException("Message selection disabled.");
            body.SelectAll();
            if (body.SelectedText.ReplaceLineEndings() != message.Content.ReplaceLineEndings() || ViewModel.Prompt != draft)
                throw new InvalidOperationException("Selection changed the draft or did not match the message body.");
            list.SelectedItem = message;
            if (ViewModel.SelectedMessage != message || EditButton.Visibility != Visibility.Visible)
                throw new InvalidOperationException("Message actions unavailable after text selection.");
        }
        list.SelectedItem = null;
        Console.WriteLine("PASS - user and assistant selection, message actions, narrow generation metrics and keyboard focus");
    }

    internal async Task CheckMessageTransitionsAsync()
    {
        MultiSelect.IsChecked = false;
        ToggleMultiSelect(MultiSelect, new RoutedEventArgs());
        ViewModel.HistoryQuery = "";
        FolderTree.SelectedNode = _sidebarNodes[("prj_a", null, "cht_c")];
        await ViewModel.ChangeMessagesAsync(ViewModel.Messages.Last(), fork: true);
        await NextFrame();
        if (ViewModel.ChatId != "cht_fork" || SidebarItem(FolderTree.SelectedNode)?.Chat?.Id != "cht_fork")
            throw new InvalidOperationException($"Stale selection after fork: {ViewModel.VisibleError}");

        ViewModel.SelectedMessage = ViewModel.Messages[0];
        await NextFrame();
        Workspace.UpdateLayout();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EditButton.Flyout.Opened += (_, _) => opened.TrySetResult();
        EditButton.Flyout.ShowAt(EditButton);
        await opened.Task;
        ViewModel.EditContent = "変更した質問";
        await ViewModel.EditMessageCommand.ExecuteAsync();
        if (ViewModel.ActiveBranchId != "branch_edit") throw new InvalidOperationException(ViewModel.VisibleError);
        while (EditButton.Flyout.IsOpen) await NextFrame();
        Console.WriteLine("PASS - fork selects new history node and accepted edit dismisses the flyout");
    }

    internal async Task CheckInlineEditingAsync()
    {
        static void Invoke(Button button) =>
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        T Find<T>(string name) where T : FrameworkElement => Descendants(InlineRoles)
            .OfType<T>().Single(t => AutomationProperties.GetName(t) == name);
        async Task Open()
        {
            Invoke(EditRolesButton);
            while (RoleSummary.Editor is not { Busy: false }) await NextFrame();
            await NextFrame();
            Workspace.UpdateLayout();
        }

        ViewModel.Prompt = "編集中の依頼";
        await Open();
        var save = Find<Button>("このチャットの次回のAIを保存");
        var planner = Find<CheckBox>("Planner を使用");
        var worker = Find<ComboBox>("Worker のモデル");
        if (save.IsEnabled || !planner.Focus(FocusState.Keyboard) || !worker.IsEnabled ||
            worker.ActualWidth < 80 || InlineRoles.ActualWidth > ConversationPane.ActualWidth ||
            !Descendants(worker).OfType<TextBlock>().Any(t => t.Text.Contains("common.gguf")))
            throw new InvalidOperationException("Inline editor initial state or keyboard access.");
        planner.IsChecked = false;
        worker.SelectedIndex = 1;
        if (!save.IsEnabled || Find<ComboBox>("Planner のモデル").IsEnabled)
            throw new InvalidOperationException("Role selection did not update.");
        Invoke(Find<Button>("次回のAIの編集をキャンセル"));
        while (RoleSummary.IsEditing) await NextFrame();
        if (!RoleSummary.Heading.Contains("共通設定")) throw new InvalidOperationException("Cancel changed scope.");
        await Open();
        worker = Find<ComboBox>("Worker のモデル");
        if (worker.SelectedIndex != 0 || Find<CheckBox>("Planner を使用").IsChecked != true)
            throw new InvalidOperationException($"Cancelled draft leaked: selected={worker.SelectedIndex}, " +
                $"model={RoleSummary.Editor?.Worker?.Id}, planner={RoleSummary.Editor?.UsePlanner}.");
        Find<CheckBox>("Critic を使用").IsChecked = false;
        var mode = Descendants(InlineRoles).OfType<CheckBox>().Single(c => c.Content as string == "役割別モデルを使用");
        mode.IsChecked = false;
        var single = Find<ComboBox>("有効なすべてのAIのモデル");
        if (!single.IsEnabled || single.Visibility != Visibility.Visible || worker.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Could not switch to a single model.");
        single.SelectedIndex = 1;
        Invoke(Find<Button>("このチャットの次回のAIを保存"));
        while (RoleSummary.IsEditing || !RoleSummary.Heading.Contains("個別設定")) await NextFrame();
        if (!RoleSummaryText.Text.Contains("省略　Critic") || !RoleSummaryText.Text.Contains(".gguf") ||
            ViewModel.Prompt != "編集中の依頼") throw new InvalidOperationException("Unexpected summary or lost prompt.");
        await Open();
        mode = Descendants(InlineRoles).OfType<CheckBox>().Single(c => c.Content as string == "役割別モデルを使用");
        mode.IsChecked = true;
        Find<ComboBox>("Worker のモデル").SelectedIndex = 1;
        Invoke(Find<Button>("このチャットの次回のAIを保存"));
        while (RoleSummary.IsEditing || !RoleSummary.Heading.Contains("役割別モデル")) await NextFrame();
        if (!RoleSummaryText.Text.Contains("Worker　xxx")) throw new InvalidOperationException("Worker change missing.");
        Console.WriteLine("PASS - inline chat edits, cancel, single and role saves, draft and keyboard");
    }

    internal async Task CheckModelHistoryAsync()
    {
        var list = CreateModelHistoryList([
            new("run_completed", DateTimeOffset.Now, "completed", true,
                [new("planner", "plan.gguf", null, null), new("judge", "judge.gguf", null, null)]),
            new("run_legacy", DateTimeOffset.Now, "failed", false, [])
        ]);
        var dialog = new ContentDialog { XamlRoot = Workspace.XamlRoot, Title = "モデル履歴", Content = list, CloseButtonText = "閉じる" };
        var shown = dialog.ShowAsync();
        try
        {
            while (list.ActualWidth == 0 || list.ContainerFromIndex(0) == null) await NextFrame();
            await NextFrame();
            var text = string.Join(" ", Descendants(list).OfType<TextBlock>().Select(t => t.Text));
            foreach (var part in new[] { "完了", "Planner（計画） · plan.gguf", "Verifier（検証） · モデル不使用",
                         "Judge（最終判定） · judge.gguf", "使用モデルの記録なし" })
                if (!text.Contains(part)) throw new InvalidOperationException($"Missing history text: {part}");
        }
        finally { dialog.Hide(); }
        await shown;
        Console.WriteLine("PASS - model history dialog");
    }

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
