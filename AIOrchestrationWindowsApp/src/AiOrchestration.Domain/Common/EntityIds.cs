namespace AiOrchestration.Domain.Common;

public static class EntityIds
{
    public static string New(string prefix) => $"{prefix}_{Guid.CreateVersion7():N}";

    public static string Require(string value, string prefix, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (!value.StartsWith($"{prefix}_", StringComparison.Ordinal))
        {
            throw new ArgumentException($"The identifier must start with '{prefix}_'.", parameterName);
        }

        return value;
    }
}
