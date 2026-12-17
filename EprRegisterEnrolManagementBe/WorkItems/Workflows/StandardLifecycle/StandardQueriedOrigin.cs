using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-884: where a <c>queried</c> work item stands in its lifecycle: the stage
/// the open query was raised from, as later moved on by a duly make whilst
/// queried. The <c>queried</c> counterpart of <see cref="StandardUpdatedOrigin"/>,
/// and derived the same way, from the item's own audit history.
///
/// Its callers must agree, so they all read it here:
/// <list type="bullet">
///   <item>the origin state resolvers, which report it on the wire as
///   <c>originStateId</c> so the frontend offers Duly make (origin
///   <c>submitted</c>) or Make determination (any later origin);</item>
///   <item>duly making, which accepts a queried item only while its origin is
///   <c>submitted</c>;</item>
///   <item>the decision, which accepts a queried item only once its origin is
///   past duly making, and whose write closes the query
///   (<see cref="CloseForDetermination"/>);</item>
///   <item>the resume services, which answer the query from where it now
///   stands (<see cref="EffectiveQueryActionId"/>).</item>
/// </list>
/// </summary>
internal static class StandardQueriedOrigin
{
    private const string ActionApplied = "action-applied";
    private const string SubmittedStateId = "submitted";
    private const string DulyMadeStateId = "duly-made";
    private const string QueryDuringDulyMakingActionId = "query-during-duly-making";
    private const string QueryDuringDulyMadeActionId = "query-during-duly-made";
    private const string ActionIdKey = "actionId";
    private const string FromStateIdKey = "fromStateId";

    /// <summary>
    /// The state the open query was raised from, or <c>duly-made</c> once the
    /// item has been duly made whilst queried; <c>null</c> when the item is not
    /// <c>queried</c> or its history names no move onto <c>queried</c>.
    /// </summary>
    public static string? ResolveOriginStateId(WorkItem workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        if (!Is(workItem.StateId, StandardQueryActions.QueriedStateId))
        {
            return null;
        }

        // The latest real move onto 'queried'. Self-loops (sla-extend and the
        // duly make whilst queried) stay on it and are skipped.
        var queryMove = workItem
            .AuditLog.Where(e =>
                Is(e.Action, ActionApplied)
                && Is(e.Details.GetValueOrDefault("toStateId"), StandardQueryActions.QueriedStateId)
                && !Is(e.Details.GetValueOrDefault(FromStateIdKey), StandardQueryActions.QueriedStateId)
                && e.Details.GetValueOrDefault(FromStateIdKey) is not null
            )
            .OrderByDescending(e => e.CreatedAt)
            .FirstOrDefault();
        if (queryMove is null)
        {
            return null;
        }

        return WasDulyMadeWhilstQueried(workItem, queryMove.CreatedAt)
            ? DulyMadeStateId
            : queryMove.Details[FromStateIdKey];
    }

    /// <summary>
    /// What a Standard type's origin state resolver reports: for a
    /// <c>queried</c> item, the stage its open query was raised from
    /// (<see cref="ResolveOriginStateId"/>); for one in the <c>updated</c>
    /// waypoint, the stage it returns to
    /// (<see cref="StandardUpdatedOrigin.ResolveOriginatingStateId"/>);
    /// otherwise, or when that cannot be derived, <c>null</c>, so the engine
    /// falls back to the item's own state.
    /// </summary>
    public static string? ResolveReportedOriginStateId(WorkItem workItem, IWorkItemTemplate template)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        ArgumentNullException.ThrowIfNull(template);
        if (Is(workItem.StateId, StandardQueryActions.QueriedStateId))
        {
            return ResolveOriginStateId(workItem);
        }

        return Is(workItem.StateId, StandardUpdatedOrigin.StateId)
            ? StandardUpdatedOrigin.ResolveOriginatingStateId(workItem, template)
            : null;
    }

    /// <summary>
    /// Whether a queried item whose origin is <paramref name="originStateId"/>
    /// may be determined: it has been duly made (any origin after
    /// <c>submitted</c>).
    /// </summary>
    public static bool IsPastDulyMaking(string? originStateId) =>
        originStateId is not null && !Is(originStateId, SubmittedStateId);

    /// <summary>
    /// The query action <paramref name="queryEntry"/> (the item's latest
    /// <c>application-queried</c> entry) records, read as the query now
    /// stands: a query raised during duly making on an item duly made since is
    /// answered as one raised after duly making, so the response resumes via
    /// <c>resume-during-duly-made</c> and lands in assessment.
    /// </summary>
    public static string? EffectiveQueryActionId(WorkItem workItem, WorkItemAuditEntry? queryEntry)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        var queryActionId = queryEntry?.Details.GetValueOrDefault(ActionIdKey);
        return Is(queryActionId, QueryDuringDulyMakingActionId) && WasDulyMadeWhilstQueried(workItem, queryEntry!.CreatedAt)
            ? QueryDuringDulyMadeActionId
            : queryActionId;
    }

    /// <summary>
    /// RA-884 AC05: the refusal of a determination on a queried item that has
    /// not been duly made (its query was raised before duly making, and it has
    /// not been duly made since); null once it has.
    /// </summary>
    public static WorkItemActionResult? RefuseUnlessDulyMade(WorkItem workItem)
    {
        var originStateId = ResolveOriginStateId(workItem);
        return IsPastDulyMaking(originStateId)
            ? null
            : WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidTransition,
                $"Work item {workItem.Id} is queried but has not been duly made "
                    + $"(queried from '{originStateId ?? "(unknown)"}'), so no decision can be recorded until it is."
            );
    }

    /// <summary>
    /// RA-884 D1: closes the open query of a <c>queried</c> item, in memory, as
    /// the first part of the determination's own write: <c>queried</c> →
    /// <c>awaiting-decision</c> with the <c>close-query-for-determination</c>
    /// <c>action-applied</c> entry. The determination's write then records the
    /// determination from <c>awaiting-decision</c> and commits both at once, so
    /// a response that reaches this service afterwards finds the query closed.
    /// No hooks run for the close: none acts on it (no email, AC09), and its
    /// push to the operator journey follows the commit
    /// (<see cref="StandardDecisionPush.DeliverQueryCloseAsync"/>).
    ///
    /// Does nothing (null) for an item that is not <c>queried</c>, including
    /// one the operator has just answered: the write's own checks then judge
    /// it. Refuses (InvalidTransition) a queried item that is not duly made,
    /// or whose rules do not declare the close.
    /// </summary>
    public static WorkItemActionResult? CloseForDetermination(
        WorkItem? workItem,
        IWorkItemRegistry registry,
        ClaimsPrincipal user,
        DateTime closedAt
    )
    {
        if (workItem is null || !Is(workItem.StateId, StandardQueryActions.QueriedStateId))
        {
            return null;
        }

        if (RefuseUnlessDulyMade(workItem) is { } notDulyMade)
        {
            return notDulyMade;
        }

        var declared =
            WorkItemEngineRules
                .ResolveTemplate(workItem, registry)
                ?.Transitions.Any(t =>
                    Is(t.ActionId, StandardWorkflow.CloseQueryForDeterminationActionId)
                    && Is(t.FromStateId, StandardQueryActions.QueriedStateId)
                ) == true;
        if (!declared)
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidTransition,
                $"Work item {workItem.Id} is on template '{workItem.TemplateVersion}', which does not declare "
                    + $"'{StandardWorkflow.CloseQueryForDeterminationActionId}'."
            );
        }

        workItem.StateId = StandardWorkflow.AwaitingDecisionStateId;
        StandardLifecycleAudit.Append(
            workItem,
            ActionApplied,
            "Action applied",
            user,
            closedAt,
            new()
            {
                [ActionIdKey] = StandardWorkflow.CloseQueryForDeterminationActionId,
                ["actionDisplayName"] = StandardWorkflow.CloseQueryForDeterminationDisplayName,
                [FromStateIdKey] = StandardQueryActions.QueriedStateId,
                ["toStateId"] = StandardWorkflow.AwaitingDecisionStateId,
            }
        );
        return null;
    }

    /// <summary>
    /// RA-884 D1: the item's <c>close-query-for-determination</c> entry when the
    /// operator journey has not yet been told of that close (no
    /// <c>status-push-sent</c> or <c>status-push-skipped</c> entry for it
    /// follows it); null when there is no close or it was delivered. Confirm
    /// contact pushes such a close before the outcome, because the operator
    /// journey refuses the outcome while its query is still open.
    ///
    /// Every push of the close carries the entry's own time as its
    /// <c>occurredAt</c>: before the outcome's, so the operator journey applies
    /// the outcome after it, and the same on a repeat, so a repeat of a close
    /// it already applied is ignored there as a duplicate.
    /// </summary>
    public static WorkItemAuditEntry? UndeliveredQueryClose(WorkItem workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        var closeIndex = workItem.AuditLog.FindLastIndex(e =>
            Is(e.Action, ActionApplied) && IsQueryClose(e)
        );
        if (closeIndex < 0)
        {
            return null;
        }

        var delivered = workItem
            .AuditLog.Skip(closeIndex + 1)
            .Any(e => (Is(e.Action, "status-push-sent") || Is(e.Action, "status-push-skipped")) && IsQueryClose(e));
        return delivered ? null : workItem.AuditLog[closeIndex];
    }

    private static bool IsQueryClose(WorkItemAuditEntry entry) =>
        Is(entry.Details.GetValueOrDefault(ActionIdKey), StandardWorkflow.CloseQueryForDeterminationActionId);

    /// <summary>
    /// Whether the move onto <c>awaiting-decision</c> that a determination is
    /// being recorded from closed an open query (<c>close-query-for-determination</c>):
    /// the determination was made whilst the query was open (RA-884 AC08).
    /// Reads the latest move onto <c>awaiting-decision</c>, so it holds both
    /// before and after the determination's own entry is appended.
    /// </summary>
    public static bool ClosedQueryForDetermination(WorkItem workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        for (var i = workItem.AuditLog.Count - 1; i >= 0; i--)
        {
            var entry = workItem.AuditLog[i];
            if (
                Is(entry.Action, ActionApplied)
                && Is(entry.Details.GetValueOrDefault("toStateId"), StandardWorkflow.AwaitingDecisionStateId)
            )
            {
                return IsQueryClose(entry);
            }
        }

        return false;
    }

    /// <summary>
    /// RA-884 AC08: adds <c>queryOpen: "true"</c> to a <c>determination-made</c>
    /// entry's <paramref name="details"/> when the determination closed an open query.
    /// </summary>
    public static void FlagQueryOpen(WorkItem workItem, Dictionary<string, string?> details)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (ClosedQueryForDetermination(workItem))
        {
            details["queryOpen"] = "true";
        }
    }

    private static bool WasDulyMadeWhilstQueried(WorkItem workItem, DateTime since) =>
        workItem.AuditLog.Any(e =>
            Is(e.Action, ActionApplied)
            && Is(e.Details.GetValueOrDefault(ActionIdKey), StandardWorkflow.DulyMakeWhilstQueriedActionId)
            && e.CreatedAt >= since
        );

    private static bool Is(string? value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}
