using System.Net;
using EprRegisterEnrolManagementBe.Integrations.OperatorBackend;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Polly;
using Polly.Timeout;

namespace EprRegisterEnrolManagementBe.Test.Integrations.OperatorBackend;

/// <summary>
/// Direct tests of the shared pipeline both operator-backend adapters build
/// on (extracted from HttpAccreditationNumberAdapter and
/// HttpOverseasSiteRecyclingOperationsAdapter once their own copies were
/// flagged as duplicated code). Both adapters' own test suites inject a
/// simplified retry-only pipeline for speed (see e.g.
/// HttpOverseasSiteRecyclingOperationsAdapterTests.FastRetryPipeline), so
/// this is the only place the real per-attempt timeout behaviour this
/// class adds is exercised.
/// RA-941: the pipeline runs on a fake clock, so each 1 s per-attempt
/// timeout passes when the test moves the clock on, not after a real second.
/// </summary>
public class OperatorBackendRetryPipelineTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _time = new();

    // Released each time the pipeline starts an attempt.
    private readonly SemaphoreSlim _attemptStarted = new(0);

    private int _attempts;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Retries_a_per_attempt_timeout_and_succeeds_once_the_call_completes_in_time()
    {
        var pipeline = Build(maxRetryAttempts: 2);

        var execution = pipeline
            .ExecuteAsync(
                async ct =>
                {
                    // First attempt sleeps past the 1s per-attempt timeout, so
                    // Polly's AddTimeout cancels it (TimeoutRejectedException,
                    // handled by ShouldHandle -> retried); the second attempt
                    // returns immediately.
                    if (StartAttempt() == 1)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(3), _time, ct);
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK);
                },
                Ct
            )
            .AsTask();

        await WaitForAttemptAsync();
        // Just short of the per-attempt timeout: the first attempt is still running.
        _time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(execution.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref _attempts));
        _time.Advance(TimeSpan.FromMilliseconds(1));
        var response = await execution.WaitAsync(s_wait, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _attempts);
    }

    [Fact]
    public async Task Exhausts_retries_and_throws_TimeoutRejectedException_when_every_attempt_times_out()
    {
        var pipeline = Build(maxRetryAttempts: 1);

        var execution = pipeline
            .ExecuteAsync(
                async ct =>
                {
                    StartAttempt();
                    await Task.Delay(TimeSpan.FromSeconds(5), _time, ct);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                },
                Ct
            )
            .AsTask();

        // Each attempt times out after 1s: the first is retried, the second is the last.
        await WaitForAttemptAsync();
        _time.Advance(TimeSpan.FromSeconds(1));
        await WaitForAttemptAsync();
        _time.Advance(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutRejectedException>(() => execution.WaitAsync(s_wait, Ct));
        Assert.Equal(2, _attempts);
    }

    private ResiliencePipeline<HttpResponseMessage> Build(int maxRetryAttempts) =>
        OperatorBackendRetryPipeline.Build(
            NullLogger.Instance,
            "Test operation",
            maxRetryAttempts,
            perAttemptTimeoutSeconds: 1,
            maxBackoff: TimeSpan.Zero,
            timeProvider: _time
        );

    private int StartAttempt()
    {
        var attempt = Interlocked.Increment(ref _attempts);
        _attemptStarted.Release();
        return attempt;
    }

    private async Task WaitForAttemptAsync() =>
        Assert.True(await _attemptStarted.WaitAsync(s_wait, Ct), "The pipeline did not start the next attempt.");
}
