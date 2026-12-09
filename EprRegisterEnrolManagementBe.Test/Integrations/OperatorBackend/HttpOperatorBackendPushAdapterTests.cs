using System.Net;
using System.Net.Http;
using System.Text.Json;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using EprRegisterEnrolManagementBe.Utils.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Polly;
using Polly.Retry;

namespace EprRegisterEnrolManagementBe.Test.Integrations.OperatorBackend;

/// <summary>
/// RA-311/MBE-1: the real outbound adapter. Posts to OBE-2's real contract
/// (<c>workItemId</c> in the route, <c>{ queryNote, sectionKeys }</c> in the
/// body), signs with the shared v3 HMAC canonical payload when a secret is
/// configured, retries transient (5xx / transport) failures only, and never
/// throws its way out of <see cref="IOperatorBackendPushAdapter.PushQueryRaisedAsync"/>.
///
/// All tests inject a zero-delay retry pipeline so retry-path tests run at
/// unit-test speed rather than exercising the production pipeline's real
/// (jittered exponential) backoff.
/// </summary>
public class HttpOperatorBackendPushAdapterTests
{
    private const string BaseUrl = "https://operator-backend.example.test";

    private static readonly string[] s_sectionKeys = ["business-plan", "prn-tonnage"];

    private static (HttpOperatorBackendPushAdapter Adapter, FakeHttpMessageHandler Handler) BuildSut(
        string? sharedSecret = null, string? url = BaseUrl,
        IStructuredLogger<HttpOperatorBackendPushAdapter>? structuredLogger = null,
        bool streamResponseBody = false)
    {
        var handler = new FakeHttpMessageHandler();
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("DefaultClient").Returns(
            streamResponseBody ? new StreamingHttpClient(handler) : new HttpClient(handler));

        var config = Options.Create(new OperatorBackendApiConfig
        {
            Url = url ?? string.Empty,
            ClientId = "epr-register-enrol-management-be",
            SharedSecret = sharedSecret,
        });

        var adapter = new HttpOperatorBackendPushAdapter(
            httpClientFactory, config, NullLogger<HttpOperatorBackendPushAdapter>.Instance,
            structuredLogger ?? Substitute.For<IStructuredLogger<HttpOperatorBackendPushAdapter>>(),
            FastRetryPipeline(maxRetryAttempts: 2), FastRetryPipeline(maxRetryAttempts: 5));
        return (adapter, handler);
    }

    /// <summary>
    /// Same shape as the adapter's production pipelines (5xx/transport only),
    /// no delay. Used for both the best-effort pipeline (2 retries) and the
    /// decision pipeline (5 retries) so retry-path tests run at unit-test speed.
    /// </summary>
    private static ResiliencePipeline<HttpResponseMessage> FastRetryPipeline(int maxRetryAttempts) =>
        new ResiliencePipelineBuilder<HttpResponseMessage>()
            .AddRetry(new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = maxRetryAttempts,
                Delay = TimeSpan.Zero,
                ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                    .Handle<HttpRequestException>()
                    .Handle<TaskCanceledException>()
                    .HandleResult(response => (int)response.StatusCode >= 500),
            })
            .Build();

    /// <summary>
    /// Builds an adapter using the REAL production <c>BuildRetryPipeline</c>
    /// (no injected test pipeline) so its own branches — the
    /// requestTimeoutSeconds > 0 guard, the OnRetry "has a result?" ternary,
    /// and the ShouldHandle predicate for each exception type — actually get
    /// exercised. Uses a short base delay so the (real, jittered exponential)
    /// backoff doesn't slow the suite down materially.
    /// </summary>
    private static (HttpOperatorBackendPushAdapter Adapter, FakeHttpMessageHandler Handler) BuildSutWithRealPipeline(
        int requestTimeoutSeconds = 15, string? url = BaseUrl)
    {
        var handler = new FakeHttpMessageHandler();
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("DefaultClient").Returns(new HttpClient(handler));

        var config = Options.Create(new OperatorBackendApiConfig
        {
            Url = url ?? string.Empty,
            ClientId = "epr-register-enrol-management-be",
            RequestTimeoutSeconds = requestTimeoutSeconds,
        });

        // No retryPipeline argument: forces the constructor to call the
        // real, private BuildRetryPipeline.
        var adapter = new HttpOperatorBackendPushAdapter(
            httpClientFactory, config, NullLogger<HttpOperatorBackendPushAdapter>.Instance,
            Substitute.For<IStructuredLogger<HttpOperatorBackendPushAdapter>>());
        return (adapter, handler);
    }

    [Fact]
    public async Task PushChangeRequestQueryRaisedAsync_fails_fast_when_url_is_not_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(url: string.Empty);

        var result = await adapter.PushChangeRequestQueryRaisedAsync(
            Guid.NewGuid(), Guid.NewGuid(), "why", DateTime.UtcNow, ct);

        Assert.False(result.IsSuccess);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task PushChangeRequestQueryRaisedAsync_posts_note_and_raisedAt_to_the_change_request_query_route()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(sharedSecret: "secret");
        handler.Respond(HttpStatusCode.OK);
        var workItemId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var raisedAt = new DateTime(2026, 11, 25, 10, 30, 0, DateTimeKind.Utc);

        var result = await adapter.PushChangeRequestQueryRaisedAsync(workItemId, correlationId, "Confirm the address", raisedAt, ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal(
            $"{BaseUrl}/api/v1/accreditation-changes/case-management/{workItemId}/query",
            handler.LastRequest.RequestUri!.ToString());
        // Same client id, correlation id and signing as the status push route.
        Assert.Equal("epr-register-enrol-management-be", handler.LastRequest.Headers.GetValues("x-cdp-client-id").Single());
        Assert.Equal(correlationId.ToString(), handler.LastRequest.Headers.GetValues("X-Correlation-Id").Single());
        Assert.True(handler.LastRequest.Headers.Contains("x-cdp-auth-signature"));

        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.Equal("Confirm the address", body.RootElement.GetProperty("note").GetString());
        Assert.Equal(raisedAt, body.RootElement.GetProperty("raisedAt").GetDateTime().ToUniversalTime());
        // The item is one ORS: no section keys, and the work item id is in the route only.
        Assert.Equal(["note", "raisedAt"], body.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray());
    }

    [Fact]
    public async Task PushChangeRequestQueryRaisedAsync_fails_on_a_non_success_status_code_without_throwing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.Conflict);

        var result = await adapter.PushChangeRequestQueryRaisedAsync(
            Guid.NewGuid(), Guid.NewGuid(), "why", DateTime.UtcNow, ct);

        Assert.False(result.IsSuccess);
        Assert.False(result.IsSkipped);
        Assert.Contains("409", result.ErrorMessage);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_fails_fast_when_url_is_not_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(url: string.Empty);

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.False(result.IsSuccess);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_posts_to_the_corrected_case_management_query_endpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);
        var workItemId = Guid.NewGuid();

        var result = await adapter.PushQueryRaisedAsync(workItemId, Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.True(result.IsSuccess);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        // Full composed absolute URI, not just a prefix — workItemId now
        // lives in the route (MBE-F1), matching OBE-2's real contract:
        // POST api/v1/accreditation-applications/case-management/{workItemId}/query
        Assert.Equal(
            $"{BaseUrl}/api/v1/accreditation-applications/case-management/{workItemId}/query",
            handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task PushQueryRaisedAsync_sends_the_client_id_header()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);

        await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.Equal(
            "epr-register-enrol-management-be",
            handler.LastRequest!.Headers.GetValues("x-cdp-client-id").Single());
    }

    [Fact]
    public async Task PushQueryRaisedAsync_sends_the_correlation_id_header()
    {
        // RA-311/MBE-1 cross-repo contract: the correlation id generated by
        // the caller must be forwarded to the operator backend on every
        // attempt so the two services' logs can be joined on one value.
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);
        var correlationId = Guid.NewGuid();

        await adapter.PushQueryRaisedAsync(Guid.NewGuid(), correlationId, "why", s_sectionKeys, ct);

        Assert.Equal(
            correlationId.ToString(),
            handler.LastRequest!.Headers.GetValues("X-Correlation-Id").Single());
    }

    [Fact]
    public async Task PushQueryRaisedAsync_body_contains_queryNote_and_sectionKeys_but_not_workItemId()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);
        var workItemId = Guid.NewGuid();

        await adapter.PushQueryRaisedAsync(workItemId, Guid.NewGuid(), "Tonnage does not reconcile", s_sectionKeys, ct);

        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        var root = body.RootElement;

        Assert.Equal("Tonnage does not reconcile", root.GetProperty("queryNote").GetString());
        var sectionKeys = root.GetProperty("sectionKeys").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(s_sectionKeys, sectionKeys);

        // MBE-F2: workItemId moved to the URL — it must NOT reappear in the
        // body under either casing. A raw substring check would still pass
        // if the GUID leaked into an unrelated field, so check the actual
        // property set instead.
        foreach (var property in root.EnumerateObject())
        {
            Assert.NotEqual("workitemid", property.Name, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task PushQueryRaisedAsync_omits_signature_headers_when_no_secret_is_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(sharedSecret: null);
        handler.Respond(HttpStatusCode.OK);

        await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.False(handler.LastRequest!.Headers.Contains("x-cdp-auth-signature"));
        Assert.False(handler.LastRequest.Headers.Contains("x-cdp-auth-timestamp"));
        Assert.False(handler.LastRequest.Headers.Contains("x-cdp-auth-nonce"));
    }

    [Fact]
    public async Task PushQueryRaisedAsync_signs_the_request_when_a_secret_is_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(sharedSecret: "shh-its-a-secret");
        handler.Respond(HttpStatusCode.OK);

        await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.True(handler.LastRequest!.Headers.Contains("x-cdp-auth-signature"));
        Assert.True(handler.LastRequest.Headers.Contains("x-cdp-auth-timestamp"));
        Assert.True(handler.LastRequest.Headers.Contains("x-cdp-auth-nonce"));
    }

    [Fact]
    public async Task PushQueryRaisedAsync_fails_on_a_non_success_status_code()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.InternalServerError, "boom");

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.ErrorMessage);
    }

    /// <summary>
    /// RA-519-follow-up review: the non-success-status logging (shared by every
    /// public push method via ExecutePushAsync) must not leak the raw response
    /// body into the log message (CDP's OpenSearch ingestion pipeline always
    /// indexes `message` regardless of field allow-listing) — the body must only
    /// reach the structured properties dictionary under a key CDP's allow-list
    /// drops. The message stays a static string with no interpolated values at
    /// all, matching this codebase's established <see cref="IStructuredLogger{T}"/>
    /// convention (see HttpReExAccreditationClient.cs): every identifier, sensitive
    /// or not, goes in the properties dictionary, never the message.
    /// </summary>
    [Fact]
    public async Task PushQueryRaisedAsync_non_success_status_logs_the_body_only_as_a_structured_property_not_in_the_message()
    {
        var ct = TestContext.Current.CancellationToken;
        var structuredLogger = Substitute.For<IStructuredLogger<HttpOperatorBackendPushAdapter>>();
        var (adapter, handler) = BuildSut(structuredLogger: structuredLogger);
        const string sensitiveBody = "internal failure, contact ops@example.com";
        handler.Respond(HttpStatusCode.InternalServerError, sensitiveBody);
        var workItemId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();

        await adapter.PushQueryRaisedAsync(workItemId, correlationId, "why", s_sectionKeys, ct);

        structuredLogger
            .Received(1)
            .Log(
                LogLevel.Error,
                Arg.Is<string>(m =>
                    !m.Contains(sensitiveBody, StringComparison.Ordinal)
                    && !m.Contains(workItemId.ToString(), StringComparison.Ordinal)
                    && !m.Contains(correlationId.ToString(), StringComparison.Ordinal)
                ),
                Arg.Is<IReadOnlyDictionary<string, object?>>(p =>
                    (string)p["http.response.body"]! == sensitiveBody
                    && (int)p["http.response.status_code"]! == 500
                    && (Guid)p["work_item.id"]! == workItemId
                    && (Guid)p["correlation.id"]! == correlationId
                ),
                null
            );
    }

    [Fact]
    public async Task PushQueryRaisedAsync_never_throws_when_sending_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.ThrowOnSend = new HttpRequestException("connection refused");

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.False(result.IsSuccess);
        Assert.Equal("connection refused", result.ErrorMessage);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_retries_a_5xx_and_succeeds_once_the_backend_recovers()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.RespondSequence(
            (HttpStatusCode.InternalServerError, "boom"),
            (HttpStatusCode.OK, string.Empty));

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_retries_a_transport_exception_and_succeeds_once_the_backend_recovers()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.ThrowOnSendForFirstNCalls = 1;
        handler.Respond(HttpStatusCode.OK);

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_does_not_retry_a_4xx_response()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.NotFound, "not found");

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_gives_up_after_exhausting_retries_on_a_persistent_5xx()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.InternalServerError, "still down");

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(3, handler.CallCount); // 1 initial attempt + 2 retries
    }

    // ─────── real (non-test-substituted) BuildRetryPipeline branch coverage ───────
    //
    // The tests above all inject FastRetryPipeline, so the adapter's own
    // private BuildRetryPipeline (its requestTimeoutSeconds > 0 guard, its
    // OnRetry "did this attempt produce a result?" ternary, and its
    // ShouldHandle predicate per exception type) is otherwise never
    // exercised. These tests omit the retryPipeline override so the real
    // pipeline runs, at the cost of real (short) backoff delays.

    [Fact]
    public async Task PushQueryRaisedAsync_succeeds_via_the_real_pipeline_when_the_per_attempt_timeout_is_disabled()
    {
        // RequestTimeoutSeconds = 0 takes the false branch of
        // `if (requestTimeoutSeconds > 0)`, skipping AddTimeout entirely.
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSutWithRealPipeline(requestTimeoutSeconds: 0);
        handler.Respond(HttpStatusCode.OK);

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_real_pipeline_retries_a_5xx_result_and_recovers()
    {
        // Exercises OnRetry's `args.Outcome.Result is { } result` TRUE
        // branch (a result was produced, just an unacceptable one) and the
        // HandleResult(>= 500) predicate.
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSutWithRealPipeline();
        handler.RespondSequence(
            (HttpStatusCode.InternalServerError, "boom"),
            (HttpStatusCode.OK, string.Empty));

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_real_pipeline_retries_a_transport_exception_and_recovers()
    {
        // Exercises OnRetry's `args.Outcome.Result is { } result` FALSE
        // branch (attempt threw rather than returning a result) and the
        // ShouldHandle .Handle<HttpRequestException>() predicate.
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSutWithRealPipeline();
        handler.ThrowOnSendForFirstNCalls = 1;
        handler.Respond(HttpStatusCode.OK);

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_real_pipeline_retries_a_task_canceled_exception_and_recovers()
    {
        // Exercises the ShouldHandle .Handle<TaskCanceledException>()
        // predicate specifically (distinct from HttpRequestException).
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSutWithRealPipeline();
        handler.ThrowTaskCanceledForFirstNCalls = 1;
        handler.Respond(HttpStatusCode.OK);

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task PushQueryRaisedAsync_real_pipeline_exhausts_retries_when_every_attempt_times_out()
    {
        // Exercises the ShouldHandle .Handle<TimeoutRejectedException>()
        // predicate: every attempt exceeds the 1s per-attempt timeout, so
        // AddTimeout cancels it, Polly retries twice, then gives up.
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSutWithRealPipeline(requestTimeoutSeconds: 1);
        handler.DelayBeforeResponding = TimeSpan.FromSeconds(3);

        var result = await adapter.PushQueryRaisedAsync(Guid.NewGuid(), Guid.NewGuid(), "why", s_sectionKeys, ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(3, handler.CallCount); // 1 initial attempt + 2 retries, all timing out
    }

    [Fact]
    public async Task PushStatusChangedAsync_fails_fast_when_url_is_not_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(url: string.Empty);

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "submitted", "duly-made", "Duly made", "duly-make", "Mark as duly made",
                DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.Null(handler.LastRequest);
    }

    [Fact]
    public async Task PushStatusChangedAsync_posts_to_the_case_management_status_endpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);
        var workItemId = Guid.NewGuid();

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                workItemId, Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.True(result.IsSuccess);
        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal(
            $"{BaseUrl}/api/v1/accreditation-applications/case-management/{workItemId}/status",
            handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task PushStatusChangedAsync_sends_the_client_id_and_correlation_id_headers()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);
        var correlationId = Guid.NewGuid();

        await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), correlationId, "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.Equal(
            "epr-register-enrol-management-be",
            handler.LastRequest!.Headers.GetValues("x-cdp-client-id").Single());
        Assert.Equal(
            correlationId.ToString(),
            handler.LastRequest.Headers.GetValues("X-Correlation-Id").Single());
    }

    [Fact]
    public async Task PushStatusChangedAsync_body_contains_the_transition_fields_but_not_workItemId()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);
        var workItemId = Guid.NewGuid();
        var occurredAt = new DateTime(2026, 1, 15, 9, 30, 0, DateTimeKind.Utc);

        await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                workItemId, Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                occurredAt), ct);

        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        var root = body.RootElement;

        Assert.Equal("awaiting-decision", root.GetProperty("fromStateId").GetString());
        Assert.Equal("approved", root.GetProperty("toStateId").GetString());
        Assert.Equal("Granted", root.GetProperty("toStateDisplayName").GetString());
        Assert.Equal("approve", root.GetProperty("actionId").GetString());
        Assert.Equal("Approve", root.GetProperty("actionDisplayName").GetString());
        Assert.Equal(occurredAt, root.GetProperty("occurredAt").GetDateTime());

        foreach (var property in root.EnumerateObject())
        {
            Assert.NotEqual("workitemid", property.Name, StringComparer.OrdinalIgnoreCase);
        }
        Assert.False(root.TryGetProperty("effectiveDate", out _));
    }

    [Fact]
    public async Task PushStatusChangedAsync_body_carries_the_effective_date_as_a_calendar_date_when_there_is_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);

        await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.Decision,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "approved-pending-contact", "approved", "Granted",
                "confirm-contact-approved", "Confirm contact", DateTime.UtcNow, new DateOnly(2026, 3, 4)), ct);

        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.Equal("2026-03-04", body.RootElement.GetProperty("effectiveDate").GetString());
    }

    [Fact]
    public async Task PushStatusChangedAsync_signs_the_request_when_a_secret_is_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(sharedSecret: "shh-its-a-secret");
        handler.Respond(HttpStatusCode.OK);

        await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.True(handler.LastRequest!.Headers.Contains("x-cdp-auth-signature"));
        Assert.True(handler.LastRequest.Headers.Contains("x-cdp-auth-timestamp"));
        Assert.True(handler.LastRequest.Headers.Contains("x-cdp-auth-nonce"));
    }

    [Fact]
    public async Task PushStatusChangedAsync_fails_on_a_non_success_status_code()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.InternalServerError, "boom");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task PushStatusChangedAsync_never_throws_when_sending_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.ThrowOnSend = new HttpRequestException("connection refused");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.Equal("connection refused", result.ErrorMessage);
    }

    [Fact]
    public async Task PushStatusChangedAsync_retries_a_5xx_and_succeeds_once_the_backend_recovers()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.RespondSequence(
            (HttpStatusCode.InternalServerError, "boom"),
            (HttpStatusCode.OK, string.Empty));

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task PushStatusChangedAsync_does_not_retry_a_4xx_response()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.NotFound, "not found");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(1, handler.CallCount);
    }

    // --------------------------- epr-p86e / RA-410: the decision push ---------------------------

    [Fact]
    public async Task PushDecisionStatusChangedAsync_posts_to_the_case_management_status_endpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);
        var workItemId = Guid.NewGuid();

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.Decision,
            new OperatorJourneyStatusChange(
                workItemId, Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            $"{BaseUrl}/api/v1/accreditation-applications/case-management/{workItemId}/status",
            handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task PushDecisionStatusChangedAsync_retries_five_times_before_giving_up_on_a_persistent_5xx()
    {
        // The decision push is a hard gate, so it retries harder than the
        // best-effort push (5 retries vs 2). 1 initial attempt + 5 retries = 6.
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.InternalServerError, "still down");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.Decision,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "awaiting-decision", "approved", "Granted", "approve", "Approve",
                DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(6, handler.CallCount);
    }

    [Fact]
    public async Task PushDecisionStatusChangedAsync_does_not_retry_a_4xx_response()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.BadRequest, "nope");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.Decision,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "awaiting-decision", "rejected", "Refused", "reject", "Reject",
                DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(1, handler.CallCount);
    }

    // ------------------- RA-495: the change-request status route -------------------

    [Fact]
    public async Task PushChangeRequestStatusChangedAsync_posts_the_status_body_signed_to_the_change_request_status_endpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(sharedSecret: "shh-its-a-secret");
        handler.Respond(HttpStatusCode.OK);
        var workItemId = Guid.NewGuid();
        var correlationId = Guid.NewGuid();
        var occurredAt = new DateTime(2026, 11, 3, 10, 15, 0, DateTimeKind.Utc);

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                workItemId, correlationId, "submitted", "duly-made", "Duly made", "duly-make", "Mark as duly made",
                occurredAt), ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal(
            $"{BaseUrl}/api/v1/accreditation-changes/case-management/{workItemId}/status",
            handler.LastRequest.RequestUri!.ToString());
        Assert.Equal(correlationId.ToString(), handler.LastRequest.Headers.GetValues("X-Correlation-Id").Single());
        Assert.Equal(
            "epr-register-enrol-management-be",
            handler.LastRequest.Headers.GetValues("x-cdp-client-id").Single());
        Assert.True(handler.LastRequest.Headers.Contains("x-cdp-auth-signature"));

        using var body = JsonDocument.Parse(handler.LastRequestBody!);
        var root = body.RootElement;
        Assert.Equal("submitted", root.GetProperty("fromStateId").GetString());
        Assert.Equal("duly-made", root.GetProperty("toStateId").GetString());
        Assert.Equal("Duly made", root.GetProperty("toStateDisplayName").GetString());
        Assert.Equal("duly-make", root.GetProperty("actionId").GetString());
        Assert.Equal("Mark as duly made", root.GetProperty("actionDisplayName").GetString());
        Assert.Equal(occurredAt, root.GetProperty("occurredAt").GetDateTime());
        Assert.Equal(6, root.EnumerateObject().Count());
    }

    [Fact]
    public async Task PushChangeRequestStatusChangedAsync_gives_up_after_the_best_effort_retries()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.InternalServerError, "still down");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.BestEffort,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "submitted", "duly-made", "Duly made", "duly-make", "Mark as duly made",
                DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(3, handler.CallCount);
    }

    [Fact]
    public async Task PushChangeRequestDecisionStatusChangedAsync_posts_to_the_change_request_status_endpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK);
        var workItemId = Guid.NewGuid();

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.Decision,
            new OperatorJourneyStatusChange(
                workItemId, Guid.NewGuid(), "approved-pending-contact", "approved", "Granted",
                "confirm-contact-approved", "Confirm applicant contacted", DateTime.UtcNow), ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            $"{BaseUrl}/api/v1/accreditation-changes/case-management/{workItemId}/status",
            handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task PushChangeRequestDecisionStatusChangedAsync_uses_the_strict_decision_retries()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.InternalServerError, "still down");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.Decision,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "approved-pending-contact", "approved", "Granted",
                "confirm-contact-approved", "Confirm applicant contacted", DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(6, handler.CallCount);
    }

    [Fact]
    public async Task PushChangeRequestDecisionStatusChangedAsync_does_not_retry_a_4xx_response()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.Conflict, "nothing to grant");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.Decision,
            new OperatorJourneyStatusChange(
                Guid.NewGuid(), Guid.NewGuid(), "approved-pending-contact", "approved", "Granted",
                "confirm-contact-approved", "Confirm applicant contacted", DateTime.UtcNow), ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(1, handler.CallCount);
    }

    private static OperatorJourneyStatusChange Granted() =>
        new(
            Guid.NewGuid(), Guid.NewGuid(), "approved-pending-contact", "approved", "Granted",
            "confirm-contact-approved", "Confirm applicant contacted", DateTime.UtcNow);

    [Fact]
    public async Task PushChangeRequestDecisionStatusChangedAsync_reads_the_number_of_each_interim_site_the_grant_added()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        handler.Respond(
            HttpStatusCode.OK,
            $$"""
            {
              "itemId": "{{Guid.NewGuid()}}",
              "status": "Approved",
              "interimSiteChanges": [
                { "changeId": "{{first}}", "action": "add", "interimSiteId": 902599, "interimSiteNumber": "003" },
                { "changeId": "{{Guid.NewGuid()}}", "action": "change", "interimSiteId": 902511, "interimSiteNumber": null },
                { "changeId": "{{second}}", "action": "add", "interimSiteId": 902600, "interimSiteNumber": "004" },
                { "changeId": "not-a-guid", "action": "add", "interimSiteNumber": "005" }
              ]
            }
            """);

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.Decision, Granted(), ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            new Dictionary<Guid, string> { [first] = "003", [second] = "004" },
            result.InterimSiteNumbers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{ "itemId": "x", "status": "Approved" }""")]
    [InlineData("""{ "interimSiteChanges": null }""")]
    [InlineData("[]")]
    public async Task PushChangeRequestDecisionStatusChangedAsync_succeeds_with_no_numbers_when_the_answer_names_none(
        string body)
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(HttpStatusCode.OK, body);

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.Decision, Granted(), ct);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.InterimSiteNumbers);
    }

    // The operator backend has applied the push by the time its body is read, so a body that fails mid-read (a
    // transport error, or a timeout the caller did not ask for) is still a success, with no numbers.
    [Theory]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task PushChangeRequestDecisionStatusChangedAsync_succeeds_with_no_numbers_when_the_answer_cannot_be_read(
        Type exceptionType)
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut(streamResponseBody: true);
        handler.ResponseContent = () => new ThrowingContent((Exception)Activator.CreateInstance(exceptionType, "read failed")!);

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.Decision, Granted(), ct);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.InterimSiteNumbers);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task PushDecisionStatusChangedAsync_reads_no_interim_site_numbers_from_the_accreditation_application_route()
    {
        var ct = TestContext.Current.CancellationToken;
        var (adapter, handler) = BuildSut();
        handler.Respond(
            HttpStatusCode.OK,
            $$"""{ "interimSiteChanges": [ { "changeId": "{{Guid.NewGuid()}}", "interimSiteNumber": "003" } ] }""");

        var result = await adapter.PushStatusChangedAsync(
            OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.Decision, Granted(), ct);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.InterimSiteNumbers);
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastRequestBody { get; private set; }
        public Exception? ThrowOnSend { get; set; }
        public int ThrowOnSendForFirstNCalls { get; set; }
        public int ThrowTaskCanceledForFirstNCalls { get; set; }
        public int CallCount { get; private set; }
        public TimeSpan? DelayBeforeResponding { get; set; }

        private readonly Queue<(HttpStatusCode Status, string Content)> _responses = new();
        private (HttpStatusCode Status, string Content) _lastResponse = (HttpStatusCode.OK, string.Empty);

        public void Respond(HttpStatusCode statusCode, string content = "")
        {
            _lastResponse = (statusCode, content);
            _responses.Clear();
        }

        /// <summary>Dequeues one response per call; once exhausted, keeps repeating the last one.</summary>
        public void RespondSequence(params (HttpStatusCode Status, string Content)[] responses)
        {
            _responses.Clear();
            foreach (var response in responses)
            {
                _responses.Enqueue(response);
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequest = request;
            // Read the body here, before the caller's HttpClient disposes the
            // request content once SendAsync returns.
            LastRequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            if (ThrowOnSend is not null)
            {
                throw ThrowOnSend;
            }
            if (CallCount <= ThrowOnSendForFirstNCalls)
            {
                throw new HttpRequestException("connection refused");
            }
            if (CallCount <= ThrowTaskCanceledForFirstNCalls)
            {
                throw new TaskCanceledException("simulated client-side cancellation");
            }
            if (DelayBeforeResponding is { } delay)
            {
                // Respects cancellationToken so Polly's per-attempt timeout
                // strategy can actually cancel a slow attempt, letting tests
                // exercise the TimeoutRejectedException retry branch.
                await Task.Delay(delay, cancellationToken);
            }

            var (status, content) = _responses.Count > 0 ? _responses.Dequeue() : _lastResponse;
            if (_responses.Count == 0)
            {
                _lastResponse = (status, content);
            }

            return new HttpResponseMessage(status) { Content = ResponseContent?.Invoke() ?? new StringContent(content) };
        }

        /// <summary>When set, the body of every response, in place of the status's text.</summary>
        public Func<HttpContent>? ResponseContent { get; set; }
    }

    /// <summary>
    /// Hands the response over once its headers are read, leaving the body to be read from the connection. A plain
    /// <see cref="HttpClient"/> reads the whole body inside <c>SendAsync</c>, so a body that fails mid-read would fail
    /// the send rather than the adapter's own read of it.
    /// </summary>
    private sealed class StreamingHttpClient(HttpMessageHandler handler) : HttpClient(handler)
    {
        public override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>A response body whose stream throws <paramref name="failure"/> on the first read.</summary>
    private sealed class ThrowingContent(Exception failure) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            Task.FromException(failure);

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new ThrowingStream(failure));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class ThrowingStream(Exception failure) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw failure;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(failure);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(failure);

        public override void Flush()
        {
            // Read-only.
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
