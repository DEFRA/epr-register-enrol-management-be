using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;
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
/// add-ORS is (RA-698): this module opts its type in to the shared ORS query
/// (<see cref="OverseasSiteQueryServiceCollectionExtensions.AddOverseasSiteQuery"/>),
/// so the type-less query and continue-review routes and the query push hook
/// take it, and maps its own
/// <c>/work-items/add-new-overseas-site/{id}/resume-from-query</c>. It needs no
/// snapshot migration: the type was created on the Standard workflow, whose
/// query, resume and continue-review transitions are already in every snapshot
/// and <c>CallerInvocable: false</c>.
/// </summary>
internal sealed class AddNewOverseasSiteModule : IWorkItemModule
{
    private static readonly AddNewOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddStandardLifecycle<AddNewOverseasSiteLifecycleStrategy>();
        // RA-658: in-year change emails (a no-op unless Notify is enabled).
        services.AddInYearChangeNotifications(configuration);
        // RA-863: demo data, run only in Development with WorkItems:SeedOnStartup.
        services.AddSingleton<IWorkItemSeeder>(new InYearChangeSeeder(AddNewOverseasSiteType.Id));
        services.AddOverseasSiteQuery(AddNewOverseasSiteType.Id);
        // RA-884 (v2): the duly make whilst queried and the query close for a determination.
        services.AddSingleton<IWorkItemMigration, AddNewOverseasSiteQueryDeterminationSnapshotMigration>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) =>
        endpoints.MapOverseasSiteResumeFromQuery(AddNewOverseasSiteType.Id, "ResumeAddNewOverseasSiteFromQuery");
}
