using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Ports;

public interface IOutboxRepository
{
    Task<OutboxDispatchMessage?> GetNextDueOutboxMessageAsync(
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken);

    Task MarkOutboxMessageProcessedAsync(
        string messageId,
        int expectedAttemptCount,
        DateTimeOffset processedAt,
        CancellationToken cancellationToken);

    Task RecordOutboxMessageFailureAsync(
        string messageId,
        int expectedAttemptCount,
        DateTimeOffset failedAt,
        DateTimeOffset? nextAvailableAt,
        string errorCode,
        CancellationToken cancellationToken);
}
