using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;

/// <summary>
/// RA-682: registers the ORS update case type, as
/// <see cref="AddOverseasSite.AddOverseasSiteModule"/> does for add-ORS.
/// Submission is the framework's <c>POST /work-items</c> (the type splits a
/// submission per site), and its work items are duly made, determined and
/// closed through the shared Standard-lifecycle routes.
///
/// RA-856: an ORS update (approved or registered) is queried and answered as an
/// add-ORS is (RA-698): this module opts its type in to the shared ORS query
/// (<see cref="OverseasSiteQueryServiceCollectionExtensions.AddOverseasSiteQuery"/>)
/// and maps its own <c>/work-items/update-overseas-site/{id}/resume-from-query</c>.
/// The operator's response is stored beside the update's submitted values
/// (<c>storesResponseSeparately</c>), not over them, so the caseworker sees what was
/// proposed and what the response changed. The snapshot migration
/// (<see cref="UpdateOverseasSiteQuerySnapshotMigration"/>) brings live work items onto the v2 rules.
/// </summary>
internal sealed class UpdateOverseasSiteModule : IWorkItemModule
{
    private static readonly UpdateOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddStandardLifecycle<UpdateOverseasSiteLifecycleStrategy>();
        // RA-658: in-year change emails (a no-op unless Notify is enabled).
        services.AddInYearChangeNotifications(configuration);
        services.AddSingleton<IWorkItemMigration, UpdateOverseasSiteQuerySnapshotMigration>();
        // RA-884 (v3): registered last, so it sets the final version.
        services.AddSingleton<IWorkItemMigration, UpdateOverseasSiteQueryDeterminationSnapshotMigration>();
        services.AddOverseasSiteQuery(UpdateOverseasSiteType.Id, storesResponseSeparately: true);
        // RA-863: demo data, run only in Development with WorkItems:SeedOnStartup.
        services.AddSingleton<IWorkItemSeeder>(new InYearChangeSeeder(UpdateOverseasSiteType.Id));
    }

    // RA-935: an approved ORS's update may add the Basel codes, operations and conditions of export it holds none of.
    public void MapEndpoints(IEndpointRouteBuilder endpoints) =>
        endpoints.MapOverseasSiteResumeFromQuery(
            UpdateOverseasSiteType.Id,
            "ResumeUpdateOverseasSiteFromQuery",
            acceptsAddedOrsAnswers: true
        );
}
