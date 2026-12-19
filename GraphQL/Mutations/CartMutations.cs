using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;
using Microsoft.AspNetCore.Http;

namespace GUtv_backend_dotnet.GraphQL.Mutations;

[ExtendObjectType(typeof(Mutation))]
public class CartMutations
{
    [Authorize]
    public Task<Cart> SetCartDetails(
        UpdateCartDetailsInput input,
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return cartService.SetCartDetailsAsync(
            userId, input, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
    }

    [Authorize]
    public Task<Cart> AddCartItem(
        int eqModelId,
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        int? selectedItemId = null,
        [GraphQLDeprecated("Количество равно числу выбранных инвентарных номеров; аргумент игнорируется.")]
        int? quantity = null,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return cartService.AddCartItemAsync(
            userId, eqModelId, selectedItemId, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
    }

    [Authorize]
    public Task<Cart> SetCartItemSelection(
        int eqModelId,
        int[] selectedItemIds,
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return cartService.SetCartItemSelectionAsync(
            userId, eqModelId, selectedItemIds, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
    }

    [Authorize]
    public Task<Cart> UpdateCartItemQuantity(
        int eqModelId,
        int quantity,
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return cartService.UpdateCartItemQuantityAsync(
            userId, eqModelId, quantity, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
    }

    [Authorize]
    public Task<Cart> RemoveCartItem(
        int eqModelId,
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return cartService.RemoveCartItemAsync(
            userId, eqModelId, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
    }

    [Authorize]
    public Task<bool> ClearCart(
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        Optional<int?> expectedEditingBookingId = default,
        Optional<int?> expectedEditingRevision = default,
        int? expectedCartRevision = null)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return cartService.ClearCartAsync(
            userId, expectedEditingBookingId, expectedEditingRevision, expectedCartRevision);
    }

    [Authorize]
    public Task<Cart> AddBookingItemsToCart(
        int bookingId,
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        bool replaceCart = false,
        int? expectedCartRevision = null)
    {
        var userId = CurrentUserClaims.GetRequiredUserId(httpContextAccessor.HttpContext?.User);
        return cartService.AddBookingItemsToCartAsync(userId, bookingId, replaceCart, expectedCartRevision);
    }

    [Authorize]
    public Task<Cart> PrepareBookingEdit(
        int bookingId,
        IHttpContextAccessor httpContextAccessor,
        CartService cartService,
        bool replaceCart = false,
        int? expectedCartRevision = null)
    {
        var httpUser = httpContextAccessor.HttpContext?.User;
        var userId = CurrentUserClaims.GetRequiredUserId(httpUser);
        return cartService.PrepareBookingEditAsync(
            userId, bookingId, CurrentUserClaims.IsAdmin(httpUser), replaceCart, expectedCartRevision);
    }
}
