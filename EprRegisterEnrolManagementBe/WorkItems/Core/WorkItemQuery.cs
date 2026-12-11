namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// Filter, search and pagination parameters accepted by
/// <see cref="IWorkItemPersistence.QueryAsync"/>.
/// </summary>
/// <param name="TypeIds">
/// Restrict to items whose <see cref="WorkItem.TypeId"/> is in this set.
/// Empty/null means "any type".
/// </param>
/// <param name="StateIds">
/// Restrict to items whose <see cref="WorkItem.StateId"/> is in this set.
/// Empty/null means "any state".
/// </param>
/// <param name="Search">
/// Free-text needle. Matched case-insensitively against <see cref="WorkItem.Id"/>
/// (full or prefix) and <see cref="WorkItem.SubmittedBy"/>. Whitespace-only
/// values are ignored.
/// </param>
/// <param name="AssigneeId">
/// Restrict to items assigned to this user id. Empty/null means "any
/// assignee". Mutually combinable with <paramref name="UnassignedOnly"/>:
/// supplying both narrows to the union (assigned to id OR unassigned),
/// which is the natural shape for a "show me my work and anything still up
/// for grabs" view.
/// </param>
/// <param name="UnassignedOnly">
/// When <c>true</c>, restricts to items that have no assignee. Combined with
/// <paramref name="AssigneeId"/> as described above.
/// </param>
/// <param name="Page">1-based page number. Coerced to a minimum of 1.</param>
/// <param name="PageSize">Page size. Coerced into [<see cref="MinPageSize"/>, <see cref="MaxPageSize"/>].</param>
/// <param name="SubmittedBy">
/// Restrict to items submitted by this caller id. Caller-supplied via
/// <c>?submittedBy=...</c>; RBAC (who is allowed to ask for whose items)
/// is enforced by the frontend, not this filter — the backend applies
/// whatever scope the request asks for. Empty/null means "any submitter".
/// </param>
/// <param name="Nations">
/// Restrict to items whose <c>payload.nation</c> is in this set.
/// Empty/null means "any nation". Values are the string names of the
/// <see cref="EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models.Nation"/>
/// enum members (e.g. <c>England</c>, <c>NorthernIreland</c>).
/// </param>
/// <param name="WasteProcessingTypes">
/// Restrict to items by applicant type. Empty/null means "any type".
/// A collection containing <c>exporter</c> (case-insensitive) restricts to
/// items whose <c>payload.wasteProcessingType</c> literally equals
/// <c>exporter</c>; any other supplied value is treated as
/// <c>reprocessor</c>, which matches everything else — including an ABSENT
/// field, the documented pre-RA-314 fallback (see
/// <see cref="WorkItemPersistence.BuildFilter"/> for why that matters).
/// Supplying both buckets is equivalent to supplying neither: every item
/// matches exactly one, so the filter becomes "any type".
/// </param>
/// <param name="IncludeArchived">
/// When <c>false</c> (the default), items whose <see cref="WorkItem.StateId"/>
/// is <c>"approved"</c> are excluded from the results. The approved state is the
/// only archive trigger in the current workflow; items arrive there as the BPMN
/// happy-path terminal step and are hidden from the active worklist to keep it
/// focused on in-flight work. Pass <c>true</c> to reveal them (e.g. when the
/// user ticks "Show archived"). Background jobs that need to scan approved items
/// (e.g. <c>ArchiveBackgroundService</c>) must also pass <c>true</c>.
/// </param>
/// <param name="Categories">
/// RA-739: restrict to items whose type is registered with one of these
/// <see cref="IWorkItemType.Category"/> values, unioned with
/// <paramref name="TypeIds"/>. Persistence resolves it against the registry
/// (<see cref="ResolveTypeIds"/>); a category with no registered types matches
/// nothing.
/// </param>
/// <param name="Q">
/// RA-751: free-text needle for the Admin UI's work item search. Matched
/// case-insensitively as a substring of the work item id,
/// <c>payload.accreditationId</c>, <c>payload.applicationReference</c> (the
/// application reference, e.g. <c>AP…</c>), <c>payload.operatorOrganisationId</c> and
/// <c>payload.organisationName</c>. Separate from <paramref name="Search"/>,
/// which management-fe's Applications page uses with its own narrower match.
/// Whitespace-only values are ignored.
/// </param>
/// <param name="Assigned">
/// RA-751: <c>true</c> restricts to items with any assignee, <c>false</c> to
/// items with none; <c>null</c> (absent) does not filter. Never combined with
/// <paramref name="AssigneeId"/> or <paramref name="UnassignedOnly"/>: the
/// endpoint rejects that combination.
/// </param>
/// <param name="Archived">
/// RA-751: <c>true</c> restricts to items whose <c>payload.archivedAt</c> is
/// set (stamped by <c>ArchiveBackgroundService</c>), <c>false</c> to items
/// without it; <c>null</c> (absent) does not filter. Unrelated to
/// <paramref name="IncludeArchived"/>, which selects nothing (RA-313).
/// </param>
/// <param name="AccreditationNumber">
/// RA-755: restrict to the work items of one accreditation, for the Admin
/// UI's Linked records panel. Matched exactly and case-sensitively (after
/// trimming) against the field each type keeps the accreditation number in:
/// <c>payload.accreditationId</c> (re-accreditation, stamped at approval) or
/// <c>payload.accreditationReference</c> (the overseas reprocessing site
/// change types, sent by the operator backend). Exact, unlike <see cref="Q"/>,
/// so that both fields' indexes serve it and a number never matches a longer
/// one. Blank values are refused by the endpoint, never ignored.
/// </param>
/// <param name="RegistrationNumber">
/// RA-755: restrict to the work items of one registration, matched like
/// <paramref name="AccreditationNumber"/> against <c>payload.registrationNumber</c>
/// (re-accreditation) or <c>payload.registrationReference</c> (the overseas
/// reprocessing site change types), both sent by the operator backend.
/// </param>
/// <param name="OperatorOrganisationId">
/// RA-755: restrict to the work items of one organisation, matched like
/// <paramref name="AccreditationNumber"/> against
/// <c>payload.operatorOrganisationId</c> (the ReEx organisation id), which
/// every type carries.
/// </param>
/// <param name="SubmissionReference">
/// RA-863: restrict to the work items of one submission, for Case
/// Management's Submission reference filter: <c>payload.submissionReference</c>
/// equal to the value, exactly and case-sensitively after trimming. Every
/// per-site work item of a split submission shares the reference, so all of
/// them match. The endpoint refuses a value that is blank or not in the
/// <c>SUB-{yyyy}-{sequence}</c> format (<see cref="SubmissionReferenceFormat"/>),
/// so the filter is never dropped. Served by the partial index on the field.
/// </param>
/// <param name="ApplicationReference">
/// RA-863: Case Management's Application reference search. Matched
/// case-insensitively as a substring (regex characters literal) of
/// <c>payload.applicationReference</c> (e.g. <c>IYC-ORS-…</c>, <c>AP…</c>) OR
/// <c>payload.submissionReference</c> (<c>SUB-…</c>), so a full submission
/// reference lists every per-site work item of a split submission. Lenient
/// like <paramref name="Organisation"/>: the first value is used, trimmed, and
/// a blank value is no filter. Unindexed, like <paramref name="Organisation"/>.
/// </param>
public sealed record WorkItemQuery(
    IReadOnlyCollection<string>? TypeIds = null,
    IReadOnlyCollection<string>? StateIds = null,
    string? Search = null,
    string? AssigneeId = null,
    bool UnassignedOnly = false,
    int Page = 1,
    int PageSize = 20,
    string? SubmittedBy = null,
    IReadOnlyCollection<string>? Nations = null,
    IReadOnlyCollection<string>? WasteProcessingTypes = null,
    bool IncludeArchived = false,
    string? OrgId = null,
    string? RegistrationId = null,
    string? OrgName = null,
    IReadOnlyCollection<string>? Materials = null,
    string? Organisation = null,
    string? Sort = null,
    bool? SortDescending = null,
    IReadOnlyCollection<string>? Categories = null,
    string? Q = null,
    bool? Assigned = null,
    bool? Archived = null,
    string? AccreditationNumber = null,
    string? RegistrationNumber = null,
    string? OperatorOrganisationId = null,
    string? SubmissionReference = null,
    string? ApplicationReference = null)
{
    /// <summary>
    /// RA-739: the typeIds this query restricts to, or <c>null</c> for any
    /// type. <see cref="Categories"/> expands to the typeIds registered with
    /// those categories, unioned with <see cref="TypeIds"/>, so a category
    /// filter picks up new case types without code changes. When a category
    /// was asked for the result is never <c>null</c>: a union that is empty
    /// matches nothing rather than everything. Persistence calls this while
    /// building the filter (df7.16), so no caller can forget to resolve it.
    /// </summary>
    internal IReadOnlyCollection<string>? ResolveTypeIds(IWorkItemRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        if (Categories is not { Count: > 0 } categories)
        {
            return TypeIds is { Count: > 0 } ? TypeIds : null;
        }

        var categoryTypeIds = registry
            .Types.Where(t => t.Category is not null && categories.Contains(t.Category))
            .Select(t => t.TypeId);

        return (TypeIds ?? []).Union(categoryTypeIds, StringComparer.Ordinal).ToList();
    }

    public const int DefaultPageSize = 20;
    public const int MinPageSize = 1;
    public const int MaxPageSize = 100;
    /// <summary>
    /// Maximum page number. Together with <see cref="MaxPageSize"/> this caps
    /// the total skip cost (Mongo "skip" is O(skip)) and prevents an
    /// attacker from issuing requests like <c>?page=999999999</c> to force
    /// the database into pathological scans (a cheap DoS vector).
    /// </summary>
    public const int MaxPage = 1000;

    /// <summary>The 1-based page number, clamped to [1, <see cref="MaxPage"/>].</summary>
    public int NormalisedPage => Page < 1 ? 1 : Page > MaxPage ? MaxPage : Page;

    /// <summary>
    /// True when <see cref="Page"/> exceeds <see cref="MaxPage"/>. Endpoints
    /// should reject the request with 400 rather than silently clamping so
    /// the client cannot accidentally page off the end of the data.
    /// </summary>
    public bool ExceedsPageCap => Page > MaxPage;

    /// <summary>The page size clamped into [<see cref="MinPageSize"/>, <see cref="MaxPageSize"/>].</summary>
    public int NormalisedPageSize =>
        PageSize < MinPageSize ? MinPageSize :
        PageSize > MaxPageSize ? MaxPageSize : PageSize;

    /// <summary>Trimmed search needle, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedSearch =>
        string.IsNullOrWhiteSpace(Search) ? null : Search.Trim();

    /// <summary>RA-751: trimmed <see cref="Q"/>, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedQ =>
        string.IsNullOrWhiteSpace(Q) ? null : Q.Trim();

    /// <summary>RA-755: trimmed <see cref="AccreditationNumber"/>, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedAccreditationNumber =>
        string.IsNullOrWhiteSpace(AccreditationNumber) ? null : AccreditationNumber.Trim();

    /// <summary>RA-755: trimmed <see cref="RegistrationNumber"/>, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedRegistrationNumber =>
        string.IsNullOrWhiteSpace(RegistrationNumber) ? null : RegistrationNumber.Trim();

    /// <summary>RA-755: trimmed <see cref="OperatorOrganisationId"/>, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedOperatorOrganisationId =>
        string.IsNullOrWhiteSpace(OperatorOrganisationId) ? null : OperatorOrganisationId.Trim();

    /// <summary>RA-863: trimmed <see cref="SubmissionReference"/>, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedSubmissionReference =>
        string.IsNullOrWhiteSpace(SubmissionReference) ? null : SubmissionReference.Trim();

    /// <summary>RA-863: trimmed <see cref="ApplicationReference"/>, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedApplicationReference =>
        string.IsNullOrWhiteSpace(ApplicationReference) ? null : ApplicationReference.Trim();

    /// <summary>Trimmed assignee id, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedAssigneeId =>
        string.IsNullOrWhiteSpace(AssigneeId) ? null : AssigneeId.Trim();

    /// <summary>Trimmed submitted-by, or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedSubmittedBy =>
        string.IsNullOrWhiteSpace(SubmittedBy) ? null : SubmittedBy.Trim();

    /// <summary>Trimmed org id (payload.applicationReference), or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedOrgId =>
        string.IsNullOrWhiteSpace(OrgId) ? null : OrgId.Trim();

    /// <summary>Trimmed registration id (work item _id prefix), or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedRegistrationId =>
        string.IsNullOrWhiteSpace(RegistrationId) ? null : RegistrationId.Trim();

    /// <summary>Trimmed org name (payload.organisationName), or <c>null</c> if blank/whitespace.</summary>
    public string? NormalisedOrgName =>
        string.IsNullOrWhiteSpace(OrgName) ? null : OrgName.Trim();

    /// <summary>
    /// Trimmed combined "organisation name or ID" needle (RA-324), or
    /// <c>null</c> if blank/whitespace. Matched against
    /// <c>payload.organisationName</c> and <c>payload.operatorOrganisationId</c>.
    /// </summary>
    public string? NormalisedOrganisation =>
        string.IsNullOrWhiteSpace(Organisation) ? null : Organisation.Trim();
}

/// <summary>
/// One page of work items returned from <see cref="IWorkItemPersistence.QueryAsync"/>.
/// </summary>
public sealed record WorkItemPage(
    IReadOnlyList<WorkItem> Items,
    long TotalCount,
    int Page,
    int PageSize);