using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InterimSiteRenumbering;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InterimSiteRenumbering;

/// <summary>
/// RA-872: what <see cref="InterimSiteRenumberingService"/> does when another write lands between its read of a work
/// item and its write, and when it cannot tell whether a work item is closed. The endpoint tests cover everything else.
/// </summary>
public sealed class InterimSiteRenumberingServiceTests
{
    private static readonly ClaimsPrincipal User = new(
        new ClaimsIdentity([new Claim("user:id", "alice-1"), new Claim("user:name", "Alice Example")], "test")
    );

    private readonly IWorkItemPersistence _persistence = Substitute.For<IWorkItemPersistence>();
    private readonly IWorkItemRegistry _registry = Substitute.For<IWorkItemRegistry>();

    private InterimSiteRenumberingService Service(bool includeClosed = true) =>
        new(
            _persistence,
            _registry,
            Options.Create(new InterimSiteRenumberingOptions { IncludeClosed = includeClosed }),
            TimeProvider.System,
            NullLogger<InterimSiteRenumberingService>.Instance
        );

    private static WorkItem Item(Guid id, int version, string number)
    {
        var item = new WorkItem
        {
            Id = id,
            TypeId = "no-such-type",
            StateId = "approved",
            Version = version,
        };
        item.ReplacePayload(
            new BsonDocument
            {
                ["overseasSites"] = new BsonDocument
                {
                    ["sites"] = new BsonArray
                    {
                        new BsonDocument
                        {
                            ["siteId"] = 1,
                            ["interimSites"] = new BsonArray { new BsonDocument { ["siteId"] = 2, ["siteNumber"] = number } },
                        },
                    },
                },
            }
        );
        return item;
    }

    private static InterimSiteRenumberingRequest Request(Guid id) =>
        new("Migration renumbered it", "Domain model migration", [new InterimSiteRenumberingWorkItem(id, [new InterimSiteRenumberingSite("2", "SN-0101", "003")])]);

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
    public async Task Renumbering_AfterAConcurrentWrite_IsRetriedOnTheFreshVersion()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "SN-0101"), Item(id, 2, "SN-0101"));
        WritesReturn(id, false, true);

        var outcomes = await Service().RenumberAsync(Request(id), User, TestContext.Current.CancellationToken);

        Assert.Equal(InterimSiteRenumberingOutcomes.Updated, Assert.Single(outcomes).Outcome);
        await _persistence
            .Received(1)
            .CorrectPayloadPathsAsync(
                id,
                2,
                Arg.Any<IReadOnlyDictionary<string, BsonValue>>(),
                Arg.Any<IReadOnlyDictionary<string, BsonValue>>(),
                Arg.Any<WorkItemAuditEntry>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Renumbering_WhenTheConcurrentWriteAlreadyRenumbered_IsUnchanged()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "SN-0101"), Item(id, 2, "003"));
        WritesReturn(id, false);

        var outcomes = await Service().RenumberAsync(Request(id), User, TestContext.Current.CancellationToken);

        Assert.Equal(InterimSiteRenumberingOutcomes.Unchanged, Assert.Single(outcomes).Outcome);
    }

    [Fact]
    public async Task Renumbering_AWorkItemThatKeepsChanging_IsAConflictAfterTheLastAttempt()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "SN-0101"));
        WritesReturn(id, false);

        var outcomes = await Service().RenumberAsync(Request(id), User, TestContext.Current.CancellationToken);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(InterimSiteRenumberingOutcomes.Conflict, outcome.Outcome);
        Assert.Contains("kept changing", outcome.Detail);
        await _persistence
            .Received(InterimSiteRenumberingService.MaxAttempts)
            .CorrectPayloadPathsAsync(
                id,
                Arg.Any<int>(),
                Arg.Any<IReadOnlyDictionary<string, BsonValue>>(),
                Arg.Any<IReadOnlyDictionary<string, BsonValue>>(),
                Arg.Any<WorkItemAuditEntry>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Renumbering_AWorkItemWithNoKnownTemplate_IsAConflictWhenClosedItemsAreExcluded()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "SN-0101"));
        _registry.Find(Arg.Any<string>()).Returns((IWorkItemType?)null);

        var outcomes = await Service(includeClosed: false).RenumberAsync(Request(id), User, TestContext.Current.CancellationToken);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(InterimSiteRenumberingOutcomes.Conflict, outcome.Outcome);
        Assert.Contains("cannot be told", outcome.Detail);
        await _persistence
            .DidNotReceiveWithAnyArgs()
            .CorrectPayloadPathsAsync(default, default, default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Renumbering_TheWrite_IsGuardedOnTheIdAndNumberItRead()
    {
        var id = Guid.NewGuid();
        _persistence.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(Item(id, 1, "SN-0101"));
        WritesReturn(id, true);

        await Service().RenumberAsync(Request(id), User, TestContext.Current.CancellationToken);

        const string path = "payload.overseasSites.sites.0.interimSites.0";
        await _persistence
            .Received(1)
            .CorrectPayloadPathsAsync(
                id,
                1,
                Arg.Is<IReadOnlyDictionary<string, BsonValue>>(e =>
                    e.Count == 2 && e[$"{path}.siteNumber"] == "SN-0101" && e[$"{path}.siteId"] == 2
                ),
                Arg.Is<IReadOnlyDictionary<string, BsonValue>>(p => p.Count == 1 && p[$"{path}.siteNumber"] == "003"),
                Arg.Any<WorkItemAuditEntry>(),
                Arg.Any<CancellationToken>()
            );
    }
}
