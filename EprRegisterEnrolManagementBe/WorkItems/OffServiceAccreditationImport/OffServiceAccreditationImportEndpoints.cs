using System.Security.Claims;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace EprRegisterEnrolManagementBe.WorkItems.OffServiceAccreditationImport;

/// <summary>
/// RA-930: <c>POST /work-items/re-accreditation/off-service-imports</c>, by which the operator backend records a 2027
/// accreditation approved off service as an approved re-accreditation work item. Only the operator backend may call it
/// (ADR-0006), on behalf of a named user.
/// </summary>
internal static class OffServiceAccreditationImportEndpoints
{
    public const string Route = "/work-items/re-accreditation/off-service-imports";
    public const string ProblemTitle = "Could not import the accreditation";
    public const string UserRequiredErrorCode = "user-required";
    public const string PayloadInvalidErrorCode = "payload-invalid";
    public const string ImportFailedErrorCode = "import-failed";

    /// <summary>The endpoint owns its validation, so it carries its own size guard: the same as a submission.</summary>
    public const long MaxBodyBytes = WorkItemEndpoints.MaxSubmitBodyBytes;

    public static IServiceCollection AddOffServiceAccreditationImportServices(this IServiceCollection services)
    {
        services.AddSingleton<IOffServiceAccreditationImportService, OffServiceAccreditationImportService>();
        return services;
    }

    public static IEndpointRouteBuilder MapOffServiceAccreditationImportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(Route, Import)
            .WithTags("ReAccreditation")
            .WithName("ImportOffServiceAccreditation")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .RequireAuthorization(CallerAccessPolicies.OperatorBackendOnly);
        return app;
    }

    /// <summary>
    /// 201 with the new work item; 200 with the existing one when the application was already imported; 400 for a body
    /// that is not a complete import; 422 when the work item could not be written.
    /// </summary>
    public static async Task<
        Results<Created<OffServiceAccreditationImportResponse>, Ok<OffServiceAccreditationImportResponse>, ProblemHttpResult>
    > Import(
        HttpContext httpContext,
        [FromBody] OffServiceAccreditationImportRequest? request,
        [FromServices] IOffServiceAccreditationImportService service,
        CancellationToken cancellationToken
    )
    {
        // Who is asking comes first: a request with no user is 401 whatever its body.
        if (string.IsNullOrWhiteSpace(httpContext.User.FindFirstValue("user:id")))
        {
            return Problem(
                StatusCodes.Status401Unauthorized,
                UserRequiredErrorCode,
                null,
                "The request did not say which user is importing the accreditation."
            );
        }

        var validation = OffServiceAccreditationImportValidator.Validate(request, out var import);
        if (import is null)
        {
            return Problem(StatusCodes.Status400BadRequest, validation.ErrorCode, validation.Field, validation.Detail);
        }

        OffServiceAccreditationImportResult result;
        try
        {
            result = await service.ImportAsync(import, httpContext.User, cancellationToken);
        }
        catch (InvalidWorkItemPayloadException ex)
        {
            return Problem(StatusCodes.Status400BadRequest, PayloadInvalidErrorCode, "payload", ex.Message);
        }

        return result.Response switch
        {
            null => Problem(StatusCodes.Status422UnprocessableEntity, ImportFailedErrorCode, null, result.FailureDetail),
            { Outcome: OffServiceAccreditationImportOutcomes.AlreadyImported } existing => TypedResults.Ok(existing),
            var created => TypedResults.Created($"/work-items/{created.WorkItemId}", created),
        };
    }

    private static ProblemHttpResult Problem(int statusCode, string? errorCode, string? field, string? detail) =>
        TypedResults.Problem(
            title: ProblemTitle,
            detail: detail,
            statusCode: statusCode,
            extensions: new Dictionary<string, object?>
            {
                [StandardLifecycleProblems.ErrorCodeKey] = errorCode,
                [StandardLifecycleProblems.FieldKey] = field,
            }
        );
}
