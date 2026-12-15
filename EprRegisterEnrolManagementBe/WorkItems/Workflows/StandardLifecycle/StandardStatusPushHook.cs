using System.Globalization;
using System.Security.Claims;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Utils.Background;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.AspNetCore.HeaderPropagation;
using Microsoft.Extensions.Primitives;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-495: the post-commit operator-journey status push for one
/// Standard-workflow type, sent to that type's own push target
/// (<see cref="IStandardLifecycleStrategy.OperatorJourneyPush"/>); a type with
/// no push target is never pushed. Moved unchanged from re-accreditation's
/// RA-368 hook below (RA-495 review: re-accreditation now registers it
/// through <c>AddStandardLifecycle</c> like any other opted-in type).
///
/// RA-368: post-action hook that pushes every re-accreditation state
/// transition to the operator backend, so its own record of application
/// progress reflects the Case Management service's lifecycle beyond the query/resume round-trip
/// already covered by <c>ReAccreditationQueryPushHook</c>.
///
/// Fires from every generic transition (<see cref="WorkItemService.ApplyActionAsync"/>)
/// and from any bespoke module service that invokes
/// <see cref="IWorkItemPostActionHook.OnActionAppliedAsync"/> directly (e.g.
/// <c>ReAccreditationApprovalService</c>), since it is registered like
/// any other <see cref="IWorkItemPostActionHook"/>. One bypass needs explicit
/// wiring: <c>ReAccreditationDulyMadeHook</c> mutates state directly
/// without going through <see cref="WorkItemService.ApplyActionAsync"/>, so
/// it calls this hook itself.
///
/// Skips every action whose declared <see cref="WorkItemTransition.ToStateId"/>
/// is <c>queried</c> (query keeps its own richer <c>/query</c> push, see
/// <c>ReAccreditationQueryPushHook</c>) or <c>withdrawn</c> (withdrawal
/// is out of scope for RA-368 — the Case Management service's own caseworker-facing withdraw UI is
/// being hidden by a separate, future ticket). Those are derived from
/// the type's own <see cref="IWorkItemTemplate.Transitions"/>, rather than
/// restating the individual action ids, so a future query/withdraw
/// transition is excluded automatically instead of needing this hook
/// updated in lockstep.
///
/// epr-p86e / RA-410: the decision actions (<c>submit-for-decision</c> and,
/// RA-527, <c>confirm-contact-approved</c> / <c>confirm-contact-rejected</c>)
/// are also excluded — see <see cref="BuildExcludedActionIds"/>. Their
/// operator-journey push is owned by the service that applies the outcome
/// (<c>StandardConfirmContactService</c>), which fires it exactly
/// once as a pre-commit gate for the final outcome; this hook pushing again
/// after each committed hop was the double-push that stranded applications in
/// <c>awaiting-decision</c> when the operator journey was down.
///
/// Never throws — a push failure must not unwind the already-persisted
/// transition (the <see cref="IWorkItemPostActionHook"/> contract). Records
/// the outcome as a <c>status-push-sent</c> / <c>status-push-skipped</c> /
/// <c>status-push-failed</c> audit entry, mirroring
/// <c>ReAccreditationQueryPushHook</c>'s own pattern (and matching the
/// <c>ACTION_DISPLAY_NAMES</c> wired up for these three actions in
/// management-fe). <c>status-push-skipped</c> (the push is deliberately
/// disabled, <c>OperatorBackendApi:Enabled=false</c>) is kept distinct from
/// <c>status-push-failed</c> (an attempted push that errored) — same MBE-F5
/// rationale. A failed audit append is logged, not retried.
///
/// RA-519: this hook is invoked synchronously, inside the very request that
/// triggered the transition — which, for the Case Management service's own
/// resume-from-query flow, is a request the Case Management service's own
/// webhook endpoint initiated into this service in the first place. Awaiting
/// the push (a callback back into that same Case Management service
/// endpoint, <c>.../case-management/{workItemId}/status</c>) inline here
/// would re-enter the Case Management service's write path while its own
/// originating request is still in flight, racing the Case Management
/// service's write to the same document and risking a lost update. So the
/// push (and the audit entry it produces) is deferred onto
/// <see cref="IBackgroundTaskQueue"/> — the same fire-and-forget mechanism
/// <c>ReAccreditationApprovalService.EnqueuePublishingAuditAsync</c>
/// uses — so this hook (and the request it runs inside) always returns
/// before the callback fires, never blocking on or racing the Case
/// Management service's own write.
///
/// RA-519 follow-up: <see cref="HeaderPropagationValues.Headers"/> is backed
/// by a static <c>AsyncLocal</c> that <c>app.UseHeaderPropagation()</c>
/// populates only for the lifetime of an inbound HTTP request — the DI
/// registration for <see cref="HeaderPropagationValues"/> itself is a
/// singleton, so the same instance is injected everywhere, but its
/// <c>Headers</c> getter/setter reads/writes that AsyncLocal, meaning it's
/// still request-scoped in practice. The queued job below runs on
/// <see cref="QueuedHostedService"/>'s own loop, entirely outside that
/// request's async flow, so the adapter's <c>"DefaultClient"</c> — wired with
/// <c>AddHeaderPropagation()</c> — would otherwise throw
/// (<c>HeaderPropagationValues.Headers has not been initialized</c>) the
/// moment <see cref="HeaderPropagationMessageHandler"/> tries to build the
/// outbound request. The allow-listed headers (tracing/correlation ids only —
/// see <c>ConfigureHeaderPropagation</c> in Program.cs) are read here, while
/// still inside the request, and written back into the queued job's own
/// AsyncLocal context before the adapter call.
/// </summary>
internal sealed class StandardStatusPushHook(
    IWorkItemType type,
    IOperatorJourneyPush? operatorJourneyPush,
    IWorkItemRegistry registry,
    IBackgroundTaskQueue backgroundTaskQueue,
    HeaderPropagationValues headerPropagationValues,
    ILogger logger,
    bool pushesQueryResponses = true) : IWorkItemPostActionHook
{

    /// <summary>
    /// Target states a move onto is never pushed: any action whose declared
    /// transition moves a work item onto one of these is excluded by
    /// <see cref="BuildExcludedActionIds"/>. Declared before
    /// <see cref="_excludedActionIds"/> so it is initialised first.
    /// </summary>
    private static readonly HashSet<string> s_excludedTargetStateIds = new(StringComparer.OrdinalIgnoreCase)
    {
        // Query and withdraw: the query-during-* and withdraw/withdraw-during-*
        // families.
        "queried",
        StandardWorkflow.WithdrawnStateId,
        // RA-527: a move onto a pending-contact state (approved or refused) is
        // step 1 of a determination. It is recorded in the Case Management
        // service only — the operator must not see the outcome before the
        // regulator has contacted them — so a pending state is never pushed.
        StandardWorkflow.ApprovedPendingContactStateId,
        StandardWorkflow.RejectedPendingContactStateId,
        // RA-527 follow-up: a move onto 'assessment-started' (only
        // start-assessment) is a regulator starting work. It reads "Duly made"
        // in the Case Management service and is not a change the operator
        // needs to see, so it is never pushed and the operator stays DulyMade.
        // Excluded, like every other exclusion, before anything is queued, so
        // no status-push audit entry is written for it either.
        StandardWorkflow.AssessmentStartedStateId,
    };

    // epr-p86e / RA-410 / RA-527: the decision actions this hook never pushes
    // (see BuildExcludedActionIds for why).
    private static readonly HashSet<string> s_decisionActionIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "submit-for-decision",
        StandardWorkflow.ConfirmContactApprovedActionId,
        StandardWorkflow.ConfirmContactRejectedActionId,
        StandardWorkflow.CloseQueryForDeterminationActionId,
    };

    // The decision actions whose push StandardConfirmContactService owns
    // (pushed once, before commit), and RA-884's query close, which
    // StandardLogDecisionService pushes once, before commit, the same way.
    // submit-for-decision is pushed by nobody.
    private static readonly HashSet<string> s_decisionServicePushedActionIds = new(StringComparer.OrdinalIgnoreCase)
    {
        StandardWorkflow.ConfirmContactApprovedActionId,
        StandardWorkflow.ConfirmContactRejectedActionId,
        StandardWorkflow.CloseQueryForDeterminationActionId,
    };

    private readonly HashSet<string> _excludedActionIds = BuildExcludedActionIds(type, pushesQueryResponses);

    /// <summary>
    /// RA-751: whether applying <paramref name="actionId"/> on
    /// <paramref name="type"/> sends a status push: either this hook pushes it,
    /// or it is one of the final-outcome actions
    /// (<see cref="s_decisionServicePushedActionIds"/>) whose push the decision
    /// service owns. The read-only state list
    /// (<c>GET /work-items/re-accreditation/states</c>) reads this rather than
    /// a copy of the rules, so the two cannot drift.
    /// </summary>
    internal static bool IsActionStatusPushed(IWorkItemType type, string actionId) =>
        !BuildExcludedActionIds(type).Contains(actionId)
        || s_decisionServicePushedActionIds.Contains(actionId);

    public Task OnSubmittedAsync(WorkItem workItem, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public async Task OnActionAppliedAsync(
        WorkItem workItem,
        string actionId,
        string fromStateId,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        if (operatorJourneyPush is null
            || !string.Equals(workItem.TypeId, type.TypeId, StringComparison.OrdinalIgnoreCase)
            || _excludedActionIds.Contains(actionId))
        {
            return;
        }

        // RA-368 cross-repo contract (mirrors RA-311/MBE-1): one correlation
        // id per push, generated here and threaded through the HTTP header,
        // every log line, and every audit entry for this push.
        var correlationId = Guid.NewGuid();

        // RA-519: capture everything the deferred job needs as plain values
        // up front — the work item and ClaimsPrincipal are in-memory state,
        // safe to close over, but the job itself must resolve its own scoped
        // services (adapter, audit appender) fresh, since it runs after this
        // request — and its DI scope — has ended.
        var workItemId = workItem.Id;
        var paymentDate = DulyMakePaymentDate(workItem, actionId);
        // RA-723: who recorded the payment date, only when a caseworker entered it. A card payment's date came from
        // GOV.UK Pay, so the caseworker who duly made it did not record it.
        var paymentEntered = paymentDate is not null && CardPaymentDetails.Read(workItem.Payload) is null;
        var change = new OperatorJourneyStatusChange(
            workItemId,
            correlationId,
            fromStateId,
            workItem.StateId,
            ResolveStateDisplayName(workItem, workItem.StateId),
            actionId,
            ResolveActionDisplayName(workItem, actionId),
            workItem.LastModifiedAt,
            PaymentDate: paymentDate,
            PaymentRecordedById: paymentEntered ? user.FindFirstValue("user:id") : null,
            PaymentRecordedByName: paymentEntered ? user.FindFirstValue("user:name") : null);

        // RA-519 follow-up: snapshot the allow-listed propagated headers
        // (tracing/correlation ids only) while still inside the request's
        // AsyncLocal context, so the queued job can restore them for itself —
        // see the class doc comment above.
        var propagatedHeaders = headerPropagationValues.Headers;

        var pushContext = new StatusPushContext(change, propagatedHeaders, user);

        try
        {
            await backgroundTaskQueue.QueueAsync(
                (scopedServices, ct) => RunQueuedPushAsync(scopedServices, pushContext, ct),
                cancellationToken);
        }
        catch (Exception ex)
        {
            // Hooks must never throw — a failure to even enqueue the push
            // must not unwind the already-persisted transition.
            logger.LogError(
                ex, "Unexpected failure queueing status-changed push for work item {WorkItemId} (correlation {CorrelationId}).",
                workItemId, correlationId);
        }
    }

    /// <summary>
    /// The deferred job itself — runs long after <see cref="OnActionAppliedAsync"/>
    /// (and the request it was called from) has returned, on
    /// <see cref="QueuedHostedService"/>'s own loop. Must uphold the same
    /// never-throws contract independently: a bad push must not take the
    /// background worker down or leave a "queued" job silently unaccounted
    /// for.
    /// </summary>
    private async Task RunQueuedPushAsync(
        IServiceProvider scopedServices,
        StatusPushContext context,
        CancellationToken ct)
    {
        try
        {
            // Restore the captured headers into this job's own AsyncLocal
            // context before the adapter builds its outbound request —
            // otherwise HeaderPropagationMessageHandler throws, since
            // nothing populates this AsyncLocal outside an HTTP request.
            // HeaderPropagationValues is a DI singleton, so resolving it
            // here (rather than closing over the constructor-injected
            // instance) isn't required for correctness, but keeps this
            // job's DI usage consistent with the adapter/appender below.
            scopedServices.GetRequiredService<HeaderPropagationValues>().Headers =
                context.PropagatedHeaders ?? new Dictionary<string, StringValues>();

            var adapter = scopedServices.GetRequiredService<IOperatorBackendPushAdapter>();
            var appender = scopedServices.GetRequiredService<IWorkItemAuditAppender>();

            // RA-495: the type's own push target. Checked non-null before
            // anything was queued.
            var change = context.Change;
            var result = await operatorJourneyPush!.PushStatusChangedAsync(adapter, change, ct);

            // actionDisplayName/toStateDisplayName are included here (not
            // just on the wire push) because management-fe's audit-log
            // projection (statusPushDetailRows / summariseAuditEntry) reads
            // details.actionDisplayName / details.toStateDisplayName,
            // falling back to the raw ids only when absent — the canonical
            // action-entry key set documented in docs/work-items.md.
            var details = new Dictionary<string, string?>
            {
                ["actionId"] = change.ActionId,
                ["actionDisplayName"] = change.ActionDisplayName,
                ["fromStateId"] = change.FromStateId,
                ["toStateId"] = change.ToStateId,
                ["toStateDisplayName"] = change.ToStateDisplayName,
                ["correlationId"] = change.CorrelationId.ToString(),
            };

            await RecordPushOutcomeAsync(
                result, appender, change.WorkItemId, change.CorrelationId, details, context.User, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex, "Unexpected failure pushing status-changed for work item {WorkItemId} (correlation {CorrelationId}).",
                context.Change.WorkItemId, context.Change.CorrelationId);
        }
    }

    /// <summary>
    /// RA-519 follow-up: the deferred job's own inputs, bundled so the
    /// closure handed to <see cref="IBackgroundTaskQueue.QueueAsync"/> and
    /// <see cref="RunQueuedPushAsync"/> take a single value instead of the
    /// separate plain-value parameters <see cref="OnActionAppliedAsync"/>
    /// captures (Sonar's parameter-count gate). The push payload is carried as
    /// the <see cref="OperatorJourneyStatusChange"/> itself, built while still
    /// inside the request, so it is not restated field by field here.
    /// </summary>
    private sealed record StatusPushContext(
        OperatorJourneyStatusChange Change,
        IDictionary<string, StringValues>? PropagatedHeaders,
        ClaimsPrincipal User);

    /// <summary>
    /// Records the <c>status-push-sent</c> / <c>status-push-skipped</c> /
    /// <c>status-push-failed</c> audit entry for the outcome of the deferred
    /// push, mirroring <c>ReAccreditationQueryPushHook</c>'s own
    /// pattern — see the class doc comment for why the skipped/failed
    /// outcomes are kept distinct.
    /// </summary>
    private async Task RecordPushOutcomeAsync(
        OperatorBackendPushResult result,
        IWorkItemAuditAppender appender,
        Guid workItemId,
        Guid correlationId,
        Dictionary<string, string?> details,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        if (result.IsSuccess)
        {
            var appended = await appender.AppendAsync(
                workItemId, "status-push-sent", "Status sent to the Registration & Accreditation service", details, user, ct);
            if (!appended)
            {
                logger.LogWarning(
                    "status-push-sent audit entry could not be persisted for work item {WorkItemId} (correlation {CorrelationId}).",
                    workItemId, correlationId);
            }
        }
        else if (result.IsSkipped)
        {
            // Deliberately disabled (OperatorBackendApi:Enabled=false) — not
            // an error, so logged at Debug and audited under a distinct
            // outcome that must never alert (MBE-F5).
            details["reason"] = result.ErrorMessage;
            logger.LogDebug(
                "Status push skipped for work item {WorkItemId} (correlation {CorrelationId}): {Reason}",
                workItemId, correlationId, result.ErrorMessage);
            var appended = await appender.AppendAsync(
                workItemId, "status-push-skipped", "Status not sent to the Registration & Accreditation service (disabled)", details, user, ct);
            if (!appended)
            {
                logger.LogWarning(
                    "status-push-skipped audit entry could not be persisted for work item {WorkItemId} (correlation {CorrelationId}).",
                    workItemId, correlationId);
            }
        }
        else
        {
            details["errorMessage"] = result.ErrorMessage;
            logger.LogError(
                "Push of status-changed for work item {WorkItemId} (correlation {CorrelationId}) failed: {ErrorMessage}",
                workItemId, correlationId, result.ErrorMessage);
            var appended = await appender.AppendAsync(
                workItemId, "status-push-failed", "Status failed to send to the Registration & Accreditation service", details, user, ct);
            if (!appended)
            {
                logger.LogWarning(
                    "status-push-failed audit entry could not be persisted for work item {WorkItemId} (correlation {CorrelationId}).",
                    workItemId, correlationId);
            }
        }
    }

    public Task OnAssignmentChangedAsync(
        WorkItem workItem, WorkItemAssignmentChange change, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    /// Every action id whose declared transition <em>moves</em> a work item
    /// onto one of <see cref="s_excludedTargetStateIds"/> — <c>queried</c>,
    /// <c>withdrawn</c>, a pending-contact state or (RA-527 follow-up)
    /// <c>assessment-started</c> — i.e. the query-during-*,
    /// withdraw/withdraw-during-* and make-determination-* families and
    /// <c>start-assessment</c>, without restating their literal ids here.
    /// Computed once from a fresh
    /// the type's transitions, the same source of truth
    /// the engine itself validates transitions against.
    ///
    /// RA-351: self-loops are deliberately not excluded. The new
    /// <c>sla-extend</c> transition on <c>queried</c> (queried → queried)
    /// lands on <c>queried</c> but does not <em>move</em> the item there — it
    /// is an in-place SLA extension, the same kind of status change the
    /// assessment-in-progress <c>sla-extend</c> self-loop pushes. Without the
    /// self-loop guard, sharing the <c>sla-extend</c> action id across both
    /// self-loops would wrongly exclude the whole action from status pushes.
    /// (RA-527 follow-up: the third <c>sla-extend</c>, from
    /// <c>assessment-started</c>, moves onto <c>assessment-in-progress</c>,
    /// so it is not excluded either and the operator is pushed Updated.)
    /// </summary>
    private static HashSet<string> BuildExcludedActionIds(IWorkItemType type, bool pushesQueryResponses = true)
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var transition in type.Transitions)
        {
            if (string.Equals(
                    transition.FromStateId,
                    transition.ToStateId,
                    StringComparison.OrdinalIgnoreCase))
            {
                // Self-loop: an in-place action, not a move onto an excluded state.
                continue;
            }

            // Each excluded target's reason is on s_excludedTargetStateIds.
            if (s_excludedTargetStateIds.Contains(transition.ToStateId))
            {
                excluded.Add(transition.ActionId);
            }
        }

        // epr-p86e / RA-410: the decision actions are excluded here so this
        // post-action hook never pushes for them. RA-527: the operator-journey
        // push for a final outcome is owned by
        // StandardConfirmContactService (step 2, confirm-contact-approved
        // / confirm-contact-rejected), which fires it exactly ONCE as a
        // pre-commit gate, before anything is persisted. Left in, this hook
        // would push again after the committed transition — the double-push
        // (submit-for-decision + approve/reject) that once stranded
        // applications in 'awaiting-decision' when the operator journey was
        // unreachable.

        // RA-698: a type whose operator journey is the source of the query
        // response (add-ORS) already holds the Updated status it just sent, so
        // the resume-during-* move is not echoed back to it.
        if (!pushesQueryResponses)
        {
            foreach (
                var transition in type.Transitions.Where(t =>
                    t.ActionId.StartsWith("resume-during-", StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                excluded.Add(transition.ActionId);
            }
        }

        excluded.UnionWith(s_decisionActionIds);
        return excluded;
    }

    /// <summary>
    /// Resolves the human-readable label for <paramref name="stateId"/> from
    /// the work item's frozen template snapshot (preferred, so historical
    /// items keep rendering as they did when assessed) or the live registered
    /// type as a fallback, resolved as the engine resolves it
    /// (<see cref="WorkItemEngineRules.ResolveTemplate"/>). Falls back to the
    /// raw state id itself if neither knows it (or there is no template),
    /// rather than throwing — this hook must never unwind the transition it
    /// is reporting on.
    /// </summary>
    private string ResolveStateDisplayName(WorkItem workItem, string stateId)
    {
        var template = WorkItemEngineRules.ResolveTemplate(workItem, registry);
        var displayName = template?.States.FirstOrDefault(
            state => string.Equals(state.Id, stateId, StringComparison.OrdinalIgnoreCase))?.DisplayName;
        return displayName ?? stateId;
    }

    /// <summary>
    /// Resolves the human-readable label for <paramref name="actionId"/> from
    /// the <c>action-applied</c> audit entry the caller (the generic engine,
    /// <c>ReAccreditationApprovalService</c>, or
    /// <c>ReAccreditationDulyMadeHook</c>) always appends immediately
    /// before invoking post-action hooks. Preferred over a template
    /// transition lookup because an action may be applied outside the
    /// generic engine, and its own entry is the label it was applied under. Falls back to the raw action id if no matching entry is
    /// found.
    /// </summary>
    private static string ResolveActionDisplayName(WorkItem workItem, string actionId)
    {
        for (var i = workItem.AuditLog.Count - 1; i >= 0; i--)
        {
            var entry = workItem.AuditLog[i];
            if (!string.Equals(entry.Action, "action-applied", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.Details.TryGetValue("actionId", out var entryActionId)
                && string.Equals(entryActionId, actionId, StringComparison.OrdinalIgnoreCase)
                && entry.Details.TryGetValue("actionDisplayName", out var displayName)
                && !string.IsNullOrWhiteSpace(displayName))
            {
                return displayName!;
            }
        }

        return actionId;
    }

    // RA-723: a duly make tells the operator backend the payment date it recorded, so a payment the operator
    // backend never saw (a bank transfer) is recorded there too.
    private static DateOnly? DulyMakePaymentDate(WorkItem workItem, string actionId)
    {
        // RA-884: and a duly make whilst queried.
        if (
            !string.Equals(actionId, StandardDulyMakingService.ActionId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(actionId, StandardWorkflow.DulyMakeWhilstQueriedActionId, StringComparison.OrdinalIgnoreCase)
        )
            return null;
        var value = workItem.Payload?.GetValue(IStandardDulyMakingRules.PaymentDateField, BsonNull.Value);
        return value is { IsString: true }
            && DateOnly.TryParseExact(value.AsString, StandardDulyMakingValidator.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
    }
}
