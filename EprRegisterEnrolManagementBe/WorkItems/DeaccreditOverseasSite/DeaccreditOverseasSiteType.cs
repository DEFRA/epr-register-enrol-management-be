using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.DeaccreditOverseasSite;

/// <summary>
/// RA-813: the case type for an operator's request to withdraw an overseas
/// reprocessing site (ORS) from their accreditation. It mirrors the update-ORS
/// type (<c>update-overseas-site</c>): an in-year change
/// (<see cref="WorkItemCategories.InYearChange"/>) sharing the <c>ORS</c> code,
/// so its work items take <c>IYC-ORS-{yyyy}-{sequence}</c> references from the
/// same series as add-ORS and update-ORS. A submission is split into one work
/// item per site, and the type follows the same workflow rules as add-ORS
/// (<see cref="StandardWorkflow.WithdrawNotCallerInvocable"/>). It carries no
/// charge, so a submission needs no payment reference.
/// </summary>
internal sealed class DeaccreditOverseasSiteType : IWorkItemType
{
    public const string Id = "deaccredit-overseas-site";

    private static readonly WorkItemWorkflow s_workflow = StandardWorkflow.WithdrawNotCallerInvocable(
        "standard-deaccredit-overseas-site"
    );

    public string TypeId => Id;
    public string DisplayName => "ORS withdrawal";

    public string? Category => WorkItemCategories.InYearChange;

    /// <summary>The same code as add-ORS and update-ORS: one reference series for ORS changes.</summary>
    public string? InYearChangeCode => "ORS";

    public bool SplitsSubmissionPerSite => true;

    /// <summary>No charge, so nothing is paid and there is no payment reference.</summary>
    public IReadOnlyCollection<string> RequiredSubmissionFields => SubmissionPayload.UnchargedRequiredFields;

    public WorkItemWorkflow Workflow => s_workflow;
    public WorkItemState InitialState => Workflow.InitialState;
    public IReadOnlyCollection<WorkItemState> States => Workflow.States;
    public IReadOnlyCollection<WorkItemTransition> Transitions => Workflow.Transitions;
}
