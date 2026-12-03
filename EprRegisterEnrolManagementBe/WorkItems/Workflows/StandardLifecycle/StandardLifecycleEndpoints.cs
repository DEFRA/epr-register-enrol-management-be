using System.Globalization;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-495: the Standard-workflow lifecycle endpoints, for any work item whose
/// type has opted in (<see cref="IStandardLifecycleStrategy"/>). The type is
/// read off the work item, so the routes carry none. A work item of a type
/// that has not opted in gets a 400 with <c>errorCode: wrong-work-item-type</c>,
/// as re-accreditation's own routes give for another type.
///
/// Re-accreditation keeps its own routes
/// (<c>/work-items/re-accreditation/{id}/duly-make|decision|confirm-contact</c>),
/// limited to re-accreditation: they hand its keyed services to the handlers
/// here (bd 3bb.42), so the request bodies, validation and failure vocabulary
/// are the same. Only the decision's problem title differs.
/// </summary>
internal static class StandardLifecycleEndpoints
{
    /// <summary>
    /// The duly-make and decision endpoints call <c>.DisableValidation()</c>
    /// (they own their validation so a 400 can carry an <c>errorCode</c> and
    /// <c>field</c>), so each carries its own size guard. A legitimate body is
    /// one short string.
    /// </summary>
    public const long MaxBodyBytes = 4 * 1024;

    public const string DulyMakeProblemTitle = "Could not complete duly making";
    public const string LogDecisionProblemTitle = "Could not record decision";
    public const string ConfirmContactProblemTitle = "Could not confirm applicant contact";
    public const string ChangeValidFromProblemTitle = "Could not change the valid from date";
    public const string CardPaymentProblemTitle = "Could not record the card payment";
    public const string CardPaymentIncompleteErrorCode = "card-payment-incomplete";

    /// <summary>
    /// RA-800: the change-valid-from endpoint owns its validation too. A legitimate
    /// body is a date plus a reason of at most 200 words (~1.5 KiB); 16 KiB leaves headroom.
    /// </summary>
    public const long MaxChangeValidFromBodyBytes = 16 * 1024;

    public static IEndpointRouteBuilder MapStandardLifecycleEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/work-items").WithTags("WorkItems");

        group
            .MapGet("/{id:guid}/duly-make", GetDulyMakeDetails)
            .WithName("GetWorkItemDulyMakeDetails")
            .RequireAuthorization();

        group
            .MapPost("/{id:guid}/duly-make", DulyMake)
            .WithName("DulyMakeWorkItem")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .RequireAuthorization();

        // RA-720: the operator backend records a confirmed GOV.UK Pay card payment on a charged work item.
        // Only the operator backend may (ADR-0006): any other caller is 403.
        group
            .MapPost("/{id:guid}/card-payment", RecordCardPayment)
            .WithName("RecordWorkItemCardPayment")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .RequireAuthorization(CallerAccessPolicies.OperatorBackendOnly);

        group
            .MapPost("/{id:guid}/decision", LogDecision)
            .WithName("LogWorkItemDecision")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .RequireAuthorization();

        group
            .MapPost("/{id:guid}/confirm-contact", ConfirmContact)
            .WithName("ConfirmWorkItemApplicantContact")
            .RequireAuthorization();

        group
            .MapPost("/{id:guid}/change-valid-from", ChangeValidFrom)
            .WithName("ChangeWorkItemValidFromDate")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxChangeValidFromBodyBytes))
            .RequireAuthorization();

        return app;
    }

    /// <summary>
    /// RA-800: correct the valid-from date of a case that is approved and awaiting
    /// applicant contact. Shape validation happens here so a 400 can carry the
    /// <c>errorCode</c> and <c>field</c> management-fe binds to
    /// (<see cref="StandardChangeValidFromValidator"/>); the year bounds and state
    /// rules are the service's.
    /// </summary>
    public static async Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> ChangeValidFrom(
        [FromRoute] Guid id,
        HttpContext httpContext,
        [FromBody] StandardChangeValidFromRequest? request,
        [FromServices] IStandardChangeValidFromService changeValidFromService,
        [FromServices] IWorkItemService engine,
        CancellationToken cancellationToken
    )
    {
        var validation = StandardChangeValidFromValidator.Validate(request?.EffectiveDate, request?.Reason);
        if (!validation.IsValid)
        {
            return TypedResults.Problem(
                title: ChangeValidFromProblemTitle,
                detail: validation.Detail,
                statusCode: StatusCodes.Status400BadRequest,
                extensions: new Dictionary<string, object?>
                {
                    [StandardLifecycleProblems.ErrorCodeKey] = validation.ErrorCode,
                    [StandardLifecycleProblems.FieldKey] = validation.Field,
                }
            );
        }

        var result = await changeValidFromService.ChangeValidFromAsync(
            id,
            validation.EffectiveDate!.Value,
            validation.Reason!,
            httpContext.User,
            cancellationToken
        );

        if (result.IsSuccess)
        {
            return TypedResults.Ok(WorkItemEndpoints.ToResponse(engine.Project(result.WorkItem!)));
        }

        return result.FailureCode == WorkItemActionFailureCode.WorkItemNotFound
            ? TypedResults.NotFound()
            : StandardLifecycleProblems.ServiceFailure(result, ChangeValidFromProblemTitle);
    }

    /// <summary>
    /// What the caseworker needs on the Duly make page that the type supplies:
    /// the charge to match the payment against
    /// (<see cref="IStandardDulyMakingRules.ReadChargePence"/>) and whether a
    /// payment date is asked for (<see cref="StandardDulyMakingRulesExtensions.TakesPaymentDate"/>).
    /// </summary>
    public static async Task<Results<Ok<DulyMakeDetailsResponse>, NotFound, ProblemHttpResult>> GetDulyMakeDetails(
        [FromRoute] Guid id,
        [FromServices] IWorkItemPersistence persistence,
        [FromServices] StandardLifecycleStrategies strategies,
        CancellationToken cancellationToken
    )
    {
        var workItem = await persistence.GetByIdAsync(id, cancellationToken);
        if (workItem is null)
        {
            return TypedResults.NotFound();
        }

        if (strategies.Find(workItem.TypeId) is not { } strategy)
        {
            return StandardLifecycleProblems.ServiceFailure(
                strategies.NotOptedIn(id, workItem.TypeId),
                DulyMakeProblemTitle
            );
        }

        var related = await RelatedWorkItemsAsync(workItem, persistence, strategies, cancellationToken);
        // RA-720: a card payment already confirmed by GOV.UK Pay supplies the payment date, so none is asked for.
        var takesPaymentDate = strategy.TakesPaymentDate(workItem);
        var cardPayment = takesPaymentDate ? CardPaymentDetails.Read(workItem.Payload) : null;
        return TypedResults.Ok(
            new DulyMakeDetailsResponse(
                id,
                strategy.ReadChargePence(workItem),
                takesPaymentDate && cardPayment is null,
                related,
                cardPayment is null
                    ? null
                    : new DulyMakeCardPaymentResponse(
                        cardPayment.AmountPence,
                        cardPayment.TotalPaidPence,
                        cardPayment.PaymentReference,
                        cardPayment.PaidOn.ToString(StandardDulyMakingValidator.DateFormat, CultureInfo.InvariantCulture),
                        cardPayment.GovUkPayPaymentId
                    )
            )
        );
    }

    /// <summary>
    /// RA-720: records a GOV.UK Pay card payment the operator backend has confirmed. Sets the work item's payment
    /// date to the day it was paid, unless it is already past duly making. A repeat of the same payment is a 200 that
    /// changes nothing. Shape validation happens here, as for <see cref="ChangeValidFrom"/>, so an incomplete body is
    /// a 400 (<c>card-payment-incomplete</c>); an amount that isn't the work item's charge is a 400
    /// (<c>card-payment-amount-mismatch</c>); a different payment for an item already paid by card is a 409.
    /// </summary>
    public static async Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> RecordCardPayment(
        [FromRoute] Guid id,
        HttpContext httpContext,
        [FromBody] CardPaymentRequest? request,
        [FromServices] ICardPaymentService cardPayments,
        [FromServices] IWorkItemService engine,
        CancellationToken cancellationToken
    )
    {
        if (CardPaymentDetails.From(request) is not { } details)
        {
            return TypedResults.Problem(
                title: CardPaymentProblemTitle,
                detail: "A card payment needs amountPence, totalPaidPence, paidAt and govUkPayPaymentId.",
                statusCode: StatusCodes.Status400BadRequest,
                extensions: new Dictionary<string, object?>
                {
                    [StandardLifecycleProblems.ErrorCodeKey] = CardPaymentIncompleteErrorCode,
                }
            );
        }

        var result = await cardPayments.RecordAsync(id, details, httpContext.User, cancellationToken);
        if (result.IsSuccess)
            return TypedResults.Ok(WorkItemEndpoints.ToResponse(engine.Project(result.WorkItem!)));
        return result.FailureCode == WorkItemActionFailureCode.WorkItemNotFound
            ? TypedResults.NotFound()
            : StandardLifecycleProblems.ServiceFailure(result, CardPaymentProblemTitle);
    }

    /// <summary>
    /// RA-495: every work item created from the same submission as
    /// <paramref name="workItem"/>, itself included (one per site, matched on
    /// <c>payload.submissionReference</c>, in reference order), so the
    /// caseworker can see the whole payment (user decision 2026-11-18, as in
    /// Figma). Empty for a work item with no submission reference. Each
    /// item's charge comes from its own type's charge source.
    /// </summary>
    private static async Task<IReadOnlyList<RelatedWorkItemResponse>> RelatedWorkItemsAsync(
        WorkItem workItem,
        IWorkItemPersistence persistence,
        StandardLifecycleStrategies strategies,
        CancellationToken cancellationToken
    )
    {
        if (!SubmissionPayload.TryReadSubmissionReference(workItem.Payload, out var reference))
        {
            return [];
        }

        var siblings = await persistence.FindBySubmissionReferenceAsync(reference, cancellationToken);
        return siblings
            .Select(sibling => RelatedWorkItemResponse.From(sibling, strategies.Find(sibling.TypeId)))
            .ToList();
    }

    /// <summary>
    /// Duly make a work item with the payment date the caseworker entered.
    /// Whether a date is taken depends on the work item's charge
    /// (<see cref="StandardDulyMakingRulesExtensions.TakesPaymentDate"/>), so the service
    /// validates it once the work item is loaded. Its refusal is a 400 carrying
    /// the stable <c>errorCode</c> (<see cref="StandardDulyMakingValidator"/>)
    /// and <c>field</c> management-fe binds to its error summary. An unknown
    /// work item is a 404, and a type that has not opted in is
    /// <c>wrong-work-item-type</c>, before any date is looked at.
    /// </summary>
    public static async Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> DulyMake(
        [FromRoute] Guid id,
        HttpContext httpContext,
        [FromBody] StandardDulyMakeRequest? request,
        [FromServices] IStandardDulyMakingService dulyMakingService,
        [FromServices] IWorkItemService engine,
        CancellationToken cancellationToken
    )
    {
        var result = await dulyMakingService.CompleteDulyMakingAsync(
            id,
            request?.PaymentDate,
            httpContext.User,
            cancellationToken
        );

        if (result.IsSuccess)
        {
            return TypedResults.Ok(WorkItemEndpoints.ToResponse(engine.Project(result.WorkItem!)));
        }

        return result.FailureCode == WorkItemActionFailureCode.WorkItemNotFound
            ? TypedResults.NotFound()
            : StandardLifecycleProblems.ServiceFailure(result, DulyMakeProblemTitle);
    }

    /// <summary>
    /// Record the determination (step 1 of two). The body names an outcome,
    /// <c>approved</c> or <c>rejected</c>, never a state or action. A repeat
    /// of the same outcome is an idempotent replay. RA-495 AC6: an approval of
    /// a type that takes one (add-ORS) also names its <c>effectiveDate</c>
    /// (<c>yyyy-MM-dd</c>).
    /// </summary>
    public static Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> LogDecision(
        [FromRoute] Guid id,
        [FromBody] StandardDecisionRequest? request,
        HttpContext httpContext,
        [FromServices] IStandardLogDecisionService logDecisionService,
        [FromServices] IWorkItemService engine,
        CancellationToken cancellationToken
    ) =>
        LogDecisionAsync(
            id,
            request,
            httpContext,
            logDecisionService,
            engine,
            LogDecisionProblemTitle,
            cancellationToken
        );

    /// <summary>
    /// The body of <see cref="LogDecision"/>, taking the problem title because
    /// re-accreditation's own route keeps its established one (bd 3bb.42).
    /// </summary>
    internal static async Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> LogDecisionAsync(
        Guid id,
        StandardDecisionRequest? request,
        HttpContext httpContext,
        IStandardLogDecisionService logDecisionService,
        IWorkItemService engine,
        string problemTitle,
        CancellationToken cancellationToken
    )
    {
        if (!TryParseOutcome(request?.Outcome, out var outcome))
        {
            return TypedResults.Problem(
                title: problemTitle,
                detail: "'outcome' is required and must be either 'approved' or 'rejected'.",
                statusCode: StatusCodes.Status400BadRequest,
                extensions: new Dictionary<string, object?>
                {
                    [StandardLifecycleProblems.ErrorCodeKey] = "invalid-outcome",
                    [StandardLifecycleProblems.FieldKey] = "outcome",
                }
            );
        }

        if (!StandardEffectiveDate.TryParse(request?.EffectiveDate, out var effectiveDate))
        {
            return TypedResults.Problem(
                title: problemTitle,
                detail: $"'{StandardEffectiveDate.Field}' must be a real {StandardEffectiveDate.DateFormat} date.",
                statusCode: StatusCodes.Status400BadRequest,
                extensions: new Dictionary<string, object?>
                {
                    [StandardLifecycleProblems.ErrorCodeKey] = StandardEffectiveDate.CodeInvalid,
                    [StandardLifecycleProblems.FieldKey] = StandardEffectiveDate.Field,
                }
            );
        }

        var result = await logDecisionService.LogDecisionAsync(
            id,
            outcome,
            effectiveDate,
            httpContext.User,
            cancellationToken
        );
        return ToDecisionResult(result, httpContext, engine, problemTitle);
    }

    /// <summary>
    /// Confirm the applicant has been contacted, which applies the
    /// determination (step 2). The operator journey is told first; if it cannot
    /// be, a generic 500 and nothing is applied.
    /// </summary>
    public static async Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> ConfirmContact(
        [FromRoute] Guid id,
        HttpContext httpContext,
        [FromServices] IStandardConfirmContactService confirmContactService,
        [FromServices] IWorkItemService engine,
        CancellationToken cancellationToken
    )
    {
        var result = await confirmContactService.ConfirmContactAsync(
            id,
            httpContext.User,
            cancellationToken
        );
        return ToDecisionResult(result, httpContext, engine, ConfirmContactProblemTitle);
    }

    private static Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult> ToDecisionResult(
        WorkItemActionResult result,
        HttpContext httpContext,
        IWorkItemService engine,
        string problemTitle
    )
    {
        if (result.IsIdempotentReplay)
        {
            httpContext.Response.Headers[WorkItemEndpoints.IdempotentReplayHeader] = "true";
        }

        if (result.IsSuccess)
        {
            return TypedResults.Ok(WorkItemEndpoints.ToResponse(engine.Project(result.WorkItem!)));
        }

        return result.FailureCode == WorkItemActionFailureCode.WorkItemNotFound
            ? TypedResults.NotFound()
            : StandardLifecycleProblems.DecisionFailure(result, problemTitle);
    }

    /// <summary>
    /// Binds the wire <c>outcome</c> string onto <see cref="StandardDecisionOutcome"/>.
    /// Case-insensitive,
    /// matching the JSON enum convention used elsewhere on the wire, but
    /// strictly two-valued: <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/>
    /// alone would also accept "0"/"1" and any future member, which would let a
    /// caller reach an outcome the frontend never offers.
    /// </summary>
    private static bool TryParseOutcome(string? value, out StandardDecisionOutcome outcome)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "approved":
                outcome = StandardDecisionOutcome.Approved;
                return true;
            case "rejected":
                outcome = StandardDecisionOutcome.Rejected;
                return true;
            default:
                outcome = default;
                return false;
        }
    }
}

/// <summary>
/// RA-800: <c>POST /work-items/{id}/change-valid-from</c> body: the corrected date
/// (<c>yyyy-MM-dd</c>) and the reason, both strings so the validator owns every failure.
/// </summary>
internal sealed record StandardChangeValidFromRequest(string? EffectiveDate, string? Reason);

/// <summary>
/// RA-495: <c>POST /work-items/{id}/duly-make</c> body. <c>PaymentDate</c>
/// (<c>yyyy-MM-dd</c>) is required for a type that takes one and refused for one that does not.
/// </summary>
internal sealed record StandardDulyMakeRequest(string? PaymentDate);

/// <summary>
/// RA-495: <c>POST /work-items/{id}/decision</c> body. <c>EffectiveDate</c>
/// (AC6, <c>yyyy-MM-dd</c>) is for an approval of a type that takes one (add-ORS).
/// </summary>
internal sealed record StandardDecisionRequest(string? Outcome, string? EffectiveDate = null);

/// <summary>
/// RA-495: <c>GET /work-items/{id}/duly-make</c>: the charge, in pence, the
/// caseworker matches the payment against (null when the work item carries
/// none), whether the duly make takes a payment date (false for a type that is
/// never charged, so the page asks for none), and every work item from the
/// same submission, itself included.
/// </summary>
internal sealed record DulyMakeDetailsResponse(
    Guid WorkItemId,
    int? ChargePence,
    bool TakesPaymentDate,
    IReadOnlyList<RelatedWorkItemResponse> RelatedWorkItems,
    DulyMakeCardPaymentResponse? CardPayment = null
);

/// <summary>RA-720: the card payment GOV.UK Pay confirmed, when there is one: the duly make takes no payment date.</summary>
internal sealed record DulyMakeCardPaymentResponse(
    int AmountPence,
    int TotalPaidPence,
    string? PaymentReference,
    string PaymentDate,
    string GovUkPayPaymentId
);
