using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-497/RA-838: registers the tonnage band upgrade case type. Submission is
/// the framework's <c>POST /work-items</c> (one work item per request; the
/// type checks its own payload), and its work items are duly made, paid by
/// card, determined and closed through the shared Standard-lifecycle routes.
/// It has no endpoints and no query; its one snapshot migration (RA-884, v2)
/// keeps it in step with the Standard workflow.
/// </summary>
internal sealed class TonnageBandUpgradeModule : IWorkItemModule
{
    private static readonly TonnageBandUpgradeType s_type = new();

    public IWorkItemType Type => s_type;

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddStandardLifecycle<TonnageBandUpgradeLifecycleStrategy>();
        // Demo data, run only in Development with WorkItems:SeedOnStartup.
        services.AddSingleton<IWorkItemSeeder, TonnageBandUpgradeSeeder>();
        // RA-884 (v2): the Standard workflow gained the duly make whilst queried and the query close.
        services.AddSingleton<IWorkItemMigration, TonnageBandUpgradeQueryDeterminationSnapshotMigration>();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints) { }
}
