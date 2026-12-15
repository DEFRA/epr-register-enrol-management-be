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
///   past duly making;</item>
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
                && !Is(e.Details.GetValueOrDefault("fromStateId"), StandardQueryActions.QueriedStateId)
                && e.Details.GetValueOrDefault("fromStateId") is not null
            )
            .OrderByDescending(e => e.CreatedAt)
            .FirstOrDefault();
        if (queryMove is null)
        {
            return null;
        }

        return WasDulyMadeWhilstQueried(workItem, queryMove.CreatedAt)
            ? DulyMadeStateId
            : queryMove.Details["fromStateId"];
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
        var queryActionId = queryEntry?.Details.GetValueOrDefault("actionId");
        return Is(queryActionId, QueryDuringDulyMakingActionId) && WasDulyMadeWhilstQueried(workItem, queryEntry!.CreatedAt)
            ? QueryDuringDulyMadeActionId
            : queryActionId;
    }

    /// <summary>
    /// Whether the move onto <c>awaiting-decision</c> that a determination is
    /// being recorded from closed an open query (<c>close-query-for-determination</c>):
    /// the determination was made whilst the query was open (RA-884 AC08).
    /// Reads the latest move onto <c>awaiting-decision</c>, so it holds both
    /// before and after the determination's own entry is appended, and for a
    /// retry that finds the item already moved.
    /// </summary>
    public static bool ClosedQueryForDetermination(WorkItem workItem)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        for (var i = workItem.AuditLog.Count - 1; i >= 0; i--)
        {
            var entry = workItem.AuditLog[i];
            if (Is(entry.Action, ActionApplied) && Is(entry.Details.GetValueOrDefault("toStateId"), "awaiting-decision"))
            {
                return Is(entry.Details.GetValueOrDefault("actionId"), StandardWorkflow.CloseQueryForDeterminationActionId);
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
            && Is(e.Details.GetValueOrDefault("actionId"), StandardWorkflow.DulyMakeWhilstQueriedActionId)
            && e.CreatedAt >= since
        );

    private static bool Is(string? value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}
