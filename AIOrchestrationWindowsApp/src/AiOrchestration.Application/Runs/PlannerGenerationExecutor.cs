using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Runs;
using AiOrchestration.Domain.Common;
using AiOrchestration.Domain.Orchestration;

namespace AiOrchestration.Application.Runs;

public sealed record PlannerGenerationOptions(
    bool Enabled,
    string? ModelId,
    int MaxOutputTokens = 4096,
    TimeSpan? GenerationTimeout = null)
{
    public TimeSpan EffectiveGenerationTimeout => GenerationTimeout ?? TimeSpan.FromSeconds(120);
}

public sealed record PlannerGenerationResult(
    WorkerPlanCommitRequestV1? Plan,
    string? ErrorCode)
{
    public bool Succeeded => Plan is not null;
}

public sealed class PlannerGenerationExecutor(
    ILocalModelRuntime runtime,
    PlannerGenerationOptions options)
{
    public const string PromptTemplateVersion = "planner-task-plan-v1";
    private const int MaximumOutputCharacters = 65_536;
    private const int MaximumMessageCharacters = 32_768;
    private const string SystemPrompt = """
        You are a local-only Planner. Produce a bounded execution plan for the user's request.
        Return one JSON object only, with no Markdown or commentary. The exact shape is:
        {"plan_schema_version":"task-plan-v1","tasks":[{"task_key":"ascii-key","type":"general","title":"text","objective":"text","dependencies":[],"required_capabilities":[],"acceptance_criteria":["text"],"risk_level":"low","max_attempts":2}]}
        For a short request that one answer can satisfy, use one self-contained task. Copy the user's entire request verbatim into the objective, including all formatting and language instructions. The answering Worker sees the objective and acceptance criteria only. Specify how to check the requested output in the acceptance criteria.
        Use 1 to 12 tasks, an acyclic dependency graph no deeper than 5, low or medium risk only, empty required_capabilities, and max_attempts 1 or 2. Do not expose private reasoning, access a network, use tools or images, or claim verification that was not performed.
        """;
    private static readonly JsonSerializerOptions StrictJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public async Task<PlannerGenerationResult> ExecuteAsync(
        string workerId,
        WorkerPlannerContextResponseV1 context,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        options.ValidateEnabled();
        ArgumentException.ThrowIfNullOrWhiteSpace(workerId);
        ArgumentNullException.ThrowIfNull(context);
        if (context.RunVersion < 0
            || !string.Equals(context.ContextSchemaVersion, "planner-context-v1", StringComparison.Ordinal))
        {
            throw new ArgumentException("The Planner context is invalid.", nameof(context));
        }

        if (!string.Equals(context.ReasoningMode, "model_default", StringComparison.Ordinal))
        {
            return new PlannerGenerationResult(null, "PLANNER_REASONING_MODE_UNSUPPORTED");
        }

        var deadline = startedAt.Add(options.EffectiveGenerationTimeout);
        string? invalidOutput = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!TryBuildUserPrompt(context.RequestText, attempt, invalidOutput, out var userPrompt))
            {
                return new PlannerGenerationResult(null, "PLANNER_INVALID_OUTPUT");
            }

            string output;
            try
            {
                output = await GenerateAsync(
                    context,
                    attempt,
                    userPrompt,
                    deadline,
                    cancellationToken);
            }
            catch (LocalModelRuntimeException)
            {
                return new PlannerGenerationResult(null, "PLANNER_RUNTIME_FAILED");
            }
            catch (ArgumentException)
            {
                return new PlannerGenerationResult(null, "PLANNER_RUNTIME_FAILED");
            }

            var plan = TryParse(workerId, context, output);
            if (plan is not null)
            {
                return new PlannerGenerationResult(plan, null);
            }
            invalidOutput = output;
        }

        return new PlannerGenerationResult(null, "PLANNER_INVALID_OUTPUT");
    }

    private async Task<string> GenerateAsync(
        WorkerPlannerContextResponseV1 context,
        int attempt,
        string userPrompt,
        DateTimeOffset deadline,
        CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var completed = false;
        LocalModelUsage? usage = null;
        string? finishReason = null;
        var request = new LocalModelGenerationRequest(
            $"planner_{context.RunId}_{(attempt == 0 ? "initial" : "repair")}",
            options.ModelId!,
            [
                new LocalModelMessage("system", SystemPrompt),
                new LocalModelMessage("user", userPrompt),
            ],
            LocalModelReasoningMode.ModelDefault,
            options.MaxOutputTokens,
            null,
            deadline) { RunId = context.RunId, OutputFormat = RoleOutputFormat.Planner };
        await foreach (var item in runtime.GenerateAsync(request, cancellationToken))
        {
            switch (item.Type)
            {
                case "output_delta" when !completed && item.PublicText is not null:
                    if (output.Length + item.PublicText.Length > MaximumOutputCharacters)
                    {
                        return string.Empty;
                    }
                    output.Append(item.PublicText);
                    break;
                case "completed" when !completed && item.PublicText is null:
                    completed = true;
                    usage = item.Usage;
                    finishReason = item.FinishReason;
                    break;
                default:
                    return string.Empty;
            }
        }

        if (!completed
            || output.Length == 0
            || !IsCode(finishReason)
            || usage is not null && !IsValidUsage(usage))
        {
            return string.Empty;
        }

        return output.ToString();
    }

    private static WorkerPlanCommitRequestV1? TryParse(
        string workerId,
        WorkerPlannerContextResponseV1 context,
        string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<PlannerOutputV1>(output, StrictJson);
            if (parsed is null || parsed.Tasks is null || parsed.Tasks.Any(task => task is null))
            {
                return null;
            }

            var canonical = CanonicalTaskPlan.Create(
                parsed.PlanSchemaVersion,
                parsed.Tasks.Select(task => new TaskPlanItem(
                    task!.TaskKey,
                    task.Type,
                    task.Title,
                    task.Objective,
                    task.Dependencies,
                    task.RequiredCapabilities,
                    task.AcceptanceCriteria,
                    task.RiskLevel,
                    task.MaxAttempts)));
            return new WorkerPlanCommitRequestV1(
                workerId,
                context.RunId,
                context.RunVersion,
                canonical.SchemaVersion,
                canonical.Tasks.Select(task => new WorkerPlanTaskRequestV1(
                    task.TaskKey,
                    task.Type,
                    task.Title,
                    task.Objective,
                    task.Dependencies,
                    task.RequiredCapabilities,
                    task.AcceptanceCriteria,
                    task.RiskLevel,
                    task.MaxAttempts)).ToArray());
        }
        catch (Exception exception) when (exception is JsonException or DomainException or ArgumentException or NullReferenceException)
        {
            return null;
        }
    }

    private static bool TryBuildUserPrompt(
        string requestText,
        int attempt,
        string? invalidOutput,
        out string prompt)
    {
        const string initialPrefix = "Plan this user request:\n";
        const string repairPrefix = "Your previous response failed strict task-plan-v1 validation. Return one corrected JSON object only.\nUser request:\n";
        const string invalidPrefix = "\nInvalid response:\n";
        if (attempt == 0)
        {
            if (requestText.Length > MaximumMessageCharacters - initialPrefix.Length)
            {
                prompt = string.Empty;
                return false;
            }

            prompt = initialPrefix + requestText;
            return true;
        }

        var fixedLength = repairPrefix.Length + requestText.Length + invalidPrefix.Length;
        if (fixedLength > MaximumMessageCharacters)
        {
            prompt = string.Empty;
            return false;
        }

        var availableInvalidCharacters = MaximumMessageCharacters - fixedLength;
        var boundedInvalidOutput = invalidOutput ?? string.Empty;
        if (boundedInvalidOutput.Length > availableInvalidCharacters)
        {
            boundedInvalidOutput = boundedInvalidOutput[..availableInvalidCharacters];
        }

        prompt = repairPrefix + requestText + invalidPrefix + boundedInvalidOutput;
        return true;
    }

    private static bool IsCode(string? value) => value is not null
        && value.Length is >= 1 and <= 100
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static bool IsValidUsage(LocalModelUsage usage) => usage.InputTokens >= 0
        && usage.OutputTokens >= 0
        && usage.TotalTokens >= 0
        && (long)usage.InputTokens + usage.OutputTokens == usage.TotalTokens;

    private sealed record PlannerOutputV1(
        [property: JsonPropertyName("plan_schema_version")] string PlanSchemaVersion,
        [property: JsonPropertyName("tasks")] IReadOnlyList<PlannerTaskOutputV1?> Tasks);

    private sealed record PlannerTaskOutputV1(
        [property: JsonPropertyName("task_key")] string TaskKey,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("objective")] string Objective,
        [property: JsonPropertyName("dependencies")] IReadOnlyList<string> Dependencies,
        [property: JsonPropertyName("required_capabilities")] IReadOnlyList<string> RequiredCapabilities,
        [property: JsonPropertyName("acceptance_criteria")] IReadOnlyList<string> AcceptanceCriteria,
        [property: JsonPropertyName("risk_level")] string RiskLevel,
        [property: JsonPropertyName("max_attempts")] int MaxAttempts);
}

public static class PlannerGenerationOptionsValidation
{
    public static void ValidateEnabled(this PlannerGenerationOptions options)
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
            throw new InvalidOperationException("The Planner generation configuration is invalid.");
        }
    }
}
