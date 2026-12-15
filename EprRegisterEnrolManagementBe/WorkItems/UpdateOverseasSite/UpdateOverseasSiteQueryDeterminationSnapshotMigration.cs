using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;

/// <summary>
/// RA-884: brings the frozen snapshot of every ORS update work item onto the v3 rules (duly make whilst
/// queried and the query close for a determination declared); see
/// <see cref="StandardQueryDeterminationSnapshotMigrationBase"/>.
/// </summary>
internal sealed class UpdateOverseasSiteQueryDeterminationSnapshotMigration(ILogger<UpdateOverseasSiteQueryDeterminationSnapshotMigration> logger)
    : StandardQueryDeterminationSnapshotMigrationBase(UpdateOverseasSiteType.Id, "v3", logger)
{
    public override string Name =>
        "UpdateOverseasSite: duly make whilst queried and query close for a determination in snapshot (v2 → v3)";
}
