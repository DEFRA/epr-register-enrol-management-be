namespace EprRegisterEnrolManagementBe.WorkItems.OrsIdCorrection;

/// <summary>
/// RA-867: shape validation of <see cref="OrsIdCorrectionRequest"/>, done before any work item is
/// read so a 400 can carry an <c>errorCode</c> and <c>field</c>. Whether the sites hold the IDs
/// the request expects is the service's check.
/// </summary>
internal static class OrsIdCorrectionValidator
{
    public const int MaxReasonLength = 500;
    public const int MaxSourceLength = 100;
    public const int MaxRequestIdLength = 100;
    public const int MaxWorkItems = 500;
    public const int MaxSitesPerWorkItem = 200;

    /// <summary>
    /// The longest <c>toOrsId</c> accepted. Not limited to 001 to 999: the operator backend checks every ID it
    /// gives out, and puts a correction back by sending it reversed, which can restore a malformed ID it corrected.
    /// </summary>
    public const int MaxOrsIdLength = 50;

    public sealed record Result(bool IsValid, string? ErrorCode = null, string? Field = null, string? Detail = null)
    {
        public static readonly Result Valid = new(true);
    }

    public static Result Validate(OrsIdCorrectionRequest? request)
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
        var requestIds = ValidateRequestIds(request);
        if (!requestIds.IsValid)
        {
            return requestIds;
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

    private static Result ValidateRequestIds(OrsIdCorrectionRequest request)
    {
        if (request.RequestId is { Length: > MaxRequestIdLength } || request.ReversalOf is { Length: > MaxRequestIdLength })
        {
            return Fail("request-id-too-long", "requestId", $"A request id must be {MaxRequestIdLength} characters or fewer.");
        }
        if (request.ReversalOf is not null && string.IsNullOrWhiteSpace(request.ReversalOf))
        {
            return Fail("reversal-of-invalid", "reversalOf", "reversalOf must name the request it puts back.");
        }
        if (request.ReversalOf is not null && request.ReversalOf == request.RequestId)
        {
            return Fail("reversal-of-invalid", "reversalOf", "A request cannot put back itself.");
        }
        return Result.Valid;
    }

    private static Result ValidateWorkItem(OrsIdCorrectionWorkItem? workItem, HashSet<Guid> seen)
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

    private static Result ValidateSite(OrsIdCorrectionSite? site, Guid workItemId, HashSet<string> seen)
    {
        if (site is null || string.IsNullOrWhiteSpace(site.SiteId))
        {
            return Fail("site-id-required", "siteId", $"A site on work item {workItemId} has no siteId.");
        }
        if (!seen.Add(site.SiteId))
        {
            return Fail("duplicate-site", "siteId", $"Site {site.SiteId} is listed twice on work item {workItemId}.");
        }
        if (string.IsNullOrWhiteSpace(site.FromOrsId))
        {
            return Fail("from-ors-id-required", "fromOrsId", $"Site {site.SiteId} has no fromOrsId.");
        }
        if (string.IsNullOrWhiteSpace(site.ToOrsId) || site.ToOrsId.Length > MaxOrsIdLength)
        {
            return Fail(
                "to-ors-id-invalid",
                "toOrsId",
                $"Site {site.SiteId}'s toOrsId must be given, in {MaxOrsIdLength} characters or fewer."
            );
        }
        return Result.Valid;
    }

    private static Result Fail(string errorCode, string? field, string detail) => new(false, errorCode, field, detail);
}
