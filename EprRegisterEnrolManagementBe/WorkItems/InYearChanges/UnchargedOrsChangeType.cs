using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

/// <summary>
/// What the never-charged ORS in-year change types share (the ORS update,
/// RA-682, and the ORS withdrawal, RA-813): an in-year change
/// (<see cref="WorkItemCategories.InYearChange"/>) with the <c>ORS</c> code,
/// so their work items take <c>IYC-ORS-{yyyy}-{sequence}</c> references from
/// the same series as add-ORS. A submission is split into one work item per
/// site, needs no payment reference (nothing is charged), and follows the
/// same workflow rules as add-ORS
/// (<see cref="StandardWorkflow.WithdrawNotCallerInvocable"/>), under the
/// type's own workflow id.
/// </summary>
internal abstract class UnchargedOrsChangeType(string typeId, string displayName, string workflowId) : IWorkItemType
{
    private readonly WorkItemWorkflow _workflow = StandardWorkflow.WithdrawNotCallerInvocable(workflowId);

    public string TypeId => typeId;
    public string DisplayName => displayName;

    public string? Category => WorkItemCategories.InYearChange;

    /// <summary>The same code as add-ORS: one reference series for ORS changes (see docs/work-items.md).</summary>
    public string? InYearChangeCode => "ORS";

    public bool SplitsSubmissionPerSite => true;

    /// <summary>
    /// RA-681: a site sent without a <c>selected</c> flag is saved as an approved ORS. The operator backend
    /// only accepts an update or a withdrawal of an approved ORS.
    /// </summary>
    public bool DefaultSiteSelected => true;

    /// <summary>RA-948: <see cref="DisplayName"/> unless a type (the ORS update) is named by its site's flag.</summary>
    public virtual string ApprovedDisplayName => DisplayName;

    /// <summary>RA-948: <see cref="DisplayName"/> unless a type (the ORS update) is named by its site's flag.</summary>
    public virtual string RegisteredDisplayName => DisplayName;

    /// <summary>No charge, so nothing is paid and there is no payment reference.</summary>
    public IReadOnlyCollection<string> RequiredSubmissionFields => SubmissionPayload.UnchargedRequiredFields;

    /// <summary>RA-856: <c>v1</c> unless a type (the ORS update) versions its rules.</summary>
    public virtual string TemplateVersion => "v1";

    public WorkItemWorkflow Workflow => _workflow;
    public WorkItemState InitialState => Workflow.InitialState;
    public IReadOnlyCollection<WorkItemState> States => Workflow.States;
    public IReadOnlyCollection<WorkItemTransition> Transitions => Workflow.Transitions;
}
