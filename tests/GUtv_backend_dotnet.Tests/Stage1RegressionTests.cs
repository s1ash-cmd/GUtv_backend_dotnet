using System.Data.Common;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using GUtv_backend_dotnet.Services.Telegram;
using HotChocolate;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Telegram.Bot;

namespace GUtv_backend_dotnet.Tests;

public class Stage1RegressionTests
{
    private static readonly DateTime Start = new(2030, 5, 10, 10, 0, 0, DateTimeKind.Utc);
    private static CreateBookingInput Input(params CreateBookingEquipmentInput[] equipment) =>
        new("Съемка", Start, Start.AddHours(2), null, equipment);

    [Fact]
    public async Task CartEditRejectsStaleRevisionAndPreservesUserDraft()
    {
        await using var fixture = await Fixture.CreateAsync();
        var booking = await fixture.Bookings.CreateBookingAsync(Input(new CreateBookingEquipmentInput(1, 1, [1])), 1);

        var cart = await fixture.Carts.PrepareBookingEditAsync(1, booking.Id, isAdmin: false);
        Assert.Equal(booking.Revision, cart.EditingBookingRevision);

        // Admin approves the booking while the owner is editing it in the cart (bumps Revision).
        await fixture.Bookings.ApproveBookingAsync(booking.Id, booking.Revision, 2, "Согласовано");

        // Owner updates draft in cart and tries to save -> must fail with BOOKING_CHANGED and keep cart intact.
        await fixture.Carts.SetCartDetailsAsync(1, new UpdateCartDetailsInput(Reason: "Новое название"));
        var error = await Assert.ThrowsAsync<GraphQLException>(() =>
            fixture.Carts.UpdateBookingFromCartAsync(1, booking.Id, isAdmin: false));
        Assert.Equal("BOOKING_CHANGED", Assert.Single(error.Errors).Code);

        // Re-entering edit without replaceCart must require explicit reload confirmation and preserve the draft.
        var replaceError = await Assert.ThrowsAsync<GraphQLException>(() =>
            fixture.Carts.PrepareBookingEditAsync(1, booking.Id, isAdmin: false));
        Assert.Equal("CART_REPLACE_REQUIRED", Assert.Single(replaceError.Errors).Code);

        var preserved = await fixture.Carts.GetOrCreateCartAsync(1);
        Assert.Equal(booking.Revision, preserved.EditingBookingRevision);
        Assert.Equal("Новое название", preserved.Reason);
        Assert.Equal(new[] { 1 }, Assert.Single(preserved.Items).SelectedItemIds);

        // Booking stayed Approved with admin's comment untouched.
        var current = await fixture.Bookings.GetBookingByIdAsync(booking.Id, 2, isAdmin: true);
        Assert.Equal(BookingStatus.Approved, current.Status);
        Assert.Equal("Согласовано", current.AdminComment);
    }

    [Theory]
    [InlineData(BookingStatus.Cancelled, false)]
    [InlineData(BookingStatus.Cancelled, true)]
    [InlineData(BookingStatus.Completed, false)]
    [InlineData(BookingStatus.Completed, true)]
    public async Task CancelledAndCompletedBookingsCannotBeEditedEvenByAdmin(BookingStatus terminalStatus, bool isAdmin)
    {
        await using var fixture = await Fixture.CreateAsync();
        var booking = await fixture.Bookings.CreateBookingAsync(Input(new CreateBookingEquipmentInput(1, 1, [1])), 1);
        if (terminalStatus == BookingStatus.Cancelled)
        {
            await fixture.Bookings.CancelBookingAsync(booking.Id, 1, false, booking.Revision);
        }
        else
        {
            var approved = await fixture.Bookings.ApproveBookingAsync(booking.Id, booking.Revision, 2);
            await fixture.Bookings.CompleteBookingAsync(booking.Id, approved.Revision, 2);
        }

        var actorId = isAdmin ? 2 : 1;
        await Assert.ThrowsAsync<GraphQLException>(() =>
            fixture.Carts.PrepareBookingEditAsync(actorId, booking.Id, isAdmin));
        await Assert.ThrowsAsync<GraphQLException>(() =>
            fixture.Bookings.UpdateBookingAsync(booking.Id, Input(new CreateBookingEquipmentInput(1, 1, [1])), actorId, isAdmin));

        var unchanged = await fixture.Bookings.GetBookingByIdAsync(booking.Id, 2, true);
        Assert.Equal(terminalStatus, unchanged.Status);
    }

    [Fact]
    public async Task RepeatingBookingWithArchivedAndFaultyUnitsExposesThemAndAllowsCleanup()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Db.EqItems.Add(new EqItem { Id = 3, EqModelId = 1, InventoryNumber = "CAM-3", Operable = true });
        await fixture.Db.SaveChangesAsync();

        var booking = await fixture.Bookings.CreateBookingAsync(
            Input(new CreateBookingEquipmentInput(1, 2, [1, 2])), 1);
        await fixture.Bookings.CancelBookingAsync(booking.Id, 1, false, booking.Revision);

        // Archive CAM-1 and mark CAM-2 inoperable.
        await new EquipmentService(fixture.Db).DeleteItemAsync(1);
        (await fixture.Db.EqItems.FindAsync(2))!.Operable = false;
        await fixture.Db.SaveChangesAsync();

        // Repeat booking: preserves full composition (no silent drop or auto-swap).
        var cart = await fixture.Carts.AddBookingItemsToCartAsync(1, booking.Id);
        Assert.Equal(new[] { 1, 2 }, Assert.Single(cart.Items).SelectedItemIds.Order());

        // Cart options include archived CAM-1 with its real inventory number for the user who has it selected.
        var options = await fixture.Carts.GetEquipmentOptionsAsync(1, 1, Start, Start.AddHours(2));
        var archivedOption = Assert.Single(options, o => o.Id == 1);
        Assert.Equal("CAM-1", archivedOption.InventoryNumber);
        Assert.True(archivedOption.Archived);
        Assert.False(archivedOption.Available);
        // Other users do not see archived CAM-1.
        Assert.DoesNotContain(await fixture.Carts.GetEquipmentOptionsAsync(2, 1, Start, Start.AddHours(2)), o => o.Id == 1);

        // User can remove CAM-1 while CAM-2 is still checked, and can select replacement CAM-3 before unchecking CAM-2!
        var afterRemovingArchived = await fixture.Carts.SetCartItemSelectionAsync(1, 1, [2]);
        Assert.Equal(new[] { 2 }, Assert.Single(afterRemovingArchived.Items).SelectedItemIds);
        var withReplacement = await fixture.Carts.SetCartItemSelectionAsync(1, 1, [2, 3]);
        Assert.Equal(new[] { 2, 3 }, Assert.Single(withReplacement.Items).SelectedItemIds.Order());

        // Checkout still rejects while faulty CAM-2 remains selected.
        await fixture.Carts.SetCartDetailsAsync(1, new("Повтор", Start, Start.AddHours(2), null));
        var faultyErr = await Assert.ThrowsAsync<GraphQLException>(() => fixture.Carts.CreateBookingFromCartAsync(1));
        Assert.Contains("CAM-2", Assert.Single(faultyErr.Errors).Message);

        // After unchecking CAM-2, checkout succeeds with CAM-3.
        await fixture.Carts.SetCartItemSelectionAsync(1, 1, [3]);
        var created = await fixture.Carts.CreateBookingFromCartAsync(1);
        Assert.Equal(3, Assert.Single(created.BookingItems).EqItemId);
    }

    [Fact]
    public async Task EquipmentNameWildcardsDoNotCollideAndRenamingToRoninUpdatesAccess()
    {
        await using var fixture = await Fixture.CreateAsync();
        var equipment = new EquipmentService(fixture.Db);

        var percentModel = await equipment.CreateModelAsync(
            new CreateEqModelInput("LED 100%", null, EqCategory.Light, "{}", Osnova: false));
        // Must NOT collide with "LED 100%" even though '%' is a LIKE wildcard.
        var hundredModel = await equipment.CreateModelAsync(
            new CreateEqModelInput("LED 100W", null, EqCategory.Light, "{}", Osnova: false));
        Assert.NotEqual(percentModel.Id, hundredModel.Id);

        // Search for literal "100%" must match only "LED 100%", not "LED 100W".
        var found = await equipment.GetModelsByNameAsync("100%");
        Assert.Equal(percentModel.Id, Assert.Single(found).Id);

        // Underscore wildcard must not collide either.
        var underModel = await equipment.CreateModelAsync(
            new CreateEqModelInput("Mic_1", null, EqCategory.Sound, "{}"));
        var micA1 = await equipment.CreateModelAsync(
            new CreateEqModelInput("MicA1", null, EqCategory.Sound, "{}"));
        Assert.NotEqual(underModel.Id, micA1.Id);

        // Renaming a regular model via UpdateModelPropertiesAsync to include "Ronin" upgrades its Access.
        Assert.Equal(EqAccess.User, micA1.Access);
        var renamed = await equipment.UpdateModelPropertiesAsync(
            micA1.Id, new UpdateEqModelPropertiesInput("DJI Ronin RS4", null, null));
        Assert.Equal(EqAccess.Ronin, renamed.Access);
    }

    [Fact]
    public async Task CreateModelWithInitialItemCountIsAtomic()
    {
        await using var fixture = await Fixture.CreateAsync();
        var equipment = new EquipmentService(fixture.Db);

        var created = await equipment.CreateModelAsync(
            new CreateEqModelInput("Sony FX3", "Кинокамера", EqCategory.Camera, "{}", Osnova: true, InitialItemCount: 3));
        var items = await equipment.GetItemsByModelAsync(created.Id);
        Assert.Equal(3, items.Count);
        Assert.Equal(
            new[] { $"0-{created.Id:D3}-01", $"0-{created.Id:D3}-02", $"0-{created.Id:D3}-03" },
            items.Select(i => i.InventoryNumber).Order().ToArray());

        // Invalid counts are rejected without creating a model.
        await Assert.ThrowsAsync<GraphQLException>(() => equipment.CreateModelAsync(
            new CreateEqModelInput("InvalidCount", null, EqCategory.Camera, "{}", InitialItemCount: -1)));
        await Assert.ThrowsAsync<GraphQLException>(() => equipment.CreateModelAsync(
            new CreateEqModelInput("TooMany", null, EqCategory.Camera, "{}", InitialItemCount: 101)));
        Assert.DoesNotContain(await fixture.Db.EqModels.AsNoTracking().ToListAsync(),
            m => m.Name is "InvalidCount" or "TooMany");
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has space1")]
    [InlineData("has\ttab12")]
    [InlineData("has\nline1")]
    public async Task UnifiedPasswordValidationRejectsWeakOrWhitespacePasswords(string badPassword)
    {
        await using var fixture = await Fixture.CreateAsync();
        var users = new UserService(fixture.Db);
        await Assert.ThrowsAsync<GraphQLException>(() => users.CreateUser("newuser", badPassword, "Имя"));
    }

    [Fact]
    public async Task RegistrationEnforcesLoginNameAndPasswordByteLimits()
    {
        await using var fixture = await Fixture.CreateAsync();
        var users = new UserService(fixture.Db);

        await Assert.ThrowsAsync<GraphQLException>(() =>
            users.CreateUser(new string('a', UserService.MaxLoginLength + 1), "ValidPass1", "Имя"));
        await Assert.ThrowsAsync<GraphQLException>(() =>
            users.CreateUser("bad login", "ValidPass1", "Имя"));
        await Assert.ThrowsAsync<GraphQLException>(() =>
            users.CreateUser("validuser", "ValidPass1", new string('Я', UserService.MaxNameLength + 1)));
        // 40 Cyrillic chars = 80 UTF-8 bytes > 72 BCrypt limit.
        await Assert.ThrowsAsync<GraphQLException>(() =>
            users.CreateUser("validuser", new string('п', 40), "Имя"));
    }

    private sealed class Fixture(SqliteConnection connection, AppDbContext db) : IAsyncDisposable
    {
        public AppDbContext Db { get; } = db;
        public BookingService Bookings { get; } = new(db, new TelegramNotificationService(
            new TelegramBotClient("123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghi"), db,
            NullLogger<TelegramNotificationService>.Instance));
        public CartService Carts => new(Db, Bookings);

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new TestDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection).AddInterceptors(new LockInterceptor()).Options);
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                new User { Id = 1, Login = "owner", Name = "Owner" },
                new User { Id = 2, Login = "admin", Name = "Admin", Role = UserRole.Admin });
            db.EqModels.Add(new EqModel { Id = 1, Name = "Camera", Access = EqAccess.User });
            db.EqItems.AddRange(
                new EqItem { Id = 1, EqModelId = 1, InventoryNumber = "CAM-1" },
                new EqItem { Id = 2, EqModelId = 1, InventoryNumber = "CAM-2" });
            await db.SaveChangesAsync();
            return new Fixture(connection, db);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class TestDbContext(DbContextOptions<AppDbContext> options) : AppDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<User>().Property(user => user.NormalizedLogin)
                .HasComputedColumnSql("lower(trim(\"Login\"))", stored: true);
        }
    }

    private sealed class LockInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
                return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(1));
            return ValueTask.FromResult(result);
        }
    }
}
