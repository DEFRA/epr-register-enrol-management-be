using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using EprRegisterEnrolManagementBe.Auth;
using EprRegisterEnrolManagementBe.Utils.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using Polly.Timeout;

namespace EprRegisterEnrolManagementBe.Integrations.OperatorBackend;

/// <summary>
/// RA-311/MBE-1 real <see cref="IOperatorBackendPushAdapter"/>.
///
/// Uses the plain <c>"DefaultClient"</c> (explicitly <c>UseProxy = false</c>,
/// see <c>Program.cs::ConfigureHttpClients</c>) — this is CDP-service-to-CDP-service
/// traffic, the mirror image of the operator backend's own
/// <c>HttpCaseWorkingApiAdapter</c>, which also skips the egress proxy for its
/// calls into this service. Signs with
/// <see cref="ClientIdAuthenticationHandler.ComputeSignature"/> — the
/// same v3 canonical-payload HMAC this service's own inbound handler
/// verifies — reused here to *produce* a signature rather than verify one,
/// exactly as the operator backend's adapter does against this service
/// today.
///
/// Posts to OBE-2's real, confirmed contract:
/// <c>POST api/v1/accreditation-applications/case-management/{workItemId}/query</c>
/// with <c>workItemId</c> in the route and <c>{ queryNote, sectionKeys }</c>
/// as the body (RA-311 fix doc, MBE-F1/F2).
///
/// RA-368: also posts generic state-transition pushes to
/// <c>POST api/v1/accreditation-applications/case-management/{workItemId}/status</c>
/// (or, RA-495, an in-year change request's
/// <c>POST api/v1/accreditation-changes/case-management/{workItemId}/status</c>)
/// via <see cref="PushStatusChangedAsync"/>, sharing the same signing,
/// retry and never-throws behaviour.
///
/// Retries transient failures (5xx / transport exceptions) up to twice with
/// jittered exponential backoff before giving up; never retries a 4xx, since
/// the most likely first-enablement failure is a systemic auth/validation
/// error that a retry would only amplify (MBE-F6).
///
/// epr-p86e / RA-410: a <see cref="OperatorBackendPushPipeline.Decision"/>
/// status push shares the same wire contract and signing but uses its own, more aggressive pipeline
/// (<see cref="BuildDecisionRetryPipeline"/>) because it is a hard pre-commit
/// gate on the re-accreditation decision rather than a best-effort push — the
/// decision is abandoned with a 500 if it cannot be delivered.
/// </summary>
internal sealed class HttpOperatorBackendPushAdapter(
    IHttpClientFactory httpClientFactory,
    IOptions<OperatorBackendApiConfig> config,
    ILogger<HttpOperatorBackendPushAdapter> logger,
    IStructuredLogger<HttpOperatorBackendPushAdapter> structuredLogger,
    ResiliencePipeline<HttpResponseMessage>? retryPipeline = null,
    ResiliencePipeline<HttpResponseMessage>? decisionRetryPipeline = null
) : IOperatorBackendPushAdapter
{
    private const string QueryRelativePathTemplate =
        "/api/v1/accreditation-applications/case-management/{0}/query";

    private const string StatusRelativePathTemplate =
        "/api/v1/accreditation-applications/case-management/{0}/status";

    // RA-495: an in-year change request's status route.
    private const string ChangeRequestStatusRelativePathTemplate =
        "/api/v1/accreditation-changes/case-management/{0}/status";

    // RA-698: an in-year change request item's query route.
    private const string ChangeRequestQueryRelativePathTemplate =
        "/api/v1/accreditation-changes/case-management/{0}/query";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // epr-p86e / RA-410: per-attempt backoff cap for the decision push, so the
    // jittered exponential delay between attempts can never exceed this — which
    // is what makes the decision push's total worst-case budget a firm number.
    private static readonly TimeSpan s_decisionMaxBackoff = TimeSpan.FromSeconds(2);

    private readonly OperatorBackendApiConfig _config = config.Value;
    private readonly ResiliencePipeline<HttpResponseMessage> _retryPipeline =
        retryPipeline ?? BuildRetryPipeline(logger, config.Value.RequestTimeoutSeconds);

    // epr-p86e / RA-410: the decision push is a hard pre-commit gate, so it gets
    // its own, more aggressive pipeline (more retries, a shorter per-attempt
    // timeout, and a capped backoff) — kept separate from the best-effort one
    // above so the non-decision pushes' behaviour is untouched.
    private readonly ResiliencePipeline<HttpResponseMessage> _decisionRetryPipeline =
        decisionRetryPipeline
        ?? BuildDecisionRetryPipeline(
            logger,
            config.Value.DecisionPushRequestTimeoutSeconds,
            config.Value.DecisionPushMaxRetryAttempts
        );

    public async Task<OperatorBackendPushResult> PushQueryRaisedAsync(
        Guid workItemId,
        Guid correlationId,
        string queryNote,
        IReadOnlyList<string> sectionKeys,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(_config.Url))
        {
            return OperatorBackendPushResult.Failure("OperatorBackendApi:Url is not configured.");
        }

        var relativePath = string.Format(
            QueryRelativePathTemplate,
            Uri.EscapeDataString(workItemId.ToString())
        );
        var endpoint = $"{_config.Url.TrimEnd('/')}{relativePath}";

        // RA-311/MBE-1: request payload metadata + correlation id, logged
        // once up front regardless of how many retry attempts follow.
        // queryNote is regulator-supplied free text and is intentionally
        // never logged — not even as a structured parameter, since Serilog
        // still writes structured parameter values into the rendered
        // message/property set. Only its length is logged as a size signal.
        // This matches the rule the paired operator-backend change applies
        // to the same field (RA-311 security note).
        logger.LogInformation(
            "Pushing query-raised for work item {WorkItemId} to {Endpoint} (correlation {CorrelationId}); sections {SectionKeys}, note length {QueryNoteLength}",
            workItemId,
            endpoint,
            correlationId,
            sectionKeys,
            queryNote.Length
        );

        var body = new QueryRaisedPushRequest(queryNote, sectionKeys);
        return await ExecutePushAsync(
            new PushTarget(workItemId, endpoint, correlationId, "query-raised"),
            body,
            _retryPipeline,
            cancellationToken
        );
    }

    public async Task<OperatorBackendPushResult> PushChangeRequestQueryRaisedAsync(
        Guid workItemId,
        Guid correlationId,
        string queryNote,
        DateTime raisedAt,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(_config.Url))
        {
            return OperatorBackendPushResult.Failure("OperatorBackendApi:Url is not configured.");
        }

        var relativePath = string.Format(
            ChangeRequestQueryRelativePathTemplate,
            Uri.EscapeDataString(workItemId.ToString())
        );
        var endpoint = $"{_config.Url.TrimEnd('/')}{relativePath}";

        // As for PushQueryRaisedAsync, the regulator-supplied note is never
        // logged; only its length.
        logger.LogInformation(
            "Pushing change-request-query-raised for work item {WorkItemId} to {Endpoint} (correlation {CorrelationId}); note length {QueryNoteLength}",
            workItemId,
            endpoint,
            correlationId,
            queryNote.Length
        );

        var body = new ChangeRequestQueryRaisedPushRequest(queryNote, raisedAt);
        return await ExecutePushAsync(
            new PushTarget(workItemId, endpoint, correlationId, "change-request-query-raised"),
            body,
            _retryPipeline,
            cancellationToken
        );
    }

    public async Task<OperatorBackendPushResult> PushStatusChangedAsync(
        OperatorBackendStatusRoute route,
        OperatorBackendPushPipeline pipeline,
        OperatorJourneyStatusChange change,
        CancellationToken cancellationToken = default
    )
    {
        if (string.IsNullOrWhiteSpace(_config.Url))
        {
            return OperatorBackendPushResult.Failure("OperatorBackendApi:Url is not configured.");
        }

        // The operation name is per route and pipeline so each push's log
        // lines stay distinguishable, as they were when each was its own method.
        (string Template, ResiliencePipeline<HttpResponseMessage> Pipeline, string OperationName)? target = (
            route,
            pipeline
        ) switch
        {
            (OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.BestEffort) => (
                StatusRelativePathTemplate,
                _retryPipeline,
                "status-changed"
            ),
            (OperatorBackendStatusRoute.AccreditationApplication, OperatorBackendPushPipeline.Decision) => (
                StatusRelativePathTemplate,
                _decisionRetryPipeline,
                "decision-status-changed"
            ),
            (OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.BestEffort) => (
                ChangeRequestStatusRelativePathTemplate,
                _retryPipeline,
                "change-request-status-changed"
            ),
            (OperatorBackendStatusRoute.ChangeRequest, OperatorBackendPushPipeline.Decision) => (
                ChangeRequestStatusRelativePathTemplate,
                _decisionRetryPipeline,
                "change-request-decision-status-changed"
            ),
            _ => null,
        };
        if (target is not (var relativePathTemplate, var resiliencePipeline, var operationName))
        {
            // Never throws, even for a route or pipeline this adapter does not know.
            return OperatorBackendPushResult.Failure($"Unknown status push route {route} / pipeline {pipeline}.");
        }

        var relativePath = string.Format(
            relativePathTemplate,
            Uri.EscapeDataString(change.WorkItemId.ToString())
        );
        var endpoint = $"{_config.Url.TrimEnd('/')}{relativePath}";

        logger.LogInformation(
            "Pushing {Operation} for work item {WorkItemId} to {Endpoint} (correlation {CorrelationId}); {FromStateId} -> {ToStateId} via {ActionId}",
            operationName,
            change.WorkItemId,
            endpoint,
            change.CorrelationId,
            change.FromStateId,
            change.ToStateId,
            change.ActionId
        );

        var body = new StatusChangedPushRequest(
            change.FromStateId,
            change.ToStateId,
            change.ToStateDisplayName,
            change.ActionId,
            change.ActionDisplayName,
            change.OccurredAt,
            change.EffectiveDate,
            change.PaymentDate,
            change.PaymentRecordedById,
            change.PaymentRecordedByName
        );
        return await ExecutePushAsync(
            new PushTarget(change.WorkItemId, endpoint, change.CorrelationId, operationName),
            body,
            resiliencePipeline,
            cancellationToken,
            readsInterimSiteNumbers: route == OperatorBackendStatusRoute.ChangeRequest
        );
    }

    /// <summary>
    /// Shared attempt/retry/response-handling shape for both push
    /// operations: rebuilds a fresh signed request per attempt, retries
    /// transient (5xx/transport) failures via <see cref="_retryPipeline"/>,
    /// and never throws its way out — a push failure must not unwind the
    /// already-persisted transition it reports on.
    /// </summary>
    private async Task<OperatorBackendPushResult> ExecutePushAsync<TBody>(
        PushTarget target,
        TBody body,
        ResiliencePipeline<HttpResponseMessage> pipeline,
        CancellationToken cancellationToken,
        bool readsInterimSiteNumbers = false
    )
    {
        var (workItemId, endpoint, correlationId, operationName) = target;
        try
        {
            var response = await pipeline.ExecuteAsync(
                async ct =>
                {
                    // Rebuilt on every attempt (retry included): the request
                    // content can only be sent once, and a fresh
                    // timestamp/nonce per attempt is correct anyway — see
                    // A4 in the RA-311 fix doc (5-minute signature window).
                    using var request = BuildRequest(endpoint, correlationId, body);
                    var client = httpClientFactory.CreateClient("DefaultClient");
                    return await client.SendAsync(request, ct);
                },
                cancellationToken
            );

            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
                structuredLogger.Log(
                    LogLevel.Error,
                    "Operator backend returned non-success status for push",
                    new Dictionary<string, object?>
                    {
                        ["http.request.endpoint"] = endpoint,
                        ["operation.name"] = operationName,
                        ["work_item.id"] = workItemId,
                        ["correlation.id"] = correlationId,
                        ["http.response.status_code"] = (int)response.StatusCode,
                        ["http.response.body"] = responseBody,
                    }
                );
                return OperatorBackendPushResult.Failure(
                    $"Operator backend returned {(int)response.StatusCode} from {endpoint}."
                );
            }

            logger.LogInformation(
                "Operator backend {Operation} push succeeded for work item {WorkItemId} (correlation {CorrelationId}); status {Status}.",
                operationName,
                workItemId,
                correlationId,
                (int)response.StatusCode
            );
            return readsInterimSiteNumbers
                ? OperatorBackendPushResult.Success(
                    await ReadInterimSiteNumbersAsync(response, workItemId, correlationId, cancellationToken)
                )
                : OperatorBackendPushResult.Success();
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to push {Operation} for work item {WorkItemId} to {Endpoint} (correlation {CorrelationId})",
                operationName,
                workItemId,
                endpoint,
                correlationId
            );
            return OperatorBackendPushResult.Failure(ex.Message);
        }
    }

    // The operator journey has already applied the push, so a body this cannot read must not turn it into a failure
    // that abandons the outcome: it is logged and read as no numbers.
    private async Task<IReadOnlyDictionary<Guid, string>> ReadInterimSiteNumbersAsync(
        HttpResponseMessage response,
        Guid workItemId,
        Guid correlationId,
        CancellationToken cancellationToken
    )
    {
        var numbers = new Dictionary<Guid, string>();
        try
        {
            using var body = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken
            );
            if (
                body.RootElement.ValueKind != JsonValueKind.Object
                || !body.RootElement.TryGetProperty("interimSiteChanges", out var changes)
                || changes.ValueKind != JsonValueKind.Array
            )
            {
                return numbers;
            }

            foreach (var change in changes.EnumerateArray())
            {
                if (
                    change.ValueKind == JsonValueKind.Object
                    && change.TryGetProperty("changeId", out var changeId)
                    && changeId.ValueKind == JsonValueKind.String
                    && changeId.TryGetGuid(out var id)
                    && change.TryGetProperty("interimSiteNumber", out var number)
                    && number.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(number.GetString())
                )
                {
                    numbers[id] = number.GetString()!;
                }
            }
        }
        catch (JsonException ex)
        {
            logger.LogWarning(
                ex,
                "Operator backend status push response for work item {WorkItemId} (correlation {CorrelationId}) is not JSON; its interim site numbers are not read.",
                workItemId,
                correlationId
            );
        }
        // A body that fails while it is read (a transport error, or a timeout, which surfaces as a
        // TaskCanceledException though the caller did not cancel) is treated the same way. Only the caller's own
        // cancellation is let through.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(
                ex,
                "Operator backend status push response for work item {WorkItemId} (correlation {CorrelationId}) could not be read; its interim site numbers are not read.",
                workItemId,
                correlationId
            );
        }

        return numbers;
    }

    /// <summary>
    /// 2 retries (3 attempts total) with jittered exponential backoff, each
    /// attempt bounded by <paramref name="requestTimeoutSeconds"/>. Retries
    /// transport exceptions, per-attempt timeouts, and 5xx responses only —
    /// never a 4xx, which on first enablement is most likely a systemic
    /// auth/contract problem (e.g. a shared-secret mismatch) that a retry
    /// would only triple the volume of, not fix.
    ///
    /// The per-attempt timeout guards against the underlying
    /// <c>HttpClient</c>'s 100s default (no timeout is configured on the
    /// "DefaultClient" registration) which, combined with up to two
    /// retries, could otherwise stall this adapter's caller — the
    /// synchronous, request-path <c>ReAccreditationQueryPushHook</c> — for
    /// several minutes if the operator backend hangs rather than
    /// responding with an error. Strategy order matters: retry is outer,
    /// timeout is inner, so the timeout applies to each attempt
    /// individually rather than to the whole retry sequence (mirrors
    /// <c>GovukNotifyClient</c>'s pipeline for the same reason).
    /// </summary>
    private static ResiliencePipeline<HttpResponseMessage> BuildRetryPipeline(
        ILogger logger,
        int requestTimeoutSeconds
    )
    {
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>().AddRetry(
            new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = 2,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(500),
                ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                    .Handle<HttpRequestException>()
                    .Handle<TaskCanceledException>()
                    .Handle<TimeoutRejectedException>()
                    .HandleResult(response => (int)response.StatusCode >= 500),
                OnRetry = args =>
                {
                    logger.LogWarning(
                        "Operator backend push attempt {Attempt} failed{StatusInfo}; retrying in {DelayMs}ms.",
                        args.AttemptNumber + 1,
                        args.Outcome.Result is { } result
                            ? $" (HTTP {(int)result.StatusCode})"
                            : string.Empty,
                        (long)args.RetryDelay.TotalMilliseconds
                    );
                    return ValueTask.CompletedTask;
                },
            }
        );

        if (requestTimeoutSeconds > 0)
        {
            builder.AddTimeout(
                new TimeoutStrategyOptions
                {
                    Timeout = TimeSpan.FromSeconds(requestTimeoutSeconds),
                    OnTimeout = args =>
                    {
                        logger.LogWarning(
                            "Operator backend push attempt timed out after {TimeoutSeconds}s.",
                            args.Timeout.TotalSeconds
                        );
                        return ValueTask.CompletedTask;
                    },
                }
            );
        }

        return builder.Build();
    }

    /// <summary>
    /// epr-p86e / RA-410: the decision push's own pipeline. Same 5xx/transport
    /// retry predicate and outer-retry/inner-timeout ordering as
    /// <see cref="BuildRetryPipeline"/>, but tuned for a hard, synchronous,
    /// request-path gate rather than a fire-and-forget best-effort push:
    /// <list type="bullet">
    ///   <item><paramref name="maxRetryAttempts"/> (default 5) instead of 2 —
    ///   worth trying harder because the decision is abandoned with a 500 if
    ///   this fails.</item>
    ///   <item>a shorter per-attempt timeout
    ///   (<paramref name="requestTimeoutSeconds"/>, default 3s).</item>
    ///   <item>a <see cref="RetryStrategyOptions{T}.MaxDelay"/> cap on the
    ///   jittered backoff so the whole worst-case budget is a firm, bounded
    ///   number the frontend can set its /decision timeout safely above.</item>
    /// </list>
    /// Worst case ≈ (maxRetryAttempts + 1) × requestTimeoutSeconds of HTTP time
    /// + maxRetryAttempts × <see cref="s_decisionMaxBackoff"/> of backoff. With
    /// the defaults: 6 × 3s + 5 × 2s = 28s. The case-management frontend's
    /// /decision request timeout MUST exceed that or a client abort mid-retry
    /// re-creates the cancellation bug (epr-p86e).
    /// </summary>
    private static ResiliencePipeline<HttpResponseMessage> BuildDecisionRetryPipeline(
        ILogger logger,
        int requestTimeoutSeconds,
        int maxRetryAttempts
    )
    {
        var builder = new ResiliencePipelineBuilder<HttpResponseMessage>().AddRetry(
            new RetryStrategyOptions<HttpResponseMessage>
            {
                MaxRetryAttempts = maxRetryAttempts,
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                Delay = TimeSpan.FromMilliseconds(250),
                // Caps each jittered backoff delay so the total budget stays a
                // firm number (see the worst-case sum in the summary above).
                MaxDelay = s_decisionMaxBackoff,
                ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                    .Handle<HttpRequestException>()
                    .Handle<TaskCanceledException>()
                    .Handle<TimeoutRejectedException>()
                    .HandleResult(response => (int)response.StatusCode >= 500),
                OnRetry = args =>
                {
                    logger.LogWarning(
                        "Operator backend decision push attempt {Attempt} failed{StatusInfo}; retrying in {DelayMs}ms.",
                        args.AttemptNumber + 1,
                        args.Outcome.Result is { } result
                            ? $" (HTTP {(int)result.StatusCode})"
                            : string.Empty,
                        (long)args.RetryDelay.TotalMilliseconds
                    );
                    return ValueTask.CompletedTask;
                },
            }
        );

        if (requestTimeoutSeconds > 0)
        {
            builder.AddTimeout(
                new TimeoutStrategyOptions
                {
                    Timeout = TimeSpan.FromSeconds(requestTimeoutSeconds),
                    OnTimeout = args =>
                    {
                        logger.LogWarning(
                            "Operator backend decision push attempt timed out after {TimeoutSeconds}s.",
                            args.Timeout.TotalSeconds
                        );
                        return ValueTask.CompletedTask;
                    },
                }
            );
        }

        return builder.Build();
    }

    private HttpRequestMessage BuildRequest<TBody>(string endpoint, Guid correlationId, TBody body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(body, options: JsonOptions),
        };

        request.Headers.Add("x-cdp-client-id", _config.ClientId);
        // RA-311/MBE-1 cross-repo contract: one correlation id per push,
        // generated by the caller and forwarded as a header so both
        // services' logs for this push can be joined on the same value.
        request.Headers.Add("X-Correlation-Id", correlationId.ToString());

        if (!string.IsNullOrEmpty(_config.SharedSecret))
        {
            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var signature = ClientIdAuthenticationHandler.ComputeSignature(
                _config.SharedSecret,
                new ClientIdSignaturePayload(
                    _config.ClientId,
                    UserId: null,
                    UserName: null,
                    timestamp,
                    nonce
                )
            );

            request.Headers.Add("x-cdp-auth-signature", signature);
            request.Headers.Add("x-cdp-auth-timestamp", timestamp);
            request.Headers.Add("x-cdp-auth-nonce", nonce);
        }

        return request;
    }

    private sealed record PushTarget(Guid WorkItemId, string Endpoint, Guid CorrelationId, string OperationName);

    private sealed record QueryRaisedPushRequest(
        string QueryNote,
        IReadOnlyList<string> SectionKeys
    );

    private sealed record ChangeRequestQueryRaisedPushRequest(string Note, DateTime RaisedAt);

    private sealed record StatusChangedPushRequest(
        string FromStateId,
        string ToStateId,
        string ToStateDisplayName,
        string ActionId,
        string ActionDisplayName,
        DateTime OccurredAt,
        DateOnly? EffectiveDate,
        DateOnly? PaymentDate,
        string? PaymentRecordedById,
        string? PaymentRecordedByName
    );
}
