using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-497/RA-499: a tonnage band upgrade posted to <c>POST /work-items</c> as
/// the operator backend posts it, through the real ASP.NET pipeline with the
/// production modules registered, against ephemeral MongoDB. It is not split
/// per site: one request is one work item, with its own submission reference.
/// </summary>
public sealed class TonnageBandUpgradeSubmissionEndpointTests(OverseasSiteApps fixture)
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

    [Fact]
    public async Task A_request_becomes_one_submitted_work_item_with_a_SUB_and_an_IYC_TON_reference()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var body = await PostCreatedAsync(client, TonnageBandUpgradeSubmissions.Body("tonnage-1"));

        Assert.Equal(TonnageBandUpgradeType.Id, body.GetProperty("typeId").GetString());
        Assert.Equal("submitted", body.GetProperty("stateId").GetString());
        var payload = body.GetProperty("payload");
        Assert.Equal("SUB-2026-0001", payload.GetProperty("submissionReference").GetString());
        Assert.Equal("IYC-TON-2026-0001", payload.GetProperty("applicationReference").GetString());
        Assert.Equal(1, payload.GetProperty("submissionSize").GetInt32());

        var stored = await factory.Persistence.GetByIdAsync(body.GetProperty("id").GetGuid(), Ct);
        Assert.NotNull(stored);
        Assert.Equal(TonnageBandUpgradeType.Id, stored!.TypeId);
        Assert.Equal("v2", stored.TemplateVersion);
        Assert.False(stored.Payload.Contains("site"));
        // The operator paid for it, so it keeps the operator's payment reference.
        Assert.Equal(TonnageBandUpgradeSubmissions.PaymentReference, stored.Payload["paymentReference"].AsString);
        Assert.Equal(TonnageBandUpgradeSubmissions.ChargePence, stored.Payload["chargePence"].AsInt32);
        Assert.Equal("UpTo500", stored.Payload["tonnageBand"]["fromBand"].AsString);
        Assert.Equal("UpTo5000", stored.Payload["tonnageBand"]["toBand"].AsString);
        Assert.Equal("England", stored.Payload["nation"].AsString);
        Assert.Equal(0, await factory.CountAsync("submissions", Ct));
    }

    // The IYC-TON series is its own: an ORS request after it still takes IYC-ORS-2026-0001,
    // and the two share the SUB series.
    [Fact]
    public async Task The_TON_series_is_separate_from_the_ORS_series()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        await PostCreatedAsync(client, TonnageBandUpgradeSubmissions.Body("tonnage-series"));

        var ors = await PostCreatedAsync(client, AddOverseasSiteSubmissions.Body("ors-series", siteCount: 1));
        var tonnage = await PostCreatedAsync(client, TonnageBandUpgradeSubmissions.Body("tonnage-series-2"));

        Assert.Equal("SUB-2026-0002", ors.GetProperty("submissionReference").GetString());
        Assert.Equal(
            "IYC-ORS-2026-0001",
            ors.GetProperty("workItems")[0].GetProperty("applicationReference").GetString()
        );
        Assert.Equal("SUB-2026-0003", tonnage.GetProperty("payload").GetProperty("submissionReference").GetString());
        Assert.Equal("IYC-TON-2026-0002", tonnage.GetProperty("payload").GetProperty("applicationReference").GetString());
    }

    // RA-497 AC (D9): a retry after a Case Management timeout is safe.
    [Fact]
    public async Task A_resent_request_is_an_idempotent_replay_of_the_same_work_item()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var first = await PostCreatedAsync(client, TonnageBandUpgradeSubmissions.Body("tonnage-replay"));

        var replay = await client.PostAsJsonAsync(
            "/work-items",
            TonnageBandUpgradeSubmissions.Body("tonnage-replay", toBand: "Over10000"),
            Ct
        );

        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("X-Idempotent-Replay")));
        var replayed = await replay.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(first.GetProperty("id").GetGuid(), replayed.GetProperty("id").GetGuid());
        Assert.Equal(
            "IYC-TON-2026-0001",
            replayed.GetProperty("payload").GetProperty("applicationReference").GetString()
        );
        Assert.Equal("UpTo5000", replayed.GetProperty("payload").GetProperty("tonnageBand").GetProperty("toBand").GetString());
        Assert.Equal(1, await factory.CountAsync("workItems", Ct));

        // The replay used no number: the next request takes the next one.
        var next = await PostCreatedAsync(client, TonnageBandUpgradeSubmissions.Body("tonnage-next"));
        Assert.Equal("SUB-2026-0002", next.GetProperty("payload").GetProperty("submissionReference").GetString());
        Assert.Equal("IYC-TON-2026-0002", next.GetProperty("payload").GetProperty("applicationReference").GetString());
    }

    public static TheoryData<string, string?> InvalidPayloads =>
        new()
        {
            { "no paymentReference", null },
            { "no operatorOrganisationId", null },
            { "no nation", null },
            { "no accreditationApplicationId", null },
            { "no accreditationReference", null },
            { "no accreditationYear", null },
            { "no chargePence", null },
            { "no tonnageBand", TonnageBandUpgradeType.InvalidTonnageBandErrorCode },
            { "an unknown band", TonnageBandUpgradeType.InvalidTonnageBandErrorCode },
            { "a lower band", TonnageBandUpgradeType.InvalidTonnageBandErrorCode },
        };

    [Theory]
    [MemberData(nameof(InvalidPayloads))]
    public async Task An_invalid_request_is_refused_with_nothing_created_or_allocated(string failure, string? errorCode)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var request = TonnageBandUpgradeSubmissions.Body("tonnage-invalid");
        var payload = request["payload"]!.AsObject();
        switch (failure)
        {
            case "no paymentReference": payload.Remove("paymentReference"); break;
            case "no operatorOrganisationId": payload.Remove("operatorOrganisationId"); break;
            case "no nation": payload.Remove("nation"); break;
            case "no accreditationApplicationId": payload.Remove("accreditationApplicationId"); break;
            case "no accreditationReference": payload.Remove("accreditationReference"); break;
            case "no accreditationYear": payload.Remove("accreditationYear"); break;
            case "no chargePence": payload.Remove("chargePence"); break;
            case "no tonnageBand": payload.Remove("tonnageBand"); break;
            case "an unknown band": payload["tonnageBand"]!["toBand"] = "Over20000"; break;
            case "a lower band":
                payload["tonnageBand"] = new JsonObject { ["fromBand"] = "UpTo10000", ["toBand"] = "UpTo5000" };
                break;
            default: throw new ArgumentOutOfRangeException(nameof(failure), failure, null);
        }

        var response = await client.PostAsJsonAsync("/work-items", request, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Invalid request", problem.GetProperty("title").GetString());
        Assert.StartsWith("payload.", problem.GetProperty("detail").GetString());
        Assert.Equal(errorCode, problem.TryGetProperty("errorCode", out var code) ? code.GetString() : null);
        Assert.Equal(0, await factory.CountAsync("workItems", Ct));

        var next = await PostCreatedAsync(client, TonnageBandUpgradeSubmissions.Body("tonnage-valid"));
        Assert.Equal("SUB-2026-0001", next.GetProperty("payload").GetProperty("submissionReference").GetString());
        Assert.Equal("IYC-TON-2026-0001", next.GetProperty("payload").GetProperty("applicationReference").GetString());
    }

    // RA-838 AC (D4): the Related tab lists the application itself, with no site to show.
    [Fact]
    public async Task Its_related_work_items_are_itself_with_no_site_and_its_own_charge()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var created = await PostCreatedAsync(client, TonnageBandUpgradeSubmissions.Body("tonnage-related"));
        var id = created.GetProperty("id").GetGuid();

        var related = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}/related-work-items", Ct);

        Assert.Equal(1, related.GetProperty("totalCount").GetInt32());
        var item = Assert.Single(related.GetProperty("items").EnumerateArray());
        Assert.Equal(id, item.GetProperty("id").GetGuid());
        Assert.Equal(TonnageBandUpgradeType.Id, item.GetProperty("typeId").GetString());
        Assert.Equal("IYC-TON-2026-0001", item.GetProperty("applicationReference").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("siteName").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("orsId").ValueKind);
        Assert.Equal(JsonValueKind.Null, item.GetProperty("selected").ValueKind);
        Assert.Equal(TonnageBandUpgradeSubmissions.ChargePence, item.GetProperty("chargePence").GetInt32());
    }

    // It is filtered as an in-year change and by its own type id (management-fe's Tonnage filter).
    [Fact]
    public async Task It_is_listed_under_the_in_year_change_category_and_its_type_id()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var created = await PostCreatedAsync(client, TonnageBandUpgradeSubmissions.Body("tonnage-list"));
        await PostCreatedAsync(client, AddOverseasSiteSubmissions.Body("ors-list", siteCount: 1));

        var byType = await client.GetFromJsonAsync<JsonElement>($"/work-items?typeId={TonnageBandUpgradeType.Id}", Ct);
        var byCategory = await client.GetFromJsonAsync<JsonElement>(
            $"/work-items?category={WorkItemCategories.InYearChange}",
            Ct
        );

        var only = Assert.Single(byType.GetProperty("items").EnumerateArray());
        Assert.Equal(created.GetProperty("id").GetGuid(), only.GetProperty("id").GetGuid());
        Assert.Equal(2, byCategory.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task It_carries_no_site_so_its_stored_band_reads_back_as_sent()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var created = await PostCreatedAsync(
            client,
            TonnageBandUpgradeSubmissions.Body("tonnage-top", fromBand: "UpTo10000", toBand: "Over10000")
        );

        var stored = await factory.Persistence.GetByIdAsync(created.GetProperty("id").GetGuid(), Ct);
        Assert.Equal(
            new BsonDocument { ["fromBand"] = "UpTo10000", ["toBand"] = "Over10000" },
            stored!.Payload["tonnageBand"].AsBsonDocument
        );
    }
}
