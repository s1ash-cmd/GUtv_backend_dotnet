namespace GUtv_backend_dotnet.Models;

public sealed record AdminDashboardBooking(
    int Id,
    int Revision,
    string Reason,
    DateTime StartTime,
    DateTime EndTime,
    BookingStatus Status,
    int EquipmentCount,
    bool HasWarnings,
    string UserName,
    string Login,
    UserRole UserRole,
    string? UserAvatarSeed,
    string? UserAvatarUrl);

public sealed record AdminDashboardFeedback(
    int Id,
    FeedbackKind Kind,
    string Subject,
    FeedbackStatus Status,
    DateTime CreatedAt,
    string AuthorName,
    string AuthorLogin);

public sealed record AdminDashboardSummary(
    DateTime GeneratedAt,
    int PendingBookingsCount,
    int OverdueBookingsCount,
    int OldOverdueBookingsCount,
    int ActiveBookingsCount,
    int TodayPickupsCount,
    int TodayReturnsCount,
    int NewFeedbackCount,
    int InProgressFeedbackCount,
    int EquipmentModelsCount,
    int EquipmentUnitsCount,
    int InoperableUnitsCount,
    int TotalUsersCount,
    int BannedUsersCount,
    IReadOnlyList<AdminDashboardBooking> PendingBookings,
    IReadOnlyList<AdminDashboardBooking> OverdueBookings,
    IReadOnlyList<AdminDashboardBooking> TodaySchedule,
    IReadOnlyList<AdminDashboardFeedback> OpenFeedback);
