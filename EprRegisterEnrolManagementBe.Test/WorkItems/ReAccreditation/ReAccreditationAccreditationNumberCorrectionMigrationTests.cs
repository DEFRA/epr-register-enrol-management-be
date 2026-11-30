using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using Outcome = EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.ReAccreditationAccreditationNumberCorrectionMigration.Outcome;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.ReAccreditation;

/// <summary>
/// RA-785: the config-driven accreditation number correction, run against real
/// (ephemeral) Mongo through the real <see cref="WorkItemPersistence"/> so the
/// atomic filtered update and "nothing else changed" are proved on the wire.
/// </summary>
public sealed class ReAccreditationAccreditationNumberCorrectionMigrationTests : IAsyncDisposable
{
    private const string OldNumber = "A27ER5003240079PL";
    private const string NewNumber = "A27ER5003240164PL";
    private const string Ticket = "RA-785";

    private static readonly DateTimeOffset s_now = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _clientFactory;
    private readonly WorkItemPersistence _persistence;
    private readonly ListLogger<ReAccreditationAccreditationNumberCorrectionMigration> _logger = new();

    public ReAccreditationAccreditationNumberCorrectionMigrationTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ra785");
        _clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new WorkItemPersistence(_clientFactory, NullLoggerFactory.Instance);
    }

    public async ValueTask DisposeAsync() =>
        await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);

    // ------------------------------- helpers -------------------------------

    private async Task<WorkItem> SeedAsync(
        string accreditationId,
        string typeId = ReAccreditationType.Id,
        string? applicationReference = null
    )
    {
        var item = new WorkItem
        {
            TypeId = typeId,
            StateId = ReAccreditationType.ApprovedStateId,
            SubmittedAt = s_now.UtcDateTime.AddDays(-60),
            LastModifiedAt = s_now.UtcDateTime.AddDays(-10),
            SubmittedBy = "operator",
        };
        item.ReplacePayload(
            new BsonDocument
            {
                ["organisationName"] = "Clearfield Envirotech Ltd",
                ["operatorOrgNumber"] = "500324",
                // Uniquely indexed, so each seeded item needs its own.
                ["applicationReference"] = applicationReference ?? $"AP-{typeId}-{accreditationId}",
                ["accreditationId"] = accreditationId,
            }
        );
        item.AuditLog.Add(
            new WorkItemAuditEntry
            {
                Action = "accreditation-issued",
                ActionDisplayName = "Accreditation issued",
                CreatedAt = s_now.UtcDateTime.AddDays(-10),
                Details = new Dictionary<string, string?> { ["accreditationId"] = accreditationId },
            }
        );
        await _persistence.CreateAsync(item, TestContext.Current.CancellationToken);
        return item;
    }

    private ReAccreditationAccreditationNumberCorrectionMigration BuildSut(
        string? mode = "Apply",
        string? ticket = Ticket,
        string? oldNumber = OldNumber,
        string? newNumber = NewNumber,
        string? confirmedBy = "a.checker"
    )
    {
        const string s = ReAccreditationAccreditationNumberCorrectionMigration.SectionName;
        var settings = new Dictionary<string, string?>
        {
            [$"{s}:Mode"] = mode,
            [$"{s}:Ticket"] = ticket,
            [$"{s}:OldNumber"] = oldNumber,
            [$"{s}:NewNumber"] = newNumber,
            [$"{s}:SpotCheckConfirmedBy"] = confirmedBy,
        };
        return new(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            _logger,
            new FakeTimeProvider(s_now)
        );
    }

    private Task<Outcome> RunAsync(
        ReAccreditationAccreditationNumberCorrectionMigration sut,
        IWorkItemPersistence? persistence = null
    ) => sut.RunAsync(persistence ?? _persistence, TestContext.Current.CancellationToken);

    private async Task<WorkItem> ReloadAsync(WorkItem item) =>
        (await _persistence.GetByIdAsync(item.Id, TestContext.Current.CancellationToken))!;

    private async Task AssertUntouchedAsync(WorkItem seeded)
    {
        var reloaded = await ReloadAsync(seeded);
        Assert.Equal(seeded.ToBsonDocument(), reloaded.ToBsonDocument());
    }

    // ------------------------------- gates -------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Off")]
    [InlineData("off")]
    public async Task Off_or_unset_does_nothing_and_logs_nothing(string? mode)
    {
        var item = await SeedAsync(OldNumber);

        var outcome = await RunAsync(BuildSut(mode: mode));

        Assert.Equal(Outcome.Disabled, outcome);
        await AssertUntouchedAsync(item);
        Assert.Empty(_logger.Records);
    }

    [Theory]
    [InlineData("Yes")]
    [InlineData("true")]
    [InlineData("3")]
    public async Task An_unknown_mode_logs_an_error_and_does_nothing(string mode)
    {
        var item = await SeedAsync(OldNumber);

        var outcome = await RunAsync(BuildSut(mode: mode));

        Assert.Equal(Outcome.Invalid, outcome);
        await AssertUntouchedAsync(item);
        Assert.Single(_logger.Records, r => r.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData(null, OldNumber, NewNumber, "Ticket")]
    [InlineData("785", OldNumber, NewNumber, "Ticket")]
    [InlineData("RA-785 fix", OldNumber, NewNumber, "Ticket")]
    [InlineData(Ticket, null, NewNumber, "OldNumber")]
    [InlineData(Ticket, "R26ER5003240079PL", NewNumber, "OldNumber")]
    [InlineData(Ticket, OldNumber, "A27ER5003240164", "NewNumber")]
    [InlineData(Ticket, OldNumber, OldNumber, "both")]
    [InlineData(Ticket, OldNumber, "A26ER5003240164PL", "different years")]
    [InlineData(Ticket, OldNumber, "A27ER5003240164GR", "different materials")]
    public async Task Settings_that_cannot_be_used_log_an_error_and_do_nothing(
        string? ticket,
        string? oldNumber,
        string? newNumber,
        string expected
    )
    {
        var item = await SeedAsync(OldNumber);

        var outcome = await RunAsync(BuildSut(ticket: ticket, oldNumber: oldNumber, newNumber: newNumber));

        Assert.Equal(Outcome.Invalid, outcome);
        await AssertUntouchedAsync(item);
        var error = Assert.Single(_logger.Records, r => r.Level == LogLevel.Error);
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_different_organisation_or_sequence_is_allowed()
    {
        // A renewal keeps last year's org and sequence, which can differ from
        // the registration's, so only the year and material are compared.
        Assert.Null(
            ReAccreditationAccreditationNumberCorrectionMigration.Validate(
                Ticket,
                "A27WR5003020027PL",
                "A27WR5005320025PL"
            )
        );
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public async Task Apply_without_a_spot_check_logs_an_error_and_runs_as_a_dry_run(string? confirmedBy)
    {
        var item = await SeedAsync(OldNumber);

        var outcome = await RunAsync(BuildSut(confirmedBy: confirmedBy));

        Assert.Equal(Outcome.DryRun, outcome);
        await AssertUntouchedAsync(item);
        var error = Assert.Single(_logger.Records, r => r.Level == LogLevel.Error);
        Assert.Contains("SpotCheckConfirmedBy", error.Message, StringComparison.Ordinal);
        Assert.Contains(_logger.Records, r => r.Message.Contains("DRY RUN would correct", StringComparison.Ordinal));
    }

    // ------------------------------- dry run -------------------------------

    [Fact]
    public async Task Dry_run_logs_the_change_with_the_organisation_and_writes_nothing()
    {
        var item = await SeedAsync(OldNumber, applicationReference: "AP27EA5003243RBPL");

        var outcome = await RunAsync(BuildSut(mode: "DryRun", confirmedBy: null));

        Assert.Equal(Outcome.DryRun, outcome);
        await AssertUntouchedAsync(item);
        Assert.DoesNotContain(_logger.Records, r => r.Level >= LogLevel.Warning);
        var line = Assert.Single(
            _logger.Records,
            r => r.Message.Contains("DRY RUN would correct", StringComparison.Ordinal)
        );
        Assert.Contains(item.Id.ToString(), line.Message, StringComparison.Ordinal);
        Assert.Contains("org 500324 Clearfield Envirotech Ltd", line.Message, StringComparison.Ordinal);
        Assert.Contains("AP27EA5003243RBPL", line.Message, StringComparison.Ordinal);
        Assert.Contains($"{OldNumber} -> {NewNumber}", line.Message, StringComparison.Ordinal);
        Assert.Contains(Ticket, line.Message, StringComparison.Ordinal);
    }

    // ------------------------------- apply -------------------------------

    [Fact]
    public async Task Apply_corrects_the_number_with_one_audit_entry_giving_the_ticket_as_the_reason()
    {
        var item = await SeedAsync(OldNumber);
        var bystander = await SeedAsync("A27ER5002930112PL");

        var outcome = await RunAsync(BuildSut());

        Assert.Equal(Outcome.Corrected, outcome);
        var reloaded = await ReloadAsync(item);
        Assert.Equal(NewNumber, reloaded.Payload["accreditationId"].AsString);
        Assert.Equal(item.Version + 1, reloaded.Version);
        Assert.Equal(item.StateId, reloaded.StateId);
        Assert.Equal(item.LastModifiedAt, reloaded.LastModifiedAt);
        Assert.Equal(2, reloaded.AuditLog.Count);
        var entry = reloaded.AuditLog[^1];
        Assert.Equal("accreditation-number-corrected", entry.Action);
        Assert.Equal("Accreditation number corrected", entry.ActionDisplayName);
        Assert.Equal("migration", entry.CreatedBy);
        Assert.Equal("Migration: accreditation number correction", entry.CreatedByName);
        Assert.Equal(s_now.UtcDateTime, entry.CreatedAt);
        Assert.Equal(
            new Dictionary<string, string?>
            {
                ["from"] = OldNumber,
                ["to"] = NewNumber,
                ["reason"] = Ticket,
            },
            entry.Details
        );
        await AssertUntouchedAsync(bystander);
        var applied = Assert.Single(_logger.Records, r => r.Message.Contains("APPLIED", StringComparison.Ordinal));
        Assert.Contains("a.checker", applied.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_run_with_the_same_settings_changes_nothing()
    {
        var item = await SeedAsync(OldNumber);
        await RunAsync(BuildSut());
        var afterFirst = await ReloadAsync(item);

        var outcome = await RunAsync(BuildSut());

        Assert.Equal(Outcome.AlreadyDone, outcome);
        await AssertUntouchedAsync(afterFirst);
    }

    [Fact]
    public async Task Only_re_accreditation_work_items_are_considered()
    {
        var other = await SeedAsync(OldNumber, typeId: "other-type");

        var outcome = await RunAsync(BuildSut());

        Assert.Equal(Outcome.Aborted, outcome);
        await AssertUntouchedAsync(other);
    }

    // ------------------------------- aborts -------------------------------

    [Fact]
    public async Task Neither_number_held_aborts()
    {
        var bystander = await SeedAsync("A27ER5002930112PL");

        var outcome = await RunAsync(BuildSut());

        Assert.Equal(Outcome.Aborted, outcome);
        await AssertUntouchedAsync(bystander);
        var error = Assert.Single(_logger.Records, r => r.Level == LogLevel.Error);
        Assert.Contains("ABORTED, nothing written", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Both_numbers_held_aborts_and_writes_nothing()
    {
        var holdingOld = await SeedAsync(OldNumber);
        var holdingNew = await SeedAsync(NewNumber);

        var outcome = await RunAsync(BuildSut());

        Assert.Equal(Outcome.Aborted, outcome);
        await AssertUntouchedAsync(holdingOld);
        await AssertUntouchedAsync(holdingNew);
        var error = Assert.Single(_logger.Records, r => r.Level == LogLevel.Error);
        Assert.Contains(holdingOld.Id.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Contains(holdingNew.Id.ToString(), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task More_than_one_work_item_holding_the_old_number_aborts()
    {
        // payload.accreditationId is uniquely indexed, so this can't be seeded;
        // the persistence reports the same item twice instead.
        var item = await SeedAsync(OldNumber);
        var duplicating = new DuplicatingPersistence(_persistence, OldNumber);

        var outcome = await RunAsync(BuildSut(), duplicating);

        Assert.Equal(Outcome.Aborted, outcome);
        await AssertUntouchedAsync(item);
    }

    [Fact]
    public async Task A_number_changed_after_planning_is_not_overwritten()
    {
        // The atomic update is filtered on the old number, so a number that
        // changed between planning and writing is left as it is and gets no
        // audit entry.
        var item = await SeedAsync(OldNumber);
        var racing = new RacingPersistence(_persistence, item.Id, "A27ER5003240777PL");

        var outcome = await RunAsync(BuildSut(), racing);

        Assert.Equal(Outcome.LostTheRace, outcome);
        var reloaded = await ReloadAsync(item);
        Assert.Equal("A27ER5003240777PL", reloaded.Payload["accreditationId"].AsString);
        Assert.DoesNotContain(reloaded.AuditLog, e => e.Action == "accreditation-number-corrected");
        Assert.Contains(
            _logger.Records,
            r => r.Level == LogLevel.Warning && r.Message.Contains(item.Id.ToString(), StringComparison.Ordinal)
        );
    }

    [Fact]
    public async Task ApplyAsync_runs_the_migration()
    {
        var item = await SeedAsync(OldNumber);

        await BuildSut().ApplyAsync(_persistence, TestContext.Current.CancellationToken);

        Assert.Equal(NewNumber, (await ReloadAsync(item)).Payload["accreditationId"].AsString);
    }

    /// <summary>Reports every item holding <paramref name="number"/> twice.</summary>
    private sealed class DuplicatingPersistence(WorkItemPersistence inner, string number)
        : ForwardingWorkItemPersistence(inner)
    {
        public override async Task<IReadOnlyList<WorkItem>> FindByPayloadFieldAsync(
            string typeId,
            string fieldName,
            BsonValue value,
            CancellationToken cancellationToken = default
        )
        {
            var found = await Inner.FindByPayloadFieldAsync(typeId, fieldName, value, cancellationToken);
            return value == number ? [.. found, .. found] : found;
        }
    }

    /// <summary>Changes one item's number just before the migration's write.</summary>
    private sealed class RacingPersistence(WorkItemPersistence inner, Guid raceId, string raceValue)
        : ForwardingWorkItemPersistence(inner)
    {
        public override async Task<bool> CorrectPayloadFieldAsync(
            Guid workItemId,
            string fieldName,
            BsonValue expectedValue,
            BsonValue newValue,
            WorkItemAuditEntry auditEntry,
            CancellationToken cancellationToken = default
        )
        {
            await Inner.SetPayloadFieldAsync(raceId, fieldName, raceValue, cancellationToken);
            return await Inner.CorrectPayloadFieldAsync(
                workItemId,
                fieldName,
                expectedValue,
                newValue,
                auditEntry,
                cancellationToken
            );
        }
    }
}
