using EprRegisterEnrolManagementBe.Test.Auth;
using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InYearChanges;

/// <summary>
/// RA-751 AC06 / RA-947: the Admin UI has no states list per in-year change
/// type. It labels every in-year change row and builds its state filter from
/// GET /work-items/re-accreditation/states, which is correct only while each
/// of these types has the re-accreditation (Standard workflow) states. If
/// this fails, the Admin UI needs a states list per type before the states
/// may diverge.
/// </summary>
public sealed class InYearChangeStatesTests
{
    public static TheoryData<string> InYearChangeTypeIds =>
        new()
        {
            AddOverseasSiteType.Id,
            AddNewOverseasSiteType.Id,
            UpdateOverseasSiteType.Id,
            WithdrawOverseasSiteType.Id,
            TonnageBandUpgradeType.Id,
        };

    [Theory]
    [MemberData(nameof(InYearChangeTypeIds))]
    public async Task Has_the_same_states_as_re_accreditation_which_the_admin_ui_relies_on(string typeId)
    {
        await using var factory = new BareFactory();
        var registry = factory.Services.GetRequiredService<IWorkItemRegistry>();

        var type = registry.Find(typeId);
        var reAccreditation = registry.Find(ReAccreditationType.Id);

        Assert.NotNull(type);
        Assert.NotNull(reAccreditation);
        Assert.Equal(
            reAccreditation.States.Select(s => (s.Id, s.DisplayName)),
            type.States.Select(s => (s.Id, s.DisplayName))
        );
    }

    [Fact]
    public async Task Pins_every_registered_in_year_change_type()
    {
        // A new in-year change type must be added above, so the Admin UI's
        // reliance on the shared states is checked for it too.
        await using var factory = new BareFactory();
        var registry = factory.Services.GetRequiredService<IWorkItemRegistry>();

        Assert.Equal(
            InYearChangeTypeIds.Select(row => row.Data).Order(StringComparer.Ordinal),
            registry
                .Types.Where(t => t.Category == WorkItemCategories.InYearChange)
                .Select(t => t.TypeId)
                .Order(StringComparer.Ordinal)
        );
    }
}
