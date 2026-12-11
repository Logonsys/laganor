using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Storage;

namespace Laganor.Storage.GoogleDrive;

internal sealed record DriveItem(string Id, string Name, bool IsFolder, long Size, DateTimeOffset Created, DateTimeOffset Modified)
{
    public string? Sha256 { get; init; }

    public string? Md5 { get; init; }

    public IReadOnlyList<string> Parents { get; init; } = [];
}

internal sealed record DriveAbout(string? Email, long? FreeBytes);

internal enum DriveOperation
{
    Read,
    Write,
    Delete,
}

internal sealed class GoogleDriveApi
{
    public const string FolderMime = "application/vnd.google-apps.folder";
    public const string FileFields = "id,name,mimeType,size,createdTime,modifiedTime,sha256Checksum,md5Checksum,parents";
    private const int MaxAttempts = 4;

    private readonly HttpClient _http;
    private readonly GoogleDriveCredentials _credentials;
    private readonly TimeProvider _time;
    private readonly string? _driveId;

    public GoogleDriveApi(HttpClient http, GoogleDriveCredentials credentials, TimeProvider time, string? driveId)
    {
        _http = http;
        _credentials = credentials;
        _time = time;
        _driveId = driveId;
    }

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public string RootId => _driveId ?? "root";

    public static string Quote(string value) => "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";

    public static string InParents(IReadOnlyList<string> parents)
        => "(" + string.Join(" or ", parents.Select(p => Quote(p) + " in parents")) + ")";

    public async IAsyncEnumerable<DriveItem> ListAsync(string query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? page = null;
        do
        {
            var parameters = new List<KeyValuePair<string, string>>
            {
                new("q", query),
                new("fields", "nextPageToken,files(" + FileFields + ")"),
                new("pageSize", "1000"),
                new("supportsAllDrives", "true"),
                new("includeItemsFromAllDrives", "true"),
            };
            if (_driveId is not null)
            {
                parameters.Add(new("corpora", "drive"));
                parameters.Add(new("driveId", _driveId));
            }
            else
            {
                parameters.Add(new("corpora", "user"));
            }

            if (page is not null)
            {
                parameters.Add(new("pageToken", page));
            }

            var body = await JsonAsync(HttpMethod.Get, GoogleEndpoints.Api + "files" + QueryString(parameters), null, DriveOperation.Read, cancellationToken).ConfigureAwait(false);
            foreach (var node in body["files"]?.AsArray() ?? [])
            {
                if (node is JsonObject file)
                {
                    yield return Item(file);
                }
            }

            page = body["nextPageToken"]?.GetValue<string>();
        }
        while (page is not null);
    }

    public async Task<DriveItem?> GetAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            var body = await JsonAsync(HttpMethod.Get, GoogleEndpoints.Api + "files/" + Uri.EscapeDataString(id) + "?supportsAllDrives=true&fields=" + FileFields + ",trashed", null, DriveOperation.Read, cancellationToken).ConfigureAwait(false);
            return body["trashed"]?.GetValue<bool>() == true ? null : Item(body);
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound)
        {
            return null;
        }
    }

    public async Task<DriveItem> CreateFolderAsync(string name, string parentId, CancellationToken cancellationToken)
    {
        var metadata = new JsonObject { ["name"] = name, ["mimeType"] = FolderMime, ["parents"] = new JsonArray(parentId) };
        var body = await JsonAsync(HttpMethod.Post, GoogleEndpoints.Api + "files?supportsAllDrives=true&fields=" + FileFields, metadata, DriveOperation.Write, cancellationToken).ConfigureAwait(false);
        return Item(body);
    }

    public async Task<Uri> StartUploadAsync(string name, string parentId, CancellationToken cancellationToken)
    {
        var metadata = new JsonObject { ["name"] = name, ["parents"] = new JsonArray(parentId), ["mimeType"] = "application/octet-stream" };
        using var response = await SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, GoogleEndpoints.Upload + "?uploadType=resumable&supportsAllDrives=true&fields=" + FileFields)
            {
                Content = JsonContent(metadata),
                Headers = { { "X-Upload-Content-Type", "application/octet-stream" } },
            },
            DriveOperation.Write,
            retry: true,
            cancellationToken).ConfigureAwait(false);
        await EnsureAsync(response, DriveOperation.Write, cancellationToken).ConfigureAwait(false);
        return response.Headers.Location
            ?? throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RequestFailed, "Google Drive did not return an upload session.");
    }

    public async Task<DriveItem?> UploadChunkAsync(Uri session, ReadOnlyMemory<byte> chunk, long offset, long? total, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ReadOnlyMemoryContent(chunk) };
            var range = chunk.Length == 0
                ? "bytes */" + (total ?? offset).ToString(CultureInfo.InvariantCulture)
                : "bytes " + offset.ToString(CultureInfo.InvariantCulture) + "-" + (offset + chunk.Length - 1).ToString(CultureInfo.InvariantCulture) + "/"
                    + (total?.ToString(CultureInfo.InvariantCulture) ?? "*");
            request.Content.Headers.TryAddWithoutValidation("Content-Range", range);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (Unreachable(ex, cancellationToken) && attempt < MaxAttempts)
            {
                await Task.Delay(Backoff(attempt), _time, cancellationToken).ConfigureAwait(false);
                if (await ReceivedAsync(session, cancellationToken).ConfigureAwait(false) is { } received && received != offset)
                {
                    throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RequestFailed, "The upload session lost its position.");
                }

                continue;
            }
            catch (Exception ex) when (Unreachable(ex, cancellationToken))
            {
                throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.Unreachable, "Google Drive cannot be reached.", ex);
            }

            using (response)
            {
                if ((int)response.StatusCode == 308)
                {
                    return null;
                }

                if (((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests) && attempt < MaxAttempts)
                {
                    await Task.Delay(Backoff(attempt), _time, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await EnsureAsync(response, DriveOperation.Write, cancellationToken).ConfigureAwait(false);
                var body = await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
                return Item(body as JsonObject ?? throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RequestFailed, "Google Drive returned no file."));
            }
        }
    }

    public async Task CancelUploadAsync(Uri session)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, session);
            using var response = await _http.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
        }
    }

    public async Task<Stream> DownloadAsync(string id, long offset, CancellationToken cancellationToken)
    {
        var response = await SendAsync(
            () =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, GoogleEndpoints.Api + "files/" + Uri.EscapeDataString(id) + "?alt=media&supportsAllDrives=true");
                if (offset > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, null);
                }

                return request;
            },
            DriveOperation.Read,
            retry: true,
            cancellationToken,
            HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            response.Dispose();
            return new MemoryStream([], writable: false);
        }

        try
        {
            await EnsureAsync(response, DriveOperation.Read, cancellationToken).ConfigureAwait(false);
            if (offset > 0 && response.StatusCode != HttpStatusCode.PartialContent)
            {
                throw new StorageException(StorageErrorKind.Permanent, StorageErrorCodes.RangeNotSupported, "Google Drive ignored the requested range.");
            }

            return new ResponseStream(response, await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task<bool> DeleteAsync(string id, GoogleDriveDeleteMode mode, CancellationToken cancellationToken)
    {
        try
        {
            if (mode == GoogleDriveDeleteMode.Trash)
            {
                await JsonAsync(HttpMethod.Patch, GoogleEndpoints.Api + "files/" + Uri.EscapeDataString(id) + "?supportsAllDrives=true&fields=id", new JsonObject { ["trashed"] = true }, DriveOperation.Delete, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var response = await SendAsync(
                    () => new HttpRequestMessage(HttpMethod.Delete, GoogleEndpoints.Api + "files/" + Uri.EscapeDataString(id) + "?supportsAllDrives=true"),
                    DriveOperation.Delete,
                    retry: true,
                    cancellationToken).ConfigureAwait(false);
                await EnsureAsync(response, DriveOperation.Delete, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound)
        {
            return false;
        }
    }

    public async Task<DriveAbout> AboutAsync(CancellationToken cancellationToken)
    {
        var body = await JsonAsync(HttpMethod.Get, GoogleEndpoints.Api + "about?fields=user(emailAddress),storageQuota(limit,usage)", null, DriveOperation.Read, cancellationToken).ConfigureAwait(false);
        var email = body["user"]?["emailAddress"]?.GetValue<string>();
        long? free = null;
        if (_driveId is null
            && long.TryParse(body["storageQuota"]?["limit"]?.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
            && long.TryParse(body["storageQuota"]?["usage"]?.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture, out var usage))
        {
            free = Math.Max(0, limit - usage);
        }

        return new DriveAbout(email, free);
    }

    public async Task RequireDriveAsync(CancellationToken cancellationToken)
    {
        if (_driveId is null)
        {
            return;
        }

        try
        {
            await JsonAsync(HttpMethod.Get, GoogleEndpoints.Api + "drives/" + Uri.EscapeDataString(_driveId) + "?fields=id", null, DriveOperation.Read, cancellationToken).ConfigureAwait(false);
        }
        catch (StorageException ex) when (ex.Kind == StorageErrorKind.NotFound)
        {
            throw new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.SharedDriveNotFound, "The shared drive does not exist or the service account is not a member of it.", ex);
        }
    }

    public async Task<IReadOnlyList<string>> PermissionTypesAsync(string id, CancellationToken cancellationToken)
    {
        var body = await JsonAsync(HttpMethod.Get, GoogleEndpoints.Api + "files/" + Uri.EscapeDataString(id) + "?supportsAllDrives=true&fields=permissions(type)", null, DriveOperation.Read, cancellationToken).ConfigureAwait(false);
        return [.. (body["permissions"]?.AsArray() ?? []).Select(p => p?["type"]?.GetValue<string>() ?? "").Where(t => t.Length > 0)];
    }

    internal static StorageException MapError(HttpStatusCode status, string? reason, DriveOperation operation, string message)
    {
        var code = (int)status;
        if (code == 404)
        {
            return new StorageException(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, "Google Drive does not have the item.");
        }

        if (code == 401)
        {
            return new StorageException(StorageErrorKind.Authentication, GoogleDriveCodes.NotAuthorized, "Google Drive does not accept the access token.");
        }

        return reason switch
        {
            "storageQuotaExceeded" or "quotaExceeded" when message.Contains("Service Accounts", StringComparison.OrdinalIgnoreCase)
                => new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.ServiceAccountNoQuota, "A service account has no storage of its own; use a shared drive."),
            "storageQuotaExceeded" or "teamDriveFileLimitExceeded" or "numChildrenInNonRootLimitExceeded"
                => new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.QuotaExceeded, "The Google Drive storage is full."),
            "uploadLimitExceeded" or "dailyLimitExceeded" or "userDailyUploadLimitExceeded"
                => new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.DailyUploadLimit, "The daily Google Drive upload limit is reached."),
            "userRateLimitExceeded" or "rateLimitExceeded" or "sharingRateLimitExceeded" or "backendError" or "internalError"
                => new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RateLimited, "Google Drive asked to slow down."),
            "insufficientFilePermissions" or "insufficientPermissions" or "cannotDeletePermission" or "teamDrivesFolderMoveInNotSupported" or "forbidden" when operation == DriveOperation.Delete
                => new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.CannotDelete, "The account may not delete files here."),
            "insufficientFilePermissions" or "insufficientPermissions" or "appNotAuthorizedToFile" or "forbidden" or "domainPolicy"
                => new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.AccessDenied, "The account may not use this Google Drive location."),
            "accessNotConfigured" or "SERVICE_DISABLED"
                => new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.AccessDenied, "The Google Drive API is not enabled for the Google Cloud project."),
            _ when code == 429 || code >= 500
                => new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RateLimited, $"Google Drive answered {code}."),
            _ when code == 403 && operation == DriveOperation.Delete
                => new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.CannotDelete, "The account may not delete files here."),
            _ when code == 403
                => new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.AccessDenied, "The account may not use this Google Drive location."),
            _ => new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.RequestFailed, $"Google Drive answered {code}."),
        };
    }

    private static DriveItem Item(JsonObject file)
    {
        long.TryParse(file["size"]?.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture, out var size);
        return new DriveItem(
            file["id"]?.GetValue<string>() ?? throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RequestFailed, "Google Drive returned a file without an id."),
            file["name"]?.GetValue<string>() ?? "",
            file["mimeType"]?.GetValue<string>() == FolderMime,
            size,
            Time(file["createdTime"]),
            Time(file["modifiedTime"]))
        {
            Sha256 = file["sha256Checksum"]?.GetValue<string>(),
            Md5 = file["md5Checksum"]?.GetValue<string>(),
            Parents = [.. (file["parents"]?.AsArray() ?? []).Select(p => p?.GetValue<string>() ?? "")],
        };
    }

    private static DateTimeOffset Time(JsonNode? node)
        => node?.GetValue<string>() is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value.ToUniversalTime()
            : DateTimeOffset.UnixEpoch;

    private static string QueryString(IEnumerable<KeyValuePair<string, string>> parameters)
        => "?" + string.Join("&", parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

    private static StringContent JsonContent(JsonObject body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static bool Unreachable(Exception exception, CancellationToken cancellationToken)
        => exception is HttpRequestException or IOException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    private TimeSpan Backoff(int attempt) => RetryDelay * (1 << (attempt - 1));

    private async Task<long?> ReceivedAsync(Uri session, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent([]) };
            request.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes *" + "/" + "*");
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode != 308)
            {
                return null;
            }

            return response.Headers.TryGetValues("Range", out var values) && values.FirstOrDefault() is { } range
                && long.TryParse(range[(range.IndexOf('-', StringComparison.Ordinal) + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var last)
                ? last + 1
                : 0;
        }
        catch (Exception ex) when (Unreachable(ex, cancellationToken))
        {
            return null;
        }
    }

    private async Task<JsonObject> JsonAsync(HttpMethod method, string uri, JsonObject? body, DriveOperation operation, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            () => new HttpRequestMessage(method, uri) { Content = body is null ? null : JsonContent(body) },
            operation,
            retry: method == HttpMethod.Get || method == HttpMethod.Delete,
            cancellationToken).ConfigureAwait(false);
        await EnsureAsync(response, operation, cancellationToken).ConfigureAwait(false);
        var parsed = await JsonNode.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), cancellationToken: cancellationToken).ConfigureAwait(false);
        return parsed as JsonObject ?? throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.RequestFailed, "Google Drive returned an unexpected answer.");
    }

    private async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> create,
        DriveOperation operation,
        bool retry,
        CancellationToken cancellationToken,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        var refreshed = false;
        for (var attempt = 1; ; attempt++)
        {
            var token = await _credentials.AccessTokenAsync(cancellationToken).ConfigureAwait(false);
            using var request = create();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (Unreachable(ex, cancellationToken))
            {
                if (retry && attempt < MaxAttempts)
                {
                    await Task.Delay(Backoff(attempt), _time, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.Unreachable, "Google Drive cannot be reached.", ex);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                response.Dispose();
                _credentials.Invalidate();
                refreshed = true;
                continue;
            }

            if (retry && attempt < MaxAttempts && ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests || await IsRateLimitAsync(response, cancellationToken).ConfigureAwait(false)))
            {
                response.Dispose();
                await Task.Delay(Backoff(attempt), _time, cancellationToken).ConfigureAwait(false);
                continue;
            }

            return response;
        }
    }

    private static async Task<bool> IsRateLimitAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.Forbidden)
        {
            return false;
        }

        var (reason, _) = await ReasonAsync(response, cancellationToken).ConfigureAwait(false);
        return reason is "userRateLimitExceeded" or "rateLimitExceeded";
    }

    private static async Task<(string? Reason, string Message)> ReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var error = (JsonNode.Parse(text) as JsonObject)?["error"];
            var reason = error?["errors"]?.AsArray().FirstOrDefault()?["reason"]?.GetValue<string>()
                ?? error?["details"]?.AsArray().FirstOrDefault()?["reason"]?.GetValue<string>();
            return (reason, error?["message"]?.GetValue<string>() ?? "");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (null, "");
        }
    }

    private static async Task EnsureAsync(HttpResponseMessage response, DriveOperation operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var (reason, message) = await ReasonAsync(response, cancellationToken).ConfigureAwait(false);
        var mapped = MapError(response.StatusCode, reason, operation, message);
        throw new StorageException(mapped.Kind, mapped.Code, $"{mapped.Message} Google Drive answered {(int)response.StatusCode} ({reason ?? "no reason"}).");
    }

    private sealed class ResponseStream : Stream
    {
        private readonly HttpResponseMessage _response;
        private readonly Stream _inner;

        public ResponseStream(HttpResponseMessage response, Stream inner)
        {
            _response = response;
            _inner = inner;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Guard(() => _inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try
            {
                return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (Unreachable(ex, cancellationToken))
            {
                throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.Unreachable, "The download from Google Drive broke off.", ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _response.Dispose();
            }

            base.Dispose(disposing);
        }

        private static int Guard(Func<int> read)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw new StorageException(StorageErrorKind.Transient, GoogleDriveCodes.Unreachable, "The download from Google Drive broke off.", ex);
            }
        }
    }
}
