using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;

namespace EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;

/// <summary>
/// RA-856: brings the frozen snapshot of every ORS update work item onto the v2 rules and sets <c>TemplateVersion</c>
/// to <c>v2</c>, the version that adds the regulator query: the query, resume and continue-review transitions are
/// present and <c>CallerInvocable: false</c>, so an update is queried and answered only through the bespoke endpoints.
/// The logic is <see cref="OverseasSiteQuerySnapshotMigrationBase"/>, shared with add-ORS's.
/// </summary>
internal sealed class UpdateOverseasSiteQuerySnapshotMigration(ILogger<UpdateOverseasSiteQuerySnapshotMigration> logger)
    : OverseasSiteQuerySnapshotMigrationBase(UpdateOverseasSiteType.Id, UpdateOverseasSiteType.QueryTemplateVersion, logger)
{
    public override string Name =>
        "UpdateOverseasSite: query, resume and continue-review transitions bespoke-only in snapshot (v1 → v2)";
}
