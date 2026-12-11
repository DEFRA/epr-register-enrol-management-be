using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Utils.Logging;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace EprRegisterEnrolManagementBe.WorkItems.Core;

// Marker type for IStructuredLogger category — WorkItemEndpoints is a
// static class and therefore cannot itself be used as a type argument.
internal sealed class WorkItemEndpointsLogger;

/// <summary>
/// Framework-level HTTP endpoints for ingesting and listing work items. The
/// envelope (id, type, state, submitted-by, payload) is owned by the
/// framework; type-specific behaviour and routes are added by modules under
/// <c>/work-items/&lt;type-id&gt;/...</c>.
/// </summary>
public static class WorkItemEndpoints
{
    private const string AbsentValue = "(absent)";
    private const string CallerClientIdField = "caller.client_id";
    private const string ErrorMessageField = "error.message";
    private const string InvalidRequestTitle = "Invalid request";
    internal const string InvalidQueryTitle = "Invalid query";
    private const string WorkItemTypeIdField = "work_item.type_id";

    // Request body size caps (epr-rvz). The work item endpoints all parse
    // their JSON body manually after .DisableValidation(), so without an
    // explicit cap an attacker can POST arbitrarily large payloads and
    // force in-memory JSON / BSON parsing before any size guard fires.
    // The caps are deliberately generous for the legitimate use cases
    // (a real submission payload is well under 1 MB; a note is well under
    // 100 KB; status / assign carry just a couple of small string fields).
    public const long MaxSubmitBodyBytes = 1 * 1024 * 1024; // 1 MB
    public const long MaxNoteBodyBytes = 100 * 1024; // 100 KB
    public const long MaxAssignBodyBytes = 10 * 1024; // 10 KB

    [ExcludeFromCodeCoverage]
    public static IEndpointRouteBuilder MapWorkItemFrameworkEndpoints(
        this IEndpointRouteBuilder app
    )
    {
        var group = app.MapGroup("/work-items").WithTags("WorkItems");

        group
            .MapPost(string.Empty, Submit)
            .WithName("SubmitWorkItem")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxSubmitBodyBytes))
            .RequireAuthorization();

        // RA-752: read-only callers (the Admin UI) may read one work item, for
        // its Work item page (Document tab and Regulator view).
        group
            .MapGet("/{id:guid}", GetById)
            .WithName("GetWorkItemById")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .RequireAuthorization(CallerAccessPolicies.ReadOnlyCallerAllowed);

        // RA-751: read-only callers (the Admin UI) may list work items.
        group
            .MapGet(string.Empty, GetAll)
            .WithName("ListWorkItems")
            .RequireAuthorization(CallerAccessPolicies.ReadOnlyCallerAllowed);

        // RA-863: the Submission reference filter's options. On the list's
        // policy, so read-only callers (the Admin UI) may read them too.
        group
            .MapGet("/submission-references", GetSubmissionReferences)
            .WithName("ListSubmissionReferences")
            .RequireAuthorization(CallerAccessPolicies.ReadOnlyCallerAllowed);

        group
            .MapPost("/{id:guid}/actions/{actionId}", ApplyAction)
            .WithName("ApplyWorkItemAction")
            .RequireAuthorization();

        group
            .MapPost("/{id:guid}/assign", Assign)
            .WithName("AssignWorkItem")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxAssignBodyBytes))
            .RequireAuthorization();

        group
            .MapPost("/{id:guid}/unassign", Unassign)
            .WithName("UnassignWorkItem")
            .RequireAuthorization();

        group
            .MapPost("/{id:guid}/notes", AddNote)
            .WithName("AddWorkItemNote")
            .DisableValidation()
            .WithMetadata(new RequestSizeLimitAttribute(MaxNoteBodyBytes))
            .RequireAuthorization();

        return app;
    }

    internal static async Task<
        Results<CreatedAtRoute<WorkItemResponse>, Created<WorkItemSubmissionResponse>, ProblemHttpResult>
    > Submit(
        JsonElement body,
        HttpContext httpContext,
        [FromServices] IWorkItemRegistry registry,
        [FromServices] IWorkItemService engine,
        [FromServices] IStructuredLogger<WorkItemEndpointsLogger> log,
        CancellationToken cancellationToken
    )
    {
        var req = httpContext.Request;
        var bodyText = body.ValueKind != JsonValueKind.Undefined ? body.GetRawText() : "(empty)";
        // Truncate very large bodies in the log — the 1 MB cap still applies
        // at the framework level; this is just for readability.
        const int MaxLoggedBodyChars = 4096;
        var loggedBody =
            bodyText.Length > MaxLoggedBodyChars
                ? bodyText[..MaxLoggedBodyChars] + $"…(truncated, total {bodyText.Length} chars)"
                : bodyText;

        log.Log(
            LogLevel.Information,
            "Work item submission received",
            new Dictionary<string, object?>
            {
                ["http.request.method"] = req.Method,
                ["url.path"] = req.Path.Value,
                ["http.request.body"] = loggedBody,
                [CallerClientIdField] = req.Headers.TryGetValue(
                    "x-cdp-client-id",
                    out var cid
                )
                    ? cid.ToString()
                    : AbsentValue,
                ["caller.user_id"] = req.Headers.TryGetValue("x-cdp-user-id", out var uid)
                    ? uid.ToString()
                    : AbsentValue,
                ["caller.user_name"] = req.Headers.TryGetValue("x-cdp-user-name", out var uname)
                    ? uname.ToString()
                    : AbsentValue,
                ["http.request.mime_type"] = req.ContentType ?? AbsentValue,
                ["http.request.body.bytes"] = req.ContentLength?.ToString() ?? AbsentValue,
            }
        );

        if (body.ValueKind != JsonValueKind.Object)
        {
            log.Log(
                LogLevel.Warning,
                "Work item submission rejected: body is not a JSON object",
                new Dictionary<string, object?>
                {
                    [ErrorMessageField] = $"ValueKind was {body.ValueKind}",
                }
            );
            return BadRequest(InvalidRequestTitle, "Request body must be a JSON object.");
        }

        if (
            !body.TryGetProperty("typeId", out var typeIdElement)
            || typeIdElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(typeIdElement.GetString())
        )
        {
            log.Log(
                LogLevel.Warning,
                "Work item submission rejected: missing or empty typeId",
                new Dictionary<string, object?> { ["http.request.body"] = loggedBody }
            );
            return BadRequest(
                InvalidRequestTitle,
                "'typeId' is required and must be a non-empty string."
            );
        }

        var typeId = typeIdElement.GetString()!;
        var type = registry.Find(typeId);
        if (type is null)
        {
            log.Log(
                LogLevel.Warning,
                "Work item submission rejected: unknown typeId",
                new Dictionary<string, object?> { [WorkItemTypeIdField] = typeId }
            );
            return BadRequest(
                "Unknown work item type",
                $"No work item type is registered with id '{typeId}'."
            );
        }

        JsonElement? payload = body.TryGetProperty("payload", out var payloadElement)
            ? payloadElement
            : null;

        MongoDB.Bson.BsonDocument payloadDocument;
        try
        {
            payloadDocument = WorkItemPayloadConverter.ToBson(payload);
        }
        catch (InvalidWorkItemPayloadException ex)
        {
            log.Log(
                LogLevel.Warning,
                "Work item submission rejected: invalid payload",
                new Dictionary<string, object?>
                {
                    [WorkItemTypeIdField] = typeId,
                    [ErrorMessageField] = ex.Message,
                },
                ex
            );
            return BadRequest("Invalid work item payload", ex.Message);
        }

        var submittedBy =
            httpContext.User.FindFirstValue("client_id")
            ?? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);

        // RA-126: optional caller-supplied audit context. 'source' is a
        // string when present; reject other JSON types up front so a
        // malformed body cannot silently degrade the audit record.
        //
        // RA-219: 'applicationReference' is NO LONGER accepted from the
        // client. The backend generates it server-side during submission;
        // any value the client puts in the body is ignored (not validated,
        // not passed through) so a caller can never spoof or collide a
        // reference.
        Dictionary<string, string?>? submissionMetadata = null;
        if (body.TryGetProperty("source", out var sourceElement))
        {
            if (sourceElement.ValueKind != JsonValueKind.String)
            {
                log.Log(
                    LogLevel.Warning,
                    "Work item submission rejected: 'source' is not a string",
                    new Dictionary<string, object?>
                    {
                        [WorkItemTypeIdField] = typeId,
                        [ErrorMessageField] = $"'source' ValueKind was {sourceElement.ValueKind}",
                    }
                );
                return BadRequest("Invalid request body", "'source' must be a string.");
            }
            (submissionMetadata ??= new Dictionary<string, string?>(StringComparer.Ordinal))[
                "source"
            ] = sourceElement.GetString();
        }

        var request = new WorkItemSubmissionRequest(
            type,
            payloadDocument,
            submittedBy,
            httpContext.User,
            submissionMetadata
        );

        // RA-739: a type that splits a submission per site (add-ORS) is split
        // into one work item per site and answered with the shared
        // submission reference and each site's work item.
        return type.SplitsSubmissionPerSite
            ? await SubmitPerSiteAsync(request, httpContext, engine, log, cancellationToken)
            : await SubmitOneAsync(request, httpContext, engine, log, cancellationToken);
    }

    private static async Task<
        Results<CreatedAtRoute<WorkItemResponse>, Created<WorkItemSubmissionResponse>, ProblemHttpResult>
    > SubmitOneAsync(
        WorkItemSubmissionRequest request,
        HttpContext httpContext,
        IWorkItemService engine,
        IStructuredLogger<WorkItemEndpointsLogger> log,
        CancellationToken cancellationToken
    )
    {
        // Routed through the engine so the framework owns audit-log
        // composition for the birth event in the same place it owns every
        // other state-changing entry. The engine writes the document and
        // its first 'work-item-submitted' audit entry in a single
        // CreateAsync call.
        var result = await CallEngineAsync(
            request,
            () => engine.SubmitAsync(request, cancellationToken),
            log
        );

        if (!result.IsSuccess)
        {
            return LogSubmitFailure(request, result.FailureCode, result.Message, log);
        }

        var workItem = result.WorkItem!;
        // RA-311/MBE-3: a retried "submit application" call for an
        // operatorApplicationId already on file is handed the existing
        // work item rather than a new one; surface that via the same
        // X-Idempotent-Replay header the other idempotent mutations use so
        // a caller (the operator backend) can tell first-hit from replay.
        LogSubmitSuccess(
            request,
            result.IsIdempotentReplay,
            httpContext,
            log,
            ("work_item.id", workItem.Id.ToString())
        );
        var response = ToResponse(engine.Project(workItem));
        return TypedResults.CreatedAtRoute(response, "GetWorkItemById", new { id = workItem.Id });
    }

    private static async Task<
        Results<CreatedAtRoute<WorkItemResponse>, Created<WorkItemSubmissionResponse>, ProblemHttpResult>
    > SubmitPerSiteAsync(
        WorkItemSubmissionRequest request,
        HttpContext httpContext,
        IWorkItemService engine,
        IStructuredLogger<WorkItemEndpointsLogger> log,
        CancellationToken cancellationToken
    )
    {
        var result = await CallEngineAsync(
            request,
            () => engine.SubmitPerSiteAsync(request, cancellationToken),
            log
        );

        if (!result.IsSuccess)
        {
            return LogSubmitFailure(request, result.FailureCode, result.Message, log, result.ErrorCode);
        }

        var submission = result.Submission!;
        // RA-739: a repeated operatorRequestId gets the stored submission
        // back, flagged as for every other idempotent submit.
        LogSubmitSuccess(
            request,
            result.IsIdempotentReplay,
            httpContext,
            log,
            ("submission.reference", submission.SubmissionReference),
            ("submission.size", submission.WorkItems.Count)
        );
        return TypedResults.Created((string?)null, WorkItemSubmissionResponse.From(submission));
    }

    /// <summary>
    /// Run one engine submit call, logging (and rethrowing) anything it
    /// throws with the submission's type and caller.
    /// </summary>
    private static async Task<TResult> CallEngineAsync<TResult>(
        WorkItemSubmissionRequest request,
        Func<Task<TResult>> submit,
        IStructuredLogger<WorkItemEndpointsLogger> log
    )
    {
        try
        {
            return await submit();
        }
        catch (Exception ex)
        {
            log.Log(
                LogLevel.Error,
                "Work item submission threw an unhandled exception",
                SubmissionLogFields(
                    request,
                    ("error.type", ex.GetType().FullName),
                    (ErrorMessageField, ex.Message)
                ),
                ex
            );
            throw;
        }
    }

    private static ProblemHttpResult LogSubmitFailure(
        WorkItemSubmissionRequest request,
        WorkItemActionFailureCode? failureCode,
        string? message,
        IStructuredLogger<WorkItemEndpointsLogger> log,
        string? errorCode = null
    )
    {
        log.Log(
            LogLevel.Warning,
            "Work item submission failed",
            SubmissionLogFields(
                request,
                ("error.code", failureCode.ToString()),
                ("error.error_code", errorCode),
                (ErrorMessageField, message)
            )
        );
        return SubmitFailure(failureCode, message, errorCode);
    }

    private static void LogSubmitSuccess(
        WorkItemSubmissionRequest request,
        bool isIdempotentReplay,
        HttpContext httpContext,
        IStructuredLogger<WorkItemEndpointsLogger> log,
        params (string Key, object? Value)[] fields
    )
    {
        log.Log(
            LogLevel.Information,
            isIdempotentReplay
                ? "Work item submission was an idempotent replay"
                : "Work item submission succeeded",
            SubmissionLogFields(request, fields)
        );
        if (isIdempotentReplay)
        {
            httpContext.Response.Headers[IdempotentReplayHeader] = "true";
        }
    }

    private static Dictionary<string, object?> SubmissionLogFields(
        WorkItemSubmissionRequest request,
        params (string Key, object? Value)[] fields
    )
    {
        var properties = new Dictionary<string, object?>
        {
            [WorkItemTypeIdField] = request.Type.TypeId,
            [CallerClientIdField] = request.SubmittedBy ?? "(unknown)",
        };
        foreach (var (key, value) in fields)
        {
            properties[key] = value;
        }
        return properties;
    }

    private static ProblemHttpResult SubmitFailure(
        WorkItemActionFailureCode? failureCode,
        string? message,
        string? errorCode
    ) =>
        failureCode switch
        {
            WorkItemActionFailureCode.MissingActorIdentity => TypedResults.Problem(
                title: "Authentication required",
                detail: message,
                statusCode: StatusCodes.Status401Unauthorized
            ),
            // RA-219: applicationReference exhaustion is transient and
            // server-side, so surface a clean 503 (retryable) rather than
            // letting the engine throw past this handler as a 500.
            WorkItemActionFailureCode.ApplicationReferenceExhausted => TypedResults.Problem(
                title: "Submission temporarily unavailable",
                detail: message,
                statusCode: StatusCodes.Status503ServiceUnavailable
            ),
            // RA-739: the idempotency key is already on file for another work
            // item type, so the same key can never be accepted here - a 409
            // says that, where a 400 would invite a retry.
            WorkItemActionFailureCode.SubmissionRequestIdReused => TypedResults.Problem(
                title: "Submission request id already used",
                detail: message,
                statusCode: StatusCodes.Status409Conflict
            ),
            _ => TypedResults.Problem(
                title: InvalidRequestTitle,
                detail: message,
                statusCode: StatusCodes.Status400BadRequest,
                extensions: errorCode is null
                    ? null
                    : new Dictionary<string, object?> { [WorkItemProblems.ErrorCodeKey] = errorCode }
            ),
        };

    private static ProblemHttpResult BadRequest(string title, string detail) =>
        TypedResults.Problem(
            title: title,
            detail: detail,
            statusCode: StatusCodes.Status400BadRequest
        );

    internal static async Task<Results<Ok<WorkItemResponse>, ProblemHttpResult>> GetById(
        [FromRoute] Guid id,
        HttpContext httpContext,
        [FromServices] IWorkItemPersistence persistence,
        [FromServices] IWorkItemService engine,
        [FromServices] TimeProvider timeProvider,
        [FromServices] StandardLifecycleStrategies strategies,
        CancellationToken cancellationToken
    )
    {
        var workItem = await persistence.GetByIdAsync(id, cancellationToken);
        if (workItem is null)
        {
            return WorkItemProblems.WorkItemNotFound(id);
        }
        var response = ToResponse(engine.Project(workItem), timeProvider);
        return TypedResults.Ok(
            response with { DefaultEffectiveDate = DefaultEffectiveDateOf(workItem, strategies, timeProvider) }
        );
    }

    private static bool IsPendingContact(string stateId) =>
        string.Equals(stateId, StandardWorkflow.ApprovedPendingContactStateId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(stateId, StandardWorkflow.RejectedPendingContactStateId, StringComparison.OrdinalIgnoreCase);

    private static DateOnly? DefaultEffectiveDateOf(
        WorkItem workItem,
        StandardLifecycleStrategies strategies,
        TimeProvider timeProvider
    ) =>
        strategies.Find(workItem.TypeId) is { DefaultsEffectiveDate: true } strategy
        && strategy.TakesEffectiveDate(workItem)
        && !StandardWorkflow.IsFinalState(workItem.StateId)
        && !IsPendingContact(workItem.StateId)
            ? StandardEffectiveDate.DefaultFor(
                workItem,
                timeProvider.GetUtcNow(),
                strategy.FallbackAccreditationYear
            )
            : null;

    internal static async Task<
        Results<Ok<WorkItemListResponse>, Ok<ReadOnlyWorkItemListResponse>, ProblemHttpResult>
    > GetAll(
        HttpContext httpContext,
        [FromServices] IWorkItemPersistence persistence,
        [FromServices] IWorkItemService engine,
        [FromServices] TimeProvider timeProvider,
        [FromServices] IStructuredLogger<WorkItemEndpointsLogger> log,
        CancellationToken cancellationToken
    )
    {
        var errors = WorkItemQueryBinding.Validate(httpContext.Request.Query);
        if (errors.Count > 0)
        {
            // RA-751: a client's query mistake, answered with 400. Warning,
            // not Error: it is the caller's bug to fix, not an incident here.
            var caller = CallerIdentity.From(httpContext.User);
            log.Log(
                LogLevel.Warning,
                "Work item list query rejected",
                new Dictionary<string, object?>
                {
                    ["url.path"] = httpContext.Request.Path.Value,
                    ["error.fields"] = string.Join(",", errors.Keys),
                    [CallerClientIdField] = caller.ClientId,
                    ["caller.user_id"] = caller.UserId,
                }
            );
            return TypedResults.Problem(
                new HttpValidationProblemDetails(errors)
                {
                    Title = InvalidQueryTitle,
                    Status = StatusCodes.Status400BadRequest,
                }
            );
        }

        var query = WorkItemQueryBinding.FromQueryString(httpContext.Request.Query);

        if (query.ExceedsPageCap)
        {
            return TypedResults.Problem(
                title: "Page out of range",
                detail: $"'page' must be <= {WorkItemQuery.MaxPage}.",
                statusCode: StatusCodes.Status400BadRequest
            );
        }

        var page = await persistence.QueryAsync(query, cancellationToken);

        // RA-751 / ADR-0010: a read-only caller (the Admin UI) gets only the
        // fields its search shows, never the full payload or submitter.
        if (CallerAccessPolicies.IsReadOnlyCaller(httpContext.User))
        {
            return TypedResults.Ok(
                new ReadOnlyWorkItemListResponse(
                    page.Items.Select(w => ReadOnlyWorkItemListItem.From(w, log)).ToList(),
                    page.TotalCount,
                    page.Page,
                    page.PageSize
                )
            );
        }

        var items = page
            .Items.Select(w => ToListItemResponse(engine.Project(w), timeProvider))
            .ToList();

        return TypedResults.Ok(
            new WorkItemListResponse(items, page.TotalCount, page.Page, page.PageSize)
        );
    }

    /// <summary>
    /// RA-863: <c>GET /work-items/submission-references</c>. Every distinct
    /// submission reference across all work items (any state, archived
    /// included), newest first, leaving out values not in the SUB format.
    /// </summary>
    internal static async Task<Ok<SubmissionReferencesResponse>> GetSubmissionReferences(
        [FromServices] IWorkItemPersistence persistence,
        CancellationToken cancellationToken
    )
    {
        var references = await persistence.ListSubmissionReferencesAsync(cancellationToken);
        return TypedResults.Ok(
            new SubmissionReferencesResponse(SubmissionReferenceFormat.NewestFirst(references))
        );
    }

    /// <summary>
    /// Header name set on a response whose operation was a no-op because the
    /// work item was already in the requested condition. Lets clients
    /// distinguish "first hit" from "replay" without needing to introspect the
    /// audit log.
    /// </summary>
    public const string IdempotentReplayHeader = "X-Idempotent-Replay";

    internal static async Task<
        Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>
    > ApplyAction(
        [FromRoute] Guid id,
        [FromRoute] string actionId,
        HttpContext httpContext,
        [FromServices] IWorkItemPersistence persistence,
        [FromServices] IWorkItemService engine,
        [FromServices] IWorkItemRegistry registry,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken cancellationToken
    )
    {
        // Security boundary (RA-311/MBE-1 review): some transitions
        // (currently the re-accreditation module's resume-during-*/
        // continue-review-during-* pairs) are declared with
        // CallerInvocable: false because several of them share the same
        // FromStateId — the engine's normal "is the item in the right
        // state" guard cannot tell them apart, so a caller who could invoke
        // one directly here would pick the target state themselves instead
        // of the module's bespoke service resolving it server-side from
        // audit history. Checked against the work item's own frozen
        // TemplateSnapshot (the same source ApplyActionAsync itself
        // resolves the transition from) so this rejects using the exact
        // rules the item was submitted under. The same flag also keeps a
        // transition whose module service does more than change state (RA-000:
        // re-accreditation's query-during-*, whose service self-assigns and
        // stamps the query the post-action hooks send) from being applied
        // here without those side effects.
        var workItem = await persistence.GetByIdAsync(id, cancellationToken);
        // RA-000: the template is resolved exactly as the engine resolves it
        // (frozen snapshot, else the live registered type), so an item with no
        // snapshot is guarded by the same rules ApplyActionAsync would apply
        // to it rather than slipping past an empty check.
        if (
            workItem is not null
            && WorkItemEngineRules.ResolveTemplate(workItem, registry) is { } template
            && WorkItemEngineRules.ResolveTransition(template, workItem.StateId, actionId) is { CallerInvocable: false }
        )
        {
            // RA-000: the shipped clients never offer a non-caller-invocable
            // action here (it is absent from availableActions), so reaching
            // this is a hand-crafted or out-of-date request trying to skip the
            // module service that owns the transition. Deliberately Error, not
            // Warning: a crafted POST means a client has bypassed the UI, and
            // that should alert rather than blend into warning noise.
            loggerFactory
                .CreateLogger(typeof(WorkItemEndpoints).FullName!)
                .LogError(
                    "Rejected generic action {ActionId} on work item {WorkItemId} ({TypeId}) in state {StateId} "
                        + "by {UserId}: the transition is not caller-invocable and is applied only by its module's own service.",
                    actionId,
                    id,
                    workItem.TypeId,
                    workItem.StateId,
                    httpContext.User.FindFirst("user:id")?.Value
                );
            return ToHttpResult(
                WorkItemActionResult.Failure(
                    WorkItemActionFailureCode.UnknownAction,
                    $"Action '{actionId}' is not declared by work item type '{workItem.TypeId}'."),
                engine);
        }

        var result = await engine.ApplyActionAsync(
            id,
            actionId,
            httpContext.User,
            cancellationToken
        );
        return ToHttpResult(result, engine);
    }

    internal static async Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> Assign(
        [FromRoute] Guid id,
        JsonElement body,
        HttpContext httpContext,
        [FromServices] IWorkItemService engine,
        CancellationToken cancellationToken
    )
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return BadRequest(
                InvalidRequestTitle,
                "Request body must be a JSON object containing 'assigneeId'."
            );
        }

        if (
            !body.TryGetProperty("assigneeId", out var assigneeIdElement)
            || assigneeIdElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(assigneeIdElement.GetString())
        )
        {
            return BadRequest(
                InvalidRequestTitle,
                "'assigneeId' is required and must be a non-empty string."
            );
        }

        string? assigneeName = null;
        if (
            body.TryGetProperty("assigneeName", out var assigneeNameElement)
            && assigneeNameElement.ValueKind == JsonValueKind.String
        )
        {
            assigneeName = assigneeNameElement.GetString();
        }

        var result = await engine.AssignAsync(
            id,
            assigneeIdElement.GetString()!,
            assigneeName,
            httpContext.User,
            cancellationToken
        );
        if (result.IsIdempotentReplay)
        {
            httpContext.Response.Headers[IdempotentReplayHeader] = "true";
        }
        return ToHttpResult(result, engine);
    }

    internal static async Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> Unassign(
        [FromRoute] Guid id,
        HttpContext httpContext,
        [FromServices] IWorkItemService engine,
        CancellationToken cancellationToken
    )
    {
        var result = await engine.UnassignAsync(id, httpContext.User, cancellationToken);
        if (result.IsIdempotentReplay)
        {
            httpContext.Response.Headers[IdempotentReplayHeader] = "true";
        }
        return ToHttpResult(result, engine);
    }

    internal static async Task<Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult>> AddNote(
        [FromRoute] Guid id,
        JsonElement body,
        HttpContext httpContext,
        [FromServices] IWorkItemService engine,
        CancellationToken cancellationToken
    )
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return BadRequest(
                InvalidRequestTitle,
                "Request body must be a JSON object containing 'text'."
            );
        }

        if (
            !body.TryGetProperty("text", out var textElement)
            || textElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(textElement.GetString())
        )
        {
            return BadRequest(
                InvalidRequestTitle,
                "'text' is required and must be a non-empty string."
            );
        }

        var result = await engine.AddNoteAsync(
            id,
            textElement.GetString()!,
            httpContext.User,
            cancellationToken
        );
        return ToHttpResult(result, engine);
    }

    private static Results<Ok<WorkItemResponse>, NotFound, ProblemHttpResult> ToHttpResult(
        WorkItemActionResult result,
        IWorkItemService engine,
        TimeProvider? timeProvider = null
    )
    {
        if (result.IsSuccess)
        {
            return TypedResults.Ok(ToResponse(engine.Project(result.WorkItem!), timeProvider));
        }

        return result.FailureCode switch
        {
            WorkItemActionFailureCode.WorkItemNotFound => TypedResults.NotFound(),
            WorkItemActionFailureCode.UnknownAction
            or WorkItemActionFailureCode.InvalidTransition
            or WorkItemActionFailureCode.InvalidAssignment
            or WorkItemActionFailureCode.InvalidNote => TypedResults.Problem(
                title: "Invalid action",
                detail: result.Message,
                statusCode: StatusCodes.Status400BadRequest
            ),
            WorkItemActionFailureCode.NotAuthorized => TypedResults.Problem(
                title: "Not authorised",
                detail: result.Message,
                statusCode: StatusCodes.Status403Forbidden
            ),
            WorkItemActionFailureCode.MissingActorIdentity => TypedResults.Problem(
                title: "Authentication required",
                detail: result.Message,
                statusCode: StatusCodes.Status401Unauthorized
            ),
            WorkItemActionFailureCode.TerminalState
            or WorkItemActionFailureCode.ConcurrencyConflict => TypedResults.Problem(
                title: "Action not allowed",
                detail: result.Message,
                statusCode: StatusCodes.Status409Conflict
            ),
            _ => TypedResults.Problem(
                detail: result.Message,
                statusCode: StatusCodes.Status400BadRequest
            ),
        };
    }

    internal static WorkItemResponse ToResponse(
        WorkItemEngineProjection projection,
        TimeProvider? timeProvider = null
    )
    {
        var w = projection.WorkItem;
        var now = timeProvider?.GetUtcNow().UtcDateTime;
        var (slaRemaining, slaState) = ComputeSla(w.SlaClock, now, projection.IsTerminal);
        return new WorkItemResponse(
            w.Id,
            w.TypeId,
            w.StateId,
            w.SubmittedAt,
            w.LastModifiedAt,
            w.SubmittedBy,
            projection.TemplateVersion,
            WorkItemPayloadConverter.ToJson(w.Payload),
            projection.AvailableActions,
            w.AssignedToId,
            w.AssignedToName,
            w.AssignedAt,
            w.AssignedBy,
            // Notes are stored append-only but rendered newest-first so the
            // most relevant context is at the top of an assessor's screen.
            w.Notes.OrderByDescending(n => n.CreatedAt)
                .Select(n => new WorkItemNoteResponse(
                    n.Id,
                    n.Text,
                    n.CreatedAt,
                    n.CreatedBy,
                    n.CreatedByName
                ))
                .ToList(),
            // Audit log (RA-97) is projected in reverse-chronological
            // (newest-first) order so a UI renders the most recent activity
            // at the top of the timeline (RA-568). Insertion index is the
            // secondary key so entries written within the same tick (common
            // under FakeTimeProvider, and possible in production when a
            // single engine call appends two entries back-to-back) keep
            // their append order reversed on the wire instead of relying on
            // undefined behaviour from a tied OrderBy (epr-s4y).
            w.AuditLog.Select((e, i) => (Entry: e, Index: i))
                .OrderByDescending(x => x.Entry.CreatedAt)
                .ThenByDescending(x => x.Index)
                .Select(x => new WorkItemAuditEntryResponse(
                    x.Entry.Id,
                    x.Entry.Action,
                    x.Entry.ActionDisplayName,
                    x.Entry.Details,
                    x.Entry.CreatedAt,
                    x.Entry.CreatedBy,
                    x.Entry.CreatedByName,
                    // epr-rr9s: per-event state snapshot (null for pre-change entries).
                    x.Entry.StateId
                ))
                .ToList(),
            slaRemaining,
            slaState,
            ComputeSlaDueDate(w.SlaClock),
            // RA-611: the duly-made anchor the deadline floor is measured from.
            // Read straight off the live clock, like the due date, so an
            // ISlaService override that moves the start is reflected at once.
            w.SlaClock?.StartedAt,
            w.Payload.TryGetValue("applicationReference", out var reference) && reference.IsString
                ? reference.AsString
                : null,
            // RA-410: falls back to the item's own state so the field is
            // always populated, even for a projection built without one.
            projection.OriginStateId ?? w.StateId
        );
    }

    internal static (TimeSpan? Remaining, WorkItemSlaState? State) ComputeSla(
        WorkItemSlaClock? clock,
        DateTime? now,
        bool isTerminal = false
    )
    {
        // No clock means no SLA at all — nothing to cancel, run or breach.
        // This is checked before terminality on purpose: a terminal item that
        // never started an SLA reports no state, exactly as a non-terminal one
        // does. Only items with an actual clock are eligible for Cancelled.
        if (clock is null)
        {
            return (null, null);
        }
        // RA-359: a terminal work item (withdrawn / approved / rejected) has no
        // live SLA. Its clock is cancelled regardless of elapsed time, so we
        // stop the countdown (Remaining => null) and report Cancelled instead
        // of an OnTrack/AtRisk/Breached derived purely from the clock. The
        // historical deadline is untouched and still surfaced via
        // ComputeSlaDueDate. Terminality is time-independent, so this holds even
        // when no "now" was supplied.
        if (isTerminal)
        {
            return (null, WorkItemSlaState.Cancelled);
        }
        if (now is null)
        {
            return (null, null);
        }
        var remaining = clock.Remaining(now.Value);
        var state = clock.ComputeState(now.Value);
        return (remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, state);
    }

    /// <summary>
    /// RA-324 / RA-295: the absolute SLA deadline (<c>slaClock.StartedAt +
    /// TargetDuration</c>) for the Applications card's and the case header's
    /// "Due on:" line, or <c>null</c> when no SLA clock has started. Unlike
    /// <see cref="ComputeSla"/> this needs no "now" — the deadline is a fixed
    /// instant, not a relative countdown. Read straight off the live clock, so
    /// an <see cref="ISlaService"/> extend or override is reflected
    /// immediately.
    /// </summary>
    internal static DateTime? ComputeSlaDueDate(WorkItemSlaClock? clock) =>
        clock?.DueAt;

    /// <summary>
    /// Slim per-item projection used by the list endpoint (epr-4pf).
    /// Identical to <see cref="ToResponse(WorkItemEngineProjection)"/>
    /// except the per-item <c>Notes</c> and <c>AuditLog</c> collections
    /// are omitted entirely from the wire shape — they would otherwise
    /// dominate the payload of a 100-row page even though no list view
    /// renders them.
    /// </summary>
    internal static WorkItemListItemResponse ToListItemResponse(
        WorkItemEngineProjection projection,
        TimeProvider? timeProvider = null
    )
    {
        var w = projection.WorkItem;
        var now = timeProvider?.GetUtcNow().UtcDateTime;
        var (slaRemaining, slaState) = ComputeSla(w.SlaClock, now, projection.IsTerminal);
        return new WorkItemListItemResponse(
            w.Id,
            w.TypeId,
            w.StateId,
            w.SubmittedAt,
            w.LastModifiedAt,
            w.SubmittedBy,
            projection.TemplateVersion,
            WorkItemPayloadConverter.ToJson(w.Payload),
            projection.AvailableActions,
            w.AssignedToId,
            w.AssignedToName,
            w.AssignedAt,
            w.AssignedBy,
            slaRemaining,
            slaState,
            ComputeSlaDueDate(w.SlaClock),
            // RA-410: falls back to the item's own state so the field is
            // always populated, even for a projection built without one.
            projection.OriginStateId ?? w.StateId
        );
    }
}
