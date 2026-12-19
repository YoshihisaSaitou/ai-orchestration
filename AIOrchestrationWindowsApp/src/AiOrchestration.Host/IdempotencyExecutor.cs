using System.Security.Cryptography;
using System.Text.Json;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Domain.Common;
using AiOrchestration.Infrastructure.Persistence;

namespace AiOrchestration.Host;

public sealed class IdempotencyExecutor(IIdempotencyStore store, IClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IResult> ExecuteAsync<TRequest, TResponse>(
        HttpContext context,
        string projectScope,
        TRequest request,
        int successStatusCode,
        Func<CancellationToken, Task<TResponse>> operation,
        Func<TResponse, long?>? versionSelector = null)
    {
        var key = ReadIdempotencyKey(context);
        var endpoint = context.Request.Path.Value
            ?? throw new ApiRequestException(400, "REQUEST_PATH_INVALID", "The request path is invalid.");
        var ifMatch = context.Request.Headers.IfMatch.ToString();
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(
            new RequestHashEnvelope<TRequest>(request, ifMatch),
            JsonOptions);
        var requestHash = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(requestBytes))}";
        var correlationId = LocalApiSecurityMiddleware.GetCorrelationId(context);
        var now = clock.UtcNow;
        var begin = await store.TryBeginAsync(
            endpoint,
            projectScope,
            key,
            requestHash,
            correlationId,
            now,
            now.AddHours(24),
            context.RequestAborted);

        switch (begin.Status)
        {
            case IdempotencyBeginStatus.Completed:
                {
                    var stored = JsonSerializer.Deserialize<TResponse>(begin.ResponseJson!, JsonOptions)
                        ?? throw new InvalidOperationException("The stored idempotent response is invalid.");
                    SetVersionHeader(context, versionSelector?.Invoke(stored));
                    if (!string.IsNullOrWhiteSpace(begin.CorrelationId))
                    {
                        context.Response.Headers["X-Correlation-Id"] = begin.CorrelationId;
                    }

                    return Results.Text(
                        begin.ResponseJson!,
                        "application/json",
                        statusCode: begin.ResponseStatusCode!.Value);
                }
            case IdempotencyBeginStatus.InProgress:
                throw new ApiRequestException(
                    StatusCodes.Status409Conflict,
                    "IDEMPOTENCY_IN_PROGRESS",
                    "The idempotent request is still in progress or requires reconciliation after interruption.",
                    true);
            case IdempotencyBeginStatus.RequestConflict:
                throw new ApiRequestException(
                    StatusCodes.Status409Conflict,
                    "IDEMPOTENCY_KEY_CONFLICT",
                    "The Idempotency-Key was already used with a different request.");
        }

        try
        {
            var response = await operation(context.RequestAborted);
            var responseJson = JsonSerializer.Serialize(response, JsonOptions);
            await store.CompleteAsync(
                endpoint,
                projectScope,
                key,
                requestHash,
                successStatusCode,
                responseJson,
                clock.UtcNow,
                CancellationToken.None);
            SetVersionHeader(context, versionSelector?.Invoke(response));
            return Results.Text(responseJson, "application/json", statusCode: successStatusCode);
        }
        catch (Exception exception) when (CanSafelyRelease(exception))
        {
            await store.ReleaseAsync(
                endpoint,
                projectScope,
                key,
                requestHash,
                CancellationToken.None);
            throw;
        }
    }

    private static string ReadIdempotencyKey(HttpContext context)
    {
        var values = context.Request.Headers["Idempotency-Key"];
        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > 200)
        {
            throw new ApiRequestException(
                StatusCodes.Status400BadRequest,
                "IDEMPOTENCY_KEY_REQUIRED",
                "A single Idempotency-Key of 1 to 200 characters is required.");
        }

        return values[0]!;
    }

    private static bool CanSafelyRelease(Exception exception) => exception is
        ResourceNotFoundException
        or PreconditionFailedException
        or RunTerminalException
        or ConcurrencyConflictException
        or Application.Rag.RagException
        or DomainException
        or ArgumentException
        or SqlitePersistenceException;

    private static void SetVersionHeader(HttpContext context, long? version)
    {
        if (version is not null)
        {
            context.Response.Headers.ETag = $"\"{version.Value}\"";
        }
    }

    private sealed record RequestHashEnvelope<T>(T Body, string IfMatch);
}
