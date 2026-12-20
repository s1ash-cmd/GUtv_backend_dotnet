using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.GraphQL.Mutations;
using GUtv_backend_dotnet.GraphQL.Queries;
using GUtv_backend_dotnet.GraphQL.Types;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using GUtv_backend_dotnet.Services.Telegram;
using HotChocolate;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Telegram.Bot;

namespace GUtv_backend_dotnet.Tests;

// Real GraphQL + PostgreSQL integration tests for multi-tab cart concurrency guards.
public class PostgresCartConcurrencyTests : IAsyncLifetime
{
    private string? databaseName;
    private string connectionString = "";
    private WebApplication? app;
    private HttpClient client = null!;
    private const string Password = "test-password-123";
    private const string Key = "postgres-cart-test-key-at-least-32-bytes-long";
    private DbContextOptions<AppDbContext> Options =>
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options;

    public async Task InitializeAsync()
    {
        var source = Environment.GetEnvironmentVariable("GUTV_SESSION_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(source)) return;

        databaseName = "gutv_cart_test_" + Guid.NewGuid().ToString("N");
        var builder = new NpgsqlConnectionStringBuilder(source) { Database = "postgres" };
        await using (var admin = new NpgsqlConnection(builder.ConnectionString))
        {
            await admin.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin);
            await cmd.ExecuteNonQueryAsync();
        }

        builder.Database = databaseName;
        connectionString = builder.ConnectionString;

        await using (var db = new AppDbContext(Options))
        {
            await db.Database.MigrateAsync();
            var user = new User
            {
                Login = "owner",
                Name = "Owner",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 4),
                JoinYear = DateTime.UtcNow.Year,
                Role = UserRole.User,
            };
            db.Users.Add(user);
            var model = new EqModel { Name = "Camera A", Access = EqAccess.User };
            var model2 = new EqModel { Name = "Lens B", Access = EqAccess.User };
            db.EqModels.AddRange(model, model2);
            await db.SaveChangesAsync();

            db.EqItems.AddRange(
                new EqItem { EqModelId = model.Id, InventoryNumber = "CAM-1", Operable = true },
                new EqItem { EqModelId = model.Id, InventoryNumber = "CAM-2", Operable = true },
                new EqItem { EqModelId = model2.Id, InventoryNumber = "LENS-1", Operable = true });
            await db.SaveChangesAsync();
        }

        var host = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        host.Logging.ClearProviders();
        host.WebHost.UseUrls("http://127.0.0.1:0");
        host.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = Key,
            ["Jwt:Issuer"] = "cart-tests",
            ["Jwt:Audience"] = "cart-tests",
            ["AvatarStorage:Path"] = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gutv-cart-avatars-" + Guid.NewGuid().ToString("N")),
        });

        host.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
        host.Services.AddScoped<UserService>();
        host.Services.AddSingleton<RequestRateLimiter>();
        host.Services.AddSingleton<AvatarImageStore>();
        host.Services.AddScoped<UserAvatarService>();
        host.Services.AddScoped<UserSessionService>();
        host.Services.AddScoped<PasswordService>();
        host.Services.AddScoped<AuthService>();
        host.Services.AddScoped<EquipmentService>();
        host.Services.AddSingleton<TelegramNotificationQueue>();
        host.Services.AddScoped<TelegramNotificationService>(sp => new TelegramNotificationService(
            new TelegramBotClient("123456:TESTTOKEN", new HttpClient(new StubHttpHandler())),
            sp.GetRequiredService<AppDbContext>(),
            NullLogger<TelegramNotificationService>.Instance));
        host.Services.AddScoped<BookingService>();
        host.Services.AddScoped<CartService>();
        host.Services.AddScoped<AdminDashboardService>();
        host.Services.AddHttpContextAccessor();
        host.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = "cart-tests",
                ValidAudience = "cart-tests",
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
            };
        });
        host.Services.AddAuthorization();
        host.Services.AddGraphQLServer()
            .AddQueryType<Query>()
            .AddMutationType<Mutation>()
            .AddTypeExtension<UserQueries>()
            .AddTypeExtension<UserMutation>()
            .AddTypeExtension<EquipmentQueries>()
            .AddTypeExtension<CartQueries>()
            .AddTypeExtension<CartMutations>()
            .AddTypeExtension<BookingQueries>()
            .AddTypeExtension<BookingMutations>()
            .AddTypeExtension<AdminDashboardQueries>()
            .AddProjections()
            .AddFiltering()
            .AddSorting()
            .AddAuthorization()
            .AddType<UserRoleType>()
            .AddType<EqCategoryType>()
            .AddType<EqAccessType>()
            .AddType<BookingStatusType>();

        app = host.Build();
        app.UseAuthentication();
        app.UseMiddleware<SessionAuthenticationMiddleware>();
        app.UseAuthorization();
        app.MapGraphQL();
        await app.StartAsync();

        var address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        client = new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            BaseAddress = new Uri(address),
        };
    }

    public async Task DisposeAsync()
    {
        if (app is not null) await app.DisposeAsync();
        client?.Dispose();
        if (databaseName is null) return;

        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" };
        await using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }

    [PostgresFact]
    public async Task CatalogCountsExcludeArchivedItemsAndRespectTheCurrentSessionRole()
    {
        await using var db = new AppDbContext(Options);
        var camera = await db.EqModels.SingleAsync(m => m.Name == "Camera A");
        camera.Access = EqAccess.Ronin;
        (await db.EqItems.SingleAsync(i => i.InventoryNumber == "CAM-1")).Operable = false;
        (await db.EqItems.SingleAsync(i => i.InventoryNumber == "LENS-1")).ArchivedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        const string query = "query($mine: Boolean!) { equipmentCatalog(onlyMine: $mine) { name itemsCount } }";
        var guest = await GraphqlAsync(query, new { mine = false });
        var rows = guest.GetProperty("data").GetProperty("equipmentCatalog").EnumerateArray()
            .ToDictionary(row => row.GetProperty("name").GetString()!, row => row.GetProperty("itemsCount").GetInt32());
        Assert.Equal(2, rows["Camera A"]);
        Assert.Equal(0, rows["Lens B"]);
        Assert.True((await GraphqlAsync(query, new { mine = true })).TryGetProperty("errors", out _));

        var token = await LoginAsync("owner");
        var restricted = await GraphqlAsync(query, new { mine = true }, token);
        var allowed = Assert.Single(restricted.GetProperty("data").GetProperty("equipmentCatalog").EnumerateArray());
        Assert.Equal("Lens B", allowed.GetProperty("name").GetString());
        (await db.Users.SingleAsync()).Role = UserRole.Ronin;
        await db.SaveChangesAsync();
        var expanded = await GraphqlAsync(query, new { mine = true }, token);
        Assert.Equal(2, expanded.GetProperty("data").GetProperty("equipmentCatalog").GetArrayLength());
    }

    [PostgresFact]
    public async Task BookingListsRequireAuthenticationAndKeepAdminQueriesPrivate()
    {
        const string mine = "{ myBookingSummaries { totalCount } }";
        Assert.True((await GraphqlAsync(mine)).TryGetProperty("errors", out _));
        var token = await LoginAsync("owner");
        var own = await GraphqlAsync(mine, token: token);
        Assert.Equal(0, own.GetProperty("data").GetProperty("myBookingSummaries").GetProperty("totalCount").GetInt32());
        foreach (var field in new[] { "allBookingSummaries", "userBookingHistory(userId: 1)", "equipmentUsage(equipmentItemId: 1)" })
        {
            var response = await GraphqlAsync($"{{ {field} {{ totalCount }} }}", token: token);
            AssertErrorCode(response, "AUTH_NOT_AUTHORIZED");
        }
    }

    [PostgresFact]
    public async Task CatalogReturnsCountsForGuestsAndSignedInUsersViaGraphQL()
    {
        const string query = """
            query EquipmentAvailabilityCounts($start: DateTime!, $end: DateTime!) {
              equipmentAvailabilityCounts(start: $start, end: $end) { modelId count }
            }
            """;
        var start = new DateTime(2030, 6, 15, 9, 0, 0, DateTimeKind.Utc);
        foreach (var token in new string?[] { null, await LoginAsync("owner") })
        {
            var result = await GraphqlAsync(query, new { start, end = start.AddDays(1) }, token);
            Assert.False(result.TryGetProperty("errors", out _), result.ToString());
            var rows = result.GetProperty("data").GetProperty("equipmentAvailabilityCounts").EnumerateArray();
            Assert.Equal(new[] { 1, 2 }, rows.Select(row => row.GetProperty("count").GetInt32()).Order().ToArray());
        }
    }

    [PostgresFact]
    public async Task NormalModeTabCannotOverwriteOrClearEditDraftFromAnotherTabViaGraphQL()
    {
        var token = await LoginAsync("owner");

        int model1Id, model2Id, item1Id, item2Id, lensItemId;
        int bookingId;
        await using (var db = new AppDbContext(Options))
        {
            var models = await db.EqModels.OrderBy(m => m.Id).ToListAsync();
            model1Id = models[0].Id;
            model2Id = models[1].Id;
            var items = await db.EqItems.OrderBy(i => i.Id).ToListAsync();
            item1Id = items.Single(i => i.InventoryNumber == "CAM-1").Id;
            item2Id = items.Single(i => i.InventoryNumber == "CAM-2").Id;
            lensItemId = items.Single(i => i.InventoryNumber == "LENS-1").Id;
        }

        // Create an existing booking first (revision 1)
        var start = new DateTime(2030, 6, 15, 9, 0, 0, DateTimeKind.Utc);
        var end = start.AddHours(2);
        var createRes = await GraphqlAsync(
            """
            mutation Create($input: CreateBookingInput!) {
              createBooking(input: $input) { id revision reason }
            }
            """,
            new
            {
                input = new
                {
                    reason = "Booking B original",
                    startTime = start,
                    endTime = end,
                    comment = "Keep this comment",
                    equipment = new[]
                    {
                        new { eqModelId = model1Id, quantity = 1, selectedItemIds = new[] { item1Id } }
                    },
                }
            },
            token);
        Assert.False(createRes.TryGetProperty("errors", out _), createRes.ToString());
        bookingId = createRes.GetProperty("data").GetProperty("createBooking").GetProperty("id").GetInt32();

        // Tab A works in normal cart mode (editingBookingId: null)
        var normalAdd = await GraphqlAsync(
            """
            mutation Add($eqModelId: Int!, $selectedItemId: Int, $expectedEditingBookingId: Int, $expectedEditingRevision: Int) {
              addCartItem(
                eqModelId: $eqModelId
                selectedItemId: $selectedItemId
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
              ) { editingBookingId editingBookingRevision }
            }
            """,
            new
            {
                eqModelId = model2Id,
                selectedItemId = lensItemId,
                expectedEditingBookingId = (int?)null,
                expectedEditingRevision = (int?)null,
            },
            token);
        Assert.False(normalAdd.TryGetProperty("errors", out _), normalAdd.ToString());

        // Tab B opens booking edit (confirmed replaceCart: true) -> cart switches to edit mode
        var prepRes = await GraphqlAsync(
            """
            mutation Prep($bookingId: Int!, $replaceCart: Boolean!) {
              prepareBookingEdit(bookingId: $bookingId, replaceCart: $replaceCart) {
                editingBookingId
                editingBookingRevision
                reason
                comment
                items { eqModelId selectedItemIds }
              }
            }
            """,
            new { bookingId, replaceCart = true },
            token);
        Assert.False(prepRes.TryGetProperty("errors", out _), prepRes.ToString());
        var editCart = prepRes.GetProperty("data").GetProperty("prepareBookingEdit");
        Assert.Equal(bookingId, editCart.GetProperty("editingBookingId").GetInt32());
        Assert.Equal(1, editCart.GetProperty("editingBookingRevision").GetInt32());

        // Stale Tab A (expecting normal mode: expectedEditingBookingId=null) tries setCartDetails -> REJECTED
        var staleDetails = await GraphqlAsync(
            """
            mutation Details($input: UpdateCartDetailsInput!, $expectedEditingBookingId: Int, $expectedEditingRevision: Int) {
              setCartDetails(
                input: $input
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
              ) { reason }
            }
            """,
            new
            {
                input = new { reason = "Tab A clobber", comment = "Overwritten" },
                expectedEditingBookingId = (int?)null,
                expectedEditingRevision = (int?)null,
            },
            token);
        AssertErrorCode(staleDetails, CartService.BookingChangedCode);

        // Stale Tab A tries addCartItem, setCartItemSelection, updateCartItemQuantity, removeCartItem -> ALL REJECTED
        var staleAdd = await GraphqlAsync(
            """
            mutation Add($eqModelId: Int!, $selectedItemId: Int, $expectedEditingBookingId: Int, $expectedEditingRevision: Int) {
              addCartItem(
                eqModelId: $eqModelId
                selectedItemId: $selectedItemId
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
              ) { id }
            }
            """,
            new
            {
                eqModelId = model2Id,
                selectedItemId = lensItemId,
                expectedEditingBookingId = (int?)null,
                expectedEditingRevision = (int?)null,
            },
            token);
        AssertErrorCode(staleAdd, CartService.BookingChangedCode);

        var staleSelect = await GraphqlAsync(
            """
            mutation Sel($eqModelId: Int!, $selectedItemIds: [Int!]!, $expectedEditingBookingId: Int, $expectedEditingRevision: Int) {
              setCartItemSelection(
                eqModelId: $eqModelId
                selectedItemIds: $selectedItemIds
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
              ) { id }
            }
            """,
            new
            {
                eqModelId = model1Id,
                selectedItemIds = new[] { item2Id },
                expectedEditingBookingId = (int?)null,
                expectedEditingRevision = (int?)null,
            },
            token);
        AssertErrorCode(staleSelect, CartService.BookingChangedCode);

        var staleQty = await GraphqlAsync(
            """
            mutation Qty($eqModelId: Int!, $quantity: Int!, $expectedEditingBookingId: Int, $expectedEditingRevision: Int) {
              updateCartItemQuantity(
                eqModelId: $eqModelId
                quantity: $quantity
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
              ) { id }
            }
            """,
            new
            {
                eqModelId = model1Id,
                quantity = 0,
                expectedEditingBookingId = (int?)null,
                expectedEditingRevision = (int?)null,
            },
            token);
        AssertErrorCode(staleQty, CartService.BookingChangedCode);

        var staleRemove = await GraphqlAsync(
            """
            mutation Rem($eqModelId: Int!, $expectedEditingBookingId: Int, $expectedEditingRevision: Int) {
              removeCartItem(
                eqModelId: $eqModelId
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
              ) { id }
            }
            """,
            new
            {
                eqModelId = model1Id,
                expectedEditingBookingId = (int?)null,
                expectedEditingRevision = (int?)null,
            },
            token);
        AssertErrorCode(staleRemove, CartService.BookingChangedCode);

        // Stale Tab A tries clearCart expecting normal mode -> REJECTED
        var staleClear = await GraphqlAsync(
            """
            mutation Clear($expectedEditingBookingId: Int, $expectedEditingRevision: Int) {
              clearCart(
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
              )
            }
            """,
            new
            {
                expectedEditingBookingId = (int?)null,
                expectedEditingRevision = (int?)null,
            },
            token);
        AssertErrorCode(staleClear, CartService.BookingChangedCode);

        // Verify Tab B's edit draft in PostgreSQL is completely untouched
        await using (var db = new AppDbContext(Options))
        {
            var cart = await db.Carts.Include(c => c.Items).SingleAsync();
            Assert.Equal(bookingId, cart.EditingBookingId);
            Assert.Equal(1, cart.EditingBookingRevision);
            Assert.Equal("Booking B original", cart.Reason);
            Assert.Equal("Keep this comment", cart.Comment);
            var item = Assert.Single(cart.Items);
            Assert.Equal(model1Id, item.EqModelId);
            Assert.Equal(new[] { item1Id }, item.SelectedItemIds);
        }

        // Explicit confirmed replacement via addBookingItemsToCart(replaceCart: true) succeeds
        var confirmedReplace = await GraphqlAsync(
            """
            mutation Repeat($bookingId: Int!, $replaceCart: Boolean!) {
              addBookingItemsToCart(bookingId: $bookingId, replaceCart: $replaceCart) {
                editingBookingId
                editingBookingRevision
                items { eqModelId selectedItemIds }
              }
            }
            """,
            new { bookingId, replaceCart = true },
            token);
        Assert.False(confirmedReplace.TryGetProperty("errors", out _), confirmedReplace.ToString());
        var replaced = confirmedReplace.GetProperty("data").GetProperty("addBookingItemsToCart");
        Assert.Equal(JsonValueKind.Null, replaced.GetProperty("editingBookingId").ValueKind);
        Assert.Equal(JsonValueKind.Null, replaced.GetProperty("editingBookingRevision").ValueKind);

        // Explicit confirmed clearCart (without stale guard) succeeds
        var forcedClear = await GraphqlAsync("mutation { clearCart }", null, token);
        Assert.False(forcedClear.TryGetProperty("errors", out _), forcedClear.ToString());
        Assert.True(forcedClear.GetProperty("data").GetProperty("clearCart").GetBoolean());
    }

    [PostgresFact]
    public async Task ConcurrentTabEquipmentChangeBlocksStaleCheckoutForBothEditAndCreateViaGraphQL()
    {
        var token = await LoginAsync("owner");

        int model1Id, item1Id, item2Id;
        await using (var db = new AppDbContext(Options))
        {
            var model = await db.EqModels.OrderBy(m => m.Id).FirstAsync();
            model1Id = model.Id;
            var items = await db.EqItems.Where(i => i.EqModelId == model1Id).OrderBy(i => i.Id).ToListAsync();
            item1Id = items.Single(i => i.InventoryNumber == "CAM-1").Id;
            item2Id = items.Single(i => i.InventoryNumber == "CAM-2").Id;
        }

        // Create booking #1 at booking revision 1 with CAM-1
        var start = new DateTime(2030, 7, 1, 9, 0, 0, DateTimeKind.Utc);
        var end = start.AddHours(2);
        var createRes = await GraphqlAsync(
            """
            mutation Create($input: CreateBookingInput!) {
              createBooking(input: $input) { id revision reason }
            }
            """,
            new
            {
                input = new
                {
                    reason = "Initial shoot",
                    startTime = start,
                    endTime = end,
                    comment = (string?)null,
                    equipment = new[]
                    {
                        new { eqModelId = model1Id, quantity = 1, selectedItemIds = new[] { item1Id } }
                    },
                }
            },
            token);
        Assert.False(createRes.TryGetProperty("errors", out _), createRes.ToString());
        var bookingId = createRes.GetProperty("data").GetProperty("createBooking").GetProperty("id").GetInt32();

        // Both Tab A and Tab B open booking #1 (booking rev 1, CAM-1)
        var prepRes = await GraphqlAsync(
            """
            mutation Prep($bookingId: Int!, $replaceCart: Boolean!) {
              prepareBookingEdit(bookingId: $bookingId, replaceCart: $replaceCart) {
                revision editingBookingId editingBookingRevision reason
              }
            }
            """,
            new { bookingId, replaceCart = true },
            token);
        Assert.False(prepRes.TryGetProperty("errors", out _), prepRes.ToString());
        var cartRev0 = prepRes.GetProperty("data").GetProperty("prepareBookingEdit").GetProperty("revision").GetInt32();

        // Subcase 1A: Tab B changes selection to CAM-2 BEFORE Tab A submits form
        var tabBSelect = await GraphqlAsync(
            """
            mutation Sel($eqModelId: Int!, $selectedItemIds: [Int!]!, $expectedEditingBookingId: Int, $expectedEditingRevision: Int, $expectedCartRevision: Int) {
              setCartItemSelection(
                eqModelId: $eqModelId
                selectedItemIds: $selectedItemIds
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
                expectedCartRevision: $expectedCartRevision
              ) { revision items { selectedItemIds } }
            }
            """,
            new
            {
                eqModelId = model1Id,
                selectedItemIds = new[] { item2Id },
                expectedEditingBookingId = bookingId,
                expectedEditingRevision = 1,
                expectedCartRevision = cartRev0,
            },
            token);
        Assert.False(tabBSelect.TryGetProperty("errors", out _), tabBSelect.ToString());
        var cartRev1 = tabBSelect.GetProperty("data").GetProperty("setCartItemSelection").GetProperty("revision").GetInt32();
        Assert.True(cartRev1 > cartRev0);

        // Stale Tab A (still on cartRev0) tries setCartDetails -> rejected without altering Tab B's cart
        var staleTabADetails = await GraphqlAsync(
            """
            mutation Details($input: UpdateCartDetailsInput!, $expectedEditingBookingId: Int, $expectedEditingRevision: Int, $expectedCartRevision: Int) {
              setCartDetails(
                input: $input
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
                expectedCartRevision: $expectedCartRevision
              ) { revision reason }
            }
            """,
            new
            {
                input = new { reason = "Reason from stale A" },
                expectedEditingBookingId = bookingId,
                expectedEditingRevision = 1,
                expectedCartRevision = cartRev0,
            },
            token);
        AssertErrorCode(staleTabADetails, CartService.BookingChangedCode);

        // Subcase 1B: Tab A saves details at cartRev1 -> cartRev2; Tab B switches to CAM-1 at cartRev2 -> cartRev3;
        // Tab A then calls updateBookingFromCart(expectedRevision: 1, expectedCartRevision: cartRev2) -> MUST FAIL!
        var tabADetails = await GraphqlAsync(
            """
            mutation Details($input: UpdateCartDetailsInput!, $expectedEditingBookingId: Int, $expectedEditingRevision: Int, $expectedCartRevision: Int) {
              setCartDetails(
                input: $input
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
                expectedCartRevision: $expectedCartRevision
              ) { revision reason }
            }
            """,
            new
            {
                input = new { reason = "Reason from A" },
                expectedEditingBookingId = bookingId,
                expectedEditingRevision = 1,
                expectedCartRevision = cartRev1,
            },
            token);
        Assert.False(tabADetails.TryGetProperty("errors", out _), tabADetails.ToString());
        var cartRev2 = tabADetails.GetProperty("data").GetProperty("setCartDetails").GetProperty("revision").GetInt32();

        var tabBSecondSelect = await GraphqlAsync(
            """
            mutation Sel($eqModelId: Int!, $selectedItemIds: [Int!]!, $expectedEditingBookingId: Int, $expectedEditingRevision: Int, $expectedCartRevision: Int) {
              setCartItemSelection(
                eqModelId: $eqModelId
                selectedItemIds: $selectedItemIds
                expectedEditingBookingId: $expectedEditingBookingId
                expectedEditingRevision: $expectedEditingRevision
                expectedCartRevision: $expectedCartRevision
              ) { revision }
            }
            """,
            new
            {
                eqModelId = model1Id,
                selectedItemIds = new[] { item1Id },
                expectedEditingBookingId = bookingId,
                expectedEditingRevision = 1,
                expectedCartRevision = cartRev2,
            },
            token);
        Assert.False(tabBSecondSelect.TryGetProperty("errors", out _), tabBSecondSelect.ToString());
        var cartRev3 = tabBSecondSelect.GetProperty("data").GetProperty("setCartItemSelection").GetProperty("revision").GetInt32();
        Assert.True(cartRev3 > cartRev2);

        // Tab A tries to checkout with cartRev2 (matching booking rev 1, stale cart rev!)
        var staleUpdate = await GraphqlAsync(
            """
            mutation Upd($bookingId: Int!, $expectedRevision: Int, $expectedCartRevision: Int) {
              updateBookingFromCart(
                bookingId: $bookingId
                expectedRevision: $expectedRevision
                expectedCartRevision: $expectedCartRevision
              ) { id revision reason }
            }
            """,
            new { bookingId, expectedRevision = 1, expectedCartRevision = cartRev2 },
            token);
        AssertErrorCode(staleUpdate, CartService.BookingChangedCode);

        // Booking stayed at revision 1 ("Initial shoot") AND active cart (cartRev3) was NOT cleared
        await using (var db = new AppDbContext(Options))
        {
            var booking = await db.Bookings.Include(b => b.BookingItems).SingleAsync(b => b.Id == bookingId);
            Assert.Equal(1, booking.Revision);
            Assert.Equal("Initial shoot", booking.Reason);
            Assert.Equal(new[] { item1Id }, booking.BookingItems.Select(bi => bi.EqItemId).ToArray());

            var cart = await db.Carts.Include(c => c.Items).SingleAsync();
            Assert.Equal(cartRev3, cart.Revision);
            Assert.Equal(bookingId, cart.EditingBookingId);
            Assert.Single(cart.Items);
        }

        // Subcase 1C: Creating a NEW booking in normal mode with stale cart revision is also rejected
        await GraphqlAsync("mutation { clearCart }", null, token);
        var addRes = await GraphqlAsync(
            """
            mutation Add($eqModelId: Int!, $selectedItemId: Int) {
              addCartItem(eqModelId: $eqModelId, selectedItemId: $selectedItemId) { revision }
            }
            """,
            new { eqModelId = model1Id, selectedItemId = item1Id },
            token);
        var normalRev1 = addRes.GetProperty("data").GetProperty("addCartItem").GetProperty("revision").GetInt32();
        var detailsRes = await GraphqlAsync(
            """
            mutation Details($input: UpdateCartDetailsInput!, $expectedCartRevision: Int) {
              setCartDetails(input: $input, expectedCartRevision: $expectedCartRevision) { revision }
            }
            """,
            new
            {
                input = new { reason = "New booking A", startTime = start.AddDays(2), endTime = end.AddDays(2) },
                expectedCartRevision = normalRev1,
            },
            token);
        var normalRev2 = detailsRes.GetProperty("data").GetProperty("setCartDetails").GetProperty("revision").GetInt32();

        // Tab B changes selection to CAM-2 before Tab A calls createBookingFromCart
        var tabBNormalSel = await GraphqlAsync(
            """
            mutation Sel($eqModelId: Int!, $selectedItemIds: [Int!]!, $expectedCartRevision: Int) {
              setCartItemSelection(eqModelId: $eqModelId, selectedItemIds: $selectedItemIds, expectedCartRevision: $expectedCartRevision) { revision }
            }
            """,
            new { eqModelId = model1Id, selectedItemIds = new[] { item2Id }, expectedCartRevision = normalRev2 },
            token);
        var normalRev3 = tabBNormalSel.GetProperty("data").GetProperty("setCartItemSelection").GetProperty("revision").GetInt32();

        var staleCreate = await GraphqlAsync(
            """
            mutation CreateFromCart($expectedCartRevision: Int) {
              createBookingFromCart(expectedCartRevision: $expectedCartRevision) { id }
            }
            """,
            new { expectedCartRevision = normalRev2 },
            token);
        AssertErrorCode(staleCreate, CartService.BookingChangedCode);

        // No second booking was created and cart (normalRev3 with CAM-2) stayed intact
        await using (var db = new AppDbContext(Options))
        {
            Assert.Equal(1, await db.Bookings.CountAsync());
            var cart = await db.Carts.Include(c => c.Items).SingleAsync();
            Assert.Equal(normalRev3, cart.Revision);
            Assert.Equal(new[] { item2Id }, Assert.Single(cart.Items).SelectedItemIds);
        }
    }

    [PostgresFact]
    public async Task StaleReplaceConsentCannotOverwriteDifferentDraftUntilReconfirmedViaGraphQL()
    {
        var token = await LoginAsync("owner");

        int model1Id, model2Id, item1Id, lensItemId;
        await using (var db = new AppDbContext(Options))
        {
            var models = await db.EqModels.OrderBy(m => m.Id).ToListAsync();
            model1Id = models[0].Id;
            model2Id = models[1].Id;
            var items = await db.EqItems.OrderBy(i => i.Id).ToListAsync();
            item1Id = items.Single(i => i.InventoryNumber == "CAM-1").Id;
            lensItemId = items.Single(i => i.InventoryNumber == "LENS-1").Id;
        }

        var start = new DateTime(2030, 8, 1, 9, 0, 0, DateTimeKind.Utc);
        async Task<int> CreateBookingAsync(string reason, int modelId, int itemId, int dayOffset)
        {
            var res = await GraphqlAsync(
                """
                mutation Create($input: CreateBookingInput!) {
                  createBooking(input: $input) { id }
                }
                """,
                new
                {
                    input = new
                    {
                        reason,
                        startTime = start.AddDays(dayOffset),
                        endTime = start.AddDays(dayOffset).AddHours(2),
                        equipment = new[]
                        {
                            new { eqModelId = modelId, quantity = 1, selectedItemIds = new[] { itemId } }
                        },
                    }
                },
                token);
            Assert.False(res.TryGetProperty("errors", out _), res.ToString());
            return res.GetProperty("data").GetProperty("createBooking").GetProperty("id").GetInt32();
        }

        var booking1Id = await CreateBookingAsync("Booking #1", model1Id, item1Id, 0);
        var booking2Id = await CreateBookingAsync("Booking #2", model2Id, lensItemId, 2);

        // Tab A opens Booking #1 for edit (cart rev R1)
        var prep1 = await GraphqlAsync(
            """
            mutation Prep($bookingId: Int!, $replaceCart: Boolean!) {
              prepareBookingEdit(bookingId: $bookingId, replaceCart: $replaceCart) { revision editingBookingId }
            }
            """,
            new { bookingId = booking1Id, replaceCart = true },
            token);
        Assert.False(prep1.TryGetProperty("errors", out _), prep1.ToString());
        var rev1 = prep1.GetProperty("data").GetProperty("prepareBookingEdit").GetProperty("revision").GetInt32();

        // Tab B explicitly replaces Booking #1 draft with Booking #2 (consent bound to rev1 -> becomes rev2)
        var prep2 = await GraphqlAsync(
            """
            mutation Prep($bookingId: Int!, $replaceCart: Boolean!, $expectedCartRevision: Int) {
              prepareBookingEdit(bookingId: $bookingId, replaceCart: $replaceCart, expectedCartRevision: $expectedCartRevision) {
                revision editingBookingId reason
              }
            }
            """,
            new { bookingId = booking2Id, replaceCart = true, expectedCartRevision = rev1 },
            token);
        Assert.False(prep2.TryGetProperty("errors", out _), prep2.ToString());
        var rev2 = prep2.GetProperty("data").GetProperty("prepareBookingEdit").GetProperty("revision").GetInt32();
        Assert.True(rev2 > rev1);

        // Tab A clicks "Load actual booking #1" with stale consent (replaceCart: true, expectedCartRevision: rev1)
        // -> MUST be rejected with CART_REPLACE_REQUIRED mentioning Booking #2!
        var stalePrep1 = await GraphqlAsync(
            """
            mutation Prep($bookingId: Int!, $replaceCart: Boolean!, $expectedCartRevision: Int) {
              prepareBookingEdit(bookingId: $bookingId, replaceCart: $replaceCart, expectedCartRevision: $expectedCartRevision) {
                revision editingBookingId
              }
            }
            """,
            new { bookingId = booking1Id, replaceCart = true, expectedCartRevision = rev1 },
            token);
        AssertErrorCode(stalePrep1, CartService.ReplaceRequiredCode);
        Assert.Contains($"#{booking2Id}", stalePrep1.GetProperty("errors")[0].GetProperty("message").GetString()!);

        // Same for addBookingItemsToCart(replaceCart: true, expectedCartRevision: rev1) -> MUST be rejected!
        var staleRepeat = await GraphqlAsync(
            """
            mutation Repeat($bookingId: Int!, $replaceCart: Boolean!, $expectedCartRevision: Int) {
              addBookingItemsToCart(bookingId: $bookingId, replaceCart: $replaceCart, expectedCartRevision: $expectedCartRevision) {
                revision editingBookingId
              }
            }
            """,
            new { bookingId = booking1Id, replaceCart = true, expectedCartRevision = rev1 },
            token);
        AssertErrorCode(staleRepeat, CartService.ReplaceRequiredCode);
        Assert.Contains($"#{booking2Id}", staleRepeat.GetProperty("errors")[0].GetProperty("message").GetString()!);

        // Draft #2 in PostgreSQL is still intact
        await using (var db = new AppDbContext(Options))
        {
            var cart = await db.Carts.SingleAsync();
            Assert.Equal(booking2Id, cart.EditingBookingId);
            Assert.Equal("Booking #2", cart.Reason);
            Assert.Equal(rev2, cart.Revision);
        }

        // After refreshing and confirming against rev2, explicit replacement with Booking #1 succeeds
        var confirmedPrep1 = await GraphqlAsync(
            """
            mutation Prep($bookingId: Int!, $replaceCart: Boolean!, $expectedCartRevision: Int) {
              prepareBookingEdit(bookingId: $bookingId, replaceCart: $replaceCart, expectedCartRevision: $expectedCartRevision) {
                revision editingBookingId reason
              }
            }
            """,
            new { bookingId = booking1Id, replaceCart = true, expectedCartRevision = rev2 },
            token);
        Assert.False(confirmedPrep1.TryGetProperty("errors", out _), confirmedPrep1.ToString());
        var prep1Data = confirmedPrep1.GetProperty("data").GetProperty("prepareBookingEdit");
        Assert.Equal(booking1Id, prep1Data.GetProperty("editingBookingId").GetInt32());
        var rev3 = prep1Data.GetProperty("revision").GetInt32();

        // Explicit confirmed repeat against rev3 also succeeds
        var confirmedRepeat = await GraphqlAsync(
            """
            mutation Repeat($bookingId: Int!, $replaceCart: Boolean!, $expectedCartRevision: Int) {
              addBookingItemsToCart(bookingId: $bookingId, replaceCart: $replaceCart, expectedCartRevision: $expectedCartRevision) {
                revision editingBookingId items { eqModelId }
              }
            }
            """,
            new { bookingId = booking2Id, replaceCart = true, expectedCartRevision = rev3 },
            token);
        Assert.False(confirmedRepeat.TryGetProperty("errors", out _), confirmedRepeat.ToString());
        Assert.Equal(JsonValueKind.Null, confirmedRepeat.GetProperty("data").GetProperty("addBookingItemsToCart").GetProperty("editingBookingId").ValueKind);
    }

    [PostgresFact]
    public async Task AdminDashboardSummaryRequiresAdminAndReturnsLiveCountsViaGraphQL()
    {
        var query = """
            query {
              adminDashboardSummary {
                pendingBookingsCount
                overdueBookingsCount
                oldOverdueBookingsCount
                activeBookingsCount
                todayPickupsCount
                todayReturnsCount
                newFeedbackCount
                inProgressFeedbackCount
                equipmentModelsCount
                equipmentUnitsCount
                inoperableUnitsCount
                totalUsersCount
                bannedUsersCount
                pendingBookings { id revision reason equipmentCount hasWarnings userName }
                overdueBookings { id revision reason }
                todaySchedule { id revision reason }
                openFeedback { id subject status authorName }
              }
            }
            """;

        // Guest is rejected.
        var guestRes = await GraphqlAsync(query);
        AssertErrorCode(guestRes, "AUTH_NOT_AUTHENTICATED");

        // Regular user is rejected.
        var userToken = await LoginAsync("owner");
        var userRes = await GraphqlAsync(query, token: userToken);
        AssertErrorCode(userRes, "AUTH_NOT_AUTHORIZED");

        var now = DateTime.UtcNow;
        await using (var db = new AppDbContext(Options))
        {
            var owner = await db.Users.SingleAsync(u => u.Login == "owner");
            var admin = new User
            {
                Login = "dash-admin",
                Name = "Dashboard Admin",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password, 4),
                JoinYear = now.Year,
                Role = UserRole.Admin,
            };
            db.Users.Add(admin);
            var item = await db.EqItems.FirstAsync(i => i.InventoryNumber == "CAM-1");
            db.Bookings.AddRange(
                new Booking
                {
                    UserId = owner.Id,
                    Reason = "Pending Shoot",
                    Status = BookingStatus.Pending,
                    StartTime = now.AddHours(2),
                    EndTime = now.AddHours(4),
                    WarningsJson = """{"note":["Check battery"]}""",
                    BookingItems = [new BookingItem { EqItemId = item.Id, StartDate = now.AddHours(2), EndDate = now.AddHours(4) }],
                },
                new Booking
                {
                    UserId = owner.Id,
                    Reason = "Old Archived Shoot",
                    Status = BookingStatus.Approved,
                    StartTime = now.AddDays(-25),
                    EndTime = now.AddDays(-20),
                    WarningsJson = "{}",
                },
                new Booking
                {
                    UserId = owner.Id,
                    Reason = "Overdue Shoot",
                    Status = BookingStatus.Approved,
                    StartTime = now.AddDays(-2),
                    EndTime = now.AddHours(-1),
                    WarningsJson = "{}",
                });
            db.Feedbacks.Add(new Feedback
            {
                UserId = owner.Id,
                RequestId = Guid.NewGuid(),
                Kind = FeedbackKind.Problem,
                Subject = "Broken tripod",
                Message = "Leg lock stuck",
                Status = FeedbackStatus.New,
                CreatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        var adminToken = await LoginAsync("dash-admin");
        var adminRes = await GraphqlAsync(query, token: adminToken);
        Assert.False(adminRes.TryGetProperty("errors", out _), adminRes.ToString());

        var summary = adminRes.GetProperty("data").GetProperty("adminDashboardSummary");
        Assert.Equal(1, summary.GetProperty("pendingBookingsCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("overdueBookingsCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("oldOverdueBookingsCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("newFeedbackCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("equipmentModelsCount").GetInt32());
        Assert.Equal(3, summary.GetProperty("equipmentUnitsCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("totalUsersCount").GetInt32());
        Assert.Equal("Pending Shoot", summary.GetProperty("pendingBookings")[0].GetProperty("reason").GetString());
        Assert.True(summary.GetProperty("pendingBookings")[0].GetProperty("hasWarnings").GetBoolean());
        // Most recent overdue comes first.
        Assert.Equal("Overdue Shoot", summary.GetProperty("overdueBookings")[0].GetProperty("reason").GetString());
        Assert.Equal("Old Archived Shoot", summary.GetProperty("overdueBookings")[1].GetProperty("reason").GetString());
        Assert.Equal("Broken tripod", summary.GetProperty("openFeedback")[0].GetProperty("subject").GetString());

        // Non-admin cannot bulk-complete overdue bookings.
        var bulkMutation = "mutation($before: DateTime!) { completeOverdueBookings(before: $before) }";
        var cutoff = now.AddDays(-7).ToString("O");
        var userBulk = await GraphqlAsync(bulkMutation, new { before = cutoff }, userToken);
        AssertErrorCode(userBulk, "AUTH_NOT_AUTHORIZED");

        // Admin bulk-completes only bookings older than 7 days, leaving recent overdue intact.
        var adminBulk = await GraphqlAsync(bulkMutation, new { before = cutoff }, adminToken);
        Assert.False(adminBulk.TryGetProperty("errors", out _), adminBulk.ToString());
        Assert.Equal(1, adminBulk.GetProperty("data").GetProperty("completeOverdueBookings").GetInt32());

        var afterRes = await GraphqlAsync(query, token: adminToken);
        Assert.False(afterRes.TryGetProperty("errors", out _), afterRes.ToString());
        var afterSummary = afterRes.GetProperty("data").GetProperty("adminDashboardSummary");
        Assert.Equal(1, afterSummary.GetProperty("overdueBookingsCount").GetInt32());
        Assert.Equal(0, afterSummary.GetProperty("oldOverdueBookingsCount").GetInt32());
        Assert.Equal("Overdue Shoot", afterSummary.GetProperty("overdueBookings")[0].GetProperty("reason").GetString());
    }

    private async Task<string> LoginAsync(string login)
    {
        var body = await GraphqlAsync(
            "mutation($input: LoginInput!) { login(input: $input) { accessToken } }",
            new { input = new { login, password = Password } });
        Assert.False(body.TryGetProperty("errors", out _), body.ToString());
        return body.GetProperty("data").GetProperty("login").GetProperty("accessToken").GetString()!;
    }

    private async Task<JsonElement> GraphqlAsync(string query, object? variables = null, string? token = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new { query, variables }),
        };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.False(string.IsNullOrWhiteSpace(raw), $"Empty response ({(int)response.StatusCode} {response.StatusCode})");
        return JsonDocument.Parse(raw).RootElement.Clone();
    }

    private static void AssertErrorCode(JsonElement body, string expectedCode)
    {
        Assert.True(body.TryGetProperty("errors", out var errors), $"Expected GraphQL errors, got: {body}");
        Assert.Contains(errors.EnumerateArray(), e =>
            e.TryGetProperty("extensions", out var ext) &&
            ext.TryGetProperty("code", out var code) &&
            code.GetString() == expectedCode);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"result":{"message_id":1}}""", Encoding.UTF8, "application/json"),
            });
    }
}
