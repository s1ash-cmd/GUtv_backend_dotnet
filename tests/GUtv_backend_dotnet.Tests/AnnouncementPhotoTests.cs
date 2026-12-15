using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Path = System.IO.Path;

namespace GUtv_backend_dotnet.Tests;

public class AnnouncementPhotoTests
{
    [Fact]
    public async Task PhotoIsStoredPreservingProportionsAndRetriesDoNotDuplicateIt()
    {
        await using var fixture = await Fixture.CreateAsync();
        var key = Guid.NewGuid();
        var photo = await PhotoAsync();
        var item = await fixture.Service.PublishAsync(1, key, "Title", "Body", default, photo);
        var retried = await fixture.Service.PublishAsync(1, key, "Title", "Body", default, photo);
        Assert.Equal(item.Id, retried.Id);
        Assert.Single(await fixture.Db.Announcements.ToListAsync());
        Assert.Single(await fixture.Db.AnnouncementDeliveries.ToListAsync());
        Assert.Single(Directory.GetFiles(fixture.Directory));
        using var stored = await Image.LoadAsync(fixture.Store.GetPath(Path.GetFileName(item.PhotoUrl!))!);
        Assert.Equal(1600, stored.Width);
        Assert.Equal(800, stored.Height);
        Assert.Equal(item.PhotoUrl, Assert.Single(await fixture.Service.GetAsync(null, 20, default)).PhotoUrl);
        await Assert.ThrowsAsync<GraphQLException>(() => fixture.Service.PublishAsync(1, key, "Title", "Body", default));
        Assert.Single(Directory.GetFiles(fixture.Directory));
        await fixture.Service.DeleteAsync(item.Id, 1, default);
        Assert.Empty(Directory.GetFiles(fixture.Directory));
        Assert.Empty(await fixture.Db.AnnouncementDeliveries.ToListAsync());
    }

    [Fact]
    public async Task InvalidPhotosAndUnauthorizedAuthorsLeaveNoFilesOrAnnouncements()
    {
        await using var fixture = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<GraphQLException>(() => fixture.Service.PublishAsync(1, Guid.NewGuid(), "Title", "Body", default, "broken"));
        await Assert.ThrowsAsync<GraphQLException>(async () => await fixture.Service.PublishAsync(2, Guid.NewGuid(), "Title", "Body", default, await PhotoAsync()));
        Assert.Empty(await fixture.Db.Announcements.ToListAsync());
        Assert.False(Directory.Exists(fixture.Directory));
        var textOnly = await fixture.Service.PublishAsync(1, Guid.NewGuid(), "Title", "Body", default);
        Assert.Null(textOnly.PhotoUrl);
    }

    private static async Task<string> PhotoAsync()
    {
        using var image = new Image<Rgba32>(2000, 1000);
        using var output = new MemoryStream();
        await image.SaveAsPngAsync(output);
        return Convert.ToBase64String(output.ToArray());
    }

    private sealed class Fixture(SqliteConnection connection, AppDbContext db, string directory, AnnouncementImageStore store) : IAsyncDisposable
    {
        public AppDbContext Db => db;
        public string Directory => directory;
        public AnnouncementImageStore Store => store;
        public AnnouncementService Service => new(db, store);

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            connection.CreateFunction("btrim", (string value) => value.Trim(), isDeterministic: true);
            connection.CreateFunction("pg_advisory_xact_lock", (int _, int __) => 0);
            var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(new User { Id = 1, Login = "admin", Name = "Admin", Role = UserRole.Admin, TelegramChatId = 123 },
                new User { Id = 2, Login = "user", Name = "User" });
            await db.SaveChangesAsync();
            var directory = Path.Combine(Path.GetTempPath(), "gutv-announcements-" + Guid.NewGuid().ToString("N"));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["AnnouncementPhotoStorage:Path"] = directory }).Build();
            return new Fixture(connection, db, directory, new AnnouncementImageStore(config, NullLogger<AnnouncementImageStore>.Instance));
        }

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
            if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, recursive: true);
        }
    }
}
