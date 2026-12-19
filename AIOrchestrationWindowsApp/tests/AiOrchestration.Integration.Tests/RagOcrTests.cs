using AiOrchestration.Application.Rag;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Host;
using AiOrchestration.Presentation;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Infrastructure.Rag;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Windows.Media.Ocr;

namespace AiOrchestration.Integration.Tests;

public sealed class JapaneseOcrFactAttribute : FactAttribute
{
    public JapaneseOcrFactAttribute(bool localModel = false)
    {
        if (!OperatingSystem.IsWindows() || !OcrEngine.AvailableRecognizerLanguages.Any(l => l.LanguageTag.StartsWith("ja")))
            Skip = "Requires Windows Japanese OCR.";
        else if (localModel) Skip = new RagLocalFactAttribute().Skip;
    }
}

public sealed class LocalScanFactAttribute : FactAttribute
{
    public LocalScanFactAttribute()
    {
        Skip = new JapaneseOcrFactAttribute().Skip;
        if (!File.Exists(Environment.GetEnvironmentVariable("AO_TEST_RAG_SCAN")) ||
            !File.Exists(Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")))
            Skip = "Set AO_TEST_RAG_SCAN and AO_TEST_STATUS_SERVER to test a local scanned PDF with the default model.";
    }
}

public sealed partial class RagTests
{
    [LocalScanFact]
    public async Task LocalScanIsSelectedAndSearchableWithDesktopDefaults()
    {
        var endpoint = Path.Combine(_root, "endpoint.json");
        var options = new LocalHostOptions(Connection, "document-import-session-token-at-least-32-bytes", endpointFilePath: endpoint);
        await using var host = await LocalHostApplication.BuildAsync(options,
            ["--Rag:ExecutablePath", Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!]);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var api = await LocalHostDiscovery.ConnectAsync(http, endpoint);
        using var vm = new KnowledgeViewModel(_ => Task.FromResult<IRagClient>(api), ProjectId, Chat, null);
        await vm.OpenAsync();
        var path = Environment.GetEnvironmentVariable("AO_TEST_RAG_SCAN")!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var cancel = deadline.Token.Register(vm.Cancel);
        await vm.ImportAsync(path, false);
        Assert.True(vm.Rows.Count == 1 && vm.Rows[0].Included);
        var source = vm.Rows[0].Source;
        Assert.True(source.Name == Path.GetFileName(path) && source.Chunks > 0 && source.VisionModelId == null);
        vm.Mode = 1;
        Assert.True(vm.TrySelect(out var selection));
        Assert.Equal(source.Id, Assert.Single(selection!.SourceIds));
        using var reopened = new KnowledgeViewModel(_ => Task.FromResult<IRagClient>(api), ProjectId, Chat, selection);
        await reopened.OpenAsync();
        Assert.True(reopened.Rows.Count == 1 && reopened.Rows[0].Included);
        var query = Environment.GetEnvironmentVariable("AO_TEST_RAG_QUERY");
        reopened.Query = query ?? "資料";
        await reopened.SearchAsync();
        // Keep local document text out of assertion messages.
        var hits = await api.SearchAsync(ProjectId, new(Chat, reopened.Query, selection.SourceIds, selection.ProfileId), deadline.Token);
        Assert.True(reopened.Result.Contains("（OCR）") &&
            hits.Any(hit => hit.Locator.Contains("（OCR）") && (query == null || hit.Text.Contains(query))));
        await host.StopAsync();
    }

    // Raster only. The PNG contains 社内資料の保存期間 and 業務記録は三年間保存します.
    private static byte[] Scan(bool mixed = false)
    {
        using var resource = typeof(RagTests).Assembly.GetManifestResourceStream("AiOrchestration.Integration.Tests.RagOcrJa.png")!;
        using var image = new MemoryStream();
        resource.CopyTo(image);
        using var builder = new PdfDocumentBuilder();
        var bounds = new PdfRectangle(0, 0, 600, 170);
        if (mixed)
        {
            builder.AddPage(600, 170);
            var page = builder.AddPage(600, 170);
            page.AddPng(image.ToArray(), bounds);
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);
            page.AddText("Original text", 14, new PdfPoint(20, 120), font);
        }
        builder.AddPage(600, 170).AddPng(image.ToArray(), bounds);
        if (mixed) builder.AddPage(600, 170).AddPng(image.ToArray(), bounds);
        return builder.Build();
    }

    [JapaneseOcrFact]
    public async Task ScannedJapanesePdfCanBeSearchedAndCitedAfterReopening()
    {
        var bytes = Scan();
        using (var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes))
            Assert.Empty(pdf.GetPage(1).Letters);
        var item = await _service.ImportAsync(ProjectId, Request("資料.pdf", bytes), null, 0, default);
        using var reopened = new SqliteConversationRepository(Connection);
        var hits = await new RagService(reopened, _model).SearchAsync(ProjectId, new(Chat, "保存期間", [item.Id], "test"), default);
        var hit = Assert.Single(hits);
        Assert.Contains("保存期間", hit.Text);
        Assert.StartsWith("ページ 1（OCR）", hit.Locator);
        var answer = RagEvidence.Verify("保存期間 [1]", new("STRICT", hits));
        Assert.True(Assert.Single(answer.Citations).Exact);
        Assert.Contains("ページ 1（OCR）", answer.Body);
    }

    [JapaneseOcrFact(localModel: true)]
    public async Task ScannedFolderGoesThroughDesktopHostAndLocalEmbedding()
    {
        var endpoint = Path.Combine(_root, "endpoint.json");
        var options = new LocalHostOptions(Connection, "document-import-session-token-at-least-32-bytes", endpointFilePath: endpoint);
        await using var host = await LocalHostApplication.BuildAsync(options,
            ["--Rag:ExecutablePath", Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!]);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient();
        var api = await LocalHostDiscovery.ConnectAsync(http, endpoint);
        using var vm = new KnowledgeViewModel(_ => Task.FromResult<IRagClient>(api), ProjectId, Chat, null);
        await vm.OpenAsync();
        vm.Model = vm.Models.Single(m => m.Name.Contains("接続試験"));
        var folder = Directory.CreateDirectory(Path.Combine(_root, "scans")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "empty.pdf"), Pdf(true));
        await File.WriteAllBytesAsync(Path.Combine(folder, "記録.pdf"), Scan());
        await vm.ImportAsync(folder, true);
        Assert.Contains("empty.pdf", vm.Status);
        Assert.True(Assert.Single(vm.Rows).Included);
        vm.Query = "保存期間";
        await vm.SearchAsync();
        Assert.Contains("記録.pdf  ページ 1（OCR）", vm.Result);
        Assert.Contains("保存期間", vm.Result);
        await host.StopAsync();
    }

    private sealed class OcrStub(Func<int, CancellationToken, Task<string>> recognize) : IPdfOcr
    {
        public List<int> Pages { get; } = [];
        public bool Disposed { get; private set; }
        public Task<string> ReadPageAsync(int number, CancellationToken token)
        {
            Pages.Add(number);
            return recognize(number, token);
        }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task MixedPdfUsesOneSessionOnlyForImagePagesAndPreservesOrdinals()
    {
        var input = Request("mixed.pdf", Scan(mixed: true));
        int sessions = 0;
        var stub = new OcrStub((page, _) => Task.FromResult(page == 3 ? " " : "保存期間"));
        var service = new RagService(_store, _model, _ => { sessions++; return stub; });
        await Assert.ThrowsAsync<RagException>(() => service.ImportAsync("prj_other", input, null, 0, default));
        Assert.Equal(0, sessions);
        var source = await service.ImportAsync(ProjectId, input, null, 0, default);
        Assert.True(stub.Disposed);
        Assert.Equal([3, 4], stub.Pages);
        var replay = input with { JobId = Guid.NewGuid().ToString("N") };
        Assert.Equal(source, await service.ImportAsync(ProjectId, replay, source.Id, source.Version, default));
        Assert.Equal(1, sessions);
        var hits = await service.SearchAsync(ProjectId, new(Chat, "保存期間", [source.Id], "test"), default);
        Assert.Equal(2, hits.Length);
        Assert.StartsWith("ページ 2 ·", hits.Single(x => x.Text == "Original text").Locator);
        Assert.StartsWith("ページ 4（OCR）", hits.Single(x => x.Text == "保存期間").Locator);
    }

    [Theory]
    [InlineData("unavailable", "RAG_OCR_UNAVAILABLE")]
    [InlineData("error", "RAG_OCR_FAILED")]
    [InlineData("empty", "RAG_DOCUMENT_EMPTY")]
    [InlineData("large", "RAG_DOCUMENT_LIMIT")]
    public async Task OcrFailuresDoNotReplacePriorVersionOrEmbedPartialText(string scenario, string code)
    {
        var old = await _service.ImportAsync(ProjectId, Request("a.pdf", Pdf()), null, 0, default);
        var input = Request("a.pdf", Scan(mixed: scenario != "empty"));
        var stub = new OcrStub((_, _) => scenario switch
        {
            "unavailable" => throw new RagException("RAG_OCR_UNAVAILABLE", "OCR"),
            "error" => throw new IOException("private content"),
            "empty" => Task.FromResult(" "),
            _ => Task.FromResult(new string('x', RagFiles.MaxBytes))
        });
        var service = new RagService(_store, _model, _ => stub);
        var error = await Assert.ThrowsAsync<RagException>(() =>
            service.ImportAsync(ProjectId, input, old.Id, old.Version, default));
        Assert.Equal(code, error.Code);
        Assert.Equal(422, error.Status);
        Assert.DoesNotContain("private content", error.Message);
        Assert.True(stub.Disposed);
        Assert.Equal("failed", service.Job(input.JobId).State);
        Assert.Equal(1, _model.Calls);
        Assert.Equal(old, Assert.Single((await service.ListAsync(ProjectId, Chat, default)).Sources));
    }

    [Fact]
    public async Task CancellationDuringOcrReleasesSessionAndAllowsRetry()
    {
        using var cancel = new CancellationTokenSource();
        var input = Request("a.pdf", Scan(mixed: true));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stub = new OcrStub(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "";
        });
        var service = new RagService(_store, _model, _ => stub);
        var pending = service.ImportAsync(ProjectId, input, null, 0, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(new RagJobV1(input.JobId, "ocr", 2, 4), service.Job(input.JobId));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(stub.Disposed);
        Assert.Equal("cancelled", service.Job(input.JobId).State);
        Assert.Empty((await service.ListAsync(ProjectId, Chat, default)).Sources);
        Assert.Equal(0, _model.Calls);
        var retry = await service.ImportAsync(ProjectId, Request("a.pdf", Pdf()), null, 0, default);
        Assert.Equal(1, retry.Version);
    }
}
