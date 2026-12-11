using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Security;
using System.Runtime.CompilerServices;
using Amazon.Runtime;

namespace Laganor.Storage.S3;

public sealed class S3ClockObserver
{
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private TimeSpan? _skew;

    public S3ClockObserver(TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    public TimeSpan? LastSkew
    {
        get
        {
            lock (_gate)
            {
                return _skew;
            }
        }
    }

    public void Observe(DateTimeOffset? serverDate)
    {
        if (serverDate is not { } date)
        {
            return;
        }

        var skew = date - _time.GetUtcNow();
        lock (_gate)
        {
            _skew = skew;
        }
    }
}

internal sealed class S3HttpClientFactory : HttpClientFactory, IDisposable
{
    private readonly bool _verifyTls;
    private readonly TimeSpan _timeout;
    private readonly S3ClockObserver _clock;
    private readonly Lazy<HttpClient> _client;

    public S3HttpClientFactory(bool verifyTls, TimeSpan timeout, S3ClockObserver clock)
    {
        _verifyTls = verifyTls;
        _timeout = timeout;
        _clock = clock;
        _client = new Lazy<HttpClient>(Build, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public override HttpClient CreateHttpClient(IClientConfig clientConfig) => _client.Value;

    public void Dispose()
    {
        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }
    }

    [SuppressMessage("Security", "CA5359:Do Not Disable Certificate Validation", Justification = "Only when the target explicitly sets verifyTls to false, which is reported as a warning diagnostic and logged.")]
    private HttpClient Build()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            AllowAutoRedirect = false,
        };
        if (!_verifyTls)
        {
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = static (_, _, _, _) => true,
            };
        }

        var client = new HttpClient(new DateObservingHandler(handler, _clock), disposeHandler: true)
        {
            Timeout = _timeout,
        };
        return client;
    }

    public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

    public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;

    public override string GetConfigUniqueString(IClientConfig clientConfig) => "laganor-s3-" + RuntimeHelpers.GetHashCode(this).ToString(CultureInfo.InvariantCulture);

    private sealed class DateObservingHandler(HttpMessageHandler inner, S3ClockObserver clock) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            clock.Observe(response.Headers.Date);
            return response;
        }
    }
}
