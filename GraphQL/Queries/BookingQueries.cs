using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;
using Microsoft.AspNetCore.Http;

namespace GUtv_backend_dotnet.GraphQL.Queries;

[ExtendObjectType(typeof(Query))]
public class BookingQueries
{
    [Authorize]
    public Task<Booking> GetBookingById(
        int id,
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService)
    {
        var httpUser = httpContextAccessor.HttpContext?.User;
        var userId = CurrentUserClaims.GetRequiredUserId(httpUser);
        return bookingService.GetBookingByIdAsync(id, userId, CurrentUserClaims.IsAdmin(httpUser));
    }

    [Authorize]
    public Task<List<BookingEquipmentChangePayload>> GetBookingEquipmentHistory(
        int id,
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService)
    {
        var httpUser = httpContextAccessor.HttpContext?.User;
        var userId = CurrentUserClaims.GetRequiredUserId(httpUser);
        return bookingService.GetBookingEquipmentHistoryAsync(id, userId, CurrentUserClaims.IsAdmin(httpUser));
    }

    [Authorize]
    public Task<List<BookingChangePayload>> GetBookingHistory(
        int id,
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService)
    {
        var httpUser = httpContextAccessor.HttpContext?.User;
        var userId = CurrentUserClaims.GetRequiredUserId(httpUser);
        return bookingService.GetBookingHistoryAsync(id, userId, CurrentUserClaims.IsAdmin(httpUser));
    }

    [Authorize(Roles = ["Admin"])]
    public Task<BookingSummaryPage> GetAllBookingSummaries(
        BookingService bookingService, int page = 1, string? search = null,
        BookingStatus? status = null, bool oldestFirst = false, bool excludePending = false) =>
        bookingService.GetBookingSummariesAsync(null, page, search, status, oldestFirst, excludePending);

    [Authorize]
    public Task<BookingSummaryPage> GetMyBookingSummaries(
        IHttpContextAccessor httpContextAccessor, BookingService bookingService,
        int page = 1, string? search = null, BookingStatus? status = null, bool oldestFirst = false)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return bookingService.GetBookingSummariesAsync(userId, page, search, status, oldestFirst);
    }

    [Authorize(Roles = ["Admin"])]
    public Task<UserBookingPage> GetUserBookingHistory(
        int userId, BookingService bookingService, int page = 1) =>
        bookingService.GetUserBookingHistoryAsync(userId, page);

    [Authorize(Roles = ["Admin"])]
    public Task<EquipmentUsagePage> GetEquipmentUsage(
        int equipmentItemId, BookingService bookingService, int page = 1,
        string? search = null, BookingStatus? status = null) =>
        bookingService.GetEquipmentUsageAsync(equipmentItemId, page, search, status);

    private const string LegacyList =
        "Возвращает не больше 200 последних бронирований. Используйте постраничный запрос.";

    [Authorize(Roles = ["Admin"])]
    [GraphQLDeprecated(LegacyList)]
    public Task<List<Booking>> GetBookingsByUser(int userId, BookingService bookingService) =>
        bookingService.GetBookingsByUserAsync(userId);

    [Authorize(Roles = ["Admin"])]
    public Task<BookingPagePayload> GetBookingsPageByUser(int userId, BookingService bookingService, int page = 1) =>
        bookingService.GetBookingsPageByUserAsync(userId, page);

    [Authorize(Roles = ["Admin"])]
    [GraphQLDeprecated(LegacyList)]
    public Task<List<Booking>> GetAllBookings(BookingService bookingService) =>
        bookingService.GetAllBookingsAsync();

    [Authorize(Roles = ["Admin"])]
    public Task<BookingPagePayload> GetAllBookingsPage(
        BookingService bookingService,
        int page = 1,
        string? search = null,
        BookingStatus? status = null,
        bool oldestFirst = false,
        bool excludePending = false) =>
        bookingService.GetAllBookingsPageAsync(page, search, status, oldestFirst, excludePending);

    [Authorize]
    public Task<List<CalendarBookingPayload>> GetCalendarBookings(
        DateTime? start,
        DateTime? end,
        BookingService bookingService) =>
        bookingService.GetCalendarBookingsAsync(start, end);

    [Authorize]
    [GraphQLDeprecated(LegacyList)]
    public Task<List<Booking>> GetMyBookings(
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return bookingService.GetBookingsByUserAsync(userId);
    }

    [Authorize]
    public Task<BookingPagePayload> GetMyBookingsPage(
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService,
        int page = 1,
        string? search = null,
        BookingStatus? status = null,
        bool oldestFirst = false)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return bookingService.GetBookingsPageByUserAsync(userId, page, search, status, oldestFirst);
    }

    [Authorize(Roles = ["Admin"])]
    [GraphQLDeprecated(LegacyList)]
    public Task<List<Booking>> GetBookingsByEquipmentItem(int equipmentItemId, BookingService bookingService) =>
        bookingService.GetBookingsByEquipmentItemAsync(equipmentItemId);

    [Authorize(Roles = ["Admin"])]
    public Task<BookingPagePayload> GetBookingsPageByEquipmentItem(
        int equipmentItemId,
        BookingService bookingService,
        int page = 1,
        string? search = null,
        BookingStatus? status = null) =>
        bookingService.GetBookingsPageByEquipmentItemAsync(equipmentItemId, page, search, status);

    [Authorize(Roles = ["Admin"])]
    [GraphQLDeprecated(LegacyList)]
    public Task<List<Booking>> GetBookingsByStatus(BookingStatus status, BookingService bookingService) =>
        bookingService.GetBookingsByStatusAsync(status);

    [Authorize(Roles = ["Admin"])]
    [GraphQLDeprecated(LegacyList)]
    public Task<List<Booking>> GetBookingsByInventoryNumber(string inventoryNumber, BookingService bookingService) =>
        bookingService.GetBookingsByInventoryNumberAsync(inventoryNumber);
}
