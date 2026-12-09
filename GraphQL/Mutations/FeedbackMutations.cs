using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;

namespace GUtv_backend_dotnet.GraphQL.Mutations;

[ExtendObjectType(typeof(Mutation))]
public sealed class FeedbackMutations
{
    [Authorize]
    public Task<bool> UploadFeedbackPhoto(Guid requestId, int position, string name, string imageBase64,
        FeedbackService service, EquipmentService equipment, IHttpContextAccessor http, CancellationToken ct) =>
        service.UploadPhotoAsync(equipment.GetRequiredUserId(http.HttpContext?.User), requestId, position, name, imageBase64, ct);

    [Authorize]
    public Task<FeedbackItem> CreateFeedback(Guid requestId, FeedbackKind kind, string subject, string message, int photoCount,
        FeedbackService service, EquipmentService equipment, IHttpContextAccessor http, CancellationToken ct) =>
        service.CreateAsync(equipment.GetRequiredUserId(http.HttpContext?.User), requestId, kind, subject, message, photoCount, ct);

    [Authorize(Roles = ["Admin"])]
    public Task<FeedbackItem> UpdateFeedback(int id, int revision, FeedbackStatus status, string? reply,
        FeedbackService service, CancellationToken ct) =>
        service.UpdateAsync(id, revision, status, reply, ct);
}
