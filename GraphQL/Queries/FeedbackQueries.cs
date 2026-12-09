using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;

namespace GUtv_backend_dotnet.GraphQL.Queries;

[ExtendObjectType(typeof(Query))]
public sealed class FeedbackQueries
{
    [Authorize]
    public Task<FeedbackPage> GetMyFeedbackPage(FeedbackService service, EquipmentService equipment,
        IHttpContextAccessor http, CancellationToken ct, int? beforeId = null) =>
        service.ListAsync(equipment.GetRequiredUserId(http.HttpContext?.User), beforeId, null, null, null, ct);

    [Authorize(Roles = ["Admin"])]
    public Task<FeedbackPage> GetAdminFeedbackPage(FeedbackService service, CancellationToken ct,
        int? beforeId = null, FeedbackKind? kind = null, FeedbackStatus? status = null, string? search = null) =>
        service.ListAsync(null, beforeId, kind, status, search, ct);

    [Authorize]
    public Task<FeedbackItem> GetMyFeedback(int id, FeedbackService service, EquipmentService equipment,
        IHttpContextAccessor http, CancellationToken ct) =>
        service.GetAsync(id, equipment.GetRequiredUserId(http.HttpContext?.User), ct);

    [Authorize(Roles = ["Admin"])]
    public Task<FeedbackItem> GetAdminFeedback(int id, FeedbackService service, CancellationToken ct) =>
        service.GetAsync(id, null, ct);

    [Authorize]
    public Task<string> GetFeedbackPhoto(int id, FeedbackService service, EquipmentService equipment,
        IHttpContextAccessor http, CancellationToken ct)
    {
        var user = http.HttpContext?.User;
        return service.GetPhotoAsync(id, equipment.GetRequiredUserId(user), user?.IsInRole("Admin") == true, ct);
    }
}
