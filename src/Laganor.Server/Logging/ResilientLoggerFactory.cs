using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Logging;

public sealed class ResilientLoggerFactory : ILoggerFactory
{
    private readonly LoggerFactory _inner;
    private int _disposed;

    public ResilientLoggerFactory(
        IEnumerable<ILoggerProvider> providers,
        IOptionsMonitor<LoggerFilterOptions> filterOptions,
        IOptions<LoggerFactoryOptions> options)
    {
        _inner = new LoggerFactory(providers, filterOptions, options);
    }

    public ILogger CreateLogger(string categoryName)
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return NullLogger.Instance;
        }

        try
        {
            return _inner.CreateLogger(categoryName);
        }
        catch (ObjectDisposedException)
        {
            return NullLogger.Instance;
        }
    }

    public void AddProvider(ILoggerProvider provider)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            _inner.AddProvider(provider);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _inner.Dispose();
        }
    }
}
