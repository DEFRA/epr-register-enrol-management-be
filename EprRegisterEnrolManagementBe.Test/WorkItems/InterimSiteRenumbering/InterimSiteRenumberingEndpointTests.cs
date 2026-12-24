using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.AddOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.InterimSiteRenumbering;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.InterimSiteRenumbering;

/// <summary>
/// RA-872: the operator backend renumbers the interim sites Case Management holds
/// (<c>PUT /work-items/interim-site-numbers</c>) after the domain model migration renumbered them in Reg-Accred, so
/// both show one number. Each work item is matched by the id the request names, each interim site on it by its id and
/// old number, each work item is written with one audit entry, and a resend changes nothing.
/// </summary>
public sealed class InterimSiteRenumberingEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // The startup shape of the test that leaves closed work items out.
    private static readonly Dictionary<string, string> s_closedExcluded = new()
    {
        ["InterimSiteRenumbering:IncludeClosed"] = "false",
    };

    // RA-941: the class shares its apps (the default one and the closed-excluded one); each test gets the database a
    // fresh app would.
    public async ValueTask InitializeAsync()
    {
        await fixture.ForAsync(s_closedExcluded, captureLogs: false);
        await fixture.ResetAsync();
    }

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private const string Url = "/work-items/interim-site-numbers";
    private const string Reason = "Domain model migration renumbered the interim site";
    private const string Source = "Domain model migration";
    private const string OpenState = StandardWorkflow.AssessmentStartedStateId;
    private const string ClosedState = StandardWorkflow.ApprovedStateId;

    private static object Site(string siteId, string from, string to) =>
        new
        {
            siteId,
            fromSiteNumber = from,
            toSiteNumber = to,
        };

    private static object Item(Guid workItemId, params object[] sites) => new { workItemId, sites };

    private static object Body(params object[] workItems) =>
        new
        {
            reason = Reason,
            source = Source,
            requestId = "renumbering-1",
            workItems,
        };

    private static Task<HttpResponseMessage> PutAsync(
        HttpClient client,
        object body,
        CancellationToken ct,
        string clientId = CallerAccessPolicies.BackendClientIdDefault
    )
    {
        var request = new HttpRequestMessage(HttpMethod.Put, Url) { Content = JsonContent.Create(body) };
        request.Headers.Add(ClientIdDefaults.DefaultHeaderName, clientId);
        return client.SendAsync(request, ct);
    }

    private static BsonDocument Interim(int siteId, string number, string name = "Graz Transfer Hub") =>
        new()
        {
            ["siteId"] = siteId,
            ["siteNumber"] = number,
            ["siteName"] = name,
            ["country"] = "Austria",
        };

    /// <summary>An ORS as a work item holds it, with its interim sites listed and the first mirrored in <c>interimSite</c>.</summary>
    private static BsonDocument Ors(int siteId, params BsonDocument[] interims)
    {
        var ors = new BsonDocument
        {
            ["siteId"] = siteId,
            ["orsId"] = "100",
            ["interimSites"] = new BsonArray(interims),
        };
        if (interims.Length > 0)
        {
            ors["interimSite"] = interims[0].DeepClone();
        }
        return ors;
    }

    private static async Task<Guid> SeedReAccreditationAsync(
        OverseasSiteAppFactory factory,
        CancellationToken ct,
        string stateId,
        params BsonDocument[] sites
    )
    {
        var type = new ReAccreditationType();
        var id = Guid.NewGuid();
        await factory.Persistence.CreateAsync(
            new WorkItem
            {
                Id = id,
                TypeId = ReAccreditationType.Id,
                StateId = stateId,
                SubmittedBy = "epr-register-enrol-backend",
                TemplateSnapshot = WorkItemTemplateSnapshot.Capture(type),
                TemplateVersion = type.TemplateVersion,
                Payload = new BsonDocument { ["overseasSites"] = new BsonDocument { ["sites"] = new BsonArray(sites) } },
            },
            ct
        );
        return id;
    }

    /// <summary>An in-year add-ORS work item, which holds its one ORS in <c>payload.site</c>.</summary>
    private static async Task<Guid> SeedAddOverseasSiteAsync(
        OverseasSiteAppFactory factory,
        CancellationToken ct,
        string stateId,
        BsonDocument site
    )
    {
        var type = new AddOverseasSiteType();
        var id = Guid.NewGuid();
        await factory.Persistence.CreateAsync(
            new WorkItem
            {
                Id = id,
                TypeId = AddOverseasSiteType.Id,
                StateId = stateId,
                SubmittedBy = "epr-register-enrol-backend",
                TemplateSnapshot = WorkItemTemplateSnapshot.Capture(type),
                TemplateVersion = type.TemplateVersion,
                Payload = new BsonDocument { ["site"] = site },
            },
            ct
        );
        return id;
    }

    private static BsonValue SitesOf(WorkItem item) => item.Payload["overseasSites"]["sites"];

    private static async Task<string> OutcomeOfAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return Assert.Single(body.GetProperty("workItems").EnumerateArray()).GetProperty("outcome").GetString()!;
    }

    [Fact]
    public async Task A_re_accreditation_interim_site_is_renumbered_in_the_list_and_the_mirror_and_audited()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101"), Interim(3, "002", "Linz Depot")));
        var before = await factory.Persistence.GetByIdAsync(id, ct);

        var response = await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(InterimSiteRenumberingOutcomes.Updated, await OutcomeOfAsync(response, ct));
        var item = (await factory.Persistence.GetByIdAsync(id, ct))!;
        var ors = SitesOf(item)[0];
        Assert.Equal("003", ors["interimSites"][0]["siteNumber"].AsString);
        Assert.Equal("002", ors["interimSites"][1]["siteNumber"].AsString);
        Assert.Equal("003", ors["interimSite"]["siteNumber"].AsString);
        Assert.Equal(OpenState, item.StateId);
        Assert.Equal(before!.Version + 1, item.Version);

        var entry = Assert.Single(item.AuditLog, a => a.Action == InterimSiteRenumberingService.AuditAction);
        Assert.Equal("Interim site numbers renumbered", entry.ActionDisplayName);
        Assert.Equal("alice-1", entry.CreatedBy);
        Assert.Equal("Alice Example", entry.CreatedByName);
        Assert.Equal(OpenState, entry.StateId);
        Assert.Equal(Reason, entry.Details["reason"]);
        Assert.Equal(Source, entry.Details["source"]);
        Assert.Equal("renumbering-1", entry.Details["requestId"]);
        Assert.Equal("1", entry.Details["siteCount"]);
        Assert.Equal("2", entry.Details["sites.0.siteId"]);
        Assert.Equal("Graz Transfer Hub", entry.Details["sites.0.siteName"]);
        Assert.Equal("SN-0101", entry.Details["sites.0.from"]);
        Assert.Equal("003", entry.Details["sites.0.to"]);
    }

    [Fact]
    public async Task An_in_year_add_overseas_site_item_is_renumbered()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedAddOverseasSiteAsync(factory, ct, OpenState, Ors(7, Interim(8, "SN-0101")));

        var response = await PutAsync(client, Body(Item(id, Site("8", "SN-0101", "003"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = (await factory.Persistence.GetByIdAsync(id, ct))!.Payload["site"];
        Assert.Equal("003", site["interimSites"][0]["siteNumber"].AsString);
        Assert.Equal("003", site["interimSite"]["siteNumber"].AsString);
    }

    [Fact]
    public async Task Sending_the_same_renumbering_again_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));
        await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"))), ct);
        var afterFirst = (await factory.Persistence.GetByIdAsync(id, ct))!;

        var response = await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(InterimSiteRenumberingOutcomes.Unchanged, await OutcomeOfAsync(response, ct));
        var item = (await factory.Persistence.GetByIdAsync(id, ct))!;
        Assert.Equal(afterFirst.Version, item.Version);
        Assert.Single(item.AuditLog, a => a.Action == InterimSiteRenumberingService.AuditAction);
    }

    [Fact]
    public async Task The_old_number_is_matched_ignoring_case()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "sn-0101")));

        var response = await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("003", SitesOf((await factory.Persistence.GetByIdAsync(id, ct))!)[0]["interimSites"][0]["siteNumber"].AsString);
    }

    [Fact]
    public async Task A_site_is_matched_by_its_id_not_by_another_site_holding_the_same_old_number()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        // The same legacy number on two ORSs is exactly what the migration renumbers; only the named site moves.
        var id = await SeedReAccreditationAsync(
            factory,
            ct,
            OpenState,
            Ors(1, Interim(2, "SN-0101")),
            Ors(4, Interim(5, "SN-0101", "Vienna Yard"))
        );

        var response = await PutAsync(client, Body(Item(id, Site("5", "SN-0101", "004"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sites = SitesOf((await factory.Persistence.GetByIdAsync(id, ct))!);
        Assert.Equal("SN-0101", sites[0]["interimSites"][0]["siteNumber"].AsString);
        Assert.Equal("004", sites[1]["interimSites"][0]["siteNumber"].AsString);
    }

    [Fact]
    public async Task A_site_not_on_the_work_item_is_left_alone_and_named_as_not_held()
    {
        // Work items are snapshots and the backend sends an ORS's current interim sites to every item that covered it,
        // so a site an item legitimately never held (added later, removed, on an ORS it never selected) is normal:
        // nothing to fix, so settled, but its id is returned for the backend to log.
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(client, Body(Item(id, Site("9", "SN-0101", "003"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var outcome = Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray());
        Assert.Equal(InterimSiteRenumberingOutcomes.Unchanged, outcome.GetProperty("outcome").GetString());
        Assert.Equal(["9"], outcome.GetProperty("notHeldSiteIds").EnumerateArray().Select(s => s.GetString()));
        Assert.Equal("SN-0101", SitesOf((await factory.Persistence.GetByIdAsync(id, ct))!)[0]["interimSites"][0]["siteNumber"].AsString);
    }

    [Fact]
    public async Task A_work_item_holding_only_some_of_the_requested_sites_has_the_held_ones_renumbered()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"), Site("9", "SN-0102", "004"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var outcome = Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray());
        Assert.Equal(InterimSiteRenumberingOutcomes.Updated, outcome.GetProperty("outcome").GetString());
        Assert.Equal(["9"], outcome.GetProperty("notHeldSiteIds").EnumerateArray().Select(s => s.GetString()));
        var item = (await factory.Persistence.GetByIdAsync(id, ct))!;
        Assert.Equal("003", SitesOf(item)[0]["interimSites"][0]["siteNumber"].AsString);
        var entry = Assert.Single(item.AuditLog, a => a.Action == InterimSiteRenumberingService.AuditAction);
        Assert.Equal("1", entry.Details["siteCount"]);
    }

    [Fact]
    public async Task A_work_item_holding_every_requested_site_names_none_as_not_held()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"))), ct);

        var outcome = Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray());
        Assert.Empty(outcome.GetProperty("notHeldSiteIds").EnumerateArray());
    }

    [Fact]
    public async Task A_site_holding_neither_number_is_a_conflict_and_the_other_work_items_are_still_renumbered()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var conflicting = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0999")));
        var fine = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(
            client,
            Body(Item(conflicting, Site("2", "SN-0101", "003")), Item(fine, Site("2", "SN-0101", "003"))),
            ct
        );

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var outcomes = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray().ToList();
        Assert.Equal("conflict", outcomes[0].GetProperty("outcome").GetString());
        Assert.Contains("SN-0999", outcomes[0].GetProperty("detail").GetString());
        Assert.Equal("updated", outcomes[1].GetProperty("outcome").GetString());
        Assert.Equal("SN-0999", SitesOf((await factory.Persistence.GetByIdAsync(conflicting, ct))!)[0]["interimSites"][0]["siteNumber"].AsString);
        Assert.Equal("003", SitesOf((await factory.Persistence.GetByIdAsync(fine, ct))!)[0]["interimSites"][0]["siteNumber"].AsString);
    }

    [Fact]
    public async Task A_missing_work_item_is_not_found_and_the_others_are_still_renumbered()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var missing = Guid.NewGuid();
        var fine = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(
            client,
            Body(Item(missing, Site("2", "SN-0101", "003")), Item(fine, Site("2", "SN-0101", "003"))),
            ct
        );

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var outcomes = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray().ToList();
        Assert.Equal(missing, outcomes[0].GetProperty("workItemId").GetGuid());
        Assert.Equal("not-found", outcomes[0].GetProperty("outcome").GetString());
        Assert.Equal("updated", outcomes[1].GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_closed_work_item_is_renumbered_by_default()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, ClosedState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(InterimSiteRenumberingOutcomes.Updated, await OutcomeOfAsync(response, ct));
        var item = (await factory.Persistence.GetByIdAsync(id, ct))!;
        Assert.Equal("003", SitesOf(item)[0]["interimSites"][0]["siteNumber"].AsString);
        Assert.Equal(ClosedState, item.StateId);
    }

    [Fact]
    public async Task A_closed_work_item_keeps_its_number_when_closed_items_are_excluded()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture)
        {
            Settings = s_closedExcluded,
        };
        using var client = factory.CreateClient();
        var closed = await SeedReAccreditationAsync(factory, ct, ClosedState, Ors(1, Interim(2, "SN-0101")));
        var open = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(
            client,
            Body(Item(closed, Site("2", "SN-0101", "003")), Item(open, Site("2", "SN-0101", "003"))),
            ct
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var outcomes = (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray().ToList();
        Assert.Equal("skipped-closed", outcomes[0].GetProperty("outcome").GetString());
        Assert.Equal("updated", outcomes[1].GetProperty("outcome").GetString());
        var closedItem = (await factory.Persistence.GetByIdAsync(closed, ct))!;
        Assert.Equal("SN-0101", SitesOf(closedItem)[0]["interimSites"][0]["siteNumber"].AsString);
        Assert.DoesNotContain(closedItem.AuditLog, a => a.Action == InterimSiteRenumberingService.AuditAction);
        Assert.Equal("003", SitesOf((await factory.Persistence.GetByIdAsync(open, ct))!)[0]["interimSites"][0]["siteNumber"].AsString);
    }

    [Theory]
    [InlineData("frontend")]
    [InlineData("test-client")]
    public async Task Any_caller_but_the_operator_backend_is_forbidden(string clientId)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"))), ct, clientId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("SN-0101", SitesOf((await factory.Persistence.GetByIdAsync(id, ct))!)[0]["interimSites"][0]["siteNumber"].AsString);
    }

    [Fact]
    public async Task A_request_without_a_user_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove("x-cdp-user-id");
        client.DefaultRequestHeaders.Remove("x-cdp-user-name");
        var id = await SeedReAccreditationAsync(factory, ct, OpenState, Ors(1, Interim(2, "SN-0101")));

        var response = await PutAsync(client, Body(Item(id, Site("2", "SN-0101", "003"))), ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("SN-0101", SitesOf((await factory.Persistence.GetByIdAsync(id, ct))!)[0]["interimSites"][0]["siteNumber"].AsString);
    }

    public static TheoryData<string, string> InvalidBodies =>
        new()
        {
            { """{"source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromSiteNumber":"SN-0101","toSiteNumber":"003"}]}]}""", "reason-required" },
            { """{"reason":"r","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromSiteNumber":"SN-0101","toSiteNumber":"003"}]}]}""", "source-required" },
            { """{"reason":"r","source":"s","workItems":[]}""", "work-items-required" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[]}]}""", "sites-required" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"00000000-0000-0000-0000-000000000000","sites":[{"siteId":"1","fromSiteNumber":"SN-0101","toSiteNumber":"003"}]}]}""", "work-item-id-required" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","toSiteNumber":"003"}]}]}""", "from-site-number-required" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromSiteNumber":"SN-0101","toSiteNumber":""}]}]}""", "to-site-number-invalid" },
        };

    [Theory]
    [MemberData(nameof(InvalidBodies))]
    public async Task An_invalid_body_is_refused_before_anything_is_read(string json, string errorCode)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var request = new HttpRequestMessage(HttpMethod.Put, Url)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(ClientIdDefaults.DefaultHeaderName, CallerAccessPolicies.BackendClientIdDefault);
        var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(errorCode, problem.GetProperty("errorCode").GetString());
    }
}
