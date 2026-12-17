using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

namespace EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;

/// <summary>
/// RA-813: the case type for an operator's request to withdraw an overseas
/// reprocessing site (ORS) from their accreditation. Like the ORS update
/// (<c>update-overseas-site</c>) it is a never-charged in-year change sharing
/// the <c>ORS</c> reference series (see <see cref="UnchargedOrsChangeType"/>).
/// </summary>
internal sealed class WithdrawOverseasSiteType()
    : UnchargedOrsChangeType(Id, "Withdraw approved ORS", "standard-withdraw-overseas-site")
{
    public const string Id = "withdraw-overseas-site";

    /// <summary>
    /// RA-884: v2 declares the Standard workflow's duly make whilst queried and query close for a
    /// determination. A withdrawal cannot be queried, so neither is reachable; the bump keeps the
    /// version in step with the rules, and
    /// <see cref="WithdrawOverseasSiteQueryDeterminationSnapshotMigration"/> brings v1 snapshots onto them.
    /// </summary>
    public override string TemplateVersion => "v2";
}
