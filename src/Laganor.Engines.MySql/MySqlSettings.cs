using Laganor.Core.Configuration;
using Laganor.Core.Engines;

namespace Laganor.Engines.MySql;

public enum ConnectionTransport
{
    Tcp,
    Socket,
    Pipe,
}

public enum TlsMode
{
    None,
    Preferred,
    Required,
    VerifyCa,
    VerifyFull,
}

public enum ConsistencyMode
{
    SingleTransaction,
    LockTables,
}

public enum DefinerHandling
{
    Strip,
    Keep,
}

public enum RestoredEventState
{
    Disabled,
    Keep,
}

public sealed class MySqlSettings
{
    public const string TransportKey = "Transport";
    public const string SocketPathKey = "SocketPath";
    public const string TlsModeKey = "TlsMode";
    public const string TlsCaPathKey = "TlsCaPath";
    public const string AllowPublicKeyRetrievalKey = "AllowPublicKeyRetrieval";
    public const string CommandTimeoutSecondsKey = "CommandTimeoutSeconds";
    public const string RunTimeoutMinutesKey = "RunTimeoutMinutes";
    public const string ClientToolsDirectoryKey = "ClientToolsDirectory";
    public const string ConsistencyKey = "Consistency";
    public const string RecordBinaryLogPositionKey = "RecordBinaryLogPosition";
    public const string BackupGlobalsKey = "BackupGlobals";
    public const string TrialLoadKey = "TrialLoad";
    public const string RestoreDefinersKey = "RestoreDefiners";
    public const string RestoredEventsKey = "RestoredEvents";

    public const int DefaultCommandTimeoutSeconds = 600;
    public const int DefaultRunTimeoutMinutes = 720;

    private static readonly IReadOnlyDictionary<string, ConnectionTransport> _transports = new Dictionary<string, ConnectionTransport>(StringComparer.OrdinalIgnoreCase)
    {
        ["tcp"] = ConnectionTransport.Tcp,
        ["socket"] = ConnectionTransport.Socket,
        ["pipe"] = ConnectionTransport.Pipe,
    };

    private static readonly IReadOnlyDictionary<string, TlsMode> _tlsModes = new Dictionary<string, TlsMode>(StringComparer.OrdinalIgnoreCase)
    {
        ["none"] = TlsMode.None,
        ["preferred"] = TlsMode.Preferred,
        ["required"] = TlsMode.Required,
        ["verify-ca"] = TlsMode.VerifyCa,
        ["verify-full"] = TlsMode.VerifyFull,
    };

    private static readonly IReadOnlyDictionary<string, ConsistencyMode> _consistencyModes = new Dictionary<string, ConsistencyMode>(StringComparer.OrdinalIgnoreCase)
    {
        ["single-transaction"] = ConsistencyMode.SingleTransaction,
        ["lock-tables"] = ConsistencyMode.LockTables,
    };

    private static readonly IReadOnlyDictionary<string, DefinerHandling> _definers = new Dictionary<string, DefinerHandling>(StringComparer.OrdinalIgnoreCase)
    {
        ["strip"] = DefinerHandling.Strip,
        ["keep"] = DefinerHandling.Keep,
    };

    private static readonly IReadOnlyDictionary<string, RestoredEventState> _events = new Dictionary<string, RestoredEventState>(StringComparer.OrdinalIgnoreCase)
    {
        ["disabled"] = RestoredEventState.Disabled,
        ["keep"] = RestoredEventState.Keep,
    };

    public static IReadOnlyList<SettingDescriptor> Descriptors { get; } =
    [
        new(TransportKey, SettingType.Choice) { Default = "tcp", AllowedValues = [.. _transports.Keys] },
        new(SocketPathKey, SettingType.Path),
        new(TlsModeKey, SettingType.Choice) { Default = "preferred", AllowedValues = [.. _tlsModes.Keys] },
        new(TlsCaPathKey, SettingType.Path),
        new(AllowPublicKeyRetrievalKey, SettingType.Boolean) { Default = "false" },
        new(CommandTimeoutSecondsKey, SettingType.WholeNumber) { Default = "600", Minimum = 0, Maximum = int.MaxValue },
        new(RunTimeoutMinutesKey, SettingType.WholeNumber) { Default = "720", Minimum = 0, Maximum = int.MaxValue },
        new(ClientToolsDirectoryKey, SettingType.Path),
        new(ConsistencyKey, SettingType.Choice) { Default = "single-transaction", AllowedValues = [.. _consistencyModes.Keys] },
        new(RecordBinaryLogPositionKey, SettingType.Boolean) { Default = "true" },
        new(BackupGlobalsKey, SettingType.Boolean) { Default = "false" },
        new(TrialLoadKey, SettingType.Boolean) { Default = "false" },
        new(RestoreDefinersKey, SettingType.Choice) { Default = "strip", AllowedValues = [.. _definers.Keys], RestoreOption = true },
        new(RestoredEventsKey, SettingType.Choice) { Default = "disabled", AllowedValues = [.. _events.Keys], RestoreOption = true },
    ];

    public ConnectionTransport Transport { get; set; } = ConnectionTransport.Tcp;

    public string? SocketPath { get; set; }

    public TlsMode TlsMode { get; set; } = TlsMode.Preferred;

    public string? TlsCaPath { get; set; }

    public bool AllowPublicKeyRetrieval { get; set; }

    public int CommandTimeoutSeconds { get; set; } = DefaultCommandTimeoutSeconds;

    public int RunTimeoutMinutes { get; set; } = DefaultRunTimeoutMinutes;

    public string? ClientToolsDirectory { get; set; }

    public ConsistencyMode Consistency { get; set; } = ConsistencyMode.SingleTransaction;

    public bool RecordBinaryLogPosition { get; set; } = true;

    public bool BackupGlobals { get; set; }

    public bool TrialLoad { get; set; }

    public DefinerHandling RestoreDefiners { get; set; } = DefinerHandling.Strip;

    public RestoredEventState RestoredEvents { get; set; } = RestoredEventState.Disabled;

    public TimeSpan? RunTimeout => RunTimeoutMinutes <= 0 ? null : TimeSpan.FromMinutes(RunTimeoutMinutes);

    public static MySqlSettings From(ServerProfile server)
    {
        ArgumentNullException.ThrowIfNull(server);

        var values = server.EngineSettings;
        var settings = new MySqlSettings
        {
            Transport = Choice(values, TransportKey, _transports, ConnectionTransport.Tcp),
            SocketPath = EngineSettingValues.GetString(values, SocketPathKey),
            TlsMode = Choice(values, TlsModeKey, _tlsModes, TlsMode.Preferred),
            TlsCaPath = EngineSettingValues.GetString(values, TlsCaPathKey),
            AllowPublicKeyRetrieval = EngineSettingValues.GetBoolean(values, AllowPublicKeyRetrievalKey, false),
            CommandTimeoutSeconds = EngineSettingValues.GetInt32(values, CommandTimeoutSecondsKey, DefaultCommandTimeoutSeconds, 0, 86400),
            RunTimeoutMinutes = EngineSettingValues.GetInt32(values, RunTimeoutMinutesKey, DefaultRunTimeoutMinutes, 0, 10080),
            ClientToolsDirectory = EngineSettingValues.GetString(values, ClientToolsDirectoryKey),
            Consistency = Choice(values, ConsistencyKey, _consistencyModes, ConsistencyMode.SingleTransaction),
            RecordBinaryLogPosition = EngineSettingValues.GetBoolean(values, RecordBinaryLogPositionKey, true),
            BackupGlobals = EngineSettingValues.GetBoolean(values, BackupGlobalsKey, false),
            TrialLoad = EngineSettingValues.GetBoolean(values, TrialLoadKey, false),
            RestoreDefiners = Choice(values, RestoreDefinersKey, _definers, DefinerHandling.Strip),
            RestoredEvents = Choice(values, RestoredEventsKey, _events, RestoredEventState.Disabled),
        };

        if (settings.Transport != ConnectionTransport.Tcp && settings.SocketPath is null)
        {
            throw new EngineOperationException(
                EngineErrorCodes.InvalidSetting,
                $"Engine setting '{SocketPathKey}' is required when '{TransportKey}' is '{Name(_transports, settings.Transport)}'.");
        }

        if (settings.TlsMode is TlsMode.VerifyCa or TlsMode.VerifyFull && settings.TlsCaPath is null)
        {
            throw new EngineOperationException(
                EngineErrorCodes.InvalidSetting,
                $"Engine setting '{TlsCaPathKey}' is required when '{TlsModeKey}' is '{Name(_tlsModes, settings.TlsMode)}'.");
        }

        return settings;
    }

    public Dictionary<string, string> ToDictionary()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TransportKey] = Name(_transports, Transport),
            [TlsModeKey] = Name(_tlsModes, TlsMode),
            [AllowPublicKeyRetrievalKey] = EngineSettingValues.Format(AllowPublicKeyRetrieval),
            [CommandTimeoutSecondsKey] = EngineSettingValues.Format(CommandTimeoutSeconds),
            [RunTimeoutMinutesKey] = EngineSettingValues.Format(RunTimeoutMinutes),
            [ConsistencyKey] = Name(_consistencyModes, Consistency),
            [RecordBinaryLogPositionKey] = EngineSettingValues.Format(RecordBinaryLogPosition),
            [BackupGlobalsKey] = EngineSettingValues.Format(BackupGlobals),
            [TrialLoadKey] = EngineSettingValues.Format(TrialLoad),
            [RestoreDefinersKey] = Name(_definers, RestoreDefiners),
            [RestoredEventsKey] = Name(_events, RestoredEvents),
        };

        if (SocketPath is not null)
        {
            values[SocketPathKey] = SocketPath;
        }

        if (TlsCaPath is not null)
        {
            values[TlsCaPathKey] = TlsCaPath;
        }

        if (ClientToolsDirectory is not null)
        {
            values[ClientToolsDirectoryKey] = ClientToolsDirectory;
        }

        return values;
    }

    public void ApplyTo(ServerProfile server, EngineFlavor flavor)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(flavor);
        server.Engine = flavor.EngineId;
        foreach (var (key, value) in ToDictionary())
        {
            server.EngineSettings[key] = value;
        }
    }

    public static string Name(TlsMode mode) => Name(_tlsModes, mode);

    private static T Choice<T>(IReadOnlyDictionary<string, string> values, string key, IReadOnlyDictionary<string, T> choices, T defaultValue)
        where T : struct, Enum
    {
        var raw = EngineSettingValues.GetString(values, key);
        if (raw is null)
        {
            return defaultValue;
        }

        return choices.TryGetValue(raw, out var value)
            ? value
            : throw new EngineOperationException(
                EngineErrorCodes.InvalidSetting,
                $"Engine setting '{key}' has the value '{raw}', but one of {string.Join(", ", choices.Keys)} is required.");
    }

    private static string Name<T>(IReadOnlyDictionary<string, T> choices, T value)
        where T : struct, Enum
        => choices.First(pair => EqualityComparer<T>.Default.Equals(pair.Value, value)).Key;
}
