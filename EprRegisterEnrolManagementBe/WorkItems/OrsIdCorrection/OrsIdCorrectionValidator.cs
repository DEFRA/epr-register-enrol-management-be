using EprRegisterEnrolManagementBe.WorkItems.Core;

namespace EprRegisterEnrolManagementBe.WorkItems.OrsIdCorrection;

/// <summary>
/// RA-867: shape validation of <see cref="OrsIdCorrectionRequest"/>, done before any work item is
/// read so a 400 can carry an <c>errorCode</c> and <c>field</c>. The batch's shape is shared with the
/// interim site renumbering (<see cref="WorkItemBatchValidation"/>); what is checked here is the request
/// ids and each site. Whether the sites hold the IDs the request expects is the service's check.
/// </summary>
internal static class OrsIdCorrectionValidator
{
    public const int MaxReasonLength = WorkItemBatchValidation.MaxReasonLength;
    public const int MaxSourceLength = WorkItemBatchValidation.MaxSourceLength;
    public const int MaxRequestIdLength = WorkItemBatchValidation.MaxRequestIdLength;
    public const int MaxWorkItems = WorkItemBatchValidation.MaxWorkItems;
    public const int MaxSitesPerWorkItem = WorkItemBatchValidation.MaxSitesPerWorkItem;

    /// <summary>
    /// The longest <c>toOrsId</c> accepted. Not limited to 001 to 999: the operator backend checks every ID it
    /// gives out, and puts a correction back by sending it reversed, which can restore a malformed ID it corrected.
    /// </summary>
    public const int MaxOrsIdLength = 50;

    public static WorkItemBatchValidation.Result Validate(OrsIdCorrectionRequest? request)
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
        var requestIds = ValidateRequestIds(request);
        if (!requestIds.IsValid)
        {
            return requestIds;
        }
        return WorkItemBatchValidation.ValidateWorkItems<OrsIdCorrectionWorkItem, OrsIdCorrectionSite>(
            request.WorkItems,
            w => w.WorkItemId,
            w => w.Sites,
            ValidateSite
        );
    }

    private static WorkItemBatchValidation.Result ValidateRequestIds(OrsIdCorrectionRequest request)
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
        return WorkItemBatchValidation.Result.Valid;
    }

    private static WorkItemBatchValidation.Result ValidateSite(OrsIdCorrectionSite? site, Guid workItemId, HashSet<string> seen)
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
        return WorkItemBatchValidation.Result.Valid;
    }

    private static WorkItemBatchValidation.Result Fail(string errorCode, string? field, string detail) =>
        WorkItemBatchValidation.Fail(errorCode, field, detail);
}
