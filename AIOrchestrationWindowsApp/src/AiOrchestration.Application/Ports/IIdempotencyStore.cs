namespace AiOrchestration.Application.Ports;

public enum IdempotencyBeginStatus
{
    Started,
    Completed,
    InProgress,
    RequestConflict,
}

public sealed record IdempotencyBeginResult(
    IdempotencyBeginStatus Status,
    int? ResponseStatusCode = null,
    string? ResponseJson = null,
    string? CorrelationId = null);

public interface IIdempotencyStore
{
    Task<IdempotencyBeginResult> TryBeginAsync(
        string endpoint,
        string projectScope,
        string key,
        string requestHash,
        string correlationId,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken);

    Task CompleteAsync(
        string endpoint,
        string projectScope,
        string key,
        string requestHash,
        int responseStatusCode,
        string responseJson,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);

    Task ReleaseAsync(
        string endpoint,
        string projectScope,
        string key,
        string requestHash,
        CancellationToken cancellationToken);
}
