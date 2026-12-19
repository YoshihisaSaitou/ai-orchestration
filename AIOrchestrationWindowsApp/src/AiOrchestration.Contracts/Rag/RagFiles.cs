namespace AiOrchestration.Contracts.Rag;

public static class RagFiles
{
    public const int MaxBytes = 1024 * 1024;
    public const int MaxDocumentBytes = 16 * MaxBytes;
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
