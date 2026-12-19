using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace AiOrchestration.Infrastructure.Rag;

public interface IPdfOcr : IDisposable
{
    Task<string> ReadPageAsync(int pageNumber, CancellationToken token);
}

// OCR and vision share a lazy renderer. Text-only documents need neither WinRT service.
internal sealed class WindowsPdfOcr(byte[] bytes) : IPdfOcr
{
    private WindowsOcr? _ocr;
    private InMemoryRandomAccessStream? _input;
    private PdfDocument? _pdf;

    public async Task<string> ReadPageAsync(int pageNumber, CancellationToken token)
    {
        _ocr ??= new WindowsOcr();
        using var bitmap = await RenderAsync(pageNumber, null, WindowsOcr.MaxDimension, token);
        return await _ocr.RecognizeAsync(bitmap, token);
    }

    public void Collect(UglyToad.PdfPig.Content.Page page, DocumentVisuals visuals, CancellationToken token)
    {
        int number = page.Number;
        var label = $"ページ {number}";
        if (page.NumberOfImages == 0)
        {
            if (page.Paths.Any(p => !p.IsClipping && (p.IsStroked || p.IsFilled)))
                visuals.Add(label, new(ct => PictureAsync(number, null, ct)));
            return;
        }

        // PdfPig reports positions from the bottom left. Windows uses the top left and device-independent pixels.
        foreach (var image in page.GetImages())
        {
            token.ThrowIfCancellationRequested();
            var box = image.BoundingBox;
            var corners = new[] { box.TopLeft, box.TopRight, box.BottomLeft, box.BottomRight };
            double left = Math.Max(0, corners.Min(p => p.X) / page.Width);
            double right = Math.Min(1, corners.Max(p => p.X) / page.Width);
            double top = Math.Max(0, 1 - corners.Max(p => p.Y) / page.Height);
            double bottom = Math.Min(1, 1 - corners.Min(p => p.Y) / page.Height);
            if (left >= right || top >= bottom) continue;
            var region = new Rect(left, top, right - left, bottom - top);
            visuals.Add(label, new(ct => PictureAsync(number, region, ct)));
        }
    }

    private async Task<byte[]> PictureAsync(int pageNumber, Rect? region, CancellationToken token)
    {
        using var bitmap = await RenderAsync(pageNumber, region, 1024, token);
        return await WindowsImageOcr.EncodeAsync(bitmap, token);
    }

    private async Task<SoftwareBitmap> RenderAsync(int pageNumber, Rect? region, uint limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_pdf == null)
        {
            _input = new InMemoryRandomAccessStream();
            await _input.WriteAsync(bytes.AsBuffer()).AsTask(token);
            _input.Seek(0);
            _pdf = await PdfDocument.LoadFromStreamAsync(_input).AsTask(token);
        }

        using var page = _pdf.GetPage((uint)(pageNumber - 1));
        var size = page.Size;
        if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
            throw new InvalidDataException();
        var area = region is { } r
            ? new Rect(r.X * size.Width, r.Y * size.Height, r.Width * size.Width, r.Height * size.Height)
            : new Rect(0, 0, size.Width, size.Height);
        var scale = Math.Min(2.5, limit / Math.Max(area.Width, area.Height));
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = (uint)Math.Max(1, Math.Round(area.Width * scale)),
            DestinationHeight = (uint)Math.Max(1, Math.Round(area.Height * scale))
        };
        if (region != null) options.SourceRect = area;
        using var image = new InMemoryRandomAccessStream();
        await page.RenderToStreamAsync(image, options).AsTask(token);
        image.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(image).AsTask(token);
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied).AsTask(token);
    }

    public void Dispose() => _input?.Dispose();
}
