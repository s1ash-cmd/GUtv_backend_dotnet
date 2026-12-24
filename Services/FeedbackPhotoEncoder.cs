using System.Buffers;
using ImageMagick;

namespace GUtv_backend_dotnet.Services;

public sealed class FeedbackPhotoEncoder
{
    private readonly SemaphoreSlim processing = new(2, 2);

    public async Task<byte[]> EncodeAsync(string base64, CancellationToken ct)
    {
        const int maxSize = ImageFileStore.MaxFileSize;
        if (string.IsNullOrEmpty(base64) || base64.Length > (maxSize + 2) / 3 * 4)
            throw new GraphQLException("Размер одного фото не должен превышать 5 МБ");

        await processing.WaitAsync(ct);
        var rentedBuffer = ArrayPool<byte>.Shared.Rent((base64.Length * 3 / 4) + 4);
        try
        {
            return await Task.Run(() =>
            {
                if (!Convert.TryFromBase64String(base64, rentedBuffer, out var byteCount))
                    throw new FormatException("Invalid base64");
                if (byteCount == 0 || byteCount > maxSize)
                    throw new GraphQLException("Размер одного фото не должен превышать 5 МБ");

                var span = new ReadOnlySpan<byte>(rentedBuffer, 0, byteCount);
                var settings = new MagickReadSettings { Format = DetectFormat(span), FrameIndex = 0, FrameCount = 1 };
                var info = new MagickImageInfo();
                info.Read(span, settings);
                if (info.Width > 8000 || info.Height > 8000 || (long)info.Width * info.Height > 20_000_000)
                    throw new GraphQLException("Фото слишком большое. Максимум 20 мегапикселей и 8000 пикселей по стороне");

                ct.ThrowIfCancellationRequested();
                using var image = new MagickImage(span, settings);
                image.AutoOrient();
                if (image.Width > 2400 || image.Height > 2400) image.Resize(2400, 2400);
                image.Strip();
                image.Quality = 85;
                return image.ToByteArray(MagickFormat.WebP);
            }, ct);
        }
        catch (Exception exception) when (exception is FormatException or MagickException)
        {
            throw new GraphQLException("Фото повреждено или имеет неподдерживаемый формат");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedBuffer);
            processing.Release();
        }
    }

    private static MagickFormat DetectFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return MagickFormat.Png;
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return MagickFormat.Jpeg;
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return MagickFormat.WebP;
        throw new GraphQLException("Выберите фото в формате JPG, PNG или WebP");
    }
}
