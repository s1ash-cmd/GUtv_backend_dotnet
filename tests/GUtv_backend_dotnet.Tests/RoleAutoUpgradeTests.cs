using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace GUtv_backend_dotnet.Tests;

public class RoleAutoUpgradeTests
{
    [Theory]
    [InlineData(2026, 2026, 9, 1, 0, 0, false)]
    [InlineData(2026, 2026, 12, 31, 20, 59, false)] // 23:59 MSK Dec 31, 2026
    [InlineData(2026, 2026, 12, 31, 21, 0, false)]  // 00:00 MSK Jan 1, 2027
    [InlineData(2026, 2027, 8, 31, 20, 59, false)]  // 23:59 MSK Aug 31, 2027
    [InlineData(2026, 2027, 8, 31, 21, 0, true)]    // 00:00 MSK Sep 1, 2027
    [InlineData(2026, 2027, 9, 15, 12, 0, true)]
    [InlineData(2026, 2028, 1, 10, 12, 0, true)]
    public void EligibilityStartsSeptemberOfNextYearInMoscowTime(
        int joinYear, int utcYear, int utcMonth, int utcDay, int utcHour, int utcMinute, bool expected)
    {
        var utcNow = new DateTime(utcYear, utcMonth, utcDay, utcHour, utcMinute, 0, DateTimeKind.Utc);
        Assert.Equal(expected, UserService.IsEligibleForAutoOsnovaUpgrade(joinYear, utcNow));
    }

    [Fact]
    public async Task AutoUpgradePromotesOnlyStartingSeptemberNextYear()
    {
        await using var db = await OpenDbAsync();
        var user = new User { Id = 1, Login = "student26", Name = "Студент", Role = UserRole.User, JoinYear = 2026 };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var service = new UserService(db);

        // Before September 2027 (Aug 31, 2027 23:59 MSK)
        await service.EnsureRoleUpgradeOnAuthorizationAsync(user, new DateTime(2027, 8, 31, 20, 59, 0, DateTimeKind.Utc));
        Assert.Equal(UserRole.User, (await db.Users.AsNoTracking().SingleAsync()).Role);

        // September 1, 2027 00:00 MSK
        await service.EnsureRoleUpgradeOnAuthorizationAsync(user, new DateTime(2027, 8, 31, 21, 0, 0, DateTimeKind.Utc));
        Assert.Equal(UserRole.Osnova, (await db.Users.AsNoTracking().SingleAsync()).Role);
    }

    [Fact]
    public async Task ManualDemotionToUserIsNotUndoneOnLoginOrTokenRefresh()
    {
        await using var db = await OpenDbAsync();
        var user = new User
        {
            Id = 1,
            Login = "demoted",
            Name = "Пониженный",
            Role = UserRole.Osnova,
            JoinYear = DateTime.UtcNow.Year - 2
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var userService = new UserService(db);
        var authService = new AuthService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = "regression-test-key-at-least-32-bytes-long",
            ["Jwt:Issuer"] = "regression-tests",
            ["Jwt:Audience"] = "regression-tests"
        }).Build());
        var sessionService = new UserSessionService(db, userService, authService);

        var updated = await userService.SetRole(user.Id, UserRole.User);
        Assert.Equal(UserRole.User, updated.Role);
        Assert.True(updated.SkipAutoOsnovaUpgrade);

        var created = await sessionService.CreateAsync(user.Id, "browser");
        Assert.Equal(UserRole.User, created.User.Role);

        var rotated = await sessionService.RotateAsync(created.RefreshToken);
        Assert.Equal(UserRole.User, rotated.User.Role);

        var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.Equal(UserRole.User, persisted.Role);
        Assert.True(persisted.SkipAutoOsnovaUpgrade);
    }

    private static async Task<TestDb> OpenDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        var db = new TestDb(options, connection);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private sealed class TestDb(DbContextOptions<AppDbContext> options, SqliteConnection connection) : AppDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<User>().Property(u => u.NormalizedLogin)
                .HasComputedColumnSql(null).ValueGeneratedNever();
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
