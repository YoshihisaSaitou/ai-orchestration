using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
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

namespace AiOrchestration.Integration.Tests;

public sealed partial class RagTests
{
    private const string Relations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Slide = "http://schemas.openxmlformats.org/presentationml/2006/main";

    private static byte[] Pdf(bool blank = false)
    {
        using var builder = new PdfDocumentBuilder();
        builder.AddPage(600, 800);
        if (!blank)
        {
            var font = builder.AddStandard14Font(Standard14Font.Helvetica);
            builder.AddPage(600, 800).AddText("Archival policy", 12, new PdfPoint(30, 600), font);
        }
        return builder.Build();
    }

    private static byte[] Office(string type, string main, string xml, params (string Path, string Content)[] extra)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open());
                writer.Write(content);
            }
            Add("[Content_Types].xml", $"""
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Override PartName="/{main}" ContentType="application/vnd.openxmlformats-officedocument.{type}.main+xml"/>
                </Types>
                """);
            Add(main, xml);
            foreach (var (path, content) in extra) Add(path, content);
        }
        return stream.ToArray();
    }

    private static byte[] Word(string value, string prefix = "") =>
        Office("wordprocessingml.document", "word/document.xml", prefix + $"""
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
              <w:p/><w:tbl><w:tr><w:tc><w:p>
                <w:r><w:t>日次</w:t></w:r><w:r><w:t>{value}</w:t></w:r>
                <w:r><w:rPr><w:vanish/></w:rPr><w:t>除外</w:t></w:r>
              </w:p></w:tc></w:tr></w:tbl>
            </w:body></w:document>
            """);

    private static byte[] Workbook(string target = "/xl/worksheets/sheet2.xml") =>
        Office("spreadsheetml.sheet", "xl/workbook.xml", $"""
            <workbook xmlns="{Sheet}" xmlns:r="{Relations}"><sheets>
              <sheet name="秘密" state="veryHidden" r:id="hidden"/>
              <sheet name="在庫" r:id="visible"/>
            </sheets></workbook>
            """, ("xl/_rels/workbook.xml.rels", $"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="visible" Type="{Relations}/worksheet" Target="{target}"/>
              <Relationship Id="hidden" Type="{Relations}/worksheet" Target="worksheets/sheet1.xml"/>
            </Relationships>
            """), ("xl/sharedStrings.xml", $"""
            <sst xmlns="{Sheet}"><si><r><t>部</t></r><r><t>品</t></r><rPh><t>除外</t></rPh></si></sst>
            """), ("xl/worksheets/sheet1.xml", $"""
            <worksheet xmlns="{Sheet}"><sheetData><row><c><v>除外</v></c></row></sheetData></worksheet>
            """), ("xl/worksheets/sheet2.xml", $"""
            <worksheet xmlns="{Sheet}"><sheetData>
              <row r="2" hidden="1"><c><v>除外</v></c></row>
              <row r="9"><c r="A9" t="s"><v>0</v></c><c r="B9" t="inlineStr"><is><t>青色</t></is></c>
              <c r="C9"><v>5</v></c><c r="D9" t="b"><v>1</v></c><c r="E9"><f>C9*2</f><v>10</v></c>
              <c r="F9"><f>除外</f></c></row>
            </sheetData></worksheet>
            """));

    private static byte[] PresentationFile() =>
        Office("presentationml.presentation", "ppt/presentation.xml", $"""
            <p:presentation xmlns:p="{Slide}" xmlns:r="{Relations}"><p:sldIdLst>
              <p:sldId id="256" r:id="second"/><p:sldId id="257" r:id="first"/>
            </p:sldIdLst></p:presentation>
            """, ("ppt/_rels/presentation.xml.rels", $"""
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="first" Type="{Relations}/slide" Target="slides/slide1.xml"/>
              <Relationship Id="second" Type="{Relations}/slide" Target="slides/slide2.xml"/>
            </Relationships>
            """), ("ppt/slides/slide2.xml", $"""
            <p:sld xmlns:p="{Slide}" show="0"><p:cSld><p:spTree>除外</p:spTree></p:cSld></p:sld>
            """), ("ppt/slides/slide1.xml", $"""
            <p:sld xmlns:p="{Slide}" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
              <p:cSld><p:spTree>
                <p:sp><p:txBody><a:p><a:r><a:t>概</a:t></a:r><a:r><a:t>要</a:t></a:r></a:p></p:txBody></p:sp>
                <p:graphicFrame><a:tbl><a:tr><a:tc><a:txBody><a:p><a:r><a:t>予算</a:t></a:r></a:p></a:txBody></a:tc></a:tr></a:tbl></p:graphicFrame>
              </p:spTree></p:cSld>
            </p:sld>
            """));

    private static (string Name, byte[] Bytes, string Locator, string Expected)[] Documents() =>
    [
        ("guide.PDF", Pdf(), "ページ 2", "Archival policy"),
        ("manual.docx", Word("保存"), "段落 2", "日次保存"),
        ("stock.xlsx", Workbook(), "シート「在庫」 行 9", "A9=部品\tB9=青色\tC9=5\tD9=TRUE\tE9=10"),
        ("plan.pptx", PresentationFile(), "スライド 2", "概要\n予算")
    ];

    [Fact]
    public async Task DocumentsPreserveHashLocationsAndCitationsAfterRestart()
    {
        using var restarted = new SqliteConversationRepository(Connection);
        var search = new RagService(restarted, _model);
        foreach (var (name, bytes, location, expected) in Documents())
        {
            var path = Path.Combine(_root, name);
            await File.WriteAllBytesAsync(path, bytes);
            var file = Assert.Single(RagFileReader.Select(path, false, default));
            var request = await RagFileReader.ReadImportAsync(file.Path, file.Name, Chat, "test", default);
            Assert.Equal("", request.Text);
            Assert.Equal(bytes, request.Document);
            var source = await _service.ImportAsync(ProjectId, request, null, 0, default);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), source.Hash);
            var calls = _model.Calls;
            Assert.Equal(source, await _service.ImportAsync(ProjectId, request with { JobId = Guid.NewGuid().ToString("N") },
                source.Id, source.Version, default));
            Assert.Equal(calls, _model.Calls);
            var query = new RagQueryV1(Chat, expected, [source.Id], "test");
            var hit = Assert.Single(await search.SearchAsync(ProjectId, query, default));
            Assert.StartsWith(location + " · L", hit.Locator);
            Assert.Equal(expected, hit.Text);
            Assert.True(Assert.Single(RagEvidence.Verify(expected.Split('\n')[0] + " [1]", new("STRICT", [hit])).Citations).Exact);
        }
    }

    private static RagImportV1 Request(string name, byte[] bytes) =>
        new(Chat, name, "", "test", Guid.NewGuid().ToString("N")) { Document = bytes };

    [Fact]
    public async Task RejectInvalidDocumentsBeforeEmbeddingAndKeepLastGoodRevision()
    {
        var first = await _service.ImportAsync(ProjectId, Request("a.docx", Word("保存")), null, 0, default);
        Task<RagSourceV1> Update(byte[] bytes, CancellationToken token = default) =>
            _service.ImportAsync(ProjectId, Request(first.Name, bytes), first.Id, first.Version, token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Update(Word("変更"), new(true)));
        await Assert.ThrowsAsync<RagException>(() => Update([1, 2]));
        await Assert.ThrowsAsync<RagException>(() => Update(Workbook()));
        await Assert.ThrowsAsync<RagException>(() => Update(Word("test", "<!DOCTYPE document>")));
        Assert.Equal("RAG_DOCUMENT_LIMIT", (await Assert.ThrowsAsync<RagException>(() =>
            Update(Word(new string('漢', RagFiles.MaxBytes / 3))))).Code);
        Assert.Equal("RAG_DOCUMENT_LIMIT", (await Assert.ThrowsAsync<RagException>(() =>
            Update(Word(new string('x', 8 * RagFiles.MaxBytes))))).Code);
        var empty = Request("blank.pdf", Pdf(true));
        var error = await Assert.ThrowsAsync<RagException>(() => _service.ImportAsync(ProjectId, empty, null, 0, default));
        Assert.Contains("OCR", error.Message);
        Assert.Equal("failed", _service.Job(empty.JobId).State);
        foreach (var bad in new[]
        {
            Request("bad.pdf", "%PDF-1.4"u8.ToArray()), Request("bad.pptx", [1, 2, 3]),
            Request("bad.xlsx", Workbook("../outside.xml")), Request("bad.xlsx", Workbook("https://invalid.example/data.xml")),
            Request("bad.pdf", new byte[RagFiles.MaxDocumentBytes + 1]), Request("bad.md", Pdf()),
            Request("bad.docx", Word("本文")) with { Text = "偽の本文" }
        })
            await Assert.ThrowsAsync<RagException>(() => _service.ImportAsync(ProjectId, bad, null, 0, default));
        await Assert.ThrowsAsync<RagException>(() => Import("bad.docx", "fake"));
        await Assert.ThrowsAsync<RagException>(() => _service.ImportAsync("prj_other", Request("bad.docx", Word("本文")), null, 0, default));
        Assert.Equal(1, _model.Calls);
        Assert.Equal(first, Assert.Single((await _service.ListAsync(ProjectId, Chat, default)).Sources));
        Assert.Equal("日次保存", Assert.Single(await _service.SearchAsync(ProjectId, new(Chat, "保存", [first.Id], "test"), default)).Text);
        Assert.Equal(2, (await Update(Word("変更"))).Version);
    }

    [Fact]
    public async Task FolderIgnoresLockFilesAndOldFormatsAndKeepsTextContract()
    {
        foreach (var name in new[] { "~$abc.docx", "old.doc", "old.xls", "old.ppt", "macro.xlsm", "a.md" })
            await File.WriteAllTextAsync(Path.Combine(_root, name), "本文");
        var file = Assert.Single(RagFileReader.Select(_root, true, default));
        var input = await RagFileReader.ReadImportAsync(file.Path, file.Name, Chat, "test", default);
        Assert.Equal("本文", input.Text);
        Assert.DoesNotContain("Document", JsonSerializer.Serialize(input));
    }

    [Fact]
    public async Task GroupedParagraphsPreserveOriginalRangeAndRejectEmptyOrOversizedPackages()
    {
        var contents = Word("保存</w:t></w:r></w:p><w:p><w:r><w:t>再開");
        var item = await _service.ImportAsync(ProjectId, Request("test.docx", contents), null, 0, default);
        var hit = Assert.Single(await _service.SearchAsync(ProjectId, new(Chat, "再開", [item.Id], "test"), default));
        Assert.StartsWith("段落 2–3", hit.Locator);
        Assert.Equal("日次保存\n再開", hit.Text);
        var callsAfterSearch = _model.Calls;
        var blank = Office("wordprocessingml.document", "word/document.xml",
            """<document xmlns="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><body/></document>""");
        var error = await Assert.ThrowsAsync<RagException>(() =>
            _service.ImportAsync(ProjectId, Request("empty.docx", blank), null, 0, default));
        Assert.Equal("RAG_DOCUMENT_EMPTY", error.Code);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            for (int i = 0; i <= 4096; i++) zip.CreateEntry($"part{i}");
        error = await Assert.ThrowsAsync<RagException>(() =>
            _service.ImportAsync(ProjectId, Request("huge.docx", buffer.ToArray()), null, 0, default));
        Assert.Equal("RAG_DOCUMENT_LIMIT", error.Code);
        Assert.Equal(callsAfterSearch, _model.Calls);
    }

    [RagLocalFact]
    public async Task FolderThroughDesktopClientAndRealHostReportsBadFilesAndSearchesAllFourFormats()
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
        var folder = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(folder, "blank.pdf"), Pdf(true));
        var fixtures = Documents();
        foreach (var (name, bytes, _, _) in fixtures)
            await File.WriteAllBytesAsync(Path.Combine(folder, name), bytes);
        await vm.ImportAsync(folder, true);
        Assert.Contains("4 件を登録", vm.Status);
        Assert.Contains("blank.pdf", vm.Status);
        Assert.Contains("OCR", vm.Status);
        Assert.Equal(4, vm.Rows.Count);
        vm.Query = "保存";
        await vm.SearchAsync();
        foreach (var (name, _, location, _) in fixtures)
            Assert.Contains(name + "  " + location, vm.Result);
        await vm.ImportAsync(folder, true);
        Assert.Contains("4 件を登録", vm.Status);
        Assert.All(vm.Rows, row => Assert.Equal(1, row.Source.Version));
        await File.WriteAllBytesAsync(Path.Combine(folder, "manual.docx"), Word("更新"));
        await vm.ImportAsync(folder, true);
        Assert.Equal(2, vm.Rows.Single(row => row.Title.EndsWith("manual.docx", StringComparison.Ordinal)).Source.Version);
        var cancelFile = Path.Combine(_root, "cancel.docx");
        await File.WriteAllBytesAsync(cancelFile, Word("取消"));
        vm.PropertyChanged += (_, _) =>
        {
            if (!vm.Status.StartsWith("登録中", StringComparison.Ordinal)) return;
            Assert.False(vm.Ready);
            vm.Cancel();
        };
        await vm.ImportAsync(cancelFile, false);
        Assert.Contains("中断", vm.Status);
        Assert.True(vm.Ready);
        await vm.OpenAsync();
        Assert.Equal(4, vm.Rows.Count);
        vm.Dispose();
        await vm.ImportAsync(cancelFile, false);
        Assert.Equal(4, (await api.LibraryAsync(ProjectId, Chat, default)).Sources.Length);
        await host.StopAsync();
    }
}
