using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;

namespace AiOrchestration.Presentation;

public sealed class RoleModelOption(string id, string label, string detail, bool available = true) : INotifyPropertyChanged
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public string Detail { get; private set; } = detail;
    public string CompactLabel => Id == RoleModelsV1.Default ? $"既定 · {Detail}" : Label;
    public bool Available { get; } = available;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void UpdateDetail(string value)
    {
        if (Detail == value) return;
        Detail = value;
        PropertyChanged?.Invoke(this, new(nameof(Detail)));
        PropertyChanged?.Invoke(this, new(nameof(CompactLabel)));
    }
}

public sealed class RoleModelsViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Func<CancellationToken, Task<IRoleModelClient>> connect;
    private readonly string? chatId, chatTitle;
    private readonly CurrentModelViewModel? status;
    private readonly bool chatOnly;
    private const string Unknown = "モデル名未確認";
    private static RoleModelOption DefaultOption() => new(RoleModelsV1.Default, "既定の設定", Unknown);
    private readonly RoleModelOption singleDefault = DefaultOption();
    private readonly RoleModelOption plannerDefault = DefaultOption(), workerDefault = DefaultOption(),
        criticDefault = DefaultOption(), judgeDefault = DefaultOption();

    public RoleModelsViewModel(Func<CancellationToken, Task<IRoleModelClient>> connect,
        string? chatId = null, string? chatTitle = null, CurrentModelViewModel? status = null,
        bool chatOnly = false)
    {
        if (chatOnly && string.IsNullOrWhiteSpace(chatId))
            throw new ArgumentException("Inline edits require a chat.", nameof(chatId));
        this.chatOnly = chatOnly;
        this.connect = connect;
        this.chatId = chatId;
        this.chatTitle = chatTitle;
        this.status = status;
        if (status != null) status.PropertyChanged += OnStatusChanged;
    }

    private readonly CancellationTokenSource lifetime = new();
    private RoleModelSettingsV1? saved;
    private bool disposed;
    private bool useGlobal;
    private bool webSearch;
    private bool useRoleModels = true;
    private bool usePlanner = true, useCritic = true, useJudge = true;
    private RoleModelOption? planner, worker, critic, judge, singleModel;

    public event PropertyChangedEventHandler? PropertyChanged;
    public bool IsChat => chatId != null;
    public string ChatTitle => string.IsNullOrWhiteSpace(chatTitle) ? chatId ?? "" : chatTitle;
    public string DialogTitle => IsChat ? "このチャットのAI設定" : "共通のエージェントと役割別モデル";
    public bool CanChangeScope => !chatOnly && IsChat && CanReload && saved?.GlobalModels != null;
    private RoleModelsV1? Preview => UseGlobal ? saved?.GlobalModels : null;
    public bool UseGlobal
    {
        get => useGlobal;
        set
        {
            if (!CanChangeScope || useGlobal == value) return;
            useGlobal = value;
            NotifySelections();
            NotifyAvailability();
        }
    }

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(CurrentModelViewModel.DefaultModels)) UpdateDefaultNames();
    }

    // Keep option instances stable so a status update never triggers a two-way selection change.
    private void UpdateDefaultNames()
    {
        var names = status?.DefaultModels;
        var roles = new (string Role, bool Used, string? File, RoleModelOption Option)[]
        {
            ("Planner", UsePlanner, names?.Planner, plannerDefault),
            ("Worker", true, names?.Worker, workerDefault),
            ("Critic", UseCritic, names?.Critic, criticDefault),
            ("Judge", UseJudge, names?.Judge, judgeDefault)
        };
        foreach (var role in roles)
            role.Option.UpdateDetail(role.Used ? role.File ?? Unknown : "この役割は省略されます");

        var groups = roles.Where(r => r.Used).GroupBy(r => r.File).ToArray();
        singleDefault.UpdateDetail(groups.Length == 1 ? groups[0].Key ?? Unknown :
            string.Join(Environment.NewLine, groups.Select(group =>
                $"{string.Join("・", group.Select(r => r.Role))}　{group.Key ?? Unknown}")));
    }

    private RoleModelOption? PreviewChoice(string? id, RoleModelOption? draft, RoleModelOption defaultOption)
    {
        if ((id ?? draft?.Id) == RoleModelsV1.Default) return defaultOption;
        return id == null ? draft : Choices.FirstOrDefault(item => item.Id == id);
    }

    public IReadOnlyList<RoleModelOption> Choices { get; private set; } = [];
    public IReadOnlyList<RoleModelOption> PlannerChoices { get; private set; } = [];
    public IReadOnlyList<RoleModelOption> WorkerChoices { get; private set; } = [];
    public IReadOnlyList<RoleModelOption> CriticChoices { get; private set; } = [];
    public IReadOnlyList<RoleModelOption> JudgeChoices { get; private set; } = [];
    public RoleModelOption? SingleModel
    {
        get => PreviewChoice(Preview?.SingleModel, singleModel, singleDefault);
        set => Select(ref singleModel, value, nameof(SingleModel));
    }
    public RoleModelOption? Planner { get => PreviewChoice(Preview?.Planner, planner, plannerDefault); set => Select(ref planner, value, nameof(Planner)); }
    public RoleModelOption? Worker { get => PreviewChoice(Preview?.Worker, worker, workerDefault); set => Select(ref worker, value, nameof(Worker)); }
    public RoleModelOption? Critic { get => PreviewChoice(Preview?.Critic, critic, criticDefault); set => Select(ref critic, value, nameof(Critic)); }
    public RoleModelOption? Judge { get => PreviewChoice(Preview?.Judge, judge, judgeDefault); set => Select(ref judge, value, nameof(Judge)); }
    public string Message { get; private set; } = "";
    public bool Busy { get; private set; }
    public bool CanReload => !Busy && !disposed;
    public bool CanEdit => CanReload && saved != null && !UseGlobal;
    public bool CanSearchWeb => CanEdit && saved!.SupportsWebSearch;
    public bool WebSearch
    {
        get => Preview?.WebSearch ?? webSearch;
        set
        {
            if (!CanSearchWeb || webSearch == value) return;
            webSearch = value;
            Notify(nameof(WebSearch));
            Notify(nameof(CanSave));
        }
    }
    public bool CanToggle => CanEdit && saved!.SupportsToggle;
    public bool CanSelect => CanEdit && UseRoleModels;
    public bool ShowSingleModel => !UseRoleModels;
    public bool CanSelectSingle => CanEdit && ShowSingleModel && saved!.SupportsSingleModel;
    public bool CanChooseAgents => CanEdit && saved!.SupportsAgentSelection;
    public string AgentHint => saved is { SupportsAgentSelection: false }
        ? "役割の利用を選ぶにはローカルHostを更新してください。"
        : "チェックを外すと、次の依頼からそのAIの処理を省略します。回答生成と検証は必ず行います。";
    public bool CanSelectPlanner => CanSelect && UsePlanner;
    public bool UsePlanner { get => Preview?.UsePlanner ?? usePlanner; set => SetAgent(ref usePlanner, value, nameof(UsePlanner)); }
    public bool CanSelectCritic => CanSelect && UseCritic;
    public bool UseCritic { get => Preview?.UseCritic ?? useCritic; set => SetAgent(ref useCritic, value, nameof(UseCritic)); }
    public bool CanSelectJudge => CanSelect && UseJudge;
    public bool UseJudge { get => Preview?.UseJudge ?? useJudge; set => SetAgent(ref useJudge, value, nameof(UseJudge)); }

    private void SetAgent(ref bool field, bool value, string name)
    {
        if (!CanChooseAgents || field == value) return;
        field = value;
        Notify(name);
        NotifyPickers();
        Notify(nameof(CanSave));
    }

    public bool UseRoleModels
    {
        get => Preview?.Enabled ?? useRoleModels;
        set
        {
            if (!CanToggle || useRoleModels == value) return;
            useRoleModels = value;
            Notify(nameof(UseRoleModels));
            NotifyPickers();
            Notify(nameof(UsageHint));
            Notify(nameof(CanSave));
        }
    }
    public string UsageHint => saved is { SupportsToggle: false }
        ? "切り替えるにはローカルHostを更新してください。"
        : UseGlobal ? "共通設定を表示中です。個別に変更するには上のチェックを外してください。"
        : UseRoleModels
            ? IsChat ? "このチャットの次の依頼から適用します。" : "共通設定を使うチャットの次の依頼から適用します。"
            : saved is { SupportsSingleModel: false }
                ? "1つのモデルを指定するにはローカルHostを更新してください。"
                : "次の依頼から、有効なすべてのAIで選択したモデルを使います。役割別の選択は保持されます。";

    private ObservableCollection<UserAgentViewModel> agents = new();
    private ObservableCollection<UserAgentViewModel> commonAgents = new();
    public ObservableCollection<UserAgentViewModel> Agents => UseGlobal ? commonAgents : agents;
    public bool CanEditAgents => CanEdit && saved!.SupportsUserAgents;
    public bool CanAddAgent => CanEditAgents && agents.Count < UserAgentV1.Limit;
    public string AgentMessage => saved is { SupportsUserAgents: false }
        ? "自作エージェントを利用するにはHostとWorkerを更新してください。"
        : UseGlobal ? "" : UserAgentV1.Validate(Definitions) ?? (MissingAgentModel ? "利用する担当のモデルを選び直してください。" : "");
    private UserAgentV1[] Definitions => agents.Select(a => a.Definition).ToArray();
    private bool MissingAgentModel => UseRoleModels && agents.Any(a => a.Enabled && a.Model?.Available != true);

    public void AddAgent()
    {
        if (!CanAddAgent) return;
        agents.Add(new(this, new($"agent_{Guid.CreateVersion7():N}", "", "", RoleModelsV1.Default, true), false));
        AgentChanged();
    }

    internal void RemoveAgent(UserAgentViewModel agent)
    {
        if (CanEditAgents && agents.Remove(agent)) AgentChanged();
    }

    internal void AgentChanged()
    {
        Notify(nameof(AgentMessage));
        Notify(nameof(CanAddAgent));
        Notify(nameof(CanSave));
    }

    private static bool SameSettings(RoleModelsV1 left, RoleModelsV1 right) =>
        left with { UserAgents = null } == right with { UserAgents = null }
        && (left.UserAgents ?? []).SequenceEqual(right.UserAgents ?? []);

    public bool CanSave => CanReload && saved != null && (UseGlobal
        ? !saved.InheritsGlobal
        : Draft is { } draft && ((!chatOnly && saved.InheritsGlobal) || !SameSettings(draft, saved.Models)));

    private RoleModelsV1? Draft => Planner != null && Worker != null && Critic != null && Judge != null
        && !MissingAgentModel && UserAgentV1.Validate(Definitions) == null
        && SingleModel != null && (UseRoleModels
            ? Worker.Available && (!UsePlanner || Planner.Available) && (!UseCritic || Critic.Available) && (!UseJudge || Judge.Available)
            : SingleModel.Available)
        ? new(Planner.Id, Worker.Id, Critic.Id, Judge.Id)
        {
            WebSearch = WebSearch, Enabled = UseRoleModels, SingleModel = SingleModel.Id,
            UsePlanner = UsePlanner, UseCritic = UseCritic, UseJudge = UseJudge,
            UserAgents = agents.Count == 0 && saved?.Models.UserAgents == null ? null : Definitions
        } : null;

    private void Select(ref RoleModelOption? field, RoleModelOption? value, string property)
    {
        if (value?.Id == RoleModelsV1.Default) value = singleDefault;
        var allowed = property == nameof(SingleModel) ? CanSelectSingle : CanSelect;
        if (!allowed || field == value || value is not null && !Choices.Contains(value)) return;
        field = value;
        Notify(property);
        Notify(nameof(CanSave));
    }

    public void Reset()
    {
        if (!CanSelect) return;
        Planner = Worker = Critic = Judge = singleDefault;
        foreach (var agent in agents) agent.Reset();
    }

    public async Task ReloadAsync()
    {
        if (!CanReload) return;
        SetBusy(true, "保存済みモデルを確認しています…");
        try
        {
            using var deadline = RequestDeadline();
            var api = await connect(deadline.Token);
            var settings = chatId == null
                ? await api.ReadRoleModelsAsync(deadline.Token)
                : await api.ReadChatRoleModelsAsync(chatId, deadline.Token);
            if (IsChat && settings.GlobalModels == null) throw new NotSupportedException();
            var installed = await api.InstalledAsync(deadline.Token);
            if (disposed) return;

            var choices = new List<RoleModelOption> { singleDefault };
            foreach (var file in installed.Where(file => file.CanLoad))
                choices.Add(new(file.Id, file.FileName,
                    $"{file.Repository} · {file.Quantization} · {file.Bytes / 1073741824d:0.##} GiB · {file.Revision[..8]}"));
            var empty = choices.Count == 1;
            RoleModelOption Find(string id)
            {
                var option = choices.FirstOrDefault(item => item.Id == id);
                if (option != null) return option;
                var missing = new RoleModelOption(id, "見つからないモデル", "別のモデルか既定の設定を選んでください。", false);
                choices.Add(missing);
                return missing;
            }
            saved = settings;
            // In the chat header, inherited values seed an editable copy, never a global write.
            useGlobal = !chatOnly && IsChat && settings.InheritsGlobal;
            webSearch = settings.Models.WebSearch;
            useRoleModels = settings.Models.Enabled;
            usePlanner = settings.Models.UsePlanner;
            useCritic = settings.Models.UseCritic;
            useJudge = settings.Models.UseJudge;
            singleModel = Find(settings.Models.SingleModel);
            planner = Find(settings.Models.Planner);
            worker = Find(settings.Models.Worker);
            critic = Find(settings.Models.Critic);
            judge = Find(settings.Models.Judge);
            if (settings.GlobalModels is { } common)
            {
                Find(common.SingleModel);
                Find(common.Planner);
                Find(common.Worker);
                Find(common.Critic);
                Find(common.Judge);
            }
            foreach (var agent in (settings.Models.UserAgents ?? []).Concat(settings.GlobalModels?.UserAgents ?? []))
                Find(agent.Model);
            Choices = choices;
            UpdateDefaultNames();
            PlannerChoices = [plannerDefault, .. choices.Skip(1)];
            WorkerChoices = [workerDefault, .. choices.Skip(1)];
            CriticChoices = [criticDefault, .. choices.Skip(1)];
            JudgeChoices = [judgeDefault, .. choices.Skip(1)];
            agents = new((settings.Models.UserAgents ?? []).Select(a => new UserAgentViewModel(this, a, false)));
            commonAgents = new((settings.GlobalModels?.UserAgents ?? []).Select(a => new UserAgentViewModel(this, a, true)));
            Notify(nameof(Choices));
            Notify(nameof(PlannerChoices));
            Notify(nameof(WorkerChoices));
            Notify(nameof(CriticChoices));
            Notify(nameof(JudgeChoices));
            NotifySelections();
            Message = empty ? "「モデル検索」でGGUF本体を保存し、再読み込みしてください。" : "";
            if (chatOnly && (!settings.SupportsAgentSelection || !settings.SupportsToggle || !settings.SupportsSingleModel))
                Message = "すべての項目を編集するにはローカルHostを更新してください。";
        }
        catch (Exception) when (!disposed)
        {
            saved = null;
            Message = "設定を取得できません。更新版のローカルHostに接続し、再読み込みしてください。";
        }
        catch (Exception) when (disposed) { }
        finally { if (!disposed) SetBusy(false, Message); }
    }

    public async Task<bool> SaveAsync()
    {
        if (!CanSave) return false;
        var draft = UseGlobal ? null : Draft;
        var version = saved!.Version;
        SetBusy(true, "設定を保存しています…");
        try
        {
            using var deadline = RequestDeadline();
            var api = await connect(deadline.Token);
            var result = chatId == null
                ? await api.SaveRoleModelsAsync(version, draft!, deadline.Token)
                : await api.SaveChatRoleModelsAsync(chatId, version, new(UseGlobal, draft), deadline.Token);
            if (disposed) return false;
            saved = result;
            Message = "保存しました。次の依頼から反映されます。";
            return true;
        }
        catch (LocalApiException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            Message = ex.StatusCode == HttpStatusCode.PreconditionFailed
                ? "別の画面で設定が変更されました。再読み込みして選び直してください。"
                : "選択したモデルが利用できません。再読み込みして選び直してください。";
        }
        catch (Exception)
        {
            Message = "保存結果を確認できません。接続を確認して再読み込みしてください。";
        }
        finally { if (!disposed) SetBusy(false, Message); }
        return false;
    }

    private CancellationTokenSource RequestDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        return deadline;
    }

    private void SetBusy(bool value, string message)
    {
        Busy = value;
        Message = message;
        Notify(nameof(Busy));
        Notify(nameof(Message));
        NotifyAvailability();
    }

    private void NotifySelections()
    {
        foreach (var name in new[] { nameof(Agents), nameof(UseGlobal), nameof(AgentHint), nameof(UsePlanner), nameof(UseCritic),
            nameof(WebSearch), nameof(UseJudge), nameof(UseRoleModels), nameof(UsageHint), nameof(SingleModel), nameof(Planner), nameof(Worker),
            nameof(Critic), nameof(Judge) }) Notify(name);
    }

    private void NotifyAvailability()
    {
        Notify(nameof(CanChangeScope));
        Notify(nameof(CanReload));
        Notify(nameof(CanEdit));
        Notify(nameof(CanToggle));
        Notify(nameof(CanSearchWeb));
        Notify(nameof(CanChooseAgents));
        NotifyPickers();
        Notify(nameof(CanSave));
    }

    private void NotifyPickers()
    {
        UpdateDefaultNames();
        foreach (var agent in Agents) agent.Refresh();
        AgentChanged();
        Notify(nameof(ShowSingleModel));
        Notify(nameof(CanSelectSingle));
        Notify(nameof(CanSelect));
        Notify(nameof(CanSelectPlanner));
        Notify(nameof(CanSelectCritic));
        Notify(nameof(CanSelectJudge));
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (status != null) status.PropertyChanged -= OnStatusChanged;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
