using GUtv_backend_dotnet.Models;
using Microsoft.EntityFrameworkCore;

namespace GUtv_backend_dotnet.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<PasswordResetRequest> PasswordResetRequests => Set<PasswordResetRequest>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<EqModel> EqModels => Set<EqModel>();
    public DbSet<EqItem> EqItems => Set<EqItem>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<BookingItem> BookingItems => Set<BookingItem>();
    public DbSet<BookingEquipmentChange> BookingEquipmentChanges => Set<BookingEquipmentChange>();
    public DbSet<EqPhoto> EqPhotos => Set<EqPhoto>();
    public DbSet<Cart> Carts => Set<Cart>();
    public DbSet<CartItem> CartItems => Set<CartItem>();
    public DbSet<Announcement> Announcements => Set<Announcement>();
    public DbSet<AnnouncementDelivery> AnnouncementDeliveries => Set<AnnouncementDelivery>();
    public DbSet<Feedback> Feedbacks => Set<Feedback>();
    public DbSet<FeedbackPhoto> FeedbackPhotos => Set<FeedbackPhoto>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>().Property(u => u.BanReason).HasMaxLength(1000);
        modelBuilder.Entity<User>().Property(u => u.AvatarUrl).HasMaxLength(128);
        modelBuilder.Entity<User>()
            .HasIndex(u => u.TelegramChatId)
            .HasFilter("\"TelegramChatId\" IS NOT NULL");
        modelBuilder.Entity<User>()
            .HasIndex(u => u.TelegramLinkCode)
            .HasFilter("\"TelegramLinkCode\" IS NOT NULL");
        modelBuilder.Entity<User>()
            .HasIndex(u => new { u.Banned, u.Role });

        modelBuilder.Entity<PasswordResetRequest>().HasIndex(r => r.TokenHash).IsUnique();
        modelBuilder.Entity<PasswordResetRequest>().Property(r => r.TokenHash).HasMaxLength(64);
        modelBuilder.Entity<PasswordResetRequest>().HasOne<User>().WithMany()
            .HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<UserSession>().HasIndex(s => s.RefreshTokenHash).IsUnique();
        modelBuilder.Entity<UserSession>().Property(s => s.RefreshTokenHash).HasMaxLength(64);
        modelBuilder.Entity<UserSession>().Property(s => s.UserAgent).HasMaxLength(500);
        modelBuilder.Entity<UserSession>().HasIndex(s => new { s.UserId, s.RevokedAt, s.ExpiresAt });
        modelBuilder.Entity<UserSession>().HasOne(s => s.User).WithMany()
            .HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Booking>().Property(b => b.Revision).HasDefaultValue(1).IsConcurrencyToken();
        modelBuilder.Entity<Booking>()
            .HasIndex(b => new { b.CreationTime, b.Id })
            .IsDescending(true, true);
        modelBuilder.Entity<Booking>()
            .HasIndex(b => new { b.Status, b.CreationTime, b.Id })
            .IsDescending(false, true, true);
        modelBuilder.Entity<Booking>()
            .HasIndex(b => new { b.Status, b.EndTime, b.StartTime });
        modelBuilder.Entity<Booking>()
            .HasIndex(b => new { b.UserId, b.CreationTime, b.Id })
            .IsDescending(false, true, true);
        modelBuilder.Entity<Booking>()
            .HasIndex(b => new { b.UserId, b.Status, b.CreationTime, b.Id })
            .IsDescending(false, false, true, true);
        modelBuilder.Entity<Booking>()
            .HasIndex(b => new { b.Status, b.StartTime, b.EndTime, b.CreationTime, b.Id })
            .HasFilter("\"Status\" IN (0, 2)");

        modelBuilder.Entity<BookingEquipmentChange>().HasKey(change => new { change.BookingId, change.Revision });
        modelBuilder.Entity<BookingEquipmentChange>().HasOne<Booking>().WithMany()
            .HasForeignKey(change => change.BookingId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Announcement>().HasIndex(a => a.RequestId).IsUnique();
        modelBuilder.Entity<Announcement>().Property(a => a.Title).HasMaxLength(100);
        modelBuilder.Entity<Announcement>().Property(a => a.Body).HasMaxLength(3000);
        modelBuilder.Entity<AnnouncementDelivery>().HasKey(d => new { d.AnnouncementId, d.ChatId });
        modelBuilder.Entity<AnnouncementDelivery>().HasIndex(d => new { d.Failed, d.SentAt, d.NextAttemptAt });
        modelBuilder.Entity<AnnouncementDelivery>().Property(d => d.LastError).HasMaxLength(1000);
        modelBuilder.Entity<AnnouncementDelivery>().HasOne(d => d.Announcement).WithMany()
            .HasForeignKey(d => d.AnnouncementId).OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Feedback>(item =>
        {
            item.HasIndex(f => new { f.UserId, f.RequestId }).IsUnique();
            item.HasIndex(f => new { f.UserId, f.Id });
            item.HasIndex(f => new { f.Status, f.Id });
            item.HasIndex(f => new { f.Status, f.CreatedAt, f.Id })
                .IsDescending(false, true, true)
                .HasFilter("\"Status\" IN (0, 1)");
            item.Property(f => f.Subject).HasMaxLength(120);
            item.Property(f => f.Message).HasMaxLength(3000);
            item.Property(f => f.Reply).HasMaxLength(3000);
            item.Property(f => f.Revision).IsConcurrencyToken();
        });
        modelBuilder.Entity<FeedbackPhoto>(photo =>
        {
            photo.HasIndex(p => new { p.UserId, p.RequestId, p.Position }).IsUnique();
            photo.HasIndex(p => p.CreatedAt).HasFilter("\"FeedbackId\" IS NULL");
            photo.HasIndex(p => new { p.FeedbackId, p.Position })
                .IncludeProperties(p => new { p.Id, p.Name })
                .HasFilter("\"FeedbackId\" IS NOT NULL");
            photo.Property(p => p.Name).HasMaxLength(160);
            photo.HasOne<User>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
            photo.HasOne(p => p.Feedback).WithMany(f => f.Photos)
                .HasForeignKey(p => p.FeedbackId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<User>()
            .Property(u => u.NormalizedLogin)
            .HasComputedColumnSql("lower(btrim(\"Login\"))", stored: true);

        modelBuilder.Entity<User>()
            .HasIndex(u => u.NormalizedLogin)
            .IsUnique();

        modelBuilder.Entity<EqItem>()
            .HasIndex(e => e.EqModelId);
        modelBuilder.Entity<EqItem>()
            .HasIndex(e => e.InventoryNumber)
            .IsUnique();
        modelBuilder.Entity<EqItem>()
            .HasIndex(e => new { e.EqModelId, e.Operable, e.Id })
            .HasFilter("\"ArchivedAt\" IS NULL");

        modelBuilder.Entity<EqPhoto>()
            .HasIndex(p => new { p.EqModelId, p.Order })
            .IncludeProperties(p => new { p.Id, p.Url });

        modelBuilder.Entity<BookingItem>()
            .HasIndex(bi => new { bi.BookingId, bi.Id })
            .IncludeProperties(bi => new { bi.EqItemId, bi.StartDate, bi.EndDate, bi.IsReturned });
        modelBuilder.Entity<BookingItem>()
            .HasIndex(bi => new { bi.EqItemId, bi.EndDate, bi.StartDate })
            .IncludeProperties(bi => new { bi.BookingId, bi.IsReturned });
        modelBuilder.Entity<BookingItem>()
            .HasIndex(bi => new { bi.EndDate, bi.StartDate })
            .IncludeProperties(bi => new { bi.BookingId, bi.EqItemId });

        modelBuilder.Entity<Cart>()
            .HasIndex(c => c.UserId)
            .IsUnique();

        modelBuilder.Entity<CartItem>()
            .HasIndex(ci => new { ci.CartId, ci.EqModelId })
            .IsUnique();

        modelBuilder.Entity<BookingItem>()
            .HasOne(bi => bi.EqItem)
            .WithMany(e => e.BookingItems)
            .HasForeignKey(bi => bi.EqItemId)
            .OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<BookingItem>()
            .HasOne(bi => bi.Booking)
            .WithMany(b => b.BookingItems)
            .HasForeignKey(bi => bi.BookingId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<EqItem>()
            .HasOne(i => i.EqModel)
            .WithMany(m => m.EqItems)
            .HasForeignKey(i => i.EqModelId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Cart>()
            .HasOne(c => c.User)
            .WithOne(u => u.Cart)
            .HasForeignKey<Cart>(c => c.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<Cart>()
            .HasOne<Booking>()
            .WithMany()
            .HasForeignKey(c => c.EditingBookingId)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<CartItem>()
            .HasOne(ci => ci.Cart)
            .WithMany(c => c.Items)
            .HasForeignKey(ci => ci.CartId)
            .OnDelete(DeleteBehavior.Cascade);

        modelBuilder.Entity<CartItem>()
            .HasOne(ci => ci.EqModel)
            .WithMany(m => m.CartItems)
            .HasForeignKey(ci => ci.EqModelId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
