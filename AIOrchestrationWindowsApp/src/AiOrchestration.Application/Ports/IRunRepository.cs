using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Ports;

public interface IRunRepository
{
    Task<RunExecution?> GetRunAsync(string runId, CancellationToken cancellationToken);

    Task<IReadOnlyList<RunEventRecord>> GetRunEventsAfterAsync(
        string runId,
        long afterSequence,
        int limit,
        CancellationToken cancellationToken);

    Task CancelRunAsync(
        RunExecution run,
        long expectedVersion,
        RunEventRecord cancelledEvent,
        OutboxMessage outboxMessage,
        CancellationToken cancellationToken);
}
