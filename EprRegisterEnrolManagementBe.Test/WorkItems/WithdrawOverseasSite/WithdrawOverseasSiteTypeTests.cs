using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.WithdrawOverseasSite;

public sealed class WithdrawOverseasSiteTypeTests
{
    private static bool IsWithdraw(WorkItemTransition t) => t.ActionId.StartsWith("withdraw", StringComparison.Ordinal);

    // RA-813: the ORS withdrawal case type configuration. It shares add-ORS's
    // in-year change code (one IYC-ORS series) and is never charged.
    [Fact]
    public void Declares_its_case_type_configuration()
    {
        IWorkItemType type = new WithdrawOverseasSiteType();

        Assert.Equal("withdraw-overseas-site", type.TypeId);
        Assert.Equal("Withdraw approved ORS", type.DisplayName);
        Assert.Equal("Withdraw approved ORS", type.ApprovedDisplayName);
        Assert.Equal("Withdraw approved ORS", type.RegisteredDisplayName);
        Assert.Equal(WorkItemCategories.InYearChange, type.Category);
        Assert.Equal("ORS", type.InYearChangeCode);
        Assert.True(type.SplitsSubmissionPerSite);
        // RA-681: only an approved ORS can be withdrawn.
        Assert.True(type.DefaultSiteSelected);
        Assert.DoesNotContain(SubmissionPayload.PaymentReferenceField, type.RequiredSubmissionFields);
        Assert.Equal("v2", type.TemplateVersion);
        Assert.Equal("submitted", type.InitialState.Id);
    }

    // RA-813: add-ORS and every other type still need a payment reference.
    [Fact]
    public void Add_ORS_still_requires_a_payment_reference()
    {
        Assert.Contains(SubmissionPayload.PaymentReferenceField, ((IWorkItemType)new AddOverseasSiteType()).RequiredSubmissionFields);
        Assert.Contains(SubmissionPayload.PaymentReferenceField, ((IWorkItemType)new ReAccreditationType()).RequiredSubmissionFields);
    }

    // RA-813: the same workflow as add-ORS, under its own id.
    [Fact]
    public void Follows_the_standard_workflow_with_every_withdraw_transition_not_caller_invocable()
    {
        IWorkItemType type = new WithdrawOverseasSiteType();

        Assert.Equal("standard-withdraw-overseas-site", type.Workflow.Id);
        Assert.Same(StandardWorkflow.Definition.InitialState, type.Workflow.InitialState);
        Assert.Same(StandardWorkflow.Definition.States, type.Workflow.States);
        var withdraws = type.Transitions.Where(IsWithdraw).ToList();
        Assert.Equal(7, withdraws.Count);
        Assert.All(withdraws, t => Assert.False(t.CallerInvocable));
        Assert.Equal(AddOverseasSiteType.WorkflowDefinition.Transitions, type.Transitions);
    }

    [Fact]
    public void Registers_alongside_add_ORS_and_re_accreditation()
    {
        var registry = new WorkItemRegistry(
            [new ReAccreditationType(), new AddOverseasSiteType(), new WithdrawOverseasSiteType()]
        );

        Assert.NotNull(registry.Find("withdraw-overseas-site"));
        Assert.NotNull(registry.Find("add-overseas-site"));
        Assert.NotNull(registry.Find("re-accreditation"));
    }
}
