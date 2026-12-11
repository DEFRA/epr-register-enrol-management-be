using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.OrsIdCorrection;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.OrsIdCorrection;

/// <summary>
/// RA-867: what <see cref="OrsIdCorrectionService"/> does when another write lands between its
/// read of a work item and its write. The endpoint tests cover everything else.
/// </summary>
public sealed class OrsIdCorrectionServiceTests
{
    private static readonly ClaimsPrincipal User = new(
        new ClaimsIdentity([new Claim("user:id", "alice-1"), new Claim("user:name", "Alice Example")], "test")
    );

    private readonly IWorkItemPersistence _persistence = Substitute.For<IWorkItemPersistence>();

    private OrsIdCorrectionService Service() =>
        new(_persistence, TimeProvider.System, NullLogger<OrsIdCorrectionService>.Instance);

    private static WorkItem Item(Guid id, int version, string orsId)
    {
        var item = new WorkItem
        {
            Id = id,
            TypeId = "re-accreditation",
            StateId = "approved",
            Version = version,
        };
        item.ReplacePayload(
            new BsonDocument
            {
                ["overseasSites"] = new BsonDocument
                {
                    ["sites"] = new BsonArray { new BsonDocument { ["siteId"] = 1, ["orsId"] = orsId } },
                },
            }
        );
        return item;
    }

    private static OrsIdCorrectionRequest Request(params Guid[] ids) =>
        new(
            "Admin data correction",
            "Re/Ex admin",
            ids.Select(id => new OrsIdCorrectionWorkItem(id, [new OrsIdCorrectionSite("1", "007", "003")])).ToList()
        );

    private void WritesReturn(Guid id, params bool[] results) =>
        _persistence
            .CorrectPayloadPathsAsync(
                id,
                Arg.Any<int>(),
                Arg.Any<IReadOnlyDictionary<string, BsonValue>>(),
                Arg.Any<IReadOnlyDictionary<string, BsonValue>>(),
                Arg.Any<WorkItemAuditEntry>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(results[0], results.Skip(1).ToArray());

    [Fact]
    public async Task A_concurrent_write_is_retried_on_the_fresh_version()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "007"), Item(id, 2, "007"));
        WritesReturn(id, false, true);

        var result = await Service().CorrectAsync(Request(id), User, TestContext.Current.CancellationToken);

        Assert.True(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Updated, Assert.Single(result.WorkItems).Outcome);
        await _persistence
            .Received(1)
            .CorrectPayloadPathsAsync(id, 2, Arg.Any<IReadOnlyDictionary<string, BsonValue>>(), Arg.Any<IReadOnlyDictionary<string, BsonValue>>(), Arg.Any<WorkItemAuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_concurrent_write_that_already_made_the_change_leaves_it_unchanged()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "007"), Item(id, 2, "003"));
        WritesReturn(id, false);

        var result = await Service().CorrectAsync(Request(id), User, TestContext.Current.CancellationToken);

        Assert.True(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Unchanged, Assert.Single(result.WorkItems).Outcome);
    }

    [Fact]
    public async Task A_concurrent_change_to_another_id_part_applies_the_batch_and_says_what_was_updated()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        _persistence.GetByIdAsync(first, Arg.Any<CancellationToken>()).Returns(Item(first, 1, "007"));
        _persistence.GetByIdAsync(second, Arg.Any<CancellationToken>()).Returns(Item(second, 1, "007"), Item(second, 2, "009"));
        WritesReturn(first, true);
        WritesReturn(second, false);

        var result = await Service().CorrectAsync(Request(first, second), User, TestContext.Current.CancellationToken);

        Assert.False(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Updated, result.WorkItems[0].Outcome);
        Assert.Equal(OrsIdCorrectionOutcomes.Conflict, result.WorkItems[1].Outcome);
    }

    [Fact]
    public async Task A_work_item_that_keeps_changing_gives_up_after_the_last_attempt()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "007"));
        WritesReturn(id, false);

        var result = await Service().CorrectAsync(Request(id), User, TestContext.Current.CancellationToken);

        Assert.False(result.Applied);
        var outcome = Assert.Single(result.WorkItems);
        Assert.Equal(OrsIdCorrectionOutcomes.Conflict, outcome.Outcome);
        Assert.Contains("kept changing", outcome.Detail);
        await _persistence
            .Received(OrsIdCorrectionService.MaxAttempts)
            .CorrectPayloadPathsAsync(id, Arg.Any<int>(), Arg.Any<IReadOnlyDictionary<string, BsonValue>>(), Arg.Any<IReadOnlyDictionary<string, BsonValue>>(), Arg.Any<WorkItemAuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_work_item_deleted_between_read_and_write_is_not_found()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "007"), (WorkItem?)null);
        WritesReturn(id, false);

        var result = await Service().CorrectAsync(Request(id), User, TestContext.Current.CancellationToken);

        Assert.False(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.NotFound, Assert.Single(result.WorkItems).Outcome);
    }

    [Fact]
    public async Task A_work_item_holding_none_of_the_sites_is_left_unchanged()
    {
        var id = Guid.NewGuid();
        var item = new WorkItem { Id = id, TypeId = "re-accreditation", StateId = "approved" };
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(item);

        var result = await Service().CorrectAsync(Request(id), User, TestContext.Current.CancellationToken);

        Assert.True(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Unchanged, Assert.Single(result.WorkItems).Outcome);
        await _persistence
            .DidNotReceiveWithAnyArgs()
            .CorrectPayloadPathsAsync(default, default, default!, default!, default!, TestContext.Current.CancellationToken);
    }
}
