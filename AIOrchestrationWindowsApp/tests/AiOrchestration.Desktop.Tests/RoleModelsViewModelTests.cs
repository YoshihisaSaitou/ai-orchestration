using System.Net;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Presentation;

namespace AiOrchestration.Desktop.Tests;

public sealed class RoleModelsViewModelTests
{
    [Fact]
    public async Task WebSearchDefaultsOffAndCanBeOverriddenWithoutChangingGlobalSettings()
    {
        var client = new Client();
        using var global = client.Editor();
        await global.ReloadAsync();
        global.WebSearch = true;
        Assert.False(global.WebSearch);
        client.Settings = client.Settings with { SupportsWebSearch = true };
        await global.ReloadAsync();
        global.WebSearch = true;
        Assert.True(await global.SaveAsync());
        Assert.True(client.Settings.Models.WebSearch);
        client.Settings = client.Settings with { SupportsWebSearch = true };
        using var chat = client.ChatEditor();
        await chat.ReloadAsync();
        Assert.True(chat.WebSearch);
        Assert.False(chat.CanSearchWeb);
        chat.UseGlobal = false;
        chat.WebSearch = false;
        Assert.True(await chat.SaveAsync());
        Assert.False(client.Chat!.Models.WebSearch);
        Assert.True(client.Settings.Models.WebSearch);
        chat.UseGlobal = true;
        Assert.True(chat.WebSearch);
    }

    [Fact]
    public async Task UserAgentsCanBeManagedInheritedAndIndependentlyToggled()
    {
        var client = new Client();
        client.Settings = client.Settings with { SupportsUserAgents = true };
        using var vm = client.Editor();
        await vm.ReloadAsync();
        vm.AddAgent();
        Assert.False(vm.CanSave);
        var first = vm.Agents.Single();
        first.Name = "校正";
        first.Instructions = "表現を確認";
        first.Model = first.Choices[1];
        Assert.True(vm.CanSave);
        vm.AddAgent();
        var second = vm.Agents.Last();
        second.Name = first.Name;
        second.Instructions = "読者の視点";
        Assert.False(vm.CanSave);
        second.Name = "読者";
        Assert.True(await vm.SaveAsync());
        Assert.False(vm.CanSave);
        Assert.Equal(Model.Id, client.Settings.Models.UserAgents![0].Model);

        client.Settings = client.Settings with { SupportsUserAgents = true };
        using var chat = client.ChatEditor();
        await chat.ReloadAsync();
        Assert.True(chat.UseGlobal);
        Assert.False(chat.Agents[0].CanEdit);
        chat.UseGlobal = false;
        chat.Agents[0].Name = "編集者";
        chat.Agents[1].Enabled = false;
        chat.UseRoleModels = false;
        Assert.False(chat.Agents[0].CanSelect);
        chat.UseGlobal = true;
        Assert.Equal("校正", chat.Agents[0].Name);
        chat.UseGlobal = false;
        Assert.Equal("編集者", chat.Agents[0].Name);
        Assert.True(await chat.SaveAsync());
        Assert.Equal("default", Assert.Single(client.Chat!.Models.ForExecution().UserAgents!).Model);
        Assert.Equal(Model.Id, client.Chat.Models.UserAgents![0].Model);
        Assert.True(client.Settings.Models.UserAgents![1].Enabled);

        client.Chat = client.Chat with { SupportsUserAgents = true };
        using var inline = new RoleModelsViewModel(_ => Task.FromResult<IRoleModelClient>(client), "cht_one", chatOnly: true);
        await inline.ReloadAsync();
        Assert.False(inline.CanSave);
        inline.UseRoleModels = true;
        inline.Agents[1].Enabled = true;
        inline.Agents[1].Model = inline.WorkerChoices[1];
        Assert.True(inline.CanSave);
        Assert.True(await inline.SaveAsync());
        Assert.All(client.Chat.Models.UserAgents!, a => Assert.Equal(Model.Id, a.Model));

        await vm.ReloadAsync();
        vm.AddAgent();
        vm.AddAgent();
        vm.AddAgent();
        Assert.Equal(4, vm.Agents.Count);
        Assert.False(vm.CanAddAgent);
        while (vm.Agents.Count > 0) vm.Agents[0].Remove();
        Assert.True(await vm.SaveAsync());
        Assert.Empty(client.Settings.Models.UserAgents!);
    }

    private static readonly InstalledModelV1 Model = new(new('a', 64), "test/main", new('c', 40), "main.gguf", "Q4", 1000000000);

    private sealed class Client : IRoleModelClient
    {
        public InstalledModelV1[] Files = [Model, Model with { CanLoad = false, Id = new('b', 64) }];
        public RoleModelSettingsV1 Settings = new(0, RoleModelsV1.Defaults, true, true, SupportsSingleModel: true);
        public TaskCompletionSource? Delay;
        public int Writes;
        public Task<InstalledModelV1[]> InstalledAsync(CancellationToken token) => Task.FromResult(Files);
        public Task<RoleModelSettingsV1> ReadRoleModelsAsync(CancellationToken token) => Task.FromResult(Settings);
        public async Task<RoleModelSettingsV1> SaveRoleModelsAsync(long version, RoleModelsV1 models, CancellationToken token)
        {
            Writes++;
            if (Delay != null) await Delay.Task.WaitAsync(token);
            if (version != Settings.Version)
                throw new LocalApiException(HttpStatusCode.PreconditionFailed, new("version", "stale", false, "test", new Dictionary<string, object?>()));
            return Settings = new(version + 1, models, true, true, SupportsSingleModel: true);
        }
        public RoleModelSettingsV1? Chat;
        public Task<RoleModelSettingsV1> ReadChatRoleModelsAsync(string chatId, CancellationToken token)
        {
            Assert.Equal("cht_one", chatId);
            return Task.FromResult(Chat ?? Settings with { InheritsGlobal = true, GlobalModels = Settings.Models });
        }
        public Task<RoleModelSettingsV1> SaveChatRoleModelsAsync(string chatId, long version, ChatRoleModelUpdateV1 update, CancellationToken token)
        {
            Assert.Equal("cht_one", chatId);
            Assert.Equal(Chat?.Version ?? Settings.Version, version);
            return Task.FromResult(Chat = new(version + 1, update.Models ?? Settings.Models, true, true, update.InheritGlobal, Settings.Models, SupportsSingleModel: true));
        }
        public RoleModelsViewModel ChatEditor() => new(_ => Task.FromResult<IRoleModelClient>(this), "cht_one", "テスト");
        public RoleModelsViewModel Editor() => new(_ => Task.FromResult<IRoleModelClient>(this));
    }

    [Fact]
    public async Task DefaultsAreLiveAndScopedWithoutChangingDraftOrSaveState()
    {
        var api = new Client();
        var snapshot = new RuntimeStatusV1("loaded", [new("temporary", "temporary.gguf")]);
        var monitor = new CurrentModelViewModel(_ => Task.FromResult(snapshot));
        using var editor = new RoleModelsViewModel(_ => Task.FromResult<IRoleModelClient>(api),
            "cht_one", "テスト", monitor);
        await monitor.RefreshAsync(default);
        await editor.ReloadAsync();
        Assert.True(editor.UseGlobal);
        var initial = editor.Worker!;
        Assert.Equal("モデル名未確認", initial.Detail);
        snapshot = snapshot with { DefaultModels = new("plan.gguf", "write.gguf", "check.gguf", "judge.gguf") };
        await monitor.RefreshAsync(default);
        Assert.Same(initial, editor.Worker);
        Assert.Equal("write.gguf", initial.Detail);
        Assert.Equal("plan.gguf", editor.Planner!.Detail);
        Assert.Equal("check.gguf", editor.Critic!.Detail);
        Assert.Equal("judge.gguf", editor.Judge!.Detail);
        Assert.False(editor.CanSave);
        editor.UseGlobal = false;
        editor.Worker = editor.WorkerChoices[1];
        editor.UseJudge = false;
        Assert.DoesNotContain("judge.gguf", editor.Judge.Detail);
        editor.UseGlobal = true;
        Assert.Equal("write.gguf", editor.Worker!.Detail);
        Assert.Equal("judge.gguf", editor.Judge!.Detail);
        editor.UseGlobal = false;
        Assert.Equal(Model.Id, editor.Worker!.Id);
        Assert.True(editor.CanSave);

        snapshot = snapshot with { DefaultModels = null };
        await monitor.RefreshAsync(default);
        Assert.Equal("モデル名未確認", editor.Planner!.Detail);
        Assert.Equal(Model.FileName, editor.Worker!.Label);
        editor.Reset();
        Assert.Equal("モデル名未確認", editor.Worker!.Detail);
        snapshot = snapshot with { DefaultModels = new(null, "restored.gguf", null, null) };
        await monitor.RefreshAsync(default);
        Assert.Equal("restored.gguf", editor.Worker.Detail);
        Assert.True(await editor.SaveAsync());
        Assert.Equal(RoleModelsV1.Default, api.Chat!.Models.Worker);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task SingleDefaultGroupsOnlyEnabledRolesAndDoesNotPinAFile()
    {
        var api = new Client();
        var names = new DefaultModelNamesV1("plan.gguf", "base.gguf", "base.gguf", null);
        var monitor = new CurrentModelViewModel(_ =>
            Task.FromResult(new RuntimeStatusV1("loaded", [], DefaultModels: names)));
        await monitor.RefreshAsync(default);
        using var editor = new RoleModelsViewModel(_ => Task.FromResult<IRoleModelClient>(api), status: monitor);
        await editor.ReloadAsync();
        Assert.False(editor.CanSave);
        editor.UseRoleModels = false;
        var selected = editor.SingleModel!;
        Assert.Contains("Planner　plan.gguf", selected.Detail);
        Assert.Contains("Worker・Critic　base.gguf", selected.Detail);
        Assert.Contains("Judge　モデル名未確認", selected.Detail);
        editor.UseJudge = editor.UsePlanner = false;
        Assert.Equal("base.gguf", selected.Detail);
        editor.UsePlanner = true;
        Assert.Contains("plan.gguf", selected.Detail);
        names = new("new.gguf", "new.gguf", "new.gguf", "hidden.gguf");
        await monitor.RefreshAsync(default);
        Assert.Same(selected, editor.SingleModel);
        Assert.Equal("new.gguf", selected.Detail);
        Assert.True(await editor.SaveAsync());
        Assert.Equal(RoleModelsV1.Default, api.Settings.Models.SingleModel);
        Assert.False(editor.CanSave);
        editor.Dispose();
        names = new(null, null, null, null);
        await monitor.RefreshAsync(default);
        Assert.Equal("new.gguf", selected.Detail);
    }

    [Fact]
    public async Task SingleModelAndPerRoleSelectionsAreIndependentAcrossChatScopes()
    {
        var api = new Client();
        using var editor = api.Editor();
        await editor.ReloadAsync();
        editor.Planner = editor.Choices[1];
        editor.UseRoleModels = false;
        Assert.True(editor.ShowSingleModel && editor.CanSelectSingle);
        Assert.False(editor.CanSelect);
        editor.SingleModel = editor.Choices[1];
        editor.UseCritic = false;
        Assert.True(await editor.SaveAsync());
        Assert.Equal(Model.Id, api.Settings.Models.SingleModel);
        Assert.Equal(RoleModelsV1.Default, api.Settings.Models.Worker);
        using var chat = api.ChatEditor();
        await chat.ReloadAsync();
        Assert.True(chat.UseGlobal && chat.ShowSingleModel);
        Assert.False(chat.CanSelectSingle);
        Assert.Equal(Model.Id, chat.SingleModel!.Id);
        chat.UseGlobal = false;
        chat.SingleModel = chat.Choices[0];
        chat.UseGlobal = true;
        Assert.Equal(Model.Id, chat.SingleModel.Id);
        chat.UseGlobal = false;
        Assert.Equal(RoleModelsV1.Default, chat.SingleModel.Id);
        Assert.True(await chat.SaveAsync());
        Assert.Equal(RoleModelsV1.Default, api.Chat!.Models.SingleModel);
        Assert.Equal(Model.Id, api.Settings.Models.SingleModel);
        editor.UseRoleModels = true;
        Assert.False(editor.CanSelectSingle || editor.ShowSingleModel);
        Assert.Equal(Model.Id, editor.Planner!.Id);
        Assert.True(await editor.SaveAsync());
        await editor.ReloadAsync();
        editor.UseRoleModels = false;
        Assert.Equal(Model.Id, editor.SingleModel!.Id);
        editor.SingleModel = editor.Choices[0];
        await editor.ReloadAsync();
        Assert.Equal(Model.Id, editor.SingleModel!.Id);
        Assert.True(editor.UseRoleModels);
    }

    [Fact]
    public async Task MissingSingleModelRequiresReselectionOnlyWhenActiveAndOldHostIsReadOnlyForSingle()
    {
        var api = new Client { Files = [], Settings = new(1, RoleModelsV1.Defaults with
            { SingleModel = Model.Id }, true, true, SupportsSingleModel: true) };
        using var editor = api.Editor();
        await editor.ReloadAsync();
        editor.UseRoleModels = false;
        Assert.False(editor.CanSave);
        editor.SingleModel = editor.Choices[0];
        Assert.True(await editor.SaveAsync());
        api.Settings = api.Settings with { SupportsSingleModel = false };
        await editor.ReloadAsync();
        Assert.False(editor.CanSelectSingle);
        Assert.Contains("Host", editor.UsageHint);
    }

    [Fact]
    public async Task ChatPreviewRetainsDraftAndWritesOnlyToTheOriginalChat()
    {
        var api = new Client();
        using var editor = api.ChatEditor();
        await editor.ReloadAsync();
        Assert.True(editor.UseGlobal);
        Assert.False(editor.CanEdit || editor.CanChooseAgents || editor.CanSave);
        editor.UseGlobal = false;
        Assert.True(editor.CanSave);
        editor.UseJudge = false;
        editor.Worker = editor.Choices[1];
        editor.UseGlobal = true;
        Assert.True(editor.UseJudge);
        Assert.Equal("default", editor.Worker!.Id);
        Assert.False(editor.CanSave);
        editor.UseGlobal = false;
        Assert.Equal(Model.Id, editor.Worker!.Id);
        Assert.False(editor.UseJudge);
        Assert.True(await editor.SaveAsync());
        using var reopened = api.ChatEditor();
        await reopened.ReloadAsync();
        Assert.False(reopened.UseGlobal || reopened.UseJudge || reopened.CanSave);
        Assert.Equal(Model.Id, reopened.Worker!.Id);
        reopened.UseGlobal = true;
        await reopened.ReloadAsync();
        Assert.False(reopened.UseGlobal);
        reopened.UseGlobal = true;
        Assert.True(await reopened.SaveAsync());
        Assert.True(api.Chat!.InheritsGlobal);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task AgentChoicesAreIndependentOfAssignmentsAndOnlySavedExplicitly()
    {
        var api = new Client();
        using var editor = api.Editor();
        await editor.ReloadAsync();
        editor.Planner = editor.Choices[1];
        editor.UsePlanner = false;
        Assert.False(editor.CanSelectPlanner);
        Assert.True(editor.CanSelectCritic && editor.CanSelectJudge && editor.CanSelect);
        editor.UseRoleModels = false;
        editor.UseJudge = false;
        Assert.True(editor.CanSave);
        Assert.True(await editor.SaveAsync());
        using var reopened = api.Editor();
        await reopened.ReloadAsync();
        Assert.False(reopened.UsePlanner || reopened.UseJudge || reopened.UseRoleModels);
        Assert.True(reopened.UseCritic);
        Assert.Equal(Model.Id, reopened.Planner!.Id);
        reopened.UseCritic = false;
        await reopened.ReloadAsync();
        Assert.True(reopened.UseCritic);
        reopened.UseRoleModels = true;
        reopened.UsePlanner = true;
        Assert.True(reopened.CanSelectPlanner);
        Assert.False(reopened.CanSelectJudge);
        api.Settings = api.Settings with { SupportsAgentSelection = false };
        await reopened.ReloadAsync();
        reopened.UsePlanner = true;
        Assert.False(reopened.CanChooseAgents || reopened.UsePlanner || reopened.CanSave);
    }

    [Fact]
    public async Task EditsFourRolesRestoresSelectionAndResetsOnlyOnSave()
    {
        var api = new Client();
        using var editor = api.Editor();
        Assert.False(editor.CanSave);
        await editor.ReloadAsync();
        Assert.Equal(2, editor.Choices.Count);
        Assert.False(editor.CanSave);
        editor.Planner = editor.Judge = editor.Choices[1];
        Assert.True(editor.CanSave);
        Assert.True(await editor.SaveAsync());
        Assert.Equal(new RoleModelsV1(Model.Id, "default", "default", Model.Id), api.Settings.Models);
        using var reopened = api.Editor();
        await reopened.ReloadAsync();
        Assert.Equal(Model.Id, reopened.Judge!.Id);
        reopened.Worker = reopened.Critic = reopened.Judge;
        Assert.True(await reopened.SaveAsync());
        Assert.Equal(Model.Id, api.Settings.Models.Critic);
        Assert.Equal(Model.Id, api.Settings.Models.Worker);
        reopened.Reset();
        Assert.Equal(2, api.Writes);
        Assert.True(await reopened.SaveAsync());
        Assert.Equal(RoleModelsV1.Defaults, api.Settings.Models);
    }

    [Fact]
    public async Task TogglePreservesAssignmentsAcrossCancelSaveReloadAndReactivation()
    {
        var selected = new RoleModelsV1(Model.Id, Model.Id, Model.Id, Model.Id);
        var api = new Client { Settings = new(1, selected, true) };
        using (var cancelled = api.Editor())
        {
            await cancelled.ReloadAsync();
            cancelled.UseRoleModels = false;
            Assert.True(cancelled.CanSave);
            Assert.False(cancelled.CanSelect);
            Assert.True(cancelled.CanToggle);
        }
        Assert.Equal(0, api.Writes);
        using var editor = api.Editor();
        await editor.ReloadAsync();
        Assert.True(editor.UseRoleModels);
        editor.UseRoleModels = false;
        editor.Reset();
        editor.Planner = editor.Choices[0];
        Assert.True(await editor.SaveAsync());
        Assert.Equal(selected with { Enabled = false }, api.Settings.Models);
        Assert.False(editor.CanSave);
        using var reopened = api.Editor();
        await reopened.ReloadAsync();
        Assert.False(reopened.UseRoleModels);
        Assert.Equal(Model.Id, reopened.Planner?.Id);
        reopened.UseRoleModels = true;
        Assert.True(reopened.CanSelect);
        Assert.True(await reopened.SaveAsync());
        Assert.Equal(selected, api.Settings.Models);
    }

    [Fact]
    public async Task MissingFileDoesNotPreventDisablingButPreventsReactivation()
    {
        var api = new Client { Files = [], Settings = new(1, RoleModelsV1.Defaults with { Judge = Model.Id }, true) };
        using var editor = api.Editor();
        await editor.ReloadAsync();
        editor.UseRoleModels = false;
        Assert.True(await editor.SaveAsync());
        await editor.ReloadAsync();
        editor.UseRoleModels = true;
        Assert.False(editor.CanSave);
        editor.Reset();
        Assert.True(await editor.SaveAsync());
    }

    [Fact]
    public async Task LegacyHostCannotSilentlyIgnoreTheToggle()
    {
        var api = new Client { Settings = new(0, RoleModelsV1.Defaults) };
        using var editor = api.Editor();
        await editor.ReloadAsync();
        Assert.False(editor.CanToggle);
        Assert.Contains("更新", editor.UsageHint);
        editor.UseRoleModels = false;
        Assert.True(editor.UseRoleModels);
        Assert.False(editor.CanSave);
        Assert.True(editor.CanSelect);
    }

    [Fact]
    public async Task LostFileAndConcurrentWriteAreNeverSilentlyReplaced()
    {
        var api = new Client { Files = [], Settings = new(1, RoleModelsV1.Defaults with { Worker = Model.Id }) };
        using var editor = api.Editor();
        await editor.ReloadAsync();
        Assert.False(editor.Worker!.Available);
        Assert.Contains("モデル検索", editor.Message);
        Assert.False(editor.CanSave);
        editor.Reset();
        api.Settings = api.Settings with { Version = 2 };
        Assert.False(await editor.SaveAsync());
        Assert.Contains("再読み込み", editor.Message);
        Assert.Equal(Model.Id, api.Settings.Models.Worker);
        await editor.ReloadAsync();
        Assert.False(editor.CanSave);
    }

    [Fact]
    public async Task ClosingDuringSaveCancelsAndPreventsDoubleSubmit()
    {
        var api = new Client { Delay = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var editor = api.Editor();
        await editor.ReloadAsync();
        editor.Worker = editor.Choices[1];
        var pending = editor.SaveAsync();
        Assert.False(editor.CanEdit);
        Assert.False(await editor.SaveAsync());
        editor.Dispose();
        Assert.False(await pending);
        Assert.Equal(1, api.Writes);
        Assert.Equal(0, api.Settings.Version);
    }
}
