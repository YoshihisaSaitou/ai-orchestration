using System.ComponentModel;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Presentation;

public sealed class CurrentModelViewModel(Func<CancellationToken, Task<RuntimeStatusV1>> read)
    : INotifyPropertyChanged
{
    private readonly SemaphoreSlim changed = new(0, 1);
    private string runId = "";
    private string phase = "";
    private long version;
    public DefaultModelNamesV1? DefaultModels { get; private set; }
    public string ChatLabel { get; private set; } = "利用中モデル：確認中";
    public string Label { get; private set; } = "利用中モデル：確認中";
    public event PropertyChangedEventHandler? PropertyChanged;

    public void TrackRun(string activeRunId, string state)
    {
        if (activeRunId == runId && state == phase) return;
        runId = activeRunId;
        phase = state;
        version++;
        UpdateChatLabel(null);
        if (changed.CurrentCount == 0) changed.Release();
    }

    private void UpdateChatLabel(IReadOnlyList<RunActivityV1>? activities)
    {
        var text = runId.Length == 0 ? Label : phase switch
        {
            "planning" => Describe("planner", "Planner（計画）"),
            "simple_execution" or "executing" or "revising" => Describe("worker", "Worker（回答生成）"),
            "criticizing" => Describe("critic", "Critic（レビュー）"),
            "judging" => Describe("judge", "Judge（最終判定）"),
            "verifying" => "Verifier（検証） · モデル不使用",
            "awaiting_approval" => "承認待ち",
            "paused" => "一時停止中",
            _ => "担当エージェントを確認中"
        };
        if (text == ChatLabel) return;
        ChatLabel = text;
        PropertyChanged?.Invoke(this, new(nameof(ChatLabel)));

        string Describe(string role, string name)
        {
            var matches = activities?.Where(a => a.RunId == runId).Take(2).ToArray();
            if (matches is [{ Role: var reported } activity] && (reported == role || role == "worker" && activity.AgentName != null))
            {
                if (activity.AgentName != null) name = $"自作・{activity.AgentName}";
                if (activity.Stage == "loading") return $"{name} · モデル準備中";
                if (activity.Stage == "generating" && activity.Model is { } model)
                    return $"{name} · 生成中 · {model.FileName}" +
                        (model.Repository != null && model.Revision is { Length: >= 8 } rev
                            ? $" · {model.Repository} @ {rev[..8]}" : $"（{model.ModelId}）");
            }
            return role == "planner" ? "計画を準備中 · モデル未確認" : $"{name} · モデル未確認";
        }
    }

    public async Task RefreshAsync(CancellationToken token)
    {
        var observedVersion = ++version;
        IReadOnlyList<RunActivityV1>? activities = null;
        DefaultModelNamesV1? defaults = null;
        string label;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            var status = await read(deadline.Token);
            activities = status.Activities;
            defaults = status.DefaultModels;
            label = status.State switch
            {
                "unloaded" => "未ロード",
                "loaded" or "partial" when status.Models.Count > 0 =>
                    string.Join("、", status.Models.Select(m => m.Repository != null && m.Revision is { Length: >= 8 } rev
                        ? $"{m.FileName}（{m.ModelId}） · {m.Repository} @ {rev[..8]}" : $"{m.FileName}（{m.ModelId}）")) +
                    (status.State == "partial" ? "・一部のWorkerは未確認" : ""),
                _ => "未確認（Workerの状態を取得できません）"
            };
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            label = "未確認（Hostから取得できません）";
        }
        token.ThrowIfCancellationRequested();
        if (observedVersion != version) return;
        if (DefaultModels != defaults)
        {
            DefaultModels = defaults;
            PropertyChanged?.Invoke(this, new(nameof(DefaultModels)));
        }
        label = "利用中モデル：" + label;
        if (label != Label)
        {
            Label = label;
            PropertyChanged?.Invoke(this, new(nameof(Label)));
        }
        UpdateChatLabel(activities);
    }

    public async Task MonitorAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await RefreshAsync(token);
                await changed.WaitAsync(TimeSpan.FromMilliseconds(runId.Length == 0 ? 5000 : 500), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
