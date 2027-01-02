using System.ComponentModel;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Presentation;

public sealed class ChatRoleSummaryViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Func<CancellationToken, Task<IRoleModelClient>> connect;
    private readonly CurrentModelViewModel? status;
    private RoleModelsV1? effective;
    private InstalledModelV1[] installed = [];

    public ChatRoleSummaryViewModel(Func<CancellationToken, Task<IRoleModelClient>> connect,
        CurrentModelViewModel? status = null)
    {
        this.connect = connect;
        this.status = status;
        if (status != null) status.PropertyChanged += OnStatusChanged;
    }

    private CancellationTokenSource? pending;
    private bool disposed;

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Heading { get; private set; } = "";
    public string Details { get; private set; } = "";

    private bool webSearch;
    public bool CanSearchWeb { get; private set; }
    public bool WebSearch
    {
        get => webSearch;
        set
        {
            if (!CanSearchWeb || value == webSearch) return;
            webSearch = value;
            PropertyChanged?.Invoke(this, new(nameof(WebSearch)));
        }
    }

    public bool SearchEnabledFor(string chatId) => !disposed && selectedChatId == chatId && WebSearch;

    private void ApplyWebSearch(RoleModelSettingsV1? settings)
    {
        CanSearchWeb = settings?.SupportsWebSearch == true;
        webSearch = CanSearchWeb && settings!.Models.WebSearch;
        PropertyChanged?.Invoke(this, new(nameof(CanSearchWeb)));
        PropertyChanged?.Invoke(this, new(nameof(WebSearch)));
    }

    private string selectedChatId = "";
    public RoleModelsViewModel? Editor { get; private set; }
    public bool IsEditing => Editor != null;
    public bool ShowSummary => !IsEditing;
    public bool CanEditChat => !IsEditing && selectedChatId.Length != 0;

    public async Task BeginEditAsync()
    {
        if (disposed || !CanEditChat) return;
        var editor = new RoleModelsViewModel(connect, selectedChatId, status: status, chatOnly: true);
        SetEditor(editor);
        await editor.ReloadAsync();
    }

    public async Task<bool> SaveEditAsync()
    {
        var editor = Editor;
        if (editor == null || !await editor.SaveAsync() || Editor != editor) return false;
        SetEditor(null);
        await RefreshAsync(selectedChatId);
        return true;
    }

    public void CancelEdit()
    {
        if (Editor is { Busy: false }) SetEditor(null);
    }

    private void SetEditor(RoleModelsViewModel? editor)
    {
        var previous = Editor;
        Editor = editor;
        previous?.Dispose();
        PropertyChanged?.Invoke(this, new(nameof(Editor)));
        PropertyChanged?.Invoke(this, new(nameof(IsEditing)));
        PropertyChanged?.Invoke(this, new(nameof(ShowSummary)));
        PropertyChanged?.Invoke(this, new(nameof(CanEditChat)));
    }

    // Called on the window dispatcher. Each read owns its deadline until it unwinds.
    public async Task RefreshAsync(string chatId)
    {
        if (disposed) return;
        if (selectedChatId != chatId)
        {
            selectedChatId = chatId;
            SetEditor(null);
        }
        CancelPending();
        ApplyWebSearch(null);
        effective = null;
        installed = [];
        if (string.IsNullOrEmpty(chatId))
        {
            Show("", "");
            return;
        }

        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        pending = request;
        Show("次回のAI　読み込み中…", "");
        try
        {
            var api = await connect(request.Token);
            request.Token.ThrowIfCancellationRequested();
            var settings = await api.ReadChatRoleModelsAsync(chatId, request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (settings.GlobalModels is null) throw new NotSupportedException();

            var models = settings.Models.ForExecution(includeDisabled: true);
            InstalledModelV1[] files = Roles(models).Any(r => r.Used && r.Model != RoleModelsV1.Default)
                ? await api.InstalledAsync(request.Token) : [];
            request.Token.ThrowIfCancellationRequested();
            if (pending != request) return;

            var scope = settings.InheritsGlobal ? "共通設定" : "個別設定";
            var mode = models.Enabled ? "役割別モデル" : "単一モデル";
            ApplyWebSearch(settings);
            effective = models;
            installed = files;
            Show($"次回のAI　{scope} · {mode}", Describe(models));
        }
        catch (NotSupportedException)
        {
            if (pending == request) Show("次回のAI　取得できません", "Local Host を更新してください。");
        }
        catch (Exception)
        {
            if (pending == request) Show("次回のAI　取得できません", "接続を確認して右の更新ボタンで再試行してください。");
        }
        finally
        {
            if (pending == request) pending = null;
        }
    }

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(CurrentModelViewModel.DefaultModels) || effective == null) return;
        var details = Describe(effective);
        if (Details == details) return;
        Details = details;
        PropertyChanged?.Invoke(this, new(nameof(Details)));
    }

    private (string Name, bool Used, string Model, string? DefaultFile)[] Roles(RoleModelsV1 models)
    {
        var defaults = status?.DefaultModels;
        return [
            ("Planner", models.UsePlanner, models.Planner, defaults?.Planner),
            .. (models.UserAgents ?? []).Select(a => ($"自作・{a.Name}", a.Enabled, a.Model, defaults?.Worker)),
            ("Worker", true, models.Worker, defaults?.Worker),
            ("Critic", models.UseCritic, models.Critic, defaults?.Critic),
            ("Judge", models.UseJudge, models.Judge, defaults?.Judge)
        ];
    }

    private string Describe(RoleModelsV1 models)
    {
        var roles = Roles(models);
        var lines = roles.Where(r => r.Used)
            .GroupBy(r => (r.Model, DefaultFile: r.Model == RoleModelsV1.Default ? r.DefaultFile : null))
            .Select(group => $"{string.Join("・", group.Select(r => r.Name))}　{ModelName(group.Key.Model, group.Key.DefaultFile)}")
            .ToList();
        var skipped = string.Join("・", roles.Where(r => !r.Used).Select(r => r.Name));
        lines.Add("Verifier（モデル不使用）" + (skipped.Length == 0 ? "" : $"　省略　{skipped}"));
        return string.Join(Environment.NewLine, lines);
    }

    private string ModelName(string id, string? defaultFile)
    {
        if (id == RoleModelsV1.Default)
            return defaultFile == null ? "既定（モデル名未確認）" : $"{defaultFile}（既定）";
        var file = installed.FirstOrDefault(f => f.CanLoad && f.Id == id);
        if (file is null) return "指定モデルが見つかりません";
        return installed.Any(f => f.CanLoad && f.Id != id && f.FileName == file.FileName)
            ? $"{file.FileName}（{file.Repository} · {file.Revision[..8]}）"
            : file.FileName;
    }

    private void Show(string heading, string details)
    {
        Heading = heading;
        Details = details;
        PropertyChanged?.Invoke(this, new(nameof(Heading)));
        PropertyChanged?.Invoke(this, new(nameof(Details)));
    }

    public void Dispose()
    {
        disposed = true;
        Editor?.Dispose();
        Editor = null;
        if (status != null) status.PropertyChanged -= OnStatusChanged;
        CancelPending();
    }

    private void CancelPending()
    {
        var previous = pending;
        pending = null;
        previous?.Cancel();
    }
}
