using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddOverseasSite;

/// <summary>
/// RA-834: the operator backend records a GOV.UK Pay card payment on an add-ORS work item
/// (<c>POST /work-items/{id}/card-payment</c>), after which duly making takes the card payment's date and asks for none.
/// </summary>
public sealed class AddOverseasSiteCardPaymentEndpointTests(MongoIntegrationFixture fixture)
{
    private static readonly DateTime PaidAt = new(2026, 11, 30, 14, 26, 53, DateTimeKind.Utc);

    private static object CardPayment(string govUkPayPaymentId = "govpay-1") =>
        new
        {
            amountPence = SiteChargePence,
            totalPaidPence = SiteChargePence * 2,
            paymentReference = "PR/PK/EXP/50019",
            paidAt = PaidAt,
            govUkPayPaymentId,
        };

    [Fact]
    public async Task Recording_a_card_payment_sets_the_payment_date_and_audits_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "card-pay-1", siteCount: 2, ct);

        var response = await client.PostAsJsonAsync($"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await factory.Persistence.GetByIdAsync(ids[0], ct);
        Assert.Equal("2026-11-30", item!.Payload["paymentDate"].AsString);
        var card = item.Payload["cardPayment"].AsBsonDocument;
        Assert.Equal(SiteChargePence, card["amountPence"].ToInt32());
        Assert.Equal("govpay-1", card["govUkPayPaymentId"].AsString);
        Assert.Contains(item.AuditLog, a => a.Action == "card-payment-recorded");
        Assert.Equal("submitted", item.StateId);
    }

    [Fact]
    public async Task The_same_payment_again_changes_nothing_and_a_different_one_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "card-pay-2", siteCount: 1, ct);
        await client.PostAsJsonAsync($"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

        var again = await client.PostAsJsonAsync($"/work-items/{ids[0]}/card-payment", CardPayment(), ct);
        var other = await client.PostAsJsonAsync($"/work-items/{ids[0]}/card-payment", CardPayment("govpay-2"), ct);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.NotEqual(HttpStatusCode.OK, other.StatusCode);
        var item = await factory.Persistence.GetByIdAsync(ids[0], ct);
        Assert.Single(item!.AuditLog, a => a.Action == "card-payment-recorded");
    }

    [Fact]
    public async Task A_card_paid_work_item_is_duly_made_without_a_payment_date_on_the_card_payments_clock()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "card-pay-3", siteCount: 1, ct);
        await client.PostAsJsonAsync($"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

        var details = await client.GetFromJsonAsync<JsonElement>($"/work-items/{ids[0]}/duly-make", ct);
        Assert.False(details.GetProperty("takesPaymentDate").GetBoolean());
        Assert.Equal("2026-11-30", details.GetProperty("cardPayment").GetProperty("paymentDate").GetString());

        var refused = await PostDulyMakeAsync(client, ids[0], "2026-11-29", ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        var response = await PostDulyMakeAsync(client, ids[0], null, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await factory.Persistence.GetByIdAsync(ids[0], ct);
        Assert.Equal("duly-made", item!.StateId);
        Assert.Equal("2026-11-30", item.Payload["paymentDate"].AsString);
        Assert.Equal(new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc), item.SlaClock!.StartedAt);
    }
}
