using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-838: the tonnage band upgrade's opt-in to the shared Standard-workflow
/// lifecycle:
/// <list type="bullet">
///   <item>Push target: the operator journey's change-request status route, as
///   the ORS types, so the decision goes back to the operator backend, which
///   applies the new band when contact is confirmed (Granted).</item>
///   <item>Minting: none (<see cref="StandardDeterminationWrites"/>).</item>
///   <item>Notifications: the post-commit status push only
///   (<see cref="StandardStatusPushHook"/>) and the GOV.UK Notify emails
///   (<see cref="TonnageBandUpgradeNotificationHook"/>, RA-840).</item>
///   <item>Charge source: the request's own top-level <c>chargePence</c>
///   (there is no site), so duly making takes a payment date, or a card
///   payment's, as add-ORS does.</item>
///   <item>Valid-from: as the ORS update (RA-782), the caseworker enters no
///   date. An approval takes effect from the UK date it was determined, which
///   the confirm-contact push carries; a refusal's carries none.</item>
/// </list>
/// It has no query: the type is not registered with the ORS query services.
/// </summary>
internal sealed class TonnageBandUpgradeLifecycleStrategy(StandardDeterminationWrites determinations)
    : IStandardLifecycleStrategy
{
    private static readonly TonnageBandUpgradeType s_type = new();

    public IWorkItemType Type => s_type;

    public IOperatorJourneyPush? OperatorJourneyPush => OperatorJourneyRoutePush.ChangeRequest;

    public IStandardDeterminationSteps Determinations => determinations;

    /// <summary>No caseworker-entered valid-from date (see <see cref="AutomaticEffectiveDate"/>).</summary>
    public bool TakesEffectiveDate(WorkItem workItem) => false;

    /// <summary>An approved upgrade takes effect from the date it was determined.</summary>
    public DateOnly? AutomaticEffectiveDate(
        WorkItem workItem,
        StandardDecisionOutcome outcome,
        DateTimeOffset confirmedAt
    ) =>
        outcome == StandardDecisionOutcome.Approved ? StandardEffectiveDate.OfApprovedDetermination(workItem) : null;

    /// <summary>RA-840 AC08: an approval's date is shown on both services, so it is recorded.</summary>
    public bool RecordsApprovalDate => true;

    public int? ReadChargePence(WorkItem workItem) => TonnageBandUpgradeType.ReadChargePence(workItem.Payload);
}
