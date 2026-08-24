namespace AiOrchestration.Infrastructure.Persistence;

public sealed class SqlitePersistenceException(
    string code,
    string message,
    bool retryable,
    Exception innerException) : Exception(message, innerException)
{
    public string Code { get; } = code;

    public bool Retryable { get; } = retryable;
}
