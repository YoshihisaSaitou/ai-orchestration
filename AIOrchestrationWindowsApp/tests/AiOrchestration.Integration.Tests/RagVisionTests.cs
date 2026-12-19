using System.Net;
using System.Text.Json;
using AiOrchestration.Application.Rag;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Models;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Infrastructure.Rag;
using AiOrchestration.Presentation;
using Windows.Graphics.Imaging;

namespace AiOrchestration.Integration.Tests;

public sealed class RagVisionFactAttribute : FactAttribute
{
    public RagVisionFactAttribute(bool landscape = false)
    {
        if (landscape && !File.Exists(Environment.GetEnvironmentVariable("AO_TEST_VISION_LANDSCAPE")))
        {
            Skip = "Requires the opt-in Windows landscape JPEG fixture.";
            return;
        }
        Skip = new RagLocalFactAttribute().Skip;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AO_TEST_SMOLVLM_ID")))
            Skip = "Set AO_TEST_SMOLVLM_ID to an installed SmolVLM-500M Q8_0 vision pair to opt in.";
    }
}

public sealed partial class RagTests
{
    private sealed class Vision : IRagVision
    {
        public int Calls;
        public string Caption = "左に赤い円、右に青い四角";
        public Action? OnCall;
        public byte[] Image = [];
        public RagModelV1[] Models() => [new("first", "one"), new("second", "two")];
        public Task<string> DescribeAsync(string id, byte[] jpeg, CancellationToken token)
        {
            Calls++;
            Image = jpeg;
            OnCall?.Invoke();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(Caption);
        }
    }

    [Fact]
    public async Task VisionOnlyDiagramIsSearchableButNeverExactEvidence()
    {
        var vision = new Vision();
        var service = new RagService(_store, _model, vision: vision);
        var input = Request("図.png", ImageFixture("RagShapes.png")) with { VisionModelId = "first" };
        string? state = null;
        vision.OnCall = () => state = service.Job(input.JobId).State;
        var source = await service.ImportAsync(ProjectId, input, null, 0, default);
        Assert.Equal("vision", state);
        Assert.Equal(new byte[] { 255, 216, 255 }, vision.Image[..3]);
        Assert.Equal(1, source.Chunks);
        var ids = new[] { source.Id };
        var hits = await service.SearchAsync(ProjectId, new(Chat, "赤い円", ids, "test"), default);
        var hit = Assert.Single(hits);
        Assert.True(hit.IsVision);
        Assert.Equal(vision.Caption, hit.Text);
        var auto = new RagContextV1("AUTO", hits);
        Assert.Contains("unverified_ai_image_description", RagEvidence.Format(auto));
        Assert.False(Assert.Single(RagEvidence.Verify(hit.Text + " [1]", auto).Citations).Exact);
        Assert.Equal(RagEvidence.Unknown, RagEvidence.Verify(hit.Text + " [1]", new("STRICT", hits)).Body);
        Assert.Empty((await service.SnapshotAsync(ProjectId, Chat, "図", new("STRICT", ids, "test"), default)).ChunkIds);
        Assert.Equal(hit.ChunkId, Assert.Single((await service.SnapshotAsync(ProjectId, Chat, "図", new("AUTO", ids, "test"), default)).ChunkIds));
    }

    [JapaneseOcrFact]
    public async Task VisionModesVersionIndependentlyAndRollbackBeforeCommit()
    {
        var vision = new Vision();
        var service = new RagService(_store, _model, vision: vision);
        var bytes = ImageFixture("RagImageRotated.jpg");
        Task<RagSourceV1> Save(string? model, RagSourceV1? prior, CancellationToken token = default) =>
            service.ImportAsync(ProjectId, Request("写真.jpg", bytes) with { VisionModelId = model }, prior?.Id, prior?.Version ?? 0, token);
        var original = await Save(null, null);
        var first = await Save("first", original);
        Assert.Equal(2, first.Version);
        Assert.Equal(original.Hash, first.Hash);
        Assert.Equal(first, await Save("first", first));
        Assert.Equal(1, vision.Calls);
        using (var stream = new MemoryStream(vision.Image).AsRandomAccessStream())
        {
            var bitmap = await BitmapDecoder.CreateAsync(stream);
            Assert.True(bitmap.PixelWidth > bitmap.PixelHeight);
            Assert.InRange(bitmap.PixelWidth, 1u, 1024u);
        }
        using var reopened = new SqliteConversationRepository(Connection);
        Assert.Equal(first, Assert.Single((await reopened.ListAsync(ProjectId, default)).Sources));
        var hits = await service.SearchAsync(ProjectId, new(Chat, "保存期間", [first.Id], "test"), default);
        Assert.Contains("first", Assert.Single(hits, h => h.IsVision).Locator);
        var ocr = Assert.Single(hits, h => !h.IsVision);
        Assert.Contains("保存期間", ocr.Text);
        var strict = await service.SnapshotAsync(ProjectId, Chat, "保存期間", new("STRICT", [first.Id], "test"), default);
        Assert.Equal(ocr.ChunkId, Assert.Single(strict.ChunkIds));
        using var cancel = new CancellationTokenSource();
        vision.OnCall = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Save("second", first, cancel.Token));
        vision.OnCall = null;
        vision.Caption = " ";
        Assert.Equal("RAG_VISION_OUTPUT", (await Assert.ThrowsAsync<RagException>(() => Save("second", first))).Code);
        Assert.Equal(first, Assert.Single((await reopened.ListAsync(ProjectId, default)).Sources));
        vision.Caption = "新しい説明";
        var second = await Save("second", first);
        Assert.Equal(3, second.Version);
        await Assert.ThrowsAsync<RagException>(() => Save("first", first));
        var plain = await Save(null, second);
        Assert.Equal(4, plain.Version);
        Assert.Null(plain.VisionModelId);
        Assert.Equal(1, plain.Chunks);
        Assert.Equal(plain, Assert.Single((await reopened.ListAsync(ProjectId, default)).Sources));
    }

    [Fact]
    public async Task VisionRejectsInvalidRequestsBeforeInference()
    {
        var vision = new Vision();
        var service = new RagService(_store, _model, vision: vision);
        var input = Request("photo.png", ImageFixture("RagShapes.png")) with { VisionModelId = "first" };
        foreach (var bad in new[] { input with { ChatId = "cht_other" }, input with { VisionModelId = "missing" },
            input with { Name = "file.pdf" }, input with { Document = [1, 2] } })
            await Assert.ThrowsAsync<RagException>(() => service.ImportAsync(ProjectId, bad, null, 0, default));
        Assert.Equal(0, vision.Calls);
        Assert.Empty((await _store.ListAsync(ProjectId, default)).Sources);
    }

    private sealed class VisionHandler(bool supported, string response) : HttpMessageHandler
    {
        public int Posts;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/props", request.RequestUri!.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new { modalities = new { vision = supported } }) };
            }
            Posts++;
            Assert.Equal("/v1/chat/completions", request.RequestUri!.AbsolutePath);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("data:image/jpeg;base64,AQID", json.RootElement.GetProperty("messages")[0].GetProperty("content")[0]
                .GetProperty("image_url").GetProperty("url").GetString());
            Assert.Equal(384, json.RootElement.GetProperty("max_tokens").GetInt32());
            Assert.False(json.RootElement.TryGetProperty("tools", out _));
            return new(HttpStatusCode.OK) { Content = new StringContent(response) };
        }
    }

    [Theory]
    [InlineData(false, "stop", "answer", "RAG_VISION_UNSUPPORTED")]
    [InlineData(true, "stop", "answer", null)]
    [InlineData(true, "length", "truncated", "RAG_VISION_OUTPUT")]
    [InlineData(true, "stop", "<think>private</think>", "RAG_VISION_OUTPUT")]
    [InlineData(true, "stop", " ", "RAG_VISION_OUTPUT")]
    public async Task VisionRequiresCapabilityAndOnlyReturnsCompletedPublicContent(bool supported, string finish, string content, string? error)
    {
        var handler = new VisionHandler(supported, JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = finish, message = new { content, reasoning_content = "secret" } } }
        }));
        using var runtime = new OpenAiCompatibleLocalModelRuntime(new Uri("http://127.0.0.1:8181/v1/"), handler);
        Task<string> Call() => runtime.DescribeAsync([1, 2, 3], default);
        if (error == null) Assert.Equal("answer", await Call());
        else Assert.Equal(error, (await Assert.ThrowsAsync<RagException>(Call)).Code);
        Assert.Equal(supported ? 1 : 0, handler.Posts);
    }

    [RagVisionFact(landscape: true)]
    public async Task VisionRealLocalLandscapeIsSearchable()
    {
        var file = Environment.GetEnvironmentVariable("AO_TEST_VISION_LANDSCAPE")!;
        var photo = await File.ReadAllBytesAsync(file);
        Assert.Equal("27786BD11E2313373246A42C7173BB953D3982665267744766E6A6649B20F3E0",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(photo)));
        var library = new InstalledModelLibrary(InstalledModelLibrary.DefaultRoot);
        var server = Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER");
        await using var vision = new LocalRagVision(library, server);
        await using var embedding = new LocalRagEmbedding(library, server);
        var profile = embedding.Models().Single(m => m.Name.Contains("接続試験")).Id;
        var service = new RagService(_store, embedding, vision: vision);
        var input = Request("風景.jpg", photo) with
        {
            VisionModelId = Environment.GetEnvironmentVariable("AO_TEST_SMOLVLM_ID"), ProfileId = profile
        };
        var source = await service.ImportAsync(ProjectId, input, null, 0, default);
        var hits = await service.SearchAsync(ProjectId, new(Chat, "water", [source.Id], profile), default);
        var caption = Assert.Single(hits, h => h.IsVision);
        Assert.Contains("water", caption.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("mountain", caption.Text, StringComparison.OrdinalIgnoreCase);
    }

    [RagVisionFact]
    public async Task VisionRealLocalDiagramThroughDesktopHostAndEmbedding()
    {
        var endpoint = Path.Combine(_root, "endpoint.json");
        var options = new LocalHostOptions(Connection, "local-vision-test-session-token-at-least-32-bytes", endpointFilePath: endpoint);
        await using var host = await LocalHostApplication.BuildAsync(options,
            ["--Rag:ExecutablePath", Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!]);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var api = await LocalHostDiscovery.ConnectAsync(http, endpoint);
        using var vm = new KnowledgeViewModel(_ => Task.FromResult<IRagClient>(api), ProjectId, Chat, null);
        await vm.OpenAsync();
        vm.Model = vm.Models.Single(m => m.Name.Contains("接続試験"));
        Assert.Empty(vm.VisionModel.Id);
        var id = Environment.GetEnvironmentVariable("AO_TEST_SMOLVLM_ID");
        vm.VisionModel = vm.VisionOptions.Single(m => m.Id == id);
        var dir = Directory.CreateDirectory(Path.Combine(_root, "images")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(dir, "図.png"), ImageFixture("RagShapes.png"));
        await File.WriteAllTextAsync(Path.Combine(dir, "メモ.txt"), "資料の登録");
        await vm.ImportAsync(dir, true);
        Assert.Contains("2 件を登録", vm.Status);
        Assert.Equal(id, vm.VisionModel.Id);
        Assert.Null(vm.Rows.Single(r => r.Title == "images/メモ.txt").Source.VisionModelId);
        Assert.Equal(id, vm.Rows.Single(r => r.Title == "images/図.png").Source.VisionModelId);
        vm.Query = "red circle";
        await vm.SearchAsync();
        Assert.Contains(RagHitV1.VisionLabel, vm.Result);
        Assert.Contains("red circle", vm.Result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("blue", vm.Result, StringComparison.OrdinalIgnoreCase);
        await host.StopAsync();
    }
}
