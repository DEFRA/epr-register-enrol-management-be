using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-659: the new registered ORS's opt-in to the shared Standard-workflow
/// lifecycle, the same as the ORS update's
/// (<see cref="UpdateOverseasSite.UpdateOverseasSiteLifecycleStrategy"/>):
/// <list type="bullet">
///   <item>Push target: the operator journey's change-request status route, so
///   the decision goes back to the operator backend, which adds the ORS to the
///   registration on a grant.</item>
///   <item>Charge: 0 for a new registered ORS, so duly making takes no payment
///   date; RA-667: the site's own for a new approved ORS, which takes one.</item>
///   <item>Valid-from: a new registered ORS's grant takes effect from the GRANT
///   date, the UK date the caseworker confirms contact after the approval (when
///   the registration changes), not the date the approval was determined
///   (RA-797 AC6). The caseworker enters no date. RA-667: a new approved ORS's
///   approval names its Valid from date, as an add-ORS's does.</item>
/// </list>
/// </summary>
internal sealed class AddNewOverseasSiteLifecycleStrategy(StandardDeterminationWrites determinations)
    : IStandardLifecycleStrategy
{
    private static readonly AddNewOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public IOperatorJourneyPush? OperatorJourneyPush => OperatorJourneyRoutePush.ChangeRequest;

    public IStandardDeterminationSteps Determinations => determinations;

    /// <summary>
    /// RA-667: as an add-ORS's, the operator journey sends the query response itself, so the move onto Updated is
    /// not pushed back to it.
    /// </summary>
    public bool PushesQueryResponseStatus => false;

    /// <summary>
    /// RA-667: a new approved ORS's approval names its Valid from date, and it is approved on the accreditation from
    /// it. A new registered ORS takes no entered date (see <see cref="AutomaticEffectiveDate"/>).
    /// </summary>
    public bool TakesEffectiveDate(WorkItem workItem) =>
        AddNewOverseasSiteType.IsApproved(SubmissionPayload.ReadSite(workItem.Payload));

    /// <summary>
    /// A granted new registered ORS is registered from the UK date it is granted (contact confirmed). A new approved
    /// ORS's stamped Valid from date is pushed in preference; only one approved before it took a date has none, and
    /// falls back to this.
    /// </summary>
    public DateOnly? AutomaticEffectiveDate(
        WorkItem workItem,
        StandardDecisionOutcome outcome,
        DateTimeOffset confirmedAt
    ) => outcome == StandardDecisionOutcome.Approved ? UkCalendar.DateOf(confirmedAt.UtcDateTime) : null;

    /// <summary>
    /// A new registered ORS is never charged. RA-667: a new approved ORS is
    /// charged as an add-ORS is, its site's own charge, so duly making it takes
    /// a payment date.
    /// </summary>
    public int? ReadChargePence(WorkItem workItem) =>
        AddNewOverseasSiteType.IsApproved(SubmissionPayload.ReadSite(workItem.Payload))
            ? AddOverseasSite.AddOverseasSiteLifecycleStrategy.ReadSiteChargePence(workItem)
            : 0;
}
