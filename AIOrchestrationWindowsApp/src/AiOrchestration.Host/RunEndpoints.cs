using System.Globalization;
using AiOrchestration.Application.Runs;

namespace AiOrchestration.Host;

public static class RunEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/api/v1/runs/{runId}", GetRunAsync);
        app.MapPost("/api/v1/runs/{runId}/cancel", CancelRunAsync);
        app.MapGet("/api/v1/runs/{runId}/events", StreamEventsAsync);
    }

    private static async Task<IResult> GetRunAsync(
        HttpContext context,
        string runId,
        RunService service,
        CancellationToken cancellationToken)
    {
        var run = await service.GetAsync(runId, cancellationToken);
        context.Response.Headers.ETag = $"\"{run.Version}\"";
        return Results.Ok(run);
    }

    private static async Task<IResult> CancelRunAsync(
        HttpContext context,
        string runId,
        RunService service,
        IdempotencyExecutor idempotency)
    {
        var run = await service.GetAsync(runId, context.RequestAborted);
        return await idempotency.ExecuteAsync(
            context,
            run.ProjectId,
            new EmptyRequest(),
            StatusCodes.Status200OK,
            async token => (await service.CancelAsync(runId, token)).Response,
            response => response.Version);
    }

    private static async Task StreamEventsAsync(
        HttpContext context,
        string runId,
        RunService service,
        LocalHostOptions options)
    {
        var afterSequence = ReadAfterSequence(context);
        _ = await service.GetAsync(runId, context.RequestAborted);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await context.Response.StartAsync(context.RequestAborted);

        var lastHeartbeat = DateTimeOffset.UtcNow;
        while (!context.RequestAborted.IsCancellationRequested)
        {
            var events = await service.GetEventsAfterAsync(runId, afterSequence, 100, context.RequestAborted);
            foreach (var runEvent in events)
            {
                await context.Response.WriteAsync(
                    $"id: {runEvent.Sequence.ToString(CultureInfo.InvariantCulture)}\n" +
                    $"event: {runEvent.EventType}\n" +
                    $"data: {runEvent.Data}\n\n",
                    context.RequestAborted);
                afterSequence = runEvent.Sequence;
            }

            if (events.Count > 0)
            {
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }

            var snapshot = await service.GetAsync(runId, context.RequestAborted);
            if (snapshot.State is "completed" or "failed" or "cancelled")
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            if (now - lastHeartbeat >= options.SseHeartbeatInterval)
            {
                await context.Response.WriteAsync(": heartbeat\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                lastHeartbeat = now;
            }

            await Task.Delay(options.SsePollInterval, context.RequestAborted);
        }
    }

    private static long ReadAfterSequence(HttpContext context)
    {
        var value = context.Request.Query["after_sequence"].ToString();
        if (value.Length == 0)
        {
            value = context.Request.Headers["Last-Event-ID"].ToString();
        }

        if (value.Length == 0)
        {
            return 0;
        }

        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)
            || sequence < 0)
        {
            throw new ApiRequestException(
                StatusCodes.Status400BadRequest,
                "AFTER_SEQUENCE_INVALID",
                "after_sequence must be a non-negative integer.");
        }

        return sequence;
    }

    private sealed record EmptyRequest;
}
