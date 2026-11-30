using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.DeaccreditOverseasSite;

/// <summary>
/// RA-813: registers the ORS withdrawal case type, as
/// <see cref="UpdateOverseasSite.UpdateOverseasSiteModule"/> does for update-ORS.
/// Submission is the framework's <c>POST /work-items</c> (the type splits a
/// submission per site), and its work items are duly made, determined and
/// closed through the shared Standard-lifecycle routes. It has no endpoints
/// and, being new, no snapshot migrations.
/// </summary>
internal sealed class DeaccreditOverseasSiteModule : IWorkItemModule
{
    private static readonly DeaccreditOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration) =>
        services.AddStandardLifecycle<DeaccreditOverseasSiteLifecycleStrategy>();

    public void MapEndpoints(IEndpointRouteBuilder endpoints) { }
}
