using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Laganor.Core.Crypto;
using Laganor.Core.Tests.Fakes;
using Xunit;
using static Laganor.Core.Tests.Crypto.CipherTestSupport;

namespace Laganor.Core.Tests.Crypto;

public sealed class KeyringSerializationTests
{
    private const string VectorKeyBase64 = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    private const string VectorKeyIdHex = "032f97650206c1e3518d98f184f4e33d";

    private static readonly DateTimeOffset _created = new(2026, 12, 1, 8, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Version1LayoutIsStable()
    {
        using var state = new KeyringState();
        state.Add(MasterKey.FromBytes(VectorKey), _created, MasterKeyState.Active);

        var json = Encoding.UTF8.GetString(KeyringSerializer.Serialize(state));

        Assert.Equal(
            "{\"format\":\"laganor-keyring\",\"version\":1,\"keys\":[{\"id\":\"" + VectorKeyIdHex
            + "\",\"createdUtc\":\"2026-12-01T08:30:00+00:00\",\"state\":\"active\",\"key\":\"" + VectorKeyBase64 + "\"}]}",
            json);
    }

    [Fact]
    public void Version1DocumentLoads()
    {
        var json = Document(Entry(VectorKeyIdHex, "active", VectorKeyBase64));

        using var state = KeyringSerializer.Deserialize(Encoding.UTF8.GetBytes(json));

        var entry = Assert.Single(state.Entries);
        Assert.Equal(VectorKeyIdHex, entry.Key.Id.ToHex());
        Assert.Equal(MasterKeyState.Active, entry.State);
        Assert.Equal(_created, entry.CreatedUtc);
        Assert.Equal(VectorKey, entry.Key.Bytes.ToArray());
    }

    [Fact]
    public void RoundTripKeepsEveryEntry()
    {
        using var state = new KeyringState();
        state.Add(MasterKey.Generate(), _created, MasterKeyState.Active);
        state.Add(MasterKey.Generate(), _created.AddDays(1), MasterKeyState.Active);
        state.Add(MasterKey.Generate(), _created.AddDays(2), MasterKeyState.Retired);

        using var loaded = KeyringSerializer.Deserialize(KeyringSerializer.Serialize(state));

        Assert.Equal(state.Entries.Select(e => e.Info), loaded.Entries.Select(e => e.Info));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(0)]
    public void UnknownVersionIsReportedAsUnsupported(int version)
    {
        var json = $"{{\"format\":\"laganor-keyring\",\"version\":{version},\"somethingNew\":true}}";

        var ex = Assert.Throws<KeyringException>(() => KeyringSerializer.Deserialize(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(KeyringErrors.UnsupportedVersion, ex.Code);
    }

    public static TheoryData<string> MalformedDocuments => new()
    {
        "not json",
        "[]",
        "{\"format\":\"other\",\"version\":1,\"keys\":[]}",
        "{\"version\":1,\"keys\":[]}",
        "{\"format\":\"laganor-keyring\",\"keys\":[]}",
        "{\"format\":\"laganor-keyring\",\"version\":\"1\",\"keys\":[]}",
        "{\"format\":\"laganor-keyring\",\"version\":1}",
        "{\"format\":\"laganor-keyring\",\"version\":1,\"keys\":{}}",
        "{\"format\":\"laganor-keyring\",\"version\":1,\"keys\":[],\"extra\":1}",
        "{\"format\":\"laganor-keyring\",\"version\":1,\"keys\":[],\"keys\":[]}",
        Document(Entry(VectorKeyIdHex, "retired", VectorKeyBase64)),
        Document(Entry(VectorKeyIdHex, "active", VectorKeyBase64), Entry(VectorKeyIdHex, "retired", VectorKeyBase64)),
        Document(Entry(VectorKeyIdHex, "enabled", VectorKeyBase64)),
        Document(Entry("00000000000000000000000000000000", "active", VectorKeyBase64)),
        Document(Entry("032f-9765-0206-c1e3-518d-98f1-84f4-e33d", "active", VectorKeyBase64)),
        Document(Entry(VectorKeyIdHex, "active", "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHg==")),
        Document(Entry(VectorKeyIdHex, "active", "not base64!")),
        Document(Entry(VectorKeyIdHex, "active", VectorKeyBase64).Replace("+00:00", "+03:00", StringComparison.Ordinal)),
        Document(Entry(VectorKeyIdHex, "active", VectorKeyBase64).Replace("}", ",\"note\":1}", StringComparison.Ordinal)),
    };

    [Theory]
    [MemberData(nameof(MalformedDocuments))]
    public void MalformedDocumentsAreRejected(string json)
    {
        var ex = Assert.Throws<KeyringException>(() => KeyringSerializer.Deserialize(Encoding.UTF8.GetBytes(json)));

        Assert.Equal(KeyringErrors.Malformed, ex.Code);
    }

    [Fact]
    public void KeyringSurfacesStoredCorruption()
    {
        var store = new InMemorySecretStore();
        store.SetString(Keyring.SecretName, "{\"format\":\"laganor-keyring\",\"version\":9}");
        var keyring = new Keyring(store, new ManualTimeProvider(_created));

        Assert.Equal(KeyringErrors.UnsupportedVersion, Assert.Throws<KeyringException>(keyring.List).Code);
        Assert.Equal(KeyringErrors.UnsupportedVersion, Assert.Throws<KeyringException>(keyring.CreateFirstKey).Code);
    }

    [Fact]
    public void StoredDocumentIsTheDocumentedShape()
    {
        var store = new InMemorySecretStore();
        var keyring = new Keyring(store, new ManualTimeProvider(_created));
        keyring.CreateFirstKey();
        keyring.Rotate();

        var root = JsonNode.Parse(store.GetBytes(Keyring.SecretName))!.AsObject();

        Assert.Equal(["format", "version", "keys"], root.Select(p => p.Key));
        var keys = root["keys"]!.AsArray();
        Assert.Equal(2, keys.Count);
        Assert.All(keys, k => Assert.Equal(["id", "createdUtc", "state", "key"], k!.AsObject().Select(p => p.Key)));
        Assert.Equal(["retired", "active"], keys.Select(k => k!["state"]!.GetValue<string>()));
        Assert.Equal(JsonValueKind.Number, root["version"]!.GetValueKind());
    }

    private static string Entry(string id, string state, string key)
        => $"{{\"id\":\"{id}\",\"createdUtc\":\"2026-12-01T08:30:00+00:00\",\"state\":\"{state}\",\"key\":\"{key}\"}}";

    private static string Document(params string[] entries)
        => $"{{\"format\":\"laganor-keyring\",\"version\":1,\"keys\":[{string.Join(',', entries)}]}}";
}
