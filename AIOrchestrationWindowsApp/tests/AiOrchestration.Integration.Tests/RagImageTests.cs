using System.Security.Cryptography;
using AiOrchestration.Application.Rag;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Infrastructure.Rag;
using AiOrchestration.Presentation;
using Windows.Graphics.Imaging;

namespace AiOrchestration.Integration.Tests;

public sealed class JapaneseWebpFactAttribute : FactAttribute
{
    public JapaneseWebpFactAttribute()
    {
        Skip = new JapaneseOcrFactAttribute().Skip;
        if (Skip == null && !BitmapDecoder.GetDecoderInformationEnumerator().Any(info => info.CodecId == BitmapDecoder.WebpDecoderId))
            Skip = "Requires the Windows WebP decoder.";
    }
}

public sealed partial class RagTests
{
    // Variants of RagOcrJa.png: EXIF orientation 6, transparent black lettering and lossless WebP.
    private static byte[] ImageFixture(string file)
    {
        using var stream = typeof(RagTests).Assembly.GetManifestResourceStream("AiOrchestration.Integration.Tests." + file)!;
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    [JapaneseOcrFact]
    public async Task ImageOcrReadsJpegOrientationAndPngTransparency()
    {
        await AssertImageAsync("撮影.JPG", "RagImageRotated.jpg");
        await AssertImageAsync("透過.PnG", "RagImageAlpha.png");
    }

    [JapaneseWebpFact]
    public Task ImageOcrReadsStaticWebp() => AssertImageAsync("資料.webp", "RagImage.webp");

    private async Task AssertImageAsync(string name, string resource)
    {
        var bytes = ImageFixture(resource);
        var path = Path.Combine(_root, name);
        await File.WriteAllBytesAsync(path, bytes);
        var file = Assert.Single(RagFileReader.Select(path, false, default));
        var input = await RagFileReader.ReadImportAsync(file.Path, file.Name, Chat, "test", default);
        Assert.Equal(bytes, input.Document);
        Assert.Empty(input.Text);
        var source = await _service.ImportAsync(ProjectId, input, null, 0, default);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), source.Hash);
        var calls = _model.Calls;
        Assert.Equal(source, await _service.ImportAsync(ProjectId, Request(name, bytes), source.Id, source.Version, default));
        Assert.Equal(calls, _model.Calls);

        using var reopened = new SqliteConversationRepository(Connection);
        var query = new RagQueryV1(Chat, "保存期間", [source.Id], "test");
        var hits = await new RagService(reopened, _model).SearchAsync(ProjectId, query, default);
        var hit = Assert.Single(hits);
        Assert.Contains("保存期間", hit.Text);
        Assert.StartsWith("画像（OCR） · L1", hit.Locator);
        var answer = RagEvidence.Verify("保存期間 [1]", new("STRICT", hits));
        Assert.True(Assert.Single(answer.Citations).Exact);
        Assert.Contains(name + "  画像（OCR）", answer.Body);
        await _store.DeleteAsync(ProjectId, source.Id, source.Version, default);
        await Assert.ThrowsAsync<RagException>(() => _service.SearchAsync(ProjectId, query, default));
    }

    [Fact]
    public async Task InvalidImagesAreRejectedBeforeEmbedding()
    {
        var png = ImageFixture("RagOcrJa.png");
        var jpeg = ImageFixture("RagImageRotated.jpg");
        var webp = ImageFixture("RagImage.webp");
        Assert.False(RagFiles.Allowed("a.gif"));
        Assert.False(RagFiles.Allowed("a.svg"));
        Assert.False(RagFiles.Allowed("a.png.exe"));
        var cross = await Assert.ThrowsAsync<RagException>(() =>
            _service.ImportAsync("prj_other", Request("private.jpg", png), null, 0, default));
        Assert.Equal(403, cross.Status);

        byte[] animatedPng = [.. png[..33], 0, 0, 0, 8, .. "acTL"u8, .. new byte[12], .. png[33..]];
        byte[] animatedWebp = [.. "RIFF"u8, 22, 0, 0, 0, .. "WEBPVP8X"u8, 10, 0, 0, 0, 2, .. new byte[9]];
        foreach (var bad in new[]
        {
            Request("a.jpg", png), Request("a.png", jpeg), Request("a.webp", jpeg),
            Request("bad.png", png[..^10]), Request("bad.jpg", jpeg[..^8]), Request("bad.webp", webp[..^2]),
            Request("animated.png", animatedPng), Request("animated.webp", animatedWebp)
        })
        {
            var failure = await Assert.ThrowsAsync<RagException>(() => _service.ImportAsync(ProjectId, bad, null, 0, default));
            Assert.Equal("RAG_IMAGE_INVALID", failure.Code);
            Assert.Equal(422, failure.Status);
            Assert.Equal("failed", _service.Job(bad.JobId).State);
        }
        await Assert.ThrowsAsync<RagException>(() => Import("a.jpeg", "fake"));
        await Assert.ThrowsAsync<RagException>(() => _service.ImportAsync(ProjectId,
            Request("large.png", new byte[RagFiles.MaxDocumentBytes + 1]), null, 0, default));
        // Valid 8193 x 1 white PNG, one pixel beyond the maximum width.
        var wide = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAIAEAAAABCAIAAAAW69wJAAAACXBIWXMAAAPoAAAD6AG1e1JrAAAAL0lEQVR4nO3BIQEAAAACIP+f1hNGIAUAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAHowK2Koj1qAM44AAAAASUVORK5CYII=");
        var error = await Assert.ThrowsAsync<RagException>(() =>
            _service.ImportAsync(ProjectId, Request("wide.png", wide), null, 0, default));
        Assert.Equal("RAG_IMAGE_LIMIT", error.Code);
        Assert.Equal(0, _model.Calls);
        Assert.Empty((await _service.ListAsync(ProjectId, Chat, default)).Sources);
    }

    [JapaneseOcrFact]
    public async Task ImageUpdateRetainsPreviousVersionOnCancellationAndBlankOcr()
    {
        var input = Request("資料.png", ImageFixture("RagOcrJa.png"));
        var original = await _service.ImportAsync(ProjectId, input, null, 0, default);
        Task<RagSourceV1> Update(byte[] bytes, CancellationToken token = default) =>
            _service.ImportAsync(ProjectId, Request(input.Name, bytes), original.Id, original.Version, token);
        var updated = ImageFixture("RagImageAlpha.png");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Update(updated, new(true)));
        var blank = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAIAAAAAABCAIAAAD5Kbc3AAAACXBIWXMAAAPoAAAD6AG1e1JrAAAAL0lEQVR4nO3BIQEAAAACIP+f1hFWIAUAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAPoaNJSlktBmBcMAAAAASUVORK5CYII=");
        var error = await Assert.ThrowsAsync<RagException>(() => Update(blank));
        Assert.Equal("RAG_DOCUMENT_EMPTY", error.Code);
        Assert.Equal(original, Assert.Single((await _service.ListAsync(ProjectId, Chat, default)).Sources));
        Assert.Equal(2, (await Update(updated)).Version);
    }

    [JapaneseOcrFact(localModel: true)]
    public async Task ImageFolderUsesDesktopHostAndRealEmbedding()
    {
        var endpoint = Path.Combine(_root, "endpoint.json");
        var options = new LocalHostOptions(Connection, "local-image-test-session-token-at-least-32-bytes", endpointFilePath: endpoint);
        await using var host = await LocalHostApplication.BuildAsync(options,
            ["--Rag:ExecutablePath", Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!]);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient();
        var api = await LocalHostDiscovery.ConnectAsync(http, endpoint);
        using var vm = new KnowledgeViewModel(_ => Task.FromResult<IRagClient>(api), ProjectId, Chat, null);
        await vm.OpenAsync();
        vm.Model = vm.Models.Single(m => m.Name.Contains("接続試験"));
        var dir = Directory.CreateDirectory(Path.Combine(_root, "images")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(dir, "invalid.png"), [1, 2]);
        await File.WriteAllBytesAsync(Path.Combine(dir, "写真.jpeg"), ImageFixture("RagImageRotated.jpg"));
        await File.WriteAllBytesAsync(Path.Combine(dir, "帳票.png"), ImageFixture("RagImageAlpha.png"));
        await File.WriteAllTextAsync(Path.Combine(dir, "説明.txt"), "資料の登録");
        await vm.ImportAsync(dir, true);
        Assert.Contains("invalid.png", vm.Status);
        Assert.Equal(3, vm.Rows.Count);
        vm.Query = "保存期間";
        await vm.SearchAsync();
        Assert.Contains("写真.jpeg  画像（OCR）", vm.Result);
        Assert.Contains("帳票.png  画像（OCR）", vm.Result);
        Assert.Contains("保存期間", vm.Result);
        await host.StopAsync();
    }
}
