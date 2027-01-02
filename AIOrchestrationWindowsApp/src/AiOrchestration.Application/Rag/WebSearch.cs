using System.Text.RegularExpressions;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Domain.Conversations;

namespace AiOrchestration.Application.Rag;

public interface IWebSearch
{
    Task<WebEvidenceV1> SearchAsync(string query, CancellationToken token);
}

public static partial class WebSearch
{
    // Only a user question can opt in. Never derive queries from model or retrieval output.
    public static string Question(ChatMessage message, RagSelectionV1? selection)
    {
        if (selection?.Mode == "STRICT")
            throw new RagException("WEB_STRICT", "登録資料限定モードではWeb検索をオフにしてください。");
        var query = message.PublicContent.Trim();
        if (message.Role != MessageRole.User || message.Classification is not ("public" or "internal"))
            throw new RagException("WEB_DENIED", "このメッセージは外部に送信できません。", 403);
        if (query.Length is < 1 or > 400)
            throw new RagException("WEB_LENGTH", "Web検索する質問は400文字以内にしてください。");
        if (Sensitive().IsMatch(query))
            throw new RagException("WEB_SENSITIVE", "個人情報や認証情報を除くか、Web検索をオフにしてください。", 403);
        return query;
    }

    [GeneratedRegex(@"(?i)(?:[\w.+-]+@[\w.-]+|(?:password|token|secret|api[_ -]?key|パスワード|APIキー)\s*[:=：]|bearer\s+\S|(?:sk-|tvly-|fc-|ghp_|github_pat_|hf_)[\w-]{8,}|-----BEGIN [A-Z ]*PRIVATE KEY|://[^\s/]+@|\b0\d{1,4}-\d{1,4}-\d{4}\b)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Sensitive();
}
