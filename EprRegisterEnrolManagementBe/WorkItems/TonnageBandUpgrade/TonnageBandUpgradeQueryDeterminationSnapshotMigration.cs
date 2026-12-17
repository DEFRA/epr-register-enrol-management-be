using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-884: brings the frozen snapshot of every tonnage band upgrade work item onto the v2 rules (duly make whilst
/// queried and the query close for a determination declared); see
/// <see cref="StandardQueryDeterminationSnapshotMigrationBase"/>.
/// </summary>
internal sealed class TonnageBandUpgradeQueryDeterminationSnapshotMigration(ILogger<TonnageBandUpgradeQueryDeterminationSnapshotMigration> logger)
    : StandardQueryDeterminationSnapshotMigrationBase(TonnageBandUpgradeType.Id, "v2", logger)
{
    public override string Name =>
        "TonnageBandUpgrade: duly make whilst queried and query close for a determination in snapshot (v1 → v2)";
}
