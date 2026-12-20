using GUtv_backend_dotnet.Models;
using GUtv_backend_dotnet.Services;
using HotChocolate.Authorization;

namespace GUtv_backend_dotnet.GraphQL.Queries;

[ExtendObjectType(typeof(Query))]
public sealed class AdminDashboardQueries
{
    [Authorize(Roles = ["Admin"])]
    public Task<AdminDashboardSummary> GetAdminDashboardSummary(
        AdminDashboardService service,
        CancellationToken cancellationToken) =>
        service.GetSummaryAsync(cancellationToken: cancellationToken);
}
