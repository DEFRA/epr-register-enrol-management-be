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
///   <item>Charge: always 0, so duly making takes no payment date.</item>
///   <item>Valid-from: a grant takes effect from the GRANT date, the UK date
///   the caseworker confirms contact after the approval (when the registration
///   changes), not the date the approval was determined (user, 2026-12-02).
///   The caseworker enters no date.</item>
/// </list>
/// </summary>
internal sealed class AddNewOverseasSiteLifecycleStrategy(StandardDeterminationWrites determinations)
    : IStandardLifecycleStrategy
{
    private static readonly AddNewOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public IOperatorJourneyPush? OperatorJourneyPush => OperatorJourneyRoutePush.ChangeRequest;

    public IStandardDeterminationSteps Determinations => determinations;

    /// <summary>No caseworker-entered valid-from date (see <see cref="AutomaticEffectiveDate"/>).</summary>
    public bool TakesEffectiveDate => false;

    /// <summary>A granted new ORS is registered from the UK date it is granted (contact confirmed).</summary>
    public DateOnly? AutomaticEffectiveDate(
        WorkItem workItem,
        StandardDecisionOutcome outcome,
        DateTimeOffset confirmedAt
    ) => outcome == StandardDecisionOutcome.Approved ? UkCalendar.DateOf(confirmedAt.UtcDateTime) : null;

    /// <summary>A new registered ORS is never charged.</summary>
    public int? ReadChargePence(WorkItem workItem) => 0;
}
