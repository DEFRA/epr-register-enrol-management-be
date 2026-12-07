using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-659: registers the "New registered ORS" case type, as
/// <see cref="UpdateOverseasSite.UpdateOverseasSiteModule"/> does for the ORS
/// update. Submission is the framework's <c>POST /work-items</c> (the type
/// splits a submission per site), and its work items are duly made, determined
/// and closed through the shared Standard-lifecycle routes.
///
/// RA-667: a new ORS (approved or registered) is queried and answered as an
/// add-ORS is (RA-698): the type-less query and continue-review routes and the
/// query push hook take it (see <see cref="AddOverseasSite.OverseasSiteQueryTypes"/>),
/// and its response arrives on
/// <c>/work-items/add-new-overseas-site/{id}/resume-from-query</c>; all are
/// mapped and registered by <see cref="AddOverseasSite.AddOverseasSiteModule"/>.
/// This module adds only the origin-state resolver. It needs no snapshot
/// migration: the type was created on the Standard workflow, whose query,
/// resume and continue-review transitions are already in every snapshot and
/// <c>CallerInvocable: false</c>.
/// </summary>
internal sealed class AddNewOverseasSiteModule : IWorkItemModule
{
    private static readonly AddNewOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddStandardLifecycle<AddNewOverseasSiteLifecycleStrategy>();
        // RA-667: reports where an updated item was queried from, so the case page offers Duly make / Continue review.
        services.AddSingleton<IWorkItemOriginStateResolver>(
            new AddOverseasSite.AddOverseasSiteOriginStateResolver(AddNewOverseasSiteType.Id)
        );
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) { }
}
