using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.Utils.Mongo;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddOverseasSite;

/// <summary>
/// RA-770: <c>GET /work-items/{id}/related-work-items?page=</c>, the Related
/// change requests tab of an add-ORS case. Driven through the real ASP.NET
/// pipeline against ephemeral MongoDB, from submissions posted to
/// <c>POST /work-items</c> as the operator backend posts them.
/// </summary>
public sealed class AddOverseasSiteRelatedWorkItemsEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    [Fact]
    public async Task Lists_the_submission_with_the_one_asked_about_first_then_the_rest_in_reference_order()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "related-tab-1", siteCount: 3, ct);
        await factory.SubmitAsync(client, "related-tab-other-submission", siteCount: 2, ct);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, ids[2], ct)).StatusCode);

        var body = await GetRelatedAsync(client, ids[1], page: null, ct);

        Assert.Equal(3, body.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, body.GetProperty("page").GetInt32());
        Assert.Equal(10, body.GetProperty("pageSize").GetInt32());
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(
            [
                (ids[1], "IYC-ORS-2026-0002", "Overseas site 2", "ORS-002", "submitted"),
                (ids[0], "IYC-ORS-2026-0001", "Overseas site 1", "ORS-001", "submitted"),
                (ids[2], "IYC-ORS-2026-0003", "Overseas site 3", "ORS-003", "duly-made"),
            ],
            items.Select(i =>
                (
                    i.GetProperty("id").GetGuid(),
                    i.GetProperty("applicationReference").GetString(),
                    i.GetProperty("siteName").GetString(),
                    i.GetProperty("orsId").GetString(),
                    i.GetProperty("stateId").GetString()
                )
            )
        );
        Assert.All(items, i => Assert.Equal("add-overseas-site", i.GetProperty("typeId").GetString()));
        Assert.All(items, i => Assert.Equal(SiteChargePence, i.GetProperty("chargePence").GetInt32()));
    }

    [Fact]
    public async Task Pages_a_large_submission_ten_at_a_time_keeping_the_one_asked_about_first_on_page_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "related-tab-large", siteCount: 12, ct);

        var page1 = await GetRelatedAsync(client, ids[4], page: "1", ct);
        var page2 = await GetRelatedAsync(client, ids[4], page: "2", ct);

        Assert.Equal(12, page1.GetProperty("totalCount").GetInt32());
        Assert.Equal(
            [ids[4], ids[0], ids[1], ids[2], ids[3], ids[5], ids[6], ids[7], ids[8], ids[9]],
            ItemIds(page1)
        );
        Assert.Equal(2, page2.GetProperty("page").GetInt32());
        Assert.Equal([ids[10], ids[11]], ItemIds(page2));
    }

    [Fact]
    public async Task A_request_whose_reference_falls_on_page_two_is_still_first_on_page_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "related-tab-boundary", siteCount: 12, ct);

        var page1 = await GetRelatedAsync(client, ids[11], page: "1", ct);
        var page2 = await GetRelatedAsync(client, ids[11], page: "2", ct);

        Assert.Equal(
            [ids[11], ids[0], ids[1], ids[2], ids[3], ids[4], ids[5], ids[6], ids[7], ids[8]],
            ItemIds(page1)
        );
        Assert.Equal([ids[9], ids[10]], ItemIds(page2));
    }

    [Theory]
    [InlineData("0", 1)]
    [InlineData("-3", 1)]
    [InlineData("abc", 1)]
    [InlineData("99", 2)]
    [InlineData("99999999999", 2)]
    [InlineData("99999999999999999999", 2)]
    [InlineData("+2", 1)]
    public async Task Any_page_value_answers_the_nearest_page(string asked, int expected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "related-tab-range", siteCount: 11, ct);

        var body = await GetRelatedAsync(client, ids[0], page: asked, ct);

        Assert.Equal(expected, body.GetProperty("page").GetInt32());
        Assert.NotEmpty(ItemIds(body));
    }

    [Fact]
    public async Task A_request_submitted_on_its_own_lists_only_itself()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "related-tab-single", siteCount: 1, ct);

        var body = await GetRelatedAsync(client, ids[0], page: null, ct);

        Assert.Equal(1, body.GetProperty("totalCount").GetInt32());
        Assert.Equal([ids[0]], ItemIds(body));
    }

    [Fact]
    public async Task A_work_item_with_no_submission_reference_lists_only_itself()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "related-tab-no-reference", siteCount: 2, ct);
        // As a work item stored before RA-739 gave every submission a reference.
        var stored = (await factory.Persistence.GetByIdAsync(ids[0], ct))!;
        stored.Payload!.Remove("submissionReference");
        await factory.Persistence.ReplaceAsync(stored, ct);

        var body = await GetRelatedAsync(client, ids[0], page: null, ct);

        Assert.Equal(1, body.GetProperty("totalCount").GetInt32());
        Assert.Equal([ids[0]], ItemIds(body));
    }

    [Fact]
    public async Task The_related_read_uses_the_submission_reference_index()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "related-tab-index", siteCount: 2, ct);
        var before = await SubmissionReferenceIndexUsesAsync(factory, ct);

        await GetRelatedAsync(client, ids[0], page: null, ct);

        // The index is partial on $type: string, so a read whose filter does
        // not imply that type scans the collection and leaves this unchanged.
        Assert.True(await SubmissionReferenceIndexUsesAsync(factory, ct) > before);
    }

    private static async Task<long> SubmissionReferenceIndexUsesAsync(
        OverseasSiteAppFactory factory,
        CancellationToken ct
    )
    {
        var stats = await WorkItems(factory)
            .Aggregate()
            .AppendStage<BsonDocument>(new BsonDocument("$indexStats", new BsonDocument()))
            .Match(new BsonDocument("name", "payload.submissionReference_1"))
            .SingleAsync(ct);
        return stats["accesses"]["ops"].ToInt64();
    }

    // RA-681: management-fe labels an ORS update row "approved" or "registered"
    // from its site's selected flag, so each related item carries it.
    [Fact]
    public async Task Each_item_carries_its_sites_selected_flag_or_null_when_saved_without_one()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var update = UpdateOverseasSiteSubmissions.Body($"related-tab-selected:{UpdateOverseasSiteType.Id}", siteCount: 3);
        update["payload"]!["sites"]![0]!["selected"] = true;
        update["payload"]!["sites"]![1]!["selected"] = false;
        var response = await client.PostAsJsonAsync("/work-items", update, ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var id = created.GetProperty("workItems")[0].GetProperty("id").GetGuid();
        // As a work item stored before RA-681 always saved the flag.
        var old = (
            await factory.Persistence.GetByIdAsync(created.GetProperty("workItems")[2].GetProperty("id").GetGuid(), ct)
        )!;
        old.Payload!["site"].AsBsonDocument.Remove("selected");
        await factory.Persistence.ReplaceAsync(old, ct);

        var body = await GetRelatedAsync(client, id, page: null, ct);

        Assert.Equal(
            [("ORS-001", JsonValueKind.True), ("ORS-002", JsonValueKind.False), ("ORS-003", JsonValueKind.Null)],
            body.GetProperty("items")
                .EnumerateArray()
                .Select(i => (i.GetProperty("orsId").GetString(), i.GetProperty("selected").ValueKind))
        );
    }

    [Fact]
    public async Task An_unknown_work_item_is_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/work-items/{Guid.NewGuid()}/related-work-items", ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static IMongoCollection<BsonDocument> WorkItems(OverseasSiteAppFactory factory) =>
        factory.Services.GetRequiredService<IMongoDbClientFactory>().GetCollection<BsonDocument>("workItems");

    private static async Task<JsonElement> GetRelatedAsync(
        HttpClient client,
        Guid id,
        string? page,
        CancellationToken ct
    )
    {
        var query = page is null ? string.Empty : $"?page={Uri.EscapeDataString(page)}";
        var response = await client.GetAsync($"/work-items/{id}/related-work-items{query}", ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private static List<Guid> ItemIds(JsonElement body) =>
        body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
}
