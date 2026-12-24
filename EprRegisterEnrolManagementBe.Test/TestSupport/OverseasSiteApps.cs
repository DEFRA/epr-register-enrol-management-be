using System.Collections.Concurrent;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Notifications;
using EprRegisterEnrolManagementBe.Utils.Background;
using EprRegisterEnrolManagementBe.Utils.Mongo;
using EprRegisterEnrolManagementBe.WorkItems.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-941: the class fixture of the add-ORS and other overseas-site endpoint
/// test classes. It holds the apps their tests share, one per startup shape
/// (configuration settings, logs captured or not), each started once and
/// kept for the class, instead of a host per test. Each app's database is put
/// back before every test (<see cref="ResetAsync"/>) to what its startup left,
/// and each test's fakes go in through <see cref="ServiceSlot{T}"/>s, so a
/// test sees what a host of its own gave it. A test class takes it with
/// <c>IClassFixture&lt;OverseasSiteApps&gt;</c> and calls
/// <see cref="ResetAsync"/> / <see cref="WaitForBackgroundJobsAsync"/> from
/// its <c>IAsyncLifetime</c>. The default shape starts with the fixture; a
/// class whose tests use another shape starts it with <see cref="ForAsync"/>
/// from its <c>InitializeAsync</c>, as a test's view only looks the app up.
/// </summary>
public sealed class OverseasSiteApps(MongoIntegrationFixture mongo) : IAsyncLifetime
{
    // How long a test's background jobs may run on after the test before it fails.
    private static readonly TimeSpan s_backgroundJobTimeout = TimeSpan.FromSeconds(30);

    // One start per shape: different shapes start side by side, and a second
    // caller for a shape awaits the first one's start.
    private readonly ConcurrentDictionary<string, Lazy<Task<OverseasSiteApp>>> _apps = new(StringComparer.Ordinal);

    /// <summary>The ephemeral mongod's connection string.</summary>
    public string ConnectionString => mongo.ConnectionString;

    internal MongoIntegrationFixture Mongo => mongo;

    /// <summary>Starts the default app before the first test.</summary>
    public async ValueTask InitializeAsync() => await ForAsync(settings: null, captureLogs: false);

    /// <summary>
    /// The shared app for this startup shape, started (and its database
    /// captured) on the first call. A start that fails is not kept: its app is
    /// disposed and the next call starts the shape afresh, as a host per test
    /// used to fail each test.
    /// </summary>
    internal async Task<OverseasSiteApp> ForAsync(IReadOnlyDictionary<string, string>? settings, bool captureLogs)
    {
        var key = ShapeKey(settings, captureLogs);
        var start = _apps.GetOrAdd(
            key,
            _ => new Lazy<Task<OverseasSiteApp>>(() => Task.Run(() => StartAsync(settings, captureLogs)))
        );
        try
        {
            return await start.Value;
        }
        catch
        {
            _apps.TryRemove(KeyValuePair.Create(key, start));
            throw;
        }
    }

    /// <summary>The shared app for this startup shape, which <see cref="ForAsync"/> has started.</summary>
    internal OverseasSiteApp Started(IReadOnlyDictionary<string, string>? settings, bool captureLogs)
    {
        var key = ShapeKey(settings, captureLogs);
        if (_apps.TryGetValue(key, out var start) && start.IsValueCreated && start.Value.IsCompletedSuccessfully)
        {
            return start.Value.Result;
        }
        throw new InvalidOperationException(
            $"The shared overseas-site app for this startup shape ({key}) has not been started: "
                + "await OverseasSiteApps.ForAsync for it from the test class's InitializeAsync."
        );
    }

    /// <summary>Gives the next test the database a fresh app would.</summary>
    public async ValueTask ResetAsync()
    {
        foreach (var app in InUse())
        {
            await app.ResetAsync();
        }
    }

    /// <summary>Waits for the background jobs the last test queued, as a host shutdown used to stop them.</summary>
    public async ValueTask WaitForBackgroundJobsAsync()
    {
        foreach (var app in InUse())
        {
            await app.BackgroundJobs.WaitForIdleAsync(s_backgroundJobTimeout);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var start in _apps.Values.Where(s => s.IsValueCreated))
        {
            OverseasSiteApp app;
            try
            {
                app = await start.Value;
            }
            catch
            {
                // A failed start disposed its own app.
                continue;
            }
            await app.DisposeAsync();
        }
    }

    private async Task<OverseasSiteApp> StartAsync(IReadOnlyDictionary<string, string>? settings, bool captureLogs)
    {
        var app = new OverseasSiteApp(mongo, settings, captureLogs, configureTestServices: null);
        try
        {
            await app.StartSharedAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private List<OverseasSiteApp> InUse() =>
        _apps
            .Values.Where(s => s.IsValueCreated && s.Value.IsCompletedSuccessfully)
            .Select(s => s.Value.Result)
            .Where(a => a.InUse)
            .ToList();

    private static string ShapeKey(IReadOnlyDictionary<string, string>? settings, bool captureLogs) =>
        $"logs={captureLogs};"
        + string.Join(
            ";",
            (settings ?? new Dictionary<string, string>())
                .OrderBy(s => s.Key, StringComparer.Ordinal)
                .Select(s => $"{s.Key}={s.Value}")
        );
}

/// <summary>
/// RA-495: the app with the production modules registered, against ephemeral
/// MongoDB, for the overseas-site endpoint tests (see
/// <see cref="OverseasSiteAppFactory"/>, a test's view of it). The operator
/// backend push adapter, the accreditation number adapter, the Notify client,
/// the accreditation summary adapter and the work item persistence go through
/// slots, so each test puts in its own fakes (RA-941). Shared by a class (see
/// <see cref="OverseasSiteApps"/>), or a test's own when it needs a host of its
/// own (<see cref="OverseasSiteAppFactory.ConfigureTestServices"/>).
/// </summary>
internal sealed class OverseasSiteApp(
    MongoIntegrationFixture mongo,
    IReadOnlyDictionary<string, string>? settings,
    bool captureLogs,
    Action<IServiceCollection>? configureTestServices
) : WebApplicationFactory<Program>
{
    private readonly ServiceSlot<IBackgroundTaskQueue> _backgroundTaskQueue = new();
    private DatabaseSnapshot? _snapshot;

    /// <summary>The ephemeral database this app writes to.</summary>
    public string DatabaseName { get; } = MongoIntegrationFixture.NewDatabaseName("addors");

    /// <summary>Set once a test has used this shared app, so the next test restores it.</summary>
    public bool InUse { get; set; }

    /// <summary>The test view using this app now, if any (cleared before every test).</summary>
    public OverseasSiteAppFactory? ActiveView { get; set; }

    public bool CaptureLogs { get; } = captureLogs;

    /// <summary>Where the app's logs go while a test captures them (with <see cref="CaptureLogs"/>).</summary>
    public CapturingLoggerProvider? Logs { get; set; }

    public ServiceSlot<IWorkItemPersistence> Persistence { get; } = new();
    public ServiceSlot<IOperatorBackendPushAdapter> PushAdapter { get; } = new();
    public ServiceSlot<IAccreditationNumberAdapter> NumberAdapter { get; } = new();
    public ServiceSlot<INotifyClient> NotifyClient { get; } = new();
    public ServiceSlot<IAccreditationSummaryAdapter> AccreditationSummaryAdapter { get; } = new();

    /// <summary>The app's own background task queue, counting the jobs still to finish.</summary>
    public TrackingBackgroundTaskQueue BackgroundJobs { get; private set; } = null!;

    /// <summary>The real Mongo persistence behind <see cref="Persistence"/> (resolves it, so starts the app).</summary>
    public IWorkItemPersistence RealPersistence
    {
        get
        {
            _ = Services.GetRequiredService<IWorkItemPersistence>();
            return Persistence.Default!;
        }
    }

    /// <summary>
    /// Starts a shared app and captures what its startup left in the database.
    /// An app that captures logs fails here if its startup logged an error (a
    /// host per test used to show every test that), then forgets the startup
    /// lines, so each test sees only its own.
    /// </summary>
    public async Task StartSharedAsync()
    {
        var startupLogs = CaptureLogs ? new CapturingLoggerProvider() : null;
        Logs = startupLogs;
        // Resolving the work item engine creates the collections a submission
        // writes to and the persistence builds the production indexes, so the
        // snapshot keeps them.
        _ = Services.GetRequiredService<IWorkItemService>();
        _ = RealPersistence;
        _ = Services.GetRequiredService<IBackgroundTaskQueue>();
        _ = _backgroundTaskQueue.Default;
        _snapshot = await DatabaseSnapshot.CaptureAsync(Database);
        Logs = null;
        startupLogs?.ThrowIfAnyErrors($"The shared overseas-site app's startup ({DatabaseName})");
    }

    public async Task ResetAsync()
    {
        Logs = null;
        ActiveView = null;
        await _snapshot!.RestoreAsync();
        InUse = false;
    }

    private IMongoDatabase Database =>
        Services.GetRequiredService<IMongoDbClientFactory>().GetClient().GetDatabase(DatabaseName);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("WorkItems:SeedOnStartup", "false");
        // On, so a decision email would be sent if add-ORS registered a hook.
        builder.UseSetting("Notify:Enabled", "true");
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(key, value);
        }
        builder.ConfigureServices(services =>
        {
            services.UseEphemeralMongoPersistence(mongo, DatabaseName);
            services.AddSwappable(Persistence);
            services.AddSwappable(PushAdapter);
            services.AddSwappable(NumberAdapter);
            services.AddSwappable(NotifyClient);
            services.AddSwappable(AccreditationSummaryAdapter);
            services.AddSwappable<IBackgroundTaskQueue>(
                _backgroundTaskQueue,
                decorateDefault: queue => BackgroundJobs = new TrackingBackgroundTaskQueue(queue)
            );
            if (CaptureLogs)
            {
                // Serilog owns the factory in the real host, so replace it to capture what the app logs.
                var forwarding = new ForwardingLoggerProvider(() => Logs);
                services.RemoveAll<ILoggerFactory>();
                services.AddSingleton<ILoggerFactory>(_ =>
                    LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(forwarding))
                );
            }
            configureTestServices?.Invoke(services);
        });
    }

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, "test-client");
        client.DefaultRequestHeaders.Add("x-cdp-user-id", "alice-1");
        client.DefaultRequestHeaders.Add("x-cdp-user-name", "Alice Example");
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            using var client = new MongoClient(mongo.ConnectionString);
            await client.DropDatabaseAsync(DatabaseName);
        }
        catch
        {
            // Best-effort; the ephemeral mongod dies with the fixture.
        }
        await base.DisposeAsync();
    }

    /// <summary>Sends every log event to the provider current when it is written (none: dropped).</summary>
    private sealed class ForwardingLoggerProvider(Func<ILoggerProvider?> current) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new ForwardingLogger(categoryName, current);

        public void Dispose() { }

        private sealed class ForwardingLogger(string category, Func<ILoggerProvider?> current) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => current() is not null;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) => current()?.CreateLogger(category).Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
