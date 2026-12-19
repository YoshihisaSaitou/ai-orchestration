using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using AiOrchestration.Contracts.Rag;
using static AiOrchestration.Infrastructure.Rag.DocumentExtractor;

namespace AiOrchestration.Infrastructure.Rag;

internal sealed partial class OfficeDocument(ZipArchive zip, DocumentVisuals? visuals, CancellationToken token)
{
    private const int MaxXml = 8 * RagFiles.MaxBytes;
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);

    public static IEnumerable<Block> Read(string extension, ZipArchive zip, DocumentVisuals? visuals, CancellationToken token)
    {
        if (zip.Entries.Count > 4096) throw Limit();
        long remaining = 64L * RagFiles.MaxBytes;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Length > remaining) throw Limit();
            remaining -= entry.Length;
            if (!names.Add(entry.FullName) || entry.FullName.StartsWith('/') ||
                entry.FullName.IndexOfAny(['\\', ':']) >= 0 || entry.FullName.Split('/').Contains("..") ||
                entry.Name.Equals("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
        }

        var (path, kind, root) = extension switch
        {
            ".docx" => ("word/document.xml", "wordprocessingml.document", "document"),
            ".xlsx" => ("xl/workbook.xml", "spreadsheetml.sheet", "workbook"),
            ".pptx" => ("ppt/presentation.xml", "presentationml.presentation", "presentation"),
            _ => throw new InvalidDataException()
        };
        var reader = new OfficeDocument(zip, visuals, token);
        var types = reader.Xml("[Content_Types].xml", "Types");
        if (!types.Elements(types.Name.Namespace + "Override").Any(x =>
            (string?)x.Attribute("PartName") == "/" + path &&
            (string?)x.Attribute("ContentType") == $"application/vnd.openxmlformats-officedocument.{kind}.main+xml"))
            throw new InvalidDataException();
        var main = reader.Xml(path, root);
        if (!IsNamespace(main, kind.Split('.')[0])) throw new InvalidDataException();
        var blocks = extension switch
        {
            ".docx" => reader.Paragraphs(main),
            ".xlsx" => reader.Rows(main),
            _ => reader.Slides(main)
        };
        foreach (var block in blocks) yield return block;
    }

    private static bool IsNamespace(XElement element, string schema) =>
        element.Name.NamespaceName == $"http://schemas.openxmlformats.org/{schema}/2006/main" ||
        element.Name.NamespaceName == $"http://purl.oclc.org/ooxml/{schema}/main";

    private XElement Xml(string path, string root)
    {
        token.ThrowIfCancellationRequested();
        if (!_read.Add(path)) throw new InvalidDataException();
        var entry = zip.GetEntry(path) ?? throw new InvalidDataException();
        if (entry.Length > MaxXml) throw Limit();
        using var source = entry.Open();
        var bytes = new byte[entry.Length];
        source.ReadExactly(bytes);
        if (source.ReadByte() != -1) throw new InvalidDataException();
        using var stream = new MemoryStream(bytes, writable: false);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxXml
        };
        // Reject excessive nesting before walking paragraph ancestors or nested text runs.
        using (var check = XmlReader.Create(stream, settings))
            while (check.Read())
            {
                if (check.Depth > 128) throw Limit();
                token.ThrowIfCancellationRequested();
            }
        stream.Position = 0;
        using var reader = XmlReader.Create(stream, settings);
        var element = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
        return element?.Name.LocalName == root ? element : throw new InvalidDataException();
    }

    private static bool On(string? value) => value is "1" or "true" or "on";

    private IEnumerable<Block> Paragraphs(XElement document)
    {
        var w = document.Name.Namespace;
        var body = document.Element(w + "body") ?? throw new InvalidDataException();
        int index = 0;
        foreach (var p in body.Descendants(w + "p"))
        {
            token.ThrowIfCancellationRequested();
            index++;
            if (p.Ancestors(w + "del").Any()) continue;
            var text = new StringBuilder();
            foreach (var run in p.Descendants(w + "r"))
            {
                if (run.Ancestors(w + "p").First() != p || run.Ancestors(w + "del").Any()) continue;
                var hidden = run.Element(w + "rPr")?.Element(w + "vanish");
                if (hidden != null && On((string?)hidden.Attribute(w + "val") ?? "1")) continue;
                if (visuals != null)
                    Pictures(run, "word/document.xml", $"段落 {index}", run);
                foreach (var item in run.Elements())
                {
                    if (item.Name == w + "t") text.Append(item.Value);
                    else if (item.Name == w + "tab") text.Append('\t');
                    else if (item.Name == w + "br" || item.Name == w + "cr") text.Append('\n');
                }
            }
            yield return new(text.ToString(), "段落", index, Group: true);
        }
    }

    // Resolve only internal worksheet/slide parts. Never open a relationship as a file or URL.
    private Dictionary<string, string> Parts(string path, string kind, string folder)
    {
        var root = Xml(path, "Relationships");
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rel in root.Elements(root.Name.Namespace + "Relationship"))
        {
            if ((string?)rel.Attribute("Type") is not { } type || !type.EndsWith("/" + kind, StringComparison.Ordinal)) continue;
            var target = (string?)rel.Attribute("Target") ?? throw new InvalidDataException();
            var part = target.StartsWith('/') ? target[1..] : path[..(path.IndexOf('/') + 1)] + target;
            if (((string?)rel.Attribute("TargetMode") ?? "Internal") != "Internal" ||
                !part.StartsWith(folder, StringComparison.Ordinal) || !part.EndsWith(".xml", StringComparison.Ordinal) ||
                part[folder.Length..].IndexOfAny(['/', '\\', ':']) >= 0)
                throw new InvalidDataException();
            parts.Add((string?)rel.Attribute("Id") ?? throw new InvalidDataException(), part);
        }
        return parts;
    }

    private static string RelationshipId(XElement element) =>
        element.Attributes().Single(a => a.Name.LocalName == "id" && a.Name.Namespace != XNamespace.None).Value;

    private static string RichText(XElement item)
    {
        var s = item.Name.Namespace;
        return string.Concat(item.Elements().Select(e => e.Name == s + "t" ? e.Value :
            e.Name == s + "r" ? e.Element(s + "t")?.Value : null));
    }

    private IEnumerable<Block> Rows(XElement workbook)
    {
        var s = workbook.Name.Namespace;
        var sheets = workbook.Element(s + "sheets") ?? throw new InvalidDataException();
        var parts = Parts("xl/_rels/workbook.xml.rels", "worksheet", "xl/worksheets/");
        string[] shared = zip.GetEntry("xl/sharedStrings.xml") == null ? [] :
            Xml("xl/sharedStrings.xml", "sst").Elements(s + "si").Select(RichText).ToArray();
        foreach (var sheet in sheets.Elements(s + "sheet"))
        {
            if ((string?)sheet.Attribute("state") is "hidden" or "veryHidden") continue;
            var name = (string?)sheet.Attribute("name") ?? throw new InvalidDataException();
            if (name.Length is 0 or > 64 || name.Any(char.IsControl)) throw new InvalidDataException();
            var path = parts[RelationshipId(sheet)];
            var worksheet = Xml(path, "worksheet");
            var data = worksheet.Element(s + "sheetData") ?? throw new InvalidDataException();
            var hiddenRows = new HashSet<int>();
            int index = 0;
            foreach (var row in data.Elements(s + "row"))
            {
                token.ThrowIfCancellationRequested();
                index = (int?)row.Attribute("r") ?? index + 1;
                if (index is < 1 or > 1048576) throw new InvalidDataException();
                if (On((string?)row.Attribute("hidden")))
                {
                    if (visuals != null) hiddenRows.Add(index);
                    continue;
                }
                var text = new StringBuilder();
                foreach (var cell in row.Elements(s + "c"))
                {
                    var value = cell.Element(s + "v")?.Value;
                    value = (string?)cell.Attribute("t") switch
                    {
                        "inlineStr" => cell.Element(s + "is") is { } item ? RichText(item) : null,
                        "s" when !string.IsNullOrEmpty(value) => shared[XmlConvert.ToInt32(value)],
                        "b" when !string.IsNullOrEmpty(value) => XmlConvert.ToBoolean(value) ? "TRUE" : "FALSE",
                        _ => value
                    };
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    if (text.Length > 0) text.Append('\t');
                    if (cell.Attribute("r") is { } address) text.Append(address.Value).Append('=');
                    if (value.Length > RagFiles.MaxBytes - text.Length) throw Limit();
                    text.Append(value);
                }
                yield return new(text.ToString(), $"シート「{name}」 行", index, Group: true);
            }
            if (visuals != null) SheetPictures(worksheet, path, name, hiddenRows);
        }
    }

    private IEnumerable<Block> Slides(XElement presentation)
    {
        var p = presentation.Name.Namespace;
        var ids = presentation.Element(p + "sldIdLst") ?? throw new InvalidDataException();
        var parts = Parts("ppt/_rels/presentation.xml.rels", "slide", "ppt/slides/");
        int index = 0;
        foreach (var id in ids.Elements(p + "sldId"))
        {
            index++;
            var path = parts[RelationshipId(id)];
            var slide = Xml(path, "sld");
            if ((string?)slide.Attribute("show") is "0" or "false" or "off") continue;
            var shapes = slide.Element(p + "cSld")?.Element(p + "spTree") ?? throw new InvalidDataException();
            if (visuals != null) Pictures(shapes, path, $"スライド {index}");
            var paragraphs = shapes.Descendants().Where(x => x.Name.LocalName == "p" && IsNamespace(x, "drawingml"));
            yield return new(string.Join('\n', paragraphs.Select(x =>
                string.Concat(x.Descendants(x.Name.Namespace + "t").Select(t => t.Value)))), "スライド", index);
        }
    }
}
