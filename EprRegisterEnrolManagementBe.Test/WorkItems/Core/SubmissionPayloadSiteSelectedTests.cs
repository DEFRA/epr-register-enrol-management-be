using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-948: the one reader of a site's <c>selected</c> flag (RA-681), so every
/// caller agrees on what counts as set.
/// </summary>
public sealed class SubmissionPayloadSiteSelectedTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_boolean_flag_is_read_as_sent(bool selected)
    {
        var site = new BsonDocument { ["siteId"] = 1, ["selected"] = selected };

        Assert.Equal(selected, SubmissionPayload.ReadSiteSelected(site));
    }

    [Fact]
    public void A_site_without_the_flag_has_none()
    {
        Assert.Null(SubmissionPayload.ReadSiteSelected(new BsonDocument { ["siteId"] = 1 }));
    }

    public static TheoryData<BsonValue> NotBooleans() => new() { "true", 1, BsonNull.Value, new BsonDocument() };

    [Theory]
    [MemberData(nameof(NotBooleans))]
    public void A_flag_that_is_not_a_boolean_counts_as_none(BsonValue value)
    {
        var site = new BsonDocument { ["siteId"] = 1, ["selected"] = value };

        Assert.Null(SubmissionPayload.ReadSiteSelected(site));
    }

    [Fact]
    public void No_site_has_no_flag()
    {
        Assert.Null(SubmissionPayload.ReadSiteSelected(null));
    }
}
