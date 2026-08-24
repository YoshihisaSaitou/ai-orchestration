using AiOrchestration.Domain.Common;

namespace AiOrchestration.Domain.Projects;

public sealed class Project
{
    private Project(string id, string name, DateTimeOffset createdAt)
    {
        Id = EntityIds.Require(id, "prj", nameof(id));
        Rename(name);
        CreatedAt = createdAt.ToUniversalTime();
    }

    public string Id { get; }

    public string Name { get; private set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; }

    public static Project Create(string id, string name, DateTimeOffset createdAt) =>
        new(id, name, createdAt);

    public void Rename(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var normalized = name.Trim();
        if (normalized.Length > 200)
        {
            throw new DomainException("PROJECT_NAME_TOO_LONG", "Project name cannot exceed 200 characters.");
        }

        Name = normalized;
    }
}
