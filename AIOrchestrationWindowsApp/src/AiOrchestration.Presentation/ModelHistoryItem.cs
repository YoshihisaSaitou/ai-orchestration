using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Presentation;

public sealed record ModelHistoryItem(string Heading, string Details, string RunId)
{
    public static ModelHistoryItem FromRun(RunModelHistoryV1 run)
    {
        var status = run.State switch
        {
            "completed" => "完了",
            "cancelled" => "キャンセル",
            "failed" => "失敗",
            "paused" => "一時停止",
            "awaiting_approval" => "承認待ち",
            _ => "実行中"
        };
        var lines = new List<string>();
        foreach (var model in run.Models)
        {
            var role = model.Role switch
            {
                "planner" => "Planner（計画）",
                "worker" => "Worker（回答生成）",
                "critic" => "Critic（レビュー）",
                "judge" => "Judge（最終判定）",
                _ => model.AgentName == null ? "不明な役割" : $"自作・{model.AgentName}"
            };
            var source = model.Repository != null && model.Revision is { Length: >= 8 } revision
                ? $" · {model.Repository} @ {revision[..8]}" : "";
            lines.Add($"{role} · {model.FileName}{source}");
        }
        if (lines.Count == 0 && (run.State != "failed" || RunFailureText.DisplayModelName(run.Failure) == null))
            lines.Add("使用モデルの記録なし");
        if (run.Verified) lines.Insert(run.Models.TakeWhile(m => m.Role != "judge").Count(), "Verifier（検証） · モデル不使用");
        if (run.SkippedRoles is { Length: > 0 }) lines.Add($"設定で省略 · {string.Join("、", run.SkippedRoles)}");
        if (run.State == "failed") lines.Insert(0, RunFailureText.Format(run.Failure));
        return new($"{run.CreatedAt.ToLocalTime():yyyy/MM/dd HH:mm:ss}  ·  {status}",
            string.Join(Environment.NewLine, lines), run.RunId);
    }
}
