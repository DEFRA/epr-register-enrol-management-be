using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-884: brings the frozen snapshot of every new ORS work item onto the v2 rules (duly make whilst
/// queried and the query close for a determination declared); see
/// <see cref="StandardQueryDeterminationSnapshotMigrationBase"/>.
/// </summary>
internal sealed class AddNewOverseasSiteQueryDeterminationSnapshotMigration(ILogger<AddNewOverseasSiteQueryDeterminationSnapshotMigration> logger)
    : StandardQueryDeterminationSnapshotMigrationBase(AddNewOverseasSiteType.Id, "v2", logger)
{
    public override string Name =>
        "AddNewOverseasSite: duly make whilst queried and query close for a determination in snapshot (v1 → v2)";
}
