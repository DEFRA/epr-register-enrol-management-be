using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddOverseasSite;

/// <summary>
/// RA-720: the operator backend records a GOV.UK Pay card payment on an add-ORS work item
/// (<c>POST /work-items/{id}/card-payment</c>), after which duly making takes the card payment's date and asks for none.
/// </summary>
public sealed class AddOverseasSiteCardPaymentEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private static readonly DateTime PaidAt = new(2026, 11, 30, 14, 26, 53, DateTimeKind.Utc);

    private static object CardPayment(string govUkPayPaymentId = "govpay-1", int amountPence = SiteChargePence) =>
        new
        {
            amountPence,
            totalPaidPence = SiteChargePence * 2,
            paymentReference = "PR/PK/EXP/50019",
            paidAt = PaidAt,
            govUkPayPaymentId,
        };

    /// <summary>
    /// Posts a card payment as <paramref name="clientId"/>, by default the operator backend, the only caller the
    /// route lets in (RA-600, ADR-0006). The factory's client otherwise asserts <c>test-client</c>.
    /// </summary>
    private static Task<HttpResponseMessage> PostCardPaymentAsync(
        HttpClient client,
        string url,
        object body,
        CancellationToken ct,
        string clientId = CallerAccessPolicies.BackendClientIdDefault
    )
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add(ClientIdDefaults.DefaultHeaderName, clientId);
        return client.SendAsync(request, ct);
    }

    [Fact]
    public async Task The_operator_backend_may_record_a_card_payment()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "card-pay-backend", siteCount: 1, ct);

        var response = await PostCardPaymentAsync(
            client,
            $"/work-items/{ids[0]}/card-payment",
            CardPayment(),
            ct,
            clientId: "epr-register-enrol-backend"
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("frontend")]
    [InlineData("test-client")]
    public async Task Any_other_full_access_caller_is_forbidden_and_nothing_is_recorded(string clientId)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, $"card-pay-refused-{clientId}", siteCount: 1, ct);

        var response = await PostCardPaymentAsync(
            client,
            $"/work-items/{ids[0]}/card-payment",
            CardPayment(),
            ct,
            clientId
        );

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var item = await factory.Persistence.GetByIdAsync(ids[0], ct);
        Assert.False(item!.Payload.Contains("cardPayment"));
        Assert.DoesNotContain(item.AuditLog, a => a.Action == "card-payment-recorded");
    }

    [Fact]
    public async Task Recording_a_card_payment_sets_the_payment_date_and_audits_it()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "card-pay-1", siteCount: 2, ct);

        var response = await PostCardPaymentAsync(client, $"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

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
        await PostCardPaymentAsync(client, $"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

        var again = await PostCardPaymentAsync(client, $"/work-items/{ids[0]}/card-payment", CardPayment(), ct);
        var other = await PostCardPaymentAsync(client, $"/work-items/{ids[0]}/card-payment", CardPayment("govpay-2"), ct);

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
        await PostCardPaymentAsync(client, $"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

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

    [Theory]
    [InlineData(null, 65600, "2026-11-30T14:26:53Z", "govpay-1")]
    [InlineData(32800, 0, "2026-11-30T14:26:53Z", "govpay-1")]
    [InlineData(32800, 65600, null, "govpay-1")]
    [InlineData(32800, 65600, "2026-11-30T14:26:53Z", " ")]
    public async Task An_incomplete_card_payment_is_refused(
        int? amountPence,
        int? totalPaidPence,
        string? paidAt,
        string govUkPayPaymentId
    )
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, $"card-pay-bad-{Guid.NewGuid()}", siteCount: 1, ct);

        var response = await PostCardPaymentAsync(client,
            $"/work-items/{ids[0]}/card-payment",
            new { amountPence, totalPaidPence, paidAt, govUkPayPaymentId },
            ct
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("card-payment-incomplete", problem.GetProperty("errorCode").GetString());
        var item = await factory.Persistence.GetByIdAsync(ids[0], ct);
        Assert.False(item!.Payload.Contains("cardPayment"));
    }

    [Theory]
    [InlineData(SiteChargePence - 100)]
    [InlineData(SiteChargePence + 100)]
    public async Task A_card_payment_that_is_not_the_work_items_charge_is_refused(int amountPence)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, $"card-pay-short-{Guid.NewGuid()}", siteCount: 1, ct);

        var response = await PostCardPaymentAsync(client,
            $"/work-items/{ids[0]}/card-payment",
            CardPayment(amountPence: amountPence),
            ct
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("card-payment-amount-mismatch", problem.GetProperty("errorCode").GetString());
        var item = await factory.Persistence.GetByIdAsync(ids[0], ct);
        Assert.False(item!.Payload.Contains("cardPayment"));
        Assert.False(item.Payload.Contains("paymentDate"));
        Assert.DoesNotContain(item.AuditLog, a => a.Action == "card-payment-recorded");
    }

    [Fact]
    public async Task A_card_payment_after_duly_making_is_recorded_but_keeps_the_entered_payment_date()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "card-pay-late", siteCount: 1, ct);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, ids[0], ct)).StatusCode);

        var response = await PostCardPaymentAsync(client, $"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await factory.Persistence.GetByIdAsync(ids[0], ct);
        Assert.Equal("duly-made", item!.StateId);
        Assert.Equal(PaymentDate.ToString("yyyy-MM-dd"), item.Payload["paymentDate"].AsString);
        Assert.Equal("govpay-1", item.Payload["cardPayment"]["govUkPayPaymentId"].AsString);
        Assert.Single(item.AuditLog, a => a.Action == "card-payment-recorded");
    }

    [Fact]
    public async Task A_card_payment_for_an_unknown_work_item_is_404()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();

        var response = await PostCardPaymentAsync(client, $"/work-items/{Guid.NewGuid()}/card-payment", CardPayment(), ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_free_work_item_takes_no_card_payment()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var submitted = await client.PostAsJsonAsync(
            "/work-items",
            UpdateOverseasSiteSubmissions.Body("card-pay-free", siteCount: 1),
            ct
        );
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        var id = (await submitted.Content.ReadFromJsonAsync<JsonElement>(ct))
            .GetProperty("workItems")[0]
            .GetProperty("id")
            .GetGuid();

        var response = await PostCardPaymentAsync(client, $"/work-items/{id}/card-payment", CardPayment(), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // RA-893: a work item with no charge recorded takes no payment date, so it is refused as not charged (labelled
    // wrong-work-item-type, as for a free type) rather than as an amount mismatch.
    [Fact]
    public async Task A_work_item_with_no_charge_recorded_takes_no_card_payment()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var submitted = await client.PostAsJsonAsync(
            "/work-items",
            AddOverseasSiteSubmissions.Body("card-pay-no-charge", siteCount: 1),
            ct
        );
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        var id = (await submitted.Content.ReadFromJsonAsync<JsonElement>(ct))
            .GetProperty("workItems")[0]
            .GetProperty("id")
            .GetGuid();

        var response = await PostCardPaymentAsync(client, $"/work-items/{id}/card-payment", CardPayment(), ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("wrong-work-item-type", problem.GetProperty("errorCode").GetString());
        var item = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Null(SubmissionPayload.ReadSiteChargePence(item!.Payload));
        Assert.False(item.Payload.Contains("cardPayment"));
        Assert.False(item.Payload.Contains("paymentDate"));
        Assert.DoesNotContain(item.AuditLog, a => a.Action == "card-payment-recorded");
        Assert.Equal("submitted", item.StateId);
    }

    [Fact]
    public async Task A_conflicting_write_is_retried()
    {
        var ct = TestContext.Current.CancellationToken;
        ConflictingWrites? writes = null;
        await using var factory = new OverseasSiteAppFactory(fixture)
        {
            DecoratePersistence = inner => writes = new ConflictingWrites(inner, always: false),
        };
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "card-pay-retry", siteCount: 1, ct);
        writes!.Arm(ids[0]);

        var response = await PostCardPaymentAsync(client, $"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, writes.Thrown);
        var item = await factory.Persistence.GetByIdAsync(ids[0], ct);
        Assert.Single(item!.AuditLog, a => a.Action == "card-payment-recorded");
    }

    [Fact]
    public async Task Repeated_conflicts_give_up_with_409()
    {
        var ct = TestContext.Current.CancellationToken;
        ConflictingWrites? writes = null;
        await using var factory = new OverseasSiteAppFactory(fixture)
        {
            DecoratePersistence = inner => writes = new ConflictingWrites(inner, always: true),
        };
        using var client = factory.CreateClient();
        var ids = await factory.SubmitAsync(client, "card-pay-conflict", siteCount: 1, ct);
        writes!.Arm(ids[0]);

        var response = await PostCardPaymentAsync(client, $"/work-items/{ids[0]}/card-payment", CardPayment(), ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(3, writes.Thrown);
    }

    /// <summary>
    /// The first (or every) write to the armed work item throws the optimistic-concurrency exception a competing
    /// writer would cause. The test keeps the instance DecoratePersistence builds, to arm it and read its count.
    /// </summary>
    private sealed class ConflictingWrites(IWorkItemPersistence inner, bool always) : ForwardingWorkItemPersistence(inner)
    {
        private Guid _armed;
        private int _thrown;

        public int Thrown => _thrown;

        public void Arm(Guid id)
        {
            _armed = id;
            _thrown = 0;
        }

        public override Task ReplaceAsync(WorkItem workItem, CancellationToken cancellationToken = default)
        {
            if (workItem.Id == _armed && (always || _thrown == 0))
            {
                Interlocked.Increment(ref _thrown);
                throw new WorkItemConcurrencyException(workItem.Id, workItem.Version);
            }
            return Inner.ReplaceAsync(workItem, cancellationToken);
        }
    }
}