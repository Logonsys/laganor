using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using Xunit;

namespace Laganor.Shares.Smb.Tests;

[CollectionDefinition(Name)]
public sealed class SambaTestGroup : ICollectionFixture<SambaFixture>
{
    public const string Name = "Samba";
}

public sealed class SambaFixture : IAsyncLifetime
{
    public const string UserName = "laganor";
    private const string ContainerLabel = "laganor.tests";
    private const int Port = 445;

    private readonly List<IContainer> _containers = [];
    private IFutureDockerImage? _image;

    public string Password { get; } = "Pw-" + Guid.NewGuid().ToString("N");

    public async ValueTask InitializeAsync()
    {
        TestcontainersSettings.ResourceReaperEnabled = false;
        _image = new ImageFromDockerfileBuilder()
            .WithDockerfileDirectory(Path.Combine(AppContext.BaseDirectory, "Samba"))
            .WithDockerfile("Dockerfile")
            .WithName("laganor-it-samba:local")
            .WithCleanUp(false)
            .Build();
        await _image.CreateAsync().ConfigureAwait(false);
    }

    public async Task<(string Host, int Port)> StartAsync(string signing = "default", string encrypt = "if_required", string minProtocol = "SMB2_02", string maxProtocol = "SMB3_11")
    {
        var container = new ContainerBuilder(_image!)
            .WithName("laganor-it-samba-" + Guid.NewGuid().ToString("N")[..8])
            .WithLabel(ContainerLabel, "samba")
            .WithEnvironment("SMB_USER", UserName)
            .WithEnvironment("SMB_PASSWORD", Password)
            .WithEnvironment("SMB_SIGNING", signing)
            .WithEnvironment("SMB_ENCRYPT", encrypt)
            .WithEnvironment("SMB_MIN_PROTOCOL", minProtocol)
            .WithEnvironment("SMB_MAX_PROTOCOL", maxProtocol)
            .WithPortBinding(Port, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(Port))
            .Build();
        lock (_containers)
        {
            _containers.Add(container);
        }

        await container.StartAsync().ConfigureAwait(false);
        return (container.Hostname, container.GetMappedPublicPort(Port));
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var container in _containers)
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }
    }
}
