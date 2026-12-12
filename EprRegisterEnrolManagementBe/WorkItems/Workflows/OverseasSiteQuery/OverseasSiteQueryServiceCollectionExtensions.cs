using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;

/// <summary>
/// RA-667: DI wiring for the ORS query (RA-698) shared by the ORS types that
/// opt in, so no module depends on another for it.
/// </summary>
internal static class OverseasSiteQueryServiceCollectionExtensions
{
    /// <summary>
    /// Registers the shared services behind
    /// <see cref="AddOverseasSiteEndpoints"/>. Call once, alongside the work
    /// item framework. They serve every type that has opted in.
    /// </summary>
    public static IServiceCollection AddOverseasSiteQueryServices(this IServiceCollection services)
    {
        services.AddSingleton(sp => new OverseasSiteQueryTypes(sp.GetServices<OverseasSiteQueryType>()));
        services.AddSingleton<IAddOverseasSiteQueryService, AddOverseasSiteQueryService>();
        services.AddSingleton<IAddOverseasSiteResumeService, AddOverseasSiteResumeService>();
        services.AddSingleton<IAddOverseasSiteContinueReviewService, AddOverseasSiteContinueReviewService>();
        return services;
    }

    /// <summary>
    /// Opts a type in to the shared ORS query. A module calls this from its
    /// <see cref="IWorkItemModule.RegisterServices"/> after
    /// <c>AddStandardLifecycle</c>, and maps the type's own resume route with
    /// <see cref="AddOverseasSiteEndpoints.MapOverseasSiteResumeFromQuery"/>.
    /// RA-856: <paramref name="storesResponseSeparately"/> keeps the operator's response beside the submitted
    /// values instead of writing it over them.
    /// </summary>
    public static IServiceCollection AddOverseasSiteQuery(
        this IServiceCollection services,
        string typeId,
        bool storesResponseSeparately = false
    )
    {
        services.AddSingleton(new OverseasSiteQueryType(typeId, storesResponseSeparately));
        // After the status push hook AddStandardLifecycle registers: a query
        // is excluded from that push, and this hook pushes it with its note.
        // One hook serves every opted-in type, so the first opt-in places it.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IWorkItemPostActionHook, AddOverseasSiteQueryPushHook>());
        // Reports where an item in the 'updated' waypoint was queried from, so
        // the case page offers Duly make / Continue review correctly.
        services.AddSingleton<IWorkItemOriginStateResolver>(new AddOverseasSiteOriginStateResolver(typeId));
        return services;
    }
}
