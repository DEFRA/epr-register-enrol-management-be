using System.Security.Claims;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace EprRegisterEnrolManagementBe.WorkItems.InterimSiteRenumbering;

/// <summary>
/// RA-872: <c>PUT /work-items/interim-site-numbers</c>, by which the operator backend renumbers the interim sites Case
/// Management holds after the domain model migration renumbered them in Reg-Accred. Only the operator backend may call
/// it (ADR-0006), on behalf of a named user.
/// </summary>
internal static class InterimSiteRenumberingEndpoints
{
    public const string ProblemTitle = "Could not renumber the interim sites";
    public const string NotSettledErrorCode = "interim-site-renumbering-not-settled";
    public const string UserRequiredErrorCode = "user-required";

    /// <summary>The endpoint owns its validation, so it carries its own size guard.</summary>
    public const long MaxBodyBytes = 512 * 1024;

    public static IServiceCollection AddInterimSiteRenumberingServices(
        this IServiceCollection services,
        IConfiguration configuration
    )
    {
        services
            .AddOptions<InterimSiteRenumberingOptions>()
            .Bind(configuration.GetSection(InterimSiteRenumberingOptions.SectionName));
        services.AddSingleton<IInterimSiteRenumberingService, InterimSiteRenumberingService>();
        return services;
    }

    public static IEndpointRouteBuilder MapInterimSiteRenumberingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/work-items")
            .WithTags("WorkItems")
            .MapPut("/interim-site-numbers", RenumberInterimSites)
            .WithName("RenumberWorkItemInterimSites")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            .RequireAuthorization(CallerAccessPolicies.OperatorBackendOnly);
        return app;
    }

    /// <summary>
    /// 200 with each work item's outcome when every one was renumbered, already right, or skipped as closed; 409 with
    /// the same list when any was not found or in conflict. Unlike the ORS ID correction, the others are still
    /// written: each work item stands alone, and the caller retries or reports only the ones that did not settle.
    /// </summary>
    public static async Task<Results<Ok<InterimSiteRenumberingResponse>, ProblemHttpResult>> RenumberInterimSites(
        HttpContext httpContext,
        [FromBody] InterimSiteRenumberingRequest? request,
        [FromServices] IInterimSiteRenumberingService service,
        CancellationToken cancellationToken
    )
    {
        // Who is asking comes first: a request with no user is 401 whatever its body.
        if (string.IsNullOrWhiteSpace(httpContext.User.FindFirstValue("user:id")))
        {
            return TypedResults.Problem(
                title: ProblemTitle,
                detail: "The request did not say which user is making the change.",
                statusCode: StatusCodes.Status401Unauthorized,
                extensions: new Dictionary<string, object?>
                {
                    [StandardLifecycleProblems.ErrorCodeKey] = UserRequiredErrorCode,
                }
            );
        }

        var validation = InterimSiteRenumberingValidator.Validate(request);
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

        var outcomes = await service.RenumberAsync(request!, httpContext.User, cancellationToken);
        if (outcomes.All(o => InterimSiteRenumberingOutcomes.IsSettled(o.Outcome)))
        {
            return TypedResults.Ok(new InterimSiteRenumberingResponse(outcomes));
        }

        return TypedResults.Problem(
            title: ProblemTitle,
            detail: "One or more work items could not be renumbered. See workItems for each one's outcome.",
            statusCode: StatusCodes.Status409Conflict,
            extensions: new Dictionary<string, object?>
            {
                [StandardLifecycleProblems.ErrorCodeKey] = NotSettledErrorCode,
                ["workItems"] = outcomes,
            }
        );
    }
}
