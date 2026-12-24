using System.Net;
using System.Net.Http.Headers;
using GUtv_backend_dotnet.Services;
using ImageMagick;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace GUtv_backend_dotnet.Tests;

public class ImageVariantTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("image/webp,*/*", false)]
    [InlineData("image/avif,image/webp,image/apng,*/*", true)]
    [InlineData("image/webp, image/avif;q=0.9", true)]
    [InlineData("image/avif;q=0, image/webp;q=1", false)]
    [InlineData("image/avif-sequence", false)]
    public void AcceptHeaderParsingRespectsAvifAndQualityFactor(string? header, bool expected)
    {
        Assert.Equal(expected, ImageFileStore.AcceptsAvif(header));
    }

    [Fact]
    public async Task VariantsAreResizedToAllowlistNegotiatedAsWebpOrAvifAndRemovedOnDelete()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gutv-variants-" + Guid.NewGuid().ToString("N"));
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["EquipmentPhotoStorage:Path"] = dir })
                .Build();
            var store = new EquipmentImageStore(config, NullLogger<EquipmentImageStore>.Instance);

            string base64;
            using (var image = new Image<Rgba32>(1600, 1200, new Rgba32(90, 140, 210)))
            using (var ms = new MemoryStream())
            {
                await image.SaveAsPngAsync(ms);
                base64 = Convert.ToBase64String(ms.ToArray());
            }

            var url = await store.SaveAsync(base64);
            var filename = Path.GetFileName(url);

            // Width snapping maps arbitrary positive widths to the strict allowlist [240, 480, 960].
            Assert.Equal(240, store.ResolveWidth(100));
            Assert.Equal(240, store.ResolveWidth(240));
            Assert.Equal(480, store.ResolveWidth(350));
            Assert.Equal(960, store.ResolveWidth(800));
            Assert.Null(store.ResolveWidth(1600));
            Assert.Null(store.ResolveWidth(0));
            Assert.Null(store.ResolveWidth(-5));

            // Original WebP request returns canonical file without creating extra files.
            var orig = await store.GetVariantAsync(filename, null, acceptAvif: false);
            Assert.NotNull(orig);
            Assert.Equal("image/webp", orig.ContentType);
            Assert.Equal(store.GetPath(filename), orig.FilePath);
            Assert.Single(Directory.GetFiles(dir));

            // Resized WebP variant creates and caches w480.webp.
            var webp480 = await store.GetVariantAsync(filename, 480, acceptAvif: false);
            Assert.NotNull(webp480);
            Assert.Equal("image/webp", webp480.ContentType);
            Assert.EndsWith(".w480.webp", webp480.FilePath);
            using (var info = new MagickImage(webp480.FilePath))
            {
                Assert.Equal(480u, info.Width);
                Assert.Equal(360u, info.Height);
            }

            // Concurrent AVIF requests for the same width deduplicate cleanly and produce valid AVIF.
            var avifTasks = Enumerable.Range(0, 4)
                .Select(_ => store.GetVariantAsync(filename, 480, acceptAvif: true))
                .ToArray();
            var avifResults = await Task.WhenAll(avifTasks);
            Assert.All(avifResults, r =>
            {
                Assert.NotNull(r);
                Assert.Equal("image/avif", r.ContentType);
                Assert.EndsWith(".w480.avif", r.FilePath);
            });
            using (var info = new MagickImage(avifResults[0]!.FilePath))
            {
                Assert.Equal(480u, info.Width);
                Assert.Equal(360u, info.Height);
            }

            // Path traversal and missing files still return null.
            Assert.Null(await store.GetVariantAsync("../../etc/passwd", 480, true));
            Assert.Null(await store.GetVariantAsync($"{Guid.NewGuid():N}.webp", 480, true));

            // Delete removes both the original and every generated cached variant.
            store.Delete(url);
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task HttpImageEndpointNegotiatesAvifWebpSetsImmutableHeadersAndSupports304()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gutv-http-variants-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EquipmentPhotoStorage:Path"] = dir
            });
            builder.Services.AddSingleton<EquipmentImageStore>();
            await using var app = builder.Build();
            app.MapImageEndpoint<EquipmentImageStore>("/equipment-photos/{filename}");
            await app.StartAsync();

            var store = app.Services.GetRequiredService<EquipmentImageStore>();
            string base64;
            using (var image = new Image<Rgba32>(1200, 900, new Rgba32(45, 110, 180)))
            using (var ms = new MemoryStream())
            {
                await image.SaveAsPngAsync(ms);
                base64 = Convert.ToBase64String(ms.ToArray());
            }
            var url = await store.SaveAsync(base64);

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };

            // 1. AVIF thumbnail request -> 200 image/avif + immutable + Vary: Accept + ETag
            using var avifReq = new HttpRequestMessage(HttpMethod.Get, $"{url}?w=480");
            avifReq.Headers.Accept.ParseAdd("image/avif,image/webp,*/*");
            using var avifResp = await http.SendAsync(avifReq);
            Assert.Equal(HttpStatusCode.OK, avifResp.StatusCode);
            Assert.Equal("image/avif", avifResp.Content.Headers.ContentType?.MediaType);
            Assert.Contains("immutable", avifResp.Headers.CacheControl?.ToString() ?? "");
            Assert.Contains("Accept", avifResp.Headers.Vary);
            Assert.NotNull(avifResp.Headers.ETag);
            var avifTag = avifResp.Headers.ETag!.Tag;

            // 2. Conditional GET with matching ETag -> 304 Not Modified
            using var condReq = new HttpRequestMessage(HttpMethod.Get, $"{url}?w=480");
            condReq.Headers.Accept.ParseAdd("image/avif,image/webp");
            condReq.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(avifTag));
            using var condResp = await http.SendAsync(condReq);
            Assert.Equal(HttpStatusCode.NotModified, condResp.StatusCode);

            // 3. Invalid width gracefully serves original WebP (not 400)
            using var fallbackReq = new HttpRequestMessage(HttpMethod.Get, $"{url}?w=invalid");
            fallbackReq.Headers.Accept.ParseAdd("image/webp,*/*");
            using var fallbackResp = await http.SendAsync(fallbackReq);
            Assert.Equal(HttpStatusCode.OK, fallbackResp.StatusCode);
            Assert.Equal("image/webp", fallbackResp.Content.Headers.ContentType?.MediaType);

            // 4. Delete removes original + generated variants -> 404
            store.Delete(url);
            Assert.Empty(Directory.GetFiles(dir));
            using var goneResp = await http.GetAsync($"{url}?w=480");
            Assert.Equal(HttpStatusCode.NotFound, goneResp.StatusCode);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
