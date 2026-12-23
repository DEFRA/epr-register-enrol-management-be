namespace EprRegisterEnrolManagementBe.WorkItems.Core;

/// <summary>
/// The shape the operator backend's batch corrections of work items share (RA-867's ORS IDs, RA-872's interim site
/// numbers): a reason and a source for the audit entry, then up to <see cref="MaxWorkItems"/> work items, each listed
/// once with up to <see cref="MaxSitesPerWorkItem"/> sites. Checked before any work item is read, so a 400 can carry an
/// <c>errorCode</c> and <c>field</c>. What a site must hold is each correction's own check.
/// </summary>
internal static class WorkItemBatchValidation
{
    public const int MaxReasonLength = 500;
    public const int MaxSourceLength = 100;
    public const int MaxRequestIdLength = 100;
    public const int MaxWorkItems = 500;
    public const int MaxSitesPerWorkItem = 200;

    public sealed record Result(bool IsValid, string? ErrorCode = null, string? Field = null, string? Detail = null)
    {
        public static readonly Result Valid = new(true);
    }

    public static Result Fail(string errorCode, string? field, string detail) => new(false, errorCode, field, detail);

    public static Result ValidateReasonAndSource(string? reason, string? source)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return Fail("reason-required", "reason", "A reason is required.");
        }
        if (reason.Length > MaxReasonLength)
        {
            return Fail("reason-too-long", "reason", $"The reason must be {MaxReasonLength} characters or fewer.");
        }
        if (string.IsNullOrWhiteSpace(source))
        {
            return Fail("source-required", "source", "A source is required.");
        }
        if (source.Length > MaxSourceLength)
        {
            return Fail("source-too-long", "source", $"The source must be {MaxSourceLength} characters or fewer.");
        }
        return Result.Valid;
    }

    /// <summary>
    /// The work items: at least one, each with an id, listed once, with at least one site. Each site is checked by
    /// <paramref name="validateSite"/>, given the work item's id and the site ids seen on it so far.
    /// </summary>
    public static Result ValidateWorkItems<TWorkItem, TSite>(
        IReadOnlyList<TWorkItem?>? workItems,
        Func<TWorkItem, Guid> workItemIdOf,
        Func<TWorkItem, IReadOnlyList<TSite?>?> sitesOf,
        Func<TSite?, Guid, HashSet<string>, Result> validateSite
    )
        where TWorkItem : class
        where TSite : class
    {
        if (workItems is null || workItems.Count == 0)
        {
            return Fail("work-items-required", "workItems", "At least one work item is required.");
        }
        if (workItems.Count > MaxWorkItems)
        {
            return Fail("too-many-work-items", "workItems", $"At most {MaxWorkItems} work items may be sent.");
        }

        var workItemIds = new HashSet<Guid>();
        foreach (var workItem in workItems)
        {
            var result = ValidateWorkItem(workItem, workItemIds, workItemIdOf, sitesOf, validateSite);
            if (!result.IsValid)
            {
                return result;
            }
        }
        return Result.Valid;
    }

    private static Result ValidateWorkItem<TWorkItem, TSite>(
        TWorkItem? workItem,
        HashSet<Guid> seen,
        Func<TWorkItem, Guid> workItemIdOf,
        Func<TWorkItem, IReadOnlyList<TSite?>?> sitesOf,
        Func<TSite?, Guid, HashSet<string>, Result> validateSite
    )
        where TWorkItem : class
        where TSite : class
    {
        if (workItem is null || workItemIdOf(workItem) == Guid.Empty)
        {
            return Fail("work-item-id-required", "workItemId", "Every work item needs a workItemId.");
        }
        var workItemId = workItemIdOf(workItem);
        if (!seen.Add(workItemId))
        {
            return Fail("duplicate-work-item", "workItemId", $"Work item {workItemId} is listed twice.");
        }
        var sites = sitesOf(workItem);
        if (sites is null || sites.Count == 0)
        {
            return Fail("sites-required", "sites", $"Work item {workItemId} lists no sites.");
        }
        if (sites.Count > MaxSitesPerWorkItem)
        {
            return Fail("too-many-sites", "sites", $"At most {MaxSitesPerWorkItem} sites may be sent per work item.");
        }

        var siteIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in sites)
        {
            var result = validateSite(site, workItemId, siteIds);
            if (!result.IsValid)
            {
                return result;
            }
        }
        return Result.Valid;
    }
}
