using System.Collections.ObjectModel;
using System.ComponentModel;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Rag;

namespace AiOrchestration.Presentation;

public sealed class KnowledgeRow(RagSourceV1 source, bool included)
{
    public RagSourceV1 Source { get; } = source;
    public string Title => Source.Name;
    public string Detail => $"第{Source.Version}版  ·  {Source.Chunks} 区間" + (Source.VisionModelId == null ? "" : "  ·  AI解析指定（未確認）");
    public bool Included { get; set; } = included;
}

public sealed class KnowledgeViewModel(Func<CancellationToken, Task<IRagClient>> connect, string project, string chat,
    RagSelectionV1? previous) : INotifyPropertyChanged, IDisposable
{
    private CancellationTokenSource? _operation;
    private bool _disposed;
    private IRagClient? _api;
    private RagSourceV1[] _all = [];
    private RagModelV1? _model;
    private readonly HashSet<string> _selected = new(previous?.SourceIds ?? []);
    public ObservableCollection<KnowledgeRow> Rows { get; } = [];
    public RagModelV1[] Models { get; private set; } = [];
    private static readonly RagModelV1 OcrOnly = new("", "OCR のみ");
    private RagModelV1 _vision = OcrOnly;
    public RagModelV1[] VisionOptions { get; private set; } = [OcrOnly];
    public RagModelV1 VisionModel
    {
        get => _vision;
        set { if (value != null) _vision = value; }
    }
    public int Mode { get; set; } = previous?.Mode switch { "AUTO" => 1, "STRICT" => 2, _ => 0 };
    public string Query { get; set; } = "";
    public string Result { get; private set; } = "";
    public bool Busy => _operation != null;
    public bool Ready => !Busy && _api != null;
    public string Status { get; private set; } = "";
    public event PropertyChangedEventHandler? PropertyChanged;

    public RagModelV1? Model
    {
        get => _model;
        set
        {
            if (value == null || _model == value) return;
            Remember();
            _model = value;
            ShowRows();
            PropertyChanged?.Invoke(this, new(nameof(Result)));
        }
    }

    private void Notify() => PropertyChanged?.Invoke(this, new(string.Empty));
    private void ShowRows()
    {
        Rows.Clear();
        foreach (var source in _all.Where(s => s.ProfileId == Model?.Id))
            Rows.Add(new(source, _selected.Contains(source.Id)));
        Result = "";
    }

    public Task OpenAsync() => ExecuteAsync(async token =>
    {
        Remember();
        _api = await connect(token);
        await RefreshAsync(token);
    });

    private async Task RefreshAsync(CancellationToken token)
    {
        var library = await _api!.LibraryAsync(project, chat, token);
        token.ThrowIfCancellationRequested();
        _all = library.Sources;
        VisionOptions = [OcrOnly, .. library.VisionModels];
        _vision = VisionOptions.FirstOrDefault(m => m.Id == _vision.Id) ?? new(_vision.Id, "利用不可 · 画像解析モデルを選び直してください");
        if (!VisionOptions.Contains(_vision)) VisionOptions = [.. VisionOptions, _vision];
        Models = library.Models.Concat(_all.Where(s => !library.Models.Any(m => m.Id == s.ProfileId))
            .Select(s => new RagModelV1(s.ProfileId, $"利用不可 · {s.ProfileId[..Math.Min(12, s.ProfileId.Length)]}")).Distinct()).ToArray();
        _model = Models.FirstOrDefault(m => m.Id == (Model?.Id ?? previous?.ProfileId)) ?? Models.FirstOrDefault();
        ShowRows();
        Status = library.Degraded ? "Degraded · 索引を再構築してください。" :
            library.Models.Length == 0 ? "埋め込みモデルがありません。Host の Rag__ExecutablePath と保存済み GGUF を確認してください。" :
            $"登録済み {_all.Length} 件。現在のモデルの資料を表示しています。";
    }

    private void Remember()
    {
        foreach (var row in Rows)
            if (row.Included) _selected.Add(row.Source.Id);
            else _selected.Remove(row.Source.Id);
    }

    public Task ImportAsync(string path, bool folder) => ExecuteAsync(async token =>
    {
        if (Model == null) { Status = "モデルを選択してください。"; return; }
        Remember();
        var files = await Task.Run(() => RagFileReader.Select(path, folder, token).ToArray(), token);
        var failures = new List<string>();
        for (int i = 0; i < files.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var (file, name) = files[i];
            Status = $"登録中 {i + 1} / {files.Length}　{name}";
            Notify();
            RagImportV1 input;
            try
            {
                input = await Task.Run(() => RagFileReader.ReadImportAsync(file, name, chat, Model.Id, token), token);
                if (RagFiles.IsDocument(name) && VisionModel.Id.Length > 0)
                    input = input with { VisionModelId = VisionModel.Id };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.DecoderFallbackException)
            {
                failures.Add($"{name}（サイズ・文字コード・読取権限を確認してください）");
                continue;
            }
            try { await ImportFileAsync(input, i + 1, files.Length, token); }
            catch (LocalApiException e) when (e.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
            {
                failures.Add($"{name}（{e.Message}）");
            }
        }
        await RefreshAsync(token);
        Status = files.Length == 0 ? "対象ファイルがありません。" : $"{files.Length - failures.Count} 件を登録しました。";
        if (failures.Count > 0)
            Status += $" 未登録 {failures.Count} 件\n" + string.Join("\n", failures);
    });

    private async Task ImportFileAsync(RagImportV1 input, int current, int count, CancellationToken token)
    {
        var existing = _all.FirstOrDefault(s => string.Equals(s.Name, input.Name, StringComparison.OrdinalIgnoreCase));
        var pending = _api!.ImportAsync(project, input, existing, token);
        while (await Task.WhenAny(pending, Task.Delay(1000, token)) != pending && !token.IsCancellationRequested)
        {
            try
            {
                var job = await _api.ProgressAsync(input.JobId, token);
                Status = job.State switch
                {
                    "vision" => $"写真・図をAIで解析中 {current} / {count}　{input.Name}  ·  {job.Completed + 1} / {job.Total} 点",
                    "ocr" when RagFiles.IsImage(input.Name) => $"画像の文字認識中（OCR） {current} / {count}　{input.Name}",
                    "ocr" => $"文字認識中（OCR） {current} / {count}　{input.Name}  ·  {job.Completed + 1} / {job.Total} ページ",
                    _ => $"登録中 {current} / {count}　{input.Name}  ·  {job.Completed} / {job.Total} 区間"
                };
                Notify();
            }
            catch (Exception e) when (e is LocalApiException or HttpRequestException or OperationCanceledException) { break; }
        }
        var item = await pending;
        _selected.Add(item.Id);
    }

    public Task RemoveAsync(KnowledgeRow row) => ExecuteAsync(async token =>
    {
        Remember();
        await _api!.RemoveAsync(chat, row.Source, token);
        await RefreshAsync(token);
    });

    public Task RebuildAsync() => ExecuteAsync(async token =>
    {
        Remember();
        await _api!.RebuildAsync(project, chat, token);
        await RefreshAsync(token);
    });

    public Task SearchAsync() => ExecuteAsync(async token =>
    {
        Result = "";
        if (string.IsNullOrWhiteSpace(Query) || !TrySelect(out var selection, true))
        {
            Status = "検索語を入力し、資料を選択してください。";
            return;
        }
        var hits = await _api!.SearchAsync(project, new(chat, Query, selection!.SourceIds, selection.ProfileId), token);
        Result = string.Join("\n\n", hits.Select((h, i) => $"[{i + 1}] {h.Name}  {h.Locator}  ·  第{h.Version}版\n{h.Text}"));
        Status = $"検索候補 {hits.Length} 件";
    });

    public bool TrySelect(out RagSelectionV1? selection, bool search = false)
    {
        selection = null;
        if (Busy && !search) return false;
        if (Mode == 0 && !search) return true;
        var ids = Rows.Where(r => r.Included).Select(r => r.Source.Id).ToArray();
        if (ids.Length is < 1 or > 256 || Model == null)
        {
            Status = "資料を1〜256件選んでください。";
            Notify();
            return false;
        }
        selection = new(Mode == 2 ? "STRICT" : "AUTO", ids, Model.Id);
        return true;
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> work)
    {
        if (Busy || _disposed) return;
        using var op = _operation = new CancellationTokenSource();
        try
        {
            Status = "処理中…";
            Notify();
            await work(op.Token);
        }
        catch (OperationCanceledException) { Status = "処理を中断しました。一覧を更新して登録状況を確認してください。"; }
        catch (LocalApiException e) { Status = e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        { Status = "ファイルの形式・権限・サイズを確認してください。画像・文書16 MiB、UTF-8 テキスト1 MiB、合計16 MiB・256件までです。"; }
        catch (Exception) { Status = "ナレッジを操作できません。一覧を更新して接続を確認してください。"; }
        finally { _operation = null; Notify(); }
    }

    public void Cancel() => _operation?.Cancel();
    public void Dispose() { _disposed = true; Cancel(); }
}
