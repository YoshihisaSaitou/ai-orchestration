using AiOrchestration.Domain.Common;

namespace AiOrchestration.Domain.Orchestration;

public sealed record TaskPlanItem(
    string TaskKey,
    string Type,
    string Title,
    string Objective,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> RequiredCapabilities,
    IReadOnlyList<string> AcceptanceCriteria,
    string RiskLevel,
    int MaxAttempts);

public sealed class CanonicalTaskPlan
{
    public const string SupportedSchemaVersion = "task-plan-v1";
    public const int MaximumTasks = 12;
    public const int MaximumDepth = 5;

    private CanonicalTaskPlan(string schemaVersion, IReadOnlyList<TaskPlanItem> tasks)
    {
        SchemaVersion = schemaVersion;
        Tasks = tasks;
    }

    public string SchemaVersion { get; }

    public IReadOnlyList<TaskPlanItem> Tasks { get; }

    public static CanonicalTaskPlan Create(string schemaVersion, IEnumerable<TaskPlanItem> tasks)
    {
        if (!string.Equals(schemaVersion, SupportedSchemaVersion, StringComparison.Ordinal))
        {
            throw Invalid("The Plan Schema version is unsupported.");
        }

        if (tasks is null)
        {
            throw Invalid("Plan tasks are required.");
        }
        var supplied = tasks.ToArray();
        if (supplied.Length is < 1 or > MaximumTasks)
        {
            throw new DomainException("PLAN_LIMIT_EXCEEDED", $"A Plan must contain between 1 and {MaximumTasks} Tasks.");
        }

        foreach (var task in supplied)
        {
            ValidateTask(task);
        }

        if (supplied.Select(item => item.TaskKey).Distinct(StringComparer.Ordinal).Count() != supplied.Length)
        {
            throw Invalid("Task keys must be unique within a Plan.");
        }

        var byKey = supplied.ToDictionary(item => item.TaskKey, StringComparer.Ordinal);

        foreach (var task in supplied)
        {
            if (task.Dependencies.Any(dependency => !byKey.ContainsKey(dependency)))
            {
                throw Invalid("Every Task dependency must reference a Task in the same Plan.");
            }

            if (task.Dependencies.Contains(task.TaskKey, StringComparer.Ordinal))
            {
                throw Invalid("A Task cannot depend on itself.");
            }
        }

        var canonicalByKey = supplied.ToDictionary(
            item => item.TaskKey,
            item => item with
            {
                Dependencies = [.. item.Dependencies.Order(StringComparer.Ordinal)],
                RequiredCapabilities = [.. item.RequiredCapabilities.Order(StringComparer.Ordinal)],
                AcceptanceCriteria = [.. item.AcceptanceCriteria.Order(StringComparer.Ordinal)],
            },
            StringComparer.Ordinal);
        var indegree = canonicalByKey.ToDictionary(
            item => item.Key,
            item => item.Value.Dependencies.Count,
            StringComparer.Ordinal);
        var dependents = canonicalByKey.Keys.ToDictionary(
            key => key,
            _ => new List<string>(),
            StringComparer.Ordinal);
        foreach (var task in canonicalByKey.Values)
        {
            foreach (var dependency in task.Dependencies)
            {
                dependents[dependency].Add(task.TaskKey);
            }
        }

        var ready = new SortedSet<string>(
            indegree.Where(item => item.Value == 0).Select(item => item.Key),
            StringComparer.Ordinal);
        var ordered = new List<TaskPlanItem>(supplied.Length);
        var depths = new Dictionary<string, int>(StringComparer.Ordinal);
        while (ready.Count > 0)
        {
            var key = ready.Min!;
            ready.Remove(key);
            var task = canonicalByKey[key];
            var depth = task.Dependencies.Count == 0
                ? 1
                : task.Dependencies.Max(dependency => depths[dependency]) + 1;
            if (depth > MaximumDepth)
            {
                throw new DomainException("PLAN_LIMIT_EXCEEDED", $"Plan dependency depth cannot exceed {MaximumDepth}.");
            }

            depths.Add(key, depth);
            ordered.Add(task);
            foreach (var dependent in dependents[key].Order(StringComparer.Ordinal))
            {
                indegree[dependent]--;
                if (indegree[dependent] == 0)
                {
                    ready.Add(dependent);
                }
            }
        }

        if (ordered.Count != supplied.Length)
        {
            throw Invalid("The Plan dependency graph must be acyclic.");
        }

        return new CanonicalTaskPlan(schemaVersion, ordered);
    }

    private static void ValidateTask(TaskPlanItem task)
    {
        if (task is null)
        {
            throw Invalid("A Plan Task cannot be null.");
        }
        if (!IsAsciiKey(task.TaskKey, 100) || !IsAsciiKey(task.Type, 40))
        {
            throw Invalid("Task key and type contain invalid characters or length.");
        }

        if (!IsBoundedText(task.Title, 300) || !IsBoundedText(task.Objective, 4_000))
        {
            throw Invalid("Task title or objective is missing or too long.");
        }

        ValidateList(task.Dependencies, 0, 11, 100, true, "dependencies");
        ValidateList(task.RequiredCapabilities, 0, 16, 100, true, "required_capabilities");
        ValidateList(task.AcceptanceCriteria, 1, 16, 500, false, "acceptance_criteria");
        if (task.MaxAttempts is < 1 or > 2)
        {
            throw Invalid("Task max_attempts must be between 1 and 2.");
        }

        if (task.RiskLevel is not ("low" or "medium" or "high" or "critical"))
        {
            throw Invalid("Task risk_level is invalid.");
        }

        if (task.RequiredCapabilities.Count != 0)
        {
            throw new DomainException(
                "PLAN_CAPABILITY_UNAVAILABLE",
                "Task capabilities cannot be accepted until the Capability Registry is available.");
        }

        if (task.RiskLevel is "high" or "critical")
        {
            throw new DomainException(
                "PLAN_SAFETY_POLICY_UNAVAILABLE",
                "High-risk Tasks cannot be accepted until the Approval Policy is available.");
        }
    }

    private static void ValidateList(
        IReadOnlyList<string> values,
        int minimum,
        int maximum,
        int maximumItemLength,
        bool asciiKey,
        string name)
    {
        if (values is null)
        {
            throw Invalid($"Task {name} is required.");
        }
        if (values.Count < minimum || values.Count > maximum)
        {
            throw Invalid($"Task {name} count is outside its allowed range.");
        }

        if (values.Distinct(StringComparer.Ordinal).Count() != values.Count
            || values.Any(value => asciiKey
                ? !IsAsciiKey(value, maximumItemLength)
                : !IsBoundedText(value, maximumItemLength)))
        {
            throw Invalid($"Task {name} contains an invalid or duplicate item.");
        }
    }

    private static bool IsAsciiKey(string value, int maximumLength) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= maximumLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static bool IsBoundedText(string value, int maximumLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximumLength;

    private static DomainException Invalid(string message) => new("PLAN_SCHEMA_INVALID", message);
}
