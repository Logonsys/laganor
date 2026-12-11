using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Laganor.Core.Storage;
using Xunit;

namespace Laganor.Storage.Sftp.Tests;

[CollectionDefinition(Name)]
public sealed class SftpTestGroup : ICollectionFixture<SftpFixture>
{
    public const string Name = "Sftp";
}

public sealed class SftpFixture : IAsyncLifetime
{
    public const string Image = "atmoz/sftp:alpine";
    public const string ContainerLabel = "laganor.tests";
    public const string UserName = "laganor";
    public const string Root = "/upload";
    public const int Port = 22;
    public const string KeyPassphrase = "e2e key passphrase";

    private IContainer? _container;

    public string Password { get; } = "Pw-" + Guid.NewGuid().ToString("N");

    public string PrivateKeyPem { get; private set; } = "";

    public string EncryptedPrivateKeyPem { get; private set; } = "";

    public string Host { get; private set; } = "localhost";

    public int MappedPort { get; private set; }

    public string Fingerprint { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        using var rsa = RSA.Create(3072);
        PrivateKeyPem = rsa.ExportRSAPrivateKeyPem();
        EncryptedPrivateKeyPem = rsa.ExportEncryptedPkcs8PrivateKeyPem(
            KeyPassphrase,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100_000));
        var publicKey = OpenSshPublicKey(rsa.ExportParameters(includePrivateParameters: false));
        _container = new ContainerBuilder(Image)
            .WithName("laganor-it-sftp-" + Guid.NewGuid().ToString("N")[..8])
            .WithLabel(ContainerLabel, "sftp")
            .WithCommand($"{UserName}:{Password}:1001::upload")
            .WithResourceMapping(Encoding.ASCII.GetBytes(publicKey + "\n"), FilePath.Of($"/home/{UserName}/.ssh/keys/laganor.pub"))
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server listening on"))
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        Host = _container.Hostname;
        MappedPort = _container.GetMappedPublicPort(Port);
        var key = await new SftpStorageProvider(TimeProvider.System).ScanHostKeyAsync(Target(Settings(pin: false))).ConfigureAwait(false);
        Fingerprint = key.Fingerprint;
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task<string> ExecAsync(params string[] command)
    {
        var result = await _container!.ExecAsync(command).ConfigureAwait(false);
        return result.Stdout + result.Stderr;
    }

    public JsonObject Settings(string? root = null, bool pin = true, string authentication = "password", string? fingerprint = null)
    {
        var settings = new JsonObject
        {
            [SftpSettings.HostSetting] = Host,
            [SftpSettings.PortSetting] = MappedPort,
            [SftpSettings.UserNameSetting] = UserName,
            [SftpSettings.AuthenticationSetting] = authentication,
            [SftpSettings.RootSetting] = root ?? Root,
        };
        if (pin)
        {
            settings[SftpSettings.HostKeyFingerprintSetting] = fingerprint ?? Fingerprint;
        }

        return settings;
    }

    public static StorageTarget Target(JsonObject settings, string id = "sftp") => new()
    {
        Id = id,
        Name = id,
        Kind = SftpStorageProvider.ProviderKind,
        Settings = settings,
    };

    public Secrets PasswordSecrets(string? password = null) => new() { [SftpSettings.PasswordSecret] = password ?? Password };

    public IBackupStorage Create(JsonObject settings, IStorageSecretSource? secrets = null, TimeProvider? time = null)
        => new SftpStorageProvider(time ?? TimeProvider.System).Create(Target(settings), secrets ?? PasswordSecrets());

    public async Task<string> FreshRootAsync()
    {
        var folder = Root + "/t-" + Guid.NewGuid().ToString("N")[..10];
        await ExecAsync("sh", "-c", $"mkdir -p /home/{UserName}{folder} && chown 1001 /home/{UserName}{folder} && chmod 700 /home/{UserName}{folder}").ConfigureAwait(false);
        return folder;
    }

    private static string OpenSshPublicKey(RSAParameters parameters)
    {
        using var buffer = new MemoryStream();
        WriteBlob(buffer, Encoding.ASCII.GetBytes("ssh-rsa"));
        WriteBlob(buffer, Mpint(parameters.Exponent!));
        WriteBlob(buffer, Mpint(parameters.Modulus!));
        return "ssh-rsa " + Convert.ToBase64String(buffer.ToArray()) + " laganor-tests";
    }

    private static byte[] Mpint(byte[] value)
        => value.Length > 0 && (value[0] & 0x80) != 0 ? [0, .. value] : value;

    private static void WriteBlob(Stream stream, byte[] value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
        stream.Write(length);
        stream.Write(value);
    }

    public sealed class Secrets : Dictionary<string, string>, IStorageSecretSource
    {
        public Secrets()
            : base(StringComparer.Ordinal)
        {
        }

        public byte[]? GetBytes(string name) => TryGetValue(name, out var value) ? Encoding.UTF8.GetBytes(value) : null;

        public string? GetString(string name) => TryGetValue(name, out var value) ? value : null;
    }
}
