using AiOrchestration.Domain.Common;

namespace AiOrchestration.Domain.Conversations;

public sealed class ChatFolder
{
    private ChatFolder(
        string id,
        string projectId,
        string name,
        int sortOrder,
        long version,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt)
    {
        Id = EntityIds.Require(id, "cfd", nameof(id));
        ProjectId = EntityIds.Require(projectId, "prj", nameof(projectId));
        Name = NormalizeName(name);
        SortOrder = ValidateSortOrder(sortOrder);
        Version = version >= 0 ? version : throw new ArgumentOutOfRangeException(nameof(version));
        CreatedAt = createdAt.ToUniversalTime();
        UpdatedAt = updatedAt.ToUniversalTime();
    }

    public string Id { get; }

    public string ProjectId { get; }

    public string Name { get; private set; }

    public int SortOrder { get; private set; }

    public long Version { get; private set; }

    public DateTimeOffset CreatedAt { get; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static ChatFolder Create(
        string id,
        string projectId,
        string name,
        int sortOrder,
        DateTimeOffset createdAt) =>
        new(id, projectId, name, sortOrder, 0, createdAt, createdAt);

    public static ChatFolder Restore(
        string id,
        string projectId,
        string name,
        int sortOrder,
        long version,
        DateTimeOffset createdAt,
        DateTimeOffset updatedAt) =>
        new(id, projectId, name, sortOrder, version, createdAt, updatedAt);

    public void Update(string name, int sortOrder, DateTimeOffset updatedAt)
    {
        Name = NormalizeName(name);
        SortOrder = ValidateSortOrder(sortOrder);
        UpdatedAt = updatedAt.ToUniversalTime();
        Version++;
    }

    private static string NormalizeName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var normalized = name.Trim();
        if (normalized.Length > 200)
        {
            throw new DomainException("CHAT_FOLDER_NAME_TOO_LONG", "Chat Folder name cannot exceed 200 characters.");
        }

        return normalized;
    }

    private static int ValidateSortOrder(int sortOrder) =>
        sortOrder >= 0 ? sortOrder : throw new DomainException("CHAT_FOLDER_SORT_ORDER_INVALID", "Chat Folder sort order cannot be negative.");
}
