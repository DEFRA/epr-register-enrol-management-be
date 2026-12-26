using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.OrsIdCorrection;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.OrsIdCorrection;

/// <summary>
/// RA-867: the operator backend corrects the ORS IDs Case Management holds
/// (<c>PUT /work-items/ors-ids</c>), as the last step of a Reg-Accred ORS ID
/// alignment. Every work item is checked before any is written, each work item
/// is written atomically with one <c>ors-ids-corrected</c> audit entry, and a
/// resend changes nothing.
/// </summary>
public sealed class OrsIdCorrectionEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private const string Url = "/work-items/ors-ids";
    private const string Reason = "Admin data correction";
    private const string Source = "Re/Ex admin";

    private static object Site(string siteId, string from, string to) =>
        new
        {
            siteId,
            fromOrsId = from,
            toOrsId = to,
        };

    private static object Item(Guid workItemId, params object[] sites) => new { workItemId, sites };

    private static object Body(params object[] workItems) =>
        new
        {
            reason = Reason,
            source = Source,
            workItems,
        };

    /// <summary>
    /// Sends the PUT as <paramref name="clientId"/>, by default the operator backend. The factory's
    /// client otherwise asserts <c>test-client</c>, with user <c>alice-1</c> / <c>Alice Example</c>.
    /// </summary>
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

    private static BsonDocument OrsSite(int siteId, string orsId, string name) =>
        new()
        {
            ["siteId"] = siteId,
            ["orsId"] = orsId,
            ["siteName"] = name,
            ["country"] = "Netherlands",
        };

    /// <summary>A re-accreditation work item holding <paramref name="sites"/>, in <paramref name="stateId"/>.</summary>
    private static async Task<Guid> SeedReAccreditationAsync(
        OverseasSiteAppFactory factory,
        CancellationToken ct,
        string stateId = "assessment-in-progress",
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

    private static string OrsIdOf(WorkItem item, int index) =>
        item.Payload["overseasSites"]["sites"][index]["orsId"].AsString;

    [Fact]
    public async Task The_operator_backend_corrects_a_re_accreditation_site_and_it_is_audited()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "007", "Rotterdam"), OrsSite(2, "002", "Antwerp")]);
        var before = await factory.Persistence.GetByIdAsync(id, ct);

        var response = await PutAsync(client, Body(Item(id, Site("1", "007", "003"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var outcome = Assert.Single(body.GetProperty("workItems").EnumerateArray());
        Assert.Equal(id, outcome.GetProperty("workItemId").GetGuid());
        Assert.Equal("updated", outcome.GetProperty("outcome").GetString());

        var item = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("003", OrsIdOf(item!, 0));
        Assert.Equal("002", OrsIdOf(item!, 1));
        Assert.Equal("assessment-in-progress", item!.StateId);
        Assert.Equal(before!.Version + 1, item.Version);

        var entry = Assert.Single(item.AuditLog, a => a.Action == OrsIdCorrectionService.AuditAction);
        Assert.Equal("ORS IDs corrected", entry.ActionDisplayName);
        Assert.Equal("alice-1", entry.CreatedBy);
        Assert.Equal("Alice Example", entry.CreatedByName);
        Assert.Equal("assessment-in-progress", entry.StateId);
        Assert.Equal(Reason, entry.Details["reason"]);
        Assert.Equal(Source, entry.Details["source"]);
        Assert.Equal("1", entry.Details["siteCount"]);
        Assert.Equal("1", entry.Details["sites.0.siteId"]);
        Assert.Equal("Rotterdam", entry.Details["sites.0.siteName"]);
        Assert.Equal("Netherlands", entry.Details["sites.0.country"]);
        Assert.Equal("007", entry.Details["sites.0.from"]);
        Assert.Equal("003", entry.Details["sites.0.to"]);
    }

    [Fact]
    public async Task Two_sites_swap_ids_in_one_audit_entry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "001", "A"), OrsSite(2, "002", "B")]);

        var response = await PutAsync(client, Body(Item(id, Site("1", "001", "002"), Site("2", "002", "001"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("002", OrsIdOf(item!, 0));
        Assert.Equal("001", OrsIdOf(item!, 1));
        var entry = Assert.Single(item!.AuditLog, a => a.Action == OrsIdCorrectionService.AuditAction);
        Assert.Equal("2", entry.Details["siteCount"]);
    }

    [Fact]
    public async Task An_in_year_site_work_item_is_corrected_in_any_state()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var inYear = (await factory.SubmitAsync(client, "ors-id-correction-iyc", siteCount: 1, ct))[0];
        var closed = await SeedReAccreditationAsync(factory, ct, stateId: "approved", sites: [OrsSite(5, "ORS-001", "C")]);

        var response = await PutAsync(
            client,
            Body(Item(inYear, Site("site-1", "ORS-001", "004")), Item(closed, Site("5", "ORS-001", "004"))),
            ct
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var site = (await factory.Persistence.GetByIdAsync(inYear, ct))!.Payload["site"];
        Assert.Equal("004", site["orsId"].AsString);
        Assert.Equal("004", OrsIdOf((await factory.Persistence.GetByIdAsync(closed, ct))!, 0));
    }

    [Fact]
    public async Task Sending_the_same_correction_again_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "007", "A")]);
        var body = Body(Item(id, Site("1", "007", "003")));
        await PutAsync(client, body, ct);
        var afterFirst = await factory.Persistence.GetByIdAsync(id, ct);

        var again = await PutAsync(client, body, ct);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var outcome = Assert.Single((await again.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray());
        Assert.Equal("unchanged", outcome.GetProperty("outcome").GetString());
        var item = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal(afterFirst!.Version, item!.Version);
        Assert.Single(item.AuditLog, a => a.Action == OrsIdCorrectionService.AuditAction);
    }

    [Fact]
    public async Task An_original_that_lands_after_its_own_reversal_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "007", "Rotterdam")]);

        // The put-back arrives first: the work item still holds the original's from ID, so the reversal finds it
        // already correct and records the request it puts back.
        var reversal = await PutAsync(
            client,
            new
            {
                reason = Reason,
                source = Source,
                requestId = "put-back-1",
                reversalOf = "req-1",
                workItems = new[] { Item(id, Site("1", "003", "007")) },
            },
            ct
        );
        Assert.Equal(HttpStatusCode.OK, reversal.StatusCode);
        Assert.Contains("req-1", (await factory.Persistence.GetByIdAsync(id, ct))!.ReversedOrsIdRequests!);

        var original = await PutAsync(
            client,
            new
            {
                reason = Reason,
                source = Source,
                requestId = "req-1",
                workItems = new[] { Item(id, Site("1", "007", "003")) },
            },
            ct
        );

        Assert.Equal(HttpStatusCode.OK, original.StatusCode);
        var outcome = Assert.Single((await original.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray());
        Assert.Equal("unchanged", outcome.GetProperty("outcome").GetString());
        var item = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("007", OrsIdOf(item!, 0));
        Assert.DoesNotContain(item!.AuditLog, a => a.Action == OrsIdCorrectionService.AuditAction);
    }

    [Fact]
    public async Task A_reversal_that_changes_a_site_is_audited_as_a_put_back_of_the_request()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "003", "Rotterdam")]);

        var response = await PutAsync(
            client,
            new
            {
                reason = Reason,
                source = Source,
                requestId = "put-back-1",
                reversalOf = "req-1",
                workItems = new[] { Item(id, Site("1", "003", "007")) },
            },
            ct
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entry = Assert.Single((await factory.Persistence.GetByIdAsync(id, ct))!.AuditLog, a => a.Action == OrsIdCorrectionService.AuditAction);
        Assert.Equal("ORS ID correction put back", entry.ActionDisplayName);
        Assert.Equal("req-1", entry.Details["reversalOf"]);
        Assert.Equal("put-back-1", entry.Details["requestId"]);
    }

    [Fact]
    public async Task A_site_holding_neither_id_refuses_the_whole_batch_and_writes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var good = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "007", "A")]);
        var moved = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "009", "B")]);

        var response = await PutAsync(
            client,
            Body(Item(good, Site("1", "007", "003")), Item(moved, Site("1", "007", "003"))),
            ct
        );

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("ors-id-correction-refused", problem.GetProperty("errorCode").GetString());
        var outcomes = problem.GetProperty("workItems").EnumerateArray().ToDictionary(
            o => o.GetProperty("workItemId").GetGuid(),
            o => o.GetProperty("outcome").GetString()
        );
        Assert.Equal("not-applied", outcomes[good]);
        Assert.Equal("conflict", outcomes[moved]);
        Assert.Equal("007", OrsIdOf((await factory.Persistence.GetByIdAsync(good, ct))!, 0));
        Assert.Empty((await factory.Persistence.GetByIdAsync(good, ct))!.AuditLog);
    }

    [Fact]
    public async Task A_missing_work_item_refuses_the_batch()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "007", "A")]);
        var missing = Guid.NewGuid();

        var response = await PutAsync(
            client,
            Body(Item(id, Site("1", "007", "003")), Item(missing, Site("1", "001", "002"))),
            ct
        );

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var outcomes = (await response.Content.ReadFromJsonAsync<JsonElement>(ct))
            .GetProperty("workItems")
            .EnumerateArray()
            .ToDictionary(o => o.GetProperty("workItemId").GetGuid(), o => o.GetProperty("outcome").GetString());
        Assert.Equal("not-applied", outcomes[id]);
        Assert.Equal("not-found", outcomes[missing]);
        Assert.Equal("007", OrsIdOf((await factory.Persistence.GetByIdAsync(id, ct))!, 0));
    }

    // RA-867 review: the operator backend sends every year's record of an ORS, and a re-accreditation work item
    // holds only the sites selected when it was submitted. A site it never held has nothing to correct.
    [Fact]
    public async Task A_site_not_on_the_work_item_is_left_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "007", "A")]);

        var response = await PutAsync(client, Body(Item(id, Site("99", "007", "003"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var outcome = Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("workItems").EnumerateArray());
        Assert.Equal("unchanged", outcome.GetProperty("outcome").GetString());
        Assert.Equal("007", OrsIdOf((await factory.Persistence.GetByIdAsync(id, ct))!, 0));
    }

    // RA-867 review: an in-year item holds one site, and the operator backend may since have rewritten the site id
    // it holds for it (a registration-only item's id follows its ORS ID). The one site is matched by its ORS ID.
    [Fact]
    public async Task An_in_year_site_is_matched_whatever_site_id_it_is_sent_under()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var inYear = (await factory.SubmitAsync(client, "ors-id-correction-site-id", siteCount: 1, ct))[0];

        var response = await PutAsync(client, Body(Item(inYear, Site("7", "ORS-001", "004"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("004", (await factory.Persistence.GetByIdAsync(inYear, ct))!.Payload["site"]["orsId"].AsString);
    }

    [Fact]
    public async Task A_correction_partly_applied_already_records_only_the_sites_it_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "003", "A"), OrsSite(2, "001", "B")]);

        var response = await PutAsync(client, Body(Item(id, Site("1", "007", "003"), Site("2", "001", "002"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entry = Assert.Single((await factory.Persistence.GetByIdAsync(id, ct))!.AuditLog, a => a.Action == OrsIdCorrectionService.AuditAction);
        Assert.Equal("1", entry.Details["siteCount"]);
        Assert.Equal("2", entry.Details["sites.0.siteId"]);
    }

    // RA-867 review: the operator backend puts a correction back by sending it reversed, so the ID it puts back can
    // be the malformed one it corrected.
    [Fact]
    public async Task A_correction_can_put_back_a_malformed_id()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "012", "A")]);

        var response = await PutAsync(client, Body(Item(id, Site("1", "012", "12"))), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("12", OrsIdOf((await factory.Persistence.GetByIdAsync(id, ct))!, 0));
    }

    [Fact]
    public async Task A_request_without_a_user_is_refused_before_its_body_is_checked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove("x-cdp-user-id");
        client.DefaultRequestHeaders.Remove("x-cdp-user-name");

        var response = await PutAsync(client, new { reason = "", source = "", workItems = Array.Empty<object>() }, ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("frontend")]
    [InlineData("test-client")]
    public async Task Any_caller_but_the_operator_backend_is_forbidden(string clientId)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "007", "A")]);

        var response = await PutAsync(client, Body(Item(id, Site("1", "007", "003"))), ct, clientId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("007", OrsIdOf((await factory.Persistence.GetByIdAsync(id, ct))!, 0));
    }

    [Fact]
    public async Task A_request_without_a_user_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove("x-cdp-user-id");
        client.DefaultRequestHeaders.Remove("x-cdp-user-name");
        var id = await SeedReAccreditationAsync(factory, ct, sites: [OrsSite(1, "007", "A")]);

        var response = await PutAsync(client, Body(Item(id, Site("1", "007", "003"))), ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("007", OrsIdOf((await factory.Persistence.GetByIdAsync(id, ct))!, 0));
    }

    public static TheoryData<string, string> InvalidBodies =>
        new()
        {
            { """{"source":"Re/Ex admin","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromOrsId":"007","toOrsId":"003"}]}]}""", "reason-required" },
            { $$"""{"reason":"{{new string('x', 501)}}","source":"Re/Ex admin","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromOrsId":"007","toOrsId":"003"}]}]}""", "reason-too-long" },
            { """{"reason":"r","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromOrsId":"007","toOrsId":"003"}]}]}""", "source-required" },
            { """{"reason":"r","source":"s","workItems":[]}""", "work-items-required" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[]}]}""", "sites-required" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromOrsId":"007","toOrsId":"003"}]},{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"2","fromOrsId":"001","toOrsId":"002"}]}]}""", "duplicate-work-item" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromOrsId":"007","toOrsId":"003"},{"siteId":"1","fromOrsId":"003","toOrsId":"007"}]}]}""", "duplicate-site" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"","fromOrsId":"007","toOrsId":"003"}]}]}""", "site-id-required" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","toOrsId":"003"}]}]}""", "from-ors-id-required" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromOrsId":"007","toOrsId":" "}]}]}""", "to-ors-id-invalid" },
            { $$"""{"reason":"r","source":"s","workItems":[{"workItemId":"6f1c2a52-6c55-4b3e-9a43-0c5c1f6c9a01","sites":[{"siteId":"1","fromOrsId":"007","toOrsId":"{{new string('9', 51)}}"}]}]}""", "to-ors-id-invalid" },
            { """{"reason":"r","source":"s","workItems":[{"workItemId":"00000000-0000-0000-0000-000000000000","sites":[{"siteId":"1","fromOrsId":"007","toOrsId":"003"}]}]}""", "work-item-id-required" },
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
