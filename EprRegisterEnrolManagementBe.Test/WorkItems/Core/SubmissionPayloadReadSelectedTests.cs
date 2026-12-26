using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-947, RA-948: a site's own selected flag, only when it is a boolean. The one reader of the flag
/// (RA-681), so every caller agrees on what counts as set.
/// </summary>
public sealed class SubmissionPayloadReadSelectedTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_boolean_selected_flag_is_read(bool selected)
    {
        var site = new BsonDocument { [SubmissionPayload.SiteSelectedField] = selected };

        Assert.Equal(selected, SubmissionPayload.ReadSelected(site));
    }

    [Fact]
    public void No_site_is_null()
    {
        Assert.Null(SubmissionPayload.ReadSelected(null));
    }

    public static TheoryData<BsonDocument> SitesWithoutABooleanSelectedFlag =>
        new()
        {
            new BsonDocument { ["siteId"] = "site-1" },
            new BsonDocument { [SubmissionPayload.SiteSelectedField] = BsonNull.Value },
            new BsonDocument { [SubmissionPayload.SiteSelectedField] = "true" },
            new BsonDocument { [SubmissionPayload.SiteSelectedField] = 1 },
            new BsonDocument { [SubmissionPayload.SiteSelectedField] = new BsonDocument() },
        };

    [Theory]
    [MemberData(nameof(SitesWithoutABooleanSelectedFlag))]
    public void A_non_boolean_selected_flag_is_null(BsonDocument site)
    {
        Assert.Null(SubmissionPayload.ReadSelected(site));
    }
}
