using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.AddNewOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-659 / RA-796: new registered ORSs submitted to <c>POST /work-items</c>,
/// through the real pipeline with the production modules registered, against
/// ephemeral MongoDB. Each new ORS becomes its own "New registered ORS" work
/// item, with its own IYC-ORS reference from the series add and update share,
/// under the submission's one SUB reference.
/// </summary>
public sealed class AddNewOverseasSiteSubmissionEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> PostCreatedAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/work-items", body, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static List<string?> ApplicationReferences(JsonElement body) =>
        body.GetProperty("workItems")
            .EnumerateArray()
            .Select(w => w.GetProperty("applicationReference").GetString())
            .ToList();

    private static List<Guid> WorkItemIds(JsonElement body) =>
        body.GetProperty("workItems").EnumerateArray().Select(w => w.GetProperty("id").GetGuid()).ToList();

    private static JsonArray Sites(JsonObject body) => body["payload"]!["sites"]!.AsArray();

    private static async Task<List<WorkItem>> StoredAsync(OverseasSiteAppFactory factory, JsonElement body)
    {
        var stored = new List<WorkItem>();
        foreach (var id in WorkItemIds(body))
        {
            stored.Add((await factory.Persistence.GetByIdAsync(id, Ct))!);
        }
        return stored;
    }

    // RA-796 AC1: each new ORS is its own application, with no payment reference needed (AC04).
    [Fact]
    public async Task Two_new_orss_without_a_payment_reference_become_two_submitted_work_items()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var body = await PostCreatedAsync(client, AddNewOverseasSiteSubmissions.Body("request-new"));

        Assert.Equal("SUB-2026-0001", body.GetProperty("submissionReference").GetString());
        Assert.Equal(["IYC-ORS-2026-0001", "IYC-ORS-2026-0002"], ApplicationReferences(body));
        Assert.Equal(
            [-1, -2],
            body.GetProperty("workItems").EnumerateArray().Select(w => w.GetProperty("siteId").GetInt32())
        );
        var stored = await StoredAsync(factory, body);
        foreach (var (workItem, index) in stored.Select((w, i) => (w, i)))
        {
            Assert.Equal(AddNewOverseasSiteType.Id, workItem.TypeId);
            Assert.Equal("submitted", workItem.StateId);
            Assert.Equal("SUB-2026-0001", workItem.Payload["submissionReference"].AsString);
            Assert.Equal(2, workItem.Payload["submissionSize"].AsInt32);
            Assert.False(workItem.Payload.Contains("accreditationReference"));
            var site = workItem.Payload["site"].AsBsonDocument;
            Assert.Equal($"{16 + index:D3}", site["orsId"].AsString);
            Assert.Equal($"New site {index + 1}", site["siteName"].AsString);
            Assert.Equal(BsonBoolean.False, site["selected"]);
            Assert.Equal(BsonNull.Value, site["accreditationApplicationId"]);
            Assert.False(site.Contains("typeId"));
            Assert.Equal(0, site["chargePence"].AsInt32);
        }
    }

    // A site sent without a selected flag is registered: the type's default.
    [Fact]
    public async Task A_new_ors_sent_without_a_selected_flag_is_saved_as_registered()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var request = AddNewOverseasSiteSubmissions.Body("request-unflagged", siteCount: 1);
        Sites(request)[0]!.AsObject().Remove("selected");

        var body = await PostCreatedAsync(client, request);

        Assert.Equal(BsonBoolean.False, (await StoredAsync(factory, body)).Single().Payload["site"]["selected"]);
    }

    // One IYC-ORS series and one SUB series across add, update and new.
    [Fact]
    public async Task Shares_the_IYC_ORS_and_SUB_series_with_add_ORS()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        await PostCreatedAsync(client, AddOverseasSiteSubmissions.Body("request-add", siteCount: 1));

        var body = await PostCreatedAsync(client, AddNewOverseasSiteSubmissions.Body("request-new"));

        Assert.Equal("SUB-2026-0002", body.GetProperty("submissionReference").GetString());
        Assert.Equal(["IYC-ORS-2026-0002", "IYC-ORS-2026-0003"], ApplicationReferences(body));
    }

    // A mixed submission: an accreditation's add (with its accreditation application id) and a new ORS (with none)
    // under the add's request type, each created as its own type.
    [Fact]
    public async Task A_mixed_submission_creates_each_site_as_its_own_type()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var request = AddOverseasSiteSubmissions.Body("request-mixed", siteCount: 1);
        Sites(request)[0]!["accreditationApplicationId"] = "app-1";
        Sites(request).Add(AddNewOverseasSiteSubmissions.Site(1));

        var stored = await StoredAsync(factory, await PostCreatedAsync(client, request));

        Assert.Equal([AddOverseasSiteSubmissions.TypeId, AddNewOverseasSiteType.Id], stored.Select(w => w.TypeId));
        Assert.Equal("app-1", stored[0].Payload["site"]["accreditationApplicationId"].AsString);
        Assert.Equal(BsonNull.Value, stored[1].Payload["site"]["accreditationApplicationId"]);
        // The operator paid for the add; the new ORS is free, so takes its own reference.
        Assert.Equal("PR/PK/REP/500500", stored[0].Payload["paymentReference"].AsString);
        Assert.Equal("IYC-ORS-2026-0002", stored[1].Payload["paymentReference"].AsString);
        Assert.All(stored, w => Assert.Equal("SUB-2026-0001", w.Payload["submissionReference"].AsString));
    }

    // RA-659: the operator backend sends a new ORS made alongside updates under the update's request type.
    [Fact]
    public async Task A_mixed_update_submission_creates_each_site_as_its_own_type()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var request = UpdateOverseasSiteSubmissions.Body("request-mixed-update", siteCount: 1);
        Sites(request).Add(AddNewOverseasSiteSubmissions.Site(1));

        var body = await PostCreatedAsync(client, request);
        var stored = await StoredAsync(factory, body);

        Assert.Equal(["IYC-ORS-2026-0001", "IYC-ORS-2026-0002"], ApplicationReferences(body));
        Assert.Equal([UpdateOverseasSiteType.Id, AddNewOverseasSiteType.Id], stored.Select(w => w.TypeId));
        Assert.Equal("Renamed site 1", stored[0].Payload["site"]["proposed"]["siteName"].AsString);
        Assert.Equal("016", stored[1].Payload["site"]["orsId"].AsString);
        Assert.Equal(BsonNull.Value, stored[1].Payload["site"]["accreditationApplicationId"]);
        Assert.All(stored, w => Assert.Equal("SUB-2026-0001", w.Payload["submissionReference"].AsString));
    }

    // RA-796 AC3: a resent submission creates no duplicates.
    [Fact]
    public async Task A_replayed_submission_creates_no_duplicates()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var request = AddNewOverseasSiteSubmissions.Body("request-replay");
        var first = await client.PostAsJsonAsync("/work-items", request, Ct);
        var firstBody = await first.Content.ReadAsStringAsync(Ct);

        var replay = await client.PostAsJsonAsync("/work-items", request, Ct);

        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("X-Idempotent-Replay")));
        Assert.Equal(firstBody, await replay.Content.ReadAsStringAsync(Ct));
        Assert.Equal(2, await factory.CountAsync("workItems", Ct));
        Assert.Equal(1, await factory.CountAsync("submissions", Ct));
    }

    // RA-796 AC2: all or nothing. A new ORS without its ORS id fails the whole submission.
    [Fact]
    public async Task One_new_ors_without_an_ors_id_refuses_the_whole_submission()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var request = AddNewOverseasSiteSubmissions.Body("request-failing");
        Sites(request)[1]!.AsObject().Remove("orsId");

        var response = await client.PostAsJsonAsync("/work-items", request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await factory.CountAsync("workItems", Ct));
        Assert.Equal(0, await factory.CountAsync("submissions", Ct));
    }
}
