using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

namespace EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;

/// <summary>
/// RA-682: the case type for an operator's request to change the details of
/// an overseas reprocessing site (ORS) that is already on their accreditation,
/// including adding, changing and removing its interim sites. It mirrors
/// the add-ORS type (<c>add-overseas-site</c>): an in-year change sharing the
/// <c>ORS</c> code, so its work items take <c>IYC-ORS-{yyyy}-{sequence}</c>
/// references from the same series as add-ORS. Unlike add-ORS it carries no
/// charge, so a submission needs no payment reference (AC05); that, and the
/// rest it shares with the ORS withdrawal, is
/// <see cref="UnchargedOrsChangeType"/>. RA-681: its name is "Update ORS", kept in step with
/// management-fe, which labels each item "Update approved ORS" or "Update registered ORS" from its
/// site's selected flag.
/// </summary>
internal sealed class UpdateOverseasSiteType()
    : UnchargedOrsChangeType(Id, "Update ORS", "standard-update-overseas-site")
{
    public const string Id = "update-overseas-site";

    /// <summary>
    /// RA-856: v2 adds the regulator query (the query, resume and continue-review transitions wired to bespoke
    /// endpoints). The declarations are the Standard workflow's, unchanged, so the bump marks the rules and
    /// <see cref="UpdateOverseasSiteQuerySnapshotMigration"/> brings v1 snapshots onto them.
    /// </summary>
    public const string QueryTemplateVersion = "v2";

    /// <summary>RA-948: an update of an approved ORS, as management-fe labels it.</summary>
    public override string ApprovedDisplayName => "Update approved ORS";

    /// <summary>RA-948: an update of a registered ORS, as management-fe labels it.</summary>
    public override string RegisteredDisplayName => "Update registered ORS";

    /// <summary>
    /// RA-884: v3 declares the duly make whilst queried and the query close for a determination;
    /// <see cref="UpdateOverseasSiteQueryDeterminationSnapshotMigration"/> brings older snapshots onto it.
    /// </summary>
    public override string TemplateVersion => "v3";
}
