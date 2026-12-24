using System.Buffers;
using System.Collections.Concurrent;
using ImageMagick;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;
using Path = System.IO.Path;

namespace GUtv_backend_dotnet.Services;

public sealed record ResolvedImageVariant(string FilePath, string ContentType, string ETag);

// Only re-encoded images are public; original uploads and filesystem paths are never exposed.
public class ImageFileStore(
    string storageDirectory,
    string urlPrefix,
    Size targetSize,
    ResizeMode resizeMode,
    ILogger logger,
    int[]? allowedWidths = null)
{
    public const int MaxFileSize = 5 * 1024 * 1024;
    // Uploads never reach decoders for other formats, such as TIFF.
    private static readonly Configuration DecoderConfiguration = new(
        new JpegConfigurationModule(), new PngConfigurationModule(), new WebpConfigurationModule());
    private static readonly WebpEncoder UploadWebpEncoder = new()
    {
        Quality = 85,
        Method = WebpEncodingMethod.Level2,
        SkipMetadata = true
    };

    private readonly string directory = Path.GetFullPath(storageDirectory);
    private readonly int[] widths = NormalizeAllowedWidths(allowedWidths);
    private readonly SemaphoreSlim processing = new(2, 2);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> variantLocks = new(StringComparer.Ordinal);
    private volatile bool directoryEnsured;

    public IReadOnlyList<int> AllowedWidths => widths;

    public string? GetPath(string filename)
    {
        if (!IsValidFilename(filename)) return null;
        return Path.Combine(directory, filename);
    }

    public int? ResolveWidth(int? requestedWidth)
    {
        if (!requestedWidth.HasValue || requestedWidth.Value <= 0 || widths.Length == 0)
            return null;

        // Snap to the smallest allowlisted width >= requestedWidth; requests larger than
        // the largest thumbnail return null (serve the original full-size image).
        foreach (var w in widths)
        {
            if (requestedWidth.Value <= w)
                return w;
        }
        return null;
    }

    // Resolves the canonical image or an allowlisted on-demand WebP/AVIF thumbnail cached on disk.
    // All filenames are validated strictly and variants are written atomically.
    public async Task<ResolvedImageVariant?> GetVariantAsync(
        string filename,
        int? requestedWidth,
        bool acceptAvif,
        CancellationToken cancellationToken = default)
    {
        var originalPath = GetPath(filename);
        if (originalPath is null || !File.Exists(originalPath))
            return null;

        var width = ResolveWidth(requestedWidth);
        if (!width.HasValue && !acceptAvif)
            return new ResolvedImageVariant(originalPath, "image/webp", $"\"{filename}\"");

        var stem = filename[..32];
        var extension = acceptAvif ? "avif" : "webp";
        var contentType = acceptAvif ? "image/avif" : "image/webp";
        var variantFilename = width.HasValue
            ? $"{stem}.w{width.Value}.{extension}"
            : $"{stem}.{extension}";
        var variantPath = Path.Combine(directory, variantFilename);
        var etag = $"\"{variantFilename}\"";

        if (File.Exists(variantPath))
            return new ResolvedImageVariant(variantPath, contentType, etag);

        var keyLock = variantLocks.GetOrAdd(variantFilename, static _ => new SemaphoreSlim(1, 1));
        await keyLock.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(variantPath))
                return new ResolvedImageVariant(variantPath, contentType, etag);

            if (!File.Exists(originalPath))
                return null;

            await processing.WaitAsync(cancellationToken);
            try
            {
                if (!File.Exists(originalPath))
                    return null;

                var generated = await GenerateVariantFileAsync(
                    originalPath, variantPath, width, acceptAvif, cancellationToken);
                if (generated)
                {
                    if (!File.Exists(originalPath))
                    {
                        TryDeleteFile(variantPath);
                        return null;
                    }
                    return new ResolvedImageVariant(variantPath, contentType, etag);
                }
            }
            finally
            {
                processing.Release();
            }
        }
        finally
        {
            keyLock.Release();
            // Prune lock map periodically so unique image IDs do not accumulate indefinitely.
            if (variantLocks.Count > 2048 && keyLock.CurrentCount == 1)
                variantLocks.TryRemove(new KeyValuePair<string, SemaphoreSlim>(variantFilename, keyLock));
        }

        // Fallback if AVIF encoding failed: try WebP at requested width, or original WebP.
        if (acceptAvif)
            return await GetVariantAsync(filename, requestedWidth, acceptAvif: false, cancellationToken);

        return File.Exists(originalPath)
            ? new ResolvedImageVariant(originalPath, "image/webp", $"\"{filename}\"")
            : null;
    }

    public async Task<string> SaveAsync(string imageBase64, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(imageBase64) || imageBase64.Length > (MaxFileSize + 2) / 3 * 4)
            throw new GraphQLException("Фото должно быть не больше 5 МБ");

        await processing.WaitAsync(cancellationToken);
        string? path = null;
        var rentedBuffer = ArrayPool<byte>.Shared.Rent((imageBase64.Length * 3 / 4) + 4);
        try
        {
            if (!Convert.TryFromBase64String(imageBase64, rentedBuffer, out var byteCount))
                throw new GraphQLException("Не удалось прочитать фото");
            if (byteCount == 0 || byteCount > MaxFileSize)
                throw new GraphQLException("Фото должно быть не больше 5 МБ");

            var filename = $"{Guid.NewGuid():N}.webp";
            path = GetPath(filename)!;

            await Task.Run(() =>
            {
                using var input = new MemoryStream(rentedBuffer, 0, byteCount, writable: false);
                var options = new DecoderOptions
                {
                    Configuration = DecoderConfiguration,
                    MaxFrames = 1,
                    TargetSize = new Size(Math.Max(1024, targetSize.Width), Math.Max(1024, targetSize.Height))
                };
                var info = Image.Identify(options, input);
                var format = info.Metadata.DecodedImageFormat?.Name.ToUpperInvariant();
                if (format is not ("JPEG" or "PNG" or "WEBP"))
                    throw new GraphQLException("Выберите фото в формате JPG, PNG или WebP");
                if (info.Width > 8000 || info.Height > 8000 || (long)info.Width * info.Height > 20_000_000)
                    throw new GraphQLException("Фото слишком большое. Максимум 20 мегапикселей и 8000 пикселей по стороне");

                cancellationToken.ThrowIfCancellationRequested();
                input.Position = 0;
                using var image = Image.Load(options, input);
                image.Mutate(context => context.AutoOrient().Resize(new ResizeOptions
                {
                    Size = targetSize, Mode = resizeMode
                }));
                image.Metadata.ExifProfile = null;
                image.Metadata.IccProfile = null;
                image.Metadata.IptcProfile = null;
                image.Metadata.XmpProfile = null;

                if (!directoryEnsured || !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                    directoryEnsured = true;
                }

                image.SaveAsWebp(path, UploadWebpEncoder);
            }, cancellationToken);

            return urlPrefix + filename;
        }
        catch (UnknownImageFormatException) { throw new GraphQLException("Выберите фото в формате JPG, PNG или WebP"); }
        catch (InvalidImageContentException) { throw new GraphQLException("Фото повреждено или имеет неподдерживаемый формат"); }
        catch
        {
            if (path is not null) Delete(urlPrefix + Path.GetFileName(path));
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedBuffer);
            processing.Release();
        }
    }

    public void Delete(string? url)
    {
        if (url is null || !url.StartsWith(urlPrefix, StringComparison.Ordinal)) return;
        var filename = url[urlPrefix.Length..];
        var path = GetPath(filename);
        if (path is null) return;

        TryDeleteFile(path);

        var stem = filename[..32];
        try
        {
            if (Directory.Exists(directory))
            {
                foreach (var variant in Directory.EnumerateFiles(directory, $"{stem}.*"))
                    TryDeleteFile(variant);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not clean up cached variants for an unused image");
        }
    }

    public static bool AcceptsAvif(string? acceptHeader)
    {
        if (string.IsNullOrWhiteSpace(acceptHeader))
            return false;

        var span = acceptHeader.AsSpan();
        while (!span.IsEmpty)
        {
            var comma = span.IndexOf(',');
            var part = (comma >= 0 ? span[..comma] : span).Trim();
            span = comma >= 0 ? span[(comma + 1)..] : default;

            if (!part.StartsWith("image/avif", StringComparison.OrdinalIgnoreCase))
                continue;

            if (part.Length == "image/avif".Length)
                return true;

            var nextChar = part["image/avif".Length];
            if (nextChar != ';' && nextChar != ' ')
                continue;

            // Check optional quality factor (q=0 explicitly refuses AVIF).
            var qIndex = part.IndexOf("q=", StringComparison.OrdinalIgnoreCase);
            if (qIndex < 0)
                return true;

            var qSpan = part[(qIndex + 2)..];
            var semi = qSpan.IndexOf(';');
            if (semi >= 0) qSpan = qSpan[..semi];
            if (double.TryParse(qSpan.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var q))
                return q > 0;
            return true;
        }
        return false;
    }

    private async Task<bool> GenerateVariantFileAsync(
        string originalPath,
        string variantPath,
        int? width,
        bool asAvif,
        CancellationToken cancellationToken)
    {
        var tempPath = $"{variantPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await Task.Run(() =>
            {
                using var image = new MagickImage(originalPath);
                if (width.HasValue && image.Width > (uint)width.Value)
                    image.Resize((uint)width.Value, 0);
                image.Strip();
                if (asAvif)
                {
                    image.Quality = 62;
                    image.Settings.SetDefine(MagickFormat.Avif, "speed", "6");
                    image.Write(tempPath, MagickFormat.Avif);
                }
                else
                {
                    image.Quality = 82;
                    image.Write(tempPath, MagickFormat.WebP);
                }
            }, cancellationToken);

            File.Move(tempPath, variantPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or DllNotFoundException or System.TypeInitializationException)
        {
            TryDeleteFile(tempPath);
            logger.LogWarning(ex, "Could not generate {Format} variant for {File}", asAvif ? "AVIF" : "WebP", Path.GetFileName(originalPath));
            return false;
        }
    }

    private void TryDeleteFile(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not delete an unused image");
        }
    }

    private static bool IsValidFilename(string filename) =>
        filename.Length == 37 &&
        filename.EndsWith(".webp", StringComparison.Ordinal) &&
        Guid.TryParseExact(filename[..32], "N", out _);

    private static int[] NormalizeAllowedWidths(int[]? values) =>
        values is { Length: > 0 }
            ? values.Where(w => w > 0).Distinct().Order().ToArray()
            : [];
}

public static class ImageEndpointExtensions
{
    public static RouteHandlerBuilder MapImageEndpoint<TStore>(this IEndpointRouteBuilder app, string pattern)
        where TStore : ImageFileStore =>
        app.MapGet(pattern, async (string filename, string? w, TStore images, HttpContext context, CancellationToken cancellationToken) =>
        {
            int? requestedWidth = int.TryParse(w, out var parsedWidth) && parsedWidth > 0 ? parsedWidth : null;
            var acceptAvif = ImageFileStore.AcceptsAvif(context.Request.Headers.Accept);
            var variant = await images.GetVariantAsync(filename, requestedWidth, acceptAvif, cancellationToken);
            if (variant is null) return Results.NotFound();

            context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
            context.Response.Headers.Vary = "Accept";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.ETag = variant.ETag;

            var ifNoneMatch = context.Request.GetTypedHeaders().IfNoneMatch;
            if (ifNoneMatch is { Count: > 0 } &&
                ifNoneMatch.Any(tag => tag.Equals(Microsoft.Net.Http.Headers.EntityTagHeaderValue.Any) ||
                                       string.Equals(tag.Tag.Value, variant.ETag, StringComparison.Ordinal)))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            try
            {
                var stream = new FileStream(
                    variant.FilePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 4096,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                return Results.File(stream, variant.ContentType, enableRangeProcessing: true);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return Results.NotFound();
            }
        });
}
