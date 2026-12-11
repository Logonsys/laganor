using System.Text;
using System.Text.Json.Nodes;
using Laganor.Core.Catalog;
using Xunit;

namespace Laganor.Core.Tests.Catalog;

public sealed class ManifestSerializerTests
{
    private const string ArtifactId = "20261201T013000123Z-0a1b2c3d";
    private static readonly string _hashA = new('A', 64);
    private static readonly string _hashB = new('b', 64);

    public static BackupManifest Sample() => new()
    {
        ArtifactId = ArtifactId,
        ProductVersion = "0.1.0-alpha",
        EngineId = "sqlserver",
        SourceId = "erp",
        Unit = "Sales",
        StartedUtc = new DateTimeOffset(2026, 12, 1, 1, 30, 0, 123, TimeSpan.Zero),
        FinishedUtc = new DateTimeOffset(2026, 12, 1, 1, 34, 10, TimeSpan.Zero),
        TargetId = "nas",
        CreatedUtc = new DateTimeOffset(2026, 12, 1, 1, 35, 0, TimeSpan.Zero),
        PlaintextSize = 1000,
        PlaintextSha256 = _hashA,
        CiphertextSize = 1129,
        CiphertextSha256 = _hashB,
        DataObjectKey = $"erp/Sales/{ArtifactId}/Sales_20261201_013000Z.bak.enc",
        Encryption = new ManifestEncryption { KeyId = "0123-4567-89ab-cdef-0123-4567-89ab-cdef", ChunkSize = 4 * 1024 * 1024 },
        Parts =
        [
            new ManifestPart
            {
                Name = "Sales_20261201_013000Z.bak",
                Key = $"erp/Sales/{ArtifactId}/Sales_20261201_013000Z.bak.enc",
                PlaintextSize = 1000,
                PlaintextSha256 = _hashA,
                CiphertextSize = 1129,
                CiphertextSha256 = _hashB,
            },
        ],
        EngineMetadata = new JsonObject { ["sqlserver.compressed"] = "true" },
    };

    [Fact]
    public void AManifestRoundTripsThroughItsJsonForm()
    {
        var bytes = ManifestSerializer.Serialize(Sample());
        var parsed = ManifestSerializer.Parse(bytes);
        var json = Encoding.UTF8.GetString(bytes);

        Assert.Contains("\"manifestVersion\": 1", json, StringComparison.Ordinal);
        Assert.Contains("\"parentArtifactId\": null", json, StringComparison.Ordinal);
        Assert.Contains("\"methodId\": null", json, StringComparison.Ordinal);
        Assert.Equal(ArtifactId, parsed.ArtifactId);
        Assert.Equal(Sample().StartedUtc, parsed.StartedUtc);
        Assert.Equal("true", parsed.EngineMetadata["sqlserver.compressed"]!.GetValue<string>());
        Assert.Equal(Sample().Parts[0], parsed.Parts[0]);
        Assert.Equal(Sample().Encryption, parsed.Encryption);
        Assert.Equal(Sample().ToArtifact() with { Parts = [] }, parsed.ToArtifact() with { Parts = [] });
    }

    [Fact]
    public void UnknownFieldsAreIgnored()
    {
        var node = JsonNode.Parse(ManifestSerializer.Serialize(Sample()))!.AsObject();
        node["addedInAMinorVersion"] = new JsonObject { ["x"] = 1 };
        ((JsonObject)node["parts"]![0]!)["partExtra"] = "y";

        var parsed = ManifestSerializer.Parse(Encoding.UTF8.GetBytes(node.ToJsonString()));

        Assert.Equal(ArtifactId, parsed.ArtifactId);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void AnUnknownMajorVersionIsRefused(int version)
    {
        var node = JsonNode.Parse(ManifestSerializer.Serialize(Sample()))!.AsObject();
        node["manifestVersion"] = version;

        var ex = Assert.Throws<ManifestException>(() => ManifestSerializer.Parse(Encoding.UTF8.GetBytes(node.ToJsonString())));

        Assert.Equal(ManifestErrors.VersionUnsupported, ex.Code);
    }

    [Theory]
    [InlineData("artifactId", "not-an-id")]
    [InlineData("artifactId", null)]
    [InlineData("sourceId", "")]
    [InlineData("plaintextSize", -1)]
    [InlineData("parentArtifactId", "../x")]
    public void InvalidFieldsAreRefused(string field, object? value)
    {
        var node = JsonNode.Parse(ManifestSerializer.Serialize(Sample()))!.AsObject();
        node[field] = value switch
        {
            null => null,
            string text => JsonValue.Create(text),
            int number => JsonValue.Create(number),
            _ => throw new InvalidOperationException(),
        };

        var ex = Assert.Throws<ManifestException>(() => ManifestSerializer.Parse(Encoding.UTF8.GetBytes(node.ToJsonString())));

        Assert.Equal(ManifestErrors.Invalid, ex.Code);
    }

    [Theory]
    [InlineData("plaintextSha256", "xyz")]
    [InlineData("key", "../escape")]
    [InlineData("name", "")]
    public void InvalidPartsAreRefused(string field, string value)
    {
        var node = JsonNode.Parse(ManifestSerializer.Serialize(Sample()))!.AsObject();
        ((JsonObject)node["parts"]![0]!)[field] = value;

        Assert.Throws<ManifestException>(() => ManifestSerializer.Parse(Encoding.UTF8.GetBytes(node.ToJsonString())));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"manifestVersion\":\"1\"}")]
    [InlineData("not json")]
    public void MalformedDocumentsAreRefused(string json)
        => Assert.Equal(ManifestErrors.Invalid, Assert.Throws<ManifestException>(() => ManifestSerializer.Parse(Encoding.UTF8.GetBytes(json))).Code);

    [Fact]
    public void AnArtifactWithoutPartsIsRefused()
    {
        var node = JsonNode.Parse(ManifestSerializer.Serialize(Sample()))!.AsObject();
        node["parts"] = new JsonArray();

        Assert.Throws<ManifestException>(() => ManifestSerializer.Parse(Encoding.UTF8.GetBytes(node.ToJsonString())));
    }

    [Fact]
    public void OversizedDocumentsAreRefused()
    {
        var ex = Assert.Throws<ManifestException>(() => ManifestSerializer.Parse(new byte[BackupManifest.MaxDocumentBytes + 1]));

        Assert.Equal(ManifestErrors.TooLarge, ex.Code);
    }

    [Fact]
    public void TheDocumentedExampleParses()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Laganor.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            Assert.Skip("The repository root is not above the test assembly.");
            return;
        }

        var document = File.ReadAllText(Path.Combine(directory.FullName, "docs", "manifest-format.md")).ReplaceLineEndings("\n");
        const string fence = "```json\n";
        var start = document.IndexOf(fence, StringComparison.Ordinal) + fence.Length;
        var end = document.IndexOf("\n```", start, StringComparison.Ordinal);

        var parsed = ManifestSerializer.Parse(Encoding.UTF8.GetBytes(document[start..end]));

        Assert.True(ArtifactKeys.IsValidArtifactId(parsed.ArtifactId));
        Assert.Single(parsed.Parts);
        Assert.Equal(parsed.Parts[0].Key, parsed.DataObjectKey);
    }
}
