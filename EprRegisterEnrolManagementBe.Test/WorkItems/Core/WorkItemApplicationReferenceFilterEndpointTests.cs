using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-863: <c>GET /work-items?applicationReference=</c> lists only the work
/// items whose <c>payload.applicationReference</c> or
/// <c>payload.submissionReference</c> contains the value, case-insensitively,
/// ANDed with every other filter. Lenient like <c>organisation</c>: the first
/// value is used, it is trimmed, blank means no filter and nothing is ever a
/// 400. Regex characters match literally. It replaced the strict
/// <c>submissionReference</c> param and <c>GET /work-items/submission-references</c>,
/// which are gone: the param is ignored and the route is 404. Driven through the real ASP.NET
/// pipeline with the production modules registered, against ephemeral MongoDB.
/// </summary>
public sealed class WorkItemApplicationReferenceFilterEndpointTests(MongoIntegrationFixture fixture)
{
    private const string ReAccreditation = "re-accreditation";
    private const string AddOverseasSite = "add-overseas-site";

    [Fact]
    public async Task A_full_application_reference_lists_that_work_item_and_nothing_else()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var wanted = await factory.SeedAsync(ReAccreditation, "AP26EA0001", "SUB-2026-0001", cancellationToken);
        await factory.SeedAsync(ReAccreditation, "AP26EA0002", "SUB-2026-0002", cancellationToken);
        await factory.SeedAsync(AddOverseasSite, "IYC-ORS-2026-00001", "SUB-2026-0003", cancellationToken);

        var body = await factory.ListAsync("/work-items?applicationReference=AP26EA0001", cancellationToken);

        Assert.Equal([wanted], IdsOf(body));
    }

    [Fact]
    public async Task A_full_submission_reference_lists_every_site_work_item_of_a_split_submission()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var split = await factory.SubmitAddOverseasSiteAsync("request-863-appref-split", siteCount: 3, cancellationToken);
        var other = await factory.SubmitAddOverseasSiteAsync("request-863-appref-other", siteCount: 2, cancellationToken);

        var body = await factory.ListAsync($"/work-items?applicationReference={split}", cancellationToken);

        Assert.NotEqual(split, other);
        Assert.Equal(3, body.GetProperty("totalCount").GetInt32());
        Assert.All(SubmissionReferencesOf(body), reference => Assert.Equal(split, reference));
    }

    [Theory]
    [InlineData("00001")]
    [InlineData("iyc-ors-2026-0000")]
    [InlineData("%20%20IYC-ORS-2026-00001%09")]
    [InlineData("sub-2026-000")]
    public async Task A_partial_mixed_case_or_padded_value_matches_either_reference(string value)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var wanted = await factory.SeedAsync(AddOverseasSite, "IYC-ORS-2026-00001", "SUB-2026-0007", cancellationToken);
        await factory.SeedAsync(ReAccreditation, "AP26EA0099", "SUB-2027-0100", cancellationToken);

        var body = await factory.ListAsync($"/work-items?applicationReference={value}", cancellationToken);

        Assert.Equal([wanted], IdsOf(body));
    }

    [Theory]
    [InlineData("(X).1", "AP26(X).1", "AP26X21")]
    [InlineData("26.0", "IYC-ORS-26.01", "IYC-ORS-26101")]
    [InlineData("*", "AP-*-1", "AP-1")]
    public async Task Regex_characters_are_matched_literally(string needle, string matching, string notMatching)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var wanted = await factory.SeedAsync(ReAccreditation, matching, "SUB-2026-0001", cancellationToken);
        await factory.SeedAsync(ReAccreditation, notMatching, "SUB-2026-0002", cancellationToken);

        var body = await factory.ListAsync(
            $"/work-items?applicationReference={Uri.EscapeDataString(needle)}",
            cancellationToken
        );

        Assert.Equal([wanted], IdsOf(body));
    }

    [Theory]
    [InlineData("applicationReference=")]
    [InlineData("applicationReference=%20%20")]
    public async Task A_blank_value_is_no_filter(string queryString)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(ReAccreditation, "AP26EA0001", "SUB-2026-0001", cancellationToken);
        await factory.SeedAsync(AddOverseasSite, "IYC-ORS-2026-00001", "SUB-2026-0002", cancellationToken);

        var body = await factory.ListAsync($"/work-items?{queryString}", cancellationToken);

        Assert.Equal(2, body.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_repeated_value_uses_the_first_and_is_never_a_400()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var wanted = await factory.SeedAsync(ReAccreditation, "AP26EA0001", "SUB-2026-0001", cancellationToken);
        await factory.SeedAsync(ReAccreditation, "AP26EA0002", "SUB-2026-0002", cancellationToken);

        var body = await factory.ListAsync(
            "/work-items?applicationReference=AP26EA0001&applicationReference=AP26EA0002",
            cancellationToken
        );

        Assert.Equal([wanted], IdsOf(body));
    }

    [Fact]
    public async Task The_reference_is_ANDed_with_typeId()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(ReAccreditation, "AP26EA0001", "SUB-2026-0001", cancellationToken);
        var wanted = await factory.SeedAsync(AddOverseasSite, "IYC-ORS-2026-00001", "SUB-2026-0001", cancellationToken);
        await factory.SeedAsync(AddOverseasSite, "IYC-ORS-2026-00002", "SUB-2026-0002", cancellationToken);

        var body = await factory.ListAsync(
            "/work-items?applicationReference=SUB-2026-0001&typeId=add-overseas-site",
            cancellationToken
        );

        Assert.Equal([wanted], IdsOf(body));
    }

    [Fact]
    public async Task A_value_no_work_item_contains_lists_nothing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(ReAccreditation, "AP26EA0001", "SUB-2026-0001", cancellationToken);

        var body = await factory.ListAsync("/work-items?applicationReference=SUB-2026-0099", cancellationToken);

        Assert.Equal(0, body.GetProperty("totalCount").GetInt32());
        Assert.Empty(IdsOf(body));
    }

    [Theory]
    [InlineData("submissionReference=SUB-2026-0001")]
    [InlineData("submissionReference=not-a-reference")]
    [InlineData("submissionReference=")]
    public async Task The_removed_submissionReference_param_is_ignored_and_never_a_400(string queryString)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(ReAccreditation, "AP26EA0001", "SUB-2026-0001", cancellationToken);
        await factory.SeedAsync(AddOverseasSite, "IYC-ORS-2026-00001", "SUB-2026-0002", cancellationToken);

        var body = await factory.ListAsync($"/work-items?{queryString}", cancellationToken);

        Assert.Equal(2, body.GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task The_removed_submission_references_route_is_not_found()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/work-items/submission-references", cancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static string[] IdsOf(JsonElement body) =>
        body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToArray();

    private static string?[] SubmissionReferencesOf(JsonElement body) =>
        body
            .GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("payload").GetProperty("submissionReference").GetString())
            .ToArray();

    private sealed class AppFactory(MongoIntegrationFixture fixture) : WorkItemsAppFactory(fixture, "apprefFilter")
    {
        /// <summary>Seed one work item carrying both references and return its id.</summary>
        public async Task<string> SeedAsync(
            string typeId,
            string applicationReference,
            string submissionReference,
            CancellationToken cancellationToken
        )
        {
            var item = new WorkItem
            {
                TypeId = typeId,
                StateId = "submitted",
                SubmittedBy = "test-client",
                Payload = new BsonDocument
                {
                    { "applicationReference", applicationReference },
                    { "submissionReference", submissionReference },
                    { "organisationName", "Acme Recycling Ltd" },
                },
            };
            await Persistence.CreateAsync(item, cancellationToken);
            return item.Id.ToString();
        }

        public async Task<JsonElement> ListAsync(string url, CancellationToken cancellationToken)
        {
            using var client = CreateClient();
            var response = await client.GetAsync(url, cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        }
    }
}
