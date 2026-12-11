using Laganor.Core.Configuration;
using Laganor.Core.Crypto;
using Laganor.Core.Platform;
using Laganor.Core.Secrets;
using Laganor.Persistence;

namespace Laganor.Server.Hosting;

public enum StartupStage
{
    Bootstrap,
    DataDirectory,
    Vault,
    Database,
    Keyring,
    Identity,
    Tls,
    Scheduler,
    Listener,
    Unknown,
}

public static class ServerExitCodes
{
    public const int Success = 0;
    public const int Unexpected = 1;
    public const int Bootstrap = 2;
    public const int DataDirectory = 3;
    public const int Vault = 4;
    public const int Database = 5;
    public const int Keyring = 6;
    public const int Identity = 7;
    public const int Tls = 8;
    public const int Scheduler = 9;
    public const int Listener = 10;

    public static int For(StartupStage stage) => stage switch
    {
        StartupStage.Bootstrap => Bootstrap,
        StartupStage.DataDirectory => DataDirectory,
        StartupStage.Vault => Vault,
        StartupStage.Database => Database,
        StartupStage.Keyring => Keyring,
        StartupStage.Identity => Identity,
        StartupStage.Tls => Tls,
        StartupStage.Scheduler => Scheduler,
        StartupStage.Listener => Listener,
        _ => Unexpected,
    };
}

public static class ServerErrors
{
    public const string ListenAddressInvalid = "server.listen-address-invalid";
    public const string ListenFailed = "server.listen-failed";
    public const string TlsModeInvalid = "server.tls-mode-invalid";
    public const string TlsNoneNotAllowed = "server.tls-none-not-allowed";
    public const string TlsCertificateMissing = "server.tls-certificate-missing";
    public const string TlsCertificateInvalid = "server.tls-certificate-invalid";
    public const string ProxyAddressInvalid = "server.proxy-address-invalid";
    public const string BootstrapValueInvalid = "server.bootstrap-value-invalid";
    public const string StartupFailed = "server.startup-failed";
    public const string DataDirectoryInUse = "server.data-directory-in-use";
    public const string SchedulerFailed = "server.scheduler-failed";
}

public sealed class StartupException : Exception
{
    public StartupException()
    {
    }

    public StartupException(string message)
        : base(message)
    {
    }

    public StartupException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public StartupException(StartupStage stage, string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        Stage = stage;
        Code = code;
    }

    public StartupStage Stage { get; } = StartupStage.Bootstrap;

    public string Code { get; } = ServerErrors.StartupFailed;

    public int ExitCode => ServerExitCodes.For(Stage);

    public static StartupException From(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case StartupException startup:
                    return startup;
                case BootstrapConfigurationException bootstrap:
                    return new StartupException(StartupStage.Bootstrap, bootstrap.Code, bootstrap.Message, bootstrap);
                case DataDirectoryException directory:
                    return new StartupException(StartupStage.DataDirectory, directory.Code, directory.Message, directory);
                case SecretVaultException vault:
                    return new StartupException(StartupStage.Vault, vault.Code, vault.Message, vault);
                case KeyringException keyring:
                    return new StartupException(StartupStage.Keyring, keyring.Code, keyring.Message, keyring);
                case PersistenceException persistence:
                    return new StartupException(StartupStage.Database, persistence.Code, persistence.Message, persistence);
                case IOException io when IsBindFailure(io):
                    return new StartupException(StartupStage.Listener, ServerErrors.ListenFailed, io.Message, io);
            }
        }

        return new StartupException(StartupStage.Unknown, ServerErrors.StartupFailed, exception.Message, exception);
    }

    private static bool IsBindFailure(IOException exception)
        => exception.InnerException is System.Net.Sockets.SocketException
           || exception.InnerException?.GetType().Name == "AddressInUseException";
}
