using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Host;

public sealed class ModelSwitchQueue(TimeProvider clock, RuntimeModelRegistry registry)
{
    private readonly object gate = new();
    private ModelSwitchV1? current;
    private long started;
    private Guid owner;

    public ModelSwitchV1 Submit(Guid worker, string id)
    {
        lock (gate)
        {
            Expire();
            if (current?.State is "pending" or "loading")
            {
                if (current.InstallationId == id && owner == worker) return current;
                if (owner == worker || registry.HasFreshReport(owner))
                    throw new ApiRequestException(409, "MODEL_SWITCH_BUSY", "別のモデルに切り替え中です。");
            }
            owner = worker;
            started = clock.GetTimestamp();
            return current = new(Guid.NewGuid(), id, "pending", "Workerの処理完了を待っています。");
        }
    }

    public ModelSwitchV1? Status()
    {
        lock (gate)
        {
            Expire();
            if (current?.State == "loading" && !registry.HasFreshReport(owner))
                return current with { State = "unconfirmed", Message = "Workerの応答が途切れました。利用中モデルを確認してください。" };
            return current;
        }
    }

    public ModelSwitchPollV1 Claim(Guid worker)
    {
        lock (gate)
        {
            Expire();
            if (worker != owner || current?.State is not ("pending" or "loading")) return new(null);
            current = current with { State = "loading", Message = "モデルを検証して読み込んでいます。" };
            return new(current);
        }
    }

    public bool Complete(Guid worker, ModelSwitchResultV1 result)
    {
        lock (gate)
        {
            if (worker != owner || result.RequestId != current?.RequestId || current.State != "loading") return false;
            current = current with { State = result.Loaded ? "loaded" : "failed",
                Message = result.Loaded ? "モデルを切り替えました。" : result.Code switch
                {
                    "memory" => "空きメモリが不足しています。利用中モデルの表示を確認してください。",
                    "integrity" => "保存済みファイルを検証できません。再ダウンロードしてください。",
                    "restore_failed" => "読み込みと元のモデルの復旧に失敗しました。起動設定のモデルを選択してください。",
                    _ => "モデルを読み込めません。利用中モデルの表示を確認してください。"
                } };
            return true;
        }
    }

    private void Expire()
    {
        if (current?.State == "pending" && clock.GetElapsedTime(started) > TimeSpan.FromMinutes(15))
            current = current with { State = "failed", Message = "Workerの応答を確認できません。利用中モデルを確認してください。" };
    }
}

