using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolManagementBe.Config;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InYearChanges;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using NSubstitute;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InYearChanges;

/// <summary>
/// RA-769: <c>GET /work-items/{id}/accreditation-summary</c>, the live accreditation behind an In-Year Change
/// case's Accreditation summary tab. Driven through the real ASP.NET pipeline with the production modules
/// registered, against ephemeral MongoDB, from a submission posted as the operator backend posts it. The operator
/// backend read adapter is a fake.
/// </summary>
public sealed class AccreditationSummaryEndpointTests(MongoIntegrationFixture fixture)
{
    private const string ApplicationId = "6a1b2c3d4e5f6a1b2c3d4e5f";

    private static readonly OperatorAccreditationSummary Live = new(
        OrganisationName: "Acme Recycling Ltd",
        OrganisationNumber: 500500,
        AccreditationNumber: "A26ER5003240164GR",
        RegistrationNumber: "R26ER5003240164GR",
        AccreditationYear: 2026,
        WasteProcessingType: "exporter",
        Material: "glass",
        GlassRecyclingProcess: "glass_re_melt",
        SiteAddress: "1 High Street, Leeds, LS1 1AA",
        CompanyRegisteredAddress: "2 Registered Road, York, YO1 1AA",
        Prns: new OperatorSummaryPrns(
            "UpTo500",
            [new OperatorSummaryAuthoriser("Ada Authoriser", "ada@example.com")]
        ),
        BusinessPlan: new OperatorSummaryBusinessPlan { OtherPercent = 100, OtherDetail = "Everything else" },
        SamplingPlan: new OperatorSummaryFiles(
            [new OperatorSummaryFile("sp-1", "plan.pdf", "application/pdf", "Clean", "plans/sp-1.pdf", "plans-bucket")]
        ),
        OverseasSites:
        [
            new OperatorSummarySite(
                SiteId: 7,
                OrsId: "001",
                SiteName: "Example Recycling GmbH",
                SiteAddress: null,
                AddressLine1: "1 Test Strasse",
                AddressLine2: null,
                TownOrCity: "Bremen",
                Country: "Germany",
                Coordinates: "51.847,7.123",
                ContactName: "Hans Contact",
                ContactEmail: "hans@example.de",
                ContactPhone: "+49 123",
                OperationCodes: ["R4"],
                Code1: "B1010",
                Code2: null,
                Code3: null,
                RepatriatedLoads: "As per article 18",
                ConditionsOfExport: true,
                IsEu: true,
                IsOecd: true
            ),
        ]
    );

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OverseasSiteAppFactory NewFactory(
        MongoIntegrationFixture fixture,
        IAccreditationSummaryAdapter adapter,
        bool testOrganisations = false,
        CapturingLoggerProvider? logs = null
    )
    {
        return new OverseasSiteAppFactory(fixture)
        {
            Settings = new Dictionary<string, string>
            {
                [TestOrganisations.EnabledKey] = testOrganisations ? "true" : "false",
            },
            ConfigureTestServices = services =>
            {
                // The fake stands in for the real adapter. With test organisations on, production registers the
                // decorator over the real adapter (see TestOrganisationsWiringTests), so do the same over the fake.
                services.RemoveAll<IAccreditationSummaryAdapter>();
                services.AddSingleton<IAccreditationSummaryAdapter>(
                    testOrganisations ? new TestOrganisationAccreditationSummaryAdapter(adapter) : adapter
                );
                if (logs is not null)
                {
                    // Serilog owns the factory in the real host, so replace it to capture what the endpoint logs.
                    services.RemoveAll<ILoggerFactory>();
                    services.AddSingleton<ILoggerFactory>(_ =>
                        LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs))
                    );
                }
            },
        };
    }

    private static IAccreditationSummaryAdapter AdapterReturning(AccreditationSummaryReadResult result)
    {
        var adapter = Substitute.For<IAccreditationSummaryAdapter>();
        adapter
            .GetAccreditationSummaryAsync(Arg.Any<AccreditationSummaryReadRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(result));
        return adapter;
    }

    // An add-ORS submission as the operator backend posts it, with the fields the summary resolves from.
    private static async Task<Guid> SubmitAsync(
        OverseasSiteAppFactory factory,
        HttpClient client,
        string operatorRequestId,
        string organisationId = "org-1",
        string? applicationId = ApplicationId,
        string? requestApplicationId = null,
        bool siteOmitsApplicationId = false
    )
    {
        var body = AddOverseasSiteSubmissions.Body(operatorRequestId, siteCount: 1);
        var payload = body["payload"]!.AsObject();
        payload["operatorOrganisationId"] = organisationId;
        // RA-659: the operator backend sends each site's own accreditation application id, as an explicit null for a
        // registration-only site. Before RA-659 sites had no such key: it was sent once, for the whole submission.
        var site = payload["sites"]![0]!.AsObject();
        if (!siteOmitsApplicationId)
        {
            site["accreditationApplicationId"] = applicationId;
        }
        if (requestApplicationId is not null)
        {
            payload["accreditationApplicationId"] = requestApplicationId;
        }
        var response = await client.PostAsJsonAsync("/work-items", body, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return created.GetProperty("workItems")[0].GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task A_case_with_an_accreditation_shows_the_live_read_and_its_start_date()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.Success(Live));
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(factory, client, "summary-live", organisationId: "org-live");

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var accreditation = body.GetProperty("accreditation");
        Assert.Equal("Acme Recycling Ltd", accreditation.GetProperty("organisationName").GetString());
        Assert.Equal(500500, accreditation.GetProperty("organisationNumber").GetInt32());
        Assert.Equal("A26ER5003240164GR", accreditation.GetProperty("accreditationNumber").GetString());
        Assert.Equal("R26ER5003240164GR", accreditation.GetProperty("registrationNumber").GetString());
        Assert.Equal(2026, accreditation.GetProperty("accreditationYear").GetInt32());
        Assert.Equal("exporter", accreditation.GetProperty("wasteProcessingType").GetString());
        Assert.Equal("glass", accreditation.GetProperty("material").GetString());
        Assert.Equal("glass_re_melt", accreditation.GetProperty("glassRecyclingProcess").GetString());
        Assert.Equal("1 High Street, Leeds, LS1 1AA", accreditation.GetProperty("siteAddress").GetString());
        Assert.Equal(
            "2 Registered Road, York, YO1 1AA",
            accreditation.GetProperty("companyRegisteredAddress").GetString()
        );
        // Only the summary's own fields go on the wire, nothing derived.
        Assert.Equal(
            [
                "organisationName",
                "organisationNumber",
                "accreditationNumber",
                "registrationNumber",
                "accreditationYear",
                "wasteProcessingType",
                "material",
                "glassRecyclingProcess",
                "siteAddress",
                "companyRegisteredAddress",
                "prns",
                "businessPlan",
                "samplingPlan",
                "overseasSites",
            ],
            accreditation.EnumerateObject().Select(p => p.Name)
        );
        var prns = accreditation.GetProperty("prns");
        Assert.Equal("UpTo500", prns.GetProperty("plannedTonnageBand").GetString());
        var authoriser = Assert.Single(prns.GetProperty("authorisers").EnumerateArray());
        Assert.Equal("Ada Authoriser", authoriser.GetProperty("fullName").GetString());
        Assert.Equal("ada@example.com", authoriser.GetProperty("email").GetString());
        var plan = accreditation.GetProperty("businessPlan");
        Assert.Equal(100, plan.GetProperty("otherPercent").GetInt32());
        Assert.Equal("Everything else", plan.GetProperty("otherDetail").GetString());
        var site = Assert.Single(accreditation.GetProperty("overseasSites").EnumerateArray());
        Assert.Equal("001", site.GetProperty("orsId").GetString());
        Assert.Equal("Example Recycling GmbH", site.GetProperty("siteName").GetString());
        Assert.Equal("Bremen", site.GetProperty("townOrCity").GetString());
        Assert.Equal("R4", Assert.Single(site.GetProperty("operationCodes").EnumerateArray()).GetString());
        Assert.True(site.GetProperty("isEu").GetBoolean());
        // The files go through with their S3 location, for management-fe's server-side download.
        var planFile = Assert.Single(accreditation.GetProperty("samplingPlan").GetProperty("files").EnumerateArray());
        Assert.Equal("sp-1", planFile.GetProperty("fileId").GetString());
        Assert.Equal("plans/sp-1.pdf", planFile.GetProperty("s3Key").GetString());
        Assert.Equal("plans-bucket", planFile.GetProperty("s3Bucket").GetString());
        // No re-accreditation work item holds this accreditation number: 1 January of the accreditation year.
        Assert.Equal("2026-01-01", body.GetProperty("accreditationStartDate").GetString());
        await adapter
            .Received(1)
            .GetAccreditationSummaryAsync(
                Arg.Is<AccreditationSummaryReadRequest>(r =>
                    r.OrganisationId == "org-live" && r.ApplicationId == ApplicationId
                ),
                Arg.Any<CancellationToken>()
            );
    }

    // The re-accreditation work item that issued an accreditation: its number and start date on the payload.
    private static async Task StoreReAccreditationAsync(
        OverseasSiteAppFactory factory,
        string stateId,
        string accreditationNumber,
        DateOnly? startDate
    )
    {
        var type = new ReAccreditationType();
        // Stamped through the payload model, as the approval service does, so a change to how the date is stored
        // is seen here and not only in production.
        var payload = new ReAccreditationPayload
        {
            AccreditationId = accreditationNumber,
            AccreditationStartDate = startDate,
        }.ToBsonDocument();
        await factory.Persistence.CreateAsync(
            new WorkItem
            {
                Id = Guid.NewGuid(),
                TypeId = ReAccreditationType.Id,
                StateId = stateId,
                SubmittedBy = "test-client",
                TemplateSnapshot = WorkItemTemplateSnapshot.Capture(type),
                TemplateVersion = type.TemplateVersion,
                Payload = payload,
            },
            Ct
        );
    }

    private async Task<(HttpStatusCode Status, string? StartDate)> GetStartDateAsync(
        string stateId,
        DateOnly? storedStartDate,
        string storedNumber = "A26ER5003240164GR",
        CapturingLoggerProvider? logs = null
    )
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.Success(Live));
        await using var factory = NewFactory(fixture, adapter, logs: logs);
        using var client = factory.CreateClient();
        await StoreReAccreditationAsync(factory, stateId, storedNumber, storedStartDate);
        var id = await SubmitAsync(factory, client, "summary-start-date");

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        if (response.StatusCode != HttpStatusCode.OK)
        {
            return (response.StatusCode, null);
        }
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (response.StatusCode, body.GetProperty("accreditationStartDate").GetString());
    }

    [Fact]
    public async Task An_accreditation_granted_mid_year_shows_its_stored_start_date()
    {
        var (status, startDate) = await GetStartDateAsync("approved", new DateOnly(2026, 6, 15));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("2026-06-15", startDate);
    }

    [Fact]
    public async Task A_work_item_pending_contact_does_not_supply_the_start_date_even_if_it_carries_one()
    {
        var (status, startDate) = await GetStartDateAsync("approved-pending-contact", new DateOnly(2026, 6, 15));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("2026-01-01", startDate);
    }

    [Fact]
    public async Task A_granted_work_item_without_a_stored_date_falls_back_to_1_january()
    {
        var (status, startDate) = await GetStartDateAsync("approved", storedStartDate: null);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("2026-01-01", startDate);
    }

    [Fact]
    public async Task Using_the_1_january_fallback_logs_a_warning_with_the_reason()
    {
        var logs = new CapturingLoggerProvider();

        var (status, startDate) = await GetStartDateAsync("approved", storedStartDate: null, logs: logs);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("2026-01-01", startDate);
        var warning = Assert.Single(
            logs.Records,
            r => r.Level == LogLevel.Warning && r.Message.Contains("no stored start date", StringComparison.Ordinal)
        );
        Assert.Contains("A26ER5003240164GR", warning.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(StartDateMiss.NoUsableStartDate), warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_start_date_logs_no_fallback_warning()
    {
        var logs = new CapturingLoggerProvider();

        await GetStartDateAsync("approved", new DateOnly(2026, 6, 15), logs: logs);

        Assert.DoesNotContain(logs.Records, r => r.Message.Contains("no stored start date", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_the_work_item_with_this_accreditation_number_supplies_the_start_date()
    {
        var (status, startDate) = await GetStartDateAsync("approved", new DateOnly(2026, 6, 15), storedNumber: "A26ER5003240199GR");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("2026-01-01", startDate);
    }

    [Fact]
    public async Task A_failed_work_item_lookup_is_a_service_unavailable_never_a_guessed_date()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.Success(Live));
        await using var factory = new OverseasSiteAppFactory(fixture)
        {
            ConfigureTestServices = services =>
            {
                services.RemoveAll<IAccreditationSummaryAdapter>();
                services.AddSingleton(adapter);
                var real = services.Last(d => d.ServiceType == typeof(IWorkItemPersistence));
                services.Remove(real);
                services.AddSingleton<IWorkItemPersistence>(sp => new FailingLookupPersistence(
                    (IWorkItemPersistence)(
                        real.ImplementationInstance
                        ?? real.ImplementationFactory?.Invoke(sp)
                        ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!)
                    )
                ));
            },
        };
        using var client = factory.CreateClient();
        var id = await SubmitAsync(factory, client, "summary-lookup-failed");

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private sealed class FailingLookupPersistence(IWorkItemPersistence inner) : ForwardingWorkItemPersistence(inner)
    {
        public override Task<WorkItem?> FindBySubmissionKeyAsync(
            string typeId,
            string payloadField,
            string value,
            CancellationToken cancellationToken = default
        ) => Task.FromException<WorkItem?>(new InvalidOperationException("Injected lookup failure"));
    }

    [Fact]
    public async Task An_unknown_work_item_is_not_found()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.Success(Live));
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/work-items/{Guid.NewGuid()}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await adapter.DidNotReceiveWithAnyArgs().GetAccreditationSummaryAsync(default!, Ct);
    }

    [Fact]
    public async Task A_work_item_type_without_the_tab_is_rejected_as_the_wrong_type()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.Success(Live));
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var type = new ReAccreditationType();
        var id = Guid.NewGuid();
        await factory.Persistence.CreateAsync(
            new WorkItem
            {
                Id = id,
                TypeId = ReAccreditationType.Id,
                StateId = "submitted",
                SubmittedBy = "test-client",
                TemplateSnapshot = WorkItemTemplateSnapshot.Capture(type),
                TemplateVersion = type.TemplateVersion,
            },
            Ct
        );

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("wrong-work-item-type", problem.GetProperty("errorCode").GetString());
        await adapter.DidNotReceiveWithAnyArgs().GetAccreditationSummaryAsync(default!, Ct);
    }

    [Fact]
    public async Task A_registration_only_case_has_no_summary_and_makes_no_operator_call()
    {
        // The real adapter, with OperatorBackendApi:Enabled false (the default): a case with an application id is a
        // 503 (see below), so a 404 here shows the missing application id is answered before any read is attempted.
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(factory, client, "summary-registration-only", applicationId: null);

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task The_endpoint_passes_a_missing_application_id_to_the_adapter_which_decides_not_found()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(factory, client, "summary-no-application", applicationId: null);

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await adapter
            .Received(1)
            .GetAccreditationSummaryAsync(
                Arg.Is<AccreditationSummaryReadRequest>(r => r.OrganisationId == "org-1" && r.ApplicationId == null),
                Arg.Any<CancellationToken>()
            );
    }

    // RA-659: a work item submitted before sites carried their own id reads the submission's.
    [Fact]
    public async Task A_case_submitted_before_sites_carried_their_own_id_reads_the_submissions()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(
            factory,
            client,
            "summary-legacy",
            applicationId: null,
            requestApplicationId: ApplicationId,
            siteOmitsApplicationId: true
        );

        await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        await adapter
            .Received(1)
            .GetAccreditationSummaryAsync(
                Arg.Is<AccreditationSummaryReadRequest>(r => r.ApplicationId == ApplicationId),
                Arg.Any<CancellationToken>()
            );
    }

    // RA-659: one submission may mix accreditation and registration-only items, so a site's explicit null is
    // registration-only even though the submission names an accreditation.
    [Fact]
    public async Task A_site_naming_no_accreditation_is_registration_only_whatever_the_submission_names()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(
            factory,
            client,
            "summary-mixed",
            applicationId: null,
            requestApplicationId: ApplicationId
        );

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await adapter
            .Received(1)
            .GetAccreditationSummaryAsync(
                Arg.Is<AccreditationSummaryReadRequest>(r => r.ApplicationId == null),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task A_site_naming_its_accreditation_reads_its_own_whatever_the_submission_names()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(
            factory,
            client,
            "summary-own-id",
            applicationId: ApplicationId,
            requestApplicationId: "app-of-another-site"
        );

        await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        await adapter
            .Received(1)
            .GetAccreditationSummaryAsync(
                Arg.Is<AccreditationSummaryReadRequest>(r => r.ApplicationId == ApplicationId),
                Arg.Any<CancellationToken>()
            );
    }

    // RA-667 review (po9.21): a New approved ORS case shows the accreditation the new ORS joins, its own site's.
    [Fact]
    public async Task A_new_approved_ors_case_shows_the_accreditation_it_joins()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.Success(Live));
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var created = await client.PostAsJsonAsync(
            "/work-items",
            AddNewOverseasSiteSubmissions.MixedBody("summary-new-approved-ors"),
            Ct
        );
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var workItems = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("workItems");
        var approvedId = workItems[0].GetProperty("id").GetGuid();

        var response = await client.GetAsync($"/work-items/{approvedId}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await adapter
            .Received(1)
            .GetAccreditationSummaryAsync(
                Arg.Is<AccreditationSummaryReadRequest>(r => r.ApplicationId == "app-1"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task A_site_without_the_key_and_no_submission_id_is_registration_only()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(
            factory,
            client,
            "summary-no-key",
            applicationId: null,
            siteOmitsApplicationId: true
        );

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await adapter
            .Received(1)
            .GetAccreditationSummaryAsync(
                Arg.Is<AccreditationSummaryReadRequest>(r => r.ApplicationId == null),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task An_accreditation_the_operator_backend_does_not_hold_as_approved_is_not_found()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(factory, client, "summary-not-found");

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_failed_read_is_a_service_unavailable_never_a_guess()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.TransientFailure("operator backend is down"));
        await using var factory = NewFactory(fixture, adapter);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(factory, client, "summary-transient");

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task A_disabled_operator_backend_is_a_service_unavailable()
    {
        // The real adapter, with OperatorBackendApi:Enabled false (the default): a transient failure.
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(factory, client, "summary-disabled");

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task A_test_organisation_is_answered_from_the_stub_even_without_an_application_id()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter, testOrganisations: true);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(
            factory,
            client,
            "summary-stub",
            organisationId: "e2e-summary-stub",
            applicationId: null
        );

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var accreditation = body.GetProperty("accreditation");
        Assert.Equal("E2E Test Organisation Ltd", accreditation.GetProperty("organisationName").GetString());
        Assert.Equal(500999, accreditation.GetProperty("organisationNumber").GetInt32());
        Assert.Equal("A26ER9999999999PL", accreditation.GetProperty("accreditationNumber").GetString());
        Assert.Equal("R26ER9999999999PL", accreditation.GetProperty("registrationNumber").GetString());
        Assert.Equal(2026, accreditation.GetProperty("accreditationYear").GetInt32());
        Assert.Equal("exporter", accreditation.GetProperty("wasteProcessingType").GetString());
        Assert.Equal("plastic", accreditation.GetProperty("material").GetString());
        var stubPrns = accreditation.GetProperty("prns");
        Assert.Equal("UpTo5000", stubPrns.GetProperty("plannedTonnageBand").GetString());
        Assert.NotEmpty(stubPrns.GetProperty("authorisers").EnumerateArray());
        Assert.NotEqual(
            JsonValueKind.Null,
            accreditation.GetProperty("businessPlan").GetProperty("newInfrastructurePercent").ValueKind
        );
        // Several sites, in ORS id order, none of them marked new.
        var stubSites = accreditation.GetProperty("overseasSites").EnumerateArray().ToList();
        Assert.True(stubSites.Count >= 3);
        Assert.Equal(
            stubSites.Select(s => s.GetProperty("orsId").GetString()).OrderBy(id => id, StringComparer.Ordinal),
            stubSites.Select(s => s.GetProperty("orsId").GetString())
        );
        Assert.All(stubSites, s => Assert.False(string.IsNullOrWhiteSpace(s.GetProperty("siteName").GetString())));
        Assert.DoesNotContain("isNewSite", accreditation.GetRawText(), StringComparison.OrdinalIgnoreCase);
        // One site with a single interim site, one with several, and sites with none.
        var interimCounts = stubSites.Select(s => s.GetProperty("interimSites").GetArrayLength()).ToList();
        Assert.Contains(1, interimCounts);
        Assert.Contains(interimCounts, count => count > 1);
        Assert.Contains(0, interimCounts);
        Assert.DoesNotContain("removedAt", accreditation.GetRawText(), StringComparison.OrdinalIgnoreCase);
        // A sampling plan with a clean file and one that has not been scanned, and BES evidence on some sites.
        var samplingFiles = accreditation.GetProperty("samplingPlan").GetProperty("files").EnumerateArray().ToList();
        Assert.Contains(samplingFiles, f => f.GetProperty("scanStatus").GetString() == "Clean");
        Assert.Contains(samplingFiles, f => f.GetProperty("scanStatus").GetString() == "Pending");
        Assert.All(samplingFiles, f => Assert.False(string.IsNullOrWhiteSpace(f.GetProperty("s3Key").GetString())));
        var besCounts = stubSites.Select(s => s.GetProperty("besEvidence").GetProperty("files").GetArrayLength()).ToList();
        Assert.Contains(besCounts, count => count > 0);
        Assert.Contains(0, besCounts);
        var allFileIds = samplingFiles
            .Concat(stubSites.SelectMany(s => s.GetProperty("besEvidence").GetProperty("files").EnumerateArray()))
            .Select(f => f.GetProperty("fileId").GetString())
            .ToList();
        Assert.Equal(allFileIds.Count, allFileIds.Distinct().Count());
        Assert.Equal("2026-01-01", body.GetProperty("accreditationStartDate").GetString());
        await adapter.DidNotReceiveWithAnyArgs().GetAccreditationSummaryAsync(default!, Ct);
    }

    [Fact]
    public async Task The_stub_is_inactive_when_test_organisations_are_off()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter, testOrganisations: false);
        using var client = factory.CreateClient();
        var noApplication = await SubmitAsync(
            factory,
            client,
            "summary-stub-off-1",
            organisationId: "e2e-summary-stub-off",
            applicationId: null
        );
        var withApplication = await SubmitAsync(
            factory,
            client,
            "summary-stub-off-2",
            organisationId: "e2e-summary-stub-off"
        );

        var first = await client.GetAsync($"/work-items/{noApplication}/accreditation-summary", Ct);
        var second = await client.GetAsync($"/work-items/{withApplication}/accreditation-summary", Ct);

        // No stub: both reads go to the adapter (here: not found), as for any other organisation.
        Assert.Equal(HttpStatusCode.NotFound, first.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, second.StatusCode);
        await adapter
            .Received(2)
            .GetAccreditationSummaryAsync(
                Arg.Is<AccreditationSummaryReadRequest>(r => r.OrganisationId == "e2e-summary-stub-off"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task Only_the_lower_case_e2e_prefix_makes_a_test_organisation()
    {
        var adapter = AdapterReturning(AccreditationSummaryReadResult.NotFound());
        await using var factory = NewFactory(fixture, adapter, testOrganisations: true);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(
            factory,
            client,
            "summary-upper-prefix",
            organisationId: "E2E-summary",
            applicationId: null
        );

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
