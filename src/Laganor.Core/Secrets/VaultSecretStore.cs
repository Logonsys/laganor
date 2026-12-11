using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Laganor.Core.Crypto;
using Laganor.Core.Platform;

namespace Laganor.Core.Secrets;

internal enum VaultWriteStage
{
    PendingKeySaved,
    TempWritten,
    PreviousWritten,
    BeforeKeyPromoted,
}

public sealed class VaultSecretStore : ISecretStore, ISecretVault
{
    public const string PreviousSuffix = ".previous";
    public const string LockSuffix = ".lock";
    public const string TempMarker = ".tmp-";

    private const int MoveAttempts = 5;

    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly string[] _laganorDirectories = [AppPaths.LocksDirectoryName, AppPaths.LogsDirectoryName];
    private static readonly string[] _laganorFilePrefixes = [AppPaths.VaultKeyFileName, AppPaths.DatabaseFileName, AppPaths.SetupTokenFileName];

    private readonly IDataDirectoryHardening _hardening;
    private readonly TimeProvider _time;
    private readonly TimeSpan _lockTimeout;
    private readonly string _directory;
    private readonly Lock _protectorGate = new();
    private IVaultKeyProtector _protector;

    public VaultSecretStore(
        string vaultPath,
        IVaultKeyProtector protector,
        IDataDirectoryHardening hardening,
        TimeProvider time,
        TimeSpan lockTimeout)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultPath);
        ArgumentNullException.ThrowIfNull(protector);
        ArgumentNullException.ThrowIfNull(hardening);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(lockTimeout, TimeSpan.Zero);
        if (!VaultProtectorIds.IsValid(protector.Id))
        {
            throw new ArgumentException("The vault key protector has an invalid id.", nameof(protector));
        }

        VaultPath = Path.GetFullPath(vaultPath);
        _directory = Path.GetDirectoryName(VaultPath)
            ?? throw new ArgumentException("The vault path has no directory.", nameof(vaultPath));
        _protector = protector;
        _hardening = hardening;
        _time = time;
        _lockTimeout = lockTimeout;
    }

    public string VaultPath { get; }

    public string PreviousPath => VaultPath + PreviousSuffix;

    public string LockPath => VaultPath + LockSuffix;

    public string ProtectorId => CurrentProtector.Id;

    internal Action<VaultWriteStage>? FaultInjector { get; set; }

    private IVaultKeyProtector CurrentProtector
    {
        get
        {
            lock (_protectorGate)
            {
                return _protector;
            }
        }
    }

    public byte[]? GetBytes(string name)
    {
        SecretNames.Validate(name);
        return Read(contents => contents?.CopyOf(name));
    }

    public void SetBytes(string name, byte[] value)
    {
        SecretNames.Validate(name);
        ArgumentNullException.ThrowIfNull(value);
        Mutate(contents =>
        {
            contents.Set(name, value);
            return true;
        });
    }

    public string? GetString(string name)
    {
        var bytes = GetBytes(name);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            return _strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("The secret is not valid UTF-8 text.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public void SetString(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = _strictUtf8.GetBytes(value);
        try
        {
            SetBytes(name, bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public bool Exists(string name)
    {
        SecretNames.Validate(name);
        return Read(contents => contents?.Contains(name) ?? false);
    }

    public void Delete(string name)
    {
        SecretNames.Validate(name);
        if (Directory.Exists(_directory))
        {
            Mutate(contents => contents.Remove(name));
        }
    }

    public void Update(string name, SecretTransform transform)
    {
        SecretNames.Validate(name);
        ArgumentNullException.ThrowIfNull(transform);
        Mutate(contents =>
        {
            var current = contents.CopyOf(name);
            byte[]? result = null;
            try
            {
                result = transform(current);
                if (ReferenceEquals(result, current))
                {
                    return false;
                }

                if (result is null)
                {
                    return contents.Remove(name);
                }

                contents.Set(name, result);
                return true;
            }
            finally
            {
                if (current is not null)
                {
                    CryptographicOperations.ZeroMemory(current);
                }

                if (result is not null && !ReferenceEquals(result, current))
                {
                    CryptographicOperations.ZeroMemory(result);
                }
            }
        });
    }

    public void Move(string sourceName, string targetName)
    {
        SecretNames.Validate(sourceName);
        SecretNames.Validate(targetName);
        if (string.Equals(sourceName, targetName, StringComparison.Ordinal))
        {
            return;
        }

        Mutate(contents =>
        {
            var value = contents.CopyOf(sourceName);
            if (value is null)
            {
                return false;
            }

            try
            {
                contents.Set(targetName, value);
                contents.Remove(sourceName);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(value);
            }
        });
    }

    public IReadOnlyList<string> Names() => Read(contents => contents?.Names ?? []);

    public VaultStatus Initialize(bool hardenExistingDirectory = false, IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        EnsureDirectoryExists(additionalPrincipals);
        using (AcquireLock())
        {
            DeleteStaleTemporaryFiles();
            if (File.Exists(VaultPath))
            {
                throw new SecretVaultException(SecretVaultErrors.AlreadyInitialized, "The secret vault already exists.");
            }

            if (File.Exists(PreviousPath))
            {
                throw VaultMissing();
            }

            var now = _time.GetUtcNow();
            using (var contents = new VaultContents(now, now))
            {
                CreateVault(contents, hardenExistingDirectory, additionalPrincipals);
            }

            return StatusUnderLock();
        }
    }

    public VaultStatus GetStatus()
    {
        if (!Directory.Exists(_directory))
        {
            return EmptyStatus(_hardening.Check(_directory), previousExists: false, errorCode: null);
        }

        using (AcquireLock())
        {
            return StatusUnderLock();
        }
    }

    public VaultStatus RotateKey()
    {
        EnsureDirectoryExists();
        using (AcquireLock())
        {
            DeleteStaleTemporaryFiles();
            using var opened = OpenExisting() ?? throw NotInitialized();
            var protector = CurrentProtector;
            if (!protector.StoresKey)
            {
                throw new SecretVaultException(
                    SecretVaultErrors.RotationUnsupported,
                    $"The {protector.Id} vault key protector takes its key from outside Laganor; supply a new key and change the protector instead.");
            }

            Rekey(opened, protector);
            return StatusUnderLock();
        }
    }

    public VaultStatus ChangeProtector(IVaultKeyProtector target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!VaultProtectorIds.IsValid(target.Id))
        {
            throw new ArgumentException("The vault key protector has an invalid id.", nameof(target));
        }

        EnsureDirectoryExists();
        using (AcquireLock())
        {
            DeleteStaleTemporaryFiles();
            using (var opened = OpenExisting() ?? throw NotInitialized())
            {
                Rekey(opened, target);
            }

            lock (_protectorGate)
            {
                _protector = target;
            }

            return StatusUnderLock();
        }
    }

    private T Read<T>(Func<VaultContents?, T> read)
    {
        if (!Directory.Exists(_directory))
        {
            return read(null);
        }

        using (AcquireLock())
        {
            using var opened = OpenExisting();
            return read(opened?.Contents);
        }
    }

    private void Mutate(Func<VaultContents, bool> change)
    {
        EnsureDirectoryExists();
        using (AcquireLock())
        {
            DeleteStaleTemporaryFiles();
            using var opened = OpenExisting();
            if (opened is null)
            {
                var now = _time.GetUtcNow();
                using var fresh = new VaultContents(now, now);
                if (change(fresh))
                {
                    CreateVault(fresh, hardenExistingDirectory: false, additionalPrincipals: null);
                }

                return;
            }

            if (!change(opened.Contents))
            {
                return;
            }

            opened.Contents.UpdatedUtc = _time.GetUtcNow();
            var payload = VaultFormat.SerializePayload(opened.Contents);
            try
            {
                Commit(VaultFormat.Seal(opened.Key, opened.Header.ProtectorId, payload), opened.File);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(payload);
            }
        }
    }

    private void CreateVault(VaultContents contents, bool hardenExistingDirectory, IReadOnlyCollection<string>? additionalPrincipals)
    {
        PrepareDirectoryForNewVault(hardenExistingDirectory, additionalPrincipals);
        var protector = CurrentProtector;
        var payload = VaultFormat.SerializePayload(contents);
        try
        {
            if (protector.StoresKey && !protector.HasKey(VaultKeySlot.Current))
            {
                using var key = VaultKey.Generate();
                protector.SavePendingKey(key);
                Fault(VaultWriteStage.PendingKeySaved);
                Commit(VaultFormat.Seal(key, protector.Id, payload), previousFile: null);
                Fault(VaultWriteStage.BeforeKeyPromoted);
                protector.PromotePendingKey();
            }
            else
            {
                using var key = protector.LoadKey(VaultKeySlot.Current);
                Commit(VaultFormat.Seal(key, protector.Id, payload), previousFile: null);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private void Rekey(OpenedVault opened, IVaultKeyProtector target)
    {
        opened.Contents.UpdatedUtc = _time.GetUtcNow();
        var payload = VaultFormat.SerializePayload(opened.Contents);
        try
        {
            if (target.StoresKey)
            {
                using var key = VaultKey.Generate();
                target.SavePendingKey(key);
                Fault(VaultWriteStage.PendingKeySaved);
                Commit(VaultFormat.Seal(key, target.Id, payload), VaultFormat.Seal(key, target.Id, payload));
                Fault(VaultWriteStage.BeforeKeyPromoted);
                target.PromotePendingKey();
            }
            else
            {
                using var key = target.LoadKey(VaultKeySlot.Current);
                Commit(VaultFormat.Seal(key, target.Id, payload), VaultFormat.Seal(key, target.Id, payload));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private OpenedVault? OpenExisting()
    {
        var file = ReadVaultFile();
        if (file is null)
        {
            return null;
        }

        var header = VaultFormat.ReadHeader(file);
        return Open(file, header);
    }

    private OpenedVault Open(byte[] file, VaultHeader header)
    {
        var protector = CurrentProtector;
        if (!string.Equals(header.ProtectorId, protector.Id, StringComparison.Ordinal))
        {
            throw new SecretVaultException(
                SecretVaultErrors.ProtectorMismatch,
                $"The secret vault was written with the {header.ProtectorId} vault key protector, but {protector.Id} is configured; configure {header.ProtectorId} or change the protector explicitly.");
        }

        var key = ResolveKey(protector, header.KeyId);
        try
        {
            var plaintext = VaultFormat.Open(key, header, file);
            try
            {
                return new OpenedVault(file, header, key, VaultFormat.DeserializePayload(plaintext));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    private static VaultKey ResolveKey(IVaultKeyProtector protector, KeyId expected)
    {
        VaultKey? current = null;
        try
        {
            if (protector.HasKey(VaultKeySlot.Current))
            {
                current = protector.LoadKey(VaultKeySlot.Current);
                if (current.Id == expected)
                {
                    if (protector.StoresKey && protector.HasKey(VaultKeySlot.Pending))
                    {
                        protector.DeletePendingKey();
                    }

                    var found = current;
                    current = null;
                    return found;
                }
            }

            if (protector.StoresKey && protector.HasKey(VaultKeySlot.Pending))
            {
                var pending = protector.LoadKey(VaultKeySlot.Pending);
                if (pending.Id == expected)
                {
                    try
                    {
                        protector.PromotePendingKey();
                    }
                    catch
                    {
                        pending.Dispose();
                        throw;
                    }

                    return pending;
                }

                pending.Dispose();
            }

            current ??= protector.LoadKey(VaultKeySlot.Current);
            if (current.Id == expected)
            {
                var found = current;
                current = null;
                return found;
            }

            throw new SecretVaultException(
                SecretVaultErrors.WrongKey,
                $"The {protector.Id} vault key protector supplies vault key {current.Id}, but the secret vault was written with vault key {expected}.");
        }
        finally
        {
            current?.Dispose();
        }
    }

    private byte[]? ReadVaultFile()
    {
        try
        {
            using var stream = new FileStream(VaultPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > VaultFormat.MaxFileSize)
            {
                throw new SecretVaultException(SecretVaultErrors.Corrupted, "The secret vault exceeds its maximum size.");
            }

            var file = new byte[stream.Length];
            stream.ReadExactly(file);
            return file;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if (File.Exists(PreviousPath))
            {
                throw VaultMissing();
            }

            return null;
        }
    }

    private void Commit(byte[] vaultFile, byte[]? previousFile)
    {
        var suffix = TempMarker + RandomSuffix();
        var temp = VaultPath + suffix;
        var previousTemp = PreviousPath + suffix;
        try
        {
            WriteDurably(temp, vaultFile);
            Fault(VaultWriteStage.TempWritten);
            if (previousFile is not null)
            {
                WriteDurably(previousTemp, previousFile);
                MoveReplacing(previousTemp, PreviousPath);
                Fault(VaultWriteStage.PreviousWritten);
            }

            MoveReplacing(temp, VaultPath);
        }
        finally
        {
            TryDelete(temp);
            TryDelete(previousTemp);
        }
    }

    private void WriteDurably(string path, byte[] content)
    {
        using var stream = _hardening.CreatePrivateFile(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(content);
        stream.Flush(flushToDisk: true);
    }

    private static void MoveReplacing(string source, string destination)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MoveAttempts)
            {
                Thread.Sleep(20 * attempt);
            }
        }
    }

    private FileStream AcquireLock()
    {
        var started = Stopwatch.GetTimestamp();
        var delay = 5;
        while (true)
        {
            try
            {
                return _hardening.CreatePrivateFile(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException)
            {
                if (Stopwatch.GetElapsedTime(started) >= _lockTimeout)
                {
                    throw new SecretVaultException(
                        SecretVaultErrors.LockTimeout,
                        $"Another process held the secret vault lock for more than {_lockTimeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds.",
                        ex);
                }

                Thread.Sleep(delay);
                delay = Math.Min(delay * 2, 100);
            }
        }
    }

    private void EnsureDirectoryExists(IReadOnlyCollection<string>? additionalPrincipals = null)
    {
        if (!Directory.Exists(_directory))
        {
            _hardening.Apply(_directory, additionalPrincipals);
        }
    }

    private void PrepareDirectoryForNewVault(bool hardenExistingDirectory, IReadOnlyCollection<string>? additionalPrincipals)
    {
        if (hardenExistingDirectory || HoldsOnlyLaganorEntries())
        {
            _hardening.Apply(_directory, additionalPrincipals);
            return;
        }

        var report = _hardening.Check(_directory, additionalPrincipals);
        if (!report.IsHardened)
        {
            throw new SecretVaultException(
                SecretVaultErrors.DirectoryNotOwned,
                $"The data directory holds files that are not Laganor's and is not hardened ({string.Join(", ", report.Findings.Select(f => f.Code))}); harden it explicitly before creating the secret vault.");
        }
    }

    private bool HoldsOnlyLaganorEntries()
    {
        var vaultName = Path.GetFileName(VaultPath);
        foreach (var entry in new DirectoryInfo(_directory).EnumerateFileSystemInfos())
        {
            var known = entry is DirectoryInfo
                ? _laganorDirectories.Contains(entry.Name, StringComparer.Ordinal)
                : entry.Name.StartsWith(vaultName, StringComparison.Ordinal)
                  || _laganorFilePrefixes.Any(prefix => entry.Name.StartsWith(prefix, StringComparison.Ordinal));
            if (!known)
            {
                return false;
            }
        }

        return true;
    }

    private void DeleteStaleTemporaryFiles()
    {
        var vaultName = Path.GetFileName(VaultPath);
        foreach (var file in Directory.EnumerateFiles(_directory, vaultName + "*"))
        {
            var name = Path.GetFileName(file);
            if (name.Contains(TempMarker, StringComparison.Ordinal))
            {
                TryDelete(file);
            }
        }
    }

    private VaultStatus StatusUnderLock()
    {
        var hardening = _hardening.Check(_directory);
        var previousExists = File.Exists(PreviousPath);
        byte[]? file;
        try
        {
            file = ReadVaultFile();
        }
        catch (SecretVaultException ex)
        {
            return EmptyStatus(hardening, previousExists, ex.Code);
        }

        if (file is null)
        {
            return EmptyStatus(hardening, previousExists, errorCode: null);
        }

        VaultHeader header;
        try
        {
            header = VaultFormat.ReadHeader(file);
        }
        catch (SecretVaultException ex)
        {
            return EmptyStatus(hardening, previousExists, ex.Code) with { Exists = true };
        }

        var configured = CurrentProtector.Id;
        try
        {
            using var opened = Open(file, header);
            return new VaultStatus(
                VaultPath,
                Exists: true,
                configured,
                header.ProtectorId,
                header.KeyId,
                header.Version,
                opened.Contents.CreatedUtc,
                opened.Contents.UpdatedUtc,
                opened.Contents.Count,
                previousExists,
                hardening,
                ErrorCode: null);
        }
        catch (SecretVaultException ex)
        {
            return new VaultStatus(
                VaultPath,
                Exists: true,
                configured,
                header.ProtectorId,
                header.KeyId,
                header.Version,
                CreatedUtc: null,
                UpdatedUtc: null,
                SecretCount: null,
                previousExists,
                hardening,
                ex.Code);
        }
    }

    private VaultStatus EmptyStatus(HardeningReport hardening, bool previousExists, string? errorCode)
        => new(
            VaultPath,
            Exists: false,
            CurrentProtector.Id,
            ProtectorId: null,
            VaultKeyId: null,
            FormatVersion: null,
            CreatedUtc: null,
            UpdatedUtc: null,
            SecretCount: null,
            previousExists,
            hardening,
            errorCode);

    private void Fault(VaultWriteStage stage) => FaultInjector?.Invoke(stage);

    private SecretVaultException VaultMissing()
        => new(
            SecretVaultErrors.VaultMissing,
            $"The secret vault is missing but its previous copy {Path.GetFileName(PreviousPath)} exists; restore the vault from it or remove the copy deliberately.");

    private static SecretVaultException NotInitialized()
        => new(SecretVaultErrors.NotInitialized, "The secret vault has not been created yet.");

    private static string RandomSuffix() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class OpenedVault : IDisposable
    {
        public OpenedVault(byte[] file, VaultHeader header, VaultKey key, VaultContents contents)
        {
            File = file;
            Header = header;
            Key = key;
            Contents = contents;
        }

        public byte[] File { get; }

        public VaultHeader Header { get; }

        public VaultKey Key { get; }

        public VaultContents Contents { get; }

        public void Dispose()
        {
            Contents.Dispose();
            Key.Dispose();
        }
    }
}
