using System.Text.Json;
using Laganor.Core.Configuration;
using Laganor.Persistence.Json;

namespace Laganor.Persistence.Settings;

public abstract class SettingsSection
{
    private protected SettingsSection(string name, int schemaVersion)
    {
        Name = name;
        SchemaVersion = schemaVersion;
    }

    public string Name { get; }

    public int SchemaVersion { get; }

    public abstract Type ValueType { get; }

    internal abstract object DefaultValue();

    internal abstract object ReadDocument(string json, int schemaVersion);

    internal abstract string WriteDocument(object value);

    internal abstract object From(LaganorOptions options);

    internal abstract void ApplyTo(LaganorOptions options, object value);

    internal abstract IReadOnlyList<ValidationError> Validate(object value);
}

public sealed class SettingsSection<T> : SettingsSection
    where T : class, new()
{
    private readonly Func<LaganorOptions, T> _get;
    private readonly Action<LaganorOptions, T> _set;
    private readonly Func<T, IReadOnlyList<ValidationError>> _validate;

    internal SettingsSection(
        string name,
        int schemaVersion,
        Func<LaganorOptions, T> get,
        Action<LaganorOptions, T> set,
        Func<T, IReadOnlyList<ValidationError>> validate)
        : base(name, schemaVersion)
    {
        _get = get;
        _set = set;
        _validate = validate;
    }

    public override Type ValueType => typeof(T);

    public T Clone(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return PersistenceJson.Deserialize<T>(PersistenceJson.Serialize(value));
    }

    public IReadOnlyList<ValidationError> ValidateValue(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return _validate(value);
    }

    internal T Read(string json, int schemaVersion)
    {
        if (schemaVersion != SchemaVersion)
        {
            throw new PersistenceException(
                PersistenceErrors.SettingsSchemaUnsupported,
                $"The settings section '{Name}' is stored with schema version {schemaVersion}; this version of Laganor reads only version {SchemaVersion}.");
        }

        try
        {
            return PersistenceJson.Deserialize<T>(json);
        }
        catch (JsonException ex)
        {
            throw new PersistenceException(
                PersistenceErrors.SettingsDocumentInvalid,
                $"The stored settings section '{Name}' is not a valid document.",
                ex);
        }
    }

    internal override object DefaultValue() => new T();

    internal override object ReadDocument(string json, int schemaVersion) => Read(json, schemaVersion);

    internal override string WriteDocument(object value) => PersistenceJson.Serialize((T)value);

    internal override object From(LaganorOptions options) => _get(options);

    internal override void ApplyTo(LaganorOptions options, object value) => _set(options, (T)value);

    internal override IReadOnlyList<ValidationError> Validate(object value) => _validate((T)value);
}

public sealed record VersionedValue<T>(T Value, long Version, DateTimeOffset? UpdatedUtc);
