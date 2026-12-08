using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Workflows.StandardLifecycle;

public sealed class StandardEffectiveDateDefaultTests
{
    [Theory]
    // A later accreditation year starts on 1 January.
    [InlineData(2027, "2026-12-08T12:00:00Z", "2027-01-01")]
    // The accreditation year itself defaults to today.
    [InlineData(2027, "2027-04-15T12:00:00Z", "2027-04-15")]
    // The UK date, not the UTC one: BST is already the next day.
    [InlineData(2027, "2027-06-30T23:30:00Z", "2027-07-01")]
    [InlineData(2027, "2026-12-31T23:30:00Z", "2027-01-01")]
    // A past year has no valid default.
    [InlineData(2025, "2026-12-08T12:00:00Z", null)]
    public void DefaultFor_follows_the_accreditation_year(int year, string now, string? expected)
    {
        var workItem = new WorkItem
        {
            TypeId = "re-accreditation",
            StateId = "awaiting-decision",
            Payload = new BsonDocument { ["accreditationYear"] = year },
        };

        var result = StandardEffectiveDate.DefaultFor(workItem, DateTimeOffset.Parse(now));

        Assert.Equal(expected, result?.ToString("yyyy-MM-dd"));
    }

    [Fact]
    public void DefaultFor_is_null_without_a_readable_year() =>
        Assert.Null(
            StandardEffectiveDate.DefaultFor(
                new WorkItem
                {
                    TypeId = "re-accreditation",
                    StateId = "awaiting-decision",
                    Payload = new BsonDocument(),
                },
                DateTimeOffset.UtcNow
            )
        );
}
