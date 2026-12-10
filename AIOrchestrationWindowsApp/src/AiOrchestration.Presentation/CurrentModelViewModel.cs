using System.ComponentModel;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Presentation;

public sealed class CurrentModelViewModel(Func<CancellationToken, Task<RuntimeStatusV1>> read)
    : INotifyPropertyChanged
{
    public string Label { get; private set; } = "利用中モデル：確認中";
    public event PropertyChangedEventHandler? PropertyChanged;

    public async Task RefreshAsync(CancellationToken token)
    {
        string label;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            var status = await read(deadline.Token);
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
        label = "利用中モデル：" + label;
        if (label == Label) return;
        Label = label;
        PropertyChanged?.Invoke(this, new(nameof(Label)));
    }

    public async Task MonitorAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do { await RefreshAsync(token); } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
