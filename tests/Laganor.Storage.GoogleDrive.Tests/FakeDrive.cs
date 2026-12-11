using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Laganor.Storage.GoogleDrive.Tests;

internal sealed class FakeDrive : HttpMessageHandler
{
    public const string Folder = "application/vnd.google-apps.folder";
    public const string AccessToken = "fake-access-token";

    private readonly ConcurrentDictionary<string, Item> _items = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private long _clock;
    private long _ids;

    public string? DriveId { get; init; }

    public string Email { get; init; } = "owner@example.test";

    public long QuotaLimit { get; init; } = 15L * 1024 * 1024 * 1024;

    public string? RefreshToken { get; set; } = "refresh-1";

    public string? IssuedRefreshToken { get; init; } = "refresh-issued";

    public List<IReadOnlyDictionary<string, string>> TokenRequests { get; } = [];

    public int Requests;

    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    public bool ForbidPermanentDelete { get; set; }

    public bool CorruptUploads { get; set; }

    public IEnumerable<Item> Live => _items.Values.Where(i => !i.Trashed);

    public IEnumerable<Item> Trashed => _items.Values.Where(i => i.Trashed);

    public string RootId => DriveId ?? "root";

    public Item AddFolder(string name, string parent, long? created = null) => Add(name, Folder, parent, [], created);

    public Item AddFile(string name, string parent, byte[] content, long? created = null) => Add(name, "application/octet-stream", parent, content, created);

    public Item AddPermission(string id, string type)
    {
        var item = _items[id];
        item.Permissions.Add(type);
        return item;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Requests);
        if (Intercept?.Invoke(request) is { } intercepted)
        {
            return intercepted;
        }

        var uri = request.RequestUri!;
        var body = request.Content is null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        if (uri.Host == "oauth2.googleapis.com")
        {
            return Token(Encoding.UTF8.GetString(body));
        }

        if (uri.AbsolutePath.StartsWith("/upload/session/", StringComparison.Ordinal))
        {
            return Chunk(request, uri.AbsolutePath["/upload/session/".Length..], body);
        }

        if (request.Headers.Authorization?.Parameter != AccessToken)
        {
            return Error(HttpStatusCode.Unauthorized, "authError");
        }

        var query = Query(uri);
        var path = uri.AbsolutePath;
        if (path == "/upload/drive/v3/files" && request.Method == HttpMethod.Post)
        {
            var metadata = (JsonObject)JsonNode.Parse(body)!;
            var id = "session-" + Interlocked.Increment(ref _ids).ToString(CultureInfo.InvariantCulture);
            _sessions[id] = new Session(metadata["name"]!.GetValue<string>(), metadata["parents"]![0]!.GetValue<string>());
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Location = new Uri(string.Join("/", "https:", "", "www.googleapis.com", "upload", "session", id));
            return response;
        }

        if (path == "/drive/v3/about")
        {
            var usage = Live.Sum(i => (long)i.Content.Length);
            return Json(new JsonObject
            {
                ["user"] = new JsonObject { ["emailAddress"] = Email },
                ["storageQuota"] = new JsonObject { ["limit"] = QuotaLimit.ToString(CultureInfo.InvariantCulture), ["usage"] = usage.ToString(CultureInfo.InvariantCulture) },
            });
        }

        if (path.StartsWith("/drive/v3/drives/", StringComparison.Ordinal))
        {
            return path.EndsWith("/" + DriveId, StringComparison.Ordinal) ? Json(new JsonObject { ["id"] = DriveId }) : Error(HttpStatusCode.NotFound, "notFound");
        }

        if (path == "/drive/v3/files" && request.Method == HttpMethod.Get)
        {
            return List(query["q"]);
        }

        if (path == "/drive/v3/files" && request.Method == HttpMethod.Post)
        {
            var metadata = (JsonObject)JsonNode.Parse(body)!;
            var parent = metadata["parents"]![0]!.GetValue<string>();
            if (!Exists(parent))
            {
                return Error(HttpStatusCode.NotFound, "notFound");
            }

            return Json(Describe(Add(metadata["name"]!.GetValue<string>(), metadata["mimeType"]!.GetValue<string>(), parent, [], null)));
        }

        if (path.StartsWith("/drive/v3/files/", StringComparison.Ordinal))
        {
            var id = Uri.UnescapeDataString(path["/drive/v3/files/".Length..]);
            if (!_items.TryGetValue(id, out var item) || (item.Trashed && request.Method != HttpMethod.Get))
            {
                return Error(HttpStatusCode.NotFound, "notFound");
            }

            if (request.Method == HttpMethod.Delete)
            {
                if (ForbidPermanentDelete)
                {
                    return Error(HttpStatusCode.Forbidden, "insufficientFilePermissions");
                }

                _items.TryRemove(id, out _);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Patch)
            {
                item.Trashed = ((JsonObject)JsonNode.Parse(body)!)["trashed"]?.GetValue<bool>() == true;
                return Json(new JsonObject { ["id"] = id });
            }

            if (query.TryGetValue("alt", out var alt) && alt == "media")
            {
                if (item.Trashed)
                {
                    return Error(HttpStatusCode.NotFound, "notFound");
                }

                var start = request.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
                if (start >= item.Content.Length && start > 0)
                {
                    return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                }

                var response = new HttpResponseMessage(start > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(item.Content[(int)start..]),
                };
                return response;
            }

            if (query.TryGetValue("fields", out var fields) && fields.StartsWith("permissions", StringComparison.Ordinal))
            {
                return Json(new JsonObject { ["permissions"] = new JsonArray([.. item.Permissions.Select(p => (JsonNode)new JsonObject { ["type"] = p })]) });
            }

            var described = Describe(item);
            described["trashed"] = item.Trashed;
            return Json(described);
        }

        return Error(HttpStatusCode.BadRequest, "badRequest");
    }

    private static Dictionary<string, string> Query(Uri uri)
        => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "", StringComparer.Ordinal);

    private static HttpResponseMessage Json(JsonObject body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    internal static HttpResponseMessage Error(HttpStatusCode status, string reason, string message = "")
        => new(status)
        {
            Content = new StringContent(
                new JsonObject
                {
                    ["error"] = new JsonObject
                    {
                        ["code"] = (int)status,
                        ["message"] = message,
                        ["errors"] = new JsonArray(new JsonObject { ["reason"] = reason }),
                    },
                }.ToJsonString(),
                Encoding.UTF8,
                "application/json"),
        };

    private HttpResponseMessage Token(string form)
    {
        var values = form.Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')), StringComparer.Ordinal);
        lock (_gate)
        {
            TokenRequests.Add(values);
        }

        var grant = values.GetValueOrDefault("grant_type");
        if (grant == "refresh_token" && values.GetValueOrDefault("refresh_token") != RefreshToken)
        {
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") };
        }

        var answer = new JsonObject { ["access_token"] = AccessToken, ["expires_in"] = 3599 };
        if (grant == "authorization_code")
        {
            answer["refresh_token"] = IssuedRefreshToken;
        }

        return Json(answer);
    }

    private HttpResponseMessage Chunk(HttpRequestMessage request, string id, byte[] body)
    {
        if (!_sessions.TryGetValue(id, out var session))
        {
            return Error(HttpStatusCode.NotFound, "notFound");
        }

        if (request.Method == HttpMethod.Delete)
        {
            _sessions.TryRemove(id, out _);
            return new HttpResponseMessage((HttpStatusCode)499);
        }

        var range = request.Content!.Headers.GetValues("Content-Range").Single();
        var total = range[(range.LastIndexOf('/') + 1)..];
        lock (_gate)
        {
            session.Data.Write(body);
        }

        if (total == "*")
        {
            var incomplete = new HttpResponseMessage((HttpStatusCode)308);
            if (session.Data.Length > 0)
            {
                incomplete.Headers.TryAddWithoutValidation("Range", "bytes=0-" + (session.Data.Length - 1).ToString(CultureInfo.InvariantCulture));
            }

            return incomplete;
        }

        _sessions.TryRemove(id, out _);
        var content = session.Data.ToArray();
        if (!Exists(session.Parent))
        {
            return Error(HttpStatusCode.NotFound, "notFound");
        }

        var item = Add(session.Name, "application/octet-stream", session.Parent, content, null);
        var described = Describe(item);
        if (CorruptUploads)
        {
            described["sha256Checksum"] = new string('0', 64);
        }

        return Json(described);
    }

    private bool Exists(string id) => id == RootId || (_items.TryGetValue(id, out var item) && item.MimeType == Folder && !item.Trashed);

    private HttpResponseMessage List(string? q)
    {
        var terms = Terms(q ?? "");
        var matches = _items.Values.Where(i => terms.All(t => t(i))).OrderBy(i => i.Created).Select(i => (JsonNode)Describe(i)).ToList();
        return Json(new JsonObject { ["files"] = new JsonArray([.. matches]) });
    }

    private static List<Func<Item, bool>> Terms(string q)
    {
        var terms = new List<Func<Item, bool>>();
        var position = 0;
        while (position < q.Length)
        {
            if (q[position] == ' ')
            {
                position++;
                continue;
            }

            if (q.AsSpan(position).StartsWith("and "))
            {
                position += 4;
                continue;
            }

            if (q[position] == '(')
            {
                var parents = new List<string>();
                position++;
                while (q[position] != ')')
                {
                    if (q[position] == '\'')
                    {
                        parents.Add(ReadQuoted(q, ref position));
                    }
                    else
                    {
                        position++;
                    }
                }

                position++;
                terms.Add(i => i.Parents.Any(parents.Contains));
                continue;
            }

            var field = ReadWord(q, ref position);
            var op = ReadWord(q, ref position);
            if (field == "trashed")
            {
                var value = ReadWord(q, ref position) == "true";
                terms.Add(i => i.Trashed == value);
                continue;
            }

            var text = ReadQuoted(q, ref position);
            terms.Add((field, op) switch
            {
                ("name", "=") => i => i.Name == text,
                ("mimeType", "=") => i => i.MimeType == text,
                ("mimeType", "!=") => i => i.MimeType != text,
                _ => throw new InvalidOperationException("The fake drive does not understand " + field + " " + op + "."),
            });
        }

        return terms;
    }

    private static string ReadWord(string q, ref int position)
    {
        while (q[position] == ' ')
        {
            position++;
        }

        var start = position;
        while (position < q.Length && q[position] != ' ')
        {
            position++;
        }

        return q[start..position];
    }

    private static string ReadQuoted(string q, ref int position)
    {
        while (q[position] != '\'')
        {
            position++;
        }

        position++;
        var builder = new StringBuilder();
        while (q[position] != '\'')
        {
            if (q[position] == '\\')
            {
                position++;
            }

            builder.Append(q[position]);
            position++;
        }

        position++;
        return builder.ToString();
    }

    private Item Add(string name, string mime, string parent, byte[] content, long? created)
    {
        var id = "id-" + Interlocked.Increment(ref _ids).ToString(CultureInfo.InvariantCulture);
        var item = new Item(id, name, mime, [parent], content, created ?? Interlocked.Increment(ref _clock));
        _items[id] = item;
        return item;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5351", Justification = "Google Drive reports an MD5 checksum of every file; the fake reproduces it for integrity comparison, not for security.")]
    private static JsonObject Describe(Item item)
    {
        var time = DateTimeOffset.UnixEpoch.AddDays(20000).AddSeconds(item.Created).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var file = new JsonObject
        {
            ["id"] = item.Id,
            ["name"] = item.Name,
            ["mimeType"] = item.MimeType,
            ["createdTime"] = time,
            ["modifiedTime"] = time,
            ["parents"] = new JsonArray([.. item.Parents.Select(p => (JsonNode)JsonValue.Create(p))]),
        };
        if (item.MimeType != Folder)
        {
            file["size"] = item.Content.Length.ToString(CultureInfo.InvariantCulture);
            file["sha256Checksum"] = Convert.ToHexStringLower(SHA256.HashData(item.Content));
            file["md5Checksum"] = Convert.ToHexStringLower(MD5.HashData(item.Content));
        }

        return file;
    }

    internal sealed record Item(string Id, string Name, string MimeType, List<string> Parents, byte[] Content, long Created)
    {
        public bool Trashed { get; set; }

        public List<string> Permissions { get; } = [];
    }

    private sealed record Session(string Name, string Parent)
    {
        public MemoryStream Data { get; } = new();
    }
}
