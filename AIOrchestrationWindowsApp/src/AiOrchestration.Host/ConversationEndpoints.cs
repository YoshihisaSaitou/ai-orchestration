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
        app.MapGet("/api/v1/chats/{chatId}", GetChatAsync);
        app.MapPost("/api/v1/chats/{chatId}/system-prompts", AddSystemPromptAsync);
        app.MapPost("/api/v1/chats/{chatId}/messages", AppendMessageAsync);
        app.MapPost("/api/v1/messages/{messageId}/edits", EditMessageAsync);
        app.MapPost("/api/v1/messages/{messageId}/regenerations", RegenerateMessageAsync);
    }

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

    private static long ReadIfMatch(HttpContext context)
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
                "If-Match must contain one quoted non-negative chat version.");
        }

        return version;
    }

}
