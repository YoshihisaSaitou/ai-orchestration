namespace AiOrchestration.Contracts.Rag;

public static class RagFiles
{
    public const int MiB = 1024 * 1024;
    public const int MaxBytes = 16 * MiB;
    public const int MaxDocumentBytes = 256 * MiB;
    public const int MaxImagesBytes = 64 * MiB;
    public const int MaxFiles = 1000;
    public const int MaxChunks = 100_000;
    public const int MaxPages = 3000;
    public const int Large = 2;

    public static int TextLimit(int capacity) => capacity switch
    {
        0 => 4 * MiB, 1 => 8 * MiB, Large => MaxBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(capacity))
    };

    public static int BatchLimit(int capacity) => capacity switch
    {
        0 => 128 * MiB, 1 => 512 * MiB, Large => 1024 * MiB,
        _ => throw new ArgumentOutOfRangeException(nameof(capacity))
    };

    public static int FileLimit(string name, int capacity = Large)
    {
        var text = TextLimit(capacity);
        if (IsImage(name)) return 4 * text;
        return Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".docx" or ".xlsx" => 8 * text,
            ".pptx" when capacity != Large => 8 * text,
            ".pdf" or ".pptx" => 16 * text,
            _ => text
        };
    }

    private static readonly string[] Images = [".jpg", ".jpeg", ".png", ".webp"];
    private static readonly string[] Documents = [".pdf", ".docx", ".xlsx", ".pptx", .. Images];
    public static bool IsImage(string name) => Images.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
    public static bool IsDocument(string name) => Documents.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
    public static readonly string[] Extensions =
        [".md", ".txt", ".csv", ".json", ".cs", ".sql", ".py", ".js", ".ts", ".tsx", ".jsx", ".java", ".cpp",
         ".h", ".c", ".go", ".rs", ".php", ".html", ".css", ".xml", ".xaml", ".yaml", ".yml", .. Documents];
    public static bool Allowed(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 300 && !name.Any(char.IsControl) &&
        name.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        name.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.StartsWith("~$", StringComparison.Ordinal) &&
            part.ToLowerInvariant() is not ("bin" or "obj" or "node_modules")) &&
        Extensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
}
