using System.Text;
using AiOrchestration.Application.Rag;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace AiOrchestration.Infrastructure.Rag;

internal sealed class WindowsOcr
{
    public static uint MaxDimension => Math.Min(3000u, OcrEngine.MaxImageDimension);
    private readonly OcrEngine _engine = CreateEngine();

    private static OcrEngine CreateEngine()
    {
        var languages = OcrEngine.AvailableRecognizerLanguages;
        var language = languages.FirstOrDefault(l => l.LanguageTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase))
            ?? languages.FirstOrDefault();
        if (language != null && OcrEngine.TryCreateFromLanguage(language) is { } engine) return engine;
        throw new RagException("RAG_OCR_UNAVAILABLE",
            "Windows の文字認識が使えません。言語設定で日本語の OCR を追加して再試行してください。");
    }

    public async Task<string> RecognizeAsync(SoftwareBitmap bitmap, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = await _engine.RecognizeAsync(bitmap).AsTask(token);
        var japanese = _engine.RecognizerLanguage.LanguageTag.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
        return string.Join('\n', result.Lines.Select(line => japanese ? JapaneseLine(line) : line.Text));
    }

    // Windows can return individual Japanese characters as separate words.
    private static string JapaneseLine(OcrLine line)
    {
        var text = new StringBuilder();
        foreach (var word in line.Words)
        {
            var value = word.Text.Trim();
            if (value.Length == 0) continue;
            if (text.Length > 0 && char.IsAsciiLetterOrDigit(text[^1]) && char.IsAsciiLetterOrDigit(value[0]))
                text.Append(' ');
            text.Append(value);
        }
        return text.ToString();
    }
}
