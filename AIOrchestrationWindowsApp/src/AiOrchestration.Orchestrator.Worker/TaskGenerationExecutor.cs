using System.Text;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Orchestrator.Worker;

public sealed record WorkerGenerationOptions(
    bool Enabled,
    string? ModelId,
    int MaxOutputTokens = 2048,
    TimeSpan? GenerationTimeout = null)
{
    public TimeSpan EffectiveGenerationTimeout => GenerationTimeout ?? TimeSpan.FromSeconds(120);
}

public sealed class TaskGenerationExecutor(
    ILocalModelRuntime runtime,
    WorkerGenerationOptions options)
{
    public const string PromptTemplateVersion = "worker-task-text-v1";
    private const int MaximumPublicOutputCharacters = 32768;
    private const string SystemPrompt = "You are a Worker executing one local-only orchestration task. Answer the objective directly. Follow its language and format requirements, including any limits on explanations or extra text. Return only the public task result. Do not expose private reasoning, use tools or images, access a network, or claim verification that was not performed.";

    public async Task<WorkerTaskCompleteRequestV1> ExecuteAsync(
        string workerId,
        string runId,
        long runVersion,
        WorkerTaskAttemptV1 attempt,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        options.ValidateEnabled();
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentOutOfRangeException.ThrowIfNegative(runVersion);

        if (attempt.TaskType is null
            || attempt.Objective is null
            || attempt.AcceptanceCriteria is null
            || attempt.ReasoningMode is null)
        {
            return Failure(workerId, runId, runVersion, attempt, "MODEL_INVALID_OUTPUT");
        }

        if (!string.Equals(attempt.ReasoningMode, "model_default", StringComparison.Ordinal))
        {
            return Failure(workerId, runId, runVersion, attempt, "MODEL_REASONING_MODE_UNSUPPORTED");
        }

        var output = new StringBuilder();
        LocalModelUsage? usage = null;
        string? finishReason = null;
        var completed = false;
        try
        {
            var request = new LocalModelGenerationRequest(
                $"generation_{attempt.AttemptId}",
                options.ModelId!,
                [
                    new LocalModelMessage("system", SystemPrompt),
                    new LocalModelMessage("user", BuildUserPrompt(attempt)),
                ],
                LocalModelReasoningMode.ModelDefault,
                options.MaxOutputTokens,
                null,
                startedAt.Add(options.EffectiveGenerationTimeout));
            await foreach (var item in runtime.GenerateAsync(request, cancellationToken))
            {
                switch (item.Type)
                {
                    case "output_delta" when !completed && item.PublicText is not null:
                        if (output.Length + item.PublicText.Length > MaximumPublicOutputCharacters)
                        {
                            return Failure(workerId, runId, runVersion, attempt, "MODEL_INVALID_OUTPUT");
                        }
                        output.Append(item.PublicText);
                        break;
                    case "completed" when !completed && item.PublicText is null:
                        completed = true;
                        usage = item.Usage;
                        finishReason = item.FinishReason;
                        break;
                    default:
                        return Failure(workerId, runId, runVersion, attempt, "MODEL_INVALID_OUTPUT");
                }
            }
        }
        catch (LocalModelRuntimeException exception)
        {
            return Failure(workerId, runId, runVersion, attempt, SafeCode(exception.Code));
        }

        if (!completed
            || output.Length == 0
            || string.IsNullOrWhiteSpace(output.ToString())
            || !IsCode(finishReason)
            || (usage is not null && !IsValidUsage(usage)))
        {
            return Failure(workerId, runId, runVersion, attempt, "MODEL_INVALID_OUTPUT");
        }

        return new WorkerTaskCompleteRequestV1(
            workerId,
            runId,
            attempt.TaskId,
            runVersion,
            attempt.TaskVersion,
            "task-generation-result-v1",
            "succeeded",
            "MODEL_GENERATION_COMPLETED",
            null,
            options.ModelId,
            PromptTemplateVersion,
            output.ToString(),
            finishReason,
            usage is null ? null : new WorkerTaskUsageV1(usage.InputTokens, usage.OutputTokens, usage.TotalTokens));
    }

    private WorkerTaskCompleteRequestV1 Failure(
        string workerId,
        string runId,
        long runVersion,
        WorkerTaskAttemptV1 attempt,
        string errorCode) => new(
        workerId,
        runId,
        attempt.TaskId,
        runVersion,
        attempt.TaskVersion,
        "task-generation-result-v1",
        "failed",
        null,
        errorCode,
        options.ModelId,
        PromptTemplateVersion);

    private static string BuildUserPrompt(WorkerTaskAttemptV1 attempt)
    {
        var prompt = new StringBuilder()
            .Append("Task type:\n")
            .Append(attempt.TaskType)
            .Append("\nObjective:\n")
            .Append(attempt.Objective)
            .Append("\nAcceptance criteria:");
        for (var index = 0; index < attempt.AcceptanceCriteria!.Count; index++)
        {
            prompt.Append('\n').Append(index + 1).Append(". ").Append(attempt.AcceptanceCriteria[index]);
        }
        return prompt.ToString();
    }

    private static string SafeCode(string value) => IsCode(value) ? value : "MODEL_RUNTIME_UNAVAILABLE";

    private static bool IsCode(string? value) => value is not null
        && value.Length is >= 1 and <= 100
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static bool IsValidUsage(LocalModelUsage usage) => usage.InputTokens >= 0
        && usage.OutputTokens >= 0
        && usage.TotalTokens >= 0
        && (long)usage.InputTokens + usage.OutputTokens == usage.TotalTokens;

}

public static class WorkerGenerationOptionsValidation
{
    public static void ValidateEnabled(this WorkerGenerationOptions options)
    {
        if (!options.Enabled
            || string.IsNullOrWhiteSpace(options.ModelId)
            || !string.Equals(options.ModelId, options.ModelId.Trim(), StringComparison.Ordinal)
            || options.ModelId.Length > 200
            || options.ModelId.Any(char.IsControl)
            || options.MaxOutputTokens is < 1 or > 8192
            || options.EffectiveGenerationTimeout < TimeSpan.FromSeconds(1)
            || options.EffectiveGenerationTimeout > TimeSpan.FromSeconds(300))
        {
            throw new InvalidOperationException("The Worker generation configuration is invalid.");
        }
    }

}
