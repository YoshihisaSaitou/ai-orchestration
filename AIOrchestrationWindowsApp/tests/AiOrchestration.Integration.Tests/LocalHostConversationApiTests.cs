using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Presentation;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace AiOrchestration.Integration.Tests;

public sealed class LocalHostConversationApiTests
{
    private const string Token = "test-session-token-with-at-least-256-bits-of-input";

    [Fact]
    public async Task TypedClientUsesAuthenticatedIdempotentApiAndRestoresAfterHostRestart()
    {
        using var database = new TemporaryDatabase();
        await using var firstHost = await StartHostAsync(database.ConnectionString, Token);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(firstHost), Token);

        var createdProject = await client.CreateProjectAsync(new CreateProjectRequestV1("Project"), "project-create");
        var replayedProject = await client.CreateProjectAsync(new CreateProjectRequestV1("Project"), "project-create");
        Assert.Equal(createdProject.Value.Id, replayedProject.Value.Id);
        Assert.Equal(createdProject.CorrelationId, replayedProject.CorrelationId);

        var keyConflict = await Assert.ThrowsAsync<LocalApiException>(() =>
            client.CreateProjectAsync(new CreateProjectRequestV1("Different"), "project-create"));
        Assert.Equal(HttpStatusCode.Conflict, keyConflict.StatusCode);
        Assert.Equal("IDEMPOTENCY_KEY_CONFLICT", keyConflict.Error.Code);

        var createdChat = await client.CreateChatAsync(
            createdProject.Value.Id,
            new CreateChatRequestV1("Chat"),
            "chat-create");
        Assert.Equal(0, createdChat.Version);

        var messageRequest = new AppendMessageRequestV1("user", "original", "internal", []);
        var message = await client.AppendMessageAsync(createdChat.Value.Id, 0, messageRequest, "message-append");
        var replayedMessage = await client.AppendMessageAsync(createdChat.Value.Id, 0, messageRequest, "message-append");
        Assert.Equal(message.Value.MessageId, replayedMessage.Value.MessageId);
        Assert.Equal(message.Value.RunId, replayedMessage.Value.RunId);
        Assert.Equal(1, replayedMessage.Version);

        var stale = await Assert.ThrowsAsync<LocalApiException>(() =>
            client.AppendMessageAsync(createdChat.Value.Id, 0, messageRequest, "stale-then-retry"));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        var secondMessage = await client.AppendMessageAsync(
            createdChat.Value.Id,
            1,
            new AppendMessageRequestV1("user", "follow-up", "internal", []),
            "stale-then-retry");
        Assert.Equal(2, secondMessage.Version);

        var edit = await client.EditMessageAsync(
            message.Value.MessageId,
            2,
            new EditMessageRequestV1("edited", []),
            "message-edit");
        Assert.Equal(3, edit.Version);
        var editRun = await client.GetRunAsync(edit.Value.RunId);
        Assert.Equal(edit.Value.MessageId, editRun.Value.RequestMessageId);
        Assert.Equal(edit.Value.BranchId, editRun.Value.BranchId);

        var regeneration = await client.RegenerateMessageAsync(
            edit.Value.MessageId,
            3,
            "message-regenerate");
        Assert.Equal(4, regeneration.Version);
        var regenerationRun = await client.GetRunAsync(regeneration.Value.RunId);
        Assert.Equal(edit.Value.MessageId, regenerationRun.Value.RequestMessageId);
        Assert.Equal(regeneration.Value.BranchId, regenerationRun.Value.BranchId);

        var prompt = await client.AddSystemPromptAsync(
            createdChat.Value.Id,
            4,
            new CreateSystemPromptVersionRequestV1("art_prompt", "sha256:prompt"),
            "prompt-add");
        Assert.Equal(5, prompt.Version);

        await firstHost.StopAsync();
        await using var restartedHost = await StartHostAsync(database.ConnectionString, new string('r', 48));
        var rotatedClient = new LocalApiClient(httpClient, GetApiAddress(restartedHost), Token);
        var rotated = await Assert.ThrowsAsync<LocalApiException>(() => rotatedClient.GetChatAsync(createdChat.Value.Id));
        Assert.Equal(HttpStatusCode.Unauthorized, rotated.StatusCode);

        var restartedClient = new LocalApiClient(httpClient, GetApiAddress(restartedHost), new string('r', 48));
        var history = await restartedClient.ListHistoryAsync(null);
        var summary = Assert.Single(history.Value.Items);
        Assert.Equal(new ChatHistoryItemV1(createdChat.Value.Id, "Chat", "Project", null), summary);
        Assert.Null(history.Value.NextCursor);
        var invalidCursor = await Assert.ThrowsAsync<LocalApiException>(() => restartedClient.ListHistoryAsync("invalid"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidCursor.StatusCode);
        var restored = await restartedClient.GetChatAsync(createdChat.Value.Id);
        Assert.Equal(5, restored.Version);
        Assert.Equal(prompt.Value.Id, restored.Value.CurrentSystemPromptVersionId);
        Assert.Contains(restored.Value.Branches, branch => branch.Id == regeneration.Value.BranchId);
    }

    [Fact]
    public async Task FreshDesktopRestoresAndCancelsDurableRunAfterHostRestart()
    {
        using var database = new TemporaryDatabase();
        using var http = new HttpClient();
        string chatId;
        string runId;
        await using (var original = await StartHostAsync(database.ConnectionString, Token))
        {
            var client = new LocalApiClient(http, GetApiAddress(original), Token);
            var project = (await client.CreateProjectAsync(new("Project"), "p")).Value;
            var chat = (await client.CreateChatAsync(project.Id, new("Resume me"), "c")).Value;
            chatId = chat.Id;
            Assert.Equal(ChatRunContextV1.Empty, (await client.GetChatRunContextAsync(chatId)).Value);
            var request = new AppendMessageRequestV1("user", "first", "internal", []);
            var running = (await client.AppendMessageAsync(chatId, chat.Version, request, "first")).Value;
            runId = running.RunId;
            var newer = (await client.AppendMessageAsync(chatId, running.ChatVersion, request, "second")).Value;
            await client.CancelRunAsync(newer.RunId, "cancel-second");

            var other = (await client.CreateChatAsync(project.Id, new("Other"), "other")).Value;
            Assert.Equal(ChatRunContextV1.Empty, (await client.GetChatRunContextAsync(other.Id)).Value);
            await original.StopAsync();
        }

        await using var restarted = await StartHostAsync(database.ConnectionString, new string('r', 48));
        var restored = new LocalApiClient(http, GetApiAddress(restarted), new string('r', 48));
        var persisted = (await restored.GetChatRunContextAsync(chatId)).Value;
        Assert.Equal(runId, persisted.RunId);
        Assert.Equal("accepted", persisted.State);
        Assert.True(persisted.LastSequence > 0);
        await using var desktop = new ChatViewModel(_ => Task.FromResult<ILocalApiClient>(restored), new ImmediateDispatcher());
        await desktop.ConnectCommand.ExecuteAsync();
        desktop.PendingChatId = Assert.Single(desktop.FilteredHistory, row => row.Title == "Resume me").Id;
        await desktop.LoadChatCommand.ExecuteAsync();

        Assert.Equal(runId, desktop.RunId);
        Assert.Equal(persisted.LastSequence, desktop.LastAppliedSequence);
        Assert.Equal("accepted", desktop.RunState);
        Assert.True(desktop.IsWatching);
        desktop.Prompt = "next";
        Assert.False(desktop.SendMessageCommand.CanExecute(null));
        Assert.False(desktop.CanSwitchChat);
        Assert.True(desktop.CancelRunCommand.CanExecute(null));
        await desktop.CancelRunCommand.ExecuteAsync();
        Assert.Equal("cancelled", (await restored.GetRunAsync(runId)).Value.State);
        var terminal = (await restored.GetChatRunContextAsync(chatId)).Value;
        Assert.Equal("cancelled", terminal.State);
        var missing = await Assert.ThrowsAsync<LocalApiException>(() => restored.GetChatRunContextAsync("cht_missing"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CancellingOneOfTwoActiveRunsResumesTheOtherAndCancelsItOnHost(bool delayCancelResponse, bool loseResponse)
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString, Token);
        using var transport = new StreamRequestObserver();
        using var http = new HttpClient(transport);
        var client = new LocalApiClient(http, GetApiAddress(host), Token);
        var project = (await client.CreateProjectAsync(new("Project"), "p")).Value;
        var chat = (await client.CreateChatAsync(project.Id, new("Two runs"), "c")).Value;
        var message = new AppendMessageRequestV1("user", "message", "internal", []);
        var first = (await client.AppendMessageAsync(chat.Id, chat.Version, message, "first")).Value;
        var second = (await client.AppendMessageAsync(chat.Id, first.ChatVersion, message, "second")).Value;
        await using var desktop = new ChatViewModel(_ => Task.FromResult<ILocalApiClient>(client), new ImmediateDispatcher());
        await desktop.ConnectCommand.ExecuteAsync();
        desktop.PendingChatId = chat.Id;
        await desktop.LoadChatCommand.ExecuteAsync();
        desktop.Prompt = "next";
        var original = desktop.RunId;
        var remaining = Assert.Single(new[] { first.RunId, second.RunId }, id => id != original);
        transport.ExpectedRun = remaining;
        transport.DelayCancelFor = delayCancelResponse ? original : null;
        transport.LoseHeldResponse = loseResponse;

        var timeout = TimeSpan.FromSeconds(5);
        var originalCancel = desktop.CancelRunCommand.ExecuteAsync();
        try
        {
            if (delayCancelResponse)
            {
                await transport.CancelRequested.Task.WaitAsync(timeout);
                Assert.Equal(original, desktop.RunId);
                Assert.False(desktop.CancelRunCommand.CanExecute(null));
                await desktop.CancelRunCommand.ExecuteAsync().WaitAsync(timeout);
                Assert.Equal([original], transport.CancelRequests.ToArray());
                transport.ForwardCancel.TrySetResult();
            }
            else
            {
                await originalCancel.WaitAsync(timeout);
            }

            var request = await transport.Subscription.Task.WaitAsync(timeout);
            var persisted = (await client.GetChatRunContextAsync(chat.Id)).Value;
            Assert.Equal("cancelled", (await client.GetRunAsync(original)).Value.State);
            Assert.Equal(remaining, persisted.RunId);
            Assert.Equal($"?after_sequence={persisted.LastSequence}", request.Query);
            Assert.Equal(remaining, desktop.RunId);
            Assert.Equal("accepted", desktop.RunState);
            Assert.True(desktop.IsWatching);
            Assert.True(desktop.CancelRunCommand.CanExecute(null));
            Assert.False(desktop.SendMessageCommand.CanExecute(null));
            Assert.False(desktop.CanSwitchChat);
            await desktop.CancelRunCommand.ExecuteAsync().WaitAsync(timeout);
            Assert.Equal("cancelled", (await client.GetRunAsync(remaining)).Value.State);
            Assert.Equal([original, remaining], transport.CancelRequests.ToArray());
            if (delayCancelResponse)
                Assert.False(originalCancel.IsCompleted);
        }
        finally
        {
            transport.ForwardCancel.TrySetResult();
            transport.ReleaseCancelResponse.TrySetResult();
            await originalCancel.WaitAsync(timeout);
        }
        Assert.Equal(remaining, desktop.RunId);
        Assert.Empty(desktop.ErrorCode);
    }

    private sealed class StreamRequestObserver() : DelegatingHandler(new HttpClientHandler())
    {
        public string? ExpectedRun { get; set; }
        public string? DelayCancelFor { get; set; }
        public bool LoseHeldResponse { get; set; }
        public ConcurrentQueue<string> CancelRequests { get; } = new();
        public TaskCompletionSource CancelRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ForwardCancel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCancelResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Uri> Subscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == $"/api/v1/runs/{ExpectedRun}/events")
                Subscription.TrySetResult(uri);
            if (uri.Segments[^1] == "cancel")
                CancelRequests.Enqueue(uri.Segments[^2].TrimEnd('/'));
            var hold = uri.AbsolutePath == $"/api/v1/runs/{DelayCancelFor}/cancel";
            if (hold)
            {
                CancelRequested.TrySetResult();
                await ForwardCancel.Task.WaitAsync(cancellationToken);
            }
            var response = await base.SendAsync(request, cancellationToken);
            if (hold)
            {
                await ReleaseCancelResponse.Task.WaitAsync(cancellationToken);
                if (LoseHeldResponse)
                {
                    response.Dispose();
                    throw new HttpRequestException("Lost the original Run's cancellation response.");
                }
            }
            return response;
        }
    }

    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public Task EnqueueAsync(Action action)
        {
            action();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ChatHistoryCursorContinuesWithoutDuplicatesWhenNewChatsArrive()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString, Token);
        using var http = new HttpClient();
        var client = new LocalApiClient(http, GetApiAddress(host), Token);
        var project = (await client.CreateProjectAsync(new("Workspace"), "new-project")).Value;
        var ids = new List<string>();
        for (var index = 0; index < 51; index++)
            ids.Add((await client.CreateChatAsync(project.Id, new($"Chat {index}"), $"chat-{index}")).Value.Id);
        var first = (await client.ListHistoryAsync(null)).Value;
        Assert.Equal(50, first.Items.Count);
        Assert.NotNull(first.NextCursor);
        await client.CreateChatAsync(project.Id, new("Later"), "later");
        var last = (await client.ListHistoryAsync(first.NextCursor)).Value;
        Assert.Null(last.NextCursor);
        Assert.Equal(ids.OrderDescending(StringComparer.Ordinal), first.Items.Concat(last.Items).Select(row => row.Id));
    }

    [Theory]
    [InlineData("cht_z")]
    [InlineData("cht_00000000000040008000000000000000")]
    [InlineData("cht_00000000000070000000000000000000")]
    [InlineData("cht_AAAAAAAA000070008000000000000000")]
    public async Task HistoryRejectsBase64PayloadThatIsNotACanonicalChatId(string payload)
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString, Token);
        using var http = new HttpClient();
        var client = new LocalApiClient(http, GetApiAddress(host), Token);
        var cursor = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payload));
        var error = await Assert.ThrowsAsync<LocalApiException>(() => client.ListHistoryAsync(cursor));
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    }

    [Fact]
    public async Task HostRejectsMissingAuthenticationAndNonLoopbackOriginBeforeMutation()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString, Token);
        using var client = new HttpClient { BaseAddress = GetApiAddress(host) };

        using var unauthorized = await client.GetAsync("chats/cht_missing");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        var unauthorizedError = await unauthorized.Content.ReadFromJsonAsync<ApiErrorResponseV1>();
        Assert.Equal("LOCAL_SESSION_UNAUTHORIZED", unauthorizedError?.Error.Code);
        var unauthorizedBody = await unauthorized.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Token, unauthorizedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("stack", unauthorizedBody, StringComparison.OrdinalIgnoreCase);

        using var wrongHostRequest = new HttpRequestMessage(HttpMethod.Get, "chats/cht_missing");
        wrongHostRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        wrongHostRequest.Headers.Host = "example.com";
        using var wrongHost = await client.SendAsync(wrongHostRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongHost.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "projects")
        {
            Content = JsonContent.Create(new CreateProjectRequestV1("Rejected")),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", "origin-rejected");
        request.Headers.TryAddWithoutValidation("Origin", "https://example.com");
        using var rejected = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        var rejectedError = await rejected.Content.ReadFromJsonAsync<ApiErrorResponseV1>();
        Assert.Equal("LOCAL_ORIGIN_REJECTED", rejectedError?.Error.Code);
    }

    [Fact]
    public async Task TypedClientEnforcesFolderScopeEtagAndEmptyDeleteWithoutChangingChatIdentity()
    {
        using var database = new TemporaryDatabase();
        await using var host = await StartHostAsync(database.ConnectionString, Token);
        using var httpClient = new HttpClient();
        var client = new LocalApiClient(httpClient, GetApiAddress(host), Token);
        var project = await client.CreateProjectAsync(new CreateProjectRequestV1("Project"), "folder-project");
        var chat = await client.CreateChatAsync(project.Value.Id, new CreateChatRequestV1("Chat"), "folder-chat");
        var folder = await client.CreateChatFolderAsync(
            project.Value.Id,
            new CreateChatFolderRequestV1("Research", 10),
            "folder-create");
        var replay = await client.CreateChatFolderAsync(
            project.Value.Id,
            new CreateChatFolderRequestV1("Research", 10),
            "folder-create");
        Assert.Equal(folder.Value.Id, replay.Value.Id);
        Assert.Equal(folder.Value.Id, Assert.Single((await client.ListChatFoldersAsync(project.Value.Id)).Value.Items).Id);

        var renamed = await client.UpdateChatFolderAsync(
            folder.Value.Id,
            0,
            new UpdateChatFolderRequestV1("Sources", 5));
        Assert.Equal(1, renamed.Version);
        var stale = await Assert.ThrowsAsync<LocalApiException>(() => client.UpdateChatFolderAsync(
            folder.Value.Id,
            0,
            new UpdateChatFolderRequestV1("Stale", 5)));
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);

        var moved = await client.MoveChatAsync(chat.Value.Id, 0, new MoveChatRequestV1(folder.Value.Id));
        Assert.Equal(chat.Value.Id, moved.Value.Id);
        Assert.Equal(chat.Value.ActiveBranchId, moved.Value.ActiveBranchId);
        Assert.Equal(folder.Value.Id, moved.Value.ChatFolderId);
        var nonempty = await Assert.ThrowsAsync<LocalApiException>(() =>
            client.DeleteChatFolderAsync(folder.Value.Id, 1));
        Assert.Equal(HttpStatusCode.Conflict, nonempty.StatusCode);
        Assert.Equal("CHAT_FOLDER_NOT_EMPTY", nonempty.Error.Code);

        var otherProject = await client.CreateProjectAsync(new CreateProjectRequestV1("Other"), "other-project");
        var otherFolder = await client.CreateChatFolderAsync(
            otherProject.Value.Id,
            new CreateChatFolderRequestV1("Foreign"),
            "other-folder");
        var crossProject = await Assert.ThrowsAsync<LocalApiException>(() =>
            client.MoveChatAsync(chat.Value.Id, 1, new MoveChatRequestV1(otherFolder.Value.Id)));
        Assert.Equal(HttpStatusCode.NotFound, crossProject.StatusCode);

        var unfiled = await client.MoveChatAsync(chat.Value.Id, 1, new MoveChatRequestV1(null));
        Assert.Null(unfiled.Value.ChatFolderId);
        await client.DeleteChatFolderAsync(folder.Value.Id, 1);
        Assert.Empty((await client.ListChatFoldersAsync(project.Value.Id)).Value.Items);
    }

    [Fact]
    public async Task HostRegistersOnePersistenceInstanceForConversationAndIdempotencyWrites()
    {
        using var database = new TemporaryDatabase();
        await using var host = await LocalHostApplication.BuildAsync(new LocalHostOptions(database.ConnectionString, Token));
        var conversations = host.Services.GetRequiredService<IConversationRepository>();
        var idempotency = host.Services.GetRequiredService<IIdempotencyStore>();
        var runs = host.Services.GetRequiredService<IRunRepository>();
        Assert.Same(conversations, idempotency);
        Assert.Same(conversations, runs);
    }

    [Fact]
    public async Task DurableIdempotencyStateDistinguishesInProgressConflictAndCompletedReplay()
    {
        using var database = new TemporaryDatabase();
        await using var host = await LocalHostApplication.BuildAsync(new LocalHostOptions(database.ConnectionString, Token));
        var store = host.Services.GetRequiredService<IIdempotencyStore>();
        var now = DateTimeOffset.Parse("2026-08-24T00:00:00Z");

        var started = await store.TryBeginAsync(
            "/api/v1/projects",
            "application",
            "durable-key",
            "sha256:request-a",
            "cor_original",
            now,
            now.AddDays(1),
            default);
        var inProgress = await store.TryBeginAsync(
            "/api/v1/projects",
            "application",
            "durable-key",
            "sha256:request-a",
            "cor_retry",
            now,
            now.AddDays(1),
            default);
        var conflict = await store.TryBeginAsync(
            "/api/v1/projects",
            "application",
            "durable-key",
            "sha256:request-b",
            "cor_conflict",
            now,
            now.AddDays(1),
            default);

        Assert.Equal(IdempotencyBeginStatus.Started, started.Status);
        Assert.Equal(IdempotencyBeginStatus.InProgress, inProgress.Status);
        Assert.Equal(IdempotencyBeginStatus.RequestConflict, conflict.Status);

        await store.CompleteAsync(
            "/api/v1/projects",
            "application",
            "durable-key",
            "sha256:request-a",
            201,
            "{\"id\":\"prj_example\"}",
            now.AddSeconds(1),
            default);
        var completed = await store.TryBeginAsync(
            "/api/v1/projects",
            "application",
            "durable-key",
            "sha256:request-a",
            "cor_later",
            now,
            now.AddDays(1),
            default);

        Assert.Equal(IdempotencyBeginStatus.Completed, completed.Status);
        Assert.Equal(201, completed.ResponseStatusCode);
        Assert.Equal("{\"id\":\"prj_example\"}", completed.ResponseJson);
        Assert.Equal("cor_original", completed.CorrelationId);
    }

    [Fact]
    public void TypedClientRejectsNonLoopbackBaseAddress()
    {
        using var client = new HttpClient();
        Assert.Throws<ArgumentException>(() =>
            new LocalApiClient(client, new Uri("https://example.com/api/v1/"), Token));
    }

    [Fact]
    public async Task TitleAndArchivePersistAndRespectVersionAndActiveRun()
    {
        using var db = new TemporaryDatabase();
        await using var host = await StartHostAsync(db.ConnectionString, Token);
        using var http = new HttpClient();
        var api = new LocalApiClient(http, GetApiAddress(host), Token);
        var project = (await api.CreateProjectAsync(new("Project"), "p")).Value;
        var chat = (await api.CreateChatAsync(project.Id, new("Before"), "c")).Value;
        var token = CancellationToken.None;
        var updated = (await api.RenameChatAsync(chat.Id, chat.Version, "  新しい名前  ", token)).Value;
        Assert.Equal("新しい名前", updated.Title);
        Assert.Equal(updated.Title, (await api.ListHistoryAsync(null)).Value.Items.Single().Title);
        Assert.Equal(HttpStatusCode.PreconditionFailed,
            (await Assert.ThrowsAsync<LocalApiException>(() => api.DeleteChatAsync(chat.Id, chat.Version, token))).StatusCode);
        var run = (await api.AppendMessageAsync(chat.Id, updated.Version, new("user", "test", "internal", []), "msg")).Value;
        Assert.Equal("CHAT_RUN_ACTIVE",
            (await Assert.ThrowsAsync<LocalApiException>(() => api.DeleteChatAsync(chat.Id, run.ChatVersion, token))).Error.Code);
        await api.CancelRunAsync(run.RunId, "cancel", token);
        var version = (await api.GetChatAsync(chat.Id)).Value.Version;
        Assert.True((await api.DeleteChatAsync(chat.Id, version, token)).Value);
        Assert.Empty((await api.ListHistoryAsync(null)).Value.Items);
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAsync<LocalApiException>(() => api.GetChatAsync(chat.Id))).StatusCode);
        Assert.Equal("cancelled", (await api.GetRunAsync(run.RunId)).Value.State);
    }

    private static async Task<WebApplication> StartHostAsync(string connectionString, string token)
    {
        var app = await LocalHostApplication.BuildAsync(new LocalHostOptions(connectionString, token));
        await app.StartAsync();
        Assert.All(app.Urls, address => Assert.True(IPAddress.IsLoopback(IPAddress.Parse(new Uri(address).Host))));
        return app;
    }

    private static Uri GetApiAddress(WebApplication app)
    {
        var root = new Uri(app.Urls.Single());
        return new Uri(root, "/api/v1/");
    }

    private sealed class TemporaryDatabase : IDisposable
    {
        private readonly string _directory = Path.Combine(
            Path.GetTempPath(),
            "ai-orchestration-tests",
            Guid.NewGuid().ToString("N"));

        public TemporaryDatabase()
        {
            Directory.CreateDirectory(_directory);
            ConnectionString = SqliteSchema.CreateConnectionString(Path.Combine(_directory, "host.db"));
        }

        public string ConnectionString { get; }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_directory, recursive: true);
        }
    }
}
