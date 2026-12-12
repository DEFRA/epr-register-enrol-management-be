using System.Globalization;
using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-720: a GOV.UK Pay card payment the operator backend has confirmed for a work item, kept on the payload as
/// <c>cardPayment</c>. One card payment can cover every work item in a submission: <see cref="AmountPence"/> is
/// this work item's charge and <see cref="TotalPaidPence"/> what the operator paid for the whole submission.
/// </summary>
internal sealed record CardPaymentDetails(
    int AmountPence,
    int TotalPaidPence,
    string? PaymentReference,
    DateTime PaidAt,
    string GovUkPayPaymentId
)
{
    public const string Field = "cardPayment";

    /// <summary>The UK calendar date it was paid: a payment just after midnight BST is that day, not the one before.</summary>
    public DateOnly PaidOn => UkCalendar.DateOf(PaidAt);

    public BsonDocument ToBson() =>
        new()
        {
            ["amountPence"] = AmountPence,
            ["totalPaidPence"] = TotalPaidPence,
            ["paymentReference"] = PaymentReference is null ? BsonNull.Value : PaymentReference,
            ["paidAt"] = PaidAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["govUkPayPaymentId"] = GovUkPayPaymentId,
        };

    /// <summary>The card payment on the payload, or null when there is none (or it can't be read).</summary>
    public static CardPaymentDetails? Read(BsonDocument? payload)
    {
        if (payload?.GetValue(Field, BsonNull.Value) is not BsonDocument doc)
            return null;
        try
        {
            return new CardPaymentDetails(
                doc["amountPence"].ToInt32(),
                doc["totalPaidPence"].ToInt32(),
                doc.GetValue("paymentReference", BsonNull.Value).IsBsonNull ? null : doc["paymentReference"].AsString,
                DateTime.Parse(doc["paidAt"].AsString, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                doc["govUkPayPaymentId"].AsString
            );
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidCastException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The payment a request describes, or null when any part of it is missing.</summary>
    public static CardPaymentDetails? From(CardPaymentRequest? request) =>
        request
            is
        {
            AmountPence: > 0 and var amount,
            TotalPaidPence: > 0 and var total,
            PaidAt: { } paidAt,
            GovUkPayPaymentId: { } paymentId,
        }
        && !string.IsNullOrWhiteSpace(paymentId)
            ? new CardPaymentDetails(
                amount,
                total,
                request.PaymentReference,
                DateTime.SpecifyKind(paidAt.ToUniversalTime(), DateTimeKind.Utc),
                paymentId
            )
            : null;
}

/// <summary>RA-720: <c>POST /work-items/{id}/card-payment</c> body, sent by the operator backend.</summary>
internal sealed record CardPaymentRequest(
    int? AmountPence,
    int? TotalPaidPence,
    string? PaymentReference,
    DateTime? PaidAt,
    string? GovUkPayPaymentId
);

/// <summary>
/// RA-720: records a confirmed GOV.UK Pay card payment on a charged work item. The request's shape is checked
/// before this is called (<see cref="CardPaymentDetails.From"/>), so an incomplete one is a 400, not a conflict.
/// </summary>
internal interface ICardPaymentService
{
    Task<WorkItemActionResult> RecordAsync(
        Guid workItemId,
        CardPaymentDetails details,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    );
}

internal sealed class CardPaymentService(
    IWorkItemPersistence persistence,
    StandardLifecycleStrategies strategies,
    TimeProvider timeProvider,
    ILogger logger
) : ICardPaymentService
{
    private const int MaxAttempts = 3;
    private const string AuditAction = "card-payment-recorded";
    private const string AuditActionDisplayName = "Card payment received";

    // The states a work item is in before it has been duly made: the card payment's date becomes its payment date.
    // Past them (duly made, withdrawn, refused and so on) a date decisions were based on is not rewritten.
    private static readonly HashSet<string> s_beforeDulyMade = new(StringComparer.OrdinalIgnoreCase)
    {
        "submitted",
        StandardUpdatedOrigin.StateId,
        StandardQueryActions.QueriedStateId,
    };

    public async Task<WorkItemActionResult> RecordAsync(
        Guid workItemId,
        CardPaymentDetails details,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    )
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var workItem = await persistence.GetByIdAsync(workItemId, cancellationToken);
            if (Settled(workItemId, workItem, details) is { } settled)
                return settled;

            Apply(workItem!, details, user);
            try
            {
                await persistence.ReplaceAsync(workItem!, cancellationToken);
            }
            catch (WorkItemConcurrencyException) when (attempt < MaxAttempts)
            {
                continue;
            }
            catch (WorkItemConcurrencyException ex)
            {
                logger.LogError(ex, "Card payment on work item {WorkItemId} abandoned after repeated conflicts", workItemId);
                return WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.ConcurrencyConflict,
                    $"Work item '{workItemId}' was modified concurrently. Retry."
                );
            }

            if (logger.IsEnabled(LogLevel.Information))
                logger.LogInformation(
                    "Card payment {GovUkPayPaymentId} recorded on work item {WorkItemId}",
                    details.GovUkPayPaymentId,
                    workItemId
                );
            return WorkItemActionResult.Success(workItem!);
        }

        throw new InvalidOperationException("Card payment loop exited unexpectedly.");
    }

    // The answer when the work item can't take this payment, or already has it; null when it should be recorded.
    private WorkItemActionResult? Settled(Guid workItemId, WorkItem? workItem, CardPaymentDetails details)
    {
        if (workItem is null)
            return WorkItemActionResult.Failure(WorkItemActionFailureCode.WorkItemNotFound, $"No work item has id '{workItemId}'.");

        if (strategies.Find(workItem.TypeId) is not { } strategy || !strategy.TakesPaymentDate(workItem))
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.UnknownAction,
                $"Work item {workItemId} of type '{workItem.TypeId}' is not charged, so takes no card payment."
            );

        // A retry of the same payment changes nothing; a different payment for an already paid item is refused.
        if (CardPaymentDetails.Read(workItem.Payload) is { } existing)
            return existing.GovUkPayPaymentId == details.GovUkPayPaymentId
                ? WorkItemActionResult.Success(workItem)
                : WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.InvalidTransition,
                    $"Work item {workItemId} has already been paid by card ({existing.GovUkPayPaymentId})."
                );

        // Paid in full means this work item's own charge: once a card payment is recorded, duly making asks for no
        // payment date, so a payment of any other amount is refused. RA-893: a work item with no charge recorded
        // takes no payment date, so it was refused as not charged above.
        var charge = strategy.ReadChargePence(workItem);
        return charge == details.AmountPence
            ? null
            : WorkItemActionResult.Failure(
                WorkItemActionFailureCode.CardPaymentAmountMismatch,
                $"Work item {workItemId} is charged {charge?.ToString(CultureInfo.InvariantCulture) ?? "an unknown amount"} pence, "
                    + $"but the card payment is for {details.AmountPence.ToString(CultureInfo.InvariantCulture)}.",
                CardPaymentAmountMismatchErrorCode
            );
    }

    /// <summary>The <c>errorCode</c> of a card payment refused because its amount isn't the work item's charge.</summary>
    public const string CardPaymentAmountMismatchErrorCode = "card-payment-amount-mismatch";

    private void Apply(WorkItem workItem, CardPaymentDetails details, ClaimsPrincipal user)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var paidOn = details.PaidOn.ToString(StandardDulyMakingValidator.DateFormat, CultureInfo.InvariantCulture);
        var payload = (workItem.Payload ?? new BsonDocument()).DeepClone().AsBsonDocument;
        payload[CardPaymentDetails.Field] = details.ToBson();
        if (s_beforeDulyMade.Contains(workItem.StateId) && payload.GetValue(IStandardDulyMakingRules.PaymentDateField, BsonNull.Value).IsBsonNull)
            payload[IStandardDulyMakingRules.PaymentDateField] = paidOn;
        workItem.ReplacePayload(payload);
        workItem.LastModifiedAt = now;
        workItem.AuditLog.Add(
            new WorkItemAuditEntry
            {
                Action = AuditAction,
                ActionDisplayName = AuditActionDisplayName,
                Details = new Dictionary<string, string?>
                {
                    ["method"] = "card",
                    ["amountPence"] = details.AmountPence.ToString(CultureInfo.InvariantCulture),
                    ["totalPaidPence"] = details.TotalPaidPence.ToString(CultureInfo.InvariantCulture),
                    ["paymentReference"] = details.PaymentReference,
                    ["paymentDate"] = paidOn,
                    ["govUkPayPaymentId"] = details.GovUkPayPaymentId,
                },
                CreatedAt = now,
                CreatedBy = user.FindFirstValue("user:id"),
                CreatedByName = user.FindFirstValue("user:name"),
                StateId = workItem.StateId,
            }
        );
    }
}