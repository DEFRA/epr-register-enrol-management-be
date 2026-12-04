using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-659: the case type for an operator's request to add a brand-new overseas
/// reprocessing site (ORS) to their registration ("New registered ORS",
/// RA-681's <c>add-new-overseas-site</c>). Like add-ORS and the ORS update it
/// is an in-year change (<see cref="WorkItemCategories.InYearChange"/>) sharing
/// the <c>ORS</c> code, so its work items take <c>IYC-ORS-{yyyy}-{sequence}</c>
/// references from the same series and share the submission's SUB reference.
/// A submission is split into one work item per site. It belongs to no
/// accreditation and carries no charge, so a submission needs no payment
/// reference and duly making takes no payment date.
/// </summary>
internal sealed class AddNewOverseasSiteType : IWorkItemType
{
    public const string Id = "add-new-overseas-site";

    private static readonly WorkItemWorkflow s_workflow = StandardWorkflow.WithdrawNotCallerInvocable(
        "standard-add-new-overseas-site"
    );

    public string TypeId => Id;

    // RA-681: management-fe labels it from its site's selected flag; only the registered one ("New registered ORS")
    // exists until RA-667 adds "New approved ORS".
    public string DisplayName => "New registered ORS";

    public string? Category => WorkItemCategories.InYearChange;

    /// <summary>One reference series for ORS changes (see docs/work-items.md).</summary>
    public string? InYearChangeCode => "ORS";

    public bool SplitsSubmissionPerSite => true;

    /// <summary>RA-681: a new ORS on a registration is registered, not approved.</summary>
    public bool DefaultSiteSelected => false;

    /// <summary>RA-659 AC04: no charge, so nothing is paid and there is no payment reference.</summary>
    public IReadOnlyCollection<string> RequiredSubmissionFields => SubmissionPayload.UnchargedRequiredFields;

    public WorkItemWorkflow Workflow => s_workflow;
    public WorkItemState InitialState => Workflow.InitialState;
    public IReadOnlyCollection<WorkItemState> States => Workflow.States;
    public IReadOnlyCollection<WorkItemTransition> Transitions => Workflow.Transitions;
}
