using System.Text.RegularExpressions;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using Microsoft.Extensions.Time.Testing;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-497: the tonnage band upgrade demo seed is a set of requests the real
/// submit path would accept, with references in the reserved seed blocks that
/// no ORS seed item shares.
/// </summary>
public sealed class TonnageBandUpgradeSeederTests
{
    private static readonly TonnageBandUpgradeType s_type = new();

    private static List<WorkItem> Build() =>
        new TonnageBandUpgradeSeeder()
            .Build(s_type, new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero)))
            .ToList();

    [Fact]
    public void Yields_submitted_items_of_its_own_type_only()
    {
        var items = Build();

        Assert.Equal(TonnageBandUpgradeType.Id, new TonnageBandUpgradeSeeder().TypeId);
        Assert.True(items.Count >= 2);
        Assert.All(items, item =>
        {
            Assert.Equal(TonnageBandUpgradeType.Id, item.TypeId);
            Assert.Equal("submitted", item.StateId);
            Assert.Null(item.SlaClock);
            Assert.False(item.Payload.Contains("site"));
            var birth = Assert.Single(item.AuditLog);
            Assert.Equal("work-item-submitted", birth.Action);
            Assert.Equal(item.Payload["applicationReference"].AsString, birth.Details["applicationReference"]);
        });
        Assert.Equal(Build().Select(i => i.Id), items.Select(i => i.Id));
        Assert.Equal(items.Count, items.Select(i => i.Id).Distinct().Count());
    }

    [Fact]
    public void Every_item_passes_the_submit_validation()
    {
        foreach (var item in Build())
        {
            Assert.Null(((IWorkItemType)s_type).ValidateSubmissionPayload(item.Payload));
            Assert.True(item.Payload["chargePence"].AsInt32 > 0);
            Assert.Matches($@"\APR/PK/(REP|EXP)/{item.Payload["operatorOrgNumber"].AsInt32}\z", item.Payload["paymentReference"].AsString);
            Assert.Equal(1, item.Payload["submissionSize"].AsInt32);
        }
    }

    [Fact]
    public void References_are_well_formed_unique_in_the_reserved_blocks_and_not_shared_with_the_ors_seed()
    {
        var items = Build();
        var orsSubmissions = InYearChangeSeedData
            .Items.Select(i => i.Payload["submissionReference"].AsString)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(items.Count, items.Select(i => i.Payload["submissionReference"].AsString).Distinct().Count());
        Assert.Equal(items.Count, items.Select(i => i.Payload["applicationReference"].AsString).Distinct().Count());
        foreach (var item in items)
        {
            var submissionReference = item.Payload["submissionReference"].AsString;
            var submission = Regex.Match(submissionReference, @"\ASUB-2026-([0-9]{4})\z");
            Assert.True(submission.Success, submissionReference);
            Assert.True(long.Parse(submission.Groups[1].Value) >= WorkItemSeed.SeededSubmissionSequenceFloor);
            Assert.DoesNotContain(submissionReference, orsSubmissions);

            var application = Regex.Match(item.Payload["applicationReference"].AsString, @"\AIYC-TON-2026-([0-9]{4})\z");
            Assert.True(application.Success, item.Payload["applicationReference"].AsString);
            Assert.True(long.Parse(application.Groups[1].Value) >= WorkItemSeed.SeededInYearChangeSequenceFloor);

            Assert.StartsWith("seed-", item.Payload["operatorRequestId"].AsString);
        }
    }
}
