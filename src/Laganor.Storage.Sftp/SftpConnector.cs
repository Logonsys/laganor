using System.Net.Sockets;
using System.Security.Cryptography;
using Laganor.Core.Storage;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Laganor.Storage.Sftp;

public sealed class SftpHostKeyMismatchException : Exception
{
    public SftpHostKeyMismatchException()
    {
    }

    public SftpHostKeyMismatchException(string message)
        : base(message)
    {
    }

    public SftpHostKeyMismatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public SftpHostKeyMismatchException(string expected, string presented, string algorithm)
        : base($"The SFTP server presented the host key {presented} ({algorithm}), not the pinned {expected}.")
    {
        Expected = expected;
        Presented = presented;
        Algorithm = algorithm;
    }

    public string Expected { get; } = "";

    public string Presented { get; } = "";

    public string Algorithm { get; } = "";
}

internal sealed class SftpCredentials : IDisposable
{
    private readonly List<IDisposable> _owned = [];

    public SftpCredentials(SftpSettings settings, IStorageSecretSource secrets)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(secrets);
        if (settings.Authentication == SftpAuthentication.Password)
        {
            var password = secrets.GetString(SftpSettings.PasswordSecret);
            if (string.IsNullOrEmpty(password))
            {
                throw Missing(SftpSettings.PasswordSecret);
            }

            var method = new PasswordAuthenticationMethod(settings.UserName, password);
            _owned.Add(method);
            Method = method;
            Secrets = [password];
            return;
        }

        var keyBytes = secrets.GetBytes(SftpSettings.PrivateKeySecret);
        if (keyBytes is null || keyBytes.Length == 0)
        {
            throw Missing(SftpSettings.PrivateKeySecret);
        }

        var passphrase = secrets.GetString(SftpSettings.PassphraseSecret);
        try
        {
            using var stream = new MemoryStream(keyBytes, writable: false);
            var key = string.IsNullOrEmpty(passphrase) ? new PrivateKeyFile(stream) : new PrivateKeyFile(stream, passphrase);
            _owned.Add(key);
            var method = new PrivateKeyAuthenticationMethod(settings.UserName, key);
            _owned.Add(method);
            Method = method;
            Secrets = string.IsNullOrEmpty(passphrase) ? [] : [passphrase];
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new StorageException(
                StorageErrorKind.Authentication,
                SftpCodes.PrivateKeyInvalid,
                "The private key of the storage target cannot be read; check its format and passphrase.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyBytes);
        }
    }

    public AuthenticationMethod Method { get; }

    public IReadOnlyList<string> Secrets { get; }

    public void Dispose()
    {
        foreach (var item in _owned)
        {
            item.Dispose();
        }
    }

    private static StorageException Missing(string name)
        => new(StorageErrorKind.Authentication, StorageErrorCodes.SecretMissing, $"The secret '{name}' of the storage target is not set.");
}

internal static class SftpConnector
{
    public static SftpClient Create(SftpSettings settings, AuthenticationMethod method, Action<SftpHostKeyMismatchException> onMismatch)
    {
        var info = new ConnectionInfo(settings.Host, settings.Port, settings.UserName, method)
        {
            Timeout = settings.ConnectTimeout,
        };
        var client = new SftpClient(info) { OperationTimeout = TimeSpan.FromMinutes(5), KeepAliveInterval = TimeSpan.FromSeconds(30) };
        client.HostKeyReceived += (_, args) =>
        {
            var presented = SftpSettings.FingerprintPrefix + args.FingerPrintSHA256.TrimEnd('=');
            args.CanTrust = settings.HostKeyFingerprint is { } pinned && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(pinned),
                System.Text.Encoding.ASCII.GetBytes(presented));
            if (!args.CanTrust)
            {
                onMismatch(new SftpHostKeyMismatchException(settings.HostKeyFingerprint ?? "", presented, args.HostKeyName));
            }
        };
        return client;
    }

    public static async Task<HostKeyInfo> ScanAsync(SftpSettings settings, CancellationToken cancellationToken)
    {
        HostKeyInfo? found = null;
        using var none = new NoneAuthenticationMethod(string.IsNullOrEmpty(settings.UserName) ? "laganor" : settings.UserName);
        var info = new ConnectionInfo(settings.Host, settings.Port, none.Username, none) { Timeout = settings.ConnectTimeout };
        using var client = new SftpClient(info);
        client.HostKeyReceived += (_, args) =>
        {
            found = new HostKeyInfo(args.HostKeyName, SftpSettings.FingerprintPrefix + args.FingerPrintSHA256.TrimEnd('='), args.KeyLength);
            args.CanTrust = false;
        };
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (found is not null && ex is not OperationCanceledException)
        {
            return found;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw SftpErrors.Map(ex, null, []);
        }

        return found ?? throw new StorageException(StorageErrorKind.Transient, SftpCodes.Unreachable, "The SFTP server did not present a host key.");
    }
}

internal static class SftpErrors
{
    public static StorageException Map(Exception exception, SftpHostKeyMismatchException? mismatch, IReadOnlyList<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is StorageException storage)
        {
            return storage;
        }

        if (mismatch is not null)
        {
            return new StorageException(StorageErrorKind.Authentication, SftpCodes.HostKeyMismatch, mismatch.Message, mismatch);
        }

        var message = Redact(exception.Message, secrets);
        return exception switch
        {
            SshAuthenticationException => new StorageException(StorageErrorKind.Authentication, SftpCodes.AuthenticationFailed, message),
            SftpPathNotFoundException => new StorageException(StorageErrorKind.NotFound, StorageErrorCodes.NotFound, message),
            SftpPermissionDeniedException => new StorageException(StorageErrorKind.Authentication, StorageErrorCodes.AccessDenied, message),
            SocketException or SshOperationTimeoutException or ProxyException or TimeoutException or IOException or ObjectDisposedException
                => new StorageException(StorageErrorKind.Transient, SftpCodes.Unreachable, message),
            SshConnectionException => new StorageException(StorageErrorKind.Transient, StorageErrorCodes.Unavailable, message),
            SshException => new StorageException(StorageErrorKind.Permanent, SftpCodes.RequestFailed, message),
            _ => StorageException.Classify(exception),
        };
    }

    public static string Redact(string message, IReadOnlyList<string> secrets)
    {
        var text = message ?? "";
        foreach (var secret in secrets)
        {
            if (!string.IsNullOrEmpty(secret))
            {
                text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
            }
        }

        return text;
    }
}
