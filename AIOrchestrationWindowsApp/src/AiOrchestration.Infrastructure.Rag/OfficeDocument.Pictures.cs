using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using AiOrchestration.Contracts.Rag;
using static AiOrchestration.Infrastructure.Rag.DocumentExtractor;

namespace AiOrchestration.Infrastructure.Rag;

internal sealed partial class OfficeDocument
{
    private readonly Dictionary<(string Part, WindowsImageOcr.Crop Crop), DocumentVisuals.Picture> _pictures = [];
    private readonly Dictionary<string, Dictionary<string, XElement>> _relationships = new(StringComparer.Ordinal);

    // Read only a relationship used by the displayed part. No disk or network URI resolution.
    private string? RelatedPart(string owner, string id, string kind, string folder)
    {
        if (!_relationships.TryGetValue(owner, out var links))
        {
            var slash = owner.LastIndexOf('/') + 1;
            var xml = Xml(owner[..slash] + "_rels/" + owner[slash..] + ".rels", "Relationships");
            links = xml.Elements(xml.Name.Namespace + "Relationship").ToDictionary(
                x => (string?)x.Attribute("Id") ?? throw new InvalidDataException(), StringComparer.Ordinal);
            _relationships.Add(owner, links);
        }
        if (!links.TryGetValue(id, out var link)) throw new InvalidDataException();
        var mode = (string?)link.Attribute("TargetMode") ?? "Internal";
        if (mode == "External") return null;
        if (mode != "Internal" || (string?)link.Attribute("Type") is not { } type ||
            !type.EndsWith("/" + kind, StringComparison.Ordinal)) throw new InvalidDataException();
        var target = (string?)link.Attribute("Target") ?? throw new InvalidDataException();
        var root = owner[..(owner.IndexOf('/') + 1)];
        // Word uses media/foo, slide and drawing parts use ../media/foo, and Excel also writes absolute part names.
        var prefix = target.StartsWith('/') ? "/" + root + folder + "/" :
            (owner.LastIndexOf('/') == owner.IndexOf('/') ? "" : "../") + folder + "/";
        if (!target.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException();
        var file = Uri.UnescapeDataString(target[prefix.Length..]);
        if (file.Length == 0 || file.StartsWith('.') || file.Any(char.IsControl) ||
            file.IndexOfAny(['/', '\\', ':', '?', '#']) >= 0) throw new InvalidDataException();
        return root + folder + "/" + file;
    }

    private void SheetPictures(XElement worksheet, string path, string name, HashSet<int> hiddenRows)
    {
        foreach (var drawing in worksheet.Elements(worksheet.Name.Namespace + "drawing"))
        {
            var part = RelatedPart(path, RelationshipId(drawing), "drawing", "drawings");
            if (part == null) continue;
            if (!part.EndsWith(".xml", StringComparison.Ordinal)) throw new InvalidDataException();
            var root = Xml(part, "wsDr");
            var ns = root.Name.Namespace;
            foreach (var anchor in root.Elements())
            {
                token.ThrowIfCancellationRequested();
                if (anchor.Name.LocalName is not ("oneCellAnchor" or "twoCellAnchor" or "absoluteAnchor")) continue;
                var label = $"シート「{name}」";
                if (anchor.Element(ns + "from")?.Element(ns + "row") is { } row)
                {
                    int index = (int)row;
                    if (index is < 0 or >= 1048576) throw new InvalidDataException();
                    if (hiddenRows.Contains(index + 1)) continue;
                    label += $" 行 {index + 1}";
                }
                Pictures(anchor, part, label);
            }
        }
    }

    private void Pictures(XElement container, string owner, string label, XElement? wordRun = null)
    {
        foreach (var picture in container.Descendants())
        {
            token.ThrowIfCancellationRequested();
            bool vml = wordRun != null && picture.Name == XName.Get("imagedata", "urn:schemas-microsoft-com:vml");
            if (!vml && (picture.Name.LocalName != "blip" || !IsNamespace(picture, "drawingml"))) continue;
            if (wordRun != null && picture.Ancestors(wordRun.Name).FirstOrDefault() != wordRun) continue;
            var id = picture.Attributes().SingleOrDefault(a => a.Name.LocalName == (vml ? "id" : "embed") &&
                a.Name.NamespaceName is "http://schemas.openxmlformats.org/officeDocument/2006/relationships"
                    or "http://purl.oclc.org/ooxml/officeDocument/relationships")?.Value;
            if (id == null || HiddenPicture(picture, container)) continue;
            var part = RelatedPart(owner, id, "image", "media");
            if (part == null || !RagFiles.IsImage(part)) continue;
            var entry = zip.GetEntry(part) ?? throw new InvalidDataException();
            if (entry.Length > RagFiles.MaxDocumentBytes) throw Limit();
            var crop = CropOf(picture.Parent?.Elements().FirstOrDefault(e => e.Name.LocalName == "srcRect"));
            if (!_pictures.TryGetValue((part, crop), out var image))
                _pictures[(part, crop)] = image = new(ct => ReadPictureAsync(entry, crop, ct));
            visuals!.Add(label, image);
        }
    }

    private static bool HiddenPicture(XElement picture, XElement container)
    {
        foreach (var node in picture.Ancestors().TakeWhile(x => x != container))
        {
            if (node.Name.LocalName == "Fallback" && node.Parent!.Elements().Any(choice =>
                choice.Name.LocalName == "Choice" && choice.Descendants().Any(x => x.Name.LocalName == "blip"))) return true;
            if (node.Name.LocalName is not ("pic" or "sp" or "grpSp" or "inline" or "anchor")) continue;
            var properties = node.Elements().FirstOrDefault(e => e.Name.LocalName is "nvPicPr" or "nvSpPr" or "nvGrpSpPr");
            var identity = properties?.Elements().FirstOrDefault(e => e.Name.LocalName == "cNvPr")
                ?? node.Elements().FirstOrDefault(e => e.Name.LocalName == "docPr");
            if (On((string?)identity?.Attribute("hidden"))) return true;
        }
        return false;
    }

    private static WindowsImageOcr.Crop CropOf(XElement? rect)
    {
        double Edge(string key)
        {
            if (rect?.Attribute(key) is not { } a) return 0;
            var value = a.Value.EndsWith('%') ? XmlConvert.ToDouble(a.Value[..^1]) / 100 : XmlConvert.ToInt32(a.Value) / 100000d;
            return double.IsFinite(value) ? Math.Clamp(value, 0, 1) : throw new InvalidDataException();
        }
        return new(Edge("l"), Edge("t"), Edge("r"), Edge("b"));
    }

    private static async Task<byte[]> ReadPictureAsync(ZipArchiveEntry entry, WindowsImageOcr.Crop crop, CancellationToken token)
    {
        var bytes = new byte[entry.Length];
        using (var stream = entry.Open())
        {
            await stream.ReadExactlyAsync(bytes, token);
            if (stream.ReadByte() != -1) throw new InvalidDataException();
        }
        return await WindowsImageOcr.PictureAsync(entry.Name, bytes, crop, token);
    }
}
