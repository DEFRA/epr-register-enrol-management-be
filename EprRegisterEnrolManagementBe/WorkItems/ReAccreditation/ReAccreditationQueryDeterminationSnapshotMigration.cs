using EprRegisterEnrolManagementBe.WorkItems.Workflows;

namespace EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;

/// <summary>
/// RA-884: brings the frozen snapshot of every re-accreditation work item onto the v20 rules (duly make whilst
/// queried and the query close for a determination declared); see
/// <see cref="StandardQueryDeterminationSnapshotMigrationBase"/>.
/// </summary>
internal sealed class ReAccreditationQueryDeterminationSnapshotMigration(ILogger<ReAccreditationQueryDeterminationSnapshotMigration> logger)
    : StandardQueryDeterminationSnapshotMigrationBase(ReAccreditationType.Id, "v20", logger)
{
    public override string Name =>
        "ReAccreditation: duly make whilst queried and query close for a determination in snapshot (v19 → v20)";
}
