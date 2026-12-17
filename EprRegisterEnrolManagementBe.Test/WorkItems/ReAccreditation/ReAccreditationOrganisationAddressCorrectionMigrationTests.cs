using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using NSubstitute;
using Migration = EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.ReAccreditationOrganisationAddressCorrectionMigration;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.ReAccreditation;

/// <summary>
/// RA-883: the organisation 500038 address correction, run against real (ephemeral) Mongo through
/// the real <see cref="WorkItemPersistence"/>, so the guarded payload writes and "nothing else
/// changed" are proved on the wire.
/// </summary>
public sealed class ReAccreditationOrganisationAddressCorrectionMigrationTests : IAsyncDisposable
{
    private const string OldAddress = "71-75 Shelton Street, Covent Garden, LONDON, London, WC2H 9JQ";
    private const string OldPostcode = "WC2H 9JQ";
    private const string NewAddress = "40 Ada Lewis House, 1 Dalmeny Avenue, London, N7 0LD";
    private const string NewPostcode = "N7 0LD";

    private static readonly DateTime s_submittedAt = new(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime s_lastModifiedAt = new(2026, 10, 20, 9, 0, 0, DateTimeKind.Utc);

    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _clientFactory;
    private readonly WorkItemPersistence _persistence;
    private readonly ListLogger<Migration> _logger = new();

    public ReAccreditationOrganisationAddressCorrectionMigrationTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("ra883");
        _clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new WorkItemPersistence(_clientFactory, NullLoggerFactory.Instance);
    }

    public async ValueTask DisposeAsync() =>
        await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<WorkItem> SeedAsync(
        string? address = OldAddress,
        string? postcode = OldPostcode,
        int? orgNumber = 500038,
        int accreditationYear = 2027,
        Action<BsonDocument>? customise = null
    )
    {
        var item = new WorkItem
        {
            TypeId = ReAccreditationType.Id,
            StateId = "assessment-in-progress",
            SubmittedAt = s_submittedAt,
            LastModifiedAt = s_lastModifiedAt,
            SubmittedBy = "operator@example.com",
            AssignedToId = "case-officer-1",
            AssignedToName = "Case Officer",
        };
        var payload = new BsonDocument
        {
            ["applicationReference"] = "APP-" + Guid.NewGuid().ToString("N")[..8],
            ["organisationName"] = "Exim Routes UK Ltd",
            ["registrationNumber"] = "R27EX5000380041PA",
            ["accreditationYear"] = accreditationYear,
            ["material"] = "paper",
        };
        if (orgNumber is not null)
        {
            payload["operatorOrgNumber"] = orgNumber.Value;
        }
        if (address is not null)
        {
            payload["companyRegisteredAddress"] = address;
        }
        if (postcode is not null)
        {
            payload["companyRegisterAddressPostcode"] = postcode;
        }
        customise?.Invoke(payload);
        item.ReplacePayload(payload);
        item.AuditLog.Add(
            new WorkItemAuditEntry
            {
                Action = "assigned",
                ActionDisplayName = "Assigned",
                CreatedAt = s_lastModifiedAt,
                Details = new Dictionary<string, string?> { ["companyRegisteredAddress"] = address },
            }
        );
        await _persistence.CreateAsync(item, Ct);
        return item;
    }

    private Migration NewMigration(
        bool enabled = true,
        bool apply = true,
        string? confirmedBy = "a.reviewer"
    )
    {
        var settings = new Dictionary<string, string?>();
        if (enabled)
        {
            settings[Migration.EnabledConfigKey] = "true";
        }
        if (apply)
        {
            settings[Migration.ApplyConfigKey] = "true";
        }
        if (confirmedBy is not null)
        {
            settings[Migration.SpotCheckConfirmedByConfigKey] = confirmedBy;
        }

        var services = new ServiceCollection()
            .AddSingleton<IWorkItemPersistence>(_persistence)
            .BuildServiceProvider();
        return new Migration(
            services,
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            _logger
        );
    }

    private async Task<WorkItem> ReloadAsync(WorkItem item) =>
        (await _persistence.GetByIdAsync(item.Id, Ct))!;

    private async Task<string?> AddressOfAsync(WorkItem item) =>
        (await ReloadAsync(item)).Payload["companyRegisteredAddress"].AsString;

    // Everything that matters about each case: its version and its whole payload.
    private async Task<List<(Guid Id, int Version, string Payload)>> StateOfAsync(
        params WorkItem[] items
    )
    {
        var state = new List<(Guid, int, string)>();
        foreach (var item in items)
        {
            var current = await ReloadAsync(item);
            state.Add((current.Id, current.Version, current.Payload.ToJson()));
        }

        return state;
    }

    private bool Logged(LogLevel level, string fragment) =>
        _logger.Records.Any(r =>
            r.Level == level && r.Message.Contains(fragment, StringComparison.Ordinal)
        );

    [Fact]
    public async Task Gate_off_does_nothing()
    {
        var target = await SeedAsync();

        var result = await NewMigration(enabled: false).ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Disabled, result);
        Assert.Equal(OldAddress, await AddressOfAsync(target));
        Assert.Equal(0, (await ReloadAsync(target)).Version);
        Assert.Empty(_logger.Records);
    }

    [Fact]
    public async Task Enabled_alone_is_a_dry_run_that_writes_nothing()
    {
        var target = await SeedAsync();

        var result = await NewMigration(apply: false, confirmedBy: null).ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.DryRun, result);
        Assert.Equal(OldAddress, await AddressOfAsync(target));
        Assert.Equal(0, (await ReloadAsync(target)).Version);
        Assert.True(Logged(LogLevel.Information, target.Id.ToString()));
        Assert.True(Logged(LogLevel.Information, "DRY RUN"));
    }

    [Fact]
    public async Task Apply_without_a_named_reviewer_falls_back_to_a_dry_run()
    {
        var target = await SeedAsync();

        var result = await NewMigration(apply: true, confirmedBy: " ").ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.DryRun, result);
        Assert.Equal(OldAddress, await AddressOfAsync(target));
        Assert.True(Logged(LogLevel.Error, "SpotCheckConfirmedBy"));
    }

    [Fact]
    public async Task Apply_corrects_the_address_and_postcode_on_every_year()
    {
        var y2027 = await SeedAsync();
        var y2026 = await SeedAsync(accreditationYear: 2026);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Applied, result);
        foreach (var item in new[] { y2027, y2026 })
        {
            var stored = await ReloadAsync(item);
            Assert.Equal(NewAddress, stored.Payload["companyRegisteredAddress"].AsString);
            Assert.Equal(NewPostcode, stored.Payload["companyRegisterAddressPostcode"].AsString);
        }
        Assert.True(Logged(LogLevel.Information, "a.reviewer"));
    }

    [Fact]
    public async Task Apply_changes_the_address_fields_and_nothing_else()
    {
        var target = await SeedAsync();
        var before = await ReloadAsync(target);

        await NewMigration().ApplyAsync(_persistence, Ct);

        var after = await ReloadAsync(target);
        Assert.Equal(NewAddress, after.Payload["companyRegisteredAddress"].AsString);
        Assert.Equal(before.StateId, after.StateId);
        Assert.Equal(before.AssignedToId, after.AssignedToId);
        Assert.Equal(before.LastModifiedAt, after.LastModifiedAt);
        Assert.Equal(before.Payload["organisationName"], after.Payload["organisationName"]);
        Assert.Equal(before.Payload["registrationNumber"], after.Payload["registrationNumber"]);
        // History is left as it was: no new audit entry, and the old one still shows what it showed.
        Assert.Equal(before.AuditLog.Count, after.AuditLog.Count);
        Assert.Equal(OldAddress, after.AuditLog[0].Details!["companyRegisteredAddress"]);
        // A concurrent load-mutate-replace holding the old version must not win.
        Assert.True(after.Version > before.Version);
    }

    [Fact]
    public async Task Another_organisation_holding_the_same_address_text_is_left_alone()
    {
        var target = await SeedAsync();
        var other = await SeedAsync(orgNumber: 500039);

        await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(OldAddress, await AddressOfAsync(other));
        Assert.Equal(NewAddress, await AddressOfAsync(target));
    }

    [Fact]
    public async Task Running_it_again_after_an_apply_has_nothing_to_do()
    {
        var target = await SeedAsync();
        await NewMigration().ApplyAsync(_persistence, Ct);
        var afterFirst = await ReloadAsync(target);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.NothingToDo, result);
        Assert.Equal(afterFirst.Version, (await ReloadAsync(target)).Version);
    }

    [Fact]
    public async Task A_case_already_holding_the_new_address_is_skipped_and_the_rest_corrected()
    {
        var done = await SeedAsync(address: NewAddress, postcode: NewPostcode);
        var pending = await SeedAsync(accreditationYear: 2026);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Applied, result);
        Assert.Equal(0, (await ReloadAsync(done)).Version);
        Assert.Equal(NewAddress, await AddressOfAsync(pending));
    }

    [Fact]
    public async Task A_case_without_the_address_is_left_alone()
    {
        var empty = await SeedAsync(address: null, postcode: null);
        await SeedAsync();

        await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.False((await ReloadAsync(empty)).Payload.Contains("companyRegisteredAddress"));
        Assert.Equal(0, (await ReloadAsync(empty)).Version);
    }

    [Fact]
    public async Task Stray_spaces_in_the_stored_address_still_match()
    {
        var spaced = await SeedAsync(
            address: "71-75  Shelton Street, Covent Garden,  LONDON, London, WC2H 9JQ "
        );

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Applied, result);
        Assert.Equal(NewAddress, await AddressOfAsync(spaced));
    }

    [Fact]
    public async Task No_case_for_the_organisation_is_not_an_error()
    {
        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.NothingToDo, result);
        Assert.False(Logged(LogLevel.Error, "ABORTED"));
    }

    [Fact]
    public async Task Aborts_without_writing_when_a_case_holds_another_address()
    {
        var good = await SeedAsync();
        var other = await SeedAsync(address: "1 Somewhere Else, Leeds, LS1 1AA", accreditationYear: 2026);
        var before = await StateOfAsync(good, other);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Aborted, result);
        Assert.Equal(before, await StateOfAsync(good, other));
        Assert.True(Logged(LogLevel.Error, "1 Somewhere Else"));
        Assert.True(Logged(LogLevel.Error, "nothing written"));
    }

    [Fact]
    public async Task Aborts_without_writing_when_a_case_holds_the_old_address_with_another_postcode()
    {
        var target = await SeedAsync(postcode: "LS1 1AA");
        var before = await StateOfAsync(target);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Aborted, result);
        Assert.Equal(before, await StateOfAsync(target));
        Assert.True(Logged(LogLevel.Error, "LS1 1AA"));
    }

    [Fact]
    public async Task Aborts_without_writing_when_a_case_holds_the_old_address_but_no_organisation_number()
    {
        var good = await SeedAsync();
        // Whose it is cannot be told, so the run stops for a person to look.
        var unattributable = await SeedAsync(orgNumber: null, accreditationYear: 2026);
        var before = await StateOfAsync(good, unattributable);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Aborted, result);
        Assert.Equal(before, await StateOfAsync(good, unattributable));
        Assert.True(Logged(LogLevel.Error, "no usable operatorOrgNumber"));
    }

    [Fact]
    public async Task Aborts_without_writing_when_a_case_holds_the_new_address_but_no_organisation_number()
    {
        var good = await SeedAsync();
        var unattributable = await SeedAsync(
            address: NewAddress,
            postcode: NewPostcode,
            orgNumber: null,
            accreditationYear: 2026
        );
        var before = await StateOfAsync(good, unattributable);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Aborted, result);
        Assert.Equal(before, await StateOfAsync(good, unattributable));
        Assert.True(Logged(LogLevel.Error, "no usable operatorOrgNumber"));
    }

    [Fact]
    public async Task Aborts_without_writing_when_a_case_with_no_number_holds_the_old_address_with_stray_spaces()
    {
        var good = await SeedAsync();
        // Not the exact text, so only its postcode finds it.
        var spaced = await SeedAsync(
            address: "71-75 Shelton Street,  Covent Garden, LONDON, London, WC2H 9JQ",
            orgNumber: null,
            accreditationYear: 2026
        );
        var before = await StateOfAsync(good, spaced);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Aborted, result);
        Assert.Equal(before, await StateOfAsync(good, spaced));
        Assert.True(Logged(LogLevel.Error, "no usable operatorOrgNumber"));
    }

    // The real persistence for the lookups, but with the guarded writes answering as they would if
    // the case had changed between planning and writing.
    private IWorkItemPersistence PersistenceWhereWritesMiss(params string[] missingFields)
    {
        var persistence = Substitute.For<IWorkItemPersistence>();
        persistence
            .FindByPayloadFieldAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<BsonValue>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
                _persistence.FindByPayloadFieldAsync(
                    call.ArgAt<string>(0),
                    call.ArgAt<string>(1),
                    call.ArgAt<BsonValue>(2),
                    call.ArgAt<CancellationToken>(3)
                )
            );
        persistence
            .CompareAndSetPayloadFieldAsync(
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<BsonValue>(),
                Arg.Any<BsonValue>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => !missingFields.Contains(call.ArgAt<string>(1)));
        return persistence;
    }

    [Fact]
    public async Task A_case_whose_address_changed_after_planning_is_reported_and_not_counted_as_corrected()
    {
        await SeedAsync();

        var result = await NewMigration()
            .ApplyAsync(PersistenceWhereWritesMiss(Migration.AddressField), Ct);

        Assert.Equal(Migration.RunResult.Applied, result);
        Assert.True(Logged(LogLevel.Warning, "no longer holds the address"));
        Assert.False(Logged(LogLevel.Information, "APPLIED"));
        Assert.True(Logged(LogLevel.Information, "Corrected: 0 of 1"));
    }

    [Fact]
    public async Task A_case_whose_postcode_changed_after_planning_is_reported_after_its_address_was_corrected()
    {
        var target = await SeedAsync();
        var persistence = PersistenceWhereWritesMiss(Migration.PostcodeField);

        var result = await NewMigration().ApplyAsync(persistence, Ct);

        Assert.Equal(Migration.RunResult.Applied, result);
        await persistence
            .Received(1)
            .CompareAndSetPayloadFieldAsync(
                target.Id,
                Migration.AddressField,
                OldAddress,
                NewAddress,
                Arg.Any<CancellationToken>()
            );
        Assert.True(Logged(LogLevel.Error, "no longer holds the postcode"));
        Assert.True(Logged(LogLevel.Error, target.Id.ToString()));
        Assert.True(Logged(LogLevel.Information, "Corrected: 0 of 1"));
    }

    [Fact]
    public async Task Started_does_nothing_while_the_gate_is_off()
    {
        var target = await SeedAsync();

        await NewMigration(enabled: false).StartedAsync(Ct);

        Assert.Equal(OldAddress, await AddressOfAsync(target));
        Assert.Empty(_logger.Records);
    }

    [Fact]
    public async Task Started_runs_the_correction_when_the_gate_is_on()
    {
        var target = await SeedAsync();

        await NewMigration().StartedAsync(Ct);

        Assert.Equal(NewAddress, await AddressOfAsync(target));
    }

    [Fact]
    public async Task Started_logs_a_failure_and_lets_startup_continue()
    {
        var settings = new Dictionary<string, string?> { [Migration.EnabledConfigKey] = "true" };
        // No persistence registered, so resolving it throws: startup must not.
        var migration = new Migration(
            new ServiceCollection().BuildServiceProvider(),
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            _logger
        );

        await migration.StartedAsync(Ct);

        Assert.True(Logged(LogLevel.Error, "continuing startup"));
    }

    [Fact]
    public async Task Aborts_without_writing_when_a_case_holds_the_old_address_and_a_non_numeric_organisation_number()
    {
        var good = await SeedAsync();
        // A string "500038" is not the whole number the register sends, so it attributes nothing.
        var textual = await SeedAsync(
            orgNumber: null,
            accreditationYear: 2026,
            customise: payload => payload["operatorOrgNumber"] = "500038"
        );
        var before = await StateOfAsync(good, textual);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Aborted, result);
        Assert.Equal(before, await StateOfAsync(good, textual));
        Assert.True(Logged(LogLevel.Error, "no usable operatorOrgNumber"));
    }

    [Fact]
    public async Task A_case_with_the_new_address_but_the_old_postcode_has_just_its_postcode_corrected()
    {
        var half = await SeedAsync(address: NewAddress, postcode: OldPostcode);
        var before = await ReloadAsync(half);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Applied, result);
        var after = await ReloadAsync(half);
        Assert.Equal(NewAddress, after.Payload["companyRegisteredAddress"].AsString);
        Assert.Equal(NewPostcode, after.Payload["companyRegisterAddressPostcode"].AsString);
        // One field written, so one version bump: the address was not rewritten.
        Assert.Equal(before.Version + 1, after.Version);
    }

    [Fact]
    public async Task Aborts_without_writing_when_a_case_holds_a_postcode_but_no_address()
    {
        var good = await SeedAsync();
        var postcodeOnly = await SeedAsync(address: null, postcode: OldPostcode, accreditationYear: 2026);
        var before = await StateOfAsync(good, postcodeOnly);

        var result = await NewMigration().ApplyAsync(_persistence, Ct);

        Assert.Equal(Migration.RunResult.Aborted, result);
        Assert.Equal(before, await StateOfAsync(good, postcodeOnly));
        Assert.True(Logged(LogLevel.Error, "but no address"));
    }

    [Fact]
    public async Task Apply_leaves_the_rest_of_the_payload_exactly_as_it_was()
    {
        var target = await SeedAsync();
        var before = await ReloadAsync(target);

        await NewMigration().ApplyAsync(_persistence, Ct);

        var after = await ReloadAsync(target);
        var changed = new[] { "companyRegisteredAddress", "companyRegisterAddressPostcode" };
        Assert.Equal(
            before.Payload.Elements.Where(e => !changed.Contains(e.Name)).ToList(),
            after.Payload.Elements.Where(e => !changed.Contains(e.Name)).ToList()
        );
    }
}
