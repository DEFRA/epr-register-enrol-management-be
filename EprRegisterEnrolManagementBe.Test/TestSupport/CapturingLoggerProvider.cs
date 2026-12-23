using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace EprRegisterEnrolManagementBe.Test.TestSupport;

/// <summary>
/// <see cref="ILoggerProvider"/> that records every log event from every
/// category, for integration tests that boot the whole app and need to assert
/// what a handler or hook logged. Thread-safe: requests and background hooks
/// log concurrently.
/// </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<CapturedLog> _records = new();

    public IReadOnlyCollection<CapturedLog> Records => _records;

    /// <summary>
    /// Forgets every record so far, for a test class that shares one app
    /// across its tests (RA-941).
    /// </summary>
    public void Clear() => _records.Clear();

    /// <summary>
    /// Throws, listing them, if anything was logged at Error or above: a shared
    /// app checks its startup once with this, then clears (RA-941).
    /// </summary>
    public void ThrowIfAnyErrors(string what)
    {
        var errors = _records.Where(r => r.Level >= LogLevel.Error).ToList();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                $"{what} logged {errors.Count} error(s):{Environment.NewLine}"
                    + string.Join(Environment.NewLine, errors.Select(e => $"[{e.Level}] {e.Category}: {e.Message}")));
        }
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _records);

    /// <summary>A typed logger writing into this provider.</summary>
    public ILogger<T> CreateLoggerFor<T>() =>
        new Logger<T>(LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(this)));

    public void Dispose() { }

    internal sealed record CapturedLog(
        string Category,
        LogLevel Level,
        string Message,
        IReadOnlyDictionary<string, object?> Properties);

    private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLog> records) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> kvs
                ? kvs.ToDictionary(kv => kv.Key, kv => kv.Value)
                : new Dictionary<string, object?>();
            records.Enqueue(new CapturedLog(category, logLevel, formatter(state, exception), properties));
        }
    }
}
