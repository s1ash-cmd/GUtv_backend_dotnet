using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;

namespace GUtv_backend_dotnet.Services;

public sealed class AnnouncementImageStore(IConfiguration configuration, ILogger<AnnouncementImageStore> logger)
    : ImageFileStore(configuration["AnnouncementPhotoStorage:Path"]
        ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GUtvBooker", "announcement-photos"),
        "/announcement-photos/", new Size(1600, 1600), ResizeMode.Max, logger, allowedWidths: [480, 960]);
