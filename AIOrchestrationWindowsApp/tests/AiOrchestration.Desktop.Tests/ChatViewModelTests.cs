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

    [Fact]
    public async Task RegenerateStartsNewBranchBeforeSelectedMessageAndKeepsSourceSnapshot()
    {
        var client = new FakeLocalApiClient
        {
            ChatResponse = CreateAdvancedChat(),
            StreamMode = FakeStreamMode.Terminal,
        };
        await using var viewModel = CreateViewModel(client);
        await ConnectAndLoadAsync(viewModel);
        var sourceMessages = viewModel.Messages.ToArray();
        viewModel.SelectedMessage = sourceMessages[1];

        await viewModel.RegenerateMessageCommand.ExecuteAsync();
        await viewModel.CurrentStreamTask;

        Assert.Equal("msg_assistant", client.LastRegenerateRequest?.ExpectedMessageId);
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

    private static ChatViewModel CreateViewModel(FakeLocalApiClient client) => new(
        _ => Task.FromResult<ILocalApiClient>(client),
        new ImmediateDispatcher(),
        (_, _) => Task.CompletedTask);

    private static async Task ConnectAndLoadAsync(ChatViewModel viewModel)
    {
        await viewModel.ConnectCommand.ExecuteAsync();
        viewModel.ChatId = "cht_test";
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
        AlwaysDisconnect,
        WaitForCancellation,
    }

    private sealed class FakeLocalApiClient : ILocalApiClient
    {
        private readonly DateTimeOffset _now = new(2026, 8, 24, 0, 0, 0, TimeSpan.Zero);

        public int AppendCalls { get; private set; }

        public int CancelCalls { get; private set; }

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

        public ChatResponseV1? ChatResponse { get; init; }

        public AppendMessageRequestV1? LastAppendRequest { get; private set; }

        public EditMessageRequestV1? LastEditRequest { get; private set; }

        public RegenerateMessageRequestV1? LastRegenerateRequest { get; private set; }

        public MoveChatRequestV1? LastMoveRequest { get; private set; }

        public List<ChatFolderResponseV1> FolderItems { get; } = [];

        public FakeStreamMode StreamMode { get; init; }

        public bool StreamCancellationObserved { get; private set; }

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
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalApiResponse<ChatResponseV1>(CreateChat(), 0, "cor_test"));

        public Task<LocalApiResponse<ChatResponseV1>> GetChatAsync(
            string chatId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalApiResponse<ChatResponseV1>(ChatResponse ?? CreateChat(), 0, "cor_test"));

        public Task<LocalApiResponse<ChatFolderListResponseV1>> ListChatFoldersAsync(
            string projectId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new LocalApiResponse<ChatFolderListResponseV1>(
                new ChatFolderListResponseV1([.. FolderItems]),
                null,
                "cor_test"));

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
            CancellationToken cancellationToken = default) =>
            MoveChat(expectedVersion, request);

        private Task<LocalApiResponse<ChatResponseV1>> MoveChat(long expectedVersion, MoveChatRequestV1 request)
        {
            LastMoveRequest = request;
            if (MoveException is not null)
            {
                throw MoveException;
            }

            return Task.FromResult(new LocalApiResponse<ChatResponseV1>(
                (ChatResponse ?? CreateChat()) with { Version = expectedVersion + 1, ChatFolderId = request.ChatFolderId },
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
                    1),
                1,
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
            Task.FromResult(new LocalApiResponse<RunSnapshotResponseV1>(CreateSnapshot("cancelled"), 1, "cor_test"));

        public Task<LocalApiResponse<RunSnapshotResponseV1>> CancelRunAsync(
            string runId,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            CancelCalls++;
            return Task.FromResult(new LocalApiResponse<RunSnapshotResponseV1>(
                CreateSnapshot("cancelled"),
                1,
                "cor_test"));
        }

        public async IAsyncEnumerable<RunEventV1> WatchRunEventsAsync(
            string runId,
            long afterSequence = 0,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamCursors.Add(afterSequence);
            StreamStarted.TrySetResult();
            if (StreamMode == FakeStreamMode.AlwaysDisconnect)
            {
                throw new HttpRequestException("simulated persistent disconnect");
            }

            if (StreamMode == FakeStreamMode.WaitForCancellation)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    StreamCancellationObserved = true;
                }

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
