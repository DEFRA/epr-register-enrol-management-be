using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using static EprRegisterEnrolManagementBe.Test.TestSupport.OverseasSiteAppFactory;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.AddNewOverseasSite;

/// <summary>
/// RA-659 / RA-797: a caseworker's review of a "New registered ORS" case
/// through the shared routes: assign, due date and unassign (AC3), duly making
/// with no payment date (AC4), approve or refuse with optional notes (AC5,
/// AC7), and confirm contact, whose approval push carries the GRANT date, the
/// day contact was confirmed (AC6), and whose refusal
/// closes the case (AC8). Driven through the real ASP.NET pipeline with the
/// production modules registered, against ephemeral MongoDB; the operator
/// backend push is faked.
/// </summary>
public sealed class AddNewOverseasSiteLifecycleEndpointTests(OverseasSiteApps fixture)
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
    public async Task Duly_make_details_take_no_payment_date()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var ids = await SubmitAsync(client, "details", siteCount: 2);

        var details = await client.GetFromJsonAsync<JsonElement>($"/work-items/{ids[0]}/duly-make", Ct);

        Assert.False(details.GetProperty("takesPaymentDate").GetBoolean());
        Assert.Equal(0, details.GetProperty("chargePence").GetInt32());
        Assert.False(details.TryGetProperty("relatedWorkItems", out _));
    }

    [Fact]
    public async Task Duly_make_without_a_payment_date_starts_the_re_accreditation_sla()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitAsync(client, "duly-make"))[0];

        var response = await PostDulyMakeAsync(client, id, paymentDate: null, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var dulyMade = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal("duly-made", dulyMade!.StateId);
        Assert.False(dulyMade.Payload.Contains("paymentDate"));
        // Re-accreditation's 12 weeks, from midnight of the day it is duly made.
        Assert.Equal(TimeSpan.Zero, dulyMade.SlaClock!.StartedAt.TimeOfDay);
        Assert.Equal(TimeSpan.FromDays(84), dulyMade.SlaClock.TargetDuration);
        var clock = Assert.Single(dulyMade.AuditLog, a => a.Action == "sla-clock-started");
        Assert.Equal("duly-made", clock.Details["anchoredTo"]);
    }

    [Fact]
    public async Task Duly_make_refuses_a_payment_date_with_nothing_changed()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitAsync(client, "payment-date"))[0];

        var response = await PostDulyMakeAsync(client, id, DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("payment-date-not-taken", problem.GetProperty("errorCode").GetString());
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, Ct))!.StateId);
    }

    // RA-797 AC3: as for re-accreditation, each recorded in the history.
    [Fact]
    public async Task Assign_due_date_change_and_unassign_are_recorded_in_the_history()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "assign");

        var assign = await client.PostAsJsonAsync(
            $"/work-items/{id}/assign",
            new { assigneeId = "bob-2", assigneeName = "Bob Example" },
            Ct
        );
        var extend = await client.PostAsJsonAsync(
            $"/work-items/{id}/sla/extend",
            new { additionalDuration = "P14D", reason = "Waiting for the site's details" },
            Ct
        );
        // On a started case the due date change moves it to Updated, pushed in the background; let that settle.
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        var unassign = await client.PostAsync($"/work-items/{id}/unassign", content: null, Ct);

        Assert.Equal(HttpStatusCode.OK, assign.StatusCode);
        Assert.Equal(HttpStatusCode.OK, extend.StatusCode);
        Assert.Equal(HttpStatusCode.OK, unassign.StatusCode);
        var item = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Null(item!.AssignedToId);
        Assert.Equal(TimeSpan.FromDays(98), item.SlaClock!.TargetDuration);
        var actions = item.AuditLog.Select(a => a.Action).ToList();
        Assert.Contains("assigned", actions);
        Assert.Contains("sla-extended", actions);
        Assert.Contains("unassigned", actions);
    }

    // RA-797 AC5 / AC7: the notes are optional, and the decision is locked
    // until contact is confirmed.
    [Theory]
    [InlineData("approved", null)]
    [InlineData("approved", "The site's details check out.")]
    [InlineData("rejected", null)]
    [InlineData("rejected", "The coordinates are not in the named country.")]
    public async Task A_decision_takes_optional_notes_and_no_valid_from_date_and_is_locked(string outcome, string? note)
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, $"decide-{outcome}-{note is null}");

        if (note is not null)
        {
            var noted = await client.PostAsJsonAsync($"/work-items/{id}/notes", new { text = note }, Ct);
            Assert.Equal(HttpStatusCode.OK, noted.StatusCode);
        }
        var decision = await PostDecisionAsync(client, id, outcome, effectiveDate: null, Ct);
        var again = await PostDecisionAsync(client, id, outcome == "approved" ? "rejected" : "approved", effectiveDate: null, Ct);

        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var pending = await factory.Persistence.GetByIdAsync(id, Ct);
        Assert.Equal($"{outcome}-pending-contact", pending!.StateId);
        Assert.False(pending.Payload.Contains("effectiveDate"));
        Assert.Single(pending.AuditLog, a => a.Action == "determination-made");
        Assert.Equal(note is null ? 0 : 1, pending.AuditLog.Count(a => a.Action == "note-added"));
    }

    // RA-797 AC6: the registered ORS is valid from
    // the GRANT date, the day the caseworker confirms contact, not the day the
    // approval was determined.
    [Fact]
    public async Task Confirming_contact_after_an_approval_grants_it_and_pushes_the_grant_date()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 10, 9, 0, 0, TimeSpan.Zero));
        await using var factory = new OverseasSiteAppFactory(fixture)
        {
            ConfigureTestServices = services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(time);
            },
        };
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "grant");
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", effectiveDate: null, Ct)).StatusCode);

        // Contact is confirmed two days after the approval.
        time.Advance(TimeSpan.FromDays(2));
        var confirmed = await PostConfirmContactAsync(client, id, Ct);

        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var granted = await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        Assert.Equal("approved", granted.StateId);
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
                    new DateOnly(2026, 6, 12)
                ),
            ],
            factory.Pushes
        );
        // RA-840 AC08 is for the tonnage upgrade only: this approval records no approvalDate.
        Assert.DoesNotContain(
            granted.AuditLog,
            a => a.Action == "applicant-contacted" && a.Details.ContainsKey("approvalDate")
        );
    }

    // RA-797 AC8: the case closes as Refused and the push carries no date.
    [Fact]
    public async Task Confirming_contact_after_a_refusal_closes_it_as_refused()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = await DulyMadeAndStartedAsync(factory, client, "refuse");
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "rejected", effectiveDate: null, Ct)).StatusCode);

        var confirmed = await PostConfirmContactAsync(client, id, Ct);

        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var refused = await factory.WaitForAuditAsync(id, "status-push-sent", Ct, count: 2);
        Assert.Equal("rejected", refused.StateId);
        Assert.Equal(
            new Push(
                ChangeRequest,
                Decision,
                id,
                "rejected-pending-contact",
                "rejected",
                "confirm-contact-rejected"
            ),
            factory.Pushes[^1]
        );
    }

    // The Accreditation summary tab: a new registered ORS belongs to no
    // accreditation, so the registration-only answer, with no operator call.
    [Fact]
    public async Task The_accreditation_summary_is_not_found_without_an_operator_backend_call()
    {
        await using var factory = new OverseasSiteAppFactory(fixture);
        using var client = factory.CreateClient();
        var id = (await SubmitAsync(client, "summary"))[0];

        var response = await client.GetAsync($"/work-items/{id}/accreditation-summary", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static async Task<List<Guid>> SubmitAsync(HttpClient client, string operatorRequestId, int siteCount = 1)
    {
        var response = await client.PostAsJsonAsync(
            "/work-items",
            AddNewOverseasSiteSubmissions.Body(operatorRequestId, siteCount: siteCount),
            Ct
        );
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return body.GetProperty("workItems").EnumerateArray().Select(w => w.GetProperty("id").GetGuid()).ToList();
    }

    private static async Task<Guid> DulyMadeAndStartedAsync(
        OverseasSiteAppFactory factory,
        HttpClient client,
        string operatorRequestId
    )
    {
        var id = (await SubmitAsync(client, operatorRequestId))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, Ct)).StatusCode);
        // The duly-made push lands in the background; let it settle first.
        await factory.WaitForAuditAsync(id, "status-push-sent", Ct);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, Ct)).StatusCode);
        return id;
    }
}
