using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.Utils.Background;
using EprRegisterEnrolManagementBe.Utils.Mongo;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-495: the app with the production modules registered, against ephemeral
/// MongoDB, for the add-ORS and ORS update (RA-682) endpoint tests. Work items
/// come from a submission posted to <c>POST /work-items</c> as the operator
/// backend posts it. The operator-backend push adapter, the accreditation number adapter and
/// the Notify client are fakes: a test reads the pushes the adapter received
/// (every push succeeds unless told otherwise) and can assert the others are
/// never used.
/// RA-941: this is a test's view of an app its class shares
/// (<see cref="OverseasSiteApps"/>): the database was put back before the
/// test, and the view's fakes, <see cref="DecoratePersistence"/>,
/// <see cref="AccreditationSummaryAdapter"/> and <see cref="Logs"/> go into
/// the app's slots when the view is first used. <see cref="Settings"/> and
/// <see cref="Logs"/> pick the shared app for that startup shape, which the
/// class started (<see cref="OverseasSiteApps.ForAsync"/>). Only a test
/// that needs a host of its own (<see cref="ConfigureTestServices"/>,
/// <see cref="OwnHost"/>) gets one, started on first use as before.
/// </summary>
internal sealed class OverseasSiteAppFactory : IAsyncDisposable
{
    public const int SiteChargePence = 32800;

    /// <summary>The payment date the lifecycle tests duly make with: three days ago.</summary>
    public static readonly DateOnly PaymentDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3);

    private readonly OverseasSiteApps _apps;
    private OverseasSiteApp? _app;
    private bool _ownHost;

    /// <summary>
    /// Registrations of the test's own (fault injection), after the app's: the test gets a host of its own, as
    /// they change how the app is built.
    /// </summary>
    public Action<IServiceCollection>? ConfigureTestServices { get; init; }

    /// <summary>A host of the test's own, for a test about startup itself or a fresh database.</summary>
    public bool OwnHost { get; init; }

    /// <summary>Configuration settings (RA-769: <c>TestOrganisations:Enabled</c>) the app starts with.</summary>
    public IReadOnlyDictionary<string, string>? Settings { get; init; }

    /// <summary>Wraps the app's real work item persistence for this test (fault injection).</summary>
    public Func<IWorkItemPersistence, IWorkItemPersistence>? DecoratePersistence { get; init; }

    /// <summary>The accreditation summary adapter for this test; the app's own unless given.</summary>
    public IAccreditationSummaryAdapter? AccreditationSummaryAdapter { get; init; }

    /// <summary>Receives what the app logs during this test (the app then replaces the Serilog factory).</summary>
    public CapturingLoggerProvider? Logs { get; init; }

    private OverseasSiteApp App => _app ??= Attach();

    /// <summary>The ephemeral database this app writes to.</summary>
    public string DatabaseName => App.DatabaseName;

    public IServiceProvider Services => App.Services;

    public HttpClient CreateClient() => App.CreateClient();

    public IOperatorBackendPushAdapter PushAdapter { get; } = Substitute.For<IOperatorBackendPushAdapter>();

    public IAccreditationNumberAdapter NumberAdapter { get; } = Substitute.For<IAccreditationNumberAdapter>();

    public INotifyClient NotifyClient { get; } = Substitute.For<INotifyClient>();

    public IWorkItemPersistence Persistence => Services.GetRequiredService<IWorkItemPersistence>();

    /// <summary>
    /// Posts an add-ORS submission and returns its work item ids, in site
    /// order. Each site is charged <paramref name="siteChargePence"/>
    /// (<see cref="SiteChargePence"/> unless given).
    /// </summary>
    public async Task<List<Guid>> SubmitAsync(
        HttpClient client,
        string operatorRequestId,
        int siteCount,
        CancellationToken ct,
        int siteChargePence = SiteChargePence
    )
    {
        var response = await client.PostAsJsonAsync(
            "/work-items",
            AddOverseasSiteSubmissions.Body(operatorRequestId, siteCount: siteCount, siteChargePence: siteChargePence),
            ct
        );
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return body.GetProperty("workItems").EnumerateArray().Select(w => w.GetProperty("id").GetGuid()).ToList();
    }

    /// <summary>How many documents the app's database holds in <paramref name="collectionName"/>.</summary>
    public Task<long> CountAsync(string collectionName, CancellationToken ct) =>
        Services
            .GetRequiredService<IMongoDbClientFactory>()
            .GetCollection<BsonDocument>(collectionName)
            .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: ct);

    /// <summary>
    /// A one-site submission, duly made (its post-commit push delivered) and
    /// with its assessment started, as the front end leaves it before a
    /// determination.
    /// </summary>
    public async Task<Guid> DulyMadeAndStartedAsync(HttpClient client, string operatorRequestId, CancellationToken ct)
    {
        var id = (await SubmitAsync(client, operatorRequestId, siteCount: 1, ct))[0];
        Assert.Equal(HttpStatusCode.OK, (await PostDulyMakeAsync(client, id, ct)).StatusCode);
        // The duly-made push lands in the background; let it settle first.
        await WaitForAuditAsync(id, "status-push-sent", ct);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAssessmentAsync(client, id, ct)).StatusCode);
        return id;
    }

    /// <summary>
    /// Puts <paramref name="interimSiteChanges"/> on the work item's <c>payload.site</c>, as the operator backend
    /// sends a site's interim site changes.
    /// </summary>
    public async Task SetInterimSiteChangesAsync(Guid id, BsonArray interimSiteChanges, CancellationToken ct)
    {
        var workItem = (await Persistence.GetByIdAsync(id, ct))!;
        var payload = workItem.Payload!.DeepClone().AsBsonDocument;
        payload["site"]["interimSiteChanges"] = interimSiteChanges;
        workItem.ReplacePayload(payload);
        await Persistence.ReplaceAsync(workItem, ct);
    }

    /// <summary><c>POST /work-items/{id}/duly-make</c> with <see cref="PaymentDate"/>.</summary>
    public static Task<HttpResponseMessage> PostDulyMakeAsync(HttpClient client, Guid id, CancellationToken ct) =>
        PostDulyMakeAsync(client, id, PaymentDate.ToString("yyyy-MM-dd"), ct);

    /// <summary><c>POST /work-items/{id}/duly-make</c> with the payment date as sent.</summary>
    public static Task<HttpResponseMessage> PostDulyMakeAsync(
        HttpClient client,
        Guid id,
        string? paymentDate,
        CancellationToken ct
    ) => client.PostAsJsonAsync($"/work-items/{id}/duly-make", new { paymentDate }, ct);

    /// <summary><c>POST /work-items/{id}/actions/start-assessment</c>.</summary>
    public static Task<HttpResponseMessage> PostStartAssessmentAsync(HttpClient client, Guid id, CancellationToken ct) =>
        client.PostAsync($"/work-items/{id}/actions/start-assessment", content: null, ct);

    /// <summary>
    /// RA-495 AC6 / RA-795: the effective date the helpers approve with. A fixed
    /// date inside the submissions' default accreditation year (2026), so it never
    /// depends on when the suite runs.
    /// </summary>
    public static readonly DateOnly EffectiveDate = new(2026, 6, 15);

    /// <summary>
    /// <c>POST /work-items/{id}/decision</c> with <paramref name="outcome"/>; an
    /// approval also sends <see cref="EffectiveDate"/>, as add-ORS requires (a
    /// refusal records the submission date instead).
    /// </summary>
    public static Task<HttpResponseMessage> PostDecisionAsync(
        HttpClient client,
        Guid id,
        string outcome,
        CancellationToken ct
    ) =>
        PostDecisionAsync(
            client,
            id,
            outcome,
            outcome == "approved" ? EffectiveDate.ToString("yyyy-MM-dd") : null,
            ct
        );

    /// <summary><c>POST /work-items/{id}/decision</c> with the effective date as sent.</summary>
    public static Task<HttpResponseMessage> PostDecisionAsync(
        HttpClient client,
        Guid id,
        string outcome,
        string? effectiveDate,
        CancellationToken ct
    ) => client.PostAsJsonAsync($"/work-items/{id}/decision", new { outcome, effectiveDate }, ct);

    /// <summary><c>POST /work-items/{id}/confirm-contact</c>.</summary>
    public static Task<HttpResponseMessage> PostConfirmContactAsync(HttpClient client, Guid id, CancellationToken ct) =>
        client.PostAsync($"/work-items/{id}/confirm-contact", content: null, ct);

    public OverseasSiteAppFactory(OverseasSiteApps apps, params OperatorBackendPushResult[] decisionResults)
    {
        _apps = apps;
        var results = decisionResults.Length == 0 ? [OperatorBackendPushResult.Success()] : decisionResults;
        // Every push succeeds, except that each decision push returns the next
        // of decisionResults (the last one repeats).
        PushAdapter
            .PushChangeRequestQueryRaisedAsync(
                Arg.Any<Guid>(),
                Arg.Any<Guid>(),
                Arg.Any<string>(),
                Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(OperatorBackendPushResult.Success()));
        PushAdapter
            .PushStatusChangedAsync(
                Arg.Any<OperatorBackendStatusRoute>(),
                Arg.Any<OperatorBackendPushPipeline>(),
                Arg.Any<OperatorJourneyStatusChange>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(OperatorBackendPushResult.Success()));
        PushAdapter
            .PushStatusChangedAsync(
                Arg.Is(OperatorBackendStatusRoute.ChangeRequest),
                Arg.Is(OperatorBackendPushPipeline.Decision),
                Arg.Any<OperatorJourneyStatusChange>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromResult(results[0]), results.Skip(1).Select(Task.FromResult).ToArray());
    }

    /// <summary>
    /// One status push the fake adapter received: its route, retry pipeline, transition and
    /// effective date.
    /// </summary>
    public sealed record Push(
        OperatorBackendStatusRoute Route,
        OperatorBackendPushPipeline Pipeline,
        Guid WorkItemId,
        string FromStateId,
        string ToStateId,
        string ActionId,
        DateOnly? EffectiveDate = null
    );

    /// <summary>
    /// RA-698: every query push (<c>PushChangeRequestQueryRaisedAsync</c>) the fake
    /// adapter has received: the work item id and the note.
    /// </summary>
    public IReadOnlyList<(Guid WorkItemId, string Note)> QueryPushes =>
        PushAdapter
            .ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IOperatorBackendPushAdapter.PushChangeRequestQueryRaisedAsync))
            .Select(call => ((Guid)call.GetArguments()[0]!, (string)call.GetArguments()[2]!))
            .ToList();

    /// <summary>
    /// Every status push the fake adapter has received, in order (query pushes
    /// are in <see cref="QueryPushes"/>).
    /// </summary>
    public IReadOnlyList<Push> Pushes =>
        PushAdapter
            .ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IOperatorBackendPushAdapter.PushStatusChangedAsync))
            .Select(call =>
            {
                var args = call.GetArguments();
                var change = (OperatorJourneyStatusChange)args[2]!;
                return new Push(
                    (OperatorBackendStatusRoute)args[0]!,
                    (OperatorBackendPushPipeline)args[1]!,
                    change.WorkItemId,
                    change.FromStateId,
                    change.ToStateId,
                    change.ActionId,
                    change.EffectiveDate
                );
            })
            .ToList();

    /// <summary>
    /// Waits for <paramref name="count"/> audit entries named
    /// <paramref name="action"/> on the work item: the post-commit status push
    /// runs in the background, so its audit entry lands after the response.
    /// </summary>
    public async Task<WorkItem> WaitForAuditAsync(Guid workItemId, string action, CancellationToken ct, int count = 1)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var item = await Persistence.GetByIdAsync(workItemId, ct);
            if (item!.AuditLog.Count(a => a.Action == action) >= count)
            {
                return item;
            }
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Work item {workItemId} has no {count} '{action}' audit entries.");
            }
            await Task.Delay(10, ct);
        }
    }

    /// <summary>
    /// Waits until every job queued on the background task queue so far, the post-commit status pushes among them,
    /// has run. The queue has one reader and runs its jobs in order, so a job queued now runs only after them. A push
    /// is queued inside the request that applies the transition, so after the response this waits for that push.
    /// </summary>
    public async Task DrainBackgroundQueueAsync(CancellationToken ct)
    {
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Services
            .GetRequiredService<IBackgroundTaskQueue>()
            .QueueAsync(
                (_, _) =>
                {
                    drained.TrySetResult();
                    return Task.CompletedTask;
                },
                ct
            );
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    /// <summary>
    /// Picks the app (the class's shared one for this startup shape, already
    /// started, unless the test needs its own) and puts this test's fakes in
    /// its slots. A second live view of the same shared app would take over
    /// the first's slots, so it throws instead.
    /// </summary>
    private OverseasSiteApp Attach()
    {
        OverseasSiteApp app;
        if (ConfigureTestServices is null && !OwnHost)
        {
            app = _apps.Started(Settings, captureLogs: Logs is not null);
            if (app.ActiveView is not null)
            {
                throw new InvalidOperationException(
                    "Another OverseasSiteAppFactory is still using the shared app for this startup shape: "
                        + "dispose it first, or give this one a host of its own (OwnHost)."
                );
            }
            app.ActiveView = this;
            app.InUse = true;
        }
        else
        {
            app = NewOwnHost();
        }

        app.PushAdapter.Override = PushAdapter;
        app.NumberAdapter.Override = NumberAdapter;
        app.NotifyClient.Override = NotifyClient;
        app.AccreditationSummaryAdapter.Override = AccreditationSummaryAdapter;
        app.Logs = Logs;
        app.Persistence.Override = DecoratePersistence?.Invoke(app.RealPersistence);
        return app;
    }

    private OverseasSiteApp NewOwnHost()
    {
        _ownHost = true;
        return new OverseasSiteApp(_apps.Mongo, Settings, captureLogs: Logs is not null, ConfigureTestServices);
    }

    /// <summary>
    /// A host of the test's own is stopped and its database dropped. A shared
    /// app is left to the class, which waits for the test's background jobs
    /// and restores the database.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_app is null)
        {
            return;
        }
        if (_ownHost)
        {
            await _app.DisposeAsync();
        }
        else if (ReferenceEquals(_app.ActiveView, this))
        {
            _app.ActiveView = null;
        }
    }
}
