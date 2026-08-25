namespace AiOrchestration.Cli;

internal interface ICliConsole
{
    event Action? CancelRequested;

    ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken);

    void Write(string value);

    void WriteLine(string value);

    void WriteErrorLine(string value);
}

internal sealed class SystemCliConsole : ICliConsole, IDisposable
{
    public SystemCliConsole()
    {
        Console.CancelKeyPress += OnCancelKeyPress;
    }

    public event Action? CancelRequested;

    public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        Console.In.ReadLineAsync(cancellationToken);

    public void Write(string value) => Console.Out.Write(value);

    public void WriteLine(string value) => Console.Out.WriteLine(value);

    public void WriteErrorLine(string value) => Console.Error.WriteLine(value);

    public void Dispose() => Console.CancelKeyPress -= OnCancelKeyPress;

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs args)
    {
        args.Cancel = true;
        CancelRequested?.Invoke();
    }
}
