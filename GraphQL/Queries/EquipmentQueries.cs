using System.Security.Claims;
using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;

namespace GUtv_backend_dotnet.GraphQL.Queries;

[ExtendObjectType(typeof(Query))]
public class EquipmentQueries
{
    [UseProjection]
    public IQueryable<EquipmentCatalogEntry> GetEquipmentCatalog(
        bool onlyMine,
        ClaimsPrincipal claimsPrincipal,
        EquipmentService equipmentService)
    {
        if (!onlyMine) return equipmentService.GetCatalog(null);

        // SessionAuthenticationMiddleware has already read the current role from the database.
        if (claimsPrincipal.Identity?.IsAuthenticated != true ||
            !Enum.TryParse<UserRole>(claimsPrincipal.FindFirstValue(ClaimTypes.Role), out var role))
            throw new GraphQLException("Для фильтра по правам требуется авторизация");

        return equipmentService.GetCatalog(role);
    }

    public Task<List<EqModel>> GetAllEquipmentModels(EquipmentService equipmentService) =>
        equipmentService.GetAllModelsAsync();

    public Task<List<EqModel>> GetEquipmentModelSummaries(EquipmentService equipmentService) =>
        equipmentService.GetAllModelSummariesAsync();

    public Task<EqModel> GetEquipmentModelById(int id, EquipmentService equipmentService) =>
        equipmentService.GetModelByIdAsync(id);

    public Task<List<EqModel>> GetEquipmentModelsByName(string name, EquipmentService equipmentService) =>
        equipmentService.GetModelsByNameAsync(name);

    public Task<List<EqModel>> GetEquipmentModelsByCategory(EqCategory category, EquipmentService equipmentService) =>
        equipmentService.GetModelsByCategoryAsync(category);

    public Task<List<EqModelWithItemsPayload>> GetEquipmentModelsWithItems(EquipmentService equipmentService) =>
        equipmentService.GetModelsWithItemsAsync();

    [Authorize]
    public Task<List<EqModel>> GetAvailableEquipmentModelsToMe(
        ClaimsPrincipal claimsPrincipal,
        EquipmentService equipmentService)
    {
        if (Enum.TryParse<UserRole>(claimsPrincipal.FindFirstValue(ClaimTypes.Role), out var role))
            return equipmentService.GetAvailableToRoleAsync(role);

        var userId = CurrentUserClaims.GetRequiredUserId(claimsPrincipal);
        return equipmentService.GetAvailableToUserAsync(userId);
    }

    public Task<List<EquipmentAvailabilityCount>> GetEquipmentAvailabilityCounts(
        DateTime start,
        DateTime end,
        ClaimsPrincipal claimsPrincipal,
        EquipmentService equipmentService)
    {
        int? userId = claimsPrincipal.Identity?.IsAuthenticated == true
            ? CurrentUserClaims.GetRequiredUserId(claimsPrincipal)
            : null;
        return equipmentService.GetAvailabilityCountsAsync(start, end, userId);
    }

    public Task<List<EqItem>> GetAvailableEquipmentItemsByModel(
        int modelId,
        DateTime start,
        DateTime end,
        EquipmentService equipmentService) =>
        equipmentService.GetAvailableItemsByModelAsync(modelId, start, end);

    public Task<List<EqItem>> GetAllEquipmentItems(EquipmentService equipmentService) =>
        equipmentService.GetAllItemsAsync();

    public Task<EqItem> GetEquipmentItemById(int id, EquipmentService equipmentService) =>
        equipmentService.GetItemByIdAsync(id);

    public Task<List<EqItem>> GetEquipmentItemsByModel(int modelId, EquipmentService equipmentService) =>
        equipmentService.GetItemsByModelAsync(modelId);
}
