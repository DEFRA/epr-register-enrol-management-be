using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;

/// <summary>
/// RA-698, shared in RA-856: brings the frozen <see cref="WorkItemTemplateSnapshot"/> of every work item of a type that
/// has the ORS query (<see cref="OverseasSiteQueryServiceCollectionExtensions.AddOverseasSiteQuery"/>) onto
/// <paramref name="targetVersion"/>. Querying an item and answering the query go through bespoke services that apply the
/// <c>query-during-*</c>, <c>resume-during-*</c> and <c>continue-review-during-*</c> transitions, so each of those
/// declarations must be in the snapshot and <c>CallerInvocable: false</c>: the generic action endpoint would otherwise
/// let a caller pick a target the audit history does not support, and skip the query stamp and audit entry. Any of them a
/// snapshot lacks is added, and every <c>withdraw*</c> declaration is made non-invocable, so a snapshot from any earlier
/// version reaches the target rules in one pass whichever order a type's migrations run in.
///
/// Writes only <see cref="WorkItem.TemplateSnapshot"/> and <see cref="WorkItem.TemplateVersion"/>; it never changes the
/// state, assignee, payload, SLA clock, notes or audit log. Idempotent: an item that is on the target version with all of
/// those declarations non-invocable (or has no snapshot, which the engine resolves to the live type) is skipped. Built on
/// <see cref="WorkItemSnapshotMigrationBase"/>, so it re-reads the full document before saving and treats a concurrency
/// conflict as another instance having migrated the item.
/// </summary>
internal abstract class OverseasSiteQuerySnapshotMigrationBase(string typeId, string targetVersion, ILogger logger)
    : WorkItemSnapshotMigrationBase(typeId, logger)
{
    private const string QueryName = "Query";
    private const string ResumeName = "Resume";
    private const string ContinueReviewName = "Continue review";
    private const string Queried = "queried";
    private const string Updated = "updated";

    // Frozen as literals, like the other snapshot migrations: a later change
    // to the live type must not silently change what a migration to the target version writes.
    private static readonly IReadOnlyList<WorkItemTransition> s_queryTransitions =
    [
        new("query-during-duly-making", QueryName, "submitted", Queried, false),
        new("query-during-duly-made", QueryName, "duly-made", Queried, false),
        new("query-during-assessment", QueryName, "assessment-in-progress", Queried, false),
        new("query-during-assessment", QueryName, "assessment-started", Queried, false),
        new("query-during-decision", QueryName, "awaiting-decision", Queried, false),
        new("resume-during-duly-making", ResumeName, Queried, Updated, false),
        new("resume-during-duly-made", ResumeName, Queried, "assessment-in-progress", false),
        new("resume-during-assessment", ResumeName, Queried, Updated, false),
        new("resume-during-decision", ResumeName, Queried, Updated, false),
        new("continue-review-during-duly-making", ContinueReviewName, Updated, "submitted", false),
        new("continue-review-during-duly-made", ContinueReviewName, Updated, "duly-made", false),
        new("continue-review-during-assessment", ContinueReviewName, Updated, "assessment-in-progress", false),
        new("continue-review-during-decision", ContinueReviewName, Updated, "awaiting-decision", false),
    ];

    protected override bool NeedsMigration(WorkItem workItem) =>
        workItem.TemplateSnapshot is { } snapshot
        && (
            IsBefore(snapshot.TemplateVersion, targetVersion)
            || snapshot.Transitions.Any(IsCallerInvocableBespokeOrWithdraw)
            || s_queryTransitions.Any(t => !HasTransition(snapshot, t))
        );

    protected override void PatchSnapshot(WorkItem workItem)
    {
        var snapshot = workItem.TemplateSnapshot!;

        var transitions = snapshot
            .Transitions.Select(t => IsCallerInvocableBespokeOrWithdraw(t) ? t with { CallerInvocable = false } : t)
            .ToList();
        transitions.AddRange(s_queryTransitions.Where(t => !HasTransition(snapshot, t)));

        // RA-884: a snapshot already past the target (a later version has
        // added rules since) keeps its own version.
        var version = IsBefore(snapshot.TemplateVersion, targetVersion) ? targetVersion : snapshot.TemplateVersion;
        workItem.TemplateSnapshot = new WorkItemTemplateSnapshot
        {
            TemplateVersion = version,
            States = snapshot.States,
            Transitions = transitions,
        };
        workItem.TemplateVersion = version;
    }

    /// <summary>
    /// RA-884: whether <paramref name="version"/> ("v&lt;n&gt;") is older than
    /// <paramref name="target"/>. A later version must not be taken back to
    /// the target: the type has since moved on (RA-884 added rules at the next
    /// version). An unreadable version is treated as older, as before.
    /// </summary>
    internal static bool IsBefore(string? version, string target) =>
        !(TryReadVersion(version, out var current) && TryReadVersion(target, out var wanted) && current >= wanted);

    private static bool TryReadVersion(string? version, out int number)
    {
        number = 0;
        return version is { Length: > 1 } && (version[0] == 'v' || version[0] == 'V')
            && int.TryParse(version.AsSpan(1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number);
    }

    private static bool HasTransition(WorkItemTemplateSnapshot snapshot, WorkItemTransition expected) =>
        snapshot.Transitions.Any(t =>
            string.Equals(t.ActionId, expected.ActionId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.FromStateId, expected.FromStateId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.ToStateId, expected.ToStateId, StringComparison.OrdinalIgnoreCase)
        );

    private static bool IsCallerInvocableBespokeOrWithdraw(WorkItemTransition transition) =>
        transition.CallerInvocable
        && (
            transition.ActionId.StartsWith("query-during-", StringComparison.OrdinalIgnoreCase)
            || transition.ActionId.StartsWith("resume-during-", StringComparison.OrdinalIgnoreCase)
            || transition.ActionId.StartsWith("continue-review-during-", StringComparison.OrdinalIgnoreCase)
            || transition.ActionId.StartsWith("withdraw", StringComparison.OrdinalIgnoreCase)
        );
}
