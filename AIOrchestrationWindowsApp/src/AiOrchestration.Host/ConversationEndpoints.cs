using System.Globalization;
using AiOrchestration.Application.Conversations;
using AiOrchestration.Contracts.Conversations;

namespace AiOrchestration.Host;

public static class ConversationEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapPost("/api/v1/projects", CreateProjectAsync);
        app.MapPost("/api/v1/projects/{projectId}/chats", CreateChatAsync);
        app.MapGet("/api/v1/projects/{projectId}/chat-folders", ListChatFoldersAsync);
        app.MapPost("/api/v1/projects/{projectId}/chat-folders", CreateChatFolderAsync);
        app.MapPatch("/api/v1/chat-folders/{folderId}", UpdateChatFolderAsync);
        app.MapDelete("/api/v1/chat-folders/{folderId}", DeleteChatFolderAsync);
        app.MapPost("/api/v1/projects/{projectId}/chats/move", (HttpContext context, string projectId,
            MoveChatsRequestV1 request, ConversationService service, IdempotencyExecutor idempotency) =>
            idempotency.ExecuteAsync(context, projectId, request, StatusCodes.Status200OK,
                token => service.MoveChatsAsync(projectId, request, token)));
        app.MapGet("/api/v1/chats", (string? cursor, ConversationService service, CancellationToken token) =>
            service.ListHistoryAsync(cursor, token));
        app.MapGet("/api/v1/chats/{chatId}", GetChatAsync);
        app.MapGet("/api/v1/chats/{chatId}/current-run", (string chatId, ConversationService service, CancellationToken token) =>
            service.GetChatRunContextAsync(chatId, token));
        app.MapPut("/api/v1/chats/{chatId}/title", async (HttpContext context, string chatId, CreateChatRequestV1 request,
            ConversationService service, CancellationToken token) =>
        {
            var chat = await service.RenameChatAsync(chatId, ReadIfMatch(context), request.Title, token);
            context.Response.Headers.ETag = $"\"{chat.Version}\"";
            return Results.Ok(chat);
        });
        app.MapDelete("/api/v1/chats/{chatId}", (HttpContext context, string chatId, ConversationService service, CancellationToken token) =>
            service.ArchiveChatAsync(chatId, ReadIfMatch(context), token));
        app.MapPatch("/api/v1/chats/{chatId}", MoveChatAsync);
        app.MapPost("/api/v1/chats/{chatId}/system-prompts", AddSystemPromptAsync);
        app.MapPost("/api/v1/chats/{chatId}/messages", AppendMessageAsync);
        MapMessageAction(app, "forks", fork: true);
        MapMessageAction(app, "message-removals", fork: false);
        app.MapPost("/api/v1/messages/{messageId}/edits", EditMessageAsync);
        app.MapPost("/api/v1/messages/{messageId}/regenerations", RegenerateMessageAsync);
    }

    private static void MapMessageAction(WebApplication app, string path, bool fork) =>
        app.MapPost("/api/v1/chats/{chatId}/" + path, async (HttpContext context, string chatId,
            MessageActionRequestV1 request, ConversationService service, IdempotencyExecutor idempotency) =>
        {
            var version = ReadIfMatch(context);
            var chat = await service.GetChatAsync(chatId, context.RequestAborted);
            return await idempotency.ExecuteAsync(context, chat.ProjectId, request, fork ? 201 : 200,
                token => service.ChangeMessagesAsync(chatId, version, request.MessageId, fork, token),
                result => result.Version);
        });

    private static Task<IResult> CreateProjectAsync(
        HttpContext context,
        CreateProjectRequestV1 request,
        ConversationService service,
        IdempotencyExecutor idempotency) =>
        idempotency.ExecuteAsync(
            context,
            "application",
            request,
            StatusCodes.Status201Created,
            token => service.CreateProjectAsync(request, token));

    private static Task<IResult> CreateChatAsync(
        HttpContext context,
        string projectId,
        CreateChatRequestV1 request,
        ConversationService service,
        IdempotencyExecutor idempotency) =>
        idempotency.ExecuteAsync(
            context,
            projectId,
            request,
            StatusCodes.Status201Created,
            token => service.CreateChatAsync(projectId, request, token),
            response => response.Version);

    private static async Task<IResult> ListChatFoldersAsync(
        string projectId,
        ConversationService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.ListChatFoldersAsync(projectId, cancellationToken));

    private static Task<IResult> CreateChatFolderAsync(
        HttpContext context,
        string projectId,
        CreateChatFolderRequestV1 request,
        ConversationService service,
        IdempotencyExecutor idempotency) =>
        idempotency.ExecuteAsync(
            context,
            projectId,
            request,
            StatusCodes.Status201Created,
            token => service.CreateChatFolderAsync(projectId, request, token),
            response => response.Version);

    private static async Task<IResult> UpdateChatFolderAsync(
        HttpContext context,
        string folderId,
        UpdateChatFolderRequestV1 request,
        ConversationService service,
        CancellationToken cancellationToken)
    {
        var response = await service.UpdateChatFolderAsync(folderId, ReadIfMatch(context), request, cancellationToken);
        context.Response.Headers.ETag = $"\"{response.Version}\"";
        return Results.Ok(response);
    }

    private static async Task<IResult> DeleteChatFolderAsync(
        HttpContext context,
        string folderId,
        ConversationService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.DeleteChatFolderAsync(folderId, ReadIfMatch(context), cancellationToken));

    private static async Task<IResult> MoveChatAsync(
        HttpContext context,
        string chatId,
        MoveChatRequestV1 request,
        ConversationService service,
        CancellationToken cancellationToken)
    {
        var response = await service.MoveChatAsync(chatId, ReadIfMatch(context), request, cancellationToken);
        context.Response.Headers.ETag = $"\"{response.Version}\"";
        return Results.Ok(response);
    }

    private static async Task<IResult> GetChatAsync(
        HttpContext context,
        string chatId,
        ConversationService service,
        CancellationToken cancellationToken)
    {
        var response = await service.GetChatAsync(chatId, cancellationToken);
        context.Response.Headers.ETag = $"\"{response.Version}\"";
        return Results.Ok(response);
    }

    private static async Task<IResult> AddSystemPromptAsync(
        HttpContext context,
        string chatId,
        CreateSystemPromptVersionRequestV1 request,
        ConversationService service,
        IdempotencyExecutor idempotency)
    {
        var chat = await service.GetChatAsync(chatId, context.RequestAborted);
        var expectedVersion = ReadIfMatch(context);
        return await idempotency.ExecuteAsync(
            context,
            chat.ProjectId,
            request,
            StatusCodes.Status201Created,
            async token => (await service.AddSystemPromptAsync(chatId, expectedVersion, request, token)).Response,
            response => response.ChatVersion);
    }

    private static async Task<IResult> AppendMessageAsync(
        HttpContext context,
        string chatId,
        AppendMessageRequestV1 request,
        ConversationService service,
        IdempotencyExecutor idempotency)
    {
        var chat = await service.GetChatAsync(chatId, context.RequestAborted);
        var expectedVersion = ReadIfMatch(context);
        return await idempotency.ExecuteAsync(
            context,
            chat.ProjectId,
            request,
            StatusCodes.Status202Accepted,
            async token => (await service.AppendMessageAsync(chatId, expectedVersion, request, token)).Response,
            response => response.ChatVersion);
    }

    private static async Task<IResult> EditMessageAsync(
        HttpContext context,
        string messageId,
        EditMessageRequestV1 request,
        ConversationService service,
        IdempotencyExecutor idempotency)
    {
        var chat = await service.GetChatForMessageAsync(messageId, context.RequestAborted);
        var expectedVersion = ReadIfMatch(context);
        return await idempotency.ExecuteAsync(
            context,
            chat.ProjectId,
            request,
            StatusCodes.Status202Accepted,
            token => service.EditMessageAsync(messageId, expectedVersion, request, token),
            response => response.ChatVersion);
    }

    private static async Task<IResult> RegenerateMessageAsync(
        HttpContext context,
        string messageId,
        RegenerateMessageRequestV1 request,
        ConversationService service,
        IdempotencyExecutor idempotency)
    {
        var chat = await service.GetChatForMessageAsync(messageId, context.RequestAborted);
        var expectedVersion = ReadIfMatch(context);
        return await idempotency.ExecuteAsync(
            context,
            chat.ProjectId,
            request,
            StatusCodes.Status202Accepted,
            token => service.RegenerateFromAsync(messageId, expectedVersion, request, token),
            response => response.ChatVersion);
    }

    internal static long ReadIfMatch(HttpContext context)
    {
        var values = context.Request.Headers.IfMatch;
        if (values.Count != 1)
        {
            throw new ApiRequestException(
                StatusCodes.Status400BadRequest,
                "IF_MATCH_REQUIRED",
                "A single strong If-Match version is required.");
        }

        var value = values[0];
        if (value is null
            || value.StartsWith("W/", StringComparison.OrdinalIgnoreCase)
            || value.Length < 3
            || value[0] != '"'
            || value[^1] != '"'
            || !long.TryParse(value[1..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var version)
            || version < 0)
        {
            throw new ApiRequestException(
                StatusCodes.Status400BadRequest,
                "IF_MATCH_INVALID",
                "If-Match must contain one quoted non-negative version.");
        }

        return version;
    }

}
