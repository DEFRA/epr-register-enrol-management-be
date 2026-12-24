using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.UpdateOverseasSite;
using MongoDB.Bson;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.UpdateOverseasSite;

/// <summary>
/// RA-856: a regulator can query an ORS update (approved or registered) before or after duly making it, as an add-ORS
/// (RA-698), and the operator backend answers through the type's own resume route. The response is stored beside the
/// update's submitted values, not over them, and the caseworker then continues the review. Driven through the real
/// ASP.NET pipeline with a fake push adapter, against ephemeral MongoDB.
/// </summary>
public sealed class UpdateOverseasSiteQueryEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private const string Reason = "Please confirm the new site name.";
    private static readonly Guid s_addedInterimChangeId = Guid.Parse("3b0f4c52-1d7e-4a39-8a6b-5e2c9d1f7a10");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Guid> SubmitAsync(HttpClient client, string operatorRequestId, bool registered)
    {
        var body = UpdateOverseasSiteSubmissions.Body(operatorRequestId, siteCount: 1, registered: registered);
        if (!registered)
        {
            // The added interim site is answered by the id of its add change.
            body["payload"]!["sites"]![0]!["interimSiteChanges"]![1]!["changeId"] = s_addedInterimChangeId.ToString();
        }

        return await SubmitBodyAsync(client, body);
    }

    private static async Task<Guid> SubmitBodyAsync(HttpClient client, JsonObject body)
    {
        var response = await client.PostAsJsonAsync("/work-items", body, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return created.GetProperty("workItems").EnumerateArray().Single().GetProperty("id").GetGuid();
    }

    private static Task<HttpResponseMessage> PostQueryAsync(HttpClient client, Guid id) =>
        client.PostAsJsonAsync($"/work-items/{id}/query", new { reason = Reason }, Ct);

    private static Task<HttpResponseMessage> PostResumeAsync(HttpClient client, Guid id, object body) =>
        client.PostAsJsonAsync($"/work-items/update-overseas-site/{id}/resume-from-query", body, Ct);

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
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_update_is_queried_before_duly_making_and_the_note_is_pushed(bool registered)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, $"update-query-submitted-{registered}", registered);

        var response = await PostQueryAsync(client, id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        Assert.Equal("queried", item.StateId);
        Assert.Equal(
            "query-during-duly-making",
            Assert.Single(item.AuditLog, a => a.Action == "application-queried").Details["actionId"]
        );
        Assert.Equal([(id, Reason)], factory.QueryPushes);
        Assert.Empty(factory.Pushes);
    }

    [Fact]
    public async Task A_duly_made_update_is_queried_and_resumes_to_assessment()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "update-query-duly-made", registered: false);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, Ct)).StatusCode);
        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);

        var resumed = await PostResumeAsync(client, id, ResumeBody());

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Equal("assessment-in-progress", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_response_is_stored_beside_the_submitted_update_and_the_review_continues_to_approval(
        bool registered
    )
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, $"update-query-resume-{registered}", registered);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);

        var resumed = await PostResumeAsync(
            client,
            id,
            ResumeBody(
                site: new { siteName = "Corrected site name" },
                interimSites: registered
                    ? null
                    : new[] { new { changeId = s_addedInterimChangeId, changes = new { siteName = "Corrected interim" } } }
            )
        );

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var updated = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal("updated", updated.StateId);
        var site = updated.Payload["site"].AsBsonDocument;
        // The submitted update is as sent: the response is not written over it.
        Assert.Equal("Overseas site 1", site["siteName"].AsString);
        Assert.Equal("Renamed site 1", site["proposed"]["siteName"].AsString);
        Assert.Equal("New Manager", site["proposed"]["contactName"].AsString);
        // It is recorded beside it, against the proposed value.
        var latest = updated.Payload["latestQueryResponse"].AsBsonDocument;
        var siteName = latest["siteChanges"]["siteName"].AsBsonDocument;
        Assert.Equal("Renamed site 1", siteName["from"].AsString);
        Assert.Equal("Corrected site name", siteName["to"].AsString);
        Assert.False(latest["siteChanges"].AsBsonDocument.Contains("contactName"));
        if (!registered)
        {
            Assert.Equal("New interim 1", site["interimSiteChanges"][1]["proposed"]["siteName"].AsString);
            var interim = latest["interimSiteChanges"][0].AsBsonDocument;
            Assert.Equal(s_addedInterimChangeId.ToString(), interim["changeId"].AsString);
            Assert.Equal("New interim 1", interim["changes"]["siteName"]["from"].AsString);
            Assert.Equal("Corrected interim", interim["changes"]["siteName"]["to"].AsString);
        }

        Assert.Single(updated.AuditLog, a => a.Action == "query-responded");

        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PostAsync($"/work-items/{id}/continue-review", content: null, Ct)).StatusCode
        );
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
        // Each transition is pushed in the background, and each push's audit entry is a write; drain the queue
        // before the next write, or it races it to a 409.
        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, Ct)).StatusCode);
        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);
        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", Ct)).StatusCode);
    }

    [Fact]
    public async Task A_repeated_response_is_a_no_op_and_a_differing_one_replaces_the_recorded_changes()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "update-query-replay", registered: false);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostResumeAsync(client, id, ResumeBody())).StatusCode);

        // The operator backend retries a resume it did not see succeed: the same response adds nothing.
        Assert.Equal(HttpStatusCode.OK, (await PostResumeAsync(client, id, ResumeBody())).StatusCode);
        var item = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Single(item.AuditLog, a => a.Action == "query-responded");

        // A fuller response replaces the recorded changes, with the original "from" still the proposed value.
        Assert.Equal(
            HttpStatusCode.OK,
            (await PostResumeAsync(client, id, ResumeBody(site: new { siteName = "Second correction" }))).StatusCode
        );
        item = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal(2, item.AuditLog.Count(a => a.Action == "query-responded"));
        var siteName = item.Payload["latestQueryResponse"]["siteChanges"]["siteName"].AsBsonDocument;
        Assert.Equal("Renamed site 1", siteName["from"].AsString);
        Assert.Equal("Second correction", siteName["to"].AsString);
        Assert.Equal("Renamed site 1", item.Payload["site"]["proposed"]["siteName"].AsString);
    }

    // RA-856 AC02B: an update's response is kept beside what it submitted, interim sites added and removed included.
    [Fact]
    public async Task Interim_sites_added_and_removed_in_the_response_are_recorded_on_the_response_only()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "update-query-interim-structure", registered: false);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        var addedId = Guid.NewGuid();
        var body = new
        {
            responderContactDetails = new { fullName = "Ada Operator", email = "ada@example.test", role = "Director" },
            submittedAt = DateTime.UtcNow,
            site = new { },
            interimSites = Array.Empty<object>(),
            besEvidenceFiles = Array.Empty<object>(),
            addedInterimSites = new[]
            {
                new
                {
                    changeId = addedId,
                    details = new
                    {
                        country = "Spain",
                        siteName = "Valencia Hub",
                        addressLine1 = "1 Calle Mayor",
                        townOrCity = "Valencia",
                        contactName = "Ana Lopez",
                        contactEmail = "ana@example.test",
                        contactPhone = "+34 600 000 000",
                        operationCodes = new[] { "R12" },
                    },
                },
            },
            removedInterimSites = new[] { new { changeId = s_addedInterimChangeId } },
        };

        Assert.Equal(HttpStatusCode.OK, (await PostResumeAsync(client, id, body)).StatusCode);

        var updated = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        var site = updated.Payload["site"].AsBsonDocument;
        // The submitted update's own interim site changes are as sent.
        Assert.Equal(2, site["interimSiteChanges"].AsBsonArray.Count);
        Assert.DoesNotContain(site["interimSiteChanges"].AsBsonArray, c => c.AsBsonDocument.Contains("inQueryResponse"));
        var latest = updated.Payload["latestQueryResponse"].AsBsonDocument;
        Assert.Equal(addedId.ToString(), Assert.Single(latest["addedInterimSites"].AsBsonArray)["changeId"].AsString);
        Assert.Equal(
            s_addedInterimChangeId.ToString(),
            Assert.Single(latest["removedInterimSites"].AsBsonArray)["changeId"].AsString
        );

        // A repeat of the same response adds nothing.
        Assert.Equal(HttpStatusCode.OK, (await PostResumeAsync(client, id, body)).StatusCode);
        Assert.Single((await factory.Persistence.GetByIdAsync(id, Ct))!.AuditLog, a => a.Action == "query-responded");
    }

    [Fact]
    public async Task A_new_BES_file_is_added_to_the_site_and_recorded_on_the_response()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "update-query-bes", registered: false);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);

        var resumed = await PostResumeAsync(
            client,
            id,
            ResumeBody(besEvidenceFiles: new[] { new { fileId = "file-9", filename = "bes.pdf", s3Key = "bes/file-9.pdf" } })
        );

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var item = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal(["file-9"], item.Payload["site"]["besEvidence"]["files"].AsBsonArray.Select(f => f["fileId"].AsString));
        Assert.Equal("file-9", item.Payload["latestQueryResponse"]["besEvidenceFiles"][0]["fileId"].AsString);
    }

    [Theory]
    [InlineData("country", "x")]
    [InlineData("coordinates", "x")]
    // RA-935: an added answer the ORS could not hold.
    [InlineData("baselCodes", "B3011,GB040,B1010,B1020")]
    [InlineData("operationCodes", "")]
    [InlineData("conditionsOfExport", "yes")]
    public async Task A_response_that_changes_a_locked_field_is_a_400(string field, string value)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, $"update-query-locked-{field}", registered: false);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);

        var response = await PostResumeAsync(
            client,
            id,
            ResumeBody(site: new Dictionary<string, string> { [field] = value })
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("queried", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    // RA-935: on an approved ORS the operator backend lets a query response add the Basel codes, recycling operations
    // and conditions of export the ORS holds none of; they are recorded beside the update like any other change.
    [Fact]
    public async Task A_response_adding_missing_Basel_codes_operations_and_conditions_of_export_is_recorded_beside_the_update()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var body = UpdateOverseasSiteSubmissions.Body("update-query-added-answers", siteCount: 1);
        // As an ORS imported from Re/Ex without them holds: no codes, an empty list of operations, no conditions.
        body["payload"]!["sites"]![0]!["operationCodes"] = new JsonArray();
        var id = await SubmitBodyAsync(client, body);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        var site = new Dictionary<string, string>
        {
            ["baselCodes"] = "GB040,B3011",
            ["operationCodes"] = "R3,R4",
            ["conditionsOfExport"] = "true",
        };

        var resumed = await PostResumeAsync(client, id, ResumeBody(site: site));

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var updated = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal("updated", updated.StateId);
        var changes = updated.Payload["latestQueryResponse"]["siteChanges"].AsBsonDocument;
        Assert.Equal(BsonNull.Value, changes["baselCodes"]["from"]);
        Assert.Equal("GB040,B3011", changes["baselCodes"]["to"].AsString);
        Assert.Equal(BsonNull.Value, changes["operationCodes"]["from"]);
        Assert.Equal("R3,R4", changes["operationCodes"]["to"].AsString);
        Assert.Equal(BsonNull.Value, changes["conditionsOfExport"]["from"]);
        Assert.Equal("true", changes["conditionsOfExport"]["to"].AsString);
        // The submitted update is as sent.
        var submitted = updated.Payload["site"].AsBsonDocument;
        Assert.DoesNotContain(submitted.Names, n => n is "code1" or "baselCodes" or "conditionsOfExport");
        Assert.Empty(submitted["operationCodes"].AsBsonArray);

        // A retried send of the same response adds nothing.
        Assert.Equal(HttpStatusCode.OK, (await PostResumeAsync(client, id, ResumeBody(site: site))).StatusCode);
        Assert.Single((await factory.Persistence.GetByIdAsync(id, Ct))!.AuditLog, a => a.Action == "query-responded");
    }

    // RA-935: the values each is recorded as changing from are read as the update leaves the ORS: its Basel codes from
    // its code slots, its operations from their list and its conditions of export from their flag. As the operator
    // backend sends it, the ORS holds none of them and the update's proposed details carry the answers it adds.
    // Management-be validates only the shape of these fields, as for the others: the operator backend, which offers
    // them only while the ORS holds none, is the only guard against overwriting a value the ORS holds.
    [Fact]
    public async Task An_added_answer_is_recorded_against_the_value_the_update_leaves_the_ORS_with()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var body = UpdateOverseasSiteSubmissions.Body("update-query-added-from", siteCount: 1);
        body["payload"]!["material"] = "Steel";
        var submittedSite = body["payload"]!["sites"]![0]!.AsObject();
        submittedSite["operationCodes"] = new JsonArray();
        var proposed = submittedSite["proposed"]!.AsObject();
        proposed["code1"] = "B3011";
        proposed["operationCodes"] = new JsonArray("R4", "R3");
        proposed["conditionsOfExport"] = false;
        var id = await SubmitBodyAsync(client, body);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);

        var resumed = await PostResumeAsync(
            client,
            id,
            ResumeBody(
                site: new Dictionary<string, string>
                {
                    ["baselCodes"] = "B1010",
                    ["operationCodes"] = "R3,R4",
                    ["conditionsOfExport"] = "true",
                }
            )
        );

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        var changes = (await factory.Persistence.GetByIdAsync(id, Ct))!
            .Payload["latestQueryResponse"]["siteChanges"]
            .AsBsonDocument;
        Assert.Equal("B3011", changes["baselCodes"]["from"].AsString);
        Assert.Equal("B1010", changes["baselCodes"]["to"].AsString);
        // The same operations, sorted: no change.
        Assert.False(changes.Contains("operationCodes"));
        Assert.Equal("false", changes["conditionsOfExport"]["from"].AsString);
        Assert.Equal("true", changes["conditionsOfExport"]["to"].AsString);
    }

    [Fact]
    public async Task An_update_is_not_resumed_through_another_types_route()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "update-query-wrong-route", registered: false);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);

        var response = await client.PostAsJsonAsync(
            $"/work-items/add-overseas-site/{id}/resume-from-query",
            ResumeBody(),
            Ct
        );

        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("queried", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    // ------------------------- RA-884: whilst a query is open -------------------------

    // AC10: queried before it was duly made, an update is duly made with the query still open, and the response then
    // lands in assessment as for a query raised after duly making.
    [Fact]
    public async Task A_queried_update_is_duly_made_with_the_query_left_open_and_its_response_lands_in_assessment()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "update-whilst-queried-duly-make", registered: false);
        Assert.Equal(HttpStatusCode.OK, (await PostQueryAsync(client, id)).StatusCode);
        await factory.WaitForAuditAsync(id, "query-push-sent", Ct);
        var queried = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}", Ct);
        Assert.Equal("submitted", queried.GetProperty("originStateId").GetString());

        var dulyMade = await PostDulyMakeAsync(client, id, paymentDate: null, Ct);

        Assert.Equal(HttpStatusCode.OK, dulyMade.StatusCode);
        var stillQueried = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}", Ct);
        Assert.Equal("queried", stillQueried.GetProperty("stateId").GetString());
        Assert.Equal("duly-made", stillQueried.GetProperty("originStateId").GetString());

        await factory.DrainBackgroundQueueAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostResumeAsync(client, id, ResumeBody())).StatusCode);
        Assert.Equal("assessment-in-progress", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    // AC06: a duly made update is determined whilst queried; the close is committed with the determination, then
    // pushed to the operator backend, and a response after it is refused.
    [Fact]
    public async Task A_duly_made_update_is_determined_whilst_queried_which_closes_the_query()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "update-whilst-queried-decision", registered: false);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, Ct)).StatusCode);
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
