using System.Collections.Frozen;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Orchestrator.Worker;

public sealed class WorkerModelAssignments
{
    private readonly FrozenDictionary<string, string> paths;

    private WorkerModelAssignments(string initialId, Dictionary<string, string> files, bool isFixed,
        DefaultModelNamesV1 defaultModels)
    {
        InitialId = initialId;
        paths = files.ToFrozenDictionary(StringComparer.Ordinal);
        IsFixed = isFixed;
        DefaultModels = defaultModels;
    }

    public DefaultModelNamesV1 DefaultModels { get; }
    public string InitialId { get; }
    public bool IsFixed { get; }
    public string InitialPath => paths[InitialId];
    public bool TryResolve(string modelId, out string? path) => paths.TryGetValue(modelId, out path);

    public static WorkerModelAssignments Resolve(IConfiguration configuration,
        params (string Role, bool Enabled, string? ModelId)[] roles)
    {
        var enabled = roles.Where(role => role.Enabled).ToArray();
        if (enabled.Length == 0 || enabled.Any(role => string.IsNullOrWhiteSpace(role.ModelId)
            || role.ModelId.Length > 200 || role.ModelId.Any(char.IsControl) || role.ModelId != role.ModelId.Trim()))
            throw new InvalidOperationException("Each enabled generation role requires a valid model ID.");

        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        bool isFixed = false;
        foreach (var group in enabled.GroupBy(role => role.ModelId!, StringComparer.Ordinal))
        {
            var overrides = group.Select(role => configuration[$"OrchestrationWorker:{role.Role}:ModelPath"])
                .Where(path => path != null)
                .Select(LocalFile)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (overrides.Length > 1)
                throw new InvalidOperationException("One model ID cannot refer to different files.");
            isFixed |= overrides.Length == 1;
            var path = overrides.SingleOrDefault() ?? LocalFile(configuration["OrchestrationWorker:Runtime:ModelPath"]);
            if (files.Values.Contains(path, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("Use the same model ID for roles sharing one file.");
            files.Add(group.Key, path);
        }
        string? FileName(string role) => enabled.FirstOrDefault(r => r.Role == role).ModelId is { } id
            ? Path.GetFileName(files[id]) : null;
        return new(enabled[0].ModelId!, files, isFixed,
            new(FileName("Planner"), FileName("Generation"), FileName("Critic"), FileName("Judge")));
    }

    private static string LocalFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || new Uri(path).IsUnc)
            throw new InvalidOperationException("A local absolute model file path is required.");
        var file = Path.GetFullPath(path);
        if (!File.Exists(file))
            throw new FileNotFoundException("The configured model file is unavailable.");
        return file;
    }
}
