using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;

/// <summary>
/// RA-884: brings the frozen snapshot of every ORS withdrawal work item onto the v2 rules (duly make whilst
/// queried and the query close for a determination declared); see
/// <see cref="StandardQueryDeterminationSnapshotMigrationBase"/>.
/// </summary>
internal sealed class WithdrawOverseasSiteQueryDeterminationSnapshotMigration(ILogger<WithdrawOverseasSiteQueryDeterminationSnapshotMigration> logger)
    : StandardQueryDeterminationSnapshotMigrationBase(WithdrawOverseasSiteType.Id, "v2", logger)
{
    public override string Name =>
        "WithdrawOverseasSite: duly make whilst queried and query close for a determination in snapshot (v1 → v2)";
}
