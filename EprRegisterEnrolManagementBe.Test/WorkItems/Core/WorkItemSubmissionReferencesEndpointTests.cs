using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.Utils.Mongo;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Core;

/// <summary>
/// RA-863: <c>GET /work-items/submission-references</c> lists every distinct
/// <c>payload.submissionReference</c> in the SUB format, newest first (year,
/// then sequence, both compared as numbers), whatever the work item's state
/// and whether or not it is archived. It feeds the Submission reference
/// dropdown on the Case Management work-items list. Driven through the real ASP.NET
/// pipeline with the production modules registered, against ephemeral MongoDB.
/// </summary>
public sealed class WorkItemSubmissionReferencesEndpointTests(MongoIntegrationFixture fixture)
{
    private const string ReAccreditation = "re-accreditation";
    private const string Url = "/work-items/submission-references";

    [Fact]
    public async Task References_are_listed_once_each_newest_first_by_year_then_numeric_sequence()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        foreach (var reference in new[]
                 {
                     "SUB-2026-0011",
                     "SUB-2025-0420",
                     "SUB-2026-9999",
                     "SUB-2026-0012",
                     "SUB-2026-10000",
                     "SUB-2026-0012",
                     "SUB-2027-0001",
                 })
        {
            await factory.SeedAsync(new BsonDocument("submissionReference", reference), cancellationToken);
        }

        var references = await factory.ListReferencesAsync(cancellationToken);

        Assert.Equal(
            ["SUB-2027-0001", "SUB-2026-10000", "SUB-2026-9999", "SUB-2026-0012", "SUB-2026-0011", "SUB-2025-0420"],
            references
        );
    }

    [Fact]
    public async Task References_of_finished_and_archived_work_items_are_listed()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(
            new BsonDocument("submissionReference", "SUB-2026-0001"),
            cancellationToken,
            stateId: "approved"
        );
        await factory.SeedAsync(
            new BsonDocument
            {
                { "submissionReference", "SUB-2026-0002" },
                { ArchiveBackgroundService.ArchivedAtPayloadKey, new BsonDateTime(DateTime.UtcNow) },
            },
            cancellationToken,
            stateId: "rejected"
        );

        var references = await factory.ListReferencesAsync(cancellationToken);

        Assert.Equal(["SUB-2026-0002", "SUB-2026-0001"], references);
    }

    [Fact]
    public async Task Missing_and_non_SUB_values_are_left_out()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        await factory.SeedAsync(new BsonDocument(), cancellationToken);
        await factory.SeedAsync(new BsonDocument("submissionReference", BsonNull.Value), cancellationToken);
        await factory.SeedAsync(new BsonDocument("submissionReference", 20260001), cancellationToken);
        foreach (var value in new[]
                 {
                     "",
                     "APP-2026-0001",
                     "sub-2026-0002",
                     "SUB-26-0003",
                     "SUB-2026-004",
                     " SUB-2026-0005",
                     "SUB-2026-0006 ",
                     "SUB-2026-0007\n",
                     "SUB-2026-0008-X",
                     "SUB-２０２６-0009",
                 })
        {
            await factory.SeedAsync(new BsonDocument("submissionReference", value), cancellationToken);
        }
        await factory.SeedAsync(new BsonDocument("submissionReference", "SUB-2026-0010"), cancellationToken);

        var references = await factory.ListReferencesAsync(cancellationToken);

        Assert.Equal(["SUB-2026-0010"], references);
    }

    [Fact]
    public async Task A_split_submission_is_listed_once_for_all_its_work_items()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);
        var first = await factory.SubmitAddOverseasSiteAsync("request-split-1", siteCount: 3, cancellationToken);
        var second = await factory.SubmitAddOverseasSiteAsync("request-split-2", siteCount: 2, cancellationToken);

        var references = await factory.ListReferencesAsync(cancellationToken);

        Assert.Equal([second, first], references);
    }

    [Fact]
    public async Task No_work_items_lists_no_references()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = new AppFactory(fixture);

        var references = await factory.ListReferencesAsync(cancellationToken);

        Assert.Empty(references);
    }

    private sealed class AppFactory(MongoIntegrationFixture fixture) : WebApplicationFactory<Program>
    {
        private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("subrefs");

        public async Task SeedAsync(
            BsonDocument payload,
            CancellationToken cancellationToken,
            string stateId = "submitted"
        )
        {
            var item = new WorkItem
            {
                TypeId = ReAccreditation,
                StateId = stateId,
                SubmittedBy = "test-client",
                Payload = payload,
            };
            await Services.GetRequiredService<IWorkItemPersistence>().CreateAsync(item, cancellationToken);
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

        public async Task<string[]> ListReferencesAsync(CancellationToken cancellationToken)
        {
            using var client = CreateClient();
            var response = await client.GetAsync(Url, cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            return body
                .GetProperty("submissionReferences")
                .EnumerateArray()
                .Select(r => r.GetString()!)
                .ToArray();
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
