using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.TonnageBandUpgrade;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.OverseasSiteQuery;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.TonnageBandUpgrade;

/// <summary>
/// RA-838: a tonnage band upgrade through the shared Standard-lifecycle routes.
/// It is charged from its own top-level <c>chargePence</c>, so duly making takes
/// a payment date (or a card payment's), as add-ORS does; an approval takes
/// effect from the date it was determined, so the decision takes no valid-from
/// date, as the ORS update. It cannot be queried. Driven through the real
/// ASP.NET pipeline with the production modules registered, against ephemeral
/// MongoDB.
/// </summary>
public sealed class TonnageBandUpgradeLifecycleEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private const OperatorBackendStatusRoute ChangeRequest = OperatorBackendStatusRoute.ChangeRequest;
    private const OperatorBackendPushPipeline BestEffort = OperatorBackendPushPipeline.BestEffort;
    private const OperatorBackendPushPipeline Decision = OperatorBackendPushPipeline.Decision;
    private const int Charge = TonnageBandUpgradeSubmissions.ChargePence;

    private static readonly DateTime PaidAt = new(2026, 11, 30, 14, 26, 53, DateTimeKind.Utc);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Duly_make_details_carry_its_own_charge_and_take_a_payment_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "details");

        var details = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}/duly-make", Ct);

        Assert.Equal(Charge, details.GetProperty("chargePence").GetInt32());
        Assert.True(details.GetProperty("takesPaymentDate").GetBoolean());
    }

    [Fact]
    public async Task Duly_making_with_a_payment_date_starts_the_sla_clock_on_the_payment_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "duly-make");

        var response = await PostDulyMakeAsync(client, id, PaymentDate.ToString("yyyy-MM-dd"), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dulyMade = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("duly-made", dulyMade!.StateId);
        Assert.Equal(PaymentDate.ToString("yyyy-MM-dd"), dulyMade.Payload["paymentDate"].AsString);
        Assert.Equal(PaymentDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), dulyMade.SlaClock!.StartedAt);
        // The same 12 weeks as every other type.
        Assert.Equal(TimeSpan.FromDays(84), dulyMade.SlaClock.TargetDuration);
        var applied = Assert.Single(dulyMade.AuditLog, a => a.Action == "action-applied");
        Assert.Equal("duly-make", applied.Details["actionId"]);
    }

    [Theory]
    [InlineData(null, "payment-date-required")]
    [InlineData("03/04/2026", "payment-date-invalid")]
    [InlineData("2999-01-01", "payment-date-in-future")]
    public async Task Duly_making_validates_the_payment_date_as_add_ors_does(string? paymentDate, string errorCode)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, $"duly-make-invalid-{errorCode}");

        var response = await PostDulyMakeAsync(client, id, paymentDate, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(errorCode, problem.GetProperty("errorCode").GetString());
        Assert.Equal("paymentDate", problem.GetProperty("field").GetString());
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    // RA-497 AC (payment): a GOV.UK Pay card payment for its charge is recorded, and duly
    // making then takes the card payment's date and asks for none.
    [Fact]
    public async Task A_card_payment_for_its_charge_is_recorded_and_duly_making_then_takes_its_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "card-pay");

        var paid = await PostCardPaymentAsync(client, id, "govpay-ton-1", Charge);

        Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        var details = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}/duly-make", Ct);
        Assert.False(details.GetProperty("takesPaymentDate").GetBoolean());
        Assert.Equal("2026-11-30", details.GetProperty("cardPayment").GetProperty("paymentDate").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, Ct)).StatusCode);
        var dulyMade = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("duly-made", dulyMade!.StateId);
        Assert.Equal("2026-11-30", dulyMade.Payload["paymentDate"].AsString);
        Assert.Contains(dulyMade.AuditLog, a => a.Action == "card-payment-recorded");
    }

    [Fact]
    public async Task A_card_payment_that_is_not_its_charge_is_refused()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "card-pay-wrong");

        var response = await PostCardPaymentAsync(client, id, "govpay-ton-2", Charge - 1);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False((await factory.Persistence.GetByIdAsync(id, Ct))!.Payload.Contains("cardPayment"));
    }

    // RA-838 AC (decision): no valid-from date is entered; an approval's confirm-contact push carries the
    // UK date it was determined (applied by the operator backend at Granted), a refusal's none.
    [Theory]
    [InlineData("approved")]
    [InlineData("rejected")]
    public async Task The_decision_takes_no_valid_from_date_and_an_approval_push_carries_the_determination_date(
        string outcome
    )
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, $"decide-{outcome}");

        var decision = await PostDecisionAsync(client, id, outcome, effectiveDate: null, Ct);

        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        var pending = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal($"{outcome}-pending-contact", pending!.StateId);
        Assert.False(pending.Payload.Contains("effectiveDate"));
        var determination = Assert.Single(pending.AuditLog, a => a.Action == "determination-made");

        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, Ct)).StatusCode);

        var closed = await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        Assert.Equal(outcome, closed.StateId);
        DateOnly? pushedDate = outcome == "approved" ? UkCalendar.DateOf(determination.CreatedAt) : null;
        // RA-840: Case Management shows the approval date on the applicant-contacted entry; a refusal has none.
        var contacted = Assert.Single(closed.AuditLog, a => a.Action == "applicant-contacted");
        Assert.Equal(outcome, contacted.Details["outcome"]);
        if (pushedDate is { } approvalDate)
        {
            Assert.Equal(approvalDate.ToString("yyyy-MM-dd"), contacted.Details["approvalDate"]);
        }
        else
        {
            Assert.False(contacted.Details.ContainsKey("approvalDate"));
        }

        Assert.Equal(
            [
                new Push(ChangeRequest, BestEffort, id, "submitted", "duly-made", "duly-make"),
                new Push(
                    ChangeRequest,
                    Decision,
                    id,
                    $"{outcome}-pending-contact",
                    outcome,
                    $"confirm-contact-{outcome}",
                    pushedDate
                ),
            ],
            factory.Pushes
        );
    }

    [Fact]
    public async Task Change_valid_from_is_refused()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "change-valid-from");
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", effectiveDate: null, Ct)).StatusCode);

        var response = await client.PostAsJsonAsync(
            $"/work-items/{id}/change-valid-from",
            new { effectiveDate = "2026-09-01", reason = "Typo" },
            Ct
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("wrong-work-item-type", problem.GetProperty("errorCode").GetString());
    }

    // RA-838 (D5): there is no query for a tonnage band upgrade.
    [Fact]
    public async Task It_cannot_be_queried()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "not-queryable");

        var response = await client.PostAsJsonAsync($"/work-items/{id}/query", new { reason = "Please explain." }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(AddOverseasSiteEndpoints.QueryProblemTitle, problem.GetProperty("title").GetString());
        Assert.StartsWith($"Work item {id} is of type '{TonnageBandUpgradeType.Id}'", problem.GetProperty("detail").GetString());
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
        Assert.Empty(factory.QueryPushes);
    }

    private static async Task<Guid> SubmitAsync(HttpClient client, string operatorRequestId)
    {
        var response = await client.PostAsJsonAsync(
            "/work-items",
            TonnageBandUpgradeSubmissions.Body(operatorRequestId),
            Ct
        );
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> DulyMadeAndStartedAsync(
        OverseasSiteAppFactory factory,
        HttpClient client,
        string operatorRequestId
    )
    {
        var id = await SubmitAsync(client, operatorRequestId);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, Ct)).StatusCode);
        // The duly-made push lands in the background; let it settle first.
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);
        return id;
    }

    private static Task<HttpResponseMessage> PostCardPaymentAsync(
        HttpClient client,
        Guid id,
        string govUkPayPaymentId,
        int amountPence
    )
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/work-items/{id}/card-payment")
        {
            Content = JsonContent.Create(
                new
                {
                    amountPence,
                    totalPaidPence = amountPence,
                    paymentReference = TonnageBandUpgradeSubmissions.PaymentReference,
                    paidAt = PaidAt,
                    govUkPayPaymentId,
                }
            ),
        };
        request.Headers.Add(ClientIdDefaults.DefaultHeaderName, CallerAccessPolicies.BackendClientIdDefault);
        return client.SendAsync(request, Ct);
    }
}
