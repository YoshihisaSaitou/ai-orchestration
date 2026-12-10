using System.Net;
using System.Security.Cryptography;
using AiOrchestration.Client;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AiOrchestration.Integration.Tests;

public sealed class LiveHubFactAttribute : FactAttribute
{
    public LiveHubFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("AO_TEST_LIVE_MODEL_HUB") != "1")
            Skip = "Set AO_TEST_LIVE_MODEL_HUB=1 for a real Hugging Face metadata request.";
    }
}

public sealed class ModelCatalogApiTests
{
    [Fact]
    public Task PicksAreAvailableOfflineThroughAuthenticatedClient() => RunAsync(async (api, http, uri) =>
    {
        using var denied = await http.GetAsync(new Uri(uri, "model-catalog"));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        var page = await api.SearchAsync(new(), default);
        Assert.NotEmpty(page.Items);
        Assert.All(page.Items, i => Assert.NotNull(i.Reason));
        var error = await Assert.ThrowsAsync<LocalApiException>(() => api.SearchAsync(new("ok", "invalid"), default));
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
    });

    [LiveHubFact]
    public Task LivePublicRepositoryReturnsPinnedVerifiedOptionsAndReadme() => RunAsync(async (api, _, _) =>
    {
        const string repo = "TheBloke/TinyLlama-1.1B-Chat-v1.0-GGUF";
        var search = await api.SearchAsync(new("tinyllama", "downloads"), default);
        Assert.NotEmpty(search.Items);
        var page = await api.SearchAsync(new(repo), default);
        Assert.Contains(page.Items, e => e.RepositoryId == repo);
        var detail = await api.DetailAsync(repo, default);
        Assert.Equal(40, detail.Commit.Length);
        Assert.Contains("TinyLlama", detail.Readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(detail.Variants, v => v.Verifiable && v.Bytes > 0 && v.Quantization == "Q4_K_M");
    });

    private static async Task RunAsync(Func<IModelSearchClient, HttpClient, Uri, Task> check)
    {
        var root = Directory.CreateTempSubdirectory("ao-catalog-tests-").FullName;
        var session = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        try
        {
            var options = new LocalHostOptions(SqliteSchema.CreateConnectionString(Path.Combine(root, "test.db")), session,
                endpointFilePath: Path.Combine(root, "endpoint.json"));
            await using var app = await LocalHostApplication.BuildAsync(options);
            await app.StartAsync();
            using var http = new HttpClient();
            var uri = new Uri(new Uri(app.Urls.Single()), "/api/v1/");
            await check(new LocalApiClient(http, uri, session), http, uri);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }
}
