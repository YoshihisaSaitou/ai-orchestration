using AiOrchestration.Contracts.Models;
using AiOrchestration.Contracts.Runs;

namespace AiOrchestration.Presentation;

internal static class RunFailureText
{
    public static string? DisplayModelName(RunFailureV1? failure) =>
        failure?.Role is "planner" or "worker" or "user_agent" or "critic" or "judge"
        && GenerationModelV1.ValidFileName(failure.ModelName) ? failure.ModelName : null;

    public static string Format(RunFailureV1? failure)
    {
        var role = failure?.Role switch
        {
            "planner" => "Planner（計画）",
            "worker" => "Worker（回答生成）",
            "user_agent" when UserAgentV1.ValidName(failure.AgentName) => $"自作・{failure.AgentName}",
            "critic" => "Critic（レビュー）",
            "verifier" => "Verifier（検証）",
            "judge" => "Judge（最終判定）",
            _ when failure?.AttemptNumber != null => "回答生成（担当を特定できません）",
            _ => "担当を特定できません"
        };
        var attempt = failure?.AttemptNumber is > 0 ? $"・試行 {failure.AttemptNumber} 回目" : "";
        var reason = failure?.Code switch
        {
            "MODEL_TIMEOUT" => "制限時間内に生成が完了しませんでした。",
            "MODEL_INVALID_OUTPUT" => "モデルの出力が空か、利用できない形式でした。",
            "MODEL_NOT_AVAILABLE" => "指定されたモデルを利用できませんでした。",
            "MODEL_RUNTIME_NOT_READY" => "モデルの起動が完了していませんでした。",
            "MODEL_RUNTIME_NOT_CONFIGURED" => "モデルの実行環境が設定されていません。",
            "MODEL_RUNTIME_UNAVAILABLE" => "モデルの実行環境に接続できませんでした。",
            "MODEL_RUNTIME_REQUEST_REJECTED" => "モデルの実行環境が生成要求を拒否しました。",
            "MODEL_RUNTIME_AUTHENTICATION_FAILED" => "モデルの実行環境で認証に失敗しました。",
            "MODEL_ENDPOINT_REDIRECT_REJECTED" => "モデルの接続先の変更が拒否されました。",
            "MODEL_STRUCTURED_OUTPUT_UNSUPPORTED" => "モデルが指定の出力形式に対応していません。",
            "MODEL_REASONING_MODE_UNSUPPORTED" or "PLANNER_REASONING_MODE_UNSUPPORTED" => "指定された推論モードに対応していません。",
            "TASK_ATTEMPTS_EXHAUSTED" => "試行回数の上限に達しました。",
            "PLANNER_INVALID_OUTPUT" => "有効な実行計画を生成できませんでした。",
            "CRITIC_INVALID_OUTPUT" => "レビュー結果の形式が正しくありませんでした。",
            "JUDGE_INVALID_OUTPUT" => "最終判定の形式が正しくありませんでした。",
            "PLANNER_RUNTIME_FAILED" or "CRITIC_RUNTIME_FAILED" or "JUDGE_RUNTIME_FAILED" => "モデルの実行に失敗しました。",
            "CRITIC_CONTEXT_TOO_LARGE" => "レビュー対象が入力上限を超えました。",
            "CRITIC_REJECTED" => "レビューで回答が却下されました。",
            "REVISION_LIMIT_EXHAUSTED" => "回答の修正回数が上限に達しました。",
            "VERIFICATION_FAILED" => "回答が必須の検証に合格しませんでした。",
            "JUDGE_REJECTED" => "最終判定で回答が却下されました。",
            _ => null
        };
        var detail = reason == null ? "詳しい理由は記録されていません。" : $"{reason}（{failure!.Code}）";
        var model = DisplayModelName(failure) is { } name
            ? $"使用モデル　{name}"
            : failure?.Role == "verifier" ? "モデル不使用" : "モデル名不明";
        return $"失敗箇所　{role}{attempt}　{model}{Environment.NewLine}{detail}";
    }
}
