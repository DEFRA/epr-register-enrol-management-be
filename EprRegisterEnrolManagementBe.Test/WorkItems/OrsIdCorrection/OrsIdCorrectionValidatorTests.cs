using EprRegisterEnrolManagementBe.WorkItems.OrsIdCorrection;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.OrsIdCorrection;

/// <summary>
/// RA-867: the limits and null shapes of <see cref="OrsIdCorrectionValidator"/> that are awkward to
/// send through the endpoint. The endpoint tests cover the everyday refusals.
/// </summary>
public sealed class OrsIdCorrectionValidatorTests
{
    private static OrsIdCorrectionSite Site(int n) => new(n.ToString(System.Globalization.CultureInfo.InvariantCulture), "007", "003");

    private static OrsIdCorrectionWorkItem WorkItem(params OrsIdCorrectionSite[] sites) => new(Guid.NewGuid(), sites);

    private static OrsIdCorrectionRequest Request(params OrsIdCorrectionWorkItem[] workItems) =>
        new("Admin data correction", "Re/Ex admin", workItems);

    private static string? ErrorCode(OrsIdCorrectionRequest? request) => OrsIdCorrectionValidator.Validate(request).ErrorCode;

    [Fact]
    public void A_valid_request_passes()
    {
        Assert.True(OrsIdCorrectionValidator.Validate(Request(WorkItem(Site(1), Site(2)))).IsValid);
    }

    [Fact]
    public void No_body_is_refused() => Assert.Equal("body-required", ErrorCode(null));

    [Fact]
    public void Exactly_the_most_work_items_and_sites_are_accepted() =>
        Assert.True(
            OrsIdCorrectionValidator.Validate(
                Request(
                    [
                        WorkItem(Enumerable.Range(1, OrsIdCorrectionValidator.MaxSitesPerWorkItem).Select(Site).ToArray()),
                        .. Enumerable.Range(1, OrsIdCorrectionValidator.MaxWorkItems - 1).Select(_ => WorkItem(Site(1))),
                    ]
                )
            ).IsValid
        );

    [Fact]
    public void A_to_id_over_the_length_limit_is_refused() =>
        Assert.Equal(
            "to-ors-id-invalid",
            ErrorCode(Request(WorkItem(new OrsIdCorrectionSite("1", "007", new string('9', OrsIdCorrectionValidator.MaxOrsIdLength + 1)))))
        );

    [Fact]
    public void A_source_over_the_limit_is_refused() =>
        Assert.Equal(
            "source-too-long",
            ErrorCode(Request(WorkItem(Site(1))) with { Source = new string('s', OrsIdCorrectionValidator.MaxSourceLength + 1) })
        );

    [Fact]
    public void Missing_work_items_are_refused() =>
        Assert.Equal("work-items-required", ErrorCode(Request() with { WorkItems = null }));

    [Fact]
    public void Too_many_work_items_are_refused() =>
        Assert.Equal(
            "too-many-work-items",
            ErrorCode(Request(Enumerable.Range(0, OrsIdCorrectionValidator.MaxWorkItems + 1).Select(_ => WorkItem(Site(1))).ToArray()))
        );

    [Fact]
    public void A_null_work_item_is_refused() =>
        Assert.Equal("work-item-id-required", ErrorCode(Request(new OrsIdCorrectionWorkItem[] { null! })));

    [Fact]
    public void A_work_item_with_no_site_list_is_refused() =>
        Assert.Equal("sites-required", ErrorCode(Request(new OrsIdCorrectionWorkItem(Guid.NewGuid(), null))));

    [Fact]
    public void Too_many_sites_on_a_work_item_are_refused() =>
        Assert.Equal(
            "too-many-sites",
            ErrorCode(Request(WorkItem(Enumerable.Range(1, OrsIdCorrectionValidator.MaxSitesPerWorkItem + 1).Select(Site).ToArray())))
        );

    [Fact]
    public void A_null_site_is_refused() =>
        Assert.Equal("site-id-required", ErrorCode(Request(WorkItem(new OrsIdCorrectionSite[] { null! }))));

    [Fact]
    public void A_request_id_and_a_reversal_of_another_request_are_accepted() =>
        Assert.True(OrsIdCorrectionValidator.Validate(Request(WorkItem(Site(1))) with { RequestId = "put-back", ReversalOf = "original" }).IsValid);

    [Fact]
    public void A_request_id_over_the_length_limit_is_refused() =>
        Assert.Equal(
            "request-id-too-long",
            ErrorCode(Request(WorkItem(Site(1))) with { RequestId = new string('a', OrsIdCorrectionValidator.MaxRequestIdLength + 1) })
        );

    [Fact]
    public void A_blank_reversal_of_is_refused() =>
        Assert.Equal("reversal-of-invalid", ErrorCode(Request(WorkItem(Site(1))) with { ReversalOf = " " }));

    [Fact]
    public void A_request_cannot_put_back_itself() =>
        Assert.Equal("reversal-of-invalid", ErrorCode(Request(WorkItem(Site(1))) with { RequestId = "a", ReversalOf = "a" }));

    [Fact]
    public void A_missing_to_id_is_refused() =>
        Assert.Equal("to-ors-id-invalid", ErrorCode(Request(WorkItem(new OrsIdCorrectionSite("1", "007", null)))));
}
