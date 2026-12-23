using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

internal static class InYearChangeNotificationServiceCollectionExtensions
{
    /// <summary>
    /// RA-658: registers the in-year change email hooks (the ORS changes and the
    /// tonnage band upgrade, RA-840), once however many modules call it. Gated on the same master switch as the
    /// re-accreditation hook (<see cref="NotifyFeature.NotificationsEnabled"/>),
    /// so with <c>Notify:Enabled</c> off neither an email nor a
    /// <c>notification-*</c> audit entry is written.
    /// </summary>
    public static IServiceCollection AddInYearChangeNotifications(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        if (NotifyFeature.NotificationsEnabled(configuration))
        {
            services.TryAddSingleton<InYearEmailSettings>();
            services.TryAddSingleton(sp => new WorkItemNotificationSender(
                sp.GetRequiredService<INotifyClient>(),
                sp.GetRequiredService<IWorkItemAuditAppender>(),
                sp.GetRequiredService<IOptions<NotifyConfig>>().Value,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<WorkItemNotificationSender>()
            ));
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IWorkItemPostActionHook, InYearChangeNotificationHook>()
            );
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IWorkItemPostActionHook, TonnageBandUpgradeNotificationHook>()
            );
        }

        return services;
    }
}
