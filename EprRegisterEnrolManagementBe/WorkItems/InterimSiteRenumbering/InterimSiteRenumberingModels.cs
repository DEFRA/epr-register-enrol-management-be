namespace EprRegisterEnrolManagementBe.WorkItems.InterimSiteRenumbering;

/// <summary>
/// RA-872: the body of <c>PUT /work-items/interim-site-numbers</c>. When the domain model migration renumbers an
/// interim site in Reg-Accred (for example <c>SN-0101</c> becomes <c>003</c>), the operator backend sends, for every
/// work item holding that site, the site's id and its number before and after, so Case Management shows the number
/// Reg-Accred holds.
/// </summary>
/// <param name="Reason">Why the numbers changed, shown in the audit entry. At most 500 characters.</param>
/// <param name="Source">Where the change came from, shown in the audit entry (for example "Domain model migration").</param>
/// <param name="WorkItems">The work items to renumber. Each is listed once.</param>
/// <param name="RequestId">The operator backend's id for this renumbering. Optional; recorded in the audit entry.</param>
public sealed record InterimSiteRenumberingRequest(
    string? Reason,
    string? Source,
    IReadOnlyList<InterimSiteRenumberingWorkItem>? WorkItems,
    string? RequestId = null
);

/// <param name="WorkItemId">The Case Management work item id the operator backend holds.</param>
/// <param name="Sites">The interim sites to renumber on it. Each site id is listed once.</param>
public sealed record InterimSiteRenumberingWorkItem(Guid WorkItemId, IReadOnlyList<InterimSiteRenumberingSite>? Sites);

/// <param name="SiteId">
/// The interim site's id as the work item stores it (<c>interimSite.siteId</c> or <c>interimSites[].siteId</c>), as a
/// string. Interim site ids are only unique within one application, so a site is only ever looked for on the work
/// items the request names.
/// </param>
/// <param name="FromSiteNumber">The number the site holds now, as held (compared ignoring case).</param>
/// <param name="ToSiteNumber">The number it should hold.</param>
public sealed record InterimSiteRenumberingSite(string? SiteId, string? FromSiteNumber, string? ToSiteNumber);

/// <summary>The outcome for each work item in the request, in request order.</summary>
public sealed record InterimSiteRenumberingResponse(IReadOnlyList<InterimSiteRenumberingOutcome> WorkItems);

/// <param name="WorkItemId">The work item.</param>
/// <param name="Outcome">One of the <see cref="InterimSiteRenumberingOutcomes"/> values.</param>
/// <param name="Detail">Why it was not renumbered, for <c>not-found</c> and <c>conflict</c>.</param>
public sealed record InterimSiteRenumberingOutcome(Guid WorkItemId, string Outcome, string? Detail = null)
{
    /// <summary>
    /// The requested interim sites the work item does not hold, left alone. Work items are snapshots and the backend
    /// sends an ORS's current interim sites to every item that covered it, so this is expected (a site added or removed
    /// since, or on an ORS the item never selected) and does not stop the item settling. Returned for the backend to
    /// log. Empty when every requested site is held.
    /// </summary>
    public IReadOnlyList<string> NotHeldSiteIds { get; init; } = [];
}

/// <summary>The values of <see cref="InterimSiteRenumberingOutcome.Outcome"/>.</summary>
public static class InterimSiteRenumberingOutcomes
{
    /// <summary>The work item's interim site numbers were changed and an audit entry added.</summary>
    public const string Updated = "updated";

    /// <summary>Every requested site the work item holds already held its new number; nothing was written.</summary>
    public const string Unchanged = "unchanged";

    /// <summary>The work item is closed and closed work items keep their numbers (<c>InterimSiteRenumbering:IncludeClosed</c>).</summary>
    public const string SkippedClosed = "skipped-closed";

    /// <summary>No work item has this id.</summary>
    public const string NotFound = "not-found";

    /// <summary>A site on the work item holds neither its from nor its to number, or the work item kept changing.</summary>
    public const string Conflict = "conflict";

    /// <summary>True for the outcomes that leave the work item as the request wants it.</summary>
    public static bool IsSettled(string outcome) => outcome is Updated or Unchanged or SkippedClosed;
}

/// <summary>
/// RA-872: whether closed work items are renumbered too. The team has not decided yet (see the ticket), so it is a
/// setting: <c>true</c> renumbers every work item, as Reg-Accred is the system of record; <c>false</c> leaves a work
/// item in a terminal state with the number it was decided under.
/// </summary>
public sealed class InterimSiteRenumberingOptions
{
    public const string SectionName = "InterimSiteRenumbering";

    public bool IncludeClosed { get; set; } = true;
}
