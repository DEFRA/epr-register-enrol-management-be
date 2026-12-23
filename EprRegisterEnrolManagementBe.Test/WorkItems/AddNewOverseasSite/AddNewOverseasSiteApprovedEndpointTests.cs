using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using MongoDB.Bson;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-667: a "New approved ORS", an <c>add-new-overseas-site</c> whose site is
/// selected, is charged as an add-ORS is: its submission needs the payment
/// reference, its work item keeps it and its own charge, and it can't be duly
/// made without a payment date. A new registered ORS beside it stays free.
/// </summary>
public sealed class AddNewOverseasSiteApprovedEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<List<Guid>> SubmitMixedAsync(HttpClient client, string operatorRequestId)
    {
        var response = await client.PostAsJsonAsync(
            "/work-items",
            AddNewOverseasSiteSubmissions.MixedBody(operatorRequestId),
            Ct
        );
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return [.. body.GetProperty("workItems").EnumerateArray().Select(w => w.GetProperty("id").GetGuid())];
    }

    [Fact]
    public async Task A_submission_holding_one_needs_the_payment_reference()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/work-items",
            AddNewOverseasSiteSubmissions.MixedBody("approved-no-ref", paymentReference: null),
            Ct
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("paymentReference", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Its_work_item_keeps_the_payment_reference_answers_and_charge_and_the_registered_one_none()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var ids = await SubmitMixedAsync(client, "approved-stored");

        var approved = (await factory.Persistence.GetByIdAsync(ids[0], Ct))!;
        var registered = (await factory.Persistence.GetByIdAsync(ids[1], Ct))!;
        Assert.Equal("add-new-overseas-site", approved.TypeId);
        Assert.Equal("PR/PK/EXP/500500", approved.Payload["paymentReference"].AsString);
        // An uncharged site is not what the operator paid for, so it keeps its own reference.
        Assert.NotEqual("PR/PK/EXP/500500", registered.Payload["paymentReference"].AsString);
        var site = approved.Payload["site"].AsBsonDocument;
        Assert.True(site["selected"].AsBoolean);
        Assert.Equal(32800, site["chargePence"].AsInt32);
        Assert.Equal("B3011", site["code1"].AsString);
        Assert.Equal("Returned to the UK.", site["repatriatedLoads"].AsString);
        Assert.Equal("bes.pdf", site["besEvidence"]["files"][0]["filename"].AsString);
    }

    [Fact]
    public async Task Duly_make_details_take_a_payment_date_for_its_charge_and_none_for_the_registered_one()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await SubmitMixedAsync(client, "approved-details");

        var approved = await client.GetFromJsonAsync<JsonElement>($"/work-items/{ids[0]}/duly-make", Ct);
        var registered = await client.GetFromJsonAsync<JsonElement>($"/work-items/{ids[1]}/duly-make", Ct);

        Assert.True(approved.GetProperty("takesPaymentDate").GetBoolean());
        Assert.Equal(32800, approved.GetProperty("chargePence").GetInt32());
        Assert.False(registered.GetProperty("takesPaymentDate").GetBoolean());
        Assert.Equal(0, registered.GetProperty("chargePence").GetInt32());
    }

    [Fact]
    public async Task It_cannot_be_duly_made_without_a_payment_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitMixedAsync(client, "approved-no-date"))[0];

        var refused = await PostDulyMakeAsync(client, id, paymentDate: null, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("payment-date-required", problem.GetProperty("errorCode").GetString());
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);

        var paymentDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1).ToString("yyyy-MM-dd");
        var dulyMade = await PostDulyMakeAsync(client, id, paymentDate, Ct);

        Assert.Equal(HttpStatusCode.OK, dulyMade.StatusCode);
        var stored = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal("duly-made", stored.StateId);
        Assert.Equal(paymentDate, stored.Payload["paymentDate"].AsString);
    }

    // RA-667 task 011: approving a new approved ORS takes the Valid from date the
    // regulator enters, as an add-ORS's does; a refusal is not asked for one.
    [Fact]
    public async Task Approving_it_needs_a_valid_from_date_in_its_accreditation_year()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "approved-valid-from");

        var missing = await PostDecisionAsync(client, id, "approved", effectiveDate: null, Ct);
        var outsideTheYear = await PostDecisionAsync(client, id, "approved", "2027-01-01", Ct);
        var approved = await PostDecisionAsync(client, id, "approved", "2026-03-02", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(
            "effective-date-required",
            (await missing.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errorCode").GetString()
        );
        Assert.Equal(HttpStatusCode.BadRequest, outsideTheYear.StatusCode);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var pending = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal("approved-pending-contact", pending.StateId);
        Assert.Equal("2026-03-02", pending.Payload["effectiveDate"].AsString);
    }

    // The grant pushed at confirm contact is valid from the entered date, not the grant date.
    [Fact]
    public async Task Confirming_contact_after_an_approval_pushes_the_entered_valid_from_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "approved-grant");
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", "2026-03-02", Ct)).StatusCode);

        var confirmed = await PostConfirmContactAsync(client, id, Ct);

        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var granted = await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        Assert.Equal("approved", granted.StateId);
        Assert.Equal(new DateOnly(2026, 3, 2), factory.Pushes[^1].EffectiveDate);
        Assert.Equal("confirm-contact-approved", factory.Pushes[^1].ActionId);
        // RA-840: the entered date is the approval's date, so no automatic approvalDate is recorded beside it.
        Assert.DoesNotContain(
            granted.AuditLog,
            a => a.Action == "applicant-contacted" && a.Details.ContainsKey("approvalDate")
        );
    }

    // Its interim sites are numbered only by the grant, so the case learns each number from
    // the confirm-contact push's answer.
    [Fact]
    public async Task Confirming_contact_stores_the_number_the_grant_gave_each_interim_site()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await using var factory = new OverseasSiteAppFactory(
            fixture,
            OperatorBackendPushResult.Success(new Dictionary<Guid, string> { [first] = "004", [second] = "005" })
        );
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "approved-interim-numbers");
        await factory.SetInterimSiteChangesAsync(id, [AddedInterimSite(first), AddedInterimSite(second)], Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", "2026-03-02", Ct)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, Ct)).StatusCode);

        var granted = (await factory.Persistence.GetByIdAsync(id, Ct))!;
        Assert.Equal("approved", granted.StateId);
        Assert.Equal(
            ["004", "005"],
            granted.Payload!["site"]["interimSiteChanges"].AsBsonArray.Select(c => c["interimSiteNumber"].AsString)
        );
    }

    private static BsonDocument AddedInterimSite(Guid changeId) =>
        new()
        {
            ["changeId"] = changeId.ToString(),
            ["action"] = "add",
            ["proposed"] = new BsonDocument { ["siteName"] = "Vigo Depot" },
        };

    [Fact]
    public async Task Refusing_it_takes_no_valid_from_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "approved-refuse");

        var refused = await PostDecisionAsync(client, id, "rejected", effectiveDate: null, Ct);

        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Equal("rejected-pending-contact", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    // The new approved ORS of a mixed submission, duly made with its payment date and started.
    private static async Task<Guid> DulyMadeAndStartedAsync(
        OverseasSiteAppFactory factory,
        HttpClient client,
        string operatorRequestId
    )
    {
        var id = (await SubmitMixedAsync(client, operatorRequestId))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, Ct)).StatusCode);
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);
        return id;
    }
}
