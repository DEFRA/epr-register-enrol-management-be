using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;

/// <summary>
/// RA-884: brings the frozen snapshot of every add-ORS work item onto the v4 rules (duly make whilst
/// queried and the query close for a determination declared); see
/// <see cref="StandardQueryDeterminationSnapshotMigrationBase"/>.
/// </summary>
internal sealed class AddOverseasSiteQueryDeterminationSnapshotMigration(ILogger<AddOverseasSiteQueryDeterminationSnapshotMigration> logger)
    : StandardQueryDeterminationSnapshotMigrationBase(AddOverseasSiteType.Id, "v4", logger)
{
    public override string Name =>
        "AddOverseasSite: duly make whilst queried and query close for a determination in snapshot (v3 → v4)";
}
