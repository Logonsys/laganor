using System.Diagnostics;
using System.Security.Cryptography;
using Laganor.Core.Crypto;

namespace Laganor.Cli.Tests;

internal sealed record CliResult(int ExitCode, string Output, string Error)
{
    public string All => Output + Error;
}

internal sealed class CliWorkspace : IDisposable
{
    public const string Passphrase = "correct horse battery staple, twice";

    public CliWorkspace()
    {
        Directory = Path.Combine(Path.GetTempPath(), "laganor-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        Plaintext = new byte[(3 * BackupCipher.MinChunkSize) + 1234];
        Random.Shared.NextBytes(Plaintext);
        KeyBytes = RandomNumberGenerator.GetBytes(MasterKey.Size);
        Key = MasterKey.FromBytes(KeyBytes);
        EncryptedPath = Path.Combine(Directory, "Sales_20261201_010000Z.bak.enc");
        using (var output = File.Create(EncryptedPath))
        {
            BackupCipher.EncryptAsync(new MemoryStream(Plaintext), output, Key, BackupCipher.MinChunkSize).GetAwaiter().GetResult();
        }

        KeyHex = Convert.ToHexStringLower(KeyBytes);
        KeyHexPath = Write("key.hex", KeyHex + "\n");
        EscrowPath = Write("escrow.json", KeyEscrow.Export(Key, Passphrase, KeyEscrow.MinIterations));
        PassphrasePath = Write("passphrase.txt", Passphrase + "\r\n");
        OutputPath = Path.Combine(Directory, "Sales.bak");
    }

    public string Directory { get; }

    public byte[] Plaintext { get; }

    public byte[] KeyBytes { get; }

    public MasterKey Key { get; }

    public string KeyHex { get; }

    public string EncryptedPath { get; }

    public string KeyHexPath { get; }

    public string EscrowPath { get; }

    public string PassphrasePath { get; }

    public string OutputPath { get; }

    public string Write(string name, string content)
    {
        var path = Path.Combine(Directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    public string Write(string name, byte[] content)
    {
        var path = Path.Combine(Directory, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    public string[] LeftoverTemporaryFiles()
        => System.IO.Directory.GetFiles(Directory, "*" + DecryptCommand.TempSuffix);

    public void Dispose()
    {
        Key.Dispose();
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class Cli
{
    private static readonly string[] _clearedVariables = ["LAGANOR_LANG", "LAGANOR_HOME", "LAGANOR_VAULT_KEY", "LAGANOR_VAULT_KEY_FILE", "LAGANOR_VAULT_PROTECTOR"];

    public static async Task<CliResult> RunAsync(
        IEnumerable<string> arguments,
        string? language = "en",
        string? standardInput = null,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        var info = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "laganor.dll"));
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var name in _clearedVariables)
        {
            info.Environment.Remove(name);
        }

        if (language is not null)
        {
            info.Environment["LAGANOR_LANG"] = language;
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[name] = value;
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("The CLI did not start.");
        if (standardInput is not null)
        {
            await process.StandardInput.WriteAsync(standardInput.AsMemory(), cancellationToken);
        }

        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var error = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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

        return new CliResult(process.ExitCode, await output, await error);
    }
}
