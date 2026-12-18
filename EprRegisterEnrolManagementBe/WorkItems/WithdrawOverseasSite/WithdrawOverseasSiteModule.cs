using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;

/// <summary>
/// RA-813: registers the ORS withdrawal case type, as
/// <see cref="UpdateOverseasSite.UpdateOverseasSiteModule"/> does for update-ORS.
/// Submission is the framework's <c>POST /work-items</c> (the type splits a
/// submission per site), and its work items are duly made, determined and
/// closed through the shared Standard-lifecycle routes. It has no endpoints
/// and, being new, no snapshot migrations.
/// </summary>
internal sealed class WithdrawOverseasSiteModule : IWorkItemModule
{
    private static readonly WithdrawOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddStandardLifecycle<WithdrawOverseasSiteLifecycleStrategy>();
        // RA-658: in-year change emails (a no-op unless Notify is enabled).
        services.AddInYearChangeNotifications(configuration);
        // RA-863: demo data, run only in Development with WorkItems:SeedOnStartup.
        services.AddSingleton<IWorkItemSeeder>(new InYearChangeSeeder(WithdrawOverseasSiteType.Id));
        // RA-884 (v2): the Standard workflow gained the duly make whilst queried and the query close.
        services.AddSingleton<IWorkItemMigration, WithdrawOverseasSiteQueryDeterminationSnapshotMigration>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) { }
}
