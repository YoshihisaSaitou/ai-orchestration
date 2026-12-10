using AiOrchestration.Domain.Common;

namespace AiOrchestration.Application.Common;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public interface IEntityIdGenerator
{
    string NewId(string prefix);
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public sealed class VersionSevenEntityIdGenerator : IEntityIdGenerator
{
    public string NewId(string prefix) => EntityIds.New(prefix);
}

public sealed class ResourceNotFoundException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class ConcurrencyConflictException(string message) : Exception(message);

public sealed class ResourceConflictException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class PreconditionFailedException(string message) : Exception(message);

public sealed class RunTerminalException(string message) : Exception(message);

public sealed class WorkLeaseLostException(string message) : Exception(message);

public sealed class RunTransitionConflictException(string message) : Exception(message);

public sealed class PlannerConflictException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class TaskAttemptConflictException(string message) : Exception(message);

public sealed class RunOutcomeConflictException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class CriticReviewConflictException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class CriticResultSchemaException(string message) : Exception(message);

public sealed class VerificationConflictException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class VerificationResultSchemaException(string message) : Exception(message);
