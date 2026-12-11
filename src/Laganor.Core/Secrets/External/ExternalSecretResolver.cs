using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Laganor.Core.Secrets.External;

public sealed record ExternalSecretStatus(
    string SecretName,
    string SourceId,
    bool Available,
    bool Stale,
    string? Version,
    DateTimeOffset? FetchedUtc,
    DateTimeOffset? LastAttemptUtc,
    string? ErrorCode);

public sealed record SecretProbe(bool Found, int Length, string? Version, string? ErrorCode);

public sealed class ExternalSecretResolver : IDisposable
{
    public const int MaxValueLength = 64 * 1024;

    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(30);

    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly IExternalSecretDirectory _directory;
    private readonly ISecretSourceProviderRegistry _providers;
    private readonly ISecretStore _vault;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private long _fetchFailures;
    private long _fetches;

    public ExternalSecretResolver(
        IExternalSecretDirectory directory,
        ISecretSourceProviderRegistry providers,
        ISecretStore vault,
        TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(vault);
        ArgumentNullException.ThrowIfNull(time);
        _directory = directory;
        _providers = providers;
        _vault = vault;
        _time = time;
    }

    public long Fetches => Interlocked.Read(ref _fetches);

    public long FetchFailures => Interlocked.Read(ref _fetchFailures);

    public byte[] Resolve(ExternalSecretReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var source = RequireSource(reference);
        var now = _time.GetUtcNow();
        if (Current(reference) is { } fresh && now - fresh.FetchedUtc < source.RefreshInterval)
        {
            return fresh.Copy();
        }

        using var timeout = new CancellationTokenSource(FetchTimeout);
        var status = Task.Run(() => RefreshAsync(reference, force: false, timeout.Token)).GetAwaiter().GetResult();
        if (status.Available && Current(reference) is { } entry)
        {
            return entry.Copy();
        }

        throw new SecretVaultException(
            status.ErrorCode ?? SecretSourceErrors.Unavailable,
            $"The secret '{reference.SecretName}' comes from the external source '{reference.SourceId}' and is not available ({status.ErrorCode ?? SecretSourceErrors.Unavailable}).");
    }

    public async Task<ExternalSecretStatus> RefreshAsync(ExternalSecretReference reference, bool force, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var gate = _gates.GetOrAdd(reference.SecretName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var source = _directory.FindSource(reference.SourceId);
            var now = _time.GetUtcNow();
            if (source is null)
            {
                Drop(reference.SecretName);
                return Failed(reference, SecretSourceErrors.SourceUnknown, now);
            }

            if (!source.Enabled)
            {
                Drop(reference.SecretName);
                return Failed(reference, SecretSourceErrors.SourceDisabled, now);
            }

            if (!force && Current(reference) is { } fresh && now - fresh.FetchedUtc < source.RefreshInterval)
            {
                return StatusOf(reference, fresh, source, now);
            }

            Interlocked.Increment(ref _fetches);
            try
            {
                var fetched = await FetchAsync(source, reference.Path, reference.Field, cancellationToken).ConfigureAwait(false);
                Store(reference, new Entry(reference, fetched.Value, fetched.Version, now, now, null));
                return StatusOf(reference, Current(reference)!, source, now);
            }
            catch (SecretSourceException ex)
            {
                Interlocked.Increment(ref _fetchFailures);
                var kept = Current(reference);
                if (ex.IsAuthoritative || kept is null || now - kept.FetchedUtc > source.MaxStale)
                {
                    Drop(reference.SecretName);
                    return Failed(reference, ex.Code, now);
                }

                var marked = kept with { LastAttemptUtc = now, ErrorCode = ex.Code };
                _entries[reference.SecretName] = marked;
                return StatusOf(reference, marked, source, now);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<SecretProbe> ProbeAsync(
        SecretSource source,
        string path,
        string? field,
        ISecretSourceCredentials? credentials = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            var fetched = await FetchAsync(source, path, field, cancellationToken, credentials).ConfigureAwait(false);
            try
            {
                return new SecretProbe(true, fetched.Value.Length, fetched.Version, null);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(fetched.Value);
            }
        }
        catch (SecretSourceException ex)
        {
            return new SecretProbe(false, 0, null, ex.Code);
        }
    }

    public IReadOnlyList<ExternalSecretStatus> Statuses()
    {
        var now = _time.GetUtcNow();
        var statuses = new List<ExternalSecretStatus>();
        foreach (var reference in _directory.References())
        {
            var source = _directory.FindSource(reference.SourceId);
            if (Current(reference) is { } entry && source is not null)
            {
                statuses.Add(StatusOf(reference, entry, source, now));
            }
            else
            {
                _entries.TryGetValue(reference.SecretName, out var failed);
                statuses.Add(new ExternalSecretStatus(
                    reference.SecretName,
                    reference.SourceId,
                    false,
                    false,
                    null,
                    null,
                    failed?.LastAttemptUtc,
                    failed?.ErrorCode));
            }
        }

        return statuses;
    }

    public ExternalSecretStatus? StatusOf(string secretName)
        => _directory.FindReference(secretName) is { } reference
            ? Statuses().FirstOrDefault(s => string.Equals(s.SecretName, reference.SecretName, StringComparison.Ordinal))
            : null;

    public void Forget(string secretName)
    {
        ArgumentNullException.ThrowIfNull(secretName);
        Drop(secretName);
    }

    public void Rename(string fromSecretName, string toSecretName, ExternalSecretReference reference)
    {
        ArgumentNullException.ThrowIfNull(fromSecretName);
        ArgumentNullException.ThrowIfNull(toSecretName);
        ArgumentNullException.ThrowIfNull(reference);
        Drop(toSecretName);
        if (_entries.TryRemove(fromSecretName, out var entry))
        {
            _entries[toSecretName] = entry with { Reference = reference };
        }
    }

    public void ForgetSource(string sourceId)
    {
        foreach (var (name, entry) in _entries)
        {
            if (string.Equals(entry.Reference.SourceId, sourceId, StringComparison.Ordinal))
            {
                Drop(name);
            }
        }
    }

    public void Dispose()
    {
        foreach (var name in _entries.Keys)
        {
            Drop(name);
        }

        foreach (var gate in _gates.Values)
        {
            gate.Dispose();
        }
    }

    public static byte[] SelectField(byte[] value, string? field)
    {
        if (field is null)
        {
            return value;
        }

        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty(field, out var property))
            {
                throw new SecretSourceException(SecretFetchFailure.NotFound, SecretSourceErrors.FieldNotFound, $"The secret has no field '{field}'.");
            }

            return property.ValueKind switch
            {
                JsonValueKind.String => _strictUtf8.GetBytes(property.GetString() ?? ""),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => _strictUtf8.GetBytes(property.GetRawText()),
                _ => throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.NotText, $"The field '{field}' of the secret is not a text value."),
            };
        }
        catch (JsonException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.FieldNotFound, $"The secret is not a JSON object, so the field '{field}' cannot be read.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }

    private async Task<FetchedSecret> FetchAsync(
        SecretSource source,
        string path,
        string? field,
        CancellationToken cancellationToken,
        ISecretSourceCredentials? credentials = null)
    {
        if (!_providers.TryResolve(source.Kind, out var provider))
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.UnknownKind, $"No provider for secret source kind '{source.Kind}' is registered.");
        }

        if (!ExternalSecretReference.IsValidPath(path) || provider.ValidatePath(path) is not null)
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.PathInvalid, "The secret path is not valid for this source.");
        }

        if (field is null && provider.Description.FieldRequired)
        {
            throw new SecretSourceException(SecretFetchFailure.Invalid, SecretSourceErrors.FieldRequired, "This source keeps several values per secret; name the field to use.");
        }

        FetchedSecret fetched;
        try
        {
            fetched = await provider.FetchAsync(source, path, credentials ?? new VaultCredentials(_vault, source.Id), cancellationToken).ConfigureAwait(false);
        }
        catch (SecretSourceException)
        {
            throw;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, "The secret source did not answer in time.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, "Reading the secret was cancelled or timed out.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
        {
            throw new SecretSourceException(SecretFetchFailure.Unreachable, SecretSourceErrors.Unreachable, $"The secret source cannot be reached ({ex.GetType().Name}).", ex);
        }

        var value = SelectField(fetched.Value, field);
        if (value.Length == 0 || value.Length > MaxValueLength)
        {
            CryptographicOperations.ZeroMemory(value);
            throw new SecretSourceException(
                SecretFetchFailure.Invalid,
                value.Length == 0 ? SecretSourceErrors.NotFound : SecretSourceErrors.TooLarge,
                value.Length == 0 ? "The secret is empty." : $"The secret is larger than {MaxValueLength} bytes.");
        }

        return fetched with { Value = value };
    }

    private SecretSource RequireSource(ExternalSecretReference reference)
        => _directory.FindSource(reference.SourceId)
            ?? throw new SecretVaultException(
                SecretSourceErrors.SourceUnknown,
                $"The secret '{reference.SecretName}' refers to the external source '{reference.SourceId}', which does not exist.");

    private Entry? Current(ExternalSecretReference reference)
        => _entries.TryGetValue(reference.SecretName, out var entry) && entry.Value is not null && entry.Reference.SameTarget(reference)
            ? entry
            : null;

    private void Store(ExternalSecretReference reference, Entry entry)
    {
        if (_entries.TryGetValue(reference.SecretName, out var previous) && previous.Value is not null)
        {
            CryptographicOperations.ZeroMemory(previous.Value);
        }

        _entries[reference.SecretName] = entry;
    }

    private void Drop(string secretName)
    {
        if (_entries.TryRemove(secretName, out var entry) && entry.Value is not null)
        {
            CryptographicOperations.ZeroMemory(entry.Value);
        }
    }

    private ExternalSecretStatus Failed(ExternalSecretReference reference, string code, DateTimeOffset now)
    {
        _entries[reference.SecretName] = new Entry(reference, null, null, default, now, code);
        return new ExternalSecretStatus(reference.SecretName, reference.SourceId, false, false, null, null, now, code);
    }

    private static ExternalSecretStatus StatusOf(ExternalSecretReference reference, Entry entry, SecretSource source, DateTimeOffset now)
        => new(
            reference.SecretName,
            reference.SourceId,
            true,
            entry.ErrorCode is not null || now - entry.FetchedUtc >= source.RefreshInterval,
            entry.Version,
            entry.FetchedUtc,
            entry.LastAttemptUtc,
            entry.ErrorCode);

    private sealed record Entry(
        ExternalSecretReference Reference,
        byte[]? Value,
        string? Version,
        DateTimeOffset FetchedUtc,
        DateTimeOffset LastAttemptUtc,
        string? ErrorCode)
    {
        public byte[] Copy() => Value is null ? [] : (byte[])Value.Clone();
    }

    private sealed class VaultCredentials(ISecretStore vault, string sourceId) : ISecretSourceCredentials
    {
        public string? GetString(string name) => vault.GetString(SecretSourceSecretNames.For(sourceId, name));
    }
}
