using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-667: a "New approved ORS", an <c>add-new-overseas-site</c> whose site is
/// selected, is charged as an add-ORS is: its submission needs the payment
/// reference, its work item keeps it and its own charge, and it can't be duly
/// made without a payment date. A new registered ORS beside it stays free.
/// </summary>
public sealed class AddNewOverseasSiteApprovedEndpointTests(MongoIntegrationFixture fixture)
{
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
}
