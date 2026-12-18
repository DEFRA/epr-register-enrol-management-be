using System.Globalization;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

namespace EprRegisterEnrolManagementBe.WorkItems.InYearChanges;

/// <summary>
/// RA-658: the valid-from and valid-to dates an in-year change's approval email
/// shows. Each approval stamps one date, the effective date, and what it means
/// depends on the type (<see cref="StandardEffectiveDate"/>): the date an added,
/// new or updated ORS is valid from, or the last day a withdrawn ORS is
/// accredited.
///
/// An added, new or updated ORS stores no end date, so the email shows the end
/// of its accreditation year (31 December), as a tonnage band upgrade ends.
/// This is only what the email says: nothing writes that date to a record.
/// A withdrawal has no valid-from date.
/// </summary>
internal static class InYearValidity
{
    private static readonly CultureInfo s_ukCulture = CultureInfo.GetCultureInfo("en-GB");

    /// <summary>
    /// <paramref name="strategy"/> supplies the date a type sets without an
    /// entered one (a new or updated ORS), for an approval that stamped none.
    /// </summary>
    public static (string ValidFrom, string ValidTo) Of(
        WorkItem workItem,
        InYearNotificationPayload payload,
        IStandardLifecycleStrategy? strategy,
        DateTimeOffset now
    )
    {
        var effective =
            StandardEffectiveDate.ReadStamped(workItem)
            ?? strategy?.AutomaticEffectiveDate(workItem, StandardDecisionOutcome.Approved, now);

        if (string.Equals(workItem.TypeId, WithdrawOverseasSiteType.Id, StringComparison.OrdinalIgnoreCase))
        {
            return (string.Empty, Format(effective));
        }

        DateOnly? accreditationEnd = payload.AccreditationYear is >= 1 and <= 9999
            ? new DateOnly(payload.AccreditationYear.Value, 12, 31)
            : null;
        return (Format(effective), Format(accreditationEnd));
    }

    /// <summary>"1 January 2026", the operator-facing form, or empty for no date.</summary>
    public static string Format(DateOnly? date) =>
        date is { } value ? value.ToString("d MMMM yyyy", s_ukCulture) : string.Empty;

    public static string Format(DateTime? date) =>
        date is { } value ? Format(DateOnly.FromDateTime(value)) : string.Empty;
}
