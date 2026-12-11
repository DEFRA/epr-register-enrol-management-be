using System.Security.Claims;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace EprRegisterEnrolManagementBe.WorkItems.OrsIdCorrection;

/// <summary>
/// RA-867: <c>PUT /work-items/ors-ids</c>, by which the operator backend corrects the ORS IDs
/// Case Management holds, as the last step of a Reg-Accred ORS ID alignment. Only the operator
/// backend may call it (ADR-0006), on behalf of a named user.
/// </summary>
internal static class OrsIdCorrectionEndpoints
{
    public const string ProblemTitle = "Could not correct the ORS IDs";
    public const string RefusedErrorCode = "ors-id-correction-refused";
    public const string UserRequiredErrorCode = "user-required";

    /// <summary>The endpoint owns its validation, so it carries its own size guard.</summary>
    public const long MaxBodyBytes = 512 * 1024;

    public static IServiceCollection AddOrsIdCorrectionServices(this IServiceCollection services)
    {
        services.AddSingleton<IOrsIdCorrectionService, OrsIdCorrectionService>();
        return services;
    }

    public static IEndpointRouteBuilder MapOrsIdCorrectionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/work-items")
            .WithTags("WorkItems")
            .MapPut("/ors-ids", CorrectOrsIds)
            .WithName("CorrectWorkItemOrsIds")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .RequireAuthorization(CallerAccessPolicies.OperatorBackendOnly);
        return app;
    }

    /// <summary>
    /// 200 with each work item's outcome when every one was updated or already correct; 409 with
    /// the same list when the batch was refused (nothing written) or, after a concurrent change,
    /// only part applied (the <c>updated</c> ones say what to reverse).
    /// </summary>
    public static async Task<Results<Ok<OrsIdCorrectionResponse>, ProblemHttpResult>> CorrectOrsIds(
        HttpContext httpContext,
        [FromBody] OrsIdCorrectionRequest? request,
        [FromServices] IOrsIdCorrectionService service,
        CancellationToken cancellationToken
    )
    {
        // Who is asking comes first: a request with no user is 401 whatever its body.
        if (string.IsNullOrWhiteSpace(httpContext.User.FindFirstValue("user:id")))
        {
            return TypedResults.Problem(
                title: ProblemTitle,
                detail: "The request did not say which user is making the correction.",
                statusCode: StatusCodes.Status401Unauthorized,
                extensions: new Dictionary<string, object?>
                {
                    [StandardLifecycleProblems.ErrorCodeKey] = UserRequiredErrorCode,
                }
            );
        }

        var validation = OrsIdCorrectionValidator.Validate(request);
        if (!validation.IsValid)
        {
            return TypedResults.Problem(
                title: ProblemTitle,
                detail: validation.Detail,
                statusCode: StatusCodes.Status400BadRequest,
                extensions: new Dictionary<string, object?>
                {
                    [StandardLifecycleProblems.ErrorCodeKey] = validation.ErrorCode,
                    [StandardLifecycleProblems.FieldKey] = validation.Field,
                }
            );
        }

        var result = await service.CorrectAsync(request!, httpContext.User, cancellationToken);
        if (result.Applied)
        {
            return TypedResults.Ok(new OrsIdCorrectionResponse(result.WorkItems));
        }

        return TypedResults.Problem(
            title: ProblemTitle,
            detail: "One or more work items could not be corrected. See workItems for each one's outcome.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?>
            {
                [StandardLifecycleProblems.ErrorCodeKey] = RefusedErrorCode,
                ["workItems"] = result.WorkItems,
            }
        );
    }
}
