using System.Globalization;
using System.Text.Json;
using AiOrchestration.Contracts.Operations;
using AiOrchestration.Infrastructure.Telemetry;

namespace AiOrchestration.Host;

public static class OperationsEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Levels =
        new(["trace", "debug", "information", "warning", "error", "critical"], StringComparer.OrdinalIgnoreCase);

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/logs", QueryLogs);
        app.MapGet("/api/v1/logs/events", StreamLogsAsync);
    }

    private static async Task<IResult> QueryLogs(HttpContext context, IRedactedLogStore logs) =>
        Results.Ok(await logs.QueryAsync(ReadQuery(context, streaming: false), context.RequestAborted));

    private static async Task StreamLogsAsync(
        HttpContext context,
        IRedactedLogStore logs,
        LocalHostOptions options)
    {
        var query = ReadQuery(context, streaming: true);
        var page = await logs.QueryAsync(query, context.RequestAborted);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await context.Response.StartAsync(context.RequestAborted);

        var lastHeartbeat = DateTimeOffset.UtcNow;
        while (!context.RequestAborted.IsCancellationRequested)
        {
            foreach (var record in page.Items)
            {
                await context.Response.WriteAsync(
                    $"id: {record.Sequence.ToString(CultureInfo.InvariantCulture)}\n" +
                    "event: application.log.v1\n" +
                    $"data: {JsonSerializer.Serialize(record, JsonOptions)}\n\n",
                    context.RequestAborted);
                query = query with { AfterSequence = record.Sequence };
            }

            if (page.Items.Count > 0)
            {
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            var now = DateTimeOffset.UtcNow;
            if (now - lastHeartbeat >= options.SseHeartbeatInterval)
            {
                await context.Response.WriteAsync(": heartbeat\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                lastHeartbeat = now;
            }

            await Task.Delay(options.SsePollInterval, context.RequestAborted);
            page = await logs.QueryAsync(query, context.RequestAborted);
        }
    }

    private static ApplicationLogQueryV1 ReadQuery(HttpContext context, bool streaming)
    {
        var level = context.Request.Query["level"].ToString();
        level = level.Length == 0 ? "information" : level.Trim().ToLowerInvariant();
        if (!Levels.Contains(level))
        {
            throw Invalid("LOG_LEVEL_INVALID", "level must be trace, debug, information, warning, error, or critical.");
        }

        DateTimeOffset? since = null;
        var sinceValue = context.Request.Query["since"].ToString();
        if (sinceValue.Length > 0)
        {
            if (!DateTimeOffset.TryParse(
                    sinceValue,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsedSince))
            {
                throw Invalid("LOG_SINCE_INVALID", "since must be a UTC ISO 8601 timestamp.");
            }

            since = parsedSince.ToUniversalTime();
        }

        var correlationId = ReadToken(context, "correlation_id", allowPeriod: false);
        var component = ReadToken(context, "component", allowPeriod: true);
        var hasQueryCursor = context.Request.Query.ContainsKey("after_sequence");
        var afterSequence = ReadNonNegativeLong(context, "after_sequence");
        if (!hasQueryCursor)
        {
            var lastEventId = context.Request.Headers["Last-Event-ID"].ToString();
            if (lastEventId.Length > 0)
            {
                if (!long.TryParse(lastEventId, NumberStyles.None, CultureInfo.InvariantCulture, out afterSequence)
                    || afterSequence < 0)
                {
                    throw Invalid("LOG_AFTER_SEQUENCE_INVALID", "after_sequence must be a non-negative integer.");
                }
            }
        }

        var limit = streaming ? 200 : ReadLimit(context);
        return new ApplicationLogQueryV1(level, since, correlationId, component, afterSequence, limit);
    }

    private static string? ReadToken(HttpContext context, string name, bool allowPeriod)
    {
        var value = context.Request.Query[name].ToString();
        if (value.Length == 0)
        {
            return null;
        }

        if (value.Length > 100
            || value.Any(character => !char.IsAsciiLetterOrDigit(character)
                && character is not '-' and not '_'
                && !(allowPeriod && character == '.')))
        {
            throw Invalid($"LOG_{name.ToUpperInvariant()}_INVALID", $"{name} has an invalid format.");
        }

        return value;
    }

    private static long ReadNonNegativeLong(HttpContext context, string name)
    {
        var value = context.Request.Query[name].ToString();
        if (value.Length == 0)
        {
            return 0;
        }

        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result < 0)
        {
            throw Invalid("LOG_AFTER_SEQUENCE_INVALID", "after_sequence must be a non-negative integer.");
        }

        return result;
    }

    private static int ReadLimit(HttpContext context)
    {
        var value = context.Request.Query["limit"].ToString();
        if (value.Length == 0)
        {
            return 100;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
            || limit is < 1 or > 200)
        {
            throw Invalid("LOG_LIMIT_INVALID", "limit must be between 1 and 200.");
        }

        return limit;
    }

    private static ApiRequestException Invalid(string code, string message) =>
        new(StatusCodes.Status400BadRequest, code, message);
}
