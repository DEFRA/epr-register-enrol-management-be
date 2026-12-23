using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InYearChanges;

/// <summary>
/// RA-658: the in-year email hook is registered once, only while the Notify
/// master switch is on, however many ORS change modules ask for it.
/// </summary>
public class InYearChangeNotificationRegistrationTests
{
    private static IConfiguration Config(bool enabled) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Notify:Enabled"] = enabled ? "true" : "false" })
            .Build();

    private static int HookCount(IServiceCollection services) =>
        services.Count(d =>
            d.ServiceType == typeof(IWorkItemPostActionHook)
            && d.ImplementationType == typeof(InYearChangeNotificationHook)
        );

    [Fact]
    public void The_hook_is_registered_once_when_four_modules_ask_for_it()
    {
        var services = new ServiceCollection();
        var configuration = Config(enabled: true);

        for (var module = 0; module < 4; module++)
        {
            services.AddInYearChangeNotifications(configuration);
        }

        Assert.Equal(1, HookCount(services));
    }

    private static int TonnageHookCount(IServiceCollection services) =>
        services.Count(d =>
            d.ServiceType == typeof(IWorkItemPostActionHook)
            && d.ImplementationType == typeof(TonnageBandUpgradeNotificationHook)
        );

    [Fact]
    public void The_tonnage_hook_is_registered_once_when_notifications_are_on()
    {
        var services = new ServiceCollection();
        var configuration = Config(enabled: true);

        services.AddInYearChangeNotifications(configuration);
        services.AddInYearChangeNotifications(configuration);

        Assert.Equal(1, TonnageHookCount(services));
    }

    [Fact]
    public void The_tonnage_hook_is_not_registered_while_notifications_are_off()
    {
        var services = new ServiceCollection();

        services.AddInYearChangeNotifications(Config(enabled: false));

        Assert.Equal(0, TonnageHookCount(services));
    }

    [Fact]
    public void The_hook_is_not_registered_while_notifications_are_off()
    {
        var services = new ServiceCollection();

        services.AddInYearChangeNotifications(Config(enabled: false));

        Assert.Equal(0, HookCount(services));
    }
}
