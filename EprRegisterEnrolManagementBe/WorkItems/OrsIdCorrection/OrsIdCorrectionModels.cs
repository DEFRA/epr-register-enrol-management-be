namespace EprRegisterEnrolManagementBe.WorkItems.OrsIdCorrection;

/// <summary>
/// RA-867: the body of <c>PUT /work-items/ors-ids</c>. The operator backend sends, for every
/// work item holding an ORS whose ID Reg-Accred is correcting, each site's ID before
/// (<see cref="OrsIdCorrectionSite.FromOrsId"/>) and after (<see cref="OrsIdCorrectionSite.ToOrsId"/>).
/// </summary>
/// <param name="Reason">Why the IDs are being corrected, shown in the audit entry. At most 500 characters.</param>
/// <param name="Source">Where the correction came from, shown in the audit entry (for example "Re/Ex admin").</param>
/// <param name="WorkItems">The work items to correct. Each is listed once.</param>
public sealed record OrsIdCorrectionRequest(
    string? Reason,
    string? Source,
    IReadOnlyList<OrsIdCorrectionWorkItem>? WorkItems
);

/// <param name="WorkItemId">The Case Management work item id the operator backend holds.</param>
/// <param name="Sites">The sites to correct on it. Each is listed once.</param>
public sealed record OrsIdCorrectionWorkItem(Guid WorkItemId, IReadOnlyList<OrsIdCorrectionSite>? Sites);

/// <param name="SiteId">
/// The site's id as this work item stores it, as a string: <c>payload.overseasSites.sites[].siteId</c>
/// on a re-accreditation item, <c>payload.site.siteId</c> on an in-year site item.
/// </param>
/// <param name="FromOrsId">The ORS ID the site holds now, exactly as held.</param>
/// <param name="ToOrsId">The ORS ID it should hold: <c>001</c> to <c>999</c>.</param>
public sealed record OrsIdCorrectionSite(string? SiteId, string? FromOrsId, string? ToOrsId);

/// <summary>The outcome for each work item in the request, in request order.</summary>
public sealed record OrsIdCorrectionResponse(IReadOnlyList<OrsIdCorrectionOutcome> WorkItems);

/// <param name="WorkItemId">The work item.</param>
/// <param name="Outcome">One of the <see cref="OrsIdCorrectionOutcomes"/> values.</param>
/// <param name="Detail">Why it was not applied, for <c>not-found</c> and <c>conflict</c>.</param>
public sealed record OrsIdCorrectionOutcome(Guid WorkItemId, string Outcome, string? Detail = null);

/// <summary>The values of <see cref="OrsIdCorrectionOutcome.Outcome"/>.</summary>
public static class OrsIdCorrectionOutcomes
{
    /// <summary>The work item's IDs were changed and an audit entry added.</summary>
    public const string Updated = "updated";

    /// <summary>Every site already held its <c>toOrsId</c>; nothing was written.</summary>
    public const string Unchanged = "unchanged";

    /// <summary>No work item has this id.</summary>
    public const string NotFound = "not-found";

    /// <summary>A site is not on the work item, or holds neither its from nor its to ID.</summary>
    public const string Conflict = "conflict";

    /// <summary>Nothing wrong with this work item, but the batch was refused because of another.</summary>
    public const string NotApplied = "not-applied";
}
