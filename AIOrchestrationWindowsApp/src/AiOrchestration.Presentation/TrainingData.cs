using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AiOrchestration.Contracts.Models;
using Microsoft.VisualBasic.FileIO;

namespace AiOrchestration.Presentation;

public static class TrainingData
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public static string Lines(IEnumerable<TrainingExampleV1> rows) =>
        string.Join("\n", rows.Select(x => JsonSerializer.Serialize(x, Options)));

    public static TrainingExampleV1[] Parse(string text, string format)
    {
        var lines = text.ReplaceLineEndings("\n");
        if (format == ".csv")
        {
            using var parser = new TextFieldParser(new StringReader(lines));
            parser.SetDelimiters(",");
            if (parser.ReadFields() is not ["prompt", "answer"]) throw new FormatException();
            var result = new List<TrainingExampleV1>();
            while (!parser.EndOfData)
            {
                if (parser.ReadFields() is not [string prompt, string answer]) throw new FormatException();
                result.Add(new(prompt, answer));
            }
            return result.ToArray();
        }
        if (format == ".txt")
            return lines.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(block => block.Split('\n', 2) is [string title, string body] ?
                    new TrainingExampleV1(title, body) : throw new FormatException()).ToArray();
        if (format != ".jsonl") throw new FormatException();
        return lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(row => JsonSerializer.Deserialize<TrainingExampleV1>(row, Options) ?? throw new FormatException()).ToArray();
    }

    public static IEnumerable<TrainingExampleV1> Pairs(ChatMessageItemViewModel[] history)
    {
        for (var i = 1; i < history.Length; i++)
            if (history[i - 1].Role == "user" && history[i].IsAnswer &&
                history[i - 1].BranchId == history[i].BranchId)
                yield return new(history[i - 1].Content, history[i].Content);
    }

    public static async Task<string> ImportAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        if (file.Length > 4 * 1024 * 1024) throw new FormatException();
        using var reader = new StreamReader(file, new UTF8Encoding(false, true));
        var content = await reader.ReadToEndAsync(token);
        return Lines(Parse(content, Path.GetExtension(path).ToLowerInvariant()));
    }
}
