using System.IO.Compression;
using AiOrchestration.Application.Rag;
using AiOrchestration.Client;
using AiOrchestration.Contracts.Rag;
using AiOrchestration.Host;
using AiOrchestration.Infrastructure.Persistence;
using AiOrchestration.Infrastructure.Rag;
using AiOrchestration.Presentation;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Windows.Graphics.Imaging;

namespace AiOrchestration.Integration.Tests;

public sealed partial class RagTests
{
    private const string Art = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string Wml = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string Anchors = "http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing";
    private static string Links(string inner) =>
        $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{inner}</Relationships>";
    private static string Link(string id, string kind, string target, string mode = "Internal") =>
        $"<Relationship Id=\"{id}\" Type=\"{Relations}/{kind}\" Target=\"{target}\" TargetMode=\"{mode}\"/>";

    private static byte[] WithPicture(byte[] package, string folder, byte[]? image = null)
    {
        using var stream = new MemoryStream();
        stream.Write(package);
        stream.Position = 0;
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, true))
        {
            using (var data = zip.CreateEntry(folder + "/media/figure.png").Open())
                data.Write(image ?? ImageFixture("RagShapes.png"));
            using var unused = zip.CreateEntry(folder + "/media/unused.png").Open();
            unused.Write([1, 2]);
        }
        return stream.ToArray();
    }

    private static byte[] IllustratedWord(string text = "report", int count = 1,
        string target = "media/figure.png", byte[]? image = null, string crop = "")
    {
        var drawings = string.Concat(Enumerable.Repeat(
            $"<w:r><w:drawing><a:blipFill><a:blip r:embed=\"img\"/>{crop}</a:blipFill></w:drawing></w:r>", count));
        return WithPicture(Office("wordprocessingml.document", "word/document.xml", $"""
            <w:document xmlns:w="{Wml}" xmlns:r="{Relations}" xmlns:a="{Art}"><w:body>
              <w:p><w:r><w:t>{text}</w:t></w:r></w:p>
              <w:p>{drawings}</w:p>
              <w:p><w:r><w:rPr><w:vanish/></w:rPr><w:drawing><a:blip r:embed="missing"/></w:drawing></w:r>
                <w:del><w:r><w:drawing><a:blip r:embed="deleted"/></w:drawing></w:r></w:del>
                <w:r><w:drawing><a:blip r:link="web"/><a:blip r:embed="web"/></w:drawing></w:r></w:p>
            </w:body></w:document>
            """, ("word/_rels/document.xml.rels", Links(Link("img", "image", target) +
                Link("web", "image", "https://example.invalid/image.png", "External")))), "word", image);
    }

    private static byte[] IllustratedExcel(string text = "report") =>
        WithPicture(Office("spreadsheetml.sheet", "xl/workbook.xml", $"""
            <workbook xmlns="{Sheet}" xmlns:r="{Relations}"><sheets>
              <sheet name="secret" state="veryHidden" r:id="no"/><sheet name="在庫" r:id="yes"/>
            </sheets></workbook>
            """, ("xl/_rels/workbook.xml.rels", Links(Link("yes", "worksheet", "worksheets/sheet2.xml"))),
            ("xl/worksheets/sheet2.xml", $"""
            <worksheet xmlns="{Sheet}" xmlns:r="{Relations}">
              <sheetData><row r="1" hidden="1"/><row r="2"><c><v>{text}</v></c></row></sheetData>
              <drawing r:id="part"/>
            </worksheet>
            """), ("xl/worksheets/_rels/sheet2.xml.rels", Links(Link("part", "drawing", "../drawings/drawing1.xml"))),
            ("xl/drawings/drawing1.xml", $"""
            <x:wsDr xmlns:x="{Anchors}" xmlns:a="{Art}" xmlns:r="{Relations}">
              <x:oneCellAnchor><x:from><x:row>0</x:row></x:from><x:pic><a:blip r:embed="hidden"/></x:pic></x:oneCellAnchor>
              <x:twoCellAnchor><x:from><x:row>7</x:row></x:from>
                <x:pic><x:blipFill><a:blip r:embed="figure"/></x:blipFill></x:pic></x:twoCellAnchor>
            </x:wsDr>
            """), ("xl/drawings/_rels/drawing1.xml.rels", Links(Link("figure", "image", "/xl/media/figure.png")))), "xl");

    private static byte[] IllustratedSlides(string text = "report") =>
        WithPicture(Office("presentationml.presentation", "ppt/presentation.xml", $"""
            <p:presentation xmlns:p="{Slide}" xmlns:r="{Relations}"><p:sldIdLst>
              <p:sldId id="256" r:id="a"/><p:sldId id="257" r:id="b"/>
            </p:sldIdLst></p:presentation>
            """, ("ppt/_rels/presentation.xml.rels", Links(Link("a", "slide", "slides/slide2.xml") + Link("b", "slide", "slides/slide1.xml"))),
            ("ppt/slides/slide2.xml", $"""<p:sld xmlns:p="{Slide}" show="0"/>"""),
            ("ppt/slides/slide1.xml", $"""
            <p:sld xmlns:p="{Slide}" xmlns:a="{Art}" xmlns:r="{Relations}"><p:cSld><p:spTree>
              <p:sp><p:txBody><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp>
              <p:pic><p:nvPicPr><p:cNvPr hidden="1"/></p:nvPicPr><p:blipFill><a:blip r:embed="hidden"/></p:blipFill></p:pic>
              <p:pic><p:blipFill><a:blip r:embed="figure"/></p:blipFill></p:pic>
            </p:spTree></p:cSld></p:sld>
            """), ("ppt/slides/_rels/slide1.xml.rels", Links(Link("figure", "image", "../media/figure.png")))), "ppt");

    private static byte[] IllustratedPdf(bool vector = false)
    {
        using var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(600, 800).AddText("text only", 14, new PdfPoint(30, 620), font);
        var page = builder.AddPage(600, 800);
        page.AddText("report", 14, new PdfPoint(30, 620), font);
        if (vector) page.DrawCircle(new PdfPoint(250, 250), 100, 3, false);
        else page.AddPng(ImageFixture("RagShapes.png"), new PdfRectangle(50, 120, 375, 260));
        return builder.Build();
    }

    private static (string Name, byte[] Bytes, string Location)[] IllustratedDocuments(string text = "report") =>
    [
        ("manual.docx", IllustratedWord(text), "段落 2"),
        ("stock.xlsx", IllustratedExcel(text), "シート「在庫」 行 8"),
        ("slides.pptx", IllustratedSlides(text), "スライド 2"),
        ("mixed.pdf", IllustratedPdf(), "ページ 2")
    ];

    [Fact]
    public async Task DocumentVisionKeepsTextAndVisibleLocationsAcrossRestart()
    {
        var vision = new Vision();
        var service = new RagService(_store, _model, vision: vision);
        using var reopened = new SqliteConversationRepository(Connection);
        var read = new RagService(reopened, _model);
        foreach (var (name, bytes, location) in IllustratedDocuments())
        {
            int calls = vision.Calls;
            var input = Request(name, bytes) with { VisionModelId = "first" };
            var source = await service.ImportAsync(ProjectId, input, null, 0, default);
            Assert.Equal(calls + 1, vision.Calls);
            if (name.EndsWith(".pdf", StringComparison.Ordinal))
            {
                using var stream = new MemoryStream(vision.Image).AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(stream);
                Assert.InRange(decoder.PixelWidth / (double)decoder.PixelHeight, 2.29, 2.36);
            }
            var hits = await read.SearchAsync(ProjectId, new(Chat, "赤い円", [source.Id], "test"), default);
            var hit = Assert.Single(hits, h => h.IsVision);
            Assert.Contains(location + " · 図 1", hit.Locator);
            Assert.Contains(hits, h => !h.IsVision && h.Text.Contains("report"));
            Assert.False(Assert.Single(RagEvidence.Verify(hit.Text + " [1]", new("AUTO", [hit])).Citations).Exact);
            var strict = await read.SnapshotAsync(ProjectId, Chat, "report", new("STRICT", [source.Id], "test"), default);
            Assert.DoesNotContain(hit.ChunkId, strict.ChunkIds);
            Assert.NotEmpty(strict.ChunkIds);
            var replay = input with { JobId = Guid.NewGuid().ToString("N") };
            Assert.Equal(source, await service.ImportAsync(ProjectId, replay, source.Id, source.Version, default));
            Assert.Equal(calls + 1, vision.Calls);
            var plain = await service.ImportAsync(ProjectId, Request(name, bytes), source.Id, source.Version, default);
            Assert.Equal(2, plain.Version);
            Assert.Null(plain.VisionModelId);
            Assert.Equal(source.Chunks - 1, plain.Chunks);
        }
    }

    [Fact]
    public async Task DocumentVisionAllowsPictureOnlyOfficeDocumentsAndCrops()
    {
        var vision = new Vision();
        var service = new RagService(_store, _model, vision: vision);
        foreach (var (name, bytes, _) in IllustratedDocuments("").Take(3))
        {
            var input = Request(name, bytes);
            await Assert.ThrowsAsync<RagException>(() => service.ImportAsync(ProjectId, input, null, 0, default));
            var item = await service.ImportAsync(ProjectId, Request(name, bytes) with { VisionModelId = "first" }, null, 0, default);
            Assert.Equal(1, item.Chunks);
        }
        var cropped = IllustratedWord(crop: "<a:srcRect r=\"50000\"/>");
        await service.ImportAsync(ProjectId, Request("crop.docx", cropped) with { VisionModelId = "first" }, null, 0, default);
        using var stream = new MemoryStream(vision.Image).AsRandomAccessStream();
        var bitmap = await BitmapDecoder.CreateAsync(stream);
        Assert.Equal(325u, bitmap.PixelWidth);
        Assert.Equal(280u, bitmap.PixelHeight);
    }

    [Fact]
    public async Task DocumentVisionPreservesEachPlacementAndRollsBackOnLaterFailure()
    {
        using var builder = new PdfDocumentBuilder();
        var page = builder.AddPage(600, 800);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        page.AddText("report", 14, new PdfPoint(30, 620), font);
        page.AddPng(ImageFixture("RagShapes.png"), new PdfRectangle(50, 120, 375, 260));
        page.AddPng(ImageFixture("RagOcrJa.png"), new PdfRectangle(50, 400, 550, 540));
        var bytes = builder.Build();
        var vision = new Vision();
        var service = new RagService(_store, _model, vision: vision);
        var original = await service.ImportAsync(ProjectId, Request("two.pdf", bytes), null, 0, default);
        Task<RagSourceV1> Update() => service.ImportAsync(ProjectId, Request("two.pdf", bytes) with
            { VisionModelId = "first" }, original.Id, original.Version, default);
        vision.OnCall = () => vision.Caption = vision.Calls == 2 ? "" : "first";
        Assert.Equal("RAG_VISION_OUTPUT", (await Assert.ThrowsAsync<RagException>(Update)).Code);
        Assert.Equal(original, Assert.Single((await _store.ListAsync(ProjectId, default)).Sources));
        vision.OnCall = () => vision.Caption = vision.Calls == 3 ? "first" : "second";
        var updated = await Update();
        var hits = await service.SearchAsync(ProjectId, new(Chat, "report", [updated.Id], "test"), default);
        Assert.Contains(hits, h => h.IsVision && h.Text == "first" && h.Locator.Contains("ページ 1 · 図 1"));
        Assert.Contains(hits, h => h.IsVision && h.Text == "second" && h.Locator.Contains("ページ 1 · 図 2"));
    }

    [Fact]
    public async Task DocumentVisionPdfOcrAndVectorPagesAreDistinct()
    {
        var vision = new Vision();
        var service = new RagService(_store, _model, _ => new OcrStub((_, _) => Task.FromResult("保存期間")), vision);
        var source = await service.ImportAsync(ProjectId, Request("scan.pdf", Scan()) with { VisionModelId = "first" }, null, 0, default);
        var hits = await service.SearchAsync(ProjectId, new(Chat, "保存期間", [source.Id], "test"), default);
        Assert.Contains(hits, hit => hit.IsVision && hit.Locator.Contains("ページ 1"));
        Assert.Contains(hits, hit => !hit.IsVision && hit.Locator.Contains("ページ 1（OCR）"));
        var vector = await service.ImportAsync(ProjectId, Request("vector.pdf", IllustratedPdf(true)) with { VisionModelId = "first" }, null, 0, default);
        Assert.Equal(3, vector.Chunks);
        var noOcr = new RagService(_store, _model, _ => throw new RagException("RAG_OCR_UNAVAILABLE", "OCR"), vision);
        var caption = await noOcr.ImportAsync(ProjectId, Request("only.pdf", Scan()) with { VisionModelId = "first" }, null, 0, default);
        Assert.Equal(1, caption.Chunks);
    }

    [Fact]
    public async Task DocumentVisionBoundsDuplicateWorkAndRejectsInvalidOrCancelledUpdates()
    {
        var vision = new Vision();
        var service = new RagService(_store, _model, vision: vision);
        var first = await service.ImportAsync(ProjectId, Request("multi.docx", Word("旧版")), null, 0, default);
        Task<RagSourceV1> Update(byte[] bytes, CancellationToken token = default) =>
            service.ImportAsync(ProjectId, Request(first.Name, bytes) with { VisionModelId = "first" }, first.Id, first.Version, token);
        var bad = Request(first.Name, IllustratedWord()) with { VisionModelId = "first", ChatId = "cht_other" };
        await Assert.ThrowsAsync<RagException>(() => service.ImportAsync(ProjectId, bad, first.Id, first.Version, default));
        foreach (var target in new[] { "../media/figure.png", "media/%2e%2e%2ffigure.png", "media/missing.png", "https://example.invalid/x.png" })
            await Assert.ThrowsAsync<RagException>(() => Update(IllustratedWord(target: target)));
        await Assert.ThrowsAsync<RagException>(() => Update(IllustratedWord(image: [1, 2, 3])));
        Assert.Equal("RAG_DOCUMENT_LIMIT", (await Assert.ThrowsAsync<RagException>(() => Update(IllustratedWord(count: 65)))).Code);
        Assert.Equal(0, vision.Calls);
        using var cancel = new CancellationTokenSource();
        vision.OnCall = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Update(IllustratedWord(), cancel.Token));
        vision.OnCall = null;
        vision.Caption = "";
        await Assert.ThrowsAsync<RagException>(() => Update(IllustratedWord()));
        Assert.Equal(first, Assert.Single((await _store.ListAsync(ProjectId, default)).Sources));
        vision.Caption = "circle";
        var final = Request(first.Name, IllustratedWord(count: 64)) with { VisionModelId = "first" };
        RagJobV1? job = null;
        vision.OnCall = () => job = service.Job(final.JobId);
        var before = vision.Calls;
        var source = await service.ImportAsync(ProjectId, final, first.Id, first.Version, default);
        Assert.Equal(before + 1, vision.Calls);
        Assert.Equal(65, source.Chunks);
        Assert.Equal(new RagJobV1(final.JobId, "vision", 0, 64), job);
    }

    [RagVisionFact]
    public async Task DocumentVisionRealFolderThroughDesktopHostAndLocalModels()
    {
        var endpoint = Path.Combine(_root, "endpoint.json");
        var options = new LocalHostOptions(Connection, "local-doc-vision-test-session-token-at-least-32-bytes", endpointFilePath: endpoint);
        await using var host = await LocalHostApplication.BuildAsync(options,
            ["--Rag:ExecutablePath", Environment.GetEnvironmentVariable("AO_TEST_STATUS_SERVER")!]);
        await host.StartAsync();
        await using var registration = await LocalHostEndpointPublisher.PublishAsync(host, options);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var api = await LocalHostDiscovery.ConnectAsync(http, endpoint);
        using var vm = new KnowledgeViewModel(_ => Task.FromResult<IRagClient>(api), ProjectId, Chat, null);
        await vm.OpenAsync();
        vm.Model = vm.Models.Single(m => m.Name.Contains("接続試験"));
        var id = Environment.GetEnvironmentVariable("AO_TEST_SMOLVLM_ID");
        vm.VisionModel = vm.VisionOptions.Single(m => m.Id == id);
        var dir = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        var documents = IllustratedDocuments();
        foreach (var (name, bytes, _) in documents)
            await File.WriteAllBytesAsync(Path.Combine(dir, name), bytes);
        await File.WriteAllTextAsync(Path.Combine(dir, "memo.txt"), "test");
        await vm.ImportAsync(dir, true);
        Assert.Contains("5 件を登録", vm.Status);
        Assert.Null(vm.Rows.Single(row => row.Title.EndsWith(".txt", StringComparison.Ordinal)).Source.VisionModelId);
        foreach (var (name, _, location) in documents)
        {
            var source = vm.Rows.Single(row => row.Title == "docs/" + name).Source;
            Assert.Equal(id, source.VisionModelId);
            var hits = await api.SearchAsync(ProjectId, new(Chat, "red circle", [source.Id], source.ProfileId), default);
            var caption = Assert.Single(hits, h => h.IsVision);
            Assert.Contains(location, caption.Locator);
            Assert.Contains("red", caption.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("blue", caption.Text, StringComparison.OrdinalIgnoreCase);
        }
        await host.StopAsync();
    }
}
