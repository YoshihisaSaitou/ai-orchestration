namespace AiOrchestration.Cli;

internal sealed record InteractiveChatOptions(
    string ProjectId,
    string? ChatId,
    string ReasoningMode,
    bool Json,
    bool NoColor);

internal sealed record CliParseResult(InteractiveChatOptions? Options, string? Error, bool ShowHelp = false)
{
    public bool IsSuccess => Options is not null;
}

internal static class CliCommandLine
{
    public const string Usage = "Usage: localai chat interactive --project <project-id> [--chat <chat-id>] [--reasoning model_default|enabled|disabled] [--json] [--no-color]";

    public static CliParseResult Parse(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            return new CliParseResult(null, null, ShowHelp: true);
        }

        if (args.Length < 2
            || !string.Equals(args[0], "chat", StringComparison.Ordinal)
            || !string.Equals(args[1], "interactive", StringComparison.Ordinal))
        {
            return new CliParseResult(null, "Only 'chat interactive' is implemented in this CLI slice.");
        }

        string? projectId = null;
        string? chatId = null;
        var reasoningMode = "model_default";
        var json = false;
        var noColor = false;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--project":
                    if (!TryReadValue(args, ref index, out projectId))
                    {
                        return new CliParseResult(null, "--project requires a value.");
                    }

                    break;
                case "--chat":
                    if (!TryReadValue(args, ref index, out chatId))
                    {
                        return new CliParseResult(null, "--chat requires a value.");
                    }

                    break;
                case "--reasoning":
                    if (!TryReadValue(args, ref index, out reasoningMode))
                    {
                        return new CliParseResult(null, "--reasoning requires a value.");
                    }

                    break;
                case "--json":
                    json = true;
                    break;
                case "--no-color":
                    noColor = true;
                    break;
                case "--image" or "--system-prompt-file":
                    return new CliParseResult(null, $"{args[index]} is specified but is not implemented in this bounded CLI slice.");
                default:
                    return new CliParseResult(null, $"Unknown argument: {args[index]}");
            }
        }

        if (string.IsNullOrWhiteSpace(projectId))
        {
            return new CliParseResult(null, "--project is required.");
        }

        if (reasoningMode is not ("model_default" or "enabled" or "disabled"))
        {
            return new CliParseResult(null, "--reasoning must be model_default, enabled, or disabled.");
        }

        return new CliParseResult(
            new InteractiveChatOptions(projectId.Trim(), NullIfWhiteSpace(chatId), reasoningMode, json, noColor),
            null);
    }

    private static bool TryReadValue(string[] args, ref int index, out string? value)
    {
        value = null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        value = args[++index];
        return !string.IsNullOrWhiteSpace(value);
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
