using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-659: the case type for an operator's request to add a brand-new overseas
/// reprocessing site (ORS) to their registration (RA-681's
/// <c>add-new-overseas-site</c>). Like add-ORS and the ORS update it is an
/// in-year change (<see cref="WorkItemCategories.InYearChange"/>) sharing the
/// <c>ORS</c> code, so its work items take <c>IYC-ORS-{yyyy}-{sequence}</c>
/// references from the same series and share the submission's SUB reference.
/// A submission is split into one work item per site.
///
/// The site's <c>selected</c> flag says which kind it is. A "New registered
/// ORS" (not selected) belongs to no accreditation and carries no charge, so
/// it needs no payment reference and duly making takes no payment date.
/// RA-667: a "New approved ORS" (selected) is also added to the
/// accreditation, so it is charged as an add-ORS is: its submission needs the
/// payment reference, its work item keeps it, and duly making it takes a
/// payment date.
/// </summary>
internal sealed class AddNewOverseasSiteType : IWorkItemType
{
    public const string Id = "add-new-overseas-site";

    private static readonly WorkItemWorkflow s_workflow = StandardWorkflow.WithdrawNotCallerInvocable(
        "standard-add-new-overseas-site"
    );

    public string TypeId => Id;

    /// <summary>
    /// RA-884: v2 declares the duly make whilst queried and the query close for a determination;
    /// <see cref="AddNewOverseasSiteQueryDeterminationSnapshotMigration"/> brings v1 snapshots onto it.
    /// </summary>
    public string TemplateVersion => "v2";

    // RA-681: management-fe labels each work item from its site's selected flag ("New registered ORS" or, RA-667,
    // "New approved ORS"); this is the type's own name, for the registered one it defaults to.
    public string DisplayName => "New registered ORS";

    /// <summary>RA-948: a new ORS whose site is selected, as management-fe labels it.</summary>
    public string ApprovedDisplayName => "New approved ORS";

    public string? Category => WorkItemCategories.InYearChange;

    /// <summary>One reference series for ORS changes (see docs/work-items.md).</summary>
    public string? InYearChangeCode => "ORS";

    public bool SplitsSubmissionPerSite => true;

    /// <summary>RA-681: a new ORS sent without the flag is registered, not approved.</summary>
    public bool DefaultSiteSelected => false;

    /// <summary>RA-659 AC04: a new registered ORS has no charge, so nothing is paid and there is no payment reference.</summary>
    public IReadOnlyCollection<string> RequiredSubmissionFields => SubmissionPayload.UnchargedRequiredFields;

    /// <summary>RA-667: a new approved ORS is charged, so needs the payment reference.</summary>
    public IReadOnlyCollection<string> RequiredSiteSubmissionFields(BsonDocument site) =>
        IsApproved(site) ? SubmissionPayload.ChargedRequiredFields : SubmissionPayload.UnchargedRequiredFields;

    /// <summary>RA-667: whether the site is a new approved ORS: its <c>selected</c> flag is true.</summary>
    public static bool IsApproved(BsonDocument? site) =>
        SubmissionPayload.ReadSiteSelected(site) == true;

    public WorkItemWorkflow Workflow => s_workflow;
    public WorkItemState InitialState => Workflow.InitialState;
    public IReadOnlyCollection<WorkItemState> States => Workflow.States;
    public IReadOnlyCollection<WorkItemTransition> Transitions => Workflow.Transitions;
}
