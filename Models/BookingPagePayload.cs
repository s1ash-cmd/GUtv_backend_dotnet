namespace GUtv_backend_dotnet.Models;

public record BookingPagePayload(
    IReadOnlyList<Booking> Items,
    int TotalCount,
    int Page,
    int PageSize);

public record BookingSummary(
    int Id, int Revision, string Reason, DateTime StartTime, DateTime EndTime, BookingStatus Status,
    string WarningsJson, string? Comment, string? AdminComment, int EquipmentCount,
    string UserName, string Login, UserRole UserRole, string? UserAvatarSeed, string? UserAvatarUrl);

public record UserBookingEntry(
    int Id, string Reason, DateTime StartTime, DateTime EndTime, BookingStatus Status);

public record EquipmentUsageEntry(
    int Id, string Reason, BookingStatus Status, string UserName, string Login,
    DateTime Start, DateTime End, bool Returned);

public record BookingSummaryPage(IReadOnlyList<BookingSummary> Items, int TotalCount, int Page, int PageSize);
public record UserBookingPage(IReadOnlyList<UserBookingEntry> Items, int TotalCount, int Page, int PageSize);
public record EquipmentUsagePage(IReadOnlyList<EquipmentUsageEntry> Items, int TotalCount, int Page, int PageSize);
