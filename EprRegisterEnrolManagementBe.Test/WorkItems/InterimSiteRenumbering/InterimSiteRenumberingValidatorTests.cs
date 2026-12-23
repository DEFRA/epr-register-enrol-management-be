using EprRegisterEnrolManagementBe.WorkItems.InterimSiteRenumbering;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InterimSiteRenumbering;

/// <summary>RA-872: the limits on a renumbering request that the endpoint tests' invalid bodies do not reach.</summary>
public sealed class InterimSiteRenumberingValidatorTests
{
    private static readonly Guid WorkItemId = Guid.Parse("6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01");

    private static InterimSiteRenumberingSite Site(string siteId = "1") => new(siteId, "SN-0101", "003");

    private static InterimSiteRenumberingRequest Request(
        string reason = "r",
        string source = "s",
        string? requestId = null,
        IReadOnlyList<InterimSiteRenumberingWorkItem>? workItems = null
    ) => new(reason, source, workItems ?? [new InterimSiteRenumberingWorkItem(WorkItemId, [Site()])], requestId);

    [Fact]
    public void Validate_AWellFormedRequest_IsValid() =>
        Assert.True(InterimSiteRenumberingValidator.Validate(Request(requestId: "renumbering-1")).IsValid);

    [Fact]
    public void Validate_NoBody_IsRefused() =>
        Assert.Equal("body-required", InterimSiteRenumberingValidator.Validate(null).ErrorCode);

    [Fact]
    public void Validate_AReasonOverTheLimit_IsRefused() =>
        Assert.Equal(
            "reason-too-long",
            InterimSiteRenumberingValidator.Validate(Request(reason: new string('x', InterimSiteRenumberingValidator.MaxReasonLength + 1))).ErrorCode
        );

    [Fact]
    public void Validate_ASourceOverTheLimit_IsRefused() =>
        Assert.Equal(
            "source-too-long",
            InterimSiteRenumberingValidator.Validate(Request(source: new string('x', InterimSiteRenumberingValidator.MaxSourceLength + 1))).ErrorCode
        );

    [Fact]
    public void Validate_ARequestIdOverTheLimit_IsRefused() =>
        Assert.Equal(
            "request-id-too-long",
            InterimSiteRenumberingValidator.Validate(Request(requestId: new string('x', InterimSiteRenumberingValidator.MaxRequestIdLength + 1))).ErrorCode
        );

    [Fact]
    public void Validate_TooManyWorkItems_IsRefused()
    {
        var workItems = Enumerable
            .Range(0, InterimSiteRenumberingValidator.MaxWorkItems + 1)
            .Select(_ => new InterimSiteRenumberingWorkItem(Guid.NewGuid(), [Site()]))
            .ToList();

        Assert.Equal("too-many-work-items", InterimSiteRenumberingValidator.Validate(Request(workItems: workItems)).ErrorCode);
    }

    [Fact]
    public void Validate_AWorkItemListedTwice_IsRefused() =>
        Assert.Equal(
            "duplicate-work-item",
            InterimSiteRenumberingValidator
                .Validate(Request(workItems: [new(WorkItemId, [Site()]), new(WorkItemId, [Site("2")])]))
                .ErrorCode
        );

    [Fact]
    public void Validate_TooManySitesOnAWorkItem_IsRefused()
    {
        var sites = Enumerable
            .Range(0, InterimSiteRenumberingValidator.MaxSitesPerWorkItem + 1)
            .Select(i => Site(i.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .ToList();

        Assert.Equal(
            "too-many-sites",
            InterimSiteRenumberingValidator.Validate(Request(workItems: [new(WorkItemId, sites)])).ErrorCode
        );
    }

    [Fact]
    public void Validate_ASiteListedTwice_IsRefused() =>
        Assert.Equal(
            "duplicate-site",
            InterimSiteRenumberingValidator.Validate(Request(workItems: [new(WorkItemId, [Site(), Site()])])).ErrorCode
        );

    [Fact]
    public void Validate_ASiteWithNoId_IsRefused() =>
        Assert.Equal(
            "site-id-required",
            InterimSiteRenumberingValidator.Validate(Request(workItems: [new(WorkItemId, [Site(" ")])])).ErrorCode
        );

    [Fact]
    public void Validate_ANewNumberOverTheLimit_IsRefused() =>
        Assert.Equal(
            "to-site-number-invalid",
            InterimSiteRenumberingValidator
                .Validate(
                    Request(
                        workItems:
                        [
                            new(WorkItemId, [new InterimSiteRenumberingSite("1", "SN-0101", new string('9', InterimSiteRenumberingValidator.MaxSiteNumberLength + 1))]),
                        ]
                    )
                )
                .ErrorCode
        );
}
