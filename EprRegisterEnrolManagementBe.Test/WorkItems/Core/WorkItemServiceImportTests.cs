using System.Security.Claims;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-930: <see cref="IWorkItemService.ImportAsync"/> creates a work item for a case decided outside the service, in
/// the state it was decided in, with the import's audit entry after the birth entry, and runs no post-action hook.
/// </summary>
public sealed class WorkItemServiceImportTests : IAsyncDisposable
{
    private const string TypeId = "test-type";
    private static readonly DateTime Now = new(2026, 12, 24, 10, 0, 0, DateTimeKind.Utc);

    private readonly TestMongoDbClientFactory _clientFactory;
    private readonly string _databaseName;
    private readonly WorkItemPersistence _persistence;
    private readonly IWorkItemPostActionHook _hook = Substitute.For<IWorkItemPostActionHook>();
    private readonly TestWorkItemType _type;
    private readonly WorkItemService _service;

    public WorkItemServiceImportTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("svcimport");
        _clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new WorkItemPersistence(_clientFactory, NullLoggerFactory.Instance);
        var states = new[]
        {
            new WorkItemState("submitted", "Submitted"),
            new WorkItemState("approved", "Approved", IsTerminal: true),
        };
        _type = new TestWorkItemType(TypeId, "Test type", initialState: states[0], states: states);
        _service = new WorkItemService(
            new WorkItemRegistry([_type]),
            _persistence,
            NullLogger<WorkItemService>.Instance,
            new WorkItemSubmissionDependencies(
                TestReferenceGenerators.ApplicationOnly(),
                TestReferenceGenerators.FixedSubmissionReference()
            ),
            new FakeTimeProvider(new DateTimeOffset(Now)),
            postActionHooks: [_hook]
        );
    }

    public async ValueTask DisposeAsync() => await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);

    private static ClaimsPrincipal User() =>
        new(new ClaimsIdentity([new Claim("client_id", "test-client"), new Claim("user:id", "test-user")], "test"));

    private WorkItemSubmissionRequest Request() =>
        new(_type, new BsonDocument { ["operatorApplicationId"] = "app-1" }, "test-client", User());

    private static WorkItemImport Import(string stateId = "approved") =>
        new(stateId, "imported", "Imported", new Dictionary<string, string?> { ["reason"] = "decided elsewhere" });

    [Fact]
    public async Task An_import_is_created_in_its_state_with_its_entry_after_the_birth_entry()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await _service.ImportAsync(Request(), Import(), ct);

        Assert.True(result.IsSuccess);
        var stored = (await _persistence.GetByIdAsync(result.WorkItem!.Id, ct))!;
        Assert.Equal("approved", stored.StateId);
        Assert.Equal(["work-item-submitted", "imported"], stored.AuditLog.Select(a => a.Action));
        Assert.All(stored.AuditLog, a => Assert.Equal("approved", a.StateId));
        Assert.Equal("decided elsewhere", stored.AuditLog[1].Details["reason"]);
        Assert.Equal(Now, stored.AuditLog[1].CreatedAt);
    }

    [Fact]
    public async Task An_import_runs_no_hook()
    {
        var ct = TestContext.Current.CancellationToken;

        await _service.ImportAsync(Request(), Import(), ct);

        Assert.Empty(_hook.ReceivedCalls());
    }

    [Fact]
    public async Task A_submission_still_runs_its_hooks()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await _service.SubmitAsync(Request(), ct);

        Assert.Equal("submitted", result.WorkItem!.StateId);
        await _hook.Received(1).OnSubmittedAsync(Arg.Any<WorkItem>(), Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Importing_the_same_application_again_hands_back_the_first_work_item()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await _service.ImportAsync(Request(), Import(), ct);

        var second = await _service.ImportAsync(Request(), Import(), ct);

        Assert.True(second.IsIdempotentReplay);
        Assert.Equal(first.WorkItem!.Id, second.WorkItem!.Id);
    }

    [Fact]
    public async Task A_state_the_type_does_not_have_is_refused_and_nothing_is_written()
    {
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<ArgumentException>(() => _service.ImportAsync(Request(), Import("archived"), ct));

        Assert.Null(await _persistence.FindBySubmissionKeyAsync(TypeId, "operatorApplicationId", "app-1", ct));
    }
}
