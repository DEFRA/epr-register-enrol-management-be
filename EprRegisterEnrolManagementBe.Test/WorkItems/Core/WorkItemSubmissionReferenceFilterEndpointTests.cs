using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.Utils.Mongo;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-863: <c>GET /work-items?submissionReference=</c> lists only the work
/// items of one submission, every per-site work item of a split submission
/// included, ANDed with every other filter. The value is checked strictly:
/// sent once, not blank, at most 50 characters, no control characters and in
/// the <c>SUB-{yyyy}-{sequence}</c> format; anything else is a 400
/// ValidationProblem keyed <c>submissionReference</c>, never a dropped filter
/// that would answer with every work item. Driven through the real ASP.NET
/// pipeline with the production modules registered, against ephemeral MongoDB.
/// </summary>
public sealed class WorkItemSubmissionReferenceFilterEndpointTests(MongoIntegrationFixture fixture)
{
    private const string ReAccreditation = "re-accreditation";
    private const string AddOverseasSite = "add-overseas-site";

    [Fact]
    public async Task Every_site_work_item_of_a_split_submission_is_listed_and_nothing_else()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var split = await factory.SubmitAddOverseasSiteAsync("request-863-split", siteCount: 3, cancellationToken);
        var other = await factory.SubmitAddOverseasSiteAsync("request-863-other", siteCount: 2, cancellationToken);
        await factory.SeedAsync(ReAccreditation, "SUB-2026-9001", cancellationToken);

        var body = await factory.ListAsync($"/work-items?submissionReference={split}", cancellationToken);

        Assert.Equal(3, body.GetProperty("totalCount").GetInt32());
        Assert.All(ReferencesOf(body), reference => Assert.Equal(split, reference));
        Assert.NotEqual(split, other);
    }

    [Fact]
    public async Task The_reference_is_ANDed_with_typeId()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(ReAccreditation, "SUB-2026-0001", cancellationToken);
        var wanted = await factory.SeedAsync(AddOverseasSite, "SUB-2026-0001", cancellationToken);
        await factory.SeedAsync(AddOverseasSite, "SUB-2026-0002", cancellationToken);

        var body = await factory.ListAsync(
            "/work-items?submissionReference=SUB-2026-0001&typeId=add-overseas-site",
            cancellationToken
        );

        Assert.Equal([wanted], IdsOf(body));
    }

    [Fact]
    public async Task The_reference_is_ANDed_with_the_state_and_organisation_filters()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var wanted = await factory.SeedAsync(AddOverseasSite, "SUB-2026-0003", cancellationToken, "Acme Ltd");
        await factory.SeedAsync(AddOverseasSite, "SUB-2026-0003", cancellationToken, "Acme Ltd", "in-review");
        await factory.SeedAsync(AddOverseasSite, "SUB-2026-0003", cancellationToken, "Other Ltd");
        await factory.SeedAsync(AddOverseasSite, "SUB-2026-0004", cancellationToken, "Acme Ltd");

        var body = await factory.ListAsync(
            "/work-items?submissionReference=SUB-2026-0003&stateId=submitted&organisation=acme",
            cancellationToken
        );

        Assert.Equal([wanted], IdsOf(body));
    }

    [Fact]
    public async Task A_reference_is_matched_exactly_after_trimming()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var wanted = await factory.SeedAsync(ReAccreditation, "SUB-2026-0012", cancellationToken);
        await factory.SeedAsync(ReAccreditation, "SUB-2026-00120", cancellationToken);
        await factory.SeedAsync(ReAccreditation, "SUB-2026-0001", cancellationToken);

        var body = await factory.ListAsync("/work-items?submissionReference=%20SUB-2026-0012%20", cancellationToken);

        Assert.Equal([wanted], IdsOf(body));
    }

    [Fact]
    public async Task A_reference_no_work_item_has_lists_nothing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(ReAccreditation, "SUB-2026-0001", cancellationToken);

        var body = await factory.ListAsync("/work-items?submissionReference=SUB-2026-0099", cancellationToken);

        Assert.Equal(0, body.GetProperty("totalCount").GetInt32());
        Assert.Empty(IdsOf(body));
    }

    [Theory]
    [InlineData("SUB-2026-0001", "SUB-2026-0001")]
    [InlineData("  SUB-2026-10000\t", "SUB-2026-10000")]
    public void A_well_formed_reference_binds_trimmed_and_validates(string value, string expected)
    {
        var query = new QueryCollection(
            new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["submissionReference"] = value }
        );

        Assert.Empty(WorkItemQueryBinding.Validate(query));
        Assert.Equal(expected, WorkItemQueryBinding.FromQueryString(query).NormalisedSubmissionReference);
    }

    [Fact]
    public void An_absent_reference_is_no_filter()
    {
        Assert.Null(WorkItemQueryBinding.FromQueryString(new QueryCollection()).NormalisedSubmissionReference);
    }

    public static TheoryData<string, string> InvalidReferences() =>
        new()
        {
            { "submissionReference=", "'submissionReference' must not be blank." },
            { "submissionReference=%20%20", "'submissionReference' must not be blank." },
            {
                "submissionReference=SUB-2026-0001&submissionReference=SUB-2026-0002",
                "'submissionReference' must be sent once."
            },
            {
                "submissionReference=SUB-2026-0001&submissionReference=SUB-2026-0001",
                "'submissionReference' must be sent once."
            },
            {
                "submissionReference=SUB-2026-" + new string('1', 42),
                "'submissionReference' must be 50 characters or fewer."
            },
            {
                "submissionReference=SUB-2026%00-0001",
                "'submissionReference' must not contain control characters."
            },
            {
                "submissionReference=SUB-2026%0A-0001",
                "'submissionReference' must not contain control characters."
            },
            { "submissionReference=sub-2026-0001", FormatMessage },
            { "submissionReference=SUB-26-0001", FormatMessage },
            { "submissionReference=SUB-2026-001", FormatMessage },
            { "submissionReference=APP-2026-0001", FormatMessage },
            { "submissionReference=SUB-2026-0001-X", FormatMessage },
            { "submissionReference=SUB-%EF%BC%92%EF%BC%90%EF%BC%92%EF%BC%96-0001", FormatMessage },
            { "submissionReference=%7B%22%24ne%22%3Anull%7D", FormatMessage },
        };

    private const string FormatMessage =
        "'submissionReference' must be a submission reference like SUB-2026-0001.";

    [Theory]
    [MemberData(nameof(InvalidReferences))]
    public async Task An_invalid_reference_is_a_400_invalid_query_keyed_by_the_parameter(
        string queryString,
        string message
    )
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(ReAccreditation, "SUB-2026-0001", cancellationToken);
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/work-items?{queryString}", cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>(cancellationToken);
        Assert.Equal("Invalid query", problem!.Title);
        Assert.Equal([message], problem.Errors["submissionReference"]);
    }

    [Fact]
    public async Task A_read_only_caller_can_filter_by_reference()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var wanted = await factory.SeedAsync(ReAccreditation, "SUB-2026-0005", cancellationToken);
        await factory.SeedAsync(ReAccreditation, "SUB-2026-0006", cancellationToken);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove(ClientIdDefaults.DefaultHeaderName);
        client.DefaultRequestHeaders.Add(
            ClientIdDefaults.DefaultHeaderName,
            CallerAccessPolicies.AdminUiClientIdDefault
        );

        var response = await client.GetAsync("/work-items?submissionReference=SUB-2026-0005", cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        Assert.Equal([wanted], IdsOf(body));
    }

    private static string[] IdsOf(JsonElement body) =>
        body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToArray();

    private static string?[] ReferencesOf(JsonElement body) =>
        body
            .GetProperty("items")
            .EnumerateArray()
            .Select(i => i.GetProperty("payload").GetProperty("submissionReference").GetString())
            .ToArray();

    private sealed class AppFactory(MongoIntegrationFixture fixture) : WebApplicationFactory<Program>
    {
        private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("subreffilter");

        /// <summary>Seed one work item carrying <paramref name="submissionReference"/> and return its id.</summary>
        public async Task<string> SeedAsync(
            string typeId,
            string submissionReference,
            CancellationToken cancellationToken,
            string organisationName = "Acme Recycling Ltd",
            string stateId = "submitted"
        )
        {
            var item = new WorkItem
            {
                TypeId = typeId,
                StateId = stateId,
                SubmittedBy = "test-client",
                Payload = new BsonDocument
                {
                    { "submissionReference", submissionReference },
                    { "organisationName", organisationName },
                },
            };
            await Services.GetRequiredService<IWorkItemPersistence>().CreateAsync(item, cancellationToken);
            return item.Id.ToString();
        }

        /// <summary>Post an add-ORS submission and return its generated submission reference.</summary>
        public async Task<string> SubmitAddOverseasSiteAsync(
            string operatorRequestId,
            int siteCount,
            CancellationToken cancellationToken
        )
        {
            using var client = CreateClient();
            var response = await client.PostAsJsonAsync(
                "/work-items",
                AddOverseasSiteSubmissions.Body(operatorRequestId, siteCount: siteCount),
                cancellationToken
            );
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return body.GetProperty("submissionReference").GetString()!;
        }

        public async Task<JsonElement> ListAsync(string url, CancellationToken cancellationToken)
        {
            using var client = CreateClient();
            var response = await client.GetAsync(url, cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("WorkItems:SeedOnStartup", "false");
            builder.ConfigureServices(services => services.UseEphemeralMongoPersistence(fixture, _databaseName));
        }

        protected override void ConfigureClient(HttpClient client)
        {
            base.ConfigureClient(client);
            client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, "test-client");
            client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultUserIdHeaderName, "alice-1");
            client.DefaultRequestHeaders.Add("x-cdp-user-name", "Alice Example");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    Services
                        .GetRequiredService<IMongoDbClientFactory>()
                        .GetClient()
                        .DropDatabase(_databaseName);
                }
                catch
                {
                    // Best-effort; the ephemeral mongod dies with the fixture.
                }
            }
            base.Dispose(disposing);
        }
    }
}
