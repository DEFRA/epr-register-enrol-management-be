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
}
