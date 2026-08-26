using System.Threading.Channels;
using AiOrchestration.Application.Runs;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Host;

public sealed class OutboxWakeupChannel : IOutboxDeliverySink
{
    private readonly Channel<OutboxDispatchMessage> _channel = Channel.CreateBounded<OutboxDispatchMessage>(
        new BoundedChannelOptions(1)
        {
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = false,
            SingleWriter = true,
        });

    public Task DeliverAsync(OutboxDispatchMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_channel.Writer.TryWrite(message))
        {
            throw new OutboxDeliveryException("OUTBOX_WAKEUP_UNAVAILABLE", retryable: true);
        }

        return Task.CompletedTask;
    }

    public IAsyncEnumerable<OutboxDispatchMessage> ReadAllAsync(CancellationToken cancellationToken) =>
        _channel.Reader.ReadAllAsync(cancellationToken);
}

public sealed class OutboxDispatchBackgroundService(
    OutboxDispatcher dispatcher,
    LocalHostOptions options,
    ILogger<OutboxDispatchBackgroundService> logger) : BackgroundService, IAsyncDisposable
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await dispatcher.DispatchNextAsync(stoppingToken))
                {
                    continue;
                }

                await Task.Delay(options.OutboxPollInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                TryLogWarning(exception);
                await Task.Delay(options.OutboxPollInterval, stoppingToken);
            }
        }
    }

    private void TryLogWarning(Exception exception)
    {
        try
        {
            logger.LogWarning(
                "Outbox dispatch failed with {ExceptionType}; retrying after the bounded poll interval.",
                exception.GetType().Name);
        }
        catch (Exception)
        {
            // A logging provider failure must not terminate durable Outbox recovery.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        if (ExecuteTask is null)
        {
            return;
        }

        try
        {
            await ExecuteTask;
        }
        catch (OperationCanceledException)
        {
        }
    }
}
