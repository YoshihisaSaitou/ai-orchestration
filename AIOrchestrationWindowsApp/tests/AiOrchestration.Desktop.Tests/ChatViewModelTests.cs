using System.Net;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Contracts.Operations;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Presentation;

namespace AiOrchestration.Desktop.Tests;

public sealed class ChatViewModelTests
{
    [Fact]
    public async Task ConnectLimitsParallelFolderReadsAndPublishesHistoryAfterTheyFinish()
    {
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var client = new FakeLocalApiClient
        {
            Workspace = null,
            History = Enumerable.Range(1, 6).Select(i =>
                new ChatHistoryItemV1($"cht_{i}", $"Chat {i}", "Project", null, $"prj_{i}")).ToArray(),
            FolderRead = token =>
            {
                if (Interlocked.Increment(ref calls) == 4) fourStarted.TrySetResult();
                return release.Task.WaitAsync(token);
            }
        };
        await using var vm = CreateViewModel(client);
        var connecting = vm.ConnectCommand.ExecuteAsync();
        try
        {
            await fourStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, calls);
            Assert.False(vm.IsConnected);
            Assert.Empty(vm.FilteredHistory);
        }
        finally
        {
            release.TrySetResult();
        }

        await connecting;
        Assert.Equal(6, calls);
        Assert.True(vm.IsConnected);
        Assert.Equal(client.History, vm.FilteredHistory);
    }

    [Fact]
    public async Task OneMissingFolderOutlineDoesNotDiscardOtherProjectsOnConnect()
    {
        var calls = 0;
        var client = new FakeLocalApiClient
        {
            Workspace = null,
            History = [new("cht_a", "A", "A", null, "prj_a"), new("cht_b", "B", "B", null, "prj_b")],
            FolderRead = _ => Interlocked.Increment(ref calls) == 1
                ? Task.FromException(new HttpRequestException()) : Task.CompletedTask
        };
        await using var vm = CreateViewModel(client);
        await vm.ConnectCommand.ExecuteAsync();
        Assert.True(vm.IsConnected);
        Assert.Equal(2, calls);
        Assert.Equal(client.History, vm.FilteredHistory);
        Assert.Equal("FOLDER_LIST_INCOMPLETE", vm.ErrorCode);
    }

    [Theory]
    [InlineData("DuckDuckGo")]
    [InlineData("Firecrawl")]
    [InlineData("Exa")]
    public void WebSearchLabelBelongsOnlyToTheRecordedAnswer(string engine)
    {
        var generation = new MessageGenerationV1(5, 100, "stop") { WebSearchEngine = engine };
        var answer = new ChatMessageItemViewModel("m", "b", "assistant", "AI", "本文", null, generation);
        Assert.True(answer.HasWebSearch);
        Assert.Equal($"Web検索（{engine}）", answer.WebSearchLabel);
        Assert.Equal("本文", answer.Content);
        Assert.False((answer with { Role = "user" }).HasWebSearch);
        Assert.False((answer with { Generation = null, Content = "Web検索（DuckDuckGo）" }).HasWebSearch);
        var local = generation with { WebSearchEngine = null };
        Assert.Empty((answer with { Generation = local }).WebSearchLabel);
        Assert.DoesNotContain("web_search_engine", System.Text.Json.JsonSerializer.Serialize(local));
    }

    [Fact]
    public void AnswerStatisticsUseOnlyValidAttemptDataAndNeverInferEos()
    {
        var answer = new ChatMessageItemViewModel("m", "b", "assistant", "AI", "本文", null, new(1588, 191800, "eos"));
        Assert.Equal("8.28 トークン/秒", answer.Speed);
        Assert.Equal("1588 トークン", answer.Tokens);
        Assert.Equal("191.80s", answer.Duration);
        Assert.Equal("停止理由: EOSトークン検出", answer.StopReason);
        var empty = answer with { Generation = null };
        Assert.Equal("— トークン", empty.Tokens);
        Assert.Equal("— s", empty.Duration);
        Assert.Equal("停止理由: —", empty.StopReason);
        var zero = answer with { Generation = new(42, 0, "stop") };
        Assert.Equal("— トークン/秒", zero.Speed);
        Assert.Equal("停止理由: 正常終了", zero.StopReason);
        Assert.False((answer with { Role = "user" }).IsAnswer);
    }

    [Fact]
    public async Task RejectedHistoryCredentialLeavesConnectionAvailableForRetry()
    {
        var rejected = new FakeLocalApiClient
        {
            HistoryRead = _ => throw new LocalApiException(HttpStatusCode.Unauthorized,
                new ApiErrorV1("UNAUTHORIZED", "Invalid session.", false, "cor_test", new Dictionary<string, object?>())),
        };
        var discoveries = 0;
        await using var viewModel = new ChatViewModel(
            _ => Task.FromResult<ILocalApiClient>(++discoveries == 1 ? rejected : new FakeLocalApiClient()),
            new ImmediateDispatcher());
        await viewModel.ConnectCommand.ExecuteAsync();
        Assert.Equal("UNAUTHORIZED", viewModel.ErrorCode);
        Assert.False(viewModel.IsConnected);
        Assert.True(viewModel.ConnectCommand.CanExecute(null));
        string? displayedHint = null;
        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(viewModel.HistoryHint))
                displayedHint = viewModel.HistoryHint;
        };
        await viewModel.ConnectCommand.ExecuteAsync();
        Assert.True(viewModel.IsConnected);
        Assert.Equal("「新しいチャット」で会話を始めましょう。", displayedHint);
        Assert.Equal(2, discoveries);
    }

    [Fact]
    public async Task DiscoveryFailureIsVisibleAndDoesNotEnableSend()
    {
        await using var viewModel = new ChatViewModel(
            _ => throw new LocalHostDiscoveryException("LOCAL_ENDPOINT_UNAVAILABLE", "Host is unavailable."),
            new ImmediateDispatcher());

        await viewModel.ConnectCommand.ExecuteAsync();

        Assert.False(viewModel.IsConnected);
        Assert.Equal("LOCAL_ENDPOINT_UNAVAILABLE", viewModel.ErrorCode);
        Assert.Contains("Host is unavailable", viewModel.VisibleError, StringComparison.Ordinal);
        Assert.False(viewModel.SendMessageCommand.CanExecute(null));
    }

    [Fact]
    public async Task RunEventsExposePlannerBeforeFailureWithoutUsingTaskState()
    {
        var client = new FakeLocalApiClient { StreamMode = FakeStreamMode.RouteAndFail, SnapshotState = "failed",
            Failure = new("planner", "PLANNER_INVALID_OUTPUT", ModelName: "planner.gguf") };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "Plan";
        var states = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.RunState)) states.Add(vm.RunState);
        };
        await vm.SendMessageCommand.ExecuteAsync();
        await vm.CurrentStreamTask;
        Assert.Contains("planning", states);
        Assert.DoesNotContain("completed", states);
        Assert.Equal("failed", vm.RunState);
        Assert.False(vm.IsRunActive);
        Assert.True(vm.HasRunFailure);
        Assert.Contains("Planner", vm.RunFailure);
        Assert.Contains("planner.gguf", vm.RunFailure);
        Assert.Contains("実行計画", vm.RunFailure);
        Assert.Contains("PLANNER_INVALID_OUTPUT", vm.RunFailure);
    }

    [Fact]
    public async Task FailureIsRestoredFromContextSharedWithHistoryAndClearedForAnotherRun()
    {
        var failure = new RunFailureV1("user_agent", "MODEL_TIMEOUT", "校正", 2, "editor.gguf");
        var client = new FakeLocalApiClient { RunContext = new("old", "failed", 7, failure) };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        Assert.Contains("自作・校正", vm.RunFailure);
        Assert.Contains("editor.gguf", vm.RunFailure);
        Assert.Contains("2 回目", vm.RunFailure);
        Assert.Contains("制限時間", vm.RunFailure);
        var history = ModelHistoryItem.FromRun(new("old", DateTimeOffset.UtcNow, "failed", false, [], Failure: failure));
        Assert.StartsWith(vm.RunFailure, history.Details);
        Assert.DoesNotContain("使用モデルの記録なし", history.Details);
        client.RunContext = new("next", "completed", 8);
        await vm.LoadChatCommand.ExecuteAsync();
        Assert.False(vm.HasRunFailure);
        Assert.Empty(vm.RunFailure);
    }

    [Theory]
    [InlineData("user_agent", "MODEL_RUNTIME_REQUEST_REJECTED")]
    [InlineData("worker", "MODEL_TIMEOUT")]
    [InlineData("planner", "PLANNER_RUNTIME_FAILED")]
    [InlineData("critic", "CRITIC_RUNTIME_FAILED")]
    [InlineData("judge", "JUDGE_RUNTIME_FAILED")]
    public void FailureBeforeFirstResponseShowsModelWithoutEmptyHistoryNotice(string role, string code)
    {
        var item = ModelHistoryItem.FromRun(new("run", DateTimeOffset.UnixEpoch, "failed", false, [], ["自作・休止"],
            new(role, code, role == "user_agent" ? "入力上限テスト担当" : null, ModelName: "test.gguf")));
        Assert.Contains("test.gguf", item.Details);
        Assert.Contains(code, item.Details);
        Assert.Contains("設定で省略", item.Details);
        Assert.DoesNotContain("使用モデルの記録なし", item.Details);
    }

    [Theory]
    [InlineData("failed", "unknown")]
    [InlineData("failed", "verifier")]
    [InlineData("completed", "worker")]
    [InlineData("cancelled", "worker")]
    public void HiddenFailureModelDoesNotSuppressEmptyHistoryNotice(string state, string role)
    {
        var item = ModelHistoryItem.FromRun(new("run", DateTimeOffset.UnixEpoch, state, false, [],
            Failure: new(role, "MODEL_TIMEOUT", ModelName: "hidden.gguf")));
        Assert.DoesNotContain("hidden.gguf", item.Details);
        Assert.Contains("使用モデルの記録なし", item.Details);
    }

    [Theory]
    [InlineData("worker", "MODEL_INVALID_OUTPUT", "Worker", "出力")]
    [InlineData("critic", "CRITIC_REJECTED", "Critic", "却下")]
    [InlineData("verifier", "VERIFICATION_FAILED", "Verifier", "検証")]
    [InlineData("judge", "JUDGE_RUNTIME_FAILED", "Judge", "実行に失敗")]
    public void FailureHistoryIdentifiesBuiltInRole(string role, string code, string label, string reason)
    {
        var item = ModelHistoryItem.FromRun(new("old", DateTimeOffset.UtcNow, "failed", true, [],
            Failure: new(role, code)));
        Assert.StartsWith($"失敗箇所　{label}", item.Details);
        Assert.Contains(role == "verifier" ? "モデル不使用" : "モデル名不明", item.Details);
        Assert.Contains("使用モデルの記録なし", item.Details);
        Assert.Contains(reason, item.Details);
        Assert.Contains(code, item.Details);
    }

    [Theory]
    [InlineData("secret/name.gguf")]
    [InlineData("secret\\name.gguf")]
    [InlineData("secret\nname.gguf")]
    public void FailureNeverShowsAPathOrControlCharacters(string file)
    {
        var item = ModelHistoryItem.FromRun(new("run", DateTimeOffset.UtcNow, "failed", false, [],
            Failure: new("worker", "MODEL_TIMEOUT", ModelName: file)));
        Assert.DoesNotContain("secret", item.Details);
        Assert.Contains("使用モデルの記録なし", item.Details);
        Assert.Contains("モデル名不明", item.Details);
    }

    [Fact]
    public void FailureHistoryDoesNotExposeUnknownNamesOrCodes()
    {
        var history = ModelHistoryItem.FromRun(new("old", DateTimeOffset.UtcNow, "failed", false, [],
            Failure: new("user_agent", "private-error", "unsafe/name", 1)));
        Assert.Contains("担当を特定できません", history.Details);
        Assert.DoesNotContain("unsafe", history.Details);
        Assert.DoesNotContain("private", history.Details);
    }

    [Fact]
    public async Task RunStreamReconnectsFromLastSequenceAndIgnoresDuplicates()
    {
        var client = new FakeLocalApiClient
        {
            StreamMode = FakeStreamMode.DisconnectThenTerminal,
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        viewModel.Prompt = "Explain the plan";

        await viewModel.SendMessageCommand.ExecuteAsync();
        await viewModel.CurrentStreamTask;

        Assert.Equal([0L, 1L], client.StreamCursors);
        Assert.Equal([1L, 2L], viewModel.RunEvents.Select(item => item.Sequence));
        Assert.Equal(2, viewModel.LastAppliedSequence);
        Assert.Equal("cancelled", viewModel.RunState);
        Assert.Equal("キャンセル", viewModel.RunStateLabel);
        Assert.Empty(viewModel.Prompt);
    }

    [Fact]
    public async Task ExhaustedReconnectKeepsDurableRunAvailableForExplicitRetry()
    {
        var client = new FakeLocalApiClient
        {
            StreamMode = FakeStreamMode.AlwaysDisconnect,
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        viewModel.Prompt = "Keep running on Host";

        await viewModel.SendMessageCommand.ExecuteAsync();
        await viewModel.CurrentStreamTask;

        Assert.Equal([0L, 0L, 0L, 0L], client.StreamCursors);
        Assert.Equal("RUN_STREAM_RECONNECT_EXHAUSTED", viewModel.ErrorCode);
        Assert.Equal("run_test", viewModel.RunId);
        Assert.Equal("accepted", viewModel.RunState);
        Assert.True(viewModel.ReconnectEventsCommand.CanExecute(null));
    }

    [Fact]
    public async Task LongRunningSendCannotBeInvokedTwice()
    {
        var appendRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeLocalApiClient
        {
            AppendRelease = appendRelease,
            StreamMode = FakeStreamMode.Terminal,
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        viewModel.Prompt = "Only once";

        var first = viewModel.SendMessageCommand.ExecuteAsync();
        await client.AppendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await viewModel.SendMessageCommand.ExecuteAsync();
        appendRelease.SetResult();
        await first;
        await viewModel.CurrentStreamTask;

        Assert.Equal(1, client.AppendCalls);
        Assert.Single(viewModel.Messages);
    }

    [Fact]
    public async Task FailedRunStartKeepsPromptAndShowsNormalizedError()
    {
        var client = new FakeLocalApiClient
        {
            AppendException = new LocalApiException(
                HttpStatusCode.PreconditionFailed,
                new ApiErrorV1(
                    "CHAT_VERSION_CONFLICT",
                    "The Chat changed.",
                    false,
                    "cor_test",
                    new Dictionary<string, object?>())),
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        viewModel.Prompt = "Keep this draft";

        await viewModel.SendMessageCommand.ExecuteAsync();

        Assert.Equal("Keep this draft", viewModel.Prompt);
        Assert.Equal("CHAT_VERSION_CONFLICT", viewModel.ErrorCode);
        Assert.Empty(viewModel.RunId);
    }

    [Fact]
    public async Task CancelCommandMapsTerminalStateAndIsNotRepeated()
    {
        var client = new FakeLocalApiClient
        {
            StreamMode = FakeStreamMode.WaitForCancellation,
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        viewModel.Prompt = "Run until cancelled";
        await viewModel.SendMessageCommand.ExecuteAsync();

        Assert.True(viewModel.CancelRunCommand.CanExecute(null));
        await viewModel.CancelRunCommand.ExecuteAsync();
        await viewModel.CancelRunCommand.ExecuteAsync();

        Assert.Equal(1, client.CancelCalls);
        Assert.Equal("cancelled", viewModel.RunState);
        Assert.False(viewModel.CancelRunCommand.CanExecute(null));
    }

    [Fact]
    public async Task FailedCancelCanBeRetriedForTheSameActiveRun()
    {
        var client = new FakeLocalApiClient
        {
            RunContext = new("run_test", "executing", 3),
            StreamMode = FakeStreamMode.WaitForCancellation,
            CancelException = new HttpRequestException("Host unavailable"),
        };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        await vm.CancelRunCommand.ExecuteAsync();
        Assert.Equal("LOCAL_HOST_UNAVAILABLE", vm.ErrorCode);
        Assert.True(vm.CancelRunCommand.CanExecute(null));

        client.CancelException = null;
        await vm.CancelRunCommand.ExecuteAsync();
        await vm.CurrentStreamTask;
        Assert.Equal(2, client.CancelCalls);
        Assert.Equal("cancelled", vm.RunState);
        Assert.Empty(vm.ErrorCode);
    }

    [Fact]
    public async Task DisposeStopsLocalSubscriptionWithoutCancellingHostRun()
    {
        var client = new FakeLocalApiClient
        {
            StreamMode = FakeStreamMode.WaitForCancellation,
        };
        var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        viewModel.Prompt = "Keep durable run";
        await viewModel.SendMessageCommand.ExecuteAsync();
        await client.StreamStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await viewModel.DisposeAsync();

        Assert.Equal(0, client.CancelCalls);
        Assert.True(client.StreamCancellationObserved);
    }

    [Theory]
    [InlineData("send", true)]
    [InlineData("edit", true)]
    [InlineData("answer", false)]
    [InlineData("regenerate", true)]
    public async Task WebSearchAppliesOnlyToQuestionsInSelectedChat(string operation, bool expected)
    {
        var client = new FakeLocalApiClient { ChatResponse = CreateAdvancedChat(), StreamMode = FakeStreamMode.Terminal };
        await using var vm = new ChatViewModel(_ => Task.FromResult<ILocalApiClient>(client), new ImmediateDispatcher())
        {
            SearchEnabledFor = chatId => chatId == "cht_test"
        };
        await ConnectAndLoadAsync(vm);
        vm.Prompt = vm.EditContent = "質問";
        vm.SelectedMessage = vm.Messages[operation == "answer" ? 1 : 0];
        var command = operation switch
        {
            "send" => vm.SendMessageCommand,
            "regenerate" => vm.RegenerateMessageCommand,
            _ => vm.EditMessageCommand
        };
        await command.ExecuteAsync();
        await vm.CurrentStreamTask;
        Assert.Equal(expected, client.LastAppendRequest?.WebSearch ?? client.LastEditRequest?.WebSearch
            ?? client.LastRegenerateRequest?.WebSearch);
    }

    [Fact]
    public async Task SelectedSystemPromptVersionIsFixedOnNewRunRequest()
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat(),
            StreamMode = FakeStreamMode.Terminal,
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        viewModel.SelectedSystemPromptVersion = Assert.Single(
            viewModel.SystemPromptVersions,
            item => item.Id == "spv_1");
        viewModel.Prompt = "Use the selected prompt";

        await viewModel.SendMessageCommand.ExecuteAsync();
        await viewModel.CurrentStreamTask;

        Assert.Equal("spv_1", client.LastAppendRequest?.SystemPromptVersionId);
        Assert.Equal("brn_test", viewModel.ActiveBranchId);
        Assert.Equal("spv_1", viewModel.SelectedSystemPromptVersion.Id);
    }

    [Fact]
    public async Task EditCreatesReplacementBranchWithoutMutatingSourceMessages()
    {
        var chat = CreateAdvancedChat();
        var client = new FakeLocalApiClient
        {
            ChatResponse = chat,
            StreamMode = FakeStreamMode.Terminal,
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        var sourceMessages = viewModel.Messages.ToArray();
        viewModel.SelectedMessage = sourceMessages[0];
        viewModel.EditContent = "Edited question";

        await viewModel.EditMessageCommand.ExecuteAsync();
        await viewModel.CurrentStreamTask;

        Assert.Equal("msg_user", client.LastEditRequest?.ExpectedMessageId);
        Assert.Equal("brn_base", client.LastEditRequest?.TargetBranchId);
        Assert.Equal("spv_1", client.LastEditRequest?.SystemPromptVersionId);
        Assert.Equal("Original question", sourceMessages[0].Content);
        Assert.Equal("Original answer", sourceMessages[1].Content);
        var replacement = Assert.Single(viewModel.Messages);
        Assert.Equal("msg_edit", replacement.Id);
        Assert.Equal("msg_user", replacement.ReplacesMessageId);
        Assert.Equal("Edited question", replacement.Content);
        Assert.Equal("brn_edit", viewModel.ActiveBranchId);
        Assert.Equal(8, viewModel.ChatVersion);
    }

    [Fact]
    public async Task FailedEditPreservesConversationSelectionDraftVersionAndRunState()
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat(),
            EditException = new LocalApiException(
                HttpStatusCode.PreconditionFailed,
                new ApiErrorV1(
                    "CHAT_VERSION_CONFLICT",
                    "The Chat changed.",
                    false,
                    "cor_edit",
                    new Dictionary<string, object?>())),
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        var sourceMessages = viewModel.Messages.ToArray();
        var selectedPrompt = viewModel.SelectedSystemPromptVersion;
        viewModel.SelectedMessage = sourceMessages[0];
        viewModel.EditContent = "Preserve this edit";

        await viewModel.EditMessageCommand.ExecuteAsync();

        Assert.Equal(sourceMessages, viewModel.Messages);
        Assert.Same(sourceMessages[0], viewModel.SelectedMessage);
        Assert.Same(selectedPrompt, viewModel.SelectedSystemPromptVersion);
        Assert.Equal("Preserve this edit", viewModel.EditContent);
        Assert.Equal(7, viewModel.ChatVersion);
        Assert.Empty(viewModel.RunId);
        Assert.Equal("CHAT_VERSION_CONFLICT", viewModel.ErrorCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task RegenerateKeepsQuestionAndSourceSnapshot(int selected)
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat(),
            StreamMode = FakeStreamMode.Terminal,
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        var sourceMessages = viewModel.Messages.ToArray();
        viewModel.SelectedMessage = sourceMessages[selected];

        await viewModel.RegenerateMessageCommand.ExecuteAsync();
        await viewModel.CurrentStreamTask;

        Assert.Equal(sourceMessages[selected].Id, client.LastRegenerateRequest?.ExpectedMessageId);
        Assert.Equal("brn_base", client.LastRegenerateRequest?.TargetBranchId);
        Assert.Equal("spv_1", client.LastRegenerateRequest?.SystemPromptVersionId);
        Assert.Equal(["Original question", "Original answer"], sourceMessages.Select(item => item.Content));
        Assert.Same(sourceMessages[0], Assert.Single(viewModel.Messages));
        Assert.Null(viewModel.SelectedMessage);
        Assert.Equal("brn_regen", viewModel.ActiveBranchId);
        Assert.Equal(8, viewModel.ChatVersion);
    }

    [Fact]
    public async Task CompactPaneSwitchPreservesConversationDraftAndPromptSelection()
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat(),
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        var selectedMessage = viewModel.Messages[0];
        var selectedPrompt = viewModel.SelectedSystemPromptVersion;
        viewModel.SelectedMessage = selectedMessage;
        viewModel.EditContent = "Unsaved branch draft";

        viewModel.SetCompactLayout(true);
        await viewModel.ShowRunPaneCommand.ExecuteAsync();
        viewModel.SetCompactLayout(false);

        Assert.Equal("run", viewModel.SelectedPane);
        Assert.Same(selectedMessage, viewModel.SelectedMessage);
        Assert.Same(selectedPrompt, viewModel.SelectedSystemPromptVersion);
        Assert.Equal("Unsaved branch draft", viewModel.EditContent);
        Assert.Equal(7, viewModel.ChatVersion);
        Assert.Equal(2, viewModel.Messages.Count);
    }

    [Fact]
    public async Task MoveChatFolderPreservesConversationSelectionAndDraft()
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat(),
        };
        client.FolderItems.Add(new ChatFolderResponseV1(
            "cfd_research", "prj_test", "Research", 0, 0,
            new DateTimeOffset(2026, 8, 24, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 8, 24, 0, 0, 0, TimeSpan.Zero)));
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        var messages = viewModel.Messages.ToArray();
        viewModel.SelectedMessage = messages[0];
        viewModel.EditContent = "Unsaved edit";
        viewModel.SelectedChatFolder = Assert.Single(viewModel.ChatFolders, item => item.Id == "cfd_research");

        await viewModel.MoveChatCommand.ExecuteAsync();

        Assert.Equal("cfd_research", client.LastMoveRequest?.ChatFolderId);
        Assert.Equal("cfd_research", viewModel.ChatFolderId);
        Assert.Equal(8, viewModel.ChatVersion);
        Assert.Equal(messages, viewModel.Messages);
        Assert.Same(messages[0], viewModel.SelectedMessage);
        Assert.Equal("Unsaved edit", viewModel.EditContent);
    }

    [Fact]
    public async Task FailedChatFolderMovePreservesFolderConversationAndVersions()
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat(),
            MoveException = new LocalApiException(
                HttpStatusCode.PreconditionFailed,
                new ApiErrorV1(
                    "PRECONDITION_FAILED",
                    "The Chat changed.",
                    false,
                    "cor_folder",
                    new Dictionary<string, object?>())),
        };
        client.FolderItems.Add(new ChatFolderResponseV1(
            "cfd_research", "prj_test", "Research", 0, 0,
            new DateTimeOffset(2026, 8, 24, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 8, 24, 0, 0, 0, TimeSpan.Zero)));
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        var folder = Assert.Single(viewModel.ChatFolders, item => item.Id == "cfd_research");
        var message = viewModel.Messages[0];
        viewModel.SelectedChatFolder = folder;
        viewModel.SelectedMessage = message;
        viewModel.EditContent = "Keep draft";

        await viewModel.MoveChatCommand.ExecuteAsync();

        Assert.Same(folder, viewModel.SelectedChatFolder);
        Assert.Same(message, viewModel.SelectedMessage);
        Assert.Equal("Keep draft", viewModel.EditContent);
        Assert.Null(viewModel.ChatFolderId);
        Assert.Equal(7, viewModel.ChatVersion);
        Assert.Equal("PRECONDITION_FAILED", viewModel.ErrorCode);
    }

    [Fact]
    public async Task HistorySearchAndInspectorKeepTheLoadedConversation()
    {
        var client = new FakeLocalApiClient
        {
            History = [new("cht_test", "設計レビュー", "Alpha", "Drafts"), new("cht_other", "Notes", "Beta", null)],
        };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.HistoryQuery = "alpha";
        Assert.Empty(vm.FilteredHistory);
        foreach (var query in new[] { "設計", "DRAFT" })
        {
            vm.HistoryQuery = query;
            Assert.Equal("cht_test", Assert.Single(vm.FilteredHistory).Id);
        }
        vm.HistoryQuery = "未分類";
        Assert.Equal("cht_other", Assert.Single(vm.FilteredHistory).Id);
        vm.PendingChatId = "cht_other";
        Assert.Equal("cht_test", vm.ChatId);
        vm.Prompt = "下書き";
        Assert.Equal("conversation", vm.SelectedPane);
        await vm.ShowRunPaneCommand.ExecuteAsync();
        vm.SetCompactLayout(true);
        Assert.Equal("run", vm.SelectedPane);
        await vm.ShowConversationPaneCommand.ExecuteAsync();
        Assert.Equal("下書き", vm.Prompt);
    }

    [Fact]
    public async Task LegacyHistoryNeverTurnsStandaloneCreationIntoANamedProject()
    {
        var client = new FakeLocalApiClient { History = [new("cht_old", "以前", "My Project", null, "prj_old")] };
        await using var vm = CreateViewModel(client);
        await vm.CreateConversationCommand.ExecuteAsync();
        Assert.Equal("HOST_UPDATE_REQUIRED", vm.ErrorCode);
        Assert.Null(client.LastCreateChat);
        Assert.Equal("cht_old", Assert.Single(vm.SidebarChats).Chat!.Id);
        Assert.Equal("未分類", ChatViewModel.HistoryLocation(Assert.Single(vm.FilteredHistory)));
        vm.HistoryQuery = "My Project";
        Assert.Empty(vm.FilteredHistory);
    }

    [Fact]
    public async Task StandaloneCreationUsesNoFolderEvenWhenBrowsingAndKeepsFirstDraft()
    {
        var client = new FakeLocalApiClient { Workspace = new("prj_test", []) };
        await using var vm = CreateViewModel(client);
        await vm.ConnectCommand.ExecuteAsync();
        vm.Prompt = "下書き";
        vm.BrowseFolder(new("cfd_a", "選択中", 0, 1));
        vm.ChatTitle = "";
        await vm.QuickChatCommand.ExecuteAsync();
        Assert.NotNull(client.LastCreateChat);
        Assert.Null(client.LastCreateChat.ChatFolderId);
        Assert.Null(vm.BrowsedFolder);
        Assert.Equal("下書き", vm.Prompt);
        Assert.Equal("未分類", vm.ActiveLocation);
    }

    [Fact]
    public async Task SidebarKeepsAssignedChatVisibleWhenProjectOutlineTimesOutAndRecoversOnRefresh()
    {
        var client = new FakeLocalApiClient
        {
            SupportsHierarchy = true,
            History = [new("cht_test", "会話", "案件", "資料", "prj_test", "cfd_child", "計画 › 資料")],
            FolderRead = _ => throw new TaskCanceledException("HTTP timeout")
        };
        await using var vm = CreateViewModel(client);
        await vm.ConnectCommand.ExecuteAsync();
        Assert.True(vm.IsConnected);
        Assert.Equal("FOLDER_LIST_INCOMPLETE", vm.ErrorCode);
        var fallback = Assert.Single(vm.SidebarChats);
        Assert.Equal("計画 › 資料", fallback.Title);
        Assert.Equal("cht_test", Assert.Single(fallback.Children).Chat!.Id);
        client.FolderRead = null;
        client.FolderItems.Add(new("cfd_parent", "prj_test", "計画", 0, 0, default, default));
        client.FolderItems.Add(new("cfd_child", "prj_test", "資料", 0, 0, default, default, "cfd_parent"));
        await vm.RefreshHistoryCommand.ExecuteAsync();
        var parent = Assert.Single(vm.SidebarChats);
        var child = Assert.Single(parent.Children);
        Assert.Equal("計画", parent.Title);
        Assert.Equal("資料", child.Title);
        Assert.Equal("cht_test", Assert.Single(child.Children).Chat!.Id);
    }

    [Fact]
    public async Task FolderBrowserUsesIdsWhileGlobalSearchIncludesAncestorNames()
    {
        var client = new FakeLocalApiClient
        {
            History = [new("cht_a", "仕様", "案件", "資料", "prj_test", "cfd_leaf", "開発 › 資料"),
                       new("cht_b", "仕様", "案件", "資料", "prj_test", "cfd_other", "運用 › 資料")],
        };
        client.FolderItems.Add(new("cfd_root", "prj_test", "開発", 0, 0, default, default));
        client.FolderItems.Add(new("cfd_leaf", "prj_test", "資料", 0, 0, default, default, "cfd_root"));
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "下書き";
        vm.BrowseFolder(vm.ChatFolders.Single(f => f.Id == "cfd_leaf"));
        Assert.Equal("開発 › 資料", vm.BrowsingLabel);
        Assert.Equal("cht_a", Assert.Single(vm.FilteredHistory).Id);
        vm.HistoryQuery = "運用";
        Assert.Equal("運用 › 資料", ChatViewModel.HistoryLocation(Assert.Single(vm.FilteredHistory)));
        Assert.Equal("下書き", vm.Prompt);
        Assert.Equal("すべての会話", vm.BrowsingLabel);
    }

    [Theory]
    [InlineData(6, "履歴を更新")]
    [InlineData(8, "会話を開き直して")]
    public async Task BulkMovePreservesOpenDraftWhenRowAndEditorVersionsDiffer(long rowVersion, string guidance)
    {
        var client = new FakeLocalApiClient { ChatResponse = CreateAdvancedChat() with { Version = 7 } };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "未保存";
        await vm.MoveSelectionAsync([new(vm.ChatId, "対象", "案件", null, vm.ProjectId, Version: rowVersion)],
            vm.ProjectId, ChatFolderItemViewModel.Unfiled);
        Assert.Equal("PRECONDITION_FAILED", vm.ErrorCode);
        Assert.Contains(guidance, vm.ErrorMessage);
        Assert.Equal(7, vm.ChatVersion);
        Assert.Equal("未保存", vm.Prompt);
    }

    [Fact]
    public async Task LegacyHostCannotSilentlyCreateAnUnfiledChat()
    {
        var client = new FakeLocalApiClient();
        client.FolderItems.Add(new("cfd_place", "prj_test", "資料", 0, 0, default, default));
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "下書き";
        var folder = vm.ChatFolders.Single(f => f.Id == "cfd_place");
        await vm.CreateChatHereAsync(folder, "仕様");
        Assert.Equal("HOST_UPDATE_REQUIRED", vm.ErrorCode);
        Assert.Equal("下書き", vm.Prompt);
        Assert.Null(client.LastCreateChat);
        client.SupportsHierarchy = true;
        client.FolderRead = _ => throw new TaskCanceledException("Request timed out");
        await vm.CreateChatHereAsync(folder, "仕様");
        Assert.Equal("LOCAL_HOST_TIMEOUT", vm.ErrorCode);
        Assert.Equal("下書き", vm.Prompt);
        client.FolderRead = null;
        await vm.CreateChatHereAsync(folder, "仕様");
        Assert.Equal("cfd_place", client.LastCreateChat?.ChatFolderId);
        Assert.Equal("cfd_place", vm.ChatFolderId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PostCreateHistoryTimeoutOrCloseKeepsCommittedFolderChat(bool closeWindow)
    {
        var client = new FakeLocalApiClient { SupportsHierarchy = true };
        client.FolderItems.Add(new("cfd_place", "prj_test", "資料", 0, 0, default, default));
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HistoryRead = token => { entered.SetResult(); return refresh.Task.WaitAsync(token); };
        var create = vm.CreateChatHereAsync(vm.ChatFolders.Single(f => f.Id == "cfd_place"), "仕様");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (closeWindow) await vm.DisposeAsync();
        else refresh.SetException(new TaskCanceledException("HTTP timeout"));
        await create;
        Assert.Equal("cfd_place", vm.ChatFolderId);
        Assert.Equal("仕様", client.LastCreateChat?.Title);
        Assert.Equal(closeWindow ? string.Empty : "HISTORY_TIMEOUT", vm.ErrorCode);
        if (!closeWindow)
        {
            Assert.Contains("履歴を更新", vm.ErrorMessage);
            client.HistoryRead = null;
            client.History = [new(vm.ChatId, "仕様", "案件", "資料", vm.ProjectId, "cfd_place")];
            await vm.RefreshHistoryCommand.ExecuteAsync();
            Assert.Equal("仕様", Assert.Single(vm.FilteredHistory).Title);
        }
    }

    [Fact]
    public async Task FailedHistoryOpenKeepsTheCurrentChatAndDraft()
    {
        var client = new FakeLocalApiClient();
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "keep";
        vm.PendingChatId = "cht_missing";
        await vm.LoadChatCommand.ExecuteAsync();
        Assert.Equal("cht_test", vm.ChatId);
        Assert.Equal("keep", vm.Prompt);
        Assert.Equal("CHAT_NOT_FOUND", vm.ErrorCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstDestinationKeepsPretypedMessage(bool create)
    {
        await using var vm = CreateViewModel(new FakeLocalApiClient { Workspace = new("prj_test", []) });
        vm.Prompt = "書きかけの本文";
        vm.PendingChatId = "cht_test";
        await (create ? vm.CreateConversationCommand : vm.LoadChatCommand).ExecuteAsync();

        Assert.Equal("cht_test", vm.ChatId);
        Assert.Equal("書きかけの本文", vm.Prompt);
        Assert.True(vm.SendMessageCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderReadFailureOrCancellationKeepsEntireWorkspace(bool cancel)
    {
        var client = new FakeLocalApiClient { ChatResponse = CreateAdvancedChat() };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        var message = vm.Messages[0];
        vm.SelectedMessage = message;
        vm.EditContent = "editing A";
        vm.Prompt = "draft A";
        var originalFolder = vm.SelectedChatFolder;
        client.ChatResponse = CreateAdvancedChat() with { Id = "cht_B", ProjectId = "prj_B", Title = "B" };
        vm.PendingChatId = "cht_B";
        var folders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FolderRead = token => folders.Task.WaitAsync(token);
        using var cts = new CancellationTokenSource();

        var loading = vm.LoadChatCommand.ExecuteAsync(cts.Token);
        Assert.False(vm.SendMessageCommand.CanExecute(null));
        Assert.False(vm.CanSwitchChat);
        if (cancel)
            cts.Cancel();
        else
            folders.SetException(new HttpRequestException("Folders unavailable"));
        await loading;

        Assert.Equal("cht_test", vm.ChatId);
        Assert.Equal("prj_test", vm.ProjectId);
        Assert.Equal("Advanced Chat", vm.ActiveChatTitle);
        Assert.Equal("draft A", vm.Prompt);
        Assert.Same(message, vm.SelectedMessage);
        Assert.Equal("editing A", vm.EditContent);
        Assert.Same(originalFolder, vm.SelectedChatFolder);
        Assert.True(vm.CanSwitchChat);
        if (!cancel)
            Assert.Equal("LOCAL_HOST_UNAVAILABLE", vm.ErrorCode);
    }

    [Theory]
    [InlineData("executing", true)]
    [InlineData("awaiting_approval", true)]
    [InlineData("completed", false)]
    public async Task OpenRestoresHostRunStateAndWatchesOnlyNonterminalRuns(string state, bool active)
    {
        var client = new FakeLocalApiClient
        {
            RunContext = new("run_test", state, 17),
            StreamMode = FakeStreamMode.WaitForCancellation,
        };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "next";

        Assert.Equal("run_test", vm.RunId);
        Assert.Equal(state, vm.RunState);
        Assert.Equal(17, vm.LastAppliedSequence);
        Assert.Equal(active, vm.CancelRunCommand.CanExecute(null));
        Assert.Equal(!active, vm.SendMessageCommand.CanExecute(null));
        Assert.Equal(!active, vm.CanSwitchChat);
        if (active)
        {
            Assert.Equal([17L], client.StreamCursors);
            await vm.CancelRunCommand.ExecuteAsync();
            Assert.Equal(1, client.CancelCalls);
        }
        else
        {
            Assert.Empty(client.StreamCursors);
        }
    }

    [Theory]
    [InlineData("brn_test")]
    [InlineData("brn_other_client")]
    public async Task CompletionLoadsHostActiveBranchWithoutReopeningOrLosingDraft(string branch)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeLocalApiClient
        {
            RunContext = new("run_answer", "judging", 5),
            FinishStreamFor = "run_answer",
            SnapshotState = "completed",
            BeforeStream = (_, token) => release.Task.WaitAsync(token),
        };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "次の質問";
        var chat = (await client.GetChatAsync(vm.ChatId)).Value;
        client.ChatResponse = chat with
        {
            Version = chat.Version + 1,
            ActiveBranchId = branch,
            ActiveConversation = [new("msg_reply", branch, "msg_request", null,
                "assistant", "2 + 3 = 5", "internal", DateTimeOffset.UnixEpoch, [])],
        };
        client.RunContext = new("run_answer", "completed", 6);
        release.SetResult();
        await vm.CurrentStreamTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("2 + 3 = 5", Assert.Single(vm.Messages).Content);
        Assert.Equal(client.ChatResponse.Version, vm.ChatVersion);
        Assert.Equal(branch, vm.ActiveBranchId);
        Assert.Equal("次の質問", vm.Prompt);
        Assert.Equal("completed", vm.RunState);
    }

    [Fact]
    public async Task CompletedRunHandsOffToRemainingRunAndCancellationTargetsIt()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeLocalApiClient
        {
            RunContext = new("run_new", "executing", 20),
            StreamMode = FakeStreamMode.WaitForCancellation,
            SnapshotState = "completed",
        };
        client.BeforeStream = async (id, token) =>
        {
            if (id == "run_new")
                await finish.Task.WaitAsync(token);
            else
                subscribed.TrySetResult();
        };
        client.FinishStreamFor = "run_new";
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "next";
        client.RunContext = new("run_old", "executing", 3);
        finish.SetResult();
        await subscribed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("run_old", vm.RunId);
        Assert.Equal(3, vm.LastAppliedSequence);
        Assert.Equal([20L, 3L], client.StreamCursors);
        Assert.Empty(vm.RunEvents);
        Assert.True(vm.IsWatching);
        Assert.True(vm.CancelRunCommand.CanExecute(null));
        Assert.False(vm.SendMessageCommand.CanExecute(null));
        Assert.False(vm.CanSwitchChat);
        await vm.CancelRunCommand.ExecuteAsync();
        await vm.CurrentStreamTask;
        Assert.Equal("run_old", client.CancelledRunId);
        Assert.Equal("cancelled", vm.RunState);
        Assert.True(vm.SendMessageCommand.CanExecute(null));
        Assert.True(vm.CanSwitchChat);
    }

    [Fact]
    public async Task FailedTerminalLookupKeepsCommandsGuardedAndCanBeRetried()
    {
        var client = new FakeLocalApiClient { StreamMode = FakeStreamMode.WaitForCancellation };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "start";
        await vm.SendMessageCommand.ExecuteAsync();
        vm.Prompt = "next";
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.RunContextRead = token => lookup.Task.WaitAsync(token);
        await vm.CancelRunCommand.ExecuteAsync();
        Assert.False(vm.CanSwitchChat);
        Assert.False(vm.SendMessageCommand.CanExecute(null));
        lookup.SetException(new HttpRequestException("Host unavailable"));
        await vm.CurrentStreamTask;
        Assert.False(vm.CanSwitchChat);
        Assert.False(vm.SendMessageCommand.CanExecute(null));
        Assert.True(vm.ReconnectEventsCommand.CanExecute(null));

        client.RunContextRead = null;
        client.RunContext = new("run_other", "accepted", 4);
        await vm.ReconnectEventsCommand.ExecuteAsync();
        Assert.Equal("run_other", vm.RunId);
        Assert.Equal(4, client.StreamCursors.Last());
        Assert.True(vm.CancelRunCommand.CanExecute(null));
    }

    [Fact]
    public async Task RunContextMustBeKnownBeforeCommittingTheSelection()
    {
        var client = new FakeLocalApiClient();
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "draft";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.RunContextRead = token => release.Task.WaitAsync(token);
        client.ChatResponse = CreateAdvancedChat() with { Id = "cht_other" };
        vm.PendingChatId = "cht_other";
        var opening = vm.LoadChatCommand.ExecuteAsync();
        Assert.False(vm.CanSwitchChat);
        Assert.False(vm.SendMessageCommand.CanExecute(null));
        release.SetException(new HttpRequestException("Run state unavailable"));
        await opening;
        Assert.Equal("cht_test", vm.ChatId);
        Assert.Equal("draft", vm.Prompt);
        Assert.Equal("LOCAL_HOST_UNAVAILABLE", vm.ErrorCode);
    }

    [Fact]
    public async Task OlderManualHistoryReadCannotOverwriteANewerRefreshAfterCreate()
    {
        var client = new FakeLocalApiClient();
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HistoryRead = token => release.Task.WaitAsync(token);
        var older = vm.RefreshHistoryCommand.ExecuteAsync();
        try
        {
            client.HistoryRead = null;
            client.History = [new("cht_test", "New Chat", "Project", null)];
            await vm.CreateChatHereAsync(ChatFolderItemViewModel.Unfiled, "New Chat");
            Assert.Equal(client.History, vm.FilteredHistory);
        }
        finally
        {
            release.SetResult();
            await older;
        }
        Assert.Equal(client.History, vm.FilteredHistory);
    }

    [Fact]
    public async Task RunCanBeCancelledWhileHistoryReadIsPending()
    {
        var client = new FakeLocalApiClient { StreamMode = FakeStreamMode.WaitForCancellation };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "start";
        await vm.SendMessageCommand.ExecuteAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HistoryRead = token => release.Task.WaitAsync(token);
        var reading = vm.RefreshHistoryCommand.ExecuteAsync();
        try
        {
            Assert.False(reading.IsCompleted);
            Assert.False(vm.RefreshHistoryCommand.CanExecute(null));
            Assert.True(vm.CancelRunCommand.CanExecute(null));
            await vm.CancelRunCommand.ExecuteAsync();
            Assert.Equal(1, client.CancelCalls);
            Assert.Equal("cancelled", vm.RunState);
        }
        finally
        {
            release.SetResult();
            await reading;
        }
    }

    [Fact]
    public async Task ChangingTitleAndDeletingCurrentChatRefreshesHistoryAndClearsComposer()
    {
        var client = new FakeLocalApiClient { History = [new("cht_test", "旧タイトル", "Project", null)] };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        await vm.ChangeChatAsync(vm.ChatId, vm.ChatVersion, "新タイトル");
        Assert.Equal("新タイトル", vm.ActiveChatTitle);
        Assert.Equal("新タイトル", Assert.Single(vm.FilteredHistory).Title);
        vm.Prompt = "未送信";
        await vm.ChangeChatAsync(vm.ChatId, vm.ChatVersion, null);
        Assert.Empty(vm.ChatId);
        Assert.Empty(vm.FilteredHistory);
        Assert.Empty(vm.Prompt);
        Assert.False(vm.CanManageChat);
        Assert.False(vm.SendMessageCommand.CanExecute(null));
    }

    private static ChatViewModel CreateViewModel(FakeLocalApiClient client) => new(
        _ => Task.FromResult<ILocalApiClient>(client),
        new ImmediateDispatcher(),
        (_, _) => Task.CompletedTask);

    private static async Task ConnectAndLoadAsync(ChatViewModel viewModel)
    {
        await viewModel.ConnectCommand.ExecuteAsync();
        viewModel.PendingChatId = "cht_test";
        await viewModel.LoadChatCommand.ExecuteAsync();
        Assert.True(viewModel.IsConnected);
    }

    private static ChatResponseV1 CreateAdvancedChat()
    {
        var now = new DateTimeOffset(2026, 8, 24, 0, 0, 0, TimeSpan.Zero);
        return new ChatResponseV1(
            "cht_test",
            "prj_test",
            "Advanced Chat",
            "brn_base",
            "spv_1",
            7,
            now,
            [new ChatBranchResponseV1("brn_base", null, null, "initial", now)],
            [new SystemPromptVersionResponseV1("spv_1", 1, "art_prompt", "hash_prompt", now)],
            [
                new ChatMessageResponseV1(
                    "msg_user",
                    "brn_base",
                    null,
                    null,
                    "user",
                    "Original question",
                    "internal",
                    now,
                    []),
                new ChatMessageResponseV1(
                    "msg_assistant",
                    "brn_base",
                    "msg_user",
                    null,
                    "assistant",
                    "Original answer",
                    "internal",
                    now,
                    []),
            ]);
    }

    [Theory]
    [InlineData("別の名前")]
    [InlineData(null)]
    public async Task HistoryActionUsesTargetVersionAndPreservesOpenChat(string? newTitle)
    {
        var client = new FakeLocalApiClient
        {
            History = [new("cht_test", "同名", "A", null), new("cht_other", "同名", "B", null)],
        };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        var openTitle = vm.ActiveChatTitle;
        var openVersion = vm.ChatVersion;
        vm.Prompt = "未送信";
        vm.HistoryQuery = "同名";
        client.ChatResponse = CreateAdvancedChat() with { Id = "cht_other", Title = "対象の最新名", Version = 17 };

        ChatEditTarget? shown = null;
        await vm.EditChatAsync("cht_other", target =>
        {
            shown = target;
            return vm.ChangeChatAsync(target.Id, target.Version, newTitle);
        });
        Assert.Equal(new ChatEditTarget("cht_other", "対象の最新名", 17, "prj_test", null), shown);

        Assert.Equal(("cht_other", 17L), client.LastChatChange);
        Assert.Equal("cht_test", vm.ChatId);
        Assert.Equal(openTitle, vm.ActiveChatTitle);
        Assert.Equal(openVersion, vm.ChatVersion);
        Assert.Equal("未送信", vm.Prompt);
        Assert.Equal("cht_test", Assert.Single(vm.FilteredHistory).Id);
        vm.HistoryQuery = string.Empty;
        Assert.Equal(newTitle, vm.FilteredHistory.SingleOrDefault(item => item.Id == "cht_other")?.Title);
    }

    [Fact]
    public async Task MissingHistoryTargetReportsErrorBeforeConfirmation()
    {
        await using var vm = CreateViewModel(new FakeLocalApiClient());
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "未送信";
        var opened = false;
        await vm.EditChatAsync("cht_missing", _ => { opened = true; return Task.CompletedTask; });
        Assert.False(opened);
        Assert.Equal("CHAT_NOT_FOUND", vm.ErrorCode);
        Assert.Equal("cht_test", vm.ChatId);
        Assert.Equal("未送信", vm.Prompt);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ChatDialogIgnoresOverlappingRequestsAndReopensAfterFailure()
    {
        var client = new FakeLocalApiClient();
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        var dismissal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task Show(ChatEditTarget _) { calls++; return dismissal.Task; }
        var first = vm.EditChatAsync(vm.ChatId, Show);
        await vm.EditChatAsync("cht_missing", Show);
        Assert.False(first.IsCompleted);
        Assert.Equal(string.Empty, vm.ErrorCode);
        Assert.Equal(1, calls);
        dismissal.SetException(new InvalidOperationException("Dialog closed unexpectedly"));
        await first;
        Assert.Equal("DESKTOP_UNEXPECTED_ERROR", vm.ErrorCode);
        await vm.EditChatAsync(vm.ChatId, _ => { calls++; return Task.CompletedTask; });
        Assert.Equal(2, calls);
        Assert.Null(client.LastChatChange);
    }

    [Theory]
    [InlineData("VERSION_CONFLICT", "new title")]
    [InlineData("CHAT_RUN_ACTIVE", null)]
    public async Task RejectedHistoryEditKeepsWorkspaceAndShowsHostError(string code, string? title)
    {
        var client = new FakeLocalApiClient
        {
            History = [new("cht_other", "別のチャット", "Project", null)],
            ChatChangeException = new LocalApiException(
                title is null ? System.Net.HttpStatusCode.Conflict : System.Net.HttpStatusCode.PreconditionFailed,
                new ApiErrorV1(code, "変更できません。", false, "cor_test", new Dictionary<string, object?>())),
        };
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "下書き";
        client.ChatResponse = CreateAdvancedChat() with { Id = "cht_other", Title = "別のチャット", Version = 3 };
        await vm.EditChatAsync("cht_other", target => vm.ChangeChatAsync(target.Id, target.Version, title));
        Assert.Equal(code, vm.ErrorCode);
        Assert.Equal("cht_test", vm.ChatId);
        Assert.Equal("下書き", vm.Prompt);
        Assert.Equal("別のチャット", Assert.Single(vm.FilteredHistory).Title);
    }

    [Fact]
    public async Task HistoryMoveUsesOtherRowsProjectAndVersionAndPreservesOpenDraft()
    {
        var client = new FakeLocalApiClient
        {
            History = [new("cht_test", "同名", "A", null), new("cht_other", "同名", "B", null)],
        };
        client.FolderItems.Add(new("cfd_a", "prj_test", "作業中", 0, 0, default, default));
        client.FolderItems.Add(new("cfd_b", "prj_other", "作業中", 0, 0, default, default));
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        var openVersion = vm.ChatVersion;
        var openSelection = vm.SelectedChatFolder;
        vm.Prompt = "下書き";
        vm.HistoryQuery = "作業中";
        client.ChatResponse = CreateAdvancedChat() with { Id = "cht_other", ProjectId = "prj_other", Version = 17 };

        IReadOnlyList<ChatFolderItemViewModel>? offered = null;
        await vm.MoveHistoryChatAsync("cht_other", (_, choices) =>
        {
            offered = choices;
            return Task.FromResult(choices.LastOrDefault());
        });
        Assert.Equal(new string?[] { null, "cfd_b" }, offered!.Select(folder => folder.Id));
        Assert.Equal(("cht_other", 17L), client.LastMoveTarget);
        Assert.Equal("cfd_b", client.LastMoveRequest?.ChatFolderId);
        Assert.Equal("cht_other", Assert.Single(vm.FilteredHistory).Id);
        Assert.Equal("cht_test", vm.ChatId);
        Assert.Equal(openVersion, vm.ChatVersion);
        Assert.Null(vm.ChatFolderId);
        Assert.Same(openSelection, vm.SelectedChatFolder);
        Assert.Equal("下書き", vm.Prompt);
    }

    [Fact]
    public async Task HistoryMoveCanCancelKeepCurrentFolderOrMoveOpenChatToUnfiled()
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat() with { ChatFolderId = "cfd_old" },
            History = [new("cht_test", "チャット", "Project", "元の場所")],
        };
        client.FolderItems.Add(new("cfd_old", "prj_test", "元の場所", 0, 0, default, default));
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.Prompt = "下書き";
        await vm.MoveHistoryChatAsync(vm.ChatId, (_, _) => Task.FromResult<ChatFolderItemViewModel?>(null));
        await vm.MoveHistoryChatAsync(vm.ChatId, (target, choices) =>
            Task.FromResult(choices.FirstOrDefault(folder => folder.Id == target.FolderId)));
        Assert.Null(client.LastMoveRequest);
        await vm.MoveHistoryChatAsync(vm.ChatId, (_, choices) => Task.FromResult(choices.FirstOrDefault(folder => folder.Id is null)));
        Assert.NotNull(client.LastMoveRequest);
        Assert.Null(client.LastMoveRequest.ChatFolderId);
        Assert.Null(vm.ChatFolderId);
        Assert.Equal(8, vm.ChatVersion);
        Assert.Equal(ChatFolderItemViewModel.Unfiled, vm.SelectedChatFolder);
        Assert.Null(Assert.Single(vm.FilteredHistory).FolderName);
        Assert.Equal("下書き", vm.Prompt);
    }

    [Fact]
    public async Task HistoryMovePreservesIndependentFolderManagerSelectionAndNameDraft()
    {
        var client = new FakeLocalApiClient { ChatResponse = CreateAdvancedChat() };
        client.FolderItems.Add(new("cfd_draft", "prj_test", "編集元", 0, 0, default, default));
        client.FolderItems.Add(new("cfd_target", "prj_test", "移動先", 1, 0, default, default));
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        vm.SelectedChatFolder = vm.ChatFolders.Single(folder => folder.Id == "cfd_draft");
        vm.ChatFolderName = "未保存のフォルダー名";
        await vm.MoveHistoryChatAsync(vm.ChatId, (_, choices) => Task.FromResult(choices.FirstOrDefault(folder => folder.Id == "cfd_target")));
        Assert.Equal("cfd_target", vm.ChatFolderId);
        Assert.Equal("移動先", vm.ChatFolderSummary);
        Assert.Equal("cfd_draft", vm.SelectedChatFolder?.Id);
        Assert.Equal("未保存のフォルダー名", vm.ChatFolderName);
    }

    [Fact]
    public async Task FailedHistoryMovePreservesPlacementAndReleasesDialog()
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat(),
            History = [new("cht_test", "チャット", "Project", null)],
            MoveException = new LocalApiException(HttpStatusCode.PreconditionFailed,
                new ApiErrorV1("PRECONDITION_FAILED", "Chat changed.", false, "cor_test", new Dictionary<string, object?>())),
        };
        client.FolderItems.Add(new("cfd_new", "prj_test", "移動先", 0, 0, default, default));
        await using var vm = CreateViewModel(client);
        await ConnectAndLoadAsync(vm);
        await vm.MoveHistoryChatAsync(vm.ChatId, (_, choices) => Task.FromResult(choices.LastOrDefault()));
        Assert.Equal("PRECONDITION_FAILED", vm.ErrorCode);
        Assert.Null(vm.ChatFolderId);
        Assert.Equal(7, vm.ChatVersion);
        Assert.Null(Assert.Single(vm.FilteredHistory).FolderName);
        Assert.True(vm.CanManageChat);
        var reopened = false;
        await vm.EditChatAsync(vm.ChatId, _ => { reopened = true; return Task.CompletedTask; });
        Assert.True(reopened);
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public Task EnqueueAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }
    }

    private enum FakeStreamMode
    {
        Terminal,
        DisconnectThenTerminal,
        RouteAndFail,
        AlwaysDisconnect,
        WaitForCancellation,
    }

    private sealed class FakeLocalApiClient : ILocalApiClient
    {
        public Task<LocalApiResponse<MessageActionResultV1>> ChangeMessagesAsync(string chatId, long version,
            string messageId, bool fork, string key, CancellationToken token) => throw new NotSupportedException();

        public (string Id, long Version)? LastChatChange { get; private set; }
        public LocalApiException? ChatChangeException { get; init; }

        public Task<LocalApiResponse<ChatResponseV1>> RenameChatAsync(string id, long version, string title, CancellationToken token)
        {
            LastChatChange = (id, version);
            if (ChatChangeException is not null) throw ChatChangeException;
            ChatResponse = (ChatResponse ?? CreateChat()) with { Title = title, Version = version + 1 };
            History = History.Select(item => item.Id == id ? item with { Title = title } : item).ToArray();
            return Task.FromResult(new LocalApiResponse<ChatResponseV1>(ChatResponse, version + 1, "cor_test"));
        }
        public Task<LocalApiResponse<bool>> MoveChatsAsync(string projectId, MoveChatsRequestV1 request, string key, CancellationToken token) => throw new NotSupportedException();

        public Task<LocalApiResponse<bool>> DeleteChatAsync(string id, long version, CancellationToken token)
        {
            LastChatChange = (id, version);
            if (ChatChangeException is not null) throw ChatChangeException;
            History = History.Where(item => item.Id != id).ToArray();
            return Task.FromResult(new LocalApiResponse<bool>(true, null, "cor_test"));
        }
        private readonly DateTimeOffset _now = new(2026, 8, 24, 0, 0, 0, TimeSpan.Zero);

        public int AppendCalls { get; private set; }

        public int CancelCalls { get; private set; }
        public Exception? CancelException { get; set; }
        public string? CancelledRunId { get; private set; }
        private TaskCompletionSource _hostTerminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public RunFailureV1? Failure { get; init; }
        public string SnapshotState { get; init; } = "cancelled";
        public string? FinishStreamFor { get; set; }
        public Func<string, CancellationToken, Task>? BeforeStream { get; set; }

        public List<long> StreamCursors { get; } = [];

        public TaskCompletionSource AppendStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource StreamStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? AppendRelease { get; init; }

        public Exception? AppendException { get; init; }

        public Exception? EditException { get; init; }

        public Exception? RegenerateException { get; init; }

        public Exception? MoveException { get; init; }

        public ChatResponseV1? ChatResponse { get; set; }
        public bool SupportsHierarchy { get; set; }
        public CreateChatRequestV1? LastCreateChat { get; private set; }

        public Func<CancellationToken, Task>? FolderRead { get; set; }

        public Func<CancellationToken, Task>? HistoryRead { get; set; }

        public AppendMessageRequestV1? LastAppendRequest { get; private set; }

        public EditMessageRequestV1? LastEditRequest { get; private set; }

        public RegenerateMessageRequestV1? LastRegenerateRequest { get; private set; }

        public MoveChatRequestV1? LastMoveRequest { get; private set; }
        public (string ChatId, long Version)? LastMoveTarget { get; private set; }

        public List<ChatFolderResponseV1> FolderItems { get; } = [];

        public FakeStreamMode StreamMode { get; init; }

        public bool StreamCancellationObserved { get; private set; }

        public ChatWorkspaceV1? Workspace { get; set; }
        public IReadOnlyList<ChatHistoryItemV1> History { get; set; } = [];

        public async Task<LocalApiResponse<ChatHistoryPageV1>> ListHistoryAsync(string? cursor, CancellationToken cancellationToken = default)
        {
            var snapshot = History;
            if (HistoryRead is not null)
                await HistoryRead(cancellationToken);
            return new(new(snapshot, null, Workspace), null, null);
        }

        public Task<LocalApiResponse<ProjectResponseV1>> CreateProjectAsync(
            CreateProjectRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalApiResponse<ProjectResponseV1>(
                new ProjectResponseV1("prj_test", request.Name, _now),
                null,
                "cor_test"));

        public Task<LocalApiResponse<ChatResponseV1>> CreateChatAsync(
            string projectId,
            CreateChatRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            LastCreateChat = request;
            return Task.FromResult(new LocalApiResponse<ChatResponseV1>(
                CreateChat() with { ChatFolderId = request.ChatFolderId }, 0, "cor_test"));
        }

        public ChatRunContextV1 RunContext { get; set; } = ChatRunContextV1.Empty;

        public Func<CancellationToken, Task>? RunContextRead { get; set; }

        public async Task<LocalApiResponse<ChatRunContextV1>> GetChatRunContextAsync(string chatId, CancellationToken cancellationToken = default)
        {
            if (RunContextRead is not null)
                await RunContextRead(cancellationToken);
            return new(RunContext, null, "cor_test");
        }

        public Task<LocalApiResponse<ChatResponseV1>> GetChatAsync(
            string chatId,
            CancellationToken cancellationToken = default) =>
            chatId == "cht_missing"
                ? throw new LocalApiException(System.Net.HttpStatusCode.NotFound,
                    new ApiErrorV1("CHAT_NOT_FOUND", "Chat not found.", false, "cor_test", new Dictionary<string, object?>()))
                : Task.FromResult(new LocalApiResponse<ChatResponseV1>(ChatResponse ?? CreateChat(), 0, "cor_test"));

        public async Task<LocalApiResponse<ChatFolderListResponseV1>> ListChatFoldersAsync(
            string projectId,
            CancellationToken cancellationToken = default)
        {
            if (FolderRead is not null)
                await FolderRead(cancellationToken);
            return new(new([.. FolderItems.Where(folder => folder.ProjectId == projectId)], SupportsHierarchy), null, "cor_test");
        }

        public Task<LocalApiResponse<ChatFolderResponseV1>> CreateChatFolderAsync(
            string projectId,
            CreateChatFolderRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            CreateFolder(projectId, request);

        private Task<LocalApiResponse<ChatFolderResponseV1>> CreateFolder(
            string projectId,
            CreateChatFolderRequestV1 request)
        {
            var folder = new ChatFolderResponseV1(
                "cfd_test", projectId, request.Name, request.SortOrder, 0, _now, _now);
            FolderItems.Add(folder);
            return Task.FromResult(new LocalApiResponse<ChatFolderResponseV1>(folder, 0, "cor_test"));
        }

        public Task<LocalApiResponse<ChatFolderResponseV1>> UpdateChatFolderAsync(
            string folderId,
            long expectedVersion,
            UpdateChatFolderRequestV1 request,
            CancellationToken cancellationToken = default) =>
            UpdateFolder(folderId, expectedVersion, request);

        private Task<LocalApiResponse<ChatFolderResponseV1>> UpdateFolder(
            string folderId,
            long expectedVersion,
            UpdateChatFolderRequestV1 request)
        {
            FolderItems.RemoveAll(item => item.Id == folderId);
            var folder = new ChatFolderResponseV1(folderId, "prj_test", request.Name, request.SortOrder, expectedVersion + 1, _now, _now);
            FolderItems.Add(folder);
            return Task.FromResult(new LocalApiResponse<ChatFolderResponseV1>(folder, expectedVersion + 1, "cor_test"));
        }

        public Task<LocalApiResponse<ChatFolderResponseV1>> DeleteChatFolderAsync(
            string folderId,
            long expectedVersion,
            CancellationToken cancellationToken = default) =>
            DeleteFolder(folderId, expectedVersion);

        private Task<LocalApiResponse<ChatFolderResponseV1>> DeleteFolder(string folderId, long expectedVersion)
        {
            FolderItems.RemoveAll(item => item.Id == folderId);
            return Task.FromResult(new LocalApiResponse<ChatFolderResponseV1>(
                new ChatFolderResponseV1(folderId, "prj_test", "Deleted", 0, expectedVersion, _now, _now),
                null,
                "cor_test"));
        }

        public Task<LocalApiResponse<ChatResponseV1>> MoveChatAsync(
            string chatId,
            long expectedVersion,
            MoveChatRequestV1 request,
            CancellationToken cancellationToken = default)
        {
            LastMoveRequest = request;
            LastMoveTarget = (chatId, expectedVersion);
            if (MoveException is not null)
            {
                throw MoveException;
            }

            var name = FolderItems.FirstOrDefault(folder => folder.Id == request.ChatFolderId)?.Name;
            History = History.Select(item => item.Id == chatId ? item with { FolderName = name } : item).ToArray();
            return Task.FromResult(new LocalApiResponse<ChatResponseV1>(
                (ChatResponse ?? CreateChat()) with { Id = chatId, Version = expectedVersion + 1, ChatFolderId = request.ChatFolderId },
                expectedVersion + 1,
                "cor_test"));
        }

        public Task<LocalApiResponse<SystemPromptVersionResponseV1>> AddSystemPromptAsync(
            string chatId,
            long expectedVersion,
            CreateSystemPromptVersionRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async Task<LocalApiResponse<RunAcceptedResponseV1>> AppendMessageAsync(
            string chatId,
            long expectedVersion,
            AppendMessageRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            AppendCalls++;
            LastAppendRequest = request;
            AppendStarted.TrySetResult();
            if (AppendException is not null)
            {
                throw AppendException;
            }

            if (AppendRelease is not null)
            {
                await AppendRelease.Task.WaitAsync(cancellationToken);
            }

            return new LocalApiResponse<RunAcceptedResponseV1>(
                new RunAcceptedResponseV1(
                    "msg_test",
                    "run_test",
                    "accepted",
                    "/api/v1/runs/run_test/events",
                    "brn_test",
                    expectedVersion + 1),
                expectedVersion + 1,
                "cor_test");
        }

        public Task<LocalApiResponse<RunAcceptedResponseV1>> EditMessageAsync(
            string messageId,
            long expectedVersion,
            EditMessageRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            LastEditRequest = request;
            if (EditException is not null)
            {
                throw EditException;
            }

            return Task.FromResult(new LocalApiResponse<RunAcceptedResponseV1>(
                new RunAcceptedResponseV1(
                    "msg_edit",
                    "run_test",
                    "accepted",
                    "/api/v1/runs/run_test/events",
                    "brn_edit",
                    8),
                8,
                "cor_edit"));
        }

        public Task<LocalApiResponse<RunAcceptedResponseV1>> RegenerateMessageAsync(
            string messageId,
            long expectedVersion,
            string idempotencyKey,
            CancellationToken cancellationToken = default) => RegenerateMessageAsync(
                messageId,
                expectedVersion,
                new RegenerateMessageRequestV1(),
                idempotencyKey,
                cancellationToken);

        public Task<LocalApiResponse<RunAcceptedResponseV1>> RegenerateMessageAsync(
            string messageId,
            long expectedVersion,
            RegenerateMessageRequestV1 request,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            LastRegenerateRequest = request;
            if (RegenerateException is not null)
            {
                throw RegenerateException;
            }

            return Task.FromResult(new LocalApiResponse<RunAcceptedResponseV1>(
                new RunAcceptedResponseV1(
                    messageId,
                    "run_test",
                    "accepted",
                    "/api/v1/runs/run_test/events",
                    "brn_regen",
                    8),
                8,
                "cor_regen"));
        }

        public Task<LocalApiResponse<RunSnapshotResponseV1>> GetRunAsync(
            string runId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalApiResponse<RunSnapshotResponseV1>(
                CreateSnapshot(runId == CancelledRunId ? "cancelled" : SnapshotState) with { RunId = runId, Failure = Failure }, 1, "cor_test"));

        public Task<LocalApiResponse<RunSnapshotResponseV1>> CancelRunAsync(
            string runId,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            CancelCalls++;
            if (CancelException is not null)
                throw CancelException;
            CancelledRunId = runId;
            if (RunContext.RunId == runId)
                RunContext = RunContext with { State = "cancelled" };
            _hostTerminal.TrySetResult();
            return Task.FromResult(new LocalApiResponse<RunSnapshotResponseV1>(
                CreateSnapshot("cancelled") with { RunId = runId },
                1,
                "cor_test"));
        }

        public async IAsyncEnumerable<RunEventV1> WatchRunEventsAsync(
            string runId,
            long afterSequence = 0,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _hostTerminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            StreamCursors.Add(afterSequence);
            StreamStarted.TrySetResult();
            if (BeforeStream is not null)
                await BeforeStream(runId, cancellationToken);
            if (FinishStreamFor == runId)
            {
                yield return new RunEventV1(afterSequence + 1, "run.phase.changed.v1", "{\"phase\":\"completed\"}");
                yield break;
            }
            if (StreamMode == FakeStreamMode.RouteAndFail)
            {
                yield return new(1, "run.route.selected.v1", """{"run_state":"planning"}""");
                yield return new(2, "task.state.changed.v1", """{"state":"completed"}""");
                yield return new(3, "run.failed.v1", """{"state":"failed"}""");
                yield break;
            }
            if (StreamMode == FakeStreamMode.AlwaysDisconnect)
            {
                throw new HttpRequestException("simulated persistent disconnect");
            }

            if (StreamMode == FakeStreamMode.WaitForCancellation)
            {
                try
                {
                    await _hostTerminal.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    StreamCancellationObserved = true;
                    yield break;
                }
                yield return new RunEventV1(afterSequence + 1, "run.phase.changed.v1", "{\"phase\":\"cancelled\"}");
                yield break;
            }

            if (StreamMode == FakeStreamMode.DisconnectThenTerminal && StreamCursors.Count == 1)
            {
                yield return new RunEventV1(1, "run.accepted.v1", "{\"phase\":\"accepted\"}");
                throw new HttpRequestException("simulated disconnect");
            }

            if (StreamMode == FakeStreamMode.DisconnectThenTerminal)
            {
                yield return new RunEventV1(1, "run.accepted.v1", "{\"phase\":\"accepted\"}");
            }

            yield return new RunEventV1(2, "run.phase.changed.v1", "{\"phase\":\"cancelled\"}");
        }

        public Task<LocalApiResponse<ApplicationLogPageV1>> QueryLogsAsync(
            ApplicationLogQueryV1 query,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ApplicationLogRecordV1> WatchLogEventsAsync(
            ApplicationLogQueryV1 query,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        private ChatResponseV1 CreateChat() => new(
            "cht_test",
            "prj_test",
            "Test Chat",
            "brn_test",
            null,
            0,
            _now,
            [new ChatBranchResponseV1("brn_test", null, null, "initial", _now)],
            [],
            []);

        private RunSnapshotResponseV1 CreateSnapshot(string state) => new(
            "run_test",
            "prj_test",
            "cht_test",
            "brn_test",
            "msg_test",
            null,
            "model_default",
            "balanced",
            state,
            state == "cancelled" ? "cancelled_by_user" : null,
            _now,
            _now,
            state == "cancelled" ? 1 : 0);
    }
}
