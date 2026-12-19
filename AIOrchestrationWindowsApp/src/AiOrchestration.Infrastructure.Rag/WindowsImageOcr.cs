using System.Buffers.Binary;
using System.Runtime.InteropServices.WindowsRuntime;
using AiOrchestration.Application.Rag;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace AiOrchestration.Infrastructure.Rag;

internal static class WindowsImageOcr
{
    private static RagException Invalid() => new("RAG_IMAGE_INVALID",
        "画像を読み取れません。拡張子と内容が一致する JPEG・PNG・静止 WebP を選択してください。");

    public static Task<(string Text, byte[]? Jpeg)> ReadAsync(string name, byte[] bytes, bool includeImage, CancellationToken token) =>
        ReadCoreAsync(name, bytes, true, includeImage, default, token);

    internal readonly record struct Crop(double Left, double Top, double Right, double Bottom);

    internal static async Task<byte[]> PictureAsync(string name, byte[] bytes, Crop crop, CancellationToken token)
    {
        var result = await ReadCoreAsync(name, bytes, false, true, crop, token);
        return result.Jpeg!;
    }

    private static async Task<(string Text, byte[]? Jpeg)> ReadCoreAsync(string name, byte[] bytes, bool ocr,
        bool includeImage, Crop crop, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var (codec, mime) = ValidateContainer(Path.GetExtension(name).ToLowerInvariant(), bytes);
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer()).AsTask(token);
        stream.Seek(0);
        using var bitmap = await DecodeAsync(codec, mime, stream, token);
        string text;
        try
        {
            // Indexed PNG can report Ignore on the decoder even when the decoded pixels have transparency.
            if (codec != BitmapDecoder.JpegDecoderId) FlattenOnWhite(bitmap, token);
            text = ocr ? await new WindowsOcr().RecognizeAsync(bitmap, token) : "";
        }
        catch (RagException e) when (includeImage && e.Code == "RAG_OCR_UNAVAILABLE")
        {
            text = "";
        }
        catch (Exception e) when (e is not (RagException or OutOfMemoryException))
        {
            token.ThrowIfCancellationRequested();
            throw new RagException("RAG_OCR_FAILED", "画像の文字認識に失敗しました。Windows の OCR 設定を確認してください。");
        }
        return (text, includeImage ? await EncodeAsync(bitmap, token, crop) : null);
    }

    internal static async Task<byte[]> EncodeAsync(SoftwareBitmap bitmap, CancellationToken token, Crop crop = default)
    {
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output).AsTask(token);
        encoder.SetSoftwareBitmap(bitmap);
        var scale = Math.Min(1d, 1024d / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight));
        encoder.BitmapTransform.ScaledWidth = (uint)Math.Max(1, Math.Round(bitmap.PixelWidth * scale));
        encoder.BitmapTransform.ScaledHeight = (uint)Math.Max(1, Math.Round(bitmap.PixelHeight * scale));
        if (crop != default)
        {
            var width = encoder.BitmapTransform.ScaledWidth;
            var height = encoder.BitmapTransform.ScaledHeight;
            uint x = (uint)Math.Round(crop.Left * width), y = (uint)Math.Round(crop.Top * height);
            uint right = (uint)Math.Round((1 - crop.Right) * width), bottom = (uint)Math.Round((1 - crop.Bottom) * height);
            if (right <= x || bottom <= y) throw Invalid();
            encoder.BitmapTransform.Bounds = new BitmapBounds { X = x, Y = y, Width = right - x, Height = bottom - y };
        }
        await encoder.FlushAsync().AsTask(token);
        output.Seek(0);
        var bytes = new byte[checked((int)output.Size)];
        using var reader = output.AsStreamForRead();
        await reader.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    private static (Guid Codec, string Mime) ValidateContainer(string extension, ReadOnlySpan<byte> data)
    {
        if (extension is ".jpg" or ".jpeg" && data.Length >= 5 &&
            data[0] == 0xff && data[1] == 0xd8 && data[2] == 0xff && data[^2] == 0xff && data[^1] == 0xd9)
            return (BitmapDecoder.JpegDecoderId, "image/jpeg");

        // A decoder can expose only the first frame of an animated PNG or WebP.
        // Inspect chunk boundaries as well as checking the decoded frame count.
        if (extension == ".png" && data.Length >= 8 && data[0] == 0x89 && data[1..8].SequenceEqual("PNG\r\n\u001a\n"u8))
        {
            data = data[8..];
            while (data.Length >= 12)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(data);
                var type = data[4..8];
                if (length > data.Length - 12 || type.SequenceEqual("acTL"u8)) throw Invalid();
                if (type.SequenceEqual("IEND"u8) && length == 0 && data.Length == 12)
                    return (BitmapDecoder.PngDecoderId, "image/png");
                data = data[((int)length + 12)..];
            }
        }
        if (extension == ".webp" && data.Length >= 20 && data[..4].SequenceEqual("RIFF"u8) &&
            data[8..12].SequenceEqual("WEBP"u8) && BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) == data.Length - 8)
        {
            data = data[12..];
            while (data.Length >= 8)
            {
                var type = data[..4];
                var length = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
                if (length > data.Length - 8 || type.SequenceEqual("ANIM"u8) || type.SequenceEqual("ANMF"u8) ||
                    (type.SequenceEqual("VP8X"u8) && (length < 10 || (data[8] & 2) != 0))) throw Invalid();
                int next = 8 + (int)length + (int)(length & 1);
                if (next > data.Length) throw Invalid();
                data = data[next..];
            }
            if (data.IsEmpty) return (BitmapDecoder.WebpDecoderId, "image/webp");
        }
        throw Invalid();
    }

    private static async Task<SoftwareBitmap> DecodeAsync(Guid codec, string mime, IRandomAccessStream stream,
        CancellationToken token)
    {
        try
        {
            if (!BitmapDecoder.GetDecoderInformationEnumerator().Any(info => info.CodecId == codec))
                throw new RagException("RAG_IMAGE_UNAVAILABLE", "この画像形式を開けません。PNG または JPEG に変換してください。");
            var decoder = await BitmapDecoder.CreateAsync(codec, stream).AsTask(token);
            if (decoder.FrameCount != 1 || !decoder.DecoderInformation.MimeTypes.Contains(mime)) throw Invalid();
            uint width = decoder.PixelWidth, height = decoder.PixelHeight;
            if (width == 0 || height == 0) throw Invalid();
            if (width > 8192 || height > 8192 || (long)width * height > 33_554_432)
                throw new RagException("RAG_IMAGE_LIMIT", "画像を各辺 8,192 ピクセル、合計 33,554,432 画素以内に縮小してください。");

            double scale = Math.Min(1, (double)WindowsOcr.MaxDimension / Math.Max(width, height));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Round(width * scale)),
                ScaledHeight = (uint)Math.Max(1, Math.Round(height * scale))
            };
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(token);
        }
        catch (Exception e) when (e is not (RagException or OutOfMemoryException))
        {
            token.ThrowIfCancellationRequested();
            throw Invalid();
        }
    }

    private static void FlattenOnWhite(SoftwareBitmap bitmap, CancellationToken token)
    {
        var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
        var buffer = pixels.AsBuffer();
        bitmap.CopyToBuffer(buffer);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (i % 65536 == 0) token.ThrowIfCancellationRequested();
            int white = 255 - pixels[i + 3];
            if (white == 0) continue;
            for (int c = 0; c < 3; c++) pixels[i + c] = (byte)Math.Min(255, pixels[i + c] + white);
            pixels[i + 3] = 255;
        }
        bitmap.CopyFromBuffer(buffer);
    }
}
