using System.IO.Compression;
using System.Text;
using AiOrchestration.Application.Rag;
using AiOrchestration.Contracts.Rag;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace AiOrchestration.Infrastructure.Rag;

internal static class DocumentExtractor
{
    internal readonly record struct Block(string Text, string Label, int? Number, bool Group = false, bool Ocr = false);

    public static async Task<IReadOnlyList<(string Text, string Locator)>> ExtractAsync(string name, byte[] bytes,
        Func<byte[], IPdfOcr>? createOcr, Action<int, int> progress, CancellationToken token,
        string? visionId = null, Func<byte[], int, int, Task<string>>? describe = null,
        int textLimit = RagFiles.MaxBytes)
    {
        var pdf = Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        try
        {
            token.ThrowIfCancellationRequested();
            var chunks = new List<(string, string)>();
            var buffer = new StringBuilder();
            int? first = null, last = null;
            int remaining = textLimit;
            string label = "";
            bool recognized = false;

            void Flush()
            {
                if (buffer.Length == 0) return;
                var location = first == null ? label : first == last ? $"{label} {first}" : $"{label} {first}–{last}";
                if (recognized) location += "（OCR）";
                foreach (var (text, line) in RagService.Split(buffer.ToString()))
                {
                    token.ThrowIfCancellationRequested();
                    if (chunks.Count >= RagFiles.MaxChunks) throw Limit();
                    chunks.Add((text, $"{location} · {line}"));
                }
                buffer.Clear();
            }

            void Add(Block block)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(block.Text)) return;
                if (block.Text.Contains('\0')) throw new InvalidDataException();
                if (!block.Group || block.Label != label || buffer.Length + block.Text.Length >= 512)
                    Flush();
                remaining -= Encoding.UTF8.GetByteCount(block.Text) + (buffer.Length == 0 ? 0 : 1);
                if (remaining < 0) throw Limit();
                if (buffer.Length == 0)
                {
                    label = block.Label;
                    recognized = block.Ocr;
                    first = block.Number;
                }
                else buffer.Append('\n');
                buffer.Append(block.Text);
                last = block.Number;
            }
            var visuals = visionId != null && describe != null ? new DocumentVisuals(visionId, describe) : null;
            if (RagFiles.IsImage(name))
            {
                progress(0, 1);
                var (text, jpeg) = await WindowsImageOcr.ReadAsync(name, bytes, describe != null, token);
                if (describe == null && string.IsNullOrWhiteSpace(text))
                    throw new RagException("RAG_DOCUMENT_EMPTY", "画像に読み取れる文字がありません。向き・解像度・OCR の認識言語を確認してください。");
                Add(new(text, "画像", null, Ocr: true));
                if (visuals != null)
                {
                    visuals.Add("", new(_ => Task.FromResult(jpeg!)));
                    await visuals.AnalyzeAsync(Add, token);
                }
            }
            else if (pdf)
                await ReadPdfAsync(bytes, createOcr, progress, Add, visuals, token);
            else
            {
                using var stream = new MemoryStream(bytes, writable: false);
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                foreach (var block in OfficeDocument.Read(Path.GetExtension(name).ToLowerInvariant(), zip, visuals, token))
                    Add(block);
                if (visuals != null) await visuals.AnalyzeAsync(Add, token);
            }
            Flush();
            if (chunks.Count == 0)
                throw new RagException("RAG_DOCUMENT_EMPTY", pdf
                    ? "PDF に読み取れる文字がありません。画像の場合は解像度や向き、OCR の認識言語を確認してください。"
                    : "文書に読み取れる本文がありません。");
            return chunks;
        }
        catch (Exception e) when (e is not (RagException or OperationCanceledException or OutOfMemoryException))
        {
            throw new RagException("RAG_DOCUMENT_INVALID", "文書を読み取れません。形式、破損、暗号化の有無を確認してください。");
        }
    }

    internal static RagException Limit() =>
        new("RAG_DOCUMENT_LIMIT", "文書のページ数・展開サイズ・抽出本文が上限を超えました。分割してください。");

    private static async Task ReadPdfAsync(byte[] bytes, Func<byte[], IPdfOcr>? createOcr,
        Action<int, int> progress, Action<Block> add, DocumentVisuals? visuals, CancellationToken token)
    {
        if (!bytes.AsSpan().StartsWith("%PDF-"u8)) throw new InvalidDataException();
        using var pdf = PdfDocument.Open(bytes, ParsingOptions.LenientParsingOff);
        if (pdf.IsEncrypted) throw new InvalidDataException();
        if (pdf.NumberOfPages > RagFiles.MaxPages) throw Limit();
        using var renderer = new WindowsPdfOcr(bytes);
        IPdfOcr? ocr = null;
        try
        {
            for (int i = 1; i <= pdf.NumberOfPages; i++)
            {
                token.ThrowIfCancellationRequested();
                progress(i - 1, pdf.NumberOfPages);
                var page = pdf.GetPage(i);
                var text = ContentOrderTextExtractor.GetText(page);
                var scanned = string.IsNullOrWhiteSpace(text) && page.NumberOfImages > 0;
                if (scanned)
                {
                    try
                    {
                        ocr ??= createOcr?.Invoke(bytes) ?? renderer;
                        text = await ocr.ReadPageAsync(i, token);
                    }
                    catch (RagException e) when (visuals != null && e.Code == "RAG_OCR_UNAVAILABLE")
                    {
                        text = "";
                    }
                    catch (Exception e) when (e is not (RagException or OutOfMemoryException))
                    {
                        token.ThrowIfCancellationRequested();
                        throw new RagException("RAG_OCR_FAILED",
                            $"PDF のページ {i} を OCR で読み取れません。文書と Windows の文字認識設定を確認してください。");
                    }
                }
                add(new(text, "ページ", i, Ocr: scanned));
                if (visuals != null) renderer.Collect(page, visuals, token);
            }
            if (visuals != null) await visuals.AnalyzeAsync(add, token);
        }
        finally { if (ocr != renderer) ocr?.Dispose(); }
    }
}
