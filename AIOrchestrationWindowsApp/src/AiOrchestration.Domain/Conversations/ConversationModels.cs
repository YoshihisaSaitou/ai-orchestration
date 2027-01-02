using AiOrchestration.Domain.Common;

namespace AiOrchestration.Domain.Conversations;

public enum MessageRole
{
    User,
    Assistant,
    SystemSummary,
}

public enum BranchReason
{
    Initial,
    Fork,
    Edit,
    Regenerate,
}

public sealed record ChatBranch(
    string Id,
    string ChatId,
    string? ParentBranchId,
    string? BranchPointMessageId,
    BranchReason Reason,
    DateTimeOffset CreatedAt);

public sealed record SystemPromptVersion(
    string Id,
    string ChatId,
    int VersionNumber,
    string ContentArtifactId,
    string ContentHash,
    DateTimeOffset CreatedAt);

public sealed record ImageAttachmentReference(
    string Id,
    string ArtifactId,
    string MediaType,
    long SizeBytes,
    int Width,
    int Height,
    int FrameCount,
    string ContentHash)
{
    private static readonly HashSet<string> SupportedMediaTypes =
        ["image/jpeg", "image/png", "image/webp"];

    public void Validate()
    {
        EntityIds.Require(Id, "att", nameof(Id));
        EntityIds.Require(ArtifactId, "art", nameof(ArtifactId));
        if (!SupportedMediaTypes.Contains(MediaType))
        {
            throw new DomainException("IMAGE_MEDIA_TYPE_UNSUPPORTED", "Only JPEG, PNG, and WebP attachment metadata is accepted.");
        }

        if (SizeBytes <= 0 || Width <= 0 || Height <= 0 || FrameCount != 1)
        {
            throw new DomainException("IMAGE_METADATA_INVALID", "Attachment metadata must describe one non-empty static image.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(ContentHash);
    }
}

public sealed record ChatMessage(
    string Id,
    string ChatId,
    string BranchId,
    string? ParentMessageId,
    string? ReplacesMessageId,
    MessageRole Role,
    string PublicContent,
    string Classification,
    DateTimeOffset CreatedAt,
    IReadOnlyList<ImageAttachmentReference> Attachments)
{
    public MessageGeneration? Generation { get; init; }
}

public sealed record MessageGeneration(int? OutputTokens, double? ElapsedMs, string? FinishReason, string SourceMessageId)
{
    public string? WebSearchProvider { get; init; }
}

public sealed record EditMessageResult(string BranchId, string ReplacementMessageId);
