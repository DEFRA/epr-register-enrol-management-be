using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.AspNetCore.Http.HttpResults;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-495: the ProblemDetails a failed lifecycle step maps to, shared by the
/// Standard-workflow endpoints and re-accreditation's own routes so both speak
/// the same failure vocabulary to management-fe.
/// </summary>
internal static class StandardLifecycleProblems
{
    public const string ErrorCodeKey = "errorCode";
    public const string FieldKey = "field";
    public const string WrongWorkItemTypeErrorCode = "wrong-work-item-type";

    /// <summary>
    /// po9.31: the operator journey refused the change (its record no longer allows it), so the step cannot be
    /// retried. The frontend says so rather than "try again".
    /// </summary>
    public const string OperatorJourneyRefusedErrorCode = "operator-journey-refused";

    /// <summary>
    /// A failed duly-make (or change-payment-date) service result. 401 for a
    /// missing actor; 409 for the conflicts with the resource's current state
    /// (the frontend's answer is "this application has changed, reload it",
    /// never a field error); a generic 500 with no <c>errorCode</c> for a
    /// work item whose template cannot be resolved (a server-side
    /// configuration problem); 400 otherwise. The 400s a service itself
    /// produces carry an <c>errorCode</c> so the frontend never parses prose:
    /// a type mismatch (<c>wrong-work-item-type</c>), or a payment date
    /// refused at duly making, which also names its <c>field</c>.
    /// </summary>
    public static ProblemHttpResult ServiceFailure(WorkItemActionResult result, string title) =>
        Problem(result, title, ServiceStatus(result.FailureCode));

    /// <summary>
    /// A failed determination step (make determination, confirm contact). As
    /// <see cref="ServiceFailure"/>, plus 403 for not authorised and a generic
    /// 500 for an upstream dependency (the operator journey push, the
    /// accreditation-number call) that failed before anything was persisted.
    /// </summary>
    public static ProblemHttpResult DecisionFailure(WorkItemActionResult result, string title) =>
        Problem(result, title, DecisionStatus(result.FailureCode));

    private static int ServiceStatus(WorkItemActionFailureCode? code) =>
        code switch
        {
            WorkItemActionFailureCode.MissingActorIdentity => StatusCodes.Status401Unauthorized,
            WorkItemActionFailureCode.InvalidTransition
            or WorkItemActionFailureCode.TerminalState
            or WorkItemActionFailureCode.ConcurrencyConflict => StatusCodes.Status409Conflict,
            // RA-495 review: a work item whose template cannot be resolved (an
            // unregistered type with no snapshot) is a server-side problem.
            WorkItemActionFailureCode.TemplateUnavailable
            // RA-795: the accreditation year is mandatory at submission, so an
            // unreadable one is a data fault, not something the caller can fix.
            or WorkItemActionFailureCode.AccreditationYearUnavailable => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status400BadRequest,
        };

    // Only a determination step can be refused for authorisation or abandoned
    // on an upstream call, so these codes stay 400 on the service mapping and
    // the two mappings cannot drift apart on the codes they share.
    private static int DecisionStatus(WorkItemActionFailureCode? code) =>
        code switch
        {
            WorkItemActionFailureCode.NotAuthorized => StatusCodes.Status403Forbidden,
            // epr-p86e / RA-410: the operator journey could not be notified,
            // so the step was abandoned before anything was persisted. RA-475:
            // likewise the accreditation-number call. A server-side dependency
            // problem, not a malformed request, so a generic 500 with no
            // errorCode: the frontend shows a generic try-again.
            WorkItemActionFailureCode.UpstreamNotificationFailed
            or WorkItemActionFailureCode.AccreditationNumberUnavailable => StatusCodes.Status500InternalServerError,
            // po9.31: the operator journey refused the change for its record's current state. A conflict with that
            // state that a retry cannot fix, told apart from the other 409s by its errorCode.
            WorkItemActionFailureCode.OperatorJourneyRefused => StatusCodes.Status409Conflict,
            _ => ServiceStatus(code),
        };

    private static ProblemHttpResult Problem(WorkItemActionResult result, string title, int status) =>
        TypedResults.Problem(
            title: title,
            detail: result.Message,
            statusCode: status,
            extensions: FieldErrorExtensions(result)
                ?? WrongTypeExtensions(result)
                ?? AmountMismatchExtensions(result)
                ?? OperatorJourneyRefusedExtensions(result)
        );

    // po9.31: a refused change names why, so the frontend never parses prose.
    private static Dictionary<string, object?>? OperatorJourneyRefusedExtensions(WorkItemActionResult result) =>
        result.FailureCode == WorkItemActionFailureCode.OperatorJourneyRefused
            ? new Dictionary<string, object?> { [ErrorCodeKey] = OperatorJourneyRefusedErrorCode }
            : null;

    // RA-720: a card payment refused for its amount names why, so the operator backend never parses prose.
    private static Dictionary<string, object?>? AmountMismatchExtensions(WorkItemActionResult result) =>
        result is { FailureCode: WorkItemActionFailureCode.CardPaymentAmountMismatch, ErrorCode: { } errorCode }
            ? new Dictionary<string, object?> { [ErrorCodeKey] = errorCode }
            : null;

    // RA-495 AC6: a failure the frontend binds to a form field carries its
    // errorCode and the field it belongs to.
    private static Dictionary<string, object?>? FieldErrorExtensions(WorkItemActionResult result) =>
        (result.FailureCode, result.ErrorCode) switch
        {
            (WorkItemActionFailureCode.InvalidEffectiveDate, { } errorCode) => FieldError(
                errorCode,
                StandardEffectiveDate.Field
            ),
            (WorkItemActionFailureCode.InvalidPaymentDate, { } errorCode) => FieldError(
                errorCode,
                StandardDulyMakingValidator.Field
            ),
            _ => null,
        };

    private static Dictionary<string, object?> FieldError(string errorCode, string field) =>
        new() { [ErrorCodeKey] = errorCode, [FieldKey] = field };

    // UnknownAction is the services' "type has not opted in" failure
    // (StandardLifecycleStrategies.NotOptedIn). RA-495 review: a work item whose
    // template cannot be resolved fails with TemplateUnavailable instead, so it
    // is not mislabelled as the wrong type.
    private static Dictionary<string, object?>? WrongTypeExtensions(WorkItemActionResult result) =>
        result.FailureCode == WorkItemActionFailureCode.UnknownAction
            ? new Dictionary<string, object?> { [ErrorCodeKey] = WrongWorkItemTypeErrorCode }
            : null;
}
