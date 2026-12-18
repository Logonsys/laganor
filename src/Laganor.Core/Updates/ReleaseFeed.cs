using System.Security.Cryptography;
using System.Text.Json;

namespace Laganor.Core.Updates;

public sealed record ReleaseFile(string Name, string Sha256, Uri Url);

public sealed record ReleaseAnnouncement(ReleaseVersion Version, DateTimeOffset Published, bool Security, Uri Notes, IReadOnlyList<ReleaseFile> Files);

public static class ReleaseFeedErrors
{
    public const string NoKey = "updates.no-key";
    public const string SignatureInvalid = "updates.signature-invalid";
    public const string DocumentInvalid = "updates.document-invalid";
    public const string TooLarge = "updates.too-large";
}

public sealed class ReleaseFeedException : Exception
{
    public ReleaseFeedException()
    {
        Code = ReleaseFeedErrors.DocumentInvalid;
    }

    public ReleaseFeedException(string message)
        : base(message)
    {
        Code = ReleaseFeedErrors.DocumentInvalid;
    }

    public ReleaseFeedException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = ReleaseFeedErrors.DocumentInvalid;
    }

    public ReleaseFeedException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }
}

public static class ReleaseFeed
{
    public const int SchemaVersion = 1;
    public const string Product = "laganor";
    public const int MaxDocumentBytes = 64 * 1024;
    public const int MaxSignatureBytes = 512;
    public const int MaxFiles = 64;

    public static ReleaseAnnouncement Read(ReadOnlySpan<byte> document, ReadOnlySpan<byte> signature, IReadOnlyCollection<string> trustedKeys)
    {
        ArgumentNullException.ThrowIfNull(trustedKeys);
        if (document.Length > MaxDocumentBytes || signature.Length > MaxSignatureBytes)
        {
            throw new ReleaseFeedException(ReleaseFeedErrors.TooLarge, "The release announcement or its signature is larger than allowed.");
        }

        if (trustedKeys.Count == 0)
        {
            throw new ReleaseFeedException(ReleaseFeedErrors.NoKey, "This build has no key to check release announcements with.");
        }

        if (!IsSigned(document, signature, trustedKeys))
        {
            throw new ReleaseFeedException(ReleaseFeedErrors.SignatureInvalid, "The release announcement is not signed by a key this build trusts.");
        }

        return Parse(document);
    }

    private static bool IsSigned(ReadOnlySpan<byte> document, ReadOnlySpan<byte> signature, IReadOnlyCollection<string> trustedKeys)
    {
        foreach (var pem in trustedKeys)
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(pem);
            if (key.KeySize == 256 && key.VerifyData(document, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            {
                return true;
            }
        }

        return false;
    }

    private static ReleaseAnnouncement Parse(ReadOnlySpan<byte> document)
    {
        try
        {
            using var json = JsonDocument.Parse(document.ToArray(), new JsonDocumentOptions { MaxDepth = 8 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schema", out var schema) || !schema.TryGetInt32(out var schemaVersion) || schemaVersion != SchemaVersion
                || Text(root, "product") != Product)
            {
                throw Invalid("schema or product");
            }

            if (!ReleaseVersion.TryParse(Text(root, "version"), out var version))
            {
                throw Invalid("version");
            }

            if (!root.TryGetProperty("published", out var published) || !published.TryGetDateTimeOffset(out var publishedUtc))
            {
                throw Invalid("published");
            }

            if (!root.TryGetProperty("security", out var security) || security.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Invalid("security");
            }

            var notes = HttpsUri(Text(root, "notes")) ?? throw Invalid("notes");
            if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > MaxFiles)
            {
                throw Invalid("files");
            }

            var list = new List<ReleaseFile>();
            foreach (var file in files.EnumerateArray())
            {
                var name = Text(file, "name");
                var sha256 = Text(file, "sha256");
                var url = HttpsUri(Text(file, "url"));
                if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(['/', '\\']) >= 0
                    || sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigitLower) || url is null)
                {
                    throw Invalid("files");
                }

                list.Add(new ReleaseFile(name, sha256, url));
            }

            return new ReleaseAnnouncement(version, publishedUtc.ToUniversalTime(), security.GetBoolean(), notes, list);
        }
        catch (JsonException ex)
        {
            throw new ReleaseFeedException(ReleaseFeedErrors.DocumentInvalid, "The release announcement is not valid JSON.", ex);
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static Uri? HttpsUri(string? text)
        => text is { Length: <= 2048 } && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;

    private static ReleaseFeedException Invalid(string field)
        => new(ReleaseFeedErrors.DocumentInvalid, $"The release announcement has no valid {field}.");
}
