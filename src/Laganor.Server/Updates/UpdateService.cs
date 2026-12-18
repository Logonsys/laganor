using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Updates;
using Microsoft.Extensions.Options;

namespace Laganor.Server.Updates;

public static class UpdateStates
{
    public const string Unchecked = "unchecked";

    public const string Current = "current";

    public const string Available = "available";

    public const string Disabled = "disabled";

    public const string Unreachable = "unreachable";

    public const string Invalid = "invalid";
}

public sealed record UpdateStatus(
    string State,
    string CurrentVersion,
    string? LatestVersion,
    DateTimeOffset? Published,
    bool Security,
    string? Notes,
    DateTimeOffset? CheckedUtc,
    string? Error);

public sealed record UpdateCheckEnvironment(string CurrentVersion, IReadOnlyCollection<string> TrustedKeys)
{
    public static UpdateCheckEnvironment Default { get; } = new(ProductInfo.Version, ReleaseKeys.Trusted);
}

public interface IReleaseFeedClient
{
    Task<(byte[] Document, byte[] Signature)> DownloadAsync(Uri feed, CancellationToken cancellationToken);
}

public sealed class ReleaseFeedClient : IReleaseFeedClient
{
    public const string HttpClientName = "laganor-updates";

    private readonly IHttpClientFactory _clients;

    public ReleaseFeedClient(IHttpClientFactory clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        _clients = clients;
    }

    public async Task<(byte[] Document, byte[] Signature)> DownloadAsync(Uri feed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        var client = _clients.CreateClient(HttpClientName);
        var document = await ReadAsync(client, feed, ReleaseFeed.MaxDocumentBytes, cancellationToken).ConfigureAwait(false);
        var signature = await ReadAsync(client, UpdateOptions.SignatureOf(feed), ReleaseFeed.MaxSignatureBytes, cancellationToken).ConfigureAwait(false);
        return (document, signature);
    }

    private static async Task<byte[]> ReadAsync(HttpClient client, Uri address, int limit, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{address.Host} answered {(int)response.StatusCode}.", null, response.StatusCode);
        }

        if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps)
        {
            throw new HttpRequestException($"{address.Host} redirected to an address without TLS.");
        }

        if (response.Content.Headers.ContentLength > limit)
        {
            throw new HttpRequestException($"{address.Host} sent more than {limit} bytes.");
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[limit + 1];
            var total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > limit)
                {
                    throw new HttpRequestException($"{address.Host} sent more than {limit} bytes.");
                }
            }

            return buffer[..total];
        }
    }
}

public sealed partial class UpdateService : BackgroundService
{
    public static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(1);

    private readonly IReleaseFeedClient _client;
    private readonly IOptionsMonitor<LaganorOptions> _options;
    private readonly UpdateCheckEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly ILogger<UpdateService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UpdateStatus? _last;
    private string? _announced;

    public UpdateService(IReleaseFeedClient client, IOptionsMonitor<LaganorOptions> options, UpdateCheckEnvironment environment, TimeProvider time, ILogger<UpdateService> logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _client = client;
        _options = options;
        _environment = environment;
        _time = time;
        _logger = logger;
    }

    public UpdateStatus Cached
    {
        get
        {
            return Off(_options.CurrentValue.Updates) ?? Volatile.Read(ref _last) ?? Status(UpdateStates.Unchecked);
        }
    }

    public async Task<UpdateStatus> CheckAsync(CancellationToken cancellationToken)
    {
        var settings = _options.CurrentValue.Updates;
        if (Off(settings) is { } off)
        {
            return off;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _last) is { CheckedUtc: { } checkedUtc } last && _time.GetUtcNow() - checkedUtc < CacheDuration)
            {
                return last;
            }

            var status = await ReadAsync(settings.Feed, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _last, status);
            return status;
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wait = FirstCheck;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(wait, _time, stoppingToken).ConfigureAwait(false);
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            wait = Interval;
        }
    }

    public override void Dispose()
    {
        _gate.Dispose();
        base.Dispose();
    }

    private async Task<UpdateStatus> ReadAsync(string feed, CancellationToken cancellationToken)
    {
        if (!UpdateOptions.IsValidFeed(feed))
        {
            return Status(UpdateStates.Invalid, error: "updates.feed-invalid", checkedUtc: _time.GetUtcNow());
        }

        var address = new Uri(feed);
        byte[] document;
        byte[] signature;
        try
        {
            (document, signature) = await _client.DownloadAsync(address, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            LogUnreachable(address.Host, ex.Message);
            return Status(UpdateStates.Unreachable, error: "updates.unreachable", checkedUtc: _time.GetUtcNow());
        }

        ReleaseAnnouncement announcement;
        try
        {
            announcement = ReleaseFeed.Read(document, signature, _environment.TrustedKeys);
        }
        catch (ReleaseFeedException ex)
        {
            LogInvalid(feed, ex.Message);
            return Status(UpdateStates.Invalid, error: ex.Code, checkedUtc: _time.GetUtcNow());
        }

        var newer = !ReleaseVersion.TryParse(_environment.CurrentVersion, out var current) || announcement.Version > current;
        var latest = announcement.Version.ToString();
        if (newer && !string.Equals(Interlocked.Exchange(ref _announced, latest), latest, StringComparison.Ordinal))
        {
            LogAvailable(latest, _environment.CurrentVersion, announcement.Security, announcement.Notes);
        }

        return new UpdateStatus(
            newer ? UpdateStates.Available : UpdateStates.Current,
            _environment.CurrentVersion,
            latest,
            announcement.Published,
            newer && announcement.Security,
            announcement.Notes.ToString(),
            _time.GetUtcNow(),
            null);
    }

    private UpdateStatus? Off(UpdateOptions settings)
        => !settings.Enabled ? Status(UpdateStates.Disabled)
            : _environment.TrustedKeys.Count == 0 ? Status(UpdateStates.Disabled, error: ReleaseFeedErrors.NoKey)
            : null;

    private UpdateStatus Status(string state, string? error = null, DateTimeOffset? checkedUtc = null)
        => new(state, _environment.CurrentVersion, null, null, false, null, checkedUtc, error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Laganor {Latest} is out; this is {Current}. Security fixes: {Security}. Release notes: {Notes}")]
    private partial void LogAvailable(string latest, string current, bool security, Uri notes);

    [LoggerMessage(Level = LogLevel.Information, Message = "The check for new versions could not reach {Host}: {Reason}")]
    private partial void LogUnreachable(string host, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The release announcement at {Feed} was refused: {Reason}")]
    private partial void LogInvalid(string feed, string reason);
}
