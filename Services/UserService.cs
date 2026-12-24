using System.Security.Cryptography;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GUtv_backend_dotnet.Services;

public class UserService
{
    private readonly AppDbContext _db;

    private static readonly Func<AppDbContext, long, Task<User?>> UserByTelegramChatIdQuery =
        EF.CompileAsyncQuery((AppDbContext ctx, long chatId) =>
            ctx.Users.AsNoTracking().FirstOrDefault(u => u.TelegramChatId == chatId));

    public UserService(AppDbContext db)
    {
        _db = db;
    }

    public const int MaxLoginLength = 64;
    public const int MaxNameLength = 120;
    public const int AutoOsnovaUpgradeMonth = 9;

    private static readonly TimeZoneInfo StudioTimeZone =
        TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");

    public async Task<User> CreateUser(
        string login, string password, string name,
        UserRole role = UserRole.User, int? joinYear = null)
    {
        if (string.IsNullOrWhiteSpace(login))
            throw new GraphQLException("Логин обязателен");

        if (string.IsNullOrWhiteSpace(name))
            throw new GraphQLException("Имя обязательно");

        login = login.Trim();
        name = name.Trim();

        if (login.Length > MaxLoginLength)
            throw new GraphQLException($"Логин не должен превышать {MaxLoginLength} символов");

        if (login.Any(char.IsWhiteSpace))
            throw new GraphQLException("Логин не должен содержать пробелы");

        if (name.Length > MaxNameLength)
            throw new GraphQLException($"Имя не должно превышать {MaxNameLength} символов");

        PasswordService.ValidatePassword(password);

        // Hash outside the lock so password hashing does not serialize registrations.
        var passwordHash = HashPassword(password);
        await using var transaction = await _db.Database.BeginTransactionAsync();
        try
        {
            // A single database lock also makes first-administrator selection atomic.
            await AdvisoryLocks.AcquireAsync(_db, AdvisoryLockGroup.UserRegistration, 0);

            if (await FindByLogin(login).AnyAsync())
                throw new GraphQLException("Пользователь с таким логином уже существует");

            var user = new User
            {
                Login = login,
                PasswordHash = passwordHash,
                Name = name,
                AvatarSeed = GenerateAvatarSeed(),
                Role = role,
                JoinYear = joinYear ?? TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, StudioTimeZone).Year
            };

            if (!await _db.Users.AnyAsync())
                user.Role = UserRole.Admin;

            _db.Users.Add(user);
            await _db.SaveChangesAsync();
            await transaction.CommitAsync();
            return user;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
               { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Users_NormalizedLogin" })
        {
            await transaction.RollbackAsync();
            _db.ChangeTracker.Clear();
            throw new GraphQLException("Пользователь с таким логином уже существует");
        }
        catch
        {
            await transaction.RollbackAsync();
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<User?> GetByLoginAsync(string login)
    {
        return await FindByLogin(login.Trim()).AsNoTracking().FirstOrDefaultAsync();
    }

    // Normalize both operands in PostgreSQL, using the same rules as the unique column.
    // Parameters stay SQL parameters: '%' and '_' are literal login characters.
    private IQueryable<User> FindByLogin(string login) =>
        _db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"NormalizedLogin\" = lower(btrim({login}))");

    public async Task<User?> GetByIdAsync(int id)
    {
        return await _db.Users.FindAsync(id);
    }

    public const int UsersPageSize = 50;

    // The administrators' user list: one page, plus how many people each tab holds.
    public async Task<UserPagePayload> GetUsersPageAsync(
        int page = 1, string? search = null, UserListGroup group = UserListGroup.All, bool descending = false)
    {
        if (page < 1)
            throw new GraphQLException("Номер страницы должен быть больше 0");

        var term = search?.Trim().TrimStart('@').ToLowerInvariant();
        var hasSearch = !string.IsNullOrEmpty(term);

        if (_db.Database.IsNpgsql() && !hasSearch && page == 1)
            return await GetUsersPageFirstUnfilteredNpgsqlAsync(group, descending);

        var byGroup = await _db.Users.AsNoTracking()
            .GroupBy(u => new { u.Banned, u.Role })
            .Select(g => new { g.Key.Banned, g.Key.Role, Count = g.Count() })
            .ToListAsync();
        int CountOf(UserListGroup wanted) =>
            byGroup.Where(g => GroupOf(g.Banned, g.Role) == wanted).Sum(g => g.Count);
        var counts = new UserGroupCounts(
            byGroup.Sum(g => g.Count), CountOf(UserListGroup.Admins), CountOf(UserListGroup.Osnova),
            CountOf(UserListGroup.Users), CountOf(UserListGroup.Banned));

        var query = _db.Users.AsNoTracking();
        // A banned person is listed under "banned" only, whatever their role.
        query = group switch
        {
            UserListGroup.Banned => query.Where(u => u.Banned),
            UserListGroup.Admins => query.Where(u => !u.Banned && u.Role == UserRole.Admin),
            UserListGroup.Osnova => query.Where(u =>
                !u.Banned && (u.Role == UserRole.Osnova || u.Role == UserRole.Ronin)),
            UserListGroup.Users => query.Where(u => !u.Banned && u.Role == UserRole.User),
            _ => query
        };

        if (hasSearch)
        {
            if (_db.Database.IsNpgsql())
            {
                var pattern = "%" + term!.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
                query = query.Where(u =>
                    EF.Functions.ILike(u.Name, pattern, "\\") ||
                    EF.Functions.ILike(u.Login, pattern, "\\") ||
                    (u.TelegramUsername != null && EF.Functions.ILike(u.TelegramUsername, pattern, "\\")));
            }
            else
            {
                query = query.Where(u =>
                    u.Name.ToLower().Contains(term!) ||
                    u.Login.ToLower().Contains(term!) ||
                    (u.TelegramUsername != null && u.TelegramUsername.ToLower().Contains(term!)));
            }
        }

        var ordered = descending
            ? query.OrderByDescending(u => u.Name.ToLower()).ThenByDescending(u => u.Id)
            : query.OrderBy(u => u.Name.ToLower()).ThenBy(u => u.Id);

        int totalCount;
        List<User> items;
        if (!hasSearch)
        {
            totalCount = CountForGroup(counts, group);
            var lastPage = totalCount == 0 ? 1 : (totalCount - 1) / UsersPageSize + 1;
            page = Math.Min(page, lastPage);
            items = totalCount == 0
                ? []
                : await ordered.Skip((page - 1) * UsersPageSize).Take(UsersPageSize).ToListAsync();
        }
        else if (page == 1)
        {
            items = await ordered.Take(UsersPageSize + 1).ToListAsync();
            if (items.Count <= UsersPageSize)
            {
                totalCount = items.Count;
            }
            else
            {
                items.RemoveAt(UsersPageSize);
                totalCount = await query.CountAsync();
            }
        }
        else
        {
            totalCount = await query.CountAsync();
            var lastPage = totalCount == 0 ? 1 : (totalCount - 1) / UsersPageSize + 1;
            page = Math.Min(page, lastPage);
            items = totalCount == 0
                ? []
                : await ordered.Skip((page - 1) * UsersPageSize).Take(UsersPageSize).ToListAsync();
        }

        return new UserPagePayload(items, totalCount, page, UsersPageSize, counts);
    }

    private Task<UserPagePayload> GetUsersPageFirstUnfilteredNpgsqlAsync(UserListGroup group, bool descending) =>
        PostgresBatchHelper.ExecuteConnectionAsync(_db, async (connection, transaction, ct) =>
        {
            var groupWhere = group switch
            {
                UserListGroup.Banned => "WHERE \"Banned\"",
                UserListGroup.Admins => "WHERE NOT \"Banned\" AND \"Role\" = 3",
                UserListGroup.Osnova => "WHERE NOT \"Banned\" AND \"Role\" IN (1, 2)",
                UserListGroup.Users => "WHERE NOT \"Banned\" AND \"Role\" = 0",
                _ => ""
            };
            var orderClause = descending
                ? "lower(\"Name\") DESC, \"Id\" DESC"
                : "lower(\"Name\") ASC, \"Id\" ASC";

            await using var batch = new NpgsqlBatch(connection, transaction);
            batch.AddCommand("""
                SELECT "Banned", "Role", COUNT(*)::int
                FROM "Users"
                GROUP BY "Banned", "Role"
                """);
            batch.AddCommand($"""
                SELECT "Id", "Login", "Name", "AvatarSeed", "AvatarUrl",
                       "TelegramChatId", "TelegramUsername", "Role", "Banned", "BanReason", "JoinYear"
                FROM "Users"
                {groupWhere}
                ORDER BY {orderClause}
                LIMIT @limit
                """)
                .WithParam("limit", UsersPageSize);

            await using var reader = await batch.ExecuteReaderAsync(ct);

            int all = 0, admins = 0, osnova = 0, users = 0, banned = 0;
            while (await reader.ReadAsync(ct))
            {
                var isBanned = reader.GetBoolean(0);
                var role = (UserRole)reader.GetInt32(1);
                var count = reader.GetInt32(2);
                all += count;
                switch (GroupOf(isBanned, role))
                {
                    case UserListGroup.Admins: admins += count; break;
                    case UserListGroup.Osnova: osnova += count; break;
                    case UserListGroup.Users: users += count; break;
                    case UserListGroup.Banned: banned += count; break;
                }
            }

            var counts = new UserGroupCounts(all, admins, osnova, users, banned);
            var totalCount = CountForGroup(counts, group);

            await reader.NextResultAsync(ct);
            var items = new List<User>(Math.Min(totalCount, UsersPageSize));
            while (await reader.ReadAsync(ct))
            {
                items.Add(new User
                {
                    Id = reader.GetInt32(0),
                    Login = reader.GetString(1),
                    Name = reader.GetString(2),
                    AvatarSeed = reader.GetNullableString(3),
                    AvatarUrl = reader.GetNullableString(4),
                    TelegramChatId = reader.IsDBNull(5) ? null : reader.GetInt64(5),
                    TelegramUsername = reader.GetNullableString(6),
                    Role = (UserRole)reader.GetInt32(7),
                    Banned = reader.GetBoolean(8),
                    BanReason = reader.GetNullableString(9),
                    JoinYear = reader.GetInt32(10)
                });
            }

            return new UserPagePayload(items, totalCount, 1, UsersPageSize, counts);
        });

    private static int CountForGroup(UserGroupCounts counts, UserListGroup group) => group switch
    {
        UserListGroup.Admins => counts.Admins,
        UserListGroup.Osnova => counts.Osnova,
        UserListGroup.Users => counts.Users,
        UserListGroup.Banned => counts.Banned,
        _ => counts.All
    };

    private static UserListGroup GroupOf(bool banned, UserRole role) =>
        banned ? UserListGroup.Banned
        : role == UserRole.Admin ? UserListGroup.Admins
        : role is UserRole.Osnova or UserRole.Ronin ? UserListGroup.Osnova
        : UserListGroup.Users;

    public async Task<User> RegenerateAvatarSeedAsync(int userId)
    {
        var user = await _db.Users.FindAsync(userId)
            ?? throw new GraphQLException("Пользователь не найден");

        user.AvatarSeed = GenerateAvatarSeed();
        await _db.SaveChangesAsync();
        return user;
    }

    public bool VerifyPassword(string password, string passwordHash)
    {
        return BCrypt.Net.BCrypt.Verify(password, passwordHash);
    }

    // A login attempt for an unknown account still pays for one password check, so the
    // response time does not reveal which logins exist.
    private static readonly Lazy<string> UnknownAccountHash =
        new(() => BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString("N")));

    public async Task<User?> FindByCredentialsAsync(string login, string password)
    {
        var user = await GetByLoginAsync(login);
        var passwordMatches = VerifyPassword(password, user?.PasswordHash ?? UnknownAccountHash.Value);
        return user is not null && passwordMatches ? user : null;
    }

    public Task<User?> GetByTelegramChatIdAsync(long chatId)
    {
        return PostgresBatchHelper.IsStandardNpgsql(_db)
            ? UserByTelegramChatIdQuery(_db, chatId)
            : _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.TelegramChatId == chatId);
    }

    public static bool IsEligibleForAutoOsnovaUpgrade(int joinYear, DateTime utcNow)
    {
        var studioNow = TimeZoneInfo.ConvertTimeFromUtc(
            DateTime.SpecifyKind(utcNow, DateTimeKind.Utc),
            StudioTimeZone);
        var upgradeYear = joinYear + 1;
        return studioNow.Year > upgradeYear ||
               (studioNow.Year == upgradeYear && studioNow.Month >= AutoOsnovaUpgradeMonth);
    }

    public async Task<User> EnsureRoleUpgradeOnAuthorizationAsync(User user, DateTime? utcNow = null)
    {
        if (user.Role != UserRole.User || user.SkipAutoOsnovaUpgrade)
            return user;

        if (!IsEligibleForAutoOsnovaUpgrade(user.JoinYear, utcNow ?? DateTime.UtcNow))
            return user;

        user.Role = UserRole.Osnova;
        await _db.SaveChangesAsync();
        return user;
    }

    public async Task<User> SetRole(int userId, UserRole role)
    {
        var ownsTransaction = _db.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await _db.Database.BeginTransactionAsync()
            : null;
        try
        {
            var query = _db.Database.IsNpgsql()
                ? _db.Users.FromSqlInterpolated($"SELECT * FROM \"Users\" WHERE \"Id\" = {userId} FOR UPDATE")
                : _db.Users.Where(u => u.Id == userId);
            var user = await query.SingleOrDefaultAsync()
                ?? throw new GraphQLException("Пользователь не найден");

            user.Role = role;
            if (role == UserRole.User)
                user.SkipAutoOsnovaUpgrade = true;

            await _db.SaveChangesAsync();
            if (transaction is not null)
                await transaction.CommitAsync();
            return user;
        }
        catch
        {
            if (transaction is not null)
                await transaction.RollbackAsync();
            _db.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<User> SetBanned(int userId, bool banned, string? reason = null)
    {
        var normalizedReason = banned && !string.IsNullOrWhiteSpace(reason) ? reason.Trim() : null;
        if (normalizedReason?.Length > 1000)
            throw new GraphQLException("Причина блокировки не должна превышать 1000 символов");

        var user = await _db.Users.FindAsync(userId)
            ?? throw new GraphQLException("Пользователь не найден");

        user.Banned = banned;
        user.BanReason = normalizedReason;
        await _db.SaveChangesAsync();
        return user;
    }

    public async Task<string> GenerateTelegramLinkCode(int userId)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockTelegramLinksAsync();

        var user = await _db.Users.FindAsync(userId)
            ?? throw new GraphQLException("Пользователь не найден");

        if (user.TelegramChatId.HasValue)
            throw new GraphQLException("Telegram уже привязан");

        var now = DateTime.UtcNow;
        string code;
        do code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
        while (await _db.Users.AnyAsync(u =>
                   u.Id != userId && u.TelegramLinkCode == code && u.TelegramLinkCodeExpiry > now));

        user.TelegramLinkCode = code;
        user.TelegramLinkCodeExpiry = now.AddMinutes(10);

        await _db.SaveChangesAsync();
        await transaction.CommitAsync();
        return code;
    }

    public async Task<User> LinkTelegramByCode(string code, long chatId, string? username)
    {
        if (chatId <= 0)
            throw new GraphQLException("Привязать Telegram можно только в личном чате с ботом");

        await using var transaction = await _db.Database.BeginTransactionAsync();
        await LockTelegramLinksAsync();

        var now = DateTime.UtcNow;
        var user = await _db.Users.FirstOrDefaultAsync(u =>
                       u.TelegramLinkCode == code && u.TelegramLinkCodeExpiry > now)
            ?? throw new GraphQLException("Неверный или просроченный код привязки");

        var existing = await _db.Users.FirstOrDefaultAsync(u => u.TelegramChatId == chatId);
        if (existing != null)
            throw new GraphQLException(existing.Id == user.Id
                ? "Telegram уже привязан к вашему аккаунту"
                : "Telegram привязан к другому аккаунту");

        user.TelegramChatId = chatId;
        user.TelegramUsername = username;
        user.TelegramLinkCode = null;
        user.TelegramLinkCodeExpiry = null;

        await _db.SaveChangesAsync();
        await transaction.CommitAsync();
        return user;
    }

    public async Task<bool> UnlinkTelegram(int userId)
    {
        var user = await _db.Users.FindAsync(userId)
            ?? throw new GraphQLException("Пользователь не найден");

        user.TelegramChatId = null;
        user.TelegramUsername = null;
        user.TelegramLinkCode = null;
        user.TelegramLinkCodeExpiry = null;

        await _db.SaveChangesAsync();
        return true;
    }

    public async Task UpdateTelegramUsernameAsync(long chatId, string? newUsername)
    {
        var current = await _db.Users.AsNoTracking()
            .Where(u => u.TelegramChatId == chatId)
            .Select(u => new { u.Id, u.TelegramUsername })
            .FirstOrDefaultAsync();

        if (current is not null && current.TelegramUsername != newUsername)
        {
            await _db.Users
                .Where(u => u.Id == current.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.TelegramUsername, newUsername));
        }
    }

    public string GenerateTelegramDeepLink(string code, string botUsername)
    {
        botUsername = botUsername.TrimStart('@');
        return $"https://t.me/{botUsername}?start=LINK_{code}";
    }

    // Code generation and linking share one lock, so an active code belongs to one account
    // and a Telegram chat is linked to at most one account.
    private Task LockTelegramLinksAsync() =>
        AdvisoryLocks.AcquireAsync(_db, AdvisoryLockGroup.TelegramLink, 0);

    private static string HashPassword(string password)
    {
        return BCrypt.Net.BCrypt.HashPassword(password);
    }

    private static string GenerateAvatarSeed()
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
    }
}

public enum UserListGroup
{
    All,
    Admins,
    Osnova,
    Users,
    Banned
}

public record UserGroupCounts(int All, int Admins, int Osnova, int Users, int Banned);

public record UserPagePayload(
    IReadOnlyList<User> Items,
    int TotalCount,
    int Page,
    int PageSize,
    UserGroupCounts Counts);
