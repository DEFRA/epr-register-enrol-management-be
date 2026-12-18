using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;

/// <summary>
/// RA-739: registers the add-ORS case type. Submission (the split into one
/// work item per site) is handled by the framework's <c>POST /work-items</c>
/// because the type declares
/// <see cref="IWorkItemType.SplitsSubmissionPerSite"/>.
///
/// RA-495: the type opts in to the shared Standard-workflow lifecycle
/// (<see cref="AddOverseasSiteLifecycleStrategy"/>), so its work items are
/// duly made, determined and closed through the type-less
/// <c>/work-items/{id}/duly-make|decision|confirm-contact</c> routes. It has
/// no lifecycle endpoints of its own.
///
/// RA-698: adds the regulator query, the operator's resume-from-query and
/// continue review (<see cref="AddOverseasSiteEndpoints"/>), the query push
/// hook, and the v2 to v3 snapshot migration
/// (<see cref="AddOverseasSiteQuerySnapshotMigration"/>). RA-667: the query is
/// shared with the new ORS (<see cref="OverseasSiteQueryServiceCollectionExtensions"/>);
/// this module opts add-ORS in and maps its own resume route.
///
/// RA-495 review: registers the type's v1 to v2 snapshot migration
/// (<see cref="AddOverseasSiteWithdrawNotCallerInvocableSnapshotMigration"/>).
/// </summary>
internal sealed class AddOverseasSiteModule : IWorkItemModule
{
    private static readonly AddOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddStandardLifecycle<AddOverseasSiteLifecycleStrategy>();
        // RA-658: in-year change emails (a no-op unless Notify is enabled).
        services.AddInYearChangeNotifications(configuration);
        // RA-863: demo data, run only in Development with WorkItems:SeedOnStartup.
        services.AddSingleton<IWorkItemSeeder>(new InYearChangeSeeder(AddOverseasSiteType.Id));
        // RA-495 review: makes the withdraw* transitions not caller-invocable
        // in every existing add-ORS snapshot, so the generic action endpoint
        // cannot withdraw a v1 item (v1 to v2). Writes only the stored rules
        // and template version. The type's only snapshot migration, so it has
        // no ordering dependency.
        services.AddSingleton<IWorkItemMigration, AddOverseasSiteWithdrawNotCallerInvocableSnapshotMigration>();
        // RA-698: brings v1/v2 snapshots onto v3 (query, resume and
        // continue-review transitions present and bespoke-only). Registered
        // after the v2 migration, which it subsumes, so a v1 item is
        // migrated v1 to v2 to v3 in order.
        services.AddSingleton<IWorkItemMigration, AddOverseasSiteQuerySnapshotMigration>();
        // RA-884 (v4): registered last, so it sets the final version.
        services.AddSingleton<IWorkItemMigration, AddOverseasSiteQueryDeterminationSnapshotMigration>();

        // RA-698: regulator query, operator response and continue review.
        services.AddOverseasSiteQuery(AddOverseasSiteType.Id);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) =>
        endpoints.MapOverseasSiteResumeFromQuery(AddOverseasSiteType.Id, "ResumeAddOverseasSiteFromQuery");
}
