using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;

namespace EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;

/// <summary>
/// RA-698: brings the frozen snapshot of every add-ORS work item onto the v3 rules and sets
/// <c>TemplateVersion</c> to <c>v3</c> (the query, resume and continue-review transitions present and
/// <c>CallerInvocable: false</c>, the withdraw* ones too). RA-856: the logic is
/// <see cref="OverseasSiteQuerySnapshotMigrationBase"/>, shared with the ORS update's.
/// </summary>
internal sealed class AddOverseasSiteQuerySnapshotMigration(ILogger<AddOverseasSiteQuerySnapshotMigration> logger)
    : OverseasSiteQuerySnapshotMigrationBase(AddOverseasSiteType.Id, "v3", logger)
{
    public override string Name =>
        "AddOverseasSite: query, resume and continue-review transitions bespoke-only in snapshot (v2 → v3)";
}
