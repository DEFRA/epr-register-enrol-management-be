using System.Globalization;
using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-495 AC6: the effective date a caseworker enters when making the
/// determination on a type that takes one
/// (<see cref="IStandardLifecycleStrategy.TakesEffectiveDate"/>: add-ORS, an ORS
/// withdrawal and (RA-854) re-accreditation, not an ORS update, whose approval takes effect from the
/// date it was determined, <see cref="OfApprovedDetermination"/>).
/// On an approval it is the date the operator's accreditation shows the site
/// as accredited from.
///
/// An approval must name it, and (RA-795) it must fall between 1 January and
/// 31 December, inclusive, of the work item's accreditation year
/// (<see cref="AccreditationYear"/>): it may be before the submission date (the
/// duly-made or query-resolved date) or in the future. A refusal is not asked for one: it records the submission date, so the
/// application history and payload carry a date on either outcome (both
/// confirmed with the product owner, 2026-11-19).
/// </summary>
internal static class StandardEffectiveDate
{
    /// <summary>The wire format, as for the payment date: <c>yyyy-MM-dd</c>.</summary>
    public const string DateFormat = "yyyy-MM-dd";

    /// <summary>The request field, and the top-level payload field it is stored on.</summary>
    public const string Field = "effectiveDate";

    public const string CodeRequired = "effective-date-required";
    public const string CodeInvalid = "effective-date-invalid";
    public const string CodeBeforeYearStart = "effective-date-before-year-start";
    public const string CodeAfterYearEnd = "effective-date-after-year-end";

    /// <summary>
    /// Parses the wire value. Absent is fine here (whether it is required
    /// depends on the type and the outcome); false only for a value that is
    /// present but not a real <c>yyyy-MM-dd</c> date.
    /// </summary>
    public static bool TryParse(string? value, out DateOnly? effectiveDate)
    {
        effectiveDate = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        // ParseExact, not TryParse: the wire format is a fixed contract, and a
        // culture-sensitive parse would read '03/04/2026' as two different days
        // depending on the server's locale.
        if (
            !DateOnly.TryParseExact(
                value.Trim(),
                DateFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed
            )
        )
        {
            return false;
        }

        effectiveDate = parsed;
        return true;
    }

    /// <summary>
    /// The date the determination stamped on the payload, or null when it
    /// stamped none (a type that takes no date) or the value is unreadable.
    /// </summary>
    public static DateOnly? ReadStamped(WorkItem workItem) =>
        workItem.Payload.TryGetValue(Field, out var value)
        && value.IsString
        && TryParse(value.AsString, out var stamped)
            ? stamped
            : null;

    /// <summary>
    /// RA-854: the date an approval's date field starts filled in with: 1 January
    /// of a later accreditation year, or today (UK) in the accreditation year
    /// itself. Null for a past or unreadable year, where no default is valid.
    /// </summary>
    public static DateOnly? DefaultFor(WorkItem workItem, DateTimeOffset now, int? fallbackYear = null)
    {
        if (!TryReadYear(workItem, fallbackYear, out var year))
        {
            return null;
        }

        var today = UkCalendar.DateOf(now.UtcDateTime);
        if (year > today.Year)
        {
            return new DateOnly(year, 1, 1);
        }

        return year == today.Year ? today : null;
    }

    /// <summary>The audit action step 1 of a determination records (<see cref="StandardDeterminationWrites"/>).</summary>
    public const string DeterminationMadeAction = "determination-made";

    /// <summary>
    /// RA-782 AC6: the UK calendar date the latest Approved determination was
    /// made, read from its <see cref="DeterminationMadeAction"/> audit entry,
    /// for a type whose approval takes effect from then rather than from an
    /// entered date. Null when no approval has been determined.
    /// </summary>
    public static DateOnly? OfApprovedDetermination(WorkItem workItem) =>
        workItem
            .AuditLog.LastOrDefault(entry =>
                entry.Action == DeterminationMadeAction
                && entry.Details.TryGetValue("outcome", out var outcome)
                && outcome == StandardWorkflow.ApprovedStateId
            )
            ?.CreatedAt is { } determinedAt
            ? UkCalendar.DateOf(determinedAt)
            : null;

    /// <summary>A refusal's effective date: the UK calendar date the request was submitted.</summary>
    public static DateOnly ForRefusal(WorkItem workItem) => UkCalendar.DateOf(workItem.SubmittedAt);

    /// <summary>
    /// An approval's rules against the work item: present, and inside its
    /// accreditation year. Null when the date may be used, otherwise the
    /// failure to hand back.
    /// </summary>
    public static WorkItemActionResult? Check(
        WorkItem workItem,
        DateOnly? effectiveDate,
        int? fallbackYear = null
    )
    {
        if (effectiveDate is not { } date)
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidEffectiveDate,
                $"An effective date is required to approve work item {workItem.Id}.",
                CodeRequired
            );
        }

        return CheckWithinAccreditationYear(workItem, date, fallbackYear);
    }

    /// <summary>
    /// The year-bound rule, on its own so any action that sets a valid-from date
    /// (the determination, and a later correction) applies the same one: the date
    /// must be 1 January to 31 December, inclusive, of the work item's
    /// accreditation year. Null when it is, otherwise the failure to hand back.
    /// An unreadable year is a server-side fault
    /// (<see cref="WorkItemActionFailureCode.AccreditationYearUnavailable"/>),
    /// never a silent accept: the year is mandatory at submission. RA-854: except
    /// that an item with no year at all takes <paramref name="fallbackYear"/>
    /// (<see cref="IStandardLifecycleStrategy.FallbackAccreditationYear"/>).
    /// </summary>
    public static WorkItemActionResult? CheckWithinAccreditationYear(
        WorkItem workItem,
        DateOnly date,
        int? fallbackYear = null
    )
    {
        if (!TryReadYear(workItem, fallbackYear, out var year))
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.AccreditationYearUnavailable,
                $"Work item {workItem.Id} has no readable payload.{AccreditationYear.Field}, "
                    + "so its valid-from date cannot be checked."
            );
        }

        if (date < new DateOnly(year, 1, 1))
        {
            return WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidEffectiveDate,
                $"Effective date {date:yyyy-MM-dd} is before 1 January {year}, the start of work item "
                    + $"{workItem.Id}'s accreditation year.",
                CodeBeforeYearStart
            );
        }

        return date > new DateOnly(year, 12, 31)
            ? WorkItemActionResult.Failure(
                WorkItemActionFailureCode.InvalidEffectiveDate,
                $"Effective date {date:yyyy-MM-dd} is after 31 December {year}, the end of work item "
                    + $"{workItem.Id}'s accreditation year.",
                CodeAfterYearEnd
            )
            : null;
    }

    // RA-854: the fallback stands in for a missing year only, never a malformed one.
    private static bool TryReadYear(WorkItem workItem, int? fallbackYear, out int year)
    {
        if (AccreditationYear.TryRead(workItem.Payload, out year))
        {
            return true;
        }

        var absent = !workItem.Payload.TryGetValue(AccreditationYear.Field, out var value) || value.IsBsonNull;
        year = fallbackYear ?? 0;
        return absent && fallbackYear is not null;
    }
}
