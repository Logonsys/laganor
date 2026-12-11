using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Storage;

namespace Laganor.Storage.S3;

public static class S3AccessPolicy
{
    public const string NoteAttach = "s3.policy-attach";
    public const string NoteLock = "s3.policy-lock";
    public const string NoteNoBypass = "s3.policy-no-bypass";

    private static readonly JsonSerializerOptions _indented = new() { WriteIndented = true };

    public static string PartitionOf(string region)
    {
        ArgumentNullException.ThrowIfNull(region);
        if (region.StartsWith("cn-", StringComparison.Ordinal))
        {
            return "aws-cn";
        }

        return region.StartsWith("us-gov-", StringComparison.Ordinal) ? "aws-us-gov" : "aws";
    }

    public static StorageAccessPolicy Describe(S3Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var bucketArn = $"arn:{PartitionOf(settings.Region)}:s3:::{settings.Bucket}";
        var objects = bucketArn + "/" + settings.KeyPrefix + "*";
        var locked = settings.ObjectLockMode != S3ObjectLockMode.None;
        var statements = new JsonArray
        {
            Statement("LaganorListBackups", ["s3:ListBucket", "s3:ListBucketVersions"], bucketArn, settings.KeyPrefix),
            Statement("LaganorReadBucketState", ["s3:GetBucketVersioning", "s3:GetBucketObjectLockConfiguration", "s3:ListBucketMultipartUploads"], bucketArn, null),
        };
        var objectActions = new List<string>
        {
            "s3:PutObject", "s3:GetObject", "s3:GetObjectVersion", "s3:DeleteObject", "s3:DeleteObjectVersion",
            "s3:AbortMultipartUpload", "s3:ListMultipartUploadParts", "s3:GetObjectRetention", "s3:GetObjectLegalHold",
        };
        if (locked)
        {
            objectActions.Add("s3:PutObjectRetention");
        }

        statements.Add(Statement("LaganorBackupObjects", objectActions, objects, null));
        var document = new JsonObject { ["Version"] = "2012-10-17", ["Statement"] = statements };
        List<string> notes = [NoteAttach];
        if (locked)
        {
            notes.Add(NoteLock);
            notes.Add(NoteNoBypass);
        }

        return new StorageAccessPolicy("application/json", $"laganor-s3-{settings.Bucket}-policy.json", document.ToJsonString(_indented) + "\n")
        {
            Scope = objects,
            Notes = notes,
        };
    }

    private static JsonObject Statement(string sid, IEnumerable<string> actions, string resource, string? prefix)
    {
        var statement = new JsonObject
        {
            ["Sid"] = sid,
            ["Effect"] = "Allow",
            ["Action"] = new JsonArray([.. actions.Select(a => (JsonNode?)JsonValue.Create(a))]),
            ["Resource"] = resource,
        };
        if (!string.IsNullOrEmpty(prefix))
        {
            statement["Condition"] = new JsonObject
            {
                ["StringLike"] = new JsonObject { ["s3:prefix"] = new JsonArray(JsonValue.Create(prefix + "*")) },
            };
        }

        return statement;
    }
}
