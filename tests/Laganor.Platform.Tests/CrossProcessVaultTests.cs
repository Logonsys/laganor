using System.Buffers.Binary;
using System.Globalization;
using Laganor.Core;
using Laganor.Core.Secrets;
using Laganor.Platform.Secrets;
using Microsoft.Extensions.Options;
using Xunit;

namespace Laganor.Platform.Tests;

public sealed class CrossProcessVaultTests : IDisposable
{
    private const string Worker = "Laganor.Platform.TestWorker.dll";
    private const string Counter = "counter";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task TwoProcessesAndThisOneUpdatingTheVaultLoseNothing()
    {
        const int PerProcess = 60;
        const int InProcess = 40;
        var ct = TestContext.Current.CancellationToken;
        var paths = new AppPaths(Path.Combine(_temp.Path, "data"));
        var hardening = PlatformServices.Hardening();
        var protector = new KeyFileVaultKeyProtector(paths, Options.Create(new SecretVaultOptions()), hardening);
        var store = new VaultSecretStore(paths.VaultPath, protector, hardening, TimeProvider.System, TimeSpan.FromSeconds(60));
        store.Initialize();
        var environment = new Dictionary<string, string>
        {
            ["LAGANOR_HOME"] = paths.RootDirectory,
            ["LAGANOR_VAULT_PROTECTOR"] = "keyfile",
        };

        using var first = DotnetProcess.Start(Worker, [Counter, PerProcess.ToString(CultureInfo.InvariantCulture)], environment);
        using var second = DotnetProcess.Start(Worker, [Counter, PerProcess.ToString(CultureInfo.InvariantCulture)], environment);
        var local = Task.Run(
            () =>
            {
                for (var i = 0; i < InProcess; i++)
                {
                    store.Update(Counter, Increment);
                }
            },
            ct);
        var outputs = await Task.WhenAll(Finish(first, ct), Finish(second, ct));
        await local;

        Assert.All(outputs, output => Assert.True(output.ExitCode == 0, output.Text));
        var value = store.GetBytes(Counter)!;
        Assert.Equal((2 * PerProcess) + InProcess, BinaryPrimitives.ReadInt32BigEndian(value));
        Assert.Empty(Directory.GetFiles(paths.PrivateDirectory, "*.tmp-*"));
    }

    private static byte[] Increment(byte[]? current)
    {
        var next = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(next, (current is null ? 0 : BinaryPrimitives.ReadInt32BigEndian(current)) + 1);
        return next;
    }

    private static async Task<(int ExitCode, string Text)> Finish(System.Diagnostics.Process process, CancellationToken ct)
    {
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await stdout + await stderr);
    }
}
