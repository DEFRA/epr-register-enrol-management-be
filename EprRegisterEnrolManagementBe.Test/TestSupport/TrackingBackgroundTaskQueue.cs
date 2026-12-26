using EprRegisterEnrolManagementBe.Utils.Background;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// RA-941: wraps the app's background task queue and counts the jobs queued
/// but not yet finished, so a test class that shares one app across its tests
/// can wait at the end of each test for the jobs that test started (status
/// pushes, emails). A host per test stopped them by shutting down instead;
/// without the wait they would run into the next test.
/// </summary>
public sealed class TrackingBackgroundTaskQueue(IBackgroundTaskQueue inner) : IBackgroundTaskQueue
{
    private int _pending;

    public async Task QueueAsync(
        Func<IServiceProvider, CancellationToken, Task> workItem,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(workItem);
        Interlocked.Increment(ref _pending);
        try
        {
            await inner.QueueAsync(
                async (services, token) =>
                {
                    try
                    {
                        await workItem(services, token);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _pending);
                    }
                },
                cancellationToken
            );
        }
        catch
        {
            Interlocked.Decrement(ref _pending);
            throw;
        }
    }

    public ValueTask<Func<IServiceProvider, CancellationToken, Task>> DequeueAsync(
        CancellationToken cancellationToken
    ) => inner.DequeueAsync(cancellationToken);

    /// <summary>Waits until every queued job has finished; throws after <paramref name="timeout"/>.</summary>
    public async Task WaitForIdleAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Volatile.Read(ref _pending) > 0)
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"{Volatile.Read(ref _pending)} background job(s) still running after {timeout.TotalSeconds:0} s."
                );
            }
            await Task.Delay(10);
        }
    }
}
