using System.Globalization;
using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-834: a GOV.UK Pay card payment the operator backend has confirmed for a work item, kept on the payload as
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

    public DateOnly PaidOn => DateOnly.FromDateTime(PaidAt);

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
}

/// <summary>RA-834: <c>POST /work-items/{id}/card-payment</c> body, sent by the operator backend.</summary>
internal sealed record CardPaymentRequest(
    int? AmountPence,
    int? TotalPaidPence,
    string? PaymentReference,
    DateTime? PaidAt,
    string? GovUkPayPaymentId
);

/// <summary>RA-834: records a confirmed GOV.UK Pay card payment on a charged work item.</summary>
internal interface ICardPaymentService
{
    Task<WorkItemActionResult> RecordAsync(
        Guid workItemId,
        CardPaymentRequest request,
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

    public async Task<WorkItemActionResult> RecordAsync(
        Guid workItemId,
        CardPaymentRequest request,
        ClaimsPrincipal user,
        CancellationToken cancellationToken = default
    )
    {
        if (
            request.AmountPence is not > 0
            || request.TotalPaidPence is not > 0
            || request.PaidAt is not { } paidAt
            || string.IsNullOrWhiteSpace(request.GovUkPayPaymentId)
        )
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidTransition,
                "A card payment needs amountPence, totalPaidPence, paidAt and govUkPayPaymentId."
            );
        }

        var details = new CardPaymentDetails(
            request.AmountPence.Value,
            request.TotalPaidPence.Value,
            request.PaymentReference,
            DateTime.SpecifyKind(paidAt.ToUniversalTime(), DateTimeKind.Utc),
            request.GovUkPayPaymentId
        );

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var workItem = await persistence.GetByIdAsync(workItemId, cancellationToken);
            if (workItem is null)
                return WorkItemActionResult.Failure(WorkItemActionFailureCode.WorkItemNotFound, $"No work item has id '{workItemId}'.");

            if (strategies.Find(workItem.TypeId) is not { } strategy || !strategy.TakesPaymentDate)
                return WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.UnknownAction,
                    $"Work item {workItemId} of type '{workItem.TypeId}' is not charged, so takes no card payment."
                );

            var existing = CardPaymentDetails.Read(workItem.Payload);
            if (existing is not null)
            {
                // A retry of the same payment changes nothing; a different payment for an already paid item is refused.
                return existing.GovUkPayPaymentId == details.GovUkPayPaymentId
                    ? WorkItemActionResult.Success(workItem)
                    : WorkItemActionResult.Failure(
                        WorkItemActionFailureCode.InvalidTransition,
                        $"Work item {workItemId} has already been paid by card ({existing.GovUkPayPaymentId})."
                    );
            }

            var now = timeProvider.GetUtcNow().UtcDateTime;
            var payload = (workItem.Payload ?? new BsonDocument()).DeepClone().AsBsonDocument;
            payload[CardPaymentDetails.Field] = details.ToBson();
            payload[IStandardDulyMakingRules.PaymentDateField] = details.PaidOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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
                        ["paymentDate"] = details.PaidOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        ["govUkPayPaymentId"] = details.GovUkPayPaymentId,
                    },
                    CreatedAt = now,
                    CreatedBy = user.FindFirstValue("user:id"),
                    CreatedByName = user.FindFirstValue("user:name"),
                    StateId = workItem.StateId,
                }
            );

            try
            {
                await persistence.ReplaceAsync(workItem, cancellationToken);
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

            logger.LogInformation(
                "Card payment {GovUkPayPaymentId} recorded on work item {WorkItemId}",
                details.GovUkPayPaymentId,
                workItemId
            );
            return WorkItemActionResult.Success(workItem);
        }

        throw new InvalidOperationException("Card payment loop exited unexpectedly.");
    }
}
