using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Utils.Mongo;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-863: the app with the production modules registered (no fakes), against
/// a fresh ephemeral MongoDB database named from
/// <paramref name="databaseNamePrefix"/> and dropped on dispose, for the
/// work-items list filter endpoint tests. Clients call as <c>test-client</c>
/// with user <c>alice-1</c>. A test class derives from it to add its own
/// seeding and listing helpers.
/// </summary>
internal class WorkItemsAppFactory(MongoIntegrationFixture fixture, string databaseNamePrefix)
    : WebApplicationFactory<Program>
{
    private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName(databaseNamePrefix);

    /// <summary>The caseworker every request is made as.</summary>
    public const string CallerUserId = "alice-1";

    public IWorkItemPersistence Persistence => Services.GetRequiredService<IWorkItemPersistence>();

    /// <summary>Post an add-ORS submission and return its generated submission reference.</summary>
    public async Task<string> SubmitAddOverseasSiteAsync(
        string operatorRequestId,
        int siteCount,
        CancellationToken cancellationToken
    )
    {
        var body = await SubmitAsync(
            AddOverseasSiteSubmissions.Body(operatorRequestId, siteCount: siteCount),
            cancellationToken
        );
        return body.GetProperty("submissionReference").GetString()!;
    }

    /// <summary>Post <paramref name="submission"/> to <c>POST /work-items</c> and return the created response body.</summary>
    public async Task<JsonElement> SubmitAsync(JsonObject submission, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        var response = await client.PostAsJsonAsync("/work-items", submission, cancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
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
        client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultUserIdHeaderName, CallerUserId);
        client.DefaultRequestHeaders.Add("x-cdp-user-name", "Alice Example");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                Services.GetRequiredService<IMongoDbClientFactory>().GetClient().DropDatabase(_databaseName);
            }
            catch
            {
                // Best-effort; the ephemeral mongod dies with the fixture.
            }
        }
        base.Dispose(disposing);
    }
}
