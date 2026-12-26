using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.WithdrawOverseasSite;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;
using Microsoft.Extensions.DependencyInjection;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-667 task 013: a regulator can query a new ORS (approved or registered) before or after duly making it, as an
/// add-ORS (RA-698), and the operator backend answers through the type's own resume route. The caseworker then
/// continues the review and can approve. Driven through the real ASP.NET pipeline with a fake push adapter, against
/// ephemeral MongoDB.
/// </summary>
public sealed class AddNewOverseasSiteQueryEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private const string Reason = "Please confirm the site name and upload the BES certificate.";
    private static readonly Guid s_addedInterimChangeId = Guid.Parse("7d1c3c4e-6a2b-4f0e-9d55-0f6a3b2b1c01");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A mixed submission: the new approved ORS (with an added interim site) first, the new registered ORS second.</summary>
    private static async Task<List<Guid>> SubmitMixedAsync(HttpClient client, string operatorRequestId)
    {
        var body = AddNewOverseasSiteSubmissions.MixedBody(operatorRequestId);
        var approved = body["payload"]!["sites"]![0]!.AsObject();
        approved["interimSiteChanges"] = new JsonArray(
            new JsonObject
            {
                ["changeId"] = s_addedInterimChangeId.ToString(),
                ["action"] = "add",
                ["proposed"] = new JsonObject
                {
                    ["siteName"] = "Old interim",
                    ["country"] = "Belgium",
                    ["addressLine1"] = "9 Interim Road",
                },
            }
        );
        var response = await client.PostAsJsonAsync("/work-items", body, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return [.. created.GetProperty("workItems").EnumerateArray().Select(w => w.GetProperty("id").GetGuid())];
    }

    private static Task<HttpResponseMessage> PostQueryAsync(HttpClient client, Guid id) =>
        client.PostAsJsonAsync($"/work-items/{id}/query", new { reason = Reason }, Ct);

    private static Task<HttpResponseMessage> PostResumeAsync(
        HttpClient client,
        Guid id,
        object body,
        string typeId = "add-new-overseas-site"
    ) => client.PostAsJsonAsync($"/work-items/{typeId}/{id}/resume-from-query", body, Ct);

    private static object ResumeBody(
        object? site = null,
        object? interimSites = null,
        object? besEvidenceFiles = null
    ) =>
        new
        {
            responderContactDetails = new { fullName = "Ada Operator", email = "ada@example.test", role = "Director" },
            submittedAt = DateTime.UtcNow,
            site = site ?? new { siteName = "Corrected site name" },
            interimSites = interimSites ?? Array.Empty<object>(),
            besEvidenceFiles = besEvidenceFiles ?? Array.Empty<object>(),
        };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task A_new_ors_is_queried_before_duly_making_and_the_note_is_pushed(int siteIndex)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, $"new-query-submitted-{siteIndex}"))[siteIndex];

        var response = await PostQueryAsync(client, id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        Assert.Equal("queried", item.StateId);
        Assert.Equal("alice-1", item.AssignedToId);
        Assert.Equal(
            "query-during-duly-making",
            Assert.Single(item.AuditLog, a => a.Action == "application-queried").Details["actionId"]
        );
        Assert.Equal([(id, Reason)], factory.QueryPushes);
        Assert.Empty(factory.Pushes);
    }

    [Fact]
    public async Task A_duly_made_new_approved_ors_is_queried_through_the_assessment_transition()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "new-query-started"))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, Ct)).StatusCode);
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);

        var item = await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        Assert.Equal("queried", item.StateId);
        Assert.Equal(
            "query-during-assessment",
            Assert.Single(item.AuditLog, a => a.Action == "application-queried").Details["actionId"]
        );
    }

    [Fact]
    public async Task The_response_corrects_the_new_approved_ors_and_its_added_interim_site_and_the_review_continues_to_approval()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "new-query-resume"))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);

        var resumed = await PostResumeAsync(
            client,
            id,
            ResumeBody(
                site: new { siteName = "Corrected site name", rejectedLoadsArrangements = "Corrected arrangements" },
                interimSites: new[]
                {
                    new { changeId = s_addedInterimChangeId, changes = new { siteName = "Corrected interim" } },
                },
                besEvidenceFiles: new[]
                {
                    new { fileId = "file-2", filename = "new-bes.pdf", s3Key = "bes/file-2.pdf" },
                }
            )
        );

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var updated = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal("updated", updated.StateId);
        var site = updated.Payload["site"].AsBsonDocument;
        Assert.Equal("Corrected site name", site["siteName"].AsString);
        Assert.Equal("Corrected arrangements", site["repatriatedLoads"].AsString);
        // Locked answers stay as submitted, and the charge is not touched.
        Assert.Equal("India", site["country"].AsString);
        Assert.Equal("B3011", site["code1"].AsString);
        Assert.Equal(32800, site["chargePence"].AsInt32);
        Assert.Equal("Corrected interim", site["interimSiteChanges"][0]["proposed"]["siteName"].AsString);
        Assert.Equal(
            ["f1", "file-2"],
            site["besEvidence"]["files"].AsBsonArray.Select(f => f["fileId"].AsString)
        );
        Assert.Single(updated.AuditLog, a => a.Action == "query-responded");

        var continued = await client.PostAsync($"/work-items/{id}/continue-review", content: null, Ct);

        Assert.Equal(HttpStatusCode.OK, continued.StatusCode);
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
        // Continue review and duly make are each pushed in the background, and each push's audit entry is a write;
        // let each settle before the next write, or it races it to a 409.
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, Ct)).StatusCode);
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", Ct)).StatusCode);
        Assert.Equal("approved-pending-contact", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    [Fact]
    public async Task A_new_registered_ors_queried_after_duly_making_resumes_to_assessment()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "new-query-duly-made"))[1];
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, Ct)).StatusCode);
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);

        var resumed = await PostResumeAsync(client, id, ResumeBody());

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var item = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal("assessment-in-progress", item.StateId);
        Assert.Equal("Corrected site name", item.Payload["site"]["siteName"].AsString);
        Assert.Equal("Portugal", item.Payload["site"]["country"].AsString);
    }

    // RA-667 task 014: a New registered ORS is queried before duly making, answered (no BES part, no charge) and the
    // review continues to approval.
    [Fact]
    public async Task The_response_corrects_the_new_registered_ors_and_the_review_continues_to_approval()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "new-registered-query-resume"))[1];
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);

        var resumed = await PostResumeAsync(client, id, ResumeBody(site: new { siteName = "Corrected registered" }));

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var updated = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal("updated", updated.StateId);
        var site = updated.Payload["site"].AsBsonDocument;
        Assert.Equal("Corrected registered", site["siteName"].AsString);
        Assert.Equal("Portugal", site["country"].AsString);
        Assert.Single(updated.AuditLog, a => a.Action == "query-responded");

        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PostAsync($"/work-items/{id}/continue-review", content: null, Ct)).StatusCode
        );
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
        // As above: let the continue review push, then the duly made push, settle.
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, Ct)).StatusCode);
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", Ct)).StatusCode);
        Assert.Equal("approved-pending-contact", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    // RA-856: an ORS update can now be queried (UpdateOverseasSiteQueryEndpointTests); a withdrawal still can't be.
    [Fact]
    public async Task An_ors_withdrawal_cannot_be_queried()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var created = await client.PostAsJsonAsync(
            "/work-items",
            WithdrawOverseasSiteSubmissions.Body("withdraw-not-queryable", siteCount: 1),
            Ct
        );
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct))
            .GetProperty("workItems")
            .EnumerateArray()
            .Single()
            .GetProperty("id")
            .GetGuid();

        var response = await PostQueryAsync(client, id);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(AddOverseasSiteEndpoints.QueryProblemTitle, problem.GetProperty("title").GetString());
        var detail = problem.GetProperty("detail").GetString();
        Assert.Equal(
            factory.Services.GetRequiredService<OverseasSiteQueryTypes>().NotQueryableMessage(id, WithdrawOverseasSiteType.Id),
            detail
        );
        Assert.StartsWith($"Work item {id} is of type '{WithdrawOverseasSiteType.Id}'", detail);
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
        Assert.Empty(factory.QueryPushes);
    }

    [Theory]
    [InlineData("country")]
    [InlineData("code1")]
    [InlineData("conditionsOfExport")]
    public async Task A_response_that_changes_a_locked_answer_is_a_400(string field)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, $"new-query-locked-{field}"))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);

        var response = await PostResumeAsync(client, id, ResumeBody(site: new Dictionary<string, string> { [field] = "x" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("queried", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    [Fact]
    public async Task A_response_sent_to_another_types_route_is_refused()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "new-query-wrong-route"))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);

        var response = await PostResumeAsync(client, id, ResumeBody(), typeId: "add-overseas-site");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("queried", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    [Fact]
    public async Task An_updated_new_ors_reports_the_state_it_was_queried_from_as_its_origin()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "new-query-origin"))[1];
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostResumeAsync(client, id, ResumeBody())).StatusCode);

        var item = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}", Ct);

        Assert.Equal("updated", item.GetProperty("stateId").GetString());
        Assert.Equal("submitted", item.GetProperty("originStateId").GetString());
        // The operator journey sent the response, so the move onto Updated is not pushed back. A push would have been
        // queued before the response, so once the queue has drained it would have been sent and audited.
        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.DoesNotContain(factory.Pushes, p => p.WorkItemId == id);
        Assert.DoesNotContain(
            (await factory.Persistence.GetByIdAsync(id, Ct))!.AuditLog,
            a => a.Action.StartsWith("status-push", StringComparison.Ordinal)
        );
    }

    // ------------------------- RA-884: whilst a query is open -------------------------

    // AC10: queried before it was duly made, a new ORS is duly made with the query still open, and the response then
    // lands in assessment as for a query raised after duly making.
    [Fact]
    public async Task A_queried_new_ors_is_duly_made_with_the_query_left_open_and_its_response_lands_in_assessment()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "new-whilst-queried-duly-make"))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        var queried = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}", Ct);
        Assert.Equal("submitted", queried.GetProperty("originStateId").GetString());

        var dulyMade = await PostDulyMakeAsync(client, id, Ct);

        Assert.Equal(HttpStatusCode.OK, dulyMade.StatusCode);
        var stillQueried = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}", Ct);
        Assert.Equal("queried", stillQueried.GetProperty("stateId").GetString());
        Assert.Equal("duly-made", stillQueried.GetProperty("originStateId").GetString());

        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostResumeAsync(client, id, ResumeBody())).StatusCode);
        Assert.Equal("assessment-in-progress", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    // AC06: a duly made new ORS is determined whilst queried; the close is committed with the determination, then
    // pushed to the operator backend, and a response after it is refused.
    [Fact]
    public async Task A_duly_made_new_ors_is_determined_whilst_queried_which_closes_the_query()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "new-whilst-queried-decision"))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, Ct)).StatusCode);
        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);
        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        var queried = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}", Ct);
        Assert.Equal("assessment-started", queried.GetProperty("originStateId").GetString());

        var decided = await PostDecisionAsync(client, id, "approved", Ct);

        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        var item = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("approved-pending-contact", item!.StateId);
        Assert.Equal("true", item.AuditLog.Single(a => a.Action == "determination-made").Details["queryOpen"]);
        var close = Assert.Single(factory.Pushes, p => p.ActionId == "close-query-for-determination");
        Assert.Equal(OperatorBackendStatusRoute.ChangeRequest, close.Route);
        Assert.Equal(OperatorBackendPushPipeline.Decision, close.Pipeline);
        Assert.Equal("queried", close.FromStateId);
        Assert.Equal("awaiting-decision", close.ToStateId);

        Assert.Equal(HttpStatusCode.Conflict, (await PostResumeAsync(client, id, ResumeBody())).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, Ct)).StatusCode);
        Assert.Equal("approved", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }
}
