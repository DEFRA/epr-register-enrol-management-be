namespace EprRegisterEnrolManagementBe.WorkItems.InterimSiteRenumbering;

/// <summary>
/// RA-872: shape validation of <see cref="InterimSiteRenumberingRequest"/>, done before any work item is read so a 400
/// can carry an <c>errorCode</c> and <c>field</c>. Whether the sites hold the numbers the request expects is the
/// service's check.
/// </summary>
internal static class InterimSiteRenumberingValidator
{
    public const int MaxReasonLength = 500;
    public const int MaxSourceLength = 100;
    public const int MaxRequestIdLength = 100;
    public const int MaxWorkItems = 500;
    public const int MaxSitesPerWorkItem = 200;
    public const int MaxSiteNumberLength = 50;

    public sealed record Result(bool IsValid, string? ErrorCode = null, string? Field = null, string? Detail = null)
    {
        public static readonly Result Valid = new(true);
    }

    public static Result Validate(InterimSiteRenumberingRequest? request)
    {
        if (request is null)
        {
            return Fail("body-required", null, "A request body is required.");
        }
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Fail("reason-required", "reason", "A reason is required.");
        }
        if (request.Reason.Length > MaxReasonLength)
        {
            return Fail("reason-too-long", "reason", $"The reason must be {MaxReasonLength} characters or fewer.");
        }
        if (string.IsNullOrWhiteSpace(request.Source))
        {
            return Fail("source-required", "source", "A source is required.");
        }
        if (request.Source.Length > MaxSourceLength)
        {
            return Fail("source-too-long", "source", $"The source must be {MaxSourceLength} characters or fewer.");
        }
        if (request.RequestId is { Length: > MaxRequestIdLength })
        {
            return Fail("request-id-too-long", "requestId", $"A request id must be {MaxRequestIdLength} characters or fewer.");
        }
        if (request.WorkItems is null || request.WorkItems.Count == 0)
        {
            return Fail("work-items-required", "workItems", "At least one work item is required.");
        }
        if (request.WorkItems.Count > MaxWorkItems)
        {
            return Fail("too-many-work-items", "workItems", $"At most {MaxWorkItems} work items may be sent.");
        }

        var workItemIds = new HashSet<Guid>();
        foreach (var workItem in request.WorkItems)
        {
            var result = ValidateWorkItem(workItem, workItemIds);
            if (!result.IsValid)
            {
                return result;
            }
        }
        return Result.Valid;
    }

    private static Result ValidateWorkItem(InterimSiteRenumberingWorkItem? workItem, HashSet<Guid> seen)
    {
        if (workItem is null || workItem.WorkItemId == Guid.Empty)
        {
            return Fail("work-item-id-required", "workItemId", "Every work item needs a workItemId.");
        }
        if (!seen.Add(workItem.WorkItemId))
        {
            return Fail("duplicate-work-item", "workItemId", $"Work item {workItem.WorkItemId} is listed twice.");
        }
        if (workItem.Sites is null || workItem.Sites.Count == 0)
        {
            return Fail("sites-required", "sites", $"Work item {workItem.WorkItemId} lists no sites.");
        }
        if (workItem.Sites.Count > MaxSitesPerWorkItem)
        {
            return Fail("too-many-sites", "sites", $"At most {MaxSitesPerWorkItem} sites may be sent per work item.");
        }

        var siteIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in workItem.Sites)
        {
            var result = ValidateSite(site, workItem.WorkItemId, siteIds);
            if (!result.IsValid)
            {
                return result;
            }
        }
        return Result.Valid;
    }

    private static Result ValidateSite(InterimSiteRenumberingSite? site, Guid workItemId, HashSet<string> seen)
    {
        if (site is null || string.IsNullOrWhiteSpace(site.SiteId))
        {
            return Fail("site-id-required", "siteId", $"An interim site on work item {workItemId} has no siteId.");
        }
        if (!seen.Add(site.SiteId))
        {
            return Fail("duplicate-site", "siteId", $"Interim site {site.SiteId} is listed twice on work item {workItemId}.");
        }
        if (string.IsNullOrWhiteSpace(site.FromSiteNumber))
        {
            return Fail("from-site-number-required", "fromSiteNumber", $"Interim site {site.SiteId} has no fromSiteNumber.");
        }
        if (string.IsNullOrWhiteSpace(site.ToSiteNumber) || site.ToSiteNumber.Length > MaxSiteNumberLength)
        {
            return Fail(
                "to-site-number-invalid",
                "toSiteNumber",
                $"Interim site {site.SiteId}'s toSiteNumber must be given, in {MaxSiteNumberLength} characters or fewer."
            );
        }
        return Result.Valid;
    }

    private static Result Fail(string errorCode, string? field, string detail) => new(false, errorCode, field, detail);
}
