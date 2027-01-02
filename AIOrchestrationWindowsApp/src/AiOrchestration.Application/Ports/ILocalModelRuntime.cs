using System.Net;

namespace AiOrchestration.Application.Ports;

public enum LocalModelReasoningMode
{
    ModelDefault,
    Enabled,
    Disabled,
}

public sealed record LocalModelProbeRequest(string ModelId, TimeSpan Timeout);

public sealed record LocalModelRuntimeCapabilities(
    bool Streaming,
    bool StructuredOutput,
    bool ImageInput,
    IReadOnlyList<LocalModelReasoningMode> ReasoningModes,
    int MaxOutputTokens);

public sealed record LocalModelRuntimeProbe(
    string Health,
    string ModelId,
    string ApiVersion,
    string? RuntimeVersion,
    LocalModelRuntimeCapabilities Capabilities,
    string? ErrorCode);

public sealed record LocalModelMessage(string Role, string PublicText);

public enum RoleOutputFormat { Planner, Critic, Judge }

public sealed record LocalModelGenerationRequest(
    string RequestId,
    string ModelId,
    IReadOnlyList<LocalModelMessage> Messages,
    LocalModelReasoningMode ReasoningMode,
    int MaxOutputTokens,
    string? JsonSchema,
    DateTimeOffset Deadline)
{
    // Local status correlation only. Never included in model input.
    public string? RunId { get; init; }
    public string? AgentId { get; init; }
    public string? AgentName { get; init; }
    // Set only on the final free-text request after successful consultations.
    public bool HasAgentAdvice { get; init; }
    public bool IsWebAnswer { get; init; }
    public bool IsSingleSentenceQuote { get; init; }
    public bool IsPromptWarmup { get; init; }
    public RoleOutputFormat? OutputFormat { get; init; }
}

public sealed record LocalModelUsage(int InputTokens, int OutputTokens, int TotalTokens);

public sealed record LocalModelGenerationEvent(
    string Type,
    string? PublicText,
    LocalModelUsage? Usage,
    string? FinishReason);

public interface ILocalModelRuntimeProbe
{
    Task<LocalModelRuntimeProbe> ProbeAsync(
        LocalModelProbeRequest request,
        CancellationToken cancellationToken);
}

public interface ILocalModelRuntime
{
    IAsyncEnumerable<LocalModelGenerationEvent> GenerateAsync(
        LocalModelGenerationRequest request,
        CancellationToken cancellationToken);
}

public sealed class LocalModelRuntimeException(
    string code,
    string message,
    bool retryable,
    HttpStatusCode? statusCode = null,
    Exception? innerException = null) : Exception(message, innerException)
{
    public string Code { get; } = code;

    public bool Retryable { get; } = retryable;

    public HttpStatusCode? StatusCode { get; } = statusCode;
}
