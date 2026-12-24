using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;
using Microsoft.AspNetCore.Http;

namespace GUtv_backend_dotnet.GraphQL.Mutations;

[ExtendObjectType(typeof(Mutation))]
public class BookingMutations
{
    [Authorize]
    public Task<Booking> CreateBooking(
        CreateBookingInput input,
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return bookingService.CreateBookingAsync(input, userId);
    }

    [Authorize]
    public Task<Booking> CreateBookingFromCart(
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        int? expectedCartRevision = null)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return cartService.CreateBookingFromCartAsync(userId, expectedCartRevision);
    }

    [Authorize]
    public Task<Booking> UpdateBookingFromCart(
        int bookingId,
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        int? expectedRevision = null,
        int? expectedCartRevision = null)
    {
        var httpUser = httpContextAccessor.HttpContext?.User;
        var userId = CurrentUserClaims.GetRequiredUserId(httpUser);
        return cartService.UpdateBookingFromCartAsync(
            userId, bookingId, CurrentUserClaims.IsAdmin(httpUser), expectedRevision, expectedCartRevision);
    }

    [Authorize(Roles = ["Admin"])]
    public Task<Booking> ApproveBooking(
        int bookingId,
        int expectedRevision,
        string? adminComment,
        IHttpContextAccessor httpContextAccessor,
        UserService userService,
        BookingService bookingService)
    {
        var adminId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return bookingService.ApproveBookingAsync(
            bookingId,
            expectedRevision,
            adminId,
            adminComment,
            formatAdminComment: true);
    }

    [Authorize(Roles = ["Admin"])]
    public Task<Booking> RejectBooking(
        int bookingId,
        int expectedRevision,
        string? adminComment,
        IHttpContextAccessor httpContextAccessor,
        UserService userService,
        BookingService bookingService)
    {
        var adminId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return bookingService.CancelBookingAsync(
            bookingId,
            adminId,
            true,
            expectedRevision,
            adminComment,
            formatAdminComment: true);
    }

    [Authorize(Roles = ["Admin"])]
    public Task<Booking> CompleteBooking(
        int id,
        int expectedRevision,
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService) =>
        bookingService.CompleteBookingAsync(id, expectedRevision,
            CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User));

    [Authorize(Roles = ["Admin"])]
    public Task<int> CompleteOverdueBookings(
        DateTime before,
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService) =>
        bookingService.CompleteOverdueBookingsAsync(
            before,
            CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User));

    [Authorize(Roles = ["Admin"])]
    public Task<bool> DeleteBooking(
        int id,
        int expectedRevision,
        IHttpContextAccessor httpContextAccessor,
        BookingService bookingService) =>
        bookingService.DeleteBookingAsync(id, expectedRevision,
            CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User));

    [Authorize]
    public Task<Booking> CancelBooking(
        int id,
        int expectedRevision,
        string? adminComment,
        IHttpContextAccessor httpContextAccessor,
        UserService userService,
        BookingService bookingService)
    {
        var httpUser = httpContextAccessor.HttpContext?.User;
        var userId = CurrentUserClaims.GetRequiredUserId(httpUser);
        var isAdmin = CurrentUserClaims.IsAdmin(httpUser);

        return bookingService.CancelBookingAsync(
            id,
            userId,
            isAdmin,
            expectedRevision,
            adminComment,
            formatAdminComment: isAdmin);
    }
}
