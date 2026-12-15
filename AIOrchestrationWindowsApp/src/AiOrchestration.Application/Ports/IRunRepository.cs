using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Ports;

public interface IRunRepository
{
    Task<RunExecution?> GetRunAsync(string runId, CancellationToken cancellationToken);

    Task<RunFailureV1?> ReadRunFailureAsync(string runId, CancellationToken cancellationToken);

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

    Task<RunWorkLease?> TryAcquireRunWorkAsync(
        string workerId,
        IReadOnlyList<string> workTypes,
        bool supportsRoleModels,
        bool supportsAgentSelection,
        bool supportsUserAgents,
        DateTimeOffset acquiredAt,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken);

    Task<RunWorkLease> RenewRunWorkLeaseAsync(
        string workItemId,
        string workerId,
        DateTimeOffset renewedAt,
        DateTimeOffset requestedLeaseExpiresAt,
        CancellationToken cancellationToken);

    Task ValidateRunWorkLeaseAsync(
        string workItemId,
        string workerId,
        string runId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    Task StartRunRoutingAsync(
        string workItemId,
        string workerId,
        RunExecution run,
        long expectedVersion,
        DateTimeOffset now,
        RunEventRecord routingEvent,
        OutboxMessage outboxMessage,
        CancellationToken cancellationToken);
}
