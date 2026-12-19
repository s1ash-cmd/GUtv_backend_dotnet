using GUtv_backend_dotnet.Models;

namespace GUtv_backend_dotnet.Services;

internal static class EquipmentAvailability
{
    // Half-open intervals allow a new booking to start exactly when an earlier one ends.
    public static IQueryable<EqItem> ForModel(
        IQueryable<EqItem> items,
        int modelId,
        DateTime start,
        DateTime end,
        int? excludedBookingId = null) =>
        ForPeriod(items, start, end, excludedBookingId).Where(item => item.EqModelId == modelId);

    public static IQueryable<EqItem> ForPeriod(
        IQueryable<EqItem> items,
        DateTime start,
        DateTime end,
        int? excludedBookingId) =>
        items.Where(item => item.Operable && item.ArchivedAt == null)
            .Where(item => !item.BookingItems.Any(bookingItem =>
                (!excludedBookingId.HasValue || bookingItem.BookingId != excludedBookingId.Value) &&
                (bookingItem.Booking.Status == BookingStatus.Pending ||
                 bookingItem.Booking.Status == BookingStatus.Approved) &&
                start < bookingItem.EndDate && end > bookingItem.StartDate));
}
