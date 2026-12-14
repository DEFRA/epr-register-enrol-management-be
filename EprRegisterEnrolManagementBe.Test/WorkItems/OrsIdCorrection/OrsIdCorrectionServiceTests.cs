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

    private static WorkItem InYearItem(Guid id, string orsId)
    {
        var item = new WorkItem
        {
            Id = id,
            TypeId = "in-year-site",
            StateId = "approved",
            Version = 1,
        };
        item.ReplacePayload(new BsonDocument { ["site"] = new BsonDocument { ["siteId"] = "site-1", ["orsId"] = orsId } });
        return item;
    }

    private void MarkReturns(Guid id, params bool[] results) =>
        _persistence
            .MarkOrsIdRequestReversedAsync(id, Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(results[0], results.Skip(1).ToArray());

    [Fact]
    public async Task A_reversal_records_the_request_it_puts_back_on_a_work_item_it_finds_already_correct()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 4, "003"));
        MarkReturns(id, true);

        var result = await Service().CorrectAsync(Request(id) with { RequestId = "put-back-1", ReversalOf = "req-1" }, User, TestContext.Current.CancellationToken);

        Assert.True(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Unchanged, Assert.Single(result.WorkItems).Outcome);
        await _persistence.Received(1).MarkOrsIdRequestReversedAsync(id, 4, "req-1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_request_that_is_not_a_reversal_never_records_a_reversal()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "003"));

        await Service().CorrectAsync(Request(id), User, TestContext.Current.CancellationToken);

        await _persistence
            .DidNotReceiveWithAnyArgs()
            .MarkOrsIdRequestReversedAsync(default, default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_reversal_that_loses_its_record_to_the_original_re_reads_and_puts_the_original_back()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "003"), Item(id, 2, "007"));
        MarkReturns(id, false);
        WritesReturn(id, true);

        var result = await Service().CorrectAsync(Request(id) with { ReversalOf = "req-1" }, User, TestContext.Current.CancellationToken);

        Assert.True(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Updated, Assert.Single(result.WorkItems).Outcome);
    }

    [Fact]
    public async Task A_correction_put_back_before_it_arrived_changes_nothing()
    {
        var id = Guid.NewGuid();
        var item = Item(id, 5, "007");
        item.ReversedOrsIdRequests = ["req-1"];
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(item);

        var result = await Service().CorrectAsync(Request(id) with { RequestId = "req-1" }, User, TestContext.Current.CancellationToken);

        Assert.True(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Unchanged, Assert.Single(result.WorkItems).Outcome);
        await _persistence
            .DidNotReceiveWithAnyArgs()
            .CorrectPayloadPathsAsync(default, default, default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_slow_original_whose_write_loses_to_its_reversal_re_reads_and_applies_nothing()
    {
        var id = Guid.NewGuid();
        var reversed = Item(id, 2, "007");
        reversed.ReversedOrsIdRequests = ["req-1"];
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "007"), reversed);
        WritesReturn(id, false);

        var result = await Service().CorrectAsync(Request(id) with { RequestId = "req-1" }, User, TestContext.Current.CancellationToken);

        Assert.True(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Unchanged, Assert.Single(result.WorkItems).Outcome);
        await _persistence
            .Received(1)
            .CorrectPayloadPathsAsync(id, Arg.Any<int>(), Arg.Any<IReadOnlyDictionary<string, BsonValue>>(), Arg.Any<IReadOnlyDictionary<string, BsonValue>>(), Arg.Any<WorkItemAuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_in_year_item_named_by_two_sites_holding_its_id_is_a_conflict_not_an_error()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(InYearItem(id, "007"));
        var request = new OrsIdCorrectionRequest(
            "Admin data correction",
            "Re/Ex admin",
            [new OrsIdCorrectionWorkItem(id, [new OrsIdCorrectionSite("a", "007", "003"), new OrsIdCorrectionSite("b", "007", "004")])]
        );

        var result = await Service().CorrectAsync(request, User, TestContext.Current.CancellationToken);

        Assert.False(result.Applied);
        var outcome = Assert.Single(result.WorkItems);
        Assert.Equal(OrsIdCorrectionOutcomes.Conflict, outcome.Outcome);
        Assert.Contains("2 times", outcome.Detail);
    }

    // RA-867 review: as for one requested site holding neither ID, several sites none of which names the item's ID
    // are a conflict, not "unchanged" (README and docs/work-items.md say 409).
    [Fact]
    public async Task An_in_year_item_none_of_whose_requested_sites_names_its_id_is_a_conflict()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(InYearItem(id, "007"));
        var request = new OrsIdCorrectionRequest(
            "Admin data correction",
            "Re/Ex admin",
            [new OrsIdCorrectionWorkItem(id, [new OrsIdCorrectionSite("a", "001", "003"), new OrsIdCorrectionSite("b", "002", "004")])]
        );

        var result = await Service().CorrectAsync(request, User, TestContext.Current.CancellationToken);

        Assert.False(result.Applied);
        var outcome = Assert.Single(result.WorkItems);
        Assert.Equal(OrsIdCorrectionOutcomes.Conflict, outcome.Outcome);
        Assert.Contains("'007'", outcome.Detail);
        await _persistence
            .DidNotReceiveWithAnyArgs()
            .CorrectPayloadPathsAsync(default, default, default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_in_year_item_takes_only_the_requested_site_that_names_its_id()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(InYearItem(id, "007"));
        WritesReturn(id, true);
        var request = new OrsIdCorrectionRequest(
            "Admin data correction",
            "Re/Ex admin",
            [new OrsIdCorrectionWorkItem(id, [new OrsIdCorrectionSite("a", "007", "003"), new OrsIdCorrectionSite("b", "002", "004")])]
        );

        var result = await Service().CorrectAsync(request, User, TestContext.Current.CancellationToken);

        Assert.True(result.Applied);
        Assert.Equal(OrsIdCorrectionOutcomes.Updated, Assert.Single(result.WorkItems).Outcome);
    }

    [Fact]
    public async Task The_audit_entry_names_the_request_and_marks_a_reversal()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "007"));
        WorkItemAuditEntry? written = null;
        _persistence
            .CorrectPayloadPathsAsync(id, Arg.Any<int>(), Arg.Any<IReadOnlyDictionary<string, BsonValue>>(), Arg.Any<IReadOnlyDictionary<string, BsonValue>>(), Arg.Do<WorkItemAuditEntry>(e => written = e), Arg.Any<CancellationToken>())
            .Returns(true);

        await Service().CorrectAsync(Request(id) with { RequestId = "put-back-1", ReversalOf = "req-1" }, User, TestContext.Current.CancellationToken);

        Assert.NotNull(written);
        Assert.Equal(OrsIdCorrectionService.ReversalDisplayName, written.ActionDisplayName);
        Assert.Equal(OrsIdCorrectionService.AuditAction, written.Action);
        Assert.Equal("put-back-1", written.Details!["requestId"]);
        Assert.Equal("req-1", written.Details["reversalOf"]);
    }
}
