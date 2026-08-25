using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Contracts.Conversations;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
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
        var restored = await restartedClient.GetChatAsync(createdChat.Value.Id);
        Assert.Equal(5, restored.Version);
        Assert.Equal(prompt.Value.Id, restored.Value.CurrentSystemPromptVersionId);
        Assert.Contains(restored.Value.Branches, branch => branch.Id == regeneration.Value.BranchId);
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
