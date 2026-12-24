using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using NSubstitute;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.WithdrawOverseasSite;

/// <summary>
/// RA-813: an ORS withdrawal through the shared Standard-lifecycle routes. It
/// is never charged, takes no payment date at duly making (RA-813 AC4), and an approval
/// names the date the ORS leaves the accreditation. Driven through the real
/// ASP.NET pipeline with the production modules registered, against ephemeral
/// MongoDB.
/// </summary>
public sealed class WithdrawOverseasSiteLifecycleEndpointTests(OverseasSiteApps fixture)
    : IClassFixture<OverseasSiteApps>,
        IAsyncLifetime
{
    // RA-941: the class shares its apps; each test gets the database a fresh app would.
    public ValueTask InitializeAsync() => fixture.ResetAsync();

    public ValueTask DisposeAsync() => fixture.WaitForBackgroundJobsAsync();

    private const OperatorBackendStatusRoute ChangeRequest = OperatorBackendStatusRoute.ChangeRequest;
    private const OperatorBackendPushPipeline BestEffort = OperatorBackendPushPipeline.BestEffort;
    private const OperatorBackendPushPipeline Decision = OperatorBackendPushPipeline.Decision;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Duly_make_details_take_no_payment_date_and_show_no_charge()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "details");

        var details = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}/duly-make", Ct);

        Assert.False(details.GetProperty("takesPaymentDate").GetBoolean());
        Assert.Equal(0, details.GetProperty("chargePence").GetInt32());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Duly_make_without_a_payment_date_starts_the_sla_clock_on_the_day_it_is_duly_made(
        string? paymentDate
    )
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, $"duly-make-{paymentDate is null}");

        var before = DateTime.UtcNow.Date;
        var response = await PostDulyMakeAsync(client, id, paymentDate, Ct);
        var after = DateTime.UtcNow.Date;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dulyMade = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("duly-made", dulyMade!.StateId);
        Assert.False(dulyMade.Payload.Contains("paymentDate"));
        // Midnight UTC of the duly-made day, for the same 12 weeks as re-accreditation (RA-813 AC4b).
        Assert.Equal(TimeSpan.Zero, dulyMade.SlaClock!.StartedAt.TimeOfDay);
        Assert.InRange(dulyMade.SlaClock.StartedAt, before, after);
        Assert.Equal(TimeSpan.FromDays(84), dulyMade.SlaClock.TargetDuration);

        var applied = Assert.Single(dulyMade.AuditLog, a => a.Action == "action-applied");
        Assert.Equal("duly-make", applied.Details["actionId"]);
        Assert.False(applied.Details.ContainsKey("paymentDate"));
        var clock = Assert.Single(dulyMade.AuditLog, a => a.Action == "sla-clock-started");
        Assert.Equal("duly-made", clock.Details["anchoredTo"]);
    }

    [Fact]
    public async Task Duly_make_refuses_a_payment_date_with_nothing_changed()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await SubmitAsync(client, "payment-date");

        var response = await PostDulyMakeAsync(client, id, PaymentDate.ToString("yyyy-MM-dd"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("payment-date-not-taken", problem.GetProperty("errorCode").GetString());
        var untouched = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("submitted", untouched!.StateId);
        Assert.Null(untouched.SlaClock);
        Assert.False(untouched.Payload.Contains("paymentDate"));
    }

    [Fact]
    public async Task Approving_requires_the_effective_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "approve-no-date");

        var response = await PostDecisionAsync(client, id, "approved", effectiveDate: null, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("effectiveDate", problem.GetProperty("field").GetString());
        var untouched = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.NotEqual("approved-pending-contact", untouched!.StateId);
        Assert.False(untouched.Payload.Contains("effectiveDate"));
    }

    // Q6: the date can be in the past or the future, within the accreditation year.
    // RA-812 AC03: 1 January is before every fixture submission, so it also
    // covers a date before the submission date.
    [Theory]
    [InlineData("2026-01-01")]
    [InlineData("2026-06-15")]
    [InlineData("2026-12-31")]
    public async Task Approving_records_the_entered_effective_date_and_pushes_it(string effectiveDate)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, $"approve-{effectiveDate}");

        var decision = await PostDecisionAsync(client, id, "approved", effectiveDate, Ct);

        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        var pending = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("approved-pending-contact", pending!.StateId);
        Assert.Equal(effectiveDate, pending.Payload["effectiveDate"].AsString);
        Assert.Contains(
            pending.AuditLog,
            a => a.Action == "determination-made" && a.Details["effectiveDate"] == effectiveDate
        );

        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, Ct)).StatusCode);

        var closed = await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        Assert.Equal("approved", closed.StateId);
        Assert.Equal(
            [
                new Push(ChangeRequest, BestEffort, id, "submitted", "duly-made", "duly-make"),
                new Push(
                    ChangeRequest,
                    Decision,
                    id,
                    "approved-pending-contact",
                    "approved",
                    "confirm-contact-approved",
                    DateOnly.Parse(effectiveDate)
                ),
            ],
            factory.Pushes
        );
        // No number is minted and no email is sent (notifications are RA-658).
        await factory.NumberAdapter.DidNotReceiveWithAnyArgs().GenerateOrUpdateAccreditationNumberAsync(default!, Ct);
        Assert.Empty(factory.NotifyClient.ReceivedCalls());
    }

    [Theory]
    [InlineData("2025-12-31")]
    [InlineData("2027-01-01")]
    public async Task Approving_refuses_an_effective_date_outside_the_accreditation_year(string effectiveDate)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, $"out-of-year-{effectiveDate}");

        var response = await PostDecisionAsync(client, id, "approved", effectiveDate, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var untouched = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.NotEqual("approved-pending-contact", untouched!.StateId);
        Assert.False(untouched.Payload.Contains("effectiveDate"));
    }

    // AC8: a refusal pushes Rejected with the submission date it recorded; the
    // operator backend changes nothing on a rejection.
    [Fact]
    public async Task Refusing_records_the_submission_date_and_pushes_rejected()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "refuse");

        var decision = await PostDecisionAsync(client, id, "rejected", effectiveDate: null, Ct);

        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        var pending = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("rejected-pending-contact", pending!.StateId);
        Assert.Equal(
            UkCalendar.DateOf(pending.SubmittedAt).ToString("yyyy-MM-dd"),
            pending.Payload["effectiveDate"].AsString
        );

        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, Ct)).StatusCode);

        var closed = await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        Assert.Equal("rejected", closed.StateId);
        Assert.Equal(
            [
                new Push(ChangeRequest, BestEffort, id, "submitted", "duly-made", "duly-make"),
                new Push(
                    ChangeRequest,
                    Decision,
                    id,
                    "rejected-pending-contact",
                    "rejected",
                    "confirm-contact-rejected",
                    UkCalendar.DateOf(pending.SubmittedAt)
                ),
            ],
            factory.Pushes
        );
    }

    // RA-676 AC03: a withdrawal's date is when the ORS leaves the
    // accreditation, so its history names it as management-fe labels it.
    [Fact]
    public async Task Changing_the_date_is_audited_as_the_valid_to_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "change-withdrawal-date");
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", "2026-06-15", Ct)).StatusCode);

        var response = await client.PostAsJsonAsync(
            $"/work-items/{id}/change-valid-from",
            new { effectiveDate = "2026-07-01", reason = "Typed the wrong month." },
            Ct
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await factory.Persistence.GetByIdAsync(id, Ct);
        var entry = Assert.Single(after!.AuditLog, a => a.Action == "valid-from-changed");
        Assert.Equal("Valid to date changed", entry.ActionDisplayName);
    }

    // RA-812 AC11, AC08: while contact is pending the valid-to date can be
    // changed with a reason; history names it "Valid to date changed".
    [Fact]
    public async Task Changing_the_valid_to_date_while_pending_contact_records_it_in_history()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await ApprovedPendingContactAsync(factory, client, "change-valid-to");

        var response = await PostChangeValidToAsync(client, id, "2026-09-01", "Typed the wrong month.");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("2026-09-01", after!.Payload["effectiveDate"].AsString);
        Assert.Equal("approved-pending-contact", after.StateId);
        var entry = Assert.Single(after.AuditLog, a => a.Action == "valid-from-changed");
        Assert.Equal("Valid to date changed", entry.ActionDisplayName);
        Assert.Equal(EffectiveDate.ToString("yyyy-MM-dd"), entry.Details["previousEffectiveDate"]);
        Assert.Equal("2026-09-01", entry.Details["effectiveDate"]);
        Assert.Equal("Typed the wrong month.", entry.Details["reason"]);
    }

    [Theory]
    [InlineData("2025-12-31")]
    [InlineData("2027-01-01")]
    public async Task Changing_the_valid_to_date_refuses_a_date_outside_the_accreditation_year(string date)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await ApprovedPendingContactAsync(factory, client, $"change-valid-to-out-{date}");

        var response = await PostChangeValidToAsync(client, id, date, "Out of year.");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var after = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal(EffectiveDate.ToString("yyyy-MM-dd"), after!.Payload["effectiveDate"].AsString);
    }

    [Fact]
    public async Task Changing_the_valid_to_date_requires_a_reason()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await ApprovedPendingContactAsync(factory, client, "change-valid-to-no-reason");

        var response = await PostChangeValidToAsync(client, id, "2026-09-01", reason: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var after = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.DoesNotContain(after!.AuditLog, a => a.Action == "valid-from-changed");
    }

    // RA-812 AC04: confirming contact pushes the corrected date.
    [Fact]
    public async Task Confirming_contact_after_a_change_pushes_the_corrected_valid_to_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await ApprovedPendingContactAsync(factory, client, "change-valid-to-push");
        Assert.Equal(
            HttpStatusCode.OK,
            (await PostChangeValidToAsync(client, id, "2026-09-01", "Typed the wrong month.")).StatusCode
        );

        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, Ct)).StatusCode);

        var decisionPush = factory.Pushes.Last(p => p.ToStateId == "approved");
        Assert.Equal(new DateOnly(2026, 9, 1), decisionPush.EffectiveDate);
    }

    // RA-812 AC11: the date can no longer change once contact is confirmed.
    [Fact]
    public async Task Changing_the_valid_to_date_after_contact_is_confirmed_is_a_conflict()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await ApprovedPendingContactAsync(factory, client, "change-valid-to-after-contact");
        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, Ct)).StatusCode);

        var response = await PostChangeValidToAsync(client, id, "2026-09-01", "Too late.");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var after = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.DoesNotContain(after!.AuditLog, a => a.Action == "valid-from-changed");
    }

    private static async Task<Guid> ApprovedPendingContactAsync(
        OverseasSiteAppFactory factory,
        HttpClient client,
        string operatorRequestId
    )
    {
        var id = await DulyMadeAndStartedAsync(factory, client, operatorRequestId);
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", Ct)).StatusCode);
        return id;
    }

    private static Task<HttpResponseMessage> PostChangeValidToAsync(
        HttpClient client,
        Guid id,
        string effectiveDate,
        string? reason
    ) => client.PostAsJsonAsync($"/work-items/{id}/change-valid-from", new { effectiveDate, reason }, Ct);

    private static async Task<Guid> SubmitAsync(HttpClient client, string operatorRequestId)
    {
        var response = await client.PostAsJsonAsync(
            "/work-items",
            WithdrawOverseasSiteSubmissions.Body(operatorRequestId, siteCount: 1),
            Ct
        );
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("workItems").EnumerateArray().Single().GetProperty("id").GetGuid();
    }

    private static async Task<Guid> DulyMadeAndStartedAsync(
        OverseasSiteAppFactory factory,
        HttpClient client,
        string operatorRequestId
    )
    {
        var id = await SubmitAsync(client, operatorRequestId);
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, Ct)).StatusCode);
        // The duly-made push lands in the background; let it settle first.
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);
        return id;
    }
}
