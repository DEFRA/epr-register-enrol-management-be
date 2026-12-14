using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-751: the Admin UI's work item search filters of <c>GET /work-items</c>
/// (<c>q</c>, <c>assigned</c>, <c>archived</c>) against real Mongo.
/// RA-751 AC4: the search box matches a work item ID, an accreditation ID or
/// RA- reference, an organisation ID or part of an organisation name. The
/// reference a work item carries is <c>payload.applicationReference</c>
/// (<c>AP…</c> from ApplicationReferenceGenerator).
/// </summary>
public sealed class WorkItemAdminSearchMongoIntegrationTests : IAsyncDisposable
{
    private static readonly DateTime s_now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _databaseName;
    private readonly TestMongoDbClientFactory _clientFactory;
    private readonly WorkItemPersistence _persistence;

    public WorkItemAdminSearchMongoIntegrationTests(MongoIntegrationFixture fixture)
    {
        _databaseName = MongoIntegrationFixture.NewDatabaseName("work_items_admin_search");
        _clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
        _persistence = new WorkItemPersistence(_clientFactory, NullLoggerFactory.Instance);
    }

    public async ValueTask DisposeAsync() =>
        await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);

    private async Task<WorkItem> SeedAsync(
        string name,
        BsonDocument? payload = null,
        string? assignedToId = null,
        Guid? id = null,
        DateTime? lastModifiedAt = null,
        DateTime? submittedAt = null,
        string typeId = "re-accreditation",
        string stateId = "submitted"
    )
    {
        var item = new WorkItem
        {
            Id = id ?? Guid.NewGuid(),
            TypeId = typeId,
            StateId = stateId,
            SubmittedAt = submittedAt ?? s_now,
            LastModifiedAt = lastModifiedAt ?? s_now,
            SubmittedBy = "client-1",
            AssignedToId = assignedToId,
            Payload = payload ?? new BsonDocument(),
        };
        item.Payload["organisationName"] = item.Payload.GetValue("organisationName", name);
        await _persistence.CreateAsync(item, TestContext.Current.CancellationToken);
        return item;
    }

    private async Task<string[]> NamesMatchingAsync(WorkItemQuery query)
    {
        var page = await _persistence.QueryAsync(query, TestContext.Current.CancellationToken);
        return page.Items.Select(i => i.Payload["organisationName"].AsString).Order().ToArray();
    }

    [Fact]
    public async Task Q_matches_part_of_the_work_item_id()
    {
        await SeedAsync("Target", id: Guid.Parse("7a51c0de-0000-4000-8000-000000000751"));
        await SeedAsync("Other", id: Guid.Parse("11111111-0000-4000-8000-000000000001"));

        Assert.Equal(["Target"], await NamesMatchingAsync(new WorkItemQuery(Q: "7A51C0DE")));
    }

    [Fact]
    public async Task Q_matches_part_of_the_accreditation_id()
    {
        await SeedAsync("Target", new BsonDocument { ["accreditationId"] = "A27ER9006910246PL" });
        await SeedAsync("Other", new BsonDocument { ["accreditationId"] = "A27ER1234560001GL" });

        Assert.Equal(["Target"], await NamesMatchingAsync(new WorkItemQuery(Q: "9006910246")));
    }

    [Fact]
    public async Task Q_matches_the_application_reference_case_insensitively()
    {
        await SeedAsync("Target", new BsonDocument { ["applicationReference"] = "APEPL5005001" });
        await SeedAsync("Other", new BsonDocument { ["applicationReference"] = "APEGL5009002" });

        Assert.Equal(["Target"], await NamesMatchingAsync(new WorkItemQuery(Q: "apepl5005")));
    }

    // RA-898: an organisation id (the ReEx operatorOrganisationId or the org
    // number regulators see on cases) matches only as a whole, but the
    // application reference still matches partially. An application's AP…
    // reference embeds the zero-padded org number (ApplicationReferenceGenerator),
    // so part of an org number can still find it through the reference; an
    // in-year change's IYC-… reference does not embed it.
    private async Task SeedOrganisationIdsAsync()
    {
        await SeedAsync(
            "Application",
            new BsonDocument
            {
                ["operatorOrganisationId"] = "6650a1b2c3d4e5f6a7b8c9d0",
                ["operatorOrgNumber"] = new BsonInt32(522940),
                ["applicationReference"] = "AP27EA5229401AAPL",
            }
        );
        await SeedAsync(
            "In-year change",
            new BsonDocument
            {
                ["operatorOrganisationId"] = "6650a1b2c3d4e5f6a7b8c9d0",
                ["operatorOrgNumber"] = new BsonInt32(522940),
                ["applicationReference"] = "IYC-ORS-2027-00021",
            },
            typeId: "add-overseas-site"
        );
        await SeedAsync(
            "Other",
            new BsonDocument
            {
                ["operatorOrganisationId"] = "6650a1b2c3d4e5f6a7b8c9d1",
                ["operatorOrgNumber"] = new BsonInt32(500500),
                ["applicationReference"] = "AP27EA5005002BBGL",
            }
        );
    }

    [Theory]
    [InlineData("6650a1b2c3d4e5f6a7b8c9d0")]
    [InlineData("6650A1B2C3D4E5F6A7B8C9D0")]
    public async Task Q_matches_the_whole_organisation_id_ignoring_case(string q)
    {
        await SeedOrganisationIdsAsync();

        Assert.Equal(["Application", "In-year change"], await NamesMatchingAsync(new WorkItemQuery(Q: q)));
    }

    [Fact]
    public async Task Q_does_not_match_part_of_the_organisation_id()
    {
        await SeedOrganisationIdsAsync();

        Assert.Empty(await NamesMatchingAsync(new WorkItemQuery(Q: "6650a1b2")));
    }

    [Fact]
    public async Task Q_matches_the_whole_org_number()
    {
        await SeedOrganisationIdsAsync();

        Assert.Equal(["Application", "In-year change"], await NamesMatchingAsync(new WorkItemQuery(Q: "522940")));
    }

    [Fact]
    public async Task Q_matches_part_of_the_org_number_only_through_an_application_reference_that_embeds_it()
    {
        await SeedOrganisationIdsAsync();

        // "In-year change" has org number 522940 but an IYC-… reference, so it
        // shows operatorOrgNumber itself is not matched partially.
        Assert.Equal(["Application"], await NamesMatchingAsync(new WorkItemQuery(Q: "5229")));
    }

    [Fact]
    public async Task Q_matches_part_of_the_organisation_name()
    {
        await SeedAsync("Acme Plastics Ltd");
        await SeedAsync("Glass Works");

        Assert.Equal(["Acme Plastics Ltd"], await NamesMatchingAsync(new WorkItemQuery(Q: "plastics")));
    }

    [Fact]
    public async Task Q_treats_regex_characters_literally()
    {
        await SeedAsync("A.B Ltd");
        await SeedAsync("AxB Ltd");

        Assert.Equal(["A.B Ltd"], await NamesMatchingAsync(new WorkItemQuery(Q: "A.B")));
    }

    [Fact]
    public async Task Q_does_not_match_the_submitter()
    {
        // submittedBy is matched by 'search' (management-fe), not by 'q'.
        await SeedAsync("Target");

        Assert.Empty(await NamesMatchingAsync(new WorkItemQuery(Q: "client-1")));
    }

    [Fact]
    public async Task Assigned_true_returns_items_with_any_assignee_and_false_returns_unassigned_items()
    {
        await SeedAsync("Alice's", assignedToId: "alice");
        await SeedAsync("Bob's", assignedToId: "bob");
        await SeedAsync("Nobody's");

        Assert.Equal(["Alice's", "Bob's"], await NamesMatchingAsync(new WorkItemQuery(Assigned: true)));
        Assert.Equal(["Nobody's"], await NamesMatchingAsync(new WorkItemQuery(Assigned: false)));
    }

    [Fact]
    public async Task Archived_true_returns_items_with_archived_at_and_false_returns_the_rest()
    {
        await SeedAsync("Archived", new BsonDocument { ["archivedAt"] = new BsonDateTime(s_now) });
        await SeedAsync("Live");

        Assert.Equal(["Archived"], await NamesMatchingAsync(new WorkItemQuery(Archived: true)));
        Assert.Equal(["Live"], await NamesMatchingAsync(new WorkItemQuery(Archived: false)));
    }

    [Fact]
    public async Task Absent_assigned_and_archived_do_not_filter()
    {
        await SeedAsync("Archived and assigned", new BsonDocument { ["archivedAt"] = new BsonDateTime(s_now) }, "alice");
        await SeedAsync("Live and unassigned");

        Assert.Equal(
            ["Archived and assigned", "Live and unassigned"],
            await NamesMatchingAsync(new WorkItemQuery())
        );
    }

    // RA-751 AC8 ("as in RA-740"): most recently updated first.
    private async Task SeedLastModifiedAsync()
    {
        // Submitted in the opposite order to last-modified, so the default
        // (newest submitted) and the last-modified sort disagree.
        await SeedAsync("Changed 1h ago", lastModifiedAt: s_now.AddHours(-1), submittedAt: s_now.AddDays(-3));
        await SeedAsync("Changed 3h ago", lastModifiedAt: s_now.AddHours(-3), submittedAt: s_now.AddDays(-1));
        await SeedAsync("Changed 2h ago", lastModifiedAt: s_now.AddHours(-2), submittedAt: s_now.AddDays(-2));
    }

    private async Task<string[]> OrderedNamesAsync(WorkItemQuery query)
    {
        var page = await _persistence.QueryAsync(query, TestContext.Current.CancellationToken);
        return page.Items.Select(i => i.Payload["organisationName"].AsString).ToArray();
    }

    [Fact]
    public async Task Last_modified_sort_is_newest_first_by_default_and_with_dir_desc()
    {
        await SeedLastModifiedAsync();
        string[] newestFirst = ["Changed 1h ago", "Changed 2h ago", "Changed 3h ago"];

        Assert.Equal(newestFirst, await OrderedNamesAsync(new WorkItemQuery(Sort: "last-modified")));
        Assert.Equal(
            newestFirst,
            await OrderedNamesAsync(new WorkItemQuery(Sort: "last-modified", SortDescending: true))
        );
    }

    [Fact]
    public async Task Last_modified_sort_with_dir_asc_is_oldest_first()
    {
        await SeedLastModifiedAsync();

        Assert.Equal(
            ["Changed 3h ago", "Changed 2h ago", "Changed 1h ago"],
            await OrderedNamesAsync(new WorkItemQuery(Sort: "last-modified", SortDescending: false))
        );
    }

    [Fact]
    public async Task Last_modified_sort_breaks_ties_on_id_in_the_same_direction_and_pages_stably()
    {
        var low = Guid.Parse("00000000-0000-4000-8000-000000000001");
        var mid = Guid.Parse("00000000-0000-4000-8000-000000000002");
        var high = Guid.Parse("00000000-0000-4000-8000-000000000003");
        await SeedAsync("Mid", id: mid);
        await SeedAsync("High", id: high);
        await SeedAsync("Low", id: low);

        Assert.Equal(["High", "Mid", "Low"], await OrderedNamesAsync(new WorkItemQuery(Sort: "last-modified")));
        Assert.Equal(
            ["Low", "Mid", "High"],
            await OrderedNamesAsync(new WorkItemQuery(Sort: "last-modified", SortDescending: false))
        );
        Assert.Equal(
            ["Mid"],
            await OrderedNamesAsync(new WorkItemQuery(Sort: "last-modified", Page: 2, PageSize: 1))
        );
    }

    [Fact]
    public async Task Last_modified_sort_leaves_notes_and_audit_log_out_of_the_page()
    {
        var item = new WorkItem
        {
            TypeId = "re-accreditation",
            StateId = "submitted",
            SubmittedAt = s_now,
            LastModifiedAt = s_now,
            Payload = new BsonDocument { ["organisationName"] = "With history" },
            Notes = [new WorkItemNote { Text = "note", CreatedAt = s_now, CreatedBy = "u" }],
        };
        await _persistence.CreateAsync(item, TestContext.Current.CancellationToken);
        Assert.Single((await _persistence.GetByIdAsync(item.Id, TestContext.Current.CancellationToken))!.Notes);

        var page = await _persistence.QueryAsync(
            new WorkItemQuery(Sort: "last-modified"),
            TestContext.Current.CancellationToken
        );

        Assert.Empty(Assert.Single(page.Items).Notes);
    }

    [Fact]
    public async Task Default_order_is_still_newest_submitted_first()
    {
        await SeedLastModifiedAsync();

        Assert.Equal(
            ["Changed 3h ago", "Changed 2h ago", "Changed 1h ago"],
            await OrderedNamesAsync(new WorkItemQuery())
        );
    }

    // RA-755: accreditationNumber, the Admin UI Linked records panel's
    // "every work item for this accreditation". Re-accreditation keeps the
    // number in payload.accreditationId; the overseas site change types in
    // payload.accreditationReference.
    private const string Number = "A27ER9006910246PL";

    private async Task SeedOneAccreditationsWorkItemsAsync()
    {
        await SeedAsync("Re-accreditation", new BsonDocument { ["accreditationId"] = Number });
        await SeedAsync(
            "Add ORS",
            new BsonDocument { ["accreditationReference"] = Number },
            typeId: "add-overseas-site"
        );
        await SeedAsync(
            "Update ORS",
            new BsonDocument { ["accreditationReference"] = Number },
            typeId: "update-overseas-site"
        );
        await SeedAsync(
            "Withdraw ORS",
            new BsonDocument { ["accreditationReference"] = Number },
            typeId: "withdraw-overseas-site"
        );
    }

    [Fact]
    public async Task Accreditation_number_matches_every_types_field_exactly()
    {
        await SeedOneAccreditationsWorkItemsAsync();
        await SeedAsync("Other re-accreditation", new BsonDocument { ["accreditationId"] = "A27ER9006910322PL" });
        await SeedAsync(
            "Other ORS",
            new BsonDocument { ["accreditationReference"] = "A27ER9006910322PL" },
            typeId: "add-overseas-site"
        );
        await SeedAsync("No number");

        Assert.Equal(
            ["Add ORS", "Re-accreditation", "Update ORS", "Withdraw ORS"],
            await NamesMatchingAsync(new WorkItemQuery(AccreditationNumber: Number))
        );
    }

    [Theory]
    // Exact: neither a part of the number, a longer number containing it,
    // nor a different case matches. Numbers are minted upper-case by the
    // operator backend and the Admin UI links from the stored value itself.
    [InlineData("A27ER9006910246")]
    [InlineData("9006910246PL")]
    [InlineData("a27er9006910246pl")]
    [InlineData("A27ER9006910246P")]
    public async Task Accreditation_number_does_not_match_a_substring_or_a_different_case(string needle)
    {
        await SeedOneAccreditationsWorkItemsAsync();
        await SeedAsync(
            "Longer number",
            new BsonDocument { ["accreditationReference"] = "X" + Number + "X" },
            typeId: "add-overseas-site"
        );

        Assert.Empty(await NamesMatchingAsync(new WorkItemQuery(AccreditationNumber: needle)));
    }

    [Fact]
    public async Task Accreditation_number_is_trimmed_before_matching()
    {
        await SeedOneAccreditationsWorkItemsAsync();

        Assert.Equal(
            4,
            (await NamesMatchingAsync(new WorkItemQuery(AccreditationNumber: "  " + Number + " "))).Length
        );
    }

    [Fact]
    public async Task Accreditation_number_treats_regex_and_operator_characters_literally()
    {
        await SeedOneAccreditationsWorkItemsAsync();

        Assert.Empty(await NamesMatchingAsync(new WorkItemQuery(AccreditationNumber: "A27ER.*")));
        Assert.Empty(await NamesMatchingAsync(new WorkItemQuery(AccreditationNumber: "{\"$ne\":null}")));
    }

    [Fact]
    public async Task Accreditation_number_returns_approved_and_archived_items_with_no_archive_filter_sent()
    {
        // The Admin UI sends neither archived nor includeArchived and must get
        // every work item for the accreditation, decided and archived included.
        await SeedAsync(
            "Approved and archived",
            new BsonDocument { ["accreditationId"] = Number, ["archivedAt"] = new BsonDateTime(s_now) },
            stateId: "approved"
        );
        await SeedAsync(
            "Withdrawn ORS",
            new BsonDocument { ["accreditationReference"] = Number },
            typeId: "add-overseas-site",
            stateId: "withdrawn"
        );
        await SeedAsync(
            "Live ORS",
            new BsonDocument { ["accreditationReference"] = Number },
            typeId: "update-overseas-site"
        );

        Assert.Equal(
            ["Approved and archived", "Live ORS", "Withdrawn ORS"],
            await NamesMatchingAsync(new WorkItemQuery(AccreditationNumber: Number))
        );
    }

    [Fact]
    public async Task Accreditation_number_combines_with_the_other_filters()
    {
        await SeedOneAccreditationsWorkItemsAsync();
        await SeedAsync(
            "Assigned ORS",
            new BsonDocument { ["accreditationReference"] = Number },
            assignedToId: "alice",
            typeId: "add-overseas-site"
        );

        Assert.Equal(
            ["Add ORS", "Assigned ORS"],
            await NamesMatchingAsync(
                new WorkItemQuery(AccreditationNumber: Number, TypeIds: ["add-overseas-site"])
            )
        );
        Assert.Equal(
            ["Assigned ORS"],
            await NamesMatchingAsync(new WorkItemQuery(AccreditationNumber: Number, Assigned: true))
        );
        Assert.Equal(
            ["Re-accreditation"],
            await NamesMatchingAsync(new WorkItemQuery(AccreditationNumber: Number, Q: "Re-accred"))
        );
    }

    private async Task<string> WinningPlanAsync(WorkItemQuery query)
    {
        var filter = WorkItemPersistence
            .BuildFilter(query, new WorkItemRegistry([]))
            .Render(
                new RenderArgs<WorkItem>(
                    MongoDB.Bson.Serialization.BsonSerializer.LookupSerializer<WorkItem>(),
                    MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry
                )
            );

        var explain = await _clientFactory
            .GetClient()
            .GetDatabase(_databaseName)
            .RunCommandAsync<BsonDocument>(
                new BsonDocument
                {
                    ["explain"] = new BsonDocument { ["find"] = "workItems", ["filter"] = filter },
                    ["verbosity"] = "queryPlanner",
                },
                cancellationToken: TestContext.Current.CancellationToken
            );
        return explain["queryPlanner"]["winningPlan"].AsBsonDocument.ToJson();
    }

    [Fact]
    public async Task Accreditation_number_is_served_by_the_two_field_indexes_not_a_collection_scan()
    {
        await SeedOneAccreditationsWorkItemsAsync();

        var plan = await WinningPlanAsync(new WorkItemQuery(AccreditationNumber: Number));

        Assert.DoesNotContain("COLLSCAN", plan, StringComparison.Ordinal);
        Assert.Contains("payload.accreditationId_1", plan, StringComparison.Ordinal);
        Assert.Contains("payload.accreditationReference_1", plan, StringComparison.Ordinal);
    }

    // RA-755: registrationNumber. Re-accreditation keeps the registration
    // number in payload.registrationNumber; the overseas site change types in
    // payload.registrationReference.
    private const string Registration = "R25ER9006910001PL";

    private async Task SeedOneRegistrationsWorkItemsAsync()
    {
        await SeedAsync("Re-accreditation", new BsonDocument { ["registrationNumber"] = Registration });
        foreach (var (name, typeId) in new[]
        {
            ("Add ORS", "add-overseas-site"),
            ("Update ORS", "update-overseas-site"),
            ("Withdraw ORS", "withdraw-overseas-site"),
        })
        {
            await SeedAsync(name, new BsonDocument { ["registrationReference"] = Registration }, typeId: typeId);
        }
    }

    [Fact]
    public async Task Registration_number_matches_every_types_field_exactly()
    {
        await SeedOneRegistrationsWorkItemsAsync();
        await SeedAsync("Other re-accreditation", new BsonDocument { ["registrationNumber"] = "R25ER9006910002PL" });
        await SeedAsync(
            "Other ORS",
            new BsonDocument { ["registrationReference"] = "R25ER9006910002PL" },
            typeId: "add-overseas-site"
        );
        // A registration id is not a registration number.
        await SeedAsync(
            "Registration id only",
            new BsonDocument { ["operatorRegistrationId"] = Registration, ["registrationId"] = Registration }
        );

        Assert.Equal(
            ["Add ORS", "Re-accreditation", "Update ORS", "Withdraw ORS"],
            await NamesMatchingAsync(new WorkItemQuery(RegistrationNumber: "  " + Registration + " "))
        );
    }

    [Theory]
    [InlineData("R25ER9006910001")]
    [InlineData("9006910001PL")]
    [InlineData("r25er9006910001pl")]
    [InlineData("R25ER.*")]
    public async Task Registration_number_does_not_match_a_substring_a_different_case_or_a_pattern(string needle)
    {
        await SeedOneRegistrationsWorkItemsAsync();

        Assert.Empty(await NamesMatchingAsync(new WorkItemQuery(RegistrationNumber: needle)));
    }

    [Fact]
    public async Task Registration_number_returns_approved_and_archived_items_and_combines_with_other_filters()
    {
        await SeedAsync(
            "Approved and archived",
            new BsonDocument { ["registrationNumber"] = Registration, ["archivedAt"] = new BsonDateTime(s_now) },
            stateId: "approved"
        );
        await SeedAsync(
            "Assigned ORS",
            new BsonDocument { ["registrationReference"] = Registration },
            assignedToId: "alice",
            typeId: "add-overseas-site"
        );

        Assert.Equal(
            ["Approved and archived", "Assigned ORS"],
            await NamesMatchingAsync(new WorkItemQuery(RegistrationNumber: Registration))
        );
        Assert.Equal(
            ["Assigned ORS"],
            await NamesMatchingAsync(new WorkItemQuery(RegistrationNumber: Registration, Assigned: true))
        );
    }

    [Fact]
    public async Task Registration_number_is_served_by_the_two_field_indexes_not_a_collection_scan()
    {
        await SeedOneRegistrationsWorkItemsAsync();

        var plan = await WinningPlanAsync(new WorkItemQuery(RegistrationNumber: Registration));

        Assert.DoesNotContain("COLLSCAN", plan, StringComparison.Ordinal);
        Assert.Contains("payload.registrationNumber_1", plan, StringComparison.Ordinal);
        Assert.Contains("payload.registrationReference_1", plan, StringComparison.Ordinal);
    }

    // RA-755: operatorOrganisationId, the ReEx organisation id every type
    // keeps in payload.operatorOrganisationId.
    private const string Organisation = "0b2c1d6e-0000-4000-8000-000000000755";

    [Fact]
    public async Task Operator_organisation_id_matches_every_type_exactly()
    {
        foreach (var (name, typeId) in new[]
        {
            ("Re-accreditation", "re-accreditation"),
            ("Add ORS", "add-overseas-site"),
            ("Update ORS", "update-overseas-site"),
            ("Withdraw ORS", "withdraw-overseas-site"),
        })
        {
            await SeedAsync(name, new BsonDocument { ["operatorOrganisationId"] = Organisation }, typeId: typeId);
        }
        await SeedAsync(
            "Approved and archived",
            new BsonDocument { ["operatorOrganisationId"] = Organisation, ["archivedAt"] = new BsonDateTime(s_now) },
            stateId: "approved"
        );
        await SeedAsync("Other", new BsonDocument { ["operatorOrganisationId"] = "0b2c1d6e-0000-4000-8000-000000000756" });
        await SeedAsync("Longer", new BsonDocument { ["operatorOrganisationId"] = Organisation + "-x" });

        Assert.Equal(
            ["Add ORS", "Approved and archived", "Re-accreditation", "Update ORS", "Withdraw ORS"],
            await NamesMatchingAsync(new WorkItemQuery(OperatorOrganisationId: " " + Organisation))
        );
        Assert.Empty(await NamesMatchingAsync(new WorkItemQuery(OperatorOrganisationId: Organisation.ToUpperInvariant())));
        Assert.Empty(await NamesMatchingAsync(new WorkItemQuery(OperatorOrganisationId: "0b2c1d6e")));
    }

    [Fact]
    public async Task The_three_exact_ids_combine()
    {
        await SeedAsync(
            "All three",
            new BsonDocument
            {
                ["accreditationReference"] = Number,
                ["registrationReference"] = Registration,
                ["operatorOrganisationId"] = Organisation,
            },
            typeId: "add-overseas-site"
        );
        await SeedAsync(
            "Same organisation, other registration",
            new BsonDocument
            {
                ["registrationNumber"] = "R25ER9006910002PL",
                ["operatorOrganisationId"] = Organisation,
            }
        );

        Assert.Equal(
            ["All three"],
            await NamesMatchingAsync(
                new WorkItemQuery(
                    AccreditationNumber: Number,
                    RegistrationNumber: Registration,
                    OperatorOrganisationId: Organisation
                )
            )
        );
        Assert.Equal(
            ["All three", "Same organisation, other registration"],
            await NamesMatchingAsync(new WorkItemQuery(OperatorOrganisationId: Organisation))
        );
    }

    [Fact]
    public async Task Operator_organisation_id_is_served_by_its_index_not_a_collection_scan()
    {
        await SeedAsync("Target", new BsonDocument { ["operatorOrganisationId"] = Organisation });

        var plan = await WinningPlanAsync(new WorkItemQuery(OperatorOrganisationId: Organisation));

        Assert.DoesNotContain("COLLSCAN", plan, StringComparison.Ordinal);
        Assert.Contains("payload.operatorOrganisationId_1", plan, StringComparison.Ordinal);
    }
}
