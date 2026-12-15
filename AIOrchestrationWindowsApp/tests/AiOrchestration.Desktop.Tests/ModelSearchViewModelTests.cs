using AiOrchestration.Client;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Presentation;

namespace AiOrchestration.Desktop.Tests;

public sealed class ModelSearchViewModelTests
{
    private static CatalogEntryV1 Entry(string name) => new("publisher/" + name, 1, 1, null);
    private static CatalogDetailV1 Detail(string repo) => new(repo, new('a', 40), "mit", false, repo + " README",
        [new("q4", "Q4", [], 4, 8, "fits", true)]);
    private sealed class Client : IModelSearchClient
    {
        public Task<RunModelHistoryV1[]> ReadModelHistoryAsync(string chatId, CancellationToken token) => throw new NotSupportedException();
        public Task<RoleModelSettingsV1> ReadRoleModelsAsync(CancellationToken token) => throw new NotSupportedException();
        public Task<RoleModelSettingsV1> SaveRoleModelsAsync(long version, RoleModelsV1 models, CancellationToken token) => throw new NotSupportedException();
        public InstalledModelV1[] Files { get; init; } = [];
        public string? Loaded { get; private set; }
        public Task<InstalledModelV1[]> InstalledAsync(CancellationToken token) => Task.FromResult(Files);
        public Task<ModelSwitchPollV1> SelectionAsync(CancellationToken token) => Task.FromResult(new ModelSwitchPollV1(null));
        public Task<ModelSwitchV1> LoadInstalledAsync(string id, CancellationToken token)
        {
            Loaded = id;
            return Task.FromResult(new ModelSwitchV1(Guid.NewGuid(), id, "loaded", "切り替えました。"));
        }
        public Func<CatalogQueryV1, Task<CatalogPageV1>> Find { get; set; } = q => Task.FromResult(new CatalogPageV1([Entry(q.Q)], null));
        public Func<string, Task<CatalogDetailV1>> Get { get; set; } = r => Task.FromResult(Detail(r));
        public (string, CatalogDownloadV1)? Transfer { get; private set; }
        public string? RequestedCommit { get; private set; }
        public Task<CatalogPageV1> SearchAsync(CatalogQueryV1 query, CancellationToken token) => Find(query);
        public Task<CatalogDetailV1> DetailAsync(string repo, CancellationToken token, string? commit = null)
        {
            RequestedCommit = commit;
            return Get(repo);
        }
        public Task<CatalogSavedV1> DownloadAsync(string repo, CatalogDownloadV1 request, CancellationToken token)
        {
            Transfer = (repo, request);
            return Task.FromResult(new CatalogSavedV1("saved"));
        }
    }

    [Fact]
    public async Task LibrarySelectionDoesNotEchoTheTwoWayBinding()
    {
        using var vm = new ModelSearchViewModel(_ => Task.FromResult<IModelSearchClient>(new Client()));
        var notifications = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(vm.Installation)) return;
            Assert.Equal(1, ++notifications);
            vm.Installation = vm.Installation;
        };
        await vm.RefreshInstalledAsync();
        Assert.Equal(1, notifications);
    }

    [Fact]
    public async Task LibrarySelectsOnlyOnExplicitActionAndCanReturnToDefault()
    {
        var api = new Client { Files = [new("install", "publisher/repo", new string('a', 40), "q4.gguf", "Q4", 42)] };
        using var vm = new ModelSearchViewModel(_ => Task.FromResult<IModelSearchClient>(api));
        await vm.RefreshInstalledAsync();
        Assert.Equal(2, vm.Installed.Count);
        Assert.Null(api.Loaded);
        Assert.Contains("q4.gguf", vm.Installation!.Label);
        await vm.LoadInstalledAsync();
        Assert.Equal("install", api.Loaded);
        vm.Installation = vm.Installed.Single(item => item.Id == "default");
        await vm.LoadInstalledAsync();
        Assert.Equal("default", api.Loaded);
    }

    [Fact]
    public async Task SlowSearchCannotOverwriteNewerResultsAndOnlyExplicitSaveTransfers()
    {
        var delayed = new TaskCompletionSource<CatalogPageV1>();
        var api = new Client { Find = q => q.Q == "a" ? delayed.Task : Task.FromResult(new CatalogPageV1([Entry("b")], null)) };
        using var vm = new ModelSearchViewModel(_ => Task.FromResult<IModelSearchClient>(api));
        var old = vm.SearchAsync(new("a"));
        await vm.SearchAsync(new("b"));
        delayed.SetResult(new([Entry("a")], null));
        await old;
        Assert.Equal("publisher/b", vm.Selected?.Name);
        Assert.Null(api.Transfer);
        Assert.False(vm.CanDownload);
        vm.Accepted = true;
        Assert.True(vm.CanDownload);
        await vm.DownloadAsync();
        Assert.Equal(("publisher/b", new CatalogDownloadV1(new('a', 40), "q4", "mit")), api.Transfer!.Value);
    }

    [Fact]
    public async Task DirectFileSelectionRetainsCommitAndRequestedVariantThroughDownload()
    {
        var entry = Entry("model") with { Commit = new string('a', 40), FilePath = "q8.gguf" };
        var api = new Client
        {
            Find = _ => Task.FromResult(new CatalogPageV1([entry], null)),
            Get = repo => Task.FromResult(Detail(repo) with
            {
                Variants = [new("q4", "Q4", [new("q4.gguf", 4, null)], 4, 8, "fits", true),
                    new("q8", "Q8", [new("q8.gguf", 8, null)], 8, 12, "fits", true)]
            })
        };
        using var vm = new ModelSearchViewModel(_ => Task.FromResult<IModelSearchClient>(api));
        await vm.SearchAsync(new("https://huggingface.co/publisher/model/resolve/release/q8.gguf"));
        Assert.Equal(entry.Commit, api.RequestedCommit);
        Assert.Equal("q8", vm.Option?.Variant.Id);
        vm.Accepted = true;
        await vm.DownloadAsync();
        Assert.Equal(entry.Commit, api.Transfer!.Value.Item2.Commit);
        Assert.Equal("q8", api.Transfer.Value.Item2.VariantId);
    }

    [Fact]
    public async Task OldDetailCannotReplaceSelectionAndSortRetainsId()
    {
        var delayed = new TaskCompletionSource<CatalogDetailV1>();
        var api = new Client
        {
            Find = q => Task.FromResult(new CatalogPageV1(q.Sort == "match" ? [Entry("a"), Entry("b")] : [Entry("b"), Entry("a")], null)),
            Get = r => r.EndsWith("/a") ? delayed.Task : Task.FromResult(Detail(r))
        };
        using var vm = new ModelSearchViewModel(_ => Task.FromResult<IModelSearchClient>(api));
        var old = vm.SearchAsync(new("both"));
        await vm.SelectAsync(vm.Results[1]);
        delayed.SetResult(Detail("publisher/a"));
        await old;
        Assert.Equal("publisher/b README", vm.Readme);
        await vm.SearchAsync(new("both", "likes"));
        Assert.Equal("publisher/b", vm.Detail?.RepositoryId);
    }

    [Fact]
    public async Task EmptyPageAndFailureRemainDistinctAndRecoverable()
    {
        var api = new Client { Find = _ => throw new HttpRequestException() };
        using var vm = new ModelSearchViewModel(_ => Task.FromResult<IModelSearchClient>(api));
        await vm.SearchAsync(new("offline"));
        Assert.Contains("失敗", vm.ListStatus);
        api.Find = _ => Task.FromResult(new CatalogPageV1([], null));
        await vm.SearchAsync(new("no match"));
        Assert.Contains("見つかりません", vm.ListStatus);
        Assert.False(vm.CanDownload);
    }
}
