using AiOrchestration.Application.Common;
using AiOrchestration.Application.Ports;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public interface IOutboxDeliverySink
{
    Task DeliverAsync(OutboxDispatchMessage message, CancellationToken cancellationToken);
}

public sealed class OutboxDeliveryException(string code, bool retryable) : Exception(ValidateCode(code))
{
    public string Code { get; } = ValidateCode(code);

    public bool Retryable { get; } = retryable;

    private static string ValidateCode(string code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (code.Length > 100 || code.Any(character => character is not (>= 'A' and <= 'Z') and not (>= '0' and <= '9') and not '_'))
        {
            throw new ArgumentException("An Outbox delivery error code must use uppercase ASCII letters, digits, or underscores.", nameof(code));
        }

        return code;
    }
}

public sealed class OutboxDispatcher(
    IOutboxRepository repository,
    IOutboxDeliverySink deliverySink,
    IClock clock)
{
    public const int MaxAttempts = 3;

    private readonly SemaphoreSlim _dispatchGate = new(1, 1);

    public async Task<bool> DispatchNextAsync(CancellationToken cancellationToken)
    {
        await _dispatchGate.WaitAsync(cancellationToken);
        try
        {
            var message = await repository.GetNextDueOutboxMessageAsync(
                clock.UtcNow,
                MaxAttempts,
                cancellationToken);
            if (message is null)
            {
                return false;
            }

            try
            {
                await deliverySink.DeliverAsync(message, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OutboxDeliveryException exception)
            {
                await RecordFailureAsync(message, exception.Code, exception.Retryable, cancellationToken);
                return true;
            }
            catch (Exception)
            {
                await RecordFailureAsync(
                    message,
                    "OUTBOX_DELIVERY_UNEXPECTED",
                    retryable: false,
                    cancellationToken);
                return true;
            }

            await repository.MarkOutboxMessageProcessedAsync(
                message.Id,
                message.AttemptCount,
                clock.UtcNow,
                cancellationToken);
            return true;
        }
        finally
        {
            _dispatchGate.Release();
        }
    }

    private async Task RecordFailureAsync(
        OutboxDispatchMessage message,
        string errorCode,
        bool retryable,
        CancellationToken cancellationToken)
    {
        var nextAttemptCount = message.AttemptCount + 1;
        var terminal = !retryable || nextAttemptCount >= MaxAttempts;
        var now = clock.UtcNow;
        DateTimeOffset? nextAvailableAt = terminal ? null : now + GetRetryDelay(nextAttemptCount);
        await repository.RecordOutboxMessageFailureAsync(
            message.Id,
            message.AttemptCount,
            now,
            nextAvailableAt,
            errorCode,
            cancellationToken);
    }

    private static TimeSpan GetRetryDelay(int completedAttemptCount) => completedAttemptCount switch
    {
        1 => TimeSpan.FromSeconds(1),
        2 => TimeSpan.FromSeconds(5),
        _ => throw new ArgumentOutOfRangeException(nameof(completedAttemptCount)),
    };
}
