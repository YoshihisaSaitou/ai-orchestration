using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AiOrchestration.Application.Common;
using AiOrchestration.Application.Runs;
using AiOrchestration.Contracts.Api;
using AiOrchestration.Domain.Common;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Infrastructure.Telemetry;

namespace AiOrchestration.Host;

public sealed class ApiRequestException(
    int statusCode,
    string code,
    string message,
    bool retryable = false) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public string Code { get; } = code;

    public bool Retryable { get; } = retryable;
}

public sealed class ApiExceptionMiddleware(RequestDelegate next, IRedactedLogStore logs)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception exception)
        {
            if (context.Response.HasStarted)
            {
                throw;
            }

            var error = Map(exception);
            await TryAppendAsync(
                logs,
                new RedactedLogWrite(
                    DateTimeOffset.UtcNow,
                    error.StatusCode >= 500 ? "error" : "warning",
                    "host",
                    "local_api.request.failed",
                    "A Local API request failed with a normalized public error.",
                    LocalApiSecurityMiddleware.GetCorrelationId(context),
                    ErrorCode: error.Code),
                context.RequestAborted);
            context.Response.Clear();
            context.Response.StatusCode = error.StatusCode;
            await context.Response.WriteAsJsonAsync(
                new ApiErrorResponseV1(new ApiErrorV1(
                    error.Code,
                    error.Message,
                    error.Retryable,
                    LocalApiSecurityMiddleware.GetCorrelationId(context),
                    new Dictionary<string, object?>())),
                context.RequestAborted);
        }
    }

    private static async Task TryAppendAsync(
        IRedactedLogStore logs,
        RedactedLogWrite entry,
        CancellationToken cancellationToken)
    {
        try
        {
            await logs.AppendAsync(entry, cancellationToken);
        }
        catch (Exception)
        {
            // Logging must not replace the normalized API failure being returned.
        }
    }

    private static (int StatusCode, string Code, string Message, bool Retryable) Map(Exception exception) => exception switch
    {
        Application.Rag.RagException rag => (rag.Status, rag.Code, rag.Message, false),
        ApiRequestException item => (item.StatusCode, item.Code, item.Message, item.Retryable),
        ResourceNotFoundException item => (StatusCodes.Status404NotFound, item.Code, item.Message, false),
        ResourceConflictException item => (StatusCodes.Status409Conflict, item.Code, item.Message, false),
        PreconditionFailedException item => (StatusCodes.Status412PreconditionFailed, "PRECONDITION_FAILED", item.Message, false),
        RunTerminalException item => (StatusCodes.Status409Conflict, "RUN_TERMINAL", item.Message, false),
        WorkLeaseLostException item => (StatusCodes.Status409Conflict, "WORK_LEASE_LOST", item.Message, true),
          RunTransitionConflictException item => (StatusCodes.Status409Conflict, "RUN_TRANSITION_CONFLICT", item.Message, false),
          PlannerConflictException item => (StatusCodes.Status409Conflict, item.Code, item.Message, false),
          TaskAttemptConflictException item => (StatusCodes.Status409Conflict, "TASK_ATTEMPT_CONFLICT", item.Message, false),
          TaskResultSchemaException item => (StatusCodes.Status422UnprocessableEntity, "TASK_RESULT_SCHEMA_INVALID", item.Message, false),
          RunOutcomeConflictException item => (StatusCodes.Status409Conflict, item.Code, item.Message, item.Code == "RUN_OUTCOME_NOT_READY"),
          CriticReviewConflictException item => (StatusCodes.Status409Conflict, item.Code, item.Message, false),
          CriticResultSchemaException item => (StatusCodes.Status422UnprocessableEntity, "CRITIC_RESULT_SCHEMA_INVALID", item.Message, false),
          VerificationConflictException item => (StatusCodes.Status409Conflict, item.Code, item.Message, false),
          VerificationResultSchemaException item => (StatusCodes.Status422UnprocessableEntity, "VERIFICATION_RESULT_SCHEMA_INVALID", item.Message, false),
          ConcurrencyConflictException item => (StatusCodes.Status409Conflict, "CONCURRENCY_CONFLICT", item.Message, false),
          DomainException item when item.Code is "PLAN_CAPABILITY_UNAVAILABLE" or "PLAN_SAFETY_POLICY_UNAVAILABLE" =>
              (StatusCodes.Status409Conflict, item.Code, item.Message, false),
          DomainException item => (StatusCodes.Status422UnprocessableEntity, item.Code, item.Message, false),
        ArgumentException item => (StatusCodes.Status400BadRequest, "REQUEST_VALIDATION_FAILED", item.Message, false),
        SqlitePersistenceException item => (
            item.Retryable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError,
            item.Code,
            item.Message,
            item.Retryable),
        OperationCanceledException => (499, "REQUEST_CANCELLED", "The request was cancelled.", false),
        _ => (StatusCodes.Status500InternalServerError, "UNEXPECTED_ERROR", "An unexpected Local Host error occurred.", false),
    };
}

public sealed class LocalApiSecurityMiddleware(
    RequestDelegate next,
    LocalHostOptions options,
    IRedactedLogStore logs)
{
    private const string CorrelationItemKey = "local-api-correlation-id";

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = ReadCorrelationId(context.Request.Headers["X-Correlation-Id"].ToString());
        context.Items[CorrelationItemKey] = correlationId;
        context.Response.Headers["X-Correlation-Id"] = correlationId;
        context.Response.Headers["X-Api-Version"] = "1";

        var started = Stopwatch.GetTimestamp();
        if (context.Request.Path.StartsWithSegments("/api/v1"))
        {
            Authenticate(context);
            ValidateLocalRequest(context);
        }

        await next(context);
        try
        {
            await logs.AppendAsync(
                new RedactedLogWrite(
                    DateTimeOffset.UtcNow,
                    context.Response.StatusCode >= 400 ? "warning" : "information",
                    "host",
                    "local_api.request.completed",
                    "A Local API request completed.",
                    correlationId,
                    ErrorCode: context.Response.StatusCode >= 400 ? $"HTTP_{context.Response.StatusCode}" : null,
                    DurationMs: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds),
                context.RequestAborted);
        }
        catch (Exception)
        {
            // A completed API response is authoritative even if operational logging is unavailable.
        }
    }

    public static string GetCorrelationId(HttpContext context) =>
        context.Items.TryGetValue(CorrelationItemKey, out var value) && value is string text
            ? text
            : $"cor_{Guid.CreateVersion7():N}";

    private void Authenticate(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || !FixedTimeEquals(header[7..], options.SessionToken))
        {
            throw new ApiRequestException(
                StatusCodes.Status401Unauthorized,
                "LOCAL_SESSION_UNAUTHORIZED",
                "A valid Local Host session token is required.");
        }
    }

    private static void ValidateLocalRequest(HttpContext context)
    {
        if (!IsLoopbackHost(context.Request.Host.Host))
        {
            throw new ApiRequestException(
                StatusCodes.Status403Forbidden,
                "LOCAL_HOST_HEADER_REJECTED",
                "The request Host must resolve to loopback.");
        }

        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length > 0
            && (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri) || !IsLoopbackHost(originUri.Host)))
        {
            throw new ApiRequestException(
                StatusCodes.Status403Forbidden,
                "LOCAL_ORIGIN_REJECTED",
                "The request Origin must be absent or loopback.");
        }
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));

    private static bool FixedTimeEquals(string actual, string expected)
    {
        var actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(actual));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }

    private static string ReadCorrelationId(string value) =>
        value.Length is > 0 and <= 100 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            ? value
            : $"cor_{Guid.CreateVersion7():N}";
}
