using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-659: registers the "New registered ORS" case type, as
/// <see cref="UpdateOverseasSite.UpdateOverseasSiteModule"/> does for the ORS
/// update. Submission is the framework's <c>POST /work-items</c> (the type
/// splits a submission per site), and its work items are duly made, determined
/// and closed through the shared Standard-lifecycle routes. It has no
/// endpoints and, being new, no snapshot migrations.
/// </summary>
internal sealed class AddNewOverseasSiteModule : IWorkItemModule
{
    private static readonly AddNewOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration) =>
        services.AddStandardLifecycle<AddNewOverseasSiteLifecycleStrategy>();

    public void MapEndpoints(IEndpointRouteBuilder endpoints) { }
}
