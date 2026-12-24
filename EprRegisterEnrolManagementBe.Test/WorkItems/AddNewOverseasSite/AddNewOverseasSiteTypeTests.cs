using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddNewOverseasSite;

public sealed class AddNewOverseasSiteTypeTests
{
    private static bool IsWithdraw(WorkItemTransition t) => t.ActionId.StartsWith("withdraw", StringComparison.Ordinal);

    // RA-659: "New registered ORS", an in-year change sharing the IYC-ORS
    // series, never charged, and registered (not selected) unless told otherwise.
    [Fact]
    public void Declares_its_case_type_configuration()
    {
        IWorkItemType type = new AddNewOverseasSiteType();

        Assert.Equal("add-new-overseas-site", type.TypeId);
        Assert.Equal("New registered ORS", type.DisplayName);
        // RA-948: named by its site's selected flag, as case management names it.
        Assert.Equal("New approved ORS", type.ApprovedDisplayName);
        Assert.Equal("New registered ORS", type.RegisteredDisplayName);
        Assert.Equal(WorkItemCategories.InYearChange, type.Category);
        Assert.Equal("ORS", type.InYearChangeCode);
        Assert.True(type.SplitsSubmissionPerSite);
        Assert.False(type.DefaultSiteSelected);
        Assert.DoesNotContain(SubmissionPayload.PaymentReferenceField, type.RequiredSubmissionFields);
        Assert.Equal("submitted", type.InitialState.Id);
    }

    // RA-659: the Standard lifecycle, under its own workflow id, as the other ORS types.
    [Fact]
    public void Follows_the_standard_workflow_with_every_withdraw_transition_not_caller_invocable()
    {
        IWorkItemType type = new AddNewOverseasSiteType();

        Assert.Equal("standard-add-new-overseas-site", type.Workflow.Id);
        Assert.Same(StandardWorkflow.Definition.States, type.Workflow.States);
        Assert.All(type.Transitions.Where(IsWithdraw), t => Assert.False(t.CallerInvocable));
        Assert.Equal(AddOverseasSiteType.WorkflowDefinition.Transitions, type.Transitions);
    }
}
