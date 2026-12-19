using System.ComponentModel;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Presentation;

public sealed record ModelResult(CatalogEntryV1 Entry)
{
    public string Name => Entry.RepositoryId;
    public string Summary => Entry.Reason ?? $"♡ {Entry.Likes:N0}   ↓ {Entry.Downloads:N0}   {Entry.Updated:yyyy-MM-dd}";
}

public sealed record ModelOption(CatalogVariantV1 Variant)
{
    private static string GiB(long bytes) => $"{bytes / 1073741824d:0.##} GiB";
    private string Purpose => Variant.Id.StartsWith("vision:", StringComparison.Ordinal) ? "画像解析用  " : "";
    public string Label => Purpose + $"{Variant.Quantization}  ·  {GiB(Variant.Bytes)}  ·  {Variant.Id}";
    public string Summary => Purpose + $"{Variant.Files.Count} ファイル  ·  保存容量 {GiB(Variant.Bytes)}  ·  推定RAM {GiB(Variant.EstimatedRam)}\n" +
        (Variant.Fit switch { "fits" => "利用可能RAMの目安内", "large" => "利用可能RAMの目安を超過", _ => "利用可能RAMは不明" }) +
        (Variant.Verifiable ? "" : "  ·  検証情報なし");
}

public sealed class ModelSearchViewModel(Func<CancellationToken, Task<IModelSearchClient>> connect) : INotifyPropertyChanged, IDisposable
{
    private CancellationTokenSource? search, detail, download;
    private string? cursor, preferredId;
    private bool disposed;
    private CatalogQueryV1 query = new();
    private ModelOption? option;
    private bool accepted;
    private string transfer = "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<ModelResult> Results { get; private set; } = [];
    public ModelResult? Selected { get; private set; }
    public CatalogDetailV1? Detail { get; private set; }
    public IReadOnlyList<ModelOption> Options { get; private set; } = [];
    public string ListStatus { get; private set; } = "";
    public string DetailStatus { get; private set; } = "";
    public string TransferStatus => transfer;
    public string Heading => Selected?.Name ?? "";
    public string Readme => Detail?.Readme ?? "";
    public Uri? ModelCard => Detail is { } d ? new($"https://huggingface.co/{d.RepositoryId}/tree/{d.Commit}") : null;
    public string Declared => Detail?.DeclaredTags is { Count: > 0 } tags ? "配布元タグ  " + string.Join(" · ", tags) : "";
    public string SourceInfo => Detail == null ? "" : $"Hugging Face   ·   {Detail.License}   ·   {(Detail.Restricted ? "アクセス制限あり" : "公開")}\nCommit  {Detail.Commit}";
    public string OptionInfo => Option?.Summary ?? "";
    public bool HasMore => cursor != null && search == null;
    public bool IsDownloading => download != null;
    public bool CanDownload => !disposed && download == null && accepted && Detail is { Restricted: false } info &&
        info.License != "unknown" && Option?.Variant.Verifiable == true;

    public bool Accepted
    {
        get => accepted;
        set { if (accepted == value) return; accepted = value; Notify(nameof(Accepted), nameof(CanDownload)); }
    }
    public ModelOption? Option
    {
        get => option;
        set
        {
            if (option == value || value != null && !Options.Contains(value)) return;
            option = value;
            Accepted = false;
            Notify(nameof(Option), nameof(OptionInfo), nameof(CanDownload));
        }
    }

    // Called on the UI context. Each request owns its CTS until its awaited work has unwound.
    public async Task SearchAsync(CatalogQueryV1 next, bool append = false, bool debounce = false)
    {
        if (disposed || append && !HasMore) return;
        search?.Cancel();
        var previousId = preferredId;
        using var request = new CancellationTokenSource();
        search = request;
        query = next with { Cursor = null };
        if (!append)
        {
            cursor = null;
            ClearDetail();
            Results = [];
        }
        ListStatus = "検索中…";
        Notify(nameof(Results), nameof(ListStatus), nameof(HasMore));
        try
        {
            if (debounce) await Task.Delay(300, request.Token);
            var api = await connect(request.Token);
            var page = await api.SearchAsync(query with { Cursor = append ? cursor : null }, request.Token);
            request.Token.ThrowIfCancellationRequested();
            var rows = page.Items.Select(e => new ModelResult(e));
            Results = (append ? Results.Concat(rows) : rows).DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            cursor = page.NextCursor;
            ListStatus = Results.Count == 0 ? (cursor == null ? "見つかりませんでした" : "このページに該当なし")
                : $"{(query.Q.Trim().Length == 0 ? "おすすめ" : "検索結果")}  ·  {Results.Count} 件";
            Notify(nameof(Results), nameof(ListStatus));
            if (!append || Selected == null)
                await SelectAsync(Results.FirstOrDefault(r => r.Name == previousId) ?? Results.FirstOrDefault());
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (!request.IsCancellationRequested)
        { ListStatus = Error(ex); Notify(nameof(ListStatus)); }
        catch (Exception) when (request.IsCancellationRequested) { }
        finally
        {
            if (search == request) { search = null; Notify(nameof(HasMore)); }
        }
    }

    public Task MoreAsync() => SearchAsync(query, append: true);

    public async Task SelectAsync(ModelResult? row)
    {
        if (disposed || row != null && !Results.Contains(row)) return;
        ClearDetail();
        Selected = row;
        if (row == null) return;
        preferredId = row.Name;
        using var request = new CancellationTokenSource();
        detail = request;
        DetailStatus = "詳細を取得中…";
        Notify(nameof(Selected), nameof(Heading), nameof(DetailStatus));
        try
        {
            var api = await connect(request.Token);
            var result = await api.DetailAsync(row.Name, request.Token, row.Entry.Commit);
            request.Token.ThrowIfCancellationRequested();
            Detail = result;
            Options = result.Variants.Select(v => new ModelOption(v)).ToArray();
            DetailStatus = Options.Count == 0 ? "取得可能な GGUF 配布版はありません。" :
                result.Restricted ? "このリポジトリの取得にはアクセス権が必要です。" :
                result.License == "unknown" ? "ライセンスを確認できないため、保存できません。" : "";
            Notify(nameof(Options), nameof(Readme), nameof(SourceInfo), nameof(DetailStatus), nameof(Declared), nameof(ModelCard));
            Option = row.Entry.FilePath is { } path
                ? Options.FirstOrDefault(o => o.Variant.Files.Any(f => f.Path == path))
                : Options.FirstOrDefault(o => o.Variant.Fit == "fits" && o.Variant.Verifiable) ?? Options.FirstOrDefault();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (!request.IsCancellationRequested)
        { DetailStatus = Error(ex); Notify(nameof(DetailStatus)); }
        catch (Exception) when (request.IsCancellationRequested) { }
        finally { if (detail == request) detail = null; }
    }

    private void ClearDetail()
    {
        detail?.Cancel();
        Selected = null;
        Detail = null;
        Options = [];
        Option = null;
        Accepted = false;
        DetailStatus = "";
        Notify(nameof(Selected), nameof(Options), nameof(Readme), nameof(Heading), nameof(SourceInfo), nameof(DetailStatus), nameof(CanDownload), nameof(Declared), nameof(ModelCard));
    }

    private readonly CancellationTokenSource lifetime = new();
    private int libraryRead;
    private bool loading;
    private InstalledModelV1? installation;
    public IReadOnlyList<InstalledModelV1> Installed { get; private set; } = [];
    public string LibraryMessage { get; private set; } = "";
    public bool CanLoad => !loading && installation?.CanLoad == true && !disposed;
    public InstalledModelV1? Installation
    {
        get => installation;
        set
        {
            if (ReferenceEquals(installation, value)) return;
            installation = value;
            Notify(nameof(Installation), nameof(CanLoad));
        }
    }

    public async Task RefreshInstalledAsync()
    {
        if (disposed) return;
        var version = ++libraryRead;
        var token = lifetime.Token;
        try
        {
            var api = await connect(token);
            var files = await api.InstalledAsync(token);
            var selection = (await api.SelectionAsync(token)).Request;
            if (disposed || version != libraryRead) return;
            var selected = Installation?.Id;
            Installed = [.. files, new("default", "", "", "", "", 0)];
            Notify(nameof(Installed));
            Installation = Installed.FirstOrDefault(i => i.Id == selected) ?? Installed.FirstOrDefault();
            if (!loading)
            {
                LibraryMessage = selection?.Message ?? (files.Length == 0 ? "ダウンロード済みのモデルはありません。" : $"保存済み {files.Length} 件");
                Notify(nameof(LibraryMessage));
            }
        }
        catch (Exception ex) when (!disposed) { LibraryMessage = Error(ex); Notify(nameof(LibraryMessage)); }
        catch (Exception) when (disposed) { }
    }

    public async Task LoadInstalledAsync()
    {
        if (!CanLoad || Installation is not { } item) return;
        var token = lifetime.Token;
        loading = true;
        LibraryMessage = "切り替えを要求しています。";
        Notify(nameof(CanLoad), nameof(LibraryMessage));
        try
        {
            var api = await connect(token);
            var state = await api.LoadInstalledAsync(item.Id, token);
            var requestId = state.RequestId;
            while (true)
            {
                LibraryMessage = state.Message;
                Notify(nameof(LibraryMessage));
                if (state.State is not ("pending" or "loading")) break;
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                var next = (await api.SelectionAsync(token)).Request;
                if (next?.RequestId != requestId)
                {
                    LibraryMessage = "切り替え状況が更新されました。利用中モデルを確認してください。";
                    break;
                }
                state = next;
            }
        }
        catch (Exception ex) when (!disposed) { LibraryMessage = Error(ex); }
        catch (Exception) when (disposed) { }
        finally { loading = false; Notify(nameof(CanLoad), nameof(LibraryMessage)); }
    }

    public async Task DownloadAsync()
    {
        if (!CanDownload || Detail is not { } info || Option is not { } selected) return;
        using var request = new CancellationTokenSource();
        download = request;
        var label = info.RepositoryId + " / " + selected.Variant.Quantization;
        transfer = "ダウンロード・検証中  " + label;
        Notify(nameof(TransferStatus), nameof(IsDownloading), nameof(CanDownload));
        try
        {
            var api = await connect(request.Token);
            var saved = await api.DownloadAsync(info.RepositoryId, new(info.Commit, selected.Variant.Id, info.License), request.Token);
            transfer = label + "\n保存先  " + saved.Directory;
            await RefreshInstalledAsync();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { transfer = label + " の転送をキャンセルしました。"; }
        catch (Exception ex) { transfer = Error(ex); }
        finally { download = null; Notify(nameof(TransferStatus), nameof(IsDownloading), nameof(CanDownload)); }
    }

    public void CancelDownload() => download?.Cancel();

    private static string Error(Exception ex) => ex switch
    {
        LocalApiException local => local.Message,
        LocalHostDiscoveryException => "Local Host に接続できません。Host を起動して再試行してください。",
        _ => "通信に失敗しました。接続を確認して再試行してください。"
    };
    private void Notify(params string[] names)
    {
        if (!disposed)
            foreach (var name in names) PropertyChanged?.Invoke(this, new(name));
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        search?.Cancel();
        detail?.Cancel();
        download?.Cancel();
    }
}
