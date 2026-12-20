using System.Security.Claims;
using System.Text;
using GUtv_backend_dotnet.Data;
using GUtv_backend_dotnet.GraphQL;
using GUtv_backend_dotnet.Services;
using GUtv_backend_dotnet.Services.Telegram;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Telegram.Bot;

var builder = WebApplication.CreateBuilder(args);
LoggingDefaults.Apply(builder.Logging, builder.Configuration);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

var jwtKey = builder.Configuration["Jwt:Key"]
    ?? throw new InvalidOperationException("JWT Key is not set");
if (string.IsNullOrWhiteSpace(jwtKey))
    throw new InvalidOperationException("JWT Key is not set");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"],
            ValidAudience = builder.Configuration["Jwt:Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
            NameClaimType = ClaimTypes.Name,
            RoleClaimType = ClaimTypes.Role
        };
    });

builder.Services.AddAuthorization();
builder.Services.AddHttpContextAccessor();
// Rate limits key on the client IP. nginx on this host must send X-Forwarded-For;
// the header is trusted only from loopback proxies (the framework default).
builder.Services.Configure<ForwardedHeadersOptions>(options =>
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? [];

builder.Services.AddCors(options =>
    options.AddPolicy("ConfiguredOrigins", policy =>
    {
        // Credentials are allowed because the refresh token travels in an HttpOnly cookie.
        // Browsers refuse credentials together with a wildcard origin, hence the echo below.
        if (builder.Environment.IsDevelopment() && allowedOrigins.Length == 0)
        {
            policy.SetIsOriginAllowed(_ => true).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
            return;
        }

        if (allowedOrigins.Length == 0)
            throw new InvalidOperationException("Cors:AllowedOrigins must be configured outside Development");

        policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
    }));

builder.Services.AddScoped<UserService>();
builder.Services.AddSingleton<AvatarImageStore>();
builder.Services.AddSingleton<EquipmentImageStore>();
builder.Services.AddSingleton<AnnouncementImageStore>();
builder.Services.AddScoped<EquipmentPhotoService>();
builder.Services.AddScoped<UserAvatarService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<UserSessionService>();
builder.Services.AddScoped<PasswordService>();
builder.Services.AddScoped<EquipmentService>();
builder.Services.AddScoped<BookingService>();
builder.Services.AddScoped<CartService>();
builder.Services.AddScoped<AnnouncementService>();
builder.Services.AddScoped<FeedbackService>();
builder.Services.AddScoped<AdminDashboardService>();
builder.Services.AddSingleton<FeedbackPhotoEncoder>();
builder.Services.AddHostedService<FeedbackDraftCleanup>();
builder.Services.AddHostedService<SessionCleanupWorker>();
builder.Services.AddSingleton<RequestRateLimiter>();

var botToken = builder.Configuration["BotConfiguration:BotToken"]
    ?? throw new InvalidOperationException("Bot Token is not configured");
if (string.IsNullOrWhiteSpace(botToken))
    throw new InvalidOperationException("Bot Token is not configured");

builder.Services.AddSingleton<ITelegramBotClient>(new TelegramBotClient(botToken));
builder.Services.AddSingleton<TelegramUpdateHandler>();
builder.Services.AddSingleton<AnnouncementBotHandler>();
builder.Services.AddScoped<TelegramNotificationService>();
// Bookings and feedback enqueue their notifications here instead of waiting for Telegram.
builder.Services.AddSingleton<TelegramNotificationQueue>();
builder.Services.AddHostedService(services => services.GetRequiredService<TelegramNotificationQueue>());
if (builder.Configuration.GetValue("BotConfiguration:Enabled", true))
{
    builder.Services.AddHostedService<TelegramBotService>();
    builder.Services.AddHostedService<AnnouncementDeliveryWorker>();
}

builder.Services.AddGutvGraphQL(builder.Environment);

var app = builder.Build();

app.UseForwardedHeaders();
app.UseCors("ConfiguredOrigins");
app.UseAuthentication();
app.UseMiddleware<SessionAuthenticationMiddleware>();
app.UseAuthorization();

app.MapGutvGraphQL();

app.MapGet("/health", async (AppDbContext db, CancellationToken cancellationToken) =>
{
    var canConnect = await db.Database.CanConnectAsync(cancellationToken);
    return canConnect
        ? Results.Ok(new { status = "ok" })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

MapWebpImageEndpoint<AvatarImageStore>(app, "/avatars/{filename}");
MapWebpImageEndpoint<EquipmentImageStore>(app, "/equipment-photos/{filename}");
MapWebpImageEndpoint<AnnouncementImageStore>(app, "/announcement-photos/{filename}");

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
}

app.Run();

static void MapWebpImageEndpoint<TStore>(WebApplication app, string pattern)
    where TStore : ImageFileStore
{
    app.MapGet(pattern, (string filename, TStore images, HttpContext context) =>
    {
        var path = images.GetPath(filename);
        if (path is null) return Results.NotFound();

        try
        {
            var stream = File.OpenRead(path);
            context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(stream, "image/webp");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return Results.NotFound();
        }
    });
}
