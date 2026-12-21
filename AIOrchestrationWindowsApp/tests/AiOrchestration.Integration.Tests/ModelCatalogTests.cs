using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AiOrchestration.Application.Ports;
using AiOrchestration.Contracts.Models;
using AiOrchestration.Infrastructure.Models;

namespace AiOrchestration.Integration.Tests;

public sealed class ModelCatalogTests
{
    private const string Repo = "publisher/model";
    private static readonly string Commit = new('a', 40);
    private static readonly byte[] Weights = [0x47, 0x47, 0x55, 0x46];
    private static readonly string Digest = Convert.ToHexStringLower(SHA256.HashData(Weights));
    private static readonly string[] Paths = ["nested/model-Q4_K_M-00001-of-00002.gguf", "nested/model-Q4_K_M-00002-of-00002.gguf"];

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Assert.Null(req.Headers.Authorization);
            return Task.FromResult(reply(req));
        }
    }

    private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
    private static HttpResponseMessage Model(IEnumerable<string> files, string hash, bool gated = false, string license = "mit") =>
        Json(new { id = Repo, sha = Commit, gated, cardData = new { license },
            siblings = files.Select(rfilename => new { rfilename, size = Weights.Length, lfs = new { sha256 = hash } }) });
    private static HttpResponseMessage Binary(byte[] bytes)
    {
        var data = new ByteArrayContent(bytes);
        data.Headers.ContentType = new("application/octet-stream");
        return new(HttpStatusCode.OK) { Content = data };
    }

    [Fact]
    public async Task JapaneseEmbeddingIsListedWithoutDownloadingOrQueryingHub()
    {
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException()));
        var picks = await new HubCatalog(new(http), () => 0).SearchAsync(new(), default);
        Assert.Contains(picks.Items, item => item.RepositoryId == "Qwen/Qwen3-Embedding-0.6B-GGUF");
    }

    [Fact]
    public async Task SearchEncodesParametersUsesHubOrderAndReadsOnlyNextCursor()
    {
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.Equal("huggingface.co", req.RequestUri!.Host);
            Assert.Contains("search=a%26b", req.RequestUri.Query);
            Assert.Contains("sort=downloads", req.RequestUri.Query);
            Assert.Contains("filter=gguf", req.RequestUri.Query);
            var res = Json(new[] { new { id = Repo, likes = 3, downloads = 42 } });
            res.Headers.Add("Link", "<https://huggingface.co/api/models?cursor=x%2By>; rel=\"next\"");
            return res;
        }));
        var catalog = new HubCatalog(new(http), () => 0);
        var page = await catalog.SearchAsync(new("a&b", "downloads"), default);
        Assert.Equal(42, Assert.Single(page.Items).Downloads);
        Assert.Equal("x+y", page.NextCursor);
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SearchAsync(new("https://invalid.test/a/b"), default));
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.SearchAsync(new("ok", "bogus"), default));
    }

    [Fact]
    public async Task DifferentlyCasedPathsCannotFormAShardSet()
    {
        using var http = new HttpClient(new Handler(_ => Model([Paths[0], Paths[1].Replace("nested", "Nested")], Digest)));
        var detail = await new HubCatalog(new(http), () => 0).GetAsync(Repo, Commit, false, default);
        Assert.Empty(detail.Variants);
    }

    [Theory]
    [InlineData("publisher/model", null, null)]
    [InlineData("https://huggingface.co/publisher/model/tree/test-v2", "test-v2", null)]
    [InlineData("https://huggingface.co/publisher/model/resolve/test-v2/nested/model-Q4_K_M-00001-of-00002.gguf", "test-v2", "nested/model-Q4_K_M-00001-of-00002.gguf")]
    public async Task DirectSourcePinsRevisionAndKeepsRequestedFile(string source, string? revision, string? file)
    {
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.Equal("/api/models/" + Repo + (revision == null ? "" : "/revision/" + revision), req.RequestUri!.AbsolutePath);
            return Model(Paths, Digest);
        }));
        var item = Assert.Single((await new HubCatalog(new(http), () => 0).SearchAsync(new(source), default)).Items);
        Assert.Equal((Repo, Commit, file), (item.RepositoryId, item.Commit, item.FilePath));
    }

    [Fact]
    public async Task WhitespaceLicenseIsUnknownAndCannotBeAccepted()
    {
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.StartsWith("/api/models/", req.RequestUri!.AbsolutePath);
            return Model(Paths, Digest, license: "  ");
        }));
        var transport = new HubTransport(http);
        var catalog = new HubCatalog(transport, () => 0);
        Assert.Equal("unknown", (await catalog.GetAsync(Repo, null, false, default)).License);
        var ex = await Assert.ThrowsAsync<CatalogException>(() => new HubDownload(catalog, transport, Path.GetTempPath())
            .DownloadAsync(Repo, new(Commit, "nested/model-Q4_K_M", "  "), default));
        Assert.Equal(403, ex.Status);
    }

    [Fact]
    public async Task VisionPairIsSeparateVerifiedAndNeverAnEmbeddingOrChatInstallation()
    {
        const string model = "sub/demo-Q8_0.gguf", projector = "sub/mmproj-demo-Q8_0.gguf";
        string[] paths = [model, projector, "mmproj-other.gguf"];
        using var http = new HttpClient(new Handler(r => r.RequestUri!.AbsolutePath.StartsWith("/api/")
            ? Model(paths, Digest) : Binary(Weights)));
        using var hub = new HubTransport(http);
        var catalog = new HubCatalog(hub, () => 1L << 32);
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var variants = (await catalog.GetAsync(Repo, Commit, false, default)).Variants;
            var pair = Assert.Single(variants, v => v.Id == "vision:" + model);
            Assert.Equal(2 * Weights.Length, pair.Bytes);
            Assert.Equal(2, variants.Count);
            var saved = await new HubDownload(catalog, hub, root).DownloadAsync(Repo, new(Commit, pair.Id, "mit"), default);
            var library = new InstalledModelLibrary(root);
            var item = Assert.Single(library.List());
            Assert.True(item.IsVision);
            Assert.False(item.CanLoad);
            await Assert.ThrowsAsync<InvalidDataException>(() => library.ResolveAsync(item.Id, default));
            var resolved = await library.ResolveVisionAsync(item.Id, default);
            Assert.Equal(Path.Combine(saved.Directory, projector), resolved.Projector);
            await using var limited = new LocalRagVision(library, null) { AvailableMemory = () => 0 };
            var memory = await Assert.ThrowsAsync<AiOrchestration.Application.Rag.RagException>(() =>
                limited.DescribeAsync(item.Id, [1], default));
            Assert.Equal("RAG_VISION_MEMORY", memory.Code);
            await using var expired = new LocalRagVision(library, null) { Timeout = TimeSpan.Zero };
            var timeout = await Assert.ThrowsAsync<AiOrchestration.Application.Rag.RagException>(() =>
                expired.DescribeAsync(item.Id, [1], default));
            Assert.Equal("RAG_VISION_TIMEOUT", timeout.Code);
            await File.WriteAllBytesAsync(resolved.Projector, [1, 2, 3, 4]);
            await Assert.ThrowsAsync<InvalidDataException>(() => library.ResolveVisionAsync(item.Id, default));
            paths = [model, projector, projector];
            Assert.Single((await catalog.GetAsync(Repo, Commit, false, default)).Variants);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task CompleteGroupsOnlyHaveDeclaredQuantSizeAndAdvisoryFit()
    {
        string[] paths = [.. Paths, "../bad.gguf", "NUL.gguf", "absent-Q6_K-00002-of-00002.gguf", "mmproj-F16.gguf", "gemma-4-E4B-it-mmproj.gguf", "mmproj/vision.gguf"];
        using var http = new HttpClient(new Handler(_ => Model(paths, Digest)));
        var detail = await new HubCatalog(new(http), () => 8L << 30).GetAsync(Repo, Commit, false, default);
        var v = Assert.Single(detail.Variants);
        Assert.Equal("Q4_K_M", v.Quantization);
        Assert.Equal(8, v.Bytes);
        Assert.Equal("fits", v.Fit);
        Assert.True(v.Verifiable);
        Assert.Equal(Paths, v.Files.Select(f => f.Path));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RestrictedOrUnacceptedLicenseCannotTransferWeights(bool gated, bool wrongLicense)
    {
        using var http = new HttpClient(new Handler(req =>
        {
            Assert.Contains("/revision/", req.RequestUri!.AbsolutePath);
            return Model(Paths, Digest, gated);
        }));
        var transport = new HubTransport(http);
        var download = new HubDownload(new HubCatalog(transport, () => 0), transport, Path.GetTempPath());
        var ex = await Assert.ThrowsAsync<CatalogException>(() => download.DownloadAsync(Repo,
            new(Commit, "nested/model-Q4_K_M", wrongLicense ? "other" : "mit"), default));
        Assert.Equal(403, ex.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedGroupPublishesOnceAndMismatchIsQuarantined(bool valid)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            int transfers = 0;
            using var http = new HttpClient(new Handler(req =>
            {
                if (req.RequestUri!.AbsolutePath.StartsWith("/api/")) return Model(Paths, valid ? Digest : new string('0', 64));
                Assert.Contains("/resolve/" + Commit + "/", req.RequestUri.AbsolutePath);
                transfers++;
                return Binary(Weights);
            }));
            var transport = new HubTransport(http);
            var download = new HubDownload(new HubCatalog(transport, () => 0), transport, root);
            var request = new CatalogDownloadV1(Commit, "nested/model-Q4_K_M", "mit");
            if (valid)
            {
                var result = await download.DownloadAsync(Repo, request, default);
                Assert.All(Paths, p => Assert.Equal(Weights, File.ReadAllBytes(Path.Combine(result.Directory, p))));
                Assert.True(File.Exists(Path.Combine(result.Directory, "manifest.json")));
                Assert.Equal(result, await download.DownloadAsync(Repo, request, default));
                Assert.Equal(2, transfers);
                File.WriteAllBytes(Path.Combine(result.Directory, Paths[0]), [0, 0, 0, 0]);
                Assert.Equal(result, await download.DownloadAsync(Repo, request, default));
                Assert.Equal(Weights, File.ReadAllBytes(Path.Combine(result.Directory, Paths[0])));
                Assert.Single(Directory.GetDirectories(Path.Combine(root, ".quarantine")));
            }
            else
            {
                var ex = await Assert.ThrowsAsync<CatalogException>(() => download.DownloadAsync(Repo, request, default));
                Assert.Equal("MODEL_CHECKSUM", ex.Code);
                Assert.Empty(Directory.EnumerateFiles(root, "manifest.json", SearchOption.AllDirectories));
                Assert.Single(Directory.GetDirectories(Path.Combine(root, ".quarantine")));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task TruncatedTransferStaysUnpublishedAndRetryResumesAtVerifiedRange()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            int attempts = 0;
            using var http = new HttpClient(new Handler(req =>
            {
                if (req.RequestUri!.AbsolutePath.StartsWith("/api/")) return Model(["model.gguf"], Digest);
                if (++attempts == 1)
                {
                    var response = Binary(Weights[..2]);
                    response.Content.Headers.ContentLength = null;
                    return response;
                }
                Assert.Equal(2, req.Headers.Range!.Ranges.Single().From);
                var partial = Binary(Weights[2..]);
                partial.StatusCode = HttpStatusCode.PartialContent;
                partial.Content.Headers.ContentRange = new(2, 3, 4);
                return partial;
            }));
            var transport = new HubTransport(http);
            var download = new HubDownload(new HubCatalog(transport, () => 0), transport, root);
            var request = new CatalogDownloadV1(Commit, "model.gguf", "mit");
            await Assert.ThrowsAsync<CatalogException>(() => download.DownloadAsync(Repo, request, default));
            Assert.Empty(Directory.EnumerateFiles(root, "manifest.json", SearchOption.AllDirectories));
            var saved = await download.DownloadAsync(Repo, request, default);
            Assert.Equal(Weights, File.ReadAllBytes(Path.Combine(saved.Directory, "model.gguf")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task OfficialCdnServesWeightsAndPreservesResumeOffset()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(req =>
        {
            calls++;
            Assert.Equal(2, req.Headers.Range!.Ranges.Single().From);
            if (req.RequestUri!.Host == "us.aws.cdn.hf.co") return Binary(Weights);
            return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://us.aws.cdn.hf.co/file") } };
        }));
        using var result = await new HubTransport(http).OpenAsync("repo/model/resolve/main/file", true, default, 2);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("https://us.gcp.cdn.hf.co/file", false)]
    [InlineData("http://us.aws.cdn.hf.co/file", true)]
    [InlineData("https://us.aws.cdn.hf.co:444/file", true)]
    [InlineData("https://us.aws.cdn.hf.co.example.org/file", true)]
    public async Task CdnPermissionRemainsBoundToHttpsWeights(string location, bool weights)
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            calls++;
            return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(location) } };
        }));
        await Assert.ThrowsAsync<CatalogException>(() => new HubTransport(http).OpenAsync("repo/file", weights, default));
        Assert.Equal(1, calls);
    }

    [LiveHubFact]
    public async Task RealPinnedGgufIsPublishedOnlyAfterFullCdnTransfer()
    {
        var root = Directory.CreateTempSubdirectory("ao-real-gguf-").FullName;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            using var hub = new HubTransport(HubTransport.CreateClient());
            var catalog = new HubCatalog(hub, () => 0);
            const string repo = "ggml-org/tinygemma3-GGUF";
            const string revision = "c287502cd9e278dac8eed805c112cce5d0081e0b";
            const string file = "tinygemma3-Q8_0.gguf";
            var saved = await new HubDownload(catalog, hub, root).DownloadAsync(repo, new(revision, file, "wtfpl"), deadline.Token);
            Assert.Equal(47227552, new FileInfo(Path.Combine(saved.Directory, file)).Length);
            Assert.True(File.Exists(Path.Combine(saved.Directory, "manifest.json")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task UnapprovedRedirectIsRejectedBeforeSecondRequest()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            calls++;
            var res = new HttpResponseMessage(HttpStatusCode.Redirect);
            res.Headers.Location = new("https://elsewhere.test/a");
            return res;
        }));
        await Assert.ThrowsAsync<CatalogException>(() => new HubTransport(http).OpenAsync("model/resolve/main/file", true, default));
        Assert.Equal(1, calls);
    }
}
