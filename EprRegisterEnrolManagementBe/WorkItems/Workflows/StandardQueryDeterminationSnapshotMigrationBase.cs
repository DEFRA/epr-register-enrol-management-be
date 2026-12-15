using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows;

/// <summary>
/// RA-884: brings the frozen <see cref="WorkItemTemplateSnapshot"/> of every
/// work item of a Standard-workflow type onto <paramref name="targetVersion"/>,
/// the version that declares a duly make whilst queried
/// (<c>duly-make-during-query</c>, <c>queried</c> → <c>queried</c>) and the
/// query close a determination takes (<c>close-query-for-determination</c>,
/// <c>queried</c> → <c>awaiting-decision</c>), both <c>CallerInvocable: false</c>.
/// The duly making and decision services check the item's own snapshot, so an
/// item submitted before the bump could not otherwise be duly made or
/// determined whilst queried.
///
/// Adds whichever of the two a snapshot lacks and sets the version, unless
/// the snapshot is already past it; writes only
/// <see cref="WorkItem.TemplateSnapshot"/> and
/// <see cref="WorkItem.TemplateVersion"/>, never the state, assignee, payload,
/// SLA clock, notes or audit log. Idempotent: a snapshot that declares both
/// (or an item with no snapshot, which the engine resolves to the live type)
/// is skipped. Registered after each type's other snapshot migrations, so it
/// sets the final version.
/// </summary>
internal abstract class StandardQueryDeterminationSnapshotMigrationBase(
    string typeId,
    string targetVersion,
    ILogger logger
) : WorkItemSnapshotMigrationBase(typeId, logger)
{
    // Frozen as literals, like the other snapshot migrations: a later change
    // to the live workflow must not silently change what this migration writes.
    private static readonly IReadOnlyList<WorkItemTransition> s_transitions =
    [
        new("duly-make-during-query", "Duly make", "queried", "queried", CallerInvocable: false),
        new(
            "close-query-for-determination",
            "Query closed by determination",
            "queried",
            "awaiting-decision",
            CallerInvocable: false
        ),
    ];

    protected override bool NeedsMigration(WorkItem workItem) =>
        workItem.TemplateSnapshot is { } snapshot && s_transitions.Any(t => !Declares(snapshot, t));

    protected override void PatchSnapshot(WorkItem workItem)
    {
        var snapshot = workItem.TemplateSnapshot!;

        // A snapshot already past the target (a later version has added rules
        // since) keeps its own version.
        var version = WorkItemTemplateVersion.Migrated(snapshot.TemplateVersion, targetVersion);
        workItem.TemplateSnapshot = new WorkItemTemplateSnapshot
        {
            TemplateVersion = version,
            States = snapshot.States,
            Transitions = [.. snapshot.Transitions, .. s_transitions.Where(t => !Declares(snapshot, t))],
        };
        workItem.TemplateVersion = version;
    }

    private static bool Declares(WorkItemTemplateSnapshot snapshot, WorkItemTransition expected) =>
        snapshot.Transitions.Any(t =>
            string.Equals(t.ActionId, expected.ActionId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.FromStateId, expected.FromStateId, StringComparison.OrdinalIgnoreCase)
        );
}
