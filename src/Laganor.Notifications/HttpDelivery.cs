using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using Laganor.Core;
using Laganor.Core.Notifications;

namespace Laganor.Notifications;

public sealed class HttpDelivery : IDisposable
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    public const int MaxAddressLength = 2048;

    private readonly HttpClient _client;

    public HttpDelivery()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false,
        };
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout };
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Laganor", ProductVersion()));
    }

    internal bool AllowLoopbackHttp { get; set; }

    public static NotificationDiagnostic? ValidateAddress(string field, string? value, bool allowHttp)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new NotificationDiagnostic(NotificationErrors.SettingRequired, field);
        }

        if (value.Length > MaxAddressLength
            || !Uri.TryCreate(value, UriKind.Absolute, out var address)
            || address.Scheme is not ("https" or "http")
            || !string.IsNullOrEmpty(address.UserInfo))
        {
            return new NotificationDiagnostic(NotificationErrors.SettingInvalid, field);
        }

        return address.Scheme == "http" && !allowHttp ? new NotificationDiagnostic(NotificationErrors.InsecureAddress, field) : null;
    }

    public async Task PostJsonAsync(
        string address,
        bool allowHttp,
        byte[] body,
        IReadOnlyList<KeyValuePair<string, string>> headers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(headers);
        var loopback = AllowLoopbackHttp && Uri.TryCreate(address, UriKind.Absolute, out var parsed) && parsed.IsLoopback;
        if (ValidateAddress("url", address, allowHttp || loopback) is { } problem)
        {
            throw new NotificationException(problem.Code, transient: false, "The address of the channel is not usable.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, UriKind.Absolute));
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = Encoding.UTF8.WebName };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task GetAsync(string address, bool allowHttp, CancellationToken cancellationToken)
    {
        var loopback = AllowLoopbackHttp && Uri.TryCreate(address, UriKind.Absolute, out var parsed) && parsed.IsLoopback;
        if (ValidateAddress("url", address, allowHttp || loopback) is { } problem)
        {
            throw new NotificationException(problem.Code, transient: false, "The address is not usable.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, UriKind.Absolute));
        await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NotificationException(NotificationErrors.TimedOut, transient: true, "The receiver did not answer in time.");
        }
        catch (HttpRequestException ex) when (ex.InnerException is AuthenticationException)
        {
            throw new NotificationException(NotificationErrors.TlsFailed, transient: false, "The TLS handshake with the receiver failed.", ex);
        }
        catch (HttpRequestException ex)
        {
            var socket = ex.InnerException as SocketException;
            throw new NotificationException(
                NotificationErrors.Unreachable,
                transient: true,
                socket is null ? ex.HttpRequestError.ToString() : socket.SocketErrorCode.ToString(),
                ex);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            var status = (int)response.StatusCode;
            var transient = status >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
            var code = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? NotificationErrors.AuthenticationFailed
                : NotificationErrors.Rejected;
            throw new NotificationException(code, transient, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"HTTP {status}"));
        }
    }

    public void Dispose() => _client.Dispose();

    private static string ProductVersion()
    {
        var version = ProductInfo.Version;
        var cut = version.IndexOfAny(['+', ' ']);
        return cut > 0 ? version[..cut] : version;
    }
}
