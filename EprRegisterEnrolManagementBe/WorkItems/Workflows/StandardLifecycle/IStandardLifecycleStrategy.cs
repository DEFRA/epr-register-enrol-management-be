using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-495: what differs between case types that share the
/// <see cref="StandardWorkflow"/> lifecycle services — duly make
/// (<see cref="IStandardDulyMakingService"/>), make determination
/// (<see cref="IStandardLogDecisionService"/>) and confirm applicant contact
/// (<see cref="IStandardConfirmContactService"/>).
///
/// A type opts in by registering one of these (see
/// <see cref="StandardLifecycleServiceCollectionExtensions.AddStandardLifecycle{TStrategy}"/>).
/// A type that has not opted in is refused by the shared services with the
/// same "wrong work item type" failure re-accreditation's own routes always
/// gave.
///
/// Notifications are not a member: a type's emails come from the
/// <see cref="IWorkItemPostActionHook"/>s its module registers (for
/// re-accreditation, <c>ReAccreditationNotificationHook</c>, gated on
/// <c>Notify:Enabled</c>). The shared services fire every registered hook
/// after each write, and each hook reacts only to its own type, so a type
/// whose module registers no email hook sends no email.
/// </summary>
internal interface IStandardLifecycleStrategy : IStandardDulyMakingRules
{
    /// <summary>
    /// Where the operator journey is told about this type's status
    /// changes, both the post-commit status push and the pre-commit decision
    /// push at confirm contact. Null when the operator journey cannot apply this type: nothing is
    /// pushed and no push audit entry is written.
    /// </summary>
    IOperatorJourneyPush? OperatorJourneyPush { get; }

    /// <summary>
    /// The determination writes: step 1 (make determination, including any
    /// accreditation-number minting) and step 2 (confirm applicant contact).
    /// Types with nothing bespoke use <see cref="StandardDeterminationWrites"/>.
    /// </summary>
    IStandardDeterminationSteps Determinations { get; }

    /// <summary>
    /// RA-495 AC6: whether a determination records the date it takes effect
    /// from (<see cref="StandardEffectiveDate"/>): entered on approval, the
    /// submission date on refusal.
    /// An ORS update's does not: it takes effect from the approval date
    /// instead (<see cref="AutomaticEffectiveDate"/>).
    /// RA-667: per work item, as a new ORS takes one only when it is a new
    /// approved ORS.
    /// </summary>
    bool TakesEffectiveDate(WorkItem workItem) => false;

    /// <summary>
    /// RA-854: whether that date starts filled in
    /// (<see cref="StandardEffectiveDate.DefaultFor"/>) rather than empty.
    /// </summary>
    bool DefaultsEffectiveDate => false;

    /// <summary>
    /// RA-854: the accreditation year the valid-from date is checked against
    /// for an item whose payload carries none. Null refuses such an item.
    /// </summary>
    int? FallbackAccreditationYear => null;

    /// <summary>
    /// RA-676 AC03: what the effective date is called, as
    /// management-fe labels it (`effectiveDateLabel`), so the history entry for
    /// a changed date names it the same way.
    /// </summary>
    string EffectiveDateLabel => "Valid from date";

    /// <summary>
    /// RA-782 AC6: the effective date the confirm-contact push carries for an
    /// outcome when the determination stamped none, so a type whose approval
    /// takes effect without an entered date can still tell the operator
    /// journey from when. Null (the default) pushes no date.
    /// <paramref name="confirmedAt"/> is when contact is being confirmed: the
    /// grant date, for a type whose grant takes effect then (RA-659).
    /// </summary>
    DateOnly? AutomaticEffectiveDate(
        WorkItem workItem,
        StandardDecisionOutcome outcome,
        DateTimeOffset confirmedAt
    ) => null;

    /// <summary>
    /// RA-698: whether the post-commit status push also reports a query
    /// response (<c>resume-during-*</c>). False for a type whose operator
    /// journey is itself the sender of the response (add-ORS), so the move is
    /// not echoed back to it. Re-accreditation keeps reporting it.
    /// </summary>
    bool PushesQueryResponseStatus => true;
}

/// <summary>
/// RA-495: the part of a <see cref="IStandardLifecycleStrategy"/> that duly
/// making needs (<see cref="StandardDulyMakingService"/>): the type, its
/// charge source and its payment-date stamp. Separate so a type's own duly
/// make route can use the shared service without the determination writes.
/// </summary>
internal interface IStandardDulyMakingRules
{
    /// <summary>
    /// The case type. Its <see cref="IWorkItemType.TypeId"/> is the opt-in key,
    /// and it is the template fallback for a legacy work item with no frozen
    /// snapshot.
    /// </summary>
    IWorkItemType Type { get; }

    /// <summary>
    /// The charge, in pence, the operator paid for this work item: the charge
    /// a caseworker matches the payment against when duly making it. Null when
    /// the payload carries none.
    /// </summary>
    int? ReadChargePence(WorkItem workItem);

    /// <summary>
    /// RA-813 AC4: true for an uncharged type whose duly making still asks for
    /// the payment date (the ORS withdrawal). Otherwise the date follows the
    /// charge (<see cref="StandardDulyMakingRulesExtensions.TakesPaymentDate"/>).
    /// </summary>
    bool TakesPaymentDateWithoutCharge => false;

    /// <summary>
    /// Records the payment date entered at duly making on the payload.
    /// Returns false (logged) when the payload cannot be read, which refuses
    /// the duly make with nothing written. The default writes a top-level
    /// <c>paymentDate</c> string (<c>yyyy-MM-dd</c>), the shape
    /// re-accreditation's model stores.
    /// </summary>
    bool TryStampPaymentDate(WorkItem workItem, DateOnly paymentDate, ILogger logger)
    {
        var payload = (workItem.Payload ?? new BsonDocument()).DeepClone().AsBsonDocument;
        payload[PaymentDateField] = paymentDate.ToString("yyyy-MM-dd");
        workItem.ReplacePayload(payload);
        return true;
    }

    /// <summary>The top-level payload field the payment date is stamped on.</summary>
    const string PaymentDateField = "paymentDate";
}

/// <summary>Rules derived from an <see cref="IStandardDulyMakingRules"/>, the same for every type.</summary>
internal static class StandardDulyMakingRulesExtensions
{
    /// <summary>
    /// RA-659: whether duly making <paramref name="workItem"/> records the date
    /// the operator paid, which the SLA clock is anchored to. It follows the
    /// charge (<see cref="IStandardDulyMakingRules.ReadChargePence"/>) rather
    /// than the type: a charge of 0 means nothing was paid, so no date is taken,
    /// a date sent anyway is refused (<see cref="StandardDulyMakingValidator.CodeNotTaken"/>)
    /// and the clock starts when the work item is duly made. Any other charge,
    /// or none recorded on the payload, takes one. A type that asks for the
    /// date regardless (<see cref="IStandardDulyMakingRules.TakesPaymentDateWithoutCharge"/>,
    /// the ORS withdrawal, RA-813 AC4) always takes one.
    /// </summary>
    public static bool TakesPaymentDate(this IStandardDulyMakingRules rules, WorkItem workItem) =>
        rules.TakesPaymentDateWithoutCharge || rules.ReadChargePence(workItem) is not 0;
}
