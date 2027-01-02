using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Presentation;

namespace AiOrchestration.Desktop.Tests;

public sealed class ChatRoleSummaryViewModelTests
{
    private static readonly InstalledModelV1 File = new(new('a', 64), "org/main", new('a', 40), "main.gguf", "Q4", 100);
    private static readonly InstalledModelV1 Other = File with { Id = new('b', 64), FileName = "other.gguf" };
    private static RoleModelSettingsV1 Settings(RoleModelsV1 models, bool shared = false) =>
        new(1, models, true, true, shared, RoleModelsV1.Defaults, true);

    private sealed class Client : IRoleModelClient
    {
        public Func<string, CancellationToken, Task<RoleModelSettingsV1>> Read = (_, _) =>
            Task.FromResult(Settings(RoleModelsV1.Defaults, true));
        public InstalledModelV1[] Files = [File, Other];
        public int CatalogReads;
        public int Writes;
        public TaskCompletionSource<RoleModelSettingsV1>? Saving;
        public Task<RoleModelSettingsV1> SaveChatRoleModelsAsync(string chatId, long version,
            ChatRoleModelUpdateV1 update, CancellationToken token)
        {
            Assert.Equal("a", chatId);
            Assert.Equal(1, version);
            Assert.False(update.InheritGlobal);
            Writes++;
            return Saving?.Task ?? throw new IOException();
        }
        public Task<RoleModelSettingsV1> ReadChatRoleModelsAsync(string chatId, CancellationToken token) =>
            Read(chatId, token);
        public Task<InstalledModelV1[]> InstalledAsync(CancellationToken token)
        {
            CatalogReads++;
            return Task.FromResult(Files);
        }
        public Task<RoleModelSettingsV1> ReadRoleModelsAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<RoleModelSettingsV1> SaveRoleModelsAsync(long version, RoleModelsV1 models, CancellationToken token) =>
            throw new NotSupportedException();
        public ChatRoleSummaryViewModel Create() => new(_ => Task.FromResult<IRoleModelClient>(this));
    }

    [Fact]
    public async Task WebSearchIsTemporaryAndLateSettingsCannotEnableAnotherChat()
    {
        var delayed = new TaskCompletionSource<RoleModelSettingsV1>();
        var on = Settings(RoleModelsV1.Defaults with { WebSearch = true }) with { SupportsWebSearch = true };
        var api = new Client { Read = (id, _) => id == "slow" ? delayed.Task : Task.FromResult(on) };
        using var summary = api.Create();
        await summary.RefreshAsync("a");
        Assert.True(summary.WebSearch);
        Assert.True(summary.SearchEnabledFor("a"));
        Assert.False(summary.SearchEnabledFor("b"));
        summary.WebSearch = false;
        Assert.False(summary.WebSearch);
        await summary.RefreshAsync("a");
        Assert.True(summary.WebSearch);
        var pending = summary.RefreshAsync("slow");
        Assert.False(summary.WebSearch);
        Assert.False(summary.CanSearchWeb);
        await summary.RefreshAsync("");
        delayed.SetResult(on);
        await pending;
        Assert.False(summary.WebSearch);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task InlineDraftDoesNotBreakInheritanceOrSurviveCancelAndNavigation()
    {
        var api = new Client();
        using var summary = api.Create();
        await summary.BeginEditAsync();
        Assert.Null(summary.Editor);
        await summary.RefreshAsync("a");
        await summary.BeginEditAsync();
        var draft = summary.Editor!;
        Assert.True(draft.CanEdit);
        Assert.False(draft.CanChangeScope || draft.CanSave);
        draft.UseGlobal = true;
        Assert.False(draft.UseGlobal);
        draft.UsePlanner = false;
        draft.Worker = draft.WorkerChoices[1];
        await summary.BeginEditAsync();
        Assert.Same(draft, summary.Editor);
        Assert.True(draft.CanSave);
        summary.CancelEdit();
        Assert.Null(summary.Editor);
        Assert.False(draft.CanSave);
        Assert.Contains("共通設定", summary.Heading);
        await summary.BeginEditAsync();
        Assert.True(summary.Editor!.UsePlanner);
        Assert.Equal(RoleModelsV1.Default, summary.Editor.Worker!.Id);
        summary.Editor.UseRoleModels = false;
        summary.Editor.SingleModel = summary.Editor.Choices[1];
        await summary.RefreshAsync("b");
        Assert.True(summary.ShowSummary);
        Assert.Equal(0, api.Writes);
    }

    [Fact]
    public async Task LateInlineSaveCannotCloseAnotherDraftEvenAfterReturningToOriginalChat()
    {
        var saving = new TaskCompletionSource<RoleModelSettingsV1>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Client { Saving = saving };
        using var summary = api.Create();
        await summary.RefreshAsync("a");
        await summary.BeginEditAsync();
        summary.Editor!.UseJudge = false;
        var pending = summary.SaveEditAsync();
        Assert.False(await summary.SaveEditAsync());
        Assert.Equal(1, api.Writes);
        await summary.RefreshAsync("b");
        await summary.RefreshAsync("a");
        await summary.BeginEditAsync();
        var another = summary.Editor!;
        another.UseCritic = false;
        saving.SetResult(Settings(RoleModelsV1.Defaults with { UseJudge = false }));
        Assert.False(await pending);
        Assert.Same(another, summary.Editor);
        Assert.True(another.CanSave);
        Assert.False(another.UseCritic);
    }

    [Fact]
    public async Task InlineReadAndWriteFailuresStayRecoverableAndNeverWriteSharedSettings()
    {
        var api = new Client();
        using var summary = api.Create();
        await summary.RefreshAsync("a");
        var read = api.Read;
        api.Read = (_, _) => throw new IOException();
        await summary.BeginEditAsync();
        var draft = summary.Editor!;
        Assert.False(draft.CanEdit);
        Assert.Contains("再読み込み", draft.Message);
        api.Read = read;
        await draft.ReloadAsync();
        draft.UseCritic = false;
        Assert.False(await summary.SaveEditAsync());
        Assert.Same(draft, summary.Editor);
        Assert.Contains("再読み込み", draft.Message);
        Assert.False(draft.UseCritic);
        await draft.ReloadAsync();
        Assert.True(draft.UseCritic);
        Assert.False(draft.CanSave);
        Assert.Equal(1, api.Writes);
    }

    [Fact]
    public async Task OnlyAppliedRolesAreGroupedAndSingleModelIgnoresSavedRoleChoices()
    {
        var models = new RoleModelsV1(Other.Id, File.Id, Other.Id, File.Id) { UseCritic = false, SingleModel = Other.Id };
        var api = new Client { Read = (_, _) => Task.FromResult(Settings(models)) };
        using var summary = api.Create();
        await summary.RefreshAsync("a");
        Assert.Contains("個別設定 · 役割別モデル", summary.Heading);
        Assert.Contains("Planner　other.gguf", summary.Details);
        Assert.Contains("Worker・Judge　main.gguf", summary.Details);
        Assert.Contains("Verifier（モデル不使用）　省略　Critic", summary.Details);
        models = models with { Enabled = false, UsePlanner = false };
        await summary.RefreshAsync("a");
        Assert.Contains("単一モデル", summary.Heading);
        Assert.Contains("Worker・Judge　other.gguf", summary.Details);
        Assert.Contains("省略　Planner・Critic", summary.Details);
        Assert.DoesNotContain("main.gguf", summary.Details);
    }

    [Fact]
    public async Task DefaultsDoNotRequireCatalogAndMissingOrAmbiguousFilesAreDistinct()
    {
        var api = new Client();
        using var summary = api.Create();
        await summary.RefreshAsync("a");
        Assert.Contains("共通設定", summary.Heading);
        Assert.Contains("既定", summary.Details);
        Assert.Equal(0, api.CatalogReads);
        api.Read = (_, _) => Task.FromResult(Settings(RoleModelsV1.Defaults with { Worker = File.Id }));
        api.Files = [File with { CanLoad = false }];
        await summary.RefreshAsync("a");
        Assert.Contains("Worker　指定モデルが見つかりません", summary.Details);
        api.Files = [File, Other with { FileName = File.FileName, Repository = "org/second" }];
        await summary.RefreshAsync("a");
        Assert.Contains("main.gguf（org/main", summary.Details);
    }

    [Fact]
    public async Task LiveDefaultsFollowStatusWithoutReplacingExplicitOrSkippedRoles()
    {
        var settings = RoleModelsV1.Defaults with { Worker = File.Id, UseJudge = false };
        var api = new Client { Read = (_, _) => Task.FromResult(Settings(settings)) };
        var snapshot = new RuntimeStatusV1("loaded", [new("session", "temporary.gguf")]);
        bool offline = false;
        var monitor = new CurrentModelViewModel(_ => offline ? throw new IOException() : Task.FromResult(snapshot));
        using var summary = new ChatRoleSummaryViewModel(_ => Task.FromResult<IRoleModelClient>(api), monitor);
        await summary.RefreshAsync("a");
        await monitor.RefreshAsync(default);
        Assert.Contains("既定（モデル名未確認）", summary.Details);
        Assert.DoesNotContain("temporary.gguf", summary.Details);

        snapshot = snapshot with { DefaultModels = new("plan.gguf", "base.gguf", "review.gguf", "hidden.gguf") };
        await monitor.RefreshAsync(default);
        Assert.Contains("Planner　plan.gguf（既定）", summary.Details);
        Assert.Contains("Worker　main.gguf", summary.Details);
        Assert.Contains("Critic　review.gguf（既定）", summary.Details);
        Assert.DoesNotContain("hidden.gguf", summary.Details);
        Assert.DoesNotContain("base.gguf", summary.Details);
        Assert.Contains("省略　Judge", summary.Details);
        Assert.Equal(1, api.CatalogReads);

        settings = settings with { Enabled = false };
        await summary.RefreshAsync("b");
        Assert.Contains("Worker　base.gguf（既定）", summary.Details);
        snapshot = snapshot with { DefaultModels = new("next.gguf", "next.gguf", "next.gguf", null) };
        await monitor.RefreshAsync(default);
        Assert.Contains("Planner・Worker・Critic　next.gguf（既定）", summary.Details);
        offline = true;
        await monitor.RefreshAsync(default);
        Assert.DoesNotContain("next.gguf", summary.Details);
        Assert.Contains("既定（モデル名未確認）", summary.Details);
        offline = false;
        await monitor.RefreshAsync(default);
        Assert.Contains("next.gguf", summary.Details);
        summary.Dispose();
        offline = true;
        await monitor.RefreshAsync(default);
        Assert.Contains("next.gguf", summary.Details);
    }

    [Fact]
    public async Task SlowReadCannotOverwriteNewerSelectionEvenAfterReturningToTheSameChat()
    {
        var api = new Client();
        using var summary = api.Create();
        await summary.RefreshAsync("b");
        var slow = new TaskCompletionSource<RoleModelSettingsV1>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken original = default;
        api.Read = (_, token) => { original = token; return slow.Task; };
        var pending = summary.RefreshAsync("a");
        Assert.Empty(summary.Details);
        api.Read = (id, _) => Task.FromResult(Settings(RoleModelsV1.Defaults, id == "b"));
        await summary.RefreshAsync("b");
        Assert.True(original.IsCancellationRequested);
        await summary.RefreshAsync("a");
        slow.SetResult(Settings(RoleModelsV1.Defaults with { Worker = Other.Id }, true));
        await pending;
        Assert.Contains("個別設定", summary.Heading);
        Assert.DoesNotContain("other.gguf", summary.Details);
        await summary.RefreshAsync("");
        Assert.Empty(summary.Heading);
        Assert.Empty(summary.Details);
    }

    [Fact]
    public async Task FailureClearsPriorValuesRetryRecoversAndCloseCancelsOutstandingRead()
    {
        var api = new Client();
        using var summary = api.Create();
        var valid = api.Read;
        await summary.RefreshAsync("a");
        api.Read = (_, _) => throw new IOException("private path");
        await summary.RefreshAsync("b");
        Assert.Contains("再試行", summary.Details);
        Assert.DoesNotContain("private", summary.Details);
        Assert.DoesNotContain("Worker", summary.Details);
        api.Read = (_, _) => Task.FromResult(new RoleModelSettingsV1(0, RoleModelsV1.Defaults));
        await summary.RefreshAsync("b");
        Assert.Contains("更新", summary.Details);
        api.Read = valid;
        await summary.RefreshAsync("b");
        Assert.Contains("Worker", summary.Details);
        var slow = new TaskCompletionSource<RoleModelSettingsV1>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken captured = default;
        api.Read = (_, token) => { captured = token; return slow.Task; };
        var pending = summary.RefreshAsync("c");
        summary.Dispose();
        Assert.True(captured.IsCancellationRequested);
        slow.SetException(new IOException());
        await pending;
        Assert.Empty(summary.Details);
    }
}
