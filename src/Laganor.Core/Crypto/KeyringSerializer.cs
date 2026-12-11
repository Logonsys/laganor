using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Laganor.Core.Crypto;

internal static class KeyringSerializer
{
    public const string FormatName = "laganor-keyring";
    public const int CurrentVersion = 1;
    public const string FormatProperty = "format";
    public const string VersionProperty = "version";
    public const string KeysProperty = "keys";
    public const string IdProperty = "id";
    public const string CreatedProperty = "createdUtc";
    public const string StateProperty = "state";
    public const string KeyProperty = "key";
    public const string ActiveState = "active";
    public const string RetiredState = "retired";

    private const int BytesPerEntry = 256;
    private const int EnvelopeBytes = 128;

    private static readonly string[] _documentProperties = [FormatProperty, VersionProperty, KeysProperty];
    private static readonly string[] _entryProperties = [IdProperty, CreatedProperty, StateProperty, KeyProperty];

    public static byte[] Serialize(KeyringState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var buffer = new ArrayBufferWriter<byte>(EnvelopeBytes + (BytesPerEntry * state.Entries.Count));
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString(FormatProperty, FormatName);
                writer.WriteNumber(VersionProperty, CurrentVersion);
                writer.WriteStartArray(KeysProperty);
                foreach (var entry in state.Entries)
                {
                    writer.WriteStartObject();
                    writer.WriteString(IdProperty, entry.Key.Id.ToHex());
                    writer.WriteString(CreatedProperty, entry.CreatedUtc.ToUniversalTime());
                    writer.WriteString(StateProperty, entry.State == MasterKeyState.Active ? ActiveState : RetiredState);
                    writer.WriteBase64String(KeyProperty, entry.Key.Bytes);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            buffer.Clear();
        }
    }

    public static KeyringState Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(data);
        }
        catch (JsonException ex)
        {
            throw Malformed("The stored keyring is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (!StrictJson.TryGetFirst(root, FormatProperty, out var format)
                || !StrictJson.TryGetString(format, out var formatName)
                || !string.Equals(formatName, FormatName, StringComparison.Ordinal))
            {
                throw Malformed("The stored keyring does not declare the keyring format.");
            }

            if (!StrictJson.TryGetFirst(root, VersionProperty, out var versionElement)
                || !StrictJson.TryGetInt32(versionElement, out var version))
            {
                throw Malformed("The stored keyring has no version.");
            }

            if (version != CurrentVersion)
            {
                throw new KeyringException(
                    KeyringErrors.UnsupportedVersion,
                    $"Keyring serialization version {version} is not supported.");
            }

            if (!StrictJson.TryReadObject(root, _documentProperties, out var properties)
                || properties[KeysProperty].ValueKind != JsonValueKind.Array)
            {
                throw Malformed("The stored keyring has an unexpected structure.");
            }

            var state = new KeyringState();
            try
            {
                foreach (var element in properties[KeysProperty].EnumerateArray())
                {
                    ReadEntry(element, state);
                }

                if (state.Entries.Count > 0 && state.Entries.Count(e => e.State == MasterKeyState.Active) != 1)
                {
                    throw Malformed("The stored keyring must have exactly one active key.");
                }

                return state;
            }
            catch
            {
                state.Dispose();
                throw;
            }
        }
    }

    private static void ReadEntry(JsonElement element, KeyringState state)
    {
        if (!StrictJson.TryReadObject(element, _entryProperties, out var entry)
            || !StrictJson.TryGetString(entry[IdProperty], out var idText)
            || idText.Length != KeyId.HexLength
            || !KeyId.TryParse(idText, out var id)
            || entry[CreatedProperty].ValueKind != JsonValueKind.String
            || !entry[CreatedProperty].TryGetDateTimeOffset(out var created)
            || created.Offset != TimeSpan.Zero
            || !StrictJson.TryGetString(entry[StateProperty], out var stateText)
            || entry[KeyProperty].ValueKind != JsonValueKind.String
            || !entry[KeyProperty].TryGetBytesFromBase64(out var keyBytes))
        {
            throw Malformed("A stored keyring entry is malformed.");
        }

        try
        {
            var keyState = stateText switch
            {
                ActiveState => MasterKeyState.Active,
                RetiredState => MasterKeyState.Retired,
                _ => throw Malformed("A stored keyring entry has an unknown state."),
            };

            if (keyBytes.Length != MasterKey.Size)
            {
                throw Malformed("A stored keyring entry has a key of the wrong length.");
            }

            var key = MasterKey.FromBytes(keyBytes);
            if (key.Id != id || state.Find(id) is not null)
            {
                key.Dispose();
                throw Malformed("A stored keyring entry has a mismatched or duplicate key id.");
            }

            state.Entries.Add(new KeyringEntry(key, created, keyState));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    private static KeyringException Malformed(string message, Exception? inner = null)
        => new(KeyringErrors.Malformed, message, innerException: inner);
}
