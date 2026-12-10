using System.Windows.Input;

namespace AiOrchestration.Presentation;

public sealed class AsyncCommand : ICommand
{
    private readonly Func<string?> _getExecutionKey;
    private readonly Func<string, CancellationToken, Task> _execute;
    private readonly Action<Exception>? _onUnexpectedError;
    private readonly HashSet<string> _executingKeys = new(StringComparer.Ordinal);

    public AsyncCommand(Func<CancellationToken, Task> execute, Func<bool>? canExecute = null,
        Action<Exception>? onUnexpectedError = null)
        : this(() => canExecute?.Invoke() == false ? null : string.Empty, (_, token) => execute(token), onUnexpectedError)
    {
    }

    // A null key disables the command. Invocations with the same key share one execution slot.
    internal AsyncCommand(Func<string?> getExecutionKey, Func<string, CancellationToken, Task> execute,
        Action<Exception>? onUnexpectedError = null)
    {
        _getExecutionKey = getExecutionKey;
        _execute = execute;
        _onUnexpectedError = onUnexpectedError;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter)
    {
        var key = _getExecutionKey();
        lock (_executingKeys)
        {
            return key is not null && !_executingKeys.Contains(key);
        }
    }

    public void Execute(object? parameter) => _ = ExecuteAsync();

    public async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var key = _getExecutionKey();
        lock (_executingKeys)
        {
            if (key is null || !_executingKeys.Add(key))
                return;
        }

        try
        {
            RaiseCanExecuteChanged();
            await _execute(key, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            _onUnexpectedError?.Invoke(exception);
        }
        finally
        {
            lock (_executingKeys)
            {
                _executingKeys.Remove(key);
            }
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
