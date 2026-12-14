using System.Security.Claims;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddOverseasSite;

/// <summary>
/// RA-698 (MBE-2 to MBE-5): the add-ORS query, resume (response) and
/// continue-review services, driven with substitutes for the engine and
/// persistence so each refusal and recovery path is exercised directly.
/// </summary>
public sealed class AddOverseasSiteQueryServicesTests
{
    private static readonly ClaimsPrincipal s_user = new(
        new ClaimsIdentity([new Claim("user:id", "alice-1"), new Claim("user:name", "Alice Example")], "test")
    );

    private static readonly DateTimeOffset s_now = new(2026, 7, 20, 9, 30, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BsonDocument SitePayload() =>
        new()
        {
            ["site"] = new BsonDocument
            {
                ["orsId"] = "ORS-1",
                ["siteName"] = "Old site",
                ["interimSites"] = new BsonArray
                {
                    new BsonDocument { ["siteId"] = 7, ["siteNumber"] = "I-001", ["siteName"] = "Old interim" },
                    new BsonDocument { ["siteId"] = 8, ["siteName"] = "No number" },
                },
            },
        };

    private static WorkItem QueriedItem(
        string queryActionId = "query-during-assessment",
        string? assignedToId = null,
        string? querierId = "bob-2",
        BsonDocument? payload = null,
        bool withQueryEntry = true,
        string typeId = AddOverseasSiteType.Id
    )
    {
        var workItem = new WorkItem
        {
            TypeId = typeId,
            StateId = "queried",
            AssignedToId = assignedToId,
            Payload = payload ?? SitePayload(),
        };
        if (withQueryEntry)
        {
            workItem.AuditLog.Add(
                new WorkItemAuditEntry
                {
                    Action = AddOverseasSiteQueryService.AuditAction,
                    ActionDisplayName = "Application queried",
                    CreatedAt = s_now.UtcDateTime.AddHours(-1),
                    CreatedBy = querierId,
                    CreatedByName = "Bob Querier",
                    Details = new Dictionary<string, string?> { ["actionId"] = queryActionId },
                }
            );
        }

        return workItem;
    }

    private sealed class Harness
    {
        public Harness(WorkItem? workItem, bool useDefaultTime = false)
        {
            WorkItem = workItem;
            Persistence = Substitute.For<IWorkItemPersistence>();
            Persistence.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(workItem);
            Persistence
                .SetPayloadFieldAsync(
                    Arg.Any<Guid>(),
                    Arg.Any<string>(),
                    Arg.Any<BsonValue>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(true);
            Engine = Substitute.For<IWorkItemService>();
            Engine
                .ApplyActionAsync(
                    Arg.Any<Guid>(),
                    Arg.Any<string>(),
                    Arg.Any<ClaimsPrincipal>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(_ => WorkItemActionResult.Success(workItem ?? new WorkItem { TypeId = AddOverseasSiteType.Id, StateId = "submitted" }));
            Engine
                .AssignAsync(
                    Arg.Any<Guid>(),
                    Arg.Any<string>(),
                    Arg.Any<string?>(),
                    Arg.Any<ClaimsPrincipal>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(_ => WorkItemActionResult.Success(workItem ?? new WorkItem { TypeId = AddOverseasSiteType.Id, StateId = "submitted" }));
            Audit = Substitute.For<IWorkItemAuditAppender>();
            Audit
                .AppendAsync(
                    Arg.Any<Guid>(),
                    Arg.Any<string>(),
                    Arg.Any<string>(),
                    Arg.Any<Dictionary<string, string?>>(),
                    Arg.Any<ClaimsPrincipal>(),
                    Arg.Any<CancellationToken>()
                )
                .Returns(true);
            var time = useDefaultTime ? null : new FakeTimeProvider(s_now);
            var queryTypes = new OverseasSiteQueryTypes([new(AddOverseasSiteType.Id)]);
            Resume = new AddOverseasSiteResumeService(
                Persistence,
                Engine,
                Audit,
                queryTypes,
                NullLogger<AddOverseasSiteResumeService>.Instance,
                time
            );
            Query = new AddOverseasSiteQueryService(
                Persistence,
                Engine,
                Audit,
                queryTypes,
                NullLogger<AddOverseasSiteQueryService>.Instance,
                time
            );
            Continue = new AddOverseasSiteContinueReviewService(
                Persistence,
                Engine,
                queryTypes,
                NullLogger<AddOverseasSiteContinueReviewService>.Instance
            );
        }

        public WorkItem? WorkItem { get; }
        public Guid Id => WorkItem?.Id ?? Guid.NewGuid();
        public IWorkItemPersistence Persistence { get; }
        public IWorkItemService Engine { get; }
        public IWorkItemAuditAppender Audit { get; }
        public AddOverseasSiteResumeService Resume { get; }
        public AddOverseasSiteQueryService Query { get; }
        public AddOverseasSiteContinueReviewService Continue { get; }
    }

    private static AddOverseasSiteResumeRequest Response(
        Dictionary<string, string?>? site = null,
        IReadOnlyList<AddOverseasSiteInterimSiteChange>? interimSites = null,
        IReadOnlyList<AddOverseasSiteBesFile>? besFiles = null,
        DateTime? submittedAt = null,
        IReadOnlyList<string>? removedBesFileIds = null
    ) =>
        new(
            new AddOverseasSiteResponder("Ada Operator", "ada@example.test", "Director"),
            submittedAt,
            site ?? new() { ["siteName"] = "New site" },
            interimSites,
            besFiles,
            removedBesFileIds
        );

    private static async Task<WorkItemActionResult> ResumeAsync(Harness h, AddOverseasSiteResumeRequest? request = null) =>
        await h.Resume.ResumeFromQueryAsync(h.Id, request ?? Response(), s_user, cancellationToken: Ct);

    // ------------------------------------------------------------ resume

    [Fact]
    public async Task Resume_without_a_work_item_is_not_found()
    {
        var result = await ResumeAsync(new Harness(null));

        Assert.Equal(WorkItemActionFailureCode.WorkItemNotFound, result.FailureCode);
    }

    [Fact]
    public async Task Resume_of_another_type_is_refused()
    {
        var item = QueriedItem(typeId: "some-other-type");

        var result = await ResumeAsync(new Harness(item));

        Assert.Equal(WorkItemActionFailureCode.UnknownAction, result.FailureCode);
    }

    [Theory]
    [InlineData("updated", true)]
    [InlineData("assessment-in-progress", true)]
    [InlineData("submitted", false)]
    public async Task Resume_of_an_item_that_is_not_queried_replays_or_conflicts(string stateId, bool replay)
    {
        var item = QueriedItem();
        item.StateId = stateId;
        item.Payload["site"]["siteName"] = "New site";
        var h = new Harness(item);

        var result = await ResumeAsync(h);

        Assert.Equal(replay, result.IsIdempotentReplay);
        Assert.Equal(replay, result.IsSuccess || result.IsIdempotentReplay);
        if (!replay)
        {
            Assert.Equal(WorkItemActionFailureCode.InvalidTransition, result.FailureCode);
        }

        await h.Engine.DidNotReceiveWithAnyArgs().ApplyActionAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    // A replay on an item that already left queried: identical is a no-op, a differing response is applied.

    private static WorkItem ResumedItem(string stateId = "updated")
    {
        var item = QueriedItem();
        item.StateId = stateId;
        item.Payload["site"]["siteName"] = "New site";
        item.Payload["site"]["interimSites"][0]["siteName"] = "New interim";
        item.Payload["site"]["besEvidence"] = new BsonDocument
        {
            ["files"] = new BsonArray { new BsonDocument { ["fileId"] = "f-1", ["filename"] = "first.pdf" } },
        };
        item.Payload["latestQueryResponse"] = new BsonDocument
        {
            ["respondedAt"] = s_now.UtcDateTime.AddMinutes(-5),
            ["siteChanges"] = new BsonDocument { ["siteName"] = new BsonDocument { ["from"] = "Old site", ["to"] = "New site" } },
            ["interimSiteChanges"] = new BsonArray(),
        };
        return item;
    }

    [Fact]
    public async Task An_identical_replay_with_a_fresh_timestamp_and_files_already_held_is_a_no_op()
    {
        var h = new Harness(ResumedItem());
        var request = Response(
            interimSites: [new(null, "I-001", new() { ["siteName"] = "New interim" }), new(99, "X-404", new() { ["siteName"] = "Nowhere" })],
            besFiles: [new("f-1", "first.pdf", null, "bes/f-1.pdf", null, null, null)],
            submittedAt: s_now.UtcDateTime.AddHours(1)
        );

        var result = await ResumeAsync(h, request);

        Assert.True(result.IsIdempotentReplay);
        await h.Persistence
            .DidNotReceiveWithAnyArgs()
            .SetPayloadFieldAsync(default, default!, default!, TestContext.Current.CancellationToken);
        await h.Audit
            .DidNotReceiveWithAnyArgs()
            .AppendAsync(default, default!, default!, default!, default!, TestContext.Current.CancellationToken);
        await h.Engine.DidNotReceiveWithAnyArgs().ApplyActionAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_replay_on_an_item_without_a_site_is_a_no_op()
    {
        var item = ResumedItem();
        item.Payload.Remove("site");
        var h = new Harness(item);

        var result = await ResumeAsync(h);

        Assert.True(result.IsIdempotentReplay);
    }

    [Theory]
    [InlineData("updated")]
    [InlineData("assessment-in-progress")]
    public async Task A_replay_that_differs_is_applied_stamped_and_audited_without_a_transition(string stateId)
    {
        var h = new Harness(ResumedItem(stateId));
        BsonDocument? site = null;
        BsonDocument? latest = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => site = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                "latestQueryResponse",
                Arg.Do<BsonValue>(v => latest = v.AsBsonDocument),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        var request = Response(
            site: new() { ["siteName"] = "New site", ["postcode"] = "AB1 2CD" },
            interimSites: [new(null, "I-001", new() { ["siteName"] = "Newer interim" }), new(99, "X-404", new() { ["siteName"] = "Nowhere" })],
            besFiles:
            [
                new("f-1", "first.pdf", null, "bes/f-1.pdf", null, null, null),
                new("f-2", "second.pdf", null, "bes/f-2.pdf", null, null, null),
            ]
        );

        var result = await ResumeAsync(h, request);

        Assert.True(result.IsSuccess);
        Assert.False(result.IsIdempotentReplay);
        await h.Engine.DidNotReceiveWithAnyArgs().ApplyActionAsync(default, default!, default!, TestContext.Current.CancellationToken);
        Assert.Equal("AB1 2CD", site!["postcode"].AsString);
        Assert.Equal("Newer interim", site["interimSites"][0]["siteName"].AsString);
        var files = site["besEvidence"]["files"].AsBsonArray;
        Assert.Equal(["f-1", "f-2"], files.Select(f => f["fileId"].AsString));
        Assert.Equal("Clean", files[1]["scanStatus"].AsString);
        // The original "from" of the round survives the second response.
        Assert.Equal("Old site", latest!["siteChanges"]["siteName"]["from"].AsString);
        Assert.Equal("AB1 2CD", latest["siteChanges"]["postcode"]["to"].AsString);
        Assert.Equal(2, latest["besEvidenceFiles"].AsBsonArray.Count);
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.ReplayAuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d =>
                    d["actionId"] == null
                    && d["fileReferences"] == "bes-evidence:f-1:first.pdf;bes-evidence:f-2:second.pdf"
                    && d["siteChanges"]!.Contains("AB1 2CD")
                    && d["unmatchedInterimSites"] == "X-404"
                ),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_replay_that_only_adds_a_BES_file_is_applied_and_survives_a_failed_audit_append()
    {
        var item = ResumedItem();
        item.Payload.Remove("latestQueryResponse");
        var h = new Harness(item);
        h.Audit
            .AppendAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, string?>>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(false);

        var result = await ResumeAsync(
            h,
            Response(besFiles: [new("f-2", "second.pdf", null, "bes/f-2.pdf", null, null, null)])
        );

        Assert.True(result.IsSuccess);
        await h.Persistence
            .Received(1)
            .SetPayloadFieldAsync(h.WorkItem!.Id, "latestQueryResponse", Arg.Any<BsonValue>(), Ct);
    }

    // A second tab deleted a BES file the operator backend had already sent: the replay carries its fileId in removedBesFileIds.

    private static WorkItem ItemWithSentFiles()
    {
        var item = ResumedItem();
        item.Payload["site"]["besEvidence"]["files"] = new BsonArray
        {
            new BsonDocument { ["fileId"] = "pre-1", ["filename"] = "pre-query.pdf" },
            new BsonDocument { ["fileId"] = "f-1", ["filename"] = "first.pdf" },
            new BsonDocument { ["fileId"] = "f-2", ["filename"] = "second.pdf" },
        };
        item.Payload["latestQueryResponse"]["besEvidenceFiles"] = new BsonArray
        {
            new BsonDocument { ["fileId"] = "f-1" },
            new BsonDocument { ["fileId"] = "f-2" },
            42,
            new BsonDocument { ["filename"] = "no-id" },
        };
        return item;
    }

    private static AddOverseasSiteResumeRequest Removal(params string[] ids) =>
        Response(
            besFiles: [new("f-2", "second.pdf", null, "bes/f-2.pdf", null, null, null)],
            removedBesFileIds: ids
        );

    [Fact]
    public async Task A_replay_that_removes_a_sent_BES_file_drops_it_from_the_site_and_the_stamp_and_audits_it()
    {
        var h = new Harness(ItemWithSentFiles());
        BsonDocument? site = null;
        BsonDocument? latest = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => site = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                "latestQueryResponse",
                Arg.Do<BsonValue>(v => latest = v.AsBsonDocument),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);

        var result = await ResumeAsync(h, Removal("f-1"));

        Assert.True(result.IsSuccess);
        Assert.False(result.IsIdempotentReplay);
        await h.Engine.DidNotReceiveWithAnyArgs().ApplyActionAsync(default, default!, default!, TestContext.Current.CancellationToken);
        Assert.Equal(["pre-1", "f-2"], site!["besEvidence"]["files"].AsBsonArray.Select(f => f["fileId"].AsString));
        Assert.Equal(["f-2"], latest!["besEvidenceFiles"].AsBsonArray.Select(f => f["fileId"].AsString));
        // The round's original "from" survives a removal-only replay.
        Assert.Equal("Old site", latest["siteChanges"]["siteName"]["from"].AsString);
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.ReplayAuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d => d["removedFileReferences"] == "bes-evidence:f-1"),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_replay_that_lists_a_removed_file_among_the_files_does_not_stamp_it()
    {
        var h = new Harness(ItemWithSentFiles());
        BsonDocument? latest = null;
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                "latestQueryResponse",
                Arg.Do<BsonValue>(v => latest = v.AsBsonDocument),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        var request = Response(
            besFiles:
            [
                new("f-1", "first.pdf", null, "bes/f-1.pdf", null, null, null),
                new("f-2", "second.pdf", null, "bes/f-2.pdf", null, null, null),
            ],
            removedBesFileIds: ["f-1"]
        );

        await ResumeAsync(h, request);

        Assert.Equal(["f-2"], latest!["besEvidenceFiles"].AsBsonArray.Select(f => f["fileId"].AsString));
    }

    [Fact]
    public async Task Replaying_the_same_removal_again_is_a_no_op()
    {
        var item = ItemWithSentFiles();
        item.Payload["site"]["besEvidence"]["files"].AsBsonArray.RemoveAt(1);
        item.Payload["latestQueryResponse"]["besEvidenceFiles"] = new BsonArray { new BsonDocument { ["fileId"] = "f-2" } };
        var h = new Harness(item);

        var result = await ResumeAsync(h, Removal("f-1"));

        Assert.True(result.IsIdempotentReplay);
        await h.Persistence
            .DidNotReceiveWithAnyArgs()
            .SetPayloadFieldAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_replay_never_removes_a_file_that_predates_the_query_or_an_unknown_one()
    {
        var h = new Harness(ItemWithSentFiles());

        var result = await ResumeAsync(h, Removal("pre-1", "never-held", "f-1-typo"));

        Assert.True(result.IsIdempotentReplay);
        await h.Persistence
            .DidNotReceiveWithAnyArgs()
            .SetPayloadFieldAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_removal_is_ignored_when_there_is_no_response_this_round_or_no_file_list(bool noFileList)
    {
        var item = ItemWithSentFiles();
        if (noFileList)
        {
            item.Payload["site"]["besEvidence"] = new BsonDocument();
        }
        else
        {
            item.Payload["latestQueryResponse"]["respondedAt"] = s_now.UtcDateTime.AddHours(-3);
        }

        var h = new Harness(item);

        var result = await ResumeAsync(h, Response(removedBesFileIds: ["f-1"]));

        Assert.True(result.IsIdempotentReplay);
    }

    [Fact]
    public async Task A_removal_on_a_site_without_BES_evidence_is_ignored()
    {
        var item = ItemWithSentFiles();
        item.Payload["site"].AsBsonDocument.Remove("besEvidence");
        var h = new Harness(item);

        var result = await ResumeAsync(h, Response(removedBesFileIds: ["f-1"]));

        Assert.True(result.IsIdempotentReplay);
    }

    [Fact]
    public async Task A_replay_on_an_item_with_no_query_entry_is_applied_without_merging_a_prior_response()
    {
        var item = ResumedItem();
        item.AuditLog.Clear();
        var h = new Harness(item);

        var result = await ResumeAsync(h, Response(site: new() { ["postcode"] = "AB1 2CD" }));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task A_replay_whose_payload_write_misses_is_not_found()
    {
        var h = new Harness(ResumedItem());
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<BsonValue>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await ResumeAsync(h, Response(site: new() { ["postcode"] = "AB1 2CD" }));

        Assert.Equal(WorkItemActionFailureCode.WorkItemNotFound, result.FailureCode);
        await h.Audit
            .DidNotReceiveWithAnyArgs()
            .AppendAsync(default, default!, default!, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_replay_returns_the_work_item_as_it_stands_when_the_re_read_finds_nothing()
    {
        var h = new Harness(ResumedItem());
        h.Persistence.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(h.WorkItem, (WorkItem?)null);

        var result = await ResumeAsync(h, Response(site: new() { ["postcode"] = "AB1 2CD" }));

        Assert.True(result.IsSuccess);
        Assert.Same(h.WorkItem, result.WorkItem);
    }

    [Theory]
    [InlineData(false, "query-during-assessment")]
    [InlineData(true, "not-a-query-action")]
    public async Task Resume_without_a_resolvable_query_entry_is_refused(bool withEntry, string actionId)
    {
        var item = QueriedItem(queryActionId: actionId, withQueryEntry: withEntry);

        var result = await ResumeAsync(new Harness(item));

        Assert.Equal(WorkItemActionFailureCode.InvalidTransition, result.FailureCode);
        Assert.Contains("could not be resolved", result.Message);
    }

    [Fact]
    public async Task Resume_of_an_item_with_no_site_is_refused()
    {
        var result = await ResumeAsync(new Harness(QueriedItem(payload: new BsonDocument())));

        Assert.Equal(WorkItemActionFailureCode.InvalidTransition, result.FailureCode);
        Assert.Contains("payload.site", result.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Resume_whose_payload_write_misses_is_not_found(int failingWrite)
    {
        var h = new Harness(QueriedItem());
        var calls = 0;
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<BsonValue>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => ++calls != failingWrite);

        var result = await ResumeAsync(h);

        Assert.Equal(WorkItemActionFailureCode.WorkItemNotFound, result.FailureCode);
        await h.Engine.DidNotReceiveWithAnyArgs().ApplyActionAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Resume_whose_transition_fails_returns_the_failure_without_an_audit_entry()
    {
        var h = new Harness(QueriedItem());
        h.Engine
            .ApplyActionAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(WorkItemActionResult.Failure(WorkItemActionFailureCode.ConcurrencyConflict, "raced"));

        var result = await ResumeAsync(h);

        Assert.Equal(WorkItemActionFailureCode.ConcurrencyConflict, result.FailureCode);
        Assert.Empty(h.Audit.ReceivedCalls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_response_changing_the_site_and_interim_sites_is_applied_and_audited(bool defaultTime)
    {
        var h = new Harness(QueriedItem(), defaultTime);
        var request = Response(
            site: new() { ["siteName"] = "New site", ["addressLine1"] = null },
            interimSites:
            [
                new(null, "i-001", new() { ["siteName"] = "New interim" }),
                new(8, null, new() { ["postcode"] = "AB1 2CD" }),
                new(99, "X-404", new() { ["siteName"] = "Nowhere" }),
                new(null, null, null),
            ],
            besFiles: [new("f-1", "evidence.pdf", null, "bes/f-1.pdf", null, null, null)],
            submittedAt: defaultTime ? null : s_now.UtcDateTime
        );

        var result = await ResumeAsync(h, request);

        Assert.True(result.IsSuccess);
        await h.Engine.Received(1).ApplyActionAsync(h.WorkItem!.Id, "resume-during-assessment", s_user, Ct);
        await h.Persistence
            .Received(1)
            .SetPayloadFieldAsync(
                h.WorkItem.Id,
                "site",
                Arg.Is<BsonValue>(v =>
                    v.AsBsonDocument["siteName"] == "New site"
                    && v.AsBsonDocument["interimSites"].AsBsonArray[0]["siteName"] == "New interim"
                    && v.AsBsonDocument["interimSites"].AsBsonArray[1]["postcode"] == "AB1 2CD"
                ),
                Arg.Any<CancellationToken>()
            );
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d =>
                    d["actionId"] == "resume-during-assessment"
                    && d["unmatchedInterimSites"] == "X-404,"
                    && d["fileReferences"] == "bes-evidence:f-1:evidence.pdf"
                    && d["responderEmail"] == "ada@example.test"
                ),
                s_user,
                CancellationToken.None
            );
    }

    // RA-872: the domain model migration can renumber an interim site (SN-0101 becomes 001) but keeps its id, so once
    // the operator backend reads from the model, a response names it by a number this item has never held.
    private static WorkItem QueriedItemWithRenumberedInterimSite()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSites"][0]["siteNumber"] = "SN-0101";
        return item;
    }

    private static BsonDocument? CaptureLatestResponse(Harness h)
    {
        var holder = new BsonDocument();
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                "latestQueryResponse",
                Arg.Do<BsonValue>(v => holder["latest"] = v.AsBsonDocument),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        return holder;
    }

    // The item keeps the number it was submitted with, so its record of the answer does too.
    [Fact]
    public async Task A_response_naming_an_interim_site_by_a_new_number_is_matched_on_its_id()
    {
        var h = new Harness(QueriedItemWithRenumberedInterimSite());
        BsonDocument? saved = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);
        var holder = CaptureLatestResponse(h);

        var result = await ResumeAsync(h, Response(interimSites: [new(7, "001", new() { ["siteName"] = "New interim" })]));

        Assert.True(result.IsSuccess);
        Assert.Equal("New interim", saved!["interimSites"][0]["siteName"].AsString);
        var answer = Assert.Single(holder!["latest"]["interimSiteChanges"].AsBsonArray);
        Assert.Equal(7, answer["siteId"].AsInt32);
        Assert.Equal("SN-0101", answer["siteNumber"].AsString);
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d => d["unmatchedInterimSites"] == ""),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_resend_naming_an_interim_site_by_a_new_number_merges_with_the_earlier_answer_to_it()
    {
        var item = QueriedItemWithRenumberedInterimSite();
        item.Payload["site"]["interimSites"][0]["siteName"] = "New interim";
        item.Payload["latestQueryResponse"] = new BsonDocument
        {
            ["respondedAt"] = s_now.UtcDateTime,
            ["siteChanges"] = new BsonDocument(),
            ["interimSiteChanges"] = new BsonArray
            {
                new BsonDocument
                {
                    ["siteId"] = 7,
                    ["siteNumber"] = "SN-0101",
                    ["changes"] = new BsonDocument { ["siteName"] = new BsonDocument { ["from"] = "Old interim", ["to"] = "New interim" } },
                },
            },
        };
        var h = new Harness(item);
        var holder = CaptureLatestResponse(h);

        var result = await ResumeAsync(h, Response(interimSites: [new(7, "001", new() { ["siteName"] = "Newer interim" })]));

        Assert.True(result.IsSuccess);
        var answer = Assert.Single(holder!["latest"]["interimSiteChanges"].AsBsonArray);
        Assert.Equal("SN-0101", answer["siteNumber"].AsString);
        Assert.Equal("Old interim", answer["changes"]["siteName"]["from"].AsString);
        Assert.Equal("Newer interim", answer["changes"]["siteName"]["to"].AsString);
    }

    // When both sides have an id, the id decides: a matching number does not make a different site the same one.
    [Fact]
    public async Task A_response_whose_id_differs_is_unmatched_even_when_its_number_matches()
    {
        var h = new Harness(QueriedItem());

        await ResumeAsync(h, Response(interimSites: [new(99, "I-001", new() { ["siteName"] = "Someone else's" })]));

        await h.Persistence
            .Received(1)
            .SetPayloadFieldAsync(
                h.WorkItem!.Id,
                "site",
                Arg.Is<BsonValue>(v => v.AsBsonDocument["interimSites"].AsBsonArray[0]["siteName"] == "Old interim"),
                Arg.Any<CancellationToken>()
            );
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d => d["unmatchedInterimSites"] == "I-001"),
                s_user,
                CancellationToken.None
            );
    }

    // The id is looked for across the whole list before any number is: a legacy interim site with no id and the same
    // number, listed first, must not take a change meant for the site that has the id.
    [Fact]
    public async Task A_response_is_matched_on_an_id_anywhere_in_the_list_before_any_number()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSites"] = new BsonArray
        {
            new BsonDocument { ["siteNumber"] = "001", ["siteName"] = "Legacy, no id" },
            new BsonDocument { ["siteId"] = 7, ["siteNumber"] = "SN-0101", ["siteName"] = "Has the id" },
        };
        var h = new Harness(item);
        BsonDocument? saved = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);

        await ResumeAsync(h, Response(interimSites: [new(7, "001", new() { ["siteName"] = "Answered" })]));

        Assert.Equal("Legacy, no id", saved!["interimSites"][0]["siteName"].AsString);
        Assert.Equal("Answered", saved["interimSites"][1]["siteName"].AsString);
    }

    // With no site holding the id, the number still finds a legacy site that has none.
    [Fact]
    public async Task A_response_whose_id_no_site_holds_falls_back_to_the_number()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSites"] = new BsonArray
        {
            new BsonDocument { ["siteId"] = 8, ["siteNumber"] = "002", ["siteName"] = "Other site" },
            new BsonDocument { ["siteNumber"] = "001", ["siteName"] = "Legacy, no id" },
        };
        var h = new Harness(item);
        BsonDocument? saved = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);

        await ResumeAsync(h, Response(interimSites: [new(7, "001", new() { ["siteName"] = "Answered" })]));

        Assert.Equal("Other site", saved!["interimSites"][0]["siteName"].AsString);
        Assert.Equal("Answered", saved["interimSites"][1]["siteName"].AsString);
    }

    // An earlier answer recorded without an id (or in another case) is the same site as a later one with it.
    [Fact]
    public async Task An_earlier_answer_recorded_without_an_id_merges_with_the_later_answer_to_that_site()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSites"][0]["siteName"] = "New interim";
        item.Payload["latestQueryResponse"] = new BsonDocument
        {
            ["respondedAt"] = s_now.UtcDateTime,
            ["siteChanges"] = new BsonDocument(),
            ["interimSiteChanges"] = new BsonArray
            {
                new BsonDocument
                {
                    ["siteId"] = BsonNull.Value,
                    ["siteNumber"] = "i-001",
                    ["changes"] = new BsonDocument { ["siteName"] = new BsonDocument { ["from"] = "Old interim", ["to"] = "New interim" } },
                },
            },
        };
        var h = new Harness(item);
        var holder = CaptureLatestResponse(h);

        await ResumeAsync(h, Response(interimSites: [new(7, "I-001", new() { ["siteName"] = "Newer interim" })]));

        var answer = Assert.Single(holder!["latest"]["interimSiteChanges"].AsBsonArray);
        Assert.Equal(7, answer["siteId"].AsInt32);
        Assert.Equal("I-001", answer["siteNumber"].AsString);
        Assert.Equal("Old interim", answer["changes"]["siteName"]["from"].AsString);
    }

    // RA-667: an answer to an interim site the request adds corrects that addition's proposed details.
    [Fact]
    public async Task A_response_changing_an_added_interim_site_updates_its_proposed_details()
    {
        var changeId = Guid.NewGuid();
        var item = QueriedItem();
        item.Payload["site"]["interimSiteChanges"] = new BsonArray
        {
            new BsonDocument { ["changeId"] = Guid.NewGuid().ToString(), ["action"] = "change", ["proposed"] = new BsonDocument { ["siteName"] = "Other" } },
            new BsonDocument
            {
                ["changeId"] = changeId.ToString(),
                ["action"] = "add",
                ["proposed"] = new BsonDocument { ["siteName"] = "Added hub", ["country"] = "Belgium" },
            },
        };
        var h = new Harness(item);
        BsonDocument? saved = null;
        BsonDocument? stamped = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                AddOverseasSiteResumeService.LatestResponsePayloadField,
                Arg.Do<BsonValue>(v => stamped = v.AsBsonDocument),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);

        var result = await ResumeAsync(
            h,
            Response(site: new(), interimSites: [new(null, null, new() { ["siteName"] = "Added hub corrected" }, changeId)])
        );

        Assert.True(result.IsSuccess);
        var changes = saved!["interimSiteChanges"].AsBsonArray;
        Assert.Equal("Added hub corrected", changes[1]["proposed"]["siteName"].AsString);
        Assert.Equal("Belgium", changes[1]["proposed"]["country"].AsString);
        Assert.Equal("Other", changes[0]["proposed"]["siteName"].AsString);
        Assert.Equal("Old interim", saved["interimSites"][0]["siteName"].AsString);
        var stampedChange = stamped!["interimSiteChanges"][0];
        Assert.Equal(changeId.ToString(), stampedChange["changeId"].AsString);
        Assert.Equal("Added hub", stampedChange["changes"]["siteName"]["from"].AsString);
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d =>
                    d["interimSiteChanges"]!.Contains(changeId.ToString()) && d["unmatchedInterimSites"] == ""
                ),
                s_user,
                CancellationToken.None
            );
    }

    // RA-667: an existing interim site the request changes is shown (and answered) at its proposed details, so an
    // answer to it corrects those, not the ORS's record of it.
    [Fact]
    public async Task A_response_changing_an_interim_site_the_request_changes_updates_that_changes_proposed_details()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSiteChanges"] = new BsonArray
        {
            new BsonDocument
            {
                ["changeId"] = Guid.NewGuid().ToString(),
                ["action"] = "change",
                ["interimSiteId"] = 7,
                ["proposed"] = new BsonDocument { ["siteName"] = "Requested interim", ["country"] = "Belgium" },
            },
        };
        var h = new Harness(item);
        BsonDocument? saved = null;
        BsonDocument? stamped = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                AddOverseasSiteResumeService.LatestResponsePayloadField,
                Arg.Do<BsonValue>(v => stamped = v.AsBsonDocument),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);

        var result = await ResumeAsync(
            h,
            Response(site: new(), interimSites: [new(7, "I-001", new() { ["siteName"] = "Answered interim" })])
        );

        Assert.True(result.IsSuccess);
        var proposed = saved!["interimSiteChanges"][0]["proposed"];
        Assert.Equal("Answered interim", proposed["siteName"].AsString);
        Assert.Equal("Belgium", proposed["country"].AsString);
        Assert.Equal("Old interim", saved["interimSites"][0]["siteName"].AsString);
        var stampedChange = stamped!["interimSiteChanges"][0];
        Assert.Equal("I-001", stampedChange["siteNumber"].AsString);
        Assert.Equal("Requested interim", stampedChange["changes"]["siteName"]["from"].AsString);
    }

    // RA-856 AC02B: the interim sites the operator adds and removes in the response go onto the request's own interim
    // site changes, tagged with the query round so a later send of the round replaces them.
    private static string Round() => s_now.UtcDateTime.AddHours(-1).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private static AddOverseasSiteAddedInterimSite AddedHub(Guid changeId, List<string>? codes = null) =>
        new(
            changeId,
            new AddOverseasSiteInterimDetails(
                "Spain",
                "Valencia Hub",
                "1 Calle Mayor",
                null,
                "Valencia",
                null,
                null,
                "Ana Lopez",
                "ana@example.test",
                "+34 600 000 000",
                codes ?? ["R12"]
            )
        );

    private static AddOverseasSiteResumeRequest StructureResponse(
        IReadOnlyList<AddOverseasSiteAddedInterimSite>? added = null,
        IReadOnlyList<AddOverseasSiteRemovedInterimSite>? removed = null
    ) =>
        new(
            new AddOverseasSiteResponder("Ada Operator", "ada@example.test", "Director"),
            null,
            new(),
            null,
            null,
            null,
            added,
            removed
        );

    private static Harness StructureHarness(
        WorkItem item,
        out Func<BsonDocument?> saved,
        out Func<BsonDocument?> stamped
    )
    {
        var h = new Harness(item);
        BsonDocument? savedSite = null;
        BsonDocument? stampedResponse = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => savedSite = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                AddOverseasSiteResumeService.LatestResponsePayloadField,
                Arg.Do<BsonValue>(v => stampedResponse = v.AsBsonDocument),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);
        saved = () => savedSite;
        stamped = () => stampedResponse;
        return h;
    }

    [Fact]
    public async Task A_response_adding_an_interim_site_appends_an_add_entry_tagged_with_the_round()
    {
        var changeId = Guid.NewGuid();
        var h = StructureHarness(QueriedItem(), out var saved, out var stamped);

        var result = await ResumeAsync(h, StructureResponse(added: [AddedHub(changeId)]));

        Assert.True(result.IsSuccess);
        var entry = Assert.Single(saved()!["interimSiteChanges"].AsBsonArray).AsBsonDocument;
        Assert.Equal("add", entry["action"].AsString);
        Assert.Equal(changeId.ToString(), entry["changeId"].AsString);
        Assert.Equal(Round(), entry["inQueryResponse"].AsString);
        Assert.Equal("Valencia Hub", entry["proposed"]["siteName"].AsString);
        Assert.Equal(["R12"], entry["proposed"]["operationCodes"].AsBsonArray.Select(c => c.AsString));
        var recorded = Assert.Single(stamped()!["addedInterimSites"].AsBsonArray).AsBsonDocument;
        Assert.Equal(changeId.ToString(), recorded["changeId"].AsString);
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d => d["addedInterimSites"]!.Contains(changeId.ToString())),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_response_removing_an_existing_interim_site_replaces_the_requests_change_to_it_with_a_removal()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSiteChanges"] = new BsonArray
        {
            new BsonDocument
            {
                ["changeId"] = Guid.NewGuid().ToString(),
                ["action"] = "change",
                ["interimSiteId"] = 7,
                ["proposed"] = new BsonDocument { ["siteName"] = "Requested interim" },
            },
        };
        var h = StructureHarness(item, out var saved, out _);

        var result = await ResumeAsync(h, StructureResponse(removed: [new(7, "I-001", null)]));

        Assert.True(result.IsSuccess);
        var entry = Assert.Single(saved()!["interimSiteChanges"].AsBsonArray).AsBsonDocument;
        Assert.Equal("remove", entry["action"].AsString);
        Assert.Equal(7, entry["interimSiteId"].AsInt32);
        Assert.Equal(Round(), entry["inQueryResponse"].AsString);
        Assert.Equal("Requested interim", entry["replaced"]["proposed"]["siteName"].AsString);
    }

    [Fact]
    public async Task A_response_removing_an_interim_site_the_request_adds_flags_its_add_entry()
    {
        var addId = Guid.NewGuid();
        var item = QueriedItem();
        item.Payload["site"]["interimSiteChanges"] = new BsonArray
        {
            new BsonDocument
            {
                ["changeId"] = addId.ToString(),
                ["action"] = "add",
                ["proposed"] = new BsonDocument { ["siteName"] = "Added hub" },
            },
        };
        var h = StructureHarness(item, out var saved, out _);

        var result = await ResumeAsync(h, StructureResponse(removed: [new(null, null, addId)]));

        Assert.True(result.IsSuccess);
        var entry = Assert.Single(saved()!["interimSiteChanges"].AsBsonArray).AsBsonDocument;
        Assert.Equal("add", entry["action"].AsString);
        Assert.Equal(Round(), entry["removedInQueryResponse"].AsString);
    }

    // The response is cumulative: what an earlier send of this round put on the request is replaced by this one's.
    [Fact]
    public async Task A_later_send_of_the_round_replaces_what_an_earlier_one_did_and_restores_a_replaced_change()
    {
        var replaced = new BsonDocument
        {
            ["changeId"] = Guid.NewGuid().ToString(),
            ["action"] = "change",
            ["interimSiteId"] = 7,
            ["proposed"] = new BsonDocument { ["siteName"] = "Requested interim" },
        };
        var item = QueriedItem();
        item.Payload["site"]["interimSiteChanges"] = new BsonArray
        {
            new BsonDocument
            {
                ["changeId"] = Guid.NewGuid().ToString(),
                ["action"] = "remove",
                ["interimSiteId"] = 7,
                ["inQueryResponse"] = Round(),
                ["replaced"] = replaced,
            },
            new BsonDocument
            {
                ["changeId"] = Guid.NewGuid().ToString(),
                ["action"] = "add",
                ["proposed"] = new BsonDocument { ["siteName"] = "Earlier hub" },
                ["inQueryResponse"] = Round(),
            },
        };
        var h = StructureHarness(item, out var saved, out _);

        var result = await ResumeAsync(h, StructureResponse(added: [AddedHub(Guid.NewGuid())]));

        Assert.True(result.IsSuccess);
        var entries = saved()!["interimSiteChanges"].AsBsonArray.Select(e => e.AsBsonDocument).ToList();
        Assert.Equal(2, entries.Count);
        Assert.Equal("change", entries[0]["action"].AsString);
        Assert.Equal("Requested interim", entries[0]["proposed"]["siteName"].AsString);
        Assert.Equal("Valencia Hub", entries[1]["proposed"]["siteName"].AsString);
    }

    [Fact]
    public async Task What_an_earlier_round_did_to_the_interim_sites_is_left_as_the_regulators()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSiteChanges"] = new BsonArray
        {
            new BsonDocument
            {
                ["changeId"] = Guid.NewGuid().ToString(),
                ["action"] = "add",
                ["proposed"] = new BsonDocument { ["siteName"] = "Round one hub" },
                ["inQueryResponse"] = "2020-01-01T00:00:00.0000000Z",
            },
        };
        var h = StructureHarness(item, out var saved, out _);

        var result = await ResumeAsync(h, StructureResponse(added: [AddedHub(Guid.NewGuid())]));

        Assert.True(result.IsSuccess);
        Assert.Equal(2, saved()!["interimSiteChanges"].AsBsonArray.Count);
    }

    // RA-856 AC02B: an interim site's recycling operations are sent comma-joined and held as a list.
    [Fact]
    public async Task A_response_changing_an_interim_sites_country_and_operations_writes_them_to_the_site()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSites"][0]["country"] = "Belgium";
        item.Payload["site"]["interimSites"][0]["operationCodes"] = new BsonArray { "R12" };
        var h = StructureHarness(item, out var saved, out var stamped);

        var result = await ResumeAsync(
            h,
            Response(
                site: new(),
                interimSites: [new(7, "I-001", new() { ["country"] = "France", ["operationCodes"] = "R12,R4" })]
            )
        );

        Assert.True(result.IsSuccess);
        var interim = saved()!["interimSites"][0];
        Assert.Equal("France", interim["country"].AsString);
        Assert.Equal(["R12", "R4"], interim["operationCodes"].AsBsonArray.Select(c => c.AsString));
        var change = stamped()!["interimSiteChanges"][0]["changes"];
        Assert.Equal("R12", change["operationCodes"]["from"].AsString);
        Assert.Equal("R12,R4", change["operationCodes"]["to"].AsString);
    }

    // RA-667: an interim site the request removes can't be answered, so a change to it is recorded as unmatched.
    [Fact]
    public async Task A_response_for_an_interim_site_the_request_removes_is_unmatched()
    {
        var item = QueriedItem();
        item.Payload["site"]["interimSiteChanges"] = new BsonArray
        {
            new BsonDocument { ["changeId"] = Guid.NewGuid().ToString(), ["action"] = "remove", ["interimSiteId"] = 7 },
        };
        var h = new Harness(item);
        BsonDocument? saved = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await ResumeAsync(
            h,
            Response(
                site: new() { ["siteName"] = "New site" },
                interimSites: [new(7, "I-001", new() { ["siteName"] = "Answered interim" })]
            )
        );

        Assert.True(result.IsSuccess);
        Assert.Equal("Old interim", saved!["interimSites"][0]["siteName"].AsString);
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d => d["unmatchedInterimSites"] == "I-001"),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_response_for_an_added_interim_site_the_request_does_not_add_is_unmatched()
    {
        var h = new Harness(QueriedItem());
        var changeId = Guid.NewGuid();

        var result = await ResumeAsync(
            h,
            Response(interimSites: [new(null, null, new() { ["siteName"] = "Nowhere" }, changeId)])
        );

        Assert.True(result.IsSuccess);
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d => d["unmatchedInterimSites"] == changeId.ToString()),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_rejected_loads_answer_updates_the_submitted_repatriatedLoads_key_and_keeps_the_wire_key_in_the_audit()
    {
        var item = QueriedItem();
        item.Payload["site"]["repatriatedLoads"] = "Old text";
        var h = new Harness(item);
        BsonDocument? saved = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await ResumeAsync(
            h,
            Response(site: new() { ["rejectedLoadsArrangements"] = "New text" })
        );

        Assert.True(result.IsSuccess);
        Assert.Equal("New text", saved!["repatriatedLoads"].AsString);
        Assert.False(saved.Contains("rejectedLoadsArrangements"));
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d =>
                    d["siteChanges"]!.Contains("\"rejectedLoadsArrangements\":{\"from\":\"Old text\",\"to\":\"New text\"}")
                ),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_rejected_loads_answer_replaces_a_legacy_rejectedLoadsArrangements_payload_key()
    {
        var item = QueriedItem();
        item.Payload["site"]["rejectedLoadsArrangements"] = "Legacy text";
        var h = new Harness(item);
        BsonDocument? saved = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);

        await ResumeAsync(h, Response(site: new() { ["rejectedLoadsArrangements"] = "New text" }));

        Assert.Equal("New text", saved!["repatriatedLoads"].AsString);
        Assert.False(saved.Contains("rejectedLoadsArrangements"));
    }

    [Fact]
    public async Task New_BES_files_are_appended_to_the_site_and_deduplicated_by_file_id()
    {
        var item = QueriedItem();
        item.Payload["site"]["besEvidence"] = new BsonDocument
        {
            ["files"] = new BsonArray { new BsonDocument { ["fileId"] = "f-1", ["filename"] = "first.pdf" }, new BsonDocument { ["filename"] = "no id" } },
        };
        var h = new Harness(item);
        BsonDocument? saved = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);

        await ResumeAsync(
            h,
            Response(
                besFiles:
                [
                    new("f-1", "first.pdf", null, "bes/f-1.pdf", null, null, null),
                    new("f-2", "second.pdf", "application/pdf", "bes/f-2.pdf", "bucket", "2026-01-01", "2027-01-01"),
                ]
            )
        );

        var files = saved!["besEvidence"]["files"].AsBsonArray;
        Assert.Equal(3, files.Count);
        Assert.Equal("first.pdf", files[0]["filename"].AsString);
        Assert.Equal("f-2", files[2]["fileId"].AsString);
        Assert.Equal("2027-01-01", files[2]["besEvidenceExpiryDate"].AsString);
        Assert.Equal("Clean", files[2]["scanStatus"].AsString);
        Assert.False(files[0].AsBsonDocument.Contains("scanStatus"));
    }

    [Fact]
    public async Task BES_files_create_the_evidence_section_when_the_site_has_a_malformed_one()
    {
        var item = QueriedItem();
        item.Payload["site"]["besEvidence"] = "not a document";
        var h = new Harness(item);
        BsonDocument? saved = null;
        h.Persistence
            .SetPayloadFieldAsync(Arg.Any<Guid>(), "site", Arg.Do<BsonValue>(v => saved = v.AsBsonDocument), Arg.Any<CancellationToken>())
            .Returns(true);

        await ResumeAsync(h, Response(besFiles: [new("f-9", "n.pdf", null, "bes/f-9.pdf", null, null, null)]));

        Assert.Equal("f-9", saved!["besEvidence"]["files"][0]["fileId"].AsString);
    }

    private static BsonDocument PriorResponse(DateTime respondedAt) =>
        new()
        {
            ["respondedAt"] = respondedAt,
            ["siteChanges"] = new BsonDocument
            {
                ["siteName"] = new BsonDocument { ["from"] = "Old site", ["to"] = "New site" },
                ["postcode"] = new BsonDocument { ["from"] = "X", ["to"] = "X" },
                ["bad"] = "not a change",
            },
            ["interimSiteChanges"] = new BsonArray
            {
                new BsonDocument
                {
                    ["siteId"] = BsonNull.Value,
                    ["siteNumber"] = "I-001",
                    ["changes"] = new BsonDocument { ["siteName"] = new BsonDocument { ["from"] = "Old interim", ["to"] = "New interim" } },
                },
                new BsonDocument
                {
                    ["siteId"] = 8,
                    ["siteNumber"] = BsonNull.Value,
                    ["changes"] = new BsonDocument { ["postcode"] = new BsonDocument { ["from"] = BsonNull.Value, ["to"] = "AB1 2CD" } },
                },
            },
        };

    [Fact]
    public async Task A_retry_after_a_failed_transition_keeps_the_original_from_values()
    {
        // The first attempt already saved the new values and the response; the
        // transition then failed, so the item is still queried.
        var item = QueriedItem();
        item.Payload["site"]["siteName"] = "New site";
        item.Payload["site"]["interimSites"][0]["siteName"] = "New interim";
        item.Payload["site"]["interimSites"][1]["postcode"] = "AB1 2CD";
        item.Payload["latestQueryResponse"] = PriorResponse(s_now.UtcDateTime);
        var h = new Harness(item);

        var result = await ResumeAsync(
            h,
            Response(
                site: new() { ["siteName"] = "New site", ["addressLine1"] = "1 Road" },
                interimSites: [new(null, "I-001", new() { ["siteName"] = "New interim", ["postcode"] = "Z1" })]
            )
        );

        Assert.True(result.IsSuccess);
        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d =>
                    d["siteChanges"]!.Contains("\"siteName\":{\"from\":\"Old site\",\"to\":\"New site\"}")
                    && d["siteChanges"]!.Contains("addressLine1")
                    && !d["siteChanges"]!.Contains("postcode")
                    && d["interimSiteChanges"]!.Contains("\"from\":\"Old interim\",\"to\":\"New interim\"")
                    && d["interimSiteChanges"]!.Contains("\"postcode\":{\"from\":null,\"to\":\"AB1 2CD\"}")
                ),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_response_recorded_for_an_earlier_query_round_is_not_merged()
    {
        var item = QueriedItem();
        item.Payload["latestQueryResponse"] = PriorResponse(s_now.UtcDateTime.AddDays(-2));
        var h = new Harness(item);

        await ResumeAsync(h, Response(site: new() { ["siteName"] = "Fresh" }));

        await h.Audit
            .Received(1)
            .AppendAsync(
                h.WorkItem!.Id,
                AddOverseasSiteResumeService.AuditAction,
                AddOverseasSiteResumeService.AuditActionDisplayName,
                Arg.Is<Dictionary<string, string?>>(d =>
                    d["siteChanges"]!.Contains("\"from\":\"Old site\",\"to\":\"Fresh\"")
                    && !d["siteChanges"]!.Contains("New site")
                    && d["interimSiteChanges"] == "[]"
                ),
                s_user,
                CancellationToken.None
            );
    }

    [Fact]
    public async Task A_latest_response_without_a_response_time_is_ignored()
    {
        var item = QueriedItem();
        item.Payload["latestQueryResponse"] = new BsonDocument { ["siteChanges"] = new BsonDocument() };

        var result = await ResumeAsync(new Harness(item));

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task A_response_whose_audit_entry_cannot_be_written_still_succeeds()
    {
        var h = new Harness(QueriedItem(assignedToId: "carol-3"));
        h.Audit
            .AppendAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, string?>>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(false);

        var result = await ResumeAsync(h);

        Assert.True(result.IsSuccess);
        await h.Engine.DidNotReceiveWithAnyArgs().AssignAsync(default, default!, default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_response_to_an_unassigned_item_hands_it_back_to_the_querier()
    {
        var h = new Harness(QueriedItem());

        await ResumeAsync(h);

        await h.Engine.Received(1).AssignAsync(h.WorkItem!.Id, "bob-2", "Bob Querier", s_user, Ct);
    }

    [Fact]
    public async Task A_response_re_reads_the_item_for_the_result()
    {
        var h = new Harness(QueriedItem(assignedToId: "carol-3"));
        h.Persistence.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(h.WorkItem, new WorkItem?[] { null });

        var result = await ResumeAsync(h);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task A_response_to_an_unassigned_item_with_an_anonymous_querier_leaves_it_unassigned()
    {
        var h = new Harness(QueriedItem(querierId: " "));

        var result = await ResumeAsync(h);

        Assert.True(result.IsSuccess);
        await h.Engine.DidNotReceiveWithAnyArgs().AssignAsync(default, default!, default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_lost_assignment_race_is_retried_and_a_replay_counts_as_assigned()
    {
        var h = new Harness(QueriedItem());
        h.Engine
            .AssignAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                WorkItemActionResult.Failure(WorkItemActionFailureCode.ConcurrencyConflict, "raced"),
                WorkItemActionResult.IdempotentReplay(h.WorkItem!)
            );

        var result = await ResumeAsync(h);

        Assert.True(result.IsSuccess);
        await h.Engine.ReceivedWithAnyArgs(2).AssignAsync(default, default!, default, default!, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(WorkItemActionFailureCode.ConcurrencyConflict, 4)]
    [InlineData(WorkItemActionFailureCode.InvalidTransition, 1)]
    public async Task An_assignment_that_cannot_be_restored_is_abandoned_and_the_response_still_succeeds(
        WorkItemActionFailureCode code,
        int attempts
    )
    {
        var h = new Harness(QueriedItem());
        h.Engine
            .AssignAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(WorkItemActionResult.Failure(code, "nope"));

        var result = await ResumeAsync(h);

        Assert.True(result.IsSuccess);
        await h.Engine.ReceivedWithAnyArgs(attempts).AssignAsync(default, default!, default, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_assignment_that_throws_is_swallowed()
    {
        var h = new Harness(QueriedItem());
        h.Engine
            .AssignAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<WorkItemActionResult>(_ => throw new InvalidOperationException("boom"));

        var result = await ResumeAsync(h);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task A_cancelled_assignment_propagates()
    {
        using var cts = new CancellationTokenSource();
        var h = new Harness(QueriedItem());
        h.Engine
            .AssignAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<WorkItemActionResult>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            h.Resume.ResumeFromQueryAsync(h.Id, Response(), s_user, cancellationToken: cts.Token)
        );
    }

    // ------------------------------------------------------------- query

    private static Harness SubmittedHarness(
        string stateId = "submitted",
        string typeId = AddOverseasSiteType.Id
    )
    {
        var item = new WorkItem
        {
            TypeId = typeId,
            StateId = stateId,
            Payload = SitePayload(),
        };
        return new Harness(item);
    }

    [Fact]
    public async Task Query_without_a_work_item_is_not_found()
    {
        var h = new Harness(null);

        var result = await h.Query.QueryAsync(h.Id, "why", s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.WorkItemNotFound, result.FailureCode);
    }

    [Fact]
    public async Task Query_of_another_type_is_refused()
    {
        var h = SubmittedHarness(typeId: "some-other-type");

        var result = await h.Query.QueryAsync(h.Id, "why", s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.UnknownAction, result.FailureCode);
    }

    [Fact]
    public async Task Query_of_an_item_in_a_state_that_cannot_be_queried_is_refused()
    {
        var h = SubmittedHarness("approved");

        var result = await h.Query.QueryAsync(h.Id, "why", s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.InvalidTransition, result.FailureCode);
    }

    [Fact]
    public async Task Query_without_a_user_id_claim_is_refused()
    {
        var h = SubmittedHarness();

        var result = await h.Query.QueryAsync(h.Id, "why", new ClaimsPrincipal(new ClaimsIdentity()), Ct);

        Assert.Equal(WorkItemActionFailureCode.MissingActorIdentity, result.FailureCode);
    }

    [Fact]
    public async Task Query_whose_self_assignment_fails_changes_nothing()
    {
        var h = SubmittedHarness();
        h.Engine
            .AssignAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(WorkItemActionResult.Failure(WorkItemActionFailureCode.ConcurrencyConflict, "raced"));

        var result = await h.Query.QueryAsync(h.Id, "why", s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.ConcurrencyConflict, result.FailureCode);
        await h.Persistence
            .DidNotReceiveWithAnyArgs()
            .SetPayloadFieldAsync(default, default!, default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Query_whose_stamp_misses_is_not_found()
    {
        var h = SubmittedHarness();
        h.Persistence
            .SetPayloadFieldAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<BsonValue>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(false);

        var result = await h.Query.QueryAsync(h.Id, "why", s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.WorkItemNotFound, result.FailureCode);
    }

    [Fact]
    public async Task Query_whose_transition_fails_returns_the_failure()
    {
        var h = SubmittedHarness();
        h.Engine
            .ApplyActionAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(WorkItemActionResult.Failure(WorkItemActionFailureCode.InvalidTransition, "no"));

        var result = await h.Query.QueryAsync(h.Id, "why", s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.InvalidTransition, result.FailureCode);
        Assert.Empty(h.Audit.ReceivedCalls());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_query_is_stamped_applied_and_audited_even_if_the_audit_write_fails(
        bool auditPersists,
        bool refreshFindsItem
    )
    {
        var h = SubmittedHarness();
        h.Audit
            .AppendAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Dictionary<string, string?>>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(auditPersists);
        if (!refreshFindsItem)
        {
            h.Persistence.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(h.WorkItem, new WorkItem?[] { null });
        }

        var result = await h.Query.QueryAsync(h.Id, "why", s_user, Ct);

        Assert.True(result.IsSuccess);
        await h.Engine.Received(1).ApplyActionAsync(h.WorkItem!.Id, "query-during-duly-making", s_user, Ct);
        await h.Persistence
            .Received(1)
            .SetPayloadFieldAsync(
                h.WorkItem.Id,
                "currentQuery",
                Arg.Is<BsonValue>(v => v.AsBsonDocument["reason"] == "why" && v.AsBsonDocument["raisedBy"] == "alice-1"),
                Ct
            );
    }

    // --------------------------------------------------- continue review

    private static Harness UpdatedHarness(
        string resumeActionId = "resume-during-decision",
        string typeId = AddOverseasSiteType.Id
    )
    {
        var item = new WorkItem
        {
            TypeId = typeId,
            StateId = "updated",
            Payload = SitePayload(),
        };
        item.AuditLog.Add(
            new WorkItemAuditEntry
            {
                Action = "action-applied",
                ActionDisplayName = "Action applied",
                CreatedAt = s_now.UtcDateTime,
                Details = new Dictionary<string, string?>
                {
                    ["actionId"] = resumeActionId,
                    ["fromStateId"] = "queried",
                    ["toStateId"] = "updated",
                },
            }
        );
        return new Harness(item);
    }

    [Fact]
    public async Task Continue_review_without_a_work_item_is_not_found()
    {
        var h = new Harness(null);

        var result = await h.Continue.ContinueReviewAsync(h.Id, s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.WorkItemNotFound, result.FailureCode);
    }

    [Fact]
    public async Task Continue_review_of_another_type_is_refused()
    {
        var h = UpdatedHarness(typeId: "some-other-type");

        var result = await h.Continue.ContinueReviewAsync(h.Id, s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.UnknownAction, result.FailureCode);
    }

    [Theory]
    [InlineData("submitted", true)]
    [InlineData("queried", false)]
    public async Task Continue_review_of_an_item_that_is_not_updated_replays_or_conflicts(string stateId, bool replay)
    {
        var h = UpdatedHarness();
        h.WorkItem!.StateId = stateId;

        var result = await h.Continue.ContinueReviewAsync(h.Id, s_user, Ct);

        Assert.Equal(replay, result.IsIdempotentReplay);
        if (!replay)
        {
            Assert.Equal(WorkItemActionFailureCode.InvalidTransition, result.FailureCode);
        }
    }

    [Fact]
    public async Task Continue_review_that_cannot_resolve_its_action_is_refused()
    {
        var h = UpdatedHarness("not-a-resume-action");

        var result = await h.Continue.ContinueReviewAsync(h.Id, s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.InvalidTransition, result.FailureCode);
        Assert.Contains("could not be", result.Message);
    }

    [Fact]
    public async Task Continue_review_applies_the_matching_action()
    {
        var h = UpdatedHarness("resume-during-decision");

        var result = await h.Continue.ContinueReviewAsync(h.Id, s_user, Ct);

        Assert.True(result.IsSuccess);
        await h.Engine.Received(1).ApplyActionAsync(h.WorkItem!.Id, "continue-review-during-decision", s_user, Ct);
    }

    [Fact]
    public async Task Continue_review_returns_a_failed_transition_as_it_is()
    {
        var h = UpdatedHarness();
        h.Engine
            .ApplyActionAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(WorkItemActionResult.Failure(WorkItemActionFailureCode.ConcurrencyConflict, "raced"));

        var result = await h.Continue.ContinueReviewAsync(h.Id, s_user, Ct);

        Assert.Equal(WorkItemActionFailureCode.ConcurrencyConflict, result.FailureCode);
    }
}
