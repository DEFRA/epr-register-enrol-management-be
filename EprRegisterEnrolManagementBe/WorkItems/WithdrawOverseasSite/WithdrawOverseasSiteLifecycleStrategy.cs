using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;

/// <summary>
/// RA-813: the ORS withdrawal's opt-in to the shared Standard-workflow
/// lifecycle, the same as add-ORS's
/// (<see cref="AddOverseasSite.AddOverseasSiteLifecycleStrategy"/>) apart from
/// the charge:
/// <list type="bullet">
///   <item>Push target: the operator journey's change-request status route, so
///   the decision goes back to the operator backend, which removes the ORS.</item>
///   <item>Minting: none. The determination writes are
///   <see cref="StandardDeterminationWrites"/>.</item>
///   <item>Notifications: the post-commit status push only. Emails for in-year
///   decisions are handled in RA-658.</item>
///   <item>Charge: always 0, so no payment reference is required and, as for the
///   ORS update (RA-682), duly making takes no payment date: the SLA clock starts
///   when the withdrawal is duly made (RA-813 AC4).</item>
///   <item>Effective date (RA-812: "Valid to date"): on approval the caseworker
///   enters the last day the ORS is accredited (inclusive), past or future within the accreditation year
///   (<see cref="StandardEffectiveDate"/>). A refusal records the submission
///   date and changes nothing.</item>
/// </list>
/// </summary>
internal sealed class WithdrawOverseasSiteLifecycleStrategy(StandardDeterminationWrites determinations)
    : IStandardLifecycleStrategy
{
    private static readonly WithdrawOverseasSiteType s_type = new();

    public IWorkItemType Type => s_type;

    public IOperatorJourneyPush? OperatorJourneyPush => OperatorJourneyRoutePush.ChangeRequest;

    public IStandardDeterminationSteps Determinations => determinations;

    /// <summary>RA-813: an approval names the date the ORS leaves the accreditation.</summary>
    public bool TakesEffectiveDate(WorkItem workItem) => true;

    /// <summary>RA-676 AC03: the date is the ORS's valid-to date, as management-fe labels it.</summary>
    public string EffectiveDateLabel => "Valid to date";

    /// <summary>RA-813: a withdrawal is never charged.</summary>
    public int? ReadChargePence(WorkItem workItem) => 0;
}
