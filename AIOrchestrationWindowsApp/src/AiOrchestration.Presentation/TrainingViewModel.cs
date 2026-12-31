using System.ComponentModel;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Presentation;

public sealed record TrainingRow(TrainingJobV1 Job)
{
    public string Label => $"{Job.Name} ・ {Job.Created.LocalDateTime:g} ・ {Job.Method} / {Job.Quantization}";
    public string Detail => $"{State}　学習 {Job.TrainCount}件　評価 {Job.EvaluationCount}件　" +
        (Job.Before is null ? "評価未実施" : $"平均損失 {Job.Before:F4} → {Job.After:F4}") + $"　{Job.Error}";
    public bool Cancellable => Job.State is "queued" or "running";
    public bool CanContinue => Job.State == "succeeded";
    private string State => Job.State switch
    {
        "queued" => $"待機中　{Job.Due.LocalDateTime:g} 以降",
        "running" => $"学習・変換中 {Job.Progress}%",
        "publishing" => "登録中",
        "succeeded" => "登録済み",
        "cancelled" => "取消済み",
        "failed" => "失敗",
        _ => "不明"
    };
}

public sealed class TrainingViewModel(Func<CancellationToken, Task<ITrainingClient>> connect)
    : INotifyPropertyChanged, IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private bool busy, reading, disposed;
    private string? retryKey;
    private TrainingJobV1? parent;
    public string Parent => parent == null ? "新規学習" : $"継続元　{new TrainingRow(parent).Label}";
    public string[] Bases { get; private set; } = [];
    public TrainingRow[] Jobs { get; private set; } = [];
    public string EnvironmentStatus { get; private set; } = "";
    public string Status { get; private set; } = "";
    public bool Available => !busy && !disposed;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string property) => PropertyChanged?.Invoke(this, new(property));

    public void Changed() => retryKey = null;

    public void SelectParent(TrainingJobV1? job)
    {
        if (job != null && job.State != "succeeded") return;
        parent = job;
        Changed();
        Notify(nameof(Parent));
    }

    public async Task RefreshAsync()
    {
        if (reading || disposed) return;
        reading = true;
        try
        {
            var token = lifetime.Token;
            var result = await (await connect(token)).TrainingAsync(token);
            if (disposed) return;
            if (!Bases.SequenceEqual(result.Bases)) { Bases = result.Bases; Notify(nameof(Bases)); }
            if (!Jobs.Select(row => row.Job).SequenceEqual(result.Jobs))
            {
                Jobs = result.Jobs.Select(job => new TrainingRow(job)).ToArray();
                Notify(nameof(Jobs));
            }
            EnvironmentStatus = result.Configured ? "学習環境のパス設定済み" :
                "学習環境が未設定です。Host の AO_TRAIN_PYTHON と AO_TRAIN_CONVERTER を確認してください。";
            if (Bases.Length == 0) EnvironmentStatus += "　%LOCALAPPDATA%\\AiOrchestration\\training\\bases に学習用モデルを配置してください。";
            Notify(nameof(EnvironmentStatus));
        }
        catch (Exception) when (!disposed)
        {
            EnvironmentStatus = "学習履歴を取得できません。Host への接続を確認してください。";
            Notify(nameof(EnvironmentStatus));
        }
        catch (Exception) when (disposed) { }
        finally { reading = false; }
    }

    private async Task PerformAsync(Func<CancellationToken, Task<string>> action)
    {
        if (!Available) return;
        busy = true;
        Notify(nameof(Available));
        try { Status = await action(lifetime.Token); }
        catch (LocalApiException ex) { Status = ex.Message; }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or
            Microsoft.VisualBasic.FileIO.MalformedLineException or System.Text.DecoderFallbackException)
        { Status = "データ形式を確認してください。CSVの見出しは prompt,answer、文書は各段落に質問と回答が必要です。"; }
        catch (Exception) { Status = "処理を確認できません。再送前に履歴とファイルを確認してください。"; }
        finally
        {
            busy = false;
            if (!disposed) { Notify(nameof(Status)); Notify(nameof(Available)); }
        }
    }

    public Task ImportAsync(string path, Action<string> append) => PerformAsync(async token =>
    {
        var rows = await Task.Run(() => TrainingData.ImportAsync(path, token), token);
        token.ThrowIfCancellationRequested();
        append(rows);
        return "下書きを追加しました。採用する質問と回答を確認してください。";
    });

    public Task SubmitAsync(string name, string? model, string license, string method, int epochs,
        string quantization, string train, string evaluation, bool approved, bool daily) => PerformAsync(async token =>
    {
        if (!approved || model == null || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(license))
            return "名前・ベース・利用条件を入力し、内容を承認してください。";
        var key = retryKey ??= Guid.NewGuid().ToString("N");
        var request = new TrainingRequestV1(name.Trim(), model, license.Trim(), method, epochs, quantization,
            TrainingData.Parse(train, ".jsonl"), TrainingData.Parse(evaluation, ".jsonl"), approved, daily, parent?.Id);
        var job = await (await connect(token)).StartTrainingAsync(request, key, token);
        retryKey = null;
        await RefreshAsync();
        return $"「{job.Name}」を受け付けました。完了後に「モデル検索」から選択できます。";
    });

    public Task CancelAsync(string id) => PerformAsync(async token =>
    {
        var job = await (await connect(token)).CancelTrainingAsync(id, token);
        await RefreshAsync();
        return new TrainingRow(job).Detail;
    });

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
