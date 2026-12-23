using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.InterimSiteRenumbering;

/// <summary>
/// RA-872: shape validation of <see cref="InterimSiteRenumberingRequest"/>, done before any work item is read so a 400
/// can carry an <c>errorCode</c> and <c>field</c>. The batch's shape is shared with the ORS ID correction
/// (<see cref="WorkItemBatchValidation"/>); what is checked here is each interim site. Whether the sites hold the
/// numbers the request expects is the service's check.
/// </summary>
internal static class InterimSiteRenumberingValidator
{
    public const int MaxReasonLength = WorkItemBatchValidation.MaxReasonLength;
    public const int MaxSourceLength = WorkItemBatchValidation.MaxSourceLength;
    public const int MaxRequestIdLength = WorkItemBatchValidation.MaxRequestIdLength;
    public const int MaxWorkItems = WorkItemBatchValidation.MaxWorkItems;
    public const int MaxSitesPerWorkItem = WorkItemBatchValidation.MaxSitesPerWorkItem;
    public const int MaxSiteNumberLength = 50;

    public static WorkItemBatchValidation.Result Validate(InterimSiteRenumberingRequest? request)
    {
        if (request is null)
        {
            return WorkItemBatchValidation.Fail("body-required", null, "A request body is required.");
        }
        var reasonAndSource = WorkItemBatchValidation.ValidateReasonAndSource(request.Reason, request.Source);
        if (!reasonAndSource.IsValid)
        {
            return reasonAndSource;
        }
        if (request.RequestId is { Length: > MaxRequestIdLength })
        {
            return WorkItemBatchValidation.Fail(
                "request-id-too-long",
                "requestId",
                $"A request id must be {MaxRequestIdLength} characters or fewer."
            );
        }
        return WorkItemBatchValidation.ValidateWorkItems<InterimSiteRenumberingWorkItem, InterimSiteRenumberingSite>(
            request.WorkItems,
            w => w.WorkItemId,
            w => w.Sites,
            ValidateSite
        );
    }

    private static WorkItemBatchValidation.Result ValidateSite(
        InterimSiteRenumberingSite? site,
        Guid workItemId,
        HashSet<string> seen
    )
    {
        if (site is null || string.IsNullOrWhiteSpace(site.SiteId))
        {
            return WorkItemBatchValidation.Fail(
                "site-id-required",
                "siteId",
                $"An interim site on work item {workItemId} has no siteId."
            );
        }
        if (!seen.Add(site.SiteId))
        {
            return WorkItemBatchValidation.Fail(
                "duplicate-site",
                "siteId",
                $"Interim site {site.SiteId} is listed twice on work item {workItemId}."
            );
        }
        if (string.IsNullOrWhiteSpace(site.FromSiteNumber))
        {
            return WorkItemBatchValidation.Fail(
                "from-site-number-required",
                "fromSiteNumber",
                $"Interim site {site.SiteId} has no fromSiteNumber."
            );
        }
        if (string.IsNullOrWhiteSpace(site.ToSiteNumber) || site.ToSiteNumber.Length > MaxSiteNumberLength)
        {
            return WorkItemBatchValidation.Fail(
                "to-site-number-invalid",
                "toSiteNumber",
                $"Interim site {site.SiteId}'s toSiteNumber must be given, in {MaxSiteNumberLength} characters or fewer."
            );
        }
        return WorkItemBatchValidation.Result.Valid;
    }
}
