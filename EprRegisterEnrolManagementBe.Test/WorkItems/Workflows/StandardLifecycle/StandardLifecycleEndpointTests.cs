using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.Test.TestSupport;
using EprRegisterEnrolManagementBe.Utils.Mongo;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using EprRegisterEnrolManagementBe.WorkItems.ReAccreditation;
using EprRegisterEnrolManagementBe.WorkItems.Workflows;
using EprRegisterEnrolManagementBe.WorkItems.Workflows.StandardLifecycle;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.WorkItems.Workflows.StandardLifecycle;

/// <summary>
/// RA-495: the shared Standard-workflow lifecycle routes
/// (<c>/work-items/{id}/duly-make|decision|confirm-contact</c>) driven through
/// the real ASP.NET pipeline against ephemeral MongoDB, for case types that
/// exist only in this test: one that opts in with a push target and a charge
/// source, one that opts in with no push target, and one that does not opt in.
/// The operator-backend push adapter is a fake. Re-accreditation's own routes
/// keep their own suite (<c>ReAccreditationEndpointTests</c>).
/// </summary>
public sealed class StandardLifecycleEndpointTests(MongoIntegrationFixture fixture)
{
    private const string TenantClientId = "test-client";
    private const int TestChargePence = 300000;

    private static readonly DateOnly s_paymentDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3);

    // ------------------------------- duly make -------------------------------

    [Fact]
    public async Task Duly_make_moves_an_opted_in_type_to_duly_made_with_the_sla_clock_on_the_payment_date()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "submitted", ct);

        var response = await PostDulyMakeAsync(client, id, s_paymentDate.ToString("yyyy-MM-dd"), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("duly-made", body.GetProperty("stateId").GetString());

        var persisted = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("duly-made", persisted!.StateId);
        Assert.Equal(s_paymentDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), persisted.SlaClock!.StartedAt);
        Assert.Equal(TimeSpan.FromDays(84), persisted.SlaClock.TargetDuration);
        Assert.Equal(s_paymentDate.ToString("yyyy-MM-dd"), persisted.Payload["paymentDate"].AsString);
        var applied = Assert.Single(persisted.AuditLog, a => a.Action == "action-applied");
        Assert.Equal("duly-make", applied.Details["actionId"]);
        Assert.Equal("submitted", applied.Details["fromStateId"]);
        Assert.Contains(persisted.AuditLog, a => a.Action == "sla-clock-started");
    }

    [Fact]
    public async Task Duly_make_pushes_the_new_status_to_the_types_own_push_target_after_the_write()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        var statusPushed = new TaskCompletionSource<OperatorJourneyStatusChange>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        pushAdapter
            .PushStatusChangedAsync(
                OperatorBackendStatusRoute.AccreditationApplication,
                OperatorBackendPushPipeline.BestEffort,
                Arg.Any<OperatorJourneyStatusChange>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                statusPushed.TrySetResult(call.ArgAt<OperatorJourneyStatusChange>(2));
                return Task.FromResult(OperatorBackendPushResult.Success());
            });
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "submitted", ct);

        var response = await PostDulyMakeAsync(client, id, s_paymentDate.ToString("yyyy-MM-dd"), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var change = await statusPushed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(id, change.WorkItemId);
        Assert.Equal("submitted", change.FromStateId);
        Assert.Equal("duly-made", change.ToStateId);
        Assert.Equal("Duly made", change.ToStateDisplayName);
        Assert.Equal("duly-make", change.ActionId);
        await WaitForAuditAsync(factory, id, "status-push-sent", ct);
    }

    [Fact]
    public async Task Duly_make_details_carry_the_charge_from_the_types_own_charge_source()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "submitted", ct);

        var response = await client.GetAsync($"/work-items/{id}/duly-make", ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(TestChargePence, body.GetProperty("chargePence").GetInt32());
        Assert.True(body.GetProperty("takesPaymentDate").GetBoolean());
    }

    [Theory]
    [InlineData(null, "payment-date-required")]
    [InlineData("03/04/2026", "payment-date-invalid")]
    [InlineData("2999-01-01", "payment-date-in-future")]
    public async Task Duly_make_validates_the_payment_date_as_re_accreditation_does(
        string? paymentDate,
        string errorCode
    )
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "submitted", ct);

        var response = await PostDulyMakeAsync(client, id, paymentDate, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal(errorCode, problem.GetProperty("errorCode").GetString());
        Assert.Equal("paymentDate", problem.GetProperty("field").GetString());
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, ct))!.StateId);
    }

    // A type that takes a payment date (re-accreditation, add-ORS) still needs one
    // when the date is left out, the check the service makes once it knows the type.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Re_accreditation_on_the_shared_route_still_requires_a_payment_date(string? paymentDate)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(
            new ReAccreditationType(),
            "submitted",
            ct,
            new BsonDocument { ["applicationReference"] = "RA-123456789", ["chargeAmountPence"] = 327600 }
        );

        var response = await PostDulyMakeAsync(client, id, paymentDate, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("payment-date-required", problem.GetProperty("errorCode").GetString());
        Assert.Equal("paymentDate", problem.GetProperty("field").GetString());
        var untouched = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("submitted", untouched!.StateId);
        Assert.Empty(untouched.AuditLog);
    }

    // RA-893: a payment date is taken only when the work item itself carries a charge above 0.
    [Fact]
    public async Task A_work_item_with_no_charge_recorded_takes_no_payment_date()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var refusedId = await factory.SeedAsync(
            new ReAccreditationType(),
            "submitted",
            ct,
            new BsonDocument { ["applicationReference"] = "RA-123456781" }
        );
        var dulyMadeId = await factory.SeedAsync(
            new ReAccreditationType(),
            "submitted",
            ct,
            new BsonDocument { ["applicationReference"] = "RA-123456782" }
        );

        var details = await client.GetFromJsonAsync<JsonElement>($"/work-items/{refusedId}/duly-make", ct);
        var refused = await PostDulyMakeAsync(client, refusedId, s_paymentDate.ToString("yyyy-MM-dd"), ct);
        var dulyMade = await PostDulyMakeAsync(client, dulyMadeId, paymentDate: null, ct);

        Assert.Equal(JsonValueKind.Null, details.GetProperty("chargePence").ValueKind);
        Assert.False(details.GetProperty("takesPaymentDate").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("payment-date-not-taken", problem.GetProperty("errorCode").GetString());
        Assert.Equal(HttpStatusCode.OK, dulyMade.StatusCode);
        var persisted = await factory.Persistence.GetByIdAsync(dulyMadeId, ct);
        Assert.Equal("duly-made", persisted!.StateId);
        Assert.False(persisted.Payload.Contains("paymentDate"));
    }

    [Fact]
    public async Task Re_accreditation_is_reachable_on_the_shared_routes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(
            new ReAccreditationType(),
            "submitted",
            ct,
            new BsonDocument { ["applicationReference"] = "RA-123456789", ["chargeAmountPence"] = 327600 }
        );

        var details = await client.GetFromJsonAsync<JsonElement>($"/work-items/{id}/duly-make", ct);
        var response = await PostDulyMakeAsync(client, id, s_paymentDate.ToString("yyyy-MM-dd"), ct);

        Assert.Equal(327600, details.GetProperty("chargePence").GetInt32());
        Assert.True(details.GetProperty("takesPaymentDate").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("duly-made", (await factory.Persistence.GetByIdAsync(id, ct))!.StateId);
    }

    // --------------------------- types not opted in ---------------------------

    [Theory]
    [InlineData("GET", "duly-make", "submitted")]
    [InlineData("POST", "duly-make", "submitted")]
    [InlineData("POST", "decision", "assessment-started")]
    [InlineData("POST", "confirm-contact", "approved-pending-contact")]
    public async Task A_type_that_has_not_opted_in_is_refused_with_nothing_changed(
        string method,
        string route,
        string stateId
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.NotOptedIn, stateId, ct);

        var response = method == "GET"
            ? await client.GetAsync($"/work-items/{id}/{route}", ct)
            : await client.PostAsJsonAsync(
                $"/work-items/{id}/{route}",
                new { paymentDate = s_paymentDate.ToString("yyyy-MM-dd"), outcome = "approved" },
                ct
            );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("wrong-work-item-type", problem.GetProperty("errorCode").GetString());
        var persisted = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal(stateId, persisted!.StateId);
        Assert.Empty(persisted.AuditLog);
        Assert.Empty(pushAdapter.ReceivedCalls());
    }

    // RA-800: change valid from date is opt-in via "takes a valid-from date"; an
    // opted-in type without it (like one not opted in) is refused with nothing changed.
    [Theory]
    [InlineData("Pushed")]
    [InlineData("NoPush")]
    [InlineData("NotOptedIn")]
    public async Task A_type_that_does_not_take_a_valid_from_date_cannot_change_it(string typeName)
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var type = typeName switch
        {
            "Pushed" => TestTypes.Pushed,
            "NoPush" => TestTypes.NoPush,
            _ => TestTypes.NotOptedIn,
        };
        var id = await factory.SeedAsync(
            type,
            "approved-pending-contact",
            ct,
            new BsonDocument { ["effectiveDate"] = "2026-06-15", ["accreditationYear"] = 2026 }
        );

        var response = await client.PostAsJsonAsync(
            $"/work-items/{id}/change-valid-from",
            new { effectiveDate = "2026-09-01", reason = "Typo" },
            ct
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.Equal("wrong-work-item-type", problem.GetProperty("errorCode").GetString());
        var persisted = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("2026-06-15", persisted!.Payload["effectiveDate"].AsString);
        Assert.Empty(persisted.AuditLog);
        Assert.Empty(pushAdapter.ReceivedCalls());
    }

    [Fact]
    public async Task Re_accreditation_routes_still_refuse_another_opted_in_type()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "submitted", ct);

        var response = await client.PostAsJsonAsync(
            $"/work-items/re-accreditation/{id}/duly-make",
            new { paymentDate = s_paymentDate.ToString("yyyy-MM-dd") },
            ct
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("submitted", (await factory.Persistence.GetByIdAsync(id, ct))!.StateId);
    }

    // ------------------------ determination and contact ------------------------

    [Fact]
    public async Task Approving_then_confirming_contact_grants_without_minting_a_number_or_sending_an_email()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        var numberAdapter = Substitute.For<IAccreditationNumberAdapter>();
        var notifyClient = Substitute.For<INotifyClient>();
        await using var factory = new LifecycleFactory(fixture, pushAdapter, numberAdapter, notifyClient);
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "assessment-started", ct);

        var determination = await PostDecisionAsync(client, id, "approved", ct);

        Assert.Equal(HttpStatusCode.OK, determination.StatusCode);
        var pending = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("approved-pending-contact", pending!.StateId);
        Assert.Contains(
            pending.AuditLog,
            a => a.Action == "determination-made" && a.Details["outcome"] == "approved"
        );
        // Step 1 tells the operator journey nothing.
        Assert.DoesNotContain(pushAdapter.ReceivedCalls(), IsDecisionPush);

        var confirmation = await PostConfirmContactAsync(client, id, ct);

        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        var push = DecisionPushChange(Assert.Single(pushAdapter.ReceivedCalls(), IsDecisionPush));
        Assert.Equal(id, push.WorkItemId);
        Assert.Equal("approved-pending-contact", push.FromStateId);
        Assert.Equal("approved", push.ToStateId);
        Assert.Equal("Granted", push.ToStateDisplayName);
        Assert.Equal("confirm-contact-approved", push.ActionId);

        var granted = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("approved", granted!.StateId);
        var actions = granted.AuditLog.Select(a => a.Action).ToList();
        Assert.True(
            actions.IndexOf("applicant-contacted") < actions.IndexOf("status-push-sent"),
            "status-push-sent is recorded once the outcome has landed"
        );
        Assert.Contains("sla-clock-stopped", actions);
        Assert.False(granted.Payload.Contains("accreditationId"));

        await numberAdapter.DidNotReceiveWithAnyArgs().GenerateOrUpdateAccreditationNumberAsync(default!, TestContext.Current.CancellationToken);
        Assert.Empty(notifyClient.ReceivedCalls());
    }

    [Fact]
    public async Task Refusing_then_confirming_contact_closes_the_case_as_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "assessment-in-progress", ct);

        var determination = await PostDecisionAsync(client, id, "rejected", ct);
        Assert.Equal(HttpStatusCode.OK, determination.StatusCode);
        Assert.Equal("rejected-pending-contact", (await factory.Persistence.GetByIdAsync(id, ct))!.StateId);

        var confirmation = await PostConfirmContactAsync(client, id, ct);

        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        var push = DecisionPushChange(Assert.Single(pushAdapter.ReceivedCalls(), IsDecisionPush));
        Assert.Equal("rejected-pending-contact", push.FromStateId);
        Assert.Equal("rejected", push.ToStateId);
        var refused = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("rejected", refused!.StateId);
        Assert.Contains(
            refused.AuditLog,
            a => a.Action == "applicant-contacted" && a.Details["outcome"] == "rejected"
        );

        // A closed case takes no other determination.
        var again = await PostDecisionAsync(client, id, "approved", ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Confirm_contact_commits_nothing_when_the_push_fails_and_a_retry_completes_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(
            OperatorBackendPushResult.Failure("operator journey unreachable"),
            OperatorBackendPushResult.Success()
        );
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "approved-pending-contact", ct);

        var failed = await PostConfirmContactAsync(client, id, ct);

        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        var untouched = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("approved-pending-contact", untouched!.StateId);
        var pushFailed = Assert.Single(untouched.AuditLog);
        Assert.Equal("status-push-failed", pushFailed.Action);
        Assert.Equal("operator journey unreachable", pushFailed.Details["errorMessage"]);

        var retried = await PostConfirmContactAsync(client, id, ct);

        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        var granted = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("approved", granted!.StateId);
        Assert.Contains(granted.AuditLog, a => a.Action == "status-push-sent");
        Assert.Equal(2, pushAdapter.ReceivedCalls().Count(IsDecisionPush));
    }

    [Fact]
    public async Task A_type_with_no_push_target_goes_through_the_lifecycle_without_telling_the_operator_journey()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.NoPush, "submitted", ct);

        // RA-893: it records no charge, so it takes no payment date.
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, paymentDate: null, ct)).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await client.PostAsync($"/work-items/{id}/actions/start-assessment", null, ct)).StatusCode
        );
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "approved", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, ct)).StatusCode);

        var granted = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("approved", granted!.StateId);
        Assert.DoesNotContain(granted.AuditLog, a => a.Action.StartsWith("status-push", StringComparison.Ordinal));
        Assert.Empty(pushAdapter.ReceivedCalls());
    }

    [Fact]
    public async Task A_repeated_confirmation_is_an_idempotent_replay()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "approved-pending-contact", ct);
        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, ct)).StatusCode);

        var replay = await PostConfirmContactAsync(client, id, ct);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal("true", replay.Headers.GetValues(WorkItemEndpoints.IdempotentReplayHeader).Single());
        Assert.Single(pushAdapter.ReceivedCalls(), IsDecisionPush);
    }

    // ------------------------- whilst a query is open -------------------------

    // RA-884 AC10: duly making a queried item leaves the query open.
    [Fact]
    public async Task Duly_make_whilst_queried_records_it_duly_made_and_leaves_the_query_open()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedQueriedAsync(TestTypes.Pushed, "submitted", "query-during-duly-making", ct);

        var response = await PostDulyMakeAsync(client, id, s_paymentDate.ToString("yyyy-MM-dd"), ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var persisted = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("queried", persisted!.StateId);
        Assert.Equal(s_paymentDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), persisted.SlaClock!.StartedAt);
        Assert.Equal(s_paymentDate.ToString("yyyy-MM-dd"), persisted.Payload["paymentDate"].AsString);
        var applied = persisted.AuditLog.Last(a => a.Action == "action-applied");
        Assert.Equal("duly-make-during-query", applied.Details["actionId"]);
        Assert.Equal("Duly make", applied.Details["actionDisplayName"]);
        Assert.Equal("queried", applied.Details["fromStateId"]);
        Assert.Equal("queried", applied.Details["toStateId"]);
        Assert.Equal(s_paymentDate.ToString("yyyy-MM-dd"), applied.Details["paymentDate"]);
        Assert.Contains(persisted.AuditLog, a => a.Action == "sla-clock-started");
    }

    [Theory]
    [InlineData("duly-made", "query-during-duly-made")]
    [InlineData("assessment-started", "query-during-assessment")]
    public async Task Duly_make_whilst_queried_is_refused_once_the_item_was_duly_made(
        string originStateId,
        string queryActionId
    )
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedQueriedAsync(TestTypes.Pushed, originStateId, queryActionId, ct);

        var response = await PostDulyMakeAsync(client, id, s_paymentDate.ToString("yyyy-MM-dd"), ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(2, (await factory.Persistence.GetByIdAsync(id, ct))!.AuditLog.Count);
    }

    // RA-884 AC06/AC08, D1: a determination whilst queried closes the query and
    // records the determination in ONE write (the close entry, the
    // determination flagged queryOpen, the move to pending contact), and only
    // then tells the operator journey the query is closed. A replay changes
    // nothing and pushes nothing, and confirm contact does not push the close again.
    [Theory]
    [InlineData("approved", "approved-pending-contact")]
    [InlineData("rejected", "rejected-pending-contact")]
    public async Task A_determination_whilst_queried_closes_the_query_in_its_own_write_then_pushes_the_close(
        string outcome,
        string pendingStateId
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedQueriedAsync(TestTypes.Pushed, "assessment-started", "query-during-assessment", ct);
        var seededVersion = (await factory.Persistence.GetByIdAsync(id, ct))!.Version;
        var atPush = new List<WorkItem>();
        CaptureItemAtEachDecisionPush(pushAdapter, factory, id, atPush);

        var response = await PostDecisionAsync(client, id, outcome, ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // When the close was pushed, MB had already committed it with the
        // determination, in one write.
        var committed = Assert.Single(atPush);
        Assert.Equal(pendingStateId, committed.StateId);
        Assert.Equal(seededVersion + 1, committed.Version);
        Assert.Equal(
            ["query-during-assessment", "close-query-for-determination", $"make-determination-{outcome}"],
            committed.AuditLog.Where(a => a.Action == "action-applied").Select(a => a.Details["actionId"])
        );
        var close = committed.AuditLog.Single(a => a.Details.GetValueOrDefault("actionId") == "close-query-for-determination");
        Assert.Equal("Query closed by determination", close.Details["actionDisplayName"]);
        Assert.Equal("queried", close.Details["fromStateId"]);
        Assert.Equal("awaiting-decision", close.Details["toStateId"]);
        Assert.Equal("true", committed.AuditLog.Single(a => a.Action == "determination-made").Details["queryOpen"]);

        // The close went to the operator journey once, as a decision push, and is recorded as sent.
        var push = DecisionPushChange(Assert.Single(pushAdapter.ReceivedCalls(), IsDecisionPush));
        Assert.Equal(id, push.WorkItemId);
        Assert.Equal("queried", push.FromStateId);
        Assert.Equal("awaiting-decision", push.ToStateId);
        Assert.Equal("Awaiting decision", push.ToStateDisplayName);
        Assert.Equal("close-query-for-determination", push.ActionId);
        Assert.Equal("Query closed by determination", push.ActionDisplayName);
        var decided = await factory.Persistence.GetByIdAsync(id, ct);
        var sent = Assert.Single(decided!.AuditLog, a => a.Action == "status-push-sent");
        Assert.Equal("close-query-for-determination", sent.Details["actionId"]);

        // A replay writes nothing and pushes nothing.
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, outcome, ct)).StatusCode);
        Assert.Equal(decided.Version, (await factory.Persistence.GetByIdAsync(id, ct))!.Version);
        Assert.Single(pushAdapter.ReceivedCalls(), IsDecisionPush);

        // Confirm contact pushes only the outcome: the close was delivered.
        Assert.Equal(HttpStatusCode.OK, (await PostConfirmContactAsync(client, id, ct)).StatusCode);
        Assert.Equal(
            ["close-query-for-determination", $"confirm-contact-{outcome}"],
            pushAdapter.ReceivedCalls().Where(IsDecisionPush).Select(c => DecisionPushChange(c).ActionId)
        );
    }

    // RA-884 AC05: queried before it was duly made, it must be duly made first.
    [Fact]
    public async Task A_determination_whilst_queried_is_refused_until_the_item_is_duly_made()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedQueriedAsync(TestTypes.Pushed, "submitted", "query-during-duly-making", ct);

        var refused = await PostDecisionAsync(client, id, "approved", ct);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var untouched = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("queried", untouched!.StateId);
        Assert.Equal(2, untouched.AuditLog.Count);
        Assert.Empty(pushAdapter.ReceivedCalls());

        // Once duly made (the query still open) it may be determined.
        Assert.Equal(
            HttpStatusCode.OK,
            (await PostDulyMakeAsync(client, id, s_paymentDate.ToString("yyyy-MM-dd"), ct)).StatusCode
        );
        var decided = await PostDecisionAsync(client, id, "approved", ct);

        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        var pending = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("approved-pending-contact", pending!.StateId);
        Assert.Equal("true", pending.AuditLog.Single(a => a.Action == "determination-made").Details["queryOpen"]);
    }

    // RA-884 D1: MB is the authority, so a close the operator journey cannot be
    // told of leaves the determination recorded (with status-push-failed).
    // Replaying the decision changes nothing and pushes nothing; confirm
    // contact pushes the close first and goes no further until it lands, so
    // the operator journey is never sent the outcome while its query is open.
    [Fact]
    public async Task A_close_that_cannot_be_pushed_leaves_the_determination_recorded_and_confirm_contact_pushes_it_first()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(
            OperatorBackendPushResult.Failure("operator journey unreachable"),
            OperatorBackendPushResult.Failure("operator journey unreachable"),
            OperatorBackendPushResult.Success()
        );
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedQueriedAsync(TestTypes.Pushed, "duly-made", "query-during-duly-made", ct);

        var decided = await PostDecisionAsync(client, id, "rejected", ct);

        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        var recorded = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("rejected-pending-contact", recorded!.StateId);
        Assert.Equal("true", recorded.AuditLog.Single(a => a.Action == "determination-made").Details["queryOpen"]);
        var pushFailed = Assert.Single(recorded.AuditLog, a => a.Action == "status-push-failed");
        Assert.Equal("close-query-for-determination", pushFailed.Details["actionId"]);
        Assert.DoesNotContain(recorded.AuditLog, a => a.Action == "status-push-sent");

        // A replay is a no-op: no write, no second close push.
        Assert.Equal(HttpStatusCode.OK, (await PostDecisionAsync(client, id, "rejected", ct)).StatusCode);
        Assert.Equal(recorded.Version, (await factory.Persistence.GetByIdAsync(id, ct))!.Version);
        Assert.Single(pushAdapter.ReceivedCalls(), IsDecisionPush);

        // Confirm contact re-pushes the close; it fails again, so nothing else happens.
        var refused = await PostConfirmContactAsync(client, id, ct);

        Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
        var stillPending = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("rejected-pending-contact", stillPending!.StateId);
        Assert.Equal(
            ["close-query-for-determination", "close-query-for-determination"],
            pushAdapter.ReceivedCalls().Where(IsDecisionPush).Select(c => DecisionPushChange(c).ActionId)
        );

        // Once the close lands, the outcome follows in the same call.
        var confirmed = await PostConfirmContactAsync(client, id, ct);

        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        var refusedCase = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("rejected", refusedCase!.StateId);
        Assert.Equal(
            [
                "close-query-for-determination",
                "close-query-for-determination",
                "close-query-for-determination",
                "confirm-contact-rejected",
            ],
            pushAdapter.ReceivedCalls().Where(IsDecisionPush).Select(c => DecisionPushChange(c).ActionId)
        );
        Assert.Equal(
            ["close-query-for-determination", "confirm-contact-rejected"],
            refusedCase.AuditLog.Where(a => a.Action == "status-push-sent").Select(a => a.Details["actionId"])
        );
    }

    // RA-884 AC07: the operator answered before the decision was submitted,
    // so the item is in 'updated': a normal determination, with the Continue
    // review hop recorded and no close.
    [Theory]
    [InlineData("resume-during-assessment", "continue-review-during-assessment")]
    [InlineData("resume-during-decision", "continue-review-during-decision")]
    public async Task A_determination_from_updated_takes_the_continue_review_hop_and_closes_nothing(
        string resumeActionId,
        string continueActionId
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(TestTypes.Pushed, "updated", ct, auditLog: [Resumed(resumeActionId)]);

        var response = await PostDecisionAsync(client, id, "approved", ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var decided = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("approved-pending-contact", decided!.StateId);
        Assert.Contains(
            decided.AuditLog,
            a => a.Action == "action-applied" && a.Details["actionId"] == continueActionId
        );
        Assert.DoesNotContain(
            decided.AuditLog,
            a => a.Action == "action-applied" && a.Details["actionId"] == "close-query-for-determination"
        );
        Assert.False(
            decided.AuditLog.Single(a => a.Action == "determination-made").Details.ContainsKey("queryOpen")
        );
        Assert.DoesNotContain(pushAdapter.ReceivedCalls(), IsDecisionPush);
    }

    [Fact]
    public async Task A_determination_from_updated_is_refused_when_the_query_was_raised_before_duly_making()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new LifecycleFactory(fixture, PushAdapterReturning(OperatorBackendPushResult.Success()));
        using var client = factory.CreateClient();
        var id = await factory.SeedAsync(
            TestTypes.Pushed,
            "updated",
            ct,
            auditLog: [Resumed("resume-during-duly-making")]
        );

        var response = await PostDecisionAsync(client, id, "approved", ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("updated", (await factory.Persistence.GetByIdAsync(id, ct))!.StateId);
    }

    // RA-884 reply race: queried after it was duly made, the operator answers
    // while the decision is being made. That reply (resume-during-duly-made)
    // skips 'updated' and lands straight in assessment, so the write that was
    // to close the query finds none open; the decision is made again from
    // there as a normal determination: no close, no queryOpen flag, no close push.
    [Fact]
    public async Task A_determination_racing_a_reply_that_resumes_into_assessment_is_a_normal_determination()
    {
        var ct = TestContext.Current.CancellationToken;
        var pushAdapter = PushAdapterReturning(OperatorBackendPushResult.Success());
        await using var factory = new LifecycleFactory(fixture, pushAdapter);
        using var client = factory.CreateClient();
        var id = await factory.SeedQueriedAsync(TestTypes.Pushed, "duly-made", "query-during-duly-made", ct);
        WorkItemActionResult? reply = null;
        factory.Race.BeforeApproval(async () =>
            reply = await factory
                .Services.GetRequiredService<IWorkItemService>()
                .ApplyActionAsync(id, "resume-during-duly-made", Operator(), CancellationToken.None)
        );

        var response = await PostDecisionAsync(client, id, "approved", ct);

        Assert.True(reply!.IsSuccess);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var decided = await factory.Persistence.GetByIdAsync(id, ct);
        Assert.Equal("approved-pending-contact", decided!.StateId);
        Assert.Equal(
            [
                "query-during-duly-made",
                "resume-during-duly-made",
                "submit-for-decision",
                "make-determination-approved",
            ],
            decided.AuditLog.Where(a => a.Action == "action-applied").Select(a => a.Details["actionId"])
        );
        Assert.False(
            decided.AuditLog.Single(a => a.Action == "determination-made").Details.ContainsKey("queryOpen")
        );
        Assert.DoesNotContain(pushAdapter.ReceivedCalls(), IsDecisionPush);
    }

    // -------------------------------- helpers --------------------------------

    /// <summary>The operator, as the operator backend's resume reaches the engine.</summary>
    private static ClaimsPrincipal Operator() =>
        new(
            new ClaimsIdentity(
                [
                    new Claim("client_id", TenantClientId),
                    new Claim("user:id", "operator-1"),
                ],
                "test"
            )
        );

    private static WorkItemAuditEntry Resumed(string resumeActionId) =>
        new()
        {
            Action = "action-applied",
            ActionDisplayName = "Action applied",
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            Details = new()
            {
                ["actionId"] = resumeActionId,
                ["actionDisplayName"] = "Resume",
                ["fromStateId"] = "queried",
                ["toStateId"] = "updated",
            },
        };

    private static Task<HttpResponseMessage> PostDulyMakeAsync(
        HttpClient client,
        Guid id,
        string? paymentDate,
        CancellationToken ct
    ) => client.PostAsJsonAsync($"/work-items/{id}/duly-make", new { paymentDate }, ct);

    private static Task<HttpResponseMessage> PostDecisionAsync(
        HttpClient client,
        Guid id,
        string outcome,
        CancellationToken ct
    ) => client.PostAsJsonAsync($"/work-items/{id}/decision", new { outcome }, ct);

    private static Task<HttpResponseMessage> PostConfirmContactAsync(HttpClient client, Guid id, CancellationToken ct) =>
        client.PostAsync($"/work-items/{id}/confirm-contact", content: null, ct);

    private static bool IsDecisionPush(NSubstitute.Core.ICall call) =>
        call.GetMethodInfo().Name == nameof(IOperatorBackendPushAdapter.PushStatusChangedAsync)
        && call.GetArguments()
            is [OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.Decision, ..];

    private static OperatorJourneyStatusChange DecisionPushChange(NSubstitute.Core.ICall call) =>
        (OperatorJourneyStatusChange)call.GetArguments()[2]!;

    /// <summary>
    /// The fake operator-backend push adapter: every decision push returns the
    /// next of <paramref name="decisionResults"/> (the last one repeats);
    /// status pushes succeed.
    /// </summary>
    private static IOperatorBackendPushAdapter PushAdapterReturning(params OperatorBackendPushResult[] decisionResults)
    {
        var adapter = Substitute.For<IOperatorBackendPushAdapter>();
        adapter
            .PushStatusChangedAsync(
                OperatorBackendStatusRoute.AccreditationApplication,
                OperatorBackendPushPipeline.Decision,
                Arg.Any<OperatorJourneyStatusChange>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                Task.FromResult(decisionResults[0]),
                decisionResults.Skip(1).Select(Task.FromResult).ToArray()
            );
        adapter
            .PushStatusChangedAsync(
                OperatorBackendStatusRoute.AccreditationApplication,
                OperatorBackendPushPipeline.BestEffort,
                Arg.Any<OperatorJourneyStatusChange>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(OperatorBackendPushResult.Success()));
        return adapter;
    }

    /// <summary>Adds to <paramref name="captured"/> the item as persisted when each decision push is sent.</summary>
    private static void CaptureItemAtEachDecisionPush(
        IOperatorBackendPushAdapter pushAdapter,
        LifecycleFactory factory,
        Guid id,
        List<WorkItem> captured
    ) =>
        pushAdapter
            .When(a =>
                a.PushStatusChangedAsync(
                    OperatorBackendStatusRoute.AccreditationApplication,
                    OperatorBackendPushPipeline.Decision,
                    Arg.Any<OperatorJourneyStatusChange>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(_ => captured.Add(factory.Persistence.GetByIdAsync(id, CancellationToken.None).GetAwaiter().GetResult()!));

    private static async Task WaitForAuditAsync(LifecycleFactory factory, Guid id, string action, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var item = await factory.Persistence.GetByIdAsync(id, ct);
            if (item!.AuditLog.Any(a => a.Action == action))
            {
                return;
            }
            await Task.Delay(50, ct);
        }
        Assert.Fail($"No '{action}' audit entry was written for work item {id}.");
    }

    // ------------------------------- test types -------------------------------

    /// <summary>A Standard-workflow case type that exists only in this test.</summary>
    private sealed class StandardTestType(string typeId) : IWorkItemType
    {
        public string TypeId => typeId;
        public string DisplayName => "Standard lifecycle test";
        public string TemplateVersion => "v1";
        public WorkItemWorkflow Workflow => StandardWorkflow.Definition;
        public WorkItemState InitialState => Workflow.InitialState;
        public IReadOnlyCollection<WorkItemState> States => Workflow.States;
        public IReadOnlyCollection<WorkItemTransition> Transitions => Workflow.Transitions;
    }

    private static class TestTypes
    {
        public static readonly IWorkItemType Pushed = new StandardTestType("test-standard-pushed");
        public static readonly IWorkItemType NoPush = new StandardTestType("test-standard-no-push");
        public static readonly IWorkItemType NotOptedIn = new StandardTestType("test-standard-not-opted-in");
    }

    /// <summary>
    /// The test type's push target: the fake adapter's accreditation-application
    /// route, best-effort for status pushes and the decision pipeline for decisions.
    /// </summary>
    private sealed class FakeAdapterPush : IOperatorJourneyPush
    {
        public Task<OperatorBackendPushResult> PushStatusChangedAsync(
            IOperatorBackendPushAdapter adapter,
            OperatorJourneyStatusChange change,
            CancellationToken cancellationToken
        ) =>
            adapter.PushStatusChangedAsync(
                OperatorBackendStatusRoute.AccreditationApplication,
                OperatorBackendPushPipeline.BestEffort,
                change,
                cancellationToken
            );

        public Task<OperatorBackendPushResult> PushDecisionAsync(
            IOperatorBackendPushAdapter adapter,
            OperatorJourneyStatusChange change,
            CancellationToken cancellationToken
        ) =>
            adapter.PushStatusChangedAsync(
                OperatorBackendStatusRoute.AccreditationApplication,
                OperatorBackendPushPipeline.Decision,
                change,
                cancellationToken
            );
    }

    /// <summary>
    /// Something another writer does while a decision is being made: run once,
    /// as the approval is prepared (after the decision's read, before its write).
    /// </summary>
    private sealed class DeterminationRace
    {
        private Func<Task>? _beforeApproval;

        public void BeforeApproval(Func<Task> race) => _beforeApproval = race;

        public Task RunOnceAsync() => Interlocked.Exchange(ref _beforeApproval, null)?.Invoke() ?? Task.CompletedTask;
    }

    /// <summary>The type's determination steps, with <see cref="DeterminationRace"/> run before an approval.</summary>
    private sealed class RacingDeterminations(IStandardDeterminationSteps inner, DeterminationRace race)
        : IStandardDeterminationSteps
    {
        public async Task<StandardApprovalPreparation> PrepareApprovalAsync(
            WorkItem workItem,
            CancellationToken cancellationToken
        )
        {
            await race.RunOnceAsync();
            return await inner.PrepareApprovalAsync(workItem, cancellationToken);
        }

        public Task<WorkItemActionResult> RecordRefusedDeterminationAsync(
            Guid workItemId,
            DateOnly? effectiveDate,
            ClaimsPrincipal user,
            CancellationToken cancellationToken
        ) => inner.RecordRefusedDeterminationAsync(workItemId, effectiveDate, user, cancellationToken);

        public WorkItemActionResult? CheckConfirmContact(
            Guid workItemId,
            WorkItem workItem,
            StandardConfirmContactStep step,
            ILogger? logger
        ) => inner.CheckConfirmContact(workItemId, workItem, step, logger);

        public Task<WorkItemActionResult> ApproveAsync(
            Guid workItemId,
            ClaimsPrincipal user,
            DateTimeOffset appliedAt,
            DateOnly? pushedEffectiveDate,
            DateOnly? approvalDate,
            IReadOnlyDictionary<Guid, string> interimSiteNumbers,
            CancellationToken cancellationToken
        ) =>
            inner.ApproveAsync(
                workItemId,
                user,
                appliedAt,
                pushedEffectiveDate,
                approvalDate,
                interimSiteNumbers,
                cancellationToken
            );

        public Task<WorkItemActionResult> RefuseAsync(
            Guid workItemId,
            ClaimsPrincipal user,
            DateTimeOffset appliedAt,
            CancellationToken cancellationToken
        ) => inner.RefuseAsync(workItemId, user, appliedAt, cancellationToken);
    }

    private sealed class PushedTestStrategy(StandardDeterminationWrites determinations, DeterminationRace race)
        : IStandardLifecycleStrategy
    {
        public IWorkItemType Type => TestTypes.Pushed;
        public IOperatorJourneyPush? OperatorJourneyPush { get; } = new FakeAdapterPush();
        public IStandardDeterminationSteps Determinations { get; } = new RacingDeterminations(determinations, race);

        public int? ReadChargePence(WorkItem workItem) =>
            workItem.Payload.TryGetValue("testChargePence", out var charge) ? charge.AsInt32 : null;
    }

    private sealed class NoPushTestStrategy(StandardDeterminationWrites determinations) : IStandardLifecycleStrategy
    {
        public IWorkItemType Type => TestTypes.NoPush;
        public IOperatorJourneyPush? OperatorJourneyPush => null;
        public IStandardDeterminationSteps Determinations => determinations;
        public int? ReadChargePence(WorkItem workItem) => null;
    }

    private sealed class LifecycleFactory(
        MongoIntegrationFixture fixture,
        IOperatorBackendPushAdapter pushAdapter,
        IAccreditationNumberAdapter? numberAdapter = null,
        INotifyClient? notifyClient = null
    ) : WebApplicationFactory<Program>
    {
        private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("stdlife");

        public IWorkItemPersistence Persistence => Services.GetRequiredService<IWorkItemPersistence>();

        public DeterminationRace Race { get; } = new();

        public async Task<Guid> SeedAsync(
            IWorkItemType type,
            string stateId,
            CancellationToken ct,
            BsonDocument? payload = null,
            IEnumerable<WorkItemAuditEntry>? auditLog = null
        )
        {
            var id = Guid.NewGuid();
            var workItem = new WorkItem
            {
                Id = id,
                TypeId = type.TypeId,
                StateId = stateId,
                SubmittedBy = TenantClientId,
                Payload = payload ?? new BsonDocument { ["testChargePence"] = TestChargePence },
                TemplateSnapshot = WorkItemTemplateSnapshot.Capture(type),
                TemplateVersion = type.TemplateVersion,
            };
            workItem.AuditLog.AddRange(auditLog ?? []);
            await Persistence.CreateAsync(workItem, ct);
            return id;
        }

        /// <summary>
        /// An item queried from <paramref name="originStateId"/> by
        /// <paramref name="queryActionId"/>, with the audit history the query
        /// services leave: the move onto <c>queried</c>, then the query detail.
        /// </summary>
        public Task<Guid> SeedQueriedAsync(
            IWorkItemType type,
            string originStateId,
            string queryActionId,
            CancellationToken ct
        )
        {
            var queriedAt = DateTime.UtcNow.AddMinutes(-5);
            return SeedAsync(
                type,
                "queried",
                ct,
                auditLog:
                [
                    new WorkItemAuditEntry
                    {
                        Action = "action-applied",
                        ActionDisplayName = "Action applied",
                        CreatedAt = queriedAt,
                        Details = new()
                        {
                            ["actionId"] = queryActionId,
                            ["actionDisplayName"] = "Query",
                            ["fromStateId"] = originStateId,
                            ["toStateId"] = "queried",
                        },
                    },
                    new WorkItemAuditEntry
                    {
                        Action = "application-queried",
                        ActionDisplayName = "Application queried",
                        CreatedAt = queriedAt,
                        Details = new() { ["actionId"] = queryActionId, ["reason"] = "Please clarify" },
                    },
                ]
            );
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("WorkItems:SeedOnStartup", "false");
            if (notifyClient is not null)
            {
                // The notification hook is only registered when Notify is on.
                builder.UseSetting("Notify:Enabled", "true");
            }

            builder.ConfigureServices(services =>
            {
                services.UseEphemeralMongoPersistence(fixture, _databaseName);
                services.RemoveAll<IOperatorBackendPushAdapter>();
                services.AddSingleton(pushAdapter);
                services.RemoveAll<IAccreditationNumberAdapter>();
                services.AddSingleton(numberAdapter ?? Substitute.For<IAccreditationNumberAdapter>());
                services.AddSingleton(Race);
                if (notifyClient is not null)
                {
                    services.RemoveAll<INotifyClient>();
                    services.AddSingleton(notifyClient);
                }

                foreach (var type in new[] { TestTypes.Pushed, TestTypes.NoPush, TestTypes.NotOptedIn })
                {
                    services.AddSingleton(type);
                }
                services.AddStandardLifecycle<PushedTestStrategy>();
                services.AddStandardLifecycle<NoPushTestStrategy>();
            });
        }

        protected override void ConfigureClient(HttpClient client)
        {
            base.ConfigureClient(client);
            client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, TenantClientId);
            client.DefaultRequestHeaders.Add("x-cdp-user-id", "alice-1");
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
}
