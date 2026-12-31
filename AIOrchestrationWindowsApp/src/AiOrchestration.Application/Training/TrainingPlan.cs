using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Application.Training;

public static class TrainingPlan
{
    public static bool Identifier(string? value) => value is { Length: > 0 and <= 64 } &&
        Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]*\z") &&
        !Regex.IsMatch(value, @"^(CON|NUL|AUX|PRN|COM[0-9]|LPT[0-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static (TrainingJobV1 Job, byte[] Input) Create(TrainingRequestV1 request, TrainingJobV1? parent, DateTimeOffset now)
    {
        if (!request.Approved || !Identifier(request.BaseModel) || !Identifier(request.Name) ||
            string.IsNullOrWhiteSpace(request.License) || request.License.Length > 128 ||
            request.License.Any(char.IsControl) || request.License.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
            request.Method is not ("cpu" or "cuda" or "qlora") || request.Epochs is < 1 or > 10 ||
            request.Quantization is not ("F16" or "Q4_K_M"))
            throw new ArgumentException("名前、学習条件、利用条件と承認を確認してください。");
        if (request.ParentId != null && (parent is not { State: "succeeded" } || parent.Id != request.ParentId ||
            parent.BaseModel != request.BaseModel || parent.License != request.License))
            throw new ArgumentException("同じベースと利用条件の成功版を指定してください。");
        if (request.Train is not { Length: > 0 and <= 1000 } || request.Evaluation is not { Length: > 0 and <= 100 })
            throw new ArgumentException("学習は1～1000件、評価は1～100件必要です。");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in request.Train.Concat(request.Evaluation))
        {
            if (row == null || !Valid(row.Prompt) || !Valid(row.Answer) || !seen.Add(row.Prompt.Trim().Normalize()))
                throw new ArgumentException("質問の重複、空欄、4096文字超過、内部推論タグを確認してください。");
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { request.Train, request.Evaluation }, JsonSerializerOptions.Web);
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var due = request.Daily ? new DateTimeOffset(now.UtcDateTime.Date.AddDays(1)) : now;
        return (new TrainingJobV1($"ft_{Guid.CreateVersion7():N}", now, due, request.Name, request.BaseModel,
            request.License, request.Method, request.Epochs, request.Quantization, request.ParentId, hash,
            request.Train.Length, request.Evaluation.Length), bytes);
    }

    private static bool Valid(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 &&
        !Regex.IsMatch(value, @"</?(?:think|thinking|reasoning)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
