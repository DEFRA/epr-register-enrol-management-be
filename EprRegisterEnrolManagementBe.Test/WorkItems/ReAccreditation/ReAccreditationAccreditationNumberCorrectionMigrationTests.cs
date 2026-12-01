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
    // Synthetic: a number issued from the registration, and the right one.
    private const string OldNumber = "A27ER9999990001PL";
    private const string NewNumber = "A27ER9999990456PL";
    private const string OrganisationName = "Test Organisation Ltd";
    private const string Reviewer = "a.checker";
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
                ["organisationName"] = OrganisationName,
                ["operatorOrgNumber"] = "999999",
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
        string? confirmedBy = Reviewer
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

        Assert.Equal(Outcome.Off, outcome);
        await AssertUntouchedAsync(item);
        Assert.Empty(_logger.Records);
    }

    [Theory]
    [InlineData("Yes")]
    [InlineData("true")]
    [InlineData("3")]
    [InlineData("2")]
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
    [InlineData(Ticket, "R26ER9999990001PL", NewNumber, "OldNumber")]
    [InlineData(Ticket, OldNumber, "A27ER9999990456", "NewNumber")]
    [InlineData(Ticket, OldNumber, OldNumber, "both")]
    [InlineData(Ticket, OldNumber, "A26ER9999990456PL", "year, agency or process")]
    [InlineData(Ticket, OldNumber, "A27WR9999990456PL", "year, agency or process")]
    [InlineData(Ticket, OldNumber, "A27EX9999990456PL", "year, agency or process")]
    [InlineData(Ticket, OldNumber, "A27ER9999990456GR", "different materials")]
    // A non-ASCII digit (Arabic-Indic three) is not a digit here.
    [InlineData(Ticket, OldNumber, "A27ER999999045\u0663PL", "NewNumber")]
    [InlineData("RA-\u0663", OldNumber, NewNumber, "Ticket")]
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

    [Theory]
    [InlineData(Ticket)]
    [InlineData("INC1234567")]
    public void A_different_organisation_or_sequence_and_an_incident_are_allowed(string ticket)
    {
        // A renewal keeps last year's org and sequence, which can differ from
        // the registration's, so only the year, agency, process and material
        // are compared.
        Assert.Null(
            ReAccreditationAccreditationNumberCorrectionMigration.DescribeProblem(
                ticket,
                "A27WR9999990027PL",
                "A27WR8888880025PL"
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
    public async Task Dry_run_logs_the_change_with_the_organisation_number_and_writes_nothing()
    {
        var item = await SeedAsync(OldNumber, applicationReference: "APP-TEST-1");

        var outcome = await RunAsync(BuildSut(mode: "DryRun", confirmedBy: null));

        Assert.Equal(Outcome.DryRun, outcome);
        await AssertUntouchedAsync(item);
        Assert.DoesNotContain(_logger.Records, r => r.Level >= LogLevel.Warning);
        var line = Assert.Single(
            _logger.Records,
            r => r.Message.Contains("DRY RUN would correct", StringComparison.Ordinal)
        );
        Assert.Contains(item.Id.ToString(), line.Message, StringComparison.Ordinal);
        Assert.Contains("org 999999", line.Message, StringComparison.Ordinal);
        Assert.Contains("APP-TEST-1", line.Message, StringComparison.Ordinal);
        Assert.Contains(ReAccreditationType.ApprovedStateId, line.Message, StringComparison.Ordinal);
        Assert.Contains($"{OldNumber} -> {NewNumber}", line.Message, StringComparison.Ordinal);
        Assert.Contains(Ticket, line.Message, StringComparison.Ordinal);
    }

    // ------------------------------- apply -------------------------------

    [Fact]
    public async Task Apply_corrects_the_number_with_one_audit_entry_giving_the_ticket_as_the_reason()
    {
        var item = await SeedAsync(OldNumber);
        var bystander = await SeedAsync("A27ER9999990789PL");

        var outcome = await RunAsync(BuildSut());

        Assert.Equal(Outcome.Applied, outcome);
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
        Assert.Equal("Migration: RA-785 accreditation number correction", entry.CreatedByName);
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
        Assert.Single(_logger.Records, r => r.Message.Contains("APPLIED", StringComparison.Ordinal));
    }

    // The reviewer is recorded in cdp-app-config's history, and the organisation
    // number (which is logged) identifies the organisation. The reviewer's and
    // the organisation's names are names, so neither is logged.
    [Fact]
    public async Task Neither_the_reviewer_nor_the_organisation_is_named_in_the_logs()
    {
        await SeedAsync(OldNumber);

        await RunAsync(BuildSut(mode: "DryRun"));
        await RunAsync(BuildSut());
        await RunAsync(BuildSut());

        Assert.DoesNotContain(
            _logger.Records,
            r => r.Message.Contains(Reviewer, StringComparison.Ordinal)
                || r.Message.Contains(OrganisationName, StringComparison.Ordinal)
        );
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
        var bystander = await SeedAsync("A27ER9999990789PL");

        var outcome = await RunAsync(BuildSut());

        Assert.Equal(Outcome.Aborted, outcome);
        await AssertUntouchedAsync(bystander);
        var error = Assert.Single(_logger.Records, r => r.Level == LogLevel.Error);
        Assert.Contains("ABORTED, nothing written", error.Message, StringComparison.Ordinal);
    }

    // A mistyped OldNumber must not read as "already done": the item holding
    // the new number never had it corrected from the old one.
    [Fact]
    public async Task The_new_number_held_without_its_correction_aborts()
    {
        var holdingNew = await SeedAsync(NewNumber);

        var outcome = await RunAsync(BuildSut());

        Assert.Equal(Outcome.Aborted, outcome);
        await AssertUntouchedAsync(holdingNew);
        Assert.Single(_logger.Records, r => r.Level == LogLevel.Error);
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
        var racing = new RacingPersistence(_persistence, item.Id, "A27ER9999990777PL");

        var outcome = await RunAsync(BuildSut(), racing);

        Assert.Equal(Outcome.NotWritten, outcome);
        var reloaded = await ReloadAsync(item);
        Assert.Equal("A27ER9999990777PL", reloaded.Payload["accreditationId"].AsString);
        Assert.DoesNotContain(reloaded.AuditLog, e => e.Action == "accreditation-number-corrected");
        Assert.Contains(
            _logger.Records,
            r => r.Level == LogLevel.Error && r.Message.Contains(item.Id.ToString(), StringComparison.Ordinal)
        );
    }

    // Every instance runs this at startup: the one whose write misses because
    // another applied it first finds it done, which isn't a warning.
    [Fact]
    public async Task Another_instance_applying_it_first_is_reported_as_already_done()
    {
        var item = await SeedAsync(OldNumber);
        var racing = new AppliedFirstPersistence(_persistence);

        var outcome = await RunAsync(BuildSut(), racing);

        Assert.Equal(Outcome.AlreadyDone, outcome);
        var reloaded = await ReloadAsync(item);
        Assert.Equal(NewNumber, reloaded.Payload["accreditationId"].AsString);
        Assert.Single(reloaded.AuditLog, e => e.Action == "accreditation-number-corrected");
        Assert.DoesNotContain(_logger.Records, r => r.Level >= LogLevel.Warning);
        Assert.Contains(
            _logger.Records,
            r => r.Message.Contains("already done by another instance", StringComparison.Ordinal)
        );
    }

    // A reviewer set during the dry-run step must not turn the dry run into an apply.
    [Fact]
    public async Task Dry_run_with_a_reviewer_set_still_writes_nothing()
    {
        var item = await SeedAsync(OldNumber);

        var outcome = await RunAsync(BuildSut(mode: "DryRun"));

        Assert.Equal(Outcome.DryRun, outcome);
        await AssertUntouchedAsync(item);
    }

    // Losing the race to a write that put the new number there without this
    // correction's audit entry is not "already done".
    [Fact]
    public async Task Losing_the_race_to_the_new_number_without_its_correction_is_not_already_done()
    {
        var item = await SeedAsync(OldNumber);
        var racing = new RacingPersistence(_persistence, item.Id, NewNumber);

        var outcome = await RunAsync(BuildSut(), racing);

        Assert.Equal(Outcome.NotWritten, outcome);
        Assert.DoesNotContain(
            (await ReloadAsync(item)).AuditLog,
            e => e.Action == "accreditation-number-corrected"
        );
    }

    // A failure while planning or writing is logged here, with the ticket and
    // the exception type only, and nothing is written.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failure_is_logged_with_the_ticket_and_writes_nothing(bool failTheRead)
    {
        var item = await SeedAsync(OldNumber);

        var outcome = await RunAsync(BuildSut(), new FailingPersistence(_persistence, failTheRead));

        Assert.Equal(Outcome.NotWritten, outcome);
        await AssertUntouchedAsync(item);
        var error = Assert.Single(_logger.Records, r => r.Level == LogLevel.Error);
        Assert.StartsWith(Ticket, error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidOperationException), error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("could quote a document", error.Message, StringComparison.Ordinal);
    }

    // The audit entry's "by" name carries whichever ticket asked for it.
    [Fact]
    public async Task The_audit_entry_names_the_ticket_that_asked_for_it()
    {
        var item = await SeedAsync(OldNumber);

        await RunAsync(BuildSut(ticket: "INC1234567"));

        var entry = (await ReloadAsync(item)).AuditLog[^1];
        Assert.Equal("Migration: INC1234567 accreditation number correction", entry.CreatedByName);
        Assert.Equal("INC1234567", entry.Details!["reason"]);
    }

    // Shutting down mid-run isn't a failure to report: the exception goes on to
    // the runner, which stops.
    [Fact]
    public async Task A_failure_while_shutting_down_is_not_caught()
    {
        await SeedAsync(OldNumber);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            BuildSut().RunAsync(new FailingPersistence(_persistence, failTheRead: true), cancelled.Token)
        );
        Assert.DoesNotContain(_logger.Records, r => r.Level == LogLevel.Error);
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

    /// <summary>Fails the migration's read (planning) or its write.</summary>
    private sealed class FailingPersistence(WorkItemPersistence inner, bool failTheRead)
        : ForwardingWorkItemPersistence(inner)
    {
        public override Task<IReadOnlyList<WorkItem>> FindByPayloadFieldAsync(
            string typeId,
            string fieldName,
            BsonValue value,
            CancellationToken cancellationToken = default
        ) =>
            failTheRead
                ? throw new InvalidOperationException("a message that could quote a document")
                : Inner.FindByPayloadFieldAsync(typeId, fieldName, value, cancellationToken);

        public override Task<bool> CorrectPayloadFieldAsync(
            Guid workItemId,
            string fieldName,
            BsonValue expectedValue,
            BsonValue newValue,
            WorkItemAuditEntry auditEntry,
            CancellationToken cancellationToken = default
        ) => throw new InvalidOperationException("a message that could quote a document");
    }

    /// <summary>Makes the same correction just before the migration's write, as another instance would.</summary>
    private sealed class AppliedFirstPersistence(WorkItemPersistence inner) : ForwardingWorkItemPersistence(inner)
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
            await Inner.CorrectPayloadFieldAsync(
                workItemId,
                fieldName,
                expectedValue,
                newValue,
                auditEntry,
                cancellationToken
            );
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
