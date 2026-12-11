using System.Text;
using Laganor.Core.Configuration;
using Laganor.Core.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Laganor.Storage.GoogleDrive;

public sealed class GoogleDriveStorageProvider : IStorageProvider, IStorageAuthorizer, IStorageAccessPolicySource
{
    public const string ProviderKind = "google-drive";

    private static readonly HttpClient _sharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AllowAutoRedirect = false,
    })
    {
        Timeout = TimeSpan.FromMinutes(10),
    };

    private readonly TimeProvider _time;
    private readonly HttpClient _http;

    public GoogleDriveStorageProvider(TimeProvider time)
        : this(time, _sharedHttp)
    {
    }

    internal GoogleDriveStorageProvider(TimeProvider time, HttpClient http)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(http);
        _time = time;
        _http = http;
    }

    public string Kind => ProviderKind;

    public StorageCapabilities Capabilities { get; } = GoogleDriveBackupStorage.CapabilitiesFor();

    public IReadOnlyList<string> SecretNames { get; } =
        [GoogleDriveSettings.ClientSecret, GoogleDriveSettings.RefreshTokenSecret, GoogleDriveSettings.ServiceAccountKeySecret];

    public string AuthorizationSecret => GoogleDriveSettings.RefreshTokenSecret;

    internal int ChunkSize { get; init; } = GoogleDriveBackupStorage.DefaultChunkSize;

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    public IReadOnlyList<SettingDescriptor> Settings { get; } =
    [
        new(GoogleDriveSettings.AccountSetting, SettingType.Choice) { Default = "my-drive", AllowedValues = GoogleDriveSettings.AccountNames },
        new(GoogleDriveSettings.ClientIdSetting, SettingType.Text),
        new(GoogleDriveSettings.AuthorizedAccountSetting, SettingType.Text),
        new(GoogleDriveSettings.SharedDriveIdSetting, SettingType.Text),
        new(GoogleDriveSettings.FolderSetting, SettingType.Path) { Default = GoogleDriveSettings.DefaultFolder },
        new(GoogleDriveSettings.DeleteModeSetting, SettingType.Choice) { Default = "delete", AllowedValues = GoogleDriveSettings.DeleteModeNames },
    ];

    public StorageProviderDescription Description { get; } = new()
    {
        DisplayOrder = 50,
        Fields =
        [
            new StorageField(GoogleDriveSettings.AccountSetting, StorageFieldKind.Choice)
            {
                Default = "my-drive",
                Choices = GoogleDriveSettings.AccountNames,
                Monospace = false,
            },
            new StorageField(GoogleDriveSettings.ClientIdSetting, StorageFieldKind.Text) { Required = true, VisibleWhen = "account=my-drive" },
            new StorageField(GoogleDriveSettings.ClientSecret, StorageFieldKind.Secret) { Required = true, VisibleWhen = "account=my-drive" },
            new StorageField(GoogleDriveSettings.AuthorizedAccountSetting, StorageFieldKind.Authorization) { VisibleWhen = "account=my-drive" },
            new StorageField(GoogleDriveSettings.ServiceAccountKeySecret, StorageFieldKind.SecretText) { Required = true, VisibleWhen = "account=shared-drive" },
            new StorageField(GoogleDriveSettings.SharedDriveIdSetting, StorageFieldKind.Text) { Required = true, VisibleWhen = "account=shared-drive" },
            new StorageField(GoogleDriveSettings.FolderSetting, StorageFieldKind.Path) { Required = true, Default = GoogleDriveSettings.DefaultFolder },
            new StorageField(GoogleDriveSettings.DeleteModeSetting, StorageFieldKind.Choice)
            {
                Default = "delete",
                Choices = GoogleDriveSettings.DeleteModeNames,
                Monospace = false,
            },
        ],
    };

    public IReadOnlyList<StorageDiagnostic> Validate(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        GoogleDriveSettings.Parse(target.Settings, out var diagnostics);
        return diagnostics;
    }

    public IBackupStorage Create(StorageTarget target, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        var settings = Parse(target);
        var credentials = CredentialsFor(settings, secrets);
        var api = new GoogleDriveApi(_http, credentials, _time, settings.SharedDriveId) { RetryDelay = RetryDelay };
        return new GoogleDriveBackupStorage(settings, api, credentials, _time) { ChunkSize = ChunkSize };
    }

    public bool NeedsAuthorization(StorageTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return GoogleDriveSettings.Parse(target.Settings, out _) is not { Account: GoogleDriveAccount.SharedDrive };
    }

    public Uri BuildAuthorizationUri(StorageTarget target, IStorageSecretSource secrets, StorageAuthorizationRequest request)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(request);
        var settings = Parse(target);
        if (settings.Account != GoogleDriveAccount.MyDrive || settings.ClientId is null)
        {
            throw new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.ClientIdRequired, "An OAuth client ID is needed before the Google account can be connected.");
        }

        if (string.IsNullOrEmpty(secrets.GetString(GoogleDriveSettings.ClientSecret)))
        {
            throw new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.ClientSecretRequired, "The OAuth client secret is needed before the Google account can be connected.");
        }

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["client_id"] = settings.ClientId,
            ["redirect_uri"] = request.RedirectUri,
            ["response_type"] = "code",
            ["scope"] = GoogleEndpoints.DriveFileScope,
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["state"] = request.State,
            ["code_challenge"] = request.CodeChallenge,
            ["code_challenge_method"] = "S256",
        };
        var query = string.Join("&", parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));
        return new Uri(GoogleEndpoints.Authorization + "?" + query);
    }

    public async Task<StorageAuthorizationGrant> RedeemAsync(
        StorageTarget target,
        IStorageSecretSource secrets,
        string code,
        string redirectUri,
        string codeVerifier,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentException.ThrowIfNullOrEmpty(code);
        var settings = Parse(target);
        if (settings.ClientId is null)
        {
            throw new StorageException(StorageErrorKind.Permanent, GoogleDriveCodes.ClientIdRequired, "An OAuth client ID is needed before the Google account can be connected.");
        }

        var clientSecret = secrets.GetString(GoogleDriveSettings.ClientSecret);
        var form = new List<KeyValuePair<string, string>>
        {
            new("grant_type", "authorization_code"),
            new("code", code),
            new("redirect_uri", redirectUri),
            new("client_id", settings.ClientId),
            new("code_verifier", codeVerifier),
        };
        if (!string.IsNullOrEmpty(clientSecret))
        {
            form.Add(new("client_secret", clientSecret));
        }

        using var response = await GoogleDriveCredentials.PostTokenAsync(_http, form, cancellationToken).ConfigureAwait(false);
        var body = await GoogleDriveCredentials.ReadTokenResponseAsync(response, RefreshTokenCredentials.MapError, cancellationToken).ConfigureAwait(false);
        var refreshToken = body["refresh_token"]?.GetValue<string>();
        if (string.IsNullOrEmpty(refreshToken))
        {
            throw new StorageException(StorageErrorKind.Authentication, StorageAuthorizationCodes.Failed, "Google did not hand out a refresh token.");
        }

        var settingsOut = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var credentials = new IssuedCredentials(_http, _time, body["access_token"]?.GetValue<string>() ?? "");
            var about = await new GoogleDriveApi(_http, credentials, _time, null) { RetryDelay = RetryDelay }.AboutAsync(cancellationToken).ConfigureAwait(false);
            if (about.Email is { Length: > 0 and <= GoogleDriveSettings.MaxAccountLength } email)
            {
                settingsOut[GoogleDriveSettings.AuthorizedAccountSetting] = email;
            }
        }
        catch (StorageException)
        {
        }

        return new StorageAuthorizationGrant(GoogleDriveSettings.RefreshTokenSecret, refreshToken) { Settings = settingsOut };
    }

    public StorageAccessPolicy DescribeAccess(StorageTarget target, StorageAccessContext context)
    {
        ArgumentNullException.ThrowIfNull(target);
        var settings = Parse(target);
        var folder = string.Join('/', settings.Folder);
        if (settings.Account == GoogleDriveAccount.MyDrive)
        {
            var text = new StringBuilder()
                .Append("OAuth scope: ").Append(GoogleEndpoints.DriveFileScope).Append('\n')
                .Append("Folder: My Drive/").Append(folder).Append('\n')
                .Append("Laganor sees only the files and folders it created itself.\n");
            return new StorageAccessPolicy("text/plain", "laganor-google-drive-access.txt", text.ToString())
            {
                Scope = "My Drive/" + folder,
                Notes = [GoogleDriveCodes.NotePolicyMyDrive],
            };
        }

        var role = settings.DeleteMode == GoogleDriveDeleteMode.Delete ? "Manager" : "Content manager";
        var shared = new StringBuilder()
            .Append("OAuth scope: ").Append(GoogleEndpoints.DriveScope).Append('\n')
            .Append("Shared drive: ").Append(settings.SharedDriveId).Append('\n')
            .Append("Member role of the service account: ").Append(role).Append('\n')
            .Append("Folder: ").Append(folder).Append('\n');
        return new StorageAccessPolicy("text/plain", "laganor-google-drive-access.txt", shared.ToString())
        {
            Scope = settings.SharedDriveId + "/" + folder,
            Notes = [GoogleDriveCodes.NotePolicySharedDrive],
        };
    }

    private static GoogleDriveSettings Parse(StorageTarget target)
        => GoogleDriveSettings.Parse(target.Settings, out var diagnostics)
            ?? throw new StorageException(
                StorageErrorKind.Permanent,
                diagnostics[0].Code,
                $"Storage target '{target.Id}' has invalid Google Drive settings ({diagnostics[0].Code} at {diagnostics[0].Field}).");

    private GoogleDriveCredentials CredentialsFor(GoogleDriveSettings settings, IStorageSecretSource secrets)
    {
        if (settings.Account == GoogleDriveAccount.SharedDrive)
        {
            var key = ServiceAccountKey.Parse(secrets.GetString(GoogleDriveSettings.ServiceAccountKeySecret));
            return key is null
                ? new FailingCredentials(_http, _time, new StorageException(StorageErrorKind.Authentication, GoogleDriveCodes.ServiceAccountKeyInvalid, "The service account key is missing or is not a Google service account key."))
                : new ServiceAccountCredentials(_http, _time, key);
        }

        var refreshToken = secrets.GetString(GoogleDriveSettings.RefreshTokenSecret);
        if (string.IsNullOrEmpty(refreshToken))
        {
            return new FailingCredentials(_http, _time, new StorageException(StorageErrorKind.Authentication, GoogleDriveCodes.NotAuthorized, "The Google account is not connected yet."));
        }

        var clientSecret = secrets.GetString(GoogleDriveSettings.ClientSecret);
        return new RefreshTokenCredentials(_http, _time, settings.ClientId!, string.IsNullOrEmpty(clientSecret) ? null : clientSecret, refreshToken);
    }
}

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLaganorGoogleDriveStorage(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        Laganor.Core.ServiceCollectionExtensions.AddStorageProvider<GoogleDriveStorageProvider>(services);
        return services;
    }
}
